"""Unit tests for `BatchMicroSandbox` physics and `TacticalMicroPolicyNet` ONNX export."""

from __future__ import annotations

from pathlib import Path
import sys
import tempfile
import unittest
import numpy as np
import onnxruntime as ort
import torch

ROOT = Path(__file__).resolve().parents[1]
if str(ROOT) not in sys.path:
    sys.path.insert(0, str(ROOT))

from tab_ai_prep.live_neural_micro import NeuralTacticalMicro
from tab_ai_prep.micro_policy import TacticalMicroPolicyNet, export_micro_onnx
from tab_ai_prep.micro_sandbox import (
    ACT_ENGAGE_ENEMY_0,
    ACT_GUARD_BLDG_0,
    ACT_HOLD_FIRE,
    ACT_MOVE_0,
    ACT_SET_STRONGEST,
    ALLY_FEAT_DIM,
    BLDG_FEAT_DIM,
    ENEMY_FEAT_DIM,
    K_ALLY,
    K_BLDG,
    K_ENEMY,
    NUM_MICRO_ACTIONS,
    SELF_FEAT_DIM,
    U_MAX,
    BatchMicroSandbox,
    rule_based_micro_actions,
)


class TestMicroSandboxAndPolicy(unittest.TestCase):
    def test_obs_shapes_no_nans_and_rule_step(self) -> None:
        env = BatchMicroSandbox(batch_size=8, device="cpu", seed=42)
        obs = env.reset()
        self.assertEqual(obs["self_feat"].shape, (8, U_MAX, SELF_FEAT_DIM))
        self.assertEqual(obs["enemy_tokens"].shape, (8, U_MAX, K_ENEMY, ENEMY_FEAT_DIM))
        self.assertEqual(obs["ally_tokens"].shape, (8, U_MAX, K_ALLY, ALLY_FEAT_DIM))
        self.assertEqual(obs["bldg_tokens"].shape, (8, U_MAX, K_BLDG, BLDG_FEAT_DIM))
        for _ in range(10):
            acts = rule_based_micro_actions(env)
            obs, rew, dones, _info = env.step(acts)
            self.assertFalse(torch.isnan(obs["self_feat"]).any())
            self.assertFalse(torch.isnan(rew).any())

    def test_sniper_windup_cancel_and_strongest_targeting(self) -> None:
        env = BatchMicroSandbox(batch_size=1, device="cpu", seed=7)
        env.u_alive[:] = False
        env.e_alive[:] = False
        env.e_awake[:] = False

        # Place 1 Sniper at (28, 28)
        env.u_alive[0, 0] = True
        env.u_type[0, 0] = 2  # Sniper (windup 1.10s, dmg 100, range 8.0)
        env.u_pos[0, 0] = torch.tensor([28.0, 28.0])
        env.u_hp[0, 0] = 150.0
        env.u_max_hp[0, 0] = 150.0
        env.u_prio[0, 0] = 0

        # Place Walker closer (dist 4) and Venom farther (dist 6.5, within 8.0 range!)
        env.e_alive[0, :2] = True
        env.e_awake[0, :2] = True
        env.e_type[0, 0] = 0  # Walker (rank 1)
        env.e_hp[0, 0] = 35.0
        env.e_max_hp[0, 0] = 35.0
        env.e_pos[0, 0] = torch.tensor([32.0, 28.0])
        env.e_type[0, 1] = 3  # Venom (rank 6)
        env.e_hp[0, 1] = 120.0
        env.e_max_hp[0, 1] = 120.0
        env.e_pos[0, 1] = torch.tensor([34.5, 28.0])

        acts = torch.zeros((1, U_MAX), dtype=torch.long)
        # Switch Sniper to Strongest (action 10) — does NOT cancel windup, advances windup by 0.25s!
        acts[0, 0] = ACT_SET_STRONGEST
        env.step(acts)
        self.assertEqual(int(env.u_prio[0, 0]), 1)
        self.assertAlmostEqual(float(env.u_windup[0, 0]), 0.25, places=3)

        # Moving while mid-windup MUST cancel windup back to 0!
        acts[0, 0] = ACT_MOVE_0
        env.step(acts)
        self.assertAlmostEqual(float(env.u_windup[0, 0]), 0.0, places=3)
        self.assertGreaterEqual(float(env.ep_windup_cancels[0]), 1.0)

        # Now hold & fire for 7 steps (7 * 0.25 = 1.75s >= exact vanilla 1.66s Sniper windup) ->
        # Sniper MUST snipe the Venom (120 - 100*(1 - 0.10 armor) = 30.0 HP), NOT the closer Walker!
        env.u_pos[0, 0] = torch.tensor([28.0, 28.0])
        acts[0, 0] = ACT_HOLD_FIRE
        for _ in range(7):
            env.step(acts)
        self.assertLessEqual(float(env.e_hp[0, 1]), 31.0, "Sniper on Strongest must hit Venom (120 -> 30 HP w/ 10% armor) instead of closer Walker!")
        self.assertAlmostEqual(float(env.e_hp[0, 0]), 35.0, places=1)

    def test_policy_forward_empty_mask_and_dynamic_onnx(self) -> None:
        policy = TacticalMicroPolicyNet(d_model=64, n_heads=4).eval()
        # Test all-empty enemy/ally masks -> zero NaN guarantee!
        sf = torch.randn((2, U_MAX, SELF_FEAT_DIM))
        et = torch.zeros((2, U_MAX, K_ENEMY, ENEMY_FEAT_DIM))
        em = torch.zeros((2, U_MAX, K_ENEMY), dtype=torch.bool)
        at = torch.zeros((2, U_MAX, K_ALLY, ALLY_FEAT_DIM))
        am = torch.zeros((2, U_MAX, K_ALLY), dtype=torch.bool)
        bt = torch.zeros((2, U_MAX, K_BLDG, BLDG_FEAT_DIM))
        bm = torch.zeros((2, U_MAX, K_BLDG), dtype=torch.bool)
        al = torch.ones((2, U_MAX), dtype=torch.bool)

        logits, vals = policy(sf, et, em, at, am, bt, bm, al)
        self.assertEqual(logits.shape, (2, U_MAX, NUM_MICRO_ACTIONS))
        self.assertEqual(vals.shape, (2, U_MAX))
        self.assertFalse(torch.isnan(logits).any())
        self.assertFalse(torch.isnan(vals).any())
        # All invalid pointer slots MUST be masked cleanly to -1e4!
        self.assertTrue((logits[..., ACT_ENGAGE_ENEMY_0:] <= -9999.0).all())

        with tempfile.TemporaryDirectory() as td:
            p = Path(td) / "micro_test.onnx"
            export_micro_onnx(policy, p)
            sess = ort.InferenceSession(str(p), providers=["CPUExecutionProvider"])
            # Dynamic unlimited unit count check: N=5 and N=120!
            for n in (5, 120):
                out = sess.run(
                    None,
                    {
                        "self_feat": np.zeros((n, SELF_FEAT_DIM), dtype=np.float32),
                        "enemy_tokens": np.zeros((n, K_ENEMY, ENEMY_FEAT_DIM), dtype=np.float32),
                        "enemy_mask": np.ones((n, K_ENEMY), dtype=bool),
                        "ally_tokens": np.zeros((n, K_ALLY, ALLY_FEAT_DIM), dtype=np.float32),
                        "ally_mask": np.ones((n, K_ALLY), dtype=bool),
                        "bldg_tokens": np.zeros((n, K_BLDG, BLDG_FEAT_DIM), dtype=np.float32),
                        "bldg_mask": np.ones((n, K_BLDG), dtype=bool),
                    },
                )[0]
                self.assertEqual(out.shape, (n, NUM_MICRO_ACTIONS))

    def test_scenario_probs_oversamples_s3_and_wave_step_finite(self) -> None:
        env = BatchMicroSandbox(batch_size=128, device="cpu", seed=123, scenario_probs=(0.10, 0.10, 0.10, 0.70))
        env.reset()
        s3_frac = float((env.scenario_id == 3).float().mean().item())
        self.assertGreater(s3_frac, 0.55)
        acts = rule_based_micro_actions(env)
        obs, rew, _dones, _info = env.step(acts)
        self.assertFalse(torch.isnan(rew).any())
        self.assertFalse(torch.isnan(obs["self_feat"]).any())

    def test_v2_enemy_and_bldg_pointer_actions_and_s4_scenario(self) -> None:
        env = BatchMicroSandbox(batch_size=32, device="cpu", seed=20261219, scenario_probs=(0.0, 0.0, 0.0, 0.0, 1.0))
        obs = env.reset()
        self.assertTrue((env.scenario_id == 4).all())
        # Verify S4 spawns 5 units (4 Rangers + 1 Soldier) and 8 buildings
        self.assertEqual(int(env.u_alive[0].sum().item()), 5)
        self.assertEqual(int(env.b_alive[0].sum().item()), K_BLDG)

        # Pick enemy pointer 0 for unit 0 and building guard pointer 3 for unit 1; confirm finite & movement across batch!
        pos0_before = env.u_pos[:, 0].clone()
        pos1_before = env.u_pos[:, 1].clone()
        acts = torch.full((32, U_MAX), ACT_HOLD_FIRE, dtype=torch.long)
        acts[:, 0] = ACT_ENGAGE_ENEMY_0
        acts[:, 1] = ACT_GUARD_BLDG_0 + 3
        for _ in range(4):
            obs, rew, _dones, info = env.step(acts)
            self.assertFalse(torch.isnan(rew).any())
        self.assertGreater(float(info["ptr_enemy_acts"].sum().item()), 0.0)
        self.assertGreater(float(info["ptr_bldg_acts"].sum().item()), 0.0)
        moved_max = float((torch.norm(env.u_pos[:, 0] - pos0_before, dim=-1) + torch.norm(env.u_pos[:, 1] - pos1_before, dim=-1)).max().item())
        self.assertGreater(moved_max, 0.1)

    def test_live_neural_micro_end_to_end_dispatch(self) -> None:
        policy = TacticalMicroPolicyNet(d_model=64, n_heads=4).eval()
        with tempfile.TemporaryDirectory() as td:
            p = Path(td) / "micro_live_test.onnx"
            export_micro_onnx(policy, p)
            dispatched = []
            chk_valid = np.zeros(64, dtype=bool)
            chk_edges = np.zeros((64, 2), dtype=np.int64)
            chk_static = np.zeros((64, 6), dtype=np.float32)
            ctrl = NeuralTacticalMicro(
                onnx_path=p,
                home_xy=(128.0, 128.0),
                home_reg=0,
                n_cells=256,
                chk_valid=chk_valid,
                chk_edges=chk_edges,
                chk_static=chk_static,
                dispatch_fn=lambda tool, args: dispatched.append((tool, args)),
                map_terrain=np.zeros((256, 256), dtype=np.uint8),
                map_objects=np.zeros((256, 256), dtype=np.uint8),
                noise_mul=1.65,
            )
            parsed = {
                "cc": {"id": 1, "type": "CommandCenter", "x": 128.0, "y": 128.0, "hp": 5000, "enabled": True},
                "units": {
                    "Ranger": [
                        {"id": 10, "type": "Ranger", "x": 135.0, "y": 128.0, "hp": 60, "enabled": True},
                        {"id": 11, "type": "Ranger", "x": 120.0, "y": 128.0, "hp": 60, "enabled": True},
                    ],
                    "Soldier": [
                        {"id": 12, "type": "SoldierRegular", "x": 128.0, "y": 134.0, "hp": 120, "enabled": True},
                    ],
                    "Sniper": [],
                    "Heavy": [],
                },
                "buildings": {
                    "TentHouse": [
                        {"id": 20, "type": "TentHouse", "x": 138.0, "y": 128.0, "hp": 60, "enabled": True},
                        {"id": 21, "type": "TentHouse", "x": 118.0, "y": 128.0, "hp": 60, "enabled": True},
                    ]
                },
            }
            obs = {
                "visibleEnemies": [
                    [0, 146.0, 128.0, 1],
                    [2, 112.0, 128.0, 1],
                    [3, 128.0, 145.0, 1],
                ]
            }
            res = ctrl.step(obs, parsed, now_t=100.0)
            self.assertEqual(res["guards"], 3)
            summ = ctrl.get_summary()
            self.assertEqual(summ["neural_micro"]["calls"], 1)
            self.assertGreater(sum(summ["neural_micro"]["action_counts"].values()), 0)

    def test_vanilla_4x4_layer_activity_halving_and_single_cell_max(self) -> None:
        """Verifies exact vanilla 4x4 LayerActivity: 2.0s >>= 1 halving, single-cell max(cell*num3/d^2), and 4-cell sidestep drop."""
        from tab_ai_prep.micro_sandbox import ACT_HOLD_FIRE, NOISE_GRID_N, NOISE_POLL_STEPS

        env = BatchMicroSandbox(batch_size=2, device="cpu", seed=999)
        env.reset()
        env.u_alive[:] = False
        env.e_alive[:] = False
        env.e_delay_steps[:] = 0
        env.e_is_outer_sea[:] = False
        env.b_alive[:] = False
        env.b_alive[:, 0] = True  # Keep CC alive far from test Runner so episode doesn't auto-reset
        env.b_pos[:, 0] = torch.tensor([4.0, 4.0])
        env.layer_activity[:] = 0
        env.map_noise_mul[:] = 1.0

        # Place 1 friendly Soldier at cell (7, 7) -> (30.0, 30.0) in both envs, and 1 sleeping Runner at (28.0, 42.0)
        for b in (0, 1):
            env.u_alive[b, 0] = True
            env.u_type[b, 0] = 1
            env.u_pos[b, 0] = torch.tensor([30.0, 30.0])
            env.u_hp[b, 0] = 120.0
            env.u_max_hp[b, 0] = 120.0

        for b in (0, 1):
            env.e_alive[b, 0] = True
            env.e_awake[b, 0] = False
            env.e_type[b, 0] = 1  # ZombieMediumA: exact ActivityAwarenessFactor=3.0 -> num3 = floor(20 * 3) = 60
            env.e_hp[b, 0] = 45.0
            env.e_max_hp[b, 0] = 45.0
            env.e_pos[b, 0] = torch.tensor([28.0, 42.0])
            # Align staggered 240-tick (32-step) poll phase so it triggers deterministically on step 2 (before 2.0s halving!)
            env.e_poll_phase[b, 0] = NOISE_POLL_STEPS - 2

        # Env 0: stacked 40 activity in ONE 4x4 cell (7, 7) [center=(30, 30), d^2=148]
        # Env 1: SAME 40 total activity split 20 + 20 across TWO equidistant 4x4 cells (7, 7) and (6, 7) [centers (30,30) & (26,30), both d^2=148]
        c77 = 7 * NOISE_GRID_N + 7
        c67 = 7 * NOISE_GRID_N + 6
        env.layer_activity[0, c77] = 40
        env.layer_activity[1, c77] = 20
        env.layer_activity[1, c67] = 20

        # Step 2 ticks -> staggered 240-tick poll triggers on step 2, before 2.0s halving at step 8!
        hold = torch.full((2, U_MAX), ACT_HOLD_FIRE, dtype=torch.long)
        env.step(hold)
        self.assertEqual(int(env.e_noise_acc[0, 0].item()), 0)
        env.step(hold)
        # Exact vanilla integer division: floor(40 * 60 / 148) = 16 vs floor(20 * 60 / 148) = 8 (single-cell max, NOT sum!)
        self.assertEqual(int(env.e_noise_acc[0, 0].item()), 16)
        self.assertEqual(int(env.e_noise_acc[1, 0].item()), 8)
        # Unit standing in (7, 7) reads u_noise == 40
        self.assertAlmostEqual(float(env.u_noise[0, 0].item()), 40.0)

        # Sidestepping 4 cells into clean adjacent macro-cell (8, 7) immediately drops u_noise to 0.0!
        env.u_pos[0, 0] = torch.tensor([34.0, 30.0])
        env.step(hold)  # step 3
        self.assertAlmostEqual(float(env.u_noise[0, 0].item()), 0.0)

        # Step up to step 8 (2.0s) -> exact vanilla `>>= 1` integer halving (40 -> 20, 20 -> 10)
        for _ in range(5):  # steps 4..8
            env.step(hold)
        self.assertEqual(int(env.layer_activity[0, c77].item()), 20)
        self.assertEqual(int(env.layer_activity[1, c77].item()), 10)
        # And 1 >> 1 == 0 after 2.0s!
        env.layer_activity[0, c77] = 1
        for _ in range(8):  # steps 9..16
            env.step(hold)
        self.assertEqual(int(env.layer_activity[0, c77].item()), 0)

    def test_attack_nearest_ignores_sleeping_enemies_in_sandbox_and_live_adapter(self) -> None:
        """ACT_ATTACK_NEAREST must never march toward sleeping distant enemies in either sandbox or live adapter."""
        from tab_ai_prep.micro_sandbox import ACT_ATTACK_NEAREST, NUM_MICRO_ACTIONS

        # 1. Sandbox parity: 0 awake enemies -> ACT_ATTACK_NEAREST must hold still (never walk toward index 0!)
        env = BatchMicroSandbox(batch_size=1, device="cpu", seed=1234)
        env.reset()
        env.u_alive[:] = False
        env.e_alive[:] = False
        env.e_delay_steps[:] = 0
        env.e_is_outer_sea[:] = False
        env.b_alive[:] = False
        env.b_alive[0, 0] = True
        env.b_pos[0, 0] = torch.tensor([10.0, 10.0])
        env.u_alive[0, 0] = True
        env.u_type[0, 0] = 1  # Soldier
        env.u_pos[0, 0] = torch.tensor([14.0, 14.0])
        env.e_alive[0, 0] = True
        env.e_awake[0, 0] = False
        env.e_type[0, 0] = 0
        env.e_pos[0, 0] = torch.tensor([40.0, 40.0])  # Out of range, sleeping
        pos_before = env.u_pos[0, 0].clone()
        acts = torch.full((1, U_MAX), ACT_ATTACK_NEAREST, dtype=torch.long)
        env.step(acts)
        self.assertAlmostEqual(float(torch.norm(env.u_pos[0, 0] - pos_before).item()), 0.0, places=5)

        # 2. Live adapter parity: real NeuralTacticalMicro with fake session outputting ACT_ATTACK_NEAREST
        class _FakeAtkNearestSess:
            def run(self, _outs, feed):
                n = feed["self_feat"].shape[0]
                lg = np.full((n, NUM_MICRO_ACTIONS), -5.0, dtype=np.float32)
                lg[:, ACT_ATTACK_NEAREST] = 5.0
                return [lg]

        issued: list = []
        with tempfile.TemporaryDirectory() as td:
            p = Path(td) / "dummy_atk_nearest.onnx"
            export_micro_onnx(TacticalMicroPolicyNet().eval(), p)
            ctrl = NeuralTacticalMicro(
                onnx_path=p,
                home_xy=(128.0, 128.0),
                home_reg=0,
                n_cells=256,
                chk_valid=np.zeros(64, dtype=bool),
                chk_edges=np.zeros((64, 2), dtype=np.int64),
                chk_static=np.zeros((64, 6), dtype=np.float32),
                dispatch_fn=lambda tool, args: issued.append((tool, args)),
                map_terrain=np.zeros((256, 256), dtype=np.uint8),
                map_objects=np.zeros((256, 256), dtype=np.uint8),
                noise_mul=1.5,
            )
            ctrl.sess = _FakeAtkNearestSess()

            parsed = {
                "cc": {"id": 1, "type": "CommandCenter", "x": 128.0, "y": 128.0, "hp": 5000, "enabled": True},
                "units": {
                    "Ranger": [],
                    "Soldier": [{"id": 10, "type": "SoldierRegular", "x": 134.0, "y": 128.0, "hp": 120, "enabled": True}],
                    "Sniper": [],
                    "Heavy": [],
                },
                "buildings": {},
            }
            # Distant sleeping Doom-Village zombie 24 cells from CC, 18 cells from Soldier -> must NOT march!
            obs_sleep = {"visibleEnemies": [[1, 152.0, 128.0, 1]]}
            ctrl.step(obs_sleep, parsed, now_t=10.0)
            self.assertEqual(len(issued), 0, f"Should not march toward sleeping enemy, got {issued}")

            # Now add an awake zombie close to CC (10 cells away at (118, 128)) alongside the sleeping zombie (152, 128)
            obs_awake = {"visibleEnemies": [[1, 152.0, 128.0, 1], [1, 118.0, 128.0, 1]]}
            ctrl.step(obs_awake, parsed, now_t=12.0)
            self.assertEqual(len(issued), 1, f"Expected 1 attack-move toward awake enemy, got {issued}")
            self.assertAlmostEqual(float(issued[0][1]["x"]), 118.0, places=1)

    def test_s5_noisy_day1_and_s6_trap_ballista_killzone_physics(self) -> None:
        # 1. Verify S5 (900% Day-1 Noisy Spawn) spawns 4 Rangers + 1 Soldier and dense sleepers
        env5 = BatchMicroSandbox(batch_size=16, device="cpu", seed=77, scenario_probs=(0, 0, 0, 0, 0, 1.0, 0))
        obs5 = env5.reset()
        self.assertTrue((env5.scenario_id == 5).all())
        self.assertEqual(int(env5.u_alive[0].sum().item()), 5)
        self.assertEqual(int((env5.u_type[0, :5] == 1).sum().item()), 1)
        self.assertFalse(torch.isnan(obs5["self_feat"]).any())

        # 2. Verify S6 TrapStakes exact true dmg (5/s -> 1.25/step) + slow + non-baitable, and Ballista piercing fire!
        env6 = BatchMicroSandbox(batch_size=2, device="cpu", seed=88, scenario_probs=(0, 0, 0, 0, 0, 0, 1.0))
        env6.reset()
        self.assertTrue((env6.scenario_id == 6).all())
        self.assertEqual(int(env6.u_alive[0].sum().item()), 4)
        # Force arena 0 = TrapStakes carpet, arena 1 = Ballista at (38, 28)
        env6.b_kind[0, 7] = 1
        env6.b_hp[0, 7] = 1500.0
        env6.b_max_hp[0, 7] = 1500.0
        env6.b_pos[0, 7] = torch.tensor([38.0, 28.0])
        env6.b_kind[1, 7] = 2
        env6.b_hp[1, 7] = 1000.0
        env6.b_max_hp[1, 7] = 1000.0
        env6.b_pos[1, 7] = torch.tensor([38.0, 28.0])
        env6.b_turret_cd[:] = 0.0
        # Move all Rangers away so ONLY trap/Ballista deal damage
        env6.u_pos[:, :4] = torch.tensor([10.0, 10.0])
        env6.e_alive[:] = False
        env6.e_awake[:] = False
        env6.e_alive[:, 0] = True
        env6.e_awake[:, 0] = True
        env6.e_type[:, 0] = 1  # Runner (45 HP, 5% armor)
        env6.e_hp[:, 0] = 45.0
        env6.e_max_hp[:, 0] = 45.0
        env6.e_pos[:, 0] = torch.tensor([38.5, 28.0])

        obs6 = env6.get_obs()
        self.assertAlmostEqual(float(obs6["bldg_tokens"][0, 0, 7, 5]), -1.0, places=3)
        self.assertAlmostEqual(float(obs6["bldg_tokens"][1, 0, 7, 5]), 0.5, places=3)

        acts = torch.full((2, U_MAX), ACT_HOLD_FIRE, dtype=torch.long)
        env6.step(acts)
        # Arena 0: TrapStakes dealt exact vanilla `useArmor: true` dmg (5.0 * 0.25 * (1 - 0.05) = 1.1875 -> 43.8125) and lost 0.25 durability
        self.assertAlmostEqual(float(env6.e_hp[0, 0]), 43.8125, places=3)
        self.assertAlmostEqual(float(env6.b_hp[0, 7]), 1499.75, places=2)
        # Arena 1: Ballista one-shot the 45-HP Runner with 150 dmg bolt and went on 2.0s cooldown!
        self.assertFalse(bool(env6.e_alive[1, 0]))
        self.assertAlmostEqual(float(env6.b_turret_cd[1, 7]), 2.0, places=2)

        # 3. Verify live NeuralTacticalMicro encodes TrapStakes (-1.0) and Ballista (+0.5) into bldg_tokens[..., 5]
        with tempfile.TemporaryDirectory() as td:
            p = Path(td) / "micro_kz.onnx"
            export_micro_onnx(TacticalMicroPolicyNet(d_model=64, n_heads=4).eval(), p)
            ctrl = NeuralTacticalMicro(
                onnx_path=p,
                home_xy=(128.0, 128.0),
                home_reg=0,
                n_cells=256,
                chk_valid=np.zeros(64, dtype=bool),
                chk_edges=np.zeros((64, 2), dtype=np.int64),
                chk_static=np.zeros((64, 6), dtype=np.float32),
                dispatch_fn=lambda _t, _a: None,
            )
            parsed = {
                "cc": {"id": 1, "type": "CommandCenter", "x": 128.0, "y": 128.0, "hp": 5000, "enabled": True},
                "units": {
                    "Ranger": [{"id": 10, "type": "Ranger", "x": 135.0, "y": 128.0, "hp": 60, "enabled": True}],
                    "Soldier": [],
                    "Sniper": [],
                    "Heavy": [],
                },
                "buildings": {
                    "Ballista": [{"id": 30, "type": "Ballista", "x": 140.0, "y": 128.0, "hp": 1000, "enabled": True}],
                    "TrapStakes": [
                        {"id": 40, "type": "TrapStakes", "x": 143.0, "y": 128.0, "hp": 150, "enabled": True},
                        {"id": 41, "type": "TrapStakes", "x": 144.0, "y": 129.0, "hp": 150, "enabled": True},
                    ],
                },
            }
            feed, _te, _bp, _bm = ctrl._build_tensors(parsed["units"]["Ranger"], [(148.0, 128.0, 2, 1)], parsed, 0.25)
            codes = feed["bldg_tokens"][0, :, 5].tolist()
            self.assertIn(1.0, codes)
            self.assertIn(0.5, codes)
            self.assertIn(-1.0, codes)

    def test_p0_p2_killzone_guard_inward_pickup_and_5elem_enemy_hp(self) -> None:
        """Verifies TrapStakes/Ballista guard offset is inward (-1.8), 5-elem enemy hpPct parsing, and safe ground pickup dispatch."""
        # 1. Sandbox: Guarding TrapStakes at (40, 28) (CC=(28, 28)) moves Ranger INWARD toward (38.2, 28), NOT outward to (44.5, 28)!
        env = BatchMicroSandbox(batch_size=1, device="cpu", seed=404, scenario_probs=(0, 0, 0, 0, 0, 0, 1.0))
        env.reset()
        env.e_alive[:] = False
        env.e_awake[:] = False
        env.u_alive[:] = False
        env.u_alive[0, 0] = True
        env.u_type[0, 0] = 0
        env.u_pos[0, 0] = torch.tensor([44.0, 28.0])  # Outside TrapStakes at x=44
        env.b_pos[0, 7] = torch.tensor([40.0, 28.0])
        env.b_kind[0, 7] = 1  # TrapStakes
        env.b_alive[0, 7] = True
        acts = torch.full((1, U_MAX), ACT_HOLD_FIRE, dtype=torch.long)
        acts[0, 0] = ACT_GUARD_BLDG_0 + 7
        env.step(acts)
        self.assertLess(float(env.u_pos[0, 0, 0].item()), 43.5, "Guarding TrapStakes must move Ranger INWARD toward CC (38.2), not outward!")

        # 2. Live adapter: 5-element visibleEnemies hpPct + safe ground pickup harvesting
        issued: list = []
        with tempfile.TemporaryDirectory() as td:
            p = Path(td) / "micro_p2.onnx"
            export_micro_onnx(TacticalMicroPolicyNet(d_model=64, n_heads=4).eval(), p)
            ctrl = NeuralTacticalMicro(
                onnx_path=p,
                home_xy=(128.0, 128.0),
                home_reg=0,
                n_cells=256,
                chk_valid=np.zeros(64, dtype=bool),
                chk_edges=np.zeros((64, 2), dtype=np.int64),
                chk_static=np.zeros((64, 6), dtype=np.float32),
                dispatch_fn=lambda tool, args: issued.append((tool, args)),
                noise_mul=1.0,
            )
            parsed = {
                "cc": {"id": 1, "type": "CommandCenter", "x": 128.0, "y": 128.0, "hp": 5000, "enabled": True},
                "units": {
                    "Ranger": [{"id": 10, "type": "Ranger", "x": 132.0, "y": 128.0, "hp": 60, "enabled": True}],
                    "Soldier": [],
                    "Sniper": [],
                    "Heavy": [],
                },
                "buildings": {},
            }
            # 5-element enemy with 40% hp -> enemy_tokens[..., 4] == 0.40 and awake == 1.0!
            feed, _te, _bp, _bm = ctrl._build_tensors(parsed["units"]["Ranger"], [(142.0, 128.0, 2, 1, 0.40)], parsed, 0.25)
            self.assertAlmostEqual(float(feed["enemy_tokens"][0, 0, 4]), 0.40, places=2)
            self.assertAlmostEqual(float(feed["enemy_tokens"][0, 0, 5]), 1.00, places=2)

            # Safe ground pickup 10 cells away with no enemies -> idle Ranger dispatched to pick it up!
            obs_pk = {"visibleEnemies": [], "pickups": [["PickableGold", 142.0, 128.0]]}
            ctrl.step(obs_pk, parsed, now_t=50.0)
            self.assertGreaterEqual(ctrl.stats["pickups_dispatched"], 1)
            self.assertTrue(any(t == "move_units" and abs(float(a["x"]) - 142.0) < 1.0 for t, a in issued))

    def test_live_micro_5bug_bridge_fixes(self) -> None:
        """Regression test for the 5 live micro bridge fixes:
        1) `gameTimeMs` clock alignment (velocity, cooldowns, tick-0 `notify_macro_order` safety);
        2) Masking redundant `SetStrongest`/`SetNearest` no-ops;
        3) Masking `HoldFire` freeze during active colony threats when out of firing range;
        4) Under-construction (`enabled=False`) HP-drop alert & post-demolish alert transfer;
        5) Early (`n_u <= 8`) `PtrEnemy` redirection from distant sleepers onto active base intruders.
        """
        from tab_ai_prep.micro_sandbox import ACT_ATTACK_NEAREST, ACT_SET_NEAREST

        class _ForcedLogitsSess:
            def __init__(self, forced_top: int, second_best: int) -> None:
                self.forced_top = forced_top
                self.second_best = second_best

            def run(self, _outs, feed):
                n = feed["self_feat"].shape[0]
                lg = np.full((n, NUM_MICRO_ACTIONS), -10.0, dtype=np.float32)
                lg[:, self.second_best] = 1.0
                lg[:, self.forced_top] = 5.0
                return [lg]

        issued: list = []
        with tempfile.TemporaryDirectory() as td:
            p = Path(td) / "micro_5fix.onnx"
            export_micro_onnx(TacticalMicroPolicyNet(d_model=64, n_heads=4).eval(), p)
            ctrl = NeuralTacticalMicro(
                onnx_path=p,
                home_xy=(128.0, 128.0),
                home_reg=0,
                n_cells=256,
                chk_valid=np.zeros(64, dtype=bool),
                chk_edges=np.zeros((64, 2), dtype=np.int64),
                chk_static=np.zeros((64, 6), dtype=np.float32),
                dispatch_fn=lambda tool, args: issued.append((tool, args)),
                noise_mul=1.5,
            )

            # 1) Tick-0 gameTimeMs=0 + notify_macro_order must NOT poison macro_busy_until with wall time!
            parsed_t0 = {
                "cc": {"id": 1, "type": "CommandCenter", "x": 128.0, "y": 128.0, "hp": 5000, "enabled": True},
                "units": {
                    "Ranger": [{"id": 10, "type": "Ranger", "x": 132.0, "y": 128.0, "hp": 60, "enabled": True}],
                    "Soldier": [],
                    "Sniper": [],
                    "Heavy": [],
                },
                "buildings": {
                    "TentHouse": [
                        {"id": 20, "type": "TentHouse", "x": 136.0, "y": 128.0, "hp": 40, "enabled": False},
                        {"id": 21, "type": "TentHouse", "x": 120.0, "y": 128.0, "hp": 60, "enabled": True},
                    ]
                },
            }
            ctrl.step({"gameTimeMs": 0, "visibleEnemies": [[1, 146.0, 128.0, 1]]}, parsed_t0)
            ctrl.notify_macro_order([10], duration_s=2.0)
            self.assertLess(ctrl.macro_busy_until[10], 10.0, "Tick-0 notify_macro_order must stay in game-time seconds!")

            # 1b) True gameTimeMs velocity: enemy moves 0.90 cells over 300ms in-game -> 3.0 cells/s (not 4x dilated!)
            ctrl.step({"gameTimeMs": 300, "visibleEnemies": [[1, 145.1, 128.0, 1]]}, parsed_t0)
            self.assertAlmostEqual(float(ctrl.unit_last_step_t), 0.30, places=3)

            # 4a) Under-construction (`enabled=False`) building HP drop (40 -> 25) MUST trigger damage_reflex_alerts & bldg_under_atk_map!
            parsed_hit = {
                "cc": parsed_t0["cc"],
                "units": parsed_t0["units"],
                "buildings": {
                    "TentHouse": [
                        {"id": 20, "type": "TentHouse", "x": 136.0, "y": 128.0, "hp": 25, "enabled": False},
                        {"id": 21, "type": "TentHouse", "x": 120.0, "y": 128.0, "hp": 60, "enabled": True},
                    ]
                },
            }
            ctrl.step({"gameTimeMs": 600, "visibleEnemies": [[1, 138.0, 128.0, 1]]}, parsed_hit)
            self.assertGreaterEqual(ctrl.stats["damage_reflex_alerts"], 1)
            self.assertAlmostEqual(ctrl.bldg_under_atk_map.get(20, 0.0), 1.0, places=2)

            # 4b) Option A Legal Firewall Demolish:
            #     - Bitten Tent id=21 at (114, 128) with zombie at (112, 128) [d=2 < 4] MUST NOT get illegal Destroy!
            #     - Adjacent intact Tent id=22 at (118, 128) [d=4 from breach, d=6.0 >= 5.2 from zombie, Ranger far at 132]
            #       MUST get legal Destroy firewall cut, and breach alert pins to surviving building/CC!
            ctrl.bldg_under_atk_map.clear()
            issued.clear()
            parsed_fw = {
                "cc": parsed_t0["cc"],
                "units": parsed_t0["units"],  # Ranger at (132, 128) -> 18 cells from breach (unrescued!)
                "buildings": {
                    "TentHouse": [
                        {"id": 21, "type": "TentHouse", "x": 114.0, "y": 128.0, "hp": 10, "enabled": True},
                        {"id": 22, "type": "TentHouse", "x": 118.0, "y": 128.0, "hp": 60, "enabled": True},
                    ]
                },
            }
            ctrl.step({"gameTimeMs": 900, "visibleEnemies": [[1, 112.0, 128.0, 1]]}, parsed_fw)
            destroy_cmds = [a for t, a in issued if t == "issue_command" and a.get("commandName") == "ZX.Commands.Destroy"]
            self.assertEqual(len(destroy_cmds), 1, f"Expected 1 legal firewall Destroy, got {destroy_cmds}")
            self.assertEqual(destroy_cmds[0]["ids"], [22], "Must cut adjacent safe Tent (id=22), NOT bitten Tent (id=21) with enemy at d=2!")
            self.assertNotIn(21, ctrl.demolished_ids)
            self.assertIn(22, ctrl.demolished_ids)
            self.assertAlmostEqual(ctrl.bldg_under_atk_map.get(21, 0.0), 1.0, places=2)

            # 4c) When a defender IS within <= 6.5 cells rescuing the bitten Tent, do NOT demolish neighbor housing!
            issued.clear()
            parsed_rescued = {
                "cc": parsed_t0["cc"],
                "units": {
                    "Ranger": [{"id": 10, "type": "Ranger", "x": 117.0, "y": 128.0, "hp": 60, "enabled": True}],
                    "Soldier": [],
                    "Sniper": [],
                    "Heavy": [],
                },
                "buildings": {
                    "TentHouse": [
                        {"id": 21, "type": "TentHouse", "x": 114.0, "y": 128.0, "hp": 10, "enabled": True},
                        {"id": 23, "type": "TentHouse", "x": 119.0, "y": 128.0, "hp": 60, "enabled": True},
                    ]
                },
            }
            ctrl.step({"gameTimeMs": 1200, "visibleEnemies": [[1, 112.0, 128.0, 1]]}, parsed_rescued)
            destroy_cmds2 = [a for t, a in issued if t == "issue_command" and a.get("commandName") == "ZX.Commands.Destroy"]
            self.assertEqual(len(destroy_cmds2), 0, f"Should NOT cut neighbor Tent when defender is rescuing, got {destroy_cmds2}")

            # 2) Redundant SetStrongest (when prio==1) & SetNearest (when prio==0) MUST be masked even inside firing range!
            ctrl.unit_prio[10] = 1
            ctrl.sess = _ForcedLogitsSess(ACT_SET_STRONGEST, ACT_HOLD_FIRE)
            ctrl.bldg_under_atk_map.clear()
            before_strong = ctrl.neural_act_counts["SetStrongest"]
            ctrl.step({"gameTimeMs": 5000, "visibleEnemies": [[0, 136.0, 128.0, 1]]}, parsed_t0)
            self.assertEqual(ctrl.neural_act_counts["SetStrongest"], before_strong, "Redundant SetStrongest when prio==1 must be masked!")

            ctrl.unit_prio[10] = 0
            ctrl.sess = _ForcedLogitsSess(ACT_SET_NEAREST, ACT_HOLD_FIRE)
            before_near = ctrl.neural_act_counts["SetNearest"]
            ctrl.step({"gameTimeMs": 5300, "visibleEnemies": [[0, 136.0, 128.0, 1]]}, parsed_t0)
            self.assertEqual(ctrl.neural_act_counts["SetNearest"], before_near, "Redundant SetNearest when prio==0 must be masked!")

            # 3) HoldFire MUST be masked when active threat exists and unit is out of firing range (`md > ur`)!
            ctrl.sess = _ForcedLogitsSess(ACT_HOLD_FIRE, ACT_GUARD_BLDG_0)
            before_hf = ctrl.neural_act_counts["HoldFire"]
            before_pb = ctrl.neural_act_counts["PtrBldg"]
            # Active intruder at (119, 128) (dist 9 from CC -> awake; dist 13 from Ranger at (132, 128) > range 6.0)
            ctrl.step({"gameTimeMs": 6000, "visibleEnemies": [[1, 119.0, 128.0, 1]]}, parsed_t0)
            self.assertEqual(ctrl.neural_act_counts["HoldFire"], before_hf, "HoldFire must be masked under active threat when out of range!")
            self.assertEqual(ctrl.neural_act_counts["PtrBldg"], before_pb + 1)

            # 5) Early (`n_u <= 8`) PtrEnemy targeting distant sleeping zombie (148, 128) while active intruder is at (119, 128)
            #    MUST redirect attack-move onto the active intruder (119, 128), NOT march outward to (148, 128)!
            issued.clear()
            ctrl.unit_last_cmd_t.clear()
            ctrl.unit_last_goal.clear()
            # Ranger at (132, 128): closest enemy in slot 0 is sleeper at (148, 128) [d=16, b_d=12>11.5];
            # active intruder is at (119, 128) [d=13, b_d=1<=11.0] — place sleeper at (150, 128) [d=18] and intruder at (112, 128) [d=20, b_d=8]!
            # So slot 0 (nearest to Ranger) is sleeper (150, 128) [d=18, b_d=14>11.5], and active intruder is (112, 128) [b_d=8<=11.0]!
            ctrl.prev_enemies_xy = None
            ctrl.sess = _ForcedLogitsSess(ACT_ENGAGE_ENEMY_0, ACT_GUARD_BLDG_0)
            ctrl.step({"gameTimeMs": 10000, "visibleEnemies": [[0, 150.0, 128.0, 1], [1, 112.0, 128.0, 1]]}, parsed_t0)
            atk_cmds = [a for t, a in issued if t == "issue_command" and a.get("commandName") == "ZX.Commands.Attack"]
            self.assertEqual(len(atk_cmds), 1, f"Expected redirected attack onto active intruder, got {issued}")
            self.assertAlmostEqual(float(atk_cmds[0]["x"]), 112.0, places=1)

    def test_precontact_subcell_approach_detection_runner_mapping_and_fog_filter(self) -> None:
        """Verifies:
        - Sub-cell float + entity ID dual-horizon velocity detects slow creeping Walkers (0.25 c/s) approaching
          a Tent at d=13 cells BEFORE contact (`e_awake=True`), while motionless sleepers at d=13 stay `e_awake=False`;
        - `zt=1` (`ZombieMedium/Worker`) maps to Runner (`e_type=1`, `e_tok[..., 3] == 0.2`);
        - Far unwatched gray-fog zombies (`isWatched=0`, `d > 14` from base) are excluded from micro slots;
        - Unit previously on `"move"` entering firing range dispatches `ZX.Commands.Stop` once so it halts & shoots.
        """
        from tab_ai_prep.micro_sandbox import ACT_ATTACK_NEAREST

        class _ForcedAtkSess:
            def run(self, _outs, feed):
                n = feed["self_feat"].shape[0]
                lg = np.full((n, NUM_MICRO_ACTIONS), -10.0, dtype=np.float32)
                lg[:, ACT_ATTACK_NEAREST] = 5.0
                return [lg]

        issued: list = []
        with tempfile.TemporaryDirectory() as td:
            p = Path(td) / "micro_precontact.onnx"
            export_micro_onnx(TacticalMicroPolicyNet(d_model=64, n_heads=4).eval(), p)
            ctrl = NeuralTacticalMicro(
                onnx_path=p,
                home_xy=(128.0, 128.0),
                home_reg=0,
                n_cells=256,
                chk_valid=np.zeros(64, dtype=bool),
                chk_edges=np.zeros((64, 2), dtype=np.int64),
                chk_static=np.zeros((64, 6), dtype=np.float32),
                dispatch_fn=lambda tool, args: issued.append((tool, args)),
                noise_mul=1.0,
            )
            ctrl.sess = _ForcedAtkSess()
            parsed = {
                "cc": {"id": 1, "type": "CommandCenter", "x": 128.0, "y": 128.0, "hp": 5000, "enabled": True},
                "units": {
                    "Ranger": [{"id": 10, "type": "Ranger", "x": 130.0, "y": 128.0, "hp": 60, "enabled": True}],
                    "Soldier": [],
                    "Sniper": [],
                    "Heavy": [],
                },
                "buildings": {
                    "TentHouse": [{"id": 20, "type": "TentHouse", "x": 136.0, "y": 128.0, "hp": 60, "enabled": True}],
                },
            }

            # 1) Slow creeping Walker (eid=901, 0.25 c/s -> 0.075 cells per 0.30s tick) approaching Tent at d=13 cells,
            #    plus motionless sleeper Runner (eid=902, zt=1) at d=13 cells on opposite side (115, 128),
            #    plus far unwatched gray-fog zombie (eid=903, isWatched=0) at (170, 128) [d=34 > 14]!
            ctrl.step(
                {
                    "gameTimeMs": 1000,
                    "visibleEnemies": [
                        [0, 149.00, 128.0, 1, 100, "901"],
                        [1, 115.00, 128.0, 1, 100, "902"],
                        [2, 170.00, 128.0, 0, 100, "903"],
                    ],
                },
                parsed,
            )
            # Advance 2 ticks (0.60s total): eid=901 moved 0.15 cells west toward Tent (149.00 -> 148.92 -> 148.85)
            ctrl.step(
                {
                    "gameTimeMs": 1300,
                    "visibleEnemies": [
                        [0, 148.92, 128.0, 1, 100, "901"],
                        [1, 115.00, 128.0, 1, 100, "902"],
                        [2, 170.00, 128.0, 0, 100, "903"],
                    ],
                },
                parsed,
            )
            issued.clear()
            ctrl.unit_last_cmd_t.clear()
            ctrl.step(
                {
                    "gameTimeMs": 1600,
                    "visibleEnemies": [
                        [0, 148.85, 128.0, 1, 100, "901"],
                        [1, 115.00, 128.0, 1, 100, "902"],
                        [2, 170.00, 128.0, 0, 100, "903"],
                    ],
                },
                parsed,
            )
            # Far gray-fog eid=903 filtered out -> only 2 enemies remain; eid=901 is awake/approaching, eid=902 stays asleep!
            self.assertEqual(len(ctrl._last_e_awake), 2)
            self.assertTrue(bool(ctrl._last_e_awake[0]), "Slow creeping Walker approaching Tent at d=12.85 must be flagged awake!")
            self.assertFalse(bool(ctrl._last_e_awake[1]), "Motionless sleeper at d=13 must stay asleep!")
            # Ranger MUST intercept the approaching Walker (148.85, 128), NOT the closer motionless sleeper (115, 128)!
            atk_cmds = [a for t, a in issued if t == "issue_command" and a.get("commandName") == "ZX.Commands.Attack"]
            self.assertEqual(len(atk_cmds), 1, f"Expected pre-contact intercept on creeping Walker, got {issued}")
            self.assertGreater(float(atk_cmds[0]["x"]), 145.0)

            # 2) Verify `zt=1` (`ZombieMedium/Worker`) maps to Runner `e_type=1` (`e_tok[..., 3] == 0.2`)!
            feed, _te, _bp, _bm = ctrl._build_tensors(
                parsed["units"]["Ranger"],
                [(115.0, 128.0, 1, 1, 1.0, 902)],
                parsed,
                0.30,
                now_t=1.90,
            )
            self.assertAlmostEqual(float(feed["enemy_tokens"][0, 0, 3]), 0.20, places=3)

            # 3) Unit previously on pure `"move"` entering firing range (`<= 6.0`) dispatches `ZX.Commands.Stop` once!
            issued.clear()
            ctrl._record_unit_cmds([10], "move", 145.0, 128.0, 2.0)
            ctrl.step(
                {"gameTimeMs": 2500, "visibleEnemies": [[1, 134.0, 128.0, 1, 100, "904"]]},
                parsed,
            )
            stop_cmds = [a for t, a in issued if t == "issue_command" and a.get("commandName") == "ZX.Commands.Stop"]
            self.assertEqual(len(stop_cmds), 1, f"Unit on pure move entering range must Stop to shoot, got {issued}")

    def test_global_audit_priority_cmd_pause_track_unit_specs_and_is_wave(self) -> None:
        """Regression test for global-audit fixes in `live_neural_micro.py` & `live_tactical_micro.py`."""
        from tab_ai_prep.live_tactical_micro import UNIT_MAX_HP, UnlimitedTacticalMicro
        from tab_ai_prep.micro_sandbox import ACT_ATTACK_NEAREST, ACT_SET_NEAREST

        class _ForcedActionSess:
            def __init__(self, act: int) -> None:
                self.act = act

            def run(self, _outs, feed):
                n = feed["self_feat"].shape[0]
                lg = np.full((n, NUM_MICRO_ACTIONS), -10.0, dtype=np.float32)
                lg[:, self.act] = 5.0
                return [lg]

        issued: list = []
        with tempfile.TemporaryDirectory() as td:
            p = Path(td) / "micro_audit.onnx"
            export_micro_onnx(TacticalMicroPolicyNet(d_model=64, n_heads=4).eval(), p)
            ctrl = NeuralTacticalMicro(
                onnx_path=p,
                home_xy=(128.0, 128.0),
                home_reg=0,
                n_cells=256,
                chk_valid=np.zeros(64, dtype=bool),
                chk_edges=np.zeros((64, 2), dtype=np.int64),
                chk_static=np.zeros((64, 6), dtype=np.float32),
                dispatch_fn=lambda tool, args: issued.append((tool, args)),
                noise_mul=1.0,
            )
            parsed = {
                "cc": {"id": 1, "type": "CommandCenter", "x": 128.0, "y": 128.0, "hp": 5000, "enabled": True},
                "units": {
                    "Ranger": [],
                    "Soldier": [],
                    "Sniper": [{"id": 10, "type": "Sniper", "x": 132.0, "y": 128.0, "hp": 150, "enabled": True}],
                    "Heavy": [
                        {"id": 11, "type": "Lucifer", "x": 131.0, "y": 128.0, "hp": 250, "enabled": True},
                        {"id": 12, "type": "Titan", "x": 130.0, "y": 128.0, "hp": 400, "enabled": True},
                    ],
                },
                "buildings": {
                    "TrapBlades": [{"id": 50, "type": "TrapBlades", "x": 138.0, "y": 128.0, "hp": 175, "enabled": True}],
                },
            }

            # 1) Exact per-unit max HP (Lucifer 250/500=0.50, Titan 400/800=0.50) & TrapBlades (175/350=0.50),
            #    and `is_wave=1.0` must NOT force distant motionless sleepers to `e_awake=True`!
            ctrl.is_wave = 1.0
            all_u = ctrl._collect_all_units(parsed)
            feed, _te, _bp, _bm = ctrl._build_tensors(all_u, [(155.0, 128.0, 1, 1, 1.0, 777)], parsed, 0.25, now_t=10.0)
            self.assertAlmostEqual(float(feed["self_feat"][1, 4]), 0.50, places=2)  # Lucifer 250/500
            self.assertAlmostEqual(float(feed["self_feat"][2, 4]), 0.50, places=2)  # Titan 400/800
            trap_slots = [k for k in range(K_BLDG) if float(feed["bldg_tokens"][0, k, 5]) < -0.5]
            self.assertEqual(len(trap_slots), 1)
            self.assertAlmostEqual(float(feed["bldg_tokens"][0, trap_slots[0], 3]), 0.50, places=2)  # TrapBlades 175/350
            self.assertFalse(bool(ctrl._last_e_awake[0]), "is_wave=1.0 must not wake distant motionless sleepers!")

            # 2) Priority actions dispatch exact vanilla `SetTargetPriorityStrongest` / `SetTargetPriorityNearest`!
            ctrl.is_wave = 0.0
            ctrl.sess = _ForcedActionSess(ACT_SET_STRONGEST)
            ctrl.step({"gameTimeMs": 1000, "visibleEnemies": [[2, 136.0, 128.0, 1, 100, "801"]]}, parsed)
            cmd_names = [a.get("commandName") for t, a in issued if t == "issue_command"]
            self.assertIn("ZX.Commands.SetTargetPriorityStrongest", cmd_names)
            self.assertNotIn("ZX.Commands.TargetStrongest", cmd_names)

            issued.clear()
            ctrl.sess = _ForcedActionSess(ACT_SET_NEAREST)
            # Inside the 4.0s anti-ping-pong cooldown, toggling immediately back at +0.3s is suppressed
            ctrl.step({"gameTimeMs": 1300, "visibleEnemies": [[2, 135.7, 128.0, 1, 100, "801"]]}, parsed)
            cmd_names_cd = [a.get("commandName") for t, a in issued if t == "issue_command"]
            self.assertNotIn("ZX.Commands.SetTargetPriorityNearest", cmd_names_cd)

            issued.clear()
            ctrl.step({"gameTimeMs": 5500, "visibleEnemies": [[2, 135.5, 128.0, 1, 100, "801"]]}, parsed)
            cmd_names2 = [a.get("commandName") for t, a in issued if t == "issue_command"]
            self.assertIn("ZX.Commands.SetTargetPriorityNearest", cmd_names2)
            self.assertNotIn("ZX.Commands.TargetNearest", cmd_names2)

            # 3) Paused tick & duplicate gameTimeMs tick must preserve `_enemy_track` velocity instead of zeroing!
            ctrl.step({"gameTimeMs": 5800, "visibleEnemies": [[2, 135.2, 128.0, 1, 100, "801"]]}, parsed)
            vx_before = ctrl._enemy_track[801][6]
            self.assertLess(vx_before, -0.3)
            issued.clear()
            ctrl.step({"paused": True, "gameTimeMs": 5800, "visibleEnemies": [[2, 135.2, 128.0, 1, 100, "801"]]}, parsed)
            ctrl.step({"paused": False, "gameTimeMs": 5800, "visibleEnemies": [[2, 135.2, 128.0, 1, 100, "801"]]}, parsed)
            self.assertEqual(len(issued), 0)
            self.assertAlmostEqual(ctrl._enemy_track[801][6], vx_before, places=5)

            # 4) UnlimitedTacticalMicro: Lucifer max HP == 500 & gameTimeMs alignment in notify_macro_order
            self.assertEqual(UNIT_MAX_HP["Lucifer"], 500)
            rule_micro = UnlimitedTacticalMicro(
                home_xy=(128.0, 128.0),
                home_reg=0,
                n_cells=256,
                chk_valid=np.zeros(64, dtype=bool),
                chk_edges=np.zeros((64, 2), dtype=np.int64),
                chk_static=np.zeros((64, 6), dtype=np.float32),
                dispatch_fn=lambda _t, _a: None,
            )
            rule_micro.step({"gameTimeMs": 5000, "visibleEnemies": []}, parsed)
            rule_micro.notify_macro_order([10], duration_s=4.0)
            self.assertAlmostEqual(rule_micro.macro_busy_until[10], 9.0, places=2)

            # 5) Wave 3 regressions:
            #    - _LIVE_UNIT_SPECS exact vanilla Soldier=3.0/Sniper=10.0 activity & Lucifer/Titan windup/cd;
            #    - use_silent_move restricted to calm early Soldier only (Sniper/wave Soldier use Attack);
            #    - _pickup_first_try cleared on threat so calm resumption doesn't falsely blacklist;
            #    - full clock-rollback reset + UnlimitedTacticalMicro pre-step notify_macro_order no-op.
            from tab_ai_prep.live_neural_micro import _LIVE_UNIT_SPECS
            self.assertEqual(_LIVE_UNIT_SPECS["SoldierRegular"], (120.0, 5.0, 3.0, 0.20, 0.30))
            self.assertEqual(_LIVE_UNIT_SPECS["Sniper"], (150.0, 8.0, 10.0, 1.66, 0.54))
            self.assertEqual(_LIVE_UNIT_SPECS["Lucifer"], (500.0, 3.5, 10.0, 0.05, 0.45))
            self.assertEqual(_LIVE_UNIT_SPECS["Titan"], (800.0, 9.0, 20.0, 0.08, 0.12))

            # Early calm Soldier uses move_units on slot 0; Sniper uses Attack; wave Soldier uses Attack!
            issued.clear()
            ctrl.sess = _ForcedActionSess(ACT_GUARD_BLDG_0)
            ctrl._reset_clock_state()
            parsed_sn = {
                "cc": parsed["cc"],
                "units": {
                    "Ranger": [],
                    "Soldier": [{"id": 21, "type": "SoldierRegular", "x": 140.0, "y": 128.0, "hp": 120, "enabled": True}],
                    "Sniper": [{"id": 22, "type": "Sniper", "x": 140.0, "y": 130.0, "hp": 150, "enabled": True}],
                    "Heavy": [],
                },
                "buildings": {},
            }
            ctrl.is_wave = 0.0
            ctrl.step({"gameTimeMs": 2000, "visibleEnemies": [[1, 148.0, 128.0, 1, 100, "910"]]}, parsed_sn)
            self.assertTrue(any(t == "move_units" and 21 in a["ids"] for t, a in issued), f"Calm early Soldier should silent-move to CC: {issued}")
            self.assertTrue(any(t == "issue_command" and a.get("commandName") == "ZX.Commands.Attack" and 22 in a["ids"] for t, a in issued), f"Sniper should Attack-move to CC: {issued}")
            issued.clear()
            ctrl._reset_clock_state()
            ctrl.is_wave = 1.0
            ctrl.step({"gameTimeMs": 2000, "visibleEnemies": [[1, 148.0, 128.0, 1, 100, "910"]]}, parsed_sn)
            self.assertTrue(any(t == "issue_command" and a.get("commandName") == "ZX.Commands.Attack" and 21 in a["ids"] for t, a in issued), f"Wave Soldier should Attack-move to CC: {issued}")

            # 2.0s real-TAB bite-interval half-life on bldg_under_atk_map
            ctrl.bldg_under_atk_map[1] = 1.0
            ctrl.step({"gameTimeMs": 4000, "visibleEnemies": []}, parsed_sn)
            self.assertAlmostEqual(ctrl.bldg_under_atk_map.get(1, 0.0), 0.50, places=2)

            # _pickup_first_try cleared during active threat
            ctrl._pickup_first_try[(135.0, 128.0)] = 0.1
            ctrl.bldg_under_atk_map[1] = 1.0
            ctrl.step({"gameTimeMs": 20000, "visibleEnemies": [], "pickups": [["Crate", 135.0, 128.0]]}, parsed_sn)
            self.assertEqual(len(ctrl._pickup_first_try), 0)

            # Rollback clears demolished_ids, macro_cell_activity, unit_prio, etc.
            ctrl.demolished_ids.add(999)
            ctrl._demolish_sent_t[999] = 15.0
            ctrl.macro_cell_activity[(3, 3)] = 50
            ctrl.unit_prio[21] = 1
            ctrl.step({"gameTimeMs": 1000, "visibleEnemies": []}, parsed_sn)
            self.assertNotIn(999, ctrl.demolished_ids)
            self.assertEqual(len(ctrl.macro_cell_activity), 0)
            self.assertEqual(ctrl.unit_prio.get(21), None)

            # Pre-step notify_macro_order must NOT poison macro_busy_until with wall-clock time.time()
            fresh_rule = UnlimitedTacticalMicro(
                home_xy=(128.0, 128.0), home_reg=0, n_cells=256,
                chk_valid=np.zeros(64, dtype=bool), chk_edges=np.zeros((64, 2), dtype=np.int64),
                chk_static=np.zeros((64, 6), dtype=np.float32), dispatch_fn=lambda _t, _a: None,
            )
            fresh_rule.notify_macro_order([10], duration_s=4.0)
            self.assertNotIn(10, fresh_rule.macro_busy_until)

            # 6) Hybrid calm-period 360° perimeter patrol + Runner WatchRange-safe early placement clearance + safe scout gating
            patrol_issued: list = []
            chk_v5 = np.zeros(64, dtype=bool)
            chk_e5 = np.zeros((64, 2), dtype=np.int64)
            chk_s5 = np.zeros((64, 6), dtype=np.float32)
            for ci_5 in range(5):
                ang_5 = -np.pi + ci_5 * (2.0 * np.pi / 5.0)
                chk_v5[ci_5] = True
                chk_e5[ci_5] = (0, ci_5 + 1)
                chk_s5[ci_5, 1] = 128.0 + np.cos(ang_5) * 20.0
                chk_s5[ci_5, 2] = 128.0 + np.sin(ang_5) * 20.0
            ctrl_p = NeuralTacticalMicro(
                onnx_path=p,
                home_xy=(128.0, 128.0),
                home_reg=0,
                n_cells=256,
                chk_valid=chk_v5,
                chk_edges=chk_e5,
                chk_static=chk_s5,
                dispatch_fn=lambda tool, args: patrol_issued.append((tool, args)),
                noise_mul=1.0,
            )
            ctrl_p.sess = _ForcedActionSess(ACT_HOLD_FIRE)
            parsed_5 = {
                "cc": {"id": 1, "type": "CommandCenter", "x": 128.0, "y": 128.0, "hp": 5000, "enabled": True},
                "units": {
                    "Ranger": [
                        {"id": 101 + k, "type": "Ranger", "x": 128.0 + k, "y": 128.0, "hp": 60, "enabled": True}
                        for k in range(4)
                    ],
                    "Soldier": [{"id": 201, "type": "SoldierRegular", "x": 128.0, "y": 128.0, "hp": 120, "enabled": True}],
                    "Sniper": [],
                    "Heavy": [],
                },
                "buildings": {},
            }
            # Calm HoldFire with 4 Rangers + 1 Soldier across 5 open sectors:
            # 4 Rangers MUST get ZX.Commands.Patrol arcs & Soldier gets silent move_units inner goalkeeper post!
            ctrl_p.step({"gameTimeMs": 1000, "visibleEnemies": []}, parsed_5)
            patrol_rangers = {
                a["ids"][0] for t, a in patrol_issued
                if t == "issue_command" and a.get("commandName") == "ZX.Commands.Patrol"
            }
            sol_moves = [a for t, a in patrol_issued if t == "move_units" and 201 in a.get("ids", [])]
            self.assertEqual(len(patrol_rangers), 4, f"All 4 calm Rangers must patrol 4 open sectors: {patrol_issued}")
            self.assertEqual(len(sol_moves), 1, f"Starting Soldier must cover 5th open sector silently: {patrol_issued}")
            # Must NOT strip 1 of 4 starting Rangers to scout when 5 sectors are open!
            self.assertEqual(ctrl_p.get_macro_squad(parsed_5, "scout"), [])
            # Early fallback placement clearance must exceed vanilla Runner WatchRange (6.0)!
            _p_res, fb_res = ctrl_p.get_placement_safety_args("ZX.Entities.Sawmill", parsed_5, 28)
            _p_tes, fb_tes = ctrl_p.get_placement_safety_args("ZX.Entities.EnergyWoodTower", parsed_5, 28)
            _p_inf, fb_inf = ctrl_p.get_placement_safety_args("ZX.Entities.WoodWorkshop", parsed_5, 28)
            self.assertGreaterEqual(float(fb_res["minEnemyClearance"]), 7.0)
            self.assertGreaterEqual(float(fb_tes["minEnemyClearance"]), 7.0)
            self.assertGreaterEqual(float(fb_inf["minEnemyClearance"]), 7.5)

            # 7) Local-first threat gating: 1 stray awake zombie on the East flank (152, 128) must ONLY engage the nearby
            #    East Ranger (140, 128), while the far West Ranger (114, 128) stays on West patrol instead of crossing the base!
            local_issued: list = []
            ctrl_loc = NeuralTacticalMicro(
                onnx_path=p,
                home_xy=(128.0, 128.0),
                home_reg=0,
                n_cells=256,
                chk_valid=chk_v5,
                chk_edges=chk_e5,
                chk_static=chk_s5,
                dispatch_fn=lambda tool, args: local_issued.append((tool, args)),
                noise_mul=1.0,
            )
            ctrl_loc.sess = _ForcedActionSess(ACT_ATTACK_NEAREST)
            parsed_loc = {
                "cc": {"id": 1, "type": "CommandCenter", "x": 128.0, "y": 128.0, "hp": 5000, "enabled": True},
                "units": {
                    "Ranger": [
                        {"id": 301, "type": "Ranger", "x": 140.0, "y": 128.0, "hp": 60, "enabled": True},  # East guard (12 cells from East zombie)
                        {"id": 302, "type": "Ranger", "x": 114.0, "y": 128.0, "hp": 60, "enabled": True},  # West guard (38 cells away!)
                    ],
                    "Soldier": [],
                    "Sniper": [],
                    "Heavy": [],
                },
                "buildings": {
                    "TentHouse": [{"id": 401, "type": "TentHouse", "x": 144.0, "y": 128.0, "hp": 60, "enabled": True}],
                },
            }
            # East zombie at (152, 128) [8 cells from East Tent -> active, 12 cells from East Ranger, 38 cells from West Ranger]
            ctrl_loc.step({"gameTimeMs": 1000, "visibleEnemies": [[1, 152.0, 128.0, 1, 100, "991"]]}, parsed_loc)
            east_atks = [a for t, a in local_issued if t == "issue_command" and a.get("commandName") == "ZX.Commands.Attack" and 301 in a.get("ids", [])]
            west_atks = [a for t, a in local_issued if t == "issue_command" and a.get("commandName") == "ZX.Commands.Attack" and 302 in a.get("ids", [])]
            west_pats = [a for t, a in local_issued if t == "issue_command" and a.get("commandName") == "ZX.Commands.Patrol" and 302 in a.get("ids", [])]
            self.assertEqual(len(east_atks), 1, f"East Ranger must intercept East stray: {local_issued}")
            self.assertEqual(len(west_atks), 0, f"West Ranger must NOT abandon West flank for East stray: {local_issued}")
            self.assertGreaterEqual(len(west_pats), 1, f"West Ranger must keep patrolling West flank: {local_issued}")

    def test_micro_v3_fog_hazards_pickups_pierce_regen_and_live_bridge(self) -> None:
        """Verifies Micro v3 upgrades:
        1) Strict vanilla fog vision (zero +4.0 unit / 13.0 tent / 24-cell black-fog radar cheat);
        2) Mutant (ActAware=10) wakes on gunfire, Giant (ActAware=0) stays DEAF, DoomVillage (e_type=7) spawns Runners
           and reserves Top-16 hazard slots 14..15;
        3) Ground Pickup (b_kind_code=-0.5) sprint + collection (+2.5 reward) & live v3_mode bridge;
        4) Collinear Ballista piercing (hits aligned 2nd enemy, misses off-axis enemy) & exact LifeRegenFactor;
        5) Authentic 4-Runner infection cascade on destroyed 60-HP TentHouse & real engine LayerActivity readout.
        """
        from tab_ai_prep.micro_sandbox import (
            BLDG_KIND_BALLISTA,
            BLDG_KIND_CIVIL,
            BLDG_KIND_PICKUP,
            MAX_STEPS,
            NOISE_GRID_N,
            NUM_SCENARIOS,
        )

        self.assertEqual(NUM_SCENARIOS, 11)

        # 1. Strict vanilla fog vision: awake Runner at d=10 from Ranger (Watch=8) and d=10 from Tent (Watch=6) MUST be HIDDEN!
        env = BatchMicroSandbox(batch_size=2, device="cpu", seed=303)
        env.reset()
        env.map_vis_mul[:] = 1.0
        env.u_alive[:] = False
        env.b_alive[:] = False
        env.e_alive[:] = False
        env.e_awake[:] = False
        env.e_explored[:] = False

        env.b_alive[:, 0] = True
        env.b_pos[:, 0] = torch.tensor([10.0, 10.0])  # CC far away at (10,10)
        env.b_alive[:, 1] = True
        env.b_kind[:, 1] = BLDG_KIND_CIVIL
        env.b_pos[:, 1] = torch.tensor([35.0, 28.0])  # Tent (Watch=6)
        env.u_alive[:, 0] = True
        env.u_type[:, 0] = 0  # Ranger (Watch=8)
        env.u_pos[:, 0] = torch.tensor([35.0, 28.0])

        # Awake Runner at (45, 28) -> d=10.0 > Ranger Watch(8) and Tent Watch(6) -> MUST NOT be visible in black fog!
        env.e_alive[:, 0] = True
        env.e_awake[:, 0] = True
        env.e_type[:, 0] = 1
        env.e_pos[:, 0] = torch.tensor([45.0, 28.0])
        obs_fog = env.get_obs()
        self.assertFalse(bool(obs_fog["enemy_mask"][0, 0].any().item()), "Awake zombie at d=10 beyond WatchRange=8 must stay hidden in black fog!")
        self.assertAlmostEqual(float(obs_fog["self_feat"][0, 0, 34].item()), 0.0, places=3)

        # Move enemy into d=7.5 <= Ranger Watch(8) -> NOW visible!
        env.e_pos[:, 0] = torch.tensor([42.5, 28.0])
        obs_vis = env.get_obs()
        self.assertTrue(bool(obs_vis["enemy_mask"][0, 0, 0].item()))

        # 2. Mutant (e_type=5, ActAware=10) wakes on noise, Giant (e_type=6, ActAware=0) stays DEAF, DoomVillage (e_type=7) spawns Runners!
        env.reset()
        env.map_noise_mul[:] = 1.0
        env.map_vis_mul[:] = 1.0
        env.u_alive[:] = False
        env.u_alive[0, 0] = True
        env.u_type[0, 0] = 1
        env.u_pos[0, 0] = torch.tensor([28.0, 28.0])
        env.b_alive[0, 1:] = False
        env.e_alive[:] = False
        env.e_awake[:] = False
        env.e_explored[:] = False
        env.e_delay_steps[:] = 0
        env.e_is_outer_sea[:] = False
        env.e_nest_pool[:] = 0
        env.e_nest_cd[:] = 0.0
        # Place Mutant(5), Giant(6), DoomVillage(7) at d=16 (outside WatchRange, inside Mutant/DoomVillage hearing!)
        env.e_alive[0, :3] = True
        env.e_type[0, 0] = 5  # Mutant
        env.e_type[0, 1] = 6  # Giant (DEAF!)
        env.e_type[0, 2] = 7  # DoomVillage
        env.e_pos[0, 0] = torch.tensor([44.0, 28.0])
        env.e_pos[0, 1] = torch.tensor([12.0, 28.0])
        env.e_pos[0, 2] = torch.tensor([28.0, 44.0])
        env.e_hp[0, :3] = torch.tensor([4000.0, 10000.0, 1000.0])
        env.e_max_hp[0, :3] = torch.tensor([4000.0, 10000.0, 1000.0])
        env.e_nest_pool[0, 2] = 6
        env.e_explored[0, :3] = True
        env.e_last_seen_pos[0, :3] = env.e_pos[0, :3]
        # Blast huge LayerActivity at (28,28) and trigger hearing poll on step 1
        env.step_idx[:] = 0
        env.e_poll_phase[0, :3] = 31  # (step_idx=1 + 31) % 32 == 0!
        gx, gy = 28 >> 2, 28 >> 2
        env.layer_activity[0, gy * NOISE_GRID_N + gx] = 500
        env.step(torch.full((2, U_MAX), ACT_HOLD_FIRE, dtype=torch.long))
        self.assertTrue(bool(env.e_awake[0, 0].item()), "Mutant (ActAware=10) must wake from loud noise at d=16!")
        self.assertFalse(bool(env.e_awake[0, 1].item()), "Giant (ActAware=0) MUST stay 100% DEAF to gunfire noise!")
        self.assertGreater(int(env.e_alive[0].sum().item()), 3, "Triggered DoomVillage must spawn awake Runners!")

        # 3. Ground Pickup sprint + collection (+2.5 reward) & 4-Runner TentHouse infection cascade
        env.reset()
        env.u_alive[:] = False
        env.u_alive[0, 0] = True
        env.u_type[0, 0] = 0
        env.u_pos[0, 0] = torch.tensor([34.0, 28.0])
        env.b_alive[0, 1:] = False
        env.b_alive[0, 6] = True
        env.b_kind[0, 6] = BLDG_KIND_PICKUP
        env.b_pos[0, 6] = torch.tensor([36.0, 28.0])  # 2.0 cells away -> 1 step of Ranger (1.0c) puts d=1.0 <= 1.5!
        env.e_alive[:] = False
        obs_pk = env.get_obs()
        self.assertAlmostEqual(float(obs_pk["bldg_tokens"][0, 0, 6, 5].item()), -0.5, places=3)
        acts_pk = torch.full((2, U_MAX), ACT_HOLD_FIRE, dtype=torch.long)
        acts_pk[0, 0] = ACT_GUARD_BLDG_0 + 6
        env.step(acts_pk)
        self.assertFalse(bool(env.b_alive[0, 6].item()), "Ranger sprinting onto Pickup must collect it!")
        self.assertAlmostEqual(float(env.ep_pickups_collected[0].item()), 1.0, places=2)

        # 4. Collinear Ballista piercing + exact Soldier vs Ranger LifeRegenFactor
        env.reset()
        env.u_alive[:] = False
        env.u_alive[0, :2] = True
        env.u_type[0, 0] = 0  # Ranger (60 HP, regen 0.01 -> 0.6/s = 0.15/step)
        env.u_type[0, 1] = 1  # Soldier (120 HP, regen 0.04 -> 4.8/s = 1.20/step)
        env.u_hp[0, 0], env.u_max_hp[0, 0] = 30.0, 60.0
        env.u_hp[0, 1], env.u_max_hp[0, 1] = 60.0, 120.0
        env.u_pos[0, :2] = torch.tensor([[10.0, 10.0], [10.0, 12.0]])
        env.b_alive[0, 1:] = False
        env.b_alive[0, 7] = True
        env.b_kind[0, 7] = BLDG_KIND_BALLISTA
        env.b_pos[0, 7] = torch.tensor([30.0, 28.0])
        env.b_turret_cd[:] = 0.0
        env.e_alive[:] = False
        env.e_awake[:] = False
        env.e_alive[0, :3] = True
        env.e_awake[0, :3] = True
        env.e_type[0, :3] = 2  # Chubbies (500 HP)
        env.e_hp[0, :3] = 500.0
        env.e_max_hp[0, :3] = 500.0
        env.e_pos[0, 0] = torch.tensor([35.0, 28.0])  # Primary at +x (d=5)
        env.e_pos[0, 1] = torch.tensor([36.8, 28.1])  # Collinear behind primary (d=6.8, proj=1.8, perp=0.1 -> PIERCED!)
        env.e_pos[0, 2] = torch.tensor([30.0, 34.0])  # Perpendicular at +y (d=6 -> MUST NOT be pierced!)
        env.step(torch.full((2, U_MAX), ACT_HOLD_FIRE, dtype=torch.long))
        self.assertLess(float(env.e_hp[0, 0].item()), 400.0)
        self.assertLess(float(env.e_hp[0, 1].item()), 400.0, "Collinear enemy behind primary must be pierced!")
        self.assertAlmostEqual(float(env.e_hp[0, 2].item()), 500.0, places=1, msg="Perpendicular enemy must NOT be pierced!")
        # Exact vanilla `CLife.OnUpdate` regen (`ceil(Life * LifeRegenFactor) * (DT/2.0)` after 2.0s OOC):
        # Ranger: ceil(0.6)=1 -> +0.125/step; Soldier: ceil(4.8)=5 -> +0.625/step!
        self.assertAlmostEqual(float(env.u_hp[0, 0].item()), 30.125, places=3)
        self.assertAlmostEqual(float(env.u_hp[0, 1].item()), 60.625, places=3)
        # Verify 2.0s (8-step) out-of-combat regen delay blocks healing right after taking damage!
        env.u_last_dmg_step[0, 1] = env.step_idx[0]
        hp_pre_ooc = float(env.u_hp[0, 1].item())
        env.step(torch.full((2, U_MAX), ACT_HOLD_FIRE, dtype=torch.long))
        self.assertAlmostEqual(float(env.u_hp[0, 1].item()), hp_pre_ooc, places=3, msg="Must NOT regen within 2.0s of damage!")

        # 4b. Audit P0-1 & P0-2 guards:
        #     (a) S8 AFK timeout MUST NOT earn a win (`won == False`) when inner expansion targets remain!
        #     (b) Gray-fog remembered zombie MUST NOT leak live `e_awake` flip and MUST clear when last-seen cell is watched empty!
        env_g = BatchMicroSandbox(batch_size=2, device="cpu", seed=99, scenario_probs=(0.0, 0.0, 0.0, 0.0, 0.0, 0.0, 0.0, 0.0, 1.0, 0.0))
        env_g.step_idx[:] = MAX_STEPS - 1
        _, _, d_s8, info_s8 = env_g.step(torch.full((2, U_MAX), ACT_HOLD_FIRE, dtype=torch.long))
        self.assertTrue(bool(d_s8.all().item()))
        self.assertFalse(bool(info_s8["won"].any().item()), "AFK timeout on S8 with live expand targets MUST NOT win!")

        env_g.reset()
        env_g.map_vis_mul[:] = 1.0
        env_g.b_pos[0, 0] = torch.tensor([10.0, 10.0])  # Move CC away so WatchRange=16 doesn't watch (46,46)/(50,50)
        env_g.b_alive[0, 1:] = False
        env_g.u_alive[0] = False
        env_g.u_alive[0, 0] = True
        env_g.u_type[0, 0] = 0
        env_g.u_pos[0, 0] = torch.tensor([10.0, 10.0])
        env_g.e_alive[0] = False
        env_g.e_alive[0, 0] = True
        env_g.e_type[0, 0] = 5  # Mutant explored in gray fog
        env_g.e_explored[0, 0] = True
        env_g.e_awake[0, 0] = True  # Woke up unseen in gray fog!
        env_g.e_last_seen_awake[0, 0] = False
        env_g.e_pos[0, 0] = torch.tensor([50.0, 50.0])
        env_g.e_last_seen_pos[0, 0] = torch.tensor([46.0, 46.0])
        obs_gf = env_g.get_obs()
        self.assertAlmostEqual(float(obs_gf["self_feat"][0, 0, 34].item()), 0.0, places=3, msg="Gray-fog awake flip must NOT leak to sf[34]!")
        # Move unit to watch empty last_seen_pos (46, 46) while mutant is at (50, 50) (>8c away): stale ghost clears!
        env_g.u_pos[0, 0] = torch.tensor([40.0, 46.0])  # d to (46,46)=6<=8, d to (50,50)=10.77>8
        env_g.get_obs()
        self.assertFalse(bool(env_g.e_explored[0, 0].item()), "Stale gray-fog ghost must clear once last_seen_pos is watched empty!")

        # 5. Live NeuralTacticalMicro(v3_mode=True): DoomVillage(zt=8) retained, Mutant/Giant/DoomVillage normalized /7 & /10,
        #    real engine LayerActivity (`u["noise"]`), Pickup token (-0.5) + native move_units dispatch!
        issued_v3: list = []
        with tempfile.TemporaryDirectory() as td:
            p_v3 = Path(td) / "tab_exp_micro_v3_0.onnx"
            export_micro_onnx(TacticalMicroPolicyNet(d_model=64, n_heads=4).eval(), p_v3)
            ctrl_v3 = NeuralTacticalMicro(
                onnx_path=p_v3,
                home_xy=(128.0, 128.0),
                home_reg=0,
                n_cells=256,
                chk_valid=np.zeros(64, dtype=bool),
                chk_edges=np.zeros((64, 2), dtype=np.int64),
                chk_static=np.zeros((64, 6), dtype=np.float32),
                dispatch_fn=lambda tool, args: issued_v3.append((tool, args)),
                noise_mul=1.0,
            )
            self.assertTrue(ctrl_v3.v3_mode)
            parsed_v3 = {
                "cc": {"id": 1, "type": "CommandCenter", "x": 128.0, "y": 128.0, "hp": 5000, "enabled": True},
                "units": {
                    "Ranger": [{"id": 10, "type": "Ranger", "x": 134.0, "y": 128.0, "hp": 60, "enabled": True, "noise": 45.0}],
                    "Soldier": [],
                    "Sniper": [],
                    "Heavy": [],
                },
                "buildings": {},
            }
            # 10 close Walkers + 1 explored DoomVillage (zt=8, is_wat=0 at d=20) + 1 Pickup crate!
            enemies_v3 = [(137.0 + k * 0.3, 128.0, 0, 1, 1.0, 100 + k) for k in range(10)]
            enemies_v3.append((148.0, 128.0, 8, 0, 1.0, 999))  # DoomVillage in gray fog!
            feed_v3, _te, _bp, _bm = ctrl_v3._build_tensors(
                parsed_v3["units"]["Ranger"],
                enemies_v3,
                parsed_v3,
                0.25,
                now_t=5.0,
                raw_pickups=[["PickableGold", 140.0, 128.0]],
            )
            # Real engine LayerActivity readout: 45.0 / 30.0 = 1.50
            self.assertAlmostEqual(float(feed_v3["self_feat"][0, 12]), 1.50, places=3)
            # DoomVillage (e_type=7 -> 7/7=1.0, rank=8 -> 8/10=0.8) MUST be reserved in Top-16 slot 14!
            self.assertAlmostEqual(float(feed_v3["enemy_tokens"][0, 14, 3]), 1.0, places=3)
            self.assertAlmostEqual(float(feed_v3["enemy_tokens"][0, 14, 7]), 0.8, places=3)
            # Pickup encoded in bldg_tokens[..., 5] == -0.5!
            pk_slots_v3 = [k for k in range(K_BLDG) if -0.75 < float(feed_v3["bldg_tokens"][0, k, 5]) < -0.25]
            self.assertEqual(len(pk_slots_v3), 1)

            # Force ACT_GUARD_BLDG on pickup slot -> dispatches silent move_units directly to (140, 128)!
            class _PickSess:
                def __init__(self, act: int) -> None:
                    self.act = act

                def run(self, _outs, feed):
                    n = feed["self_feat"].shape[0]
                    lg = np.full((n, NUM_MICRO_ACTIONS), -10.0, dtype=np.float32)
                    lg[:, self.act] = 5.0
                    return [lg]

            ctrl_v3.sess = _PickSess(ACT_GUARD_BLDG_0 + pk_slots_v3[0])
            ctrl_v3.step(
                {"gameTimeMs": 6000, "visibleEnemies": [[8, 148.0, 128.0, 0, 100, "999"]], "pickups": [["PickableGold", 140.0, 128.0]]},
                parsed_v3,
            )
            self.assertTrue(any(t == "move_units" and abs(float(a["x"]) - 140.0) < 0.5 for t, a in issued_v3))

    def test_so2_equivariant_move_head_antipodal_symmetry_and_zero_drift(self) -> None:
        """Verifies SO(2) equivariant vector directional head has zero compass bias & exact antipodal symmetry."""
        policy = TacticalMicroPolicyNet(d_model=64, n_heads=4).eval()
        # With open passability (pass_rays == 1.0), every opposite compass pair (d, d+4) averages to exact move_gate!
        sf = torch.randn((4, SELF_FEAT_DIM))
        sf[:, 13:21] = 1.0
        et = torch.randn((4, K_ENEMY, ENEMY_FEAT_DIM))
        em = torch.ones((4, K_ENEMY), dtype=torch.bool)
        at = torch.randn((4, K_ALLY, ALLY_FEAT_DIM))
        am = torch.ones((4, K_ALLY), dtype=torch.bool)
        bt = torch.randn((4, K_BLDG, BLDG_FEAT_DIM))
        bm = torch.ones((4, K_BLDG), dtype=torch.bool)
        with torch.no_grad():
            emb, logits = policy.encode_and_logits_flat(sf, et, em, at, am, bt, bm)
            gate = policy.move_gate_head(emb).squeeze(-1)
            m8 = logits[:, 2:10]
            for d in range(4):
                avg_pair = 0.5 * (m8[:, d] + m8[:, d + 4])
                self.assertTrue(torch.allclose(avg_pair, gate, atol=1e-5))
            # Blocking ray 0 (pass_ray[0]=0.0) strictly lowers logit[2] relative to open ray 0!
            sf_blk = sf.clone()
            sf_blk[:, 13] = 0.0
            _, logits_blk = policy.encode_and_logits_flat(sf_blk, et, em, at, am, bt, bm)
            self.assertTrue((logits_blk[:, 2] < logits[:, 2]).all())
            # Zero-vector scene (all relative vectors 0, all masks empty) -> all 8 compass moves strictly identical!
            sf_z = torch.zeros((2, SELF_FEAT_DIM))
            sf_z[:, 13:21] = 1.0
            _, logits_z = policy.encode_and_logits_flat(
                sf_z,
                torch.zeros((2, K_ENEMY, ENEMY_FEAT_DIM)),
                torch.zeros((2, K_ENEMY), dtype=torch.bool),
                torch.zeros((2, K_ALLY, ALLY_FEAT_DIM)),
                torch.zeros((2, K_ALLY), dtype=torch.bool),
                torch.zeros((2, K_BLDG, BLDG_FEAT_DIM)),
                torch.zeros((2, K_BLDG), dtype=torch.bool),
            )
            self.assertTrue(torch.allclose(logits_z[:, 2:10], logits_z[:, 2:3].expand(-1, 8), atol=1e-6))

    def test_micro_v4_s9_quarry_clear_360_envelope_and_zero_rule_hijack(self) -> None:
        """Verifies Micro v4 80x80 S9 Quarry-Pocket Clearing + 360° Sector-Envelope Rollup + Zero Rule Hijack."""
        from tab_ai_prep.micro_sandbox import ARENA_SIZE, CC_POS, MAX_STEPS

        self.assertAlmostEqual(ARENA_SIZE, 80.0, places=1)
        self.assertEqual(CC_POS, (40.0, 40.0))

        # 1. S9 spawns sprawling 16-building colony (growing to 24), 4R+1S/5R+1S, and requires Quarry pocket clear!
        env9 = BatchMicroSandbox(
            batch_size=8,
            device="cpu",
            seed=20261223,
            scenario_probs=(0.0, 0.0, 0.0, 0.0, 0.0, 0.0, 0.0, 0.0, 0.0, 1.0),
        )
        obs9 = env9.reset()
        self.assertTrue((env9.scenario_id == 9).all())
        self.assertEqual(int(env9.b_alive[0].sum().item()), 16)
        self.assertFalse(torch.isnan(obs9["bldg_tokens"]).any())

        # Scratched inner colony house (`slot 10`) MUST roll up its damaged HP ratio into one of the 7 perimeter tokens!
        env9.b_hp[0, 10] = 15.0  # 15 / 60 = 0.25
        obs9_hit = env9.get_obs()
        min_tok_hp = float(obs9_hit["bldg_tokens"][0, 0, 1:K_BLDG, 3].min().item())
        self.assertAlmostEqual(min_tok_hp, 0.25, places=2)

        # AFK timeout on S9 MUST lose (`won == False`) when Quarry pocket Walkers remain!
        env9.step_idx[:] = MAX_STEPS - 1
        _, _, d9, info9 = env9.step(torch.full((8, U_MAX), ACT_HOLD_FIRE, dtype=torch.long))
        self.assertTrue(bool(d9.all().item()))
        self.assertFalse(bool(info9["won"].any().item()))

        # Clearing Quarry-pocket Walkers with a Ranger at `_s9_pocket_pos` unlocks `s9_pocket_secured` (+5.0 bonus)!
        env9.reset()
        env9.e_alive[0] = False
        env9.u_pos[0, 0] = env9._s9_pocket_pos[0].clone()
        _, rew9, _, _ = env9.step(torch.full((8, U_MAX), ACT_HOLD_FIRE, dtype=torch.long))
        self.assertTrue(bool(env9.s9_pocket_secured[0].item()))
        self.assertGreater(float(rew9[0, 0].item()), 2.0)

        # 2. Live `v4_mode`: 360° sector-envelope covers ALL open sectors & dispatches `PtrEnemy` onto a 9.5c
        #    sleeping slow Walker at a Stone vein WITHOUT `calm_patrol_ids` hijacking the unit!
        class _EngageSlot0Sess:
            def run(self, _outs, feed):
                n = feed["self_feat"].shape[0]
                lg = np.full((n, NUM_MICRO_ACTIONS), -10.0, dtype=np.float32)
                lg[:, ACT_ENGAGE_ENEMY_0] = 5.0
                return [lg]

        issued_v4: list = []
        with tempfile.TemporaryDirectory() as td:
            p_v4 = Path(td) / "tab_exp_micro_v4_0.onnx"
            export_micro_onnx(TacticalMicroPolicyNet(d_model=64, n_heads=4).eval(), p_v4)
            ctrl_v4 = NeuralTacticalMicro(
                onnx_path=p_v4,
                home_xy=(128.0, 128.0),
                home_reg=0,
                n_cells=256,
                chk_valid=np.zeros(64, dtype=bool),
                chk_edges=np.zeros((64, 2), dtype=np.int64),
                chk_static=np.zeros((64, 6), dtype=np.float32),
                dispatch_fn=lambda tool, args: issued_v4.append((tool, args)),
                noise_mul=1.0,
            )
            self.assertTrue(ctrl_v4.v4_mode)
            ctrl_v4.sess = _EngageSlot0Sess()
            # 25 East tents + 1 West Ballista -> all 7 angular perimeter tokens must be populated (`bldg_mask` all True!)
            east_tents = [
                {"id": 100 + k, "type": "TentHouse", "x": 134.0 + (k % 5) * 2.0, "y": 122.0 + (k // 5) * 3.0, "hp": 60, "enabled": True}
                for k in range(25)
            ]
            parsed_v4 = {
                "cc": {"id": 1, "type": "CommandCenter", "x": 128.0, "y": 128.0, "hp": 5000, "enabled": True},
                "units": {
                    "Ranger": [{"id": 10, "type": "Ranger", "x": 138.0, "y": 128.0, "hp": 60, "enabled": True}],
                    "Soldier": [],
                    "Sniper": [],
                    "Heavy": [],
                },
                "buildings": {
                    "TentHouse": east_tents,
                    "Ballista": [{"id": 500, "type": "Ballista", "x": 115.0, "y": 128.0, "hp": 1000, "enabled": True}],
                },
            }
            feed_v4, _, _, bm_v4 = ctrl_v4._build_tensors(
                parsed_v4["units"]["Ranger"],
                [(147.5, 128.0, 0, 1, 1.0, 701)],
                parsed_v4,
                0.25,
                now_t=1.0,
            )
            self.assertTrue(bool(bm_v4.all()), f"All 8 sector-envelope tokens should cover open 360° perimeter: {bm_v4}")
            self.assertIn(0.5, feed_v4["bldg_tokens"][0, :, 5].tolist())

            # Sleeping slow Walker at (147.5, 128.0) [d=9.5c from Ranger at (138, 128) > u_range+1.5=7.5c]:
            # v4 MUST execute ZX.Commands.Attack toward (147.5, 128.0) instead of hijacking to ZX.Commands.Patrol!
            ctrl_v4.step({"gameTimeMs": 1500, "visibleEnemies": [[0, 147.5, 128.0, 1, 100, "701"]]}, parsed_v4)
            atk_v4 = [a for t, a in issued_v4 if t == "issue_command" and a.get("commandName") == "ZX.Commands.Attack"]
            pat_v4 = [a for t, a in issued_v4 if t == "issue_command" and a.get("commandName") == "ZX.Commands.Patrol"]
            self.assertEqual(len(atk_v4), 1, f"v4 must dispatch PtrEnemy attack onto 9.5c Stone-pocket Walker: {issued_v4}")
            self.assertEqual(len(pat_v4), 0, f"v4 must NOT hijack PtrEnemy into rule Patrol: {issued_v4}")

            # Regression test (`live_run72a/b/d`): 8 awake zombies woken 28c SE outside base must NOT trigger
            # colony-wide `is_breach_emergency` and yank the NW base Ranger or inner Soldier 40c off post!
            from tab_ai_prep.micro_sandbox import ACT_ATTACK_NEAREST as _ACT_ATK_NEAR

            class _AtkNearestSess:
                def run(self, _outs, feed):
                    n = int(feed["self_feat"].shape[0])
                    lg = np.full((n, NUM_MICRO_ACTIONS), -10.0, dtype=np.float32)
                    lg[:, _ACT_ATK_NEAR] = 8.0
                    return [lg]

            issued_iso: list = []
            ctrl_iso = NeuralTacticalMicro(
                onnx_path=p_v4,
                home_xy=(128.0, 128.0),
                home_reg=0,
                n_cells=256,
                chk_valid=np.zeros(64, dtype=bool),
                chk_edges=np.zeros((64, 2), dtype=np.int64),
                chk_static=np.zeros((64, 6), dtype=np.float32),
                dispatch_fn=lambda tool, args: issued_iso.append((tool, args)),
                noise_mul=1.0,
            )
            ctrl_iso.sess = _AtkNearestSess()
            parsed_iso = {
                "cc": {"id": 1, "type": "CommandCenter", "x": 128.0, "y": 128.0, "hp": 5000, "enabled": True},
                "units": {
                    "Ranger": [
                        {"id": 11, "type": "Ranger", "x": 120.0, "y": 122.0, "hp": 60, "enabled": True},  # NW base guard
                        {"id": 12, "type": "Ranger", "x": 154.0, "y": 154.0, "hp": 60, "enabled": True},  # SE expedition unit
                    ],
                    "Soldier": [
                        {"id": 13, "type": "SoldierRegular", "x": 130.0, "y": 128.0, "hp": 120, "enabled": True},  # Inner CC guard
                    ],
                    "Sniper": [],
                    "Heavy": [],
                },
                "buildings": {
                    "Sawmill": [{"id": 201, "type": "Sawmill", "x": 122.0, "y": 122.0, "hp": 200, "enabled": True}],
                },
            }
            # Prime velocity tracker (t=1.0s -> t=1.5s) so 8 SE zombies at (160, 160) are moving/awake (`e_min_b_d > 45c`)!
            vis_t1 = [[0, 160.5 + 0.3 * k, 160.5, 1, 100, str(800 + k)] for k in range(8)]
            vis_t2 = [[0, 159.5 + 0.3 * k, 159.5, 1, 100, str(800 + k)] for k in range(8)]
            ctrl_iso.step({"gameTimeMs": 1000, "visibleEnemies": vis_t1}, parsed_iso)
            issued_iso.clear()
            ctrl_iso.step({"gameTimeMs": 1500, "visibleEnemies": vis_t2}, parsed_iso)
            # Neither NW Ranger (11) nor inner Soldier (13) may receive an Attack order out to SE (x > 145, y > 145)!
            for _t, a in issued_iso:
                ids_a = a.get("ids") or []
                if (11 in ids_a or 13 in ids_a) and float(a.get("x", 0.0)) > 145.0 and float(a.get("y", 0.0)) > 145.0:
                    self.fail(f"Far SE outer pack must NOT drag NW guard/inner Soldier across base: {issued_iso}")

    def test_v4_4_outer_zombie_sea_fog_rays_and_patrol_sweep(self) -> None:
        """Verifies Micro v4_4:
        1) 8-ray fog-aware passability (explored=1.0, unexplored black fog=0.30, rock=0.0) in both sandbox & live adapter;
        2) Real sleeping outer wilderness sea (slots 40..55) never triggers at t=0, never blocks peaceful objective clear,
           and wakes/increments `outer_sea_woken` when a unit kites outward into dark fog;
        3) Rolling-window 7-sector sweep coverage & obstacle-grinding detection (`u_stuck_steps`).
        """
        from tab_ai_prep.micro_sandbox import CC_POS

        # 1. Sandbox fog-aware rays + outer sea invariants
        env = BatchMicroSandbox(batch_size=8, device="cpu", seed=20261224, scenario_probs=(0.0, 0.0, 0.0, 0.0, 1.0))
        obs = env.reset()
        # Outer sea spawns sleeping & unexplored with ZERO awake outer-sea enemies at t=0!
        self.assertGreater(int(env.e_is_outer_sea.sum().item()), 40)
        self.assertFalse(bool((env.e_is_outer_sea & env.e_awake).any().item()))

        # Place unit 0 in arena 0 at (50, 40) near explored boundary (clear outer buildings to isolate fog vs rock rays!)
        env.u_alive[0] = False
        env.u_alive[0, 0] = True
        env.u_type[0, 0] = 0
        env.u_pos[0, 0] = torch.tensor([50.0, 40.0])
        env.b_alive[0, 1:] = False
        env.obs_circles[0] = torch.tensor([[50.0, 45.5, 4.0], [5.0, 5.0, 1.0], [5.0, 10.0, 1.0]])  # Large rock directly South (+y) covering all 3 samples
        env.explored_grid[0] = False
        # Mark West (x <= 52) explored, East (x > 52) unexplored black fog!
        env.explored_grid[0] = env.noise_cell_xy[:, 0] <= 52.0
        rays = env._compute_8ray_passability()[0, 0]
        # Dir 4 (-x, West -> explored & clear) == 1.0; Dir 0 (+x, East -> unexplored black fog) == 0.30; Dir 2 (+y, South -> rock) == 0.0!
        self.assertAlmostEqual(float(rays[4].item()), 1.0, places=2)
        self.assertAlmostEqual(float(rays[0].item()), 0.30, places=2)
        self.assertAlmostEqual(float(rays[2].item()), 0.0, places=2)
        # Solid building right at `dist=2.5c` West `(47.5, 40.0)` occludes near-step sample (`1.0 -> 2/3 = 0.67`):
        env.b_alive[0, 1] = True
        env.b_kind[0, 1] = 0
        env.b_pos[0, 1] = torch.tensor([47.5, 40.0])
        rays_b = env._compute_8ray_passability()[0, 0]
        self.assertAlmostEqual(float(rays_b[4].item()), 2.0 / 3.0, places=2)

        # Walking directly into a rock for 5 steps increments `u_stuck_steps` & `ep_stuck_steps`!
        env.e_alive[0] = False
        env.u_pos[0, 0] = torch.tensor([50.0, 42.9])
        env.obs_circles[0, 0] = torch.tensor([50.0, 45.5, 2.0])
        acts = torch.full((8, U_MAX), ACT_HOLD_FIRE, dtype=torch.long)
        acts[0, 0] = ACT_MOVE_0 + 2  # Move South (+y) straight into rock!
        for _ in range(5):
            _, _, _, info = env.step(acts)
        self.assertGreaterEqual(int(env.u_stuck_steps[0, 0].item()), 4)
        self.assertGreater(float(info["stuck_steps"][0].item()), 0.0)

        # Untouched sleeping outer sea MUST NOT block S4 completion once all scenario enemies are dead,
        # whereas walking into an outer sea zombie wakes it and increments `outer_sea_woken`!
        env2 = BatchMicroSandbox(batch_size=2, device="cpu", seed=20261224, scenario_probs=(0.0, 0.0, 0.0, 0.0, 1.0))
        env2.reset()
        # Env 0: kill all non-outer-sea enemies, leave outer sea sleeping -> wins cleanly after step 12!
        env2.e_alive[0, :40] = False
        env2.e_delay_steps[0] = 0
        env2.step_idx[0] = 12
        # Env 1: teleport Ranger right next to a sleeping outer sea zombie -> must wake & increment `outer_sea_woken`!
        sea_idx1 = int(torch.nonzero(env2.e_is_outer_sea[1], as_tuple=False)[0].item())
        env2.u_pos[1, 0] = env2.e_pos[1, sea_idx1] + torch.tensor([2.0, 0.0])
        _, _, d2, info2 = env2.step(torch.full((2, U_MAX), ACT_HOLD_FIRE, dtype=torch.long))
        self.assertTrue(bool(d2[0].item()))
        self.assertTrue(bool(info2["won"][0].item()))
        self.assertGreaterEqual(float(info2["outer_sea_woken"][1].item()), 1.0)

        # 2. Live `NeuralTacticalMicro` v4_4 fog-aware 8-ray obs parity (`explored32` -> 1.0 explored / 0.30 black fog / 0.0 rock)
        with tempfile.TemporaryDirectory() as td:
            p44 = Path(td) / "tab_exp_micro_v4_4.onnx"
            export_micro_onnx(TacticalMicroPolicyNet(d_model=64, n_heads=4).eval(), p44)
            terr = np.zeros((256, 256), dtype=np.uint8)
            objs = np.zeros((256, 256), dtype=np.uint8)
            objs[131:138, 126:131] = 1  # OBJ_MOUNTAIN directly South (+y) of (128, 128)
            ctrl44 = NeuralTacticalMicro(
                onnx_path=p44,
                home_xy=(128.0, 128.0),
                home_reg=0,
                n_cells=256,
                chk_valid=np.zeros(64, dtype=bool),
                chk_edges=np.zeros((64, 2), dtype=np.int64),
                chk_static=np.zeros((64, 6), dtype=np.float32),
                dispatch_fn=lambda _t, _a: None,
                map_terrain=terr,
                map_objects=objs,
                noise_mul=1.0,
            )
            self.assertTrue(ctrl44.v4_4_mode)
            self.assertTrue(ctrl44.fog_rays)
            exp32 = np.zeros((32, 32), dtype=np.float32)
            exp32[:, :16] = 100.0  # West half (x < 128) explored, East half (x >= 128) black fog!
            rays_live = ctrl44._compute_8ray_passability_live(np.array([[128.0, 128.0]], dtype=np.float32), explored32=exp32)[0]
            self.assertAlmostEqual(float(rays_live[4]), 1.0, places=2)   # West -> explored clear
            self.assertAlmostEqual(float(rays_live[0]), 0.30, places=2)  # East -> unexplored black fog
            self.assertLess(float(rays_live[2]), 0.15)                   # South -> mountain blocked

    def test_v5_1_large_swarm_s10_anti_pingpong_bystander_and_dt_jitter(self) -> None:
        from tab_ai_prep.micro_sandbox import (
            ACT_ATTACK_NEAREST,
            ACT_HOLD_FIRE,
            ACT_SET_NEAREST,
            ACT_SET_STRONGEST,
            GOAL_CLEAR_PUSH,
        )

        # 1. S10_LargeSwarmFreeFire spawns 12 mixed units (5 Snipers + 3 Soldiers + 2 Rangers + 2 Thanatos) & 36-zombie wave cleanly
        probs_s10 = tuple(1.0 if i == 10 else 0.0 for i in range(11))
        env10 = BatchMicroSandbox(batch_size=4, device="cpu", seed=20261260, scenario_probs=probs_s10, exact_atomic_cmds=True, randomize_dt=True)
        self.assertTrue((env10.scenario_id == 10).all())
        self.assertTrue((env10.u_alive.sum(dim=-1) == 12).all())
        self.assertTrue((env10.e_alive[:, :36].all()))
        self.assertFalse(env10.e_is_outer_sea.any())

        # 2. Priority cooldown tracking (1:1 with live_neural_micro mask) + AttackMove GOAL_CLEAR_PUSH movement
        env_p = BatchMicroSandbox(batch_size=1, device="cpu", seed=20261261, scenario_probs=(1.0,), exact_atomic_cmds=True, randomize_dt=False)
        env_p.e_alive[:] = False
        env_p.u_alive[:] = False
        env_p.u_alive[0, 0] = True
        env_p.u_type[0, 0] = 2  # Sniper
        env_p.u_pos[0, 0] = torch.tensor([40.0, 40.0])
        env_p.goal_type[0] = GOAL_CLEAR_PUSH
        env_p.goal_pos[0] = torch.tensor([55.0, 40.0])
        env_p.get_obs()
        acts_sw = torch.full((1, U_MAX), ACT_HOLD_FIRE, dtype=torch.long)
        acts_sw[0, 0] = ACT_SET_STRONGEST
        env_p.step(acts_sw)
        self.assertEqual(int(env_p.u_prio[0, 0].item()), 1)
        self.assertEqual(int(env_p.u_prio_cd[0, 0].item()), 16)
        x0 = float(env_p.u_pos[0, 0, 0].item())
        acts_am = torch.full((1, U_MAX), ACT_HOLD_FIRE, dtype=torch.long)
        acts_am[0, 0] = ACT_ATTACK_NEAREST
        env_p.step(acts_am)
        self.assertGreater(float(env_p.u_pos[0, 0, 0].item()), x0 + 0.2)

        # 3. Bitten-building bystander penalty MUST NOT punish a Ranger reloading inside firing range (`d=4.5 <= 6.0`),
        #    while strictly penalizing an idle Ranger standing outside range (`d=7.5 > 6.0`)!
        env_b = BatchMicroSandbox(batch_size=2, device="cpu", seed=20261262, scenario_probs=(1.0,), exact_atomic_cmds=True, randomize_dt=False)
        env_b.e_alive[:] = False
        env_b.u_alive[:] = False
        env_b.u_alive[:, 0] = True
        env_b.u_type[:, 0] = 0  # Ranger (range 6.0)
        env_b.u_cd[:, 0] = 0.60  # Reloading -> firing=False!
        env_b.b_alive[:, 1:] = False
        env_b.b_pos[:, 0] = torch.tensor([40.0, 40.0])
        env_b.b_under_atk[:, 0] = 1.0  # Actively bitten (> 0.25 after 0.5x decay -> 0.50 > 0.25!)
        env_b.u_pos[0, 0] = torch.tensor([44.5, 40.0])  # Arena 0: INSIDE range (`d=4.5 <= 6.0`) -> 0 penalty!
        env_b.u_pos[1, 0] = torch.tensor([47.5, 40.0])  # Arena 1: OUTSIDE range (`d=7.5 > 6.0`) -> -0.045 penalty!
        env_b.get_obs()
        _, rew_b, _, _ = env_b.step(torch.full((2, U_MAX), ACT_HOLD_FIRE, dtype=torch.long))
        self.assertGreater(float(rew_b[0, 0].item()), float(rew_b[1, 0].item()) + 0.035)


if __name__ == "__main__":
    unittest.main()
