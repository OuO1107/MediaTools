#!/usr/bin/env python3
"""交付前后核对同一份源码、稳定复跑与真实提交；不构建，不改生产文件。"""
import argparse
import ast
from datetime import datetime
import hashlib
import json
from pathlib import Path
import subprocess
from zoneinfo import ZoneInfo

HERE = Path(__file__).resolve().parent
ROOT = HERE.parents[2]
OLD = HERE.parent / "tid-xc-winui-ingestskip-1129r4"


def sha(path):
    return hashlib.sha256(path.read_bytes()).hexdigest()


def git(*args):
    return subprocess.check_output(["git", *args], cwd=ROOT)


def load(path):
    return json.loads(path.read_text(encoding="utf-8"))


def check_inputs(report):
    before = report["inputs_before_sha256"]
    assert before == report["inputs_after_sha256"] and not report["input_drift"]
    for path, digest in {**before, **report["references_sha256"]}.items():
        assert sha(Path(path)) == digest, "编译/测试证据已过期：" + path
    assert all(step["returncode"] == 0 for step in report["steps"] if step["label"].startswith("csc-"))


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--phase", choices=("before-commit", "after-commit"), required=True)
    args = parser.parse_args()
    baseline = load(HERE / "baseline.json")
    assert git("branch", "--show-current").decode().strip() == baseline["branch"]
    current = {row["path"]: sha(ROOT / row["path"]) for row in baseline["sources"]}
    assert current == {row["path"]: row["sha256"] for row in baseline["sources"]}, "r5 生产源码不应变化"
    assert all(sha(ROOT / name) == digest for name, digest in baseline["working_tree_files"].items())
    assert all(sha(OLD / name) == digest for name, digest in baseline["inherited_r4_files"].items())
    assert hashlib.sha256(git("diff")).hexdigest() == baseline["initial_unstaged_diff_sha256"]
    for task, rows in (
        ("tid-xc-winui-ingestskip-1129r2", load(ROOT / "winui/backups/tid-xc-winui-ingestskip-1129r2/SHA256SUMS.json")),
        ("tid-xc-winui-ingestskip-1129r4", load(OLD / "baseline.json")["sources"]),
    ):
        assert all(sha(ROOT / "winui/backups" / task / row["path"]) == row["sha256"] for row in rows)
    original_test = (OLD / "IngestSkipSelfTest.cs").read_bytes()
    expected_test = original_test.replace(b'"PRIVATE/M4ROOT/THMBNL/raw.ARW"',
        b'"PRIVATE/M4ROOT/THMBNL/thumbnail-location-raw.ARW"')
    assert original_test != expected_test and (HERE / "IngestSkipSelfTest.cs").read_bytes() == expected_test
    assert (HERE / "run_checks.py").read_bytes() == (OLD / "run_checks.py").read_bytes().replace(
        b'TASK = "tid-xc-winui-ingestskip-1129r4"', b'TASK = "tid-xc-winui-ingestskip-1129r5"')
    for name in ("final_audit.py", "run_checks.py", "verify_final.py"):
        ast.parse((HERE / name).read_text(), filename=name)
    static = load(HERE / "audit.json")
    assert static["result"] == "PASS_STATIC_SCOPE_ONLY" and all(static["checks"].values())
    assert static["source_sha256"] == current
    for name in ("SortManifestSession.cs", "SortUndoService.cs"):
        path = "src/MediaTools.Modules/Sorter/" + name
        assert (ROOT / path).read_bytes() == git("show", baseline["head"] + ":" + path)

    reports = [(p, load(p)) for p in sorted((HERE / "runs").glob("*/report.json"))]
    fixture_path = str(HERE / "IngestSkipSelfTest.cs")
    services = [(p, r) for p, r in reports if r["mode"] == "service" and r["case_filter"] is None
        and r.get("inputs_before_sha256", {}).get(fixture_path) == sha(Path(fixture_path))]
    assert len(services) >= 2, "需要当前夹具至少两次完整本轮复跑"
    signatures = []
    for path, report in services:
        check_inputs(report)
        summary = report["summary"]
        assert summary["new_pass"] == 16 and summary["new_fail"] == 0 and summary["new_blocked_windows"] == 1
        assert len(report["service"]["cases"]) == 17
        assert report["result"] == "INCOMPLETE_WINDOWS_BLOCKED_OR_LEGACY_OBSOLETE"
        signatures.append([(c["name"], c["result"], c["assertions"]) for c in report["service"]["cases"]])
    assert all(signature == signatures[0] for signature in signatures), "重复运行结果/断言数不稳定"
    legacy = [(p, r) for p, r in services if r["legacy_requested"]]
    assert legacy, "必须执行原样旧22组回归"
    for path, report in legacy:
        assert report["summary"]["legacy_pass"] == 17
        assert report["summary"]["legacy_obsolete_not_pass"] == 5
        assert report["summary"]["legacy_unexpected_fail"] == 0
        assert len(report["legacy"]["cases"]) == 22
        assert load(path.parent / "legacy-isolation.json")["assertions_changed"] is False
    ui_path, ui = [row for row in reports if row[1]["mode"] == "ui-types"][-1]
    check_inputs(ui)
    assert ui["result"] == "PASS_UI_TYPES_ONLY_NOT_XAML_BUILD"
    head = git("rev-parse", "HEAD").decode().strip()
    if args.phase == "before-commit":
        assert head == baseline["head"]
        for path, digest in current.items():
            assert hashlib.sha256(git("show", ":" + path)).hexdigest() == digest, "暂存源码不是实测版本：" + path
    else:
        source_commits = git("log", "--format=%H", baseline["head"] + "..HEAD", "--", *sorted(current)).decode().splitlines()
        assert len(source_commits) == 1, "本轮应只有一个生产源码提交"
        source_commit = source_commits[0]
        assert git("rev-parse", source_commit + "^").decode().strip() == baseline["head"]
        for path, digest in current.items():
            assert hashlib.sha256(git("show", "HEAD:" + path)).hexdigest() == digest, "提交源码不是实测版本：" + path
        changed = git("diff", "--name-only", baseline["head"], "HEAD").decode().splitlines()
        assert all(path in current or path.startswith(("winui/evidence/tid-xc-winui-ingestskip-1129r5/",
            "winui/evidence/tid-xc-winui-ingestskip-1129r4/", "winui/evidence/tid-xc-winui-ingestskip-1129r2/",
            "winui/backups/tid-xc-winui-ingestskip-1129r2/", "winui/backups/tid-xc-winui-ingestskip-1129r4/",
            "winui/backups/tid-xc-winui-ingestskip-1129r5/")) for path in changed), "提交夹带范围外文件"
        assert set(current) <= set(changed)
    evidence = [HERE / "audit.json", ui_path] + [path for path, _ in services]
    result = {
        "task_id": HERE.name, "at": datetime.now(ZoneInfo("Asia/Shanghai")).isoformat(), "phase": args.phase,
        "result": "VERIFIED_PORTABLE_WITH_WINDOWS_AND_LEGACY_LIMITS", "branch": baseline["branch"], "head": head,
        "production_sha256": current, "production_changes_this_round": [],
        "unchanged_working_tree_files": len(baseline["working_tree_files"]),
        "stable_service_runs": [str(path.relative_to(ROOT)) for path, _ in services],
        "service_summary": services[-1][1]["summary"], "assertions_per_run": services[-1][1]["service"]["assertions"],
        "legacy_summary": legacy[-1][1]["summary"], "ui_types_report": str(ui_path.relative_to(ROOT)),
        "input_and_reference_hashes_match_current": True, "backups_r2_r4_verified": True,
        "r4_original_evidence_unchanged": True, "sort_manifest_and_undo_algorithms_unchanged": True,
        "test_change": "仅修复一个夹具ARW撞名，所有断言与生产源码未改", "all_tests_passed": False,
        "evidence_sha256": {str(path.relative_to(ROOT)): sha(path) for path in evidence},
        "not_run": baseline["not_run"],
        "note": "1项撤销依赖Windows删除原语；5项旧断言未通过且单列，不能报全绿；.deja忽略，不参与门禁。",
    }
    stamp = datetime.now(ZoneInfo("Asia/Shanghai")).strftime("%Y%m%d-%H%M%S-%f")
    target = HERE / ("final-" + args.phase + "-" + stamp + ".json")
    with target.open("x", encoding="utf-8") as output:
        output.write(json.dumps(result, ensure_ascii=False, indent=2) + "\n")
    print(json.dumps({"result": result["result"], "phase": args.phase, "head": head,
        "production_files": len(current), "stable_runs": len(services), "assertions": result["assertions_per_run"],
        "all_tests_passed": False, "evidence": str(target.relative_to(ROOT))}, ensure_ascii=False, indent=2))


if __name__ == "__main__":
    main()
