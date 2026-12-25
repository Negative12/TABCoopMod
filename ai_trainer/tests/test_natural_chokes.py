"""Unit tests for fog-honest natural chokepoint geometry & expansion perimeter-delta."""

from __future__ import annotations

import numpy as np
import torch

from ai_trainer.tab_ai_prep.natural_chokes import (
    compute_region_expansion_geometry_np,
    compute_region_expansion_geometry_torch,
    extract_fog_honest_natural_chokes,
    snap_sector_anchors_to_natural_chokes,
)


def test_extract_natural_chokes_finds_narrow_pass_and_is_fog_honest() -> None:
    # 128x128 synthetic basin around CC=(64, 64):
    # - East wall at x=80 with a 4-cell narrow mountain pass at y in [62..65]
    # - West wall at x=48 with a 5-cell narrow pass at y in [62..66] (hidden behind black fog in test 2!)
    h, w = 128, 128
    blocked = np.zeros((h, w), dtype=bool)
    blocked[40:88, 79:82] = True
    blocked[62:66, 79:82] = False  # 4-cell East mountain pass at (80, 63.5)
    blocked[40:88, 47:50] = True
    blocked[62:67, 47:50] = False  # 5-cell West mountain pass at (48, 64)

    # Full exploration: finds BOTH narrow passes accurately
    chokes_full = extract_fog_honest_natural_chokes(blocked, cc_xy=(64.0, 64.0), explored_mask=None, max_r=30.0)
    east = [c for c in chokes_full if c.x > 75.0 and abs(c.y - 63.5) <= 3.0]
    west = [c for c in chokes_full if c.x < 53.0 and abs(c.y - 64.0) <= 3.0]
    assert len(east) >= 1, f"Expected East pass, got {chokes_full}"
    assert len(west) >= 1, f"Expected West pass, got {chokes_full}"
    assert east[0].width <= 7.0
    assert west[0].width <= 8.0

    # Strict fog honesty: hide West half (x < 56) in black fog -> West pass MUST NOT be detected!
    exp = np.ones((h, w), dtype=bool)
    exp[:, :56] = False
    chokes_fog = extract_fog_honest_natural_chokes(blocked, cc_xy=(64.0, 64.0), explored_mask=exp, max_r=30.0)
    assert any(c.x > 75.0 for c in chokes_fog)
    assert not any(c.x < 56.0 for c in chokes_fog), f"Fog leak detected! {chokes_fog}"

    # Live JSON compatibility: explored_mask passed as Python list of 1024 floats (32x32 grid)
    exp32_list = [1.0 if (i % 32) >= 14 else 0.0 for i in range(32 * 32)]
    chokes_list = extract_fog_honest_natural_chokes(blocked, cc_xy=(64.0, 64.0), explored_mask=exp32_list, max_r=30.0)
    assert any(c.x > 75.0 for c in chokes_list)
    assert not any(c.x < 56.0 for c in chokes_list), f"Fog leak with list explored32! {chokes_list}"

    # Sector snapping puts the East choke right on the East sector
    snapped = snap_sector_anchors_to_natural_chokes(chokes_fog, cc_xy=(64.0, 64.0), sector_outer_r=[10.0] * 7, n_sectors=7)
    snapped_valid = [s for s in snapped if s is not None]
    assert len(snapped_valid) >= 1
    assert any(s.x > 75.0 for s in snapped_valid)


def test_region_expansion_perim_delta_np_torch_parity() -> None:
    # Region 0 = home (controlled)
    # Region 1 = good expansion pocket: connects to 0 via wide 18c seam (unanchored), exits to 2 via narrow 4c anchored choke!
    # Region 3 = bad wide-open plain: connects to 0 via narrow 4c anchored choke, exits to 4 & 5 via two wide 16c unanchored seams!
    n_r, n_c = 6, 5
    reg_valid = np.array([True, True, True, True, True, True])
    reg_ctrl = np.array([True, False, False, False, False, False])
    reg_exp = np.array([1.0, 1.0, 1.0, 1.0, 1.0, 1.0], dtype=np.float32)
    reg_area = np.array([400.0, 350.0, 350.0, 400.0, 400.0, 400.0], dtype=np.float32)
    chk_valid = np.array([True, True, True, True, True])
    chk_edges = np.array([[0, 1], [1, 2], [0, 3], [3, 4], [3, 5]], dtype=np.int64)
    chk_width = np.array([18.0, 4.0, 4.0, 16.0, 16.0], dtype=np.float32)
    chk_anc = np.array([0.0, 1.0, 1.0, 0.0, 0.0], dtype=np.float32)

    pg_np, nb_np, cq_np = compute_region_expansion_geometry_np(
        reg_valid, reg_ctrl, reg_exp, reg_area, chk_valid, chk_edges, chk_width, chk_anc
    )
    pg_t, nb_t, cq_t = compute_region_expansion_geometry_torch(
        torch.from_numpy(reg_valid).unsqueeze(0),
        torch.from_numpy(reg_ctrl).unsqueeze(0),
        torch.from_numpy(reg_exp).unsqueeze(0),
        torch.from_numpy(reg_area).unsqueeze(0),
        torch.from_numpy(chk_valid).unsqueeze(0),
        torch.from_numpy(chk_edges).unsqueeze(0),
        torch.from_numpy(chk_width).unsqueeze(0),
        torch.from_numpy(chk_anc).unsqueeze(0),
    )

    assert np.allclose(pg_np, pg_t[0].numpy(), atol=1e-5)
    assert np.allclose(nb_np, nb_t[0].numpy(), atol=1e-5)
    assert np.allclose(cq_np, cq_t[0].numpy(), atol=1e-5)
    # Region 1 narrows the defense perimeter (`pg > +0.5`); Region 3 widens it (`pg < -0.5`)!
    assert pg_np[1] > 0.5, f"Expected strong narrowing gain on R1, got {pg_np[1]}"
    assert pg_np[3] < -0.5, f"Expected strong widening penalty on R3, got {pg_np[3]}"
    # Narrow anchored chokes (edges 1 & 2) have high quality; wide unanchored seams (0, 3, 4) have 0.0
    assert cq_np[1] > 0.8 and cq_np[2] > 0.8
    assert cq_np[0] == 0.0 and cq_np[3] == 0.0
