#!/usr/bin/env python3
"""段 3 静态业务合同与范围核验；不冒充 C#/XAML 编译、真卡拷贝或视觉验收。"""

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
TASK = "tid-xc-winui-s3-1127"
P = "{http://schemas.microsoft.com/winfx/2006/xaml/presentation}"
X = "{http://schemas.microsoft.com/winfx/2006/xaml}"


def load(path, name):
    spec = importlib.util.spec_from_file_location(name, path)
    if spec is None or spec.loader is None:
        raise RuntimeError("无法加载合同：" + str(path))
    module = importlib.util.module_from_spec(spec)
    spec.loader.exec_module(module)
    return module


def require(condition, message):
    if not condition:
        raise AssertionError(message)


def method(source, name):
    match = re.search(r"\b" + name + r"\s*\([^)]*\)\s*(\{|=>)", source)
    require(match is not None, "缺少方法：" + name)
    assert match is not None
    start = match.end()
    if match.group(1) == "=>":
        return source[start:source.index(";", start)]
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
    xaml = (ui / "Pages/IngestPage.xaml").read_text()
    tree = ET.fromstring(xaml)
    page = (ui / "Pages/IngestPage.xaml.cs").read_text()
    service = (ui / "Ingest/CardIngestService.cs").read_text()
    sorter = (ui / "Pages/SorterPage.xaml.cs").read_text()
    shell = (ui / "MainWindow.xaml.cs").read_text()
    nodes = {node.attrib[X + "Name"]: node for node in tree.iter() if X + "Name" in node.attrib}
    checks = []
    for name, kind in {"DriveSelector": "ComboBox", "StartButton": "Button", "CancelButton": "Button",
                       "OpenFolderButton": "Button", "GoSorterButton": "Button", "ResultsList": "ListView",
                       "DestinationText": "TextBlock", "ManifestText": "TextBlock",
                       "OperationProgress": "ProgressBar", "ResultDirectorySelector": "ComboBox"}.items():
        require(name in nodes and nodes[name].tag == P + kind, "必须对应原生控件：" + name)
    for node in tree.iter():
        require(node.tag.startswith((P, X)), "禁止自绘或第三方控件")
        for event in ("Click", "SelectionChanged"):
            if event in node.attrib:
                require("void " + node.attrib[event] + "(" in page, "XAML 事件未接方法")
        for key in ("Background", "Foreground", "BorderBrush"):
            require(key not in node.attrib or node.attrib[key].startswith("{ThemeResource "), "必须使用主题资源颜色")
        if node.tag == P + "Setter" and node.attrib.get("Property") in ("Background", "Foreground", "BorderBrush"):
            require(node.attrib["Value"].startswith("{ThemeResource "), "卡片必须使用主题资源")
        if node.tag == P + "Button":
            require(int(node.attrib.get("MinHeight", "0")) >= 40 and node.attrib.get("AutomationProperties.Name"), "按钮需最小点击区与辅助名称")
    require(nodes["StartButton"].attrib.get("Content") == "开始收卡"
            and int(nodes["StartButton"].attrib.get("MinHeight", "0")) >= 56
            and nodes["StartButton"].attrib.get("Style") == "{StaticResource AccentButtonStyle}", "开始收卡必须是显眼大按钮")
    require(nodes["OpenFolderButton"].attrib.get("Content") == "打开文件夹"
            and nodes["GoSorterButton"].attrib.get("Content") == "去整理", "完成两钮固定文案")
    require(any(n.tag == P + "StackPanel" and n.attrib.get("Orientation") == "Horizontal"
                and nodes["OpenFolderButton"] in list(n) and nodes["GoSorterButton"] in list(n) for n in tree.iter()), "完成两钮必须并排")
    for name in ("DestinationText", "ManifestText"):
        require(nodes[name].attrib.get("TextWrapping") == "Wrap" and nodes[name].attrib.get("IsTextSelectionEnabled") == "True", "完整路径应换行可复制")
    require("SystemFillColorCriticalBrush" in xaml and 'Content="重拷"' in xaml
            and 'Click="OnRetry"' in xaml and "FailureVisibility" in xaml, "逐项失败应标红并可重拷")
    checks.append("原生分区、主题资源、大主按钮、并排完成两钮、复制路径与失败红字重拷")

    metadata = method(service, "GetRemovableDrives")
    require(all(token in metadata for token in ("DriveInfo.GetDrives()", "DriveType.Removable", "drive.IsReady", "drive.Name", "drive.VolumeLabel")), "盘符只查可移动盘元数据")
    require(not re.search(r"\b(?:File|Directory|FileStream)\b|Enumerate|GetFiles|GetDirectories", metadata), "盘元数据查询不得枚举或读取卡内文件")
    for name in ("IngestPage", "OnNavigatedTo", "RefreshDrivesAsync", "OnTick", "OnDriveChanged"):
        body = method(page, name)
        require(".StartAsync(" not in body and ".RetryAsync(" not in body and "Enumerate" not in body, "插卡或页面加载不能自动扫描：" + name)
    require("await Task.Run(CardIngestService.GetRemovableDrives)" in page and "cards.FirstOrDefault()" in page, "元数据查询需后台执行并默认第一个")
    require(page.count("await _service.StartAsync(") == 1 and "await _service.StartAsync(" in method(page, "OnStart"), "显式开始按钮才可调用枚举拷贝入口")
    require("NavigationCacheMode = NavigationCacheMode.Required" in page
            and "if (IsBusy" in method(page, "OnStart") and "if (IsBusy" in method(page, "OnRetry"), "缓存单一写者并阻止并发开始重拷")
    checks.append("只读盘符元数据、禁止自动扫描、默认盘选择、后台执行与缓存互斥")

    require('@"[PRIVATE_MEDIA_PATH]"' in service and 'now.ToString("yyMM",' in service
            and 'now.ToString("yyMMdd",' in service, "目的地必须固定根＋YYMM/YYMMDD，无年份层")
    require("destination != _preview" in method(page, "OnStart") and "ShowPreview();" in method(page, "OnStart"), "跨零点预览变化必须先显示再确认")
    require("string directory = PrepareDirectory(session);" in method(service, "CopyOneAsync"), "每个实际文件拷贝时重算当天目录")
    require("目的地根目录不可用" in service and "不会改存其他位置" in service
            and "Directory.Exists(_destinationRoot)" in method(service, "ValidateRoots"), "根目录不可用必须明确失败，不回落")
    require("Directory.EnumerateFileSystemEntries(directory)" in service and "Path.GetRelativePath(session.SourceRoot, path)" in service
            and "FileAttributes.ReparsePoint" in service and "EnsureNoLinks(file.Source)" in service, "递归全量并保留相对路径，禁止跟随重解析点")
    require(not re.search(r"GetExtension|\.mp4\"|\.jpg\"|SearchPattern|IgnoreInaccessible", service), "不能按扩展名过滤或静默略过不可读项")
    require("Path.EndsInDirectorySeparator(normalized)" in service and "IsWithin(_destinationRoot, source)" in service, "禁止同根相互包含与盘根分隔符绕过")
    checks.append("当天逐文件目录、跨日预览复核、根缺失明确失败、递归全量与安全相对路径")

    copy = method(service, "CopyOneAsync")
    require("new FileStream(file.Source, FileMode.Open, FileAccess.Read," in copy and "FileShare.Read" in copy, "源卡只能只读打开且拒绝并发写")
    require("FileMode.CreateNew" in copy and "File.Exists(destination) || Directory.Exists(destination)" in copy
            and "File.Move(temporary, destination, overwrite: false)" in copy, "既有目标及迟到冲突必须不覆盖")
    require(all(token in copy for token in ("IncrementalHash.CreateHash(HashAlgorithmName.SHA256)", "sourceHash.AppendData",
                                          "SHA256.HashDataAsync(check, cancellation)", "file.SourceSize != file.DestinationSize",
                                          "file.SourceSha256 != file.DestinationSha256", "output.Flush(flushToDisk: true)")), "必须真实复制并核对文件大小＋SHA256再发布")
    require(copy.index("file.SourceSha256 != file.DestinationSha256") < copy.index("File.Move(temporary, destination"), "校验必须在正式发布之前")
    require("source.ReadAsync(buffer.AsMemory(), cancellation)" in copy
            and "output.WriteAsync(buffer.AsMemory(0, count), cancellation)" in copy
            and "_cancellation?.Cancel()" in page, "异步读写与取消令牌必须贯通")
    require("Task.Run(async () =>" in service and "_progress.Report" in page
            and "progress.Index" in page and "progress.Total" in page and "progress.RelativePath" in page
            and "lock (_gate)" in service, "后台拷贝、真实逐文件有界进度")
    require(re.findall(r"File\.Delete\(([^)]+)\)", service) == ["temporary", "temporary"]
            and "Directory.Delete" not in service and "overwrite: true" not in service, "只能删除自己未发布临时文件，不删源或既有目标")
    require("if (ownsTemporary)" in copy and "临时文件清理失败" in copy, "临时清理必须核验所有权并报告失败")
    require(copy.count("EnsureSourceIdentity(session);") >= 3
            and "ReadWindowsVolumeIdentity" in service and "GetVolumeInformationW" in service
            and "GetVolumeNameForVolumeMountPointW" in service and "SourceCardChangedException" in copy
            and "session.SourceVolumeIdentity" in service, "源卡必须锁卷身份并逐文件复核，换卡须中止批次")
    require("session.EnumerationComplete = Scan(session," in service and "private static bool Scan(" in service,
            "枚举异常不能伪报完整文件总数")
    checks.append("源卡只读、独占临时文件、大小与SHA256校验、不覆盖发布、取消与真实进度")

    require("session.Files.Contains(file) || !file.CanRetry" in service and "await _service.RetryAsync(_session, row.File" in page, "只允许逐项重拷本批失败项")
    save = method(service, "SaveManifestsAsync")
    require("foreach (string directory in session.Directories)" in save
            and "JsonSerializer.SerializeAsync" in save and "FileMode.CreateNew" in save
            and "PreviousManifests = previous" in save and "ManifestError" in save
            and "file.Source, file.RelativePath, file.Destination" in save, "每轮每个日期夹应有新清单、源目标与逐文件结果，保存错误必须可见")
    require("await SaveManifestsAsync(session)" in service.split("finally", 1)[-1]
            and "session.EnumerationComplete" in page and "session.ManifestError" in page, "取消／异常仍保存清单，枚举或清单不完整明确报告")
    require("await Launcher.LaunchFolderAsync(folder)" in method(page, "OnOpenFolder")
            and "StorageFolder.GetFolderFromPathAsync(directory)" in page, "打开文件夹须实际调用系统并检查返回")
    require("Frame.Navigate(typeof(SorterPage), directory)" in method(page, "OnGoSorter")
            and "_session?.AllVerified != true" in method(page, "OnGoSorter"), "完成按钮应传入实际目录，未完成不能去整理")
    handoff = method(sorter, "OnNavigatedTo")
    require("args.Parameter is string ingestRoot" in handoff and "if (IsLocked)" in handoff
            and "else SelectRoot(ingestRoot)" in handoff and "_root = path;" in method(sorter, "SelectRoot"), "去整理必须改变当前目标，不仅保存设置；忙时拒绝")
    require('Navigated="OnContentNavigated"' in (ui / "MainWindow.xaml").read_text()
            and "Navigation.SelectedItem = item" in method(shell, "OnContentNavigated")
            and "_syncingNavigation || ContentFrame is null" in shell, "直接跳转应同步导航项且防止重入丢参数")
    require(not re.search(r"\b(?:File|Directory)\.\w+\s*\(|\bnew\s+FileStream\s*\(", page), "页面不得直接枚举或搬运文件")
    checks.append("逐项重拷、新版本落盘清单、取消错误可见、Explorer与缓存整理页真实目标接入")
    return checks


def audit_boundary():
    before = json.loads((WINUI / "evidence" / TASK / "before.json").read_text())
    contract = load(WINUI / "tools/ingest_contract.py", "s3_deltas")
    require(set(before["planned_changes"]) == contract.S3_CHANGED, "本单改件清单必须固定八个")
    changed = []
    for relative, expected in before["winui"].items():
        path = WINUI / relative
        require(path.is_file(), "原件丢失：" + relative)
        if hashlib.sha256(path.read_bytes()).hexdigest() != expected:
            changed.append(relative)
    timeline = load(WINUI / "tools/timeline_contract.py", "s4_deltas")
    bosskey = load(WINUI / "tools/bosskey_contract.py", "s5_deltas")
    require(contract.S3_CHANGED.issubset(changed)
            and set(changed).issubset(contract.S3_CHANGED | timeline.S4_CHANGED | bosskey.S5_CHANGED),
            "现有文件改动必须保留段 3 八件且仅增加段 4/5 授权件：" + str(changed))
    for relative in ("src/MediaTools.WinUI/MainWindow.xaml", "src/MediaTools.WinUI/MainWindow.xaml.cs",
                     "src/MediaTools.WinUI/Pages/SorterPage.xaml.cs"):
        # 先剥本段之后的固定集成块，再验证段 3 导航／目标接入与段 2 原文。
        restored = bosskey.restore_additions((WINUI / relative).read_bytes(), relative)
        restored = contract.restore_additions(restored, relative)
        require(hashlib.sha256(restored).hexdigest() == before["winui"][relative], "超出精确导航／目标接入增补：" + relative)
    for relative, expected in before["outside"].items():
        path = ROOT / relative
        require(path.is_file() and hashlib.sha256(path.read_bytes()).hexdigest() == expected, "旧树只读边界被改动：" + relative)
    for relative, expected in before["backups"].items():
        path = WINUI / "backups" / TASK / relative
        require(hashlib.sha256(path.read_bytes()).hexdigest() == expected, "备份校验不匹配：" + relative)
    load(WINUI / "tools/verify_skeleton.py", "s3_scope").verify_scope("278c1e4")
    return {"changed_existing": changed, "old_tree_unchanged": len(before["outside"]),
            "existing_src_tools_unchanged": len(before["winui"]) - len(changed), "backups_verified": len(before["backups"])}


def main():
    stamp = datetime.now(ZoneInfo("Asia/Shanghai")).strftime("%Y%m%d-%H%M%S-%f")
    report = {"task_id": TASK, "at": stamp, "not_run": ["WinUI/XAML 构建", "Windows 真卡拷贝", "截图／DPI／主题视觉验收"]}
    try:
        report["checks"] = inspect()
        report["boundary"] = audit_boundary()
        report["result"] = "PASS_STATIC_ONLY"
        code = 0
    except (AssertionError, OSError, RuntimeError, ET.ParseError) as error:
        report.update(result="FAIL", error=str(error))
        code = 1
    target = WINUI / "evidence" / TASK / ("static-" + stamp + ".json")
    target.parent.mkdir(parents=True, exist_ok=True)
    target.write_text(json.dumps(report, ensure_ascii=False, indent=2) + "\n", encoding="utf-8")
    print(json.dumps(report, ensure_ascii=False, indent=2))
    print("证据：" + str(target.relative_to(ROOT)))
    return code


if __name__ == "__main__":
    sys.exit(main())
