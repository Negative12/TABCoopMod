"""Real-TAB Pruned R=45c Synchronized Micro Training Arena & Parallel PPO Fine-Tuner.

Modes:
  1. `prepare-bench`: Generates fresh seeded Day-0 vanilla survival maps (e.g. VO19 900%, DS22, FA21, BR16, BR17)
     in silent `HeadlessNoRender` mode, prunes all zombies outside `radius` cells of CC via `prune_arena`, saves
     compact arena snapshots to `D:\\TAB_Arena_Cache\\` (never touching user Saves\\ or backups!), and benchmarks
     exact `load_arena_save` latency + `step_ticks(12)` real-world speed multiplier (`eff_x`).
  2. `finetune`: Spins up `N` parallel `HeadlessNoRender` TAB instances across the pruned real-TAB arenas and runs
     clipped PPO fine-tuning (warm-started from sandbox Micro `v8_9_noise`, with KL anchor so late-game skills never
     catastrophically forget!) maximizing real-engine kills + explored territory expansion before any unit/building loss!
"""

from __future__ import annotations

import argparse
from concurrent.futures import ThreadPoolExecutor
import copy
import json
import math
import os
from pathlib import Path
import subprocess
import sys
import time
from typing import Any, Dict, List, Optional, Tuple
import numpy as np
import torch
import torch.nn as nn

ROOT = Path(__file__).resolve().parents[1]
REPO = ROOT.parent
if str(ROOT) not in sys.path:
    sys.path.insert(0, str(ROOT))
if str(ROOT / "scripts") not in sys.path:
    sys.path.insert(0, str(ROOT / "scripts"))

from tab_ai_prep.live_neural_micro import NeuralTacticalMicro
from tab_ai_prep.map_schema import read_tabmap_bin
from tab_ai_prep.topology_preprocess import extract_map_graph
from tab_ai_prep.micro_sandbox import K_ALLY, K_ENEMY, U_MAX
from tab_ai_prep.micro_v7_policy import MicroV7PolicyNet, export_micro_v7_onnx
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
    SELF_FEAT_V7_DIM,
)
from run_live_ai_match import ControlClient

GAME_DIR = Path(r"D:\Program Files (x86)\Steam\steamapps\common\They Are Billions")
GAME_EXE = GAME_DIR / "TheyAreBillions.exe"
ARENA_CACHE = Path(r"D:\TAB_Arena_Cache")

DEFAULT_ARENA_SPECS: List[Dict[str, Any]] = [
    {"tag": "vo19_900", "theme": "VO", "seed": 20261219, "factorPop": 1.8, "factorDuration": 0.8, "noise_mul": 1.00, "radius": 35},
    {"tag": "ds22_800", "theme": "DS", "seed": 20261222, "factorPop": 1.0, "factorDuration": 0.8, "noise_mul": 1.30, "radius": 35},
    {"tag": "fa21_800", "theme": "FA", "seed": 20261221, "factorPop": 1.0, "factorDuration": 0.8, "noise_mul": 1.00, "radius": 45},
    {"tag": "br16_800", "theme": "BR", "seed": 20261216, "factorPop": 1.0, "factorDuration": 0.8, "noise_mul": 1.00, "radius": 45},
    {"tag": "br17_800", "theme": "BR", "seed": 20261217, "factorPop": 1.0, "factorDuration": 0.8, "noise_mul": 1.00, "radius": 45},
]
SAVES_DIR = Path.home() / "Documents" / "My Games" / "They Are Billions" / "Saves"

_UNIT_TYPES = {"Ranger", "SoldierRegular", "Sniper", "Lucifer", "Thanatos", "Titan", "MutantPlayer"}


def _parse_obs_entities(obs: Dict[str, Any]) -> Dict[str, Any]:
    """Minimal fast parser matching `NeuralTacticalMicro._build_tensors_v7` input schema."""
    cc = None
    buildings: Dict[str, List[Dict[str, Any]]] = {}
    units: Dict[str, List[Dict[str, Any]]] = {"Ranger": [], "Soldier": [], "Sniper": [], "Heavy": []}
    for row in (obs.get("playerEntities") or []):
        eid = int(row[0])
        tn = str(row[1])
        item: Dict[str, Any] = {
            "id": eid,
            "type": tn,
            "x": float(row[2]),
            "y": float(row[3]),
            "hp": float(row[4]),
            "enabled": bool(row[5]),
        }
        if len(row) >= 7:
            item["noise"] = float(row[6])
        if tn == "CommandCenter":
            cc = item
        elif tn == "Ranger":
            units["Ranger"].append(item)
        elif tn == "SoldierRegular":
            units["Soldier"].append(item)
        elif tn == "Sniper":
            units["Sniper"].append(item)
        elif tn in ("Lucifer", "Thanatos", "Titan"):
            units["Heavy"].append(item)
        else:
            buildings.setdefault(tn, []).append(item)
    return {"cc": cc, "buildings": buildings, "units": units}


def _extract_enemies(obs: Dict[str, Any]) -> List[Tuple[Any, ...]]:
    out: List[Tuple[Any, ...]] = []
    for row in (obs.get("visibleEnemies") or []):
        zt = int(row[0])
        ex, ey = float(row[1]), float(row[2])
        wat = int(row[3])
        hp_r = float(row[4]) / 100.0 if len(row) >= 5 else 1.0
        eid = int(row[5]) if len(row) >= 6 else -1
        tid = int(row[6]) if len(row) >= 7 else 0
        out.append((ex, ey, zt, wat, hp_r, eid, tid))
    return out


class HeadlessTabWorker:
    """Manages one silent `HeadlessNoRender` They Are Billions instance with synchronous `step_ticks`."""

    def __init__(self, worker_id: int, port: int, shot_dir: Path) -> None:
        self.worker_id = worker_id
        self.port = port
        self.shot_dir = shot_dir
        self.proc: Optional[subprocess.Popen[bytes]] = None
        self.client = ControlClient("127.0.0.1", port)
        self.micro_bridge: Optional[NeuralTacticalMicro] = None
        self.cur_spec: Optional[Dict[str, Any]] = None
        self.cur_obs: Optional[Dict[str, Any]] = None
        self.prev_zombies: int = 0
        self.prev_explored: int = 0
        self.init_units: int = 5
        self.init_bldgs: int = 1
        self.prev_hp_sum: float = 0.0
        self.ep_step: int = 0
        self.ep_kills: int = 0
        self.ep_exp_gain: int = 0

    def start(self, auto_load_save: Optional[Path] = None, timeout_s: float = 90.0) -> None:
        self.shot_dir.mkdir(parents=True, exist_ok=True)
        env = os.environ.copy()
        env["TABCOOP_CONTROL_PORT"] = str(self.port)
        env["TABCOOP_SHOT_DIR"] = str(self.shot_dir)
        env["TABCOOP_AUTO_SHOT"] = "0"
        env["TABCOOP_SILENT_BG"] = "1"
        env["TABCOOP_HEADLESS_NO_RENDER"] = "1"
        env["TABCOOP_DET_SOLO"] = "1"
        env["TABCOOP_BG_AUDIO"] = "null"
        env["TABCOOP_BG_SIZE"] = "1280x720"
        env["TABCOOP_BG_FPS"] = "0"
        env.pop("TABCOOP_TEST", None)
        env.pop("TABCOOP_REPLAY_SAVE", None)
        if auto_load_save is not None:
            env["TABCOOP_AUTO_LOAD_SAVE"] = str(auto_load_save)
        else:
            env.pop("TABCOOP_AUTO_LOAD_SAVE", None)

        self.proc = subprocess.Popen(
            [str(GAME_EXE)],
            cwd=str(GAME_DIR),
            env=env,
            stdout=subprocess.DEVNULL,
            stderr=subprocess.DEVNULL,
        )
        t0 = time.time()
        while time.time() - t0 < timeout_s:
            if self.proc.poll() is not None:
                raise RuntimeError(f"Worker {self.worker_id} exited prematurely (rc={self.proc.returncode})")
            ls = self.client.try_call("lobby_state", {}, timeout=3.0)
            if ls and (ls.get("mainMenuReady") or ls.get("inLevel")) and (not ls.get("loading")):
                return
            time.sleep(0.5)
        raise TimeoutError(f"Worker {self.worker_id} failed to reach mainMenuReady/inLevel on port {self.port}")

    def stop(self) -> None:
        try:
            self.client._close_sock()
        except Exception:
            pass
        if self.proc is not None:
            try:
                self.proc.terminate()
                self.proc.wait(timeout=5.0)
            except Exception:
                try:
                    self.proc.kill()
                except Exception:
                    pass
            self.proc = None

    def load_arena(self, spec: Dict[str, Any], save_path: Path, snap_path: Path, dummy_onnx: Path) -> Dict[str, Any]:
        res = self.client.call(
            "load_arena_save",
            {"path": str(save_path), "enterSyncStep": True, "includeObs": True},
            timeout=60.0,
        )
        obs = res["obs"]
        snap = read_tabmap_bin(snap_path)
        graph = extract_map_graph(snap)
        parsed = _parse_obs_entities(obs)
        cc = parsed["cc"]
        n_cells = int(snap.grid_n)
        home_xy = (float(cc["x"]), float(cc["y"])) if cc else (float(n_cells) * 0.5, float(n_cells) * 0.5)
        self.micro_bridge = NeuralTacticalMicro(
            onnx_path=dummy_onnx,
            home_xy=home_xy,
            home_reg=0,
            n_cells=n_cells,
            chk_valid=graph.choke_valid,
            chk_edges=graph.choke_edges,
            chk_static=graph.choke_static,
            dispatch_fn=lambda tool, a: self.client.try_call(tool, a, timeout=8.0),
            map_terrain=snap.terrain,
            map_objects=snap.objects,
            noise_mul=float(spec["noise_mul"]),
        )
        self.cur_spec = spec
        self.cur_obs = obs
        self.prev_zombies = int(res.get("zombiesAlive", 0))
        self.prev_explored = int(sum(int(v) for v in (obs.get("explored32") or [])))
        all_u = [u for ul in parsed["units"].values() for u in ul]
        self.init_units = len(all_u)
        self.init_bldgs = (1 if cc else 0) + sum(len(bl) for bl in parsed["buildings"].values())
        self.prev_hp_sum = sum(float(u["hp"]) for u in all_u)
        self.ep_step = 0
        self.ep_kills = 0
        self.ep_exp_gain = 0
        res["units_loaded"] = len(all_u)
        res["player_types"] = [str(r[1]) for r in (obs.get("playerEntities") or [])][:12]
        return res

    def build_v7_obs(self, dt_s: float = 0.40) -> Tuple[Dict[str, np.ndarray], List[Dict[str, Any]], np.ndarray]:
        assert self.micro_bridge is not None and self.cur_obs is not None
        parsed = _parse_obs_entities(self.cur_obs)
        all_u = [u for ul in parsed["units"].values() for u in ul]
        if not all_u:
            return {}, [], np.zeros((0, K_ENEMY, 2), dtype=np.float32)
        enemies = _extract_enemies(self.cur_obs)
        now_t = float(self.cur_obs.get("gameTimeMs", 0)) / 1000.0
        feed, top_enemy_xy, *_ = self.micro_bridge._build_tensors_v7(
            all_u,
            enemies,
            parsed,
            dt_s=dt_s,
            now_t=now_t,
            raw_pickups=(self.cur_obs.get("pickups") or []),
            explored32=self.cur_obs.get("explored32"),
        )
        return feed, all_u, top_enemy_xy

    def dispatch_and_step(
        self,
        all_u: List[Dict[str, Any]],
        top_enemy_xy: np.ndarray,
        feed: Dict[str, np.ndarray],
        cmds: np.ndarray,
        move_dxdy: np.ndarray,
        step_ticks: int = 12,
        max_steps: int = 240,
    ) -> Tuple[float, bool, Dict[str, Any]]:
        assert self.micro_bridge is not None and self.cur_obs is not None
        mb = self.micro_bridge
        now_t = float(self.cur_obs.get("gameTimeMs", 0)) / 1000.0
        top_eid = mb._last_top_enemy_id

        focus_batches: Dict[int, List[int]] = {}
        atk_batches: Dict[Tuple[int, int], Tuple[float, float, List[int]]] = {}
        mov_batches: Dict[Tuple[int, int], Tuple[float, float, List[int]]] = {}
        stop_ids: List[int] = []
        prio_strong: List[int] = []
        prio_near: List[int] = []

        for i, u in enumerate(all_u):
            uid = int(u["id"])
            ux, uy = float(u["x"]), float(u["y"])
            cmd = int(cmds[i])
            if cmd == CMD_MOVE_TO:
                tx = float(np.clip(ux + float(move_dxdy[i, 0]), 4.0, mb.n_cells - 4.0))
                ty = float(np.clip(uy + float(move_dxdy[i, 1]), 4.0, mb.n_cells - 4.0))
                mb._unit_v7_cmd_kind[uid] = 1
                mb._unit_v7_cmd_target[uid] = (tx, ty)
                if math.hypot(tx - ux, ty - uy) > 0.35:
                    bk = (int(round(tx * 2.0)), int(round(ty * 2.0)))
                    mov_batches.setdefault(bk, (tx, ty, []))[2].append(uid)
            elif cmd == CMD_ATTACK_MOVE:
                tx = float(np.clip(ux + float(move_dxdy[i, 0]), 4.0, mb.n_cells - 4.0))
                ty = float(np.clip(uy + float(move_dxdy[i, 1]), 4.0, mb.n_cells - 4.0))
                mb._unit_v7_cmd_kind[uid] = 2
                mb._unit_v7_cmd_target[uid] = (tx, ty)
                bk = (int(round(tx * 2.0)), int(round(ty * 2.0)))
                atk_batches.setdefault(bk, (tx, ty, []))[2].append(uid)
            elif CMD_FOCUS_ENEMY_0 <= cmd < NUM_CMD_V7:
                sl = cmd - CMD_FOCUS_ENEMY_0
                if bool(feed["enemy_mask"][i, sl]):
                    eid_t = int(top_eid[i, sl]) if (i < top_eid.shape[0] and sl < top_eid.shape[1]) else -1
                    tx, ty = float(top_enemy_xy[i, sl, 0]), float(top_enemy_xy[i, sl, 1])
                    mb._unit_v7_cmd_kind[uid] = 3
                    mb._unit_v7_cmd_target[uid] = (tx, ty)
                    if eid_t > 0:
                        focus_batches.setdefault(eid_t, []).append(uid)
            elif cmd == CMD_SET_STRONGEST:
                if mb.unit_prio.get(uid, 0) != 1:
                    prio_strong.append(uid)
                    mb.unit_prio[uid] = 1
                mb._unit_v7_cmd_kind[uid] = 0
                mb._unit_v7_cmd_target[uid] = (ux, uy)
                stop_ids.append(uid)
            elif cmd == CMD_SET_NEAREST:
                if mb.unit_prio.get(uid, 0) != 0:
                    prio_near.append(uid)
                    mb.unit_prio[uid] = 0
                mb._unit_v7_cmd_kind[uid] = 0
                mb._unit_v7_cmd_target[uid] = (ux, uy)
                stop_ids.append(uid)
            else:
                mb._unit_v7_cmd_kind[uid] = 0
                mb._unit_v7_cmd_target[uid] = (ux, uy)
                prev_g = mb.unit_last_goal.get(uid)
                if prev_g is not None and prev_g[0] in ("move", "atk", "focus"):
                    stop_ids.append(uid)

        batch_cmds: List[Dict[str, Any]] = []
        if prio_strong:
            batch_cmds.append({"tool": "issue_command", "args": {"type": 1, "commandName": "ZX.Commands.SetTargetPriorityStrongest", "ids": prio_strong}})
        if prio_near:
            batch_cmds.append({"tool": "issue_command", "args": {"type": 1, "commandName": "ZX.Commands.SetTargetPriorityNearest", "ids": prio_near}})
        if stop_ids:
            batch_cmds.append({"tool": "issue_command", "args": {"type": 1, "commandName": "ZX.Commands.Stop", "ids": stop_ids}})
            mb._record_unit_cmds(stop_ids, "hold", 0.0, 0.0, now_t)
        for tx, ty, uids in mov_batches.values():
            batch_cmds.append({"tool": "move_units", "args": {"ids": uids, "x": round(tx, 2), "y": round(ty, 2)}})
            mb._record_unit_cmds(uids, "move", tx, ty, now_t)
        for tx, ty, uids in atk_batches.values():
            batch_cmds.append({"tool": "issue_command", "args": {"type": 2, "commandName": "ZX.Commands.Attack", "ids": uids, "x": round(tx, 2), "y": round(ty, 2)}})
            mb._record_unit_cmds(uids, "atk", tx, ty, now_t)
        for eid_t, uids in focus_batches.items():
            batch_cmds.append({"tool": "issue_command", "args": {"type": 1, "commandName": "ZX.Commands.Attack", "ids": uids, "targetEntityId": str(eid_t)}})
            mb._record_unit_cmds(uids, "focus", 0.0, 0.0, now_t)

        st_res = self.client.call("step_ticks", {"ticks": int(step_ticks), "includeObs": True, "commands": batch_cmds}, timeout=20.0)
        obs2 = st_res["obs"]
        self.cur_obs = obs2
        self.ep_step += 1

        z_now = int(st_res.get("zombiesAlive", self.prev_zombies))
        kills_delta = max(0, self.prev_zombies - z_now)
        self.prev_zombies = z_now
        self.ep_kills += kills_delta

        exp_now = int(sum(int(v) for v in (obs2.get("explored32") or [])))
        exp_delta = max(0, exp_now - self.prev_explored)
        self.prev_explored = exp_now
        self.ep_exp_gain += exp_delta

        p2 = _parse_obs_entities(obs2)
        all_u2 = [u for ul in p2["units"].values() for u in ul]
        u_alive = len(all_u2)
        b_alive = (1 if p2["cc"] else 0) + sum(len(bl) for bl in p2["buildings"].values())
        hp_sum = sum(float(u["hp"]) for u in all_u2)
        hp_delta = hp_sum - self.prev_hp_sum
        self.prev_hp_sum = hp_sum

        unit_died = u_alive < self.init_units
        bldg_lost = b_alive < self.init_bldgs
        cc_hurt = bool(p2["cc"] and float(p2["cc"]["hp"]) < 4990.0)
        level_ended = bool(obs2.get("levelEnded", False))
        timeout = self.ep_step >= max_steps

        # Real-TAB max-kills-before-death + territory expansion reward (zero passive-hiding bonus!):
        # Sitting idle near CC earns -0.015/step; actively clearing & expanding without dying earns massive return!
        idle_pen = -0.015 if (kills_delta == 0 and exp_delta == 0) else 0.0
        rew = (
            1.2 * float(kills_delta)
            + 0.04 * float(exp_delta)
            + 0.010 * float(hp_delta)
            + idle_pen
        )
        done = False
        if unit_died or bldg_lost or cc_hurt or level_ended:
            rew -= 18.0
            done = True
        elif timeout:
            done = True

        info = {
            "kills_delta": kills_delta,
            "ep_kills": self.ep_kills,
            "ep_exp_gain": self.ep_exp_gain,
            "u_alive": u_alive,
            "b_alive": b_alive,
            "unit_died": unit_died,
            "bldg_lost": bldg_lost,
            "step_wall_ms": float(st_res.get("stepWallMs", 0.0)),
            "ticks_ran": int(st_res.get("ticksRan", 0)),
        }
        return rew, done, info


def cmd_prepare_bench(args: argparse.Namespace) -> None:
    ARENA_CACHE.mkdir(parents=True, exist_ok=True)
    specs = DEFAULT_ARENA_SPECS[: max(1, int(args.num_maps))]
    w = HeadlessTabWorker(0, args.base_port, ARENA_CACHE / "shots_prep")
    onnx_ref = Path(args.onnx) if args.onnx else (ROOT / "models" / "tab_exp_micro_v8.onnx")
    try:
        print(f"[ArenaPrep] Launching silent HeadlessNoRender TAB on port {args.base_port}...", flush=True)
        w.start(auto_load_save=None)
        results = []
        for sp in specs:
            tag = sp["tag"]
            rad_m = int(args.radius) if args.radius > 0 else int(sp.get("radius", 35))
            sav_path = ARENA_CACHE / f"_tabcoop_arena_{tag}_r{rad_m}.zxsav"
            snap_path = ARENA_CACHE / f"arena_{tag}.tabmap.bin"
            if (not sav_path.exists()) or (not snap_path.exists()) or args.force_regen:
                print(f"[ArenaPrep] Generating {tag} ({sp['theme']} seed={sp['seed']} R={rad_m})...", flush=True)
                w.client.try_call("step_ticks", {"ticks": -1, "includeObs": False}, timeout=5.0)
                gen = w.client.call(
                    "start_survival_gen",
                    {
                        "theme": sp["theme"],
                        "seed": sp["seed"],
                        "mode": "vanilla",
                        "factorPop": sp["factorPop"],
                        "factorDuration": sp["factorDuration"],
                    },
                    timeout=120.0,
                )
                if not gen.get("ok"):
                    raise RuntimeError(f"start_survival_gen failed for {tag}: {gen}")
                saw_busy = False
                t_g = time.time()
                while time.time() - t_g < 120.0:
                    st = w.client.try_call("lobby_state", {}, timeout=5.0)
                    if st:
                        if st.get("survivalGenBusy") or st.get("loading"):
                            saw_busy = True
                        if (saw_busy or (time.time() - t_g) >= 3.0) and (not st.get("survivalGenBusy")) and st.get("inLevel") and (not st.get("loading")):
                            break
                    time.sleep(0.35)
                else:
                    raise TimeoutError(f"Timed out generating survival map {tag}")
                time.sleep(0.5)
                w.client.call("export_ai_map_snapshot", {"path": str(snap_path)}, timeout=20.0)
                pr = w.client.call(
                    "prune_arena",
                    {"radius": float(rad_m), "removeDoomVillages": True, "savePath": str(sav_path)},
                    timeout=30.0,
                )
                print(
                    f"[ArenaPrep] Pruned {tag}: kept={pr['keptZombies']} pruned={pr['prunedZombies']} "
                    f"nests={pr['prunedNests']} save={pr['saveSizeBytes']/1024:.1f} KB",
                    flush=True,
                )
            else:
                print(f"[ArenaPrep] Reusing cached {sav_path.name} ({sav_path.stat().st_size/1024:.1f} KB)", flush=True)

            # Benchmark reload + N synchronous step_ticks(12)
            ld = w.load_arena(sp, sav_path, snap_path, onnx_ref)
            print(f"[ArenaLoad {tag}] load={ld['loadWallMs']:.0f}ms z={ld['zombiesAlive']} units={ld['units_loaded']} types={ld['player_types']}", flush=True)
            t_b0 = time.perf_counter()
            step_ms_list: List[float] = []
            tot_ticks = 0
            for _ in range(int(args.bench_steps)):
                feed, all_u, top_xy = w.build_v7_obs(dt_s=args.step_ticks / 30.0)
                if not all_u:
                    break
                # Run actual ONNX policy to measure realistic end-to-end step throughput!
                lg, mv, ak = w.micro_bridge.sess.run(["cmd_logits", "move_dxdy", "atk_dxdy"], feed)
                lg = np.array(lg, dtype=np.float32, copy=True)
                for iu in range(len(all_u)):
                    for sl in range(K_ENEMY):
                        if (not bool(feed["enemy_mask"][iu, sl])) or (float(feed["enemy_tokens"][iu, sl, 6]) <= 0.5):
                            lg[iu, CMD_FOCUS_ENEMY_0 + sl] = -1e9
                cmds = np.argmax(lg, axis=-1)
                dxy = np.where((cmds == CMD_ATTACK_MOVE)[:, None], ak, mv)
                _r, dn, inf = w.dispatch_and_step(all_u, top_xy, feed, cmds, dxy, step_ticks=args.step_ticks, max_steps=args.bench_steps + 5)
                step_ms_list.append(inf["step_wall_ms"])
                tot_ticks += inf["ticks_ran"]
                if dn:
                    break
            wall_s = time.perf_counter() - t_b0
            game_s = tot_ticks / 30.0
            eff_x = game_s / max(1e-4, wall_s)
            sim_only_x = game_s / max(1e-4, sum(step_ms_list) / 1000.0)
            row = {
                "tag": tag,
                "load_ms": ld["loadWallMs"],
                "zombies_init": ld["zombiesAlive"],
                "steps": len(step_ms_list),
                "ticks": tot_ticks,
                "game_s": round(game_s, 2),
                "wall_s": round(wall_s, 2),
                "end_to_end_x": round(eff_x, 2),
                "sim_only_x": round(sim_only_x, 2),
                "mean_step_ms": round(float(np.mean(step_ms_list)), 2) if step_ms_list else 0.0,
                "kills": w.ep_kills,
                "exp_gain": w.ep_exp_gain,
            }
            results.append(row)
            print(
                f"[Bench {tag}] load={row['load_ms']:.0f}ms z={row['zombies_init']} | "
                f"{row['game_s']:.1f}s game in {row['wall_s']:.2f}s wall -> "
                f"E2E={row['end_to_end_x']:.1f}x (SimOnly={row['sim_only_x']:.1f}x, {row['mean_step_ms']:.1f}ms/step) | "
                f"kills={row['kills']} exp=+{row['exp_gain']}",
                flush=True,
            )
        (ARENA_CACHE / "bench_report.json").write_text(json.dumps(results, indent=2), encoding="utf-8")
    finally:
        w.stop()
        for f in SAVES_DIR.glob("_tabcoop_arena_*"):
            try:
                f.unlink()
            except Exception:
                pass


def cmd_finetune(args: argparse.Namespace) -> None:
    """Parallel multi-instance real-TAB R=35/45c PPO fine-tuning warm-started from sandbox Micro v8_9_noise."""
    import shutil
    device = "cuda" if torch.cuda.is_available() else "cpu"
    specs = DEFAULT_ARENA_SPECS[: max(1, int(args.num_maps))]
    arena_files = []
    SAVES_DIR.mkdir(parents=True, exist_ok=True)
    for sp in specs:
        rad_m = int(args.radius) if args.radius > 0 else int(sp.get("radius", 35))
        sav_src = ARENA_CACHE / f"_tabcoop_arena_{sp['tag']}_r{rad_m}.zxsav"
        chk_src = sav_src.with_suffix(".zxcheck")
        snp = ARENA_CACHE / f"arena_{sp['tag']}.tabmap.bin"
        if not sav_src.exists() or not snp.exists():
            raise FileNotFoundError(f"Missing cached arena {sav_src}; run --mode prepare-bench --radius 0 first!")
        # Pre-stage read-only copies into Saves\\ ONCE so parallel TAB workers NEVER collide on File.Copy!
        sav_staged = SAVES_DIR / sav_src.name
        shutil.copy2(sav_src, sav_staged)
        if chk_src.exists():
            shutil.copy2(chk_src, SAVES_DIR / chk_src.name)
        arena_files.append((sp, sav_staged, snp))

    policy = MicroV7PolicyNet(d_model=128, n_heads=4).to(device)
    sd = torch.load(args.init_checkpoint, map_location=device, weights_only=True)
    policy.load_state_dict(sd, strict=True)
    ref_policy = copy.deepcopy(policy).eval()
    for p in ref_policy.parameters():
        p.requires_grad_(False)

    run_dir = ROOT / "runs" / args.run_name
    run_dir.mkdir(parents=True, exist_ok=True)
    onnx_out = Path(args.onnx_out) if args.onnx_out else (ROOT / "models" / f"tab_{args.run_name}.onnx")
    tmp_onnx = run_dir / "_bridge_init.onnx"
    export_micro_v7_onnx(policy.eval(), tmp_onnx)
    policy.to(device)

    n_w = int(args.workers)
    workers = [HeadlessTabWorker(i, args.base_port + i, run_dir / f"shots_w{i}") for i in range(n_w)]
    opt = torch.optim.AdamW(policy.parameters(), lr=float(args.lr), eps=1e-5)

    t0 = time.time()
    ep_kills_hist: List[int] = []
    ep_exp_hist: List[int] = []
    ep_len_hist: List[int] = []
    ep_died_hist: List[int] = []
    best_score = -1e9
    history = []
    try:
        print(f"[RealTAB-PPO] Launching {n_w} parallel HeadlessNoRender TAB workers...", flush=True)
        with ThreadPoolExecutor(max_workers=n_w) as pool:
            futs = [pool.submit(w.start, None) for w in workers]
            for f in futs:
                f.result()
            # Initial clean synchronized reset on all workers
            futs = [
                pool.submit(w.load_arena, *arena_files[i % len(arena_files)], tmp_onnx)
                for i, w in enumerate(workers)
            ]
            for f in futs:
                f.result()

            rr_idx = n_w
            for upd in range(1, int(args.updates) + 1):
                H = int(args.horizon)
                buf_sf = torch.zeros((H, n_w, U_MAX, SELF_FEAT_V7_DIM), dtype=torch.float32, device=device)
                buf_et = torch.zeros((H, n_w, U_MAX, K_ENEMY, ENEMY_FEAT_V7_DIM), dtype=torch.float32, device=device)
                buf_em = torch.zeros((H, n_w, U_MAX, K_ENEMY), dtype=torch.bool, device=device)
                buf_at = torch.zeros((H, n_w, U_MAX, K_ALLY, ALLY_FEAT_V7_DIM), dtype=torch.float32, device=device)
                buf_am = torch.zeros((H, n_w, U_MAX, K_ALLY), dtype=torch.bool, device=device)
                buf_bt = torch.zeros((H, n_w, U_MAX, K_BLDG_V7, BLDG_FEAT_V7_DIM), dtype=torch.float32, device=device)
                buf_bm = torch.zeros((H, n_w, U_MAX, K_BLDG_V7), dtype=torch.bool, device=device)
                buf_al = torch.zeros((H, n_w, U_MAX), dtype=torch.bool, device=device)
                buf_cmd = torch.zeros((H, n_w, U_MAX), dtype=torch.long, device=device)
                buf_th = torch.zeros((H, n_w, U_MAX), dtype=torch.long, device=device)
                buf_rad = torch.zeros((H, n_w, U_MAX), dtype=torch.long, device=device)
                buf_res = torch.zeros((H, n_w, U_MAX, 2), dtype=torch.float32, device=device)
                buf_lp = torch.zeros((H, n_w, U_MAX), dtype=torch.float32, device=device)
                buf_val = torch.zeros((H, n_w, U_MAX), dtype=torch.float32, device=device)
                buf_rew = torch.zeros((H, n_w, U_MAX), dtype=torch.float32, device=device)
                buf_done = torch.zeros((H, n_w), dtype=torch.float32, device=device)

                policy.eval()
                for t_s in range(H):
                    # Build tensors across all workers in parallel
                    obs_rows = list(pool.map(lambda w: w.build_v7_obs(dt_s=args.step_ticks / 30.0), workers))
                    sf_b = np.zeros((n_w, U_MAX, SELF_FEAT_V7_DIM), dtype=np.float32)
                    et_b = np.zeros((n_w, U_MAX, K_ENEMY, ENEMY_FEAT_V7_DIM), dtype=np.float32)
                    em_b = np.zeros((n_w, U_MAX, K_ENEMY), dtype=bool)
                    at_b = np.zeros((n_w, U_MAX, K_ALLY, ALLY_FEAT_V7_DIM), dtype=np.float32)
                    am_b = np.zeros((n_w, U_MAX, K_ALLY), dtype=bool)
                    bt_b = np.zeros((n_w, U_MAX, K_BLDG_V7, BLDG_FEAT_V7_DIM), dtype=np.float32)
                    bm_b = np.zeros((n_w, U_MAX, K_BLDG_V7), dtype=bool)
                    al_b = np.zeros((n_w, U_MAX), dtype=bool)
                    for wi, (fd, all_u, _xy) in enumerate(obs_rows):
                        nu = min(U_MAX, len(all_u))
                        if nu > 0:
                            sf_b[wi, :nu] = fd["self_feat"][:nu]
                            et_b[wi, :nu] = fd["enemy_tokens"][:nu]
                            em_b[wi, :nu] = fd["enemy_mask"][:nu]
                            at_b[wi, :nu] = fd["ally_tokens"][:nu]
                            am_b[wi, :nu] = fd["ally_mask"][:nu]
                            bt_b[wi, :nu] = fd["bldg_tokens"][:nu]
                            bm_b[wi, :nu] = fd["bldg_mask"][:nu]
                            al_b[wi, :nu] = True
                    obs_t = {
                        "self_feat": torch.from_numpy(sf_b).to(device),
                        "enemy_tokens": torch.from_numpy(et_b).to(device),
                        "enemy_mask": torch.from_numpy(em_b).to(device),
                        "ally_tokens": torch.from_numpy(at_b).to(device),
                        "ally_mask": torch.from_numpy(am_b).to(device),
                        "bldg_tokens": torch.from_numpy(bt_b).to(device),
                        "bldg_mask": torch.from_numpy(bm_b).to(device),
                        "unit_alive": torch.from_numpy(al_b).to(device),
                    }
                    with torch.no_grad():
                        act = policy.act_and_value(obs_t, deterministic=False)

                    buf_sf[t_s] = obs_t["self_feat"]
                    buf_et[t_s] = obs_t["enemy_tokens"]
                    buf_em[t_s] = obs_t["enemy_mask"]
                    buf_at[t_s] = obs_t["ally_tokens"]
                    buf_am[t_s] = obs_t["ally_mask"]
                    buf_bt[t_s] = obs_t["bldg_tokens"]
                    buf_bm[t_s] = obs_t["bldg_mask"]
                    buf_al[t_s] = obs_t["unit_alive"]
                    buf_cmd[t_s] = act["cmd"]
                    buf_th[t_s] = act["theta"]
                    buf_rad[t_s] = act["rad"]
                    buf_res[t_s] = act["res_u"]
                    buf_lp[t_s] = act["log_prob"]
                    buf_val[t_s] = act["value"]

                    cmds_np = act["cmd"].cpu().numpy()
                    dxy_np = act["dxdy"].cpu().numpy()

                    def _run_one(wi: int) -> Tuple[float, bool, Dict[str, Any]]:
                        fd, all_u, top_xy = obs_rows[wi]
                        nu = min(U_MAX, len(all_u))
                        return workers[wi].dispatch_and_step(
                            all_u[:nu], top_xy[:nu], fd, cmds_np[wi, :nu], dxy_np[wi, :nu],
                            step_ticks=args.step_ticks, max_steps=args.max_ep_steps,
                        )

                    step_outs = list(pool.map(_run_one, range(n_w)))
                    reset_futs = []
                    for wi, (rw, dn, inf) in enumerate(step_outs):
                        buf_rew[t_s, wi] = float(rw)
                        buf_done[t_s, wi] = 1.0 if dn else 0.0
                        if dn:
                            ep_kills_hist.append(int(inf["ep_kills"]))
                            ep_exp_hist.append(int(inf["ep_exp_gain"]))
                            ep_len_hist.append(int(workers[wi].ep_step))
                            ep_died_hist.append(1 if (inf["unit_died"] or inf["bldg_lost"]) else 0)
                            sp_n, sav_n, snp_n = arena_files[rr_idx % len(arena_files)]
                            rr_idx += 1
                            reset_futs.append(pool.submit(workers[wi].load_arena, sp_n, sav_n, snp_n, tmp_onnx))
                    for f in reset_futs:
                        f.result()

                # GAE & PPO update with KL anchor to sandbox reference policy!
                with torch.no_grad():
                    obs_last_rows = list(pool.map(lambda w: w.build_v7_obs(dt_s=args.step_ticks / 30.0), workers))
                    sf_l = np.zeros((n_w, U_MAX, SELF_FEAT_V7_DIM), dtype=np.float32)
                    et_l = np.zeros((n_w, U_MAX, K_ENEMY, ENEMY_FEAT_V7_DIM), dtype=np.float32)
                    em_l = np.zeros((n_w, U_MAX, K_ENEMY), dtype=bool)
                    at_l = np.zeros((n_w, U_MAX, K_ALLY, ALLY_FEAT_V7_DIM), dtype=np.float32)
                    am_l = np.zeros((n_w, U_MAX, K_ALLY), dtype=bool)
                    bt_l = np.zeros((n_w, U_MAX, K_BLDG_V7, BLDG_FEAT_V7_DIM), dtype=np.float32)
                    bm_l = np.zeros((n_w, U_MAX, K_BLDG_V7), dtype=bool)
                    al_l = np.zeros((n_w, U_MAX), dtype=bool)
                    for wi, (fd, all_u, _xy) in enumerate(obs_last_rows):
                        nu = min(U_MAX, len(all_u))
                        if nu > 0:
                            sf_l[wi, :nu] = fd["self_feat"][:nu]
                            et_l[wi, :nu] = fd["enemy_tokens"][:nu]
                            em_l[wi, :nu] = fd["enemy_mask"][:nu]
                            at_l[wi, :nu] = fd["ally_tokens"][:nu]
                            am_l[wi, :nu] = fd["ally_mask"][:nu]
                            bt_l[wi, :nu] = fd["bldg_tokens"][:nu]
                            bm_l[wi, :nu] = fd["bldg_mask"][:nu]
                            al_l[wi, :nu] = True
                    last_v = policy.act_and_value({
                        "self_feat": torch.from_numpy(sf_l).to(device),
                        "enemy_tokens": torch.from_numpy(et_l).to(device),
                        "enemy_mask": torch.from_numpy(em_l).to(device),
                        "ally_tokens": torch.from_numpy(at_l).to(device),
                        "ally_mask": torch.from_numpy(am_l).to(device),
                        "bldg_tokens": torch.from_numpy(bt_l).to(device),
                        "bldg_mask": torch.from_numpy(bm_l).to(device),
                        "unit_alive": torch.from_numpy(al_l).to(device),
                    }, deterministic=True)["value"]

                adv = torch.zeros_like(buf_rew)
                gae = torch.zeros((n_w, U_MAX), dtype=torch.float32, device=device)
                for t_s in range(H - 1, -1, -1):
                    nt = 1.0 - buf_done[t_s].unsqueeze(-1)
                    nv = last_v if t_s == H - 1 else buf_val[t_s + 1]
                    delta = buf_rew[t_s] + 0.985 * nv * nt - buf_val[t_s]
                    gae = delta + 0.985 * 0.95 * nt * gae
                    adv[t_s] = gae
                ret = adv + buf_val

                n_ar = H * n_w
                f_sf = buf_sf.reshape(n_ar, U_MAX, SELF_FEAT_V7_DIM)
                f_et = buf_et.reshape(n_ar, U_MAX, K_ENEMY, ENEMY_FEAT_V7_DIM)
                f_em = buf_em.reshape(n_ar, U_MAX, K_ENEMY)
                f_at = buf_at.reshape(n_ar, U_MAX, K_ALLY, ALLY_FEAT_V7_DIM)
                f_am = buf_am.reshape(n_ar, U_MAX, K_ALLY)
                f_bt = buf_bt.reshape(n_ar, U_MAX, K_BLDG_V7, BLDG_FEAT_V7_DIM)
                f_bm = buf_bm.reshape(n_ar, U_MAX, K_BLDG_V7)
                f_al = buf_al.reshape(n_ar, U_MAX)
                f_cmd = buf_cmd.reshape(n_ar, U_MAX)
                f_th = buf_th.reshape(n_ar, U_MAX)
                f_rad = buf_rad.reshape(n_ar, U_MAX)
                f_res = buf_res.reshape(n_ar, U_MAX, 2)
                f_lp = buf_lp.reshape(n_ar, U_MAX)
                f_adv = adv.reshape(n_ar, U_MAX)
                f_ret = ret.reshape(n_ar, U_MAX)

                al_f = f_al.float()
                cnt = al_f.sum().clamp(min=1.0)
                f_adv = (f_adv - (f_adv * al_f).sum() / cnt) / ((((f_adv - (f_adv * al_f).sum() / cnt) ** 2 * al_f).sum() / cnt).sqrt().clamp(min=1e-6))

                with torch.no_grad():
                    ref_lp, _, _ = ref_policy.evaluate_actions(f_sf, f_et, f_em, f_at, f_am, f_bt, f_bm, f_al, f_cmd, f_th, f_rad, f_res)

                policy.train()
                in_warm = upd <= int(args.critic_warmup)
                last_kl = 0.0
                for _ep in range(3):
                    perm = torch.randperm(n_ar, device=device)
                    for s0 in range(0, n_ar, 128):
                        mb = perm[s0 : s0 + 128]
                        new_lp, ent, vals = policy.evaluate_actions(
                            f_sf[mb], f_et[mb], f_em[mb], f_at[mb], f_am[mb], f_bt[mb], f_bm[mb],
                            f_al[mb], f_cmd[mb], f_th[mb], f_rad[mb], f_res[mb],
                        )
                        mf = f_al[mb].float()
                        ms = mf.sum().clamp(min=1.0)
                        v_loss = (((vals - f_ret[mb]) ** 2) * mf).sum() / ms
                        if in_warm:
                            loss = 0.5 * v_loss
                        else:
                            lr_t = (new_lp - f_lp[mb]).clamp(-5.0, 5.0)
                            ratio = torch.exp(lr_t)
                            with torch.no_grad():
                                last_kl = float((((ratio - 1.0) - lr_t) * mf).sum().item() / ms.item())
                            s1 = ratio * f_adv[mb]
                            s2 = ratio.clamp(0.85, 1.15) * f_adv[mb]
                            p_loss = -(torch.min(s1, s2) * mf).sum() / ms
                            e_loss = (ent * mf).sum() / ms
                            kl_ref = ((new_lp - ref_lp[mb]).pow(2) * mf).sum() / ms
                            loss = p_loss + 0.5 * v_loss - float(args.ent_coef) * e_loss + float(args.kl_ref_coef) * kl_ref
                        opt.zero_grad(set_to_none=True)
                        loss.backward()
                        nn.utils.clip_grad_norm_(policy.parameters(), 0.5)
                        opt.step()

                recent_k = ep_kills_hist[-20:] if ep_kills_hist else [0]
                recent_e = ep_exp_hist[-20:] if ep_exp_hist else [0]
                recent_l = ep_len_hist[-20:] if ep_len_hist else [0]
                recent_d = ep_died_hist[-20:] if ep_died_hist else [0]
                mk = float(np.mean(recent_k))
                me = float(np.mean(recent_e))
                ml = float(np.mean(recent_l))
                md = float(np.mean(recent_d))
                # Action mix diagnostics on live batch
                al_mask_np = f_al.cpu().numpy()
                cmd_np_all = f_cmd.cpu().numpy()[al_mask_np]
                n_act_tot = max(1, int(cmd_np_all.size))
                p_stp = 100.0 * float(((cmd_np_all == CMD_STOP) | (cmd_np_all == CMD_SET_NEAREST) | (cmd_np_all == CMD_SET_STRONGEST)).sum()) / n_act_tot
                p_mv = 100.0 * float((cmd_np_all == CMD_MOVE_TO).sum()) / n_act_tot
                p_ak = 100.0 * float((cmd_np_all == CMD_ATTACK_MOVE).sum()) / n_act_tot
                p_fc = 100.0 * float((cmd_np_all >= CMD_FOCUS_ENEMY_0).sum()) / n_act_tot
                sc = mk * 1.2 + me * 0.02 - md * 18.0
                star = ""
                if (not in_warm) and len(ep_kills_hist) >= 4 and sc > best_score:
                    best_score = sc
                    torch.save(policy.state_dict(), run_dir / "tab_micro_v7_best.pt")
                    star = "*"
                row_h = {
                    "upd": upd,
                    "elapsed_s": round(time.time() - t0, 1),
                    "episodes": len(ep_kills_hist),
                    "mean_kills_20": round(mk, 2),
                    "mean_exp_20": round(me, 1),
                    "mean_len_20": round(ml, 1),
                    "fail_rate_20": round(md, 3),
                    "p_stp": round(p_stp, 1),
                    "p_mv": round(p_mv, 1),
                    "p_ak": round(p_ak, 1),
                    "p_fc": round(p_fc, 1),
                    "kl": round(last_kl, 4),
                    "score": round(sc, 2),
                }
                history.append(row_h)
                print(
                    f"[RealTAB-PPO {upd:3d}/{args.updates}] ({row_h['elapsed_s']:5.1f}s) eps={row_h['episodes']:3d} "
                    f"kills20={mk:5.1f} exp20={me:5.0f} len20={ml:5.1f} fail20={md*100:4.1f}% "
                    f"act[stp={p_stp:4.1f}% mv={p_mv:4.1f}% ak={p_ak:4.1f}% fc={p_fc:4.1f}%] kl={last_kl:.3f} sc={sc:6.2f}{star}",
                    flush=True,
                )

        if (run_dir / "tab_micro_v7_best.pt").exists():
            policy.load_state_dict(torch.load(run_dir / "tab_micro_v7_best.pt", map_location="cpu", weights_only=True))
        else:
            torch.save(policy.state_dict(), run_dir / "tab_micro_v7_best.pt")
        export_micro_v7_onnx(policy.eval(), onnx_out)
        (run_dir / "realtab_ppo_report.json").write_text(json.dumps({"history": history, "onnx": str(onnx_out)}, indent=2), encoding="utf-8")
        print(f"[RealTAB-PPO DONE] Exported -> {onnx_out} ({onnx_out.stat().st_size/1048576:.3f} MB)", flush=True)
    finally:
        for w in workers:
            w.stop()
        for f in SAVES_DIR.glob("_tabcoop_arena_*"):
            try:
                f.unlink()
            except Exception:
                pass


def main() -> None:
    p = argparse.ArgumentParser(description="Real-TAB R=35/45c Pruned Synchronized Micro Arena")
    p.add_argument("--mode", choices=["prepare-bench", "finetune"], required=True)
    p.add_argument("--radius", type=float, default=0.0, help="0 = per-map optimal (VO/DS=35c, FA/BR=45c)")
    p.add_argument("--num-maps", type=int, default=5)
    p.add_argument("--base-port", type=int, default=27951)
    p.add_argument("--step-ticks", type=int, default=12)
    p.add_argument("--bench-steps", type=int, default=100)
    p.add_argument("--force-regen", action="store_true")
    p.add_argument("--onnx", type=str, default="")
    p.add_argument("--init-checkpoint", type=str, default="")
    p.add_argument("--workers", type=int, default=4)
    p.add_argument("--updates", type=int, default=40)
    p.add_argument("--horizon", type=int, default=64)
    p.add_argument("--max-ep-steps", type=int, default=240)
    p.add_argument("--lr", type=float, default=5.0e-5)
    p.add_argument("--ent-coef", type=float, default=0.005)
    p.add_argument("--kl-ref-coef", type=float, default=0.04)
    p.add_argument("--critic-warmup", type=int, default=4)
    p.add_argument("--run-name", type=str, default="exp_micro_v8_10_realtab")
    p.add_argument("--onnx-out", type=str, default="")
    args = p.parse_args()
    if args.mode == "prepare-bench":
        cmd_prepare_bench(args)
    else:
        cmd_finetune(args)


if __name__ == "__main__":
    main()
