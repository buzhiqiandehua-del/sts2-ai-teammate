#!/usr/bin/env python3
"""Directive #5.187 — one-command headless AutoClimb batch launcher.

Launches Slay the Spire 2 with Godot's headless display driver (zero GPU window, dummy
audio), lets AiTeammate's in-process batch runtime climb N runs, tails
`%APPDATA%/SlayTheSpire2/logs/headless_runs.jsonl` in real time, prints a per-run table
plus an aggregate summary, and restarts the game if it crashes or has to be killed.

Stdlib only. Verified CLI (Directive #5.187 Task 1 live probe):
    SlayTheSpire2.exe --headless --rendering-driver dummy --audio-driver Dummy
`--headless` alone already selects the headless display + dummy renderer, but passing the
renderer explicitly keeps the batch immune to a future export preset change.

Usage:
    python scripts/headless_climb_runner.py --runs 5
    python scripts/headless_climb_runner.py --runs 1 --max-floors 5 --max-wall-sec 180
    python scripts/headless_climb_runner.py --runs 20 --timescale 12 --auto-train
"""

import argparse
import hashlib
import json
import os
import random
import re
import shutil
import subprocess
import sys
import tempfile
import time

DEFAULT_STS2_ROOT = r"F:\SteamLibrary\steamapps\common\Slay the Spire 2"
STEAM_APP_ID = "2868840"
HEADLESS_FLAGS = ["--headless", "--rendering-driver", "dummy", "--audio-driver", "Dummy"]
OFFICIAL_CHARACTERS = ("IRONCLAD", "SILENT", "DEFECT", "NECROBINDER", "REGENT", "FOOL")
MAX_TASK_RETRIES = 2

MAX_LOG_READ_BYTES = 4 * 1024 * 1024
MAX_LOG_LINES_PER_POLL = 400

WIN = "win"
LOSE = "lose"
STALL = "stall"
FLOORCAP = "floorcap"


# --------------------------------------------------------------------------- paths


def resolve_sts2_root(explicit):
    if explicit:
        return explicit
    env = os.environ.get("STS2_ROOT")
    if env:
        return env
    return DEFAULT_STS2_ROOT


def resolve_summary_path(explicit):
    if explicit:
        return explicit
    env = os.environ.get("AITEAMMATE_SUMMARY_PATH")
    if env:
        return env
    appdata = os.environ.get("APPDATA") or os.path.expanduser("~")
    return os.path.join(appdata, "SlayTheSpire2", "logs", "headless_runs.jsonl")


def resolve_snapshot_dir(explicit):
    if explicit:
        return explicit
    env = os.environ.get("AITEAMMATE_ACT2_SNAPSHOT_DIR")
    if env:
        return env
    appdata = os.environ.get("APPDATA") or os.path.expanduser("~")
    return os.path.join(appdata, "SlayTheSpire2", "logs", "Act2Snapshots")


def resolve_act1_boss_snapshot_dir(explicit):
    if explicit:
        return explicit
    env = os.environ.get("AITEAMMATE_ACT1_BOSS_SNAPSHOT_DIR")
    if env:
        return env
    appdata = os.environ.get("APPDATA") or os.path.expanduser("~")
    return os.path.join(appdata, "SlayTheSpire2", "logs", "Act1BossSnapshots")


def resolve_act2_boss_snapshot_dir(explicit):
    if explicit:
        return explicit
    env = os.environ.get("AITEAMMATE_ACT2_BOSS_SNAPSHOT_DIR")
    if env:
        return env
    appdata = os.environ.get("APPDATA") or os.path.expanduser("~")
    return os.path.join(appdata, "SlayTheSpire2", "logs", "Act2BossSnapshots")


def resolve_act3_snapshot_dir(explicit):
    if explicit:
        return explicit
    env = os.environ.get("AITEAMMATE_ACT3_SNAPSHOT_DIR")
    if env:
        return env
    appdata = os.environ.get("APPDATA") or os.path.expanduser("~")
    return os.path.join(appdata, "SlayTheSpire2", "logs", "Act3Snapshots")


def _has_valid_snapshot_save(snap_path):
    if not os.path.isdir(snap_path):
        return False
    mp = os.path.join(snap_path, "current_run_mp.save")
    if os.path.isfile(mp) and os.path.getsize(mp) > 0:
        return True
    try:
        entries = os.listdir(snap_path)
        for fn in entries:
            fp = os.path.join(snap_path, fn)
            if os.path.isfile(fp) and os.path.getsize(fp) > 0:
                return False  # missing current_run_mp.save
    except OSError:
        pass
    print(f"[runner] WARN: skipping empty/invalid snapshot dir: {snap_path}")
    return False


def _detect_snapshot_party_size(snap_path, parsed_save=None):
    """Return party size from current_run_mp.save or .json metadata, or None if unavailable."""
    candidates = []
    if isinstance(parsed_save, dict):
        candidates.append(parsed_save)
    try:
        for fn in sorted(os.listdir(snap_path)):
            if fn.endswith(".json") or fn == "current_run_mp.save":
                if fn == "current_run_mp.save" and isinstance(parsed_save, dict):
                    continue
                fp = os.path.join(snap_path, fn)
                if not os.path.isfile(fp) or os.path.getsize(fp) <= 0:
                    continue
                try:
                    with open(fp, "r", encoding="utf-8", errors="replace") as fh:
                        obj = json.loads(fh.read())
                    if isinstance(obj, dict):
                        candidates.append(obj)
                except Exception:
                    pass
    except OSError:
        pass
    for obj in candidates:
        players = obj.get("players")
        if isinstance(players, list) and len(players) > 0:
            return len(players)
        ps = obj.get("party_size")
        if ps is not None:
            try:
                ps_int = int(ps)
                if ps_int > 0:
                    return ps_int
            except (TypeError, ValueError):
                pass
    return None


def list_act2_boss_snapshots(snapshot_dir, party_size=None):
    exact_act2 = []
    skipped_party = 0
    if not snapshot_dir or not os.path.isdir(snapshot_dir):
        return exact_act2
    for name in sorted(os.listdir(snapshot_dir)):
        if not name.startswith("snap-"):
            continue
        p = os.path.join(snapshot_dir, name)
        if not _has_valid_snapshot_save(p):
            continue
        mp = os.path.join(p, "current_run_mp.save")
        try:
            with open(mp, "r", encoding="utf-8", errors="replace") as fh:
                data = json.loads(fh.read())
            if int(data.get("current_act_index", -1)) == 1:
                if party_size is not None:
                    det_ps = _detect_snapshot_party_size(p, data)
                    if det_ps is not None and det_ps != int(party_size):
                        skipped_party += 1
                        continue
                exact_act2.append(p)
        except Exception:
            pass
    if party_size is not None:
        print(f"[runner] Act2BossSnapshots: {len(exact_act2)} matched party_size={party_size} (skipped {skipped_party} mismatched)")
    return exact_act2


def list_act3_snapshots(snapshot_dir, party_size=None):
    act3 = []
    skipped_party = 0
    if not snapshot_dir or not os.path.isdir(snapshot_dir):
        return act3
    for name in sorted(os.listdir(snapshot_dir)):
        if not name.startswith("snap-"):
            continue
        p = os.path.join(snapshot_dir, name)
        if not _has_valid_snapshot_save(p):
            continue
        mp = os.path.join(p, "current_run_mp.save")
        try:
            with open(mp, "r", encoding="utf-8", errors="replace") as fh:
                data = json.loads(fh.read())
            if int(data.get("current_act_index", -1)) >= 2:
                if party_size is not None:
                    det_ps = _detect_snapshot_party_size(p, data)
                    if det_ps is not None and det_ps != int(party_size):
                        skipped_party += 1
                        continue
                act3.append(p)
        except Exception:
            pass
    if party_size is not None:
        print(f"[runner] Act3Snapshots: {len(act3)} matched party_size={party_size} (skipped {skipped_party} mismatched)")
    return act3


def list_act1_boss_snapshots(snapshot_dir, party_size=None):
    true_act1 = []
    fallback = []
    skipped_party = 0
    if not snapshot_dir or not os.path.isdir(snapshot_dir):
        return fallback
    for name in sorted(os.listdir(snapshot_dir)):
        if not name.startswith("snap-"):
            continue
        p = os.path.join(snapshot_dir, name)
        if not _has_valid_snapshot_save(p):
            continue
        mp = os.path.join(p, "current_run_mp.save")
        data = None
        try:
            with open(mp, "r", encoding="utf-8", errors="replace") as fh:
                txt = fh.read()
            data = json.loads(txt)
        except Exception:
            data = None
        if party_size is not None:
            det_ps = _detect_snapshot_party_size(p, data)
            if det_ps is not None and det_ps != int(party_size):
                skipped_party += 1
                continue
        fallback.append(p)
        if isinstance(data, dict) and int(data.get("current_act_index", -1)) == 0:
            true_act1.append(p)
    result = true_act1 if true_act1 else fallback
    if party_size is not None:
        print(f"[runner] Act1BossSnapshots: {len(result)} matched party_size={party_size} (skipped {skipped_party} mismatched)")
    return result


def list_act2_snapshots(snapshot_dir, party_size=None):
    true_act2 = []
    fallback = []
    skipped_party = 0
    if not snapshot_dir or not os.path.isdir(snapshot_dir):
        return fallback
    for name in sorted(os.listdir(snapshot_dir)):
        if not name.startswith("snap-"):
            continue
        p = os.path.join(snapshot_dir, name)
        if not _has_valid_snapshot_save(p):
            continue
        mp = os.path.join(p, "current_run_mp.save")
        data = None
        try:
            with open(mp, "r", encoding="utf-8", errors="replace") as fh:
                txt = fh.read()
            data = json.loads(txt)
        except Exception:
            data = None
        if party_size is not None:
            det_ps = _detect_snapshot_party_size(p, data)
            if det_ps is not None and det_ps != int(party_size):
                skipped_party += 1
                continue
        fallback.append(p)
        if isinstance(data, dict) and int(data.get("current_act_index", 0)) >= 1:
            true_act2.append(p)
    result = true_act2 if true_act2 else fallback
    if party_size is not None:
        print(f"[runner] Act2Snapshots: {len(result)} matched party_size={party_size} (skipped {skipped_party} mismatched)")
    return result


def find_active_saves_dir(appdata_root=None):
    appdata = appdata_root or os.environ.get("APPDATA") or os.path.expanduser("~")
    steam_root = os.path.join(appdata, "SlayTheSpire2", "steam")
    if not os.path.isdir(steam_root):
        return None
    for uid in os.listdir(steam_root):
        cand = os.path.join(steam_root, uid, "modded", "profile1", "saves")
        if os.path.isdir(cand):
            return cand
    return None


def backup_save_files(saves_dir, backup_dir):
    os.makedirs(backup_dir, exist_ok=True)
    saved = []
    for fname in ("current_run_mp.save", "current_run_mp.save.backup"):
        src = os.path.join(saves_dir, fname)
        if os.path.isfile(src):
            shutil.copy2(src, os.path.join(backup_dir, fname))
            saved.append(fname)
    return saved


def restore_save_files(saves_dir, backup_dir):
    if not saves_dir or not backup_dir:
        return
    for fname in ("current_run_mp.save", "current_run_mp.save.backup"):
        dst = os.path.join(saves_dir, fname)
        bak = os.path.join(backup_dir, fname)
        if os.path.isfile(bak):
            shutil.copy2(bak, dst)
        elif os.path.isfile(dst):
            try:
                os.remove(dst)
            except OSError:
                pass


def perturb_save_rng(save_path, salt=1):
    try:
        with open(save_path, "r", encoding="utf-8", errors="replace") as fh:
            data = json.load(fh)
        u_salt = max(1, abs(int(salt)))

        def _perturb_rngs_dict(rngs, block_idx):
            if not isinstance(rngs, dict):
                return False
            touched = False
            field_idx = 0
            for _, stream in sorted(rngs.items()):
                if not isinstance(stream, dict):
                    continue
                field_idx += 1
                if "counter" in stream and isinstance(stream["counter"], int):
                    stream["counter"] = abs(
                        stream["counter"] + (u_salt % 997) + block_idx * 37 + field_idx * 13 + 1
                    )
                    touched = True
                for key in ("s0", "s1"):
                    if key in stream and isinstance(stream[key], int):
                        field_idx += 1
                        mix = (
                            ((u_salt + block_idx * 17) * 6364136223846793005)
                            ^ ((field_idx + block_idx * 101) * 2654435761)
                        ) & 0xFFFFFFFFFFFFFFFF
                        nv = (stream[key] + mix) & 0xFFFFFFFFFFFFFFFF
                        stream[key] = 1 if nv == 0 else nv
                        touched = True
            return touched

        blocks_perturbed = 0
        top_rngs = (data.get("rng") or {}).get("rngs")
        if _perturb_rngs_dict(top_rngs, 1):
            blocks_perturbed += 1

        players = data.get("players")
        if isinstance(players, list):
            for idx, player in enumerate(players, start=2):
                if not isinstance(player, dict):
                    continue
                p_rngs = (player.get("rng") or {}).get("rngs")
                if _perturb_rngs_dict(p_rngs, idx):
                    blocks_perturbed += 1

        if blocks_perturbed <= 0:
            return False
        with open(save_path, "w", encoding="utf-8") as fh:
            json.dump(data, fh, ensure_ascii=False, separators=(",", ":"))
        return True
    except Exception:
        return False


def normalize_save_for_local_duo(save_path):
    """Remap Steam net_ids/platform_type on an injected save copy to local 1..K / none.

    Source snapshot files stay untouched; only the injected copy at save_path is rewritten.
    """
    try:
        with open(save_path, "r", encoding="utf-8", errors="replace") as fh:
            raw = fh.read()
        data = json.loads(raw)
        players = data.get("players")
        if not isinstance(players, list) or not players:
            return False
        plat = str(data.get("platform_type") or "")
        need_remap = plat.lower() == "steam"
        id_map = {}
        for idx, p in enumerate(players, start=1):
            if not isinstance(p, dict):
                continue
            old_id = p.get("net_id")
            if isinstance(old_id, int) and (old_id > 16 or old_id != idx):
                need_remap = True
                id_map[old_id] = idx
        if not need_remap:
            return False

        updated = raw
        for old_id, new_id in sorted(id_map.items(), key=lambda kv: len(str(kv[0])), reverse=True):
            if old_id > 16:
                updated = re.sub(r"(?<!\d){0}(?!\d)".format(old_id), str(new_id), updated)

        norm_data = json.loads(updated)
        if str(norm_data.get("platform_type") or "").lower() == "steam":
            norm_data["platform_type"] = "none"
        norm_players = norm_data.get("players")
        if isinstance(norm_players, list):
            for idx, p in enumerate(norm_players, start=1):
                if isinstance(p, dict):
                    p["net_id"] = idx
        with open(save_path, "w", encoding="utf-8") as fh:
            json.dump(norm_data, fh, ensure_ascii=False, separators=(",", ":"))
        return True
    except Exception:
        return False


def inject_snapshot(snapshot_dir, saves_dir, salt=None, worker_id=None):
    if salt is None:
        salt = int(time.time() * 1000) & 0x7FFFFFFF
    wid = str(worker_id).strip() if worker_id else ""
    save_name = "current_run_mp_{0}.save".format(wid) if wid else "current_run_mp.save"
    src = os.path.join(snapshot_dir, "current_run_mp.save")
    dst = os.path.join(saves_dir, save_name)
    shutil.copy2(src, dst)
    normalize_save_for_local_duo(dst)
    perturb_save_rng(dst, salt)
    bak_src = os.path.join(snapshot_dir, "current_run_mp.save.backup")
    bak_dst = dst + ".backup"
    if os.path.isfile(bak_src):
        shutil.copy2(bak_src, bak_dst)
        normalize_save_for_local_duo(bak_dst)
        perturb_save_rng(bak_dst, salt)
    elif os.path.isfile(bak_dst):
        try:
            os.remove(bak_dst)
        except OSError:
            pass


def count_lines(path):
    """Line count of a file, tolerant of a missing file."""
    try:
        with open(path, "rb") as fh:
            return sum(1 for _ in fh)
    except OSError:
        return 0


# --------------------------------------------------------------------------- tailing


class JsonlTailer(object):
    """Incremental reader for an append-only JSONL file (no external deps)."""

    def __init__(self, path, skip_lines=0):
        self.path = path
        self._offset = 0
        self._buf = b""
        self._skip = skip_lines
        self._seen = 0

    def poll(self):
        """Return the list of newly completed records since the last poll."""
        out = []
        try:
            size = os.path.getsize(self.path)
        except OSError:
            return out
        if size < self._offset:  # truncated / recreated
            self._offset = 0
            self._buf = b""
        if size == self._offset:
            return out
        try:
            with open(self.path, "rb") as fh:
                fh.seek(self._offset)
                chunk = fh.read(size - self._offset)
                self._offset = size
        except OSError:
            return out
        self._buf += chunk
        while b"\n" in self._buf:
            raw, self._buf = self._buf.split(b"\n", 1)
            line = raw.decode("utf-8-sig", "replace").strip()
            if not line:
                continue
            self._seen += 1
            if self._seen <= self._skip:
                continue
            try:
                out.append(json.loads(line))
            except ValueError:
                continue
        return out


class TextTailer(object):
    """Incremental reader for the game's stdout log (bytes -> utf-8, lossy)."""

    def __init__(self, path):
        self.path = path
        self._offset = 0
        self._buf = b""

    def poll(self):
        out = []
        try:
            size = os.path.getsize(self.path)
        except OSError:
            return out
        if size < self._offset:
            self._offset = 0
            self._buf = b""
        if size == self._offset:
            return out
        backlog = size - self._offset
        # A runaway engine log (e.g. a per-frame VFX error) can grow tens of MB per second.
        # Dropping the backlog keeps this reader bounded: we jump to the tail and only keep
        # what is still readable, rather than materialising millions of lines.
        if backlog > MAX_LOG_READ_BYTES:
            self._offset = size - MAX_LOG_READ_BYTES
            self._buf = b""
        try:
            with open(self.path, "rb") as fh:
                fh.seek(self._offset)
                chunk = fh.read(size - self._offset)
                self._offset = size
        except OSError:
            return out
        self._buf += chunk
        while b"\n" in self._buf:
            raw, self._buf = self._buf.split(b"\n", 1)
            out.append(raw.decode("utf-8", "replace").rstrip())
            if len(out) >= MAX_LOG_LINES_PER_POLL:
                # Stop draining this poll; the remainder stays in _buf for the next one.
                break
        return out


class RunClock(object):
    """Per-run wall clock + inter-run patience bookkeeping.

    #5.188 Task 1: ``--max-wall-sec`` must bound a SINGLE run, never the whole process.
    The previous version only armed the clock on the very first ``run_start`` line of the
    process, so a batch of 600s runs was killed at the 600s mark no matter how healthy every
    individual run was. Re-arming on every ``run_start idx=`` line and on every completed
    record keeps run #4 from inheriting the runtime of runs #1-#3.
    """

    def __init__(self, max_wall_sec, startup_patience):
        self.max_wall_sec = float(resolve_max_wall_sec(2, None) if max_wall_sec is None else max_wall_sec)
        self.startup_patience = float(startup_patience if startup_patience is not None else 120.0)
        self.run_started_at = None
        self.idle_since = None
        self.runs_started = 0

    def on_run_start(self, now):
        self.run_started_at = now
        self.idle_since = None
        self.runs_started += 1

    def on_run_record(self, now):
        # A completed record closes the run that was in flight; the next run_start re-arms.
        self.run_started_at = None
        self.idle_since = now

    def arm_idle(self, now):
        if self.idle_since is None:
            self.idle_since = now

    def run_elapsed(self, now):
        if self.run_started_at is None:
            return 0.0
        return max(0.0, now - self.run_started_at)

    def idle_elapsed(self, now):
        if self.idle_since is None:
            return 0.0
        return max(0.0, now - self.idle_since)

    def wall_exceeded(self, now):
        return self.run_started_at is not None and self.run_elapsed(now) >= self.max_wall_sec

    def idle_exceeded(self, now):
        return self.idle_since is not None and self.idle_elapsed(now) >= self.startup_patience


# --------------------------------------------------------------------------- reporting


def format_run_line(rec):
    chars = [rec.get("p1_char", "?"), rec.get("p2_char", "?")]
    if rec.get("p3_char"):
        chars.append(rec.get("p3_char"))
    if rec.get("p4_char"):
        chars.append(rec.get("p4_char"))
    roster = "/".join(str(c) for c in chars)
    seed_part = " seed={0}".format(rec["seed"]) if rec.get("seed") is not None else ""
    return "[run {idx}] {roster}{seed_part} result={res} act={act} floor={floor} battles={b} hp/battle={hp:.1f} {dur:.1f}s".format(
        idx=rec.get("run_idx", "?"),
        roster=roster,
        seed_part=seed_part,
        res=rec.get("result", "?"),
        act=rec.get("act", 0),
        floor=rec.get("floor", 0),
        b=rec.get("battles", 0),
        hp=float(rec.get("avg_hp_loss", 0.0) or 0.0),
        dur=float(rec.get("duration_sec", 0.0) or 0.0),
    )


def summarize(records, elapsed_sec):
    n = len(records)
    if n == 0:
        return {
            "runs": 0,
            "wins": 0,
            "losses": 0,
            "stalls": 0,
            "caps": 0,
            "win_rate": 0.0,
            "avg_act": 0.0,
            "avg_floor": 0.0,
            "avg_hp_loss": 0.0,
            "runs_per_hour": 0.0,
            "floors_per_min": 0.0,
            "total_floor": 0,
        }
    wins = sum(1 for r in records if r.get("result") == WIN)
    losses = sum(1 for r in records if r.get("result") == LOSE)
    stalls = sum(1 for r in records if r.get("result") == STALL)
    caps = sum(1 for r in records if r.get("result") == FLOORCAP)
    total_floor = sum(int(r.get("floor", 0) or 0) for r in records)
    hours = elapsed_sec / 3600.0 if elapsed_sec > 0 else 0.0
    minutes = elapsed_sec / 60.0 if elapsed_sec > 0 else 0.0
    return {
        "runs": n,
        "wins": wins,
        "losses": losses,
        "stalls": stalls,
        "caps": caps,
        "win_rate": (100.0 * wins / n),
        "avg_act": sum(int(r.get("act", 0) or 0) for r in records) / float(n),
        "avg_floor": total_floor / float(n),
        "avg_hp_loss": sum(float(r.get("avg_hp_loss", 0.0) or 0.0) for r in records) / float(n),
        "runs_per_hour": (n / hours) if hours > 0 else 0.0,
        "floors_per_min": (total_floor / minutes) if minutes > 0 else 0.0,
        "total_floor": total_floor,
    }


def print_summary(summary, elapsed_sec):
    print("")
    print("=" * 68)
    print("HEADLESS BATCH SUMMARY")
    print("-" * 68)
    print("  runs completed      : {0}".format(summary["runs"]))
    print("  win / lose          : {0} / {1}".format(summary["wins"], summary["losses"]))
    print("  win rate            : {0:.1f}%".format(summary["win_rate"]))
    print("  stalls              : {0}".format(summary["stalls"]))
    if summary["caps"]:
        print("  floor-cap endings   : {0} (smoke test)".format(summary["caps"]))
    act_display = (summary["avg_act"] + 1.0) if summary["runs"] > 0 else 0.0
    print("  avg act reached     : {0:.2f} (1-based; JSONL stores the 0-based act index)".format(act_display))
    print("  avg floor reached   : {0:.2f}".format(summary["avg_floor"]))
    print("  total floors        : {0}".format(summary["total_floor"]))
    print("  avg HP loss / battle: {0:.1f}".format(summary["avg_hp_loss"]))
    print("  runs / hour         : {0:.2f}".format(summary["runs_per_hour"]))
    print("  floors / minute     : {0:.2f}".format(summary["floors_per_min"]))
    print("  elapsed             : {0:.1f}s".format(elapsed_sec))
    print("=" * 68)


# --------------------------------------------------------------------------- process


def clamp_workers(n):
    try:
        v = int(n)
    except Exception:
        v = 1
    if v < 1:
        return 1
    if v > 8:
        return 8
    return v


def append_jsonl_record(summary_path, rec):
    """Single-writer UTF-8 (no BOM) append of one JSONL record."""
    d = os.path.dirname(summary_path)
    if d:
        os.makedirs(d, exist_ok=True)
    line = json.dumps(rec, ensure_ascii=False, separators=(",", ":"))
    with open(summary_path, "a", encoding="utf-8") as fh:
        fh.write(line + "\n")
    return line


def prepare_worker_appdata(real_appdata, worker_appdata_root):
    """Seed an isolated per-worker AppData\\SlayTheSpire2 directory without copying current_run saves.

    Returns (worker_appdata_root, worker_saves_dir_or_None).
    """
    sts2_dst = os.path.join(worker_appdata_root, "SlayTheSpire2")
    os.makedirs(sts2_dst, exist_ok=True)
    sts2_src = os.path.join(real_appdata, "SlayTheSpire2") if real_appdata else ""
    if not sts2_src or not os.path.isdir(sts2_src):
        return worker_appdata_root, None

    default_src = os.path.join(sts2_src, "default")
    if os.path.isdir(default_src):
        shutil.copytree(default_src, os.path.join(sts2_dst, "default"), dirs_exist_ok=True)

    worker_saves_dir = None
    steam_src = os.path.join(sts2_src, "steam")
    if os.path.isdir(steam_src):
        for uid in sorted(os.listdir(steam_src)):
            uid_src = os.path.join(steam_src, uid)
            if not os.path.isdir(uid_src):
                continue
            uid_dst = os.path.join(sts2_dst, "steam", uid)
            for fname in os.listdir(uid_src):
                f_src = os.path.join(uid_src, fname)
                if os.path.isfile(f_src):
                    os.makedirs(uid_dst, exist_ok=True)
                    shutil.copy2(f_src, os.path.join(uid_dst, fname))
            p1_src = os.path.join(uid_src, "modded", "profile1")
            if not os.path.isdir(p1_src):
                continue
            p1_dst = os.path.join(sts2_dst, "steam", uid, "modded", "profile1")
            os.makedirs(p1_dst, exist_ok=True)
            for item in os.listdir(p1_src):
                s_item = os.path.join(p1_src, item)
                d_item = os.path.join(p1_dst, item)
                if item == "saves":
                    os.makedirs(d_item, exist_ok=True)
                    if os.path.isdir(s_item):
                        for sf in os.listdir(s_item):
                            if sf.startswith("current_run") or sf == "history":
                                continue
                            ss = os.path.join(s_item, sf)
                            if os.path.isfile(ss):
                                shutil.copy2(ss, os.path.join(d_item, sf))
                    if worker_saves_dir is None:
                        worker_saves_dir = d_item
                elif os.path.isfile(s_item):
                    shutil.copy2(s_item, d_item)
                elif os.path.isdir(s_item):
                    shutil.copytree(s_item, d_item, dirs_exist_ok=True)
            if worker_saves_dir is None:
                cand_saves = os.path.join(p1_dst, "saves")
                os.makedirs(cand_saves, exist_ok=True)
                worker_saves_dir = cand_saves
    return worker_appdata_root, worker_saves_dir


def cleanup_worker_saves(saves_dir, worker_ids):
    """Remove only per-worker suffixed save files; never touch unsuffixed player saves."""
    if not saves_dir or not os.path.isdir(saves_dir):
        return
    for wid in (worker_ids or ()):
        w = str(wid).strip() if wid else ""
        if not w:
            continue
        for fname in (
            "current_run_mp_{0}.save".format(w),
            "current_run_mp_{0}.save.backup".format(w),
            "current_run_{0}.save".format(w),
            "current_run_{0}.save.backup".format(w),
        ):
            fp = os.path.join(saves_dir, fname)
            if os.path.isfile(fp):
                try:
                    os.remove(fp)
                except OSError:
                    pass


def cleanup_worker_artifacts(workers_root, worker_summary_paths):
    """Best-effort cleanup of per-worker temp AppData roots and temp worker JSONL files."""
    if workers_root:
        shutil.rmtree(workers_root, ignore_errors=True)
    for sp in (worker_summary_paths or ()):
        if sp and os.path.isfile(sp):
            try:
                os.remove(sp)
            except OSError:
                pass


def build_env(args, max_runs, summary_path):
    env = dict(os.environ)
    env["SteamAppId"] = STEAM_APP_ID
    env["SteamGameId"] = STEAM_APP_ID
    env["AITEAMMATE_HEADLESS"] = "1"
    env["AITEAMMATE_DUAL_AI_AUTOCLIMB"] = "1"
    env["AITEAMMATE_FAST_CLIMB"] = "1"
    env["AITEAMMATE_MAX_RUNS"] = str(max_runs)
    env["AITEAMMATE_TIMESCALE"] = "{0}".format(args.timescale)
    env["AITEAMMATE_STALL_TIMEOUT_SEC"] = "{0}".format(args.stall_timeout)
    env["AITEAMMATE_SUMMARY_PATH"] = summary_path
    if getattr(args, "max_floors", 0) and args.max_floors > 0:
        env["AITEAMMATE_MAX_FLOORS"] = str(args.max_floors)
    else:
        env.pop("AITEAMMATE_MAX_FLOORS", None)
    max_battles = int(getattr(args, "max_battles", 0) or 0)
    if max_battles > 0:
        env["AITEAMMATE_MAX_BATTLES"] = str(max_battles)
    else:
        env.pop("AITEAMMATE_MAX_BATTLES", None)
    for key, val in (
        ("AITEAMMATE_P1_CHAR", getattr(args, "p1", None)),
        ("AITEAMMATE_P2_CHAR", getattr(args, "p2", None)),
        ("AITEAMMATE_P3_CHAR", getattr(args, "p3", None)),
        ("AITEAMMATE_P4_CHAR", getattr(args, "p4", None)),
    ):
        if val and str(val).upper() != "RANDOM":
            env[key] = str(val)
        else:
            env.pop(key, None)
    party_size = getattr(args, "party_size", None)
    if party_size in (2, 3, 4):
        env["AITEAMMATE_PARTY_SIZE"] = str(party_size)
    else:
        env.pop("AITEAMMATE_PARTY_SIZE", None)
    if getattr(args, "act2_curriculum", False):
        env["AITEAMMATE_ACT2_CURRICULUM"] = "1"
        env["AITEAMMATE_ACT2_SNAPSHOT_DIR"] = resolve_snapshot_dir(getattr(args, "snapshot_dir", None))
    else:
        env.pop("AITEAMMATE_ACT2_CURRICULUM", None)
        env.pop("AITEAMMATE_ACT2_SNAPSHOT_DIR", None)
    if getattr(args, "act1_boss_curriculum", False):
        env["AITEAMMATE_ACT1_BOSS_CURRICULUM"] = "1"
        env["AITEAMMATE_ACT1_BOSS_SNAPSHOT_DIR"] = resolve_act1_boss_snapshot_dir(getattr(args, "act1_boss_snapshot_dir", None))
    else:
        env.pop("AITEAMMATE_ACT1_BOSS_CURRICULUM", None)
        env.pop("AITEAMMATE_ACT1_BOSS_SNAPSHOT_DIR", None)
    if getattr(args, "act2_boss_curriculum", False):
        env["AITEAMMATE_ACT2_BOSS_CURRICULUM"] = "1"
        env["AITEAMMATE_ACT2_BOSS_SNAPSHOT_DIR"] = resolve_act2_boss_snapshot_dir(getattr(args, "act2_boss_snapshot_dir", None))
    else:
        env.pop("AITEAMMATE_ACT2_BOSS_CURRICULUM", None)
        env.pop("AITEAMMATE_ACT2_BOSS_SNAPSHOT_DIR", None)
    if getattr(args, "act3_curriculum", False):
        env["AITEAMMATE_ACT3_CURRICULUM"] = "1"
        env["AITEAMMATE_ACT3_SNAPSHOT_DIR"] = resolve_act3_snapshot_dir(getattr(args, "act3_snapshot_dir", None))
    else:
        env.pop("AITEAMMATE_ACT3_CURRICULUM", None)
        env.pop("AITEAMMATE_ACT3_SNAPSHOT_DIR", None)
    draft_mode = getattr(args, "draft_mode", None)
    if draft_mode in ("legacy", "neural"):
        env["AITEAMMATE_DRAFT_MODE"] = draft_mode
    else:
        env["AITEAMMATE_DRAFT_MODE"] = "neural"
    macro_backend = getattr(args, "macro_backend", None)
    if macro_backend in ("alphadefect", "neural", "legacy"):
        env["AITEAMMATE_MACRO_BACKEND"] = macro_backend
    else:
        env["AITEAMMATE_MACRO_BACKEND"] = "alphadefect"
    brain = getattr(args, "brain", None)
    if brain:
        env["AITEAMMATE_BRAIN"] = str(brain)
    elif os.environ.get("AITEAMMATE_BRAIN"):
        env["AITEAMMATE_BRAIN"] = os.environ["AITEAMMATE_BRAIN"]
    seed_base = getattr(args, "seed_base", None)
    if seed_base is not None:
        env["AITEAMMATE_SEED_BASE"] = str(int(seed_base))
    else:
        env.pop("AITEAMMATE_SEED_BASE", None)
    pinned_snap = getattr(args, "pinned_snapshot_dir", None)
    if pinned_snap:
        env["AITEAMMATE_PINNED_SNAPSHOT_DIR"] = str(pinned_snap)
        snap_id = getattr(args, "snapshot_id", None) or os.path.basename(str(pinned_snap).rstrip("/\\"))
        env["AITEAMMATE_SNAPSHOT_ID"] = str(snap_id)
    else:
        env.pop("AITEAMMATE_PINNED_SNAPSHOT_DIR", None)
        env.pop("AITEAMMATE_SNAPSHOT_ID", None)
    snap_salt = getattr(args, "snapshot_salt", None)
    if snap_salt is not None:
        env["AITEAMMATE_SNAPSHOT_SEED"] = str(int(snap_salt))
    else:
        env.pop("AITEAMMATE_SNAPSHOT_SEED", None)
    return env


def build_worker_env(args, max_runs, summary_path, worker_id=None, real_appdata=None,
                     worker_appdata=None, worker_saves_dir=None):
    env = build_env(args, max_runs, summary_path)
    if worker_id:
        env["AITEAMMATE_WORKER_ID"] = worker_id
    else:
        env.pop("AITEAMMATE_WORKER_ID", None)
    if real_appdata:
        logs_root = os.path.join(real_appdata, "SlayTheSpire2", "logs")
        if "AITEAMMATE_BATTLE_TRACE_DIR" not in os.environ:
            env["AITEAMMATE_BATTLE_TRACE_DIR"] = os.path.join(logs_root, "BattleTraces")
        if "AITEAMMATE_MACRO_TRACE_DIR" not in os.environ:
            env["AITEAMMATE_MACRO_TRACE_DIR"] = os.path.join(logs_root, "MacroTraces")
    if worker_appdata:
        env["APPDATA"] = worker_appdata
        env["AITEAMMATE_APPDATA_ISOLATED"] = "1"
    else:
        env.pop("AITEAMMATE_APPDATA_ISOLATED", None)
    if worker_saves_dir:
        env["AITEAMMATE_WORKER_SAVES_DIR"] = worker_saves_dir
    else:
        env.pop("AITEAMMATE_WORKER_SAVES_DIR", None)
    seed_base = getattr(args, "seed_base", None)
    has_pinned_task = (
        bool(getattr(args, "pinned_snapshot_dir", None))
        or bool(getattr(args, "snapshot_tasks", None))
        or bool(getattr(args, "run_tasks", None))
        or bool(getattr(args, "_pinned_task", False))
        or bool(getattr(args, "paired_roster", False))
        or bool(getattr(args, "roster_manifest", None))
    )
    if not has_pinned_task and seed_base is not None and worker_id and worker_id.startswith("w") and worker_id[1:].isdigit():
        slot_idx = max(0, int(worker_id[1:]) - 1)
        per_worker_stride = max(1, (int(getattr(args, "runs", 1)) + clamp_workers(getattr(args, "workers", 1)) - 1) // clamp_workers(getattr(args, "workers", 1)))
        env["AITEAMMATE_SEED_BASE"] = str(int(seed_base) + slot_idx * per_worker_stride)
    return env


def kill_process(proc, label):
    if proc is None or proc.poll() is not None:
        return
    print("[runner] killing {0} (pid={1})".format(label, proc.pid))
    try:
        proc.terminate()
    except Exception:
        pass
    try:
        proc.wait(timeout=10)
        return
    except Exception:
        pass
    try:
        proc.kill()
    except Exception:
        pass
    try:
        proc.wait(timeout=10)
    except Exception:
        pass


# --------------------------------------------------------------------------- paired roster & tasks


def derive_deterministic_lineup(seed, party_size, pool=None):
    """Deterministically sample `party_size` distinct characters for (seed, party_size)."""
    candidates = list(OFFICIAL_CHARACTERS if pool is None else pool)
    k = int(party_size)
    if k < 1 or k > len(candidates):
        raise ValueError("party_size={0} out of range for pool of size {1}".format(k, len(candidates)))
    digest = hashlib.sha256("sts2_paired_roster_v1:{0}:{1}".format(k, int(seed)).encode("utf-8")).digest()
    h = int.from_bytes(digest[:8], "big", signed=False)
    rng = random.Random(h)
    return rng.sample(candidates, k)


def build_paired_roster_tasks(args):
    """Build deterministic (seed, lineup) tasks for --paired-roster."""
    seed_base = getattr(args, "seed_base", None)
    if seed_base is None:
        raise ValueError("--paired-roster requires --seed-base")
    runs = int(getattr(args, "runs", 1))
    party_size = int(getattr(args, "party_size", 2) or 2)
    raw_slots = [
        getattr(args, "p1", "RANDOM"),
        getattr(args, "p2", "RANDOM"),
        getattr(args, "p3", "RANDOM"),
        getattr(args, "p4", "RANDOM"),
    ][:party_size]
    pinned = []
    for slot in raw_slots:
        val = str(slot).strip() if slot is not None else "RANDOM"
        if not val or val.upper() == "RANDOM":
            pinned.append(None)
        else:
            pinned.append(val.upper())

    all_random = all(c is None for c in pinned)
    tasks = []
    for k in range(runs):
        seed = int(seed_base) + k
        if all_random:
            lineup = derive_deterministic_lineup(seed, party_size)
        else:
            used = set(c for c in pinned if c is not None)
            remaining_pool = [c for c in OFFICIAL_CHARACTERS if c not in used]
            missing_idx = [i for i, c in enumerate(pinned) if c is None]
            lineup = list(pinned)
            if missing_idx:
                drawn = derive_deterministic_lineup(seed, len(missing_idx), pool=remaining_pool)
                for idx_pos, ch in zip(missing_idx, drawn):
                    lineup[idx_pos] = ch
        tasks.append({"pair_idx": k + 1, "seed": seed, "lineup": lineup})
    return tasks


def load_roster_manifest(manifest_path):
    """Load JSONL or JSON array manifest of (seed, lineup) tasks sorted by seed ascending and deduplicated."""
    with open(manifest_path, "r", encoding="utf-8-sig") as fh:
        raw_text = fh.read().strip()
    if not raw_text:
        return []
    if raw_text.startswith("["):
        entries = json.loads(raw_text)
        if not isinstance(entries, list):
            raise ValueError("JSON manifest must be a list of objects")
    else:
        entries = []
        for ln in raw_text.splitlines():
            s = ln.strip()
            if not s:
                continue
            entries.append(json.loads(s))

    by_seed = {}
    for entry in entries:
        if not isinstance(entry, dict):
            continue
        raw_seed = entry.get("seed")
        if raw_seed is None:
            continue
        try:
            seed = int(raw_seed)
        except (TypeError, ValueError):
            continue
        if seed in by_seed:
            continue
        lineup = None
        raw_lineup = entry.get("lineup")
        if isinstance(raw_lineup, (list, tuple)) and len(raw_lineup) > 0:
            cleaned = [str(c).strip().upper() for c in raw_lineup if c is not None and str(c).strip()]
            if cleaned:
                lineup = cleaned
        if not lineup:
            chars = []
            for key in ("p1_char", "p2_char", "p3_char", "p4_char"):
                v = entry.get(key)
                if v is not None and str(v).strip() and str(v).strip() != "?":
                    chars.append(str(v).strip().upper())
            if chars:
                lineup = chars
        if not lineup:
            continue
        by_seed[seed] = lineup

    tasks = []
    for pair_idx, seed in enumerate(sorted(by_seed.keys()), start=1):
        tasks.append({"pair_idx": pair_idx, "seed": seed, "lineup": list(by_seed[seed])})
    return tasks


def _resolve_run_tasks(args):
    """Resolve unified per-run task queue from run_tasks, snapshot_tasks, --paired-roster, or --roster-manifest."""
    existing = getattr(args, "run_tasks", None)
    if existing is not None:
        return list(existing), None
    snap_tasks = getattr(args, "snapshot_tasks", None)
    if snap_tasks:
        return list(snap_tasks), None

    paired = bool(getattr(args, "paired_roster", False))
    manifest_path = getattr(args, "roster_manifest", None)
    if paired and manifest_path:
        return None, "--paired-roster and --roster-manifest are mutually exclusive"
    if paired:
        if getattr(args, "seed_base", None) is None:
            return None, "--paired-roster requires --seed-base"
        return build_paired_roster_tasks(args), None
    if manifest_path:
        if not os.path.isfile(manifest_path):
            return None, "roster manifest not found: {0}".format(manifest_path)
        try:
            tasks = load_roster_manifest(manifest_path)
        except Exception as exc:
            return None, "failed to load roster manifest {0}: {1}".format(manifest_path, exc)
        if not tasks:
            return None, "roster manifest contains no valid (seed, lineup) entries: {0}".format(manifest_path)
        if getattr(args, "runs_explicit", False) and int(args.runs) < len(tasks):
            tasks = tasks[:int(args.runs)]
        return tasks, None
    return [], None


def _task_retry_key(task):
    if not task:
        return None
    return (task.get("pair_idx"), task.get("seed"), task.get("snapshot_id"), id(task))


def _make_task_stall_record(run_idx, worker_id, args_obj, task, duration_sec, wall_sec, reason):
    lineup = (task.get("lineup") if task else None) or []
    rec = {
        "ts": time.strftime("%Y-%m-%dT%H:%M:%SZ", time.gmtime()),
        "run_idx": run_idx,
        "p1_char": lineup[0] if len(lineup) >= 1 else getattr(args_obj, "p1", "RANDOM"),
        "p2_char": lineup[1] if len(lineup) >= 2 else getattr(args_obj, "p2", "RANDOM"),
        "result": STALL,
        "act": 0,
        "floor": 0,
        "battles": 0,
        "avg_hp_loss": 0.0,
        "duration_sec": round(float(duration_sec), 1),
        "reason": reason,
    }
    if len(lineup) >= 3:
        rec["p3_char"] = lineup[2]
    elif int(getattr(args_obj, "party_size", 2) or 2) >= 3:
        rec["p3_char"] = getattr(args_obj, "p3", "RANDOM")
    if len(lineup) >= 4:
        rec["p4_char"] = lineup[3]
    elif int(getattr(args_obj, "party_size", 2) or 2) >= 4:
        rec["p4_char"] = getattr(args_obj, "p4", "RANDOM")
    if worker_id:
        rec["worker_id"] = worker_id
    _apply_task_metadata(
        rec,
        task,
        wall_sec=wall_sec,
        contaminated=True,
        contam_reason=reason,
    )
    return rec


# --------------------------------------------------------------------------- main


def _build_task_args(base_args, task):
    if not task:
        return base_args
    task_args = argparse.Namespace(**vars(base_args))
    task_args._pinned_task = True
    snap_dir = task.get("snapshot_dir")
    if snap_dir:
        task_args.pinned_snapshot_dir = snap_dir
        task_args.snapshot_id = task.get("snapshot_id") or os.path.basename(str(snap_dir).rstrip("/\\"))
    if task.get("seed") is not None:
        task_args.seed_base = int(task["seed"])
        task_args.snapshot_salt = int(task["seed"])
    lineup = task.get("lineup")
    if isinstance(lineup, (list, tuple)):
        if len(lineup) >= 1 and lineup[0]:
            task_args.p1 = lineup[0]
        if len(lineup) >= 2 and lineup[1]:
            task_args.p2 = lineup[1]
        if len(lineup) >= 3 and lineup[2]:
            task_args.p3 = lineup[2]
        if len(lineup) >= 4 and lineup[3]:
            task_args.p4 = lineup[3]
    return task_args


def _apply_task_metadata(rec, task, wall_sec=None, contaminated=False, contam_reason=None):
    if task:
        if "pair_idx" in task:
            rec["pair_idx"] = task["pair_idx"]
        if task.get("snapshot_id") and not rec.get("snapshot_id"):
            rec["snapshot_id"] = task["snapshot_id"]
        if task.get("seed") is not None:
            rec["seed"] = int(task["seed"])
        if task.get("lineup"):
            rec["lineup"] = list(task["lineup"])
    if wall_sec is not None:
        rec["wall_sec"] = round(float(wall_sec), 3)
    if contaminated:
        rec["contaminated"] = True
        if contam_reason:
            rec["contamination_reason"] = contam_reason
    elif "contaminated" not in rec:
        rec["contaminated"] = False


def _spawn_worker_slot(slot, exe, sts2_root, args, max_runs_budget, curriculum, curriculum_label, snap_list, real_appdata, task=None):
    slot["attempt"] += 1
    attempt = slot["attempt"]
    wid = slot["worker_id"]
    slot["current_task"] = task
    effective_args = _build_task_args(args, task)
    if curriculum and slot["saves_dir"]:
        chosen_snap = task["snapshot_dir"] if (task and task.get("snapshot_dir")) else random.choice(snap_list)
        salt = task.get("seed") if (task and task.get("seed") is not None) else getattr(effective_args, "snapshot_salt", None)
        inject_snapshot(chosen_snap, slot["saves_dir"], salt=salt, worker_id=wid)
        print("[runner][{0}] {1}: injected {2} (salt={3})".format(
            wid, curriculum_label, os.path.basename(chosen_snap), salt if salt is not None else "time"))

    env = build_worker_env(
        effective_args,
        max_runs_budget,
        slot["summary_path"],
        worker_id=wid,
        real_appdata=real_appdata,
        worker_appdata=slot["appdata"],
        worker_saves_dir=slot["saves_dir"],
    )
    print("[runner][{0}] attempt #{1}: launching headless process (budget={2})".format(wid, attempt, max_runs_budget))
    log_path = os.path.join(slot["summary_dir"], "headless_batch_{0}_attempt{1}.log".format(wid, attempt))
    try:
        log_fh = open(log_path, "wb")
    except OSError:
        log_fh = None
    proc = subprocess.Popen(
        [exe] + HEADLESS_FLAGS,
        cwd=sts2_root,
        env=env,
        stdout=log_fh if log_fh is not None else subprocess.DEVNULL,
        stderr=subprocess.STDOUT,
        stdin=subprocess.DEVNULL,
    )
    now = time.time()
    silence_patience = getattr(effective_args, "silence_timeout_sec", None)
    startup_patience = max(60.0, float(silence_patience)) if silence_patience is not None else max(120.0, effective_args.stall_timeout + 60.0)
    clock = RunClock(effective_args.max_wall_sec, startup_patience)
    clock.arm_idle(now)
    slot["proc"] = proc
    slot["log_fh"] = log_fh
    slot["log_path"] = log_path
    slot["out_tailer"] = TextTailer(log_path)
    slot["clock"] = clock
    slot["attempt_start"] = now
    slot["attempt_mono_start"] = time.monotonic()
    slot["last_activity"] = now
    slot["saw_run"] = False
    slot["budget"] = max_runs_budget
    slot["attempt_runs"] = 0
    slot["batch_complete"] = False


def _should_restart_exited_worker(code, attempt_runs, budget, batch_complete, has_snapshot_tasks, has_more_snapshot_tasks):
    """PR-A5: Do not restart a worker that exited cleanly (code == 0) after finishing
    its assigned per-worker runs or printing 'Batch complete'. Prevents duplicate seed_base
    runs and premature truncation of sibling workers still executing."""
    finished_normally = (code == 0) and (bool(batch_complete) or (budget > 0 and attempt_runs >= budget))
    if finished_normally:
        if has_snapshot_tasks:
            return bool(has_more_snapshot_tasks)
        return False
    return True


def _close_slot_log(slot):
    try:
        if slot.get("log_fh") is not None:
            slot["log_fh"].close()
    except Exception:
        pass
    slot["log_fh"] = None


def _run_multi_worker_batch(args, exe, sts2_root, summary_path, curriculum, curriculum_label, snap_list):
    workers = clamp_workers(args.workers)
    summary_dir = os.path.dirname(summary_path)
    real_appdata = os.environ.get("APPDATA") or os.path.expanduser("~")
    real_saves_dir = find_active_saves_dir(real_appdata)
    workers_root = tempfile.mkdtemp(prefix="sts2_workers_")

    records = []
    batch_start = time.time()
    consecutive_empty_exits = 0
    killed_runs = 0
    slots = []
    worker_summary_paths = []

    for k in range(1, workers + 1):
        wid = "w{0}".format(k)
        w_summary = os.path.join(summary_dir, "headless_runs_{0}.jsonl".format(wid))
        if os.path.isfile(w_summary):
            try:
                os.remove(w_summary)
            except OSError:
                pass
        worker_summary_paths.append(w_summary)
        w_appdata_root = os.path.join(workers_root, wid)
        w_appdata, w_saves_dir = prepare_worker_appdata(real_appdata, w_appdata_root)
        # #5.240 Task 4: Godot OS.GetUserDataDir() follows worker APPDATA on Windows, so inject
        # into w_saves_dir directly (falls back to real_saves_dir only if w_saves_dir is None).
        target_saves_dir = w_saves_dir or real_saves_dir
        slots.append({
            "worker_id": wid,
            "summary_dir": summary_dir,
            "summary_path": w_summary,
            "tailer": JsonlTailer(w_summary, skip_lines=0),
            "appdata": w_appdata,
            "saves_dir": target_saves_dir,
            "attempt": 0,
            "proc": None,
            "log_fh": None,
            "log_path": None,
            "out_tailer": None,
            "clock": None,
            "attempt_start": 0.0,
            "last_activity": 0.0,
            "saw_run": False,
            "budget": 0,
            "attempt_runs": 0,
            "batch_complete": False,
        })

    run_tasks = list(getattr(args, "run_tasks", None) or getattr(args, "snapshot_tasks", None) or [])
    task_cursor = 0
    task_retries = {}
    total_target = len(run_tasks) if run_tasks else args.runs
    print("[runner] worker pool : {0} concurrent workers (isolated APPDATA={1})".format(workers, workers_root))
    last_log = time.time()
    prev_wall = time.time()
    prev_mono = time.monotonic()

    try:
        for idx_slot, slot in enumerate(slots):
            if len(records) >= total_target:
                break
            rem = total_target - len(records)
            if idx_slot >= rem:
                continue
            if run_tasks:
                if task_cursor >= len(run_tasks):
                    break
                t = run_tasks[task_cursor]
                task_cursor += 1
                _spawn_worker_slot(slot, exe, sts2_root, args, 1, curriculum, curriculum_label, snap_list, real_appdata, task=t)
            else:
                budget = max(1, (rem + workers - 1) // workers)
                _spawn_worker_slot(slot, exe, sts2_root, args, budget, curriculum, curriculum_label, snap_list, real_appdata)

        while len(records) < total_target:
            now = time.time()
            now_mono = time.monotonic()
            clock_jump = abs((now - prev_wall) - (now_mono - prev_mono))
            prev_wall = now
            prev_mono = now_mono
            for slot in slots:
                if slot["out_tailer"] is not None:
                    for line in slot["out_tailer"].poll():
                        if "[Headless]" in line:
                            print("    [{0}] {1}".format(slot["worker_id"], line))
                            if "Batch complete" in line:
                                slot["batch_complete"] = True
                            if "run_start idx=" in line and slot["clock"] is not None:
                                slot["clock"].on_run_start(time.time())
                                slot["last_activity"] = slot["clock"].run_started_at

                for rec in slot["tailer"].poll():
                    slot["saw_run"] = True
                    slot["attempt_runs"] = slot.get("attempt_runs", 0) + 1
                    slot["last_activity"] = time.time()
                    if slot["clock"] is not None:
                        slot["clock"].on_run_record(slot["last_activity"])
                    consecutive_empty_exits = 0
                    rec = dict(rec)
                    rec["worker_id"] = slot["worker_id"]
                    rec["run_idx"] = len(records) + 1
                    wall_sec = max(0.0, time.monotonic() - slot.get("attempt_mono_start", time.monotonic()))
                    jump_delta = abs((time.time() - slot.get("attempt_start", time.time())) - wall_sec)
                    contam = jump_delta > 30.0
                    _apply_task_metadata(
                        rec,
                        slot.get("current_task"),
                        wall_sec=wall_sec,
                        contaminated=contam,
                        contam_reason=("wall_clock_jump" if contam else None),
                    )
                    if run_tasks:
                        slot["current_task"] = None
                    records.append(rec)
                    append_jsonl_record(summary_path, rec)
                    print("  [{0}] {1}".format(slot["worker_id"], format_run_line(rec)))
                    s = summarize(records, time.time() - batch_start)
                    print("    progress: {0}/{1} runs  win={2:.0f}%  floors/min={3:.2f}  stall={4}".format(
                        len(records), total_target, s["win_rate"], s["floors_per_min"], s["stalls"]))
                    if len(records) >= total_target:
                        break
                if len(records) >= total_target:
                    break

                proc = slot["proc"]
                if proc is None:
                    continue
                code = proc.poll()
                need_restart = False
                if code is not None:
                    print("[runner][{0}] process exited code={1} after {2:.1f}s".format(
                        slot["worker_id"], code, now - slot["attempt_start"]))
                    _close_slot_log(slot)
                    # Final drain of stdout tailer after process exit so we never miss "Batch complete".
                    if slot["out_tailer"] is not None:
                        for line in slot["out_tailer"].poll():
                            if "[Headless]" in line:
                                print("    [{0}] {1}".format(slot["worker_id"], line))
                                if "Batch complete" in line:
                                    slot["batch_complete"] = True
                    # Final drain of worker summary JSONL in case final run flushed right before exit.
                    for rec in slot["tailer"].poll():
                        slot["saw_run"] = True
                        slot["attempt_runs"] = slot.get("attempt_runs", 0) + 1
                        slot["last_activity"] = time.time()
                        if slot["clock"] is not None:
                            slot["clock"].on_run_record(slot["last_activity"])
                        consecutive_empty_exits = 0
                        rec = dict(rec)
                        rec["worker_id"] = slot["worker_id"]
                        rec["run_idx"] = len(records) + 1
                        wall_sec = max(0.0, time.monotonic() - slot.get("attempt_mono_start", time.monotonic()))
                        jump_delta = abs((time.time() - slot.get("attempt_start", time.time())) - wall_sec)
                        contam = jump_delta > 30.0
                        _apply_task_metadata(
                            rec,
                            slot.get("current_task"),
                            wall_sec=wall_sec,
                            contaminated=contam,
                            contam_reason=("wall_clock_jump" if contam else None),
                        )
                        if run_tasks:
                            slot["current_task"] = None
                        records.append(rec)
                        append_jsonl_record(summary_path, rec)
                        print("  [{0}] {1}".format(slot["worker_id"], format_run_line(rec)))
                        s = summarize(records, time.time() - batch_start)
                        print("    progress: {0}/{1} runs  win={2:.0f}%  floors/min={3:.2f}  stall={4}".format(
                            len(records), total_target, s["win_rate"], s["floors_per_min"], s["stalls"]))
                    slot["proc"] = None
                    if slot["saw_run"]:
                        consecutive_empty_exits = 0
                    else:
                        consecutive_empty_exits += 1
                    cur_t = slot.get("current_task")
                    if run_tasks and cur_t is not None and not slot["saw_run"]:
                        tkey = _task_retry_key(cur_t)
                        retries = task_retries.get(tkey, 0) + 1
                        task_retries[tkey] = retries
                        if retries > MAX_TASK_RETRIES:
                            print("[runner][{0}] task pair_idx={1} seed={2} exceeded crash retry limit ({3}) -> recording stall and advancing".format(
                                slot["worker_id"], cur_t.get("pair_idx"), cur_t.get("seed"), MAX_TASK_RETRIES))
                            stall_rec = _make_task_stall_record(
                                len(records) + 1,
                                slot["worker_id"],
                                args,
                                cur_t,
                                now - slot["attempt_start"],
                                max(0.0, now_mono - slot.get("attempt_mono_start", now_mono)),
                                "worker_crash_limit",
                            )
                            slot["current_task"] = None
                            consecutive_empty_exits = 0
                            records.append(stall_rec)
                            append_jsonl_record(summary_path, stall_rec)
                            print("  [{0}] {1}".format(slot["worker_id"], format_run_line(stall_rec)))
                    has_more_tasks = bool(run_tasks) and (slot.get("current_task") is not None or task_cursor < len(run_tasks))
                    need_restart = _should_restart_exited_worker(
                        code,
                        slot.get("attempt_runs", 0),
                        slot.get("budget", 0),
                        slot.get("batch_complete", False),
                        bool(run_tasks),
                        has_more_tasks,
                    )
                    if not need_restart:
                        print("[runner][{0}] worker completed assigned runs ({1}/{2}, batch_complete={3}) -> retired cleanly".format(
                            slot["worker_id"], slot.get("attempt_runs", 0), slot.get("budget", 0), slot.get("batch_complete", False)))
                elif slot["clock"] is not None and slot["clock"].idle_exceeded(now):
                    print("[runner][{0}] startup patience exhausted ({1:.0f}s) -> restarting worker".format(
                        slot["worker_id"], slot["clock"].idle_elapsed(now)))
                    kill_process(proc, "{0}-slow-start".format(slot["worker_id"]))
                    _close_slot_log(slot)
                    slot["proc"] = None
                    killed_runs += 1
                    consecutive_empty_exits += 1
                    cur_t = slot.get("current_task")
                    if run_tasks and cur_t is not None:
                        tkey = _task_retry_key(cur_t)
                        retries = task_retries.get(tkey, 0) + 1
                        task_retries[tkey] = retries
                        if retries > MAX_TASK_RETRIES:
                            print("[runner][{0}] task pair_idx={1} seed={2} exceeded retry limit on startup timeout ({3}) -> recording stall and advancing".format(
                                slot["worker_id"], cur_t.get("pair_idx"), cur_t.get("seed"), MAX_TASK_RETRIES))
                            stall_rec = _make_task_stall_record(
                                len(records) + 1,
                                slot["worker_id"],
                                args,
                                cur_t,
                                now - slot["attempt_start"],
                                max(0.0, now_mono - slot.get("attempt_mono_start", now_mono)),
                                "worker_crash_limit",
                            )
                            slot["current_task"] = None
                            consecutive_empty_exits = 0
                            records.append(stall_rec)
                            append_jsonl_record(summary_path, stall_rec)
                            print("  [{0}] {1}".format(slot["worker_id"], format_run_line(stall_rec)))
                    need_restart = True
                elif slot["clock"] is not None and slot["clock"].wall_exceeded(now):
                    print("[runner][{0}] wall clock exceeded ({1:.0f}s) -> restarting worker".format(
                        slot["worker_id"], slot["clock"].run_elapsed(now)))
                    kill_process(proc, "{0}-wall-clock".format(slot["worker_id"]))
                    _close_slot_log(slot)
                    slot["proc"] = None
                    killed_runs += 1
                    stall_rec = _make_task_stall_record(
                        len(records) + 1,
                        slot["worker_id"],
                        args,
                        slot.get("current_task"),
                        now - slot["attempt_start"],
                        max(0.0, now_mono - slot.get("attempt_mono_start", now_mono)),
                        "launcher_wall_clock",
                    )
                    if run_tasks:
                        slot["current_task"] = None
                    records.append(stall_rec)
                    append_jsonl_record(summary_path, stall_rec)
                    print("  [{0}] {1}".format(slot["worker_id"], format_run_line(stall_rec)))
                    need_restart = True

                if need_restart and len(records) < total_target:
                    if consecutive_empty_exits >= max(3, workers * 2) and args.fail_fast:
                        print("[runner] aborting: {0} consecutive worker attempts produced no run".format(consecutive_empty_exits))
                        return records, batch_start, killed_runs
                    if run_tasks:
                        next_t = slot.get("current_task")
                        if next_t is None and task_cursor < len(run_tasks):
                            next_t = run_tasks[task_cursor]
                            task_cursor += 1
                        if next_t is not None:
                            _spawn_worker_slot(slot, exe, sts2_root, args, 1, curriculum, curriculum_label, snap_list, real_appdata, task=next_t)
                    else:
                        rem = total_target - len(records)
                        active_others = sum(1 for s2 in slots if s2["proc"] is not None)
                        budget = max(1, (rem + active_others) // (active_others + 1))
                        _spawn_worker_slot(slot, exe, sts2_root, args, budget, curriculum, curriculum_label, snap_list, real_appdata)

            if len(records) >= total_target:
                break
            if now - last_log >= 15.0:
                last_log = now
                alive = sum(1 for sl in slots if sl["proc"] is not None and sl["proc"].poll() is None)
                print("[runner]   ... heartbeat: {0}/{1} runs, active_workers={2}/{3}".format(
                    len(records), total_target, alive, workers))
            if consecutive_empty_exits >= max(3, workers * 2) and args.fail_fast:
                print("[runner] aborting: {0} consecutive worker attempts produced no run".format(consecutive_empty_exits))
                break
            if all(sl["proc"] is None for sl in slots):
                break
            time.sleep(0.25)

    finally:
        for slot in slots:
            proc = slot.get("proc")
            if proc is not None:
                if len(records) >= total_target:
                    try:
                        proc.wait(timeout=15)
                    except Exception:
                        kill_process(proc, "{0}-shutdown".format(slot["worker_id"]))
                else:
                    kill_process(proc, "{0}-cleanup".format(slot["worker_id"]))
                slot["proc"] = None
            _close_slot_log(slot)
        cleanup_worker_saves(real_saves_dir, [s["worker_id"] for s in slots])
        cleanup_worker_artifacts(workers_root, worker_summary_paths)
        print("[runner] cleaned up temporary worker AppData/summary artifacts")

    return records, batch_start, killed_runs


def run_batch(args):
    args.workers = clamp_workers(getattr(args, "workers", 1))
    if getattr(args, "max_wall_sec", None) is None:
        args.max_wall_sec = resolve_max_wall_sec(getattr(args, "party_size", 2), None)
    run_tasks, task_err = _resolve_run_tasks(args)
    if task_err:
        print("[runner] ERROR: {0}".format(task_err))
        return 2
    if run_tasks:
        args.run_tasks = run_tasks
    total_target = len(run_tasks) if run_tasks else args.runs

    sts2_root = resolve_sts2_root(args.sts2_root)
    exe = os.path.join(sts2_root, "SlayTheSpire2.exe")
    if not os.path.exists(exe):
        print("[runner] ERROR: SlayTheSpire2.exe not found at {0}".format(exe))
        return 2

    summary_path = resolve_summary_path(args.summary_path)
    try:
        os.makedirs(os.path.dirname(summary_path), exist_ok=True)
    except OSError:
        pass
    pre_existing = count_lines(summary_path)

    print("[runner] exe        : {0}".format(exe))
    print("[runner] flags      : {0}".format(" ".join(HEADLESS_FLAGS)))
    print("[runner] target runs: {0}  workers={1}  timescale={2}  max_floors={3}  stall_timeout={4}s  max_wall={5}s".format(
        total_target, args.workers, args.timescale, args.max_floors or "none", args.stall_timeout, args.max_wall_sec))
    print("[runner] summary    : {0}".format(summary_path))
    if pre_existing:
        print("[runner] summary already holds {0} line(s) from earlier batches (ignored for this batch)".format(pre_existing))

    curriculum_act2 = bool(getattr(args, "act2_curriculum", False))
    curriculum_act1_boss = bool(getattr(args, "act1_boss_curriculum", False))
    curriculum_act2_boss = bool(getattr(args, "act2_boss_curriculum", False))
    curriculum_act3 = bool(getattr(args, "act3_curriculum", False))
    enabled_curricula = [
        name for flag, name in (
            (curriculum_act2, "--act2-curriculum"),
            (curriculum_act1_boss, "--act1-boss-curriculum"),
            (curriculum_act2_boss, "--act2-boss-curriculum"),
            (curriculum_act3, "--act3-curriculum"),
        ) if flag
    ]
    if len(enabled_curricula) > 1:
        print("[runner] ERROR: curriculum flags are mutually exclusive: {0}".format(", ".join(enabled_curricula)))
        return 2
    curriculum = bool(enabled_curricula)
    curriculum_label = enabled_curricula[0].lstrip("-") if curriculum else ""
    snap_list = []
    if curriculum:
        if curriculum_act2:
            snap_dir = resolve_snapshot_dir(getattr(args, "snapshot_dir", None))
            snap_list = [t["snapshot_dir"] for t in run_tasks if t.get("snapshot_dir")] if run_tasks else list_act2_snapshots(snap_dir, party_size=args.party_size)
            if not snap_list:
                print("[runner] ERROR: --act2-curriculum requires at least 1 Act 2 snapshot in {0}. Run normal mode first to collect snapshots.".format(snap_dir))
                return 2
        elif curriculum_act1_boss:
            snap_dir = resolve_act1_boss_snapshot_dir(getattr(args, "act1_boss_snapshot_dir", None))
            snap_list = list_act1_boss_snapshots(snap_dir, party_size=args.party_size)
            if not snap_list:
                print("[runner] ERROR: --act1-boss-curriculum requires at least 1 Act 1 Boss snapshot in {0}. Run normal mode first to collect snapshots.".format(snap_dir))
                return 2
        elif curriculum_act2_boss:
            snap_dir = resolve_act2_boss_snapshot_dir(getattr(args, "act2_boss_snapshot_dir", None))
            snap_list = list_act2_boss_snapshots(snap_dir, party_size=args.party_size)
            if not snap_list:
                print("[runner] ERROR: --act2-boss-curriculum requires at least 1 Act 2 Boss snapshot (current_act_index==1) in {0}. Run --act2-curriculum or normal mode first to collect Act2BossSnapshots.".format(snap_dir))
                return 2
        else:
            snap_dir = resolve_act3_snapshot_dir(getattr(args, "act3_snapshot_dir", None))
            snap_list = list_act3_snapshots(snap_dir, party_size=args.party_size)
            if not snap_list:
                print("[runner] ERROR: --act3-curriculum requires at least 1 Act 3 snapshot (current_act_index>=2) in {0}. Run --act2-boss-curriculum first to collect Act3Snapshots.".format(snap_dir))
                return 2

    if args.workers > 1:
        records, batch_start, killed_runs = _run_multi_worker_batch(
            args, exe, sts2_root, summary_path, curriculum, curriculum_label, snap_list
        )
        elapsed = time.time() - batch_start
        summary = summarize(records, elapsed)
        print_summary(summary, elapsed)
        if killed_runs:
            print("[runner] note: {0} attempt(s) had to be killed".format(killed_runs))
        if args.auto_train:
            run_auto_train()
        run_macro_health_check(summary_path)
        ok = len(records) >= total_target and summary["runs"] > 0
        return 0 if ok else 1

    tailer = JsonlTailer(summary_path, skip_lines=pre_existing)
    records = []
    batch_start = time.time()
    attempt = 0
    consecutive_failures = 0
    killed_runs = 0
    task_retries = {}

    saves_dir = None
    backup_tmp = None
    if curriculum:
        saves_dir = find_active_saves_dir()
        if not saves_dir:
            print("[runner] ERROR: could not locate modded profile1/saves directory for --{0}".format(curriculum_label))
            return 2
        backup_tmp = tempfile.mkdtemp(prefix="sts2_save_bak_")
        backed = backup_save_files(saves_dir, backup_tmp)
        print("[runner] {0}: {1} snapshot(s) available in {2}, backed up {3} save file(s)".format(
            curriculum_label, len(snap_list), snap_dir, len(backed)))

    try:
        while len(records) < total_target:
            cur_task = run_tasks[len(records)] if (run_tasks and len(records) < len(run_tasks)) else None
            effective_args = _build_task_args(args, cur_task)
            remaining = 1 if run_tasks else (total_target - len(records))
            attempt += 1
            if curriculum:
                chosen_snap = cur_task["snapshot_dir"] if (cur_task and cur_task.get("snapshot_dir")) else random.choice(snap_list)
                salt = cur_task.get("seed") if (cur_task and cur_task.get("seed") is not None) else getattr(effective_args, "snapshot_salt", None)
                inject_snapshot(chosen_snap, saves_dir, salt=salt)
                print("[runner] {0}: injected {1} (salt={2})".format(
                    curriculum_label, os.path.basename(chosen_snap), salt if salt is not None else "time"))
            env = build_env(effective_args, remaining, summary_path)
            print("")
            print("[runner] attempt #{0}: launching headless process for {1} run(s)".format(attempt, remaining))
            # Stdout goes to a file, NOT a pipe: the game is extremely chatty and a pipe would
            # eventually block the child on a full buffer while we poll the JSONL.
            log_path = os.path.join(os.path.dirname(summary_path), "headless_batch_attempt{0}.log".format(attempt))
            try:
                log_fh = open(log_path, "wb")
            except OSError:
                log_fh = None
            proc = subprocess.Popen(
                [exe] + HEADLESS_FLAGS,
                cwd=sts2_root,
                env=env,
                stdout=log_fh if log_fh is not None else subprocess.DEVNULL,
                stderr=subprocess.STDOUT,
                stdin=subprocess.DEVNULL,
            )
            out_tailer = TextTailer(log_path)
            attempt_start = time.time()
            attempt_mono_start = time.monotonic()
            last_activity = attempt_start
            last_log = time.time()
            # "Started" is detected from the mod's own run_start log line, NOT from a completed run
            # record: a legitimate full run produces no record for many minutes, so keying startup
            # patience off records would kill every healthy run.
            silence_patience = getattr(effective_args, "silence_timeout_sec", None)
            startup_patience = max(60.0, float(silence_patience)) if silence_patience is not None else max(120.0, effective_args.stall_timeout + 60.0)
            clock = RunClock(effective_args.max_wall_sec, startup_patience)
            clock.arm_idle(attempt_start)
            saw_run = False
            wall_stalled = False

            # Echo the mod's own [Headless] lines from the attempt log for live debugging.
            while True:
                for line in out_tailer.poll():
                    if "[Headless]" in line:
                        print("    " + line)
                        if "run_start idx=" in line:
                            # #5.188 T1.1: re-arm on EVERY run start, unconditionally.
                            clock.on_run_start(time.time())
                            last_activity = clock.run_started_at
                new_records = tailer.poll()
                for rec in new_records:
                    saw_run = True
                    last_activity = time.time()
                    # #5.188 T1.2: a landed record ends the current run; the inter-run menu phase
                    # must not inherit the previous run's wall clock.
                    clock.on_run_record(last_activity)
                    consecutive_failures = 0
                    rec = dict(rec)
                    wall_sec = max(0.0, time.monotonic() - attempt_mono_start)
                    contam = abs((time.time() - attempt_start) - wall_sec) > 30.0
                    _apply_task_metadata(
                        rec,
                        cur_task,
                        wall_sec=wall_sec,
                        contaminated=contam,
                        contam_reason=("wall_clock_jump" if contam else None),
                    )
                    records.append(rec)
                    print("  " + format_run_line(rec))
                    s = summarize(records, time.time() - batch_start)
                    print("    progress: {0}/{1} runs  win={2:.0f}%  floors/min={3:.2f}  stall={4}".format(
                        len(records), total_target, s["win_rate"], s["floors_per_min"], s["stalls"]))
                    if len(records) >= total_target:
                        break

                now = time.time()
                if now - last_log >= 15.0:
                    last_log = now
                    print("[runner]   ... heartbeat: {0}/{1} runs, process alive={2}, idle={3:.0f}s".format(
                        len(records), total_target, proc.poll() is None, now - last_activity))

                if len(records) >= total_target:
                    break

                code = proc.poll()
                if code is not None:
                    print("[runner] process exited code={0} after {1:.1f}s".format(code, now - attempt_start))
                    break

                if clock.idle_exceeded(now):
                    print("[runner] startup patience exhausted ({0:.0f}s with no run in flight) -> killing".format(
                        clock.idle_elapsed(now)))
                    kill_process(proc, "slow-start")
                    killed_runs += 1
                    break

                run_elapsed = clock.run_elapsed(now)
                if clock.wall_exceeded(now):
                    print("[runner] per-run wall clock exceeded ({0:.0f}s since run start, limit {1:.0f}s) -> killing".format(
                        run_elapsed, effective_args.max_wall_sec))
                    kill_process(proc, "wall-clock")
                    killed_runs += 1
                    wall_stalled = True
                    # The run that was in flight never produced a record: count it as a stall so the
                    # batch still terminates and the summary stays honest.
                    stall_rec = _make_task_stall_record(
                        len(records) + 1,
                        None,
                        effective_args,
                        cur_task,
                        now - attempt_start,
                        max(0.0, time.monotonic() - attempt_mono_start),
                        "launcher_wall_clock",
                    )
                    records.append(stall_rec)
                    append_jsonl_record(summary_path, stall_rec)
                    tailer.poll()
                    print("  " + format_run_line(records[-1]))
                    break

                time.sleep(0.25)

            # Final drain in case a record was flushed right before exit
            if len(records) < total_target:
                for rec in tailer.poll():
                    saw_run = True
                    consecutive_failures = 0
                    rec = dict(rec)
                    wall_sec = max(0.0, time.monotonic() - attempt_mono_start)
                    contam = abs((time.time() - attempt_start) - wall_sec) > 30.0
                    _apply_task_metadata(
                        rec,
                        cur_task,
                        wall_sec=wall_sec,
                        contaminated=contam,
                        contam_reason=("wall_clock_jump" if contam else None),
                    )
                    records.append(rec)
                    print("  " + format_run_line(rec))
                    s = summarize(records, time.time() - batch_start)
                    print("    progress: {0}/{1} runs  win={2:.0f}%  floors/min={3:.2f}  stall={4}".format(
                        len(records), total_target, s["win_rate"], s["floors_per_min"], s["stalls"]))
                    if len(records) >= total_target:
                        break

            if len(records) >= total_target:
                # The mod calls NGame.Quit() the moment the budget is spent; give it time to shut
                # down cleanly (save + steam + FMOD) before we force anything.
                try:
                    proc.wait(timeout=30)
                    print("[runner] process exited code={0} (clean shutdown)".format(proc.returncode))
                except Exception:
                    print("[runner] process did not exit within 30s -> terminating")
                    kill_process(proc, "residual")
            else:
                kill_process(proc, "residual")
            try:
                if log_fh is not None:
                    log_fh.close()
            except Exception:
                pass
            for line in out_tailer.poll():
                if "[Headless]" in line:
                    print("    " + line)

            if run_tasks and cur_task is not None and not saw_run and not wall_stalled and len(records) < total_target:
                tkey = _task_retry_key(cur_task)
                retries = task_retries.get(tkey, 0) + 1
                task_retries[tkey] = retries
                if retries > MAX_TASK_RETRIES:
                    print("[runner] task pair_idx={0} seed={1} exceeded crash retry limit ({2}) -> recording stall and advancing".format(
                        cur_task.get("pair_idx"), cur_task.get("seed"), MAX_TASK_RETRIES))
                    stall_rec = _make_task_stall_record(
                        len(records) + 1,
                        None,
                        effective_args,
                        cur_task,
                        time.time() - attempt_start,
                        max(0.0, time.monotonic() - attempt_mono_start),
                        "worker_crash_limit",
                    )
                    records.append(stall_rec)
                    append_jsonl_record(summary_path, stall_rec)
                    tailer.poll()
                    print("  " + format_run_line(stall_rec))
                    saw_run = True

            if len(records) < total_target:
                if saw_run:
                    consecutive_failures = 0
                else:
                    consecutive_failures += 1
                if consecutive_failures >= 3 and args.fail_fast:
                    print("[runner] aborting: {0} consecutive attempts produced no run".format(consecutive_failures))
                    break
                print("[runner] {0} run(s) remaining -> restarting".format(total_target - len(records)))
                time.sleep(2.0)

    finally:
        if curriculum and saves_dir and backup_tmp:
            restore_save_files(saves_dir, backup_tmp)
            shutil.rmtree(backup_tmp, ignore_errors=True)
            print("[runner] act2-curriculum: restored original save files cleanly")

    elapsed = time.time() - batch_start
    summary = summarize(records, elapsed)
    print_summary(summary, elapsed)
    if killed_runs:
        print("[runner] note: {0} attempt(s) had to be killed".format(killed_runs))

    if args.auto_train:
        run_auto_train()
    run_macro_health_check(summary_path)

    ok = len(records) >= total_target and summary["runs"] > 0
    return 0 if ok else 1


def run_macro_health_check(summary_path):
    """Best-effort, non-fatal 1-page macro health report at batch completion (#5.243)."""
    try:
        repo = os.path.dirname(os.path.dirname(os.path.abspath(__file__)))
        script = os.path.join(repo, "scripts", "macro_health_check.py")
        if not os.path.isfile(script):
            return
        appdata = os.environ.get("APPDATA") or os.path.expanduser("~")
        default_logs = os.path.join(appdata, "SlayTheSpire2", "logs")
        logs_dir = default_logs if os.path.isdir(default_logs) else (os.path.dirname(summary_path) or default_logs)
        out_md = os.path.join(default_logs if os.path.isdir(os.path.dirname(default_logs)) else logs_dir, "latest_macro_health.md")
        proc = subprocess.run(
            [sys.executable, script, "--last", "200", "--logs-dir", logs_dir, "--output", out_md],
            cwd=repo,
            capture_output=True,
            text=True,
            errors="replace",
            timeout=30,
        )
        if proc.stdout:
            print("")
            print(proc.stdout.rstrip())
    except Exception as exc:
        print("[runner] note: macro_health_check skipped: {0}".format(exc))


def run_auto_train():
    repo = os.path.dirname(os.path.dirname(os.path.abspath(__file__)))
    script = os.path.join(repo, "scripts", "rl_worker", "train_from_traces.py")
    if not os.path.exists(script):
        print("[runner] --auto-train: trainer not found at {0}".format(script))
        return
    print("")
    print("[runner] running offline trace trainer: {0}".format(script))
    try:
        proc = subprocess.run([sys.executable, script], cwd=repo, capture_output=True,
                              text=True, errors="replace")
    except Exception as exc:
        print("[runner] --auto-train failed to launch: {0}".format(exc))
        return
    tail = [ln for ln in (proc.stdout or "").splitlines() if "[DIAG]" in ln or "[train_from_traces]" in ln]
    for ln in tail[-25:]:
        print("  " + ln)
    if proc.returncode != 0:
        print("[runner] --auto-train exit code {0}".format(proc.returncode))
        err = (proc.stderr or "").strip().splitlines()
        for ln in err[-8:]:
            print("  ! " + ln)


def resolve_max_wall_sec(party_size, explicit_max_wall_sec=None):
    """4P runs average ~383s at 8x; default 4P wall-clock limit to 900s unless explicitly overridden."""
    if explicit_max_wall_sec is not None:
        return float(explicit_max_wall_sec)
    return 900.0 if int(party_size) == 4 else 600.0


def parse_args(argv):
    p = argparse.ArgumentParser(description="Headless Slay the Spire 2 AutoClimb batch runner (Directive #5.187)")
    p.add_argument("--runs", type=int, default=None, help="number of completed runs (default 5; or all entries when --roster-manifest is set)")
    p.add_argument("--workers", type=int, default=1, help="parallel headless worker processes (default 1, clamped [1, 8])")
    p.add_argument("--timescale", type=float, default=8.0, help="Engine.TimeScale (default 8.0, clamped [1,20])")
    p.add_argument("--p1", default="RANDOM", help="P1 character id or RANDOM")
    p.add_argument("--p2", default="RANDOM", help="P2 character id or RANDOM")
    p.add_argument("--p3", default="RANDOM", help="P3 character id or RANDOM")
    p.add_argument("--p4", default="RANDOM", help="P4 character id or RANDOM")
    p.add_argument("--party-size", type=int, choices=[2, 3, 4], default=2, help="Local squad size: 2, 3, or 4")
    p.add_argument("--stall-timeout", type=float, default=90.0, help="in-process stall timeout seconds (default 90)")
    p.add_argument("--max-wall-sec", type=float, default=None, help="hard per-run wall clock seconds (default 600 for 2P/3P, 900 for 4P)")
    p.add_argument("--run-timeout-sec", type=float, default=None, help="alias for --max-wall-sec (hard per-run wall clock seconds)")
    p.add_argument("--silence-timeout-sec", type=float, default=None, help="optional startup/silence idle timeout seconds")
    p.add_argument("--max-floors", type=int, default=0, help="optional floor cap for fast smoke tests")
    p.add_argument("--max-battles", type=int, default=0, help="optional combat count cap (e.g. 1 for single-battle curriculum)")
    p.add_argument("--summary-path", default=None, help="override headless_runs.jsonl path")
    p.add_argument("--sts2-root", default=None, help="Slay the Spire 2 install directory")
    p.add_argument("--auto-train", action="store_true", help="run train_from_traces.py after the batch")
    p.add_argument("--act2-curriculum", action="store_true", help="inject Act 2 snapshots and Continue from Act 2 start")
    p.add_argument("--snapshot-dir", default=None, help="override Act2Snapshots directory")
    p.add_argument("--act1-boss-curriculum", action="store_true", help="inject Act 1 Boss approach (floor 14-16) snapshots and early-stop on Act 2 entry")
    p.add_argument("--act1-boss-snapshot-dir", default=None, help="override Act1BossSnapshots directory")
    p.add_argument("--act2-boss-curriculum", action="store_true", help="inject Act 2 Boss approach (floor 29-31) snapshots and early-stop on Act 3 entry")
    p.add_argument("--act2-boss-snapshot-dir", default=None, help="override Act2BossSnapshots directory")
    p.add_argument("--act3-curriculum", action="store_true", help="inject Act 3 start snapshots (reserved for Act 3 curriculum)")
    p.add_argument("--act3-snapshot-dir", default=None, help="override Act3Snapshots directory")
    p.add_argument("--seed-base", type=int, default=None, help="deterministic integer base seed for same-seed A/B comparison (run k uses seed_base + k - 1)")
    p.add_argument("--paired-roster", action="store_true", help="deterministically pin (seed, lineup) per run from --seed-base and --party-size")
    p.add_argument("--roster-manifest", default=None, help="path to JSONL or JSON array manifest of (seed, lineup) pairs (mutually exclusive with --paired-roster)")
    p.add_argument("--draft-mode", choices=["legacy", "neural"], default="neural", help="macro draft scoring mode: neural (default) or legacy")
    p.add_argument("--macro-backend", choices=["alphadefect", "neural", "legacy"], default="alphadefect", help="macro decision backend: alphadefect (default, ONNX with neural fallback), neural, or legacy")
    p.add_argument("--brain", choices=["legacy", "spirenet"], default=None, help="override AITEAMMATE_BRAIN (legacy or spirenet; default inherits environment)")
    p.add_argument("--fail-fast", action="store_true", default=True, help=argparse.SUPPRESS)
    p.add_argument("--no-fail-fast", dest="fail_fast", action="store_false", help=argparse.SUPPRESS)
    args = p.parse_args(argv)
    args.runs_explicit = args.runs is not None
    if args.runs is None:
        args.runs = 5
    explicit_wall = args.run_timeout_sec if args.run_timeout_sec is not None else args.max_wall_sec
    args.max_wall_sec = resolve_max_wall_sec(args.party_size, explicit_wall)
    return args


def main(argv=None):
    args = parse_args(argv if argv is not None else sys.argv[1:])
    if sum(bool(x) for x in (args.act2_curriculum, args.act1_boss_curriculum, args.act2_boss_curriculum, args.act3_curriculum)) > 1:
        print("[runner] ERROR: --act2-curriculum, --act1-boss-curriculum, --act2-boss-curriculum, and --act3-curriculum are mutually exclusive")
        return 2
    if args.paired_roster and args.roster_manifest:
        print("[runner] ERROR: --paired-roster and --roster-manifest are mutually exclusive")
        return 2
    if args.paired_roster and args.seed_base is None:
        print("[runner] ERROR: --paired-roster requires --seed-base")
        return 2
    if args.runs < 1:
        print("[runner] --runs must be >= 1")
        return 2
    args.workers = clamp_workers(args.workers)
    if args.timescale < 1.0:
        args.timescale = 1.0
    if args.timescale > 20.0:
        args.timescale = 20.0
    return run_batch(args)


if __name__ == "__main__":
    sys.exit(main())
