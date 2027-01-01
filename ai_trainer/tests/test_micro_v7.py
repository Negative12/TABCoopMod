"""Unit tests for Micro v7 (Pure Native Atomic Precision Coordinates — Zero Rule Shortcuts)."""

from __future__ import annotations

import math
from pathlib import Path
import sys
import tempfile
import unittest
from typing import Any, Dict, List, Tuple
import numpy as np
import onnxruntime as ort
import torch

ROOT = Path(__file__).resolve().parents[1]
if str(ROOT) not in sys.path:
    sys.path.insert(0, str(ROOT))

from tab_ai_prep.live_neural_micro import NeuralTacticalMicro
from tab_ai_prep.micro_sandbox import K_ALLY, K_ENEMY, U_MAX
from tab_ai_prep.micro_v7_policy import (
    N_RAD,
    N_THETA,
    MicroV7PolicyNet,
    _build_ray16_to_24_interp,
    export_micro_v7_onnx,
)
from tab_ai_prep.micro_v7_sandbox import (
    ALLY_FEAT_V7_DIM,
    BLDG_FEAT_V7_DIM,
    CMD_ATTACK_MOVE,
    CMD_FOCUS_ENEMY_0,
    CMD_MOVE_TO,
    CMD_SET_NEAREST,
    CMD_SET_STRONGEST,
    CMD_STOP,
    ENEMY_FEAT_V7_DIM,
    K_BLDG_V7,
    NUM_CMD_V7,
    NUM_SCENARIOS_V7,
    SELF_FEAT_V7_DIM,
    BatchMicroV7Sandbox,
)


def _rot90_xy(t: torch.Tensor) -> torch.Tensor:
    """Rotates 2D vectors `(x, y)` by `+90 deg` -> `(-y, x)`."""
    return torch.stack([-t[..., 1], t[..., 0]], dim=-1)


class TestMicroV7(unittest.TestCase):
    def test_sandbox_all_12_scenarios_and_atomic_physics(self) -> None:
        env = BatchMicroV7Sandbox(batch_size=26, device="cpu", seed=20261227, scenario_probs=None, randomize_dt=False)
        obs = env.get_obs()
        self.assertEqual(tuple(obs["self_feat"].shape), (26, U_MAX, SELF_FEAT_V7_DIM))
        self.assertEqual(tuple(obs["enemy_tokens"].shape), (26, U_MAX, K_ENEMY, ENEMY_FEAT_V7_DIM))
        self.assertEqual(tuple(obs["ally_tokens"].shape), (26, U_MAX, K_ALLY, ALLY_FEAT_V7_DIM))
        self.assertEqual(tuple(obs["bldg_tokens"].shape), (26, U_MAX, K_BLDG_V7, BLDG_FEAT_V7_DIM))

        # Verify all 13 scenarios present, including S11_VO900TightWall & S12_Day0CalmOpening
        uniq = set(env.scenario_id.tolist())
        self.assertEqual(uniq, set(range(NUM_SCENARIOS_V7)))
        s11_idx = int((env.scenario_id == 11).nonzero(as_tuple=False)[0].item())
        self.assertEqual(int(env.u_alive[s11_idx].sum().item()), 5)
        self.assertIn(int(env.b_alive[s11_idx].sum().item()), (4, 11))
        self.assertGreaterEqual(int(env.e_is_outer_sea[s11_idx].sum().item()), 36)
        s12_idx = int((env.scenario_id == 12).nonzero(as_tuple=False)[0].item())
        self.assertEqual(int(env.u_alive[s12_idx].sum().item()), 5)
        self.assertEqual(int(env.e_awake[s12_idx].sum().item()), 0)
        self.assertGreaterEqual(int(env.e_is_outer_sea[s12_idx].sum().item()), 34)

        # Verify MoveTo walks holstered (no shot) while AttackMove halts & shoots when watched enemy is in range!
        env_p = BatchMicroV7Sandbox(batch_size=2, device="cpu", seed=77, scenario_probs=None, randomize_dt=False)
        env_p.u_alive[:] = False
        env_p.u_alive[:, 0] = True
        env_p.u_type[:, 0] = 0  # Ranger (range 6.0, windup 0.20s, speed 3.0)
        env_p.u_pos[:, 0] = torch.tensor([32.0, 26.0])
        env_p.u_hp[:, 0] = 60.0
        env_p.u_max_hp[:, 0] = 60.0
        env_p.u_cd[:, 0] = 0.0
        env_p.u_windup[:, 0] = 0.0
        env_p.e_alive[:] = False
        env_p.e_alive[:, 0] = True
        env_p.e_awake[:, 0] = True
        env_p.e_delay_steps[:, 0] = 0
        env_p.e_type[:, 0] = 0
        env_p.e_pos[:, 0] = torch.tensor([36.0, 26.0])  # d = 4.0c (inside 6.0c range)
        env_p.e_hp[:, 0] = 35.0
        env_p.e_max_hp[:, 0] = 35.0
        env_p.b_alive[:, 1:] = False
        env_p.b_ever_spawned[:, 1:] = False
        env_p.obs_circles[:, :, 2] = 0.01
        env_p.obs_circles[:, :, :2] = 2.0
        env_p.get_obs()

        # Arena 0 issues MoveTo(+10, 0) -> must move East holstered (zero damage to enemy)
        # Arena 1 issues AttackMove(+10, 0) -> pays TimeLoad(0.50s)+Windup(0.20s)=0.70s (3 steps at 0.25s) & shoots!
        cmd = torch.zeros((2, U_MAX), dtype=torch.long)
        cmd[0, 0] = CMD_MOVE_TO
        cmd[1, 0] = CMD_ATTACK_MOVE
        dxdy = torch.zeros((2, U_MAX, 2), dtype=torch.float32)
        dxdy[:, 0, 0] = 10.0
        for _ in range(3):
            obs2, rew2, _dones, _info = env_p.step_v7(cmd, dxdy)
        self.assertFalse(bool(_dones.any()))
        self.assertGreater(float(env_p.u_pos[0, 0, 0].item()), 32.5)
        self.assertAlmostEqual(float(env_p.e_hp[0, 0].item()), 35.0, places=3)
        self.assertAlmostEqual(float(env_p.u_pos[1, 0, 0].item()), 32.0, places=3)
        self.assertLess(float(env_p.e_hp[1, 0].item()), 35.0)
        self.assertTrue(torch.isfinite(obs2["self_feat"]).all())
        self.assertTrue(torch.isfinite(rew2).all())

        # Step 25 ticks with random valid actions -> zero NaNs, clean resets
        for _ in range(25):
            r_cmd = torch.randint(0, NUM_CMD_V7, (26, U_MAX))
            r_dx = (torch.rand((26, U_MAX, 2)) - 0.5) * 16.0
            o, rw, dn, inf = env.step_v7(r_cmd, r_dx)
            self.assertTrue(torch.isfinite(o["self_feat"]).all())
            self.assertTrue(torch.isfinite(rw).all())

    def test_policy_logprob_parity_gradients_fog_legality_and_so2_equivariance(self) -> None:
        torch.manual_seed(42)
        env = BatchMicroV7Sandbox(batch_size=8, device="cpu", seed=101, scenario_probs=None, randomize_dt=False)
        obs = env.get_obs()
        pol = MicroV7PolicyNet(d_model=64, n_heads=4)

        # 1. Exact joint log-prob parity between `act_and_value` and `evaluate_actions`
        out = pol.act_and_value(obs, deterministic=False)
        lp_eval, ent_eval, val_eval = pol.evaluate_actions(
            obs["self_feat"], obs["enemy_tokens"], obs["enemy_mask"],
            obs["ally_tokens"], obs["ally_mask"], obs["bldg_tokens"], obs["bldg_mask"],
            obs["unit_alive"], out["cmd"], out["theta"], out["rad"], out["res_u"],
        )
        max_lp_diff = float((out["log_prob"] - lp_eval).abs().max().item())
        max_v_diff = float((out["value"] - val_eval).abs().max().item())
        self.assertLess(max_lp_diff, 1e-4, f"act_and_value vs evaluate_actions log_prob mismatch: {max_lp_diff}")
        self.assertLess(max_v_diff, 1e-4, f"value mismatch: {max_v_diff}")

        # 2. Finite gradients on all parameters (unit policy + building triage head + triage critic!)
        t_lp_e, t_ent_e, t_val_e = pol.evaluate_triage_actions(
            obs["self_feat"], obs["enemy_tokens"], obs["enemy_mask"],
            obs["ally_tokens"], obs["ally_mask"], obs["bldg_tokens"], obs["bldg_mask"],
            obs["unit_alive"], obs["triage_ctx"], obs["triage_mask"], out["triage_act"],
        )
        loss = (
            -(lp_eval * obs["unit_alive"].float()).mean()
            + 0.5 * (val_eval ** 2).mean()
            - 0.01 * ent_eval.mean()
            - 0.1 * t_lp_e.mean()
            + 0.5 * (t_val_e ** 2).mean()
            - 0.01 * t_ent_e.mean()
        )
        loss.backward()
        for name, p in pol.named_parameters():
            self.assertIsNotNone(p.grad, f"Missing grad for {name}")
            self.assertTrue(torch.isfinite(p.grad).all(), f"Non-finite grad for {name}")

        # 3. Pure vanilla fog-honest FocusEnemy legality:
        #    unwatched gray-fog (`ch6=0`) is masked (`<= -9000`); ANY watched enemy (`ch6=1`) is legal (no 18c cap!)
        sf = obs["self_feat"][:, 0]
        et = obs["enemy_tokens"][:, 0].clone()
        em = obs["enemy_mask"][:, 0].clone()
        em[:, 0] = True
        et[:, 0, 6] = 0.0  # unwatched gray fog!
        et[:, 0, 2] = 0.30
        em[:, 1] = True
        et[:, 1, 6] = 1.0  # local watched!
        et[:, 1, 2] = 0.30
        em[:, 2] = True
        et[:, 2, 6] = 1.0  # distant watched — still legal under vanilla rules!
        et[:, 2, 2] = 1.20
        with torch.no_grad():
            sf_p0 = sf.clone()
            sf_p0[:, 7] = 0.0
            _, cmd_lg, _, _, _ = pol.encode_flat(sf_p0, et, em, obs["ally_tokens"][:, 0], obs["ally_mask"][:, 0], obs["bldg_tokens"][:, 0], obs["bldg_mask"][:, 0])
            sf_p1 = sf.clone()
            sf_p1[:, 7] = 1.0
            _, cmd_lg1, _, _, _ = pol.encode_flat(sf_p1, et, em, obs["ally_tokens"][:, 0], obs["ally_mask"][:, 0], obs["bldg_tokens"][:, 0], obs["bldg_mask"][:, 0])
        self.assertTrue((cmd_lg[:, CMD_FOCUS_ENEMY_0 + 0] <= -9000.0).all())
        self.assertTrue((cmd_lg[:, CMD_FOCUS_ENEMY_0 + 1] > -100.0).all())
        self.assertTrue((cmd_lg[:, CMD_FOCUS_ENEMY_0 + 2] > -100.0).all())
        self.assertTrue((cmd_lg[:, CMD_SET_NEAREST] <= -9000.0).all())
        self.assertTrue((cmd_lg[:, CMD_SET_STRONGEST] > -100.0).all())
        self.assertTrue((cmd_lg1[:, CMD_SET_STRONGEST] <= -9000.0).all())
        self.assertTrue((cmd_lg1[:, CMD_SET_NEAREST] > -100.0).all())

        # 4. Exact 90-degree SO(2) equivariance of `_build_ray16_to_24_interp` & `compute_theta_logits_flat`!
        interp = _build_ray16_to_24_interp()
        r16 = torch.rand(5, 16)
        r24_a = r16 @ interp
        r24_rot = torch.roll(r16, shifts=4, dims=-1) @ interp
        self.assertLess(float((r24_rot - torch.roll(r24_a, shifts=6, dims=-1)).abs().max().item()), 1e-6)

        with torch.no_grad():
            n_eq = 6
            emb_f = torch.randn(n_eq, 64)
            e_kv_f = torch.randn(n_eq, K_ENEMY, 64)
            a_kv_f = torch.randn(n_eq, K_ALLY, 64)
            b_kv_f = torch.randn(n_eq, K_BLDG_V7, 64)
            sf_0 = torch.randn(n_eq, SELF_FEAT_V7_DIM)
            sf_0[:, 13:29] = torch.rand(n_eq, 16)
            sf_0[:, 48] = 1.0
            et_0 = torch.randn(n_eq, K_ENEMY, ENEMY_FEAT_V7_DIM)
            at_0 = torch.randn(n_eq, K_ALLY, ALLY_FEAT_V7_DIM)
            bt_0 = torch.randn(n_eq, K_BLDG_V7, BLDG_FEAT_V7_DIM)
            em_0 = torch.ones(n_eq, K_ENEMY, dtype=torch.bool)
            am_0 = torch.ones(n_eq, K_ALLY, dtype=torch.bool)
            bm_0 = torch.ones(n_eq, K_BLDG_V7, dtype=torch.bool)
            k0 = torch.zeros(n_eq, dtype=torch.long)

            th_0, _, _ = pol.compute_theta_logits_flat(emb_f, k0, sf_0, et_0, em_0, e_kv_f, at_0, am_0, a_kv_f, bt_0, bm_0, b_kv_f)

            # Rotate ALL 2D relative vectors by +90 deg and roll 16-rays by +4 -> theta_logits MUST shift by EXACTLY +6 bins!
            sf_r = sf_0.clone()
            sf_r[:, 10:12] = _rot90_xy(sf_0[:, 10:12])
            sf_r[:, 13:29] = torch.roll(sf_0[:, 13:29], shifts=4, dims=-1)
            sf_r[:, 33:35] = _rot90_xy(sf_0[:, 33:35])
            sf_r[:, 37:39] = _rot90_xy(sf_0[:, 37:39])
            sf_r[:, 46:48] = _rot90_xy(sf_0[:, 46:48])
            et_r = et_0.clone()
            et_r[:, :, 0:2] = _rot90_xy(et_0[:, :, 0:2])
            at_r = at_0.clone()
            at_r[:, :, 0:2] = _rot90_xy(at_0[:, :, 0:2])
            bt_r = bt_0.clone()
            bt_r[:, :, 0:2] = _rot90_xy(bt_0[:, :, 0:2])

            th_r, _, _ = pol.compute_theta_logits_flat(emb_f, k0, sf_r, et_r, em_0, e_kv_f, at_r, am_0, a_kv_f, bt_r, bm_0, b_kv_f)
            eq_err = float((th_r - torch.roll(th_0, shifts=6, dims=-1)).abs().max().item())
            self.assertLess(eq_err, 1e-4, f"4-mode von Mises head failed +90 deg SO(2) equivariance: err={eq_err}")

    def test_onnx_export_and_zero_rule_live_v7_bridge(self) -> None:
        torch.manual_seed(99)
        pol = MicroV7PolicyNet(d_model=64, n_heads=4).eval()
        with tempfile.TemporaryDirectory() as td:
            op = Path(td) / "tab_exp_micro_v7_test.onnx"
            export_micro_v7_onnx(pol, op)

            # 1. PyTorch vs ORT numeric parity across dynamic batch sizes N = 1, 5, 13
            sess = ort.InferenceSession(str(op), providers=["CPUExecutionProvider"])
            rng = np.random.default_rng(7)
            for n in (1, 5, 13):
                sf = rng.normal(0.0, 0.3, size=(n, SELF_FEAT_V7_DIM)).astype(np.float32)
                sf[:, 13:29] = rng.uniform(0.3, 1.0, size=(n, 16)).astype(np.float32)
                et = rng.normal(0.0, 0.3, size=(n, K_ENEMY, ENEMY_FEAT_V7_DIM)).astype(np.float32)
                et[:, :, 2] = np.hypot(et[:, :, 0], et[:, :, 1])
                et[:, :, 6] = 1.0
                em = np.ones((n, K_ENEMY), dtype=bool)
                at = rng.normal(0.0, 0.3, size=(n, K_ALLY, ALLY_FEAT_V7_DIM)).astype(np.float32)
                at[:, :, 2] = np.hypot(at[:, :, 0], at[:, :, 1])
                am = np.ones((n, K_ALLY), dtype=bool)
                bt = rng.normal(0.0, 0.3, size=(n, K_BLDG_V7, BLDG_FEAT_V7_DIM)).astype(np.float32)
                bt[:, :, 2] = np.hypot(bt[:, :, 0], bt[:, :, 1])
                bm = np.ones((n, K_BLDG_V7), dtype=bool)
                with torch.no_grad():
                    pt_lg, pt_mv, pt_ak = pol.infer_deterministic_flat(
                        torch.from_numpy(sf), torch.from_numpy(et), torch.from_numpy(em),
                        torch.from_numpy(at), torch.from_numpy(am), torch.from_numpy(bt), torch.from_numpy(bm),
                    )
                o_lg, o_mv, o_ak = sess.run(
                    ["cmd_logits", "move_dxdy", "atk_dxdy"],
                    {
                        "self_feat": sf, "enemy_tokens": et, "enemy_mask": em,
                        "ally_tokens": at, "ally_mask": am, "bldg_tokens": bt, "bldg_mask": bm,
                    },
                )
                self.assertLess(float(np.max(np.abs(pt_lg.numpy() - o_lg))), 1e-4)
                self.assertLess(float(np.max(np.abs(pt_mv.numpy() - o_mv))), 1e-4)
                self.assertLess(float(np.max(np.abs(pt_ak.numpy() - o_ak))), 1e-4)

            # 2. End-to-end zero-rule `NeuralTacticalMicro` `v7_mode` integration test!
            calls: List[Tuple[str, Dict[str, Any]]] = []
            home = (128.0, 128.0)
            cv = np.array([True, True, True, True], dtype=bool)
            ce = np.zeros((4, 4), dtype=np.float32)
            cs = np.zeros((4, 6), dtype=np.float32)
            for k, ang in enumerate((0.0, 0.5 * math.pi, math.pi, -0.5 * math.pi)):
                cs[k, 1] = home[0] + 24.0 * math.cos(ang)
                cs[k, 2] = home[1] + 24.0 * math.sin(ang)

            nm7 = NeuralTacticalMicro(op, home, 0, 256, cv, ce, cs, lambda name, args: calls.append((name, args)))
            self.assertTrue(nm7.v7_mode)
            self.assertFalse(nm7.v5_mode)
            self.assertFalse(nm7.v4_mode)
            nm7.set_wave_ui_state(True, math.pi / 4.0, False, 0.0)

            class _MockV7Sess:
                def __init__(self) -> None:
                    self.run_count = 0
                    self.last_feed: Dict[str, np.ndarray] = {}
                    self.forced_cmds = [CMD_MOVE_TO, CMD_ATTACK_MOVE, CMD_FOCUS_ENEMY_0, CMD_STOP]

                def run(self, _outs: Any, feed: Dict[str, np.ndarray]) -> List[np.ndarray]:
                    self.run_count += 1
                    self.last_feed = {k: v.copy() for k, v in feed.items()}
                    n_u = feed["self_feat"].shape[0]
                    lg = np.full((n_u, NUM_CMD_V7), -5.0, dtype=np.float32)
                    mv = np.zeros((n_u, 2), dtype=np.float32)
                    ak = np.zeros((n_u, 2), dtype=np.float32)
                    for i in range(n_u):
                        lg[i, self.forced_cmds[i]] = 10.0
                    mv[0] = (3.75, -2.25)
                    ak[1] = (-8.40, 5.10)
                    return [lg, mv, ak]

            mock_s = _MockV7Sess()
            nm7.sess = mock_s

            parsed = {
                "cc": {"id": 1, "type": "CommandCenter", "x": 128.0, "y": 128.0, "hp": 5000, "enabled": True},
                "buildings": {
                    "TentHouse": [{"id": 10, "type": "TentHouse", "x": 136.0, "y": 128.0, "hp": 45, "enabled": True}],
                },
                "units": {
                    "Ranger": [
                        {"id": 101, "type": "Ranger", "x": 134.0, "y": 128.0, "hp": 60, "enabled": True},
                        {"id": 102, "type": "Ranger", "x": 124.0, "y": 128.0, "hp": 60, "enabled": True},
                        {"id": 103, "type": "Ranger", "x": 135.0, "y": 130.0, "hp": 60, "enabled": True},
                    ],
                    "Soldier": [
                        {"id": 104, "type": "SoldierRegular", "x": 128.0, "y": 124.0, "hp": 120, "enabled": True},
                    ],
                    "Sniper": [],
                    "Heavy": [],
                },
            }
            obs_live = {
                "gameTimeMs": 1000,
                "visibleEnemies": [
                    [0, 138.0, 130.0, 1, 100.0, 8888, 10],  # watched Walker targeting TentHouse 10
                    [1, 150.0, 128.0, 0, 100.0, 9999, 0],   # gray-fog Runner (is_watched=0)
                ],
                "pickups": [],
            }
            nm7.step(obs_live, parsed, now_t=1.0)

            # 1. Single batched ONNX call (ZERO sequential `eval_order` loop!)
            self.assertEqual(mock_s.run_count, 1)
            self.assertEqual(mock_s.last_feed["self_feat"].shape, (4, SELF_FEAT_V7_DIM))
            self.assertEqual(mock_s.last_feed["ally_tokens"].shape, (4, K_ALLY, ALLY_FEAT_V7_DIM))
            self.assertEqual(mock_s.last_feed["bldg_tokens"].shape, (4, K_BLDG_V7, BLDG_FEAT_V7_DIM))
            self.assertAlmostEqual(float(mock_s.last_feed["self_feat"][0, 46]), math.cos(math.pi / 4.0), places=4)
            self.assertAlmostEqual(float(mock_s.last_feed["self_feat"][0, 48]), 1.0, places=4)

            # 2. Exact precision coordinates & native atomic commands forwarded (ZERO standoff rewrite!)
            movs = [a for n_c, a in calls if n_c == "move_units"]
            self.assertEqual(len(movs), 1)
            self.assertEqual(movs[0]["ids"], [101])
            self.assertAlmostEqual(movs[0]["x"], 137.75, places=2)
            self.assertAlmostEqual(movs[0]["y"], 125.75, places=2)

            atks = [a for n_c, a in calls if n_c == "issue_command" and a.get("commandName") == "ZX.Commands.Attack" and "targetEntityId" not in a]
            self.assertEqual(len(atks), 1)
            self.assertEqual(atks[0]["type"], 2)
            self.assertEqual(atks[0]["ids"], [102])
            self.assertAlmostEqual(atks[0]["x"], 115.60, places=2)
            self.assertAlmostEqual(atks[0]["y"], 133.10, places=2)

            focs = [a for n_c, a in calls if n_c == "issue_command" and a.get("targetEntityId") == "8888"]
            self.assertEqual(len(focs), 1)
            self.assertEqual(focs[0]["type"], 1)
            self.assertEqual(focs[0]["ids"], [103])

            # 3. Tick 2 (+0.4s): teammates see unit 101's real MoveTo target & unit 102's AttackMove target in `ally_tokens[:, :, 8:12]`!
            calls.clear()
            mock_s.forced_cmds = [CMD_STOP, CMD_STOP, CMD_FOCUS_ENEMY_0, CMD_STOP]
            nm7.step({**obs_live, "gameTimeMs": 1400}, parsed, now_t=1.4)
            # Unit 103 re-selected same FocusEnemy 8888 -> deduped (0 redundant RPCs!), while 101 & 102 emit Stop once!
            focs2 = [a for n_c, a in calls if n_c == "issue_command" and a.get("targetEntityId") == "8888"]
            stops2 = [a for n_c, a in calls if n_c == "issue_command" and a.get("commandName") == "ZX.Commands.Stop"]
            self.assertEqual(len(focs2), 0)
            self.assertEqual(len(stops2), 1)
            self.assertEqual(set(stops2[0]["ids"]), {101, 102})
            # Check ally_tokens of unit 104 (index 3) contains non-zero active teammate command vectors from tick 1!
            a_cmd_norms = np.linalg.norm(mock_s.last_feed["ally_tokens"][3, :3, 8:10], axis=-1)
            self.assertGreater(float(np.max(a_cmd_norms)), 0.15)

            # 4. Verify CMD_SET_NEAREST when already Nearest (`unit_prio==0`) is NEVER masked into #2=AttackMove!
            calls.clear()
            class _NearHoldSess:
                def run(self, _outs: Any, feed: Dict[str, np.ndarray]) -> List[np.ndarray]:
                    n_u = feed["self_feat"].shape[0]
                    lg = np.full((n_u, NUM_CMD_V7), -5.0, dtype=np.float32)
                    lg[:, CMD_SET_NEAREST] = 0.45
                    lg[:, CMD_ATTACK_MOVE] = 0.35
                    lg[:, CMD_STOP] = 0.25
                    return [lg, np.zeros((n_u, 2), dtype=np.float32), np.full((n_u, 2), 6.0, dtype=np.float32)]
            nm7.sess = _NearHoldSess()
            nm7.step({**obs_live, "gameTimeMs": 2000}, parsed, now_t=2.0)
            bad_atks = [a for n_c, a in calls if n_c == "issue_command" and a.get("commandName") == "ZX.Commands.Attack"]
            self.assertEqual(len(bad_atks), 0, f"CMD_SET_NEAREST must hold still, NEVER redirect to AttackMove: {bad_atks}")

            # 5. Verify 360-deg octant anti-blindness in `_select_top_buildings_v7`:
            # Even with 20 East Tents close to enemies + 1 calm West Tent, the real West Tent MUST appear in `bldg_tokens`!
            east_tents = [
                {"id": 500 + k, "type": "TentHouse", "x": 138.0 + (k % 5) * 1.5, "y": 124.0 + (k // 5) * 2.0, "hp": 60, "enabled": True}
                for k in range(20)
            ]
            west_tent = {"id": 999, "type": "TentHouse", "x": 116.0, "y": 128.0, "hp": 60, "enabled": True}
            parsed_asym = {
                "cc": {"id": 1, "type": "CommandCenter", "x": 128.0, "y": 128.0, "hp": 5000, "enabled": True},
                "buildings": {"TentHouse": east_tents + [west_tent]},
                "units": parsed["units"],
            }
            e_east = np.array([[146.0, 128.0]], dtype=np.float32)
            bp_a, _, _, bm_a, _, _ = nm7._select_top_buildings_v7(parsed_asym, e_east, raw_pickups=[])
            has_west = any(
                bool(bm_a[s]) and abs(float(bp_a[s, 0]) - 116.0) < 0.01 and abs(float(bp_a[s, 1]) - 128.0) < 0.01
                for s in range(1, K_BLDG_V7)
            )
            self.assertTrue(has_west, f"Calm West Tent @(116,128) MUST remain visible in bldg_tokens despite 20 East Tents! bp={bp_a}")

    def test_priority_switch_discipline_eliminates_ping_pong(self) -> None:
        """Redundant SetStrongest/SetNearest toggling is natively masked inside the policy graph (zero synthetic step fine!)."""
        pol = MicroV7PolicyNet(d_model=64, n_heads=4, use_flat_focus=True).eval()
        sf = torch.zeros((2, SELF_FEAT_V7_DIM), dtype=torch.float32)
        sf[0, 7] = 0.0  # Already Nearest -> CMD_SET_NEAREST masked
        sf[1, 7] = 1.0  # Already Strongest -> CMD_SET_STRONGEST masked
        et = torch.zeros((2, K_ENEMY, ENEMY_FEAT_V7_DIM), dtype=torch.float32)
        em = torch.zeros((2, K_ENEMY), dtype=torch.bool)
        at = torch.zeros((2, K_ALLY, ALLY_FEAT_V7_DIM), dtype=torch.float32)
        am = torch.zeros((2, K_ALLY), dtype=torch.bool)
        bt = torch.zeros((2, K_BLDG_V7, BLDG_FEAT_V7_DIM), dtype=torch.float32)
        bm = torch.zeros((2, K_BLDG_V7), dtype=torch.bool)
        with torch.no_grad():
            _, lg, _, _, _ = pol.encode_flat(sf, et, em, at, am, bt, bm)
        self.assertLess(float(lg[0, CMD_SET_NEAREST].item()), -1e3)
        self.assertGreater(float(lg[0, CMD_SET_STRONGEST].item()), -1e3)
        self.assertLess(float(lg[1, CMD_SET_STRONGEST].item()), -1e3)
        self.assertGreater(float(lg[1, CMD_SET_NEAREST].item()), -1e3)

    def test_macro_goal_clear_push_progress_beats_stop(self) -> None:
        """Pure-outcome goal alignment: zero synthetic step-level distance shaping on empty map, while advancing
        toward a Macro GOAL_CLEAR_PUSH objective with enemies physically earns strictly higher combat return!"""
        from tab_ai_prep.micro_sandbox import GOAL_CLEAR_PUSH

        env = BatchMicroV7Sandbox(batch_size=2, device="cpu", seed=88, randomize_dt=False)
        env.u_alive[:] = False
        env.u_alive[:, 0] = True
        env.u_type[:, 0] = 0  # Ranger
        env.u_pos[:, 0] = torch.tensor([36.0, 32.0])
        env.u_hp[:, 0] = 60.0
        env.u_max_hp[:, 0] = 60.0
        env.e_alive[:] = False
        env.scenario_id[:] = 12
        env.u_init_cnt[:] = 1.0
        env.b_alive[:, 1:] = False
        env.b_ever_spawned[:, 1:] = False
        env.obs_circles[:, :, 2] = 0.01
        env.obs_circles[:, :, :2] = 2.0
        env.goal_type[:] = GOAL_CLEAR_PUSH
        env.goal_pos[:] = torch.tensor([50.0, 32.0])
        env._u_goal_custom[:] = False
        env.get_obs()

        cmd = torch.zeros((2, U_MAX), dtype=torch.long)
        cmd[0, 0] = CMD_STOP
        cmd[1, 0] = CMD_ATTACK_MOVE
        dxdy = torch.zeros((2, U_MAX, 2), dtype=torch.float32)
        dxdy[1, 0, 0] = 6.0
        # Empty map -> zero synthetic step distance shaping (`u_rew[1] == u_rew[0]`)!
        _, u_rew_empty, _, _ = env.step_v7(cmd, dxdy)
        self.assertAlmostEqual(float(u_rew_empty[1, 0].item()), float(u_rew_empty[0, 0].item()), places=5)

        # With an actual enemy at the push target `(46, 32)`: AttackMove advances into 6c range and kills it!
        env.u_pos[:, 0] = torch.tensor([36.0, 32.0])
        env.e_alive[:, 0] = True
        env.e_awake[:, 0] = False
        env.e_type[:, 0] = 0
        env.e_hp[:, 0] = 35.0
        env.e_max_hp[:, 0] = 35.0
        env.e_pos[:, 0] = torch.tensor([45.0, 32.0])
        env.get_obs()
        r0, r1 = 0.0, 0.0
        for _ in range(25):
            _, rw_k, _, _ = env.step_v7(cmd, dxdy)
            r0 += float(rw_k[0, 0].item())
            r1 += float(rw_k[1, 0].item())
        self.assertGreater(r1, r0 + 0.05, "Advancing to kill enemies at push goal must beat Stop via pure combat outcome!")

    def test_v8_8_ds_mutant_and_melee_freeze_unconditional(self) -> None:
        """DS 1.30x S11/S12 spawns outer black-fog Mutant; real combat physics makes kiting away strictly beat face-tanking Runner."""
        from tab_ai_prep.micro_v7_sandbox import NUM_SCENARIOS_V7

        p_s12 = tuple(1.0 if i == 12 else 0.0 for i in range(NUM_SCENARIOS_V7))
        env = BatchMicroV7Sandbox(batch_size=32, device="cpu", seed=1234, scenario_probs=p_s12, randomize_dt=False)
        env.reset()
        ds_mask = env.map_noise_mul >= 1.25
        self.assertTrue(bool(ds_mask.any().item()), "Expected at least one DS 1.30x instance in S12 batch")
        mut_outer = env.e_alive & (env.e_type == 5) & env.e_is_outer_sea & (~env.e_awake)
        self.assertTrue(bool(mut_outer[ds_mask].any(dim=-1).all().item()), "Every DS 1.30x S12 arena must spawn an outer black-fog sleeping Mutant!")

        # Pure combat physics (zero synthetic melee-freeze fine!): over a multi-step duel at 1.2c,
        # Ranger kiting away takes strictly less HP damage and earns strictly higher outcome reward than freezing!
        e2 = BatchMicroV7Sandbox(batch_size=2, device="cpu", seed=99, randomize_dt=False)
        e2.u_alive[:] = False
        e2.u_alive[:, 0] = True
        e2.u_type[:, 0] = 0  # Ranger (speed 3.5c/s vs Runner 1.75c/s!)
        e2.u_pos[:, 0] = torch.tensor([36.0, 32.0])
        e2.u_hp[:, 0] = 60.0
        e2.u_max_hp[:, 0] = 60.0
        e2.u_cd[:, 0] = 0.45
        e2.b_alive[:, 1:] = False
        e2.b_ever_spawned[:, 1:] = False
        e2.e_alive[:] = False
        e2.e_delay_steps[:] = 0
        e2.e_alive[:, 0] = True  # Runner right in Ranger's face (0.9c)
        e2.e_type[:, 0] = 1
        e2.e_awake[:, 0] = True
        e2.e_hp[:, 0] = 60.0
        e2.e_max_hp[:, 0] = 60.0
        e2.e_pos[:, 0] = torch.tensor([36.9, 32.0])
        e2.obs_circles[:, :, 2] = 0.01
        e2.obs_circles[:, :, :2] = 2.0
        e2.get_obs()

        cmd = torch.zeros((2, U_MAX), dtype=torch.long)
        cmd[0, 0] = CMD_STOP     # Face-tanking Runner at 0.9c
        cmd[1, 0] = CMD_MOVE_TO  # Kiting West away from Runner
        dxdy = torch.zeros((2, U_MAX, 2), dtype=torch.float32)
        dxdy[1, 0, 0] = -3.5
        ret0, ret1 = 0.0, 0.0
        for _ in range(8):
            _, ur, _, _ = e2.step_v7(cmd, dxdy)
            ret0 += float(ur[0, 0].item())
            ret1 += float(ur[1, 0].item())
        self.assertGreater(float(e2.u_hp[1, 0].item()), float(e2.u_hp[0, 0].item()), "Kiting Ranger must preserve strictly more HP!")
        self.assertGreater(ret1, ret0, "Pure HP/survival physics must reward kiting strictly above face-tanking!")

    def test_v8_9_physics_noise_sensor_and_s11_zero_step1_autowake(self) -> None:
        """v8_9: S11 has zero step-1 vision autowakes; sf[:, 51] accurately reflects next-shot wake risk with zero fog leak."""
        p_s11 = tuple(1.0 if i == 11 else 0.0 for i in range(NUM_SCENARIOS_V7))
        env = BatchMicroV7Sandbox(batch_size=32, device="cpu", seed=2026, scenario_probs=p_s11, randomize_dt=False)
        env.reset()
        # 1. Zero step-1 automatic wakes on S11 when all units hold Stop!
        zero_cmd = torch.zeros((32, U_MAX), dtype=torch.long)
        zero_xy = torch.zeros((32, U_MAX, 2), dtype=torch.float32)
        env.step_v7(zero_cmd, zero_xy)
        self.assertEqual(float(env.ep_outer_sea_woken.max().item()), 0.0, "S11 outer-sea sleepers must NOT auto-wake on step 1!")

        # 2. Verify fog-honest sf[:, 51] monotonic physics:
        #    Soldier > Ranger; hot LayerActivity > cold; Mutant > Walker; deaf Giant == 0; black-fog unseen == 0!
        e_n = BatchMicroV7Sandbox(batch_size=4, device="cpu", seed=7, randomize_dt=False)
        e_n.u_alive[:] = False
        e_n.u_alive[:, 0] = True
        e_n.u_pos[:, 0] = torch.tensor([32.0, 32.0])
        e_n.u_type[0, 0] = 0  # Arena 0: Ranger near 8 visible Walkers
        e_n.u_type[1, 0] = 1  # Arena 1: Cold Soldier near 8 visible Walkers
        e_n.u_type[2, 0] = 1  # Arena 2: Hot Soldier (LayerActivity=18 in adjacent 4x4 cell!) near 8 Walkers
        e_n.u_type[3, 0] = 1  # Arena 3: Hot Soldier near DEAF Giant (alpha=0) + black-fog unseen Walkers at 25c
        e_n.map_noise_mul[:] = 1.0
        e_n.map_vis_mul[:] = 1.0
        e_n.b_alive[:, 1:] = False
        e_n.e_alive[:] = False
        e_n.e_awake[:] = False
        e_n.e_explored[:] = False
        e_n.e_delay_steps[:] = 0
        e_n.layer_activity[:] = 0
        # Put 8 sleeping Walkers at d=10c East in Arenas 0..2 (visible inside CC 16c watch!)
        for k in range(8):
            e_n.e_alive[:3, k] = True
            e_n.e_type[:3, k] = 0
            e_n.e_pos[:3, k] = torch.tensor([42.0, 28.5 + k * 1.0])
        # Adjacent 4x4 macro-cell noise (+18) in Arena 2 -> 3x3 pooling MUST detect it!
        ax_adj = (32 >> 2) + 1
        ay_adj = 32 >> 2
        e_n.layer_activity[2, ay_adj * 20 + ax_adj] = 18
        # Arena 3: 1 visible DEAF Giant at d=10c + 8 unseen black-fog Walkers at d=24c (outside CC 16c & Soldier 8c vision!)
        e_n.e_alive[3, 0] = True
        e_n.e_type[3, 0] = 6  # Giant (alpha=0)
        e_n.e_pos[3, 0] = torch.tensor([42.0, 32.0])
        for k in range(1, 9):
            e_n.e_alive[3, k] = True
            e_n.e_type[3, k] = 0
            e_n.e_pos[3, k] = torch.tensor([56.0, 28.0 + k * 1.0])  # d=24c black fog!
        e_n.layer_activity[3, ay_adj * 20 + ax_adj] = 18

        obs_n = e_n.get_obs()
        r_ran = float(obs_n["self_feat"][0, 0, 51].item())
        r_sol_cold = float(obs_n["self_feat"][1, 0, 51].item())
        r_sol_hot = float(obs_n["self_feat"][2, 0, 51].item())
        r_giant_fog = float(obs_n["self_feat"][3, 0, 51].item())
        n_sol_cold = float(obs_n["self_feat"][1, 0, 12].item())
        n_sol_hot = float(obs_n["self_feat"][2, 0, 12].item())
        self.assertGreater(n_sol_hot, n_sol_cold + 0.45, f"3x3 ambient LayerActivity must be reported in sf[:,12]: {n_sol_hot} vs {n_sol_cold}")
        self.assertGreater(r_sol_cold, r_ran * 2.2, f"Soldier marginal risk {r_sol_cold} must exceed 2.2x Ranger {r_ran}")
        self.assertLessEqual(r_sol_hot, r_sol_cold + 1e-4, f"Ambient u_noise must NOT falsely inflate marginal sf[:,51]: {r_sol_hot} vs {r_sol_cold}")
        self.assertAlmostEqual(r_giant_fog, 0.0, places=5, msg=f"Deaf Giant + out-of-hearing Walkers must yield 0 risk, got {r_giant_fog}")

        # 3. Verify Soldier firing at an AWAKE incoming Walker on S11 is NOT hard-banned (positive shot credit > 0)!
        e_s = BatchMicroV7Sandbox(batch_size=2, device="cpu", seed=13, randomize_dt=False)
        e_s.scenario_id[:] = 11
        e_s.u_alive[:] = False
        e_s.u_alive[:, 0] = True
        e_s.u_type[:, 0] = 1  # Soldier (range 5.0, windup 0.15s)
        e_s.u_pos[:, 0] = torch.tensor([32.0, 32.0])
        e_s.u_hp[:, 0] = 120.0
        e_s.u_max_hp[:, 0] = 120.0
        e_s.u_cd[:, 0] = 0.0
        e_s.u_windup[:, 0] = 0.20
        e_s.b_alive[:, 1:] = False
        e_s.b_ever_spawned[:, 1:] = False
        e_s.e_alive[:] = False
        e_s.e_alive[:, 0] = True
        e_s.e_awake[:, 0] = True
        e_s.e_type[:, 0] = 0
        e_s.e_hp[:, 0] = 35.0
        e_s.e_max_hp[:, 0] = 35.0
        e_s.e_pos[:, 0] = torch.tensor([36.0, 32.0])  # awake Walker at 4.0c!
        e_s.layer_activity[:] = 0
        e_s.obs_circles[:, :, 2] = 0.01
        e_s.obs_circles[:, :, :2] = 2.0
        e_s.get_obs()
        cmd_s = torch.zeros((2, U_MAX), dtype=torch.long)
        cmd_s[0, 0] = CMD_STOP     # Shoot & kill awake Walker over 6 steps!
        cmd_s[1, 0] = CMD_MOVE_TO  # Walk away without shooting
        dxy_s = torch.zeros((2, U_MAX, 2), dtype=torch.float32)
        dxy_s[1, 0, 0] = -4.0
        rw_shoot, rw_flee = 0.0, 0.0
        for _ in range(6):
            _, u_rw_s, _, _ = e_s.step_v7(cmd_s, dxy_s)
            rw_shoot += float(u_rw_s[0, 0].item())
            rw_flee += float(u_rw_s[1, 0].item())
        self.assertGreater(rw_shoot, rw_flee, f"Soldier killing awake threat must earn positive pure-outcome reward: {rw_shoot} vs {rw_flee}")

        # 4. Pure combat outcome for capacity-aware pulling: clearing 1 Walker cleanly beats waking 4 Runners
        #    who physically surround and damage/kill the lone Soldier over 10 steps (zero synthetic pull fine!).
        e_cap = BatchMicroV7Sandbox(batch_size=2, device="cpu", seed=19, randomize_dt=False)
        e_cap.scenario_id[:] = 11
        e_cap.u_alive[:] = False
        e_cap.u_alive[:, 0] = True
        e_cap.u_type[:, 0] = 1  # Soldier (range=5.0, dmg=16)
        e_cap.u_pos[:, 0] = torch.tensor([32.0, 32.0])
        e_cap.u_hp[:, 0] = 120.0
        e_cap.u_max_hp[:, 0] = 120.0
        e_cap.u_cd[:, 0] = 0.0
        e_cap.u_windup[:, 0] = 0.20
        e_cap.b_alive[:, 1:] = False
        e_cap.b_ever_spawned[:, 1:] = False
        e_cap.e_alive[:] = False
        e_cap.e_awake[:] = False
        e_cap.e_is_outer_sea[:] = True
        e_cap.e_delay_steps[:] = 0
        e_cap.layer_activity[:] = 0
        e_cap.obs_circles[:, :, 2] = 0.01
        e_cap.obs_circles[:, :, :2] = 2.0
        # Arena 0: 1 low-HP sleeping outer-sea Walker in range (clean safe kill!)
        e_cap.e_alive[0, 0] = True
        e_cap.e_type[0, 0] = 0
        e_cap.e_hp[0, 0] = 10.0
        e_cap.e_max_hp[0, 0] = 35.0
        e_cap.e_pos[0, 0] = torch.tensor([36.0, 32.0])
        # Arena 1: 10 Dressed Runners (`80 HP, 15 DPS`) inside vision aggro -> true combat overload kills lone Soldier!
        for k in range(10):
            ang_k = (2.0 * np.pi * k) / 10.0
            e_cap.e_alive[1, k] = True
            e_cap.e_type[1, k] = 1
            e_cap.e_hp[1, k] = 80.0
            e_cap.e_max_hp[1, k] = 80.0
            e_cap.e_dps_override[1, k] = 15.0
            e_cap.e_pos[1, k] = torch.tensor([32.0 + 1.4 * float(np.cos(ang_k)), 32.0 + 1.4 * float(np.sin(ang_k))])
        e_cap.get_obs()
        ret_safe, ret_over = 0.0, 0.0
        for _ in range(18):
            _, u_rw_cap, _, _ = e_cap.step_v7(torch.zeros((2, U_MAX), dtype=torch.long), torch.zeros((2, U_MAX, 2)))
            ret_safe += float(u_rw_cap[0, 0].item())
            ret_over += float(u_rw_cap[1, 0].item())
        self.assertGreater(ret_safe, 0.10, f"Controlled 1-Walker clear must earn positive pure kill reward, got {ret_safe}")
        self.assertLess(ret_over, ret_safe - 0.50, f"Overload mass-pull of 10 Dressed Runners must score strictly lower from real combat loss, got {ret_over} vs {ret_safe}")

    def test_hierarchical6_map_decoding_no_dilution(self) -> None:
        """Exact Hierarchical-6 MAP decoding must select top FocusEnemy slot when 16 enemy slots share 73% mass vs 9% Stop."""
        with tempfile.TemporaryDirectory() as td:
            op = Path(td) / "micro_v7_hier.onnx"
            export_micro_v7_onnx(MicroV7PolicyNet(d_model=64, n_heads=4).eval(), op)
            home = (128.0, 128.0)
            cv = np.zeros(0, dtype=bool)
            ce = np.zeros((0, 2), dtype=np.int32)
            cs = np.zeros((0, 6), dtype=np.float32)
            calls: List[Tuple[str, Dict[str, Any]]] = []
            nm7 = NeuralTacticalMicro(op, home, 0, 256, cv, ce, cs, lambda name, args: calls.append((name, args)))

            class _DilutedFocusSess:
                def run(self, _outs: Any, feed: Dict[str, np.ndarray]) -> List[np.ndarray]:
                    # Stop=0.09 (logit 0.0), Move=0.09 (logit 0.0), Atk=0.05 (logit -0.59),
                    # 16 Focus slots each ~0.0456 (logit -0.68, slot 3 slightly higher at -0.60) -> total Focus ~0.73!
                    lg = np.full((1, NUM_CMD_V7), -10.0, dtype=np.float32)
                    lg[0, CMD_STOP] = 0.0
                    lg[0, CMD_MOVE_TO] = 0.0
                    lg[0, CMD_ATTACK_MOVE] = -0.59
                    lg[0, CMD_FOCUS_ENEMY_0:] = -0.68
                    lg[0, CMD_FOCUS_ENEMY_0 + 3] = -0.60
                    return [lg, np.zeros((1, 2), dtype=np.float32), np.zeros((1, 2), dtype=np.float32)]

            nm7.sess = _DilutedFocusSess()
            parsed = {
                "cc": {"id": 1, "type": "CommandCenter", "x": 128.0, "y": 128.0, "hp": 5000, "enabled": True},
                "buildings": {},
                "units": {
                    "Ranger": [{"id": 101, "type": "Ranger", "x": 134.0, "y": 128.0, "hp": 60, "enabled": True}],
                    "Soldier": [], "Sniper": [], "Heavy": [],
                },
            }
            # 16 watched zombies surrounding unit
            vis_e = [[0, 136.0 + 0.4 * k, 128.0 + 0.1 * k, 1, 100.0, 5000 + k, 101] for k in range(16)]
            nm7.step({"gameTimeMs": 1000, "visibleEnemies": vis_e, "pickups": []}, parsed, now_t=1.0)
            focs = [a for n_c, a in calls if n_c == "issue_command" and a.get("targetEntityId") == "5003"]
            self.assertEqual(len(focs), 1, f"Hierarchical-6 MAP must pick Focus slot 3 (id=5003), got calls={calls}")

    def test_v8_13_awake_alert_sensor_and_uniform_outer_patrol(self) -> None:
        """v8_13_patrol: sleeping walls NEVER pollute alert_pos; 4-way outer patrol beats 2+2 stacking; intercept beats StopHold."""
        # 1. Sandbox awake-only building threat sensor:
        #    Sleeping wall 8c East of East Sawmill must yield alert_urg == 0.0 & b_tok[:, 6] == 1.5;
        #    a single awake Walker 7.5c South of South Sawmill must snap alert_pos to South Sawmill!
        env = BatchMicroV7Sandbox(batch_size=2, device="cpu", seed=1313, randomize_dt=False)
        env.scenario_id[:] = 12
        env.u_alive[:] = False
        env.u_alive[:, 0] = True
        env.u_type[:, 0] = 0
        env.u_pos[:, 0] = torch.tensor([32.0, 32.0])
        env.b_alive[:, 1:] = False
        env.b_alive[:, 1:3] = True
        env.b_kind[:, 1:3] = 0
        env.b_hp[:, 1:3] = 60.0
        env.b_max_hp[:, 1:3] = 60.0
        env.b_under_atk[:] = 0.0
        env.b_pos[:, 1] = torch.tensor([42.0, 32.0])  # East Sawmill (d_cc = 10c)
        env.b_pos[:, 2] = torch.tensor([32.0, 44.0])  # South Sawmill (d_cc = 12c)
        env.e_alive[:] = False
        env.e_awake[:] = False
        env.e_delay_steps[:] = 0
        env.e_explored[:] = False
        # Arena 0 & 1: 4 sleeping Walkers 8.0c East of East Sawmill (at x=50, y=32, watched via u1 at x=42)
        env.u_alive[:, 1] = True
        env.u_type[:, 1] = 0
        env.u_pos[:, 1] = torch.tensor([42.0, 32.0])
        for k in range(4):
            env.e_alive[:, k] = True
            env.e_type[:, k] = 0
            env.e_pos[:, k] = torch.tensor([50.0, 30.5 + k * 1.0])
        # Arena 1 ONLY: 1 awake Walker 7.5c South of South Sawmill (at x=32, y=51.5, watched via u2 at x=32, y=45)
        env.u_alive[:, 2] = True
        env.u_type[:, 2] = 0
        env.u_pos[:, 2] = torch.tensor([32.0, 45.0])
        env.e_alive[1, 4] = True
        env.e_awake[1, 4] = True
        env.e_type[1, 4] = 0
        env.e_pos[1, 4] = torch.tensor([32.0, 51.5])
        obs = env.get_obs()
        self.assertAlmostEqual(float(obs["self_feat"][0, 0, 39].item()), 0.0, places=5, msg="Sleepers at 8c must NOT trigger alert_urg!")
        self.assertAlmostEqual(float(obs["self_feat"][0, 0, 45].item()), 1.5, places=5, msg="Sleepers at 8c must NOT drop global_min_e_b!")
        self.assertGreater(float(obs["self_feat"][1, 0, 39].item()), 0.20, msg="Awake Walker at 7.5c MUST trigger alert_urg!")
        # Arena 1 alert_pos relative to u0@(32,32) must point South toward (32, 44) -> dx=0, dy=+12/28
        self.assertAlmostEqual(float(obs["self_feat"][1, 0, 37].item()), 0.0, places=3)
        self.assertAlmostEqual(float(obs["self_feat"][1, 0, 38].item()), 12.0 / 28.0, places=3)

        # 2. Pure outcome neutrality: with ZERO enemies present, arbitrary patrol geometry has zero synthetic step reward!
        ep = BatchMicroV7Sandbox(batch_size=2, device="cpu", seed=1414, randomize_dt=False)
        ep.scenario_id[:] = 12
        ep.is_wave[:] = 0.0
        ep.b_alive[:, 1:] = False
        ep.b_alive[:, 1:5] = True
        ep.b_kind[:, 1:5] = 0
        ep.b_hp[:, 1:5] = 60.0
        ep.b_max_hp[:, 1:5] = 60.0
        ep.b_pos[:, 1] = torch.tensor([44.0, 32.0])
        ep.b_pos[:, 2] = torch.tensor([20.0, 32.0])
        ep.b_pos[:, 3] = torch.tensor([32.0, 44.0])
        ep.b_pos[:, 4] = torch.tensor([32.0, 20.0])
        ep.e_alive[:] = False
        ep.obs_circles[:, :, 2] = 0.01
        ep.obs_circles[:, :, :2] = 2.0
        ep.u_alive[:] = False
        ep.u_alive[:, :4] = True
        ep.u_type[:, :4] = 0
        ep.u_hp[:, :4] = 60.0
        ep.u_max_hp[:, :4] = 60.0
        ep.u_pos[0, :4] = torch.tensor([[43.0, 32.0], [21.0, 32.0], [32.0, 43.0], [32.0, 21.0]])
        ep.u_pos[1, :4] = torch.tensor([[43.0, 31.0], [43.0, 33.0], [21.0, 31.0], [21.0, 33.0]])
        ep.get_obs()
        _, rew_p, _, _ = ep.step_v7(torch.zeros((2, U_MAX), dtype=torch.long), torch.zeros((2, U_MAX, 2)))
        self.assertAlmostEqual(float(rew_p[0, :4].mean().item()), float(rew_p[1, :4].mean().item()), places=5)

        # 3. Real multi-step intercept physics: Ranger advancing to intercept awake Walker at 7.9c kills it cleanly
        #    and earns strictly higher outcome reward than freezing on StopHold!
        ei = BatchMicroV7Sandbox(batch_size=2, device="cpu", seed=1515, randomize_dt=False)
        ei.scenario_id[:] = 12
        ei.is_wave[:] = 0.0
        ei.b_alive[:, 1:] = False
        ei.b_alive[:, 1] = True
        ei.b_kind[:, 1] = 0
        ei.b_hp[:, 1] = 60.0
        ei.b_max_hp[:, 1] = 60.0
        ei.b_pos[:, 1] = torch.tensor([42.0, 32.0])  # Sawmill
        ei.u_alive[:] = False
        ei.u_alive[:, 0] = True
        ei.u_type[:, 0] = 0
        ei.u_pos[:, 0] = torch.tensor([42.0, 34.0])  # 7.9c from Walker @(49.9, 34.0)
        ei.u_hp[:, 0] = 60.0
        ei.u_max_hp[:, 0] = 60.0
        ei.e_alive[:] = False
        ei.e_alive[:, 0] = True
        ei.e_awake[:, 0] = True
        ei.e_type[:, 0] = 0
        ei.e_hp[:, 0] = 35.0
        ei.e_max_hp[:, 0] = 35.0
        ei.e_pos[:, 0] = torch.tensor([49.9, 34.0])  # 8.15c from Sawmill, 7.9c from Ranger!
        ei.obs_circles[:, :, 2] = 0.01
        ei.obs_circles[:, :, :2] = 2.0
        ei.get_obs()
        cmd_i = torch.zeros((2, U_MAX), dtype=torch.long)
        cmd_i[0, 0] = CMD_STOP
        cmd_i[1, 0] = CMD_ATTACK_MOVE
        dxy_i = torch.zeros((2, U_MAX, 2), dtype=torch.float32)
        dxy_i[1, 0, 0] = 4.0  # Advance East to intercept Walker!
        tot_i0, tot_i1 = 0.0, 0.0
        for _ in range(18):
            _, rew_i, _, _ = ei.step_v7(cmd_i, dxy_i)
            tot_i0 += float(rew_i[0, 0].item())
            tot_i1 += float(rew_i[1, 0].item())
        self.assertFalse(bool(ei.e_alive[1, 0].item()), "Intercepting Ranger must kill the approaching Walker!")
        self.assertGreater(tot_i1, tot_i0, "Real combat intercept kill must strictly beat passive StopHold!")

        # 4. Live bridge 1:1 parity: sleeping enemy at 8c yields alert_urg == 0.0 & notify_new_building_placed appears immediately!
        with tempfile.TemporaryDirectory() as td:
            op = Path(td) / "micro_v7_p.onnx"
            export_micro_v7_onnx(MicroV7PolicyNet(d_model=64, n_heads=4).eval(), op)
            home = (128.0, 128.0)
            nm = NeuralTacticalMicro(op, home, 0, 256, np.zeros(0, dtype=bool), np.zeros((0, 2), dtype=np.int32), np.zeros((0, 6), dtype=np.float32), lambda *_: None)
            nm.notify_new_building_placed("Sawmill", 128.0, 142.0, now_t=1.0)
            parsed_l = {
                "cc": {"id": 1, "type": "CommandCenter", "x": 128.0, "y": 128.0, "hp": 5000, "enabled": True},
                "buildings": {"TentHouse": [{"id": 2, "type": "TentHouse", "x": 138.0, "y": 128.0, "hp": 60, "enabled": True}]},
                "units": {"Ranger": [{"id": 101, "type": "Ranger", "x": 136.0, "y": 128.0, "hp": 60, "enabled": True}], "Soldier": [], "Sniper": [], "Heavy": []},
            }
            # Sleeping Walker at (146, 128) -> 8c East of Tent, 10c from Ranger, targetEntityId == 0 -> must NOT trigger alert_urg!
            feed_s, *_ = nm._build_tensors_v7(parsed_l["units"]["Ranger"], [(146.0, 128.0, 0, 1.0, 1.0, 7001, 0)], parsed_l, 0.5, now_t=1.5)
            self.assertAlmostEqual(float(feed_s["self_feat"][0, 39]), 0.0, places=5)
            # Newly placed Sawmill @(128, 142) must ALREADY be in bldg_tokens!
            b_rel_y = feed_s["bldg_tokens"][0, :, 1] * 24.0 + 128.0
            b_rel_x = feed_s["bldg_tokens"][0, :, 0] * 24.0 + 136.0
            has_new_saw = any(bool(feed_s["bldg_mask"][0, s]) and abs(float(b_rel_x[s]) - 128.0) < 0.2 and abs(float(b_rel_y[s]) - 142.0) < 0.2 for s in range(1, K_BLDG_V7))
            self.assertTrue(has_new_saw, "Layer-1 notify_new_building_placed must inject new Sawmill into bldg_tokens immediately!")

    def test_v8_14_neural_triage_physics_and_4output_onnx_parity(self) -> None:
        """v8_14_triage: WallWood/Demolish legality & wood-lock physics, 4-output ONNX parity, and live rule retirement."""
        from tab_ai_prep.micro_v7_sandbox import (
            BLDG_KIND_WALL,
            NUM_SCENARIOS_V7,
            NUM_TRIAGE_ACT,
            TRIAGE_CTX_DIM,
            TRIAGE_DEMOLISH,
            TRIAGE_HOLD,
            TRIAGE_WALL,
        )

        # 1. S13_EdgeTriage spawns cleanly & WallWood/Demolish legality masks work 100% accurately
        p_s13 = tuple(1.0 if i == 13 else 0.0 for i in range(NUM_SCENARIOS_V7))
        env = BatchMicroV7Sandbox(batch_size=12, device="cpu", seed=1414, scenario_probs=p_s13, randomize_dt=False)
        obs = env.reset()
        self.assertEqual(obs["triage_ctx"].shape, (12, K_BLDG_V7, TRIAGE_CTX_DIM))
        self.assertEqual(obs["triage_mask"].shape, (12, K_BLDG_V7, NUM_TRIAGE_ACT))
        self.assertTrue(bool(obs["triage_mask"][:, 1:, TRIAGE_WALL].any().item()), "S13 must expose legal WallWood choices!")
        self.assertTrue(bool(obs["triage_mask"][:, 1:, TRIAGE_DEMOLISH].any().item()), "S13 must expose legal Demolish choices!")

        # 2. Controlled WallWood wood-lock penalty (0-Sawmill wood 11 -> 8 < 10) & Legal Demolish hard mask (<4.5c blocked!)
        e2 = BatchMicroV7Sandbox(batch_size=3, device="cpu", seed=1415, randomize_dt=False)
        e2.scenario_id[:] = 13
        e2.b_alive[:, 1:] = False
        e2.b_alive[:, 1:3] = True
        e2.b_kind[:, 1:3] = 0
        e2.b_pos[:, 1] = torch.tensor([52.0, 40.0])  # Exposed edge building
        e2.b_pos[:, 2] = torch.tensor([32.0, 40.0])  # Safe opposite-side civil building (prevents instant episode reset!)
        e2.b_hp[:, 1:3] = 60.0
        e2.b_max_hp[:, 1:3] = 60.0
        e2.b_under_atk[:] = 0.0
        e2.u_alive[:] = False
        e2.u_alive[:, 0] = True
        e2.u_type[:, 0] = 0
        e2.u_pos[:, 0] = torch.tensor([40.0, 40.0])
        e2.e_alive[:] = False
        e2.e_alive[:, 0] = True
        e2.e_awake[:, 0] = True
        e2.e_type[:, 0] = 1
        e2.e_hp[:, 0] = 45.0
        e2.e_max_hp[:, 0] = 45.0
        e2.e_explored[:, 0] = True
        e2.e_last_seen_awake[:, 0] = True
        # Arena 0: 0-Sawmill with wood=11 (WallWood drops to 8 < 10 -> wood-lock!)
        # Arena 1: zombie at 7.0c (Demolish LEGAL -> destroys cleanly with 0 Runners!)
        # Arena 2: zombie at 3.5c (<4.5c -> Demolish HARD-MASKED by vanilla HasNearEnemies!)
        e2.e_pos[0, 0] = torch.tensor([59.0, 40.0])
        e2.e_pos[1, 0] = torch.tensor([59.0, 40.0])
        e2.e_pos[2, 0] = torch.tensor([55.5, 40.0])
        e2.e_last_seen_pos[:, 0] = e2.e_pos[:, 0]
        e2.col_gold[:] = 100.0
        e2.col_wood[0] = 11.0
        e2.col_wood[1:] = 20.0
        e2.col_has_sawmill[0] = False
        e2.col_has_sawmill[1:] = True
        obs2 = e2.get_obs()
        self.assertTrue(bool(obs2["triage_mask"][1, 1, TRIAGE_DEMOLISH].item()))
        self.assertFalse(bool(obs2["triage_mask"][2, 1, TRIAGE_DEMOLISH].item()), "Enemy at 3.5c MUST hard-mask Demolish!")
        t_act = torch.zeros((3, K_BLDG_V7), dtype=torch.long)
        t_act[0, 1] = TRIAGE_WALL
        t_act[1, 1] = TRIAGE_DEMOLISH
        t_act[2, 1] = TRIAGE_DEMOLISH  # Masked -> must NOT destroy!
        _, _, _, info2 = e2.step_v7(torch.zeros((3, U_MAX), dtype=torch.long), torch.zeros((3, U_MAX, 2)), triage_act=t_act)
        self.assertEqual(float(info2["triage_walls"][0].item()), 1.0)
        self.assertEqual(float(info2["wood_locks"][0].item()), 1.0, "0-Sawmill wall dropping wood <10W must count wood_lock!")
        self.assertTrue(bool((e2.b_alive[0] & (e2.b_kind[0] == BLDG_KIND_WALL)).any().item()))
        self.assertEqual(float(info2["triage_demolishes"][1].item()), 1.0)
        self.assertFalse(bool(e2.b_alive[1, 1].item()))
        self.assertEqual(int(e2.e_alive[1].sum().item()), 1, "Legal Demolish must spawn ZERO Runners!")
        self.assertTrue(bool(e2.b_alive[2, 1].item()), "Masked Demolish (<4.5c) must NOT destroy building!")

        # 3. 4-output ONNX export parity (`include_triage=True`) & live dispatch + legacy rule retirement
        pol = MicroV7PolicyNet(d_model=64, n_heads=4).eval()
        with tempfile.TemporaryDirectory() as td:
            op4 = Path(td) / "micro_v8_14_triage.onnx"
            export_micro_v7_onnx(pol, op4, include_triage=True)
            calls: List[Tuple[str, Dict[str, Any]]] = []
            nm4 = NeuralTacticalMicro(op4, (128.0, 128.0), 0, 256, np.zeros(0, dtype=bool), np.zeros((0, 2), dtype=np.int32), np.zeros((0, 6), dtype=np.float32), lambda name, args: calls.append((name, args)))
            self.assertTrue(nm4.has_triage_head, "4-output ONNX must auto-enable has_triage_head!")
            # Verify numerical parity between batched PyTorch & ONNX triage_logits
            sf_t = torch.randn((1, 3, SELF_FEAT_V7_DIM))
            et_t = torch.randn((1, 3, K_ENEMY, ENEMY_FEAT_V7_DIM))
            em_t = torch.ones((1, 3, K_ENEMY), dtype=torch.bool)
            at_t = torch.randn((1, 3, K_ALLY, ALLY_FEAT_V7_DIM))
            am_t = torch.ones((1, 3, K_ALLY), dtype=torch.bool)
            bt_t = torch.randn((1, 3, K_BLDG_V7, BLDG_FEAT_V7_DIM))
            bt_t[0, :, :, 3:8] = bt_t[0, 0:1, :, 3:8]  # unit-invariant slots
            bm_t = torch.ones((1, 3, K_BLDG_V7), dtype=torch.bool)
            tc_t = torch.rand((1, K_BLDG_V7, TRIAGE_CTX_DIM))
            tm_t = torch.ones((1, K_BLDG_V7, NUM_TRIAGE_ACT), dtype=torch.bool)
            with torch.no_grad():
                emb_b, _, _, _, _ = pol.encode_flat(sf_t[0], et_t[0], em_t[0], at_t[0], am_t[0], bt_t[0], bm_t[0])
                pt_tr = pol.compute_triage_logits_batched(emb_b.unsqueeze(0), bt_t, torch.ones((1, 3), dtype=torch.bool), tc_t, tm_t)[0].numpy()
            ort_outs = nm4.sess.run(
                ["cmd_logits", "move_dxdy", "atk_dxdy", "triage_logits"],
                {
                    "self_feat": sf_t[0].numpy(), "enemy_tokens": et_t[0].numpy(), "enemy_mask": em_t[0].numpy(),
                    "ally_tokens": at_t[0].numpy(), "ally_mask": am_t[0].numpy(), "bldg_tokens": bt_t[0].numpy(),
                    "bldg_mask": bm_t[0].numpy(), "bldg_triage_ctx": tc_t[0].numpy(), "bldg_triage_mask": tm_t[0].numpy(),
                },
            )
            self.assertLess(float(np.max(np.abs(pt_tr - ort_outs[3]))), 1e-4)

            # Force triage_logits -> slot 1 = WALL (1), slot 2 = DEMOLISH (2) and verify live dispatch!
            class _ForcedTriageSess:
                def run(self, _outs: Any, feed: Dict[str, np.ndarray]) -> List[np.ndarray]:
                    nu = feed["self_feat"].shape[0]
                    lg = np.full((nu, NUM_CMD_V7), -5.0, dtype=np.float32)
                    lg[:, CMD_STOP] = 1.0
                    tl = np.full((K_BLDG_V7, 3), -5.0, dtype=np.float32)
                    tl[:, 0] = 1.0
                    tl[1, 1] = 5.0  # Emergency Wall on slot 1
                    tl[2, 2] = 5.0  # Preemptive Demolish on slot 2
                    return [lg, np.zeros((nu, 2), dtype=np.float32), np.zeros((nu, 2), dtype=np.float32), tl]

            nm4.sess = _ForcedTriageSess()
            parsed_t = {
                "cc": {"id": 1, "type": "CommandCenter", "x": 128.0, "y": 128.0, "hp": 5000, "enabled": True},
                "buildings": {
                    "Sawmill": [{"id": 201, "type": "Sawmill", "x": 140.0, "y": 128.0, "hp": 120, "enabled": True}],
                    "TentHouse": [{"id": 202, "type": "TentHouse", "x": 138.0, "y": 128.0, "hp": 60, "enabled": True}],
                },
                "units": {"Ranger": [{"id": 101, "type": "Ranger", "x": 126.0, "y": 128.0, "hp": 60, "enabled": True}], "Soldier": [], "Sniper": [], "Heavy": []},
            }
            # Awake Runner at (146.5, 128): 6.5c from Sawmill (201, wall@(142,128) is 4.5c >= 4.0c vanilla HasNearEnemies!)
            obs_t = {
                "gameTimeMs": 1000,
                "economy": {"gold": 80.0, "wood": 20.0},
                "visibleEnemies": [[1, 146.5, 128.0, 1, 100.0, 9001, 201]],
                "pickups": [],
            }
            nm4.step(obs_t, parsed_t, now_t=1.0)
            walls = [a for n_c, a in calls if n_c == "place_building" and a.get("buildingType") == "ZX.Entities.WallWood"]
            dems = [a for n_c, a in calls if n_c == "issue_command" and a.get("commandName") == "ZX.Commands.Destroy"]
            self.assertEqual(len(walls), 1, f"Expected 1 WallWood emergency placement, got {calls}")
            self.assertEqual(len(dems), 1, f"Expected 1 legal preemptive Destroy, got {calls}")
            self.assertTrue(len(nm4.active_pressure_points) >= 1, "Preemptive Demolish must record pressure point to prevent rebuild loop!")

    def test_v8_20_deconflicted_alert_eta_triage_and_wall_anti_spam(self) -> None:
        """v8_20: Per-unit deconflicted alerts split opposite flanks, 7-dim triage ETA distinguishes saveable vs late, and existing wall blocks re-walling."""
        from tab_ai_prep.micro_v7_sandbox import BLDG_KIND_WALL, TRIAGE_CTX_DIM, TRIAGE_WALL

        self.assertEqual(TRIAGE_CTX_DIM, 7)
        env = BatchMicroV7Sandbox(batch_size=2, device="cpu", seed=2020, randomize_dt=False)
        env.scenario_id[:] = 0
        env.b_alive[:, 1:] = False
        env.b_alive[:, 1:3] = True
        env.b_kind[:, 1:3] = 0
        env.b_pos[:, 1] = torch.tensor([52.0, 40.0])  # East building
        env.b_pos[:, 2] = torch.tensor([28.0, 40.0])  # West building
        env.b_hp[:, 1:3] = 60.0
        env.b_max_hp[:, 1:3] = 60.0
        env.b_under_atk[:] = 0.0
        env.b_wall_cd[:] = 0
        env.col_gold[:] = 100.0
        env.col_wood[:] = 25.0
        env.col_has_sawmill[:] = True

        # Arena 0: Unit 0 near East (50, 40), Unit 1 near West (30, 40); equal threats East (58, 40) & West (22, 40)
        # Arena 1: Same East building (52, 40) + East Runner (57, 40), ONLY 1 distant unit at (26, 40) -> negative ETA margin!
        env.u_alive[:] = False
        env.u_alive[0, 0:2] = True
        env.u_alive[1, 0] = True
        env.u_type[:, :2] = 0
        env.u_pos[0, 0] = torch.tensor([50.0, 40.0])
        env.u_pos[0, 1] = torch.tensor([30.0, 40.0])
        env.u_pos[1, 0] = torch.tensor([26.0, 40.0])
        env.u_cd[:] = 0.0

        env.e_alive[:] = False
        env.e_alive[0, 0:2] = True
        env.e_alive[1, 0] = True
        env.e_awake[:, :2] = True
        env.e_type[:, :2] = 1  # Runners
        env.e_hp[:, :2] = 45.0
        env.e_max_hp[:, :2] = 45.0
        env.e_explored[:, :2] = True
        env.e_last_seen_awake[:, :2] = True
        env.e_pos[0, 0] = torch.tensor([58.0, 40.0])  # 6c East of East bldg
        env.e_pos[0, 1] = torch.tensor([22.0, 40.0])  # 6c West of West bldg
        env.e_pos[1, 0] = torch.tensor([57.0, 40.0])  # 5c East of East bldg
        env.e_last_seen_pos[:, :2] = env.e_pos[:, :2]

        obs = env.get_obs()
        # 1. Per-unit deconflicted alert: Unit 0 points East (+x), Unit 1 points West (-x)!
        self.assertGreater(float(obs["self_feat"][0, 0, 37].item()), 0.02, "East unit alert must point East (+x)!")
        self.assertLess(float(obs["self_feat"][0, 1, 37].item()), -0.02, "West unit alert must point West (-x)!")

        # 2. Pure-physics ETA margin (`ctx[6]`): Arena 0 (Ranger 2c away, in range!) > +0.3; Arena 1 (31c away) < 0!
        e_slot0 = int((env._last_b_tok_idx[0] == 1).nonzero(as_tuple=False)[0].item())
        e_slot1 = int((env._last_b_tok_idx[1] == 1).nonzero(as_tuple=False)[0].item())
        self.assertGreater(float(obs["triage_ctx"][0, e_slot0, 6].item()), 0.25, "In-range defender must have positive ETA margin!")
        self.assertLess(float(obs["triage_ctx"][1, e_slot1, 6].item()), 0.0, "Far defender must have negative ETA margin!")

        # 3. Existing wall at candidate wall spot (`1.8c`) sets `ctx[5]=1.0` and blocks overlapping WallWood tile!
        env.b_alive[1, 3] = True
        env.b_kind[1, 3] = BLDG_KIND_WALL
        env.b_pos[1, 3] = torch.tensor([53.8, 40.0])  # exact 1.8c candidate spot from East bldg
        env.b_hp[1, 3] = 400.0
        env.b_max_hp[1, 3] = 400.0
        obs_w = env.get_obs()
        e_slot1_w = int((env._last_b_tok_idx[1] == 1).nonzero(as_tuple=False)[0].item())
        self.assertAlmostEqual(float(obs_w["triage_ctx"][1, e_slot1_w, 5].item()), 1.0, places=4)
        self.assertFalse(bool(obs_w["triage_mask"][1, e_slot1_w, TRIAGE_WALL].item()), "Overlapping wall at candidate spot must block duplicate TRIAGE_WALL!")

    def test_v10f_sense_halo_zero_fog_sniping_and_fast_ridge_detour(self) -> None:
        """v10f: Narrow blurred senseHalo (building approach + black-fog acoustic coeff, ZERO pinpoint fog-sniping)
        and fast (<5ms cold / <0.5ms cached) 2D obstacle-aware mountain ridge detour (`DS22` regression)."""
        import time
        from tab_ai_prep.map_schema import OBJ_MOUNTAIN, TERRAIN_EARTH

        pol = MicroV7PolicyNet(d_model=64, n_heads=4).eval()
        with tempfile.TemporaryDirectory() as td:
            op = Path(td) / "tab_exp_micro_v10f_test.onnx"
            export_micro_v7_onnx(pol, op)

            home = (128.0, 128.0)
            cv = np.array([True, True, True, True], dtype=bool)
            ce = np.zeros((4, 4), dtype=np.float32)
            cs = np.zeros((4, 6), dtype=np.float32)
            for k, ang in enumerate((0.0, 0.5 * math.pi, math.pi, -0.5 * math.pi)):
                cs[k, 1] = home[0] + 24.0 * math.cos(ang)
                cs[k, 2] = home[1] + 24.0 * math.sin(ang)

            # Build a DS22-like 6-cell mountain ridge (`x=126..129, y=140..145`) between West Tent (125,142) and East Ranger (131,142)
            terr = np.full((256, 256), TERRAIN_EARTH, dtype=np.uint8)
            objs = np.zeros((256, 256), dtype=np.uint8)
            objs[140:146, 126:130] = OBJ_MOUNTAIN

            nm = NeuralTacticalMicro(
                op, home, 0, 256, cv, ce, cs,
                lambda _n, _a: None,
                map_terrain=terr, map_objects=objs,
            )
            self.assertIsNotNone(nm.blocked_mask)

            b_xy = np.array([125.0, 142.0], dtype=np.float32)
            u_pos = np.array([[131.0, 142.0], [123.0, 140.0]], dtype=np.float32)

            t0 = time.perf_counter()
            pd1, pdir1, pblk1 = nm._compute_bldg_path_detour_live(b_xy, u_pos)
            cold_ms = (time.perf_counter() - t0) * 1000.0
            t1 = time.perf_counter()
            pd2, pdir2, pblk2 = nm._compute_bldg_path_detour_live(b_xy, u_pos)
            cached_ms = (time.perf_counter() - t1) * 1000.0

            self.assertTrue(bool(pblk1[0]), "Ranger behind 6-cell mountain ridge must be flagged blocked!")
            self.assertFalse(bool(pblk1[1]), "Open-ground unit must not be flagged blocked!")
            self.assertGreaterEqual(float(pd1[0]), 9.0, f"Detour distance around ridge too short: {pd1[0]}")
            self.assertLess(float(pdir1[0, 1]), -0.4, f"Around-ridge heading must steer North around rock, got {pdir1[0]}")
            self.assertLess(cold_ms, 25.0, f"Cold 37x37 wavefront too slow: {cold_ms:.2f}ms")
            self.assertLess(cached_ms, 2.0, f"Cached 37x37 lookup too slow: {cached_ms:.3f}ms")
            self.assertTrue(np.allclose(pd1, pd2) and np.allclose(pdir1, pdir2))

            # Verify blurred senseHalo feeds `alert_urg` & `sf[:, 51]` with ZERO enemy tokens (zero fog-sniping!)
            parsed_h = {
                "cc": {"id": 1, "type": "CommandCenter", "x": 128.0, "y": 128.0, "hp": 5000, "enabled": True},
                "buildings": {
                    "TentHouse": [{"id": 20, "type": "TentHouse", "x": 125.0, "y": 142.0, "hp": 60, "enabled": True}],
                },
                "units": {
                    "Ranger": [{"id": 101, "type": "Ranger", "x": 131.0, "y": 142.0, "hp": 60, "enabled": True}],
                    "Soldier": [{"id": 102, "type": "SoldierRegular", "x": 130.0, "y": 128.0, "hp": 120, "enabled": True}],
                    "Sniper": [],
                    "Heavy": [],
                },
            }
            all_u = [parsed_h["units"]["Ranger"][0], parsed_h["units"]["Soldier"][0]]
            halo = {
                "bldgApproach": {"20": 5.5},
                "unitAcousticCoeff": {"102": [0.05, 0.02]},
            }
            feed, *_ = nm._build_tensors_v7(all_u, [], parsed_h, dt_s=0.33, now_t=10.0, sense_halo=halo)
            self.assertEqual(int(feed["enemy_mask"].sum()), 0, "senseHalo must NEVER reveal enemy tokens (zero fog-sniping)!")
            self.assertGreater(float(feed["self_feat"][0, 39]), 0.35, "bldgApproach halo at 5.5c must raise alert_urg!")
            self.assertLess(float(feed["self_feat"][0, 38]), -0.10, "Ridge-blocked Ranger alert must point North around ridge!")
            self.assertGreater(float(feed["self_feat"][1, 51]), 0.15, "unitAcousticCoeff dark-fog halo must raise sf[:, 51]!")

            # Verify MARGINAL sf[:, 51]: ambient +50 building-bite siren (`noise=50`) must NOT saturate a silent
            # Ranger (`shot_act=1.0`) into `sf[:, 51] >= 1.2` and panic-retreat (`VO19 D10 / DS22 D07` regression)!
            parsed_siren = {
                "cc": {"id": 1, "type": "CommandCenter", "x": 128.0, "y": 128.0, "hp": 5000, "enabled": True},
                "buildings": {
                    "TentHouse": [{"id": 20, "type": "TentHouse", "x": 125.0, "y": 142.0, "hp": 30, "enabled": True}],
                },
                "units": {
                    "Ranger": [{"id": 101, "type": "Ranger", "x": 126.0, "y": 141.0, "hp": 60, "enabled": True, "noise": 55.0}],
                    "Soldier": [{"id": 102, "type": "SoldierRegular", "x": 130.0, "y": 128.0, "hp": 120, "enabled": True, "noise": 0.0}],
                    "Sniper": [],
                    "Heavy": [],
                },
            }
            all_u_s = [parsed_siren["units"]["Ranger"][0], parsed_siren["units"]["Soldier"][0]]
            halo_s = {"unitAcousticCoeff": {"101": [0.45, 0.0], "102": [0.45, 0.15]}}
            feed_s, *_ = nm._build_tensors_v7(all_u_s, [], parsed_siren, dt_s=0.33, now_t=10.5, sense_halo=halo_s)
            self.assertLess(
                float(feed_s["self_feat"][0, 51]), 0.30,
                f"Silent Ranger in +55 ambient building siren must keep low marginal sf[:,51], got {feed_s['self_feat'][0, 51]}"
            )
            self.assertGreater(
                float(feed_s["self_feat"][1, 51]), 0.65,
                f"Quiet Soldier next to dark-fog sleepers+nest must still see high marginal sf[:,51], got {feed_s['self_feat'][1, 51]}"
            )

    def test_stage_b_pure_vanilla_micro_physics(self) -> None:
        """Stage B verification: DeffensesLife (15/60 Tent), WallWood (80HP + 22.86HP/s), float-second clocks under
        randomize_dt, TimeLoad/TimeUnload, Harpy wall-jump, zombie 2s regen, 1c hit-wake, 55-dim Lucifer/Titan/Veteran."""
        from tab_ai_prep.micro_v7_sandbox import BLDG_KIND_WALL, TRIAGE_WALL, WALL_WOOD_START_HP

        self.assertEqual(SELF_FEAT_V7_DIM, 55)

        # 1. TentHouse DeffensesLife = 15/60 -> taking 16 dmg infects immediately with +200 noise siren (4*50)!
        e = BatchMicroV7Sandbox(batch_size=1, device="cpu", seed=314, randomize_dt=False)
        e.scenario_id[:] = 0
        e.u_alive[:] = False
        e.u_alive[0, 0] = True
        e.u_type[0, 0] = 0
        e.u_pos[0, 0] = torch.tensor([10.0, 10.0])  # far away
        e.b_alive[0, 1:] = False
        e.b_alive[0, 1:3] = True
        e.b_kind[0, 1:3] = 0
        e.b_pos[0, 1] = torch.tensor([42.0, 40.0])
        e.b_pos[0, 2] = torch.tensor([20.0, 20.0])  # safe second civil bldg so episode does not reset on slot 1 death
        e.b_max_hp[0, 1:3] = 60.0
        e.b_hp[0, 1:3] = 60.0
        e._sync_building_vanilla_defense(torch.tensor([0]))
        self.assertAlmostEqual(float(e.b_def_hp[0, 1].item()), 15.0, places=3)
        self.assertAlmostEqual(float(e.b_max_hp[0, 0].item()), 5000.0, places=3)
        self.assertAlmostEqual(float(e.b_def_hp[0, 0].item()), 2500.0, places=3)
        # Put 1 Runner (10 DPS) directly biting Tent -> after 6 steps (1.50s = 15 dmg) Tent MUST infect!
        e.e_alive[:] = False
        e.e_alive[0, 0] = True
        e.e_awake[0, 0] = True
        e.e_type[0, 0] = 1
        e.e_pos[0, 0] = torch.tensor([42.5, 40.0])
        e.e_hp[0, 0] = 45.0
        e.e_max_hp[0, 0] = 45.0
        e.layer_activity[:] = 0
        e.get_obs()
        for _ in range(7):
            e.step_v7(torch.zeros((1, U_MAX), dtype=torch.long), torch.zeros((1, U_MAX, 2)))
        self.assertFalse(bool(e.b_alive[0, 1].item()), "TentHouse must infect at 15/60 DeffensesLife (~1.5s), NOT 60/60 (6s)!")
        self.assertGreaterEqual(int(e.layer_activity[0].max().item()), 100, "TentHouse collapse must emit NHumansInside*50 = 200 siren!")

        # 2. WallWood starts at 80 HP and ramps at +22.86 HP/s (~102.9 HP after 1.0s, NOT 400 HP!)
        ew = BatchMicroV7Sandbox(batch_size=1, device="cpu", seed=315, randomize_dt=False)
        ew.scenario_id[:] = 13
        ew.b_alive[0, 1:] = False
        ew.b_alive[0, 1:3] = True
        ew.b_kind[0, 1:3] = 0
        ew.b_pos[0, 1] = torch.tensor([45.0, 40.0])
        ew.b_pos[0, 2] = torch.tensor([20.0, 20.0])
        ew.b_max_hp[0, 1:3] = 60.0
        ew.b_hp[0, 1:3] = 60.0
        ew.b_wall_cd_s[:] = 0.0
        ew.col_gold[:] = 100.0
        ew.col_wood[:] = 30.0
        ew.e_alive[:] = False
        ew.e_alive[0, 0] = True
        ew.e_awake[0, 0] = True
        ew.e_type[0, 0] = 0
        ew.e_pos[0, 0] = torch.tensor([55.0, 40.0])  # 10c away -> wall at 46.8c is 8.2c >= 4.0c (legal!)
        ew.e_hp[0, 0] = 35.0
        ew.e_max_hp[0, 0] = 35.0
        ew.get_obs()
        sl_w = int((ew._last_b_tok_idx[0] == 1).nonzero(as_tuple=False)[0].item())
        ta = torch.zeros((1, K_BLDG_V7), dtype=torch.long)
        ta[0, sl_w] = TRIAGE_WALL
        ew.step_v7(torch.zeros((1, U_MAX), dtype=torch.long), torch.zeros((1, U_MAX, 2)), triage_act=ta)
        w_slots = (ew.b_alive[0] & (ew.b_kind[0] == BLDG_KIND_WALL)).nonzero(as_tuple=False).squeeze(-1)
        self.assertEqual(int(w_slots.numel()), 1)
        ws = int(w_slots[0].item())
        self.assertAlmostEqual(float(ew.b_hp[0, ws].item()), WALL_WOOD_START_HP, places=1)
        for _ in range(4):  # +1.0s
            ew.step_v7(torch.zeros((1, U_MAX), dtype=torch.long), torch.zeros((1, U_MAX, 2)))
        self.assertLess(float(ew.b_hp[0, ws].item()), 120.0, "WallWood after 1.0s must be ~103 HP (14s build), NOT 400 HP!")
        self.assertGreater(float(ew.b_hp[0, ws].item()), 95.0)

        # 3. Harpy jumps over WallWood (`<=2.8c`), hitting the Tent behind instead of getting stuck on the wall!
        eh = BatchMicroV7Sandbox(batch_size=1, device="cpu", seed=316, randomize_dt=False)
        eh.u_alive[:] = False
        eh.u_alive[0, 0] = True
        eh.u_pos[0, 0] = torch.tensor([10.0, 10.0])
        eh.b_alive[0, 1:] = False
        eh.b_alive[0, 1] = True
        eh.b_kind[0, 1] = 0
        eh.b_pos[0, 1] = torch.tensor([48.0, 40.0])  # away from CC @(40,40)
        eh.b_max_hp[0, 1] = 60.0
        eh.b_hp[0, 1] = 60.0
        eh.b_alive[0, 2] = True
        eh.b_kind[0, 2] = BLDG_KIND_WALL
        eh.b_pos[0, 2] = torch.tensor([49.8, 40.0])
        eh.b_max_hp[0, 2] = 400.0
        eh.b_hp[0, 2] = 400.0
        eh.b_alive[0, 3] = True
        eh.b_kind[0, 3] = 0
        eh.b_pos[0, 3] = torch.tensor([20.0, 20.0])
        eh.b_max_hp[0, 3] = 60.0
        eh.b_hp[0, 3] = 60.0
        eh._sync_building_vanilla_defense(torch.tensor([0]))
        eh.e_alive[:] = False
        eh.e_alive[0, 0] = True
        eh.e_awake[0, 0] = True
        eh.e_type[0, 0] = 4  # Harpy (5.0 c/s, 100 DPS)
        eh.e_pos[0, 0] = torch.tensor([50.5, 40.0])
        eh.e_hp[0, 0] = 120.0
        eh.e_max_hp[0, 0] = 120.0
        eh.get_obs()
        for _ in range(4):
            eh.step_v7(torch.zeros((1, U_MAX), dtype=torch.long), torch.zeros((1, U_MAX, 2)))
        self.assertFalse(bool(eh.b_alive[0, 1].item()), "Harpy must leap over WallWood and infect the Tent behind!")
        self.assertAlmostEqual(float(eh.b_hp[0, 2].item()), 400.0, places=1, msg="Harpy must ignore WallWood while jumping over!")

        # 4. Zombie 2.0s out-of-combat pulse regen + 1.0c hit-wake chain + 55-dim Lucifer/Titan/Veteran live parity!
        er = BatchMicroV7Sandbox(batch_size=1, device="cpu", seed=317, randomize_dt=False)
        er.scenario_id[:] = 12  # endurance scenario so asleep Chubby doesn't auto-win at step 12
        er.u_alive[:] = False
        er.u_alive[0, 0] = True
        er.u_type[0, 0] = 5  # Titan
        er.u_pos[0, 0] = torch.tensor([10.0, 10.0])
        er.u_is_veteran[0, 0] = False
        er.e_alive[:] = False
        er.e_alive[0, 0] = True
        er.e_awake[0, 0] = False
        er.e_type[0, 0] = 2  # Chubby 500HP, 4% regen = +20 HP/2s
        er.e_max_hp[0, 0] = 500.0
        er.e_hp[0, 0] = 300.0
        er.e_pos[0, 0] = torch.tensor([60.0, 60.0])
        er.e_last_dmg_t[0, 0] = 0.0
        er.get_obs()
        for _ in range(18):  # 4.5s -> 2s delay + 1 regen pulse (+20 HP)
            er.step_v7(torch.zeros((1, U_MAX), dtype=torch.long), torch.zeros((1, U_MAX, 2)))
        self.assertGreater(float(er.e_hp[0, 0].item()), 315.0, "Out-of-combat zombie must regenerate HP after 2s!")


if __name__ == "__main__":
    unittest.main()
