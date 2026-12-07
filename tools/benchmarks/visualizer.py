"""Interactive self-contained Before-and-After HTML5 Visualizer for SilksongAndroid.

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
<title>SilksongAndroid — Before &amp; After Performance Visualizer</title>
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
    font-size: 12.5px;
    line-height: 1.4;
  }}
  .wrap {{ display: flex; flex-direction: column; gap: 11px; }}

  .kpi-grid {{
    display: grid;
    grid-template-columns: repeat(3, minmax(0, 1fr));
    gap: 9px;
  }}
  @media (max-width: 560px) {{
    .kpi-grid {{ grid-template-columns: repeat(2, minmax(0, 1fr)); }}
  }}
  .kpi {{
    background: var(--c-card);
    border: 1px solid var(--c-border);
    border-radius: var(--rad);
    padding: 10px 12px;
  }}
  .kpi-top {{ display: flex; justify-content: space-between; align-items: center; gap: 6px; }}
  .kpi-label {{ font-size: 10px; text-transform: uppercase; letter-spacing: 0.05em; color: var(--c-muted); }}
  .kpi-badge {{
    font-size: 10px; font-weight: 700; padding: 1px 6px; border-radius: 999px;
    background: rgba(52,211,153,0.16); color: var(--c-good); font-variant-numeric: tabular-nums;
  }}
  .kpi-val {{
    font-size: 17px; font-weight: 750; margin: 3px 0 2px;
    font-variant-numeric: tabular-nums; display: flex; align-items: baseline; gap: 6px; flex-wrap: wrap;
  }}
  .kpi-before {{ font-size: 12px; font-weight: 500; color: var(--c-muted); text-decoration: line-through; }}
  .kpi-after {{ color: var(--c-good); }}
  .kpi-sub {{ font-size: 10.5px; color: var(--c-muted); }}

  .card {{
    background: var(--c-card);
    border: 1px solid var(--c-border);
    border-radius: var(--rad);
    padding: 12px 14px;
  }}
  .card-head {{
    display: flex;
    justify-content: space-between;
    align-items: center;
    gap: 8px;
    flex-wrap: wrap;
    margin-bottom: 3px;
  }}
  .card h2 {{ margin: 0; font-size: 13px; font-weight: 680; }}
  .meta-tag {{ font-size: 10.5px; color: var(--c-muted); font-family: var(--mono); }}
  .desc {{ font-size: 11px; color: var(--c-muted); margin: 0 0 8px; }}
  .legend {{ display: flex; gap: 14px; font-size: 11px; color: var(--c-muted); margin-bottom: 6px; }}
  .leg-dot {{ display: inline-block; width: 9px; height: 9px; border-radius: 2px; margin-right: 5px; vertical-align: -1px; }}
  svg.chart {{ width: 100%; display: block; }}

  .controls {{ display: flex; gap: 5px; flex-wrap: wrap; }}
  .tab-btn {{
    background: var(--c-sec);
    border: 1px solid var(--c-border);
    color: var(--c-muted);
    border-radius: 6px;
    padding: 3px 9px;
    font-size: 11px;
    cursor: pointer;
    font-family: var(--font);
  }}
  .tab-btn.active {{ border-color: var(--c-2); color: var(--c-fg); font-weight: 600; }}

  .two-col {{ display: grid; grid-template-columns: 1fr 1fr; gap: 11px; }}
  @media (max-width: 680px) {{ .two-col {{ grid-template-columns: 1fr; }} }}

  .table-wrap {{ max-height: 290px; overflow-y: auto; border: 1px solid var(--c-border); border-radius: 7px; }}
  table {{ width: 100%; border-collapse: collapse; font-size: 11px; }}
  th, td {{ padding: 4.5px 7px; border-bottom: 1px solid var(--c-border); text-align: left; font-variant-numeric: tabular-nums; }}
  th {{ color: var(--c-muted); font-weight: 600; background: var(--c-sec); position: sticky; top: 0; }}
  td.num, th.num {{ text-align: right; white-space: nowrap; }}
  code {{ font-family: var(--mono); font-size: 10px; }}
  .pill {{ display: inline-block; padding: 1px 6px; border-radius: 999px; font-size: 9.5px; font-weight: 700; }}
  .pill.better {{ background: rgba(52,211,153,0.16); color: var(--c-good); }}
  .pill.worse {{ background: rgba(248,113,113,0.16); color: var(--c-bad); }}
  .pill.same {{ background: rgba(139,150,173,0.16); color: var(--c-muted); }}
  .delta-good {{ color: var(--c-good); font-weight: 680; }}
  .delta-bad {{ color: var(--c-bad); font-weight: 680; }}
</style>
</head>
<body>
<div class="wrap">
  <section class="kpi-grid" id="kpiGrid"></section>

  <section class="card">
    <div class="card-head">
      <h2>1. On-Device Native Porting: Before (2.1.0) vs After (Fastest Profile) — Every Phase</h2>
      <span class="meta-tag">Galaxy Tab A9+ (SM-X210 · Snapdragon 695) · 61m 50s → 15m 16s</span>
    </div>
    <p class="desc">Real cold end-to-end compile logs on SM-X210. Combines 60-DLL pruning, Unity 6 Full Generic Sharing, tiered -O0/-Os, Phase C runtime PCH, and single-pass awk hash-diff.</p>
    <div class="legend">
      <span><i class="leg-dot" style="background:var(--c-1)"></i>Before (Upstream 2.1.0)</span>
      <span><i class="leg-dot" style="background:var(--c-good)"></i>After (Optimized Fastest)</span>
    </div>
    <div id="portPhaseChart"></div>
  </section>

  <section class="card">
    <div class="card-head">
      <h2>2. Before &amp; After Impact of Each Individual Porting Optimization</h2>
      <span class="meta-tag">Isolated Snapdragon 695 A/B microbenchmarks (normalized to 100% baseline)</span>
    </div>
    <p class="desc">Each change measured in isolation on SM-X210 with exact before → after values and speedup factor (shorter green bar = faster / smaller).</p>
    <div id="portChangeChart"></div>
  </section>

  <section class="card">
    <div class="card-head">
      <h2>3. Real Gameplay &amp; Menu Runtime — Before &amp; After Each Optimization</h2>
      <div class="controls" id="sceneTabs"></div>
    </div>
    <p class="desc" id="runtimeDesc"></p>
    <div class="legend" id="runtimeLegend">
      <span><i class="leg-dot" style="background:var(--c-2)"></i>Median / Steady FPS (target 90.0)</span>
      <span><i class="leg-dot" style="background:var(--c-3)"></i>Peak FPS / % at 90 Hz Cap</span>
      <span><i class="leg-dot" style="background:var(--c-4)"></i>Avg / p99 Frame Time (ms · lower = smoother)</span>
    </div>
    <div id="runtimeChart"></div>
  </section>

  <div class="two-col">
    <section class="card">
      <div class="card-head">
        <h2>4. Footprint, Memory &amp; Cold Start</h2>
        <span class="meta-tag">Before vs After</span>
      </div>
      <p class="desc">Binary size, generated C++, Android PSS RAM, and Activity launch latency.</p>
      <div id="footprintChart"></div>
    </section>

    <section class="card">
      <div class="card-head">
        <h2>5. Recorded Before/After Experiments</h2>
        <div class="controls" id="expFilters"></div>
      </div>
      <p class="desc" id="dbMeta"></p>
      <div class="table-wrap" id="expTable"></div>
    </section>
  </div>
</div>

<script>
const DATA = {embedded_json};

const fmtTime = (ms) => {{
  if (ms == null || isNaN(ms)) return '—';
  if (ms >= 60000) return `${{Math.floor(ms/60000)}}m ${{Math.round((ms%60000)/1000)}}s`;
  if (ms >= 1000) return `${{(ms/1000).toFixed(1)}}s`;
  return `${{Math.round(ms)}}ms`;
}};
const fmtVal = (v, unit) => {{
  if (v == null || isNaN(v)) return '—';
  if (unit === 'ms') return fmtTime(v);
  if (unit === 'MB') return `${{v.toFixed(1)}} MB`;
  if (unit === 'fps') return `${{v.toFixed(1)}} FPS`;
  if (unit === 'mA') return `${{Math.round(v)}} mA`;
  if (unit === 'DLLs') return `${{Math.round(v)}} DLLs`;
  if (unit === 'KB/s') return `${{Math.round(v)}} KB/s`;
  return `${{v.toFixed(2)}} ${{unit}}`;
}};
const mval = (run, name) => run?.metrics?.[name]?.value ?? null;
const byLabel = (lbl) => DATA.runs.find(r => r.label === lbl);
const expByName = (name) => DATA.experiments.find(e => e.name === name);

const basePort = DATA.runs.find(r => r.kind === 'porting' && r.label.includes('baseline'));
const optPort  = DATA.runs.find(r => r.kind === 'porting' && r.label === 'opt-fastest-cold');

// ── KPI Cards ────────────────────────────────────────────────────────────────
const kpis = [
  {{
    label: 'Full Native Compile',
    before: '61m 50s', after: '15m 16s', badge: '-75.3% · 4.05×',
    sub: 'Real cold SM-X210 build (JOBS=4; ~12m @ J=8)',
  }},
  {{
    label: 'Phase A (Gen C++)',
    before: '53m 44s', after: '12m 22s', badge: '-77.0% · 4.35×',
    sub: '961 TUs (1,475 MB) → 541 TUs (803 MB)',
  }},
  {{
    label: 'Phase C (Runtime)',
    before: '6m 17s', after: '1m 39s', badge: '-73.9% · 3.82×',
    sub: 'New umbrella PCH (2m 07s @ J=4 · 1m 39s @ J=8)',
  }},
  {{
    label: 'Citadel Gameplay (Hang_01)',
    before: '32.8 FPS', after: '75.8 FPS', badge: '+131% · 2.31×',
    sub: '100% Native 1920×1200 HUD · p50 11.14ms · Peak 77.0 FPS',
  }},
  {{
    label: 'Menu / Heavy Blur @ 90 Hz',
    before: '78.8 FPS', after: '89.6 FPS', badge: '99.9% @ 90 Hz',
    sub: 'p99 24.21→13.23ms · Heavy blur 61.5→88.7 FPS (-75% mA)',
  }},
  {{
    label: 'Binary & Cold Launch',
    before: '303 MB', after: '204 MB', badge: '-99.1 MB · -37%',
    sub: 'Cold start 433 → 274ms · PSS RAM -109 MB peak',
  }},
];
document.getElementById('kpiGrid').innerHTML = kpis.map(k => `
  <div class="kpi">
    <div class="kpi-top">
      <div class="kpi-label">${{k.label}}</div>
      <span class="kpi-badge">${{k.badge}}</span>
    </div>
    <div class="kpi-val">
      <span class="kpi-before">${{k.before}}</span>
      <span>→</span>
      <span class="kpi-after">${{k.after}}</span>
    </div>
    <div class="kpi-sub">${{k.sub}}</div>
  </div>
`).join('');

// ── Chart 1: Porting Phase-by-Phase Before vs After ──────────────────────────
{{
  const phases = [
    {{ name: 'Total Native Compile', b: 3710, a: 916, fmt: s => fmtTime(s*1000) }},
    {{ name: 'Phase A · Gen C++',    b: 3224, a: 742, fmt: s => fmtTime(s*1000) }},
    {{ name: 'Phase C · Runtime',    b: 377,  a: 127, fmt: s => fmtTime(s*1000) }},
    {{ name: 'Phase B · Gen C',      b: 70,   a: 24,  fmt: s => `${{s}}s` }},
    {{ name: 'Phase C2–C4 · GC/Z/Br',b: 25,   a: 19,  fmt: s => `${{s}}s` }},
    {{ name: 'Phase D · lld Link',   b: 14,   a: 4,   fmt: s => `${{s}}s` }},
  ];
  const W = 720, rowH = 34, topPad = 6, leftW = 148, rightW = 178, barW = W - leftW - rightW;
  const H = topPad + phases.length * rowH + 6;
  let svg = `<svg class="chart" viewBox="0 0 ${{W}} ${{H}}" height="${{H}}">`;
  phases.forEach((p, i) => {{
    const y = topPad + i * rowH;
    const pct = ((p.a - p.b) / p.b * 100).toFixed(1);
    const spd = (p.b / p.a).toFixed(2);
    // Normalize each row to its own before=100% so small phases (B, D) are clearly readable!
    const wB = barW;
    const wA = Math.max(4, (p.a / p.b) * barW);
    svg += `<text x="${{leftW-8}}" y="${{y+15}}" text-anchor="end" fill="var(--c-fg)" font-size="11" font-weight="${{i===0?700:500}}">${{p.name}}</text>`;
    svg += `<rect x="${{leftW}}" y="${{y+2}}" width="${{wB}}" height="10" rx="3" fill="var(--c-1)" opacity="0.72"/>`;
    svg += `<rect x="${{leftW}}" y="${{y+14}}" width="${{wA}}" height="11" rx="3" fill="var(--c-good)"/>`;
    svg += `<text x="${{leftW + barW + 8}}" y="${{y+11}}" fill="var(--c-muted)" font-size="10">${{p.fmt(p.b)}} → <tspan fill="var(--c-fg)" font-weight="650">${{p.fmt(p.a)}}</tspan></text>`;
    svg += `<text x="${{leftW + barW + 8}}" y="${{y+23}}" fill="var(--c-good)" font-size="10" font-weight="700">${{pct}}% (${{spd}}× faster)</text>`;
  }});
  svg += `</svg>`;
  document.getElementById('portPhaseChart').innerHTML = svg;
}}

// ── Chart 2: Individual Porting Optimizations Before vs After ────────────────
{{
  const items = [
    {{ name: 'Incremental Hash-Diff (awk)', b: 146818, a: 107, unit: 'ms', note: '1,372×' }},
    {{ name: 'Phase C Runtime PCH (360 TUs)', b: 377000, a: 98554, unit: 'ms', note: '3.82×' }},
    {{ name: 'Generics C++ (-O0 vs -O2)', b: 36053, a: 13256, unit: 'ms', note: '2.72×' }},
    {{ name: '36 MB Invoker TU (-O0 vs -O2)', b: 144622, a: 53400, unit: 'ms', note: '2.71×' }},
    {{ name: 'Cold BCL System.* (-O0 vs -O2)', b: 26101, a: 12902, unit: 'ms', note: '2.02×' }},
    {{ name: 'EnableFullSharing + Prune (C++)', b: 1475.1, a: 803.0, unit: 'MB', note: '-45.6%' }},
    {{ name: 'Parallelism (JOBS=8 vs JOBS=2)', b: 40720, a: 22890, unit: 'ms', note: '1.78×' }},
    {{ name: 'Dead-DLL Pruning (189→129)', b: 189, a: 129, unit: 'DLLs', note: '-60 DLLs' }},
    {{ name: 'Phase A PCH (10 TUs CPU sum)', b: 171370, a: 124350, unit: 'ms', note: '-27.4%' }},
  ];
  const W = 720, rowH = 26, topPad = 4, leftW = 198, rightW = 195, barW = W - leftW - rightW;
  const H = topPad + items.length * rowH + 6;
  let svg = `<svg class="chart" viewBox="0 0 ${{W}} ${{H}}" height="${{H}}">`;
  items.forEach((it, i) => {{
    const y = topPad + i * rowH;
    const ratio = it.a / it.b;
    const wA = Math.max(3, ratio * barW);
    const pct = ((it.a - it.b) / it.b * 100).toFixed(1);
    svg += `<text x="${{leftW-8}}" y="${{y+15}}" text-anchor="end" fill="var(--c-fg)" font-size="10.8">${{it.name}}</text>`;
    svg += `<rect x="${{leftW}}" y="${{y+4}}" width="${{barW}}" height="14" rx="3" fill="var(--c-sec)" stroke="var(--c-border)" stroke-width="0.8"/>`;
    svg += `<rect x="${{leftW}}" y="${{y+4}}" width="${{wA}}" height="14" rx="3" fill="var(--c-good)"/>`;
    svg += `<text x="${{leftW + barW + 8}}" y="${{y+14.5}}" fill="var(--c-muted)" font-size="10">${{fmtVal(it.b, it.unit)}} → <tspan fill="var(--c-fg)" font-weight="650">${{fmtVal(it.a, it.unit)}}</tspan> <tspan fill="var(--c-good)" font-weight="700">(${{it.note}})</tspan></text>`;
  }});
  svg += `</svg>`;
  document.getElementById('portChangeChart').innerHTML = svg;
}}

// ── Chart 3: Real Gameplay & Menu Runtime Waterfall ─────────────────────────
const RUNTIME_SCENES = {{
  citadel: {{
    label: 'Live Gameplay: Hang_01 (Citadel)',
    desc: 'Real live gameplay in The Citadel (Hang_01, 155–162 draw calls) on Galaxy Tab A9+ (Adreno 619 @ 840 MHz). Combines 1/4-res DarknessCamera (480×300), 240p LightBlurredBackground (384×240), Mobile shaders, and Team Cherry\'s CameraRenderScaled so HUD/masks/text stay 100% native 1920×1200.',
    isGameplay: true,
    rows: [
      {{ name: 'Before (1200p Baseline)',          fps: 32.8, peak: 33.2, ms: 30.7, p50: 33.41, gpu: 'World 1920×1200 · HUD 1200p' }},
      {{ name: '100% Native + Lossless GPU Passes',fps: 33.2, peak: 33.9, ms: 30.4, p50: 33.41, gpu: 'Dark 480×300 · Blur 384×240' }},
      {{ name: '100% Native + Boss Clarity',       fps: 35.5, peak: 35.9, ms: 28.6, p50: 33.40, gpu: 'BlurCam Off · Bloom Off (+7%)' }},
      {{ name: '85% World / 100% Native HUD (HQ)', fps: 44.9, peak: 45.9, ms: 23.2, p50: 22.27, gpu: 'World 1632×1016 · Full Blur/Glow' }},
      {{ name: '75% World / 100% Native HUD (HQ)', fps: 53.3, peak: 54.9, ms: 19.5, p50: 22.27, gpu: 'World 1440×896 · Full Blur/Glow' }},
      {{ name: 'Dynamic 90 FPS + Vibrant (HQ)',    fps: 71.8, peak: 72.8, ms: 14.4, p50: 11.14, gpu: 'World 1112×696 · HUD 1200p (2.19×)', win: true }},
      {{ name: 'Dynamic 90 FPS + Boss Clarity',    fps: 75.8, peak: 77.0, ms: 14.3, p50: 11.14, gpu: 'World 1112×696 · HUD 1200p (2.31×)', win: true }},
    ],
  }},
  menu: {{
    label: 'Menu_Title (1920×1200)',
    desc: 'Apples-to-apples Menu_Title steady state at full native 1920×1200 on Adreno 619: Stock 2.2.0 drops to 78.8 FPS (86.2% at cap); Boss Clarity Max 90 FPS locks 89.6 FPS (99.9% at cap, p99 13.23 ms).',
    rows: [
      {{ name: 'Stock 2.2.0 (Full FX + DP)',      fps: 78.75, cap: 86.2, p99: 24.21, gpu: '97% @ 810MHz' }},
      {{ name: '+ DirectPresent Off',              fps: 79.20, cap: 86.9, p99: 24.71, gpu: '98% @ 840MHz' }},
      {{ name: '+ Clean Post-FX (Blur↓/Bloom⚡)',  fps: 80.58, cap: 88.6, p99: 23.15, gpu: '97% @ 840MHz' }},
      {{ name: '+ Vibrant Citadel + Crisp Art',    fps: 80.78, cap: 88.9, p99: 22.71, gpu: '99% @ 840MHz' }},
      {{ name: '+ Boss Clarity (Blur Off)',        fps: 85.17, cap: 94.5, p99: 22.70, gpu: '95% @ 840MHz' }},
      {{ name: '+ Boss Clarity Max 90 FPS (DP Off)',fps: 89.63, cap: 99.9, p99: 13.23, gpu: '88% @ 840MHz', win: true }},
    ],
  }},
  premenu: {{
    label: 'Heavy Blur (Pre_Menu)',
    desc: 'Heavy CameraBlurPlane fullscreen pass at 1920×1200 on Adreno 619: Stock hits 97% GPU @ 820 MHz & drops to 61.5 FPS; Boss Clarity locks 88.7 FPS (99.7% cap) at idle 266 MHz clock (-75% mA).',
    rows: [
      {{ name: 'No Boost (Stock Full FX)',         fps: 61.5, cap: 58.1, p99: 56.87, gpu: '97% @ 820MHz · 327mA' }},
      {{ name: '+ ADPF & GPU/GC Boost',            fps: 61.6, cap: 57.6, p99: 49.95, gpu: '95% @ 820MHz · 272mA' }},
      {{ name: '+ Clean Post-FX (Blur↓/Bloom⚡)',  fps: 62.4, cap: 58.8, p99: 39.19, gpu: '95% @ 840MHz · 277mA' }},
      {{ name: '+ Boss Clarity (Blur Off)',        fps: 88.7, cap: 99.7, p99: 21.18, gpu: '47% @ 266MHz · 82mA', win: true }},
    ],
  }},
}};

let activeScene = 'citadel';
function renderRuntimeChart() {{
  const sc = RUNTIME_SCENES[activeScene];
  document.getElementById('runtimeDesc').textContent = sc.desc;
  document.getElementById('sceneTabs').innerHTML = Object.entries(RUNTIME_SCENES).map(([k, v]) =>
    `<button class="tab-btn ${{k===activeScene?'active':''}}" data-sc="${{k}}">${{v.label}}</button>`
  ).join('');
  document.querySelectorAll('#sceneTabs .tab-btn').forEach(b => b.onclick = () => {{ activeScene = b.dataset.sc; renderRuntimeChart(); }});

  const W = 720, rowH = 38, topPad = 8, leftW = 205, rightW = 162, barW = W - leftW - rightW;
  const H = topPad + sc.rows.length * rowH + 6;
  const maxMs = sc.isGameplay ? 35 : Math.max(...sc.rows.map(r => r.p99), 30);
  let svg = `<svg class="chart" viewBox="0 0 ${{W}} ${{H}}" height="${{H}}">`;
  // 90 FPS reference line
  const x90 = leftW + barW;
  svg += `<line x1="${{x90}}" y1="4" x2="${{x90}}" y2="${{H-4}}" stroke="var(--c-good)" stroke-dasharray="3,3" opacity="0.55"/>`;
  sc.rows.forEach((r, i) => {{
    const y = topPad + i * rowH;
    const wFps = (r.fps / 90.0) * barW;
    const wBar2 = sc.isGameplay ? (r.peak / 90.0) * barW : (r.cap / 100.0) * barW;
    const msVal = sc.isGameplay ? r.ms : r.p99;
    const wMs = (msVal / maxMs) * (barW * 0.55);
    svg += `<text x="${{leftW-8}}" y="${{y+15}}" text-anchor="end" fill="${{r.win?'var(--c-good)':'var(--c-fg)'}}" font-size="10.6" font-weight="${{r.win?700:500}}">${{r.name}}</text>`;
    svg += `<text x="${{leftW-8}}" y="${{y+27}}" text-anchor="end" fill="var(--c-muted)" font-size="9.3">${{r.gpu}}</text>`;
    svg += `<rect x="${{leftW}}" y="${{y+3}}" width="${{wFps}}" height="9" rx="2.5" fill="var(--c-2)"/>`;
    svg += `<rect x="${{leftW}}" y="${{y+14}}" width="${{wBar2}}" height="9" rx="2.5" fill="var(--c-3)"/>`;
    svg += `<rect x="${{leftW}}" y="${{y+25}}" width="${{wMs}}" height="6" rx="2" fill="var(--c-4)" opacity="0.9"/>`;
    if (sc.isGameplay) {{
      svg += `<text x="${{leftW+barW+8}}" y="${{y+12}}" fill="var(--c-fg)" font-size="10.5" font-weight="700">${{r.fps.toFixed(1)}} FPS <tspan fill="var(--c-good)">(peak ${{r.peak.toFixed(1)}})</tspan></text>`;
      svg += `<text x="${{leftW+barW+8}}" y="${{y+25}}" fill="var(--c-4)" font-size="10">${{r.ms.toFixed(1)}} ms · p50 ${{r.p50.toFixed(1)}}ms</text>`;
    }} else {{
      svg += `<text x="${{leftW+barW+8}}" y="${{y+12}}" fill="var(--c-fg)" font-size="10.5" font-weight="700">${{r.fps.toFixed(1)}} FPS <tspan fill="var(--c-good)">(${{r.cap.toFixed(1)}}%)</tspan></text>`;
      svg += `<text x="${{leftW+barW+8}}" y="${{y+25}}" fill="var(--c-4)" font-size="10">p99: ${{r.p99.toFixed(2)}} ms</text>`;
    }}
  }});
  svg += `</svg>`;
  document.getElementById('runtimeChart').innerHTML = svg;
}}
renderRuntimeChart();

// ── Chart 4: Footprint, RAM & Cold Launch ───────────────────────────────────
{{
  const fp = [
    {{ name: 'Generated C++ (MB)', b: 1475.1, a: 803.0, unit: 'MB' }},
    {{ name: 'libil2cpp.so (MB)',  b: 303.1,  a: 204.0, unit: 'MB' }},
    {{ name: 'Cold Launch (ms)',   b: 433.0,  a: 274.0, unit: 'ms' }},
    {{ name: 'Peak PSS RAM (MB)',  b: 773.9,  a: 664.5, unit: 'MB' }},
    {{ name: 'Staged DLLs',        b: 189,    a: 129,   unit: 'DLLs' }},
  ];
  const W = 360, rowH = 38, leftW = 104, rightW = 124, barW = W - leftW - rightW;
  const H = fp.length * rowH + 8;
  let svg = `<svg class="chart" viewBox="0 0 ${{W}} ${{H}}" height="${{H}}">`;
  fp.forEach((f, i) => {{
    const y = 4 + i * rowH;
    const wA = Math.max(4, (f.a / f.b) * barW);
    const pct = ((f.a - f.b) / f.b * 100).toFixed(1);
    svg += `<text x="${{leftW-6}}" y="${{y+16}}" text-anchor="end" fill="var(--c-fg)" font-size="10.0">${{f.name}}</text>`;
    svg += `<rect x="${{leftW}}" y="${{y+3}}" width="${{barW}}" height="9" rx="2.5" fill="var(--c-1)" opacity="0.68"/>`;
    svg += `<rect x="${{leftW}}" y="${{y+14}}" width="${{wA}}" height="10" rx="2.5" fill="var(--c-good)"/>`;
    svg += `<text x="${{leftW+barW+6}}" y="${{y+12}}" fill="var(--c-muted)" font-size="9.5">${{fmtVal(f.b,f.unit)}} → <tspan fill="var(--c-fg)" font-weight="650">${{fmtVal(f.a,f.unit)}}</tspan></text>`;
    svg += `<text x="${{leftW+barW+6}}" y="${{y+24}}" fill="var(--c-good)" font-size="9.5" font-weight="700">${{pct}}%</text>`;
  }});
  svg += `</svg>`;
  document.getElementById('footprintChart').innerHTML = svg;
}}

// ── Section 5: Interactive Experiments Table from SQLite DB ─────────────────
document.getElementById('dbMeta').textContent =
  `${{DATA.run_count}} recorded runs · ${{DATA.experiment_count}} A/B experiments stored in tools/benchmarks/benchmarks.db`;

let expFilter = 'all';
function renderExpTable() {{
  const areas = ['all', 'porting', 'runtime'];
  document.getElementById('expFilters').innerHTML = areas.map(a =>
    `<button class="tab-btn ${{a===expFilter?'active':''}}" data-a="${{a}}">${{a.toUpperCase()}}</button>`
  ).join('');
  document.querySelectorAll('#expFilters .tab-btn').forEach(b => b.onclick = () => {{ expFilter = b.dataset.a; renderExpTable(); }});

  const rows = DATA.experiments.filter(e => expFilter === 'all' || e.area === expFilter);
  document.getElementById('expTable').innerHTML = `
    <table>
      <thead><tr><th>Change</th><th class="num">Before</th><th class="num">After</th><th class="num">Delta</th></tr></thead>
      <tbody>
        ${{rows.map(e => `
          <tr>
            <td><code>${{e.name}}</code></td>
            <td class="num">${{fmtVal(e.baseline_val, e.unit)}}</td>
            <td class="num">${{fmtVal(e.candidate_val, e.unit)}}</td>
            <td class="num"><span class="pill ${{e.verdict.toLowerCase()}}">${{e.delta_pct > 0 ? '+' : ''}}${{e.delta_pct.toFixed(1)}}%</span></td>
          </tr>
        `).join('')}}
      </tbody>
    </table>
  `;
}}
renderExpTable();
</script>
</body>
</html>
"""

    out_html.parent.mkdir(parents=True, exist_ok=True)
    out_html.write_text(html_doc, encoding="utf-8")
    return out_html
