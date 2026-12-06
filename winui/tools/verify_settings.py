#!/usr/bin/env python3
"""段 1 静态合同与段零保护；不是 C#/XAML 编译或 Windows 界面验收。"""

import argparse
from datetime import datetime
import hashlib
import json
from pathlib import Path
import re
import subprocess
import sys
import xml.etree.ElementTree as ET
from zoneinfo import ZoneInfo

WINUI = Path(__file__).resolve().parents[1]
ROOT = WINUI.parent
P = "{http://schemas.microsoft.com/winfx/2006/xaml/presentation}"
X = "{http://schemas.microsoft.com/winfx/2006/xaml}"
TASK = "tid-xc-winui-s1-1127"
SHELL_PATH = "src/MediaTools.WinUI/MainWindow.xaml"
# 段 1t 仅准许这一行主题底色；去掉后仍须逐字节匹配原始段零基线。
SHELL_BACKGROUND = b'    Background="{ThemeResource SolidBackgroundFillColorBaseBrush}"\r\n'
CHANGED_S0 = {
    "src/MediaTools.WinUI/App.xaml.cs",
    "src/MediaTools.WinUI/Pages/SettingsPage.xaml",
    "src/MediaTools.WinUI/Pages/SettingsPage.xaml.cs",
    # 段 2 只放开这两个占位件；下方强制执行新整理页契约，不放开其他已验文件。
    "src/MediaTools.WinUI/Pages/SorterPage.xaml",
    "src/MediaTools.WinUI/Pages/SorterPage.xaml.cs",
    "tools/verify_skeleton.py", "tools/test_verify_skeleton.py", "BUILD-ON-WINDOWS.md", ".gitignore",
}


def require(condition, message):
    if not condition:
        raise AssertionError(message)


def code_only(text):
    return re.sub(r"//[^\n]*|/\*.*?\*/", "", text, flags=re.S)


def inspect(winui=WINUI):
    ui = winui / "src/MediaTools.WinUI"
    page = ET.parse(ui / "Pages/SettingsPage.xaml")
    nodes = {n.attrib[X + "Name"]: n for n in page.iter() if X + "Name" in n.attrib}
    source = (ui / "Pages/SettingsPage.xaml.cs").read_text(encoding="utf-8")
    app = code_only((ui / "App.xaml.cs").read_text(encoding="utf-8"))
    model = code_only((ui / "Settings/WinUiSettings.cs").read_text(encoding="utf-8"))
    store = code_only((ui / "Settings/JsonSettingsStore.cs").read_text(encoding="utf-8"))
    service = code_only((ui / "Settings/SettingsService.cs").read_text(encoding="utf-8"))
    page_code = code_only(source)
    checks = []

    for name, tag, labels in (
        ("ThemeSelector", "RadioButtons", ["系统", "浅色", "深色"]),
        ("ModeSelector", "RadioButtons", ["快速", "准确"]),
        ("GroupSelector", "ComboBox", ["自动识别日期文件夹", "整个选中目录一组", "按日期分组"]),
        ("SamplesSelector", "ComboBox", ["3 帧", "5 帧", "8 帧", "10 帧"]),
    ):
        control = nodes.get(name)
        if control is None or control.tag != P + tag:
            raise AssertionError(name + " 必须是原生控件")
        require([c.attrib.get("Content") for c in control] == labels, name + " 选项顺序/文案错误")
    require(nodes.get("WorkersInput") is not None
            and nodes["WorkersInput"].tag == P + "NumberBox"
            and nodes["WorkersInput"].attrib.get("Minimum") == "1"
            and nodes["WorkersInput"].attrib.get("Maximum") == "32", "并发必须为原生 NumberBox 1–32")
    require(nodes.get("DeleteOriginalsToggle") is not None
            and nodes["DeleteOriginalsToggle"].tag == P + "ToggleSwitch", "删除选项必须使用原生 ToggleSwitch")
    require(any(n.attrib.get("Text") == "快速：仅元数据；准确：内容核查。" for n in page.iter()), "缺少短模式说明")
    checks.append("主题/模式固定文案与旧模型真实字段的六个原生控件")

    for node in page.iter():
        require(node.tag.startswith((P, X)), "禁止第三方/旧 WPF 控件")
        height = node.attrib.get("Height")
        require(height is None or (node.tag == P + "RowDefinition" and height in {"Auto", "*"}),
                "设置内容禁止固定行高")
        for event in ("SelectionChanged", "Toggled", "ValueChanged"):
            if event in node.attrib:
                require(re.search(r"void\s+" + re.escape(node.attrib[event]) + r"\s*\(", source), "XAML 事件未接方法")
        if node.tag in {P + "RadioButtons", P + "ComboBox", P + "NumberBox", P + "ToggleSwitch"}:
            require(bool(node.attrib.get("AutomationProperties.Name")), "控件缺少无障碍名称")
    require(len(page.findall(".//" + P + "ScrollViewer")) == 1, "设置页需要一个滚动容器")
    scroll = page.find(".//" + P + "ScrollViewer")
    if scroll is None:
        raise AssertionError("缺少设置滚动容器")
    require(scroll.attrib.get("HorizontalScrollMode") == "Disabled", "禁止水平滚动挤出布局")
    require(all(int(n.attrib.get("MinHeight", 0)) >= 40
                for n in page.iter(P + "RadioButton")), "主题/模式点击区域过小")
    require("{ThemeResource CardBackgroundFillColorDefaultBrush}" in (ui / "Pages/SettingsPage.xaml").read_text()
            and "{ThemeResource TextFillColorSecondaryBrush}" in (ui / "Pages/SettingsPage.xaml").read_text(), "缺少亮暗主题资源")
    checks.append("XAML 可解析、事件存在、辅助名称、无固定高度/横滚及主题资源（非视觉结论）")

    require("Microsoft.Windows.Storage.ApplicationData.GetForUnpackaged(" in app
            and '"MediaTools", "MediaTools.WinUI"' in app
            and "new JsonSettingsStore(data.LocalPath)" in app, "必须使用隔离的未打包本地目录")
    production = "\n".join((app, model, store, service, page_code))
    for forbidden in ("AppPaths.", "SettingsStore.Load", ".LocalSettings", "Registry.", "RegistryKey",
                      "StartupService", "BossKeyService", "new SorterService", "Environment.SpecialFolder.ApplicationData"):
        require(forbidden not in production, "禁止旧目录/注册表/业务副作用：" + forbidden)
    editor = nodes.get("SettingsEditor")
    if editor is None or editor.tag != P + "ContentControl":
        raise AssertionError("SettingsEditor 必须是支持 IsEnabled 的原生 ContentControl，不能是 StackPanel/Panel")
    require(editor.attrib.get("HorizontalContentAlignment") == "Stretch"
            and len(editor) == 1 and editor[0].tag == P + "StackPanel"
            and editor[0].attrib.get("Spacing") == "8", "只读编辑容器必须保留原堆叠布局与内容拉伸")
    for name in re.findall(r"\b(\w+)\.IsEnabled\s*=", page_code):
        if name in nodes:
            require(nodes[name].tag not in {P + "StackPanel", P + "Grid", P + "Border", P + "Panel"},
                    "布局元素不支持 IsEnabled：" + name)
    require("Settings = SettingsService.ReadOnly(" in app and "SettingsEditor.IsEnabled = _settings.CanSave" in page_code,
            "加载错误必须转只读并在界面禁用编辑")
    checks.append("新 LocalPath 文件存储、拒绝旧路径/注册表和业务副作用、加载失败只读")

    shell = ET.parse(ui / "MainWindow.xaml").getroot()
    navigation = shell.find(P + "NavigationView")
    require(navigation is not None and navigation.attrib.get("Background")
            == "{ThemeResource SolidBackgroundFillColorBaseBrush}",
            "窗口根必须铺随主题切换的不透明原生底色，不能透出系统主题底色")
    require("root.RequestedTheme =" in app and all("ElementTheme." + value in app for value in ("Default", "Light", "Dark")),
            "根主题三态接线不完整")
    require(app.index("_window = new MainWindow();") < app.index("ApplyTheme();") < app.index("_window.Activate();"),
            "启动时应在激活窗口前恢复主题")
    require("_app.ApplyTheme();" in page_code, "修改主题没有立即应用")
    require(not re.search(r"(?:Application|App)\.Current\.RequestedTheme\s*=", app + page_code),
            "禁止运行中修改 Application.RequestedTheme")
    checks.append("启动恢复和窗口根 RequestedTheme 即时切换的静态接线")

    require("SorterOptions Sorter" in model and "new SorterOptions()" in model, "必须复用真实 SorterOptions")
    for field in ("OrientationMode", "GroupMode", "Workers", "AccurateSamples", "DeleteOriginalsAfterVerify"):
        require(re.search(r"\bcandidate\.Sorter\." + field + r"\s*=(?!=)", page_code) is not None,
                "页面没有保存字段：" + field)
        require(field + " = source." + field in model, "服务快照漏字段：" + field)
    require("CreateSorterOptions()" in service and "WinUiSettings.CopySorter(_current.Sorter)" in service, "缺少真实服务参数出口")
    require("if (_updating || !_settings.CanSave)" in page_code and "finally" in page_code, "初始化事件缺少防回写守卫")
    require("double.IsFinite" in page_code and "Math.Truncate" in page_code, "并发输入必须拒绝非整数/NaN")
    require("SamplesSelector.IsEnabled = candidate.Sorter.OrientationMode == 1" in page_code, "抽帧应只在准确模式可编辑")
    checks.append("模式/分组/并发/抽帧/删除映射、初始化守卫与将来的服务参数副本")

    require("JsonSerializer.Deserialize<WinUiSettings>" in store and "JsonSerializer.Serialize(" in store, "必须用同一生产 JSON 读写")
    require("FileMode.CreateNew" in store and "Flush(flushToDisk: true)" in store
            and "File.Move(temporary, FilePath, overwrite: true)" in store, "保存必须先写临时文件再同目录替换")
    require("File.Delete(FilePath" not in store, "不能先删上一份设置")
    require("catch (FileNotFoundException)" in store and "throw new JsonException" in store
            and "settings.Version != 1" in store, "缺文件/坏数据/未知版本处理不完整")
    require(service.index("_store!.Save(candidate);") < service.index("_current = candidate;"), "不得先改内存再尝试落盘")
    require("ShowSavedSettings();" in page_code.split("catch (Exception error)", 1)[-1]
            and "ShowError(" in page_code, "保存失败必须回退并显示错误")
    checks.append("生产 JSON、临时文件/flush/替换顺序、先落盘再更新快照和可见回退错误")

    baseline = json.loads((winui / "evidence" / TASK / "s0-baseline.json").read_text())["files"]
    ignore = (winui / ".gitignore").read_bytes()
    require(ignore.endswith(b".tools/\r\n")
            and hashlib.sha256(ignore.removesuffix(b".tools/\r\n")).hexdigest() == baseline[".gitignore"],
            "忽略规则只能在段零原文后追加 .tools/")
    # 段 4 只剥离固定链接块；两份转换占位件改交有负控的独立业务合同。
    import importlib.util
    timeline_spec = importlib.util.spec_from_file_location("timeline_deltas", winui / "tools/timeline_contract.py")
    if timeline_spec is None or timeline_spec.loader is None:
        raise RuntimeError("无法加载转换页增补合同")
    timeline = importlib.util.module_from_spec(timeline_spec)
    timeline_spec.loader.exec_module(timeline)
    page_spec = importlib.util.spec_from_file_location("timeline_page", winui / "tools/verify_timeline.py")
    if page_spec is None or page_spec.loader is None:
        raise RuntimeError("无法加载转换页业务合同")
    timeline_page = importlib.util.module_from_spec(page_spec)
    page_spec.loader.exec_module(timeline_page)
    bosskey_spec = importlib.util.spec_from_file_location("bosskey_deltas", winui / "tools/bosskey_contract.py")
    if bosskey_spec is None or bosskey_spec.loader is None:
        raise RuntimeError("无法加载老板键精确增补合同")
    bosskey = importlib.util.module_from_spec(bosskey_spec)
    bosskey_spec.loader.exec_module(bosskey)
    agent_spec = importlib.util.spec_from_file_location("bosskey_page", winui / "tools/verify_bosskey.py")
    if agent_spec is None or agent_spec.loader is None:
        raise RuntimeError("无法加载老板键页与独立提权进程合同")
    bosskey_page = importlib.util.module_from_spec(agent_spec)
    agent_spec.loader.exec_module(bosskey_page)
    protected = []
    bosskey_checked = False
    for relative, expected in baseline.items():
        if relative not in CHANGED_S0:
            path = winui / relative
            require(path.is_file(), "段零保护文件缺失：" + relative)
            data = path.read_bytes()
            if relative in bosskey.BOSSKEY_REPLACED:
                try:
                    if not bosskey_checked:
                        bosskey_page.inspect(winui)
                        bosskey_checked = True
                except AssertionError as error:
                    raise AssertionError("段零保护文件被改动：" + relative + "；" + str(error)) from error
                protected.append(relative)
                continue
            # 先去掉段 5 的固定集成块，再执行段 3/4 还原与原段零哈希；不依赖段 5 evidence。
            try:
                data = bosskey.restore_additions(data, relative)
            except AssertionError as error:
                raise AssertionError("段零保护文件被改动：" + relative + "；" + str(error)) from error
            if relative in timeline.TIMELINE_PAGES:
                try:
                    timeline_page.inspect(winui)
                except AssertionError as error:
                    raise AssertionError("段零保护文件被改动：" + relative + "；" + str(error)) from error
                protected.append(relative)
                continue
            if relative == timeline.SERVICES_PATH:
                data = timeline.restore_services(data)
            if relative in {SHELL_PATH, "src/MediaTools.WinUI/MainWindow.xaml.cs"}:
                # 段 3 只扣除精确导航增补；其余字节仍匹配原段零基线。
                import importlib.util
                contract_spec = importlib.util.spec_from_file_location("ingest_deltas", winui / "tools/ingest_contract.py")
                if contract_spec is None or contract_spec.loader is None:
                    raise RuntimeError("无法加载收卡导航精确增补合同")
                contract = importlib.util.module_from_spec(contract_spec)
                contract_spec.loader.exec_module(contract)
                data = contract.restore_additions(data, relative)
            if relative == SHELL_PATH:
                require(data.count(SHELL_BACKGROUND) == 1, "段 1t 根背景必须仅增加指定的一行")
                data = data.replace(SHELL_BACKGROUND, b"", 1)
            require(hashlib.sha256(data).hexdigest() == expected,
                    "段零保护文件被改动：" + relative)
            protected.append(relative)
    for required in ("src/MediaTools.WinUI/MainWindow.xaml", "src/MediaTools.WinUI/MainWindow.xaml.cs"):
        require(required in protected, "保护基线必须覆盖完整 MainWindow")
    require(bosskey.BOSSKEY_REPLACED.issubset(protected), "段零保护必须覆盖老板键页与 agent 的三个替换件")
    # 段 1t 的注入文件豁免需要同步修改段零范围负控；生产文件保护不减少。
    require(len(protected) >= 17, "段零保护文件缺项")
    # 整理页不再匹配占位件哈希，改为运行有独立负控的新功能合同。
    import importlib.util
    spec = importlib.util.spec_from_file_location("sorter_contract", winui / "tools/verify_sorter.py")
    if spec is None or spec.loader is None:
        raise RuntimeError("无法加载整理页合同")
    sorter = importlib.util.module_from_spec(spec)
    spec.loader.exec_module(sorter)
    sorter.inspect(winui)
    checks.append(f"段零 {len(protected)} 个文件继续保护：外壳及项目仅剥离固定增补后核对原哈希；整理/转换/老板键与 agent 另过段 2/4/5 合同，其余逐字节未改")
    return checks


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--baseline", default="278c1e4")
    args = parser.parse_args()
    now = datetime.now(ZoneInfo("Asia/Shanghai"))
    report = {"task_id": TASK, "at": now.isoformat(timespec="seconds"),
              "not_run": ["WinUI 与 XAML 编译", "Windows 路径 API 真运行", "亮暗/DPI/截图/导航 UIA Select()"]}
    try:
        report["checks"] = inspect()
        # 不复刻范围门禁，复用已经有负控的段零实现。
        import importlib.util
        spec = importlib.util.spec_from_file_location("s0", WINUI / "tools/verify_skeleton.py")
        if spec is None or spec.loader is None:
            raise RuntimeError("无法加载段零范围门禁")
        module = importlib.util.module_from_spec(spec)
        spec.loader.exec_module(module)
        module.verify_scope(args.baseline)
        report["checks"].append("相对 Git 基线的 winui 外受管/未跟踪文件门禁")
        report["result"] = "PASS_STATIC_ONLY"
        code = 0
    except (AssertionError, OSError, ET.ParseError, subprocess.CalledProcessError) as error:
        report.update(result="FAIL", error=str(error))
        code = 1
    output = WINUI / "evidence" / TASK / ("settings-static-" + now.strftime("%Y%m%d-%H%M%S-%f") + ".json")
    output.parent.mkdir(parents=True, exist_ok=True)
    output.write_text(json.dumps(report, indent=2, ensure_ascii=False) + "\n", encoding="utf-8")
    print(json.dumps(report, indent=2, ensure_ascii=False))
    print("证据：" + str(output.relative_to(ROOT)))
    return code


if __name__ == "__main__":
    sys.exit(main())
