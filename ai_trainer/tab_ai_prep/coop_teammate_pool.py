"""Multi-Agent Teammate Pool: 30% Self-Play + 70% Fictitious Co-Play (FCP) with Human Personas.

Implements the teammate distribution specified in `docs/01_COOP_MARL_AND_HUMAN_SYNERGY_PLAN.md`:
- `PERSONA_STEADY_SELFPLAY (0)` [30%]: Live self-play mirror (or mature checkpoint), normal APM,
  cooperates on defense & Wonder, zero territory encroachment.
- `PERSONA_ROOKIE (1)` [20%]: Early checkpoint + 38% APM wait-dropout (`ACT_WAIT_SAVE_GOLD`),
  slow exploration & walling -> frequent perimeter leaks and mid-game distress.
- `PERSONA_GREEDY_FARMER (2)` [20%]: Early/greenhouse checkpoint + strong housing/food logit bias
  (`+2.8`) and defense/military suppression (`-2.4`) -> booms tents rapidly without walls, creating
  massive infection avalanches that test AI's Tier-2 Corridor Quarantine & Tier-3 CC Revival.
- `PERSONA_LOUD_RUSHER (3)` [15%]: Mid checkpoint + strong Soldier/Clear_Region logit bias (`+2.8`)
  and `Retreat_Silence` suppression (`-3.5`) -> fires loud weapons near black fog / Doom Villages,
  waking `alpha=10` Mutants via the shared `LayerActivity` noise grid.
- `PERSONA_LAND_GRABBER (4)` [15%]: Mid checkpoint + aggressive spatial encroachment into shared /
  AI-side regions (claiming housing/farm space and nearby unbuilt iron/stone/oil veins).
"""

from __future__ import annotations

from pathlib import Path
from typing import Dict, List, Optional, Sequence, Tuple
import torch
import torch.nn.functional as F

from .coldstart_synthesizer import heuristic_utility_policy
from .model_gat import NEG_INF_MASK, VanillaCoopGraphPolicy, load_macro_weights_compat
from .surrogate_env import NUM_MACRO_ACTIONS

PERSONA_STEADY_SELFPLAY = 0
PERSONA_ROOKIE = 1
PERSONA_GREEDY_FARMER = 2
PERSONA_LOUD_RUSHER = 3
PERSONA_LAND_GRABBER = 4
NUM_PERSONAS = 5

PERSONA_NAMES: Tuple[str, ...] = (
    "Steady_SelfPlay",
    "Rookie_LowAPM",
    "Greedy_Farmer",
    "Loud_Rusher",
    "Land_Grabber",
)

# 30% Self-Play + 70% FCP Flawed Human Proxies
DEFAULT_PERSONA_PROBS: Tuple[float, ...] = (0.30, 0.20, 0.20, 0.15, 0.15)


def build_persona_logit_biases(device: torch.device) -> torch.Tensor:
    """Returns `[NUM_PERSONAS, NUM_MACRO_ACTIONS]` additive action logit biases."""
    bias = torch.zeros((NUM_PERSONAS, NUM_MACRO_ACTIONS), dtype=torch.float32, device=device)

    # 1. Rookie: hesitant tech & fortification, slight tendency to idle or train basic rangers
    bias[PERSONA_ROOKIE, 2] = 1.2    # Wait_SaveGold
    bias[PERSONA_ROOKIE, 12] = -1.5  # Research_DefenseTech
    bias[PERSONA_ROOKIE, 22] = -1.4  # Fortify_Chokepoint

    # 2. Greedy Farmer: spams housing, food, wood, econ tech; neglects walls & army
    bias[PERSONA_GREEDY_FARMER, 3] = 2.8    # Expand_Housing
    bias[PERSONA_GREEDY_FARMER, 4] = 2.5    # Build_Food
    bias[PERSONA_GREEDY_FARMER, 5] = 1.4    # Build_Wood
    bias[PERSONA_GREEDY_FARMER, 11] = 1.8   # Research_EconTech
    bias[PERSONA_GREEDY_FARMER, 17] = -2.0  # Build_MilitaryProd
    bias[PERSONA_GREEDY_FARMER, 18:22] = -2.4  # Train_*
    bias[PERSONA_GREEDY_FARMER, 22] = -2.6  # Fortify_Chokepoint
    bias[PERSONA_GREEDY_FARMER, 23] = -2.2  # Garrison_Chokepoint

    # 3. Loud Rusher: rushes Barracks + Soldiers + Clear_Region, refuses Retreat_Silence
    bias[PERSONA_LOUD_RUSHER, 17] = 2.4   # Build_MilitaryProd
    bias[PERSONA_LOUD_RUSHER, 19] = 2.8   # Train_Soldier (high gunfire noise!)
    bias[PERSONA_LOUD_RUSHER, 24] = 2.9   # Clear_Region
    bias[PERSONA_LOUD_RUSHER, 25] = -3.5  # Retreat_Silence
    bias[PERSONA_LOUD_RUSHER, 22] = -1.0  # Fortify_Chokepoint

    # 4. Land Grabber: aggressive expansion, mining, and housing sprawl
    bias[PERSONA_LAND_GRABBER, 3] = 2.2   # Expand_Housing
    bias[PERSONA_LAND_GRABBER, 4] = 1.8   # Build_Food
    bias[PERSONA_LAND_GRABBER, 6] = 2.4   # Build_Stone
    bias[PERSONA_LAND_GRABBER, 7] = 2.6   # Build_Iron
    bias[PERSONA_LAND_GRABBER, 8] = 2.5   # Build_Oil
    bias[PERSONA_LAND_GRABBER, 24] = 1.5  # Clear_Region

    return bias


class PersonaTeammatePool:
    """GPU-batched pool of frozen FCP checkpoints + live Self-Play mirror with Persona perturbations."""

    def __init__(
        self,
        device: str | torch.device = "cpu",
        early_ckpt_path: Optional[str | Path] = None,
        greenhouse_ckpt_path: Optional[str | Path] = None,
        mid_ckpt_path: Optional[str | Path] = None,
        mature_ckpt_path: Optional[str | Path] = None,
        persona_probs: Sequence[float] = DEFAULT_PERSONA_PROBS,
    ) -> None:
        self.device = torch.device(device)
        self.use_bf16 = (self.device.type == "cuda") and torch.cuda.is_bf16_supported()
        self.persona_probs = torch.tensor(persona_probs, dtype=torch.float32, device=self.device)
        self.persona_probs = self.persona_probs / self.persona_probs.sum().clamp(min=1e-6)
        self.logit_biases = build_persona_logit_biases(self.device)

        # Slot models: "early" (Rookie), "greenhouse" (Greedy Farmer), "mid" (Rusher/Grabber), "selfplay" (Steady)
        self.models: Dict[str, VanillaCoopGraphPolicy] = {}
        for slot_key, path in (
            ("early", early_ckpt_path),
            ("greenhouse", greenhouse_ckpt_path),
            ("mid", mid_ckpt_path),
            ("selfplay", mature_ckpt_path),
        ):
            if path is not None and Path(path).exists():
                m = VanillaCoopGraphPolicy().to(self.device)
                ckpt = torch.load(path, map_location=self.device, weights_only=False)
                sd = ckpt["state_dict"] if "state_dict" in ckpt else ckpt
                load_macro_weights_compat(m, sd)
                m.eval()
                for p in m.parameters():
                    p.requires_grad = False
                self.models[slot_key] = m

        # Ensure selfplay slot exists if any checkpoint was loaded
        if "selfplay" not in self.models and self.models:
            first_key = next(iter(self.models))
            m = VanillaCoopGraphPolicy().to(self.device)
            m.load_state_dict(self.models[first_key].state_dict())
            m.eval()
            for p in m.parameters():
                p.requires_grad = False
            self.models["selfplay"] = m

    @classmethod
    def from_runs_dir(cls, runs_root: str | Path, device: str | torch.device = "cpu") -> "PersonaTeammatePool":
        """Auto-discovers archived early/greenhouse/mid/mature checkpoints in `ai_trainer/runs/`."""
        root = Path(runs_root)
        smoke_pt = root / "smoke_vanilla" / "tab_teammate_vanilla.pt"
        v1_pt = root / "prod_vanilla_v1" / "tab_teammate_vanilla.pt"
        v2_short_pt = root / "prod_vanilla_v2_strict" / "tab_teammate_vanilla.pt"
        v2_ext_pt = root / "prod_vanilla_v2_extended" / "tab_teammate_vanilla.pt"
        return cls(
            device=device,
            early_ckpt_path=smoke_pt if smoke_pt.exists() else v1_pt,
            greenhouse_ckpt_path=v1_pt if v1_pt.exists() else v2_short_pt,
            mid_ckpt_path=v2_short_pt if v2_short_pt.exists() else v2_ext_pt,
            mature_ckpt_path=v2_ext_pt if v2_ext_pt.exists() else v2_short_pt,
        )

    @torch.no_grad()
    def sync_selfplay_weights(self, live_policy: VanillaCoopGraphPolicy) -> None:
        """Updates the 30% Self-Play teammate mirror with the latest training weights."""
        if "selfplay" not in self.models:
            m = VanillaCoopGraphPolicy(d_model=live_policy.d_model, ptr_dim=live_policy.ptr_dim).to(self.device)
            m.eval()
            for p in m.parameters():
                p.requires_grad = False
            self.models["selfplay"] = m
        self.models["selfplay"].load_state_dict(live_policy.state_dict())
        self.models["selfplay"].eval()

    def sample_personas(self, n: int, generator: Optional[torch.Generator] = None) -> torch.Tensor:
        return torch.multinomial(self.persona_probs, num_samples=n, replacement=True, generator=generator)

    def _model_for_persona(self, persona_id: int) -> Optional[VanillaCoopGraphPolicy]:
        if not self.models:
            return None
        if persona_id == PERSONA_STEADY_SELFPLAY:
            return self.models.get("selfplay") or next(iter(self.models.values()))
        if persona_id == PERSONA_ROOKIE:
            return self.models.get("early") or self.models.get("greenhouse") or next(iter(self.models.values()))
        if persona_id == PERSONA_GREEDY_FARMER:
            return self.models.get("greenhouse") or self.models.get("early") or next(iter(self.models.values()))
        return self.models.get("mid") or self.models.get("selfplay") or next(iter(self.models.values()))

    @torch.no_grad()
    def act_teammate_batch(
        self,
        ally_obs,
        personas: torch.Tensor,
        generator: Optional[torch.Generator] = None,
    ) -> Tuple[torch.Tensor, torch.Tensor]:
        """Samples `(action_id, target_id)` for all `B` teammates using FCP/Self-Play models + Persona biases."""
        B = personas.shape[0]
        dev = self.device
        act_out = torch.full((B,), 2, dtype=torch.long, device=dev)  # default Wait_SaveGold
        tgt_out = ally_obs.target_mask[:, 2].float().argmax(dim=-1)

        if not self.models:
            # Lightweight fallback when running unit tests without pre-saved `.pt` checkpoints
            h_act, h_tgt = heuristic_utility_policy(ally_obs)
            act_out.copy_(h_act)
            tgt_out.copy_(h_tgt)
        else:
            # Group batch indices by underlying checkpoint to avoid redundant forward passes
            model_groups: Dict[int, Tuple[VanillaCoopGraphPolicy, List[int]]] = {}
            for p_id in range(NUM_PERSONAS):
                m = self._model_for_persona(p_id)
                if m is not None:
                    key = id(m)
                    if key not in model_groups:
                        model_groups[key] = (m, [])
                    model_groups[key][1].append(p_id)

            for model, p_list in model_groups.values():
                sub_mask = torch.zeros(B, dtype=torch.bool, device=dev)
                for p_id in p_list:
                    sub_mask |= (personas == p_id)
                if not sub_mask.any():
                    continue
                idx = torch.nonzero(sub_mask, as_tuple=False).squeeze(-1)
                with torch.amp.autocast(device_type=dev.type, dtype=torch.bfloat16, enabled=self.use_bf16):
                    a_logits, t_logits, _ = model(
                        ally_obs.global_feat[idx],
                        ally_obs.region_feat[idx],
                        ally_obs.choke_feat[idx],
                        ally_obs.choke_edges[idx],
                        ally_obs.action_mask[idx],
                        ally_obs.target_mask[idx],
                    )
                a_logits = a_logits.float() + self.logit_biases[personas[idx]]
                a_logits = torch.where(
                    ally_obs.action_mask[idx],
                    a_logits,
                    torch.full_like(a_logits, NEG_INF_MASK),
                )
                a_probs = F.softmax(a_logits, dim=-1)
                sampled_a = torch.multinomial(a_probs, num_samples=1, generator=generator).squeeze(-1)

                ar = torch.arange(idx.numel(), device=dev)
                chosen_t = t_logits[ar, sampled_a].float()
                t_probs = F.softmax(chosen_t, dim=-1)
                sampled_t = torch.multinomial(t_probs, num_samples=1, generator=generator).squeeze(-1)

                act_out[idx] = sampled_a
                tgt_out[idx] = sampled_t

        # Rookie 38% APM wait-dropout (切屏发呆 / 低 APM 丢帧)
        rookie_mask = personas == PERSONA_ROOKIE
        if rookie_mask.any():
            drop = (torch.rand(B, generator=generator, device=dev) < 0.38) & rookie_mask
            if drop.any():
                act_out[drop] = 2  # ACT_WAIT_SAVE_GOLD
                tgt_out[drop] = ally_obs.target_mask[drop, 2].float().argmax(dim=-1)

        return act_out, tgt_out
