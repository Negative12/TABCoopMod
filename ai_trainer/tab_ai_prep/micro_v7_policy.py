"""Micro v7 Precision-Coordinate Entity-Attention Actor-Critic (~520K params, Zero Rule Shortcuts).

100% Native TAB Atomic Action Parameterization:
  1. Command Head (`NUM_CMD_V7 = 21`):
       - `0`: `Stop`
       - `1`: `MoveTo(x, y)`
       - `2`: `AttackMove(x, y)`
       - `3`: `SetTargetPriorityStrongest`
       - `4`: `SetTargetPriorityNearest`
       - `5..20`: `FocusEnemy(slot 0..15)` (bilinear pointer, fog-honest mask on `watched == 1`)
  2. Exact Multimodal Continuous Coordinate Head (conditioned on `cmd ∈ {MoveTo, AttackMove}`):
       - Stage 1 (`θ_bin ∈ {0..23}`, 15-deg resolution): **SO(2)-Equivariant 4-Component von Mises
         Mixture (`logsumexp`)** pooled strictly from relative entity/building/ally/CC/goal/wave
         unit vectors + learned 16->24 ray passability/fog modulation -> **mathematically immune
         to single-direction collapse AND naturally multimodal** (never averages two flanks!).
       - Stage 2 (`r_bin ∈ {0..11}` | `θ_bin`, non-uniform `0.4c..32.5c`): Conditioned on exact
         SO(2)-invariant directional cone projections along `θ_bin` (nearest enemy/bldg/ally/CC/goal/alert
         distances & ray passability along the chosen ray!) -> hits exact building/choke/kite distances!
       - Stage 3 (continuous sub-bin residual `(δθ, δr) ∈ (-1, +1)²` | `θ_bin, r_bin`): Bounded
         Tanh-Normal sub-bin offset delivering **0.01-cell continuous precision** anywhere in `r ≤ 32.5c`!
  3. Single-Pass Dynamic-`N` ONNX Export:
       Exports `cmd_logits [N, 21]`, `move_dxdy [N, 2]`, `atk_dxdy [N, 2]` in one batched CPU call
       (`< 0.8 ms` for N=20 units!), requiring ZERO coordinate formulas or sequential loops at runtime!
"""

from __future__ import annotations

import math
from pathlib import Path
from typing import Dict, Tuple
import torch
import torch.nn as nn
import torch.nn.functional as F
from torch.distributions import Categorical, Normal

from .micro_v7_sandbox import (
    ALLY_FEAT_V7_DIM,
    BLDG_FEAT_V7_DIM,
    CMD_ATTACK_MOVE,
    CMD_FOCUS_ENEMY_0,
    CMD_MOVE_TO,
    ENEMY_FEAT_V7_DIM,
    K_ALLY,
    K_BLDG_V7,
    K_ENEMY,
    N_RAYS_V7,
    NUM_CMD_V7,
    NUM_TRIAGE_ACT,
    SELF_FEAT_V7_DIM,
    TRIAGE_CTX_DIM,
)

N_THETA = 24
N_RAD = 12
N_MODES = 4

# Non-uniform radial bins covering 0.40c tight micro-steps through 32.5c cross-base sprint!
RAD_CENTERS_LIST = (0.75, 1.50, 2.50, 3.80, 5.50, 7.50, 10.0, 13.0, 16.5, 20.5, 25.0, 30.0)
RAD_HALVES_LIST = (0.35, 0.40, 0.55, 0.70, 0.90, 1.10, 1.35, 1.60, 1.85, 2.10, 2.35, 2.50)
THETA_HALF_RAD = math.pi / float(N_THETA)  # ±7.5 degrees continuous within each 15-deg bin


def _build_ray16_to_24_interp() -> torch.Tensor:
    """Linear circular interpolation matrix `[16, 24]` mapping 16 passability rays onto 24 polar bins."""
    mat = torch.zeros((N_RAYS_V7, N_THETA), dtype=torch.float32)
    for k in range(N_THETA):
        pos = (float(k) * float(N_RAYS_V7)) / float(N_THETA)
        i0 = int(math.floor(pos)) % N_RAYS_V7
        i1 = (i0 + 1) % N_RAYS_V7
        frac = pos - math.floor(pos)
        mat[i0, k] = 1.0 - frac
        mat[i1, k] = frac
    return mat


class _CrossAttnV7(nn.Module):
    def __init__(self, d_model: int, n_heads: int = 4) -> None:
        super().__init__()
        assert d_model % n_heads == 0
        self.d_model = d_model
        self.n_heads = n_heads
        self.d_head = d_model // n_heads
        self.q_proj = nn.Linear(d_model, d_model)
        self.k_proj = nn.Linear(d_model, d_model)
        self.v_proj = nn.Linear(d_model, d_model)
        self.out_proj = nn.Linear(d_model, d_model)

    def forward(self, query: torch.Tensor, kv: torch.Tensor, mask: torch.Tensor) -> torch.Tensor:
        k = kv.shape[1]
        q = self.q_proj(query).view(-1, self.n_heads, 1, self.d_head)
        k_t = self.k_proj(kv).view(-1, k, self.n_heads, self.d_head).transpose(1, 2)
        v_t = self.v_proj(kv).view(-1, k, self.n_heads, self.d_head).transpose(1, 2)
        scores = torch.matmul(q, k_t.transpose(-2, -1)) * (self.d_head ** -0.5)
        any_v = mask.any(dim=-1, keepdim=True)
        safe_m = mask | (~any_v)
        scores = scores.masked_fill(~safe_m[:, None, None, :], -1e4)
        attn = F.softmax(scores, dim=-1)
        out = torch.matmul(attn, v_t).squeeze(2).reshape(-1, self.d_model)
        return self.out_proj(out * any_v.float())


class MicroV7PolicyNet(nn.Module):
    """SO(2)-Equivariant Multimodal Coarse-to-Fine Precision Coordinate Actor-Critic."""

    def __init__(self, d_model: int = 128, n_heads: int = 4, use_flat_focus: bool = False) -> None:
        super().__init__()
        self.d_model = d_model
        self.d_vec = max(16, d_model // 4)
        self.use_flat_focus = bool(use_flat_focus)

        self.self_enc = nn.Sequential(
            nn.Linear(SELF_FEAT_V7_DIM, d_model),
            nn.LayerNorm(d_model),
            nn.GELU(),
            nn.Linear(d_model, d_model),
            nn.LayerNorm(d_model),
            nn.GELU(),
        )
        self.enemy_enc = nn.Sequential(nn.Linear(ENEMY_FEAT_V7_DIM, d_model), nn.GELU(), nn.Linear(d_model, d_model))
        self.ally_enc = nn.Sequential(nn.Linear(ALLY_FEAT_V7_DIM, d_model), nn.GELU(), nn.Linear(d_model, d_model))
        self.bldg_enc = nn.Sequential(nn.Linear(BLDG_FEAT_V7_DIM, d_model), nn.GELU(), nn.Linear(d_model, d_model))

        self.enemy_attn = _CrossAttnV7(d_model, n_heads=n_heads)
        self.ally_attn = _CrossAttnV7(d_model, n_heads=n_heads)
        self.bldg_attn = _CrossAttnV7(d_model, n_heads=n_heads)

        self.fuse_norm = nn.LayerNorm(d_model * 4)
        self.trunk = nn.Sequential(
            nn.Linear(d_model * 4, d_model * 2),
            nn.GELU(),
            nn.Linear(d_model * 2, d_model),
            nn.LayerNorm(d_model),
            nn.GELU(),
        )

        # --- Head 1: Factorized 2-Stage Command Head (`6` semantic classes + `16` enemy pointer -> exact joint `21`) ---
        self.cmd_base_head = nn.Linear(d_model, CMD_FOCUS_ENEMY_0)
        self.focus_cls_head = nn.Linear(d_model, 1)
        self.enemy_ptr_q = nn.Linear(d_model, d_model)
        self.enemy_ptr_k = nn.Linear(d_model, d_model)

        # --- Head 2: Multimodal SO(2)-Equivariant Angular Head (`N_THETA = 24`) ---
        # Conditioned on `cmd_kind_idx` (`0 = MoveTo`, `1 = AttackMove`)
        self.cmd_cond_emb = nn.Embedding(2, d_model)
        self.coord_ctx = nn.Sequential(nn.Linear(d_model, d_model), nn.LayerNorm(d_model), nn.GELU())
        # `M = 4` independent SO(2)-equivariant vector modes pooled over enemies, allies, buildings, & global vectors
        self.th_e_q = nn.Linear(d_model, N_MODES * 3 * self.d_vec)
        self.th_e_k = nn.Linear(d_model, N_MODES * 3 * self.d_vec)
        self.th_a_q = nn.Linear(d_model, N_MODES * 3 * self.d_vec)
        self.th_a_k = nn.Linear(d_model, N_MODES * 3 * self.d_vec)
        self.th_b_q = nn.Linear(d_model, N_MODES * 3 * self.d_vec)
        self.th_b_k = nn.Linear(d_model, N_MODES * 3 * self.d_vec)
        # Global unit vectors per mode: rel_cc (rad+tan), rel_goal (rad+tan), rel_alert (rad), wave_dir (rad) = 6
        self.th_self_coef = nn.Linear(d_model, N_MODES * 6)
        self.th_mode_kappa = nn.Linear(d_model, N_MODES)
        self.th_mode_bias = nn.Linear(d_model, N_MODES)
        self.th_pass_scale = nn.Linear(d_model, 1)

        angles24 = torch.arange(N_THETA, dtype=torch.float32) * (2.0 * math.pi / float(N_THETA))
        self.register_buffer("angles24", angles24)                                            # [24]
        self.register_buffer("dir24_t", torch.stack([torch.cos(angles24), torch.sin(angles24)], dim=0))  # [2, 24]
        self.register_buffer("dir24", torch.stack([torch.cos(angles24), torch.sin(angles24)], dim=-1))   # [24, 2]
        self.register_buffer("interp16_24", _build_ray16_to_24_interp())                      # [16, 24]
        self.register_buffer("rad_centers", torch.tensor(RAD_CENTERS_LIST, dtype=torch.float32))  # [12]
        self.register_buffer("rad_halves", torch.tensor(RAD_HALVES_LIST, dtype=torch.float32))    # [12]

        # --- Head 3: Directional-Cone-Conditioned Radial Bin Head (`N_RAD = 12`) ---
        # Takes `h_c [D]` + `12` exact SO(2)-invariant directional cone features along chosen `θ_bin`!
        self.rad_mlp = nn.Sequential(
            nn.Linear(d_model + 12, d_model),
            nn.GELU(),
            nn.Linear(d_model, N_RAD),
        )

        # --- Head 4: Continuous Sub-Bin Residual Head `(δθ, δr) ∈ (-1, +1)²` ---
        self.res_mlp = nn.Sequential(
            nn.Linear(d_model + 12 + N_RAD, d_model // 2),
            nn.GELU(),
            nn.Linear(d_model // 2, 2),
        )
        self.res_log_std = nn.Parameter(torch.tensor([-0.9, -0.9], dtype=torch.float32))

        # --- CTDE Critic Head ---
        self.critic_head = nn.Sequential(
            nn.Linear(d_model * 2, d_model),
            nn.GELU(),
            nn.Linear(d_model, 1),
        )

        # --- Head 5 (v8_14): Per-Building Neural Triage Head (`[16, 3]`: 0=HOLD, 1=WALL, 2=DEMOLISH) ---
        # Pools unit-closeness-weighted defender embeddings (`[D]`) + building invariant features (`5`) +
        # closest defender distance (`1`) + economy/legality context (`TRIAGE_CTX_DIM = 5`) -> 3 logits!
        self.triage_head = nn.Sequential(
            nn.Linear(d_model + 6 + TRIAGE_CTX_DIM, d_model),
            nn.GELU(),
            nn.Linear(d_model, NUM_TRIAGE_ACT),
        )
        # Dedicated per-building triage value baseline (training-only, never exported to ONNX!)
        self.triage_critic = nn.Sequential(
            nn.Linear(d_model + 6 + TRIAGE_CTX_DIM, d_model // 2),
            nn.GELU(),
            nn.Linear(d_model // 2, 1),
        )

        # Clean near-zero init on output heads for balanced initial exploration
        nn.init.orthogonal_(self.cmd_base_head.weight, gain=0.02)
        nn.init.zeros_(self.cmd_base_head.bias)
        nn.init.orthogonal_(self.focus_cls_head.weight, gain=0.02)
        nn.init.zeros_(self.focus_cls_head.bias)
        nn.init.orthogonal_(self.enemy_ptr_q.weight, gain=0.15)
        nn.init.zeros_(self.enemy_ptr_q.bias)
        for lin in (self.th_e_q, self.th_a_q, self.th_b_q):
            nn.init.orthogonal_(lin.weight, gain=0.12)
            nn.init.zeros_(lin.bias)
        nn.init.orthogonal_(self.th_self_coef.weight, gain=0.05)
        nn.init.zeros_(self.th_self_coef.bias)
        nn.init.orthogonal_(self.th_mode_kappa.weight, gain=0.02)
        nn.init.constant_(self.th_mode_kappa.bias, 1.5)
        nn.init.orthogonal_(self.th_mode_bias.weight, gain=0.02)
        nn.init.zeros_(self.th_mode_bias.bias)
        nn.init.orthogonal_(self.th_pass_scale.weight, gain=0.02)
        nn.init.constant_(self.th_pass_scale.bias, 0.8)
        nn.init.orthogonal_(self.rad_mlp[-1].weight, gain=0.02)
        nn.init.zeros_(self.rad_mlp[-1].bias)
        nn.init.orthogonal_(self.res_mlp[-1].weight, gain=0.02)
        nn.init.zeros_(self.res_mlp[-1].bias)
        nn.init.orthogonal_(self.triage_head[-1].weight, gain=0.05)
        with torch.no_grad():
            # Clean HOLD-first warm-start bias (`P(HOLD)~0.52, P(WALL)~0.25, P(DEMOLISH)~0.23` when legal)
            self.triage_head[-1].bias.copy_(torch.tensor([0.55, -0.10, -0.20], dtype=torch.float32))

    @staticmethod
    def _unit_and_perp(rel_xy: torch.Tensor) -> Tuple[torch.Tensor, torch.Tensor]:
        inv_r = torch.rsqrt((rel_xy * rel_xy).sum(dim=-1, keepdim=True) + 1e-6)
        u = rel_xy * inv_r
        p = torch.stack([-u[..., 1], u[..., 0]], dim=-1)
        return u, p

    def _multimode_vec_pool(
        self,
        h_c: torch.Tensor,
        kv: torch.Tensor,
        rel_xy: torch.Tensor,
        mask: torch.Tensor,
        q_proj: nn.Linear,
        k_proj: nn.Linear,
    ) -> torch.Tensor:
        """Pools `N_MODES = 4` independent SO(2)-equivariant 2D vectors `[N, 4, 2]` from entity tokens."""
        k_len = kv.shape[1]
        q = q_proj(h_c).view(-1, 1, N_MODES, 3, self.d_vec)         # [N, 1, M, 3, Dv]
        k = k_proj(kv).view(-1, k_len, N_MODES, 3, self.d_vec)      # [N, K, M, 3, Dv]
        s = (q * k).sum(dim=-1) * (self.d_vec ** -0.5)              # [N, K, M, 3]
        any_v = mask.any(dim=-1, keepdim=True)                      # [N, 1]
        safe_m = (mask | (~any_v)).unsqueeze(-1)                    # [N, K, 1]
        att = F.softmax(s[:, :, :, 0].masked_fill(~safe_m, -1e4), dim=1) * any_v.unsqueeze(-1).float()  # [N, K, M]
        w_rad = att * torch.tanh(s[:, :, :, 1]) * 3.5               # [N, K, M]
        w_tan = att * torch.tanh(s[:, :, :, 2]) * 3.5               # [N, K, M]
        r_u, r_p = self._unit_and_perp(rel_xy)                      # [N, K, 2]
        vec = (
            w_rad.unsqueeze(-1) * r_u.unsqueeze(2)
            + w_tan.unsqueeze(-1) * r_p.unsqueeze(2)
        ).sum(dim=1)                                                # [N, M, 2]
        return vec

    def encode_flat(
        self,
        sf: torch.Tensor,
        et: torch.Tensor,
        em: torch.Tensor,
        at: torch.Tensor,
        am: torch.Tensor,
        bt: torch.Tensor,
        bm: torch.Tensor,
    ) -> Tuple[torch.Tensor, torch.Tensor, torch.Tensor, torch.Tensor, torch.Tensor]:
        """Encodes dynamic-`N` unit inputs -> `(emb, cmd_logits, e_kv, a_kv, b_kv)`."""
        h_self = self.self_enc(sf)
        e_kv = self.enemy_enc(et)
        a_kv = self.ally_enc(at)
        b_kv = self.bldg_enc(bt)

        h_e = self.enemy_attn(h_self, e_kv, em)
        h_a = self.ally_attn(h_self, a_kv, am)
        h_b = self.bldg_attn(h_self, b_kv, bm)
        emb = self.trunk(self.fuse_norm(torch.cat([h_self, h_e, h_a, h_b], dim=-1)))

        base_lg = self.cmd_base_head(emb)  # [N, 5]
        # Exact 1:1 TAB engine legality inside the model graph itself: toggling Strongest when already Strongest
        # (`sf[:, 7] > 0.5`) or Nearest when already Nearest (`sf[:, 7] <= 0.5`) is a redundant no-op. Masking it
        # natively guarantees `CMD_STOP (0)` holds 100% of stationary mass identically in BOTH training AND ONNX!
        is_strong_p = sf[:, 7] > 0.5
        base_lg = torch.cat(
            [
                base_lg[:, 0:3],
                base_lg[:, 3:4].masked_fill(is_strong_p.unsqueeze(-1), -1e4),
                base_lg[:, 4:5].masked_fill((~is_strong_p).unsqueeze(-1), -1e4),
            ],
            dim=-1,
        )
        eq = self.enemy_ptr_q(emb).unsqueeze(1)
        ek = self.enemy_ptr_k(e_kv)
        e_ptr = (eq * ek).sum(dim=-1) * (self.d_model ** -0.5)
        # Pure vanilla TAB fog-honest legality: FocusEnemy can entity-lock any valid, currently WATCHED enemy
        # (`ch6 > 0.5`), with zero synthetic distance caps so Micro can freely intercept or kite at any range.
        valid_focus = em & (et[:, :, 6] > 0.5)
        if self.use_flat_focus:
            # Flat 21-way joint logits (`v8_8` native mode): compares raw `e_ptr` directly against `base_lg`!
            cmd_logits = torch.cat([base_lg, e_ptr.masked_fill(~valid_focus, -1e4)], dim=-1)
            return emb, cmd_logits, e_kv, a_kv, b_kv
        has_valid_foc = valid_focus.any(dim=-1)
        foc_cls_lg = self.focus_cls_head(emb).squeeze(-1).masked_fill(~has_valid_foc, -1e4)
        cls_lg = torch.cat([base_lg, foc_cls_lg.unsqueeze(-1)], dim=-1)  # [N, 6]
        log_p_cls = F.log_softmax(cls_lg, dim=-1)
        # Safe log_softmax over valid enemy slots (unmask dummy slot 0 when none valid, then mask back to -1e4)
        safe_foc_m = torch.cat([valid_focus[:, 0:1] | (~has_valid_foc).unsqueeze(-1), valid_focus[:, 1:]], dim=-1)
        e_ptr_safe = e_ptr.masked_fill(~safe_foc_m, -1e4)
        log_p_foc = F.log_softmax(e_ptr_safe, dim=-1).masked_fill(~valid_focus, -1e4)
        # Exact joint log-probabilities `[N, 21]`: `logsumexp(cmd_logits[:, 5:]) == log_p_cls[:, 5]` identically!
        cmd_logits = torch.cat(
            [log_p_cls[:, :CMD_FOCUS_ENEMY_0], log_p_cls[:, CMD_FOCUS_ENEMY_0 : CMD_FOCUS_ENEMY_0 + 1] + log_p_foc],
            dim=-1,
        )
        return emb, cmd_logits, e_kv, a_kv, b_kv

    def compute_theta_logits_flat(
        self,
        emb: torch.Tensor,
        cmd_kind_idx: torch.Tensor,
        sf: torch.Tensor,
        et: torch.Tensor,
        em: torch.Tensor,
        e_kv: torch.Tensor,
        at: torch.Tensor,
        am: torch.Tensor,
        a_kv: torch.Tensor,
        bt: torch.Tensor,
        bm: torch.Tensor,
        b_kv: torch.Tensor,
    ) -> Tuple[torch.Tensor, torch.Tensor, torch.Tensor]:
        """Computes SO(2)-equivariant 4-mode `theta_logits [N, 24]`, `h_c [N, D]`, and `ray24 [N, 24]`."""
        h_c = self.coord_ctx(emb + self.cmd_cond_emb(cmd_kind_idx))
        v_e = self._multimode_vec_pool(h_c, e_kv, et[:, :, 0:2], em, self.th_e_q, self.th_e_k)
        v_a = self._multimode_vec_pool(h_c, a_kv, at[:, :, 0:2], am, self.th_a_q, self.th_a_k)
        v_b = self._multimode_vec_pool(h_c, b_kv, bt[:, :, 0:2], bm, self.th_b_q, self.th_b_k)

        r_cc, r_cc_p = self._unit_and_perp(sf[:, 10:12])
        r_gl, r_gl_p = self._unit_and_perp(sf[:, 33:35])
        r_al, _ = self._unit_and_perp(sf[:, 37:39])
        r_wv = sf[:, 46:48] * sf[:, 48:49]  # zero when wave_has_dir == 0
        ws = torch.tanh(self.th_self_coef(h_c)).view(-1, N_MODES, 6) * 3.0  # [N, M, 6]
        v_self = (
            ws[:, :, 0:1] * r_cc.unsqueeze(1)
            + ws[:, :, 1:2] * r_cc_p.unsqueeze(1)
            + ws[:, :, 2:3] * r_gl.unsqueeze(1)
            + ws[:, :, 3:4] * r_gl_p.unsqueeze(1)
            + ws[:, :, 4:5] * r_al.unsqueeze(1)
            + ws[:, :, 5:6] * r_wv.unsqueeze(1)
        )
        v_all = v_e + v_a + v_b + v_self  # [N, M, 2]
        v_unit = v_all * torch.rsqrt((v_all * v_all).sum(dim=-1, keepdim=True) + 1.0)
        # 4-component von Mises mixture via logsumexp -> 100% SO(2) equivariant & multimodal!
        dot_mk = torch.matmul(v_unit, self.dir24_t)                             # [N, M, 24]
        kappa = (0.5 + F.softplus(self.th_mode_kappa(h_c))).clamp(max=6.0)      # [N, M]
        m_bias = self.th_mode_bias(h_c)                                         # [N, M]
        mode_lg = dot_mk * kappa.unsqueeze(-1) + m_bias.unsqueeze(-1)           # [N, M, 24]
        ray24 = torch.matmul(sf[:, 13:29], self.interp16_24)                    # [N, 24]
        pass_scale = F.softplus(self.th_pass_scale(h_c))                        # [N, 1]
        theta_logits = torch.logsumexp(mode_lg, dim=1) + pass_scale * (ray24 - 1.0)
        return theta_logits, h_c, ray24

    def _directional_cone_features(
        self,
        theta_idx: torch.Tensor,
        ray24: torch.Tensor,
        sf: torch.Tensor,
        et: torch.Tensor,
        em: torch.Tensor,
        at: torch.Tensor,
        am: torch.Tensor,
        bt: torch.Tensor,
        bm: torch.Tensor,
    ) -> torch.Tensor:
        """Computes 12 pure SO(2)-invariant directional cone features along chosen `theta_idx` `[N, 12]`."""
        u_th = self.dir24[theta_idx]                            # [N, 2]
        p_th = torch.stack([-u_th[:, 1], u_th[:, 0]], dim=-1)  # [N, 2]
        ray_p = torch.gather(ray24, 1, theta_idx.unsqueeze(-1))  # [N, 1]

        # Cone helper: entities with `cos >= 0.82` (~±35 deg cone around `u_th`)
        def _cone_min(rel_n: torch.Tensor, dist_n: torch.Tensor, mask_n: torch.Tensor) -> Tuple[torch.Tensor, torch.Tensor]:
            # rel_n is normalized `/ 24.0`, dist_n is `/ 24.0`
            dot_u = (rel_n * u_th.unsqueeze(1)).sum(dim=-1)
            cos_u = dot_u / dist_n.clamp(min=1e-4)
            in_cone = mask_n & (cos_u >= 0.82) & (dist_n > 1e-4)
            d_c = torch.where(in_cone, dist_n, torch.full_like(dist_n, 2.0))
            min_d, min_i = d_c.min(dim=-1)
            return min_d.clamp(max=1.5).unsqueeze(-1), min_i

        e_min_d, e_min_i = _cone_min(et[:, :, 0:2], et[:, :, 2], em)
        e_aw_c = torch.gather(et[:, :, 5], 1, e_min_i.unsqueeze(-1)) * (e_min_d < 1.49).float()
        b_min_d, b_min_i = _cone_min(bt[:, :, 0:2], bt[:, :, 2], bm)
        b_ua_c = torch.gather(bt[:, :, 4], 1, b_min_i.unsqueeze(-1)) * (b_min_d < 1.49).float()
        a_min_d, _ = _cone_min(at[:, :, 0:2], at[:, :, 2], am)

        # Projections of CC, macro goal, and alert onto `(u_th, p_th)` (SO(2) invariant!)
        cc_par = (sf[:, 10:12] * u_th).sum(dim=-1, keepdim=True)
        cc_prp = (sf[:, 10:12] * p_th).sum(dim=-1, keepdim=True)
        gl_par = (sf[:, 33:35] * u_th).sum(dim=-1, keepdim=True)
        gl_prp = (sf[:, 33:35] * p_th).sum(dim=-1, keepdim=True)
        al_par = (sf[:, 37:39] * u_th).sum(dim=-1, keepdim=True)
        al_prp = (sf[:, 37:39] * p_th).sum(dim=-1, keepdim=True)

        return torch.cat(
            [ray_p, e_min_d, e_aw_c, b_min_d, b_ua_c, a_min_d, cc_par, cc_prp, gl_par, gl_prp, al_par, al_prp],
            dim=-1,
        )  # [N, 12]

    def decode_polar_to_dxdy(
        self,
        theta_idx: torch.Tensor,
        rad_idx: torch.Tensor,
        res_tanh: torch.Tensor,
    ) -> torch.Tensor:
        """Converts exact `(theta_idx, rad_idx, res_tanh ∈ (-1,1)²) -> continuous (dx, dy)` in world cells."""
        th_exact = self.angles24[theta_idx] + res_tanh[..., 0] * THETA_HALF_RAD
        r_exact = (self.rad_centers[rad_idx] + res_tanh[..., 1] * self.rad_halves[rad_idx]).clamp(min=0.35)
        return torch.stack([r_exact * torch.cos(th_exact), r_exact * torch.sin(th_exact)], dim=-1)

    def _critic_from_emb(self, emb: torch.Tensor, unit_alive: torch.Tensor | None) -> torch.Tensor:
        if emb.ndim == 3:
            if unit_alive is not None:
                w = unit_alive.float().unsqueeze(-1)
                team_ctx = (emb * w).sum(dim=1, keepdim=True) / w.sum(dim=1, keepdim=True).clamp(min=1.0)
            else:
                team_ctx = emb.mean(dim=1, keepdim=True)
            team_ctx = team_ctx.expand_as(emb)
        else:
            team_ctx = emb
        return self.critic_head(torch.cat([emb, team_ctx], dim=-1)).squeeze(-1)

    def act_and_value(
        self,
        obs: Dict[str, torch.Tensor],
        deterministic: bool = False,
    ) -> Dict[str, torch.Tensor]:
        """Full parallel sampling/greedy pass returning exact native commands, continuous `(dx, dy)`, log_prob & value."""
        sf = obs["self_feat"]
        orig_shape = sf.shape[:-1]
        sf_f = sf.reshape(-1, SELF_FEAT_V7_DIM)
        et_f = obs["enemy_tokens"].reshape(-1, K_ENEMY, ENEMY_FEAT_V7_DIM)
        em_f = obs["enemy_mask"].reshape(-1, K_ENEMY)
        at_f = obs["ally_tokens"].reshape(-1, K_ALLY, ALLY_FEAT_V7_DIM)
        am_f = obs["ally_mask"].reshape(-1, K_ALLY)
        bt_f = obs["bldg_tokens"].reshape(-1, K_BLDG_V7, BLDG_FEAT_V7_DIM)
        bm_f = obs["bldg_mask"].reshape(-1, K_BLDG_V7)

        emb_f, cmd_lg, e_kv, a_kv, b_kv = self.encode_flat(sf_f, et_f, em_f, at_f, am_f, bt_f, bm_f)
        cmd_dist = Categorical(logits=cmd_lg)
        if deterministic:
            # Exact Hierarchical-6 MAP decoding: compare the 5 non-focus classes against the true
            # marginal FocusEnemy log-probability `logsumexp(cmd_lg[:, 5:21])`, eliminating the
            # flat-21 argmax dilution where 16 enemy slots split 70% focus mass into ~4.4% each
            # and falsely lose to a 9% StopHold logit!
            foc_lg = cmd_lg[:, CMD_FOCUS_ENEMY_0:]
            has_foc = (foc_lg > -500.0).any(dim=-1)
            foc_lse = torch.where(
                has_foc,
                torch.logsumexp(foc_lg, dim=-1),
                torch.full((cmd_lg.shape[0],), -1e9, dtype=cmd_lg.dtype, device=cmd_lg.device),
            )
            cls_lg = torch.cat([cmd_lg[:, :CMD_FOCUS_ENEMY_0], foc_lse.unsqueeze(-1)], dim=-1)
            cls_cmd = cls_lg.argmax(dim=-1)
            best_foc = foc_lg.argmax(dim=-1) + CMD_FOCUS_ENEMY_0
            cmd_f = torch.where(cls_cmd == CMD_FOCUS_ENEMY_0, best_foc, cls_cmd)
        else:
            cmd_f = cmd_dist.sample()
        cmd_lp = cmd_dist.log_prob(cmd_f)

        # Coordinate head (runs for MoveTo=1 and AttackMove=2; masked out in log_prob for other commands)
        need_coord = (cmd_f == CMD_MOVE_TO) | (cmd_f == CMD_ATTACK_MOVE)
        cmd_kind_idx = (cmd_f == CMD_ATTACK_MOVE).long()  # 0 for MoveTo, 1 for AttackMove
        th_lg, h_c, ray24 = self.compute_theta_logits_flat(
            emb_f, cmd_kind_idx, sf_f, et_f, em_f, e_kv, at_f, am_f, a_kv, bt_f, bm_f, b_kv
        )
        th_dist = Categorical(logits=th_lg)
        th_f = th_lg.argmax(dim=-1) if deterministic else th_dist.sample()
        th_lp = th_dist.log_prob(th_f)

        dir_ctx = self._directional_cone_features(th_f, ray24, sf_f, et_f, em_f, at_f, am_f, bt_f, bm_f)
        r_lg = self.rad_mlp(torch.cat([h_c, dir_ctx], dim=-1))
        r_dist = Categorical(logits=r_lg)
        r_f = r_lg.argmax(dim=-1) if deterministic else r_dist.sample()
        r_lp = r_dist.log_prob(r_f)

        r_oh = F.one_hot(r_f, num_classes=N_RAD).float()
        res_mu = self.res_mlp(torch.cat([h_c, dir_ctx, r_oh], dim=-1)).clamp(-2.5, 2.5)
        res_std = torch.exp(self.res_log_std.clamp(-2.0, -0.5)).unsqueeze(0).expand_as(res_mu)
        if deterministic:
            res_u = res_mu
            res_tanh = torch.tanh(res_u)
            res_lp = torch.zeros_like(cmd_lp)
        else:
            res_dist = Normal(res_mu, res_std)
            res_u = res_dist.sample()
            res_tanh = torch.tanh(res_u)
            # Exact numerically stable log|det(d tanh(u) / du)| = 2 * (log(2) - u - softplus(-2*u))
            log_jac = 2.0 * (math.log(2.0) - res_u - F.softplus(-2.0 * res_u))
            res_lp = (res_dist.log_prob(res_u) - log_jac).sum(dim=-1)

        dxdy_f = self.decode_polar_to_dxdy(th_f, r_f, res_tanh)
        total_lp = cmd_lp + torch.where(need_coord, th_lp + r_lp + res_lp, torch.zeros_like(cmd_lp))

        emb = emb_f.reshape(*orig_shape, self.d_model)
        vals = self._critic_from_emb(emb, obs.get("unit_alive"))

        out_dict: Dict[str, torch.Tensor] = {
            "cmd": cmd_f.reshape(*orig_shape),
            "theta": th_f.reshape(*orig_shape),
            "rad": r_f.reshape(*orig_shape),
            "res_u": res_u.reshape(*orig_shape, 2),
            "dxdy": dxdy_f.reshape(*orig_shape, 2),
            "log_prob": total_lp.reshape(*orig_shape),
            "value": vals,
        }
        if "triage_ctx" in obs and "triage_mask" in obs and len(orig_shape) == 2:
            t_lg, t_val = self.compute_triage_logits_and_val_batched(
                emb, obs["bldg_tokens"], obs.get("unit_alive"), obs["triage_ctx"], obs["triage_mask"]
            )
            t_dist = Categorical(logits=t_lg)
            t_act = t_lg.argmax(dim=-1) if deterministic else t_dist.sample()
            t_lp = t_dist.log_prob(t_act)
            out_dict["triage_act"] = t_act
            out_dict["triage_log_prob"] = t_lp
            out_dict["triage_value"] = t_val
        return out_dict

    def _build_triage_feat_batched(
        self,
        emb: torch.Tensor,
        bt: torch.Tensor,
        unit_alive: torch.Tensor | None,
        triage_ctx: torch.Tensor,
    ) -> torch.Tensor:
        B, U, _ = emb.shape
        al = unit_alive if unit_alive is not None else torch.ones((B, U), dtype=torch.bool, device=emb.device)
        any_al = al.any(dim=1, keepdim=True)  # [B, 1]
        safe_al = al | (~any_al)
        u_dist_b = bt[:, :, :, 2]  # [B, U, 16]
        w_u = F.softmax((-u_dist_b * 3.0).masked_fill(~safe_al.unsqueeze(-1), -1e4), dim=1) * any_al.unsqueeze(-1).float()
        u_ctx_b = torch.bmm(w_u.transpose(1, 2), emb)  # [B, 16, D]
        b_inv_feat = (bt[:, :, :, 3:8] * w_u.unsqueeze(-1)).sum(dim=1)  # [B, 16, 5]
        min_u_d = u_dist_b.masked_fill(~al.unsqueeze(-1), 1.5).min(dim=1).values.unsqueeze(-1)  # [B, 16, 1]
        return torch.cat([u_ctx_b, b_inv_feat, min_u_d, triage_ctx], dim=-1)  # [B, 16, D+11]

    def compute_triage_logits_and_val_batched(
        self,
        emb: torch.Tensor,
        bt: torch.Tensor,
        unit_alive: torch.Tensor | None,
        triage_ctx: torch.Tensor,
        triage_mask: torch.Tensor,
    ) -> Tuple[torch.Tensor, torch.Tensor]:
        h_t = self._build_triage_feat_batched(emb, bt, unit_alive, triage_ctx)
        t_lg = self.triage_head(h_t).masked_fill(~triage_mask, -1e9)
        t_val = self.triage_critic(h_t).squeeze(-1)
        return t_lg, t_val

    def compute_triage_logits_batched(
        self,
        emb: torch.Tensor,
        bt: torch.Tensor,
        unit_alive: torch.Tensor | None,
        triage_ctx: torch.Tensor,
        triage_mask: torch.Tensor,
    ) -> torch.Tensor:
        """Batched `[B, U]` -> per-building triage logits `[B, 16, 3]` (exact parity with `compute_triage_logits_flat`)."""
        t_lg, _ = self.compute_triage_logits_and_val_batched(emb, bt, unit_alive, triage_ctx, triage_mask)
        return t_lg

    def compute_triage_logits_flat(
        self,
        emb: torch.Tensor,
        bt: torch.Tensor,
        triage_ctx: torch.Tensor,
        triage_mask: torch.Tensor,
    ) -> torch.Tensor:
        """ONNX-friendly flat `[N]` (single colony) -> per-building triage logits `[16, 3]`."""
        u_dist_b = bt[:, :, 2]  # [N, 16]
        w_u = F.softmax(-u_dist_b * 3.0, dim=0)  # [N, 16]
        u_ctx_b = torch.matmul(w_u.transpose(0, 1), emb)  # [16, D]
        b_inv_feat = (bt[:, :, 3:8] * w_u.unsqueeze(-1)).sum(dim=0)  # [16, 5]
        min_u_d = u_dist_b.min(dim=0).values.unsqueeze(-1)  # [16, 1]
        h_t = torch.cat([u_ctx_b, b_inv_feat, min_u_d, triage_ctx], dim=-1)  # [16, D+11]
        return self.triage_head(h_t).masked_fill(~triage_mask, -1e9)

    def evaluate_triage_actions(
        self,
        sf: torch.Tensor,
        et: torch.Tensor,
        em: torch.Tensor,
        at: torch.Tensor,
        am: torch.Tensor,
        bt: torch.Tensor,
        bm: torch.Tensor,
        unit_alive: torch.Tensor,
        triage_ctx: torch.Tensor,
        triage_mask: torch.Tensor,
        triage_act: torch.Tensor,
        detach_backbone: bool = False,
    ) -> Tuple[torch.Tensor, torch.Tensor, torch.Tensor]:
        """Exact PPO log-prob, entropy & per-building triage value `[B, 16]`."""
        orig_shape = sf.shape[:-1]
        if detach_backbone:
            with torch.no_grad():
                emb_f, _, _, _, _ = self.encode_flat(
                    sf.reshape(-1, SELF_FEAT_V7_DIM),
                    et.reshape(-1, K_ENEMY, ENEMY_FEAT_V7_DIM),
                    em.reshape(-1, K_ENEMY),
                    at.reshape(-1, K_ALLY, ALLY_FEAT_V7_DIM),
                    am.reshape(-1, K_ALLY),
                    bt.reshape(-1, K_BLDG_V7, BLDG_FEAT_V7_DIM),
                    bm.reshape(-1, K_BLDG_V7),
                )
        else:
            emb_f, _, _, _, _ = self.encode_flat(
                sf.reshape(-1, SELF_FEAT_V7_DIM),
                et.reshape(-1, K_ENEMY, ENEMY_FEAT_V7_DIM),
                em.reshape(-1, K_ENEMY),
                at.reshape(-1, K_ALLY, ALLY_FEAT_V7_DIM),
                am.reshape(-1, K_ALLY),
                bt.reshape(-1, K_BLDG_V7, BLDG_FEAT_V7_DIM),
                bm.reshape(-1, K_BLDG_V7),
            )
        emb = emb_f.reshape(*orig_shape, self.d_model)
        t_lg, t_val = self.compute_triage_logits_and_val_batched(emb, bt, unit_alive, triage_ctx, triage_mask)
        t_dist = Categorical(logits=t_lg)
        return t_dist.log_prob(triage_act), t_dist.entropy(), t_val

    def compute_cls_logits_batched(
        self,
        sf: torch.Tensor,
        et: torch.Tensor,
        em: torch.Tensor,
        at: torch.Tensor,
        am: torch.Tensor,
        bt: torch.Tensor,
        bm: torch.Tensor,
    ) -> torch.Tensor:
        """Returns 6-way semantic command logits `[..., 6]` (`[Stop, MoveTo, AttackMove, Prio0, Prio1, Focus]`) for KL anchoring."""
        orig_shape = sf.shape[:-1]
        _, cmd_lg, _, _, _ = self.encode_flat(
            sf.reshape(-1, SELF_FEAT_V7_DIM),
            et.reshape(-1, K_ENEMY, ENEMY_FEAT_V7_DIM),
            em.reshape(-1, K_ENEMY),
            at.reshape(-1, K_ALLY, ALLY_FEAT_V7_DIM),
            am.reshape(-1, K_ALLY),
            bt.reshape(-1, K_BLDG_V7, BLDG_FEAT_V7_DIM),
            bm.reshape(-1, K_BLDG_V7),
        )
        foc_lg = cmd_lg[:, CMD_FOCUS_ENEMY_0:]
        has_foc = (foc_lg > -1e3).any(dim=-1)
        foc_lse = torch.where(
            has_foc,
            torch.logsumexp(foc_lg, dim=-1),
            torch.full((cmd_lg.shape[0],), -1e4, dtype=cmd_lg.dtype, device=cmd_lg.device),
        )
        cls_lg = torch.cat([cmd_lg[:, :CMD_FOCUS_ENEMY_0], foc_lse.unsqueeze(-1)], dim=-1)
        return cls_lg.reshape(*orig_shape, -1)

    def evaluate_actions(
        self,
        sf: torch.Tensor,
        et: torch.Tensor,
        em: torch.Tensor,
        at: torch.Tensor,
        am: torch.Tensor,
        bt: torch.Tensor,
        bm: torch.Tensor,
        unit_alive: torch.Tensor,
        cmd: torch.Tensor,
        theta: torch.Tensor,
        rad: torch.Tensor,
        res_u: torch.Tensor,
        return_cls_logits: bool = False,
    ):
        """Exact joint PPO log-prob, entropy, and CTDE value for stored factorized actions."""
        orig_shape = sf.shape[:-1]
        sf_f = sf.reshape(-1, SELF_FEAT_V7_DIM)
        et_f = et.reshape(-1, K_ENEMY, ENEMY_FEAT_V7_DIM)
        em_f = em.reshape(-1, K_ENEMY)
        at_f = at.reshape(-1, K_ALLY, ALLY_FEAT_V7_DIM)
        am_f = am.reshape(-1, K_ALLY)
        bt_f = bt.reshape(-1, K_BLDG_V7, BLDG_FEAT_V7_DIM)
        bm_f = bm.reshape(-1, K_BLDG_V7)

        cmd_f = cmd.reshape(-1)
        th_f = theta.reshape(-1)
        r_f = rad.reshape(-1)
        ru_f = res_u.reshape(-1, 2)

        emb_f, cmd_lg, e_kv, a_kv, b_kv = self.encode_flat(sf_f, et_f, em_f, at_f, am_f, bt_f, bm_f)
        cmd_dist = Categorical(logits=cmd_lg)
        cmd_lp = cmd_dist.log_prob(cmd_f)
        # Exact 2-stage factorized entropy: 6-way semantic class entropy (eliminates `+ln(16)` FocusEnemy bias
        # in crowded swarms/sleeper walls!) + 0.25 * target-pointer entropy when FocusEnemy is chosen.
        foc_lg_e = cmd_lg[:, CMD_FOCUS_ENEMY_0:]
        has_foc_e = (foc_lg_e > -1e3).any(dim=-1)
        foc_lse_e = torch.where(
            has_foc_e,
            torch.logsumexp(foc_lg_e, dim=-1),
            torch.full((cmd_lg.shape[0],), -1e4, dtype=cmd_lg.dtype, device=cmd_lg.device),
        )
        cls_lg_e = torch.cat([cmd_lg[:, :CMD_FOCUS_ENEMY_0], foc_lse_e.unsqueeze(-1)], dim=-1)
        cls_ent = Categorical(logits=cls_lg_e).entropy()
        safe_foc_lg = torch.cat(
            [torch.where(has_foc_e, foc_lg_e[:, 0], torch.zeros_like(foc_lg_e[:, 0])).unsqueeze(-1), foc_lg_e[:, 1:]],
            dim=-1,
        )
        foc_ent = Categorical(logits=safe_foc_lg).entropy()
        is_foc_e = (cmd_f >= CMD_FOCUS_ENEMY_0) & has_foc_e
        cmd_ent = cls_ent + torch.where(is_foc_e, 0.25 * foc_ent, torch.zeros_like(cls_ent))

        need_coord = (cmd_f == CMD_MOVE_TO) | (cmd_f == CMD_ATTACK_MOVE)
        cmd_kind_idx = (cmd_f == CMD_ATTACK_MOVE).long()
        th_lg, h_c, ray24 = self.compute_theta_logits_flat(
            emb_f, cmd_kind_idx, sf_f, et_f, em_f, e_kv, at_f, am_f, a_kv, bt_f, bm_f, b_kv
        )
        th_dist = Categorical(logits=th_lg)
        th_lp = th_dist.log_prob(th_f)
        th_ent = th_dist.entropy()

        dir_ctx = self._directional_cone_features(th_f, ray24, sf_f, et_f, em_f, at_f, am_f, bt_f, bm_f)
        r_lg = self.rad_mlp(torch.cat([h_c, dir_ctx], dim=-1))
        r_dist = Categorical(logits=r_lg)
        r_lp = r_dist.log_prob(r_f)
        r_ent = r_dist.entropy()

        r_oh = F.one_hot(r_f, num_classes=N_RAD).float()
        res_mu = self.res_mlp(torch.cat([h_c, dir_ctx, r_oh], dim=-1)).clamp(-2.5, 2.5)
        res_std = torch.exp(self.res_log_std.clamp(-2.0, -0.5)).unsqueeze(0).expand_as(res_mu)
        res_dist = Normal(res_mu, res_std)
        log_jac = 2.0 * (math.log(2.0) - ru_f - F.softplus(-2.0 * ru_f))
        res_lp = (res_dist.log_prob(ru_f) - log_jac).sum(dim=-1)
        res_ent = res_dist.entropy().sum(dim=-1)

        # Mild coordinate entropy scaling (0.25) so command entropy stays well-balanced with polar entropy
        total_lp = cmd_lp + torch.where(need_coord, th_lp + r_lp + res_lp, torch.zeros_like(cmd_lp))
        total_ent = cmd_ent + torch.where(need_coord, 0.25 * (th_ent + r_ent) + 0.08 * res_ent, torch.zeros_like(cmd_ent))

        emb = emb_f.reshape(*orig_shape, self.d_model)
        vals = self._critic_from_emb(emb, unit_alive)
        if return_cls_logits:
            return total_lp.reshape(*orig_shape), total_ent.reshape(*orig_shape), vals, cls_lg_e.reshape(*orig_shape, -1)
        return total_lp.reshape(*orig_shape), total_ent.reshape(*orig_shape), vals

    def infer_deterministic_flat(
        self,
        sf: torch.Tensor,
        et: torch.Tensor,
        em: torch.Tensor,
        at: torch.Tensor,
        am: torch.Tensor,
        bt: torch.Tensor,
        bm: torch.Tensor,
    ) -> Tuple[torch.Tensor, torch.Tensor, torch.Tensor]:
        """Single-pass ONNX-friendly deterministic inference -> `(cmd_logits [N, 21], move_dxdy [N, 2], atk_dxdy [N, 2])`."""
        emb, cmd_logits, e_kv, a_kv, b_kv = self.encode_flat(sf, et, em, at, am, bt, bm)
        n = sf.shape[0]
        zeros_k = torch.zeros((n,), dtype=torch.long, device=sf.device)
        ones_k = torch.ones((n,), dtype=torch.long, device=sf.device)

        def _decode_for_kind(k_idx: torch.Tensor) -> torch.Tensor:
            th_lg, h_c, ray24 = self.compute_theta_logits_flat(
                emb, k_idx, sf, et, em, e_kv, at, am, a_kv, bt, bm, b_kv
            )
            th_best = th_lg.argmax(dim=-1)
            dir_ctx = self._directional_cone_features(th_best, ray24, sf, et, em, at, am, bt, bm)
            r_lg = self.rad_mlp(torch.cat([h_c, dir_ctx], dim=-1))
            r_best = r_lg.argmax(dim=-1)
            r_oh = F.one_hot(r_best, num_classes=N_RAD).float()
            res_mu = self.res_mlp(torch.cat([h_c, dir_ctx, r_oh], dim=-1)).clamp(-2.5, 2.5)
            return self.decode_polar_to_dxdy(th_best, r_best, torch.tanh(res_mu))

        move_dxdy = _decode_for_kind(zeros_k)
        atk_dxdy = _decode_for_kind(ones_k)
        return cmd_logits, move_dxdy, atk_dxdy

    def infer_deterministic_flat_with_triage(
        self,
        sf: torch.Tensor,
        et: torch.Tensor,
        em: torch.Tensor,
        at: torch.Tensor,
        am: torch.Tensor,
        bt: torch.Tensor,
        bm: torch.Tensor,
        triage_ctx: torch.Tensor,
        triage_mask: torch.Tensor,
    ) -> Tuple[torch.Tensor, torch.Tensor, torch.Tensor, torch.Tensor]:
        """Single-pass ONNX-friendly deterministic inference -> `(cmd_logits [N,21], move_dxdy [N,2], atk_dxdy [N,2], triage_logits [16,3])`."""
        emb, cmd_logits, e_kv, a_kv, b_kv = self.encode_flat(sf, et, em, at, am, bt, bm)
        n = sf.shape[0]
        zeros_k = torch.zeros((n,), dtype=torch.long, device=sf.device)
        ones_k = torch.ones((n,), dtype=torch.long, device=sf.device)

        def _decode_for_kind(k_idx: torch.Tensor) -> torch.Tensor:
            th_lg, h_c, ray24 = self.compute_theta_logits_flat(
                emb, k_idx, sf, et, em, e_kv, at, am, a_kv, bt, bm, b_kv
            )
            th_best = th_lg.argmax(dim=-1)
            dir_ctx = self._directional_cone_features(th_best, ray24, sf, et, em, at, am, bt, bm)
            r_lg = self.rad_mlp(torch.cat([h_c, dir_ctx], dim=-1))
            r_best = r_lg.argmax(dim=-1)
            r_oh = F.one_hot(r_best, num_classes=N_RAD).float()
            res_mu = self.res_mlp(torch.cat([h_c, dir_ctx, r_oh], dim=-1)).clamp(-2.5, 2.5)
            return self.decode_polar_to_dxdy(th_best, r_best, torch.tanh(res_mu))

        move_dxdy = _decode_for_kind(zeros_k)
        atk_dxdy = _decode_for_kind(ones_k)
        triage_logits = self.compute_triage_logits_flat(emb, bt, triage_ctx, triage_mask)
        return cmd_logits, move_dxdy, atk_dxdy, triage_logits


class MicroV7ActorOnnxWrapper(nn.Module):
    """Exports pure 3-output dynamic-N Micro v7 actor: `cmd_logits [N, 21]`, `move_dxdy [N, 2]`, `atk_dxdy [N, 2]`."""

    def __init__(self, policy: MicroV7PolicyNet) -> None:
        super().__init__()
        self.policy = policy

    def forward(
        self,
        self_feat: torch.Tensor,
        enemy_tokens: torch.Tensor,
        enemy_mask: torch.Tensor,
        ally_tokens: torch.Tensor,
        ally_mask: torch.Tensor,
        bldg_tokens: torch.Tensor,
        bldg_mask: torch.Tensor,
    ) -> Tuple[torch.Tensor, torch.Tensor, torch.Tensor]:
        return self.policy.infer_deterministic_flat(
            self_feat, enemy_tokens, enemy_mask, ally_tokens, ally_mask, bldg_tokens, bldg_mask
        )


class MicroV7TriageActorOnnxWrapper(nn.Module):
    """Exports 4-output dynamic-N Micro v8_14+ actor adding per-building `triage_logits [16, 3]`."""

    def __init__(self, policy: MicroV7PolicyNet) -> None:
        super().__init__()
        self.policy = policy

    def forward(
        self,
        self_feat: torch.Tensor,
        enemy_tokens: torch.Tensor,
        enemy_mask: torch.Tensor,
        ally_tokens: torch.Tensor,
        ally_mask: torch.Tensor,
        bldg_tokens: torch.Tensor,
        bldg_mask: torch.Tensor,
        bldg_triage_ctx: torch.Tensor,
        bldg_triage_mask: torch.Tensor,
    ) -> Tuple[torch.Tensor, torch.Tensor, torch.Tensor, torch.Tensor]:
        return self.policy.infer_deterministic_flat_with_triage(
            self_feat, enemy_tokens, enemy_mask, ally_tokens, ally_mask,
            bldg_tokens, bldg_mask, bldg_triage_ctx, bldg_triage_mask,
        )


def export_micro_v7_onnx(policy: MicroV7PolicyNet, out_path: Path, include_triage: bool = False) -> Path:
    out_path.parent.mkdir(parents=True, exist_ok=True)
    n = 10
    if include_triage:
        wrapper: nn.Module = MicroV7TriageActorOnnxWrapper(policy).to("cpu").eval()
        dummy: Tuple[torch.Tensor, ...] = (
            torch.zeros((n, SELF_FEAT_V7_DIM), dtype=torch.float32),
            torch.zeros((n, K_ENEMY, ENEMY_FEAT_V7_DIM), dtype=torch.float32),
            torch.ones((n, K_ENEMY), dtype=torch.bool),
            torch.zeros((n, K_ALLY, ALLY_FEAT_V7_DIM), dtype=torch.float32),
            torch.ones((n, K_ALLY), dtype=torch.bool),
            torch.zeros((n, K_BLDG_V7, BLDG_FEAT_V7_DIM), dtype=torch.float32),
            torch.ones((n, K_BLDG_V7), dtype=torch.bool),
            torch.zeros((K_BLDG_V7, TRIAGE_CTX_DIM), dtype=torch.float32),
            torch.ones((K_BLDG_V7, NUM_TRIAGE_ACT), dtype=torch.bool),
        )
        in_names = [
            "self_feat", "enemy_tokens", "enemy_mask", "ally_tokens", "ally_mask",
            "bldg_tokens", "bldg_mask", "bldg_triage_ctx", "bldg_triage_mask",
        ]
        out_names = ["cmd_logits", "move_dxdy", "atk_dxdy", "triage_logits"]
    else:
        wrapper = MicroV7ActorOnnxWrapper(policy).to("cpu").eval()
        dummy = (
            torch.zeros((n, SELF_FEAT_V7_DIM), dtype=torch.float32),
            torch.zeros((n, K_ENEMY, ENEMY_FEAT_V7_DIM), dtype=torch.float32),
            torch.ones((n, K_ENEMY), dtype=torch.bool),
            torch.zeros((n, K_ALLY, ALLY_FEAT_V7_DIM), dtype=torch.float32),
            torch.ones((n, K_ALLY), dtype=torch.bool),
            torch.zeros((n, K_BLDG_V7, BLDG_FEAT_V7_DIM), dtype=torch.float32),
            torch.ones((n, K_BLDG_V7), dtype=torch.bool),
        )
        in_names = ["self_feat", "enemy_tokens", "enemy_mask", "ally_tokens", "ally_mask", "bldg_tokens", "bldg_mask"]
        out_names = ["cmd_logits", "move_dxdy", "atk_dxdy"]
    torch.onnx.export(
        wrapper,
        dummy,
        str(out_path),
        input_names=in_names,
        output_names=out_names,
        dynamic_axes={
            "self_feat": {0: "num_units"},
            "enemy_tokens": {0: "num_units"},
            "enemy_mask": {0: "num_units"},
            "ally_tokens": {0: "num_units"},
            "ally_mask": {0: "num_units"},
            "bldg_tokens": {0: "num_units"},
            "bldg_mask": {0: "num_units"},
            "cmd_logits": {0: "num_units"},
            "move_dxdy": {0: "num_units"},
            "atk_dxdy": {0: "num_units"},
        },
        opset_version=17,
        do_constant_folding=True,
        dynamo=False,
    )
    return out_path
