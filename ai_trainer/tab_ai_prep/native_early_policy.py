"""Single-backbone Native Exact-Terrain Joint Economy + Spatial Policy (`NativeEarlyJointUNet`).

Architecture (Plan B):
- Shared FiLM-conditioned U-Net encoder/decoder reads the exact `48x48` 24-channel terrain/fog/
  control/zombie/yield grid AND the 32-dim economy vector simultaneously.
- Spatial Pointer Head outputs all 13 building heatmaps `[B, 13, 48, 48]` in one single `1x1` Conv pass.
- Action Type Head reads multi-scale spatial pools (`b_mean`, `b_max`, `u1_mean`), `econ_emb`,
  per-building legal tile fractions (`13`), AND per-building best spatial desirability (`13`) so
  action selection (`0..19`) and exact tile selection (`0..2303`) are jointly informed and trained
  end-to-end with exact autoregressive log-prob:
      `log P(a, xy) = log P(a | grid, econ) + I(a < 13) * log P(xy | a, grid, econ)`.
"""

from __future__ import annotations

from pathlib import Path
from typing import Tuple
import torch
import torch.nn as nn
import torch.nn.functional as F
from torch.distributions import Categorical

from .native_early_sandbox import (
    NATIVE_ECON_DIM,
    NATIVE_GRID_CHANNELS,
    NUM_NATIVE_ACTIONS,
    NUM_SPATIAL_ACTIONS,
)
from .placement_dataset import PATCH_SIZE
from .placement_policy import NEG_INF_MASK, _BottleneckSelfAttn, _FiLMConvBlock, _UpBlock


class NativeEarlyJointUNet(nn.Module):
    """Unified exact-terrain FiLM U-Net predicting joint `(action_type [0..19], tile [0..2303])`."""

    def __init__(
        self,
        in_channels: int = NATIVE_GRID_CHANNELS,
        econ_dim: int = NATIVE_ECON_DIM,
        c_emb: int = 64,
        channels: Tuple[int, int, int, int] = (32, 48, 64, 96),
        n_heads: int = 4,
    ) -> None:
        super().__init__()
        self.in_channels = int(in_channels)
        self.econ_dim = int(econ_dim)
        self.c_emb = int(c_emb)
        self.channels = tuple(int(x) for x in channels)
        self.n_heads = int(n_heads)
        c1, c2, c3, c4 = self.channels

        self.econ_mlp = nn.Sequential(
            nn.Linear(self.econ_dim, 96),
            nn.LayerNorm(96),
            nn.GELU(),
            nn.Linear(96, c_emb),
            nn.GELU(),
        )

        # Shared U-Net Encoder (48 -> 24 -> 12 -> 6)
        self.stem = _FiLMConvBlock(self.in_channels, c1, c_emb)
        self.down1 = nn.Sequential(nn.Conv2d(c1, c2, 3, stride=2, padding=1), nn.GroupNorm(8, c2), nn.GELU())
        self.enc1 = _FiLMConvBlock(c2, c2, c_emb)
        self.down2 = nn.Sequential(nn.Conv2d(c2, c3, 3, stride=2, padding=1), nn.GroupNorm(8, c3), nn.GELU())
        self.enc2 = _FiLMConvBlock(c3, c3, c_emb)
        self.down3 = nn.Sequential(nn.Conv2d(c3, c4, 3, stride=2, padding=1), nn.GroupNorm(8, c4), nn.GELU())
        self.bottleneck = _BottleneckSelfAttn(c4, n_heads=n_heads)

        # Shared U-Net Decoder (6 -> 12 -> 24 -> 48)
        self.up3 = _UpBlock(c4, c3, c2, c_emb)
        self.up2 = _UpBlock(c2, c2, c1, c_emb)
        self.up1 = _UpBlock(c1, c1, c1, c_emb)

        # Multi-channel spatial pointer head (all 13 building heatmaps in one pass!)
        # Reads decoded `u1` + raw `[defended_ctrl(14), zh_vis(15), choke(16), yields(18..23)]` (+ extra flow channels if v4)
        extra_ch = max(0, self.in_channels - NATIVE_GRID_CHANNELS)
        head_in = c1 + 9 + extra_ch
        self.spatial_head = nn.Sequential(
            nn.Conv2d(head_in, 32, kernel_size=1),
            nn.GELU(),
            nn.Conv2d(32, NUM_SPATIAL_ACTIONS, kernel_size=1),
        )
        nn.init.orthogonal_(self.spatial_head[-1].weight, gain=0.05)
        nn.init.zeros_(self.spatial_head[-1].bias)

        # Joint Action Type Head: sees global bottleneck (mean+max), fine u1 mean, econ_emb,
        # exact per-building legal_frac [13], AND per-building best spatial logit summary [13]!
        act_in = c4 * 2 + c1 + c_emb + NUM_SPATIAL_ACTIONS * 2
        self.action_head = nn.Sequential(
            nn.Linear(act_in, 128),
            nn.LayerNorm(128),
            nn.GELU(),
            nn.Linear(128, NUM_NATIVE_ACTIONS),
        )
        nn.init.orthogonal_(self.action_head[-1].weight, gain=0.05)
        nn.init.zeros_(self.action_head[-1].bias)

        # Value Head
        self.value_head = nn.Sequential(
            nn.Linear(act_in, 128),
            nn.GELU(),
            nn.Linear(128, 1),
        )

    def forward(
        self,
        grid: torch.Tensor,           # [B, 24, 48, 48]
        econ: torch.Tensor,           # [B, 32]
        action_mask: torch.Tensor,    # [B, 20] bool
        spatial_masks: torch.Tensor,  # [B, 13, 48, 48] bool
    ) -> Tuple[torch.Tensor, torch.Tensor, torch.Tensor]:
        """Returns `(action_logits [B, 20], masked_tile_logits [B, 13, 2304], value [B])`."""
        B = grid.shape[0]
        c = self.econ_mlp(econ)

        s1 = self.stem(grid, c)
        s2 = self.enc1(self.down1(s1), c)
        s3 = self.enc2(self.down2(s2), c)
        b = self.bottleneck(self.down3(s3))

        u3 = self.up3(b, s3, c)
        u2 = self.up2(u3, s2, c)
        u1 = self.up1(u2, s1, c)

        raw_cue = torch.cat([grid[:, 14:17], grid[:, 18:24]], dim=1)  # 9 exact local cue channels
        if self.in_channels > NATIVE_GRID_CHANNELS:
            raw_cue = torch.cat([raw_cue, grid[:, NATIVE_GRID_CHANNELS : self.in_channels]], dim=1)
        hf = torch.cat([u1, raw_cue], dim=1)
        raw_tiles = self.spatial_head(hf).reshape(B, NUM_SPATIAL_ACTIONS, PATCH_SIZE * PATCH_SIZE).float()

        sm_flat = spatial_masks.reshape(B, NUM_SPATIAL_ACTIONS, PATCH_SIZE * PATCH_SIZE)
        any_sp = sm_flat.any(dim=-1)  # [B, 13]
        safe_sm = sm_flat | (~any_sp.unsqueeze(-1) & (torch.arange(PATCH_SIZE * PATCH_SIZE, device=grid.device) == 0).view(1, 1, -1))
        masked_tiles = torch.where(safe_sm, raw_tiles, torch.full_like(raw_tiles, NEG_INF_MASK))

        # Summarize exact spatial opportunity per building type directly into the Action Type Head!
        legal_frac = (sm_flat.float().sum(dim=-1) / float(PATCH_SIZE * PATCH_SIZE)).clamp(0.0, 1.0)
        best_tile_score = torch.where(
            any_sp,
            torch.tanh(masked_tiles.amax(dim=-1) * 0.25),
            torch.full((B, NUM_SPATIAL_ACTIONS), -1.0, dtype=torch.float32, device=grid.device),
        )

        b_mean = b.mean(dim=(-2, -1)).float()
        b_max = b.amax(dim=(-2, -1)).float()
        u1_mean = u1.mean(dim=(-2, -1)).float()
        joint_feat = torch.cat([b_mean, b_max, u1_mean, c.float(), legal_frac, best_tile_score], dim=-1)

        raw_act = self.action_head(joint_feat).float()
        action_logits = torch.where(action_mask, raw_act, torch.full_like(raw_act, NEG_INF_MASK))
        value = self.value_head(joint_feat).squeeze(-1).float()
        return action_logits, masked_tiles, value

    def warm_start_expand(self, old_sd: dict, init_scale: float = 0.02) -> Tuple[int, int]:
        """Loads matching tensors from a narrower checkpoint (e.g. v3 24ch/32d -> v4 28ch/64d).

        Existing input columns keep exact pretrained weights; newly added columns receive tiny
        orthogonal/normal initialization (`init_scale`) so gradients flow immediately on step 1.
        Returns `(exact_loaded, expanded_loaded)`.
        """
        cur_sd = self.state_dict()
        exact_n, exp_n = 0, 0
        with torch.no_grad():
            for k, old_v in old_sd.items():
                if k not in cur_sd:
                    continue
                cur_v = cur_sd[k]
                if cur_v.shape == old_v.shape:
                    cur_v.copy_(old_v.to(cur_v.device, dtype=cur_v.dtype))
                    exact_n += 1
                elif cur_v.ndim == old_v.ndim and all(c >= o for c, o in zip(cur_v.shape, old_v.shape)):
                    # Expand along input-channel axis (dim=1 for Conv2d / Linear weights)
                    cur_v.normal_(0.0, init_scale)
                    slices = tuple(slice(0, o) for o in old_v.shape)
                    cur_v[slices].copy_(old_v.to(cur_v.device, dtype=cur_v.dtype))
                    exp_n += 1
        self.load_state_dict(cur_sd, strict=True)
        return exact_n, exp_n

    @torch.no_grad()
    def sample_action(
        self,
        grid: torch.Tensor,
        econ: torch.Tensor,
        action_mask: torch.Tensor,
        spatial_masks: torch.Tensor,
    ) -> Tuple[torch.Tensor, torch.Tensor, torch.Tensor, torch.Tensor]:
        """Samples joint `(act [B], tile [B], joint_logp [B], value [B])`."""
        a_logits, t_logits, val = self.forward(grid, econ, action_mask, spatial_masks)
        dist_a = Categorical(logits=a_logits)
        act = dist_a.sample()
        lp_a = dist_a.log_prob(act)

        b_ar = torch.arange(grid.shape[0], device=grid.device)
        sel_t_logits = t_logits[b_ar, act.clamp(0, NUM_SPATIAL_ACTIONS - 1)]
        dist_t = Categorical(logits=sel_t_logits)
        tile = dist_t.sample()
        lp_t = dist_t.log_prob(tile)
        is_sp = (act < NUM_SPATIAL_ACTIONS).float()
        joint_lp = lp_a + is_sp * lp_t
        return act, tile, joint_lp, val

    @torch.no_grad()
    def greedy_action(
        self,
        grid: torch.Tensor,
        econ: torch.Tensor,
        action_mask: torch.Tensor,
        spatial_masks: torch.Tensor,
    ) -> Tuple[torch.Tensor, torch.Tensor]:
        a_logits, t_logits, _ = self.forward(grid, econ, action_mask, spatial_masks)
        act = a_logits.argmax(dim=-1)
        b_ar = torch.arange(grid.shape[0], device=grid.device)
        tile = t_logits[b_ar, act.clamp(0, NUM_SPATIAL_ACTIONS - 1)].argmax(dim=-1)
        return act, tile

    def evaluate_actions(
        self,
        grid: torch.Tensor,
        econ: torch.Tensor,
        action_mask: torch.Tensor,
        spatial_masks: torch.Tensor,
        act: torch.Tensor,
        tile: torch.Tensor,
    ) -> Tuple[torch.Tensor, torch.Tensor, torch.Tensor, torch.Tensor]:
        """Returns `(joint_logp [B], act_ent [B], tile_ent [B], value [B])`."""
        a_logits, t_logits, val = self.forward(grid, econ, action_mask, spatial_masks)
        lp_a_all = F.log_softmax(a_logits, dim=-1)
        lp_a = lp_a_all.gather(1, act.unsqueeze(1)).squeeze(1)
        p_a = lp_a_all.exp()
        act_ent = -(p_a * torch.where(action_mask, lp_a_all, torch.zeros_like(lp_a_all))).sum(dim=-1)

        b_ar = torch.arange(grid.shape[0], device=grid.device)
        a_cl = act.clamp(0, NUM_SPATIAL_ACTIONS - 1)
        sel_t = t_logits[b_ar, a_cl]
        sel_m = spatial_masks[b_ar, a_cl].reshape(-1, PATCH_SIZE * PATCH_SIZE)
        lp_t_all = F.log_softmax(sel_t, dim=-1)
        lp_t = lp_t_all.gather(1, tile.unsqueeze(1)).squeeze(1)
        p_t = lp_t_all.exp()
        tile_ent = -(p_t * torch.where(sel_m, lp_t_all, torch.zeros_like(lp_t_all))).sum(dim=-1)

        is_sp = (act < NUM_SPATIAL_ACTIONS).float()
        joint_lp = lp_a + is_sp * lp_t
        return joint_lp, act_ent, is_sp * tile_ent, val


def count_native_early_params(model: nn.Module) -> int:
    return sum(p.numel() for p in model.parameters() if p.requires_grad)


def export_native_early_onnx(model: NativeEarlyJointUNet, out_onnx_path: str | Path) -> int:
    """Exports `NativeEarlyJointUNet` to FP32 `.onnx` (opset 17, dynamic batch axis)."""
    out = Path(out_onnx_path)
    out.parent.mkdir(parents=True, exist_ok=True)
    cpu_net = NativeEarlyJointUNet(
        in_channels=model.in_channels,
        econ_dim=model.econ_dim,
        c_emb=model.c_emb,
        channels=model.channels,
        n_heads=model.n_heads,
    ).cpu()
    cpu_net.load_state_dict(model.state_dict())
    cpu_net.eval()

    dg = torch.randn(1, model.in_channels, PATCH_SIZE, PATCH_SIZE, dtype=torch.float32)
    de = torch.zeros(1, model.econ_dim, dtype=torch.float32)
    dam = torch.ones(1, NUM_NATIVE_ACTIONS, dtype=torch.bool)
    dsm = torch.ones(1, NUM_SPATIAL_ACTIONS, PATCH_SIZE, PATCH_SIZE, dtype=torch.bool)

    torch.onnx.export(
        cpu_net,
        (dg, de, dam, dsm),
        str(out),
        input_names=["grid", "econ", "action_mask", "spatial_masks"],
        output_names=["action_logits", "masked_tile_logits", "state_value"],
        dynamic_axes={
            "grid": {0: "batch"},
            "econ": {0: "batch"},
            "action_mask": {0: "batch"},
            "spatial_masks": {0: "batch"},
            "action_logits": {0: "batch"},
            "masked_tile_logits": {0: "batch"},
            "state_value": {0: "batch"},
        },
        opset_version=17,
        dynamo=False,
    )
    return int(out.stat().st_size)
