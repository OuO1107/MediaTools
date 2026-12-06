#!/usr/bin/env python3
"""第 0 段静态门禁；不编译、不运行应用，不把声明当作 MSBuild 求值。"""

import argparse
from datetime import datetime
import hashlib
import importlib.util
import json
from pathlib import Path
import re
import shutil
import subprocess
import sys
import xml.etree.ElementTree as ET
from zoneinfo import ZoneInfo


WINUI = Path(__file__).resolve().parents[1]
ROOT = WINUI.parent
TZ = ZoneInfo("Asia/Shanghai")
EXPECTED_LINKS = {
    "MediaTools.Shared": {
        "src/MediaTools.Core/Settings/AppSettings.cs",
        "src/MediaTools.Core/AppPaths.cs",
        "src/MediaTools.Core/Logging/AppLog.cs",
        "src/MediaTools.Core/Platform/ExternalProcessRunner.cs",
        "src/MediaTools.Core/Platform/ToolLocator.cs",
    },
    "MediaTools.Services": {
        "src/MediaTools.Modules/Sorter/SorterService.cs",
        "src/MediaTools.Modules/Sorter/SortManifestSession.cs",
        "src/MediaTools.Modules/Sorter/SortUndoService.cs",
        "src/MediaTools.Modules/Sorter/SorterModels.cs",
        "src/MediaTools.Modules/Sorter/Probing/ContainerHeaderProbe.cs",
        "src/MediaTools.Modules/Sorter/Probing/MediaProbeChain.cs",
        "src/MediaTools.Modules/Sorter/Probing/MediaProbeResult.cs",
        "src/MediaTools.Modules/Shared/PythonProgress.cs",
        "src/MediaTools.Modules/Resolve/DraftDiscoveryService.cs",
        "src/MediaTools.Modules/Resolve/ResolveConversionService.cs",
        "src/MediaTools.Modules/Resolve/ResolveModels.cs",
    },
}
EXPECTED_GRAPH = {
    "MediaTools.WinUI": {"MediaTools.Services", "MediaTools.Windows", "MediaTools.BossKeyAgent"},
    "MediaTools.Services": {"MediaTools.Shared"},
    "MediaTools.Windows": {"MediaTools.Shared"},
    "MediaTools.Shared": set(),
    "MediaTools.BossKeyAgent": {"MediaTools.Windows"},
}
PAGES = {
    "IngestPage": "收卡台",
    "SorterPage": "素材整理",
    "TimelinePage": "时间线转换",
    "BossKeyPage": "老板键",
    "SettingsPage": "设置",
}
PRESENTATION = "{http://schemas.microsoft.com/winfx/2006/xaml/presentation}"
XAML = "{http://schemas.microsoft.com/winfx/2006/xaml}"
FORBIDDEN_UI = re.compile(r"\b(?:System\.Windows|Microsoft\.UI\.Xaml|PresentationFramework|WindowsBase)\b")


def git(*arguments):
    return subprocess.check_output(["git", "-C", str(ROOT), *arguments])


def digest(data):
    return hashlib.sha256(data).hexdigest()


def require(condition, message):
    if not condition:
        raise AssertionError(message)


def resolve_item(project, path):
    return (project.parent / path.replace("\\", "/")).resolve()


def properties(tree):
    return {item.tag: item.text or "" for group in tree.findall("PropertyGroup") for item in group}


def inspect_bosskey(winui):
    """只运行老板键业务合同，不循环调用前段门禁或段 5 范围审计。"""
    spec = importlib.util.spec_from_file_location("s5_bosskey", Path(__file__).with_name("verify_bosskey.py"))
    if spec is None or spec.loader is None:
        raise RuntimeError("无法加载老板键页与独立提权进程合同")
    bosskey = importlib.util.module_from_spec(spec)
    spec.loader.exec_module(bosskey)
    return bosskey.inspect(winui)


def inspect(baseline):
    checked = []
    linked = []
    project_files = sorted((WINUI / "src").glob("*/*.csproj"))
    require(len(project_files) == 5, "必须恰有五个新项目")
    parsed = {path.stem: (path, ET.parse(path)) for path in project_files}
    require(set(parsed) == set(EXPECTED_GRAPH), "项目名与依赖合同不一致")

    props_tree = ET.parse(WINUI / "Directory.Build.props")
    common = properties(props_tree)
    require(not props_tree.findall("Import"), "禁止导入旧根 props")
    require(common.get("UseWPF") == "false", "UseWPF 必须显式关闭")
    require(common.get("UseWindowsForms") == "false", "UseWindowsForms 必须显式关闭")
    for name in ("SelfContained", "PublishSingleFile", "PublishTrimmed", "PublishReadyToRun"):
        require(common.get(name) == "false", f"发布默认值必须关闭 {name}")
    checked.append("最近目录 props 静态声明隔离；非 MSBuild 实机求值")

    for name, (path, tree) in parsed.items():
        props = properties(tree)
        require(not tree.findall("Import"), f"{name} 禁止额外 Import")
        require(props.get("UseWPF", "false") == "false", f"{name} 开启了 WPF")
        require(props.get("UseWindowsForms", "false") == "false", f"{name} 开启了 WinForms")
        refs = tree.findall("./ItemGroup/ProjectReference")
        resolved = [resolve_item(path, item.attrib["Include"]) for item in refs]
        require(all(item.is_file() and item.is_relative_to(WINUI) for item in resolved), f"{name} 有越界/失效项目引用")
        require({item.stem for item in resolved} == EXPECTED_GRAPH[name], f"{name} 依赖方向错误")
        require(len(resolved) == len(EXPECTED_GRAPH[name]), f"{name} 重复项目引用")
        if name == "MediaTools.WinUI":
            agent = next(item for item, target in zip(refs, resolved) if target.stem == "MediaTools.BossKeyAgent")
            require(agent.attrib.get("ReferenceOutputAssembly") == "false"
                    and not agent.findall("ReferenceOutputAssembly"),
                    "老板键 agent 只参与构建分发，ReferenceOutputAssembly 必须显式为 false")
        if name != "MediaTools.WinUI":
            require(props.get("EnableDefaultCompileItems") == "false", f"{name} 必须关闭默认源码通配")
            require(props.get("UseWinUI", "false") == "false", f"{name} 不得启用 WinUI")
            require(not tree.findall("./ItemGroup/PackageReference"), f"{name} 不应新增 UI/第三方包")
        if name in EXPECTED_LINKS:
            require(props.get("TargetFramework") == "net10.0", f"{name} 应为无 UI 的 net10.0 库")
            actual = set()
            for item in tree.findall("./ItemGroup/Compile"):
                source = item.attrib["Include"]
                require(not any(mark in source for mark in "*?;"), f"禁止 Compile 通配：{source}")
                require(bool(item.attrib.get("Link")), f"必须是显式链接：{source}")
                absolute = resolve_item(path, source)
                require(absolute.is_file(), f"链接源码不存在：{source}")
                relative = absolute.relative_to(ROOT).as_posix()
                require(relative not in actual, f"重复源码：{relative}")
                actual.add(relative)
                data = absolute.read_bytes()
                require(not FORBIDDEN_UI.search(data.decode("utf-8-sig")), f"链接源码引入 UI：{relative}；须停手，不改旧文件")
                require(data == git("show", f"{baseline}:{relative}"), f"链接源偏离安全基线：{relative}")
                linked.append({"project": name, "path": relative, "sha256": digest(data)})
            require(actual == EXPECTED_LINKS[name], f"{name} 源码白名单缺项或超项")
    checked.append("五项目依赖图、16 个基线源码链接及无 UI 依赖的文本扫描")

    services_path, services = parsed["MediaTools.Services"]
    scripts = services.findall("./ItemGroup/Content")
    require(len(scripts) == 4, "整理与转换脚本须包含各自主脚本及同目录依赖")
    script_paths = [resolve_item(services_path, item.attrib["Include"]) for item in scripts]
    expected_scripts = {
        ROOT / "src/MediaTools.Modules/Scripts" / name
        for name in ("sort_selected_folder_by_orientation.py", "sort_manifest.py",
                     "jianying_resolve_pipeline.py", "jianying_to_resolve.py")
    }
    require(set(script_paths) == expected_scripts, "必须各登记一次两份不同的整理脚本，不得重复或替换")
    for item, source in zip(scripts, script_paths):
        require(source.is_file(), f"脚本缺失：{source.name}")
        require(item.attrib.get("Link") == "scripts\\" + source.name, "脚本输出目录错误")
        require(item.attrib.get("CopyToOutputDirectory") == "PreserveNewest", "脚本不复制到构建输出")
        require(item.attrib.get("CopyToPublishDirectory") == "PreserveNewest", "脚本不复制到发布输出")
        relative = source.relative_to(ROOT).as_posix()
        require(source.read_bytes() == git("show", f"{baseline}:{relative}"), "不得修改旧脚本")
    checked.append("四份 Python 脚本显式分发声明（实际传递复制待 Windows 验证）")

    ui_path, ui = parsed["MediaTools.WinUI"]
    ui_props = properties(ui)
    for key, expected in {
        "UseWinUI": "true", "WindowsPackageType": "None", "EnableMsixTooling": "false",
        "WindowsAppSDKSelfContained": "false", "WindowsAppSdkBootstrapInitialize": "true",
        "RuntimeIdentifier": "win-x64", "ApplicationManifest": "app.manifest",
    }.items():
        require(ui_props.get(key) == expected, f"UI 属性错误：{key}")
    packages = {item.attrib["Include"]: item.attrib["Version"] for item in ui.findall("./ItemGroup/PackageReference")}
    require(
        packages == {
            "Microsoft.WindowsAppSDK": "[2.7.0]",
            "Microsoft.Windows.SDK.BuildTools": "[10.0.26100.9457]",
        },
        "NuGet 必须使用单版本闭区间，禁止最低版本或浮动范围",
    )
    for name, level in {"MediaTools.WinUI": "asInvoker", "MediaTools.BossKeyAgent": "requireAdministrator"}.items():
        manifest = ET.parse(parsed[name][0].parent / "app.manifest")
        privilege = manifest.find(".//{urn:schemas-microsoft-com:asm.v3}requestedExecutionLevel")
        require(privilege is not None and privilege.attrib == {"level": level, "uiAccess": "false"}, f"{name} 权限错误")
    checked.append("SDK 固定、unpackaged/framework-dependent 与两进程权限声明")

    main_xaml = ET.parse(ui_path.parent / "MainWindow.xaml")
    require(main_xaml.getroot().tag == PRESENTATION + "Window", "主窗口须是原生 Window")
    require(len(main_xaml.findall(".//" + PRESENTATION + "NavigationView")) == 1, "必须一个 NavigationView")
    require(len(main_xaml.findall(".//" + PRESENTATION + "Frame")) == 1, "必须一个 Frame")
    navigation = main_xaml.findall(".//" + PRESENTATION + "NavigationViewItem")
    require(
        [item.attrib.get("Content") for item in navigation] == list(PAGES.values()) and len(navigation) == 5,
        "五项导航错误（收卡台必须排在素材整理之前）",
    )
    require(not main_xaml.findall(".//" + PRESENTATION + "Button"), "不得自绘标题栏按钮")
    main_code = (ui_path.parent / "MainWindow.xaml.cs").read_text(encoding="utf-8")
    require(
        all(token in main_code for token in ("GetStorageItemsAsync()", "GetDeferral()", "deferral.Complete()")),
        "拖放诊断未完整接线",
    )
    require("Title =" in main_code and "[WinUI.S0.Drop]" in main_code, "拖放必须有可观察结果")
    for page, title in PAGES.items():
        page_path = ui_path.parent / "Pages" / (page + ".xaml")
        tree = ET.parse(page_path)
        require(tree.getroot().attrib.get(XAML + "Class") == "MediaTools.WinUI.Pages." + page, f"{page} x:Class 错误")
        text = tree.findall(".//" + PRESENTATION + "TextBlock")
        require(f"typeof({page})" in main_code, f"{page} 未接导航")
        code = page_path.with_suffix(".xaml.cs").read_text(encoding="utf-8")
        # 五页均已实装；共用入口保护保留，业务细节仍交各段的独立合同。
        require(any(item.attrib.get("Text") == title for item in text), page + " 缺少页名标题")
        require(code.count("InitializeComponent();") == 1, page + " 初始化错误")
    inspect_bosskey(WINUI)
    checked.append("系统窗口声明、原生导航/Frame、五个业务页入口及独立老板键/agent合同、外壳只读拖放回执接线")

    solution = (WINUI / "MediaTools.WinUI.sln").read_text(encoding="utf-8")
    entries = re.findall(r'^Project\("\{[^}]+\}"\) = "([^"]+)", "([^"]+)", "(\{[^}]+\})"$', solution, re.MULTILINE)
    require({name for name, _, _ in entries} == set(EXPECTED_GRAPH) and len(entries) == 5, "解决方案项目错误")
    for name, relative, identifier in entries:
        require((WINUI / relative.replace("\\", "/")).resolve() == parsed[name][0], "解决方案项目路径错误")
        for configuration in ("Debug", "Release"):
            require(f"{identifier}.{configuration}|x64.Build.0 = {configuration}|x64" in solution, "解决方案配置映射缺失")
    checked.append("五项目解决方案及 Debug/Release x64 配置映射")

    for path in sorted(WINUI.rglob("*")):
        if (
            path.is_file()
            and path.suffix in {".xaml", ".manifest", ".csproj", ".props"}
            and not {"backups", "artifacts", "bin", "obj"}.intersection(path.relative_to(WINUI).parts)
        ):
            ET.parse(path)
    checked.append("全部新增 XML/XAML 文件语法可解析（不是 XAML 编译）")
    return checked, linked


def verify_scope(baseline):
    """范围独立检查，失败时仍保留已完成的结构证据；不忽略旁路文件。"""
    # NUL 分隔不受 Git 中文引号转义或文件名换行影响；不改用户 Git 配置。
    changed = [path for path in git("diff", "--name-only", "-z", baseline, "--").decode().split("\0") if path]
    require(all(path.startswith("winui/") for path in changed), "有 winui 以外受管文件被改动")
    untracked = [path for path in git("ls-files", "--others", "--exclude-standard", "-z").decode().split("\0") if path]
    # 段 1t 任务书明令忽略此注入文件；其余范围外路径仍须拒绝。
    require(all(path.startswith("winui/") or path == ".deja/live_rules.jsonl" for path in untracked),
            "仓库存在 winui 以外未跟踪新文件")


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--baseline", default="278c1e4", help="链接源码与只读边界核对的 Git 基线")
    args = parser.parse_args()
    timestamp = datetime.now(TZ)
    report = {
        "task_id": "tid-xc-winui-s0-1127",
        "at": timestamp.isoformat(timespec="seconds"),
        "baseline": args.baseline,
        "head": git("rev-parse", "HEAD").decode().strip(),
        "dotnet_found": shutil.which("dotnet") is not None,
        "not_run": ["C# 编译/类型检查", "MSBuild 实际求值/还原/构建", "XAML 编译", "Windows 真启动/截图/拖放/UAC/发布"],
    }
    try:
        report["checks"], report["linked_sources"] = inspect(args.baseline)
        verify_scope(args.baseline)
        report["checks"].append("旧 WPF、根 props 与其他受管文件相对基线未改动；无范围外新文件")
        report["result"] = "PASS_STATIC_ONLY"
        exit_code = 0
    except (AssertionError, ET.ParseError, OSError, subprocess.CalledProcessError) as error:
        report["result"] = "FAIL"
        report["error"] = str(error)
        exit_code = 1
    folder = WINUI / "evidence"
    folder.mkdir(exist_ok=True)
    output = folder / ("static-" + timestamp.strftime("%Y%m%d-%H%M%S-%f") + ".json")
    with output.open("x", encoding="utf-8") as handle:
        json.dump(report, handle, indent=2, ensure_ascii=False)
        handle.write("\n")
    print(json.dumps(report, ensure_ascii=False, indent=2))
    print("证据：" + output.relative_to(ROOT).as_posix())
    return exit_code


if __name__ == "__main__":
    sys.exit(main())
