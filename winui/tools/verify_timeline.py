#!/usr/bin/env python3
"""段 4 静态合同及逐件边界；不是 WinUI 构建、真实转换或截图验收。"""

from datetime import datetime
import hashlib
import importlib.util
import json
from pathlib import Path
import re
import sys
import xml.etree.ElementTree as ET
from zoneinfo import ZoneInfo

WINUI = Path(__file__).resolve().parents[1]
ROOT = WINUI.parent
TASK = "tid-xc-winui-s4-1127"
P = "{http://schemas.microsoft.com/winfx/2006/xaml/presentation}"
X = "{http://schemas.microsoft.com/winfx/2006/xaml}"
NEW_FILES = {
    "TIMELINE-S4.md", "src/MediaTools.WinUI/Pages/TimelinePageSupport.cs",
    "tests/TimelinePageSupportSelfTest.cs", "tools/timeline_contract.py", "tools/verify_timeline.py",
    "tools/test_verify_timeline.py", "tools/run_timeline_checks.py", "tools/verify_timeline_all.py",
}


def load(path: Path, name: str):
    spec = importlib.util.spec_from_file_location(name, path)
    if spec is None or spec.loader is None:
        raise RuntimeError("无法加载验证模块：" + str(path))
    module = importlib.util.module_from_spec(spec)
    spec.loader.exec_module(module)
    return module


def require(condition, message: str):
    if not condition:
        raise AssertionError(message)


def digest(path: Path) -> str:
    return hashlib.sha256(path.read_bytes()).hexdigest()


def method(source: str, name: str) -> str:
    # 只取声明，不把调用或注释误当入口；这是合同检查器，不是 C# 语义分析器。
    declaration = re.search(r"\b(?:public|private|protected)\s+(?:override\s+|async\s+|static\s+)*"
                            r"[^;{}=\n]*\b" + name + r"\s*\([^)]*\)\s*\{", source)
    require(declaration is not None, "缺少方法：" + name)
    assert declaration is not None
    depth = 1
    for index in range(declaration.end(), len(source)):
        if source[index] == "{":
            depth += 1
        elif source[index] == "}":
            depth -= 1
            if depth == 0:
                return source[declaration.end():index]
    raise AssertionError("方法结构不完整：" + name)


def inspect(winui: Path = WINUI) -> list[str]:
    ui = winui / "src/MediaTools.WinUI"
    xaml = (ui / "Pages/TimelinePage.xaml").read_text()
    tree = ET.fromstring(xaml)
    page = (ui / "Pages/TimelinePage.xaml.cs").read_text()
    code = re.sub(r"//[^\n]*|/\*.*?\*/", "", page, flags=re.S)
    support = (ui / "Pages/TimelinePageSupport.cs").read_text()
    nodes = {n.attrib[X + "Name"]: n for n in tree.iter() if X + "Name" in n.attrib}
    checks = []
    require(tree.attrib.get(X + "Class") == "MediaTools.WinUI.Pages.TimelinePage"
            and any(n.tag == P + "TextBlock" and n.attrib.get("Text") == "时间线转换" for n in tree.iter()), "转换页标题或类型错误")
    for name, kind in {
        "RootPathBox": "TextBox", "OutputPathBox": "TextBox", "DraftList": "ListView",
        "TimecodeBox": "ComboBox", "OpenAfterBox": "CheckBox", "ConvertButton": "Button",
        "CancelButton": "Button", "OpenOutputButton": "Button", "OperationProgress": "ProgressBar",
        "CurrentItemText": "TextBlock", "ResultText": "TextBlock", "ResultFeedback": "InfoBar",
    }.items():
        require(name in nodes and nodes[name].tag == P + kind, "缺少原生控件：" + name)
    for node in tree.iter():
        require(node.tag.startswith((P, X)) and node.tag != P + "TreeView", "必须原生控件与单层列表，不能声称旧页有树")
        for event in ("Click", "SelectionChanged", "TextChanged", "DragOver", "Drop"):
            if event in node.attrib:
                method(code, node.attrib[event])
        for color in ("Background", "Foreground", "BorderBrush"):
            require(color not in node.attrib or node.attrib[color].startswith("{ThemeResource "), "颜色必须使用官方主题资源")
        if node.tag == P + "Setter" and node.attrib.get("Property") in ("Background", "Foreground", "BorderBrush"):
            require(node.attrib["Value"].startswith("{ThemeResource "), "容器必须使用主题资源")
        if node.tag == P + "Button":
            require(int(node.attrib.get("MinHeight", "0")) >= 40 and bool(node.attrib.get("Content")), "按钮需要可读名称和点击区")
    require(nodes["DraftList"].attrib.get("DisplayMemberPath") == "DisplayTitle"
            and nodes["DraftList"].attrib.get("SelectionMode") == "Single", "必须单层单选 DisplayTitle 列表")
    require(nodes["TimecodeBox"].attrib.get("SelectedIndex") == "0"
            and [n.attrib.get("Content") for n in nodes["TimecodeBox"]] == ["音频丢帧（59.94 DF）", "音频补偿（NDF）"], "初始时码固定首项与 DF/NDF 选项")
    require(nodes["OutputPathBox"].attrib.get("IsReadOnly", "False") == "False"
            and nodes["OutputPathBox"].attrib.get("TextWrapping") == "Wrap", "输出路径必须可编辑并换行")
    for name in ("SelectedDraftText", "OutputPreviewText", "ResultOutputText", "ResultText", "CurrentItemText"):
        require(nodes[name].attrib.get("TextWrapping") == "Wrap"
                and nodes[name].attrib.get("IsTextSelectionEnabled") == "True", "完整路径与结果必须换行可复制")
    checks.append("原生主题、单层 DisplayTitle、首项 DF/NDF、可编辑输出与完整路径")

    drop = method(code, "OnPageDrop")
    require("items.Count != 1" in drop and "StorageFolder" in drop and "StorageFile" in drop
            and '"draft_content.json"' in drop and "args.Handled = true" in drop
            and "GetDeferral()" in drop and "deferral.Complete();" in drop, "拖放必须只接单个目录或草稿并完整结束 deferral")
    require("await DiscoverAsync(path);" in drop and ".Convert(" not in drop, "拖放只发现不得自动转换")
    scan = method(code, "DiscoverAsync")
    require("if (IsLocked) return;" in scan and "_scanning = true" in scan and "await Task.Run" in scan
            and scan.index("_scanning = true") < scan.index("await Task.Run")
            and "new DraftDiscoveryService().Scan(full)" in scan and "TimelinePageSupport.Flatten(projects)" in scan
            and "finally" in scan and "_scanning = false" in scan, "发现必须后台执行并在异常后解锁")
    require(code.count("new ResolveConversionService().Convert(") == 1, "转换服务只能在显式开始入口调用一次")
    for entry in ("TimelinePage", "OnNavigatedTo", "OnPageDrop", "DiscoverAsync", "OnDraftSelectionChanged"):
        body = method(code, entry)
        require(".Convert(" not in body and "OnConvert(" not in body, "不能自动转换：" + entry)
    require("NavigationCacheMode = NavigationCacheMode.Required" in code
            and "_progressTimer.Stop();" in method(code, "OnNavigatedFrom")
            and "if (IsBusy) _progressTimer.Start();" in method(code, "OnNavigatedTo"), "切页必须缓存单一任务与限频反馈")
    checks.append("发现后台化、拖放只发现、明确入口、切页缓存与异步互斥")

    convert = method(code, "OnConvert")
    controls = method(code, "UpdateControls")
    require("ConvertButton.IsEnabled = !IsLocked && DraftList.SelectedItem is DraftEntry;" in controls
            and "python" not in controls.lower(), "缺 Python 不能禁用按钮冒充修复")
    require("TimelinePageSupport.CreateOptions(" in convert and "OutputPathBox.Text" in convert
            and "TimecodeBox.SelectedIndex" in convert and "OpenAfterBox.IsChecked == true" in convert, "业务参数必须启动时快照")
    require("TimelinePageSupport.NormalizeOutputForService(output)" in convert, "输出路径适配必须用于旧服务参数")
    require(all(token in convert for token in ("_cancellation = cancellation;", "await Task.Run", "ToolLocator.LocatePython", "new ResolveConversionService().Convert("))
            and convert.index("_cancellation = cancellation;") < convert.index("await Task.Run")
            and convert.index("await Task.Run") < convert.index("ToolLocator.LocatePython") < convert.index("new ResolveConversionService().Convert("), "转换和工具探测必须后台异步")
    require("feedback.ReportProgress, feedback.Log, () =>" in convert
            and "cancellation.IsCancellationRequested" in convert and "Interlocked.Exchange(ref cancellationObserved, 1)" in convert
            and "_cancellation?.Cancel();" in method(code, "OnCancel")
            and nodes["CancelButton"].attrib.get("Click") == "OnCancel", "可见合作取消必须传到服务回调")
    require("catch (OperationCanceledException)" in convert and "catch (Exception error)" in convert
            and "finally" in convert and "cancellation.Dispose();" in convert and "_cancellation = null;" in convert, "取消/异常必须显示并 finally 解锁")
    tick = method(code, "OnProgressTick")
    require("TimeSpan.FromMilliseconds(120)" in code and "_feedback.TakeProgress()" in tick
            and "Math.Clamp(progress.Percent, 0, 100)" in tick and "CurrentItemText.Text" in convert
            and "lock (_gate)" in support and "LineLimit = 80" in support, "进度当前项必须真实回调且反馈有界线程安全")
    checks.append("工具与转换后台化、启动快照、Python 拒绝交服务、可见合作取消与进度")

    require("TimelinePageSupport.DescribeResult(result," in convert and "InfoBarSeverity.Error" in convert
            and "InfoBarSeverity.Warning" in convert and "DetailsExpander.IsExpanded = !result.Success || needsAttention" in convert
            and "可能已有部分输出" in support and "未提供完整产物计数" in support
            and "未确认所有子进程已退出" in support and "取消请求晚于服务完成" in support, "失败取消和部分输出不得报成功或编造计数")
    require("if (result.Success && !cancellation.IsCancellationRequested && options.OpenOutputAfterConvert)" in convert
            and "await OpenDirectoryAsync(output);" in convert, "自动打开只允许成功且未取消")
    opened = method(code, "OpenDirectoryAsync")
    require('new ProcessStartInfo("explorer.exe")' in opened and "start.ArgumentList.Add(path)" in opened
            and "Process.Start(start)" in opened and "Directory.Exists(path)" in opened
            and "ShowPageError(" in opened and "await OpenDirectoryAsync(_resultOutput)" in method(code, "OnOpenOutput"), "打开按钮必须使用本次结果路径并报告失败")
    for forbidden in ("ShowToast", "File.Delete", "File.Copy", "Directory.Delete", "Download", "pip install", "DispatcherQueue.TryEnqueue"):
        require(forbidden not in code, "页面越界或淹没调度：" + forbidden)
    require(all(text in xaml for text in ("videoeditor.dll", "版本不匹配", "不会下载或安装", "ffprobe", "最大扫描深度 4")), "必须说明旧服务与剪映工具边界")
    checks.append("失败/取消/部分产物明确、真实 Explorer 与晚取消保护、无隐式依赖安装")

    project = winui / "src/MediaTools.Services/MediaTools.Services.csproj"
    service = ET.parse(project)
    for filename in ("DraftDiscoveryService.cs", "ResolveConversionService.cs", "ResolveModels.cs"):
        require(len([n for n in service.findall("./ItemGroup/Compile")
                     if n.attrib.get("Link") == "Resolve\\" + filename
                     and n.attrib.get("Include") == "..\\..\\..\\src\\MediaTools.Modules\\Resolve\\" + filename]) == 1,
                "必须直接白名单链接原服务及模型：" + filename)
    for filename in ("jianying_resolve_pipeline.py", "jianying_to_resolve.py"):
        require(len([n for n in service.findall("./ItemGroup/Content")
                     if n.attrib.get("Link") == "scripts\\" + filename
                     and n.attrib.get("CopyToOutputDirectory") == "PreserveNewest"
                     and n.attrib.get("CopyToPublishDirectory") == "PreserveNewest"]) == 1, "转换同目录脚本必须显式分发：" + filename)
    checks.append("三份旧服务/模型白名单源码链接与两份转换脚本分发")
    return checks


def audit_boundary() -> dict:
    before = json.loads((WINUI / "evidence" / TASK / "before.json").read_text())
    contract = load(WINUI / "tools/timeline_contract.py", "s4_delta")
    bosskey = load(WINUI / "tools/bosskey_contract.py", "s5_delta")
    changed = []
    protected = 0
    for relative, expected in before["winui_hashes"].items():
        if ".tools" in Path(relative).parts:
            continue  # SDK 缓存不是生产源码；实际引用文件另行封存哈希。
        path = ROOT / relative
        require(path.is_file(), "原件丢失：" + relative)
        protected += 1
        if digest(path) != expected:
            changed.append(str(Path(relative).relative_to("winui")))
    require(contract.S4_CHANGED.issubset(changed)
            and set(changed).issubset(contract.S4_CHANGED | bosskey.S5_CHANGED),
            "段 4 原八件必须保留且仅增加段 5 授权件：" + str(changed))
    backup = WINUI / "backups" / TASK
    checksums = json.loads((backup / "SHA256.json").read_text())
    # 原始清单还含只备份未改的准备件；保留证据，下面仍逐件核对全部原始哈希。
    require(contract.S4_CHANGED <= set(checksums), "逐件备份必须覆盖所有改件")
    for relative, expected in checksums.items():
        require(digest(backup / relative) == expected
                and before["winui_hashes"]["winui/" + relative] == expected, "备份校验不符：" + relative)
    restored = contract.restore_services((WINUI / contract.SERVICES_PATH).read_bytes())
    require(hashlib.sha256(restored).hexdigest() == checksums[contract.SERVICES_PATH], "服务项目超出精确链接增补")
    for relative, expected in before["old_tree_hashes"].items():
        require((ROOT / relative).is_file() and digest(ROOT / relative) == expected, "旧树只读件被改动：" + relative)
    current = {p.relative_to(WINUI).as_posix() for p in WINUI.rglob("*")
               if p.is_file() and not {".tools", "backups", "evidence", "artifacts", "__pycache__", "bin", "obj"}.intersection(p.relative_to(WINUI).parts)}
    old = {str(Path(p).relative_to("winui")) for p in before["winui_hashes"] if ".tools" not in Path(p).parts}
    require(current - old == NEW_FILES | bosskey.NEW_FILES, "段 4/5 新增文件必须匹配固定清单：" + str(current - old))
    scope = load(WINUI / "tools/verify_skeleton.py", "s4_scope")
    scope.verify_scope(before["git_head"])
    return {"changed_existing": sorted(changed), "new_files": sorted(current - old),
            "backups_verified": len(checksums), "old_tree_unchanged": len(before["old_tree_hashes"]),
            "protected_existing_winui": protected, "session_side_effect_ignored": ".deja/live_rules.jsonl"}


def main() -> int:
    stamp = datetime.now(ZoneInfo("Asia/Shanghai")).strftime("%Y%m%d-%H%M%S-%f")
    report = {"task_id": TASK, "at": stamp,
              "not_run": ["MSBuild/WinUI/XAML 构建", "剪映真实转换/取消", "Windows界面/Explorer/截图"]}
    try:
        report.update(checks=inspect(), boundary=audit_boundary(), result="PASS_STATIC_ONLY")
        code = 0
    except (AssertionError, OSError, RuntimeError, ET.ParseError) as error:
        report.update(result="FAIL", error=str(error))
        code = 1
    target = WINUI / "evidence" / TASK / ("static-" + stamp + ".json")
    target.parent.mkdir(parents=True, exist_ok=True)
    target.write_text(json.dumps(report, ensure_ascii=False, indent=2) + "\n")
    print(json.dumps(report, ensure_ascii=False, indent=2))
    print("证据：" + str(target.relative_to(ROOT)))
    return code


if __name__ == "__main__":
    sys.exit(main())
