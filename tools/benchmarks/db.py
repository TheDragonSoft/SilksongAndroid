"""SQLite benchmark database for SilksongAndroid performance tracking.

Stores every benchmark run (`host`, `porting`, `compile_micro`, `runtime`, `apk`),
every flattened numeric metric, per-TU compilation timings, and structured A/B
experiments so every optimization's impact is queryable and visualizable over time.
"""

from __future__ import annotations

import json
import sqlite3
from pathlib import Path
from typing import Any

from common import BENCH_ROOT, RESULTS_DIR, utc_now_iso
from compare import _flatten_metrics

DB_PATH = BENCH_ROOT / "benchmarks.db"

SCHEMA_SQL = """
PRAGMA foreign_keys = ON;

CREATE TABLE IF NOT EXISTS runs (
    id              INTEGER PRIMARY KEY AUTOINCREMENT,
    run_key         TEXT NOT NULL UNIQUE,
    timestamp       TEXT NOT NULL,
    kind            TEXT NOT NULL,
    label           TEXT NOT NULL,
    experiment_group TEXT DEFAULT '',
    git_sha         TEXT DEFAULT '',
    git_branch      TEXT DEFAULT '',
    app_version     TEXT DEFAULT '',
    device_model    TEXT DEFAULT '',
    device_soc      TEXT DEFAULT '',
    cores           INTEGER DEFAULT 0,
    ram_mb          INTEGER DEFAULT 0,
    api_level       TEXT DEFAULT '',
    is_emulator     INTEGER DEFAULT 0,
    config_json     TEXT DEFAULT '{}',
    raw_json_path   TEXT DEFAULT '',
    notes           TEXT DEFAULT ''
);

CREATE TABLE IF NOT EXISTS metrics (
    id              INTEGER PRIMARY KEY AUTOINCREMENT,
    run_id          INTEGER NOT NULL REFERENCES runs(id) ON DELETE CASCADE,
    category        TEXT NOT NULL,
    metric_name     TEXT NOT NULL,
    value           REAL NOT NULL,
    unit            TEXT NOT NULL,
    lower_is_better INTEGER NOT NULL DEFAULT 1,
    scene           TEXT DEFAULT ''
);
CREATE INDEX IF NOT EXISTS idx_metrics_run_name ON metrics(run_id, metric_name);
CREATE INDEX IF NOT EXISTS idx_metrics_name ON metrics(metric_name);

CREATE TABLE IF NOT EXISTS compile_tus (
    id              INTEGER PRIMARY KEY AUTOINCREMENT,
    run_id          INTEGER NOT NULL REFERENCES runs(id) ON DELETE CASCADE,
    tu_name         TEXT NOT NULL,
    size_class      TEXT DEFAULT '',
    src_bytes       INTEGER DEFAULT 0,
    obj_bytes       INTEGER DEFAULT 0,
    elapsed_ms      REAL NOT NULL,
    opt_flag        TEXT DEFAULT '',
    extra_flags     TEXT DEFAULT '',
    pch_used        INTEGER DEFAULT 1,
    jobs            INTEGER DEFAULT 1
);
CREATE INDEX IF NOT EXISTS idx_compile_tus_run ON compile_tus(run_id);

CREATE TABLE IF NOT EXISTS experiments (
    id               INTEGER PRIMARY KEY AUTOINCREMENT,
    timestamp        TEXT NOT NULL,
    area             TEXT NOT NULL,
    name             TEXT NOT NULL UNIQUE,
    hypothesis       TEXT DEFAULT '',
    baseline_run_id  INTEGER REFERENCES runs(id) ON DELETE SET NULL,
    candidate_run_id INTEGER REFERENCES runs(id) ON DELETE SET NULL,
    primary_metric   TEXT DEFAULT '',
    baseline_val     REAL,
    candidate_val    REAL,
    unit             TEXT DEFAULT '',
    delta_pct        REAL,
    verdict          TEXT DEFAULT '',
    notes            TEXT DEFAULT ''
);
"""


def connect(db_path: Path = DB_PATH) -> sqlite3.Connection:
    db_path.parent.mkdir(parents=True, exist_ok=True)
    conn = sqlite3.connect(str(db_path))
    conn.row_factory = sqlite3.Row
    conn.executescript(SCHEMA_SQL)
    return conn


def _extract_compile_micro_metrics(data: dict[str, Any]) -> list[tuple[str, str, float, bool]]:
    out: list[tuple[str, str, float, bool]] = []

    def add(name: str, unit: str, val: Any, lower: bool = True) -> None:
        if isinstance(val, (int, float)) and not isinstance(val, bool):
            out.append((name, unit, float(val), lower))

    s = data.get("summary") or {}
    add("compile:wall_total", "ms", s.get("wall_ms"), True)
    add("compile:tu_sum", "ms", s.get("tu_sum_ms"), True)
    add("compile:tu_median", "ms", s.get("tu_median_ms"), True)
    add("compile:obj_total", "KB", (s.get("obj_total_bytes") or 0) / 1024.0 if s.get("obj_total_bytes") else None, True)
    add("compile:throughput", "KB/s", s.get("src_kb_per_s"), False)
    add("compile:projected_phase_a", "s", s.get("projected_phase_a_s"), True)
    add("compile:pch_build", "ms", s.get("pch_build_ms"), True)
    add("compile:invoker_table", "ms", s.get("invoker_table_ms"), True)
    add("compile:hash_diff_old", "ms", s.get("hash_diff_old_ms"), True)
    add("compile:hash_diff_new", "ms", s.get("hash_diff_new_ms"), True)
    add("compile:temp_start", "C", s.get("temp_start_c"), True)
    add("compile:temp_end", "C", s.get("temp_end_c"), True)
    return out


def ingest_json(json_path: Path, db_path: Path = DB_PATH) -> int:
    """Ingest or update a benchmark JSON result into SQLite. Returns run_id."""
    data = json.loads(json_path.read_text(encoding="utf-8"))
    kind = data.get("kind", "unknown")
    label = data.get("label", json_path.stem)
    ts = data.get("timestamp") or utc_now_iso()
    git = data.get("git") or {}
    dev = data.get("device") or {}
    host = data.get("host") or {}
    cfg = data.get("config") or {}
    run_key = json_path.name

    device_model = (
        f"{dev.get('manufacturer', '')} {dev.get('model', '')}".strip()
        if dev
        else f"{host.get('os', '')} {host.get('machine', '')}".strip()
    )
    device_soc = dev.get("soc") or dev.get("device") or host.get("machine") or ""
    cores = int(dev.get("cores") or host.get("cpu_count") or 0)
    ram_mb = int(dev.get("mem_total_mb") or 0)
    api_level = str(dev.get("api_level") or "")
    is_emu = 1 if dev.get("is_emulator") else 0
    exp_group = str(data.get("experiment_group") or cfg.get("experiment_group") or "")
    notes = str(data.get("notes") or "")

    with connect(db_path) as conn:
        existing = conn.execute("SELECT id FROM runs WHERE run_key = ?", (run_key,)).fetchone()
        if existing:
            run_id = int(existing["id"])
            conn.execute("DELETE FROM metrics WHERE run_id = ?", (run_id,))
            conn.execute("DELETE FROM compile_tus WHERE run_id = ?", (run_id,))
            conn.execute(
                """UPDATE runs SET timestamp=?, kind=?, label=?, experiment_group=?,
                   git_sha=?, git_branch=?, app_version=?, device_model=?, device_soc=?,
                   cores=?, ram_mb=?, api_level=?, is_emulator=?, config_json=?,
                   raw_json_path=?, notes=? WHERE id=?""",
                (
                    ts, kind, label, exp_group,
                    git.get("sha", ""), git.get("branch", ""), git.get("version", ""),
                    device_model, device_soc, cores, ram_mb, api_level, is_emu,
                    json.dumps(cfg), str(json_path), notes, run_id,
                ),
            )
        else:
            cur = conn.execute(
                """INSERT INTO runs (
                    run_key, timestamp, kind, label, experiment_group,
                    git_sha, git_branch, app_version, device_model, device_soc,
                    cores, ram_mb, api_level, is_emulator, config_json,
                    raw_json_path, notes
                ) VALUES (?,?,?,?,?,?,?,?,?,?,?,?,?,?,?,?,?)""",
                (
                    run_key, ts, kind, label, exp_group,
                    git.get("sha", ""), git.get("branch", ""), git.get("version", ""),
                    device_model, device_soc, cores, ram_mb, api_level, is_emu,
                    json.dumps(cfg), str(json_path), notes,
                ),
            )
            run_id = int(cur.lastrowid)

        flat = _extract_compile_micro_metrics(data) if kind == "compile_micro" else _flatten_metrics(data)
        metric_rows = []
        for full_name, unit, val, lower in flat:
            cat = full_name.split(":", 1)[0] if ":" in full_name else kind
            scene = ""
            if kind == "runtime" and full_name.startswith("steady:"):
                scene = str((data.get("perf") or {}).get("primary_scene") or "")
            metric_rows.append((run_id, cat, full_name, float(val), unit, 1 if lower else 0, scene))

        # Also store per-scene runtime rows if present
        if kind == "runtime":
            for sc_name, sc_data in ((data.get("perf") or {}).get("by_scene") or {}).items():
                for mkey, unit, lower in [
                    ("fps_avg", "fps", False),
                    ("ms_p99_avg", "ms", True),
                    ("gpu_ms_avg", "ms", True),
                    ("main_ms_avg", "ms", True),
                    ("curr_ma_avg", "mA", True),
                ]:
                    v = sc_data.get(mkey)
                    if isinstance(v, (int, float)):
                        metric_rows.append((run_id, "scene", f"scene:{sc_name}:{mkey}", float(v), unit, 1 if lower else 0, sc_name))

        conn.executemany(
            "INSERT INTO metrics (run_id, category, metric_name, value, unit, lower_is_better, scene) VALUES (?,?,?,?,?,?,?)",
            metric_rows,
        )

        # Per-TU rows for compile_micro runs
        tu_rows = []
        for tu in data.get("tus") or []:
            tu_rows.append(
                (
                    run_id,
                    str(tu.get("name", "")),
                    str(tu.get("size_class", "")),
                    int(tu.get("src_bytes", 0)),
                    int(tu.get("obj_bytes", 0)),
                    float(tu.get("elapsed_ms", 0.0)),
                    str(cfg.get("opt", "")),
                    str(cfg.get("extra_flags", "")),
                    1 if cfg.get("pch", True) else 0,
                    int(cfg.get("jobs", 1)),
                )
            )
        if tu_rows:
            conn.executemany(
                """INSERT INTO compile_tus (
                    run_id, tu_name, size_class, src_bytes, obj_bytes,
                    elapsed_ms, opt_flag, extra_flags, pch_used, jobs
                ) VALUES (?,?,?,?,?,?,?,?,?,?)""",
                tu_rows,
            )
        conn.commit()
    return run_id


def ingest_all_results(results_dir: Path = RESULTS_DIR, db_path: Path = DB_PATH) -> int:
    if not results_dir.is_dir():
        return 0
    count = 0
    for p in sorted(results_dir.glob("*.json")):
        ingest_json(p, db_path=db_path)
        count += 1
    return count


def record_experiment(
    *,
    area: str,
    name: str,
    hypothesis: str,
    baseline_run_key: str | None,
    candidate_run_key: str | None,
    primary_metric: str,
    baseline_val: float,
    candidate_val: float,
    unit: str,
    lower_is_better: bool = True,
    notes: str = "",
    db_path: Path = DB_PATH,
) -> None:
    delta_pct = ((candidate_val - baseline_val) / baseline_val * 100.0) if baseline_val else 0.0
    if abs(delta_pct) < 1.0:
        verdict = "SAME"
    else:
        improved = delta_pct < 0 if lower_is_better else delta_pct > 0
        verdict = "BETTER" if improved else "WORSE"

    with connect(db_path) as conn:
        b_id = None
        c_id = None
        if baseline_run_key:
            r = conn.execute("SELECT id FROM runs WHERE run_key = ?", (baseline_run_key,)).fetchone()
            b_id = int(r["id"]) if r else None
        if candidate_run_key:
            r = conn.execute("SELECT id FROM runs WHERE run_key = ?", (candidate_run_key,)).fetchone()
            c_id = int(r["id"]) if r else None
        conn.execute(
            """INSERT INTO experiments (
                timestamp, area, name, hypothesis, baseline_run_id, candidate_run_id,
                primary_metric, baseline_val, candidate_val, unit, delta_pct, verdict, notes
            ) VALUES (?,?,?,?,?,?,?,?,?,?,?,?,?)
            ON CONFLICT(name) DO UPDATE SET
                timestamp=excluded.timestamp,
                area=excluded.area,
                hypothesis=excluded.hypothesis,
                baseline_run_id=excluded.baseline_run_id,
                candidate_run_id=excluded.candidate_run_id,
                primary_metric=excluded.primary_metric,
                baseline_val=excluded.baseline_val,
                candidate_val=excluded.candidate_val,
                unit=excluded.unit,
                delta_pct=excluded.delta_pct,
                verdict=excluded.verdict,
                notes=excluded.notes""",
            (
                utc_now_iso(), area, name, hypothesis, b_id, c_id,
                primary_metric, baseline_val, candidate_val, unit, round(delta_pct, 2), verdict, notes,
            ),
        )
        conn.commit()


def export_dashboard_data(db_path: Path = DB_PATH) -> dict[str, Any]:
    with connect(db_path) as conn:
        runs = [dict(r) for r in conn.execute("SELECT * FROM runs ORDER BY timestamp ASC, id ASC").fetchall()]
        metrics_by_run: dict[int, list[dict[str, Any]]] = {}
        for m in conn.execute("SELECT * FROM metrics ORDER BY id ASC").fetchall():
            md = dict(m)
            metrics_by_run.setdefault(md["run_id"], []).append(md)
        tus_by_run: dict[int, list[dict[str, Any]]] = {}
        for t in conn.execute("SELECT * FROM compile_tus ORDER BY src_bytes DESC").fetchall():
            td = dict(t)
            tus_by_run.setdefault(td["run_id"], []).append(td)
        for r in runs:
            try:
                r["config"] = json.loads(r.get("config_json") or "{}")
            except Exception:
                r["config"] = {}
            r["metrics"] = {m["metric_name"]: m for m in metrics_by_run.get(r["id"], [])}
            r["tus"] = tus_by_run.get(r["id"], [])
        experiments = [
            dict(e) for e in conn.execute("SELECT * FROM experiments ORDER BY area, id ASC").fetchall()
        ]
    return {
        "generated_at": utc_now_iso(),
        "db_path": str(db_path),
        "run_count": len(runs),
        "experiment_count": len(experiments),
        "runs": runs,
        "experiments": experiments,
    }
