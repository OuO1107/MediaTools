#!/usr/bin/env python3
"""段 2 整理页接线/安全边界静态合同；不是 WinUI 编译、截图或真实整理验收。"""

import hashlib
import importlib.util
import json
from datetime import datetime
from pathlib import Path
import re
import sys
import xml.etree.ElementTree as ET
from zoneinfo import ZoneInfo

WINUI = Path(__file__).resolve().parents[1]
ROOT = WINUI.parent
TASK = "tid-xc-winui-s2-1127"
P = "{http://schemas.microsoft.com/winfx/2006/xaml/presentation}"
X = "{http://schemas.microsoft.com/winfx/2006/xaml}"


def require(condition, message):
    if not condition:
        raise AssertionError(message)


def code_only(text):
    return re.sub(r"//[^\n]*|/\*.*?\*/", "", text, flags=re.S)


def method(source, name):
    match = re.search(r"\b(?:void|Task|CancellationTokenSource)\s+" + name + r"\s*\([^)]*\)\s*\{", source)
    require(match is not None, "缺少方法：" + name)
    start = match.end()
    depth = 1
    for index in range(start, len(source)):
        if source[index] == "{":
            depth += 1
        elif source[index] == "}":
            depth -= 1
            if depth == 0:
                return source[start:index]
    raise AssertionError("方法结构不完整：" + name)


def inspect(winui=WINUI):
    ui = winui / "src/MediaTools.WinUI"
    xaml = (ui / "Pages/SorterPage.xaml").read_text(encoding="utf-8-sig")
    page = ET.fromstring(xaml)
    code = code_only((ui / "Pages/SorterPage.xaml.cs").read_text(encoding="utf-8-sig"))
    support = code_only((ui / "Pages/SorterPageSupport.cs").read_text(encoding="utf-8-sig"))
    nodes = {n.attrib[X + "Name"]: n for n in page.iter() if X + "Name" in n.attrib}
    checks = []
    for name, kind in {
        "PickFolderButton": "Button", "StartButton": "Button", "CancelButton": "Button",
        "UndoButton": "Button", "RootPathText": "TextBlock", "OptionsText": "TextBlock",
        "StatusText": "TextBlock", "ResultText": "TextBlock", "CategoriesText": "TextBlock",
        "ManifestPathText": "TextBlock", "OperationProgress": "ProgressBar", "DetailsExpander": "Expander",
    }.items():
        require(name in nodes and nodes[name].tag == P + kind, "必须使用对应原生控件：" + name)
    for node in page.iter():
        require(node.tag.startswith((P, X)), "禁止第三方/自绘控件")
        require(node.tag not in {P + t for t in ("TextBox", "ComboBox", "NumberBox", "ToggleSwitch", "RadioButtons")},
                "本页不得新增选项编辑器")
        for event in ("Click", "DragOver", "Drop"):
            if event in node.attrib:
                require(re.search(r"\bvoid\s+" + re.escape(node.attrib[event]) + r"\s*\(", code), "XAML 事件未接方法")
        for name in ("Background", "Foreground", "BorderBrush"):
            value = node.attrib.get(name)
            require(value is None or value.startswith("{ThemeResource "), "禁止硬编码颜色")
        if node.tag == P + "Setter" and node.attrib.get("Property") in {"Background", "Foreground", "BorderBrush"}:
            require(node.attrib.get("Value", "").startswith("{ThemeResource "), "禁止卡片样式硬编码颜色")
        if node.tag == P + "Button":
            require(int(node.attrib.get("MinHeight", 0)) >= 40 and node.attrib.get("AutomationProperties.Name"),
                    "按钮缺少点击区域或无障碍名称")
    for name in ("RootPathText", "ManifestPathText"):
        require(nodes[name].attrib.get("TextWrapping") == "Wrap"
                and nodes[name].attrib.get("IsTextSelectionEnabled") == "True", "完整路径须可换行、可复制")
    for name in re.findall(r"\b(\w+)\.IsEnabled\s*=", code):
        if name in nodes:
            require(nodes[name].tag not in {P + t for t in ("Grid", "StackPanel", "Border", "Panel")},
                    "布局元素不支持 IsEnabled")
    require("在设置页改" in xaml and "当前阶段进度" in xaml, "缺少只读选项提示或阶段进度口径")
    checks.append("原生卡片/主题资源/事件/路径复制与辅助名称；没有设置编辑器（非视觉结论）")

    pick = method(code, "OnPickFolder")
    require("new FolderPicker(XamlRoot.ContentIslandEnvironment.AppWindowId)" in pick
            and "await picker.PickSingleFolderAsync()" in pick and "SelectRoot(folder.Path)" in pick,
            "FolderPicker 必须绑定本窗口并采用完整路径")
    drop = method(code, "OnPageDrop")
    drag = method(code, "OnPageDragOver")
    require(all(token in drop for token in ("args.Handled = true", "GetDeferral()", "deferral.Complete()",
                                            "GetStorageItemsAsync()", "items.Count != 1", "is not StorageFolder", "SelectRoot(folder.Path)")),
            "拖放必须接管事件、完成延迟并只接受一个文件夹")
    require("args.Handled = true" in drag and "DataPackageOperation.None" in drag and "!IsLocked" in drag,
            "忙时及非法拖放不得回落外壳成功探针")
    grid = page.find(P + "Grid")
    require(grid is not None and grid.attrib.get("AllowDrop") == "True"
            and grid.attrib.get("Drop") == "OnPageDrop" and grid.attrib.get("DragOver") == "OnPageDragOver", "页面未接管拖放")
    checks.append("本窗口 FolderPicker、单目录拖放、异步延迟收尾及内容区事件隔离")

    start = method(code, "OnStart")
    undo = method(code, "OnUndo")
    require("NavigationCacheMode = NavigationCacheMode.Required" in code
            and "IsBusy || _selecting || _confirming" in code, "必须缓存单一整理页并覆盖选择/确认/执行的互斥状态")
    for name in ("OnStart", "OnUndo", "OnPickFolder", "OnPageDrop"):
        require("if (IsLocked" in method(code, name), "操作入口缺少互斥守卫：" + name)
    require("SorterOptions options = _settings.CreateSorterOptions()" in start
            and "new SorterService()" in start and "await Task.Run(() =>" in start
            and "return sorter.Run(root, options, python, ffprobe," in start, "必须取快照并异步调用既有整理服务")
    require(start.index("await Task.Run(() =>") < start.index("ToolLocator.LocatePython") < start.index("sorter.Run("),
            "外部工具探测也必须在后台")
    require(all(token in code for token in ("feedback.ReportProgress", "feedback.Log", "_progressTimer.Stop()",
                                           "_feedback?.TakeProgress()", "progress.Percent", "Math.Clamp(progress.Percent, 0, 100)")),
            "必须使用真实服务进度并在结束后停止更新")
    require("OperationProgress.Value = 100" not in code, "禁止伪造完成百分比")
    for body in (start, undo):
        require("finally" in body and "EndOperation()" in body and "catch (Exception error)" in body,
                "异步任务必须可见报错且无条件恢复控件")
        require(re.search(r"finally\s*\{\s*EndOperation\(\);\s*\}", body),
                "结果展示或持久化异常不能跳过最终清理")
        require("() => cancellation.IsCancellationRequested" in body, "协作取消没有传入服务")
    require("_cancellation?.Cancel()" in method(code, "OnCancel"), "取消按钮未接协作取消")
    checks.append("任务快照、缓存单写者、后台工具/整理、真实阶段进度、协作取消与异常收尾")

    require("new ContentDialog" in undo and "XamlRoot = XamlRoot" in undo
            and "DefaultButton = ContentDialogButton.Close" in undo, "撤销必须原生确认且默认不执行")
    require("RequestedTheme = ActualTheme" in undo, "撤销确认必须绑定当前页面主题")
    require(all(token in undo for token in ("await dialog.ShowAsync() == ContentDialogResult.Primary",
                                            "if (!approved) return;", "new SortUndoService().Undo("))
            and undo.index("await dialog.ShowAsync() == ContentDialogResult.Primary")
            < undo.index("if (!approved) return;") < undo.index("new SortUndoService().Undo("), "确认前不得调用撤销服务")
    require("await Task.Run(() => new SortUndoService().Undo(" in undo and "result.RestoredCount" in undo
            and "result.Success" in undo and "result.Message" in undo, "撤销必须异步接真实返回值")
    require("逐文件失败数未提供" in support and "失败/停止批次 1" in support, "不得编造撤销逐文件失败计数")
    require("_manifestUndone = true" in undo, "已撤销清单不能继续作为可撤销索引")
    checks.append("ContentDialog 主按钮确认后才调撤销服务；实际恢复数、批次成败与已撤销索引处理")

    persist = method(code, "PersistRecentPaths")
    require("var candidate = _settings.Snapshot" in persist and "_settings.Save(candidate)" in persist,
            "回写必须基于最新设置快照")
    assigned = set(re.findall(r"candidate\.Sorter\.(\w+)\s*=(?!=)", code))
    require(assigned == {"LastRoot", "LastManifestPath"}, "整理页只能回写 LastRoot/LastManifestPath")
    require("candidate.Sorter.LastManifestPath = _manifestUndone ? string.Empty : _manifestPath" in persist,
            "已撤销清单必须清除持久化可撤销索引")
    require("sorter.LastManifestPath" in start.split("finally", 1)[-1]
            and "RememberManifest(sorter.LastManifestPath)" in start, "异常后也必须保留本次服务清单")
    require("ShowPageError" in persist and "error.Message" in persist, "持久化失败不得静默")
    require("result.Files" in start and "DescribeCategories" in start and "result.ReportPath" in start
            and "result.Review" in support and "result.Message" in support, "结果必须展示服务数据、分类、人工确认、报告及失败原因")
    checks.append("最新快照仅回写两条最近路径；失败清单回收、真实统计、日志与设置错误可见")

    production = code + support
    require(not re.search(r"\b(?:File|Directory|FileStream|StreamWriter)\s*[.(]", production), "页面不得直接操作文件")
    for forbidden in ("AppPaths.", "SettingsStore.Load", "Process.Start", ".Preview(", ".Scan(",
                      "System.Windows.", "System.Windows.Forms", "FindLatestManifest("):
        require(forbidden not in production, "越界调用或未批准功能：" + forbidden)
    require("LineLimit" in support and "lock (_gate)" in support and "_firstProblem" in support,
            "后台反馈必须有界、线程安全并保留异常提示")
    checks.append("没有页面文件搬运/删除/扫描/预演或旧设置入口；后台反馈有界且保留首条异常")
    return checks


def audit_boundary():
    before = json.loads((WINUI / "evidence" / TASK / "before.json").read_text())
    changed = []
    for rel, expected in before["winui"].items():
        path = WINUI / rel
        require(path.is_file(), "原有文件丢失：" + rel)
        if hashlib.sha256(path.read_bytes()).hexdigest() != expected:
            changed.append(rel)
    # 保留段 2 原基线；后续段只并入明确改件集合，各段原有只读保护不撤销。
    delta_spec = importlib.util.spec_from_file_location("ingest_deltas", WINUI / "tools/ingest_contract.py")
    if delta_spec is None or delta_spec.loader is None:
        raise RuntimeError("无法加载段 3 范围合同")
    delta = importlib.util.module_from_spec(delta_spec)
    delta_spec.loader.exec_module(delta)
    timeline_spec = importlib.util.spec_from_file_location("timeline_deltas", WINUI / "tools/timeline_contract.py")
    if timeline_spec is None or timeline_spec.loader is None:
        raise RuntimeError("无法加载段 4 增补范围")
    timeline = importlib.util.module_from_spec(timeline_spec)
    timeline_spec.loader.exec_module(timeline)
    bosskey_spec = importlib.util.spec_from_file_location("bosskey_deltas", WINUI / "tools/bosskey_contract.py")
    if bosskey_spec is None or bosskey_spec.loader is None:
        raise RuntimeError("无法加载段 5 增补范围")
    bosskey = importlib.util.module_from_spec(bosskey_spec)
    bosskey_spec.loader.exec_module(bosskey)
    require(set(before["planned_changes"]).issubset(changed)
            and set(changed).issubset(set(before["planned_changes"]) | delta.S3_CHANGED | timeline.S4_CHANGED | bosskey.S5_CHANGED),
            "现有文件改动超出段 2/3/4/5 计划目标：" + str(changed))
    for rel, expected in before["outside"].items():
        path = ROOT / rel
        require(path.is_file() and hashlib.sha256(path.read_bytes()).hexdigest() == expected, "只读文件被改动：" + rel)
    spec = importlib.util.spec_from_file_location("sorter_scope", WINUI / "tools/verify_skeleton.py")
    if spec is None or spec.loader is None:
        raise RuntimeError("无法加载范围检查")
    scope = importlib.util.module_from_spec(spec)
    spec.loader.exec_module(scope)
    scope.verify_scope("278c1e4")
    return {"changed_existing_files": changed, "outside_unchanged": len(before["outside"]),
            "unchanged_existing_winui": len(before["winui"]) - len(changed)}


def main():
    now = datetime.now(ZoneInfo("Asia/Shanghai"))
    report = {"task_id": TASK, "at": now.isoformat(timespec="seconds"),
              "not_run": ["WinUI/XAML 构建", "真实整理/撤销", "Windows 界面/主题/DPI/拖放截图"]}
    try:
        report["checks"] = inspect()
        report["boundary"] = audit_boundary()
        report["result"] = "PASS_STATIC_ONLY"
        code = 0
    except (AssertionError, OSError, RuntimeError, ET.ParseError) as error:
        report.update(result="FAIL", error=str(error))
        code = 1
    evidence = WINUI / "evidence" / TASK
    evidence.mkdir(parents=True, exist_ok=True)
    target = evidence / ("static-" + now.strftime("%Y%m%d-%H%M%S-%f") + ".json")
    target.write_text(json.dumps(report, ensure_ascii=False, indent=2) + "\n", encoding="utf-8")
    print(json.dumps(report, ensure_ascii=False, indent=2))
    print("证据：" + str(target.relative_to(ROOT)))
    return code


if __name__ == "__main__":
    sys.exit(main())
