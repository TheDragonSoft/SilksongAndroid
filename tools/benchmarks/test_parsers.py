"""Self-tests for benchmark parsers and A/B comparator."""

from __future__ import annotations

import json
import sys
import tempfile
from pathlib import Path

sys.path.insert(0, str(Path(__file__).resolve().parent))

from compare import compare_files, render_html, render_markdown
from porting_bench import parse_compile_log, parse_launcher_log
from runtime_bench import _parse_gfxinfo, _parse_launch_events, _parse_meminfo, parse_perf_csv

SAMPLE_LAUNCHER_LOG = """
=== 2026-12-06 23:40:00 ===
device: Google sdk_gphone64_x86_64, Android 17 (API 37), abis=x86_64/arm64-v8a, pageSize=4096
[23:40:05] [BENCH] stage=depot_download status=skipped ms=0
[23:41:00] [BENCH] stage=unity_fetch status=ok ms=55120
[23:41:04] [BENCH] stage=unity_dex status=ok ms=3840
[23:42:30] [BENCH] stage=il2cpp_convert status=ok ms=184210
[23:42:30] il2cpp: 184s, 950 cpp + 197 c, metadata 28941232 bytes
[23:55:10] libil2cpp.so: 315563224 bytes in 760s
[23:55:15] [BENCH] stage=native_build status=ok ms=765000
[23:56:40] [BENCH] stage=content_retarget status=ok ms=85200
[23:56:41] [BENCH] stage=port_total status=ok ms=1102400
"""

SAMPLE_COMPILE_LOG = """
### device: Pixel 10 Pro, 8 cores, 6 parallel compiles
### clang: clang version 21.1.8
### PHASE A: compiling generated C++ (950 TUs)
  950 rebuilt, 0 unchanged
  objects: 950  612s
### PHASE B: compiling generated C (197 TUs)
  197 rebuilt, 0 unchanged
  objects: 197  45s
### PHASE C: compiling libil2cpp runtime (360 TUs)
  360 rebuilt, 0 unchanged
  objects: 360  82s
### PHASE C2: compiling bdwgc (amalgamated)
  OK  4s
### PHASE C3: compiling zlib (15 TUs)
  objects: 15  2s
### PHASE C4: compiling brotli (12 TUs)
  objects: 12  3s
### PHASE D: linking libil2cpp.so
  9s
### RESULT
-rwxr-xr-x 1 u0_a235 u0_a235 315563224 Dec 6 23:55 libil2cpp.so
total build time: 757s
"""

SAMPLE_PERF_CSV = """# Silksong perf log 2026-12-06T23:59:00+02:00
# app=2.2.0 unity=6000.0.52f1
t_s,scene,fps,ms_avg,ms_p50,ms_p99,ms_max,pct_at_cap,main_ms,rnd_ms,gpu_ms,cpu_pct,cpu_peak_pct,gpu_pct,gpu_mhz,dc,sp,bt,ram_mb,batt_pct,batt_temp_c,volt_v,curr_ma,watts,mj_per_frame
1.0,Menu_Title,60.0,16.67,16.50,18.20,21.00,98.3,4.20,2.10,6.80,32.0,68.0,45.0,450,120,42,88,612,95,31.2,4.120,-850,3.502,58.367
2.0,Menu_Title,59.5,16.81,16.60,19.10,24.50,95.0,4.50,2.30,7.10,34.0,71.0,48.0,450,124,44,90,618,95,31.4,4.118,-870,3.583,60.218
# SUMMARY rows=2 fps_avg=59.8 fps_min=59.5 watts_avg=3.542 mj_per_frame_avg=59.292 pct_at_cap_avg=96.7 p99_avg=18.65 p99_worst=19.10
"""


def main() -> None:
    pl = parse_launcher_log(SAMPLE_LAUNCHER_LOG)
    assert pl["stages"]["unity_fetch"]["ms"] == 55120
    assert pl["stages"]["depot_download"]["status"] == "skipped"
    assert pl["stages"]["port_total"]["ms"] == 1102400
    assert pl["il2cpp"]["cpp_files"] == 950
    assert pl["libil2cpp"]["bytes"] == 315563224

    pc = parse_compile_log(SAMPLE_COMPILE_LOG)
    assert pc["cores"] == 8 and pc["jobs"] == 6
    assert pc["phases"]["phase_a_gen_cpp"]["seconds"] == 612
    assert pc["phases"]["phase_a_gen_cpp"]["rebuilt"] == 950
    assert pc["phases"]["phase_d_link"]["seconds"] == 9
    assert pc["total_seconds"] == 757

    pr = parse_perf_csv(SAMPLE_PERF_CSV)
    assert pr["sample_rows"] == 2
    assert abs(pr["fps_avg"] - 59.75) < 0.01
    assert pr["ms_p99_worst"] == 19.1
    assert pr["batt_temp_c_delta"] == 0.2
    assert pr["draw_calls_avg"] == 122.0
    assert pr["curr_ma_avg"] == 860.0
    assert pr["primary_scene"] == "Menu_Title"
    assert abs(pr["steady"]["fps_avg"] - 59.75) < 0.01

    ev = _parse_launch_events(
        "I/ActivityTaskManager: Displayed com.jakobkhansen.silksong/dev.silksong.shell.GameActivity for user 0: +2s410ms\n"
        "I/Unity: [PerfOverlay] enabled (draw=False minimal=False log=True)\n"
        "I/Unity: [BENCH] scene_loaded=Menu_Title t_ms=4321\n"
        "I/Unity: [BENCH] shader_warmup=Menu_Title ms=380\n"
    )
    assert ev["displayed_ms"] == 2410
    assert ev["first_scene_t_ms"] == 4321
    assert ev["shader_warmup_total_ms"] == 380
    assert ev["perf_overlay_enabled"] is True

    mi = _parse_meminfo("  Native Heap   512000\n  TOTAL PSS:   1048576   TOTAL RSS:   1228800\n")
    assert mi["total_pss_mb"] == 1024.0
    assert mi["native_heap_pss_mb"] == 500.0

    gx = _parse_gfxinfo("Total frames rendered: 1200\nJanky frames: 18 (1.50%)\n50th percentile: 8ms\n99th percentile: 19ms\n")
    assert gx["janky_pct"] == 1.5
    assert gx["p99_ms"] == 19

    # Test compare_files + renderers
    with tempfile.TemporaryDirectory() as td:
        p1 = Path(td) / "base.json"
        p2 = Path(td) / "cand.json"
        p1.write_text(json.dumps({"kind": "runtime", "label": "base", "git": {"sha": "aaa"}, "perf": {"fps_avg": 50.0, "ms_p99_avg": 24.0}}))
        p2.write_text(json.dumps({"kind": "runtime", "label": "cand", "git": {"sha": "bbb"}, "perf": {"fps_avg": 60.0, "ms_p99_avg": 18.0}}))
        b, c, rows = compare_files(p1, p2)
        assert len(rows) == 2
        assert all(r.verdict == "BETTER" for r in rows)
        md = render_markdown(b, c, rows)
        assert "BETTER" in md
        h = render_html(b, c, rows)
        assert "SilksongAndroid Benchmark Diff" in h

    print("All benchmark parser & comparator tests PASSED.")


if __name__ == "__main__":
    main()
