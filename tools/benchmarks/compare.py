"""A/B benchmark comparator and Markdown + HTML report generator."""

from __future__ import annotations

import html
import json
from dataclasses import dataclass
from pathlib import Path
from typing import Any


@dataclass(frozen=True)
class MetricRow:
    name: str
    unit: str
    baseline: float
    candidate: float
    lower_is_better: bool

    @property
    def delta(self) -> float:
        return self.candidate - self.baseline

    @property
    def pct(self) -> float:
        if self.baseline == 0:
            return 0.0
        return (self.delta / self.baseline) * 100.0

    @property
    def verdict(self) -> str:
        if abs(self.pct) < 1.0:
            return "SAME"
        improved = self.delta < 0 if self.lower_is_better else self.delta > 0
        return "BETTER" if improved else "WORSE"


def _flatten_metrics(data: dict[str, Any]) -> list[tuple[str, str, float, bool]]:
    """Return list of (metric_name, unit, value, lower_is_better)."""
    kind = data.get("kind")
    out: list[tuple[str, str, float, bool]] = []

    def add(name: str, unit: str, val: Any, lower: bool = True) -> None:
        if isinstance(val, (int, float)) and not isinstance(val, bool):
            out.append((name, unit, float(val), lower))

    if kind == "host":
        tb = data.get("tool_builds") or {}
        for k, v in tb.items():
            add(f"build:{k}", "ms", v.get("build_ms"), True)
        sh = data.get("bundle_surgery_shaders") or {}
        add("shaders:total", "ms", sh.get("total_ms"), True)
        add("shaders:throughput", "MB/s", sh.get("throughput_mb_per_s"), False)
        for fname, finfo in (sh.get("files") or {}).items():
            add(f"shaders:{fname}", "ms", finfo.get("ms"), True)
        norm = data.get("bundle_surgery_normalize") or {}
        add("normalize:total", "ms", norm.get("total_ms"), True)
        rt = data.get("bundle_surgery_retarget") or {}
        add("retarget:total", "ms", rt.get("total_ms"), True)
        add("retarget:rate", "bundles/s", rt.get("bundles_per_s"), False)
        add("retarget:throughput", "MB/s", rt.get("mb_per_s"), False)
        mw = data.get("mod_weaver_builtin") or {}
        add("mod_weaver:builtin", "ms", mw.get("total_ms"), True)
        for tname, tinfo in (data.get("unit_tests") or {}).items():
            add(f"test:{tname}", "ms", tinfo.get("ms"), True)

    elif kind == "porting":
        dp = data.get("depot_push") or {}
        add("depot_push:total", "ms", dp.get("push_ms"), True)
        add("depot_push:speed", "MB/s", dp.get("push_mb_per_s"), False)
        for sname, sinfo in (data.get("stages") or {}).items():
            if sinfo.get("status") != "skipped":
                add(f"stage:{sname}", "ms", sinfo.get("ms"), True)
        cp = data.get("compile_phases") or {}
        for pname, pinfo in (cp.get("phases") or {}).items():
            add(f"cc:{pname}", "ms", pinfo.get("ms"), True)
        add("cc:total", "ms", cp.get("total_ms"), True)
        art = data.get("artifacts") or {}
        if art.get("libil2cpp_so_bytes"):
            add("artifact:libil2cpp.so", "MB", art["libil2cpp_so_bytes"] / (1024 * 1024), True)
        if art.get("data_apk_bytes"):
            add("artifact:data.apk", "MB", art["data_apk_bytes"] / (1024 * 1024), True)

    elif kind == "runtime":
        ls = data.get("launch_summary") or {}
        add("launch:displayed_median", "ms", (ls.get("displayed_ms") or {}).get("median"), True)
        add("launch:am_total_median", "ms", (ls.get("am_total_time_ms") or {}).get("median"), True)
        add("launch:first_scene_median", "ms", (ls.get("first_scene_t_ms") or {}).get("median"), True)
        add("launch:shader_warmup_median", "ms", (ls.get("shader_warmup_total_ms") or {}).get("median"), True)
        p = data.get("perf") or {}
        st = p.get("steady") or {}
        add("steady:fps_avg", "fps", st.get("fps_avg"), False)
        add("steady:ms_p50_avg", "ms", st.get("ms_p50_avg"), True)
        add("steady:ms_p99_avg", "ms", st.get("ms_p99_avg"), True)
        add("steady:pct_at_cap_avg", "%", st.get("pct_at_cap_avg"), False)
        add("steady:main_ms_avg", "ms", st.get("main_ms_avg"), True)
        add("steady:rnd_ms_avg", "ms", st.get("rnd_ms_avg"), True)
        add("steady:gpu_ms_avg", "ms", st.get("gpu_ms_avg"), True)
        add("steady:gpu_pct_avg", "%", st.get("gpu_pct_avg"), True)
        add("steady:curr_ma_avg", "mA", st.get("curr_ma_avg"), True)
        add("perf:fps_avg", "fps", p.get("fps_avg"), False)
        add("perf:fps_min", "fps", p.get("fps_min"), False)
        add("perf:ms_avg", "ms", p.get("ms_avg"), True)
        add("perf:ms_p50_avg", "ms", p.get("ms_p50_avg"), True)
        add("perf:ms_p99_avg", "ms", p.get("ms_p99_avg"), True)
        add("perf:ms_p99_worst", "ms", p.get("ms_p99_worst"), True)
        add("perf:pct_at_cap_avg", "%", p.get("pct_at_cap_avg"), False)
        add("perf:main_ms_avg", "ms", p.get("main_ms_avg"), True)
        add("perf:rnd_ms_avg", "ms", p.get("rnd_ms_avg"), True)
        add("perf:gpu_ms_avg", "ms", p.get("gpu_ms_avg"), True)
        add("perf:draw_calls_avg", "dc", p.get("draw_calls_avg"), True)
        add("perf:setpass_avg", "sp", p.get("setpass_avg"), True)
        add("perf:unity_ram_mb_avg", "MB", p.get("unity_ram_mb_avg"), True)
        add("perf:curr_ma_avg", "mA", p.get("curr_ma_avg"), True)
        add("perf:watts_avg", "W", p.get("watts_avg"), True)
        add("perf:mj_per_frame_avg", "mJ", p.get("mj_per_frame_avg"), True)
        mi = data.get("meminfo") or {}
        add("mem:pss_avg", "MB", mi.get("total_pss_mb_avg"), True)
        add("mem:pss_peak", "MB", mi.get("total_pss_mb_peak"), True)
        gx = data.get("gfxinfo") or {}
        add("gfx:janky_pct", "%", gx.get("janky_pct"), True)
        add("gfx:p99_ms", "ms", gx.get("p99_ms"), True)

    elif kind == "apk":
        add("apk:total_build", "ms", data.get("total_ms"), True)
        for sname, ms in (data.get("steps_ms") or {}).items():
            add(f"apk:{sname}", "ms", ms, True)
        apk = data.get("apk") or {}
        add("apk:size", "MB", apk.get("mb"), True)

    return out


def compare_files(baseline_path: Path, candidate_path: Path) -> tuple[dict[str, Any], dict[str, Any], list[MetricRow]]:
    base = json.loads(baseline_path.read_text(encoding="utf-8"))
    cand = json.loads(candidate_path.read_text(encoding="utf-8"))
    if base.get("kind") != cand.get("kind"):
        raise ValueError(f"Cannot compare different benchmark kinds: {base.get('kind')} vs {cand.get('kind')}")

    base_map = {name: (unit, val, lower) for name, unit, val, lower in _flatten_metrics(base)}
    cand_map = {name: (unit, val, lower) for name, unit, val, lower in _flatten_metrics(cand)}

    rows: list[MetricRow] = []
    for name, (unit, bval, lower) in base_map.items():
        if name in cand_map:
            _, cval, _ = cand_map[name]
            rows.append(MetricRow(name=name, unit=unit, baseline=bval, candidate=cval, lower_is_better=lower))
    return base, cand, rows


def _fmt_val(val: float, unit: str) -> str:
    if unit == "ms" and val >= 1000:
        return f"{val / 1000.0:.2f}s"
    if abs(val) >= 100:
        return f"{val:.1f} {unit}"
    return f"{val:.2f} {unit}"


def render_markdown(base: dict[str, Any], cand: dict[str, Any], rows: list[MetricRow]) -> str:
    b_lbl = f"{base.get('label', 'baseline')} ({(base.get('git') or {}).get('sha', '?')})"
    c_lbl = f"{cand.get('label', 'candidate')} ({(cand.get('git') or {}).get('sha', '?')})"
    lines = [
        f"## SilksongAndroid Benchmark Diff ({base.get('kind')})",
        "",
        f"- **Baseline:** `{b_lbl}` ({base.get('timestamp', '')})",
        f"- **Candidate:** `{c_lbl}` ({cand.get('timestamp', '')})",
        "",
        "| Metric | Baseline | Candidate | Delta | % Change | Status |",
        "| --- | ---: | ---: | ---: | ---: | :---: |",
    ]
    for r in rows:
        sign = "+" if r.delta >= 0 else ""
        psign = "+" if r.pct >= 0 else ""
        badge = {"BETTER": "BETTER", "WORSE": "WORSE", "SAME": "~SAME"}[r.verdict]
        lines.append(
            f"| `{r.name}` | {_fmt_val(r.baseline, r.unit)} | {_fmt_val(r.candidate, r.unit)} "
            f"| {sign}{_fmt_val(r.delta, r.unit)} | {psign}{r.pct:.1f}% | **{badge}** |"
        )
    return "\n".join(lines) + "\n"


def render_html(base: dict[str, Any], cand: dict[str, Any], rows: list[MetricRow]) -> str:
    b_lbl = html.escape(f"{base.get('label', 'baseline')} ({(base.get('git') or {}).get('sha', '?')})")
    c_lbl = html.escape(f"{cand.get('label', 'candidate')} ({(cand.get('git') or {}).get('sha', '?')})")
    kind = html.escape(str(base.get("kind", "")))

    row_html = []
    for r in rows:
        cls = r.verdict.lower()
        psign = "+" if r.pct >= 0 else ""
        bar_w = min(100.0, abs(r.pct))
        row_html.append(
            f"<tr>"
            f"<td><code>{html.escape(r.name)}</code></td>"
            f"<td class='num'>{html.escape(_fmt_val(r.baseline, r.unit))}</td>"
            f"<td class='num'>{html.escape(_fmt_val(r.candidate, r.unit))}</td>"
            f"<td class='num {cls}'>{psign}{r.pct:.1f}%</td>"
            f"<td><div class='bar-wrap'><div class='bar {cls}' style='width:{bar_w:.1f}%'></div></div></td>"
            f"<td><span class='pill {cls}'>{r.verdict}</span></td>"
            f"</tr>"
        )

    return f"""<!doctype html>
<html lang="en">
<head>
<meta charset="utf-8" />
<title>SilksongAndroid Benchmark Comparison ({kind})</title>
<style>
  :root {{ color-scheme: dark; }}
  body {{ font-family: ui-sans-serif, system-ui, -apple-system, sans-serif; background: #0f1117; color: #e6e8ef; margin: 24px; }}
  h1 {{ font-size: 20px; margin: 0 0 8px; }}
  .meta {{ color: #9aa3b2; font-size: 13px; margin-bottom: 18px; }}
  table {{ width: 100%; border-collapse: collapse; background: #161a23; border-radius: 10px; overflow: hidden; }}
  th, td {{ padding: 10px 12px; border-bottom: 1px solid #232938; font-size: 13px; text-align: left; }}
  th {{ background: #1d2230; color: #b7c0d1; font-weight: 600; }}
  td.num, th.num {{ text-align: right; font-variant-numeric: tabular-nums; }}
  code {{ color: #d7e3ff; }}
  .better {{ color: #4ade80; }}
  .worse {{ color: #f87171; }}
  .same {{ color: #94a3b8; }}
  .bar-wrap {{ width: 120px; height: 8px; background: #232938; border-radius: 99px; overflow: hidden; }}
  .bar {{ height: 100%; border-radius: 99px; }}
  .bar.better {{ background: #22c55e; }}
  .bar.worse {{ background: #ef4444; }}
  .bar.same {{ background: #64748b; }}
  .pill {{ display: inline-block; padding: 2px 8px; border-radius: 99px; font-size: 11px; font-weight: 700; }}
  .pill.better {{ background: rgba(34,197,94,.16); color: #4ade80; }}
  .pill.worse {{ background: rgba(239,68,68,.16); color: #f87171; }}
  .pill.same {{ background: rgba(148,163,184,.16); color: #94a3b8; }}
</style>
</head>
<body>
  <h1>SilksongAndroid Benchmark Diff — {kind}</h1>
  <div class="meta">Baseline: <strong>{b_lbl}</strong> &nbsp;→&nbsp; Candidate: <strong>{c_lbl}</strong></div>
  <table>
    <thead>
      <tr><th>Metric</th><th class="num">Baseline</th><th class="num">Candidate</th><th class="num">% Change</th><th>Magnitude</th><th>Status</th></tr>
    </thead>
    <tbody>
      {"".join(row_html)}
    </tbody>
  </table>
</body>
</html>
"""
