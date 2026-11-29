#!/usr/bin/env python3
"""复用既有 Roslyn，只解析相关 C# 单文件并核对范围；不构建或运行 WinUI。"""

from datetime import datetime
import hashlib
import json
import os
from pathlib import Path
import re
import subprocess
from zoneinfo import ZoneInfo

EVIDENCE = Path(__file__).resolve().parent
ROOT = EVIDENCE.parents[2]
SDK = ROOT / "winui/.tools/dotnet-10.0.100"
APP = "winui/src/MediaTools.WinUI/App.xaml.cs"
BOSSKEY = "winui/src/MediaTools.Windows/BossKeyPreferences.cs"
BACKUP = ROOT / "winui/backups" / EVIDENCE.name / APP

# 工具仅对传入单文件调用语法树诊断；不创建 WinUI 类型、不执行目标代码。
CHECKER = r'''using System;
using System.IO;
using System.Linq;
using System.Text.Json;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;

internal static class SingleFileSyntax
{
    private static int Main(string[] args)
    {
        if (args.Length != 1) throw new ArgumentException("必须只传入一个 C# 文件。");
        var tree = CSharpSyntaxTree.ParseText(File.ReadAllText(args[0]),
            new CSharpParseOptions(LanguageVersion.CSharp14), path: args[0]);
        var errors = tree.GetDiagnostics()
            .Where(diagnostic => diagnostic.Severity == DiagnosticSeverity.Error)
            .Select(diagnostic => diagnostic.ToString()).ToArray();
        Console.WriteLine(JsonSerializer.Serialize(new {
            source = args[0], errors, error_count = errors.Length,
            boundary = "SYNTAX_ONLY_NO_TYPECHECK_NO_WINUI_EXECUTION"
        }));
        return errors.Length == 0 ? 0 : 1;
    }
}
'''


def digest(path):
    return hashlib.sha256(path.read_bytes()).hexdigest()


def main():
    at = datetime.now(ZoneInfo("Asia/Shanghai"))
    output = EVIDENCE / ("syntax-" + at.strftime("%Y%m%d-%H%M%S-%f"))
    output.mkdir()
    report = {
        "at": at.isoformat(timespec="seconds"),
        "scope": "相关 C# 分别单文件语法解析＋源码范围校验，不是 WinUI 编译或运行回归",
        "not_run": ["restore", "MSBuild", "整包构建", "WinUI 类型检查/XAML 编译", "Windows 启动/外观跟随/退出"],
        "commands": [],
    }
    env = dict(os.environ, DOTNET_CLI_TELEMETRY_OPTOUT="1",
               DOTNET_SKIP_FIRST_TIME_EXPERIENCE="1", DOTNET_NOLOGO="1")

    def run(command):
        result = subprocess.run([str(value) for value in command], cwd=ROOT, env=env,
                                capture_output=True, text=True, timeout=90)
        record = {"argv": [str(value) for value in command], "rc": result.returncode,
                  "stdout": result.stdout, "stderr": result.stderr}
        report["commands"].append(record)
        return record

    try:
        baseline = json.loads((EVIDENCE / "baseline.json").read_text())
        unexpected = [name for name, old in baseline["tracked_sha256"].items()
                      if name != APP and digest(ROOT / name) != old]
        changed_readonly = [name for name, old in baseline["readonly_r3_sha256"].items()
                            if digest(ROOT / name) != old]
        report["unexpected_tracked_changes"] = unexpected
        report["readonly_r3_changed"] = changed_readonly
        assert not unexpected and not changed_readonly, "范围围栏不符"
        assert digest(BACKUP) == baseline["backup_sha256"][APP], "改前备份校验失败"
        before = BACKUP.read_text()
        after = (ROOT / APP).read_text()
        trace_marker = "    // 临时启动探针："
        trace_before = before[before.index(trace_marker):]
        trace_after = after[after.index(trace_marker):]
        assert trace_before == trace_after, "StartupTrace 实现变化"
        calls = r'StartupTrace\.[A-Za-z]+\([^;\n]*'
        assert re.findall(calls, before) == re.findall(calls, after), "原有插桩调用变化"
        report["startup_trace_unchanged"] = True
        report["startup_trace_sha256"] = hashlib.sha256(trace_after.encode()).hexdigest()
        report["bosskey_unchanged"] = digest(ROOT / BOSSKEY) == baseline["tracked_sha256"][BOSSKEY]
        assert report["bosskey_unchanged"], "老板键源码不应变化"
        report["sources_sha256"] = {name: digest(ROOT / name) for name in (APP, BOSSKEY)}

        source = output / "SingleFileSyntax.cs"
        source.write_text(CHECKER)
        roslyn = SDK / "sdk/10.0.100/Roslyn/bincore"
        references = sorted((SDK / "packs/Microsoft.NETCore.App.Ref/10.0.0/ref/net10.0").glob("*.dll"))
        assert references, "既有 .NET 引用缺失"
        references += [roslyn / "Microsoft.CodeAnalysis.dll", roslyn / "Microsoft.CodeAnalysis.CSharp.dll"]
        for dependency in references[-2:]:
            (output / dependency.name).symlink_to(dependency)
        dll = output / "SingleFileSyntax.dll"
        command = [SDK / "dotnet", roslyn / "csc.dll", "-noconfig", "-nologo", "-nostdlib+",
                   "-target:exe", "-langversion:14", "-warnaserror+", "-nowarn:1701,1702", "-out:" + str(dll)]
        command += ["-reference:" + str(path) for path in references]
        command.append(source)
        assert run(command)["rc"] == 0, "单文件语法检查工具编译失败"
        (output / "SingleFileSyntax.runtimeconfig.json").write_text(json.dumps({
            "runtimeOptions": {"tfm": "net10.0", "framework": {
                "name": "Microsoft.NETCore.App", "version": "10.0.0"}}}) + "\n")
        for name in (APP, BOSSKEY):
            positive = run([SDK / "dotnet", dll, ROOT / name])
            assert positive["rc"] == 0, "相关单文件语法错误：" + name
        # 不改生产源码；独立副本追加非法预处理指令，验证解析器确实能报红。
        negative = output / "App.negative-control.cs"
        negative.write_text(after + "\n#syntax_negative_control\n")
        negative_result = run([SDK / "dotnet", dll, negative])
        assert negative_result["rc"] == 1 and "CS1024" in negative_result["stdout"], "语法负控未被拒绝"
        assert digest(ROOT / APP) == report["sources_sha256"][APP], "检查改变了生产源码"
        report["result"] = "PASS_SINGLE_FILE_SYNTAX_AND_SCOPE_ONLY"
    except (AssertionError, OSError, ValueError, subprocess.TimeoutExpired) as error:
        report.update(result="FAIL", reason=str(error))
    target = output / "report.json"
    target.write_text(json.dumps(report, ensure_ascii=False, indent=2) + "\n")
    print(json.dumps({key: value for key, value in report.items() if key != "commands"},
                     ensure_ascii=False, indent=2))
    for index, record in enumerate(report["commands"], start=1):
        print(f"步骤 {index}: rc={record['rc']} {record['stdout'].strip()} {record['stderr'].strip()}")
    print("证据：" + str(target.relative_to(ROOT)))
    return 0 if report["result"].startswith("PASS_") else 1


if __name__ == "__main__":
    raise SystemExit(main())
