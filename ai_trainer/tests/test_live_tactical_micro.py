"""Offline unit tests for `UnlimitedTacticalMicro` (unlimited dynamic task-group micro)."""

from __future__ import annotations

import math
from pathlib import Path
import sys
import unittest
from typing import Any, Dict, List, Tuple
import numpy as np

ROOT = Path(__file__).resolve().parents[1]
if str(ROOT) not in sys.path:
    sys.path.insert(0, str(ROOT))

from tab_ai_prep.live_tactical_micro import UnlimitedTacticalMicro


def _make_choke_arrays(home_xy: Tuple[float, float], angles: List[float], dist: float = 28.0):
    hx, hy = home_xy
    n = max(12, len(angles))
    chk_valid = np.zeros(n, dtype=bool)
    chk_edges = np.zeros((n, 2), dtype=np.int64)
    chk_static = np.zeros((n, 6), dtype=np.float32)
    for i, ang in enumerate(angles):
        chk_valid[i] = True
        chk_edges[i] = [0, i + 1]
        chk_static[i, 0] = 8.0
        chk_static[i, 1] = hx + math.cos(ang) * dist
        chk_static[i, 2] = hy + math.sin(ang) * dist
    return chk_valid, chk_edges, chk_static


def _make_parsed(
    units_r: List[Dict[str, Any]] = None,
    units_so: List[Dict[str, Any]] = None,
    units_sn: List[Dict[str, Any]] = None,
    units_hv: List[Dict[str, Any]] = None,
    buildings: Dict[str, List[Dict[str, Any]]] = None,
) -> Dict[str, Any]:
    return {
        "cc": {"id": 1, "type": "CommandCenter", "x": 128.0, "y": 128.0, "hp": 5000, "enabled": True},
        "units": {
            "Ranger": list(units_r or []),
            "Soldier": list(units_so or []),
            "Sniper": list(units_sn or []),
            "Heavy": list(units_hv or []),
        },
        "buildings": dict(buildings or {}),
    }


class TestUnlimitedTacticalMicro(unittest.TestCase):
    def setUp(self) -> None:
        self.calls: List[Tuple[str, Dict[str, Any]]] = []

        def recorder(tool: str, args: Dict[str, Any]):
            self.calls.append((tool, args))
            return {"dispatched": True}

        self.recorder = recorder
        self.home_xy = (128.0, 128.0)

    def test_automatic_target_priority_once_per_unit(self) -> None:
        cv, ce, cs = _make_choke_arrays(self.home_xy, [0.0, 1.57, 3.14, -1.57])
        micro = UnlimitedTacticalMicro(self.home_xy, 0, 256, cv, ce, cs, self.recorder)

        parsed = _make_parsed(
            units_r=[{"id": 10, "type": "Ranger", "x": 128.0, "y": 120.0, "hp": 60, "enabled": True}],
            units_sn=[
                {"id": 20, "type": "Sniper", "x": 130.0, "y": 128.0, "hp": 150, "enabled": True},
                {"id": 21, "type": "Sniper", "x": 131.0, "y": 128.0, "hp": 150, "enabled": True},
            ],
        )
        micro.step({"visibleEnemies": []}, parsed, now_t=10.0)
        prio_strong = [a for t, a in self.calls if t == "issue_command" and a.get("commandName") == "ZX.Commands.SetTargetPriorityStrongest"]
        prio_near = [a for t, a in self.calls if t == "issue_command" and a.get("commandName") == "ZX.Commands.SetTargetPriorityNearest"]
        self.assertEqual(len(prio_strong), 1)
        self.assertEqual(sorted(prio_strong[0]["ids"]), [20, 21])
        self.assertEqual(len(prio_near), 1)
        self.assertEqual(prio_near[0]["ids"], [10])

        # Next tick with same units must emit ZERO duplicate priority commands
        self.calls.clear()
        micro.step({"visibleEnemies": []}, parsed, now_t=10.5)
        self.assertFalse(any(a.get("commandName", "").startswith("ZX.Commands.SetTargetPriority") for _t, a in self.calls))

    def test_unlimited_parallel_multi_front_intruder_splitting(self) -> None:
        # 6 distinct open sectors around CC -> no artificial 4-squad cap!
        angles = [k * (math.pi / 3.0) for k in range(6)]
        cv, ce, cs = _make_choke_arrays(self.home_xy, angles)
        micro = UnlimitedTacticalMicro(self.home_xy, 0, 256, cv, ce, cs, self.recorder)
        self.assertEqual(len(micro.sectors), 6)

        # 9 healthy units distributed around base; 3 simultaneous intrusions (East, North, SW)
        rangers = [
            {"id": 100 + i, "type": "Ranger", "x": 128.0 + 10.0 * math.cos(i * 0.7), "y": 128.0 + 10.0 * math.sin(i * 0.7), "hp": 60, "enabled": True}
            for i in range(9)
        ]
        parsed = _make_parsed(units_r=rangers)
        enemies = [
            [1, 141, 128, 1],  # Front 1: East (+13, 0)
            [2, 128, 114, 1],  # Front 2: North (0, -14)
            [1, 118, 138, 1],  # Front 3: SW (-10, +10)
        ]
        info = micro.step({"visibleEnemies": enemies}, parsed, now_t=20.0)
        self.assertEqual(info["clusters"], 3)

        attack_cmds = [a for t, a in self.calls if t == "issue_command" and a.get("commandName") == "ZX.Commands.Attack"]
        self.assertEqual(len(attack_cmds), 3, "All 3 simultaneous intruder fronts must be intercepted in parallel!")
        # Verify disjoint unit allocations across the 3 fronts
        all_assigned = [uid for cmd in attack_cmds for uid in cmd["ids"]]
        self.assertEqual(len(all_assigned), len(set(all_assigned)), "No unit should be double-commanded across parallel fronts!")

        # Windup throttling: ticking 0.3s later on the SAME clusters must suppress redundant Attack commands!
        self.calls.clear()
        micro.step({"visibleEnemies": enemies}, parsed, now_t=20.3)
        attack_cmds_2 = [a for t, a in self.calls if t == "issue_command" and a.get("commandName") == "ZX.Commands.Attack"]
        self.assertEqual(len(attack_cmds_2), 0, "Windup throttle must suppress redundant Attack spam within 1.85s!")

    def test_surgical_single_unit_wounded_pullback_preserves_healthy_snipers(self) -> None:
        cv, ce, cs = _make_choke_arrays(self.home_xy, [0.0, 1.57, 3.14, -1.57])
        micro = UnlimitedTacticalMicro(self.home_xy, 0, 256, cv, ce, cs, self.recorder)

        # 5 Snipers at East front; Sniper #200 is wounded (60/150 HP = 40%) with enemy at melee danger (4 cells)
        snipers = [
            {"id": 200, "type": "Sniper", "x": 144.0, "y": 128.0, "hp": 60, "enabled": True},
            {"id": 201, "type": "Sniper", "x": 144.0, "y": 129.0, "hp": 150, "enabled": True},
            {"id": 202, "type": "Sniper", "x": 144.0, "y": 127.0, "hp": 150, "enabled": True},
            {"id": 203, "type": "Sniper", "x": 144.0, "y": 130.0, "hp": 150, "enabled": True},
            {"id": 204, "type": "Sniper", "x": 144.0, "y": 126.0, "hp": 150, "enabled": True},
        ]
        parsed = _make_parsed(units_sn=snipers)
        enemies = [[3, 148, 128, 1]]  # Chubby 4 cells east of Snipers -> melee danger for wounded #200!
        micro.step({"visibleEnemies": enemies}, parsed, now_t=30.0)

        move_cmds = [a for t, a in self.calls if t == "move_units"]
        # Sniper #200 must step back westward (x < 144) individually!
        retreat_200 = [a for a in move_cmds if a["ids"] == [200]]
        self.assertEqual(len(retreat_200), 1)
        self.assertLess(retreat_200[0]["x"], 141.0)
        self.assertIn(200, micro.retreating_ids)
        # Healthy Snipers #201..204 must NOT be pulled back
        for hid in (201, 202, 203, 204):
            self.assertNotIn(hid, micro.retreating_ids)

        # Shoot-and-step kiting: as soon as Sniper #200 opens 6.5 cells distance, she IMMEDIATELY resumes firing!
        snipers[0]["x"] = 141.5
        micro.step({"visibleEnemies": enemies}, parsed, now_t=32.0)
        self.assertNotIn(200, micro.retreating_ids)

    def test_dynamic_outward_perimeter_patrol_push_on_outer_building(self) -> None:
        cv, ce, cs = _make_choke_arrays(self.home_xy, [0.0, 1.57, 3.14, -1.57], dist=30.0)
        micro = UnlimitedTacticalMicro(self.home_xy, 0, 256, cv, ce, cs, self.recorder)

        rangers = [
            {"id": 301, "type": "Ranger", "x": 139.0, "y": 128.0, "hp": 60, "enabled": True},
            {"id": 302, "type": "Ranger", "x": 128.0, "y": 139.0, "hp": 60, "enabled": True},
            {"id": 303, "type": "Ranger", "x": 117.0, "y": 128.0, "hp": 60, "enabled": True},
            {"id": 304, "type": "Ranger", "x": 128.0, "y": 117.0, "hp": 60, "enabled": True},
        ]
        # Tick 1: bare CC -> East guard patrols around r ~= 11.5
        parsed1 = _make_parsed(units_r=rangers, buildings={})
        micro.step({"visibleEnemies": []}, parsed1, now_t=40.0)
        east_sec = min(micro.sectors, key=lambda s: abs(s.angle - 0.0))
        r_before = east_sec.guard_r
        self.assertLessEqual(r_before, 13.0)

        # Tick 2: ONNX macro builds a MillWood at East r = 15.5 (x=143.5, y=128) -> East guard must push OUTWARD to >= 16.0!
        self.calls.clear()
        parsed2 = _make_parsed(
            units_r=rangers,
            buildings={"MillWood": [{"id": 500, "type": "MillWood", "x": 143.5, "y": 128.0, "hp": 150, "enabled": True}]},
        )
        micro.step({"visibleEnemies": []}, parsed2, now_t=45.0)
        self.assertGreaterEqual(east_sec.guard_r, 16.0, "Perimeter patrol must push in front of newly built outer MillWood!")
        self.assertGreaterEqual(micro.stats["dynamic_patrol_pushes"], 1)

    def test_emergency_demolish_only_bitten_completed_building(self) -> None:
        # Wave-3 Option A vanilla-legal firewall demolish (`Structure.HasNearEnemies`, radius 4):
        # 1) Never wastes a rejected Destroy on the bitten building itself (zombie at d=2.0 <= 4);
        # 2) Never demolishes an under-construction neighbor (`enabled=False`);
        # 3) Legally cuts a completed adjacent neighbor house (`2..7.5` cells behind breach, `>= 5.2` cells from enemy)
        #    when no friendly defender is within 6.5 cells to rescue the breach!
        cv, ce, cs = _make_choke_arrays(self.home_xy, [0.0, 1.57, 3.14, -1.57])
        micro = UnlimitedTacticalMicro(self.home_xy, 0, 256, cv, ce, cs, self.recorder)

        parsed = _make_parsed(
            units_r=[{"id": 10, "type": "Ranger", "x": 120.0, "y": 128.0, "hp": 60, "enabled": True}],
            buildings={
                "TentHouse": [
                    {"id": 701, "type": "TentHouse", "x": 135.0, "y": 128.0, "hp": 48, "enabled": True},   # bitten, zombie at d=2 -> illegal!
                    {"id": 702, "type": "TentHouse", "x": 131.0, "y": 128.0, "hp": 60, "enabled": True},   # legal firewall neighbor (d_breach=4.0, d_enemy=6.0 >= 5.2)
                    {"id": 703, "type": "TentHouse", "x": 131.0, "y": 131.0, "hp": 20, "enabled": False},  # under construction -> skip!
                ]
            },
        )
        micro.step({"visibleEnemies": [[0, 137, 128, 1]]}, parsed, now_t=50.0)
        dest_cmds = [a for t, a in self.calls if t == "issue_command" and a.get("commandName") == "ZX.Commands.Destroy"]
        self.assertEqual(len(dest_cmds), 1)
        self.assertEqual(dest_cmds[0]["ids"], [702])

        # Regression: second/third ticks in the same breach zone must NEVER cascade-demolish 7-11 inner houses!
        parsed["buildings"]["TentHouse"].extend([
            {"id": 704, "type": "TentHouse", "x": 130.5, "y": 130.0, "hp": 60, "enabled": True},
            {"id": 705, "type": "TentHouse", "x": 130.0, "y": 127.0, "hp": 60, "enabled": True},
        ])
        micro.step({"visibleEnemies": [[0, 137, 128, 1]]}, parsed, now_t=50.5)
        micro.step({"visibleEnemies": [[0, 137, 128, 1]]}, parsed, now_t=51.0)
        dest_cmds2 = [a for t, a in self.calls if t == "issue_command" and a.get("commandName") == "ZX.Commands.Destroy"]
        total_cut = sum(len(c["ids"]) for c in dest_cmds2)
        self.assertLessEqual(total_cut, 2, "Per-breach firebreak must cap at <=2 houses total per 30s!")
        self.assertTrue(any(e["skip_reason"] == "breach_budget_exhausted_max2" for e in micro.demolish_events))

    def test_no_suicidal_chase_and_instant_damage_reflex(self) -> None:
        cv, ce, cs = _make_choke_arrays(self.home_xy, [0.0, 1.57, 3.14, -1.57])
        micro = UnlimitedTacticalMicro(self.home_xy, 0, 256, cv, ce, cs, self.recorder)

        rangers = [
            {"id": 401, "type": "Ranger", "x": 139.0, "y": 128.0, "hp": 60, "enabled": True},
            {"id": 402, "type": "Ranger", "x": 128.0, "y": 139.0, "hp": 60, "enabled": True},
        ]
        sawmill = {"id": 801, "type": "Sawmill", "x": 140.0, "y": 128.0, "hp": 150, "enabled": True}
        parsed = _make_parsed(units_r=rangers, buildings={"Sawmill": [sawmill]})

        # Passive frontier zombie 15 cells east of Sawmill (x=155) must NOT trigger intercept chase!
        info1 = micro.step({"visibleEnemies": [[0, 155, 128, 1]]}, parsed, now_t=60.0)
        self.assertEqual(info1["clusters"], 0, "Passive frontier zombie at 15 cells must not pull patrol guards outward!")

        # Next tick: Sawmill loses 10 HP (even if attacker not in visibleEnemies yet) -> instant damage reflex!
        self.calls.clear()
        sawmill["hp"] = 140
        info2 = micro.step({"visibleEnemies": []}, parsed, now_t=60.5)
        self.assertEqual(info2["clusters"], 1)
        self.assertEqual(micro.stats["damage_reflex_alerts"], 1)
        atk = [a for t, a in self.calls if t == "issue_command" and a.get("commandName") == "ZX.Commands.Attack"]
        self.assertEqual(len(atk), 1)
        self.assertAlmostEqual(atk[0]["x"], 140.0, places=1)

    def test_noisy_soldier_never_assigned_to_outer_patrol(self) -> None:
        cv, ce, cs = _make_choke_arrays(self.home_xy, [0.0, 1.57, 3.14, -1.57])
        micro = UnlimitedTacticalMicro(self.home_xy, 0, 256, cv, ce, cs, self.recorder)

        # Case 1: Only 1 Ranger for 4 open sectors -> Soldier 502 may act as a conservative INNER goalkeeper
        # via silent `move_units` (r <= 11 from CC), NEVER outer `ZX.Commands.Patrol`!
        parsed_short = _make_parsed(
            units_r=[{"id": 501, "type": "Ranger", "x": 128.0, "y": 120.0, "hp": 60, "enabled": True}],
            units_so=[{"id": 502, "type": "SoldierRegular", "x": 128.0, "y": 128.0, "hp": 120, "enabled": True}],
        )
        micro.step({"visibleEnemies": []}, parsed_short, now_t=70.0)
        self.assertIn(501, micro.get_guard_unit_ids())
        sol_patrols = [a for t, a in self.calls if t == "issue_command" and a.get("commandName") == "ZX.Commands.Patrol" and 502 in (a.get("ids") or [])]
        self.assertEqual(len(sol_patrols), 0, "Noisy Soldier must NEVER be given an outer Patrol command!")

        # Case 2: Once 4 Rangers cover all 4 open sectors, Soldier 502 is immediately relieved back to inner reserve!
        self.calls.clear()
        parsed_full = _make_parsed(
            units_r=[
                {"id": 501, "type": "Ranger", "x": 138.0, "y": 128.0, "hp": 60, "enabled": True},
                {"id": 503, "type": "Ranger", "x": 128.0, "y": 138.0, "hp": 60, "enabled": True},
                {"id": 504, "type": "Ranger", "x": 118.0, "y": 128.0, "hp": 60, "enabled": True},
                {"id": 505, "type": "Ranger", "x": 128.0, "y": 118.0, "hp": 60, "enabled": True},
            ],
            units_so=[{"id": 502, "type": "SoldierRegular", "x": 128.0, "y": 128.0, "hp": 120, "enabled": True}],
        )
        micro.step({"visibleEnemies": []}, parsed_full, now_t=75.0)
        self.assertNotIn(502, micro.get_guard_unit_ids(), "Noisy Soldier must be relieved once Rangers cover all open sectors!")

    def test_outer_quarry_guard_envelope_placement_and_five_sector_rebalance(self) -> None:
        # 5 distinct open sectors with only 4 starting Rangers (matches BR Seed=20261216!)
        angles = [k * (2.0 * math.pi / 5.0) for k in range(5)]
        cv, ce, cs = _make_choke_arrays(self.home_xy, angles, dist=30.0)
        micro = UnlimitedTacticalMicro(self.home_xy, 0, 256, cv, ce, cs, self.recorder)
        self.assertEqual(len(micro.sectors), 5)

        rangers = [
            {"id": 600 + i, "type": "Ranger", "x": 128.0 + 10.0 * math.cos(angles[i]), "y": 128.0 + 10.0 * math.sin(angles[i]), "hp": 60, "enabled": True}
            for i in range(4)
        ]
        # Tick 1: bare CC -> 4 of 5 sectors covered, 1 unguarded
        parsed1 = _make_parsed(units_r=rangers, buildings={})
        micro.step({"visibleEnemies": []}, parsed1, now_t=80.0)
        blind = [s for s in micro.sectors if not s.assigned_unit_ids]
        self.assertEqual(len(blind), 1)
        blind_sec = blind[0]

        # Tick 2: Quarry lands in the previously blind sector at r = 19.0 -> guard must BOTH
        # rebalance onto that sector AND extend its patrol radius past the Quarry (>= 20.5, <= 21.0)!
        qx = 128.0 + math.cos(blind_sec.angle) * 19.0
        qy = 128.0 + math.sin(blind_sec.angle) * 19.0
        parsed2 = _make_parsed(
            units_r=rangers,
            buildings={"Quarry": [{"id": 901, "type": "Quarry", "x": qx, "y": qy, "hp": 150, "enabled": True}]},
        )
        micro.step({"visibleEnemies": []}, parsed2, now_t=85.0)
        self.assertTrue(len(blind_sec.assigned_unit_ids) >= 1, "Ranger must rebalance onto newly built r=19 blind-sector Quarry!")
        self.assertGreaterEqual(blind_sec.guard_r, 20.5)
        self.assertLessEqual(blind_sec.guard_r, 21.0)

        # Early placement safety (< 10 army, outside Runner WatchRange=6.0):
        # Quarry/Sawmill try r <= 17 at 10.0 primary, 7.2 fallback; OilPlatform keeps strict 9.0 fallback.
        qp, qf = micro.get_placement_safety_args("ZX.Entities.Quarry", parsed2, default_max_r=26)
        self.assertEqual(qp["maxRadius"], 17)
        self.assertAlmostEqual(qp["minEnemyClearance"], 10.0)
        self.assertIsNotNone(qf)
        self.assertEqual(qf["maxRadius"], 26)
        self.assertAlmostEqual(qf["minEnemyClearance"], 7.2)

        op, of = micro.get_placement_safety_args("ZX.Entities.OilPlatform", parsed2, default_max_r=26)
        self.assertIsNotNone(of)
        self.assertAlmostEqual(of["minEnemyClearance"], 9.0)

        sp, sf = micro.get_placement_safety_args("ZX.Entities.Sawmill", parsed2, default_max_r=26)
        self.assertEqual(sp["maxRadius"], 17)
        self.assertIsNotNone(sf)
        self.assertAlmostEqual(sf["minEnemyClearance"], 7.2)

        # Tiered civil/infra/turret safety envelopes:
        # 1) Fragile 60-HP TentHouse stays strict (13.5 -> 11.5);
        # 2) Sturdy 300-HP WoodWorkshop / SoldiersCenter uses (11.0 -> 8.0) strictly outside Runner sight;
        # 3) Defensive Ballista turret uses perimeter clearance (7.5 -> 4.5).
        tp, tf = micro.get_placement_safety_args("ZX.Entities.TentHouse", parsed2, default_max_r=24)
        self.assertAlmostEqual(tp["minEnemyClearance"], 13.5)
        self.assertIsNotNone(tf)
        self.assertAlmostEqual(tf["minEnemyClearance"], 11.5)

        wp, wf = micro.get_placement_safety_args("ZX.Entities.WoodWorkshop", parsed2, default_max_r=30)
        self.assertEqual(wp["maxRadius"], 17)
        self.assertAlmostEqual(wp["minEnemyClearance"], 11.0)
        self.assertIsNotNone(wf)
        self.assertEqual(wf["maxRadius"], 30)
        self.assertAlmostEqual(wf["minEnemyClearance"], 8.0)

        bp, bf = micro.get_placement_safety_args("ZX.Entities.Ballista", parsed2, default_max_r=10)
        self.assertAlmostEqual(bp["minEnemyClearance"], 7.5)
        self.assertIsNotNone(bf)
        self.assertAlmostEqual(bf["minEnemyClearance"], 4.5)

    def test_p1_meso_coordination_housing_priority_and_peacetime_garrison_guard(self) -> None:
        """P1: Exposed tent clusters outrank bare sectors for 2nd patrol Ranger, and peacetime garrison never strips 4R+1S skeleton guards."""
        from pathlib import Path
        import tempfile
        from tab_ai_prep.micro_policy import TacticalMicroPolicyNet, export_micro_onnx
        from tab_ai_prep.live_neural_micro import NeuralTacticalMicro

        angles = [k * (2.0 * math.pi / 5.0) for k in range(5)]
        cv, ce, cs = _make_choke_arrays(self.home_xy, angles, dist=28.0)
        micro = UnlimitedTacticalMicro(self.home_xy, 0, 256, cv, ce, cs, self.recorder)

        # Put 12 unwalled TentHouses along sector 0 (East) at r=10..15; all other sectors bare!
        east_sec = min(micro.sectors, key=lambda s: abs(math.atan2(math.sin(s.angle), math.cos(s.angle))))
        tents_east = [
            {
                "id": 2000 + i,
                "type": "TentHouse",
                "x": 128.0 + (10.0 + 0.4 * i) * math.cos(east_sec.angle),
                "y": 128.0 + (10.0 + 0.4 * i) * math.sin(east_sec.angle),
                "hp": 60,
                "enabled": True,
            }
            for i in range(12)
        ]
        # 6 Rangers across 5 sectors -> the 6th surplus Ranger MUST double-guard the 12-tent East sector!
        rangers6 = [
            {"id": 700 + i, "type": "Ranger", "x": 128.0 + 8.0 * math.cos(i), "y": 128.0 + 8.0 * math.sin(i), "hp": 60, "enabled": True}
            for i in range(6)
        ]
        parsed6 = _make_parsed(units_r=rangers6, buildings={"TentHouse": tents_east})
        micro.step({"visibleEnemies": []}, parsed6, now_t=100.0)
        self.assertEqual(east_sec.house_cnt, 12)
        self.assertEqual(len(east_sec.assigned_unit_ids), 2, "Surplus 6th Ranger must reinforce the 12-tent unwalled East sector!")

        # Peacetime skeleton sentry guard on NeuralTacticalMicro
        with tempfile.TemporaryDirectory() as td:
            op = Path(td) / "micro_p1.onnx"
            export_micro_onnx(TacticalMicroPolicyNet().eval(), op)
            nm = NeuralTacticalMicro(op, self.home_xy, 0, 256, cv, ce, cs, self.recorder)
            r4 = rangers6[:4]
            s1 = [{"id": 799, "type": "SoldierRegular", "x": 128.0, "y": 128.0, "hp": 120, "enabled": True}]
            parsed_5 = _make_parsed(units_r=r4, units_so=s1, buildings={"TentHouse": tents_east})
            self.assertEqual(
                len(nm.get_macro_squad(parsed_5, "garrison", wave_imminent=False)),
                0,
                "Peacetime garrison with 4R+1S across 5 open sectors must NOT strip skeleton perimeter guards!",
            )
            self.assertEqual(
                len(nm.get_macro_squad(parsed_5, "garrison", wave_imminent=True)),
                5,
                "Wave-imminent garrison must rally ALL 5 units!",
            )
            r8 = [
                {"id": 800 + i, "type": "Ranger", "x": 128.0, "y": 128.0, "hp": 60, "enabled": True}
                for i in range(8)
            ]
            parsed_9 = _make_parsed(units_r=r8, units_so=s1, buildings={"TentHouse": tents_east})
            peace_sq = nm.get_macro_squad(parsed_9, "garrison", wave_imminent=False)
            self.assertEqual(len(peace_sq), 4, "With 8R+1S across 5 open sectors, peacetime garrison keeps 5 Rangers & dispatches 4 surplus!")

    def test_p1_plus_angular_crack_coverage_standoff_and_placement_shield(self) -> None:
        """P1+: Zero angular-crack blind spots, +3.0c exposed housing standoff, and guard_sectors tent shielding."""
        import base64
        from pathlib import Path
        import tempfile
        from tab_ai_prep.placement_policy import SpatialPlacementUNet, export_placement_onnx
        from tab_ai_prep.live_placement_controller import NeuralPlacementController
        from tab_ai_prep.placement_dataset import PATCH_SIZE

        # 4 wide sectors (90 deg apart -> 45 deg midpoint exceeds wedge_half=0.68 rad ~ 39 deg!)
        angles = [0.0, 0.5 * math.pi, math.pi, -0.5 * math.pi]
        cv, ce, cs = _make_choke_arrays(self.home_xy, angles, dist=28.0)
        micro = UnlimitedTacticalMicro(self.home_xy, 0, 256, cv, ce, cs, self.recorder)

        # Place 5 TentHouses right in the 45-degree seam at r=12.5 with a wild zombie at r=16.0
        seam_ang = 0.25 * math.pi
        seam_tents = [
            {
                "id": 3000 + i,
                "type": "TentHouse",
                "x": 128.0 + (11.5 + 0.25 * i) * math.cos(seam_ang),
                "y": 128.0 + (11.5 + 0.25 * i) * math.sin(seam_ang),
                "hp": 60,
                "enabled": True,
            }
            for i in range(5)
        ]
        rangers4 = [
            {"id": 900 + i, "type": "Ranger", "x": 128.0 + 9.0 * math.cos(a), "y": 128.0 + 9.0 * math.sin(a), "hp": 60, "enabled": True}
            for i, a in enumerate(angles)
        ]
        parsed_seam = _make_parsed(units_r=rangers4, buildings={"TentHouse": seam_tents})
        z_seam = [0, 128.0 + 16.0 * math.cos(seam_ang), 128.0 + 16.0 * math.sin(seam_ang), 1]
        micro.step({"visibleEnemies": [z_seam]}, parsed_seam, now_t=50.0)
        tot_counted = sum(s.house_cnt for s in micro.sectors)
        self.assertEqual(tot_counted, 5, "Buildings in the 45-deg seam between >78 deg sectors must register on nearest sector!")
        owner_sec = max(micro.sectors, key=lambda s: s.house_cnt)
        self.assertGreaterEqual(
            owner_sec.guard_r,
            owner_sec.max_bldg_r + 2.9,
            "Exposed unwalled >=4-tent sector must push guard_r at least +3.0 cells outside tents!",
        )

        # Verify guard_sectors placement shielding blocks unshielded outer tent when inner safe tile exists
        with tempfile.TemporaryDirectory() as td:
            op = Path(td) / "place_p1.onnx"
            export_placement_onnx(SpatialPlacementUNet().eval(), op)
            ctrl = NeuralPlacementController(op)
            S = PATCH_SIZE
            x0, y0 = 104, 104  # CC at (128, 128) -> local (24, 24)
            terr = np.zeros((S, S), dtype=np.uint8)
            objs = np.zeros((S, S), dtype=np.uint8)
            flags = np.full((S, S), 1 | 2 | 4, dtype=np.uint8)  # explored | playable | energy
            # Make ONLY two legal tiles:
            # 1) Unshielded East outer tile at (142, 128) -> r=14.0 along East (guard_r=12.0 -> safe_r=10.0 -> 4c exposed!)
            # 2) Shielded West inner tile at (119, 128) -> r=9.0 along West (guard_r=18.0 -> safe_r=16.0 -> shielded!)
            flags[24, 38] |= 8  # (142, 128)
            flags[24, 15] |= 8  # (119, 128)
            ybuf = np.zeros((S, S), dtype=np.uint8)
            oil = np.zeros((S, S), dtype=np.uint8)
            probe = {
                "ok": True,
                "x0": x0,
                "y0": y0,
                "sizeW": 2,
                "sizeH": 2,
                "legalCount": 2,
                "terrainB64": base64.b64encode(terr.tobytes()).decode("ascii"),
                "objectsB64": base64.b64encode(objs.tobytes()).decode("ascii"),
                "flagsB64": base64.b64encode(flags.tobytes()).decode("ascii"),
                "yieldB64": base64.b64encode(ybuf.tobytes()).decode("ascii"),
                "oilB64": base64.b64encode(oil.tobytes()).decode("ascii"),
            }
            obs_p1 = {"colonyDay": 3, "economy": {"foodFree": 20}, "visibleEnemies": []}
            parsed_p1 = {
                "buildings": {"CommandCenter": [{"id": 1, "x": 128.0, "y": 128.0}]},
                "units": {"Ranger": rangers4, "Soldier": [], "Sniper": [], "Heavy": []},
            }
            guard_secs = [(0.0, 12.0, False), (math.pi, 18.0, False)]
            pick = ctrl.select_spot(probe, "ZX.Entities.TentHouse", parsed_p1, obs_p1, guard_sectors=guard_secs)
            self.assertIsNotNone(pick)
            self.assertTrue(pick["found"])
            self.assertLess(pick["x"], 125.0, f"Shielded West inner tile (119,128) must beat exposed East outer tile (142,128), got {pick['x']}")

        # Verify P1++ Soldier-Ranger Exposed-Housing Swap on a 5-sector 4R+1S map:
        # Even if the Soldier initially locked onto sector 0 on Day 0, once tents grow in sector 0
        # while another sector stays bare, the Soldier MUST swap with a bare-sector Ranger!
        angles5 = [k * (2.0 * math.pi / 5.0) for k in range(5)]
        cv5, ce5, cs5 = _make_choke_arrays(self.home_xy, angles5, dist=28.0)
        m5 = UnlimitedTacticalMicro(self.home_xy, 0, 256, cv5, ce5, cs5, self.recorder)
        r4_5 = [
            {"id": 950 + i, "type": "Ranger", "x": 128.0 + 8.0 * math.cos(angles5[i + 1]), "y": 128.0 + 8.0 * math.sin(angles5[i + 1]), "hp": 60, "enabled": True}
            for i in range(4)
        ]
        sol_5 = [{"id": 999, "type": "SoldierRegular", "x": 128.0 + 8.0, "y": 128.0, "hp": 120, "enabled": True}]
        # Day 0: assign Soldier to sector 0, Rangers to sectors 1..4
        sec0 = min(m5.sectors, key=lambda s: abs(math.atan2(math.sin(s.angle), math.cos(s.angle))))
        m5.unit_sector_map[999] = sec0.sector_id
        for idx_r, s_other in enumerate([s for s in m5.sectors if s.sector_id != sec0.sector_id]):
            m5.unit_sector_map[950 + idx_r] = s_other.sector_id
        # Day 2: 6 Tents appear in sector 0 at r=12.5; sectors 1..4 stay bare
        tents_s0 = [
            {"id": 4000 + i, "type": "TentHouse", "x": 128.0 + (10.5 + 0.4 * i) * math.cos(sec0.angle), "y": 128.0 + (10.5 + 0.4 * i) * math.sin(sec0.angle), "hp": 60, "enabled": True}
            for i in range(6)
        ]
        parsed_swap = _make_parsed(units_r=r4_5, units_so=sol_5, buildings={"TentHouse": tents_s0})
        m5.step({"visibleEnemies": []}, parsed_swap, now_t=80.0)
        self.assertEqual(len(sec0.assigned_unit_ids), 1)
        self.assertNotEqual(
            sec0.assigned_unit_ids[0],
            999,
            "Exposed 6-tent sector 0 must swap its inner-goalkeeper Soldier with a bare-sector silent Ranger!",
        )

    def test_neural_micro_v4_7_fog_rays_and_anti_melee_holstered_kite(self) -> None:
        from pathlib import Path
        from ai_trainer.tab_ai_prep.live_neural_micro import NeuralTacticalMicro

        onnx_p = Path(__file__).resolve().parents[1] / "models" / "tab_exp_micro_v4_7.onnx"
        if not onnx_p.exists():
            return
        cv, ce, cs = _make_choke_arrays(self.home_xy, [0.0, 1.57, 3.14, -1.57])
        terr = np.zeros((256, 256), dtype=np.uint8)
        objs = np.zeros((256, 256), dtype=np.uint8)
        nm = NeuralTacticalMicro(onnx_p, self.home_xy, 0, 256, cv, ce, cs, self.recorder, map_terrain=terr, map_objects=objs)
        self.assertTrue(nm.v4_mode)
        self.assertTrue(nm.v4_4_mode, "v4_7+ stems must enable v4_4_mode and fog_rays!")
        self.assertTrue(nm.fog_rays)

        # Wounded Ranger (hp=14) at (156.3, 142.7) with Dressed Runner right at (159.5, 142.7) (+X East)
        # and unexplored black fog East of x>=160 must NEVER issue holstered `move_units` East into the Runner!
        exp32 = np.zeros((32, 32), dtype=np.float32)
        exp32[14:20, 14:20] = 1.0  # explored only up to x < 160
        self.calls.clear()
        parsed_w = _make_parsed(
            units_r=[{"id": 77, "type": "Ranger", "x": 156.3, "y": 142.7, "hp": 14, "enabled": True}],
            buildings={},
        )
        nm.step({"visibleEnemies": [[2, 159.5, 142.7, 1, 1.0, 9001]], "explored32": exp32.ravel().tolist()}, parsed_w, now_t=10.0)
        east_holstered = [
            a for t, a in self.calls
            if t == "move_units" and 77 in (a.get("ids") or []) and float(a.get("x", 0.0)) > 157.5
        ]
        self.assertEqual(len(east_holstered), 0, "Wounded Ranger must never walk holstered into an East Runner / black fog!")

        # 2. Gray-fog outward kite prevention (the exact recurring failure mode!):
        # Even when South (`y > 145`) was 100% explored earlier (`exp32 == 100.0`, gray fog outside CC `WatchRange=16`
        # and Ranger `WatchRange=8`), 3-tier rays must report `< 0.75` (`~0.633`) and wounded Ranger at `(128, 145)`
        # must NEVER retreat holstered further South (`y > 146`) into unwatched gray fog!
        exp_full = np.full((32, 32), 100.0, dtype=np.float32)
        wc_g = nm._build_watch_circles(np.array([[128.0, 145.0]], dtype=np.float32), np.array([0], dtype=np.int64))
        rays_3t = nm._compute_8ray_passability_live(
            np.array([[128.0, 145.0]], dtype=np.float32),
            explored32=exp_full,
            watch_circles=wc_g,
            use_gray_fog=True,
        )[0]
        # Dir 6 (-y, North into CC bright vision) == 1.0; Dir 2 (+y, South into unwatched gray fog) < 0.65 (~0.633)!
        self.assertAlmostEqual(float(rays_3t[6]), 1.0, places=2)
        self.assertLess(float(rays_3t[2]), 0.65, f"Unwatched gray fog ray must be < 0.65, got {rays_3t[2]}")

        self.calls.clear()
        parsed_gray = _make_parsed(
            units_r=[{"id": 78, "type": "Ranger", "x": 128.0, "y": 145.0, "hp": 18, "enabled": True}],
            buildings={},
        )
        nm.step({"visibleEnemies": [[0, 128.0, 141.5, 1, 1.0, 9002]], "explored32": exp_full.ravel().tolist()}, parsed_gray, now_t=20.0)
        south_holstered = [
            a for t, a in self.calls
            if t == "move_units" and 78 in (a.get("ids") or []) and float(a.get("y", 0.0)) > 146.0
        ]
        self.assertEqual(len(south_holstered), 0, "Wounded Ranger must never retreat holstered outward into gray fog!")

        # 3. Bitten-Tent anti-holster: Ranger (`hp = 36/60 = 60%`) next to a bitten Tent (`hp = 40/60`) being chewed
        # by a Walker `1.5c` away must NEVER holster weapon (`move_units`), so it keeps shooting the tent-biter!
        self.calls.clear()
        parsed_tent0 = _make_parsed(
            units_r=[{"id": 79, "type": "Ranger", "x": 136.0, "y": 128.0, "hp": 36, "enabled": True}],
            buildings={"TentHouse": [{"id": 801, "type": "TentHouse", "x": 138.0, "y": 128.0, "hp": 60, "enabled": True}]},
        )
        nm.step({"visibleEnemies": [[0, 139.2, 128.0, 1, 1.0, 9003]], "explored32": exp_full.ravel().tolist()}, parsed_tent0, now_t=30.0)
        self.calls.clear()
        parsed_tent1 = _make_parsed(
            units_r=[{"id": 79, "type": "Ranger", "x": 136.0, "y": 128.0, "hp": 36, "enabled": True}],
            buildings={"TentHouse": [{"id": 801, "type": "TentHouse", "x": 138.0, "y": 128.0, "hp": 42, "enabled": True}]},
        )
        nm.step({"visibleEnemies": [[0, 139.2, 128.0, 1, 1.0, 9003]], "explored32": exp_full.ravel().tolist()}, parsed_tent1, now_t=31.0)
        holstered_79 = [a for t, a in self.calls if t == "move_units" and 79 in (a.get("ids") or [])]
        self.assertEqual(len(holstered_79), 0, "Defender next to a bitten Tent must never holster weapon via move_units!")

        # 4. Post-skirmish clumped idle Rangers (`HoldFire`) with a blind civil sector (`_sector_last_watched_t` stale)
        # must execute cleanly without ndarray `.get` crash!
        self.calls.clear()
        parsed_clump = _make_parsed(
            units_r=[
                {"id": 81, "type": "Ranger", "x": 128.0, "y": 143.0, "hp": 60, "enabled": True},
                {"id": 82, "type": "Ranger", "x": 129.5, "y": 143.0, "hp": 60, "enabled": True},
            ],
            buildings={
                "TentHouse": [
                    {"id": 901, "type": "TentHouse", "x": 128.0, "y": 140.0, "hp": 60, "enabled": True},
                    {"id": 902, "type": "TentHouse", "x": 128.0, "y": 114.0, "hp": 60, "enabled": True},
                ]
            },
        )
        nm.step({"visibleEnemies": [], "explored32": exp_full.ravel().tolist()}, parsed_clump, now_t=50.0)

        # 5. Geometric peacetime sector-sentry reservation (`live_run89b` 12-Ranger regression):
        # Even when the lone East/SE Ranger (`id=112`) is LAST in entity-ID list order while 11 newly trained
        # Rangers (`id=101..111`) sit clumped on North/West, `get_macro_squad(parsed, "garrison", wave_imminent=False)`
        # MUST reserve `id=112` on the un-towered East sector instead of slicing `rangers[4:]` by entity list index!
        rangers_12 = [
            {"id": 100 + k, "type": "Ranger", "x": 128.0 - (k % 3), "y": 116.0 - (k // 3), "hp": 60, "enabled": True}
            for k in range(1, 10)
        ] + [
            {"id": 110, "type": "Ranger", "x": 116.0, "y": 128.0, "hp": 60, "enabled": True},  # West sentry
            {"id": 111, "type": "Ranger", "x": 128.0, "y": 140.0, "hp": 60, "enabled": True},  # South sentry
            {"id": 112, "type": "Ranger", "x": 141.0, "y": 128.0, "hp": 60, "enabled": True},  # Sole East Tent sentry (LAST in list!)
        ]
        parsed_12 = _make_parsed(
            units_r=rangers_12,
            buildings={"TentHouse": [{"id": 950, "type": "TentHouse", "x": 139.0, "y": 128.0, "hp": 60, "enabled": True}]},
        )
        sentries_12 = nm.get_peacetime_sector_sentry_ids(parsed_12)
        self.assertIn(112, sentries_12, "Sole East Tent-sector Ranger must be geometrically reserved regardless of list index!")
        self.assertIn(110, sentries_12)
        self.assertIn(111, sentries_12)
        gar_squad = nm.get_macro_squad(parsed_12, "garrison", wave_imminent=False)
        gar_ids = {int(u["id"]) for u in gar_squad}
        self.assertNotIn(112, gar_ids, "Peacetime garrison must NEVER strip the sole East Tent-sector Ranger!")
        self.assertGreaterEqual(len(gar_ids), 7)

        # 6. Solid player buildings in 8-ray passability + stuck-in-melee anti-holster (`live_run89a` FA21 regression):
        solid_obs = nm._build_solid_bldg_obstacles(
            _make_parsed(buildings={"HunterCottage": [{"id": 960, "type": "HunterCottage", "x": 113.3, "y": 146.6, "hp": 160, "enabled": True}]})
        )
        rays_b = nm._compute_8ray_passability_live(
            np.array([[113.3, 141.1]], dtype=np.float32),
            explored32=exp_full,
            watch_circles=np.array([[113.3, 141.1, 20.0]], dtype=np.float32),
            use_gray_fog=True,
            solid_b_obs=solid_obs,
        )[0]
        # Dir 2 (+Y South at +5.5c = 146.6) hits solid HunterCottage -> passability < 0.70, while Dir 0 (+X East) == 1.0!
        self.assertLess(float(rays_b[2]), 0.70, f"Ray passing through solid HunterCottage must be < 0.70, got {rays_b[2]}")
        self.assertAlmostEqual(float(rays_b[0]), 1.0, places=2)

        # 7. Redundant-clump under-construction escort (`live_run90b`) & safe-standoff wounded anti-holster (`live_run90a`):
        self.calls.clear()
        parsed_wip = _make_parsed(
            units_r=[
                {"id": 201, "type": "Ranger", "x": 128.0, "y": 141.0, "hp": 60, "enabled": True},
                {"id": 202, "type": "Ranger", "x": 129.5, "y": 141.0, "hp": 60, "enabled": True},  # stacked <=6.5c
                {"id": 203, "type": "Ranger", "x": 116.0, "y": 128.0, "hp": 60, "enabled": True},  # lone West sentry
            ],
            buildings={
                "HunterCottage": [
                    {"id": 970, "type": "HunterCottage", "x": 144.5, "y": 128.0, "hp": 35, "enabled": False}
                ]
            },
        )
        nm.step({"visibleEnemies": [], "explored32": exp_full.ravel().tolist()}, parsed_wip, now_t=60.0)
        esc_atks = [
            a for t, a in self.calls
            if t == "issue_command" and a.get("commandName") == "ZX.Commands.Attack" and float(a.get("x", 0.0)) > 132.0
        ]
        self.assertEqual(len(esc_atks), 1, f"Exactly 1 stacked Ranger must peel East to escort WIP HunterCottage, got {esc_atks}")
        self.assertNotIn(203, esc_atks[0]["ids"], "Lone West sentry must NEVER be peeled off its sector!")

        self.calls.clear()
        parsed_safe_w = _make_parsed(
            units_r=[{"id": 205, "type": "Ranger", "x": 140.5, "y": 128.0, "hp": 30, "enabled": True}],
            buildings={"TentHouse": [{"id": 975, "type": "TentHouse", "x": 145.0, "y": 128.0, "hp": 45, "enabled": True}]},
        )
        # Moderately wounded Ranger (`hp=30/60=50% >= 35%`) with Runner chewing Tent at (145.7, 128.0) -> d=5.2c (>4.6c):
        # safe bow standoff, must shoot tent-biter instead of holstering!
        nm.step({"visibleEnemies": [[1, 145.7, 128.0, 1, 1.0, 9010]], "explored32": exp_full.ravel().tolist()}, parsed_safe_w, now_t=70.0)
        holstered_205 = [a for t, a in self.calls if t == "move_units" and 205 in (a.get("ids") or [])]
        self.assertEqual(len(holstered_205), 0, "50%-HP Ranger at safe 5.2c standoff must shoot tent-biter, never holster!")

        # 8. `PtrBldg` channel-4 (`b_uatk`) calm early Soldier goalkeeper clamp (`live_run90g` regression):
        # When `SoldierRegular` (`id=301`, `n_u <= 6`, `rangers >= 2`) selects `ACT_GUARD_BLDG_1` on an intact
        # (`hp=60/60 => ch3=1.0`, `uatk=0.0 => ch4=0.0`) outer TentHouse at `(151, 129)`, it MUST stay on the inner
        # goalkeeper ring (`r <= 6.8` from CC `(128, 128)`) via silent `move_units`, NEVER `Attack` to `x >= 145`!
        from tab_ai_prep.micro_sandbox import ACT_GUARD_BLDG_0, NUM_MICRO_ACTIONS

        class _ForceGuardSlot1Sess:
            def run(self, _outs, feed):
                n = feed["self_feat"].shape[0]
                lg = np.full((n, NUM_MICRO_ACTIONS), -10.0, dtype=np.float32)
                lg[:, ACT_GUARD_BLDG_0 + 1] = 8.0
                return [lg]

        orig_sess = nm.sess
        try:
            nm.sess = _ForceGuardSlot1Sess()
            self.calls.clear()
            parsed_sol_gk = _make_parsed(
                units_r=[
                    {"id": 302, "type": "Ranger", "x": 145.0, "y": 128.0, "hp": 60, "enabled": True},
                    {"id": 303, "type": "Ranger", "x": 114.0, "y": 128.0, "hp": 60, "enabled": True},
                ],
                units_so=[{"id": 301, "type": "SoldierRegular", "x": 128.0, "y": 128.0, "hp": 120, "enabled": True}],
                buildings={"TentHouse": [{"id": 980, "type": "TentHouse", "x": 151.0, "y": 129.0, "hp": 60, "enabled": True}]},
            )
            nm.step({"visibleEnemies": [], "explored32": exp_full.ravel().tolist()}, parsed_sol_gk, now_t=80.0)
            sol_outer_atk = [
                a for t, a in self.calls
                if t == "issue_command" and a.get("commandName") == "ZX.Commands.Attack" and 301 in (a.get("ids") or [])
            ]
            self.assertEqual(len(sol_outer_atk), 0, f"Calm early Soldier PtrBldg must NEVER dispatch loud outer Attack, got {sol_outer_atk}")
            sol_moves = [a for t, a in self.calls if t == "move_units" and 301 in (a.get("ids") or [])]
            self.assertEqual(len(sol_moves), 1)
            d_sol_cc = np.hypot(float(sol_moves[0]["x"]) - 128.0, float(sol_moves[0]["y"]) - 128.0)
            self.assertLessEqual(float(d_sol_cc), 7.2, f"Calm early Soldier goalkeeper must stay within r<=7.2 of CC, got {d_sol_cc}")

            # 9. `PtrBldg` inner-bitten-building intercept (`live_run90l` D08H18 regression):
            # When an East sector contains BOTH a calm outer Tesla at `(146.0, 128.0)` (`d_cc=18`) AND an inner
            # bitten HunterCottage at `(139.0, 126.5)` (`d_cc=11.1`) being chewed by a Walker at `(139.3, 126.4)`,
            # `_select_top_buildings` MUST anchor that sector slot on `(139.0, 126.5)` and `PtrBldg` MUST intercept
            # the biter near `(139.3, 126.4)` instead of marching outward to `x >= 148`!
            self.calls.clear()
            parsed_bitten_in = _make_parsed(
                units_r=[{"id": 310, "type": "Ranger", "x": 145.5, "y": 127.5, "hp": 60, "enabled": True}],
                buildings={
                    "EnergyWoodTower": [{"id": 991, "type": "EnergyWoodTower", "x": 146.0, "y": 128.0, "hp": 150, "enabled": True}],
                    "HunterCottage": [{"id": 992, "type": "HunterCottage", "x": 139.0, "y": 126.5, "hp": 120, "enabled": True}],
                },
            )
            nm.bldg_under_atk_map[992] = 1.0
            # Find which sector slot `992` falls into and force `PtrBldg` on that slot:
            feed_b9, _, b_pos_9, _ = nm._build_tensors(
                parsed_bitten_in["units"]["Ranger"],
                [(139.3, 126.4, 0, 1, 1.0, 9901)],
                parsed_bitten_in,
                0.25,
                now_t=90.0,
                explored32=exp_full,
            )
            slot_9 = int(np.argmax(feed_b9["bldg_tokens"][0, :, 4]))
            self.assertGreaterEqual(slot_9, 1)
            self.assertAlmostEqual(float(b_pos_9[slot_9, 0]), 139.0, places=1)

            class _ForceGuardSlot9Sess:
                def run(self, _outs, feed):
                    n = feed["self_feat"].shape[0]
                    lg = np.full((n, NUM_MICRO_ACTIONS), -10.0, dtype=np.float32)
                    lg[:, ACT_GUARD_BLDG_0 + slot_9] = 8.0
                    return [lg]

            nm.sess = _ForceGuardSlot9Sess()
            nm.step({"visibleEnemies": [[0, 139.3, 126.4, 1, 1.0, 9901]], "explored32": exp_full.ravel().tolist()}, parsed_bitten_in, now_t=91.0)
            atk_9 = [a for t, a in self.calls if t == "issue_command" and a.get("commandName") == "ZX.Commands.Attack" and 310 in (a.get("ids") or [])]
            self.assertEqual(len(atk_9), 1)
            self.assertLess(float(atk_9[0]["x"]), 142.0, f"PtrBldg on bitten inner building must intercept inward biter (<142), got {atk_9[0]}")
        finally:
            nm.sess = orig_sess

    def test_live_bridge_wave_combat_latch_and_sequential_econ_tech(self) -> None:
        import sys
        from pathlib import Path

        scripts_dir = str(Path(__file__).resolve().parents[1] / "scripts")
        if scripts_dir not in sys.path:
            sys.path.insert(0, scripts_dir)
        from run_live_ai_match import ECON_TECH_ORDER, LiveOnnxAiController

        dummy = object.__new__(LiveOnnxAiController)
        dummy.home_xy = (128.0, 128.0)
        dummy.wave_hours = [250.0, 442.0]
        dummy._prev_wave_active = False
        dummy._last_hrs_to_wave = 240.0
        dummy._last_wave_active = False
        dummy._active_wave_linger_until_h = -100.0
        dummy._latched_wave_spawn_h = -100.0
        dummy._latched_wave_ang = None
        dummy._latched_wave_all_dir = False
        dummy.last_wall_chk_h = {}
        dummy.failed_act_cooldown_h = {}

        # 1. Strict sequential prerequisite guard on `_pick_tech_cmd`:
        # When Gold = 364G (TechFarms=400G cannot execute yet, while TechWoodHouse=350G CAN execute),
        # `_pick_tech_cmd` MUST NOT skip unresearched TechFarms to buy TechWoodHouse out of order!
        tech_cmds_364 = [
            {"cmdName": "ZX.Commands.TechFarms", "buildingId": "10", "canExecute": False, "costGold": 400},
            {"cmdName": "ZX.Commands.TechWoodHouse", "buildingId": "10", "canExecute": True, "costGold": 350},
        ]
        self.assertIsNone(
            dummy._pick_tech_cmd(tech_cmds_364, ECON_TECH_ORDER, exec_techs=set()),
            "Must NOT skip unresearched 400G TechFarms at 364G to buy 350G TechWoodHouse out of order!",
        )
        # Once TechFarms is in `executedTechs` (researched!), TechWoodHouse immediately unlocks:
        picked_cot = dummy._pick_tech_cmd(
            tech_cmds_364, ECON_TECH_ORDER, exec_techs={"ZX.Commands.TechFarms"}
        )
        self.assertIsNotNone(picked_cot)
        self.assertEqual(picked_cot["cmdName"], "ZX.Commands.TechWoodHouse")

        # 2. UI-honest post-spawn wave combat latch (`live_run90k` mid-wave Scout_Frontier regression):
        # At h=244 (6h countdown, East announcedVec=[1, 0]): wave is active and latched for spawn at h=250.
        obs_cd = {"waveAlert": {"countdownActive": True, "countdownHoursLeft": 6.0, "announcedVec": [1.0, 0.0], "nextSwarmDay": 18}}
        hrs1, act1, ang1, _, _ = dummy._refresh_wave_alert(obs_cd, 244.0)
        self.assertTrue(act1)
        self.assertAlmostEqual(hrs1, 6.0, places=2)
        self.assertAlmostEqual(float(ang1), 0.0, places=2)

        # At h=266 (16h after spawn: countdown & skull icon BOTH gone, `nextSwarmDay=18`, 12 wave zombies attacking perimeter):
        # `_refresh_wave_alert` MUST keep `wave_active_now=True, hrs_to_wave=0.0, wave_ang_est=0.0`!
        vis_wave_12 = [[1, 146.0, 128.0 + (i % 5), 1, 1.0, 8000 + i] for i in range(12)]
        obs_fight = {"waveAlert": {"countdownActive": False, "minimapSkulls": [], "nextSwarmDay": 18}, "visibleEnemies": vis_wave_12}
        hrs2, act2, ang2, _, _ = dummy._refresh_wave_alert(obs_fight, 266.0)
        self.assertTrue(act2, "Wave must stay active while post-spawn swarm is still fighting at the perimeter!")
        self.assertEqual(hrs2, 0.0)
        self.assertAlmostEqual(float(ang2), 0.0, places=2)

        # At h=268 once the wave is wiped out (`vis_near_w == 1 < 5`): peacetime resumes cleanly (`hrs_to_wave = 18*24 - 268 = 164`)!
        obs_cleared = {"waveAlert": {"countdownActive": False, "minimapSkulls": [], "nextSwarmDay": 18}, "visibleEnemies": [[0, 152.0, 128.0, 1, 1.0, 8099]]}
        hrs3, act3, _, _, _ = dummy._refresh_wave_alert(obs_cleared, 268.0)
        self.assertFalse(act3, "Once post-spawn wave enemies drop < 5 after +12h, peacetime must resume!")
        self.assertAlmostEqual(hrs3, 164.0, places=2)

        # 3. `ACT_SCOUT_FRONTIER(home_reg)` MUST preserve peacetime sector sentries (`live_run91f/g` regression):
        import tempfile
        from tab_ai_prep.live_neural_micro import GOAL_CLEAR_PUSH, NeuralTacticalMicro
        from tab_ai_prep.micro_policy import TacticalMicroPolicyNet, export_micro_onnx
        from tab_ai_prep.surrogate_env import ACT_SCOUT_FRONTIER

        angles_4 = [0.0, 0.5 * math.pi, math.pi, -0.5 * math.pi]
        cv4, ce4, cs4 = _make_choke_arrays(self.home_xy, angles_4, dist=26.0)
        with tempfile.TemporaryDirectory() as td:
            op = Path(td) / "micro_v4_9_scout_home.onnx"
            export_micro_onnx(TacticalMicroPolicyNet().eval(), op)
            nm_sc = NeuralTacticalMicro(op, self.home_xy, 0, 256, cv4, ce4, cs4, self.recorder)
            # 4 sectors with exposed tents/fishermen, guarded by 4 Rangers (zero surplus!)
            tents_4 = [
                {
                    "id": 4100 + i,
                    "type": "TentHouse",
                    "x": 128.0 + 11.0 * math.cos(a),
                    "y": 128.0 + 11.0 * math.sin(a),
                    "hp": 60,
                    "enabled": True,
                }
                for i, a in enumerate(angles_4)
            ]
            rangers_4 = [
                {
                    "id": 510 + i,
                    "type": "Ranger",
                    "x": 128.0 + 13.0 * math.cos(a),
                    "y": 128.0 + 13.0 * math.sin(a),
                    "hp": 60,
                    "enabled": True,
                }
                for i, a in enumerate(angles_4)
            ]
            parsed_4 = _make_parsed(units_r=rangers_4, buildings={"TentHouse": tents_4})
            dummy.home_reg = 0
            dummy.reg_cent = np.full((36, 2), 128.0, dtype=np.float32)
            dummy.micro = nm_sc
            dummy.last_scout_reg = -1
            dummy.last_scout_h = -100.0
            dummy.last_scout_reg_h = {}
            # Priority vein sits at NE (45 deg, 22c from CC -> >8c from both E and N Rangers):
            # Must NOT strip any of the 4 sole sector sentries!
            dummy._find_priority_unpowered_veins = lambda obs, p, e32, g32: [(128.0 + 15.5, 128.0 + 15.5)]
            ok_strip = dummy.execute_action(
                ACT_SCOUT_FRONTIER,
                0,
                {"visibleEnemies": [], "colonyDay": 4, "colonyHour": 0},
                parsed_4,
                {"_exp32": np.ones((32, 32), dtype=np.float32), "_eng32": np.zeros((32, 32), dtype=np.float32)},
            )
            self.assertFalse(ok_strip, "Scout_Frontier(home_reg) with 0 surplus Rangers must NOT yank a cross-sector sentry!")
            self.assertEqual(len(nm_sc.unit_goals), 0)

            # Add a 5th surplus Ranger (#514): now ONLY the surplus Ranger (#514) receives GOAL_CLEAR_PUSH!
            rangers_5 = rangers_4 + [{"id": 514, "type": "Ranger", "x": 134.0, "y": 134.0, "hp": 60, "enabled": True}]
            parsed_5_sc = _make_parsed(units_r=rangers_5, buildings={"TentHouse": tents_4})
            sentry_4_ids = set(nm_sc.get_peacetime_sector_sentry_ids(parsed_5_sc))
            self.assertEqual(len(sentry_4_ids), 4)
            ok_surplus = dummy.execute_action(
                ACT_SCOUT_FRONTIER,
                0,
                {"visibleEnemies": [], "colonyDay": 4, "colonyHour": 0},
                parsed_5_sc,
                {"_exp32": np.ones((32, 32), dtype=np.float32), "_eng32": np.zeros((32, 32), dtype=np.float32)},
            )
            self.assertTrue(ok_surplus)
            pushed_ids = {uid for uid, g in nm_sc.unit_goals.items() if g[0] == GOAL_CLEAR_PUSH}
            self.assertEqual(len(pushed_ids), 1)
            self.assertTrue(pushed_ids.isdisjoint(sentry_4_ids), f"Pushed {pushed_ids} must NOT include sector sentries {sentry_4_ids}!")

            # 4. Peacetime urgent breach recall & anti-tangential outer-wall holstered kite (`live_run91h` regression):
            from tab_ai_prep.micro_sandbox import ACT_MOVE_0, GOAL_GARRISON_CHOKE

            nm_sc.set_unit_goals([514], GOAL_GARRISON_CHOKE, 118.0, 152.0, urgency=0.70, duration_s=28.0)
            self.assertEqual(len(nm_sc.unit_goals), 1)
            # Step 1 initializes `prev_bldg_hp`; Step 2 drops Tent #4100 HP (60 -> 45) with a Runner at (138.6, 128.0)
            # and a wounded Ranger (#510, hp=14, standing OUTSIDE at x=142.7, y=124.0 while policy outputs South +Y)!
            nm_sc.step({"visibleEnemies": [[1, 138.6, 128.0, 1, 1.0, 9501]]}, parsed_5_sc, now_t=10.0)
            self.assertEqual(len(nm_sc.unit_goals), 1)
            tents_4_hit = [dict(t_b, hp=(45 if i == 0 else 60)) for i, t_b in enumerate(tents_4)]
            rangers_5_hit = [
                ({"id": 510, "type": "Ranger", "x": 142.7, "y": 124.0, "hp": 14, "enabled": True} if i == 0 else r_u)
                for i, r_u in enumerate(rangers_5)
            ]
            parsed_5_hit = _make_parsed(units_r=rangers_5_hit, buildings={"TentHouse": tents_4_hit})

            class _ForceSouthMoveSess:
                def run(self, _out, feed):
                    n = feed["self_feat"].shape[0]
                    lg = np.full((n, 37), -10.0, dtype=np.float32)
                    lg[:, ACT_MOVE_0 + 2] = 20.0  # Dir 2 = (0, +1) tangential South along outer wall!
                    return [lg]

            orig_s = nm_sc.sess
            nm_sc.sess = _ForceSouthMoveSess()
            self.calls.clear()
            try:
                nm_sc.step({"visibleEnemies": [[1, 138.6, 128.0, 1, 1.0, 9501]]}, parsed_5_hit, now_t=11.0)
                self.assertEqual(
                    len(nm_sc.unit_goals),
                    0,
                    "Peacetime TentHouse hit MUST immediately release peacetime GOAL_GARRISON_CHOKE / GOAL_CLEAR_PUSH locks!",
                )
                outer_holstered = [
                    a for t_c, a in self.calls
                    if t_c == "move_units" and 510 in (a.get("ids") or []) and float(a.get("x", 0.0)) >= 141.5
                ]
                self.assertEqual(
                    len(outer_holstered),
                    0,
                    f"Wounded Ranger at x=142.7 outside Tent x=139 must NEVER slide holstered along x>=141.5, got {outer_holstered}",
                )

                # 5. Unholster-on-PtrEnemy (`live_run91i` regression): a 47%-HP Ranger (`hp=28/60 < 55%`) that previously
                # took a `MoveKitePure` step (`prev_goal=("move", ...)`) and now picks `PtrEnemy` on an in-range Walker
                # at `d=4.1c` MUST immediately dispatch `ZX.Commands.Stop` instead of staying stuck on holstered `"move"`!
                from tab_ai_prep.micro_sandbox import ACT_ENGAGE_ENEMY_0

                class _ForcePtrEnemy0Sess:
                    def run(self, _out, feed):
                        n = feed["self_feat"].shape[0]
                        lg = np.full((n, 37), -10.0, dtype=np.float32)
                        lg[:, ACT_ENGAGE_ENEMY_0] = 20.0
                        return [lg]

                nm_sc.sess = _ForcePtrEnemy0Sess()
                nm_sc._record_unit_cmds([510], "move", 136.0, 128.0, 11.85)
                self.calls.clear()
                parsed_47hp = _make_parsed(
                    units_r=[{"id": 510, "type": "Ranger", "x": 138.0, "y": 128.0, "hp": 28, "enabled": True}],
                    buildings={"TentHouse": [tents_4[0]]},
                )
                nm_sc.step({"visibleEnemies": [[0, 142.1, 128.0, 1, 1.0, 9502]]}, parsed_47hp, now_t=12.0)
                stops_510 = [
                    a for t_c, a in self.calls
                    if t_c == "issue_command" and a.get("commandName") == "ZX.Commands.Stop" and 510 in (a.get("ids") or [])
                ]
                self.assertEqual(
                    len(stops_510),
                    1,
                    f"47%-HP Ranger choosing PtrEnemy at d=4.1c after MoveKitePure MUST dispatch Stop to unholster! calls={self.calls}",
                )

                # 6. Closest-Ranger building-intruder peel (`live_run91j` regression):
                # When `all_units[0]` is a West Ranger (#501 at x=112, 39c away) and `all_units[1]` is an East Ranger
                # (#502 at x=151.4, y=120.7, 9.2c away, distracted by an outer forest Walker at y=116, e_min_b=14.5c),
                # a Sawmill-biter at (151.5, 129.7) MUST peel the EAST Ranger (#502) and NEVER yank West Ranger (#501)!
                self.calls.clear()
                parsed_peel = _make_parsed(
                    units_r=[
                        {"id": 501, "type": "Ranger", "x": 112.0, "y": 128.0, "hp": 60, "enabled": True},
                        {"id": 502, "type": "Ranger", "x": 151.4, "y": 120.7, "hp": 60, "enabled": True},
                    ],
                    buildings={"Sawmill": [{"id": 7001, "type": "Sawmill", "x": 150.0, "y": 130.0, "hp": 200, "enabled": True}]},
                )
                nm_sc.step(
                    {
                        "visibleEnemies": [
                            [0, 151.4, 116.0, 1, 1.0, 9601],  # outer forest sleeper 4.7c North of East Ranger
                            [0, 151.5, 129.7, 1, 1.0, 9602],  # Sawmill-biter 1.5c from Sawmill, 9.0c South of East Ranger
                        ]
                    },
                    parsed_peel,
                    now_t=25.0,
                )
                peel_502 = [
                    a for t_c, a in self.calls
                    if t_c == "issue_command" and a.get("commandName") == "ZX.Commands.Attack" and 502 in (a.get("ids") or []) and float(a.get("y", 0.0)) > 123.0
                ]
                yank_501 = [
                    a for t_c, a in self.calls
                    if t_c == "issue_command" and a.get("commandName") == "ZX.Commands.Attack" and 501 in (a.get("ids") or []) and float(a.get("x", 0.0)) > 116.0
                ]
                self.assertEqual(len(peel_502), 1, f"East Ranger #502 (9c away) MUST peel South toward Sawmill-biter! calls={self.calls}")
                self.assertEqual(len(yank_501), 0, f"West Ranger #501 (39c away) MUST NOT be yanked by entity-ID order! calls={self.calls}")
            finally:
                nm_sc.sess = orig_s

    def test_v5_exact_atomic_commands_moveto_and_focus_entity_id(self) -> None:
        """Verifies Micro v5 exact 1:1 atomic commands: sandbox decoy-bypass FocusEnemy & live targetEntityId + dedup + pure MoveTo."""
        import tempfile
        import torch
        from tab_ai_prep.live_neural_micro import NeuralTacticalMicro
        from tab_ai_prep.micro_policy import TacticalMicroPolicyNet, export_micro_onnx
        from tab_ai_prep.micro_sandbox import (
            ACT_ATTACK_NEAREST,
            ACT_ENGAGE_ENEMY_0,
            ACT_HOLD_FIRE,
            ACT_MOVE_0,
            BatchMicroSandbox,
            U_MAX,
        )

        # 1. Sandbox physics (`exact_atomic_cmds=True`): FocusEnemy walks past closer decoy Walker to reach target Runner
        env = BatchMicroSandbox(batch_size=1, device="cpu", seed=123, exact_atomic_cmds=True)
        env.reset()
        env.u_alive[:] = False
        env.u_alive[0, 0] = True
        env.u_type[0, 0] = 0  # Ranger (range=6.0, spd=4.0 -> 1.0c/step)
        env.u_pos[0, 0] = torch.tensor([44.0, 40.0])
        env.u_hp[0, 0] = 60.0
        env.u_max_hp[0, 0] = 60.0
        env.u_cd[:] = 0.0
        env.u_windup[:] = 0.0
        env.b_alive[:, 1:] = False
        env.e_alive[:] = False
        env.e_delay_steps[:] = 0
        # Enemy 0: Decoy Walker 3.5c West (inside 0.85 * range!)
        # Enemy 1: Target Runner 7.5c East (inside 8.0c vision, outside 6.0c range!)
        env.e_alive[0, 0] = True
        env.e_type[0, 0] = 0
        env.e_pos[0, 0] = torch.tensor([40.5, 40.0])
        env.e_hp[0, 0] = 35.0
        env.e_max_hp[0, 0] = 35.0
        env.e_awake[0, 0] = True
        env.e_alive[0, 1] = True
        env.e_type[0, 1] = 1
        env.e_pos[0, 1] = torch.tensor([51.5, 40.0])
        env.e_hp[0, 1] = 45.0
        env.e_max_hp[0, 1] = 45.0
        env.e_awake[0, 1] = True
        env.e_explored[0, :2] = True
        env.e_last_seen_pos[0, :2] = env.e_pos[0, :2]
        _obs = env.get_obs()
        # Find which slot points to Enemy 1 (Runner East at x=48.5)
        slot_e1 = int(torch.nonzero(env._last_top_ei[0, 0] == 1, as_tuple=False)[0].item())
        acts = torch.full((1, U_MAX), ACT_HOLD_FIRE, dtype=torch.long)
        acts[0, 0] = ACT_ENGAGE_ENEMY_0 + slot_e1
        x_before = float(env.u_pos[0, 0, 0].item())
        env.step(acts)
        x_after = float(env.u_pos[0, 0, 0].item())
        self.assertGreater(
            x_after,
            x_before + 0.5,
            f"v5 FocusEnemy MUST walk East past 3.5c decoy Walker toward 8.5c targeted Runner! x: {x_before} -> {x_after}",
        )

        # 2. Live 1:1 Atomic Forwarder (`v5_mode=True`): exact `targetEntityId`, dedup skip, and pure `move_units`!
        angles_4 = [0.0, 0.5 * math.pi, math.pi, -0.5 * math.pi]
        cv4, ce4, cs4 = _make_choke_arrays(self.home_xy, angles_4, dist=26.0)
        with tempfile.TemporaryDirectory() as td:
            op = Path(td) / "tab_exp_micro_v5_0.onnx"
            export_micro_onnx(TacticalMicroPolicyNet().eval(), op)
            nm5 = NeuralTacticalMicro(op, self.home_xy, 0, 256, cv4, ce4, cs4, self.recorder)
            self.assertTrue(nm5.v5_mode)
            parsed_1 = _make_parsed(
                units_r=[{"id": 601, "type": "Ranger", "x": 136.0, "y": 128.0, "hp": 60, "enabled": True}],
                buildings={"TentHouse": [{"id": 7100, "type": "TentHouse", "x": 135.0, "y": 128.0, "hp": 60, "enabled": True}]},
            )
            obs_e = {
                "visibleEnemies": [
                    [0, 133.0, 128.0, 1, 100.0, "990001"],  # Closer decoy Walker West
                    [1, 143.0, 128.0, 1, 100.0, "998877"],  # Target Runner East
                ]
            }

            class _SeqV5Sess:
                def __init__(self) -> None:
                    self.forced_act = ACT_ENGAGE_ENEMY_0 + 1

                def run(self, _out, feed):
                    n = feed["self_feat"].shape[0]
                    lg = np.full((n, 37), -10.0, dtype=np.float32)
                    lg[:, self.forced_act] = 20.0
                    return [lg]

            seq_s = _SeqV5Sess()
            nm5.sess = seq_s

            # Tick 1: FocusEnemy on slot 1 (enemy_id 998877) -> dispatches `ZX.Commands.Attack` with `targetEntityId=998877`
            self.calls.clear()
            nm5.step(obs_e, parsed_1, now_t=10.0)
            focus_calls = [
                a for t_c, a in self.calls
                if t_c == "issue_command" and a.get("commandName") == "ZX.Commands.Attack" and str(a.get("targetEntityId")) == "998877"
            ]
            self.assertEqual(len(focus_calls), 1, f"v5 FocusEnemy MUST pass exact targetEntityId=998877! calls={self.calls}")

            # Tick 2 (+0.3s): Same FocusEnemy target -> ZERO duplicate RPC (preserves bow/sniper windup!)
            self.calls.clear()
            nm5.step(obs_e, parsed_1, now_t=10.3)
            self.assertEqual(len(self.calls), 0, f"Repeating same FocusEnemy targetEntityId MUST dedup with 0 calls! calls={self.calls}")

            # Tick 3 (+0.6s): MoveToDir (dir=4 West) -> pure `move_units`, clears focus lock!
            seq_s.forced_act = ACT_MOVE_0 + 4
            self.calls.clear()
            nm5.step(obs_e, parsed_1, now_t=10.6)
            mov_calls = [a for t_c, a in self.calls if t_c == "move_units" and 601 in (a.get("ids") or [])]
            self.assertEqual(len(mov_calls), 1, f"v5 MoveToDir MUST dispatch pure move_units! calls={self.calls}")
            self.assertNotIn(601, nm5._unit_focus_tgt)

            # Tick 4 (+1.0s): Re-selecting FocusEnemy 998877 cleanly re-locks!
            seq_s.forced_act = ACT_ENGAGE_ENEMY_0 + 1
            self.calls.clear()
            nm5.step(obs_e, parsed_1, now_t=11.0)
            focus_calls2 = [
                a for t_c, a in self.calls
                if t_c == "issue_command" and a.get("commandName") == "ZX.Commands.Attack" and str(a.get("targetEntityId")) == "998877"
            ]
            self.assertEqual(len(focus_calls2), 1, f"After MoveToDir, FocusEnemy MUST cleanly re-issue targetEntityId=998877! calls={self.calls}")

            # Tick 5 (+1.4s): StopHold after FocusEnemy -> emits `ZX.Commands.Stop` once to return to native 30Hz free-fire!
            seq_s.forced_act = ACT_HOLD_FIRE
            self.calls.clear()
            nm5.step(obs_e, parsed_1, now_t=11.4)
            stop_calls = [a for t_c, a in self.calls if t_c == "issue_command" and a.get("commandName") == "ZX.Commands.Stop"]
            self.assertEqual(len(stop_calls), 1, f"StopHold after FocusEnemy MUST emit ZX.Commands.Stop once! calls={self.calls}")

            # Tick 6 (+1.8s): Repeated StopHold -> 0 RPCs (preserves native free-fire windup!)
            self.calls.clear()
            nm5.step(obs_e, parsed_1, now_t=11.8)
            self.assertEqual(len(self.calls), 0, f"Repeated StopHold MUST emit 0 RPCs! calls={self.calls}")

            # Tick 7 (+2.2s): SetStrongest -> emits `ZX.Commands.SetTargetPriorityStrongest` once, then masks no-op repeat!
            from tab_ai_prep.micro_sandbox import ACT_SET_STRONGEST
            seq_s.forced_act = ACT_SET_STRONGEST
            self.calls.clear()
            nm5.step(obs_e, parsed_1, now_t=12.2)
            prio_calls = [
                a for t_c, a in self.calls
                if t_c == "issue_command" and a.get("commandName") == "ZX.Commands.SetTargetPriorityStrongest"
            ]
            self.assertEqual(len(prio_calls), 1, f"v5 SetStrongest MUST emit SetTargetPriorityStrongest! calls={self.calls}")

            # Tick 8 (+2.6s): AttackMove while watched enemy is ALREADY in range (d=3.0c) & unit is already in `"hold"` ->
            # exact 1:1 `micro_sandbox.py:1880` stand-and-fire parity: 0 RPCs (no outward walk into melee / no windup cancel)!
            seq_s.forced_act = ACT_ATTACK_NEAREST
            self.calls.clear()
            nm5.step(obs_e, parsed_1, now_t=12.6)
            self.assertEqual(len(self.calls), 0, f"In-range AttackMove while already holding MUST stay 0 RPCs! calls={self.calls}")

            # Tick 9 (+3.0s): AttackMove toward an awake enemy OUTSIDE range (d=9.0c) -> emits ground `ZX.Commands.Attack`
            # WITHOUT `targetEntityId`, advancing only to standoff firing range (NEVER walking onto zombie's tile)!
            nm5.step({"visibleEnemies": [[1, 146.2, 128.0, 1, 100.0, "998878"]]}, parsed_1, now_t=12.8)
            obs_far = {"visibleEnemies": [[1, 145.0, 128.0, 1, 100.0, "998878"]]}
            self.calls.clear()
            nm5.step(obs_far, parsed_1, now_t=13.0)
            am_calls = [
                a for t_c, a in self.calls
                if t_c == "issue_command" and a.get("commandName") == "ZX.Commands.Attack" and "targetEntityId" not in a
            ]
            self.assertEqual(len(am_calls), 1, f"Out-of-range AttackMove MUST emit ground ZX.Commands.Attack without targetEntityId! calls={self.calls}")
            self.assertLess(float(am_calls[0]["x"]), 142.5, f"AttackMove advance MUST stop at standoff firing range, got x={am_calls[0]['x']}")

            # Tick 10 (+3.4s): Gray-fog ghost (`is_watched=0`) MUST NOT be targetable by v5 FocusEnemy (`live_run108b` regression)!
            seq_s.forced_act = ACT_ENGAGE_ENEMY_0
            obs_gray = {"visibleEnemies": [[2, 146.0, 128.0, 0, 100.0, "998879"]]}
            self.calls.clear()
            nm5.step(obs_gray, parsed_1, now_t=13.4)
            gray_focus = [
                a for t_c, a in self.calls
                if t_c == "issue_command" and str(a.get("targetEntityId", "")) == "998879"
            ]
            self.assertEqual(len(gray_focus), 0, f"v5 FocusEnemy MUST NEVER entity-lock invisible is_watched=0 gray-fog enemy! calls={self.calls}")

    def test_v6_watched_target_lock_channels_and_fog_honesty(self) -> None:
        """Verifies Micro v6 14-dim enemy tokens (`ch12=targeting_me`, `ch13=targeting_bldg`) in sandbox & live bridge."""
        import tempfile
        import torch
        from tab_ai_prep.live_neural_micro import NeuralTacticalMicro
        from tab_ai_prep.micro_policy import TacticalMicroPolicyNet, export_micro_onnx
        from tab_ai_prep.micro_sandbox import BatchMicroSandbox, ENEMY_FEAT_DIM

        self.assertEqual(ENEMY_FEAT_DIM, 14)

        # 1. Sandbox: watched enemy chasing Ranger 0 sets ch12=1 for Ranger 0 only, ch12=0 for Ranger 1;
        #    watched enemy biting Tent sets ch13=1 for both; gray-fog enemy (`is_watched=0`) sets ch12=ch13=0!
        env = BatchMicroSandbox(batch_size=1, device="cpu", seed=77, exact_atomic_cmds=True)
        env.reset()
        env.u_alive[:] = False
        env.u_alive[0, 0] = True
        env.u_alive[0, 1] = True
        env.u_type[0, :2] = 0
        env.u_pos[0, 0] = torch.tensor([42.0, 40.0])  # Ranger 0 near enemy 0
        env.u_pos[0, 1] = torch.tensor([36.0, 40.0])  # Ranger 1 far
        env.b_alive[0, :] = False
        env.b_alive[0, 0] = True
        env.b_alive[0, 1] = True
        env.b_pos[0, 1] = torch.tensor([48.0, 40.0])  # Tent
        env.e_alive[:] = False
        env.e_delay_steps[:] = 0
        # Enemy 0: watched awake Runner at (43.5, 40.0) -> targeting Ranger 0 (d=1.5 vs tent d=4.5)
        env.e_alive[0, 0] = True
        env.e_awake[0, 0] = True
        env.e_type[0, 0] = 1
        env.e_pos[0, 0] = torch.tensor([43.5, 40.0])
        # Enemy 1: watched awake Walker at (48.8, 40.0) -> biting Tent (b_d=0.8 vs u0_d=6.8 > 0.8+2.5)
        env.e_alive[0, 1] = True
        env.e_awake[0, 1] = True
        env.e_type[0, 1] = 0
        env.e_pos[0, 1] = torch.tensor([48.8, 40.0])
        # Enemy 2: gray-fog explored awake Runner at (60.0, 40.0) -> unwatched, must report ch12=0, ch13=0!
        env.e_alive[0, 2] = True
        env.e_awake[0, 2] = True
        env.e_type[0, 2] = 1
        env.e_pos[0, 2] = torch.tensor([60.0, 40.0])
        env.e_explored[0, 2] = True
        env.e_last_seen_pos[0, 2] = env.e_pos[0, 2]
        env.e_last_seen_awake[0, 2] = True
        obs_s = env.get_obs()
        et_s = obs_s["enemy_tokens"][0]  # [U, 16, 14]
        s0_u0 = int(torch.nonzero(env._last_top_ei[0, 0] == 0, as_tuple=False)[0].item())
        s1_u0 = int(torch.nonzero(env._last_top_ei[0, 0] == 1, as_tuple=False)[0].item())
        s0_u1 = int(torch.nonzero(env._last_top_ei[0, 1] == 0, as_tuple=False)[0].item())
        self.assertEqual(float(et_s[0, s0_u0, 12].item()), 1.0)
        self.assertEqual(float(et_s[0, s0_u0, 13].item()), 0.0)
        self.assertEqual(float(et_s[1, s0_u1, 12].item()), 0.0)
        self.assertEqual(float(et_s[0, s1_u0, 12].item()), 0.0)
        self.assertEqual(float(et_s[0, s1_u0, 13].item()), 1.0)
        s2_u0_idx = torch.nonzero(env._last_top_ei[0, 0] == 2, as_tuple=False)
        if s2_u0_idx.numel() > 0:
            s2_u0 = int(s2_u0_idx[0].item())
            self.assertEqual(float(et_s[0, s2_u0, 12].item()), 0.0)
            self.assertEqual(float(et_s[0, s2_u0, 13].item()), 0.0)

        # 2. Live bridge: 7th column `targetEntityId` in `visibleEnemies` maps 1:1 to ch12/ch13 and zeroes in gray fog!
        angles_4 = [0.0, 0.5 * math.pi, math.pi, -0.5 * math.pi]
        cv4, ce4, cs4 = _make_choke_arrays(self.home_xy, angles_4, dist=26.0)
        with tempfile.TemporaryDirectory() as td:
            op = Path(td) / "tab_exp_micro_v6_0.onnx"
            export_micro_onnx(TacticalMicroPolicyNet().eval(), op)
            nm6 = NeuralTacticalMicro(op, self.home_xy, 0, 256, cv4, ce4, cs4, self.recorder)
            self.assertTrue(nm6.v6_mode)
            self.assertTrue(nm6.v5_mode)
            self.assertEqual(nm6.enemy_feat_dim, 14)
            parsed_2 = _make_parsed(
                units_r=[
                    {"id": 601, "type": "Ranger", "x": 136.0, "y": 128.0, "hp": 60, "enabled": True},
                    {"id": 602, "type": "Ranger", "x": 131.0, "y": 128.0, "hp": 60, "enabled": True},
                ],
                buildings={"TentHouse": [{"id": 7100, "type": "TentHouse", "x": 135.0, "y": 128.0, "hp": 60, "enabled": True}]},
            )
            feed6, _, _, _ = nm6._build_tensors(
                parsed_2["units"]["Ranger"],
                [
                    (138.0, 128.0, 1, 1, 1.0, 991001, 601),   # Watched Runner targeting Ranger #601
                    (136.5, 128.0, 0, 1, 1.0, 991002, 7100),  # Watched Walker biting TentHouse #7100
                    (144.0, 128.0, 1, 0, 1.0, 991003, 601),   # Gray-fog (`is_wat=0`) -> MUST zero ch12/ch13!
                ],
                parsed_2,
                0.25,
                now_t=10.0,
            )
            et6 = feed6["enemy_tokens"]  # [2, 16, 14]
            eids_u0 = nm6._last_top_enemy_id[0].tolist()
            eids_u1 = nm6._last_top_enemy_id[1].tolist()
            i_e1_u0 = eids_u0.index(991001)
            i_e2_u0 = eids_u0.index(991002)
            i_e3_u0 = eids_u0.index(991003)
            i_e1_u1 = eids_u1.index(991001)
            self.assertEqual(float(et6[0, i_e1_u0, 12]), 1.0)
            self.assertEqual(float(et6[0, i_e1_u0, 13]), 0.0)
            self.assertEqual(float(et6[1, i_e1_u1, 12]), 0.0)
            self.assertEqual(float(et6[0, i_e2_u0, 12]), 0.0)
            self.assertEqual(float(et6[0, i_e2_u0, 13]), 1.0)
            self.assertEqual(float(et6[0, i_e3_u0, 12]), 0.0)
            self.assertEqual(float(et6[0, i_e3_u0, 13]), 0.0)

    def test_v25_3_post_clear_auto_repair_honors_enemy_proximity(self) -> None:
        """Auto-repair (`ZX.Commands.Repair`) must NEVER fire while an enemy is <=5.5c away, and MUST fire once cleared."""
        angles_4 = [0.0, 0.5 * math.pi, math.pi, -0.5 * math.pi]
        cv4, ce4, cs4 = _make_choke_arrays(self.home_xy, angles_4, dist=26.0)
        um = UnlimitedTacticalMicro(self.home_xy, 0, 256, cv4, ce4, cs4, self.recorder)
        tent_dmg = {"id": 8801, "type": "TentHouse", "x": 138.0, "y": 128.0, "hp": 32, "enabled": True}
        parsed = _make_parsed(
            units_r=[{"id": 601, "type": "Ranger", "x": 136.0, "y": 128.0, "hp": 60, "enabled": True}],
            buildings={"TentHouse": [tent_dmg]},
        )

        # 1. Enemy 2.0c from damaged TentHouse -> MUST NOT dispatch Repair (vanilla HasNearEnemies blocks it)
        self.calls.clear()
        um._auto_repair_cleared_buildings(parsed, [(140.0, 128.0, 0, 1)], now_t=10.0, gold_avail=200.0)
        rep1 = [a for t_c, a in self.calls if t_c == "issue_command" and a.get("commandName") == "ZX.Commands.Repair"]
        self.assertEqual(len(rep1), 0, "Repair must NOT fire while zombie is within <=5.5c!")

        # 2. Zombie cleared (>5.5c away) -> MUST dispatch ZX.Commands.Repair on #8801!
        self.calls.clear()
        um._auto_repair_cleared_buildings(parsed, [(150.0, 128.0, 0, 1)], now_t=11.0, gold_avail=200.0)
        rep2 = [a for t_c, a in self.calls if t_c == "issue_command" and a.get("commandName") == "ZX.Commands.Repair"]
        self.assertEqual(len(rep2), 1, "Repair MUST fire once zombies are cleared (>5.5c)!")
        self.assertEqual(rep2[0]["ids"], [8801])

        # 3. Inside 6.0s per-building throttle -> MUST NOT spam duplicate Repair!
        self.calls.clear()
        um._auto_repair_cleared_buildings(parsed, [], now_t=13.0, gold_avail=200.0)
        rep3 = [a for t_c, a in self.calls if t_c == "issue_command" and a.get("commandName") == "ZX.Commands.Repair"]
        self.assertEqual(len(rep3), 0, "Repair must respect 6.0s per-building cooldown!")

        # 4. Preserve scarce early Stone (<30S) by skipping minor CC scratches (>=85% HP), while still repairing
        #    heavy CC damage (<85% HP) or when stone >= 30!
        parsed_cc_scratch = _make_parsed(
            units_r=[{"id": 601, "type": "Ranger", "x": 136.0, "y": 128.0, "hp": 60, "enabled": True}],
            buildings={},
        )
        parsed_cc_scratch["cc"]["hp"] = 4780  # 95.6% HP
        self.calls.clear()
        um._auto_repair_cleared_buildings(parsed_cc_scratch, [], now_t=20.0, gold_avail=500.0, stone_avail=22.0)
        rep4 = [a for t_c, a in self.calls if t_c == "issue_command" and a.get("commandName") == "ZX.Commands.Repair"]
        self.assertEqual(len(rep4), 0, "Minor CC scratch (>=85% HP) must NOT drain scarce Stone (<30S)!")

        self.calls.clear()
        um._auto_repair_cleared_buildings(parsed_cc_scratch, [], now_t=21.0, gold_avail=500.0, stone_avail=35.0)
        rep5 = [a for t_c, a in self.calls if t_c == "issue_command" and a.get("commandName") == "ZX.Commands.Repair"]
        self.assertEqual(len(rep5), 1, "CC scratch MUST repair once stone >= 30!")

    def test_v25_3f_breach_decay_lost_pin_and_gray_fog_quarry_unblock(self) -> None:
        """Verifies live_run116 bug fixes:
        1) `bldg_under_atk_map` 2.0s half-life persists >=0.50 across 1.2s real-TAB bite intervals;
        2) Sudden building loss (`lost` with nearby enemy) pins `bldg_under_atk_map` on nearest survivor;
        3) Placement `econ_safe` ignores stale unwatched gray-fog ghosts (`is_watched==0, zt<6`) & unblocks r>12c Quarry.
        """
        import base64
        from pathlib import Path
        import tempfile
        from tab_ai_prep.live_neural_micro import NeuralTacticalMicro
        from tab_ai_prep.micro_policy import TacticalMicroPolicyNet, export_micro_onnx
        from tab_ai_prep.placement_policy import SpatialPlacementUNet, export_placement_onnx
        from tab_ai_prep.live_placement_controller import NeuralPlacementController
        from tab_ai_prep.placement_dataset import PATCH_SIZE

        angles_4 = [0.0, 0.5 * math.pi, math.pi, -0.5 * math.pi]
        cv4, ce4, cs4 = _make_choke_arrays(self.home_xy, angles_4, dist=26.0)
        with tempfile.TemporaryDirectory() as td:
            op = Path(td) / "tab_exp_micro_v6_2.onnx"
            export_micro_onnx(TacticalMicroPolicyNet().eval(), op)
            nm = NeuralTacticalMicro(op, self.home_xy, 0, 256, cv4, ce4, cs4, self.recorder)

            ww = {"id": 9101, "type": "WoodWorkshop", "x": 120.0, "y": 131.0, "hp": 486, "enabled": False}
            t1 = {"id": 9102, "type": "TentHouse", "x": 124.0, "y": 129.0, "hp": 60, "enabled": True}
            r1 = {"id": 601, "type": "Ranger", "x": 136.0, "y": 128.0, "hp": 60, "enabled": True}

            # Tick 1 (t=10.0): WoodWorkshop & TentHouse alive
            p1 = _make_parsed(units_r=[r1], buildings={"WoodWorkshop": [ww], "TentHouse": [t1]})
            nm.step({"visibleEnemies": [[0, 120.6, 131.6, 1, 100, 50001, 9101]]}, p1, now_t=10.0)

            # Tick 2 (t=10.8): WoodWorkshop suddenly disappears (`lost`!) with Walker right beside it ->
            # nearest surviving TentHouse #9102 MUST immediately receive `bldg_under_atk_map[9102] == 1.0`!
            p2 = _make_parsed(units_r=[r1], buildings={"TentHouse": [t1]})
            nm.step({"visibleEnemies": [[0, 120.6, 131.6, 1, 100, 50001, 9102]]}, p2, now_t=10.8)
            self.assertGreaterEqual(nm.bldg_under_atk_map.get(9102, 0.0), 0.99)

            # Tick 3 (t=12.0, dt_s=1.2s — typical 16x poll / bite interval): b_uatk MUST stay >= 0.55 (> 0.25)!
            nm.step({"visibleEnemies": [[0, 120.6, 131.6, 1, 100, 50001, 9102]]}, p2, now_t=12.0)
            self.assertGreaterEqual(
                nm.bldg_under_atk_map.get(9102, 0.0),
                0.55,
                "2.0s half-life must keep b_uatk hot (>=0.55) across a 1.2s bite interval!",
            )

            # Placement: stale gray-fog Runner (`is_watched==0`) near an r=16c Stone Quarry must NOT reject it!
            op_p = Path(td) / "place_v25_3f.onnx"
            export_placement_onnx(SpatialPlacementUNet().eval(), op_p)
            ctrl = NeuralPlacementController(op_p)
            S = PATCH_SIZE
            x0, y0 = 104, 104  # CC at (128, 128) -> local (24, 24)
            terr = np.zeros((S, S), dtype=np.uint8)
            objs = np.zeros((S, S), dtype=np.uint8)
            objs[24, 41] = 4  # Stone tile at (145, 128) -> r=17c
            flags = np.full((S, S), 1 | 2 | 4, dtype=np.uint8)
            flags[24, 40] |= 8  # Only legal Quarry tile at (144, 128) -> r=16c
            ybuf = np.zeros((S, S), dtype=np.uint8)
            ybuf[24, 40] = 4
            oil = np.zeros((S, S), dtype=np.uint8)
            probe = {
                "ok": True,
                "x0": x0,
                "y0": y0,
                "sizeW": 2,
                "sizeH": 2,
                "legalCount": 1,
                "terrainB64": base64.b64encode(terr.tobytes()).decode("ascii"),
                "objectsB64": base64.b64encode(objs.tobytes()).decode("ascii"),
                "flagsB64": base64.b64encode(flags.tobytes()).decode("ascii"),
                "yieldB64": base64.b64encode(ybuf.tobytes()).decode("ascii"),
                "oilB64": base64.b64encode(oil.tobytes()).decode("ascii"),
            }
            # Stale unwatched gray-fog Runner (`is_watched=0`) right at (146, 128) — 2c from Quarry!
            obs_q = {"colonyDay": 18, "economy": {"foodFree": 10}, "visibleEnemies": [[1, 146.0, 128.0, 0]]}
            parsed_q = {
                "buildings": {
                    "CommandCenter": [{"id": 1, "x": 128.0, "y": 128.0, "enabled": True}],
                    "Ballista": [{"id": 50, "x": 138.0, "y": 128.0, "enabled": True}],
                },
                "units": {"Ranger": [r1], "Soldier": [], "Sniper": [], "Heavy": []},
            }
            pick_q = ctrl.select_spot(probe, "ZX.Entities.Quarry", parsed_q, obs_q)
            self.assertIsNotNone(pick_q)
            self.assertTrue(pick_q.get("found"), "Stale unwatched gray-fog ghost must NOT deadlock r=16c Stone Quarry!")

    def test_stage1_bugfixes_and_derule_parity(self) -> None:
        """Regression guard for Stage 1 fixes:
        1. `ENEMY_SPECS[:, 1]` speed column fix in `BatchMicroV7Sandbox` (`eta_margin` distinguishes Walker 0.4 vs Harpy 5.0).
        2. `NeuralTacticalMicro.get_macro_squad(..., derule_macro=True)` unlocks scouts with 4 Rangers.
        3. `NeuralPlacementController(derule_mode=True)` bypasses `_INSIDE_WALL_CATS` flood-fill & returns `rejected_by_safety=False`.
        4. `find_anchored_wall_line(..., allow_near_wall=True)` allows double-walling/upgrading near existing walls.
        5. `SpatialZombieSim` unarmed CC has ZERO phantom counterfire damage against zombies chewing on CC.
        """
        import base64
        import tempfile
        import torch
        from tab_ai_prep.live_neural_micro import NeuralTacticalMicro
        from tab_ai_prep.live_placement_controller import NeuralPlacementController, OBJ_MOUNTAIN, find_anchored_wall_line
        from tab_ai_prep.micro_v7_sandbox import BatchMicroV7Sandbox, BLDG_KIND_CIVIL, CC_POS
        from tab_ai_prep.micro_policy import TacticalMicroPolicyNet, export_micro_onnx
        from tab_ai_prep.placement_policy import SpatialPlacementUNet, export_placement_onnx
        from tab_ai_prep.placement_sandbox import PATCH_SIZE

        # 1. `e_specs[:, 1]` speed column check in `BatchMicroV7Sandbox`:
        env = BatchMicroV7Sandbox(batch_size=2, device="cpu", seed=42, randomize_dt=False)
        env.reset()
        env.b_alive[:] = False
        env.b_alive[:, 0] = True
        env.b_alive[:, 1] = True
        env.b_kind[:, 1] = BLDG_KIND_CIVIL
        env.b_pos[:, 1] = torch.tensor([CC_POS[0] + 10.0, CC_POS[1]], dtype=torch.float32)
        env.b_hp[:, 1] = 60.0
        env.b_max_hp[:, 1] = 60.0
        env.u_alive[:] = False
        env.u_alive[:, 0] = True
        env.u_type[:, 0] = 0
        env.u_pos[:, 0] = torch.tensor([CC_POS[0] + 2.0, CC_POS[1]], dtype=torch.float32)
        env.e_alive[:] = False
        env.e_alive[:, 0] = True
        env.e_awake[:, 0] = True
        env.e_delay_steps[:, 0] = 0
        env.e_pos[:, 0] = torch.tensor([CC_POS[0] + 16.0, CC_POS[1]], dtype=torch.float32)  # 6.0c from bldg 1
        env.e_type[0, 0] = 0  # Walker: speed = 0.40 c/s -> z_eta = 4.8 / 0.40 = 12.0s!
        env.e_type[1, 0] = 4  # Harpy:  speed = 5.00 c/s -> z_eta = 4.8 / 5.00 = 0.96s!
        env.map_speed_mul[:] = 1.0
        env.get_obs()
        eta_walker = float(env._last_triage_eta_margin[0, 1].item())
        eta_harpy = float(env._last_triage_eta_margin[1, 1].item())
        self.assertGreater(
            eta_walker,
            eta_harpy + 0.5,
            f"Walker (0.4 c/s) must have much larger intercept ETA margin than Harpy (5.0 c/s): got {eta_walker} vs {eta_harpy}",
        )

        # 2 & 3 & 4. Live Micro `derule_macro`, Live Placement `derule_mode` & `find_anchored_wall_line(allow_near_wall=True)`
        angles_4 = [0.0, 0.5 * math.pi, math.pi, -0.5 * math.pi]
        cv4, ce4, cs4 = _make_choke_arrays(self.home_xy, angles_4, dist=26.0)
        with tempfile.TemporaryDirectory() as td:
            op_m = Path(td) / "micro_s1.onnx"
            export_micro_onnx(TacticalMicroPolicyNet().eval(), op_m)
            nm = NeuralTacticalMicro(op_m, self.home_xy, 0, 256, cv4, ce4, cs4, self.recorder)
            rangers_4 = [
                {"id": 610 + i, "type": "Ranger", "x": 128.0 + 12.0 * math.cos(a), "y": 128.0 + 12.0 * math.sin(a), "hp": 60, "enabled": True}
                for i, a in enumerate(angles_4)
            ]
            parsed_4 = _make_parsed(units_r=rangers_4)
            self.assertEqual(len(nm.get_macro_squad(parsed_4, "scout", derule_macro=False)), 0)
            self.assertEqual(len(nm.get_macro_squad(parsed_4, "scout", derule_macro=True)), 1)

            op_p = Path(td) / "place_s1.onnx"
            export_placement_onnx(SpatialPlacementUNet().eval(), op_p)
            ctrl_dr = NeuralPlacementController(op_p)
            ctrl_dr.derule_mode = True
            S = PATCH_SIZE
            x0, y0 = 104, 104  # CC at local (24, 24)
            terr = np.zeros((S, S), dtype=np.uint8)
            objs = np.zeros((S, S), dtype=np.uint8)
            # Vertical mountain walls at x=18 and x=30, horizontal wall line at y=16 sealing north of CC
            objs[:, 18] = OBJ_MOUNTAIN
            objs[:, 30] = OBJ_MOUNTAIN
            flags = np.full((S, S), 1 | 2 | 4, dtype=np.uint8)
            flags[14, 24] |= 8  # Legal Tent spot OUTSIDE the existing wall ring at y=16 (y=14 < 16)
            ybuf = np.zeros((S, S), dtype=np.uint8)
            oil = np.zeros((S, S), dtype=np.uint8)
            probe_w = {
                "ok": True,
                "x0": x0,
                "y0": y0,
                "sizeW": 2,
                "sizeH": 2,
                "legalCount": 1,
                "terrainB64": base64.b64encode(terr.tobytes()).decode("ascii"),
                "objectsB64": base64.b64encode(objs.tobytes()).decode("ascii"),
                "flagsB64": base64.b64encode(flags.tobytes()).decode("ascii"),
                "yieldB64": base64.b64encode(ybuf.tobytes()).decode("ascii"),
                "oilB64": base64.b64encode(oil.tobytes()).decode("ascii"),
            }
            wall_ents = [
                {"id": 700 + dx, "type": "WallWood", "x": float(x0 + 19 + dx), "y": float(y0 + 16), "hp": 400, "enabled": True}
                for dx in range(11)
            ]
            # Close south/east/west around CC with walls to create a sealed box
            wall_ents += [
                {"id": 750 + dx, "type": "WallWood", "x": float(x0 + 19 + dx), "y": float(y0 + 32), "hp": 400, "enabled": True}
                for dx in range(11)
            ]
            parsed_w = {
                "buildings": {
                    "CommandCenter": [{"id": 1, "x": 128.0, "y": 128.0, "enabled": True}],
                    "WallWood": wall_ents,
                },
                "units": {"Ranger": rangers_4, "Soldier": [], "Sniper": [], "Heavy": []},
            }
            obs_w = {"colonyDay": 5, "economy": {"foodFree": 10}, "visibleEnemies": []}
            pick_dr = ctrl_dr.select_spot(probe_w, "ZX.Entities.TentHouse", parsed_w, obs_w)
            self.assertIsNotNone(pick_dr)
            self.assertTrue(pick_dr.get("found"), "derule_mode=True must bypass _INSIDE_WALL_CATS flood-fill cage!")

            # Test `find_anchored_wall_line(..., allow_near_wall=True)` for parallel double-wall at y=15!
            flags_wl = np.full((S, S), 1 | 2 | 4 | 8, dtype=np.uint8)
            probe_wl = dict(probe_w, sizeW=1, sizeH=1, flagsB64=base64.b64encode(flags_wl.tobytes()).decode("ascii"))
            seg_blocked = find_anchored_wall_line(
                probe_wl, parsed_w, float(x0 + 24), float(y0 + 15), (128.0, 128.0), min_cc_dist=7.0, allow_near_wall=False
            )
            seg_allowed = find_anchored_wall_line(
                probe_wl, parsed_w, float(x0 + 24), float(y0 + 15), (128.0, 128.0), min_cc_dist=7.0, allow_near_wall=True
            )
            self.assertIsNone(seg_blocked)
            self.assertIsNotNone(seg_allowed, "allow_near_wall=True must permit double-walling/upgrading!")


if __name__ == "__main__":
    unittest.main()
