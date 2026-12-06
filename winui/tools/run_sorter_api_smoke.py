#!/usr/bin/env python3
"""用真实 2.7.0/Windows SDK 引用编译本页新增 API 片段；不构建或运行 WinUI。"""

import argparse
from datetime import datetime
import hashlib
import json
import os
from pathlib import Path
import re
import shutil
import subprocess
import sys
from urllib.request import urlopen
from xml.etree import ElementTree as ET
from zipfile import ZipFile
from zoneinfo import ZoneInfo

WINUI = Path(__file__).resolve().parents[1]
TASK = "tid-xc-winui-s2-1127"
X = "{http://schemas.microsoft.com/winfx/2006/xaml}"
P = "{http://schemas.microsoft.com/winfx/2006/xaml/presentation}"


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--prepare-references", action="store_true", help="仅从官方 NuGet 下载指定版本至新建隔离目录；不还原项目")
    args = parser.parse_args()
    stamp = datetime.now(ZoneInfo("Asia/Shanghai")).strftime("%Y%m%d-%H%M%S-%f")
    work = WINUI / "artifacts" / ("sorter-api-" + stamp)
    work.mkdir(parents=True)
    references = WINUI / ".tools" / "sorter-api-s2"
    report = {"task_id": TASK, "at": stamp, "kind": __doc__, "packages": [],
              "not_run": ["完整 SorterPage C# 编译", "WinUI/XAML 构建", "Windows API 真调用/界面"]}
    try:
        host = WINUI / ".tools/dotnet-10.0.100/dotnet"
        compiler = host.parent / "sdk/10.0.100/Roslyn/bincore/csc.dll"
        netrefs = host.parent / "packs/Microsoft.NETCore.App.Ref/10.0.0/ref/net10.0"
        if not compiler.is_file():
            raise RuntimeError("需要现有 .NET 10.0.100；不安装 SDK。")
        bundled = ET.parse(host.parent / "sdk/10.0.100/Microsoft.NETCoreSdk.BundledVersions.props")
        sdk = [n.attrib["WindowsSdkPackageVersion"] for n in bundled.iter("WindowsSdkSupportedTargetPlatformVersion")
               if n.attrib.get("Include") == "10.0.26100.0" and n.attrib.get("MinimumNETVersion") == "8.0"]
        if sdk != ["10.0.26100.57"]:
            raise RuntimeError("本机 SDK 的 Windows 引用版本与已核读声明不同，停止，不自动挑新版本。")
        # Base 2.7.0 是没有 DLL 的元包；只取实际包含投影的官方包。
        packages = [("microsoft.windowsappsdk.foundation", "2.7.0"),
                    ("microsoft.windowsappsdk.interactiveexperiences", "2.7.0"),
                    ("microsoft.windows.sdk.net.ref", sdk[0])]
        dlls = [WINUI / "evidence/tid-xc-winui-s1f-1127/pinned-nuget-2.7.0/Microsoft.WinUI.dll"]
        for package, version in packages:
            folder = references / (package + "-" + version)
            archive = folder / (package + ".nupkg")
            if not archive.is_file():
                if not args.prepare_references:
                    raise RuntimeError("缺少隔离引用，请显式传 --prepare-references；不执行项目还原。")
                folder.mkdir(parents=True, exist_ok=False)
                url = f"https://api.nuget.org/v3-flatcontainer/{package}/{version}/{package}.{version}.nupkg"
                # 下载物只作元数据引用，不执行其中脚本；每个归档有独立新目录。
                with urlopen(url, timeout=60) as response, archive.open("xb") as output:
                    shutil.copyfileobj(response, output)
            with ZipFile(archive) as zipped:
                names = [n for n in zipped.namelist() if n.startswith("lib/") and n.endswith(".dll")]
                frameworks = sorted({n.split("/")[1] for n in names})
                preferred = next((f for f in frameworks if f.startswith("net8.0")), None)
                if preferred is None:
                    preferred = next((f for f in frameworks if f.startswith("net6.0")), None)
                if preferred is None:
                    raise RuntimeError("未找到已支持的真实投影引用：" + package)
                for name in names:
                    if name.split("/")[1] != preferred:
                        continue
                    target = folder / Path(name).name
                    if not target.is_file():
                        target.write_bytes(zipped.read(name))
                    dlls.append(target)
            report["packages"].append({"package": package, "version": version,
                                        "sha256": hashlib.sha256(archive.read_bytes()).hexdigest()})
        page = WINUI / "src/MediaTools.WinUI/Pages/SorterPage.xaml"
        source = page.with_suffix(".xaml.cs").read_text()
        code = re.sub(r"//[^\n]*|/\*.*?\*/", "", source, flags=re.S)
        nodes = {n.attrib[X + "Name"]: n.tag.removeprefix(P) for n in ET.parse(page).iter() if X + "Name" in n.attrib}
        properties = sorted(set(re.findall(r"\b(\w+)\.(IsEnabled|Visibility|Text|IsExpanded|IsOpen|Message|Title|Value|IsIndeterminate)\s*=(?!=)", code)))
        properties = [(n, p) for n, p in properties if n in nodes]
        default_value = {"Text": '""', "Message": '""', "Title": '""', "Visibility": "Visibility.Collapsed", "Value": "0"}
        arguments = ", ".join(nodes[n] + " " + n for n in sorted({n for n, _ in properties}))
        statements = "\n".join(n + "." + p + " = " + default_value.get(p, "false") + ";" for n, p in properties)
        probe = work / "SorterApiProbe.cs"
        probe.write_text("using System;\nusing System.Threading.Tasks;\nusing Microsoft.UI.Xaml;\n"
                         "using Microsoft.UI.Xaml.Controls;\nusing Microsoft.UI.Xaml.Navigation;\n"
                         "using Microsoft.Windows.Storage.Pickers;\nusing Windows.Storage;\n"
                         "using Windows.ApplicationModel.DataTransfer;\ninternal static class SorterApiProbe {\n"
                         f"internal static void Controls({arguments}) {{\n{statements}\n}}\n"
                         "internal static async Task Check(XamlRoot root, DragEventArgs args) {\n"
                         "var page = new Page { NavigationCacheMode = NavigationCacheMode.Required };\n"
                         "var picker = new FolderPicker(root.ContentIslandEnvironment.AppWindowId);\n"
                         "var folder = await picker.PickSingleFolderAsync();\nstring path = folder is null ? \"\" : folder.Path;\n"
                         "args.AcceptedOperation = args.DataView.Contains(StandardDataFormats.StorageItems) ? DataPackageOperation.Copy : DataPackageOperation.None;\n"
                         "args.Handled = true;\nvar deferral = args.GetDeferral();\ntry {\n"
                         "var items = await args.DataView.GetStorageItemsAsync();\n"
                         "if (items.Count == 1 && items[0] is StorageFolder storageFolder) path = storageFolder.Path;\n"
                         "} finally { deferral.Complete(); }\n"
                         "var dialog = new ContentDialog { XamlRoot = root, Title = path, PrimaryButtonText = \"确认撤销\", CloseButtonText = \"保留整理结果\", DefaultButton = ContentDialogButton.Close,\n"
                         "Content = new TextBlock { Text = path, TextWrapping = TextWrapping.Wrap, IsTextSelectionEnabled = true } };\n"
                         "bool approved = await dialog.ShowAsync() == ContentDialogResult.Primary;\n"
                         "var timer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(120) };\n"
                         "timer.Tick += OnTick;\ntimer.Start();\ntimer.Stop();\n}\n"
                         "private static void OnTick(object sender, object args) {}\n}\n", encoding="utf-8")
        response = work / "compile.rsp"
        options = ["-nologo", "-nostdlib+", "-target:library", "-langversion:14", "-warnaserror+", "-nowarn:1701,1702",
                   f'-out:"{work / "SorterApiProbe.dll"}"']
        options += [f'-reference:"{p}"' for p in sorted(netrefs.glob("*.dll")) + dlls]
        options += [f'"{probe}"']
        response.write_text("\n".join(options) + "\n", encoding="utf-8")
        env = dict(os.environ)
        env.update(DOTNET_CLI_HOME=str(WINUI / ".tools/dotnet-cli-home"), DOTNET_CLI_TELEMETRY_OPTOUT="1",
                   DOTNET_SKIP_FIRST_TIME_EXPERIENCE="1", DOTNET_NOLOGO="1", TMPDIR=str(work))
        command = [str(host), str(compiler), "-noconfig", "@" + str(response)]
        result = subprocess.run(command, cwd=WINUI, env=env, text=True, stdout=subprocess.PIPE,
                                stderr=subprocess.STDOUT, timeout=90)
        report.update(command=command, output=result.stdout, returncode=result.returncode,
                      source_sha256=hashlib.sha256(page.with_suffix(".xaml.cs").read_bytes()).hexdigest(),
                      references={str(p.relative_to(WINUI)): hashlib.sha256(p.read_bytes()).hexdigest() for p in dlls},
                      control_properties=properties,
                      result="PASS_REAL_SDK_API_FRAGMENT" if result.returncode == 0 else "FAIL")
        print(result.stdout, end="")
        code = 0 if result.returncode == 0 else 1
    except (OSError, RuntimeError, subprocess.TimeoutExpired) as error:
        report.update(result="FAIL", error=str(error))
        print("FAIL " + str(error), file=sys.stderr)
        code = 1
    evidence = WINUI / "evidence" / TASK
    evidence.mkdir(parents=True, exist_ok=True)
    target = evidence / ("api-" + stamp + ".json")
    target.write_text(json.dumps(report, ensure_ascii=False, indent=2) + "\n", encoding="utf-8")
    print("证据：" + str(target.relative_to(WINUI)))
    return code


if __name__ == "__main__":
    sys.exit(main())
