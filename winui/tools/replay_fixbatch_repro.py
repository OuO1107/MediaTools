#!/usr/bin/env python3
"""同一展示调用链复现：用固定改前副本或当前生产 Support 编译两个最小案例，不运行服务/WinUI。"""
import argparse
from datetime import datetime
import hashlib
import json
import os
from pathlib import Path
import subprocess
import sys
from zoneinfo import ZoneInfo

WINUI = Path(__file__).resolve().parents[1]
ROOT = WINUI.parent
TASK = "tid-xc-winui-fixbatch-1128"
HARNESS = r'''
#nullable enable
using System;
using MediaTools.Modules.Sorter;
using MediaTools.WinUI.Pages;
internal static class Repro {
    static int Main() {
        int failures = 0;
        var feedback = new SorterFeedback();
        feedback.ReportProgress(new SortProgress { Percent = 100, Message = "识别 62 / 62；会话复用 0" });
        var progress = feedback.TakeProgress();
        bool progressOk = progress is not null && progress.Percent < 100;
        Console.WriteLine((progressOk ? "PASS" : "FAIL") + " 识别62/62后尚未搬运：整批进度=" + progress?.Percent);
        if (!progressOk) failures++;
        var result = new SortResult { Success = true, Copied = 167, Skipped = 0, Review = 0,
            Message = "完成：复制 167，跳过 0，需人工确认 0", ReportPath = "夹具报告.csv" };
        string text = SorterPageSupport.DescribeResult(result);
        int repeats = text.Split("复制 167", StringSplitOptions.None).Length - 1;
        Console.WriteLine((repeats == 1 ? "PASS" : "FAIL") + " 同一复制统计出现次数=" + repeats);
        if (repeats != 1) failures++;
        Console.WriteLine(text);
        return failures == 0 ? 0 : 1;
    }
}
'''


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--baseline", action="store_true", help="改前固定副本；预期退出1并真实复现两个失败")
    args = parser.parse_args()
    stamp = datetime.now(ZoneInfo("Asia/Shanghai")).strftime("%Y%m%d-%H%M%S-%f")
    label = "before" if args.baseline else "after"
    evidence = WINUI / "evidence" / TASK
    work = evidence / ("repro-" + label + "-work-" + stamp)
    work.mkdir(parents=True)
    support_root = WINUI / "backups" / TASK / "baseline" if args.baseline else WINUI
    support = support_root / "src/MediaTools.WinUI/Pages/SorterPageSupport.cs"
    host = WINUI / ".tools/dotnet-10.0.100/dotnet"
    compiler = host.parent / "sdk/10.0.100/Roslyn/bincore/csc.dll"
    netrefs = host.parent / "packs/Microsoft.NETCore.App.Ref/10.0.0/ref/net10.0"
    harness = work / "Repro.cs"
    harness.write_text(HARNESS, encoding="utf-8")
    sources = [support, ROOT / "src/MediaTools.Core/Settings/AppSettings.cs",
               ROOT / "src/MediaTools.Modules/Sorter/SorterModels.cs", harness]
    output = work / "Repro.dll"
    report = {"at": datetime.now(ZoneInfo("Asia/Shanghai")).isoformat(), "task_id": TASK, "baseline": args.baseline,
              "sources": {str(p.relative_to(ROOT)): hashlib.sha256(p.read_bytes()).hexdigest() for p in sources},
              "not_run": ["整理服务、真实文件操作", "WinUI、拖动、Windows构建"], "steps": []}
    env = dict(os.environ)
    env.update(DOTNET_CLI_HOME=str(WINUI / ".tools/dotnet-cli-home"), DOTNET_CLI_TELEMETRY_OPTOUT="1",
               DOTNET_SKIP_FIRST_TIME_EXPERIENCE="1", DOTNET_NOLOGO="1", TMPDIR=str(work))
    code = 1
    try:
        if not compiler.is_file() or not netrefs.is_dir():
            raise RuntimeError("缺少既有SDK，不下载或构建。")
        options = ["-nologo", "-nostdlib+", "-target:exe", "-langversion:14", "-warnaserror+", f'-out:"{output}"']
        options += [f'-reference:"{p}"' for p in sorted(netrefs.glob("*.dll"))]
        options += [f'"{p}"' for p in sources]
        response = work / "compile.rsp"
        response.write_text("\n".join(options) + "\n", encoding="utf-8")
        commands = [[str(host), str(compiler), "-noconfig", "@" + str(response)], [str(host), str(output)]]
        output.with_suffix(".runtimeconfig.json").write_text(json.dumps({"runtimeOptions": {
            "tfm": "net10.0", "framework": {"name": "Microsoft.NETCore.App", "version": "10.0.0"}}}))
        for command in commands:
            process = subprocess.run(command, cwd=WINUI, env=env, text=True, stdout=subprocess.PIPE,
                                     stderr=subprocess.STDOUT, timeout=90)
            report["steps"].append({"command": command, "returncode": process.returncode, "output": process.stdout})
            print(process.stdout, end="")
            code = process.returncode
            if code:
                break
        report["result"] = "PASS_REPLAY_NON_UI" if code == 0 else "FAIL_REPLAY"
    except (OSError, RuntimeError, subprocess.TimeoutExpired) as error:
        code = 1
        report.update(result="ERROR", error=str(error))
        print(str(error), file=sys.stderr)
    target = evidence / ("repro-" + label + "-" + stamp + ".json")
    target.write_text(json.dumps(report, ensure_ascii=False, indent=2) + "\n", encoding="utf-8")
    print("证据：" + str(target.relative_to(ROOT)))
    return code


if __name__ == "__main__":
    sys.exit(main())
