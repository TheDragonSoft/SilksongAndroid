"""Interactive self-contained HTML5 Visualizer for the SilksongAndroid Benchmark DB.

Reads all runs, metrics, per-TU compilation timings, and A/B experiments from
`tools/benchmarks/benchmarks.db` and generates `tools/benchmarks/dashboard.html`
with zero external CDN dependencies (pure SVG/HTML/JS, works offline and renders
directly inside T3 Code via `html_preview` + `html_render`).
"""

from __future__ import annotations

import json
from pathlib import Path
from typing import Any

from common import BENCH_ROOT
from db import DB_PATH, export_dashboard_data

DEFAULT_HTML = BENCH_ROOT / "dashboard.html"


def generate_dashboard(db_path: Path = DB_PATH, out_html: Path = DEFAULT_HTML) -> Path:
    data = export_dashboard_data(db_path)
    embedded_json = json.dumps(data).replace("</", "<\\/")

    html_doc = f"""<!doctype html>
<html lang="en">
<head>
<meta charset="utf-8" />
<meta name="viewport" content="width=device-width, initial-scale=1" />
<title>SilksongAndroid Performance Telemetry & Benchmark Visualizer</title>
<style>
  :root {{
    color-scheme: dark;
    --bg: #0b0e14;
    --surface: #131823;
    --surface-2: #1a2130;
    --border: #252e42;
    --text: #e8ecf5;
    --muted: #8b96ad;
    --accent: #e14b62;
    --accent-2: #60a5fa;
    --good: #34d399;
    --warn: #fbbf24;
    --bad: #f87171;
    --purple: #a78bfa;
  }}
  * {{ box-sizing: border-box; }}
  body {{
    margin: 0;
    padding: 20px 24px 36px;
    background: radial-gradient(circle at top right, #1c1322 0%, var(--bg) 45%);
    color: var(--text);
    font-family: ui-sans-serif, system-ui, -apple-system, "Segoe UI", Roboto, sans-serif;
    line-height: 1.45;
  }}
  header {{
    display: flex;
    flex-wrap: wrap;
    justify-content: space-between;
    align-items: flex-end;
    gap: 12px;
    margin-bottom: 18px;
    padding-bottom: 14px;
    border-bottom: 1px solid var(--border);
  }}
  h1 {{
    margin: 0;
    font-size: 22px;
    font-weight: 700;
    letter-spacing: -0.02em;
  }}
  h1 span {{ color: var(--accent); }}
  .subtitle {{ color: var(--muted); font-size: 13px; margin-top: 3px; }}
  .badge-strip {{ display: flex; gap: 8px; flex-wrap: wrap; }}
  .badge {{
    background: var(--surface-2);
    border: 1px solid var(--border);
    border-radius: 999px;
    padding: 4px 10px;
    font-size: 12px;
    color: var(--muted);
  }}
  .badge strong {{ color: var(--text); }}

  .kpi-grid {{
    display: grid;
    grid-template-columns: repeat(auto-fit, minmax(185px, 1fr));
    gap: 12px;
    margin-bottom: 18px;
  }}
  .kpi {{
    background: var(--surface);
    border: 1px solid var(--border);
    border-radius: 12px;
    padding: 13px 15px;
    position: relative;
    overflow: hidden;
  }}
  .kpi::before {{
    content: "";
    position: absolute;
    left: 0; top: 0; right: 0; height: 3px;
    background: linear-gradient(90deg, var(--accent), var(--accent-2));
  }}
  .kpi.good::before {{ background: var(--good); }}
  .kpi-label {{ font-size: 11px; text-transform: uppercase; letter-spacing: 0.06em; color: var(--muted); }}
  .kpi-val {{ font-size: 24px; font-weight: 750; margin: 4px 0 2px; font-variant-numeric: tabular-nums; }}
  .kpi-sub {{ font-size: 12px; color: var(--muted); }}
  .delta-good {{ color: var(--good); font-weight: 600; }}
  .delta-bad {{ color: var(--bad); font-weight: 600; }}

  .grid-2 {{
    display: grid;
    grid-template-columns: repeat(auto-fit, minmax(460px, 1fr));
    gap: 16px;
    margin-bottom: 16px;
  }}
  .card {{
    background: var(--surface);
    border: 1px solid var(--border);
    border-radius: 12px;
    padding: 16px 18px;
  }}
  .card h2 {{
    margin: 0 0 4px;
    font-size: 15px;
    font-weight: 650;
  }}
  .card .desc {{
    font-size: 12px;
    color: var(--muted);
    margin-bottom: 12px;
  }}
  svg.chart {{ width: 100%; height: auto; display: block; }}

  .controls {{
    display: flex;
    gap: 8px;
    flex-wrap: wrap;
    margin-bottom: 10px;
  }}
  .tab-btn {{
    background: var(--surface-2);
    border: 1px solid var(--border);
    color: var(--muted);
    border-radius: 8px;
    padding: 5px 11px;
    font-size: 12px;
    cursor: pointer;
  }}
  .tab-btn.active {{
    background: rgba(225, 75, 98, 0.16);
    border-color: var(--accent);
    color: var(--text);
    font-weight: 600;
  }}

  table {{
    width: 100%;
    border-collapse: collapse;
    font-size: 12.5px;
  }}
  th, td {{
    padding: 8px 10px;
    border-bottom: 1px solid var(--border);
    text-align: left;
    font-variant-numeric: tabular-nums;
  }}
  th {{ color: var(--muted); font-weight: 600; background: var(--surface-2); }}
  td.num, th.num {{ text-align: right; }}
  code {{ color: #c7d7ff; font-size: 12px; }}
  .pill {{
    display: inline-block;
    padding: 2px 8px;
    border-radius: 999px;
    font-size: 11px;
    font-weight: 700;
  }}
  .pill.better {{ background: rgba(52,211,153,0.16); color: var(--good); }}
  .pill.worse {{ background: rgba(248,113,113,0.16); color: var(--bad); }}
  .pill.same {{ background: rgba(139,150,173,0.16); color: var(--muted); }}
  .legend {{
    display: flex; gap: 14px; flex-wrap: wrap; margin-top: 8px; font-size: 12px; color: var(--muted);
  }}
  .legend-dot {{
    display: inline-block; width: 10px; height: 10px; border-radius: 3px; margin-right: 5px; vertical-align: -1px;
  }}
</style>
</head>
<body>
<header>
  <div>
    <h1><span>SilksongAndroid</span> Benchmark Database &amp; Visualizer</h1>
    <div class="subtitle">Real Snapdragon 695 (Galaxy Tab A9+ SM-X210) porting compilation &amp; Adreno 619 runtime telemetry</div>
  </div>
  <div class="badge-strip" id="headerBadges"></div>
</header>

<section class="kpi-grid" id="kpiGrid"></section>

<section class="grid-2">
  <div class="card">
    <h2>Compiler Flag &amp; Strategy Sweep (Snapdragon 695)</h2>
    <div class="desc">Measured wall compile time on real Silksong C++ TUs vs resulting object size (lower is better)</div>
    <div id="flagChart"></div>
  </div>
  <div class="card">
    <h2>Parallelism (JOBS) Scaling &amp; Thermal Curve</h2>
    <div class="desc">Snapdragon 695 (6×1.80 GHz Silver + 2×2.21 GHz Gold) compile throughput across worker counts</div>
    <div id="jobsChart"></div>
  </div>
</section>

<section class="grid-2">
  <div class="card">
    <h2>On-Device Porting Compile Breakdown (Phase A–D)</h2>
    <div class="desc">Baseline 61m 50s native build on Tab A9+ vs measured &amp; projected optimized pipeline</div>
    <div id="phaseChart"></div>
  </div>
  <div class="card">
    <h2>In-Game Frame Budget &amp; Runtime Telemetry (Adreno 619)</h2>
    <div class="desc">Steady-state Main / Render / GPU thread time vs 90 Hz (11.11 ms) &amp; 60 Hz (16.67 ms) budgets</div>
    <div id="runtimeChart"></div>
  </div>
</section>

<section class="grid-2">
  <div class="card">
    <h2>Per-TU Compile Cost Distribution (Top Bottlenecks)</h2>
    <div class="desc">Comparing -O2 baseline vs optimized flags across real Silksong TUs including 36 MB Il2CppInvokerTable.cpp</div>
    <div id="tuChart"></div>
  </div>
  <div class="card">
    <h2>Recorded A/B Experiments &amp; Verdicts</h2>
    <div class="desc">Tracked in SQLite <code>tools/benchmarks/benchmarks.db</code></div>
    <div id="expTable"></div>
  </div>
</section>

<section class="card">
  <h2>All Benchmark Runs in Database</h2>
  <div class="desc">Filter by benchmark category — every JSON ingested into <code>benchmarks.db</code></div>
  <div class="controls" id="runFilters"></div>
  <div id="runsTable"></div>
</section>

<script>
const DATA = {embedded_json};

const fmtMs = (ms) => {{
  if (ms == null || isNaN(ms)) return '—';
  if (ms >= 60000) return `${{Math.floor(ms/60000)}}m ${{((ms%60000)/1000).toFixed(1)}}s`;
  if (ms >= 1000) return `${{(ms/1000).toFixed(2)}}s`;
  return `${{ms.toFixed(1)}}ms`;
}};
const mval = (run, name) => run?.metrics?.[name]?.value ?? null;

// Header badges
document.getElementById('headerBadges').innerHTML = `
  <div class="badge">Runs: <strong>${{DATA.run_count}}</strong></div>
  <div class="badge">Experiments: <strong>${{DATA.experiment_count}}</strong></div>
  <div class="badge">Generated: <strong>${{DATA.generated_at.replace('T',' ').replace('+00:00',' UTC')}}</strong></div>
`;

// Locate key runs
const portingRuns = DATA.runs.filter(r => r.kind === 'porting' && mval(r, 'cc:phase_a_gen_cpp') != null);
const runtimeRuns = DATA.runs.filter(r => r.kind === 'runtime' && mval(r, 'steady:fps_avg') != null);
const flagRuns = DATA.runs.filter(r => r.kind === 'compile_micro' && r.experiment_group === 'porting_flags');
const jobsRuns = DATA.runs.filter(r => r.kind === 'compile_micro' && r.experiment_group === 'porting_jobs');
const hashRun = DATA.runs.find(r => r.kind === 'compile_micro' && r.experiment_group === 'incremental_diff');

const basePort = portingRuns[0];
const baseRun = runtimeRuns[0];
const latestRun = runtimeRuns[runtimeRuns.length - 1];
const baseFlag = flagRuns.find(r => r.label.includes('O2')) || flagRuns[0];
const bestFlag = [...flagRuns].sort((a,b) => (mval(a,'compile:wall_total')||1e18) - (mval(b,'compile:wall_total')||1e18))[0];

// KPI cards
const kpis = [];
if (basePort) {{
  const totalS = (mval(basePort,'cc:phase_a_gen_cpp') + (mval(basePort,'cc:phase_b_gen_c')||0) + (mval(basePort,'cc:phase_c_runtime')||0) + (mval(basePort,'cc:phase_d_link')||0)) / 1000;
  kpis.push({{ label: 'Tab A9+ Baseline Compile', val: fmtMs(totalS*1000), sub: `Phase A = ${{fmtMs(mval(basePort,'cc:phase_a_gen_cpp'))}} (87%)`, cls: '' }});
}}
if (baseFlag && bestFlag && baseFlag !== bestFlag) {{
  const bMs = mval(baseFlag,'compile:wall_total');
  const cMs = mval(bestFlag,'compile:wall_total');
  const pct = ((cMs - bMs) / bMs * 100).toFixed(1);
  kpis.push({{ label: 'Best Compile Optimization', val: `${{pct}}%`, sub: `${{bestFlag.label}}: ${{fmtMs(cMs)}} vs ${{fmtMs(bMs)}}`, cls: 'good' }});
}}
if (hashRun) {{
  const oldMs = mval(hashRun,'compile:hash_diff_old');
  const newMs = mval(hashRun,'compile:hash_diff_new');
  const sx = (oldMs / Math.max(newMs, 1)).toFixed(0);
  kpis.push({{ label: 'Incremental Diff Speedup', val: `${{sx}}×`, sub: `${{fmtMs(oldMs)}} → ${{fmtMs(newMs)}} (961 TUs)`, cls: 'good' }});
}}
if (latestRun) {{
  kpis.push({{ label: 'Steady FPS (Tab A9+)', val: `${{mval(latestRun,'steady:fps_avg')?.toFixed(1)}} FPS`, sub: `${{mval(latestRun,'steady:pct_at_cap_avg')?.toFixed(1)}}% at cap · p99 ${{mval(latestRun,'steady:ms_p99_avg')?.toFixed(1)}}ms`, cls: 'good' }});
  kpis.push({{ label: 'Adreno 619 GPU Time', val: `${{mval(latestRun,'steady:gpu_ms_avg')?.toFixed(2)}} ms`, sub: `Main ${{mval(latestRun,'steady:main_ms_avg')?.toFixed(1)}}ms · Rnd ${{mval(latestRun,'steady:rnd_ms_avg')?.toFixed(1)}}ms`, cls: '' }});
  kpis.push({{ label: 'Battery Draw / PSS', val: `${{Math.round(mval(latestRun,'steady:curr_ma_avg')||0)}} mA`, sub: `PSS avg ${{mval(latestRun,'mem:pss_avg')?.toFixed(0)}} MB · peak ${{mval(latestRun,'mem:pss_peak')?.toFixed(0)}} MB`, cls: '' }});
}}
document.getElementById('kpiGrid').innerHTML = kpis.map(k => `
  <div class="kpi ${{k.cls}}">
    <div class="kpi-label">${{k.label}}</div>
    <div class="kpi-val">${{k.val}}</div>
    <div class="kpi-sub">${{k.sub}}</div>
  </div>
`).join('');

// Helper: Horizontal bar chart SVG
function renderHBarChart(containerId, items, opts = {{}}) {{
  const el = document.getElementById(containerId);
  if (!items.length) {{ el.innerHTML = '<div class="desc">No data recorded yet.</div>'; return; }}
  const W = 540, rowH = 34, leftPad = opts.leftPad || 155, rightPad = 95, topPad = 10;
  const H = topPad + items.length * rowH + 14;
  const maxVal = Math.max(...items.map(i => i.val), opts.minMax || 1);
  const barW = W - leftPad - rightPad;

  const rows = items.map((it, idx) => {{
    const y = topPad + idx * rowH;
    const w = Math.max(2, (it.val / maxVal) * barW);
    const col = it.color || '#60a5fa';
    return `
      <text x="${{leftPad - 8}}" y="${{y + 18}}" text-anchor="end" fill="#cbd5e1" font-size="11.5">${{it.label}}</text>
      <rect x="${{leftPad}}" y="${{y + 5}}" width="${{barW}}" height="18" rx="4" fill="#1b2333"/>
      <rect x="${{leftPad}}" y="${{y + 5}}" width="${{w.toFixed(1)}}" height="18" rx="4" fill="${{col}}"/>
      <text x="${{(leftPad + w + 6).toFixed(1)}}" y="${{y + 18}}" fill="#e8ecf5" font-size="11.5" font-weight="600">${{it.text}}</text>
    `;
  }}).join('');
  el.innerHTML = `<svg class="chart" viewBox="0 0 ${{W}} ${{H}}">${{rows}}</svg>` + (opts.footer || '');
}}

// Chart 1: Compiler Flag Sweep
const flagItems = flagRuns.map((r, i) => {{
  const wall = mval(r, 'compile:wall_total') || 0;
  const baseWall = mval(baseFlag, 'compile:wall_total') || wall;
  const objKb = mval(r, 'compile:obj_total') || 0;
  const pct = baseWall ? ((wall - baseWall) / baseWall * 100) : 0;
  const tag = r === baseFlag ? 'base' : `${{pct >= 0 ? '+' : ''}}${{pct.toFixed(0)}}%`;
  const color = r === baseFlag ? '#60a5fa' : (pct < -3 ? '#34d399' : (pct > 3 ? '#f87171' : '#94a3b8'));
  return {{
    label: r.label.replace(/^flag-/, ''),
    val: wall,
    text: `${{fmtMs(wall)}} (${{tag}}, ${{(objKb/1024).toFixed(1)}}MB)`,
    color,
  }};
}});
renderHBarChart('flagChart', flagItems, {{ leftPad: 150 }});

// Chart 2: JOBS Scaling
const jobsItems = [...jobsRuns].sort((a,b) => (a.config.jobs||0) - (b.config.jobs||0)).map(r => {{
  const wall = mval(r, 'compile:wall_total') || 0;
  const tps = mval(r, 'compile:throughput') || 0;
  const tempEnd = mval(r, 'compile:temp_end');
  return {{
    label: `JOBS=${{r.config.jobs}}`,
    val: tps,
    text: `${{tps.toFixed(0)}} KB/s (${{fmtMs(wall)}}${{tempEnd != null ? ', ' + tempEnd + '°C' : ''}})`,
    color: '#a78bfa',
  }};
}});
renderHBarChart('jobsChart', jobsItems, {{ leftPad: 80 }});

// Chart 3: Phase Breakdown
const phaseItems = [];
if (basePort) {{
  const pA = (mval(basePort,'cc:phase_a_gen_cpp')||0)/1000;
  const pB = (mval(basePort,'cc:phase_b_gen_c')||0)/1000;
  const pC = (mval(basePort,'cc:phase_c_runtime')||0)/1000;
  const pD = (mval(basePort,'cc:phase_d_link')||0)/1000;
  phaseItems.push(
    {{ label: 'Phase A (961 gen C++)', val: pA, text: fmtMs(pA*1000), color: '#e14b62' }},
    {{ label: 'Phase C (360 runtime)', val: pC, text: fmtMs(pC*1000), color: '#60a5fa' }},
    {{ label: 'Phase B (200 gen C)', val: pB, text: fmtMs(pB*1000), color: '#fbbf24' }},
    {{ label: 'Phase D (lld link)', val: pD, text: fmtMs(pD*1000), color: '#34d399' }},
  );
  if (bestFlag && baseFlag && bestFlag !== baseFlag) {{
    const ratio = mval(bestFlag,'compile:wall_total') / mval(baseFlag,'compile:wall_total');
    const projA = pA * ratio;
    phaseItems.push({{
      label: `Projected Phase A (${{bestFlag.label.replace(/^flag-/,'')}})`,
      val: projA,
      text: `${{fmtMs(projA*1000)}} (${{((ratio-1)*100).toFixed(1)}}%)`,
      color: '#34d399',
    }});
  }}
}}
renderHBarChart('phaseChart', phaseItems, {{ leftPad: 185 }});

// Chart 4: Runtime Frame Budget
const rtItems = [];
for (const r of runtimeRuns) {{
  const lbl = r.label.replace(/^baseline-tabA9plus-/, '');
  const g = mval(r, 'steady:gpu_ms_avg');
  const m = mval(r, 'steady:main_ms_avg');
  const rnd = mval(r, 'steady:rnd_ms_avg');
  const fps = mval(r, 'steady:fps_avg');
  const ma = mval(r, 'steady:curr_ma_avg');
  if (g != null) rtItems.push({{ label: `${{lbl}} · GPU`, val: g, text: `${{g.toFixed(2)}} ms (${{fps?.toFixed(1)}} FPS, ${{Math.round(ma||0)}}mA)`, color: '#e14b62' }});
  if (m != null) rtItems.push({{ label: `${{lbl}} · Main`, val: m, text: `${{m.toFixed(2)}} ms`, color: '#60a5fa' }});
  if (rnd != null) rtItems.push({{ label: `${{lbl}} · Render`, val: rnd, text: `${{rnd.toFixed(2)}} ms`, color: '#34d399' }});
}}
if (rtItems.length) {{
  rtItems.push({{ label: '90 Hz Frame Budget', val: 11.11, text: '11.11 ms', color: '#fbbf24' }});
  rtItems.push({{ label: '60 Hz Frame Budget', val: 16.67, text: '16.67 ms', color: '#475569' }});
}}
renderHBarChart('runtimeChart', rtItems, {{ leftPad: 170 }});

// Chart 5: Top TU comparison (baseline vs best)
const tuItems = [];
if (baseFlag && baseFlag.tus.length) {{
  const topTus = baseFlag.tus.slice(0, 6);
  const bestMap = Object.fromEntries((bestFlag?.tus || []).map(t => [t.name, t]));
  for (const t of topTus) {{
    tuItems.push({{
      label: `${{t.name.replace('.cpp','')}} (base)`,
      val: t.elapsed_ms,
      text: `${{fmtMs(t.elapsed_ms)}} (${{(t.src_bytes/1024).toFixed(0)}}KB)`,
      color: '#60a5fa',
    }});
    if (bestFlag && bestFlag !== baseFlag && bestMap[t.name]) {{
      const bt = bestMap[t.name];
      const d = ((bt.elapsed_ms - t.elapsed_ms) / Math.max(t.elapsed_ms, 1) * 100).toFixed(0);
      tuItems.push({{
        label: `↳ opt (${{bestFlag.label.replace(/^flag-/,'')}})`,
        val: bt.elapsed_ms,
        text: `${{fmtMs(bt.elapsed_ms)}} (${{d}}%)`,
        color: '#34d399',
      }});
    }}
  }}
}}
renderHBarChart('tuChart', tuItems, {{ leftPad: 190 }});

// Experiments table
const expEl = document.getElementById('expTable');
if (!DATA.experiments.length) {{
  expEl.innerHTML = '<div class="desc">No experiments recorded yet.</div>';
}} else {{
  expEl.innerHTML = `<table>
    <thead><tr><th>Area</th><th>Experiment</th><th class="num">Baseline</th><th class="num">Candidate</th><th class="num">Delta</th><th>Verdict</th></tr></thead>
    <tbody>${{DATA.experiments.map(e => `
      <tr>
        <td><code>${{e.area}}</code></td>
        <td><strong>${{e.name}}</strong><div class="desc" style="margin:2px 0 0">${{e.notes || e.hypothesis}}</div></td>
        <td class="num">${{e.baseline_val != null ? e.baseline_val.toFixed(1) + ' ' + e.unit : '—'}}</td>
        <td class="num">${{e.candidate_val != null ? e.candidate_val.toFixed(1) + ' ' + e.unit : '—'}}</td>
        <td class="num ${{e.verdict==='BETTER'?'delta-good':e.verdict==='WORSE'?'delta-bad':''}}">${{e.delta_pct >= 0 ? '+' : ''}}${{e.delta_pct.toFixed(1)}}%</td>
        <td><span class="pill ${{(e.verdict||'same').toLowerCase()}}">${{e.verdict}}</span></td>
      </tr>
    `).join('')}}</tbody>
  </table>`;
}}

// Filterable runs table
const kinds = ['all', ...new Set(DATA.runs.map(r => r.kind))];
let activeKind = 'all';
function renderRuns() {{
  document.getElementById('runFilters').innerHTML = kinds.map(k =>
    `<button class="tab-btn ${{k===activeKind?'active':''}}" onclick="setKind('${{k}}')">${{k}}</button>`
  ).join('');
  const filtered = activeKind === 'all' ? DATA.runs : DATA.runs.filter(r => r.kind === activeKind);
  document.getElementById('runsTable').innerHTML = `<table>
    <thead><tr><th>Timestamp</th><th>Kind</th><th>Label</th><th>Device</th><th>Git</th><th class="num">Key Metric</th></tr></thead>
    <tbody>${{[...filtered].reverse().map(r => {{
      let km = '—';
      if (r.kind === 'compile_micro') {{
        km = mval(r,'compile:hash_diff_old') != null
          ? `${{fmtMs(mval(r,'compile:hash_diff_old'))}} → ${{fmtMs(mval(r,'compile:hash_diff_new'))}}`
          : `${{fmtMs(mval(r,'compile:wall_total'))}} (${{(mval(r,'compile:throughput')||0).toFixed(0)}} KB/s)`;
      }} else if (r.kind === 'runtime') {{
        km = mval(r,'steady:fps_avg') != null
          ? `${{mval(r,'steady:fps_avg').toFixed(1)}} FPS · GPU ${{mval(r,'steady:gpu_ms_avg')?.toFixed(1)}}ms`
          : `Displayed ${{fmtMs(mval(r,'launch:displayed_median'))}}`;
      }} else if (r.kind === 'porting') {{
        km = mval(r,'cc:phase_a_gen_cpp') != null
          ? `Phase A ${{fmtMs(mval(r,'cc:phase_a_gen_cpp'))}}`
          : (mval(r,'stage:port_total') != null ? `Total ${{fmtMs(mval(r,'stage:port_total'))}}` : `Push ${{fmtMs(mval(r,'depot_push:total'))}}`);
      }} else if (r.kind === 'apk') {{
        km = `${{fmtMs(mval(r,'apk:total_build'))}} · ${{mval(r,'apk:size')?.toFixed(1)}} MB`;
      }}
      return `<tr>
        <td>${{(r.timestamp||'').slice(0,19).replace('T',' ')}}</td>
        <td><code>${{r.kind}}</code></td>
        <td><strong>${{r.label}}</strong></td>
        <td>${{r.device_model || '—'}}</td>
        <td><code>${{r.git_sha}}</code></td>
        <td class="num">${{km}}</td>
      </tr>`;
    }}).join('')}}</tbody>
  </table>`;
}}
window.setKind = (k) => {{ activeKind = k; renderRuns(); }};
renderRuns();
</script>
</body>
</html>
"""
    out_html.parent.mkdir(parents=True, exist_ok=True)
    out_html.write_text(html_doc, encoding="utf-8")
    return out_html
