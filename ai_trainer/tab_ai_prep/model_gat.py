"""B1 Lightweight Heterogeneous Graph Transformer Policy & Critic Network (~0.55M params).

Takes fog-masked `(global_feat, region_feat, choke_feat, choke_edges, action_mask, target_mask)`
and outputs in a single ONNX-friendly forward pass:
- `masked_action_logits`: `[B, 30]`
- `masked_target_logits`: `[B, 30, 100]` (action-conditioned pointer logits over 36 Regions + 64 Chokepoints)
- `state_value`: `[B]`
"""

from __future__ import annotations

import math
from pathlib import Path
from typing import Optional, Tuple
import torch
import torch.nn as nn
import torch.nn.functional as F

from .surrogate_env import (
    CHOKE_FEAT_DIM,
    EnvStepBatch,
    GLOBAL_FEAT_DIM,
    MAP_GRID_CHANNELS,
    MAP_GRID_RES,
    NUM_MACRO_ACTIONS,
    NUM_POINTER_TARGETS,
    REGION_FEAT_DIM,
)
from .topology_preprocess import MAX_CHOKEPOINTS, MAX_REGIONS

NEG_INF_MASK = -1e9


class SpatialMapEncoder(nn.Module):
    """Lightweight 32x32 exact-terrain + live power/colony/zombie/defense CNN (~115k params, <0.2ms CPU).

    Produces a 128-dim spatial pyramid embedding (global avg + global max + 2x2 quadrant avg) injected
    into the macro Graph Transformer via zero-initialized residual bridges (`spatial_to_g`, `spatial_to_ctx`)
    so warm-starting from pre-v19 checkpoints preserves `< 1e-6` step-0 policy parity!
    """

    def __init__(self, in_channels: int = MAP_GRID_CHANNELS, out_dim: int = 128) -> None:
        super().__init__()
        self.conv = nn.Sequential(
            nn.Conv2d(in_channels, 32, kernel_size=3, stride=2, padding=1),   # 32 -> 16
            nn.GroupNorm(4, 32),
            nn.SiLU(),
            nn.Conv2d(32, 48, kernel_size=3, stride=2, padding=1),            # 16 -> 8
            nn.GroupNorm(4, 48),
            nn.SiLU(),
            nn.Conv2d(48, 64, kernel_size=3, stride=2, padding=1),            # 8 -> 4
            nn.GroupNorm(8, 64),
            nn.SiLU(),
        )
        self.proj = nn.Sequential(
            nn.Linear(64 * 6, out_dim),  # avg(1x1) [64] + max(1x1) [64] + avg(2x2) [256] = 384
            nn.LayerNorm(out_dim),
            nn.SiLU(),
        )

    def forward_with_grid(self, map_grid: torch.Tensor) -> Tuple[torch.Tensor, torch.Tensor]:
        h8 = self.conv[0:6](map_grid)                     # [B, 48, 8, 8]
        h = self.conv[6:](h8)                             # [B, 64, 4, 4]
        g_avg = h.mean(dim=(-2, -1))                      # [B, 64]
        g_max = h.amax(dim=(-2, -1))                      # [B, 64]
        q_avg = F.avg_pool2d(h, kernel_size=2, stride=2).reshape(h.shape[0], -1)  # [B, 256]
        return self.proj(torch.cat([g_avg, g_max, q_avg], dim=-1)), h8

    def forward(self, map_grid: torch.Tensor) -> torch.Tensor:
        sp_emb, _h8 = self.forward_with_grid(map_grid)
        return sp_emb


class VanillaCoopGraphPolicy(nn.Module):
    def __init__(
        self,
        d_model: int = 128,
        n_heads: int = 4,
        n_layers: int = 3,
        ffn_dim: int = 256,
        ptr_dim: int = 64,
        dropout: float = 0.0,
    ) -> None:
        super().__init__()
        self.d_model = d_model
        self.ptr_dim = ptr_dim

        self.global_proj = nn.Sequential(
            nn.Linear(GLOBAL_FEAT_DIM, d_model),
            nn.LayerNorm(d_model),
            nn.SiLU(),
        )
        self.region_proj = nn.Sequential(
            nn.Linear(REGION_FEAT_DIM, d_model),
            nn.LayerNorm(d_model),
            nn.SiLU(),
        )
        self.choke_proj = nn.Sequential(
            nn.Linear(CHOKE_FEAT_DIM, d_model),
            nn.LayerNorm(d_model),
            nn.SiLU(),
        )
        # Inject endpoint region embeddings (u, v) into each chokepoint token
        self.edge_endpoint_fuse = nn.Linear(d_model * 2, d_model)
        self.token_type_emb = nn.Parameter(torch.randn(3, d_model) * 0.02)

        enc_layer = nn.TransformerEncoderLayer(
            d_model=d_model,
            nhead=n_heads,
            dim_feedforward=ffn_dim,
            dropout=dropout,
            activation="gelu",
            batch_first=True,
            norm_first=True,
        )
        self.encoder = nn.TransformerEncoder(enc_layer, num_layers=n_layers, enable_nested_tensor=False)

        self.ctx_fuse = nn.Sequential(
            nn.Linear(d_model * 3, d_model),
            nn.LayerNorm(d_model),
            nn.SiLU(),
        )
        self.action_head = nn.Sequential(
            nn.Linear(d_model, d_model),
            nn.SiLU(),
            nn.Linear(d_model, NUM_MACRO_ACTIONS),
        )

        # Conditional Pointer Network: per-action query [B, 30, ptr_dim] x entity keys [B, 100, ptr_dim]
        self.action_query_proj = nn.Linear(d_model, NUM_MACRO_ACTIONS * ptr_dim)
        self.target_key_proj = nn.Linear(d_model, ptr_dim)

        self.value_head = nn.Sequential(
            nn.Linear(d_model, d_model),
            nn.SiLU(),
            nn.Linear(d_model, 1),
        )
        # Auxiliary training-only win-probability value head V_win(s) (decouples survival from greedy score chasing;
        # omitted from ONNX export graph and initialized under saved RNG state so global seed streams stay bit-identical).
        _rng_st = torch.get_rng_state()
        try:
            torch.manual_seed(20261220)
            self.win_value_head = nn.Sequential(
                nn.Linear(d_model, d_model // 2),
                nn.SiLU(),
                nn.Linear(d_model // 2, 1),
            )
            # v19 bidirectional exact-terrain 32x32 CNN branch with zero-initialized residual bridges
            # (guarantees exact <1e-6 step-0 warm-start parity from legacy v18 checkpoints!)
            self.spatial_encoder = SpatialMapEncoder(in_channels=MAP_GRID_CHANNELS, out_dim=d_model)
            self.spatial_to_g = nn.Linear(d_model, d_model)
            self.spatial_to_ctx = nn.Linear(d_model, d_model)
            nn.init.zeros_(self.spatial_to_g.weight)
            nn.init.zeros_(self.spatial_to_g.bias)
            nn.init.zeros_(self.spatial_to_ctx.weight)
            nn.init.zeros_(self.spatial_to_ctx.bias)
            # v24.5 Coordinate-aligned 8x8 local CNN terrain bridges onto every Region & Chokepoint token
            # (zero-initialized -> exact <1e-6 warm-start parity from v24_4; 100% pure ONNX opset-17 Gather!)
            self.region_spatial_proj = nn.Linear(48, d_model)
            self.choke_spatial_proj = nn.Linear(48, d_model)
            nn.init.zeros_(self.region_spatial_proj.weight)
            nn.init.zeros_(self.region_spatial_proj.bias)
            nn.init.zeros_(self.choke_spatial_proj.weight)
            nn.init.zeros_(self.choke_spatial_proj.bias)
            g8_l = torch.arange(8, dtype=torch.float32)
            gy8, gx8 = torch.meshgrid(g8_l, g8_l, indexing="ij")
            self.register_buffer("_grid8_x", gx8.unsqueeze(0), persistent=False)
            self.register_buffer("_grid8_y", gy8.unsqueeze(0), persistent=False)
            # v22.4 zero-initialized direct global-feature residual readout (`[B, GLOBAL_FEAT_DIM] -> [B, NUM_MACRO_ACTIONS]`):
            # Gives newly added action heads (e.g. `Pause_Facility` / `Resume_Facility`) direct nonlinear visibility into
            # `[E_free, Wk_free, paused_wk, reclaimable_wk]` (`global_feat[:, 64:66]`) even when `ctx` & rows `0..29` are frozen!
            self.global_action_skip = nn.Sequential(
                nn.Linear(GLOBAL_FEAT_DIM, 32),
                nn.SiLU(),
                nn.Linear(32, NUM_MACRO_ACTIONS),
            )
            nn.init.zeros_(self.global_action_skip[2].weight)
            nn.init.zeros_(self.global_action_skip[2].bias)
        finally:
            torch.set_rng_state(_rng_st)

    def forward_with_ctx(
        self,
        global_feat: torch.Tensor,   # [B, 58]
        region_feat: torch.Tensor,   # [B, 36, 32]
        choke_feat: torch.Tensor,    # [B, 64, 18]
        choke_edges: torch.Tensor,   # [B, 64, 2] int64
        action_mask: torch.Tensor,   # [B, 30] bool
        target_mask: torch.Tensor,   # [B, 30, 100] bool
        map_grid: Optional[torch.Tensor] = None,  # [B, 12, 32, 32] float32
    ) -> Tuple[torch.Tensor, torch.Tensor, torch.Tensor, torch.Tensor]:
        B = global_feat.shape[0]
        if map_grid is not None:
            sp_emb, feat_8x8 = self.spatial_encoder.forward_with_grid(map_grid)
        else:
            sp_emb, feat_8x8 = None, None

        g_base = self.global_proj(global_feat)
        if sp_emb is not None:
            g_base = g_base + self.spatial_to_g(sp_emb)
        g_tok = g_base.unsqueeze(1) + self.token_type_emb[0].view(1, 1, -1)
        r_base = self.region_proj(region_feat)
        if feat_8x8 is not None and map_grid is not None:
            # Differentiable CC center in 8x8 coordinates from Channel-8 Gaussian beacon
            g8_cc = F.avg_pool2d(map_grid[:, 8:9], kernel_size=4, stride=4).squeeze(1)  # [B, 8, 8]
            cc_w = g8_cc.sum(dim=(-2, -1)).clamp(min=1e-5)
            cc_x = (g8_cc * self._grid8_x).sum(dim=(-2, -1)) / cc_w  # [B]
            cc_y = (g8_cc * self._grid8_y).sum(dim=(-2, -1)) / cc_w  # [B]
            r_dist_g8 = region_feat[:, :, 6] * (160.0 * 8.0 / 256.0)
            r_gx = (cc_x.unsqueeze(1) + region_feat[:, :, 8] * r_dist_g8).clamp(0.0, 7.0)
            r_gy = (cc_y.unsqueeze(1) + region_feat[:, :, 9] * r_dist_g8).clamp(0.0, 7.0)
            r_idx64 = (r_gy.round().long() * 8 + r_gx.round().long()).clamp(0, 63)  # [B, 36]
            h8_flat = feat_8x8.permute(0, 2, 3, 1).reshape(B, 64, 48)
            r_sp = torch.gather(h8_flat, 1, r_idx64.unsqueeze(-1).expand(-1, -1, 48))
            r_base = r_base + self.region_spatial_proj(r_sp)
        else:
            r_gx = None
            r_gy = None
            h8_flat = None
        r_tok = r_base + self.token_type_emb[1].view(1, 1, -1)

        # Gather endpoint region representations (u, v) for each chokepoint edge
        u_raw = choke_edges[:, :, 0].clamp(0, MAX_REGIONS - 1)
        v_raw = choke_edges[:, :, 1].clamp(0, MAX_REGIONS - 1)
        u_idx = u_raw.unsqueeze(-1).expand(-1, -1, self.d_model)
        v_idx = v_raw.unsqueeze(-1).expand(-1, -1, self.d_model)
        u_emb = torch.gather(r_tok, 1, u_idx)
        v_emb = torch.gather(r_tok, 1, v_idx)
        c_base = self.choke_proj(choke_feat) + self.edge_endpoint_fuse(torch.cat([u_emb, v_emb], dim=-1))
        if h8_flat is not None and r_gx is not None and r_gy is not None:
            c_gx = 0.5 * (torch.gather(r_gx, 1, u_raw) + torch.gather(r_gx, 1, v_raw))
            c_gy = 0.5 * (torch.gather(r_gy, 1, u_raw) + torch.gather(r_gy, 1, v_raw))
            c_idx64 = (c_gy.round().long() * 8 + c_gx.round().long()).clamp(0, 63)
            c_sp = torch.gather(h8_flat, 1, c_idx64.unsqueeze(-1).expand(-1, -1, 48))
            c_base = c_base + self.choke_spatial_proj(c_sp)
        c_tok = c_base + self.token_type_emb[2].view(1, 1, -1)

        # Visibility padding mask: hide unrevealed black-fog tokens from attention keys
        r_vis = region_feat[:, :, 27] > 0.05   # [B, 36]
        c_vis = choke_feat[:, :, 17] > 0.05    # [B, 64]
        g_vis = torch.ones((B, 1), dtype=torch.bool, device=global_feat.device)
        src_key_padding_mask = ~torch.cat([g_vis, r_vis, c_vis], dim=1)  # True = masked out

        tokens = torch.cat([g_tok, r_tok, c_tok], dim=1)  # [B, 101, d_model]
        enc = self.encoder(tokens, src_key_padding_mask=src_key_padding_mask)

        g_out = enc[:, 0]                                   # [B, d]
        r_out = enc[:, 1 : 1 + MAX_REGIONS]                 # [B, 36, d]
        c_out = enc[:, 1 + MAX_REGIONS :]                   # [B, 64, d]

        r_w = r_vis.float().unsqueeze(-1)
        c_w = c_vis.float().unsqueeze(-1)
        r_pool = (r_out * r_w).sum(dim=1) / r_w.sum(dim=1).clamp(min=1.0)
        c_pool = (c_out * c_w).sum(dim=1) / c_w.sum(dim=1).clamp(min=1.0)
        ctx = self.ctx_fuse(torch.cat([g_out, r_pool, c_pool], dim=-1))  # [B, d]
        if sp_emb is not None:
            ctx = ctx + self.spatial_to_ctx(sp_emb)

        raw_act_logits = self.action_head(ctx) + self.global_action_skip(global_feat)
        masked_act_logits = torch.where(
            action_mask,
            raw_act_logits,
            torch.full_like(raw_act_logits, NEG_INF_MASK),
        )

        # Conditional target pointer scores [B, 30, 100]
        q_act = self.action_query_proj(ctx).view(B, NUM_MACRO_ACTIONS, self.ptr_dim)
        spatial_toks = torch.cat([r_out, c_out], dim=1)  # [B, 100, d]
        k_tgt = self.target_key_proj(spatial_toks)       # [B, 100, ptr_dim]
        raw_tgt_logits = torch.matmul(q_act, k_tgt.transpose(1, 2)) / math.sqrt(self.ptr_dim)
        masked_tgt_logits = torch.where(
            target_mask,
            raw_tgt_logits,
            torch.full_like(raw_tgt_logits, NEG_INF_MASK),
        )

        value = self.value_head(ctx).squeeze(-1)
        return masked_act_logits, masked_tgt_logits, value, ctx

    def forward(
        self,
        global_feat: torch.Tensor,   # [B, 58]
        region_feat: torch.Tensor,   # [B, 36, 32]
        choke_feat: torch.Tensor,    # [B, 64, 18]
        choke_edges: torch.Tensor,   # [B, 64, 2] int64
        action_mask: torch.Tensor,   # [B, 30] bool
        target_mask: torch.Tensor,   # [B, 30, 100] bool
        map_grid: Optional[torch.Tensor] = None,  # [B, 12, 32, 32] float32
    ) -> Tuple[torch.Tensor, torch.Tensor, torch.Tensor]:
        a_log, t_log, val, _ctx = self.forward_with_ctx(
            global_feat, region_feat, choke_feat, choke_edges, action_mask, target_mask, map_grid
        )
        return a_log, t_log, val

    def act_batch(
        self,
        obs: EnvStepBatch,
        deterministic: bool = False,
    ) -> Tuple[torch.Tensor, torch.Tensor, torch.Tensor, torch.Tensor]:
        """Samples `(action_id, target_id)` and returns `(action_id, target_id, joint_log_prob, value)`."""
        act_logits, tgt_logits, value = self.forward(
            obs.global_feat,
            obs.region_feat,
            obs.choke_feat,
            obs.choke_edges,
            obs.action_mask,
            obs.target_mask,
            obs.map_grid,
        )
        act_log_probs = F.log_softmax(act_logits, dim=-1)
        if deterministic:
            act_id = act_logits.argmax(dim=-1)
        else:
            act_probs = act_log_probs.exp()
            act_id = torch.multinomial(act_probs, num_samples=1).squeeze(-1)

        b_idx = torch.arange(act_id.shape[0], device=act_id.device)
        chosen_tgt_logits = tgt_logits[b_idx, act_id]  # [B, 100]
        tgt_log_probs = F.log_softmax(chosen_tgt_logits, dim=-1)
        if deterministic:
            tgt_id = chosen_tgt_logits.argmax(dim=-1)
        else:
            tgt_probs = tgt_log_probs.exp()
            tgt_id = torch.multinomial(tgt_probs, num_samples=1).squeeze(-1)

        joint_logp = act_log_probs[b_idx, act_id] + tgt_log_probs[b_idx, tgt_id]
        return act_id, tgt_id, joint_logp, value

    def evaluate_actions(
        self,
        global_feat: torch.Tensor,
        region_feat: torch.Tensor,
        choke_feat: torch.Tensor,
        choke_edges: torch.Tensor,
        action_mask: torch.Tensor,
        target_mask: torch.Tensor,
        action_id: torch.Tensor,
        target_id: torch.Tensor,
        map_grid: Optional[torch.Tensor] = None,
    ) -> Tuple[torch.Tensor, torch.Tensor, torch.Tensor]:
        """Returns `(joint_log_prob, joint_entropy, state_value)` for PPO & BC updates."""
        act_logits, tgt_logits, value = self.forward(
            global_feat, region_feat, choke_feat, choke_edges, action_mask, target_mask, map_grid
        )
        b_idx = torch.arange(action_id.shape[0], device=action_id.device)

        act_logp_all = F.log_softmax(act_logits, dim=-1)
        act_p_all = act_logp_all.exp()
        act_ent = -(act_p_all * torch.where(action_mask, act_logp_all, torch.zeros_like(act_logp_all))).sum(dim=-1)

        chosen_tgt_logits = tgt_logits[b_idx, action_id]
        chosen_tgt_mask = target_mask[b_idx, action_id]
        tgt_logp_all = F.log_softmax(chosen_tgt_logits, dim=-1)
        tgt_p_all = tgt_logp_all.exp()
        tgt_ent = -(tgt_p_all * torch.where(chosen_tgt_mask, tgt_logp_all, torch.zeros_like(tgt_logp_all))).sum(dim=-1)

        joint_logp = act_logp_all[b_idx, action_id] + tgt_logp_all[b_idx, target_id]
        return joint_logp, act_ent + 0.5 * tgt_ent, value

    def predict_win_value_from_ctx(self, ctx: torch.Tensor) -> torch.Tensor:
        """Predicts discounted survival/win value `V_win(s)` from macro `ctx` embedding."""
        return self.win_value_head(ctx).squeeze(-1)

    def forward_dual_values(
        self,
        global_feat: torch.Tensor,
        region_feat: torch.Tensor,
        choke_feat: torch.Tensor,
        choke_edges: torch.Tensor,
        action_mask: torch.Tensor,
        target_mask: torch.Tensor,
        map_grid: Optional[torch.Tensor] = None,
    ) -> Tuple[torch.Tensor, torch.Tensor, torch.Tensor, torch.Tensor]:
        """Returns `(masked_act_logits, masked_tgt_logits, score_value, win_value)`."""
        a_log, t_log, val, ctx = self.forward_with_ctx(
            global_feat, region_feat, choke_feat, choke_edges, action_mask, target_mask, map_grid
        )
        return a_log, t_log, val, self.win_value_head(ctx).squeeze(-1)


def count_parameters(model: nn.Module) -> int:
    return sum(p.numel() for p in model.parameters() if p.requires_grad)


def load_macro_weights_compat(model: VanillaCoopGraphPolicy, state_dict: dict) -> bool:
    """Loads legacy (48/28) or Stage-B3 (54/32) `VanillaCoopGraphPolicy` weights with exact zero-expansion.

    Returns `True` if any input projection layer was zero-expanded (preserving `< 1e-6` step-0 parity!).
    """
    sd = state_dict["state_dict"] if ("state_dict" in state_dict and isinstance(state_dict["state_dict"], dict)) else state_dict
    cur = model.state_dict()
    merged = {}
    expanded = False
    for k, v in cur.items():
        if k not in sd:
            merged[k] = v.clone()
            continue
        sv = sd[k].to(device=v.device, dtype=v.dtype)
        if sv.shape == v.shape:
            merged[k] = sv
        elif k in ("global_proj.0.weight", "region_proj.0.weight", "choke_proj.0.weight", "global_action_skip.0.weight") and sv.ndim == 2 and sv.shape[0] == v.shape[0] and sv.shape[1] < v.shape[1]:
            pad = torch.zeros_like(v)
            pad[:, : sv.shape[1]] = sv
            merged[k] = pad
            expanded = True
        elif k in ("action_head.2.weight", "action_query_proj.weight", "global_action_skip.2.weight") and sv.ndim == 2 and sv.shape[1] == v.shape[1] and sv.shape[0] < v.shape[0]:
            pad = torch.zeros_like(v)
            pad[: sv.shape[0], :] = sv
            merged[k] = pad
            expanded = True
        elif k in ("action_head.2.bias", "action_query_proj.bias", "global_action_skip.2.bias") and sv.ndim == 1 and sv.shape[0] < v.shape[0]:
            pad = torch.zeros_like(v)
            pad[: sv.shape[0]] = sv
            merged[k] = pad
            expanded = True
        else:
            raise RuntimeError(f"Incompatible macro weight shape for {k}: checkpoint {tuple(sv.shape)} vs model {tuple(v.shape)}")
    model.load_state_dict(merged, strict=True)
    return expanded


def export_policy_to_onnx(model: VanillaCoopGraphPolicy, out_onnx_path: str | Path) -> int:
    """Exports `VanillaCoopGraphPolicy` to standalone `.onnx` for C# `AiSidecar` inference."""
    out = Path(out_onnx_path)
    out.parent.mkdir(parents=True, exist_ok=True)
    cpu_model = VanillaCoopGraphPolicy(d_model=model.d_model, ptr_dim=model.ptr_dim).cpu()
    cpu_model.load_state_dict(model.state_dict())
    cpu_model.eval()

    dummy_g = torch.randn(1, GLOBAL_FEAT_DIM, dtype=torch.float32)
    dummy_r = torch.randn(1, MAX_REGIONS, REGION_FEAT_DIM, dtype=torch.float32)
    dummy_r[:, :, 27] = 1.0
    dummy_c = torch.randn(1, MAX_CHOKEPOINTS, CHOKE_FEAT_DIM, dtype=torch.float32)
    dummy_c[:, :, 17] = 1.0
    dummy_e = torch.zeros(1, MAX_CHOKEPOINTS, 2, dtype=torch.long)
    dummy_am = torch.ones(1, NUM_MACRO_ACTIONS, dtype=torch.bool)
    dummy_tm = torch.ones(1, NUM_MACRO_ACTIONS, NUM_POINTER_TARGETS, dtype=torch.bool)
    dummy_mg = torch.zeros(1, MAP_GRID_CHANNELS, MAP_GRID_RES, MAP_GRID_RES, dtype=torch.float32)

    torch.onnx.export(
        cpu_model,
        (dummy_g, dummy_r, dummy_c, dummy_e, dummy_am, dummy_tm, dummy_mg),
        str(out),
        input_names=["global_feat", "region_feat", "choke_feat", "choke_edges", "action_mask", "target_mask", "map_grid"],
        output_names=["action_logits", "target_logits", "state_value"],
        dynamic_axes={
            "global_feat": {0: "batch"},
            "region_feat": {0: "batch"},
            "choke_feat": {0: "batch"},
            "choke_edges": {0: "batch"},
            "action_mask": {0: "batch"},
            "target_mask": {0: "batch"},
            "map_grid": {0: "batch"},
            "action_logits": {0: "batch"},
            "target_logits": {0: "batch"},
            "state_value": {0: "batch"},
        },
        opset_version=17,
        dynamo=False,
    )
    return out.stat().st_size


class FusedMacroPlacementPolicy(nn.Module):
    """Single unified autoregressive policy fusing macro graph transformer + 48x48 spatial placement UNet.

    Factorization:
        pi(action, target, x, y | s) = pi(a | s) * pi(t | s, a) * pi(x, y | grid_48, cond + proj(ctx), mask)

    `placement.macro_ctx_proj` (128 -> 12) is zero-initialized by default so at fusion step 0 the fused
    policy is numerically identical to the standalone pretrained macro + placement models, then smoothly
    injects live macro strategic intent `ctx` into the 48x48 FiLM UNet during joint fusion fine-tuning.
    """

    def __init__(
        self,
        macro: VanillaCoopGraphPolicy | None = None,
        placement: nn.Module | None = None,
        zero_init_bridge: bool = False,
    ) -> None:
        super().__init__()
        from .placement_policy import SpatialPlacementUNet

        self.macro = macro if macro is not None else VanillaCoopGraphPolicy()
        self.placement: SpatialPlacementUNet = placement if placement is not None else SpatialPlacementUNet()
        if zero_init_bridge:
            nn.init.zeros_(self.placement.macro_ctx_proj.weight)
            nn.init.zeros_(self.placement.macro_ctx_proj.bias)

    def place_with_ctx(
        self,
        local_grid: torch.Tensor,   # [B, 23, 48, 48]
        cond_vec: torch.Tensor,     # [B, 42]
        legal_mask: torch.Tensor,   # [B, 48, 48] bool
        macro_ctx: torch.Tensor,    # [B, 128]
    ) -> Tuple[torch.Tensor, torch.Tensor]:
        """Runs the 48x48 dual-head placement UNet conditioned on a macro strategic context vector."""
        h_proj = self.placement.macro_ctx_proj(macro_ctx)  # [B, 12]
        cond_fused = torch.cat([cond_vec[:, :16], cond_vec[:, 16:28] + h_proj, cond_vec[:, 28:]], dim=-1)
        return self.placement(local_grid, cond_fused, legal_mask)

    def forward(
        self,
        global_feat: torch.Tensor,   # [B, 58]
        region_feat: torch.Tensor,   # [B, 36, 32]
        choke_feat: torch.Tensor,    # [B, 64, 18]
        choke_edges: torch.Tensor,   # [B, 64, 2] int64
        action_mask: torch.Tensor,   # [B, 30] bool
        target_mask: torch.Tensor,   # [B, 30, 100] bool
        local_grid: torch.Tensor,    # [B, 28, 48, 48]
        cond_vec: torch.Tensor,      # [B, 42]
        legal_mask: torch.Tensor,    # [B, 48, 48] bool
        map_grid: Optional[torch.Tensor] = None,  # [B, 12, 32, 32] float32
    ) -> Tuple[torch.Tensor, torch.Tensor, torch.Tensor, torch.Tensor, torch.Tensor]:
        act_logits, tgt_logits, macro_val, ctx = self.macro.forward_with_ctx(
            global_feat, region_feat, choke_feat, choke_edges, action_mask, target_mask, map_grid
        )
        place_logits, place_val = self.place_with_ctx(local_grid, cond_vec, legal_mask, ctx)
        return act_logits, tgt_logits, place_logits, macro_val, place_val


def export_fused_policy_to_onnx(model: FusedMacroPlacementPolicy, out_onnx_path: str | Path) -> int:
    """Exports the unified macro + placement autoregressive model into ONE standalone `.onnx` file."""
    from .placement_dataset import PATCH_SIZE
    from .placement_policy import SpatialPlacementUNet
    from .placement_sandbox import COND_DIM, GRID_CHANNELS

    out = Path(out_onnx_path)
    out.parent.mkdir(parents=True, exist_ok=True)
    cpu_macro = VanillaCoopGraphPolicy(d_model=model.macro.d_model, ptr_dim=model.macro.ptr_dim).cpu()
    cpu_macro.load_state_dict(model.macro.state_dict())
    cpu_place = SpatialPlacementUNet(
        in_channels=model.placement.in_channels,
        cond_dim=model.placement.cond_dim,
        c_emb=model.placement.c_emb,
        channels=model.placement.channels,
        n_heads=model.placement.n_heads,
    ).cpu()
    cpu_place.load_state_dict(model.placement.state_dict())
    cpu_fused = FusedMacroPlacementPolicy(macro=cpu_macro, placement=cpu_place, zero_init_bridge=False).cpu().eval()

    dummy_g = torch.randn(1, GLOBAL_FEAT_DIM, dtype=torch.float32)
    dummy_r = torch.randn(1, MAX_REGIONS, REGION_FEAT_DIM, dtype=torch.float32)
    dummy_r[:, :, 27] = 1.0
    dummy_c = torch.randn(1, MAX_CHOKEPOINTS, CHOKE_FEAT_DIM, dtype=torch.float32)
    dummy_c[:, :, 17] = 1.0
    dummy_e = torch.zeros(1, MAX_CHOKEPOINTS, 2, dtype=torch.long)
    dummy_am = torch.ones(1, NUM_MACRO_ACTIONS, dtype=torch.bool)
    dummy_tm = torch.ones(1, NUM_MACRO_ACTIONS, NUM_POINTER_TARGETS, dtype=torch.bool)
    dummy_lg = torch.randn(1, cpu_place.in_channels, PATCH_SIZE, PATCH_SIZE, dtype=torch.float32)
    dummy_cv = torch.zeros(1, COND_DIM, dtype=torch.float32)
    dummy_cv[0, 0] = 1.0
    dummy_lm = torch.ones(1, PATCH_SIZE, PATCH_SIZE, dtype=torch.bool)
    dummy_mg = torch.zeros(1, MAP_GRID_CHANNELS, MAP_GRID_RES, MAP_GRID_RES, dtype=torch.float32)

    in_names = [
        "global_feat", "region_feat", "choke_feat", "choke_edges", "action_mask", "target_mask",
        "local_grid", "cond_vec", "legal_mask", "map_grid",
    ]
    out_names = ["action_logits", "target_logits", "placement_logits", "state_value", "placement_value"]
    dyn = {k: {0: "batch"} for k in in_names + out_names}

    torch.onnx.export(
        cpu_fused,
        (dummy_g, dummy_r, dummy_c, dummy_e, dummy_am, dummy_tm, dummy_lg, dummy_cv, dummy_lm, dummy_mg),
        str(out),
        input_names=in_names,
        output_names=out_names,
        dynamic_axes=dyn,
        opset_version=17,
        dynamo=False,
    )
    return int(out.stat().st_size)
