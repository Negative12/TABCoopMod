"""Lightweight Dual-Head `SpatialPlacementUNet` (~125K params, ~0.50 MB ONNX, < 1 ms CPU).

Architecture (`03_NEURAL_SPATIAL_PLACEMENT_DESIGN.md`):
- Input:
    1. `local_grid [N, 23, 48, 48]` (fog-masked terrain, buildings, auras, threat, legal mask, hover preview, choke band)
    2. `cond_vec   [N, 42]`         (16 bldg one-hot + 12 macro intent + 6 scalars + 8 outer-dir threat summary)
    3. `legal_mask [N, 48, 48]`     (bool, exact `CanPlaceBuilding` legality)
- Multi-scale UNet (`48 -> 24 -> 12 -> 6`) with FiLM conditioning at every scale and a
  6x6 (`36`-token) Multi-Head Self-Attention bottleneck so every pixel sees the entire
  `48x48` patch (including `26`-cell diameter `Market + Bank` circles and opposite chokepoints).
- Shared backbone + decoupled `econ_head` (`cat < 14`) and `defense_head` (`cat in {14, 15}`),
  routed via `cond_vec[:, 30] > 0.5` (`is_defense`) so gradients stay cleanly decoupled while
  sharing the exact `choke_band` spatial representation (zero layout/defense conflict).
- Safe masked logits (`-1e9` on illegal cells; fallback to uniform if a row has zero legal cells).
"""

from __future__ import annotations

from pathlib import Path
from typing import Tuple
import torch
import torch.nn as nn
import torch.nn.functional as F

from .placement_dataset import PATCH_SIZE
from .placement_sandbox import COND_DIM, GRID_CHANNELS

NEG_INF_MASK = -1e9


class _FiLMConvBlock(nn.Module):
    """3x3 Conv -> GroupNorm -> FiLM(cond) -> GELU (optional stride-2 downsample)."""

    def __init__(self, in_ch: int, out_ch: int, cond_dim: int, stride: int = 1, groups: int = 8) -> None:
        super().__init__()
        self.conv = nn.Conv2d(in_ch, out_ch, kernel_size=3, stride=stride, padding=1, bias=False)
        gn_g = min(groups, out_ch)
        while out_ch % gn_g != 0:
            gn_g -= 1
        self.norm = nn.GroupNorm(gn_g, out_ch)
        self.film = nn.Linear(cond_dim, out_ch * 2)
        nn.init.zeros_(self.film.weight)
        nn.init.zeros_(self.film.bias)

    def forward(self, x: torch.Tensor, c: torch.Tensor) -> torch.Tensor:
        h = self.norm(self.conv(x))
        gb = self.film(c)
        gamma, beta = gb.chunk(2, dim=-1)
        h = h * (1.0 + gamma.unsqueeze(-1).unsqueeze(-1)) + beta.unsqueeze(-1).unsqueeze(-1)
        return F.gelu(h)


class _BottleneckSelfAttn(nn.Module):
    """Single pre-norm MHSA + FFN block over the `6x6 = 36` bottleneck tokens (ONNX-friendly)."""

    def __init__(self, dim: int, n_heads: int = 4, ffn_mul: float = 1.5) -> None:
        super().__init__()
        assert dim % n_heads == 0
        self.dim = dim
        self.n_heads = n_heads
        self.d_head = dim // n_heads
        self.norm1 = nn.LayerNorm(dim)
        self.qkv = nn.Linear(dim, dim * 3)
        self.proj = nn.Linear(dim, dim)
        self.norm2 = nn.LayerNorm(dim)
        hid = int(dim * ffn_mul)
        self.ffn = nn.Sequential(nn.Linear(dim, hid), nn.GELU(), nn.Linear(hid, dim))
        # Learnable 2D positional embedding for the 6x6 bottleneck grid
        self.pos_emb = nn.Parameter(torch.randn(1, 36, dim) * 0.02)

    def forward(self, x: torch.Tensor) -> torch.Tensor:
        # x: [N, C, 6, 6]
        tok = x.flatten(2).transpose(1, 2) + self.pos_emb  # [N, 36, C]
        h = self.norm1(tok)
        qkv = self.qkv(h).view(-1, 36, 3, self.n_heads, self.d_head)
        q = qkv[:, :, 0].transpose(1, 2)  # [N, H, 36, Dh]
        k = qkv[:, :, 1].transpose(1, 2)
        v = qkv[:, :, 2].transpose(1, 2)
        attn = F.softmax(torch.matmul(q, k.transpose(-2, -1)) * (self.d_head ** -0.5), dim=-1)
        out = torch.matmul(attn, v).transpose(1, 2).reshape(-1, 36, self.dim)
        tok = tok + self.proj(out)
        tok = tok + self.ffn(self.norm2(tok))
        return tok.transpose(1, 2).reshape(-1, self.dim, 6, 6)


class _UpBlock(nn.Module):
    """2x bilinear upsample + skip concat + 1x1 fuse + FiLM 3x3 refinement."""

    def __init__(self, in_ch: int, skip_ch: int, out_ch: int, cond_dim: int) -> None:
        super().__init__()
        self.fuse = nn.Conv2d(in_ch + skip_ch, out_ch, kernel_size=1, bias=False)
        self.block = _FiLMConvBlock(out_ch, out_ch, cond_dim, stride=1)

    def forward(self, x: torch.Tensor, skip: torch.Tensor, c: torch.Tensor) -> torch.Tensor:
        u = F.interpolate(x, scale_factor=2.0, mode="bilinear", align_corners=False)
        return self.block(self.fuse(torch.cat([u, skip], dim=1)), c)


class SpatialPlacementUNet(nn.Module):
    """Dual-head FiLM UNet + 6x6 bottleneck self-attention (`~125K` trainable params)."""

    def __init__(
        self,
        in_channels: int = GRID_CHANNELS,
        cond_dim: int = COND_DIM,
        c_emb: int = 56,
        channels: Tuple[int, int, int, int] = (24, 32, 40, 56),
        n_heads: int = 4,
    ) -> None:
        super().__init__()
        self.in_channels = int(in_channels)
        self.cond_dim = int(cond_dim)
        self.c_emb = int(c_emb)
        self.channels = tuple(int(c) for c in channels)
        self.n_heads = int(n_heads)
        c1, c2, c3, c4 = self.channels

        # Condition embedding MLP (shared by all FiLM layers & critic)
        self.cond_mlp = nn.Sequential(
            nn.Linear(cond_dim, c_emb),
            nn.LayerNorm(c_emb),
            nn.GELU(),
            nn.Linear(c_emb, c_emb),
            nn.GELU(),
        )
        # Optional Stage-2 fusion hook: projects macro graph policy `ctx [N, 128]` into `cond_vec[:, 16:28]`
        self.macro_ctx_proj = nn.Linear(128, 12)

        # Encoder: 48 -> 24 -> 12 -> 6
        self.stem = _FiLMConvBlock(in_channels, c1, c_emb, stride=1)
        self.down1 = _FiLMConvBlock(c1, c2, c_emb, stride=2)
        self.down2 = _FiLMConvBlock(c2, c3, c_emb, stride=2)
        self.down3 = _FiLMConvBlock(c3, c4, c_emb, stride=2)

        # Global 6x6 bottleneck self-attention (36 tokens)
        self.bottleneck = _BottleneckSelfAttn(c4, n_heads=n_heads, ffn_mul=1.5)

        # Decoder: 6 -> 12 -> 24 -> 48
        self.up3 = _UpBlock(c4, c3, c2, c_emb)
        self.up2 = _UpBlock(c2, c2, c1, c_emb)
        self.up1 = _UpBlock(c1, c1, c1, c_emb)

        # Decoupled pixel-pointer heads: concatenate raw [preview(21), zheat(17), choke(22)] +
        # optional 5 persistent blueprint channels (23..27) + optional defended_control_field (28)!
        self.has_bp_channels = self.in_channels >= 28
        self.has_ctrl_channel = self.in_channels >= 29
        extra_ch = (5 if self.has_bp_channels else 0) + (1 if self.has_ctrl_channel else 0)
        head_in = c1 + 3 + extra_ch
        self.econ_head = nn.Sequential(
            nn.Conv2d(head_in, 16, kernel_size=1),
            nn.GELU(),
            nn.Conv2d(16, 1, kernel_size=1),
        )
        self.defense_head = nn.Sequential(
            nn.Conv2d(head_in, 16, kernel_size=1),
            nn.GELU(),
            nn.Conv2d(16, 1, kernel_size=1),
        )
        nn.init.orthogonal_(self.econ_head[-1].weight, gain=0.05)
        nn.init.zeros_(self.econ_head[-1].bias)
        nn.init.orthogonal_(self.defense_head[-1].weight, gain=0.05)
        nn.init.zeros_(self.defense_head[-1].bias)

        # Critic reads pooled bottleneck (mean + max) + global condition embedding
        self.value_head = nn.Sequential(
            nn.Linear(c4 * 2 + c_emb, 64),
            nn.GELU(),
            nn.Linear(64, 1),
        )

    def forward(
        self,
        local_grid: torch.Tensor,  # [N, 23, 48, 48]
        cond_vec: torch.Tensor,    # [N, 42]
        legal_mask: torch.Tensor,  # [N, 48, 48] bool
    ) -> Tuple[torch.Tensor, torch.Tensor]:
        c = self.cond_mlp(cond_vec)  # [N, c_emb]

        s1 = self.stem(local_grid, c)   # [N, c1, 48, 48]
        s2 = self.down1(s1, c)          # [N, c2, 24, 24]
        s3 = self.down2(s2, c)          # [N, c3, 12, 12]
        b = self.down3(s3, c)           # [N, c4, 6, 6]
        b = self.bottleneck(b)          # [N, c4, 6, 6]

        u3 = self.up3(b, s3, c)         # [N, c2, 12, 12]
        u2 = self.up2(u3, s2, c)        # [N, c1, 24, 24]
        u1 = self.up1(u2, s1, c)        # [N, c1, 48, 48]

        raw_cue = torch.stack([local_grid[:, 21], local_grid[:, 17], local_grid[:, 22]], dim=1)
        if self.has_ctrl_channel:
            hf = torch.cat([u1, raw_cue, local_grid[:, 23:29]], dim=1)
        elif self.has_bp_channels:
            hf = torch.cat([u1, raw_cue, local_grid[:, 23:28]], dim=1)
        else:
            hf = torch.cat([u1, raw_cue], dim=1)
        econ_raw = self.econ_head(hf).reshape(-1, PATCH_SIZE * PATCH_SIZE)
        def_raw = self.defense_head(hf).reshape(-1, PATCH_SIZE * PATCH_SIZE)

        # Route strictly per sample (`cond_vec[:, 30] == is_defense`) so Econ & Defense gradients stay decoupled!
        is_def = (cond_vec[:, 30] > 0.5).unsqueeze(-1)
        raw_logits = torch.where(is_def, def_raw, econ_raw)

        # Safe masked softmax support: if an entire 48x48 row has zero legal cells, keep slot 0 unmasked (zero NaN!)
        flat_mask = legal_mask.reshape(-1, PATCH_SIZE * PATCH_SIZE)
        any_ok = flat_mask.any(dim=-1, keepdim=True)
        # Keep cell 0 valid only when `~any_ok` so `log_softmax` stays finite (`step()` ignores the index when `~any_ok`)
        safe_mask = flat_mask | (~any_ok)
        masked_logits = torch.where(safe_mask, raw_logits, torch.full_like(raw_logits, NEG_INF_MASK))

        # Critic value
        b_mean = b.mean(dim=(-2, -1))
        b_max = b.amax(dim=(-2, -1))
        value = self.value_head(torch.cat([b_mean, b_max, c], dim=-1)).squeeze(-1)
        return masked_logits, value


class _OnnxPlacementWrapper(nn.Module):
    """Thin wrapper excluding unused `macro_ctx_proj` during standalone Stage-1 ONNX export."""

    def __init__(self, net: SpatialPlacementUNet) -> None:
        super().__init__()
        self.net = net

    def forward(
        self,
        local_grid: torch.Tensor,
        cond_vec: torch.Tensor,
        legal_mask: torch.Tensor,
    ) -> Tuple[torch.Tensor, torch.Tensor]:
        return self.net(local_grid, cond_vec, legal_mask)


def count_parameters(model: nn.Module) -> int:
    return sum(p.numel() for p in model.parameters() if p.requires_grad)


def load_placement_weights_compat(model: SpatialPlacementUNet, state_dict: dict) -> list[str]:
    """Loads a checkpoint (including legacy 23-channel `v11` checkpoints into a 28-channel model)
    by copying existing input channels verbatim and zero-initializing any newly added channels
    in `stem.conv.weight`, `econ_head.0.weight`, and `defense_head.0.weight`."""
    cur = model.state_dict()
    expanded: list[str] = []
    merged = {}
    for k, v in state_dict.items():
        if k not in cur:
            continue
        tgt = cur[k]
        if v.shape == tgt.shape:
            merged[k] = v
        elif (
            v.ndim == 4
            and tgt.ndim == 4
            and v.shape[0] == tgt.shape[0]
            and v.shape[2:] == tgt.shape[2:]
            and v.shape[1] < tgt.shape[1]
        ):
            new_w = torch.zeros_like(tgt)
            new_w[:, : v.shape[1], :, :] = v.to(dtype=tgt.dtype, device=tgt.device)
            merged[k] = new_w
            expanded.append(f"{k}: {tuple(v.shape)} -> {tuple(tgt.shape)}")
    model.load_state_dict(merged, strict=True)
    return expanded


def export_placement_onnx(model: SpatialPlacementUNet, out_onnx_path: str | Path) -> int:
    """Exports `SpatialPlacementUNet` to FP32 `.onnx` with dynamic batch axis (`dynamo=False`)."""
    out = Path(out_onnx_path)
    out.parent.mkdir(parents=True, exist_ok=True)
    cpu_net = SpatialPlacementUNet(
        in_channels=model.in_channels,
        cond_dim=model.cond_dim,
        c_emb=model.c_emb,
        channels=model.channels,
        n_heads=model.n_heads,
    ).cpu()
    cpu_net.load_state_dict(model.state_dict())
    cpu_net.eval()
    wrapper = _OnnxPlacementWrapper(cpu_net).eval()

    dummy_g = torch.randn(1, model.in_channels, PATCH_SIZE, PATCH_SIZE, dtype=torch.float32)
    dummy_c = torch.zeros(1, model.cond_dim, dtype=torch.float32)
    dummy_c[0, 0] = 1.0
    dummy_m = torch.ones(1, PATCH_SIZE, PATCH_SIZE, dtype=torch.bool)

    torch.onnx.export(
        wrapper,
        (dummy_g, dummy_c, dummy_m),
        str(out),
        input_names=["local_grid", "cond_vec", "legal_mask"],
        output_names=["masked_logits", "state_value"],
        dynamic_axes={
            "local_grid": {0: "batch"},
            "cond_vec": {0: "batch"},
            "legal_mask": {0: "batch"},
            "masked_logits": {0: "batch"},
            "state_value": {0: "batch"},
        },
        opset_version=17,
        dynamo=False,
    )
    return int(out.stat().st_size)
