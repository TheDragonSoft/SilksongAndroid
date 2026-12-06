#!/usr/bin/env python3
"""Unified CLI for SilksongAndroid performance benchmarks.

Subcommands:
  host      Benchmark PC/Docker tooling against a local Linux depot
  porting   Push depot (optional), watch/collect on-device porting timings
  runtime   Benchmark cold launch, shader warmup, FPS/frame-time CSV, RAM, power
  apk       Benchmark APK build time & output size (GitHub Actions or Docker)
  compare   A/B diff two benchmark JSON files (Markdown + optional HTML report)
  list      List saved benchmark result JSON files
"""

from __future__ import annotations

import argparse
import json
import sys
from pathlib import Path

# Allow running as `python tools/benchmarks/bench.py` from repo root.
sys.path.insert(0, str(Path(__file__).resolve().parent))

from apk_bench import collect_github_apk_benchmark, run_docker_apk_benchmark
from common import RESULTS_DIR
from compare import compare_files, render_html, render_markdown
from host_bench import run_host_benchmark
from porting_bench import run_porting_benchmark
from runtime_bench import run_runtime_benchmark


def main(argv: list[str] | None = None) -> int:
    parser = argparse.ArgumentParser(
        prog="bench.py",
        description="SilksongAndroid end-to-end benchmark & A/B comparison suite.",
    )
    sub = parser.add_subparsers(dest="cmd", required=True)

    # ── host ────────────────────────────────────────────────────────────────
    p_host = sub.add_parser("host", help="Benchmark host/Docker tooling against the Linux depot")
    p_host.add_argument("--depot", type=Path, required=True, help="Path to Silksong Linux depot folder")
    p_host.add_argument("--label", default="baseline", help="Run label (e.g. baseline, opt-retarget)")
    p_host.add_argument("--sample-bundles", type=int, default=60, help="Stratified bundle sample size (default 60)")
    p_host.add_argument("--full-retarget", action="store_true", help="Retarget ALL bundles instead of sampling")
    p_host.add_argument("--no-tests", action="store_true", help="Skip running C# unit test suites")
    mode_grp = p_host.add_mutually_exclusive_group()
    mode_grp.add_argument("--docker", dest="use_docker", action="store_true", default=None, help="Run via Docker .NET SDK")
    mode_grp.add_argument("--native", dest="use_docker", action="store_false", help="Require native host .NET SDK")
    p_host.add_argument("--docker-image", default="mcr.microsoft.com/dotnet/sdk:8.0")
    p_host.add_argument("--out", type=Path, default=None, help="Explicit output JSON path")

    # ── porting ─────────────────────────────────────────────────────────────
    p_port = sub.add_parser("porting", help="Collect or watch on-device porting pipeline benchmarks")
    p_port.add_argument("--serial", default=None, help="ADB device serial (auto-detected if only one)")
    p_port.add_argument("--label", default="baseline", help="Run label")
    p_port.add_argument("--push-depot", type=Path, default=None, help="Push Linux depot to device first")
    p_port.add_argument("--watch", action="store_true", help="Wait until porting completes before saving")
    p_port.add_argument("--timeout", type=int, default=3600, help="Watch timeout in seconds (default 3600)")
    p_port.add_argument("--out", type=Path, default=None)

    # ── runtime ─────────────────────────────────────────────────────────────
    p_run = sub.add_parser("runtime", help="Benchmark game launch, shader warmup, FPS/frame times, RAM, power")
    p_run.add_argument("--serial", default=None, help="ADB device serial")
    p_run.add_argument("--label", default="baseline", help="Run label")
    p_run.add_argument("--duration", type=int, default=45, help="Steady-state sampling seconds (default 45)")
    p_run.add_argument("--launch-runs", type=int, default=1, help="Number of cold launch trials (default 1)")
    p_run.add_argument("--no-skip-intro", action="store_true", help="Do not enable skip_intro during benchmark")
    p_run.add_argument("--out", type=Path, default=None)

    # ── apk ─────────────────────────────────────────────────────────────────
    p_apk = sub.add_parser("apk", help="Benchmark APK build time & size (GitHub Actions or local Docker)")
    p_apk.add_argument("--label", default="baseline", help="Run label")
    p_apk.add_argument("--docker", action="store_true", help="Run a local Docker APK build instead of reading GH Actions")
    p_apk.add_argument("--run-id", default=None, help="GitHub Actions run ID (default: latest successful release.yml)")
    p_apk.add_argument("--repo", default=None, help="GitHub repo owner/name (default: current git remote)")
    p_apk.add_argument("--apk", type=Path, default=None, help="Path to built APK for size/sha256")
    p_apk.add_argument("--out", type=Path, default=None)

    # ── compare ─────────────────────────────────────────────────────────────
    p_cmp = sub.add_parser("compare", help="Compare a baseline JSON against a candidate JSON")
    p_cmp.add_argument("baseline", type=Path)
    p_cmp.add_argument("candidate", type=Path)
    p_cmp.add_argument("--markdown", type=Path, default=None, help="Write Markdown diff to file")
    p_cmp.add_argument("--html", type=Path, default=None, help="Write HTML visual diff report to file")

    # ── list ────────────────────────────────────────────────────────────────
    sub.add_parser("list", help="List saved benchmark result JSONs")

    args = parser.parse_args(argv)

    if args.cmd == "host":
        run_host_benchmark(
            args.depot,
            label=args.label,
            sample_bundles=args.sample_bundles,
            full_retarget=args.full_retarget,
            run_tests=not args.no_tests,
            use_docker=args.use_docker,
            docker_image=args.docker_image,
            out_path=args.out,
        )
    elif args.cmd == "porting":
        run_porting_benchmark(
            serial=args.serial,
            label=args.label,
            push_depot=args.push_depot,
            watch=args.watch,
            timeout_s=args.timeout,
            out_path=args.out,
        )
    elif args.cmd == "runtime":
        run_runtime_benchmark(
            serial=args.serial,
            label=args.label,
            duration_s=args.duration,
            launch_runs=args.launch_runs,
            skip_intro=not args.no_skip_intro,
            out_path=args.out,
        )
    elif args.cmd == "apk":
        if args.docker:
            run_docker_apk_benchmark(label=args.label, out_path=args.out)
        else:
            collect_github_apk_benchmark(
                run_id=args.run_id,
                repo=args.repo,
                label=args.label,
                apk_path=args.apk,
                out_path=args.out,
            )
    elif args.cmd == "compare":
        base, cand, rows = compare_files(args.baseline, args.candidate)
        md = render_markdown(base, cand, rows)
        print(md)
        if args.markdown:
            args.markdown.parent.mkdir(parents=True, exist_ok=True)
            args.markdown.write_text(md, encoding="utf-8")
            print(f"Wrote Markdown diff -> {args.markdown}")
        if args.html:
            args.html.parent.mkdir(parents=True, exist_ok=True)
            args.html.write_text(render_html(base, cand, rows), encoding="utf-8")
            print(f"Wrote HTML report -> {args.html}")
    elif args.cmd == "list":
        if not RESULTS_DIR.is_dir():
            print("No benchmark results saved yet.")
            return 0
        files = sorted(RESULTS_DIR.glob("*.json"))
        if not files:
            print("No benchmark results saved yet.")
            return 0
        for f in files:
            try:
                d = json.loads(f.read_text(encoding="utf-8"))
                sha = (d.get("git") or {}).get("sha", "?")
                print(f"  {f.name:<58} kind={d.get('kind', '?'):<8} label={d.get('label', '?'):<16} sha={sha}")
            except Exception:
                print(f"  {f.name}")
    return 0


if __name__ == "__main__":
    raise SystemExit(main())
