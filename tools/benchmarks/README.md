# SilksongAndroid Benchmark Suite

Repeatable, machine-readable benchmarks covering every layer of the port so every optimization can be timed against an exact baseline.

All results are stored as versioned JSON under `tools/benchmarks/results/` with git SHA, version, and hardware metadata.

## Commands

### 1. Host Tooling (`host`)
Benchmarks `BundleSurgery` (Vulkan shader extraction, header normalization, Addressables `retarget-tree`), `ModWeaver` (`builtin`), and the C# test suites against temporary copies of your Linux depot (never modifies the original depot).

```powershell
# Auto-selects native .NET 8 SDK if installed, otherwise Docker (.NET 8 SDK image):
python tools/benchmarks/bench.py host --depot "Hollow Knight Silksong" --label baseline

# Full 2,068-bundle retarget stress test:
python tools/benchmarks/bench.py host --depot "Hollow Knight Silksong" --full-retarget --label baseline-full
```

### 2. On-Device / Emulator Porting Pipeline (`porting`)
Pushes the Linux depot (excluding soundtrack/Steam extras), monitors `[BENCH]` stage markers in `launcher.log`, and parses all 7 phases of `build-il2cpp.sh` from `build/compile.log`.

```powershell
# Push depot and wait for porting to finish:
python tools/benchmarks/bench.py porting --push-depot "Hollow Knight Silksong" --watch --label baseline

# Or collect timings after a completed porting run:
python tools/benchmarks/bench.py porting --label baseline
```

### 3. In-Game Runtime & Startup (`runtime`)
Enables headless `perf_log=true` (overlay drawing off), measures cold launch + scene loads + `[ShaderWarmup]`, polls `dumpsys meminfo` & `dumpsys gfxinfo`, and parses `PerfOverlay`'s CSV (`fps`, `ms_p50`, `ms_p99`, `pct_at_cap`, `main_ms`, `rnd_ms`, `gpu_ms`, `dc`, `sp`, `bt`, `ram_mb`, `watts`, `mj_per_frame`).

```powershell
python tools/benchmarks/bench.py runtime --duration 45 --launch-runs 2 --label baseline
```

### 4. APK Build (`apk`)
Records per-step APK build timings and output size from GitHub Actions `release.yml` (or a local `--docker` build).

```powershell
python tools/benchmarks/bench.py apk --label baseline
```

### 5. A/B Comparison (`compare`)
Compares any two JSON files of the same `kind`, printing a Markdown delta table and optionally writing an HTML visual report.

```powershell
python tools/benchmarks/bench.py compare tools/benchmarks/results/<baseline>.json tools/benchmarks/results/<candidate>.json --html diff.html
```
