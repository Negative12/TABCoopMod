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


if __name__ == "__main__":
    unittest.main()
