import datetime
import hashlib
import json
import pathlib
import subprocess

repo = pathlib.Path(__file__).resolve().parents[2]
source = repo / "evidence/mediatools-perf-1216/revision-proof/after-ae9bd48/winui"
commit = "ae9bd484f807dce260ee8263bfad45d9fe5fd661"
items = {
    "85": ("同步IO阻塞UI风险/隔离情况", "实测代码路径+风险", [
        ("src/MediaTools.WinUI/App.xaml.cs", 45, 53, "启动设置目录CreateDirectory和FileInfo元数据查询为同步启动路径；设置载荷小但冷启动可能被慢磁盘拖延。"),
        ("src/MediaTools.WinUI/App.xaml.cs", 97, 101, "JsonSettingsStore/SettingsService同步构造和读取在应用构造期。"),
        ("src/MediaTools.WinUI/Pages/IngestPage.xaml.cs", 238, 257, "目的地磁盘IsReady/AvailableFreeSpace同步访问；TestRoot刻意跳过，此路径遇慢卷有阻塞风险。"),
        ("src/MediaTools.WinUI/Pages/HomePage.xaml.cs", 98, 111, "卡片容量元数据和草稿发现经Task.Run执行。"),
        ("src/MediaTools.WinUI/Pages/SorterPage.xaml.cs", 887, 894, "Sorter扫描及分组构建经Task.Run执行。"),
        ("src/MediaTools.WinUI/Pages/TimelinePage.xaml.cs", 279, 288, "草稿发现与根目录检查经Task.Run执行。"),
        ("src/MediaTools.WinUI/Pages/TimelinePage.xaml.cs", 496, 506, "时间线转换经Task.Run执行并检查取消令牌。"),
        ("src/MediaTools.WinUI/Pages/LutSplitPage.Studio.cs", 892, 905, "LUT目录枚举封装在Task.Run。"),
        ("src/MediaTools.WinUI/Pages/WatermarkPage.Input.cs", 212, 237, "图片展开与WIC头探测在Task.Run，入队通过UI Dispatcher分批更新。"),
        ("src/MediaTools.WinUI/Pages/WatermarkPage.Export.cs", 79, 94, "批量水印工作由Task.Run执行。"),
        ("src/MediaTools.WinUI/Pages/SettingsPage.xaml.cs", 183, 211, "外部工具探测并行Task.Run，不在页面线程运行进程探测。"),
        ("src/MediaTools.WinUI/Pages/SettingsPage.xaml.cs", 466, 481, "打开日志目录的前置CreateDirectory是同步小IO路径。"),
    ]),
    "86": ("UI线程计算/布局热点", "静态风险，不代表已产生帧掉落", [
        ("src/MediaTools.WinUI/MainWindow.Visuals.cs", 427, 461, "Motion Wire首次仍递归遍历页面树；WeakTable避免重复接线。"),
        ("src/MediaTools.WinUI/Pages/HomePage.xaml.cs", 204, 231, "DrawDraft清空并重建Canvas块；读取器限制前3轨、每轨最多64段。"),
        ("src/MediaTools.WinUI/Pages/IngestPage.xaml.cs", 887, 910, "150ms UI tick批量排空完成项并更新计数/LiveFeed，LiveFeed限制120项。"),
        ("src/MediaTools.WinUI/Pages/SorterPage.xaml.cs", 312, 334, "筛选/排序结果在页面线程转数组并刷新Canvas/Inspector。"),
        ("src/MediaTools.WinUI/Pages/SorterPage.xaml.cs", 922, 935, "整理扫描结果在await之后同步ShowScanPreview到UI。"),
        ("src/MediaTools.WinUI/Win2D/CategoryBlocksCanvas.cs", 136, 144, "SetGroups先GroupFiles全量分组，再只保留最多96个绘图组；输入集合变大时分组本身仍在调用线程。"),
        ("src/MediaTools.WinUI/Pages/LutSplitPage.Studio.cs", 635, 656, "LUT搜索/收藏/排序对_switchItems执行LINQ和ToList，路径变化时在UI线程。"),
        ("src/MediaTools.WinUI/Pages/WatermarkPage.Input.cs", 293, 307, "RefreshQueue每次遍历全部排队项并更新状态；大队列仍有O(n)UI更新成本。"),
        ("src/MediaTools.WinUI/Pages/WatermarkPage.Input.cs", 218, 235, "图片探测在后台，结果每12项或32ms批量派发到UI，首批立即显示。"),
    ]),
    "87": ("重复计算/扫描", "静态调用图线索，未证明均可删除", [
        ("src/MediaTools.WinUI/MainWindow.xaml.cs", 164, 206, "相同页面激活走SyncNavigation（更新选择态、指示器并RequestSave）；这是显式同步同页状态的调用。"),
        ("src/MediaTools.WinUI/MainWindow.xaml.cs", 216, 235, "真实导航的第二次壳层同步由Frame Navigated回调执行。"),
        ("src/MediaTools.WinUI/MainWindow.Visuals.cs", 50, 65, "OnPageVisualsLoaded用页面类型HashSet保证Reveal一次；已显示的缓存页直接跳过。"),
        ("src/MediaTools.WinUI/MainWindow.Visuals.cs", 427, 461, "StudioMotion.Wire使用ConditionalWeakTable避免同一DependencyObject重复接线。"),
        ("src/MediaTools.WinUI/Pages/HomePage.xaml.cs", 65, 76, "回访刷新状态并提交一次异步Refresh；时钟另按40ms更新数字。"),
    ]),
    "88": ("事件订阅生命周期", "找到配对清理及需要长期观察的匿名订阅", [
        ("src/MediaTools.WinUI/MainWindow.xaml.cs", 64, 81, "Window/Activated/AppWindow/Timer绑定在窗口构造期。"),
        ("src/MediaTools.WinUI/MainWindow.xaml.cs", 498, 510, "OnClosed退订窗口/主题事件并停止计时器，释放任务与诊断资源。"),
        ("src/MediaTools.WinUI/MainWindow.xaml.cs", 225, 235, "每次导航先移除当前页面Loaded处理，再绑定一次，并处理已Loaded页面。"),
        ("src/MediaTools.WinUI/MainWindow.Visuals.cs", 427, 483, "动态FrameworkElement只登记一次；Loaded回调自退订；容器/Repeater/Flyout事件归属对应控件。"),
        ("src/MediaTools.WinUI/Pages/IngestPage.xaml.cs", 124, 160, "RemovableDeviceWatcher随导航创建，离页Dispose，并停止页面Timer。"),
        ("src/MediaTools.WinUI/Pages/TimelinePage.xaml.cs", 70, 109, "AccentResources在导航时单次订阅、离页退订，进度计时器离页停止。"),
        ("src/MediaTools.WinUI/Pages/SettingsPage.xaml.cs", 72, 100, "DeferredSaveFailed及Updates.Changed在进入/离页成对订阅/退订。"),
        ("src/MediaTools.WinUI/Win2D/CategoryBlocksCanvas.cs", 77, 85, "Canvas Loaded/Unloaded对称订阅资源变化事件。"),
        ("src/MediaTools.WinUI/Pages/HomePage.xaml.cs", 60, 65, "HomePage使用匿名ActualThemeChanged/Loaded事件，未见显式解绑；页由Frame缓存持有，仍需多次开关/销毁专项动态验证。"),
        ("src/MediaTools.WinUI/Pages/SorterPage.xaml.cs", 86, 90, "ViewModeSelector使用匿名Loaded lambda且无显式退订；控件/页面同寿命，动态卸载页则需专项验证。"),
    ]),
    "89": ("DispatcherTimer停启", "静态列出所有Timer和生命周期", [
        ("src/MediaTools.WinUI/MainWindow.xaml.cs", 31, 36, "5个壳层Timer及间隔：150ms、2s、700ms、2600ms、100ms。"),
        ("src/MediaTools.WinUI/MainWindow.xaml.cs", 118, 140, "Loaded启动壳层/外观/首帧预热；首帧预热tick立即Stop并解绑tick。"),
        ("src/MediaTools.WinUI/MainWindow.xaml.cs", 498, 510, "窗口Closed停止所有5个壳层Timer。"),
        ("src/MediaTools.WinUI/Pages/HomePage.xaml.cs", 27, 28, "Home clock40ms/status2s。"),
        ("src/MediaTools.WinUI/Pages/HomePage.xaml.cs", 65, 93, "回访启用状态Timer；离页/隐藏/最小化停止。"),
        ("src/MediaTools.WinUI/Pages/IngestPage.xaml.cs", 117, 160, "Ingest150ms Timer启停与导航配对。"),
        ("src/MediaTools.WinUI/Pages/SorterPage.xaml.cs", 96, 170, "Sorter120ms进度Timer按忙碌恢复，离页停止。"),
        ("src/MediaTools.WinUI/Pages/SorterPage.xaml.cs", 1231, 1248, "整理操作结束停止timer并dispose取消令牌。"),
        ("src/MediaTools.WinUI/Pages/TimelinePage.xaml.cs", 64, 109, "Timeline120ms进度Timer离页停止。"),
        ("src/MediaTools.WinUI/Pages/TimelinePage.Studio.cs", 47, 76, "ClipSweep16ms Timer在Reset/Unloaded停止；动画窗口350ms。"),
        ("src/MediaTools.WinUI/Pages/LutSplitPage.xaml.cs", 77, 143, "LUT80ms预览Timer有导航生命周期。"),
        ("src/MediaTools.WinUI/Pages/LutSplitPage.xaml.cs", 920, 931, "LUT OnStudioUnloaded停止预览Timer。"),
        ("src/MediaTools.WinUI/Pages/BossKeyPage.xaml.cs", 86, 154, "BossKey DispatcherQueueTimer只在页激活时运行，离页停止。"),
    ]),
    "90": ("图片解码和缓存", "缓存粒度/上限及未证明路径", [
        ("src/MediaTools.WinUI/Pages/WatermarkPage.Input.cs", 23, 42, "水印队列使用StorageItemThumbnail 72px和DecodePixelWidth72，并发限制2；当前列表持有缩略图，无独立持久LRU。"),
        ("src/MediaTools.WinUI/Pages/HomePage.xaml.cs", 34, 38, "首页持有当前封面/backdrop Image对象。"),
        ("src/MediaTools.WinUI/Pages/HomePage.xaml.cs", 248, 266, "首页封面DecodePixelWidth480；页面复用保留当前图像，未见多封面缓存。"),
        ("src/MediaTools.WinUI/Pages/BossKeyPage.xaml.cs", 47, 51, "BossKey图标LRU队列/缓存容量128，并行加载任务去重。"),
        ("src/MediaTools.WinUI/Pages/BossKeyPage.xaml.cs", 772, 805, "图标命中cache或pending任务；超容量淘汰最早路径，WinRT thumbnail64解码。"),
        ("src/MediaTools.WinUI/Pages/LutSplitPage.Gpu.cs", 16, 30, "LUT预览只持有当前Cube和当前Frame单项缓存。"),
        ("src/MediaTools.WinUI/Pages/LutSplitPage.Gpu.cs", 41, 70, "同帧源图复用；像素格式/帧变化则重新转位图。"),
        ("src/MediaTools.WinUI/Pages/LutSplitPage.Studio.cs", 118, 126, "离页取消操作并清空当前Frame/Cube缓存，释放renderer媒体资源。"),
        ("src/MediaTools.WinUI/Pages/LutSplitPage.xaml.cs", 236, 255, "CUBE解析后台加载，成功后仅保留一个Current Cube。"),
        ("src/MediaTools.WinUI/Pages/HomePageSupport.cs", 16, 31, "首页发现后只形成最多12项草稿摘要。"),
        ("src/MediaTools.WinUI/Pages/HomePage.xaml.cs", 103, 114, "草稿发现/读取在后台任务，结果限制12项。"),
    ]),
}

snapshot = pathlib.Path(r"D:\muse\MediaTools-debug\evidence\mediatools-perf-1216\revision-proof\after-ae9bd48")
repo = pathlib.Path(r"D:\muse\MediaTools-debug")
commit = "ae9bd484f807dce260ee8263bfad45d9fe5fd661"
tree = "7bdecd086325a0e610be3744a04be3844e169912"
assert (snapshot / "revision.txt").read_text(encoding="ascii").strip() == commit
assert subprocess.check_output(["git", "-C", str(repo), "rev-parse", "ae9bd48"], text=True).strip() == commit
assert subprocess.check_output(["git", "-C", str(repo), "rev-parse", f"{commit}^{{tree}}"], text=True).strip() == tree

def cite(relative, begin, finish, note):
    prefix = "src/MediaTools.WinUI/"
    if relative.startswith(prefix): relative = relative[len(prefix):]
    file = snapshot / "winui/src/MediaTools.WinUI" / relative
    raw = file.read_bytes()
    lines = raw.decode("utf-8-sig").splitlines()
    assert 1 <= begin <= finish <= len(lines), (relative, begin, finish, len(lines))
    blob = subprocess.check_output(["git", "-C", str(repo), "hash-object", str(file)], text=True).strip()
    expected = subprocess.check_output(["git", "-C", str(repo), "rev-parse", f"{commit}:winui/src/MediaTools.WinUI/{relative.replace(chr(92), chr(47))}"], text=True).strip()
    assert blob == expected, (relative, blob, expected)
    return {"file": f"winui/src/MediaTools.WinUI/{relative}", "lines": [begin, finish],
            "blob_sha256": hashlib.sha256(raw).hexdigest(), "git_blob": blob,
            "excerpt": "\n".join(f"{index}: {lines[index-1].strip()}" for index in range(begin, finish+1)),
            "note": note}

reviewed = {}
for key, (title, verdict, findings) in items.items():
    citations = [cite(*finding) for finding in findings]
    reviewed[key] = {
        "source_revision": commit,
        "source_tree": tree,
        "title": title,
        "verdict": verdict,
        "reviewed_file_count": len({item["file"] for item in citations}),
        "findings": citations,
    }

report = {
    "generated_at": datetime.datetime.now().astimezone().isoformat(),
    "source_commit": commit,
    "source_tree": tree,
    "source_archive": "evidence/mediatools-perf-1216/revision-proof/after-ae9bd48/winui",
    "method": "Read-only targeted static review with source line, Git blob and SHA256 verification; no runtime-pass claim.",
    "items": reviewed,
}
target = repo / "evidence/mediatools-perf-1216/review-ae9bd48"
target.mkdir(parents=True, exist_ok=True)
output = target / "static.json"
output.write_text(json.dumps(report, ensure_ascii=False, indent=2), encoding="utf-8")
print(json.dumps({"output": str(output), "items": len(reviewed),
                  "findings": sum(len(item["findings"]) for item in reviewed.values()),
                  "files": len({ref["file"] for item in reviewed.values() for ref in item["findings"]}),
                  "all_git_blobs_verified": True}, ensure_ascii=False))
