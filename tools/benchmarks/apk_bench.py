"""APK build benchmark collector (GitHub Actions dry-run or local Docker)."""

from __future__ import annotations

import datetime as dt
import hashlib
import json
import time
from pathlib import Path
from typing import Any

from common import (
    REPO_ROOT,
    format_ms,
    git_info,
    has_docker_daemon,
    host_info,
    print_kv_table,
    run_cmd,
    save_result,
    utc_now_iso,
)


def _iso_diff_ms(start: str | None, end: str | None) -> int | None:
    if not start or not end:
        return None
    t0 = dt.datetime.fromisoformat(start.replace("Z", "+00:00"))
    t1 = dt.datetime.fromisoformat(end.replace("Z", "+00:00"))
    return max(0, int(round((t1 - t0).total_seconds() * 1000)))


def _sha256(path: Path) -> str:
    h = hashlib.sha256()
    with path.open("rb") as f:
        for chunk in iter(lambda: f.read(1 << 20), b""):
            h.update(chunk)
    return h.hexdigest()


def collect_github_apk_benchmark(
    *,
    run_id: str | None = None,
    repo: str | None = None,
    label: str = "baseline",
    apk_path: Path | None = None,
    out_path: Path | None = None,
) -> Path:
    gh_base = ["gh", "run"]
    repo_args = ["-R", repo] if repo else []

    if not run_id:
        r = run_cmd(
            [*gh_base, "list", *repo_args, "--workflow", "release.yml", "-L", "10", "--json", "databaseId,status,conclusion,headSha"],
            cwd=REPO_ROOT,
            check=True,
        )
        runs = json.loads(r.stdout)
        completed = [x for x in runs if x.get("conclusion") == "success"]
        if not completed:
            raise RuntimeError("No completed successful release.yml workflow run found.")
        run_id = str(completed[0]["databaseId"])

    r = run_cmd(
        [*gh_base, "view", run_id, *repo_args, "--json", "databaseId,url,headBranch,headSha,status,conclusion,createdAt,updatedAt,jobs"],
        cwd=REPO_ROOT,
        check=True,
    )
    info = json.loads(r.stdout)
    job = (info.get("jobs") or [{}])[0]

    steps_ms: dict[str, int] = {}
    for st in job.get("steps") or []:
        ms = _iso_diff_ms(st.get("startedAt"), st.get("completedAt"))
        if ms is not None and st.get("conclusion") != "skipped":
            steps_ms[st["name"]] = ms

    total_ms = _iso_diff_ms(job.get("startedAt"), job.get("completedAt")) or sum(steps_ms.values())

    apk_info: dict[str, Any] = {}
    candidate_apk = apk_path
    if candidate_apk is None:
        built = sorted((REPO_ROOT / "build").glob("*.apk"), key=lambda p: p.stat().st_mtime, reverse=True)
        if built:
            candidate_apk = built[0]
    if candidate_apk and candidate_apk.is_file():
        sz = candidate_apk.stat().st_size
        apk_info = {
            "path": str(candidate_apk),
            "bytes": sz,
            "mb": round(sz / (1024 * 1024), 2),
            "sha256": _sha256(candidate_apk),
        }

    payload: dict[str, Any] = {
        "schema_version": 1,
        "kind": "apk",
        "source": "github_actions",
        "label": label,
        "timestamp": utc_now_iso(),
        "git": git_info(),
        "github_run": {
            "id": str(info.get("databaseId")),
            "url": info.get("url"),
            "branch": info.get("headBranch"),
            "sha": info.get("headSha"),
            "conclusion": info.get("conclusion"),
        },
        "total_ms": total_ms,
        "steps_ms": steps_ms,
        "apk": apk_info,
    }
    saved = save_result("apk", label, payload, out_path=out_path)

    rows = [
        ("Run", f"#{payload['github_run']['id']} ({payload['github_run']['conclusion']})"),
        ("Total job time", format_ms(total_ms)),
    ]
    for name in ("Build the image", "Build the APK", "Verify the APK"):
        if name in steps_ms:
            rows.append((name, format_ms(steps_ms[name])))
    if apk_info:
        rows.append(("APK size", f"{apk_info['mb']} MB ({apk_info['bytes']} bytes)"))
    rows.append(("Saved JSON", str(saved)))
    print_kv_table(f"APK Build Benchmark ({label})", rows)
    return saved


def run_docker_apk_benchmark(*, label: str = "baseline", out_path: Path | None = None) -> Path:
    if not has_docker_daemon():
        raise RuntimeError("Docker daemon is not running.")
    compose = ["docker", "compose", "-f", str(REPO_ROOT / "tools" / "docker" / "compose.yaml")]

    t0 = time.perf_counter()
    r_img = run_cmd([*compose, "build", "apk"], cwd=REPO_ROOT, capture=False)
    img_ms = round((time.perf_counter() - t0) * 1000.0, 2)
    if r_img.returncode != 0:
        raise RuntimeError(f"docker compose build apk failed ({r_img.returncode})")

    t1 = time.perf_counter()
    r_apk = run_cmd([*compose, "run", "--rm", "apk"], cwd=REPO_ROOT, capture=False)
    apk_ms = round((time.perf_counter() - t1) * 1000.0, 2)
    if r_apk.returncode != 0:
        raise RuntimeError(f"docker compose run --rm apk failed ({r_apk.returncode})")

    built = sorted((REPO_ROOT / "build").glob("*.apk"), key=lambda p: p.stat().st_mtime, reverse=True)
    apk_info: dict[str, Any] = {}
    if built:
        sz = built[0].stat().st_size
        apk_info = {
            "path": str(built[0]),
            "bytes": sz,
            "mb": round(sz / (1024 * 1024), 2),
            "sha256": _sha256(built[0]),
        }

    payload: dict[str, Any] = {
        "schema_version": 1,
        "kind": "apk",
        "source": "docker_local",
        "label": label,
        "timestamp": utc_now_iso(),
        "git": git_info(),
        "host": host_info(),
        "total_ms": round(img_ms + apk_ms, 2),
        "steps_ms": {
            "Build the image": img_ms,
            "Build the APK": apk_ms,
        },
        "apk": apk_info,
    }
    saved = save_result("apk", label, payload, out_path=out_path)
    print_kv_table(
        f"APK Build Benchmark ({label})",
        [
            ("Build image", format_ms(img_ms)),
            ("Build APK", format_ms(apk_ms)),
            ("Total", format_ms(img_ms + apk_ms)),
            ("APK size", f"{apk_info.get('mb', '?')} MB"),
            ("Saved JSON", str(saved)),
        ],
    )
    return saved
