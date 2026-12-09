#!/usr/bin/env python3
"""Unified CLI for SilksongAndroid performance benchmarks, SQLite DB & Visualizer.

Subcommands:
  host        Benchmark PC/Docker tooling against a local Linux depot
  porting     Push depot (optional), watch/collect on-device porting timings
  compile     Run isolated on-device Clang/IL2CPP & incremental-diff microbenchmarks
  runtime     Benchmark cold launch, shader warmup, FPS/frame-time CSV, RAM, power
  apk         Benchmark APK build time & output size (GitHub Actions or Docker)
  compare     A/B diff two benchmark JSON files (Markdown + optional HTML report)
  db          Sync results into SQLite DB and print summary tables
  visualize   Generate interactive HTML dashboard from benchmarks.db
  list        List saved benchmark result JSON files
"""

from __future__ import annotations

import argparse
import json
import sys
from pathlib import Path

sys.path.insert(0, str(Path(__file__).resolve().parent))

from apk_bench import collect_github_apk_benchmark, run_docker_apk_benchmark
from common import RESULTS_DIR, detect_adb_serial
from compare import compare_files, render_html, render_markdown
from compile_bench import (
    benchmark_incremental_hash_diff,
    ensure_remote_toolchain,
    run_compile_experiment,
    select_device_tu_corpus,
)
from db import DB_PATH, ingest_all_results, ingest_json, record_experiment
from host_bench import run_host_benchmark
from porting_bench import run_porting_benchmark
from runtime_bench import run_runtime_benchmark
from visualizer import DEFAULT_HTML, generate_dashboard


def main(argv: list[str] | None = None) -> int:
    parser = argparse.ArgumentParser(
        prog="bench.py",
        description="SilksongAndroid end-to-end benchmark, SQLite DB & visualizer suite.",
    )
    sub = parser.add_subparsers(dest="cmd", required=True)

    # ── host ────────────────────────────────────────────────────────────────
    p_host = sub.add_parser("host", help="Benchmark host/Docker tooling against the Linux depot")
    p_host.add_argument("--depot", type=Path, required=True, help="Path to Silksong Linux depot folder")
    p_host.add_argument("--label", default="baseline", help="Run label")
    p_host.add_argument("--sample-bundles", type=int, default=60)
    p_host.add_argument("--full-retarget", action="store_true")
    p_host.add_argument("--no-tests", action="store_true")
    mode_grp = p_host.add_mutually_exclusive_group()
    mode_grp.add_argument("--docker", dest="use_docker", action="store_true", default=None)
    mode_grp.add_argument("--native", dest="use_docker", action="store_false")
    p_host.add_argument("--docker-image", default="mcr.microsoft.com/dotnet/sdk:8.0")
    p_host.add_argument("--out", type=Path, default=None)

    # ── porting ─────────────────────────────────────────────────────────────
    p_port = sub.add_parser("porting", help="Collect or watch on-device porting pipeline benchmarks")
    p_port.add_argument("--serial", default=None)
    p_port.add_argument("--label", default="baseline")
    p_port.add_argument("--push-depot", type=Path, default=None)
    p_port.add_argument("--watch", action="store_true")
    p_port.add_argument("--timeout", type=int, default=3600)
    p_port.add_argument("--out", type=Path, default=None)

    # ── compile (isolated on-device Snapdragon microbenchmarks) ─────────────
    p_cmp_dev = sub.add_parser("compile", help="Run isolated on-device Clang/IL2CPP compilation microbenchmarks")
    p_cmp_dev.add_argument("--serial", default=None)
    p_cmp_dev.add_argument("--suite", choices=["full", "flags", "jobs", "hash", "single"], default="full")
    p_cmp_dev.add_argument("--sample-tus", type=int, default=12, help="Stratified real Silksong TU count (default 12)")
    p_cmp_dev.add_argument("--no-invoker", action="store_true", help="Exclude 36 MB Il2CppInvokerTable.cpp")
    p_cmp_dev.add_argument("--label", default="compile-run")
    p_cmp_dev.add_argument("--opt", default="-O2")
    p_cmp_dev.add_argument("--invoker-opt", default=None)
    p_cmp_dev.add_argument("--arch", default="armv8-a")
    p_cmp_dev.add_argument("--extra-flags", default="-fstack-protector -funwind-tables")
    p_cmp_dev.add_argument("--no-pch", action="store_true")
    p_cmp_dev.add_argument("--jobs", type=int, default=6)
    p_cmp_dev.add_argument("--jumbo", type=int, default=0)

    # ── runtime ─────────────────────────────────────────────────────────────
    p_run = sub.add_parser("runtime", help="Benchmark game launch, shader warmup, FPS/frame times, RAM, power")
    p_run.add_argument("--serial", default=None)
    p_run.add_argument("--label", default="baseline")
    p_run.add_argument("--duration", type=int, default=45)
    p_run.add_argument("--launch-runs", type=int, default=1)
    p_run.add_argument("--no-skip-intro", action="store_true")
    p_run.add_argument("--setting", action="append", default=[], help="Override game-settings.txt key=val (repeatable)")
    p_run.add_argument("--out", type=Path, default=None)

    # ── apk ─────────────────────────────────────────────────────────────────
    p_apk = sub.add_parser("apk", help="Benchmark APK build time & size (GitHub Actions or local Docker)")
    p_apk.add_argument("--label", default="baseline")
    p_apk.add_argument("--docker", action="store_true")
    p_apk.add_argument("--run-id", default=None)
    p_apk.add_argument("--repo", default=None)
    p_apk.add_argument("--apk", type=Path, default=None)
    p_apk.add_argument("--out", type=Path, default=None)

    # ── compare ─────────────────────────────────────────────────────────────
    p_cmp = sub.add_parser("compare", help="Compare a baseline JSON against a candidate JSON")
    p_cmp.add_argument("baseline", type=Path)
    p_cmp.add_argument("candidate", type=Path)
    p_cmp.add_argument("--markdown", type=Path, default=None)
    p_cmp.add_argument("--html", type=Path, default=None)

    # ── db ──────────────────────────────────────────────────────────────────
    p_db = sub.add_parser("db", help="Sync all result JSONs into SQLite benchmarks.db and show stats")
    p_db.add_argument("--sync", action="store_true", help="Ingest all JSONs from tools/benchmarks/results/")

    # ── visualize ───────────────────────────────────────────────────────────
    p_vis = sub.add_parser("visualize", help="Generate interactive HTML dashboard from benchmarks.db")
    p_vis.add_argument("--out", type=Path, default=DEFAULT_HTML)

    # ── list ────────────────────────────────────────────────────────────────
    sub.add_parser("list", help="List saved benchmark result JSONs")

    args = parser.parse_args(argv)

    if args.cmd == "host":
        saved = run_host_benchmark(
            args.depot,
            label=args.label,
            sample_bundles=args.sample_bundles,
            full_retarget=args.full_retarget,
            run_tests=not args.no_tests,
            use_docker=args.use_docker,
            docker_image=args.docker_image,
            out_path=args.out,
        )
        ingest_json(saved)
    elif args.cmd == "porting":
        saved = run_porting_benchmark(
            serial=args.serial,
            label=args.label,
            push_depot=args.push_depot,
            watch=args.watch,
            timeout_s=args.timeout,
            out_path=args.out,
        )
        ingest_json(saved)
    elif args.cmd == "compile":
        serial = detect_adb_serial(args.serial)
        if args.suite in ("full", "hash"):
            h_saved = benchmark_incremental_hash_diff(serial)
            ingest_json(h_saved)
            hd = json.loads(h_saved.read_text(encoding="utf-8"))
            record_experiment(
                area="porting",
                name="incremental-hash-diff-awk",
                hypothesis="Replace O(N^2) shell grep|head|cut + echo|tr manifest loop with single-pass awk",
                baseline_run_key=h_saved.name,
                candidate_run_key=h_saved.name,
                primary_metric="compile:hash_diff",
                baseline_val=hd["summary"]["hash_diff_old_ms"],
                candidate_val=hd["summary"]["hash_diff_new_ms"],
                unit="ms",
                lower_is_better=True,
                notes=hd.get("notes", ""),
            )
        if args.suite in ("full", "flags", "jobs", "single"):
            ensure_remote_toolchain(serial)
            corpus = select_device_tu_corpus(serial, sample_count=args.sample_tus, include_invoker=not args.no_invoker)
            print(f"[compile] Selected {len(corpus)} real Silksong TUs ({sum(c['src_bytes'] for c in corpus) / (1024*1024):.1f} MB total)")

            if args.suite == "single":
                saved = run_compile_experiment(
                    serial, corpus,
                    label=args.label,
                    opt=args.opt,
                    invoker_opt=args.invoker_opt,
                    arch=args.arch,
                    extra_flags=args.extra_flags,
                    use_pch=not args.no_pch,
                    jobs=args.jobs,
                    jumbo_batch=args.jumbo,
                )
                ingest_json(saved)
            else:
                if args.suite in ("full", "flags"):
                    flag_matrix = [
                        ("flag-O2-baseline", "-O2", None, "armv8-a", "-fstack-protector -funwind-tables", True, 6, 0, "Stock build-il2cpp.sh flags (-O2, armv8-a, PCH)"),
                        ("flag-Os", "-Os", None, "armv8-a", "-fstack-protector -funwind-tables", True, 6, 0, "Unity Faster-smaller (-Os) across all TUs"),
                        ("flag-O1", "-O1", None, "armv8-a", "-fstack-protector -funwind-tables", True, 6, 0, "Fast optimization (-O1) across all TUs"),
                        ("flag-O2-hybrid-invokerO1", "-O2", "-O1", "armv8-a", "-fstack-protector -funwind-tables", True, 6, 0, "-O2 game code + -O1 for 36MB Il2CppInvokerTable & stub tables"),
                        ("flag-Os-hybrid-invokerO1", "-Os", "-O1", "armv8-a", "-fstack-protector -funwind-tables", True, 6, 0, "-Os game code + -O1 for 36MB Il2CppInvokerTable & stub tables"),
                        ("flag-Os-armv8.2a-nostack", "-Os", "-O1", "armv8.2-a", "-fno-stack-protector -funwind-tables", True, 6, 0, "-Os/-O1 + ARMv8.2-A (Snapdragon 695) + -fno-stack-protector"),
                        ("flag-O2-noPCH", "-O2", None, "armv8-a", "-fstack-protector -funwind-tables", False, 6, 0, "Ablation: -O2 without PCH"),
                        ("flag-Os-jumbo3", "-Os", "-O1", "armv8-a", "-fstack-protector -funwind-tables", True, 6, 3, "Jumbo batching (3 TUs/unit) + -Os/-O1"),
                    ]
                    base_saved: Path | None = None
                    base_wall = 0.0
                    for lbl, opt, inv_opt, arch, ef, pch, jobs, jumbo, notes in flag_matrix:
                        p = run_compile_experiment(
                            serial, corpus,
                            label=lbl,
                            experiment_group="porting_flags",
                            opt=opt,
                            invoker_opt=inv_opt,
                            arch=arch,
                            extra_flags=ef,
                            use_pch=pch,
                            jobs=jobs,
                            jumbo_batch=jumbo,
                            notes=notes,
                        )
                        ingest_json(p)
                        d = json.loads(p.read_text(encoding="utf-8"))
                        wall = d["summary"]["wall_ms"]
                        if base_saved is None:
                            base_saved = p
                            base_wall = wall
                        else:
                            record_experiment(
                                area="porting",
                                name=lbl,
                                hypothesis=notes,
                                baseline_run_key=base_saved.name,
                                candidate_run_key=p.name,
                                primary_metric="compile:wall_total",
                                baseline_val=base_wall,
                                candidate_val=wall,
                                unit="ms",
                                lower_is_better=True,
                                notes=f"{notes} | .o={d['summary']['obj_total_bytes']/1024:.0f}KB",
                            )
                if args.suite in ("full", "jobs"):
                    # Use regular TUs (no 36MB monster) so parallelism scaling is clean and fast
                    small_corpus = [c for c in corpus if c["size_class"] != "monster_36mb"]
                    base_j_path: Path | None = None
                    base_j_wall = 0.0
                    for j in (2, 4, 6, 8):
                        p = run_compile_experiment(
                            serial, small_corpus,
                            label=f"jobs-{j}",
                            experiment_group="porting_jobs",
                            opt="-Os",
                            arch="armv8-a",
                            extra_flags="-fstack-protector -funwind-tables",
                            use_pch=True,
                            jobs=j,
                            notes=f"Parallel worker sweep JOBS={j} on Snapdragon 695 (6 little + 2 big)",
                        )
                        ingest_json(p)
                        d = json.loads(p.read_text(encoding="utf-8"))
                        if j == 8:
                            base_j_path = p
                            base_j_wall = d["summary"]["wall_ms"]
                    if base_j_path:
                        # Record JOBS=6 vs JOBS=8 experiment (default nproc=8 on 8-core Snapdragon 695)
                        for p in sorted(RESULTS_DIR.glob("*_compile_micro_jobs-6_*.json")):
                            d6 = json.loads(p.read_text(encoding="utf-8"))
                            record_experiment(
                                area="porting",
                                name="jobs-6-vs-8",
                                hypothesis="Cap JOBS=6 vs nproc=8 on 8-core Snapdragon 695 to reduce thermal/RAM contention",
                                baseline_run_key=base_j_path.name,
                                candidate_run_key=p.name,
                                primary_metric="compile:wall_total",
                                baseline_val=base_j_wall,
                                candidate_val=d6["summary"]["wall_ms"],
                                unit="ms",
                                lower_is_better=True,
                                notes=f"JOBS=6 ({d6['summary']['src_kb_per_s']} KB/s) vs JOBS=8",
                            )
                            break
    elif args.cmd == "runtime":
        extra_kv: dict[str, str] = {}
        for item in args.setting:
            if "=" in item:
                k, v = item.split("=", 1)
                extra_kv[k.strip()] = v.strip()
        saved = run_runtime_benchmark(
            serial=args.serial,
            label=args.label,
            duration_s=args.duration,
            launch_runs=args.launch_runs,
            skip_intro=not args.no_skip_intro,
            extra_settings=extra_kv or None,
            out_path=args.out,
        )
        ingest_json(saved)
    elif args.cmd == "apk":
        if args.docker:
            saved = run_docker_apk_benchmark(label=args.label, out_path=args.out)
        else:
            saved = collect_github_apk_benchmark(
                run_id=args.run_id,
                repo=args.repo,
                label=args.label,
                apk_path=args.apk,
                out_path=args.out,
            )
        ingest_json(saved)
    elif args.cmd == "compare":
        base, cand, rows = compare_files(args.baseline, args.candidate)
        md = render_markdown(base, cand, rows)
        print(md)
        if args.markdown:
            args.markdown.parent.mkdir(parents=True, exist_ok=True)
            args.markdown.write_text(md, encoding="utf-8")
        if args.html:
            args.html.parent.mkdir(parents=True, exist_ok=True)
            args.html.write_text(render_html(base, cand, rows), encoding="utf-8")
    elif args.cmd == "db":
        n = ingest_all_results()
        print(f"Synced {n} result JSON(s) into {DB_PATH}")
    elif args.cmd == "visualize":
        ingest_all_results()
        out = generate_dashboard(out_html=args.out)
        print(f"Generated interactive visualizer -> {out}")
    elif args.cmd == "list":
        if not RESULTS_DIR.is_dir():
            print("No benchmark results saved yet.")
            return 0
        for f in sorted(RESULTS_DIR.glob("*.json")):
            try:
                d = json.loads(f.read_text(encoding="utf-8"))
                sha = (d.get("git") or {}).get("sha", "?")
                print(f"  {f.name:<62} kind={d.get('kind', '?'):<14} label={d.get('label', '?'):<24} sha={sha}")
            except Exception:
                print(f"  {f.name}")
    return 0


if __name__ == "__main__":
    raise SystemExit(main())
