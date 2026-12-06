"""Host-side / Docker tooling benchmarks against a real Silksong Linux depot.

Measures every PC-runnable stage cleanly on non-destructive temporary copies
of the depot so the original game files are never modified:
  - Depot inventory (sizes & file counts)
  - BundleSurgery:
      * extract-vulkan-android on globalgamemanagers.assets, resources.assets, sharedassets0.assets
      * set-unity-version / set-graphics-apis / set-build-version
      * retarget-tree on a deterministic stratified bundle sample (or full 2,000+ tree)
  - ModWeaver:
      * builtin weaves against a temp copy of Managed/
  - Automated C# unit test suites (ModWeaver.RegressionTests, ConfigTests, DualScreenTests)

Runs natively when .NET 8+ SDK is available, or transparently inside Docker
(`mcr.microsoft.com/dotnet/sdk:8.0`) when `--docker` is passed or no host SDK exists.
"""

from __future__ import annotations

import json
import os
import shutil
import time
from pathlib import Path
from typing import Any

from common import (
    REPO_ROOT,
    WORK_DIR,
    find_depot_data_dir,
    format_ms,
    git_info,
    has_docker_daemon,
    has_dotnet_sdk,
    host_info,
    print_kv_table,
    run_cmd,
    save_result,
    utc_now_iso,
)

UNITY_VERSION = "6000.0.52f1"
GRAPHICS_APIS = "21"
SHADER_ASSETS = ("globalgamemanagers.assets", "resources.assets", "sharedassets0.assets")
NORMALIZE_FILES = (
    "globalgamemanagers",
    "level0",
    "globalgamemanagers.assets",
    "resources.assets",
    "sharedassets0.assets",
)


def inventory_depot(data_dir: Path) -> dict[str, Any]:
    t0 = time.perf_counter()
    total_files = 0
    total_bytes = 0
    for f in data_dir.rglob("*"):
        if f.is_file():
            total_files += 1
            total_bytes += f.stat().st_size

    managed_dlls = list((data_dir / "Managed").glob("*.dll")) if (data_dir / "Managed").is_dir() else []
    aa_dir = data_dir / "StreamingAssets" / "aa"
    bundles = sorted(aa_dir.rglob("*.bundle")) if aa_dir.is_dir() else []
    bundle_bytes = sum(b.stat().st_size for b in bundles)

    shader_sizes = {}
    for name in SHADER_ASSETS:
        p = data_dir / name
        if p.is_file():
            shader_sizes[name] = p.stat().st_size

    scan_ms = round((time.perf_counter() - t0) * 1000.0, 2)
    return {
        "data_dir_name": data_dir.name,
        "total_files": total_files,
        "total_bytes": total_bytes,
        "total_mb": round(total_bytes / (1024 * 1024), 2),
        "managed_dll_count": len(managed_dlls),
        "managed_bytes": sum(d.stat().st_size for d in managed_dlls),
        "bundle_count": len(bundles),
        "bundle_bytes": bundle_bytes,
        "bundle_mb": round(bundle_bytes / (1024 * 1024), 2),
        "shader_asset_bytes": shader_sizes,
        "scan_ms": scan_ms,
    }


def select_stratified_bundles(aa_dir: Path, sample_count: int) -> list[Path]:
    """Pick a deterministic spread of smallest, middle, and largest bundles."""
    all_bundles = sorted(
        (b for b in aa_dir.rglob("*.bundle") if b.is_file()),
        key=lambda p: (p.stat().st_size, p.as_posix()),
    )
    if sample_count <= 0 or sample_count >= len(all_bundles):
        return all_bundles
    n = len(all_bundles)
    indices = sorted({int(round(i * (n - 1) / (sample_count - 1))) for i in range(sample_count)})
    return [all_bundles[i] for i in indices]


def _run_native(
    data_dir: Path,
    *,
    sample_bundles: int,
    full_retarget: bool,
    run_tests: bool,
) -> dict[str, Any]:
    work = WORK_DIR / "host_native"
    if work.exists():
        shutil.rmtree(work)
    work.mkdir(parents=True, exist_ok=True)

    metrics: dict[str, Any] = {}

    # 1. Build BundleSurgery & ModWeaver
    build_results: dict[str, Any] = {}
    for name, csproj in [
        ("bundle_surgery", REPO_ROOT / "tools" / "bundle-surgery" / "BundleSurgery.csproj"),
        ("mod_weaver", REPO_ROOT / "tools" / "mod-weaver" / "ModWeaver.csproj"),
    ]:
        t0 = time.perf_counter()
        r = run_cmd(["dotnet", "build", "-c", "Release", str(csproj)], cwd=REPO_ROOT)
        ms = round((time.perf_counter() - t0) * 1000.0, 2)
        if r.returncode != 0:
            raise RuntimeError(f"dotnet build {name} failed:\n{r.stdout}\n{r.stderr}")
        build_results[name] = {"build_ms": ms}
    metrics["tool_builds"] = build_results

    surgery_dll = _find_release_dll(REPO_ROOT / "tools" / "bundle-surgery", "BundleSurgery.dll")
    weaver_dll = _find_release_dll(REPO_ROOT / "tools" / "mod-weaver", "ModWeaver.dll")

    # 2. BundleSurgery shader extraction on real depot .assets
    img_dir = work / "image"
    img_dir.mkdir(parents=True, exist_ok=True)
    shader_results: dict[str, Any] = {}
    shader_total_ms = 0.0
    shader_total_in = 0
    shader_total_out = 0
    for asset_name in SHADER_ASSETS:
        src = data_dir / asset_name
        if not src.is_file():
            continue
        dst = img_dir / asset_name
        t0 = time.perf_counter()
        r = run_cmd(["dotnet", str(surgery_dll), "extract-vulkan-android", str(src), str(dst)])
        ms = round((time.perf_counter() - t0) * 1000.0, 2)
        if r.returncode != 0 or not dst.is_file():
            raise RuntimeError(f"extract-vulkan-android {asset_name} failed:\n{r.stdout}\n{r.stderr}")
        in_bytes = src.stat().st_size
        out_bytes = dst.stat().st_size
        mb_s = round((in_bytes / (1024 * 1024)) / max(ms / 1000.0, 1e-6), 2)
        shader_results[asset_name] = {
            "ms": ms,
            "in_bytes": in_bytes,
            "out_bytes": out_bytes,
            "mb_per_s": mb_s,
        }
        shader_total_ms += ms
        shader_total_in += in_bytes
        shader_total_out += out_bytes

    metrics["bundle_surgery_shaders"] = {
        "files": shader_results,
        "total_ms": round(shader_total_ms, 2),
        "total_in_mb": round(shader_total_in / (1024 * 1024), 2),
        "total_out_mb": round(shader_total_out / (1024 * 1024), 2),
        "throughput_mb_per_s": round(
            (shader_total_in / (1024 * 1024)) / max(shader_total_ms / 1000.0, 1e-6), 2
        ),
    }

    # 3. BundleSurgery header normalization
    for extra in ("globalgamemanagers", "level0"):
        src = data_dir / extra
        if src.is_file():
            shutil.copy2(src, img_dir / extra)
    t0 = time.perf_counter()
    for name in NORMALIZE_FILES:
        f = img_dir / name
        if f.is_file():
            r = run_cmd(["dotnet", str(surgery_dll), "set-unity-version", str(f), UNITY_VERSION])
            if r.returncode != 0:
                raise RuntimeError(f"set-unity-version {name} failed: {r.stderr}")
    ggm = img_dir / "globalgamemanagers"
    for verb, arg in [("set-graphics-apis", GRAPHICS_APIS), ("set-build-version", UNITY_VERSION)]:
        r = run_cmd(["dotnet", str(surgery_dll), verb, str(ggm), arg])
        if r.returncode != 0:
            raise RuntimeError(f"{verb} failed: {r.stderr}")
    metrics["bundle_surgery_normalize"] = {"total_ms": round((time.perf_counter() - t0) * 1000.0, 2)}

    # 4. BundleSurgery retarget-tree (stratified sample or full tree)
    aa_dir = data_dir / "StreamingAssets" / "aa"
    if aa_dir.is_dir():
        chosen = select_stratified_bundles(aa_dir, 0 if full_retarget else sample_bundles)
        sample_src = work / "bundles_in"
        sample_dst = work / "bundles_out"
        sample_src.mkdir(parents=True, exist_ok=True)
        sample_dst.mkdir(parents=True, exist_ok=True)
        total_in_bytes = 0
        for b in chosen:
            rel = b.relative_to(aa_dir)
            target = sample_src / rel
            target.parent.mkdir(parents=True, exist_ok=True)
            shutil.copy2(b, target)
            total_in_bytes += b.stat().st_size

        t0 = time.perf_counter()
        r = run_cmd(["dotnet", str(surgery_dll), "retarget-tree", str(sample_src), str(sample_dst)])
        ms = round((time.perf_counter() - t0) * 1000.0, 2)
        if r.returncode != 0:
            raise RuntimeError(f"retarget-tree failed:\n{r.stdout}\n{r.stderr}")
        out_bundles = list(sample_dst.rglob("*.bundle"))
        total_out_bytes = sum(b.stat().st_size for b in out_bundles)
        secs = max(ms / 1000.0, 1e-6)
        metrics["bundle_surgery_retarget"] = {
            "mode": "full" if full_retarget else "stratified_sample",
            "bundle_count": len(chosen),
            "output_count": len(out_bundles),
            "in_mb": round(total_in_bytes / (1024 * 1024), 2),
            "out_mb": round(total_out_bytes / (1024 * 1024), 2),
            "total_ms": ms,
            "bundles_per_s": round(len(chosen) / secs, 2),
            "mb_per_s": round((total_in_bytes / (1024 * 1024)) / secs, 2),
        }

    # 5. ModWeaver builtin pass on temp copy of Managed/
    managed_src = data_dir / "Managed"
    if managed_src.is_dir():
        asm_copy = work / "managed"
        shutil.copytree(managed_src, asm_copy)
        t0 = time.perf_counter()
        r = run_cmd(["dotnet", str(weaver_dll), "builtin", "--assemblies", str(asm_copy)])
        ms = round((time.perf_counter() - t0) * 1000.0, 2)
        if r.returncode != 0:
            raise RuntimeError(f"ModWeaver builtin failed:\n{r.stdout}\n{r.stderr}")
        metrics["mod_weaver_builtin"] = {
            "total_ms": ms,
            "assembly_count": len(list(asm_copy.glob("*.dll"))),
            "output_lines": [ln.strip() for ln in r.stdout.splitlines() if ln.strip()][:10],
        }

    # 6. C# unit test suites
    if run_tests:
        metrics["unit_tests"] = _run_csharp_tests()

    shutil.rmtree(work, ignore_errors=True)
    return metrics


def _find_release_dll(project_dir: Path, dll_name: str) -> Path:
    candidates = list((project_dir / "bin" / "Release").rglob(dll_name))
    if not candidates:
        raise FileNotFoundError(f"Could not find {dll_name} under {project_dir / 'bin' / 'Release'}")
    return candidates[0]


def _run_csharp_tests() -> dict[str, Any]:
    suites = {
        "mod_weaver_regression": REPO_ROOT / "tools" / "mod-weaver" / "tests" / "ModWeaver.RegressionTests.csproj",
        "bepinex_config": REPO_ROOT / "tools" / "bepinex-shim" / "tests" / "ConfigTests.csproj",
        "dualscreen": REPO_ROOT / "tools" / "silksong-patches" / "tests" / "DualScreenTests.csproj",
    }
    results: dict[str, Any] = {}
    for name, csproj in suites.items():
        if not csproj.is_file():
            continue
        t0 = time.perf_counter()
        r = run_cmd(["dotnet", "run", "-c", "Release", "--project", str(csproj)], cwd=REPO_ROOT)
        ms = round((time.perf_counter() - t0) * 1000.0, 2)
        results[name] = {
            "passed": r.returncode == 0,
            "ms": ms,
            "tail": "\n".join((r.stdout + "\n" + r.stderr).strip().splitlines()[-3:]),
        }
    return results


def _run_in_docker(
    depot_root: Path,
    *,
    sample_bundles: int,
    full_retarget: bool,
    run_tests: bool,
    docker_image: str,
) -> dict[str, Any]:
    """Run the exact same host_bench inside a .NET 8 SDK Docker container."""
    WORK_DIR.mkdir(parents=True, exist_ok=True)
    out_json = WORK_DIR / "docker_host_metrics.json"
    if out_json.exists():
        out_json.unlink()

    inner_cmd = [
        "python3",
        "/workspace/tools/benchmarks/host_bench.py",
        "--inner-native",
        "--depot",
        "/depot",
        "--sample-bundles",
        str(sample_bundles),
        "--out-inner",
        "/workspace/tools/benchmarks/.work/docker_host_metrics.json",
    ]
    if full_retarget:
        inner_cmd.append("--full-retarget")
    if not run_tests:
        inner_cmd.append("--no-tests")

    # Ensure python3 is available inside the container (dotnet/sdk:8.0 is Debian bookworm).
    shell_cmd = (
        "command -v python3 >/dev/null 2>&1 || (apt-get update -qq && apt-get install -y -qq python3 >/dev/null); "
        + " ".join(inner_cmd)
    )
    cmd = [
        "docker",
        "run",
        "--rm",
        "-v",
        f"{REPO_ROOT}:/workspace",
        "-v",
        f"{depot_root}:/depot:ro",
        "-v",
        "silksong-bench-nuget:/root/.nuget/packages",
        "-w",
        "/workspace",
        docker_image,
        "bash",
        "-lc",
        shell_cmd,
    ]
    r = run_cmd(cmd, capture=False)
    if r.returncode != 0 or not out_json.is_file():
        raise RuntimeError(f"Docker host benchmark failed with exit code {r.returncode}")
    data = json.loads(out_json.read_text(encoding="utf-8"))
    out_json.unlink(missing_ok=True)
    return data


def run_host_benchmark(
    depot: Path,
    *,
    label: str = "baseline",
    sample_bundles: int = 60,
    full_retarget: bool = False,
    run_tests: bool = True,
    use_docker: bool | None = None,
    docker_image: str = "mcr.microsoft.com/dotnet/sdk:8.0",
    out_path: Path | None = None,
) -> Path:
    data_dir = find_depot_data_dir(depot)
    print(f"[host] Scanning Linux depot at {data_dir} ...")
    inv = inventory_depot(data_dir)

    native_ok = has_dotnet_sdk(8)
    docker_ok = has_docker_daemon()

    if use_docker is None:
        mode = "native" if native_ok else ("docker" if docker_ok else "inventory_only")
    elif use_docker:
        if not docker_ok:
            raise RuntimeError("--docker requested, but Docker daemon is not reachable.")
        mode = "docker"
    else:
        if not native_ok:
            raise RuntimeError("Native .NET 8+ SDK not found. Install .NET 8 SDK or pass --docker.")
        mode = "native"

    print(f"[host] Execution mode: {mode}")
    tooling_metrics: dict[str, Any] = {}
    if mode == "native":
        tooling_metrics = _run_native(
            data_dir,
            sample_bundles=sample_bundles,
            full_retarget=full_retarget,
            run_tests=run_tests,
        )
    elif mode == "docker":
        tooling_metrics = _run_in_docker(
            data_dir,
            sample_bundles=sample_bundles,
            full_retarget=full_retarget,
            run_tests=run_tests,
            docker_image=docker_image,
        )
    else:
        print(
            "[host] WARNING: Neither .NET 8+ SDK nor a running Docker daemon was found; "
            "saving depot inventory only. Install .NET 8 SDK or start Docker Desktop for full host benchmarks."
        )

    payload: dict[str, Any] = {
        "schema_version": 1,
        "kind": "host",
        "label": label,
        "timestamp": utc_now_iso(),
        "git": git_info(),
        "host": host_info(),
        "execution_mode": mode,
        "depot_inventory": inv,
        **tooling_metrics,
    }
    saved = save_result("host", label, payload, out_path=out_path)

    rows = [
        ("Depot data size", f"{inv['total_mb']} MB ({inv['total_files']} files)"),
        ("Managed DLLs", str(inv["managed_dll_count"])),
        ("Addressables bundles", f"{inv['bundle_count']} ({inv['bundle_mb']} MB)"),
        ("Inventory scan", format_ms(inv["scan_ms"])),
    ]
    if "bundle_surgery_shaders" in tooling_metrics:
        s = tooling_metrics["bundle_surgery_shaders"]
        rows.append(("Shader Vulkan extract", f"{format_ms(s['total_ms'])} ({s['throughput_mb_per_s']} MB/s)"))
    if "bundle_surgery_normalize" in tooling_metrics:
        rows.append(("Header normalize", format_ms(tooling_metrics["bundle_surgery_normalize"]["total_ms"])))
    if "bundle_surgery_retarget" in tooling_metrics:
        rt = tooling_metrics["bundle_surgery_retarget"]
        rows.append(
            (
                f"Retarget ({rt['bundle_count']} bundles)",
                f"{format_ms(rt['total_ms'])} ({rt['bundles_per_s']} bundles/s, {rt['mb_per_s']} MB/s)",
            )
        )
    if "mod_weaver_builtin" in tooling_metrics:
        rows.append(("ModWeaver builtin", format_ms(tooling_metrics["mod_weaver_builtin"]["total_ms"])))
    if "unit_tests" in tooling_metrics:
        for tname, tinfo in tooling_metrics["unit_tests"].items():
            status = "PASS" if tinfo["passed"] else "FAIL"
            rows.append((f"Test: {tname}", f"{status} ({format_ms(tinfo['ms'])})"))
    rows.append(("Saved JSON", str(saved)))
    print_kv_table(f"Host Benchmark ({label})", rows)
    return saved


if __name__ == "__main__":
    import argparse

    parser = argparse.ArgumentParser()
    parser.add_argument("--inner-native", action="store_true")
    parser.add_argument("--depot", type=Path, required=True)
    parser.add_argument("--sample-bundles", type=int, default=60)
    parser.add_argument("--full-retarget", action="store_true")
    parser.add_argument("--no-tests", action="store_true")
    parser.add_argument("--out-inner", type=Path)
    args = parser.parse_args()
    if args.inner_native:
        data_dir = find_depot_data_dir(args.depot)
        res = _run_native(
            data_dir,
            sample_bundles=args.sample_bundles,
            full_retarget=args.full_retarget,
            run_tests=not args.no_tests,
        )
        args.out_inner.parent.mkdir(parents=True, exist_ok=True)
        args.out_inner.write_text(json.dumps(res, indent=2) + "\n", encoding="utf-8")
