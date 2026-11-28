#!/usr/bin/env python3
"""仅核对 r4 既有证据、源码哈希和提交边界；不运行测试、构建或终审。"""
import argparse
from datetime import datetime
import hashlib
import json
from pathlib import Path
import shutil
import subprocess
from zoneinfo import ZoneInfo

HERE = Path(__file__).resolve().parent
ROOT = HERE.parents[2]
R4 = HERE.parent / "tid-xc-winui-ingestverify-1129r4"
R1 = HERE.parent / "tid-xc-winui-ingestverify-1129"
TASK = "tid-xc-winui-ingestverify-1129r5"
SOURCES = [
    "winui/src/MediaTools.WinUI/Ingest/CardIngestService.cs",
    "winui/src/MediaTools.WinUI/Pages/IngestPage.xaml.cs",
    "winui/src/MediaTools.WinUI/Pages/IngestPage.xaml",
    "winui/tests/IngestVerifySelfTest.cs",
    "winui/tests/CardIngestSelfTest.cs",
]


def sha(path):
    return hashlib.sha256(Path(path).read_bytes()).hexdigest()


def git(*args):
    return subprocess.check_output(["git", *args], cwd=ROOT, text=True).strip()


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--phase", choices=["precommit", "postcommit"], required=True)
    parser.add_argument("--commit")
    args = parser.parse_args()
    target = HERE / (args.phase + "-verification.json")
    if target.exists():
        raise RuntimeError("保留既有核对记录，不覆盖；需要时另存本次记录")
    report = {
        "task": TASK,
        "at": datetime.now(ZoneInfo("Asia/Shanghai")).isoformat(),
        "phase": args.phase,
        "not_rerun": ["服务测试", "六类重开", "段3回归", "吞吐基准", "页面检查", "final_audit.py", "任何构建"],
        "branch": git("branch", "--show-current"),
        "head_before_or_after": git("rev-parse", "HEAD"),
        "sources": {p: sha(ROOT / p) for p in SOURCES},
        "checks": [],
        "failures": [],
    }

    def check(label, passed, **details):
        report["checks"].append({"label": label, "passed": bool(passed), **details})
        if not passed:
            report["failures"].append(label)

    check("仍在指定任务分支", report["branch"] == "feat/winui-1127")
    audits = sorted(R4.glob("audit-*.json"))
    report["audit_history"] = []
    for path in audits:
        data = json.loads(path.read_text())
        report["audit_history"].append({"path": str(path.relative_to(ROOT)), "sha256": sha(path),
                                        "at": data["at"], "result": data["result"], "failures": data["failures"]})
    check("三份审计保留真实通过/失败历史", [x["result"] for x in report["audit_history"]] ==
          ["PASS_NON_WINDOWS_ONLY", "FAIL", "PASS_NON_WINDOWS_ONLY"])
    final = json.loads(audits[-1].read_text())
    check("最终审计确实通过且无失败", final["result"] == "PASS_NON_WINDOWS_ONLY" and not final["failures"])
    referenced = [R4 / "PROGRESS.md", *audits, R4 / "baseline.json", R4 / "page-check.json",
                  R4 / "final_audit.py", R4 / "check_page.py", R4 / "run_checks.py", R4 / "run_legacy.py",
                  R4 / "MEMORY-CANDIDATES.md"]
    for label, item in final["checks"].items():
        path = Path(item["report"])
        data = json.loads(path.read_text())
        referenced.append(path)
        mismatches = []
        for source, info in data.get("sources", {}).items():
            p = Path(source)
            p = p if p.is_absolute() else ROOT / p
            expected = info["sha256"] if isinstance(info, dict) else info
            if sha(p) != expected:
                mismatches.append(str(p))
            if isinstance(info, dict) and info.get("snapshot") and sha(info["snapshot"]) != expected:
                mismatches.append(info["snapshot"])
        for source, expected in data.get("xaml_sha256", {}).items():
            if sha(ROOT / source) != expected:
                mismatches.append(source)
        check(label + "最终证据与盘上源码/测试快照一致", not mismatches and not data.get("source_changed_after_snapshot"),
              source_count=len(data.get("sources", {})), mismatches=mismatches,
              report=str(path.relative_to(ROOT)), report_sha256=sha(path))
    baseline = json.loads((R4 / "baseline.json").read_text())
    protected = {p: sha(ROOT / p) for p in baseline["protected_sources"]}
    check("33件非收卡源码与r4基线一致", protected == baseline["protected_sources"], count=len(protected))
    for item in baseline["backups"]:
        check("r4备份校验 " + item["path"], sha(ROOT / item["backup"]) == item["sha256"])
        referenced.append(ROOT / item["backup"])
    page = json.loads((R4 / "page-check.json").read_text())
    check("页面14项既有静态通过证据与源码一致", page["result"] == "PASS_STATIC_ONLY" and
          all(page["checks"].values()) and all(sha(ROOT / p) == expected for p, expected in page["sources"].items()),
          check_count=len(page["checks"]))
    old = json.loads((R1 / "baseline.json").read_text())
    report["task_baseline_sources"] = []
    for item in old["files"]:
        check("父单改前备份校验 " + item["path"], sha(ROOT / item["backup"]) == item["sha256"])
        report["task_baseline_sources"].append(item)
    report["source_registration_note"] = "五件收卡源码/测试在本次提交前均未纳管；只纳管这五件收卡文件，不纳管其他页面/设置/工程文件。"
    report["r4_evidence_copies"] = []
    if args.phase == "precommit":
        check("原暂存区为空", not git("diff", "--cached", "--name-only"))
        for path in referenced:
            rel = path.relative_to(R4)
            dest = HERE / "inherited-r4" / rel
            if dest.exists():
                raise RuntimeError("不覆盖既有证据：" + str(dest))
            dest.parent.mkdir(parents=True, exist_ok=True)
            shutil.copy2(path, dest)
            check("原样留存r4证据 " + str(rel), sha(dest) == sha(path))
            report["r4_evidence_copies"].append({"original": str(path.relative_to(ROOT)),
                "copy": str(dest.relative_to(ROOT)), "sha256": sha(path)})
        report["untouched_source_hashes"] = {str(p.relative_to(ROOT)): sha(p)
            for p in sorted((ROOT / "winui/src").rglob("*"))
            if p.is_file() and p.suffix in (".cs", ".xaml", ".csproj", ".manifest", ".ico")}
        report["root_gitignore_sha256"] = sha(ROOT / ".gitignore")
        report["git_status_porcelain"] = git("status", "--porcelain=v1", "--untracked-files=all")
    else:
        if not args.commit:
            raise RuntimeError("提交后核对必须指定提交号")
        pre = json.loads((HERE / "precommit-verification.json").read_text())
        check("五件源码未在收尾时改动", report["sources"] == pre["sources"])
        check("其他WinUI源码及根忽略文件未动", sha(ROOT / ".gitignore") == pre["root_gitignore_sha256"] and
              all(sha(ROOT / p) == h for p, h in pre["untouched_source_hashes"].items()))
        changed = git("diff-tree", "--no-commit-id", "--name-only", "-r", args.commit).splitlines()
        unexpected = [p for p in changed if p not in SOURCES and not p.startswith(str(HERE.relative_to(ROOT)) + "/")]
        check("提交仅含五件收卡源码/测试及r5证据", not unexpected and all(p in changed for p in SOURCES), unexpected=unexpected)
        check("Git提交中的五件源码与终审相同", all(
            hashlib.sha256(subprocess.check_output(["git", "show", args.commit + ":" + p], cwd=ROOT)).hexdigest() == h
            for p, h in report["sources"].items()))
        check("提交后暂存区为空", not git("diff", "--cached", "--name-only"))
        check("r4证据副本未变化", all(sha(ROOT / x["copy"]) == x["sha256"] for x in pre["r4_evidence_copies"]))
        report["commit"] = git("rev-parse", args.commit)
        report["committed_files"] = changed
    report["result"] = "PASS_HASH_AND_SCOPE_ONLY" if not report["failures"] else "FAIL"
    target.write_text(json.dumps(report, ensure_ascii=False, indent=2) + "\n")
    print(json.dumps({"result": report["result"], "checks": len(report["checks"]),
                      "failures": report["failures"], "report": str(target)}, ensure_ascii=False))
    return bool(report["failures"])


if __name__ == "__main__":
    raise SystemExit(main())
