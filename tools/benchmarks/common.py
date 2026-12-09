"""Shared utilities for the SilksongAndroid benchmark suite."""

from __future__ import annotations

import datetime as dt
import json
import os
import platform
import re
import shutil
import statistics
import subprocess
import sys
from pathlib import Path
from typing import Any

REPO_ROOT = Path(__file__).resolve().parents[2]
BENCH_ROOT = Path(__file__).resolve().parent
RESULTS_DIR = BENCH_ROOT / "results"
WORK_DIR = BENCH_ROOT / ".work"
PKG_NAME = "com.jakobkhansen.silksong"
EXT_FILES_DIR = f"/storage/emulated/0/Android/data/{PKG_NAME}/files"


def utc_now_iso() -> str:
    return dt.datetime.now(dt.timezone.utc).replace(microsecond=0).isoformat()


def timestamp_slug() -> str:
    return dt.datetime.now().strftime("%Y%m%d_%H%M%S")


def run_cmd(
    cmd: list[str],
    *,
    cwd: Path | str | None = None,
    timeout: int | None = None,
    check: bool = False,
    capture: bool = True,
    env: dict[str, str] | None = None,
) -> subprocess.CompletedProcess[str]:
    merged_env = None
    if env:
        merged_env = os.environ.copy()
        merged_env.update(env)
    return subprocess.run(
        cmd,
        cwd=str(cwd) if cwd is not None else None,
        timeout=timeout,
        check=check,
        capture_output=capture,
        text=True,
        encoding="utf-8",
        errors="replace",
        env=merged_env,
    )


def git_info() -> dict[str, Any]:
    def _git(*args: str) -> str:
        r = run_cmd(["git", *args], cwd=REPO_ROOT)
        return r.stdout.strip() if r.returncode == 0 else ""

    version_file = REPO_ROOT / "VERSION"
    version = version_file.read_text(encoding="utf-8").strip() if version_file.is_file() else ""
    return {
        "sha": _git("rev-parse", "--short", "HEAD"),
        "sha_full": _git("rev-parse", "HEAD"),
        "branch": _git("rev-parse", "--abbrev-ref", "HEAD"),
        "dirty": bool(_git("status", "--porcelain")),
        "version": version,
    }


def host_info() -> dict[str, Any]:
    return {
        "os": platform.system(),
        "os_release": platform.release(),
        "machine": platform.machine(),
        "cpu_count": os.cpu_count() or 0,
        "python": platform.python_version(),
    }


def adb_cmd(serial: str | None, *args: str) -> list[str]:
    base = ["adb"]
    if serial:
        base += ["-s", serial]
    base += list(args)
    return base


def detect_adb_serial(requested: str | None = None) -> str:
    if requested:
        return requested
    r = run_cmd(["adb", "devices"])
    if r.returncode != 0:
        raise RuntimeError(f"adb devices failed: {r.stderr.strip()}")
    devices: list[str] = []
    for line in r.stdout.splitlines()[1:]:
        parts = line.split()
        if len(parts) >= 2 and parts[1] == "device":
            devices.append(parts[0])
    if not devices:
        raise RuntimeError("No ready Android device/emulator found via `adb devices`.")
    if len(devices) > 1:
        raise RuntimeError(f"Multiple ADB devices connected ({', '.join(devices)}); pass --serial.")
    return devices[0]


def adb_shell(serial: str, cmd: str, *, timeout: int = 60, check: bool = False) -> str:
    r = run_cmd(adb_cmd(serial, "shell", cmd), timeout=timeout, check=check)
    return (r.stdout or "").replace("\r\n", "\n")


def device_info(serial: str) -> dict[str, Any]:
    def prop(name: str) -> str:
        return adb_shell(serial, f"getprop {name}").strip()

    mem_raw = adb_shell(serial, "cat /proc/meminfo")
    mem_total_mb = 0
    mem_avail_mb = 0
    for line in mem_raw.splitlines():
        if line.startswith("MemTotal:"):
            m = re.search(r"(\d+)", line)
            if m:
                mem_total_mb = round(int(m.group(1)) / 1024)
        elif line.startswith("MemAvailable:"):
            m = re.search(r"(\d+)", line)
            if m:
                mem_avail_mb = round(int(m.group(1)) / 1024)

    df_raw = adb_shell(serial, "df -k /data | tail -n 1").strip().split()
    data_free_mb = round(int(df_raw[3]) / 1024) if len(df_raw) >= 4 and df_raw[3].isdigit() else 0
    data_total_mb = round(int(df_raw[1]) / 1024) if len(df_raw) >= 2 and df_raw[1].isdigit() else 0
    cores_raw = adb_shell(serial, "nproc").strip()
    cores = int(cores_raw) if cores_raw.isdigit() else 0

    return {
        "serial": serial,
        "manufacturer": prop("ro.product.manufacturer"),
        "model": prop("ro.product.model"),
        "device": prop("ro.product.device"),
        "android_release": prop("ro.build.version.release"),
        "api_level": prop("ro.build.version.sdk"),
        "abilist": prop("ro.product.cpu.abilist"),
        "cores": cores,
        "mem_total_mb": mem_total_mb,
        "mem_avail_mb": mem_avail_mb,
        "data_total_mb": data_total_mb,
        "data_free_mb": data_free_mb,
        "is_emulator": serial.startswith("emulator-") or prop("ro.kernel.qemu") == "1",
    }


def summarize_samples(values: list[float]) -> dict[str, float | int]:
    if not values:
        return {"count": 0}
    ordered = sorted(values)
    n = len(ordered)
    p95_idx = min(n - 1, max(0, int(round(0.95 * (n - 1)))))
    return {
        "count": n,
        "mean": round(statistics.fmean(ordered), 3),
        "median": round(statistics.median(ordered), 3),
        "min": round(ordered[0], 3),
        "max": round(ordered[-1], 3),
        "p95": round(ordered[p95_idx], 3),
        "stdev": round(statistics.stdev(ordered), 3) if n > 1 else 0.0,
    }


def sanitize_label(label: str) -> str:
    cleaned = re.sub(r"[^A-Za-z0-9._-]+", "-", label.strip()).strip("-")
    return cleaned or "run"


def save_result(kind: str, label: str, payload: dict[str, Any], out_path: Path | None = None) -> Path:
    RESULTS_DIR.mkdir(parents=True, exist_ok=True)
    if out_path is None:
        git = payload.get("git") or git_info()
        sha = git.get("sha") or "nogit"
        fname = f"{timestamp_slug()}_{kind}_{sanitize_label(label)}_{sha}.json"
        out_path = RESULTS_DIR / fname
    out_path.parent.mkdir(parents=True, exist_ok=True)
    out_path.write_text(json.dumps(payload, indent=2) + "\n", encoding="utf-8")
    return out_path


def find_depot_data_dir(depot: Path) -> Path:
    if not depot.exists():
        raise FileNotFoundError(f"Depot directory does not exist: {depot}")
    if (depot / "globalgamemanagers").is_file():
        return depot
    for child in sorted(depot.iterdir()):
        if child.is_dir() and child.name.endswith("_Data") and (child / "globalgamemanagers").is_file():
            return child
    for ggm in depot.rglob("globalgamemanagers"):
        if ggm.is_file() and ggm.parent.name.endswith("_Data"):
            return ggm.parent
    raise FileNotFoundError(f"Could not find *_Data/globalgamemanagers under {depot}")


def has_dotnet_sdk(min_major: int = 8) -> bool:
    if not shutil.which("dotnet"):
        return False
    r = run_cmd(["dotnet", "--list-sdks"])
    if r.returncode != 0:
        return False
    for line in r.stdout.splitlines():
        m = re.match(r"^(\d+)\.", line.strip())
        if m and int(m.group(1)) >= min_major:
            return True
    return False


def has_docker_daemon() -> bool:
    if not shutil.which("docker"):
        return False
    r = run_cmd(["docker", "info", "--format", "{{.ServerVersion}}"], timeout=10)
    return r.returncode == 0 and bool(r.stdout.strip())


def format_ms(ms: float | int) -> str:
    val = float(ms)
    if val >= 60_000:
        mins = int(val // 60_000)
        secs = (val % 60_000) / 1000.0
        return f"{mins}m {secs:04.1f}s"
    if val >= 1000:
        return f"{val / 1000.0:.2f}s"
    return f"{val:.1f}ms"


def print_kv_table(title: str, rows: list[tuple[str, str]]) -> None:
    print(f"\n=== {title} ===")
    if not rows:
        print("  (no data)")
        return
    width = max(len(k) for k, _ in rows)
    for k, v in rows:
        print(f"  {k:<{width}}  {v}")
