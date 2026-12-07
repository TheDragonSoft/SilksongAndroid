"""On-device Clang/IL2CPP compilation & incremental-diff microbenchmark harness.

Runs completely isolated under `/data/local/tmp/silksong-bench/` on any connected
ARM64 Android device (such as the Galaxy Tab A9+ Snapdragon 695) using the REAL
Silksong generated C++ TUs already in `/sdcard/Android/data/.../files/build/cpp/`
and the real Unity IL2CPP runtime headers in `files/unity/`, without modifying
the installed app, its build directory, or its saves.

Measures:
  1. Compiler flag matrix: -O2 (baseline) vs -Os vs -O1 vs -Oz vs -march=armv8.2-a
     vs -fno-stack-protector vs no-PCH vs Jumbo/Unity-TU batching
  2. Parallelism (`JOBS`) scaling sweep: 2, 4, 6, 8 parallel clang workers + thermal curve
  3. Giant TU profiling (e.g. 36 MB Il2CppInvokerTable.cpp: -O2 vs -Os vs -O1 vs -O0)
  4. Incremental hash-diff shell loop microbenchmark: old `grep|head|cut` O(N^2) loop
     vs optimized single-pass `awk` + POSIX parameter expansion across all 961 real TUs
"""

from __future__ import annotations

import gzip
import hashlib
import io
import json
import re
import statistics
import tarfile
import tempfile
import time
import urllib.request
import zipfile
from pathlib import Path
from typing import Any

from common import (
    EXT_FILES_DIR,
    WORK_DIR,
    adb_cmd,
    adb_shell,
    detect_adb_serial,
    device_info,
    format_ms,
    git_info,
    print_kv_table,
    run_cmd,
    save_result,
    utc_now_iso,
)

REMOTE_BENCH = "/data/local/tmp/silksong-bench"
REMOTE_TC = f"{REMOTE_BENCH}/tc"
REMOTE_CPP = f"{EXT_FILES_DIR}/build/cpp"
REMOTE_UNITY = f"{EXT_FILES_DIR}/unity"

TERMUX_REPO = "https://packages.termux.dev/apt/termux-main"
TERMUX_INDEX = f"{TERMUX_REPO}/dists/stable/main/binary-aarch64/Packages.gz"
TERMUX_PKGS = [
    "clang", "libllvm", "lld", "libcompiler-rt", "binutils",
    "libc++", "libffi", "libxml2", "libicu", "ncurses", "zlib", "zstd",
    "liblzma", "libiconv",
]
NDK_URL = "https://dl.google.com/android/repository/android-ndk-r27c-linux.zip"
NDK_ROOT = "android-ndk-r27c/toolchains/llvm/prebuilt/linux-x86_64/sysroot/"

BASE_DEF = (
    "-DANDROID -DHAVE_INTTYPES_H -DNDEBUG -DTARGET_ARM64 -DGC_NOT_DLL "
    "-DBASELIB_INLINE_NAMESPACE=il2cpp_baselib "
    "-DIL2CPP_MONO_DEBUGGER_DISABLED -DRUNTIME_IL2CPP "
    "-DIL2CPP_ENABLE_WRITE_BARRIERS=1 -DIL2CPP_INCREMENTAL_TIME_SLICE=3 "
    "-DIL2CPP_DEFAULT_DATA_DIR_PATH=Data "
    "-D__ANDROID_UNAVAILABLE_SYMBOLS_ARE_WEAK__"
)
BASE_WARN = (
    "-Wno-invalid-offsetof -Wno-missing-declarations -Wno-unused-value "
    "-Wno-unknown-warning-option -Wno-pragma-once-outside-header "
    "-Wno-tautological-compare -Wno-null-conversion -Wno-undef-prefix"
)


def _read_device_temp_c(serial: str) -> float | None:
    raw = adb_shell(serial, "cat /sys/class/power_supply/battery/temp 2>/dev/null || echo ''").strip()
    if raw.lstrip("-").isdigit():
        return round(int(raw) / 10.0, 1)
    return None


def _extract_deb_ar_to_tar_bytes(deb_bytes: bytes) -> tuple[str, bytes]:
    if not deb_bytes.startswith(b"!<arch>\n"):
        raise RuntimeError("Not an ar archive")
    pos = 8
    while pos + 60 <= len(deb_bytes):
        header = deb_bytes[pos : pos + 60]
        pos += 60
        name = header[:16].decode("ascii", "replace").strip().rstrip("/")
        size = int(header[48:58].decode("ascii").strip())
        payload = deb_bytes[pos : pos + size]
        pos += size + (size & 1)
        if name.startswith("data.tar"):
            return name, payload
    raise RuntimeError("No data.tar.* member found in .deb")


def ensure_remote_toolchain(serial: str) -> None:
    """Stage Termux aarch64 clang + NDK r27c sysroot in /data/local/tmp/silksong-bench/tc once."""
    check = adb_shell(
        serial,
        f'LD_LIBRARY_PATH={REMOTE_TC}/usr/lib {REMOTE_TC}/usr/bin/clang --version 2>/dev/null | head -n 1',
    ).strip()
    has_sysroot = adb_shell(serial, f'test -f {REMOTE_TC}/sysroot/usr/include/stdio.h && echo OK || echo NO').strip()
    if "clang version" in check and has_sysroot == "OK":
        print(f"[compile] Remote toolchain ready: {check}")
        return

    print(f"[compile] Staging isolated aarch64 clang + NDK sysroot into {REMOTE_TC} ...")
    cache_dir = WORK_DIR / "tc_cache"
    cache_dir.mkdir(parents=True, exist_ok=True)
    tc_tarball = cache_dir / "tc_aarch64_sysroot.tar"

    if not tc_tarball.is_file():
        print("[compile] Downloading Termux aarch64 package index ...")
        idx_raw = gzip.decompress(urllib.request.urlopen(TERMUX_INDEX, timeout=60).read()).decode("utf-8")
        pkgs: dict[str, dict[str, str]] = {}
        for stanza in idx_raw.split("\n\n"):
            fields: dict[str, str] = {}
            for line in stanza.splitlines():
                if line.startswith((" ", "\t")) or ":" not in line:
                    continue
                k, v = line.split(":", 1)
                fields[k] = v.strip()
            name = fields.get("Package")
            if name in TERMUX_PKGS:
                pkgs[name] = fields

        tmp_tar = cache_dir / "tc_aarch64_sysroot.tar.part"
        prefix = "data/data/com.termux/files/"
        with tarfile.open(tmp_tar, "w") as out_tar:
            for name in TERMUX_PKGS:
                info = pkgs[name]
                deb_path = cache_dir / f"{name}.deb"
                if not deb_path.is_file() or hashlib.sha256(deb_path.read_bytes()).hexdigest() != info["SHA256"]:
                    print(f"  fetching Termux {name} ({int(info.get('Size', 0)) // 1024} KB) ...")
                    url = f"{TERMUX_REPO}/{info['Filename']}"
                    deb_path.write_bytes(urllib.request.urlopen(url, timeout=120).read())
                member_name, payload = _extract_deb_ar_to_tar_bytes(deb_path.read_bytes())
                mode = "r:xz" if member_name.endswith(".xz") else ("r:gz" if member_name.endswith(".gz") else "r:*")
                if member_name.endswith(".zst"):
                    # Decompress via zstd or python compression.zstd (Python 3.14 has stdlib compression.zstd!)
                    from compression import zstd as py_zstd  # type: ignore[import-not-found]
                    payload = py_zstd.decompress(payload)
                    mode = "r:"
                with tarfile.open(fileobj=io.BytesIO(payload), mode=mode) as in_tar:
                    for m in in_tar.getmembers():
                        raw_name = m.name.lstrip("./")
                        if not raw_name.startswith(prefix):
                            continue
                        rel = raw_name[len(prefix) :]
                        if not rel:
                            continue
                        new_m = tarfile.TarInfo(name=rel)
                        new_m.size = m.size
                        new_m.mode = m.mode
                        new_m.type = m.type
                        if m.issym() or m.islnk():
                            ln = m.linkname.lstrip("./")
                            if ln.startswith(prefix):
                                ln = ln[len(prefix) :]
                            new_m.linkname = ln
                            out_tar.addfile(new_m)
                        elif m.isdir():
                            out_tar.addfile(new_m)
                        elif m.isfile():
                            fobj = in_tar.extractfile(m)
                            out_tar.addfile(new_m, fobj)

            # Fetch NDK r27c sysroot via HTTP Range reads (same 3-request trick as ToolchainFetcher.kt!)
            print("  fetching NDK r27c aarch64 sysroot via HTTP Range ...")
            req = urllib.request.Request(NDK_URL, method="HEAD")
            with urllib.request.urlopen(req, timeout=30) as resp:
                total_len = int(resp.headers["Content-Length"])

            def range_get(start: int, end: int) -> bytes:
                r = urllib.request.Request(NDK_URL, headers={"Range": f"bytes={start}-{end}"})
                with urllib.request.urlopen(r, timeout=120) as rsp:
                    return rsp.read()

            tail_len = min(131072, total_len)
            tail = range_get(total_len - tail_len, total_len - 1)
            eocd = tail.rfind(b"PK\x05\x06")
            cd_size = int.from_bytes(tail[eocd + 12 : eocd + 16], "little")
            cd_off = int.from_bytes(tail[eocd + 16 : eocd + 20], "little")
            if cd_off == 0xFFFFFFFF or cd_size == 0xFFFFFFFF:
                eocd64 = tail.rfind(b"PK\x06\x06")
                cd_size = int.from_bytes(tail[eocd64 + 40 : eocd64 + 48], "little")
                cd_off = int.from_bytes(tail[eocd64 + 48 : eocd64 + 56], "little")
            cd = range_get(cd_off, cd_off + cd_size - 1)

            # Parse wanted entries from central directory
            wanted: list[tuple[str, int, int, int, int]] = []
            off = 0
            while off + 46 <= len(cd) and cd[off : off + 4] == b"PK\x01\x02":
                method = int.from_bytes(cd[off + 10 : off + 12], "little")
                comp = int.from_bytes(cd[off + 20 : off + 24], "little")
                nlen = int.from_bytes(cd[off + 28 : off + 30], "little")
                elen = int.from_bytes(cd[off + 30 : off + 32], "little")
                clen = int.from_bytes(cd[off + 32 : off + 34], "little")
                ext_attr = int.from_bytes(cd[off + 38 : off + 42], "little")
                lhoff = int.from_bytes(cd[off + 42 : off + 46], "little")
                ename = cd[off + 46 : off + 46 + nlen].decode("utf-8", "replace")
                if ename.startswith(NDK_ROOT + "usr/include/") or ename.startswith(NDK_ROOT + "usr/lib/aarch64-linux-android/"):
                    wanted.append((ename, lhoff, comp, method, ext_attr >> 16))
                off += 46 + nlen + elen + clen
            wanted.sort(key=lambda x: x[1])
            first_off = wanted[0][1]
            last_end = wanted[-1][1] + 512 + wanted[-1][2]
            span = range_get(first_off, min(cd_off - 1, last_end + 65536))
            import zlib as _zlib

            for ename, lhoff, comp, method, mode in wanted:
                rel = "sysroot/" + ename[len(NDK_ROOT) :]
                if rel.endswith("/"):
                    continue
                rel_pos = lhoff - first_off
                lnlen = int.from_bytes(span[rel_pos + 26 : rel_pos + 28], "little")
                lelen = int.from_bytes(span[rel_pos + 28 : rel_pos + 30], "little")
                body = span[rel_pos + 30 + lnlen + lelen : rel_pos + 30 + lnlen + lelen + comp]
                data_bytes = body if method == 0 else _zlib.decompress(body, -15)
                ti = tarfile.TarInfo(name=rel)
                if mode and (mode & 0xF000) == 0xA000:
                    ti.type = tarfile.SYMTYPE
                    ti.linkname = data_bytes.decode("utf-8")
                    out_tar.addfile(ti)
                else:
                    ti.size = len(data_bytes)
                    ti.mode = (mode & 0o777) or 0o644
                    out_tar.addfile(ti, io.BytesIO(data_bytes))
        tmp_tar.replace(tc_tarball)

    print(f"[compile] Pushing toolchain tarball ({tc_tarball.stat().st_size // (1024 * 1024)} MB) to device ...")
    adb_shell(serial, f"rm -rf {REMOTE_TC} && mkdir -p {REMOTE_TC}")
    r = run_cmd(adb_cmd(serial, "push", str(tc_tarball), f"{REMOTE_BENCH}/tc.tar"), capture=False)
    if r.returncode != 0:
        raise RuntimeError("Failed pushing tc.tar to device")
    adb_shell(serial, f"tar -xf {REMOTE_BENCH}/tc.tar -C {REMOTE_TC} && rm -f {REMOTE_BENCH}/tc.tar", timeout=180, check=True)
    ver = adb_shell(serial, f"LD_LIBRARY_PATH={REMOTE_TC}/usr/lib {REMOTE_TC}/usr/bin/clang --version | head -n 1").strip()
    print(f"[compile] Verified remote clang: {ver}")


def select_device_tu_corpus(serial: str, sample_count: int = 16, include_invoker: bool = True) -> list[dict[str, Any]]:
    """Select a stratified corpus of real Silksong .cpp TUs from the device."""
    raw = adb_shell(serial, f'ls -l {REMOTE_CPP}/*.cpp 2>/dev/null')
    all_tus: list[tuple[int, str]] = []
    for line in raw.splitlines():
        parts = line.split()
        if len(parts) >= 8 and parts[-1].endswith(".cpp"):
            size = int(parts[4]) if parts[4].isdigit() else 0
            path = parts[-1]
            all_tus.append((size, path))
    if not all_tus:
        raise RuntimeError(f"No .cpp files found under {REMOTE_CPP} on device {serial}")

    all_tus.sort(key=lambda x: (x[0], x[1]))
    invoker = [t for t in all_tus if t[1].endswith("/Il2CppInvokerTable.cpp")]
    regular = [t for t in all_tus if not t[1].endswith("/Il2CppInvokerTable.cpp")]

    n = len(regular)
    idxs = sorted({int(round(i * (n - 1) / max(sample_count - 1, 1))) for i in range(min(sample_count, n))})
    chosen = [regular[i] for i in idxs]
    if include_invoker and invoker:
        chosen.append(invoker[0])

    corpus: list[dict[str, Any]] = []
    for sz, path in chosen:
        name = Path(path).name
        if sz >= 10_000_000:
            cls = "monster_36mb"
        elif sz >= 2_500_000:
            cls = "large"
        elif sz >= 500_000:
            cls = "medium"
        else:
            cls = "small"
        corpus.append({"name": name, "path": path, "src_bytes": sz, "size_class": cls})
    return corpus


def run_compile_experiment(
    serial: str,
    corpus: list[dict[str, Any]],
    *,
    label: str,
    experiment_group: str = "porting_flags",
    opt: str = "-O2",
    arch: str = "armv8-a",
    extra_flags: str = "-fstack-protector -funwind-tables",
    use_pch: bool = True,
    jobs: int = 1,
    jumbo_batch: int = 0,
    invoker_opt: str | None = None,
    notes: str = "",
) -> Path:
    """Compile the corpus on-device under a specific flag/parallelism config and record exact timings."""
    dev = device_info(serial)
    temp_start = _read_device_temp_c(serial)

    work = f"{REMOTE_BENCH}/run"
    libil2cpp = f"{REMOTE_UNITY}/editor/Editor/Data/il2cpp/libil2cpp"
    external = f"{REMOTE_UNITY}/editor/Editor/Data/il2cpp/external"
    sysroot = f"{REMOTE_TC}/sysroot"
    clang = f"{REMOTE_TC}/usr/bin/clang"
    inc = (
        f"-I{REMOTE_CPP} -I{libil2cpp} -I{libil2cpp}/pch "
        f"-I{external}/baselib/Include -I{external}/baselib/Platforms/Android/Include "
        f"-I{external}/bdwgc/include -I{libil2cpp}/os/ClassLibraryPAL/brotli/include"
    )
    tgt = f"--target=aarch64-linux-android33 --sysroot={sysroot} -stdlib=libc++ --unwindlib=none"
    base_cxx = (
        f"-march={arch} {opt} -fPIC -fexceptions -fno-rtti {extra_flags} "
        f"-fvisibility=hidden -fomit-frame-pointer -fno-strict-overflow "
        f"-ffunction-sections -fdata-sections -no-canonical-prefixes {BASE_WARN}"
    )

    adb_shell(serial, f"rm -rf {work} && mkdir -p {work}")

    # Build PCH if enabled
    pch_build_ms = 0.0
    pch_flag = ""
    if use_pch:
        pch_cmd = (
            f'export LD_LIBRARY_PATH={REMOTE_TC}/usr/lib TMPDIR={work}; '
            f'T0=$(date +%s%3N); '
            f'{clang} -x c++-header -std=c++11 {base_cxx} {BASE_DEF} {inc} {tgt} '
            f'-o {work}/pch.pch {libil2cpp}/pch/pch-cpp.hpp 2>{work}/err.log; RC=$?; '
            f'T1=$(date +%s%3N); echo "RC=$RC MS=$((T1-T0))"'
        )
        out = adb_shell(serial, pch_cmd, timeout=120)
        m = re.search(r"RC=(\d+)\s+MS=(\d+)", out)
        if not m or m.group(1) != "0":
            err = adb_shell(serial, f"tail -n 10 {work}/err.log")
            raise RuntimeError(f"PCH build failed ({out.strip()}): {err}")
        pch_build_ms = float(m.group(2))
        pch_flag = f"-include-pch {work}/pch.pch"

    tu_results: list[dict[str, Any]] = []
    invoker_ms: float | None = None

    if jumbo_batch > 1:
        # Group regular TUs (excluding monster 36MB invoker table) into jumbo batch files
        regular = [t for t in corpus if t["size_class"] != "monster_36mb"]
        monsters = [t for t in corpus if t["size_class"] == "monster_36mb"]
        batches: list[tuple[str, list[dict[str, Any]]]] = []
        for idx in range(0, len(regular), jumbo_batch):
            chunk = regular[idx : idx + jumbo_batch]
            bname = f"jumbo_{idx // jumbo_batch}.cpp"
            inc_lines = "\\n".join(f'#include "{c["path"]}"' for c in chunk)
            adb_shell(serial, f'printf \'{inc_lines}\\n\' > {work}/{bname}')
            batches.append((bname, chunk))

        t_wall0 = time.perf_counter()
        # Compile batches with xargs -P jobs
        worker = (
            f'#!/system/bin/sh\n'
            f'f="$1"; b=$(basename "$f" .cpp)\n'
            f'T0=$(date +%s%3N)\n'
            f'{clang} -x c++ -std=c++11 {pch_flag} {base_cxx} {BASE_DEF} {inc} {tgt} -c "$f" -o "{work}/$b.o" 2>>{work}/err.log\n'
            f'RC=$?; T1=$(date +%s%3N)\n'
            f'SZ=$(stat -c %s "{work}/$b.o" 2>/dev/null || echo 0)\n'
            f'echo "TU:$b.cpp:$RC:$((T1-T0)):$SZ"\n'
        )
        adb_shell(serial, f"cat > {work}/w.sh <<'EOF'\n{worker}EOF\nchmod +x {work}/w.sh")
        list_txt = "\\n".join(f"{work}/{bname}" for bname, _ in batches)
        adb_shell(serial, f'printf "{list_txt}\\n" > {work}/todo.txt')
        run_out = adb_shell(
            serial,
            f'export LD_LIBRARY_PATH={REMOTE_TC}/usr/lib TMPDIR={work}; '
            f'xargs -P {jobs} -n 1 sh {work}/w.sh < {work}/todo.txt',
            timeout=900,
        )
        wall_ms = round((time.perf_counter() - t_wall0) * 1000.0, 2)
        b_map = {bname: sum(c["src_bytes"] for c in chunk) for bname, chunk in batches}
        for m in re.finditer(r"TU:([^:]+):(\d+):(\d+):(\d+)", run_out):
            bn, rc, ms_s, osz = m.group(1), int(m.group(2)), float(m.group(3)), int(m.group(4))
            if rc != 0:
                err = adb_shell(serial, f"tail -n 10 {work}/err.log")
                raise RuntimeError(f"Jumbo compile failed for {bn}: {err}")
            tu_results.append(
                {"name": bn, "size_class": f"jumbo_x{jumbo_batch}", "src_bytes": b_map.get(bn, 0), "obj_bytes": osz, "elapsed_ms": ms_s}
            )
        # Compile monster TUs if present
        for mon in monsters:
            m_opt = invoker_opt or opt
            m_cxx = base_cxx.replace(f" {opt} ", f" {m_opt} ", 1)
            m_pch = pch_flag if m_opt == opt else ""
            out = adb_shell(
                serial,
                f'export LD_LIBRARY_PATH={REMOTE_TC}/usr/lib TMPDIR={work}; '
                f'T0=$(date +%s%3N); '
                f'{clang} -x c++ -std=c++11 {m_pch} {m_cxx} {BASE_DEF} {inc} {tgt} '
                f'-c "{mon["path"]}" -o "{work}/mon.o" 2>>{work}/err.log; RC=$?; '
                f'T1=$(date +%s%3N); SZ=$(stat -c %s "{work}/mon.o" 2>/dev/null || echo 0); '
                f'echo "RC=$RC MS=$((T1-T0)) SZ=$SZ"',
                timeout=600,
            )
            mm = re.search(r"RC=(\d+)\s+MS=(\d+)\s+SZ=(\d+)", out)
            if not mm or mm.group(1) != "0":
                raise RuntimeError(f"Monster TU compile failed: {out}")
            invoker_ms = float(mm.group(2))
            wall_ms = round(wall_ms + invoker_ms, 2)
            tu_results.append(
                {
                    "name": mon["name"],
                    "size_class": mon["size_class"],
                    "src_bytes": mon["src_bytes"],
                    "obj_bytes": int(mm.group(3)),
                    "elapsed_ms": invoker_ms,
                }
            )
    else:
        # Standard per-TU compilation (largest first, exactly like build-il2cpp.sh!)
        ordered = sorted(corpus, key=lambda x: x["src_bytes"], reverse=True)
        worker = (
            f'#!/system/bin/sh\n'
            f'f="$1"; b=$(basename "$f")\n'
            f'T0=$(date +%s%3N)\n'
            f'OPT_USE="{opt}"; PCH_USE="{pch_flag}"\n'
            + (
                f'case "$b" in Il2CppInvokerTable.cpp|Il2CppUnresolvedIndirectCallStubs.cpp) '
                f'OPT_USE="{invoker_opt}"; PCH_USE="" ;; esac\n'
                if invoker_opt and invoker_opt != opt
                else ""
            )
            + f'CXXFLAGS="-march={arch} $OPT_USE -fPIC -fexceptions -fno-rtti {extra_flags} '
            f'-fvisibility=hidden -fomit-frame-pointer -fno-strict-overflow '
            f'-ffunction-sections -fdata-sections -no-canonical-prefixes {BASE_WARN}"\n'
            f'{clang} -x c++ -std=c++11 $PCH_USE $CXXFLAGS {BASE_DEF} {inc} {tgt} -c "$f" -o "{work}/$b.o" 2>>{work}/err.log\n'
            f'RC=$?; T1=$(date +%s%3N)\n'
            f'SZ=$(stat -c %s "{work}/$b.o" 2>/dev/null || echo 0)\n'
            f'echo "TU:$b:$RC:$((T1-T0)):$SZ"\n'
        )
        adb_shell(serial, f"cat > {work}/w.sh <<'EOF'\n{worker}EOF\nchmod +x {work}/w.sh")
        todo_lines = "\\n".join(t["path"] for t in ordered)
        adb_shell(serial, f'printf "{todo_lines}\\n" > {work}/todo.txt')

        t_wall0 = time.perf_counter()
        run_out = adb_shell(
            serial,
            f'export LD_LIBRARY_PATH={REMOTE_TC}/usr/lib TMPDIR={work}; '
            f'xargs -P {jobs} -n 1 sh {work}/w.sh < {work}/todo.txt',
            timeout=900,
        )
        wall_ms = round((time.perf_counter() - t_wall0) * 1000.0, 2)
        src_map = {t["name"]: t for t in ordered}
        for m in re.finditer(r"TU:([^:]+):(\d+):(\d+):(\d+)", run_out):
            bn, rc, ms_s, osz = m.group(1), int(m.group(2)), float(m.group(3)), int(m.group(4))
            if rc != 0:
                err = adb_shell(serial, f"tail -n 10 {work}/err.log")
                raise RuntimeError(f"TU compile failed for {bn} (rc={rc}): {err}")
            meta = src_map.get(bn, {"src_bytes": 0, "size_class": "unknown"})
            if bn == "Il2CppInvokerTable.cpp":
                invoker_ms = ms_s
            tu_results.append(
                {
                    "name": bn,
                    "size_class": meta["size_class"],
                    "src_bytes": meta["src_bytes"],
                    "obj_bytes": osz,
                    "elapsed_ms": ms_s,
                }
            )

    temp_end = _read_device_temp_c(serial)
    adb_shell(serial, f"rm -rf {work}")

    total_src = sum(t["src_bytes"] for t in tu_results)
    total_obj = sum(t["obj_bytes"] for t in tu_results)
    tu_ms_list = [t["elapsed_ms"] for t in tu_results]
    tu_sum_ms = round(sum(tu_ms_list), 2)
    src_kb_s = round((total_src / 1024.0) / max(wall_ms / 1000.0, 1e-6), 2)

    # Estimate full 961-TU Phase A wall time from KB/s throughput on the 1.4 GB corpus (1,450,000 KB)
    projected_phase_a_s = round((1_450_000.0 / max(src_kb_s, 1.0)), 1)

    payload: dict[str, Any] = {
        "schema_version": 1,
        "kind": "compile_micro",
        "label": label,
        "experiment_group": experiment_group,
        "timestamp": utc_now_iso(),
        "git": git_info(),
        "device": dev,
        "config": {
            "opt": opt,
            "invoker_opt": invoker_opt or opt,
            "arch": arch,
            "extra_flags": extra_flags,
            "pch": use_pch,
            "jobs": jobs,
            "jumbo_batch": jumbo_batch,
            "tu_count": len(corpus),
        },
        "summary": {
            "wall_ms": wall_ms,
            "pch_build_ms": pch_build_ms,
            "tu_sum_ms": tu_sum_ms,
            "tu_median_ms": round(statistics.median(tu_ms_list), 2) if tu_ms_list else 0.0,
            "src_total_bytes": total_src,
            "obj_total_bytes": total_obj,
            "src_kb_per_s": src_kb_s,
            "invoker_table_ms": invoker_ms,
            "projected_phase_a_s": projected_phase_a_s,
            "temp_start_c": temp_start,
            "temp_end_c": temp_end,
        },
        "tus": tu_results,
        "notes": notes,
    }
    saved = save_result("compile_micro", label, payload)
    print_kv_table(
        f"Compile Microbench ({label})",
        [
            ("Config", f"opt={opt} (invoker={invoker_opt or opt}) arch={arch} pch={use_pch} jobs={jobs} jumbo={jumbo_batch}"),
            ("Wall time", format_ms(wall_ms)),
            ("PCH build", format_ms(pch_build_ms)),
            ("Invoker 36MB TU", format_ms(invoker_ms) if invoker_ms is not None else "n/a"),
            ("Total .o size", f"{total_obj / 1024.0:.1f} KB"),
            ("Throughput", f"{src_kb_s:.1f} KB/s"),
            ("Projected Phase A", format_ms(projected_phase_a_s * 1000.0)),
            ("Saved JSON", str(saved)),
        ],
    )
    return saved


def benchmark_incremental_hash_diff(serial: str, *, label: str = "inc-hash-diff") -> Path:
    """Benchmark the old O(N^2) grep|head|cut manifest check vs fast single-pass awk on all 961 real TUs."""
    dev = device_info(serial)
    work = f"{REMOTE_BENCH}/hashbench"
    script = f"""
rm -rf {work} && mkdir -p {work}/obj
srcs=$(find -L {REMOTE_CPP} -name "*.cpp" | sort)
echo "$srcs" | xargs sha256sum > {work}/manifest
cp {work}/manifest {work}/now
# Touch fake .o files so the "unchanged" branch is exercised for all 961 files
awk -v tree="{REMOTE_CPP}/" '{{
    f=$2; sub("^"tree, "", f); gsub(/[^A-Za-z0-9._-]/, "_", f);
    print "{work}/obj/g" f ".o"
}}' {work}/now | xargs touch

# 1. OLD build-il2cpp.sh loop (per-file echo|tr + grep|head|cut)
obj_name() {{ printf '{work}/obj/%s%s.o' "$1" "$(echo "${{2#$3/}}" | tr -c 'A-Za-z0-9._-' '_')"; }}
T0=$(date +%s%3N)
: > {work}/todo_old
built=0
while read -r hash f; do
    out=$(obj_name g "$f" "{REMOTE_CPP}")
    old=$(grep -F "  $f" {work}/manifest 2>/dev/null | head -1 | cut -d' ' -f1)
    if [ -f "$out" ] && [ "$old" = "$hash" ]; then
        continue
    fi
    printf '%s\\n' "$f" >> {work}/todo_old
    built=$((built+1))
done < {work}/now
T1=$(date +%s%3N)
OLD_MS=$((T1-T0))

# 2. NEW single-pass awk + manifest lookup (zero per-file forks!)
T2=$(date +%s%3N)
awk -v prefix="g" -v tree="{REMOTE_CPP}/" -v objdir="{work}/obj/" '
NR==FNR {{ old[$2]=$1; next }}
{{
    hash=$1; f=$2;
    rel=f; if (index(rel, tree)==1) rel=substr(rel, length(tree)+1);
    gsub(/[^A-Za-z0-9._-]/, "_", rel);
    out=objdir prefix rel ".o";
    print out > "{work}/objs_new";
    if (old[f] != hash) print f > "{work}/todo_new";
}}' {work}/manifest {work}/now
T3=$(date +%s%3N)
NEW_MS=$((T3-T2))
COUNT=$(wc -l < {work}/now)
rm -rf {work}
echo "COUNT=$COUNT OLD_MS=$OLD_MS NEW_MS=$NEW_MS"
"""
    out = adb_shell(serial, script, timeout=300)
    m = re.search(r"COUNT=(\d+)\s+OLD_MS=(\d+)\s+NEW_MS=(\d+)", out)
    if not m:
        raise RuntimeError(f"Hash diff benchmark failed: {out}")
    cnt, old_ms, new_ms = int(m.group(1)), float(m.group(2)), float(m.group(3))
    speedup = round(old_ms / max(new_ms, 1.0), 1)
    payload: dict[str, Any] = {
        "schema_version": 1,
        "kind": "compile_micro",
        "label": label,
        "experiment_group": "incremental_diff",
        "timestamp": utc_now_iso(),
        "git": git_info(),
        "device": dev,
        "config": {"tu_count": cnt, "benchmark": "incremental_manifest_diff"},
        "summary": {
            "hash_diff_old_ms": old_ms,
            "hash_diff_new_ms": new_ms,
            "speedup_x": speedup,
            "wall_ms": new_ms,
        },
        "tus": [],
        "notes": f"Old grep|head|cut loop ({old_ms:.0f}ms) vs single-pass awk ({new_ms:.0f}ms) over {cnt} TUs ({speedup}x faster)",
    }
    saved = save_result("compile_micro", label, payload)
    print_kv_table(
        f"Incremental Hash-Diff Benchmark ({cnt} TUs)",
        [
            ("Old loop (grep|head|cut)", format_ms(old_ms)),
            ("New single-pass awk", format_ms(new_ms)),
            ("Speedup", f"{speedup}x faster"),
            ("Saved JSON", str(saved)),
        ],
    )
    return saved
