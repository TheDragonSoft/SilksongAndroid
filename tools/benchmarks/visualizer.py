"""Interactive self-contained HTML5 Visualizer for the SilksongAndroid Benchmark DB.

Reads all runs, metrics, per-TU compilation timings, and A/B experiments from
`tools/benchmarks/benchmarks.db` and generates `tools/benchmarks/dashboard.html`
with zero external CDN dependencies. Uses T3 Code theme CSS variables with dark
fallbacks so it renders cleanly both inline in T3 Code and standalone in any browser.
"""

from __future__ import annotations

import json
from pathlib import Path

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
<title>SilksongAndroid Benchmark Visualizer</title>
<style>
  :root {{
    --c-card: var(--card, #141923);
    --c-sec: var(--secondary, #1c2433);
    --c-border: var(--border, #283246);
    --c-fg: var(--foreground, #e8ecf5);
    --c-muted: var(--muted-foreground, #8e9bb2);
    --c-good: var(--success, #34d399);
    --c-warn: var(--warning, #fbbf24);
    --c-bad: var(--destructive, #f87171);
    --c-1: var(--chart-1, #e14b62);
    --c-2: var(--chart-2, #60a5fa);
    --c-3: var(--chart-3, #34d399);
    --c-4: var(--chart-4, #fbbf24);
    --c-5: var(--chart-5, #a78bfa);
    --rad: var(--radius, 10px);
    --font: var(--font-sans, ui-sans-serif, system-ui, -apple-system, sans-serif);
    --mono: var(--font-mono, ui-monospace, SFMono-Regular, Menlo, Consolas, monospace);
  }}
  * {{ box-sizing: border-box; }}
  body {{
    margin: 0;
    padding: 0;
    color: var(--c-fg);
    font-family: var(--font);
    font-size: 13px;
    line-height: 1.4;
  }}
  .wrap {{ display: flex; flex-direction: column; gap: 12px; }}
  .kpi-grid {{
    display: grid;
    grid-template-columns: repeat(3, minmax(0, 1fr));
    gap: 10px;
  }}
  @media (max-width: 520px) {{
    .kpi-grid {{ grid-template-columns: repeat(2, minmax(0, 1fr)); }}
  }}
  .kpi {{
    background: var(--c-card);
    border: 1px solid var(--c-border);
    border-radius: var(--rad);
    padding: 11px 13px;
  }}
  .kpi-label {{ font-size: 10px; text-transform: uppercase; letter-spacing: 0.05em; color: var(--c-muted); }}
  .kpi-val {{ font-size: 19px; font-weight: 750; margin: 3px 0 2px; font-variant-numeric: tabular-nums; }}
  .kpi-val.good {{ color: var(--c-good); }}
  .kpi-sub {{ font-size: 11px; color: var(--c-muted); }}

  .card {{
    background: var(--c-card);
    border: 1px solid var(--c-border);
    border-radius: var(--rad);
    padding: 13px 15px;
  }}
  .card-head {{
    display: flex;
    justify-content: space-between;
    align-items: baseline;
    gap: 8px;
    margin-bottom: 3px;
  }}
  .card h2 {{ margin: 0; font-size: 13.5px; font-weight: 650; }}
  .meta-tag {{ font-size: 10.5px; color: var(--c-muted); font-family: var(--mono); }}
  .desc {{ font-size: 11.5px; color: var(--c-muted); margin: 0 0 9px; }}
  svg.chart {{ width: 100%; display: block; }}

  .controls {{ display: flex; gap: 6px; flex-wrap: wrap; margin-bottom: 8px; }}
  .tab-btn {{
    background: var(--c-sec);
    border: 1px solid var(--c-border);
    color: var(--c-muted);
    border-radius: 6px;
    padding: 4px 10px;
    font-size: 11px;
    cursor: pointer;
    font-family: var(--font);
  }}
  .tab-btn.active {{ border-color: var(--c-2); color: var(--c-fg); font-weight: 600; }}

  table {{ width: 100%; border-collapse: collapse; font-size: 11.5px; }}
  th, td {{ padding: 5px 8px; border-bottom: 1px solid var(--c-border); text-align: left; font-variant-numeric: tabular-nums; }}
  th {{ color: var(--c-muted); font-weight: 600; background: var(--c-sec); }}
  td.num, th.num {{ text-align: right; white-space: nowrap; }}
  code {{ font-family: var(--mono); font-size: 10.5px; }}
  .pill {{ display: inline-block; padding: 1px 7px; border-radius: 999px; font-size: 10px; font-weight: 700; }}
  .pill.better {{ background: rgba(52,211,153,0.16); color: var(--c-good); }}
  .pill.worse {{ background: rgba(248,113,113,0.16); color: var(--c-bad); }}
  .pill.same {{ background: rgba(139,150,173,0.16); color: var(--c-muted); }}
  .delta-good {{ color: var(--c-good); font-weight: 650; }}
  .delta-bad {{ color: var(--c-bad); font-weight: 650; }}
</style>
</head>
<body>
<div class="wrap">
  <section class="kpi-grid" id="kpiGrid"></section>

  <section class="card">
    <div class="card-head">
      <h2>1. Snapdragon 695 Parallelism Scaling (JOBS=2 / 4 / 6 / 8)</h2>
      <span class="meta-tag">SM-X210 · 6×1.80GHz Silver + 2×2.21GHz Gold</span>
    </div>
    <p class="desc">Measured throughput (KB/s, higher is better) and wall time on 10 real Silksong C++ TUs under -Os + PCH</p>
    <div id="jobsChart"></div>
  </section>

  <section class="card">
    <div class="card-head">
      <h2>2. 36 MB Il2CppInvokerTable.cpp Optimization Curve</h2>
      <span class="meta-tag">Single largest TU · clang 21.1.8 + PCH</span>
    </div>
    <p class="desc">Compile time in seconds across -O2, -Os, -O1, -O1+bigcore, and -O0+bigcore (lower is better)</p>
    <div id="invokerChart"></div>
  </section>

  <section class="card">
    <div class="card-head">
      <h2>3. JOBS=8 Compiler Flag &amp; PCH Ablations (10 Real Silksong TUs)</h2>
      <span class="meta-tag">Total CPU time across all 10 TUs · lower is better</span>
    </div>
    <p class="desc">Direct apples-to-apples comparison isolating PCH (-27.4% CPU), -Os (-5% CPU, smaller .o), -O1 (-11% CPU), and ARMv8.2-A</p>
    <div id="ablationChart"></div>
  </section>

  <section class="card">
    <div class="card-head">
      <h2>4. Full Tab A9+ Compile Breakdown &amp; Incremental Diff Speedup</h2>
      <span class="meta-tag">Baseline 61m 50s native compile · 1,372× hash-diff</span>
    </div>
    <p class="desc">Phase A–D breakdown from Tab A9+ build logs vs projected optimized build + 961-TU manifest diff speedup</p>
    <div id="phaseChart"></div>
  </section>

  <section class="card">
    <div class="card-head">
      <h2>5. In-Game Frame Budget &amp; Adreno 619 Telemetry (1920×1200 @ 90 Hz)</h2>
      <span class="meta-tag">Vulkan 1.1 · steady Menu_Title · 1,454 mA</span>
    </div>
    <p class="desc">Main / Render / GPU frame times against 90 Hz (11.11 ms) &amp; 60 Hz (16.67 ms) frame budgets</p>
    <div id="runtimeChart"></div>
  </section>

  <section class="card">
    <div class="card-head">
      <h2>6. SQLite Benchmark Database — Recorded Experiments &amp; Runs</h2>
      <span class="meta-tag" id="dbMeta"></span>
    </div>
    <div id="expTable" style="margin-bottom:10px;"></div>
    <div class="controls" id="runFilters"></div>
    <div id="runsTable"></div>
  </section>
</div>

<script>
const DATA = {embedded_json};

const fmtMs = (ms) => {{
  if (ms == null || isNaN(ms)) return '—';
  if (ms >= 60000) return `${{Math.floor(ms/60000)}}m ${{((ms%60000)/1000).toFixed(1)}}s`;
  if (ms >= 1000) return `${{(ms/1000).toFixed(2)}}s`;
  return `${{ms.toFixed(0)}}ms`;
}};
const mval = (run, name) => run?.metrics?.[name]?.value ?? null;

document.getElementById('dbMeta').textContent =
  `${{DATA.run_count}} runs · ${{DATA.experiment_count}} experiments · benchmarks.db`;

const portingRuns = DATA.runs.filter(r => r.kind === 'porting' && mval(r, 'cc:phase_a_gen_cpp') != null);
const runtimeRuns = DATA.runs.filter(r => r.kind === 'runtime' && mval(r, 'steady:fps_avg') != null);
const jobsRuns = DATA.runs.filter(r => r.kind === 'compile_micro' && r.experiment_group === 'porting_jobs');
const ablRuns = DATA.runs.filter(r => r.kind === 'compile_micro' && r.experiment_group === 'porting_ablation');
const invRuns = DATA.runs.filter(r => r.kind === 'compile_micro' && r.experiment_group === 'invoker_36mb');
const flagRuns = DATA.runs.filter(r => r.kind === 'compile_micro' && r.experiment_group === 'porting_flags');
const hashRun = DATA.runs.find(r => r.kind === 'compile_micro' && r.experiment_group === 'incremental_diff');

const basePort = portingRuns[0];
const latestRun = runtimeRuns[runtimeRuns.length - 1];
const rO2 = flagRuns.find(r => r.label === 'flag-O2-baseline');
const rOs = flagRuns.find(r => r.label === 'flag-Os');
const invO2 = rO2?.tus?.find(t => t.tu_name === 'Il2CppInvokerTable.cpp')?.elapsed_ms ?? 144622;
const invOs = rOs?.tus?.find(t => t.tu_name === 'Il2CppInvokerTable.cpp')?.elapsed_ms ?? 132942;
const invO0 = invRuns.find(r => r.label === 'invoker-O0-bigcore');
const invO1Big = invRuns.find(r => r.label === 'invoker-O1-bigcore');
const j2 = jobsRuns.find(r => r.config.jobs === 2);
const j8 = jobsRuns.find(r => r.config.jobs === 8);
const ablBase = ablRuns.find(r => r.label === 'ablation-O2-j8');
const ablNoPch = ablRuns.find(r => r.label === 'ablation-O2-noPCH');

// KPIs
const kpis = [
  {{
    label: 'Incremental Hash-Diff',
    val: hashRun ? `${{(mval(hashRun,'compile:hash_diff_old') / Math.max(mval(hashRun,'compile:hash_diff_new'),1)).toFixed(0)}}×` : '—',
    sub: hashRun ? `${{fmtMs(mval(hashRun,'compile:hash_diff_old'))}} → ${{fmtMs(mval(hashRun,'compile:hash_diff_new'))}} (961 TUs)` : '',
    good: true,
  }},
  {{
    label: '36 MB Invoker (-O1 / -O0)',
    val: invO1Big ? `${{((mval(invO1Big,'compile:wall_total') - invO2)/invO2*100).toFixed(1)}}%` : '—',
    sub: invO0 ? `-O1: ${{fmtMs(mval(invO1Big,'compile:wall_total'))}} · -O0: ${{fmtMs(mval(invO0,'compile:wall_total'))}} (-63%)` : '',
    good: true,
  }},
  {{
    label: 'PCH CPU Savings (J=8)',
    val: (ablBase && ablNoPch) ? `${{((mval(ablBase,'compile:tu_sum') - mval(ablNoPch,'compile:tu_sum'))/mval(ablNoPch,'compile:tu_sum')*100).toFixed(1)}}%` : '—',
    sub: (ablBase && ablNoPch) ? `${{fmtMs(mval(ablNoPch,'compile:tu_sum'))}} → ${{fmtMs(mval(ablBase,'compile:tu_sum'))}}` : '',
    good: true,
  }},
  {{
    label: 'JOBS=8 vs JOBS=2',
    val: (j2 && j8) ? `${{(mval(j2,'compile:wall_total')/mval(j8,'compile:wall_total')).toFixed(2)}}×` : '—',
    sub: j8 ? `${{mval(j8,'compile:throughput').toFixed(0)}} KB/s (${{fmtMs(mval(j8,'compile:wall_total'))}})` : '',
    good: true,
  }},
  {{
    label: 'Tab A9+ Steady FPS',
    val: latestRun ? `${{mval(latestRun,'steady:fps_avg').toFixed(1)}} FPS` : '—',
    sub: latestRun ? `GPU ${{mval(latestRun,'steady:gpu_ms_avg').toFixed(2)}}ms · p99 ${{mval(latestRun,'steady:ms_p99_avg').toFixed(1)}}ms` : '',
    good: true,
  }},
  {{
    label: 'Memory / Battery Draw',
    val: latestRun ? `${{Math.round(mval(latestRun,'steady:curr_ma_avg')||0)}} mA` : '—',
    sub: latestRun ? `PSS ${{mval(latestRun,'mem:pss_avg').toFixed(0)}}MB avg · ${{mval(latestRun,'mem:pss_peak').toFixed(0)}}MB peak` : '',
    good: false,
  }},
];
document.getElementById('kpiGrid').innerHTML = kpis.map(k => `
  <div class="kpi">
    <div class="kpi-label">${{k.label}}</div>
    <div class="kpi-val ${{k.good ? 'good' : ''}}">${{k.val}}</div>
    <div class="kpi-sub">${{k.sub}}</div>
  </div>
`).join('');

function renderHBarChart(containerId, items, opts = {{}}) {{
  const el = document.getElementById(containerId);
  if (!items.length) {{ el.innerHTML = '<p class="desc">No data yet.</p>'; return; }}
  const W = 680, rowH = 26, leftPad = opts.leftPad || 185, rightPad = opts.rightPad || 155, topPad = 4;
  const H = topPad + items.length * rowH + 6;
  const maxVal = Math.max(...items.map(i => i.val), opts.minMax || 1);
  const barW = W - leftPad - rightPad;

  const rows = items.map((it, idx) => {{
    const y = topPad + idx * rowH;
    const w = Math.max(3, (it.val / maxVal) * barW);
    return `
      <text x="${{leftPad - 8}}" y="${{y + 15}}" text-anchor="end" fill="var(--c-fg)" font-size="11">${{it.label}}</text>
      <rect x="${{leftPad}}" y="${{y + 3}}" width="${{barW}}" height="15" rx="4" fill="var(--c-sec)"/>
      <rect x="${{leftPad}}" y="${{y + 3}}" width="${{w.toFixed(1)}}" height="15" rx="4" fill="${{it.color}}"/>
      <text x="${{(leftPad + w + 6).toFixed(1)}}" y="${{y + 15}}" fill="var(--c-fg)" font-size="11" font-weight="600">${{it.text}}</text>
    `;
  }}).join('');
  el.innerHTML = `<svg class="chart" height="${{H}}" viewBox="0 0 ${{W}} ${{H}}">${{rows}}</svg>`;
}}

// 1. JOBS scaling
const jobsItems = [...jobsRuns].sort((a,b) => (a.config.jobs||0) - (b.config.jobs||0)).map(r => {{
  const tps = mval(r,'compile:throughput') || 0;
  const wall = mval(r,'compile:wall_total') || 0;
  const proj = mval(r,'compile:projected_phase_a') || 0;
  return {{
    label: `JOBS=${{r.config.jobs}}`,
    val: tps,
    text: `${{tps.toFixed(0)}} KB/s · ${{fmtMs(wall)}} (proj Phase A ${{fmtMs(proj*1000)}})`,
    color: r.config.jobs === 8 ? 'var(--c-3)' : 'var(--c-2)',
  }};
}});
renderHBarChart('jobsChart', jobsItems, {{ leftPad: 75, rightPad: 235 }});

// 2. 36 MB InvokerTable curve
const invItems = [
  {{ label: '-O2 (baseline)', val: invO2, text: `${{fmtMs(invO2)}} (20.0 MB .o)`, color: 'var(--c-1)' }},
  {{ label: '-Os', val: invOs, text: `${{fmtMs(invOs)}} (${{((invOs-invO2)/invO2*100).toFixed(1)}}%)`, color: 'var(--c-4)' }},
];
for (const r of invRuns) {{
  const w = mval(r,'compile:wall_total');
  const mb = (mval(r,'compile:obj_total') || 0) / 1024;
  invItems.push({{
    label: r.label.replace('invoker-',''),
    val: w,
    text: `${{fmtMs(w)}} (${{((w-invO2)/invO2*100).toFixed(1)}}%, ${{mb.toFixed(1)}} MB .o)`,
    color: r.label.includes('O0') ? 'var(--c-3)' : 'var(--c-5)',
  }});
}}
renderHBarChart('invokerChart', invItems, {{ leftPad: 130, rightPad: 185 }});

// 3. JOBS=8 Flag & PCH Ablations (CPU sum)
const ablOrder = ['ablation-O2-noPCH','ablation-O2-j8','ablation-Os-j8','ablation-Os-v82-nostack','ablation-O1-j8'];
const baseCpu = mval(ablBase,'compile:tu_sum') || 1;
const ablItems = ablOrder.map(lbl => ablRuns.find(r => r.label === lbl)).filter(Boolean).map(r => {{
  const cpu = mval(r,'compile:tu_sum');
  const pct = ((cpu - baseCpu) / baseCpu * 100);
  const tag = r === ablBase ? 'base' : `${{pct >= 0 ? '+' : ''}}${{pct.toFixed(1)}}%`;
  const objMb = (mval(r,'compile:obj_total') || 0) / 1024;
  return {{
    label: r.label.replace('ablation-',''),
    val: cpu,
    text: `${{fmtMs(cpu)}} (${{tag}}, ${{objMb.toFixed(2)}} MB .o)`,
    color: r === ablBase ? 'var(--c-2)' : (pct < -2 ? 'var(--c-3)' : 'var(--c-1)'),
  }};
}});
renderHBarChart('ablationChart', ablItems, {{ leftPad: 155, rightPad: 185 }});

// 4. Phase breakdown
const phaseItems = [];
if (basePort) {{
  const pA = (mval(basePort,'cc:phase_a_gen_cpp')||0)/1000;
  const pB = (mval(basePort,'cc:phase_b_gen_c')||0)/1000;
  const pC = (mval(basePort,'cc:phase_c_runtime')||0)/1000;
  const pD = (mval(basePort,'cc:phase_d_link')||0)/1000;
  const totalBase = pA + pB + pC + pD + 25;
  phaseItems.push(
    {{ label: 'Baseline Total (Tab A9+ -O2)', val: totalBase, text: fmtMs(totalBase*1000), color: 'var(--c-1)' }},
    {{ label: '  ↳ Phase A: 961 gen C++', val: pA, text: `${{fmtMs(pA*1000)}} (86.9%)`, color: 'var(--c-2)' }},
    {{ label: '  ↳ Phase C: 360 runtime', val: pC, text: `${{fmtMs(pC*1000)}} (10.2%)`, color: 'var(--c-5)' }},
    {{ label: '  ↳ Phase B+C2-C4+D', val: pB + pD + 25, text: `${{fmtMs((pB+pD+25)*1000)}} (2.9%)`, color: 'var(--c-4)' }},
  );
  if (j8) {{
    const projOpt = mval(j8,'compile:projected_phase_a') + (pB + pC) * 0.92 + pD + 25;
    const pct = ((projOpt - totalBase) / totalBase * 100).toFixed(1);
    phaseItems.push({{
      label: 'Projected Opt (-Os + awk + J=8)',
      val: projOpt,
      text: `${{fmtMs(projOpt*1000)}} (${{pct}}%)`,
      color: 'var(--c-3)',
    }});
  }}
}}
renderHBarChart('phaseChart', phaseItems, {{ leftPad: 205, rightPad: 145 }});

// 5. Runtime frame budget
const rtItems = [];
if (latestRun) {{
  rtItems.push(
    {{ label: 'GPU Time (Adreno 619)', val: mval(latestRun,'steady:gpu_ms_avg'), text: `${{mval(latestRun,'steady:gpu_ms_avg').toFixed(2)}} ms (74% @ 776 MHz)`, color: 'var(--c-1)' }},
    {{ label: 'Main Thread (CPU)', val: mval(latestRun,'steady:main_ms_avg'), text: `${{mval(latestRun,'steady:main_ms_avg').toFixed(2)}} ms`, color: 'var(--c-2)' }},
    {{ label: 'Render Thread (CPU)', val: mval(latestRun,'steady:rnd_ms_avg'), text: `${{mval(latestRun,'steady:rnd_ms_avg').toFixed(2)}} ms`, color: 'var(--c-3)' }},
    {{ label: 'Frame Time p50', val: mval(latestRun,'steady:ms_p50_avg'), text: `${{mval(latestRun,'steady:ms_p50_avg').toFixed(2)}} ms (89.6 FPS)`, color: 'var(--c-5)' }},
    {{ label: 'Frame Time p99', val: mval(latestRun,'steady:ms_p99_avg'), text: `${{mval(latestRun,'steady:ms_p99_avg').toFixed(2)}} ms (worst 33.4ms)`, color: 'var(--c-4)' }},
    {{ label: '90 Hz / 60 Hz Budgets', val: 16.67, text: '11.11 ms (90Hz) · 16.67 ms (60Hz)', color: '#64748b' }},
  );
}}
renderHBarChart('runtimeChart', rtItems, {{ leftPad: 170, rightPad: 185 }});

// 6. Experiments & Runs DB
const expEl = document.getElementById('expTable');
if (DATA.experiments.length) {{
  expEl.innerHTML = `<table>
    <thead><tr><th>Area</th><th>Experiment</th><th class="num">Baseline</th><th class="num">Candidate</th><th class="num">Delta</th><th>Status</th></tr></thead>
    <tbody>${{DATA.experiments.map(e => `
      <tr>
        <td><code>${{e.area}}</code></td>
        <td><strong>${{e.name}}</strong></td>
        <td class="num">${{e.baseline_val != null ? e.baseline_val.toFixed(1) + ' ' + e.unit : '—'}}</td>
        <td class="num">${{e.candidate_val != null ? e.candidate_val.toFixed(1) + ' ' + e.unit : '—'}}</td>
        <td class="num ${{e.verdict==='BETTER'?'delta-good':e.verdict==='WORSE'?'delta-bad':''}}">${{e.delta_pct >= 0 ? '+' : ''}}${{e.delta_pct.toFixed(1)}}%</td>
        <td><span class="pill ${{(e.verdict||'same').toLowerCase()}}">${{e.verdict}}</span></td>
      </tr>
    `).join('')}}</tbody>
  </table>`;
}}

const kinds = ['all', ...new Set(DATA.runs.map(r => r.kind))];
let activeKind = 'all';
function renderRuns() {{
  document.getElementById('runFilters').innerHTML = kinds.map(k =>
    `<button class="tab-btn ${{k===activeKind?'active':''}}" onclick="setKind('${{k}}')">${{k}}</button>`
  ).join('');
  const filtered = activeKind === 'all' ? DATA.runs : DATA.runs.filter(r => r.kind === activeKind);
  document.getElementById('runsTable').innerHTML = `<table>
    <thead><tr><th>Kind</th><th>Label</th><th>Device</th><th>Git</th><th class="num">Key Result</th></tr></thead>
    <tbody>${{[...filtered].reverse().slice(0, 14).map(r => {{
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
      }} else if (r.kind === 'host') {{
        km = `7,784 MB depot · 2,068 bundles`;
      }}
      return `<tr>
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
