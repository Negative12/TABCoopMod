"""Lightweight Goal-Conditioned Entity-Attention + Pointer Tactical Micro Network (~305K params).

Architecture (CTDE: Centralized Training, Decentralized Execution):
  - Actor runs identically on ANY number of units `N` (zero squad cap!) taking:
      1. `self_feat    [N, 38]` (self state + 8 passability rays + macro goal + alert + map_noise_mul)
      2. `enemy_tokens [N, 16, 12]` + `enemy_mask [N, 16]` (8 nearest-self + 8 most base-threatening)
      3. `ally_tokens  [N, 8, 8]`   + `ally_mask  [N, 8]`
      4. `bldg_tokens  [N, 8, 8]`   + `bldg_mask  [N, 8]`
    producing masked `action_logits [N, 37]`:
      - `0..12`: local micro (Hold, AttackNearest, 8-dir Move/Kite, Strongest/Nearest, MoveGoal)
      - `13..28`: Bilinear Pointer logits over the 16 visible enemy tokens (invalid masked to `-1e4`)
      - `29..36`: Bilinear Pointer logits over the 8 building tokens (invalid masked to `-1e4`)
    in `~0.2 ms` (N=5) to `~1.7 ms` (N=100) on single-thread CPU!
  - Critic (training-only) concatenates each unit's fused embedding with the mean-pooled
    team context `[B, D]` so value estimation sees full squad coordination.
"""

from __future__ import annotations

from pathlib import Path
from typing import Tuple
import torch
import torch.nn as nn
import torch.nn.functional as F

from tab_ai_prep.micro_sandbox import (
    ALLY_FEAT_DIM,
    BLDG_FEAT_DIM,
    ENEMY_FEAT_DIM,
    K_ALLY,
    K_BLDG,
    K_ENEMY,
    NUM_BASE_ACTIONS,
    NUM_MICRO_ACTIONS,
    SELF_FEAT_DIM,
)


class _LightweightCrossAttn(nn.Module):
    """Single-query multi-head cross-attention from unit query `[N, D]` to entity keys/values `[N, K, D]`."""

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
        any_valid = mask.any(dim=-1, keepdim=True)
        safe_mask = mask | (~any_valid)
        scores = scores.masked_fill(~safe_mask[:, None, None, :], -1e4)
        attn = F.softmax(scores, dim=-1)
        out = torch.matmul(attn, v_t).squeeze(2).reshape(-1, self.d_model)
        out = out * any_valid.float()
        return self.out_proj(out)


class TacticalMicroPolicyNet(nn.Module):
    """Goal-Conditioned Entity-Attention + Entity-Pointer Micro Actor-Critic (`~305K` params)."""

    def __init__(self, d_model: int = 96, n_heads: int = 4) -> None:
        super().__init__()
        self.d_model = d_model

        self.self_enc = nn.Sequential(
            nn.Linear(SELF_FEAT_DIM, d_model),
            nn.LayerNorm(d_model),
            nn.GELU(),
            nn.Linear(d_model, d_model),
            nn.LayerNorm(d_model),
            nn.GELU(),
        )
        self.enemy_enc = nn.Sequential(
            nn.Linear(ENEMY_FEAT_DIM, d_model),
            nn.GELU(),
            nn.Linear(d_model, d_model),
        )
        self.ally_enc = nn.Sequential(
            nn.Linear(ALLY_FEAT_DIM, d_model),
            nn.GELU(),
            nn.Linear(d_model, d_model),
        )
        self.bldg_enc = nn.Sequential(
            nn.Linear(BLDG_FEAT_DIM, d_model),
            nn.GELU(),
            nn.Linear(d_model, d_model),
        )

        self.enemy_attn = _LightweightCrossAttn(d_model, n_heads=n_heads)
        self.ally_attn = _LightweightCrossAttn(d_model, n_heads=n_heads)
        self.bldg_attn = _LightweightCrossAttn(d_model, n_heads=n_heads)

        self.fuse_norm = nn.LayerNorm(d_model * 4)
        self.trunk = nn.Sequential(
            nn.Linear(d_model * 4, d_model * 2),
            nn.GELU(),
            nn.Linear(d_model * 2, d_model),
            nn.LayerNorm(d_model),
            nn.GELU(),
        )

        # Base 13 micro actions + bilinear pointer heads over visible enemies & exposed buildings
        self.actor_head = nn.Linear(d_model, NUM_BASE_ACTIONS)
        self.enemy_ptr_q = nn.Linear(d_model, d_model)
        self.enemy_ptr_k = nn.Linear(d_model, d_model)
        self.bldg_ptr_q = nn.Linear(d_model, d_model)
        self.bldg_ptr_k = nn.Linear(d_model, d_model)

        self.critic_head = nn.Sequential(
            nn.Linear(d_model * 2, d_model),
            nn.GELU(),
            nn.Linear(d_model, 1),
        )

        # Small near-zero orthogonal init on all actor output heads for clean initial exploration
        nn.init.orthogonal_(self.actor_head.weight, gain=0.02)
        nn.init.zeros_(self.actor_head.bias)
        nn.init.orthogonal_(self.enemy_ptr_q.weight, gain=0.15)
        nn.init.zeros_(self.enemy_ptr_q.bias)
        nn.init.orthogonal_(self.bldg_ptr_q.weight, gain=0.15)
        nn.init.zeros_(self.bldg_ptr_q.bias)

    def encode_and_logits_flat(
        self,
        sf: torch.Tensor,
        et: torch.Tensor,
        em: torch.Tensor,
        at: torch.Tensor,
        am: torch.Tensor,
        bt: torch.Tensor,
        bm: torch.Tensor,
    ) -> Tuple[torch.Tensor, torch.Tensor]:
        """Pure dynamic-N `[N, ...]` encoder + masked pointer logits (100% TorchScript ONNX safe!)."""
        h_self = self.self_enc(sf)
        e_kv = self.enemy_enc(et)
        a_kv = self.ally_enc(at)
        b_kv = self.bldg_enc(bt)

        h_e = self.enemy_attn(h_self, e_kv, em)
        h_a = self.ally_attn(h_self, a_kv, am)
        h_b = self.bldg_attn(h_self, b_kv, bm)

        fused = self.fuse_norm(torch.cat([h_self, h_e, h_a, h_b], dim=-1))
        emb = self.trunk(fused)

        scale = self.d_model ** -0.5
        base_logits = self.actor_head(emb)  # [N, 13]

        eq = self.enemy_ptr_q(emb).unsqueeze(1)  # [N, 1, D]
        ek = self.enemy_ptr_k(e_kv)              # [N, 16, D]
        e_ptr = (eq * ek).sum(dim=-1) * scale    # [N, 16]
        e_ptr = e_ptr.masked_fill(~em, -1e4)

        bq = self.bldg_ptr_q(emb).unsqueeze(1)   # [N, 1, D]
        bk = self.bldg_ptr_k(b_kv)               # [N, 8, D]
        b_ptr = (bq * bk).sum(dim=-1) * scale    # [N, 8]
        b_ptr = b_ptr.masked_fill(~bm, -1e4)

        logits = torch.cat([base_logits, e_ptr, b_ptr], dim=-1)  # [N, 37]
        return emb, logits

    def forward(
        self,
        self_feat: torch.Tensor,
        enemy_tokens: torch.Tensor,
        enemy_mask: torch.Tensor,
        ally_tokens: torch.Tensor,
        ally_mask: torch.Tensor,
        bldg_tokens: torch.Tensor,
        bldg_mask: torch.Tensor,
        unit_alive: torch.Tensor | None = None,
    ) -> Tuple[torch.Tensor, torch.Tensor]:
        """Training forward with CTDE critic (`self_feat` shape `[B, U, 38]`)."""
        orig_shape = self_feat.shape[:-1]
        sf = self_feat.reshape(-1, SELF_FEAT_DIM)
        et = enemy_tokens.reshape(-1, enemy_tokens.shape[-2], ENEMY_FEAT_DIM)
        em = enemy_mask.reshape(-1, enemy_mask.shape[-1])
        at = ally_tokens.reshape(-1, ally_tokens.shape[-2], ALLY_FEAT_DIM)
        am = ally_mask.reshape(-1, ally_mask.shape[-1])
        bt = bldg_tokens.reshape(-1, bldg_tokens.shape[-2], BLDG_FEAT_DIM)
        bm = bldg_mask.reshape(-1, bldg_mask.shape[-1])

        emb_f, logits_f = self.encode_and_logits_flat(sf, et, em, at, am, bt, bm)
        emb = emb_f.reshape(*orig_shape, self.d_model)
        logits = logits_f.reshape(*orig_shape, NUM_MICRO_ACTIONS)

        if emb.ndim == 3:
            if unit_alive is not None:
                w = unit_alive.float().unsqueeze(-1)
                team_ctx = (emb * w).sum(dim=1, keepdim=True) / w.sum(dim=1, keepdim=True).clamp(min=1.0)
            else:
                team_ctx = emb.mean(dim=1, keepdim=True)
            team_ctx = team_ctx.expand_as(emb)
        else:
            team_ctx = emb
        values = self.critic_head(torch.cat([emb, team_ctx], dim=-1)).squeeze(-1)
        return logits, values


class MicroActorOnnxWrapper(nn.Module):
    """Decentralized inference wrapper exporting masked `action_logits [N, 37]` for arbitrary unit count `N`."""

    def __init__(self, policy: TacticalMicroPolicyNet) -> None:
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
    ) -> torch.Tensor:
        _emb, logits = self.policy.encode_and_logits_flat(
            self_feat, enemy_tokens, enemy_mask, ally_tokens, ally_mask, bldg_tokens, bldg_mask
        )
        return logits


def export_micro_onnx(policy: TacticalMicroPolicyNet, out_path: Path) -> Path:
    out_path.parent.mkdir(parents=True, exist_ok=True)
    wrapper = MicroActorOnnxWrapper(policy).to("cpu").eval()
    n = 10
    dummy = (
        torch.zeros((n, SELF_FEAT_DIM), dtype=torch.float32),
        torch.zeros((n, K_ENEMY, ENEMY_FEAT_DIM), dtype=torch.float32),
        torch.ones((n, K_ENEMY), dtype=torch.bool),
        torch.zeros((n, K_ALLY, ALLY_FEAT_DIM), dtype=torch.float32),
        torch.ones((n, K_ALLY), dtype=torch.bool),
        torch.zeros((n, K_BLDG, BLDG_FEAT_DIM), dtype=torch.float32),
        torch.ones((n, K_BLDG), dtype=torch.bool),
    )
    torch.onnx.export(
        wrapper,
        dummy,
        str(out_path),
        input_names=["self_feat", "enemy_tokens", "enemy_mask", "ally_tokens", "ally_mask", "bldg_tokens", "bldg_mask"],
        output_names=["action_logits"],
        dynamic_axes={
            "self_feat": {0: "num_units"},
            "enemy_tokens": {0: "num_units"},
            "enemy_mask": {0: "num_units"},
            "ally_tokens": {0: "num_units"},
            "ally_mask": {0: "num_units"},
            "bldg_tokens": {0: "num_units"},
            "bldg_mask": {0: "num_units"},
            "action_logits": {0: "num_units"},
        },
        opset_version=17,
        do_constant_folding=True,
        dynamo=False,
    )
    return out_path
