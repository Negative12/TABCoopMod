"""Distilled empirical Micro v10b combat, scramble, and triage-wall neural surrogate.

Trained directly from 32,768 real frozen `Micro v10b` (`tab_exp_micro_v10b_pure.onnx`) 4-hour
2D combat rollouts across the full difficulty spectrum (0..12 units, 0..48 approaching zombies,
0..38c scramble distances, 1..4 flanks, Wood triage-wall stock toggle, and VO900 tight walls).

Runs batched inference in ~0.45 ms for B=256 on GPU (~500x faster than nesting 0.25s Micro
steps inside Macro PPO) while faithfully capturing real Micro v10b physics (e.g., emergency
Wood triage walls collapsing a 32c scramble's building losses from 4.94 -> 0.00).
"""
from __future__ import annotations

from pathlib import Path
from typing import Dict, Tuple

import torch
import torch.nn as nn
import torch.nn.functional as F

MICRO_SURROGATE_IN_DIM = 21


class MicroCombatSurrogateV2(nn.Module):
    """Compact 28.5K-param empirical Micro v10b encounter predictor."""

    def __init__(self, in_dim: int = MICRO_SURROGATE_IN_DIM, hidden: int = 128) -> None:
        super().__init__()
        self.in_dim = int(in_dim)
        self.hidden = int(hidden)
        self.net = nn.Sequential(
            nn.Linear(self.in_dim, self.hidden),
            nn.LayerNorm(self.hidden),
            nn.SiLU(),
            nn.Linear(self.hidden, self.hidden),
            nn.LayerNorm(self.hidden),
            nn.SiLU(),
            nn.Linear(self.hidden, 64),
            nn.SiLU(),
        )
        self.reg_head = nn.Linear(64, 6)
        self.cls_head = nn.Linear(64, 1)

    def forward(self, x: torch.Tensor) -> Tuple[torch.Tensor, torch.Tensor]:
        h = self.net(x)
        reg = self.reg_head(h)
        out_reg = torch.cat([F.softplus(reg[:, :5]), torch.sigmoid(reg[:, 5:6])], dim=-1)
        return out_reg, self.cls_head(h)

    @torch.no_grad()
    def predict_encounter(self, x: torch.Tensor) -> Dict[str, torch.Tensor]:
        """Predicts physical 4-hour encounter outcomes from normalized `[N, 21]` inputs."""
        reg, cls_logit = self.forward(x)
        return {
            "kills": torch.expm1(reg[:, 0].clamp(max=5.0)).clamp(min=0.0),
            "bldgs_lost": torch.expm1(reg[:, 1].clamp(max=3.5)).clamp(min=0.0),
            "units_lost": torch.expm1(reg[:, 2].clamp(max=3.0)).clamp(min=0.0),
            "woken_sea": torch.expm1(reg[:, 3].clamp(max=4.0)).clamp(min=0.0),
            "triage_walls": torch.expm1(reg[:, 4].clamp(max=3.0)).clamp(min=0.0),
            "cc_dmg_frac": reg[:, 5].clamp(0.0, 1.0),
            "p_breach": torch.sigmoid(cls_logit.squeeze(-1)).clamp(0.0, 1.0),
        }


def load_micro_combat_surrogate(
    ckpt_path: str | Path,
    device: torch.device,
) -> MicroCombatSurrogateV2:
    """Loads a frozen `MicroCombatSurrogateV2` checkpoint in eval mode on `device`."""
    p = Path(ckpt_path)
    if not p.exists():
        raise FileNotFoundError(f"MicroCombatSurrogateV2 checkpoint not found: {p}")
    raw = torch.load(p, map_location=device, weights_only=False)
    sd = raw["state_dict"] if (isinstance(raw, dict) and "state_dict" in raw) else raw
    in_dim = int(raw.get("in_dim", MICRO_SURROGATE_IN_DIM)) if isinstance(raw, dict) else MICRO_SURROGATE_IN_DIM
    hidden = int(raw.get("hidden", 128)) if isinstance(raw, dict) else 128
    model = MicroCombatSurrogateV2(in_dim=in_dim, hidden=hidden).to(device)
    model.load_state_dict(sd, strict=True)
    model.eval()
    for param in model.parameters():
        param.requires_grad_(False)
    return model
