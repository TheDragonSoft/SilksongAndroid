"""In-game runtime & startup benchmark runner via ADB + PerfOverlay CSV.

Measures:
  1. Cold launch timings (repeated N times):
       - ActivityTaskManager `Displayed` ms
       - Time to `[PerfOverlay] enabled`
       - Time to first `[BENCH] scene_loaded=...` and title screen
       - Every `[BENCH] shader_warmup=...` / `[ShaderWarmup]` duration
  2. Steady-state frame pacing, render breakdown, CPU/GPU, RAM, and power:
       - Headless `perf_log=true` (overlay drawing OFF to avoid OnGUI skew)
       - Pulls and parses `persistentDataPath/perf/perf_*.csv`
       - Polls `dumpsys meminfo com.jakobkhansen.silksong` (PSS, Native Heap, Graphics)
       - Captures `dumpsys gfxinfo com.jakobkhansen.silksong` jank & percentiles
"""

from __future__ import annotations

import csv
import io
import re
import statistics
import time
from pathlib import Path
from typing import Any

from common import (
    EXT_FILES_DIR,
    PKG_NAME,
    adb_cmd,
    adb_shell,
    detect_adb_serial,
    device_info,
    format_ms,
    git_info,
    print_kv_table,
    run_cmd,
    save_result,
    summarize_samples,
    utc_now_iso,
)

GAME_ACTIVITY = f"{PKG_NAME}/dev.silksong.shell.GameActivity"


def _set_game_settings(
    serial: str,
    *,
    perf_log: bool,
    skip_intro: bool | None,
    draw_overlay: bool = False,
    extra_settings: dict[str, str] | None = None,
) -> None:
    path = f"{EXT_FILES_DIR}/game-settings.txt"
    existing = adb_shell(serial, f'cat "{path}" 2>/dev/null')
    kv: dict[str, str] = {}
    for line in existing.splitlines():
        if "=" in line:
            k, v = line.split("=", 1)
            kv[k.strip()] = v.strip()
    kv["perf_overlay"] = "true" if draw_overlay else "false"
    kv["perf_log"] = "true" if perf_log else "false"
    if skip_intro is not None:
        kv["skip_intro"] = "true" if skip_intro else "false"
    if extra_settings:
        for k, v in extra_settings.items():
            if v == "":
                kv.pop(k, None)
            else:
                kv[k] = v

    content = "\\n".join(f"{k}={v}" for k, v in sorted(kv.items())) + "\\n"
    adb_shell(serial, f'mkdir -p "{EXT_FILES_DIR}" && printf "{content}" > "{path}" && chmod 666 "{path}"')


def _parse_meminfo(raw: str) -> dict[str, float]:
    out: dict[str, float] = {}
    for key, pat in [
        ("total_pss_mb", r"TOTAL\s+PSS:\s*(\d+)"),
        ("total_rss_mb", r"TOTAL\s+RSS:\s*(\d+)"),
        ("native_heap_pss_mb", r"Native Heap\s+(\d+)"),
        ("dalvik_heap_pss_mb", r"Dalvik Heap\s+(\d+)"),
        ("graphics_pss_mb", r"Graphics\s+(\d+)"),
        ("gl_mtrack_pss_mb", r"GL mtrack\s+(\d+)"),
        ("egl_mtrack_pss_mb", r"EGL mtrack\s+(\d+)"),
    ]:
        m = re.search(pat, raw)
        if m:
            out[key] = round(int(m.group(1)) / 1024.0, 2)
    return out


def _parse_gfxinfo(raw: str) -> dict[str, Any]:
    out: dict[str, Any] = {}
    for key, pat, cast in [
        ("total_frames", r"Total frames rendered:\s*(\d+)", int),
        ("janky_frames", r"Janky frames:\s*(\d+)", int),
        ("janky_pct", r"Janky frames:\s*\d+\s*\(([\d.]+)%\)", float),
        ("p50_ms", r"50th percentile:\s*(\d+)ms", int),
        ("p90_ms", r"90th percentile:\s*(\d+)ms", int),
        ("p95_ms", r"95th percentile:\s*(\d+)ms", int),
        ("p99_ms", r"99th percentile:\s*(\d+)ms", int),
    ]:
        m = re.search(pat, raw)
        if m:
            out[key] = cast(m.group(1))
    return out


def parse_perf_csv(text: str) -> dict[str, Any]:
    """Parse a PerfOverlay perf_*.csv file into structured metrics."""
    meta_lines: list[str] = []
    data_lines: list[str] = []
    summary: dict[str, float] = {}

    for line in text.splitlines():
        s = line.strip()
        if not s:
            continue
        if s.startswith("# SUMMARY"):
            for k, v in re.findall(r"([a-zA-Z0-9_]+)=([0-9.\-]+)", s):
                summary[k] = float(v)
        elif s.startswith("#"):
            meta_lines.append(s.lstrip("# ").strip())
        else:
            data_lines.append(s)

    rows: list[dict[str, str]] = []
    if len(data_lines) >= 2:
        reader = csv.DictReader(io.StringIO("\n".join(data_lines)))
        rows = list(reader)

    def col_floats(name: str, *, ignore_negative: bool = False) -> list[float]:
        vals: list[float] = []
        for r in rows:
            raw = (r.get(name) or "").strip()
            if not raw:
                continue
            try:
                v = float(raw)
            except ValueError:
                continue
            if ignore_negative and v < 0:
                continue
            vals.append(v)
        return vals

    def mean_or_none(vals: list[float]) -> float | None:
        return round(statistics.fmean(vals), 3) if vals else None

    fps_vals = col_floats("fps")
    ms_avg_vals = col_floats("ms_avg")
    ms_p50_vals = col_floats("ms_p50")
    ms_p99_vals = col_floats("ms_p99")
    ms_max_vals = col_floats("ms_max")
    pct_cap_vals = col_floats("pct_at_cap")
    main_vals = col_floats("main_ms")
    rnd_vals = col_floats("rnd_ms")
    gpu_ms_vals = col_floats("gpu_ms")
    cpu_vals = col_floats("cpu_pct", ignore_negative=True)
    cpu_peak_vals = col_floats("cpu_peak_pct", ignore_negative=True)
    gpu_vals = col_floats("gpu_pct", ignore_negative=True)
    gpu_mhz_vals = col_floats("gpu_mhz", ignore_negative=True)
    dc_vals = col_floats("dc", ignore_negative=True)
    sp_vals = col_floats("sp", ignore_negative=True)
    bt_vals = col_floats("bt", ignore_negative=True)
    ram_vals = col_floats("ram_mb", ignore_negative=True)
    curr_ma_vals = [abs(v) for v in col_floats("curr_ma") if v != 0]
    watts_vals = col_floats("watts", ignore_negative=True)
    mj_vals = col_floats("mj_per_frame", ignore_negative=True)
    temp_vals = col_floats("batt_temp_c")

    scenes: dict[str, int] = {}
    rows_by_scene: dict[str, list[dict[str, str]]] = {}
    for r in rows:
        sc = (r.get("scene") or "").strip() or "(unknown)"
        scenes[sc] = scenes.get(sc, 0) + 1
        rows_by_scene.setdefault(sc, []).append(r)

    def _scene_floats(srows: list[dict[str, str]], name: str, *, ignore_negative: bool = False, abs_nonzero: bool = False) -> list[float]:
        vals: list[float] = []
        for r in srows:
            raw = (r.get(name) or "").strip()
            if not raw:
                continue
            try:
                v = float(raw)
            except ValueError:
                continue
            if abs_nonzero:
                if v == 0:
                    continue
                v = abs(v)
            elif ignore_negative and v < 0:
                continue
            vals.append(v)
        return vals

    by_scene: dict[str, Any] = {}
    for sc, srows in rows_by_scene.items():
        # Skip the first 2 transition rows when a scene has >= 5 rows so steady-state
        # numbers are not skewed by scene-load stalls.
        steady = srows[2:] if len(srows) >= 5 else srows
        sfps = _scene_floats(steady, "fps")
        sp50 = _scene_floats(steady, "ms_p50")
        sp99 = _scene_floats(steady, "ms_p99")
        scap = _scene_floats(steady, "pct_at_cap")
        smain = _scene_floats(steady, "main_ms")
        srnd = _scene_floats(steady, "rnd_ms")
        sgpu_ms = [v for v in _scene_floats(steady, "gpu_ms") if v > 0]
        sgpu_pct = _scene_floats(steady, "gpu_pct", ignore_negative=True)
        sgpu_mhz = _scene_floats(steady, "gpu_mhz", ignore_negative=True)
        scurr = _scene_floats(steady, "curr_ma", abs_nonzero=True)
        sall_max = _scene_floats(srows, "ms_max")
        by_scene[sc] = {
            "total_rows": len(srows),
            "steady_rows": len(steady),
            "fps_avg": mean_or_none(sfps),
            "fps_min": round(min(sfps), 2) if sfps else None,
            "ms_p50_avg": mean_or_none(sp50),
            "ms_p99_avg": mean_or_none(sp99),
            "ms_p99_worst": round(max(sp99), 2) if sp99 else None,
            "transition_max_ms": round(max(sall_max), 2) if sall_max else None,
            "pct_at_cap_avg": mean_or_none(scap),
            "main_ms_avg": mean_or_none(smain),
            "rnd_ms_avg": mean_or_none(srnd),
            "gpu_ms_avg": mean_or_none(sgpu_ms),
            "gpu_pct_avg": mean_or_none(sgpu_pct),
            "gpu_mhz_avg": mean_or_none(sgpu_mhz),
            "curr_ma_avg": mean_or_none(scurr),
        }

    # Pick the longest steady scene as the primary steady-state summary.
    primary_scene = max(by_scene.items(), key=lambda kv: kv[1]["steady_rows"])[0] if by_scene else None
    steady_summary = by_scene[primary_scene] if primary_scene else {}

    agg: dict[str, Any] = {
        "sample_rows": len(rows),
        "scenes": scenes,
        "primary_scene": primary_scene,
        "steady": steady_summary,
        "by_scene": by_scene,
        "fps_avg": mean_or_none(fps_vals),
        "fps_min": round(min(fps_vals), 2) if fps_vals else None,
        "fps_max": round(max(fps_vals), 2) if fps_vals else None,
        "ms_avg": mean_or_none(ms_avg_vals),
        "ms_p50_avg": mean_or_none(ms_p50_vals),
        "ms_p99_avg": mean_or_none(ms_p99_vals),
        "ms_p99_worst": round(max(ms_p99_vals), 2) if ms_p99_vals else None,
        "ms_max_worst": round(max(ms_max_vals), 2) if ms_max_vals else None,
        "pct_at_cap_avg": mean_or_none(pct_cap_vals),
        "main_ms_avg": mean_or_none(main_vals),
        "rnd_ms_avg": mean_or_none(rnd_vals),
        "gpu_ms_avg": mean_or_none(gpu_ms_vals),
        "cpu_pct_avg": mean_or_none(cpu_vals),
        "cpu_peak_pct_avg": mean_or_none(cpu_peak_vals),
        "gpu_pct_avg": mean_or_none(gpu_vals),
        "gpu_mhz_avg": mean_or_none(gpu_mhz_vals),
        "draw_calls_avg": mean_or_none(dc_vals),
        "setpass_avg": mean_or_none(sp_vals),
        "batches_avg": mean_or_none(bt_vals),
        "unity_ram_mb_avg": mean_or_none(ram_vals),
        "unity_ram_mb_peak": round(max(ram_vals), 2) if ram_vals else None,
        "curr_ma_avg": mean_or_none(curr_ma_vals),
        "watts_avg": mean_or_none(watts_vals),
        "mj_per_frame_avg": mean_or_none(mj_vals),
        "batt_temp_c_start": temp_vals[0] if temp_vals else None,
        "batt_temp_c_end": temp_vals[-1] if temp_vals else None,
        "batt_temp_c_delta": round(temp_vals[-1] - temp_vals[0], 2) if len(temp_vals) >= 2 else None,
        "csv_summary": summary,
        "metadata": meta_lines,
    }
    return agg


def _parse_launch_events(log_text: str) -> dict[str, Any]:
    displayed_ms: int | None = None
    m_disp = re.search(r"Displayed\s+com\.jakobkhansen\.silksong/dev\.silksong\.shell\.GameActivity.*?:\s*\+(?:(\d+)s)?(\d+)ms", log_text)
    if m_disp:
        secs = int(m_disp.group(1)) if m_disp.group(1) else 0
        displayed_ms = secs * 1000 + int(m_disp.group(2))

    scenes: list[dict[str, Any]] = []
    for m in re.finditer(r"\[BENCH\]\s+scene_loaded=([^\s]+)\s+t_ms=(\d+)", log_text):
        scenes.append({"scene": m.group(1), "t_ms": int(m.group(2))})

    warmups: list[dict[str, Any]] = []
    for m in re.finditer(r"\[BENCH\]\s+shader_warmup=([^\s]+)\s+ms=(\d+)", log_text):
        warmups.append({"scene": m.group(1), "ms": int(m.group(2))})
    if not warmups:
        for m in re.finditer(r"\[ShaderWarmup\]\s+([^:]+):\s+WarmupAllShaders\s+(\d+)ms", log_text):
            warmups.append({"scene": m.group(1).strip(), "ms": int(m.group(2))})

    crashes = [
        ln.strip()
        for ln in log_text.splitlines()
        if any(tok in ln for tok in ("FATAL EXCEPTION", "Fatal signal", "Failed to load Il2CPP", "dlopen failed"))
        and "libpenguin.so" not in ln
    ]

    return {
        "displayed_ms": displayed_ms,
        "scenes": scenes,
        "first_scene_t_ms": scenes[0]["t_ms"] if scenes else None,
        "shader_warmups": warmups,
        "shader_warmup_total_ms": sum(w["ms"] for w in warmups) if warmups else None,
        "perf_overlay_enabled": "[PerfOverlay] enabled" in log_text,
        "crashes": crashes[:10],
    }


def _latest_perf_csv(serial: str) -> tuple[str | None, str]:
    perf_dir = f"{EXT_FILES_DIR}/perf"
    listing = adb_shell(serial, f'ls -t "{perf_dir}"/perf_*.csv 2>/dev/null | head -n 1').strip()
    if not listing:
        return None, ""
    content = adb_shell(serial, f'cat "{listing}" 2>/dev/null')
    return listing, content


def run_runtime_benchmark(
    *,
    serial: str | None = None,
    label: str = "baseline",
    duration_s: int = 45,
    launch_runs: int = 1,
    skip_intro: bool = True,
    extra_settings: dict[str, str] | None = None,
    out_path: Path | None = None,
) -> Path:
    dev_serial = detect_adb_serial(serial)
    dev = device_info(dev_serial)

    lock_state = adb_shell(dev_serial, "dumpsys window | grep -E 'mDreamingLockscreen|isStatusBarKeyguard'")
    if "mDreamingLockscreen=true" in lock_state or "isStatusBarKeyguard=true" in lock_state:
        print("[runtime] WARNING: device screen appears locked; Unity will pause until unlocked.")

    # Check if game appears ported on device before launching GameActivity.
    has_lib = adb_shell(
        dev_serial, f'ls "{EXT_FILES_DIR}/build/libil2cpp.so" 2>/dev/null'
    ).strip()
    if not has_lib:
        print(
            "[runtime] WARNING: build/libil2cpp.so not found in external files dir; "
            "launching GameActivity requires the on-device port to be completed first."
        )

    _set_game_settings(
        dev_serial,
        perf_log=True,
        skip_intro=skip_intro,
        draw_overlay=False,
        extra_settings=extra_settings,
    )

    launch_samples: list[dict[str, Any]] = []
    mem_samples: list[dict[str, float]] = []
    gfxinfo: dict[str, Any] = {}
    perf_csv_path: str | None = None
    perf_csv_parsed: dict[str, Any] = {}

    for run_idx in range(launch_runs):
        is_last = run_idx == launch_runs - 1
        print(f"[runtime] Cold launch {run_idx + 1}/{launch_runs} ...")
        adb_shell(dev_serial, f"am force-stop {PKG_NAME}")
        time.sleep(1.5)
        run_cmd(adb_cmd(dev_serial, "logcat", "-c"))
        adb_shell(dev_serial, f"dumpsys gfxinfo {PKG_NAME} reset >/dev/null 2>&1 || true")

        t_launch = time.perf_counter()
        r = run_cmd(adb_cmd(dev_serial, "shell", "am", "start", "-W", "-n", GAME_ACTIVITY))
        am_start_wall_ms = round((time.perf_counter() - t_launch) * 1000.0, 2)
        if r.returncode != 0:
            raise RuntimeError(f"am start {GAME_ACTIVITY} failed:\n{r.stdout}\n{r.stderr}")

        am_total_time_ms: int | None = None
        m_tt = re.search(r"TotalTime:\s*(\d+)", r.stdout)
        if m_tt:
            am_total_time_ms = int(m_tt.group(1))

        # Wait for game to initialize and (on final run) collect steady-state window.
        sample_window = duration_s if is_last else min(15, duration_s)
        t_end = time.time() + sample_window
        next_mem = time.time() + 5.0
        while time.time() < t_end:
            now = time.time()
            if is_last and now >= next_mem:
                mi = _parse_meminfo(adb_shell(dev_serial, f"dumpsys meminfo {PKG_NAME}"))
                if mi:
                    mem_samples.append(mi)
                next_mem = now + 5.0
            time.sleep(1.0)

        if is_last:
            gfxinfo = _parse_gfxinfo(adb_shell(dev_serial, f"dumpsys gfxinfo {PKG_NAME}"))

        # Background the game cleanly so PerfOverlay.OnApplicationPause flushes # SUMMARY.
        adb_shell(dev_serial, "input keyevent KEYCODE_HOME")
        time.sleep(2.0)

        log_text = run_cmd(adb_cmd(dev_serial, "logcat", "-d", "-v", "time")).stdout
        events = _parse_launch_events(log_text)
        events["am_start_wall_ms"] = am_start_wall_ms
        events["am_total_time_ms"] = am_total_time_ms
        launch_samples.append(events)

        if is_last:
            perf_csv_path, csv_text = _latest_perf_csv(dev_serial)
            if csv_text:
                perf_csv_parsed = parse_perf_csv(csv_text)

    # Aggregate memory samples
    mem_agg: dict[str, Any] = {}
    if mem_samples:
        for k in ("total_pss_mb", "total_rss_mb", "native_heap_pss_mb", "graphics_pss_mb"):
            vals = [m[k] for m in mem_samples if k in m]
            if vals:
                mem_agg[f"{k}_avg"] = round(statistics.fmean(vals), 2)
                mem_agg[f"{k}_peak"] = round(max(vals), 2)

    disp_vals = [float(s["displayed_ms"]) for s in launch_samples if s.get("displayed_ms") is not None]
    am_vals = [float(s["am_total_time_ms"]) for s in launch_samples if s.get("am_total_time_ms") is not None]
    first_scene_vals = [float(s["first_scene_t_ms"]) for s in launch_samples if s.get("first_scene_t_ms") is not None]
    warmup_vals = [
        float(s["shader_warmup_total_ms"])
        for s in launch_samples
        if s.get("shader_warmup_total_ms") is not None
    ]

    payload: dict[str, Any] = {
        "schema_version": 1,
        "kind": "runtime",
        "label": label,
        "timestamp": utc_now_iso(),
        "git": git_info(),
        "device": dev,
        "config": {
            "duration_s": duration_s,
            "launch_runs": launch_runs,
            "skip_intro": skip_intro,
            "perf_log": True,
            "perf_overlay_draw": False,
            "extra_settings": extra_settings or {},
        },
        "launch_summary": {
            "displayed_ms": summarize_samples(disp_vals),
            "am_total_time_ms": summarize_samples(am_vals),
            "first_scene_t_ms": summarize_samples(first_scene_vals),
            "shader_warmup_total_ms": summarize_samples(warmup_vals),
        },
        "launch_runs": launch_samples,
        "perf_csv_path": perf_csv_path,
        "perf": perf_csv_parsed,
        "meminfo": mem_agg,
        "gfxinfo": gfxinfo,
    }
    saved = save_result("runtime", label, payload, out_path=out_path)

    rows = [
        ("Device", f"{dev['manufacturer']} {dev['model']} (API {dev['api_level']})"),
    ]
    if disp_vals:
        rows.append(("Cold launch (Displayed)", format_ms(statistics.median(disp_vals))))
    if first_scene_vals:
        rows.append(("First scene loaded", format_ms(statistics.median(first_scene_vals))))
    if warmup_vals:
        rows.append(("Shader warmup total", format_ms(statistics.median(warmup_vals))))
    if perf_csv_parsed.get("fps_avg") is not None:
        rows.append(("FPS avg / min", f"{perf_csv_parsed['fps_avg']} / {perf_csv_parsed['fps_min']}"))
        rows.append(
            (
                "Frame ms avg / p99 / worst",
                f"{perf_csv_parsed['ms_avg']} / {perf_csv_parsed['ms_p99_avg']} / {perf_csv_parsed['ms_p99_worst']} ms",
            )
        )
        rows.append(("% frames at cap", f"{perf_csv_parsed['pct_at_cap_avg']}%"))
        rows.append(
            (
                "Threads main / rnd / gpu",
                f"{perf_csv_parsed['main_ms_avg']} / {perf_csv_parsed['rnd_ms_avg']} / {perf_csv_parsed['gpu_ms_avg']} ms",
            )
        )
    if mem_agg.get("total_pss_mb_avg") is not None:
        rows.append(("Memory PSS avg / peak", f"{mem_agg['total_pss_mb_avg']} / {mem_agg['total_pss_mb_peak']} MB"))
    rows.append(("Saved JSON", str(saved)))
    print_kv_table(f"Runtime Benchmark ({label})", rows)
    return saved
