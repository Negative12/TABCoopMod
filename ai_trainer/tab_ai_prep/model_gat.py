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
from typing import Tuple
import torch
import torch.nn as nn
import torch.nn.functional as F

from .surrogate_env import (
    CHOKE_FEAT_DIM,
     EnvStepBatch,
    GLOBAL_FEAT_DIM,
    NUM_MACRO_ACTIONS,
    NUM_POINTER_TARGETS,
    REGION_FEAT_DIM,
)
from .topology_preprocess import MAX_CHOKEPOINTS, MAX_REGIONS

NEG_INF_MASK = -1e9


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

    def forward_with_ctx(
        self,
        global_feat: torch.Tensor,   # [B, 48]
        region_feat: torch.Tensor,   # [B, 36, 28]
        choke_feat: torch.Tensor,    # [B, 64, 18]
        choke_edges: torch.Tensor,   # [B, 64, 2] int64
        action_mask: torch.Tensor,   # [B, 30] bool
        target_mask: torch.Tensor,   # [B, 30, 100] bool
    ) -> Tuple[torch.Tensor, torch.Tensor, torch.Tensor, torch.Tensor]:
        B = global_feat.shape[0]

        g_tok = self.global_proj(global_feat).unsqueeze(1) + self.token_type_emb[0].view(1, 1, -1)
        r_tok = self.region_proj(region_feat) + self.token_type_emb[1].view(1, 1, -1)

        # Gather endpoint region representations (u, v) for each chokepoint edge
        u_idx = choke_edges[:, :, 0].clamp(0, MAX_REGIONS - 1).unsqueeze(-1).expand(-1, -1, self.d_model)
        v_idx = choke_edges[:, :, 1].clamp(0, MAX_REGIONS - 1).unsqueeze(-1).expand(-1, -1, self.d_model)
        u_emb = torch.gather(r_tok, 1, u_idx)
        v_emb = torch.gather(r_tok, 1, v_idx)
        c_base = self.choke_proj(choke_feat) + self.edge_endpoint_fuse(torch.cat([u_emb, v_emb], dim=-1))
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

        raw_act_logits = self.action_head(ctx)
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
        global_feat: torch.Tensor,   # [B, 48]
        region_feat: torch.Tensor,   # [B, 36, 28]
        choke_feat: torch.Tensor,    # [B, 64, 18]
        choke_edges: torch.Tensor,   # [B, 64, 2] int64
        action_mask: torch.Tensor,   # [B, 30] bool
        target_mask: torch.Tensor,   # [B, 30, 100] bool
    ) -> Tuple[torch.Tensor, torch.Tensor, torch.Tensor]:
        a_log, t_log, val, _ctx = self.forward_with_ctx(
            global_feat, region_feat, choke_feat, choke_edges, action_mask, target_mask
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
    ) -> Tuple[torch.Tensor, torch.Tensor, torch.Tensor]:
        """Returns `(joint_log_prob, joint_entropy, state_value)` for PPO & BC updates."""
        act_logits, tgt_logits, value = self.forward(
            global_feat, region_feat, choke_feat, choke_edges, action_mask, target_mask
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
        elif k in ("global_proj.0.weight", "region_proj.0.weight") and sv.ndim == 2 and sv.shape[0] == v.shape[0] and sv.shape[1] < v.shape[1]:
            pad = torch.zeros_like(v)
            pad[:, : sv.shape[1]] = sv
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

    torch.onnx.export(
        cpu_model,
        (dummy_g, dummy_r, dummy_c, dummy_e, dummy_am, dummy_tm),
        str(out),
        input_names=["global_feat", "region_feat", "choke_feat", "choke_edges", "action_mask", "target_mask"],
        output_names=["action_logits", "target_logits", "state_value"],
        dynamic_axes={
            "global_feat": {0: "batch"},
            "region_feat": {0: "batch"},
            "choke_feat": {0: "batch"},
            "choke_edges": {0: "batch"},
            "action_mask": {0: "batch"},
            "target_mask": {0: "batch"},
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
        global_feat: torch.Tensor,   # [B, 48]
        region_feat: torch.Tensor,   # [B, 36, 28]
        choke_feat: torch.Tensor,    # [B, 64, 18]
        choke_edges: torch.Tensor,   # [B, 64, 2] int64
        action_mask: torch.Tensor,   # [B, 30] bool
        target_mask: torch.Tensor,   # [B, 30, 100] bool
        local_grid: torch.Tensor,    # [B, 23, 48, 48]
        cond_vec: torch.Tensor,      # [B, 42]
        legal_mask: torch.Tensor,    # [B, 48, 48] bool
    ) -> Tuple[torch.Tensor, torch.Tensor, torch.Tensor, torch.Tensor, torch.Tensor]:
        act_logits, tgt_logits, macro_val, ctx = self.macro.forward_with_ctx(
            global_feat, region_feat, choke_feat, choke_edges, action_mask, target_mask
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
    dummy_lg = torch.randn(1, GRID_CHANNELS, PATCH_SIZE, PATCH_SIZE, dtype=torch.float32)
    dummy_cv = torch.zeros(1, COND_DIM, dtype=torch.float32)
    dummy_cv[0, 0] = 1.0
    dummy_lm = torch.ones(1, PATCH_SIZE, PATCH_SIZE, dtype=torch.bool)

    in_names = [
        "global_feat", "region_feat", "choke_feat", "choke_edges", "action_mask", "target_mask",
        "local_grid", "cond_vec", "legal_mask",
    ]
    out_names = ["action_logits", "target_logits", "placement_logits", "state_value", "placement_value"]
    dyn = {k: {0: "batch"} for k in in_names + out_names}

    torch.onnx.export(
        cpu_fused,
        (dummy_g, dummy_r, dummy_c, dummy_e, dummy_am, dummy_tm, dummy_lg, dummy_cv, dummy_lm),
        str(out),
        input_names=in_names,
        output_names=out_names,
        dynamic_axes=dyn,
        opset_version=17,
        dynamo=False,
    )
    return int(out.stat().st_size)
