#!/usr/bin/env python3
"""从本单固定备份生成源码增量；在隔离夹具验证git apply，不写应用源码或调用构建。"""
from datetime import datetime
import difflib
import hashlib
import json
import os
from pathlib import Path
import shutil
import subprocess
from zoneinfo import ZoneInfo

WINUI = Path(__file__).resolve().parents[1]
TASK = "tid-xc-winui-fixbatch-1128"


def digest(path):
    return hashlib.sha256(path.read_bytes()).hexdigest()


def main():
    baseline = WINUI / "backups" / TASK / "baseline"
    evidence = WINUI / "evidence" / TASK
    stamp = datetime.now(ZoneInfo("Asia/Shanghai")).strftime("%Y%m%d-%H%M%S-%f")
    chunks, changes = [], []
    for line in (baseline / "SHA256SUMS").read_text().splitlines():
        old_hash, relative = line.split("  ", 1)
        old, new = baseline / relative, WINUI / relative
        if digest(old) != old_hash:
            raise RuntimeError("改前备份发生漂移：" + relative)
        new_hash = digest(new)
        if new_hash == old_hash:
            continue
        changes.append({"path": "winui/" + relative, "before_sha256": old_hash, "after_sha256": new_hash})
        # 必须按原始字节保留CRLF；read_text会规范化，导致原Windows文件无法应用补丁。
        chunks.extend(difflib.unified_diff(old.read_bytes().decode("utf-8").splitlines(True),
                      new.read_bytes().decode("utf-8").splitlines(True),
                      fromfile="a/winui/" + relative, tofile="b/winui/" + relative))
    patch = evidence / "source-changes.patch"
    patch.write_bytes("".join(chunks).encode("utf-8"))
    fixture = evidence / ("delta-replay-work-" + stamp)
    fixture.mkdir()
    for change in changes:
        path = Path(change["path"])
        target = fixture / path
        target.parent.mkdir(parents=True, exist_ok=True)
        shutil.copy2(baseline / path.relative_to("winui"), target)
    env = dict(os.environ)
    env["GIT_CEILING_DIRECTORIES"] = str(fixture.parent)
    steps = []
    for flags in (("--check",), ()):
        command = ["git", "apply", *flags, str(patch)]
        result = subprocess.run(command, cwd=fixture, env=env, text=True,
                                stdout=subprocess.PIPE, stderr=subprocess.STDOUT, timeout=30)
        steps.append({"command": command, "returncode": result.returncode, "output": result.stdout})
        if result.returncode:
            raise RuntimeError(result.stdout)
    for change in changes:
        if digest(fixture / change["path"]) != change["after_sha256"]:
            raise RuntimeError("补丁复演哈希不符：" + change["path"])
    report = {"at": datetime.now(ZoneInfo("Asia/Shanghai")).isoformat(), "steps": steps,
              "result": "PASS_PATCH_REPLAY", "verified_files": len(changes),
              "not_run": ["应用、WinUI、Windows构建"],
              "recovery_note": "首轮临时生成器规范化CRLF导致--check失败且未应用；现按原始换行生成并逐件哈希复演。"}
    (evidence / "patch-check.json").write_text(json.dumps(report, ensure_ascii=False, indent=2) + "\n")
    (evidence / "changed-files.json").write_text(json.dumps(changes, ensure_ascii=False, indent=2) + "\n")
    shutil.copy2(baseline / "SHA256SUMS", evidence / "baseline-SHA256SUMS")
    print("PASS_PATCH_REPLAY files=" + str(len(changes)))


if __name__ == "__main__":
    main()
