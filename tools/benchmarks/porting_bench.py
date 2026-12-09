"""On-device / emulator porting pipeline benchmark runner and log parser.

Supports:
  - Pushing a local Silksong Linux depot to the device (skipping soundtrack/Steam extras)
  - Resetting build outputs for clean cold or incremental rebuild timing
  - Watching SetupActivity porting progress until completion
  - Parsing `[BENCH] stage=... status=... ms=...` from launcher.log
  - Parsing every phase of `build-il2cpp.sh` from build/compile.log
  - Recording output artifact sizes (`libil2cpp.so`, `data.apk`, `global-metadata.dat`)
"""

from __future__ import annotations

import re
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
    find_depot_data_dir,
    format_ms,
    git_info,
    print_kv_table,
    run_cmd,
    save_result,
    utc_now_iso,
)

SKIP_TOP_LEVEL = {
    "Hollow Knight Silksong - Official Soundtrack",
    "[Steam]",
}


def push_depot_to_device(serial: str, depot: Path) -> dict[str, Any]:
    """Push only the Linux game files needed by the port to the app's depot dir."""
    data_dir = find_depot_data_dir(depot)
    depot_root = data_dir.parent
    remote_depot = f"{EXT_FILES_DIR}/depot"

    adb_shell(serial, f'mkdir -p "{remote_depot}"')

    items = [p for p in sorted(depot_root.iterdir()) if p.name not in SKIP_TOP_LEVEL]
    total_bytes = 0
    for item in items:
        if item.is_file():
            total_bytes += item.stat().st_size
        elif item.is_dir():
            total_bytes += sum(f.stat().st_size for f in item.rglob("*") if f.is_file())

    dev = device_info(serial)
    need_mb = round(total_bytes / (1024 * 1024))
    if dev["data_free_mb"] and dev["data_free_mb"] < need_mb + 4096:
        print(
            f"[porting] WARNING: /data has {dev['data_free_mb']} MB free; "
            f"depot is {need_mb} MB and porting needs ~6-8 GB additional working space."
        )

    print(f"[porting] Pushing {need_mb} MB from {depot_root} -> {remote_depot} ...")
    t0 = time.perf_counter()
    for item in items:
        print(f"  pushing {item.name} ...")
        r = run_cmd(adb_cmd(serial, "push", str(item), remote_depot), capture=False)
        if r.returncode != 0:
            raise RuntimeError(f"adb push failed for {item.name} (exit {r.returncode})")
    elapsed_ms = round((time.perf_counter() - t0) * 1000.0, 2)
    mb_per_s = round((total_bytes / (1024 * 1024)) / max(elapsed_ms / 1000.0, 1e-6), 2)
    return {
        "pushed_bytes": total_bytes,
        "pushed_mb": round(total_bytes / (1024 * 1024), 2),
        "push_ms": elapsed_ms,
        "push_mb_per_s": mb_per_s,
    }


def parse_launcher_log(text: str) -> dict[str, Any]:
    """Extract the most recent porting session's [BENCH] markers and key stats."""
    # Split into sessions by "=== YYYY-MM-DD HH:mm:ss ==="
    sessions = re.split(r"(?m)^=== \d{4}-\d{2}-\d{2} \d{2}:\d{2}:\d{2} ===$", text)
    # Pick the last session containing [BENCH] lines (or fallback to full log).
    chosen = ""
    for s in reversed(sessions):
        if "[BENCH] stage=" in s:
            chosen = s
            break
    if not chosen:
        chosen = sessions[-1] if sessions else text

    stages: dict[str, dict[str, Any]] = {}
    bench_re = re.compile(r"\[BENCH\]\s+stage=([A-Za-z0-9_]+)\s+status=(\w+)\s+ms=(\d+)")
    for m in bench_re.finditer(chosen):
        stages[m.group(1)] = {
            "status": m.group(2),
            "ms": int(m.group(3)),
        }

    il2cpp_info: dict[str, Any] = {}
    m_il2 = re.search(r"il2cpp:\s+(\d+)s,\s+(\d+)\s+cpp\s+\+\s+(\d+)\s+c,\s+metadata\s+(\d+)\s+bytes", chosen)
    if m_il2:
        il2cpp_info = {
            "seconds": int(m_il2.group(1)),
            "cpp_files": int(m_il2.group(2)),
            "c_files": int(m_il2.group(3)),
            "metadata_bytes": int(m_il2.group(4)),
        }
    il2cpp_info["oom_retries"] = len(re.findall(r"il2cpp:\s+reclaimed for memory", chosen))

    lib_info: dict[str, Any] = {}
    m_lib = re.search(r"libil2cpp\.so:\s+(\d+)\s+bytes\s+in\s+(\d+)s", chosen)
    if m_lib:
        lib_info = {
            "bytes": int(m_lib.group(1)),
            "mb": round(int(m_lib.group(1)) / (1024 * 1024), 2),
            "seconds": int(m_lib.group(2)),
        }

    # Also capture fallback stage timings if running against an uninstrumented APK.
    return {
        "stages": stages,
        "il2cpp": il2cpp_info,
        "libil2cpp": lib_info,
    }


def parse_compile_log(text: str) -> dict[str, Any]:
    """Parse build-il2cpp.sh phase timings and TU counts from build/compile.log."""
    out: dict[str, Any] = {"phases": {}}
    m_dev = re.search(r"### device:\s*(.*?),\s*(\d+)\s+cores,\s*(\d+)\s+parallel compiles", text)
    if m_dev:
        out["device_model"] = m_dev.group(1).strip()
        out["cores"] = int(m_dev.group(2))
        out["jobs"] = int(m_dev.group(3))

    m_clang = re.search(r"### clang:\s*(.+)", text)
    if m_clang:
        out["clang"] = m_clang.group(1).strip()

    phase_defs = [
        ("phase_a_gen_cpp", r"### PHASE A: compiling generated C\+\+ \((\d+) TUs\)"),
        ("phase_b_gen_c", r"### PHASE B: compiling generated C \((\d+) TUs\)"),
        ("phase_c_runtime", r"### PHASE C: compiling libil2cpp runtime \((\d+) TUs\)"),
        ("phase_c2_bdwgc", r"### PHASE C2: compiling bdwgc"),
        ("phase_c3_zlib", r"### PHASE C3: compiling zlib \((\d+) TUs\)"),
        ("phase_c4_brotli", r"### PHASE C4: compiling brotli \((\d+) TUs\)"),
        ("phase_d_link", r"### PHASE D: linking libil2cpp\.so"),
    ]

    lines = text.splitlines()
    current_key: str | None = None
    for line in lines:
        matched_header = False
        for key, pat in phase_defs:
            m = re.search(pat, line)
            if m:
                current_key = key
                entry: dict[str, Any] = {}
                if m.lastindex:
                    entry["tus"] = int(m.group(1))
                out["phases"][key] = entry
                matched_header = True
                break
        if matched_header:
            continue
        if current_key:
            p = out["phases"][current_key]
            m_reb = re.search(r"(\d+)\s+rebuilt,\s+(\d+)\s+unchanged", line)
            if m_reb:
                p["rebuilt"] = int(m_reb.group(1))
                p["unchanged"] = int(m_reb.group(2))
            m_obj = re.search(r"(?:objects:\s*(\d+)|OK|FAILED)\s+(\d+)s\b", line)
            if m_obj:
                if m_obj.group(1):
                    p["objects"] = int(m_obj.group(1))
                p["seconds"] = int(m_obj.group(2))
                p["ms"] = int(m_obj.group(2)) * 1000
            elif current_key == "phase_d_link":
                m_link_s = re.match(r"^\s*(\d+)s\s*$", line)
                if m_link_s:
                    p["seconds"] = int(m_link_s.group(1))
                    p["ms"] = int(m_link_s.group(1)) * 1000

    m_total = re.search(r"total build time:\s*(\d+)s", text)
    if m_total:
        out["total_seconds"] = int(m_total.group(1))
        out["total_ms"] = int(m_total.group(1)) * 1000

    return out


def collect_artifact_sizes(serial: str) -> dict[str, Any]:
    """Query sizes of built outputs on device."""
    paths = {
        "libil2cpp_so_bytes": f"{EXT_FILES_DIR}/build/libil2cpp.so",
        "global_metadata_bytes": f"{EXT_FILES_DIR}/build/data/Metadata/global-metadata.dat",
        "patches_dll_bytes": f"{EXT_FILES_DIR}/build/packages/SilksongPatches.dll",
        "input_system_dll_bytes": f"{EXT_FILES_DIR}/build/packages/Unity.InputSystem.dll",
    }
    sizes: dict[str, Any] = {}
    for key, remote in paths.items():
        out = adb_shell(serial, f'stat -c %s "{remote}" 2>/dev/null || echo 0').strip()
        if out.isdigit() and int(out) > 0:
            sizes[key] = int(out)
    # Also check internal data.apk via run-as if debuggable, ignore otherwise.
    data_apk = adb_shell(
        serial, f'run-as {PKG_NAME} stat -c %s files/pkg/data.apk 2>/dev/null || echo 0'
    ).strip()
    if data_apk.isdigit() and int(data_apk) > 0:
        sizes["data_apk_bytes"] = int(data_apk)
    return sizes


def watch_porting_until_done(serial: str, timeout_s: int = 3600, poll_s: int = 10) -> str:
    """Wait until launcher.log records port_total (or Setup complete/failed)."""
    print(f"[porting] Watching {EXT_FILES_DIR}/launcher.log (timeout={timeout_s}s) ...")
    start_marker = adb_shell(serial, f'wc -c "{EXT_FILES_DIR}/launcher.log" 2>/dev/null || echo 0').strip()
    offset = int(start_marker.split()[0]) if start_marker and start_marker.split()[0].isdigit() else 0

    deadline = time.time() + timeout_s
    last_line_printed = ""
    while time.time() < deadline:
        log_text = adb_shell(serial, f'cat "{EXT_FILES_DIR}/launcher.log" 2>/dev/null')
        tail_chunk = log_text[max(0, offset - 1) :] if offset > 0 and len(log_text) >= offset else log_text
        lines = [ln for ln in tail_chunk.splitlines() if ln.strip()]
        if lines and lines[-1] != last_line_printed:
            last_line_printed = lines[-1]
            print(f"  {last_line_printed}")
        if "[BENCH] stage=port_total" in tail_chunk:
            return log_text
        if "Setup failed" in tail_chunk:
            return log_text
        time.sleep(poll_s)
    raise TimeoutError(f"Porting did not finish within {timeout_s}s")


def run_porting_benchmark(
    *,
    serial: str | None = None,
    label: str = "baseline",
    push_depot: Path | None = None,
    watch: bool = False,
    timeout_s: int = 3600,
    out_path: Path | None = None,
) -> Path:
    dev_serial = detect_adb_serial(serial)
    dev = device_info(dev_serial)

    push_stats: dict[str, Any] | None = None
    if push_depot is not None:
        push_stats = push_depot_to_device(dev_serial, push_depot)

    if watch:
        launcher_log = watch_porting_until_done(dev_serial, timeout_s=timeout_s)
    else:
        launcher_log = adb_shell(dev_serial, f'cat "{EXT_FILES_DIR}/launcher.log" 2>/dev/null')

    compile_log = adb_shell(dev_serial, f'cat "{EXT_FILES_DIR}/build/compile.log" 2>/dev/null')

    parsed_launcher = parse_launcher_log(launcher_log)
    parsed_compile = parse_compile_log(compile_log) if compile_log.strip() else {}
    artifacts = collect_artifact_sizes(dev_serial)

    payload: dict[str, Any] = {
        "schema_version": 1,
        "kind": "porting",
        "label": label,
        "timestamp": utc_now_iso(),
        "git": git_info(),
        "device": dev,
        "depot_push": push_stats,
        "stages": parsed_launcher["stages"],
        "il2cpp": parsed_launcher["il2cpp"],
        "libil2cpp": parsed_launcher["libil2cpp"],
        "compile_phases": parsed_compile,
        "artifacts": artifacts,
    }
    saved = save_result("porting", label, payload, out_path=out_path)

    rows: list[tuple[str, str]] = [
        ("Device", f"{dev['manufacturer']} {dev['model']} (API {dev['api_level']}, {dev['cores']}c, {dev['abilist']})"),
    ]
    if push_stats:
        rows.append(("Depot push", f"{format_ms(push_stats['push_ms'])} ({push_stats['push_mb_per_s']} MB/s)"))
    for stage_name, st in parsed_launcher["stages"].items():
        rows.append((f"stage:{stage_name}", f"{format_ms(st['ms'])} ({st['status']})"))
    for pname, pinfo in parsed_compile.get("phases", {}).items():
        if "ms" in pinfo:
            extra = f", {pinfo['rebuilt']}/{pinfo['tus']} rebuilt" if "rebuilt" in pinfo and "tus" in pinfo else ""
            rows.append((f"cc:{pname}", f"{format_ms(pinfo['ms'])}{extra}"))
    if artifacts.get("libil2cpp_so_bytes"):
        rows.append(("libil2cpp.so size", f"{artifacts['libil2cpp_so_bytes'] / (1024 * 1024):.2f} MB"))
    rows.append(("Saved JSON", str(saved)))
    print_kv_table(f"Porting Benchmark ({label})", rows)
    return saved
