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
        cv, ce, cs = _make_choke_arrays(self.home_xy, [0.0, 1.57, 3.14, -1.57])
        micro = UnlimitedTacticalMicro(self.home_xy, 0, 256, cv, ce, cs, self.recorder)

        parsed = _make_parsed(
            units_r=[{"id": 10, "type": "Ranger", "x": 128.0, "y": 128.0, "hp": 60, "enabled": True}],
            buildings={
                "TentHouse": [
                    {"id": 701, "type": "TentHouse", "x": 135.0, "y": 128.0, "hp": 48, "enabled": True},   # bitten!
                    {"id": 702, "type": "TentHouse", "x": 135.0, "y": 132.0, "hp": 60, "enabled": True},   # healthy
                    {"id": 703, "type": "TentHouse", "x": 135.0, "y": 124.0, "hp": 20, "enabled": False},  # under construction
                ]
            },
        )
        micro.step({"visibleEnemies": [[0, 137, 128, 1]]}, parsed, now_t=50.0)
        dest_cmds = [a for t, a in self.calls if t == "issue_command" and a.get("commandName") == "ZX.Commands.Destroy"]
        self.assertEqual(len(dest_cmds), 1)
        self.assertEqual(dest_cmds[0]["ids"], [701])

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

        parsed = _make_parsed(
            units_r=[{"id": 501, "type": "Ranger", "x": 128.0, "y": 120.0, "hp": 60, "enabled": True}],
            units_so=[{"id": 502, "type": "SoldierRegular", "x": 128.0, "y": 128.0, "hp": 120, "enabled": True}],
        )
        micro.step({"visibleEnemies": []}, parsed, now_t=70.0)
        self.assertIn(501, micro.get_guard_unit_ids())
        self.assertNotIn(502, micro.get_guard_unit_ids(), "Noisy Soldier must stay inner reserve, never outer patrol!")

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

        # Early placement safety (< 8 army): Quarry tries r <= 17 first with 5.5 fallback (breaks stone->barracks deadlock);
        # OilPlatform keeps strict 8.5 fallback; Sawmill keeps 4.5 fallback.
        qp, qf = micro.get_placement_safety_args("ZX.Entities.Quarry", parsed2, default_max_r=26)
        self.assertEqual(qp["maxRadius"], 17)
        self.assertAlmostEqual(qp["minEnemyClearance"], 9.5)
        self.assertIsNotNone(qf)
        self.assertEqual(qf["maxRadius"], 26)
        self.assertAlmostEqual(qf["minEnemyClearance"], 5.5)

        op, of = micro.get_placement_safety_args("ZX.Entities.OilPlatform", parsed2, default_max_r=26)
        self.assertIsNotNone(of)
        self.assertAlmostEqual(of["minEnemyClearance"], 8.5)

        sp, sf = micro.get_placement_safety_args("ZX.Entities.Sawmill", parsed2, default_max_r=26)
        self.assertEqual(sp["maxRadius"], 17)
        self.assertIsNotNone(sf)
        self.assertAlmostEqual(sf["minEnemyClearance"], 4.5)

        # Tiered civil/infra/turret safety envelopes:
        # 1) Fragile 60-HP TentHouse stays strict (13.5 -> 11.0);
        # 2) Sturdy 300-HP WoodWorkshop / SoldiersCenter uses (10.5 -> 6.5) so VO 900% / DS never deadlock;
        # 3) Defensive Ballista turret uses perimeter clearance (7.5 -> 4.5).
        tp, tf = micro.get_placement_safety_args("ZX.Entities.TentHouse", parsed2, default_max_r=24)
        self.assertAlmostEqual(tp["minEnemyClearance"], 13.5)
        self.assertIsNotNone(tf)
        self.assertAlmostEqual(tf["minEnemyClearance"], 11.0)

        wp, wf = micro.get_placement_safety_args("ZX.Entities.WoodWorkshop", parsed2, default_max_r=30)
        self.assertEqual(wp["maxRadius"], 17)
        self.assertAlmostEqual(wp["minEnemyClearance"], 10.5)
        self.assertIsNotNone(wf)
        self.assertEqual(wf["maxRadius"], 30)
        self.assertAlmostEqual(wf["minEnemyClearance"], 6.5)

        bp, bf = micro.get_placement_safety_args("ZX.Entities.Ballista", parsed2, default_max_r=10)
        self.assertAlmostEqual(bp["minEnemyClearance"], 7.5)
        self.assertIsNotNone(bf)
        self.assertAlmostEqual(bf["minEnemyClearance"], 4.5)


if __name__ == "__main__":
    unittest.main()
