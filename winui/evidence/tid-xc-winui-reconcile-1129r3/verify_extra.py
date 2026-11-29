#!/usr/bin/env python3
"""续派补充验证：复用父单真实csc参数，保留旧契约失败证据，不构建/不改原测试。"""
import argparse
from datetime import datetime
import hashlib
import json
import os
from pathlib import Path
import subprocess
import sys
from zoneinfo import ZoneInfo

EVIDENCE = Path(__file__).resolve().parent
ROOT = EVIDENCE.parents[2]


def digest(path):
    return hashlib.sha256(path.read_bytes()).hexdigest()


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--baseline-report", required=True, type=Path)
    args = parser.parse_args()
    baseline = json.loads(args.baseline_report.read_text())
    if baseline.get("result") != "PASS_NON_WINDOWS_ONLY":
        parser.error("只允许复用已通过的本单局部编译参数")
    compile_step = next(step for step in baseline["steps"] if step["label"].startswith("本单展示/服务局部csc"))
    host, compiler = compile_step["command"][:2]
    original_rsp = Path(compile_step["command"][-1].removeprefix("@"))
    original_lines = original_rsp.read_text().splitlines()
    stamp = datetime.now(ZoneInfo("Asia/Shanghai")).strftime("%Y%m%d-%H%M%S-%f")
    work = EVIDENCE / ("extra-check-" + stamp)
    work.mkdir()
    env = dict(os.environ)
    for directory in ("home", "config", "tmp"):
        (work / directory).mkdir()
    env.update(HOME=str(work / "home"), XDG_CONFIG_HOME=str(work / "config"), TMPDIR=str(work / "tmp"),
               DOTNET_CLI_HOME=str(work / "home"), DOTNET_NOLOGO="1", DOTNET_CLI_TELEMETRY_OPTOUT="1",
               DOTNET_SKIP_FIRST_TIME_EXPERIENCE="1", TZ="Asia/Shanghai", PYTHONDONTWRITEBYTECODE="1")
    report = {"task_id": "tid-xc-winui-sorttlrestore-1129r4", "at": datetime.now(ZoneInfo("Asia/Shanghai")).isoformat(),
              "baseline_report": str(args.baseline_report.resolve()), "steps": [],
              "not_run": ["Windows WinUI界面/截图", "MSBuild/XAML构建", "准确模式真实Python搬运"]}
    original_test = ROOT / "winui/tests/TimelinePageSupportSelfTest.cs"
    hashes = {path: digest(Path(path)) for path in baseline["support_sources"]}
    hashes[str(original_test)] = digest(original_test)
    hashes[str(EVIDENCE / "ExtraRestoreSelfTest.cs")] = digest(EVIDENCE / "ExtraRestoreSelfTest.cs")
    report["source_hashes"] = hashes

    def run(label, command, obsolete_contract=False):
        result = subprocess.run(list(map(str, command)), cwd=ROOT, env=env, text=True,
                                stdout=subprocess.PIPE, stderr=subprocess.STDOUT, timeout=120)
        step = {"label": label, "command": list(map(str, command)), "returncode": result.returncode, "output": result.stdout}
        report["steps"].append(step)
        print(label + ": rc=" + str(result.returncode), flush=True)
        print(result.stdout, end="", flush=True)
        if obsolete_contract:
            if result.returncode == 0 or "缺工具补充说明真实新页边界" not in result.stdout:
                raise RuntimeError("旧测试未按预期停在已过时的尚无手动指定文案契约")
            step["classification"] = "EXPECTED_OBSOLETE_CONTRACT_FAILURE"
        elif result.returncode:
            raise RuntimeError(label + "失败")

    def compile_test(label, source, name):
        target = work / (name + ".dll")
        lines = [('-out:"' + str(target) + '"') if line.startswith("-out:") else
                 ('"' + str(source) + '"') if line.endswith('/RestoreSelfTest.cs"') else line for line in original_lines]
        if sum(line == '"' + str(source) + '"' for line in lines) != 1:
            raise RuntimeError("父单测试入口锚点不唯一")
        response = work / (name + ".rsp")
        response.write_text("\n".join(lines) + "\n")
        run(label, [host, compiler, "-noconfig", "@" + str(response)])
        target.with_suffix(".runtimeconfig.json").write_text(json.dumps({"runtimeOptions": {
            "tfm": "net10.0", "framework": {"name": "Microsoft.NETCore.App", "version": "10.0.0"}}}))
        return target

    try:
        original = compile_test("既有Timeline自测原样局部csc", original_test, "TimelineOriginal")
        run("既有Timeline原样复验（记录过时文案断言）", [host, original, work / "timeline-original"], obsolete_contract=True)
        old = 'TimelinePageSupport.PythonLocationHint.Contains("尚无手动指定")'
        new = 'TimelinePageSupport.PythonLocationHint.Contains("外部工具")'
        text = original_test.read_text()
        if text.count(old) != 1:
            raise RuntimeError("旧文案契约锚点不唯一，不适配")
        adapted = work / "TimelinePageSupportSelfTestAdapted.cs"
        adapted.write_text(text.replace(old, new))
        report["test_adaptation"] = {"original": str(original_test), "original_sha256": digest(original_test),
                                     "old_assertion": old, "new_assertion": new, "changed_assertions": 1,
                                     "reason": "本单已接入Tools.PythonPath与设置外部工具组，旧尚无手动指定边界已不成立；原测试只读，其余断言不改。",
                                     "adapted_sha256": digest(adapted)}
        timeline = compile_test("Timeline单条新契约适配局部csc", adapted, "TimelineAdapted")
        run("Timeline反馈/发现/缺Python拒绝回归（其余断言原样）", [host, timeline, work / "timeline-adapted"])
        extra = compile_test("多组体量/各工具失效/Python取消边界局部csc", EVIDENCE / "ExtraRestoreSelfTest.cs", "ExtraRestore")
        run("补充多组统计与边界自测", [host, extra])
        if any(digest(Path(path)) != value for path, value in hashes.items()):
            raise RuntimeError("验证期间源码变更，结果不可用")
        report["result"] = "PASS_WITH_DOCUMENTED_LEGACY_ASSERTION_UPDATE_NON_WINDOWS_ONLY"
        code = 0
    except (OSError, RuntimeError, subprocess.TimeoutExpired) as error:
        report.update(result="FAIL", error=str(error))
        print("FAIL " + str(error), file=sys.stderr)
        code = 1
    (work / "report.json").write_text(json.dumps(report, ensure_ascii=False, indent=2) + "\n")
    print("证据：" + str(work / "report.json"))
    return code


if __name__ == "__main__":
    sys.exit(main())
