#!/usr/bin/env python3
"""只编译 BossKeyPage 单件 C#；借既有真实引用，不运行 MSBuild、XAML 或控件。"""

from datetime import datetime
import hashlib
import json
import os
from pathlib import Path
import re
import subprocess
import xml.etree.ElementTree as ET
from zoneinfo import ZoneInfo
import zipfile

WINUI = Path(__file__).resolve().parents[1]
ROOT = WINUI.parent
EVIDENCE = WINUI / "evidence/tid-xc-winui-bosskey-1128"
P = "{http://schemas.microsoft.com/winfx/2006/xaml/presentation}"
X = "{http://schemas.microsoft.com/winfx/2006/xaml}"


def sha(path):
    return hashlib.sha256(path.read_bytes()).hexdigest()


def main():
    page = WINUI / "src/MediaTools.WinUI/Pages/BossKeyPage.xaml.cs"
    xaml = page.with_suffix("")
    tree = ET.parse(xaml).getroot()
    report = {"at": datetime.now(ZoneInfo("Asia/Shanghai")).isoformat(timespec="seconds"),
              "scope": "仅目标 C# + 测试字段/外壳签名；固定真实 SDK 与既有平台类型 DLL 引用",
              "not_run": ["项目构建/还原/MSBuild", "XAML 编译、加载或真实资源解析", "Windows 控件、UAC、IPC、热键及截图"]}
    try:
        prior = WINUI / "evidence/tid-xc-winui-s5-1127/checks-20261127-193811-927151/platform-types.json"
        platform_report = json.loads(prior.read_text())
        assert platform_report["result"] == "PASS_NON_WINDOWS_ONLY"
        assert all(sha(ROOT / name) == digest for name, digest in platform_report["sources"].items()), "既有平台引用与当前生产源码不一致"
        platform = WINUI / "evidence/tid-xc-winui-s5-1127/platform-types-work-20261127-193821-595025/BossKeyChecks.dll"
        host = WINUI / ".tools/dotnet-10.0.100/dotnet"
        compiler = host.parent / "sdk/10.0.100/Roslyn/bincore/csc.dll"
        refs = sorted((host.parent / "packs/Microsoft.NETCore.App.Ref/10.0.0/ref/net10.0").glob("*.dll"))
        refs += [WINUI / "evidence/tid-xc-winui-s1f-1127/pinned-nuget-2.7.0/Microsoft.WinUI.dll"]
        refs += sorted((WINUI / ".tools/sorter-api-s2").glob("*/Microsoft*.dll"))
        refs += sorted((WINUI / ".tools/sorter-api-s2").glob("*/WinRT.Runtime.dll"))
        refs.append(platform)
        ref_hashes = {str(p.relative_to(ROOT)): sha(p) for p in refs}
        fields = "\n".join("private Microsoft.UI.Xaml.Controls." + n.tag.removeprefix(P) + " " + n.attrib[X + "Name"] + " = null!;"
                           for n in tree.iter() if X + "Name" in n.attrib)
        stub = """#nullable enable
namespace MediaTools.WinUI {
  internal sealed class MainWindow {
    internal static MainWindow? ActiveShell => null;
    internal MediaTools.Windows.BossKey.BossKeyController BossKey => throw new System.NotImplementedException();
  }
}
namespace MediaTools.WinUI.Pages {
  public sealed partial class BossKeyPage {
    private void InitializeComponent() { }
""" + fields + "\n  }\n}\n"
        def compile_one(text):
            descriptors = [os.memfd_create(name, 0) for name in ("BossKeyPage.cs", "BossKeyFields.cs", "BossKeyPage.dll")]
            try:
                os.write(descriptors[0], text.encode())
                os.write(descriptors[1], stub.encode())
                for fd in descriptors[:2]:
                    os.lseek(fd, 0, 0)
                command = [str(host), str(compiler), "-noconfig", "-nologo", "-nostdlib+", "-target:library", "-langversion:14", "-warnaserror+", "-nowarn:1701,1702", "-out:/proc/self/fd/" + str(descriptors[2])]
                command += ["-reference:" + str(p) for p in refs]
                command += ["/proc/self/fd/" + str(fd) for fd in descriptors[:2]]
                env = dict(os.environ, DOTNET_CLI_TELEMETRY_OPTOUT="1", DOTNET_SKIP_FIRST_TIME_EXPERIENCE="1", DOTNET_NOLOGO="1")
                result = subprocess.run(command, cwd=ROOT, env=env, pass_fds=descriptors, text=True, stdout=subprocess.PIPE, stderr=subprocess.STDOUT, timeout=120)
                return {"rc": result.returncode, "output": result.stdout, "pe_bytes": os.fstat(descriptors[2]).st_size, "source_sha256": hashlib.sha256(text.encode()).hexdigest()}
            finally:
                for fd in descriptors:
                    os.close(fd)
        code = page.read_text()
        report["positive"] = compile_one(code)
        assert report["positive"]["rc"] == 0 and report["positive"]["pe_bytes"] > 0, "目标 C# 语法/类型检查失败"
        mutated = code.replace("StopButton.Style =", "StopButton.MissingPropertyForNegativeControl =", 1)
        assert mutated != code, "C# 负控未命中"
        report["negative"] = compile_one(mutated)
        assert report["negative"]["rc"] != 0 and "CS1061" in report["negative"]["output"], "C# 负控未被编译器拒绝"
        assert all(sha(ROOT / name) == digest for name, digest in ref_hashes.items()), "检查期间引用变化"
        report.update(page_sha256=sha(page), xaml_sha256=sha(xaml), stub_sha256=hashlib.sha256(stub.encode()).hexdigest(), references=len(refs), reference_set_sha256=hashlib.sha256(json.dumps(ref_hashes, sort_keys=True).encode()).hexdigest(), platform_dll_sha256=sha(platform), platform_sources_current=len(platform_report["sources"]))
        package = WINUI / ".tools/settings-s1f-nuget-2.7.0/microsoft.windowsappsdk.winui.2.7.0.nupkg"
        with zipfile.ZipFile(package) as archive:
            generic = archive.read("lib/native/Microsoft.UI/Themes/generic.xaml").decode("utf-8-sig")
        sdk = ET.fromstring(generic)
        keys = {n.attrib[X + "Key"] for n in sdk.iter() if X + "Key" in n.attrib}
        keys |= {n.attrib["ResourceKey"] for n in sdk.iter() if "ResourceKey" in n.attrib}
        keys |= {n.attrib[X + "Key"] for n in tree.iter() if X + "Key" in n.attrib}
        used = set()
        for n in tree.iter():
            for value in n.attrib.values():
                match = re.fullmatch(r"\{(?:StaticResource|ThemeResource) ([^}]+)\}", value)
                if match:
                    used.add(match[1])
            if "ResourceKey" in n.attrib:
                used.add(n.attrib["ResourceKey"])
        assert used <= keys, "SDK 未找到资源名：" + str(used - keys)
        themes = {}
        for d in sdk.iter(P + "ResourceDictionary"):
            key = d.attrib.get(X + "Key")
            values = {n.attrib[X + "Key"]: {"attributes": n.attrib, "value": (n.text or "").strip()} for n in d if n.attrib.get(X + "Key") in {"SystemFillColorSuccessBackground", "InfoBarSuccessSeverityBackgroundBrush", "SystemFillColorNeutralBackground", "InfoBarSuccessSeverityIconForeground"}}
            if key in {"Default", "Light", "HighContrast"} and values:
                themes[key] = values
        report["resources"] = {"package_sha256": sha(package), "generic_sha256": hashlib.sha256(generic.encode()).hexdigest(), "names_checked": sorted(used), "themes": themes, "boundary": "仅静态资源名及包定义核对，不是 XAML 解析/实例化"}
        report["result"] = "PASS_SINGLE_FILE_CSHARP_AND_RESOURCE_NAMES_ONLY"
    except (AssertionError, OSError, ValueError, ET.ParseError, subprocess.TimeoutExpired) as error:
        report.update(result="FAIL", reason=str(error))
    target = EVIDENCE / ("single-file-" + datetime.now(ZoneInfo("Asia/Shanghai")).strftime("%Y%m%d-%H%M%S-%f") + ".json")
    target.write_text(json.dumps(report, ensure_ascii=False, indent=2) + "\n")
    print(json.dumps({k: v for k, v in report.items() if k != "resources"}, ensure_ascii=False, indent=2))
    print("证据：" + str(target.relative_to(ROOT)))
    return 0 if report["result"].startswith("PASS") else 1


if __name__ == "__main__":
    raise SystemExit(main())
