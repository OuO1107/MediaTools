import datetime
import json
import pathlib
import statistics
from collections import OrderedDict

ROOT = pathlib.Path(__file__).resolve().parents[2]
EVIDENCE = ROOT / "evidence" / "mediatools-perf-1216"
BEFORE_COMMIT = "8ce381a2b5a67579c3074540c91d2ef1877d2257"
AFTER_COMMIT = "ae9bd484f807dce260ee8263bfad45d9fe5fd661"
UI_ROOT = EVIDENCE / "desktop" / "proofae9"
SCROLL_ROOT = EVIDENCE / "desktop" / "scrollFinalCommitC"
INGEST_ROOT = EVIDENCE / "ingest-ae9bd48"
TIMELINE_ROOT = EVIDENCE / "timeline-ae9bd48"
WATERMARK_ROOT = EVIDENCE / "watermark-real-samples-ae9bd48"
REVIEW_ROOT = EVIDENCE / "review-ae9bd48"
FIX_ROOT = EVIDENCE / "repair-final"
FINAL_PROOF_PATH = FIX_ROOT / "final-proof.json"


def read(path):
    if not path.is_file():
        raise SystemExit(f"缺少固定证据：{path}")
    return json.loads(path.read_text(encoding="utf-8-sig"))


def require_commit(folder, expected):
    marker = folder / "commit.txt"
    if not marker.is_file() or marker.read_text(encoding="ascii").strip() != expected:
        raise SystemExit(f"证据版本不符：{folder}，预期 {expected}")
    for name in ("ui.json", "lut.json", "cold.json", "warm.json", "shots.json"):
        value = read(folder / "fixture" / name)
        if value.get("source_revision") != expected:
            raise SystemExit(f"探针源码版本不符：{folder / 'fixture' / name}")


def require_scroll_commit(folder, expected):
    marker = folder / "commit.txt"
    value = read(folder / "fixture" / "scroll.json")
    if not marker.is_file() or marker.read_text(encoding="ascii").strip() != expected:
        raise SystemExit(f"滚动证据版本不符：{folder}")
    if value.get("source_revision") != expected:
        raise SystemExit(f"滚动运行版本不符：{folder / 'fixture' / 'scroll.json'}")
    if value.get("scrollListItems") != 1000 or value.get("scrollSampleCount") != 64:
        raise SystemExit(f"滚动样本数量不符：{folder}")
    if value.get("scrollStartOffset") != 0 or value.get("scrollRequestedDistance") != 630 or value.get("scrollOffset") != 630:
        raise SystemExit(f"滚动位移不符：{folder}")


def summary(folder):
    value = read(folder / "summary.json")
    if value.get("code_before") != "8ce381a" or value.get("code_after") != "ae9bd48":
        raise SystemExit(f"服务摘要版本不符：{folder / 'summary.json'}")
    return value


def median(values):
    numbers = [float(value) for value in values if isinstance(value, (int, float))]
    return round(statistics.median(numbers), 4) if numbers else "N/A"


def deltas(values):
    return [right - left for left, right in zip(values, values[1:])]


rows = []


def add(index, before, after, unit, scope, kind="实测", source="", reason=""):
    rows.append(OrderedDict(id=index, before=before, after=after, unit=unit,
                            kind=kind, scope=scope, source=source, reason=reason))


def no_data(index, scope, reason, source="", replacement=""):
    add(index, {"status": "未测", "replacement": replacement or "无"},
        {"status": "未测", "replacement": replacement or "无"}, "", scope,
        "未测", source, reason)


require_commit(UI_ROOT / "before", BEFORE_COMMIT)
require_commit(UI_ROOT / "after", AFTER_COMMIT)
final_fix = read(FINAL_PROOF_PATH)
if final_fix["commit"] != final_fix["benchmark_commit"] or final_fix["commit"] != final_fix["regression_commit"]:
    raise SystemExit("最终性能基准和回归日志必须绑定同一提交SHA")
require_scroll_commit(SCROLL_ROOT / "after", final_fix["commit"])
ingest = summary(INGEST_ROOT)
timeline = summary(TIMELINE_ROOT)
watermark = read(WATERMARK_ROOT / "summary.json")
watermark_paired = read(EVIDENCE / "watermark-real-paired-ae9" / "summary.json")
if watermark_paired["code_before"] != BEFORE_COMMIT or watermark_paired["code_after"] != AFTER_COMMIT:
    raise SystemExit("真实水印配对证据版本不符")
if watermark_paired["real_samples_count"] != 25 or watermark_paired["input_unique_sha256"] != 25 or not watermark_paired["all_output_comparisons_match"]:
    raise SystemExit("真实水印样本数量/输出校验不符")
watermark_pair_rows = {item["id"]: item for item in watermark_paired["rows"]}
if watermark.get("commit") != AFTER_COMMIT:
    raise SystemExit("水印实样证据版本不符")
before = {key: read(UI_ROOT / "before" / "fixture" / f"{key}.json")
          for key in ("ui", "lut", "cold", "warm", "shots")}
after = {key: read(UI_ROOT / "after" / "fixture" / f"{key}.json")
         for key in ("ui", "lut", "cold", "warm", "shots")}
scroll_abba = read(EVIDENCE / "desktop/scroll-fix-abba/summary.json")
static_path = REVIEW_ROOT / "static.json"
static = read(static_path) if static_path.is_file() else None
if static and (static["source_commit"] != AFTER_COMMIT or static["source_tree"] != after["ui"]["source_tree"]):
    raise SystemExit("静态审查版本不符")

# A. 页面与导航
pages = [("home", "概览"), ("ingest", "收卡台"), ("sorter", "素材整理"),
         ("timeline", "时间线转换"), ("lut", "分离LUT"),
         ("watermark", "批量水印"), ("bosskey", "老板键"), ("settings", "设置")]
for index, (page, label) in enumerate(pages, 1):
    b = next(x for x in before["ui"]["transitions"] if x["page"] == page and x["round"] == 3)
    a = next(x for x in after["ui"]["transitions"] if x["page"] == page and x["round"] == 3)
    add(index, {"dispatch_ms": b["dispatch"], "loaded_ms": b["loadedMs"], "first_frame_ms": b["render"][0]},
        {"dispatch_ms": a["dispatch"], "loaded_ms": a["loadedMs"], "first_frame_ms": a["render"][0]},
        "ms", f"{label}第3轮切入；页面树复用={b['reused']}/{a['reused']}",
        source="desktop/proofae9/{before,after}/fixture/ui.json")
add(9, median(deltas(before["ui"]["transitions"][0]["render"])),
    median(deltas(after["ui"]["transitions"][0]["render"])), "ms/frame",
    "动画回调间隔中位数，非屏幕录制帧率", source="desktop/proofae9/{before,after}/fixture/ui.json",
    reason="探针回调间隔只能代表动画调度，不等同于实际呈现FPS")
add(10, before["ui"]["transitions"][0]["render"][0], after["ui"]["transitions"][0]["render"][0],
    "ms", "动画启动到首个探针帧；不证明全程遮蔽加载", source="desktop/proofae9/{before,after}/fixture/ui.json",
    reason="缺少加载遮罩全程可见性录屏/逐帧证据")
before_settings = next(item for item in before["ui"]["transitions"] if item["page"] == "settings" and item["round"] == 3)
after_settings = next(item for item in after["ui"]["transitions"] if item["page"] == "settings" and item["round"] == 3)
add(11, before_settings["wire"], after_settings["wire"],
    "Wire calls", "设置页回访 Wire 绑定数，作页面树缓存替代指标", "替代实测",
    "desktop/proofae9/{before,after}/fixture/ui.json", "不是预创建页面缓存命中率")
add(12, before["ui"]["copyDispatch"], after["ui"]["copyDispatch"], "ms",
    "后台收卡命令提交到UI响应探针，作异步不阻塞替代", "替代实测",
    "desktop/proofae9/{before,after}/fixture/ui.json", "未覆盖所有页面的异步填充")
add(13, before["ui"]["transitions"][-1]["render"][0], after["ui"]["transitions"][-1]["render"][0],
    "ms", "回到概览首帧", source="desktop/proofae9/{before,after}/fixture/ui.json")
add(14, median(before["ui"]["command"]), median(after["ui"]["command"]), "ms",
    "命令面板程序化打开，非真实Ctrl+K键盘端到端", "替代实测",
    "desktop/proofae9/{before,after}/fixture/ui.json", "热键注入延迟另列未测")
no_data(15, "全局快捷键响应", "探针直接调用命令面板，没有真实键盘注入/按键时间戳", "桌面探针未覆盖", "#14命令面板程序化打开耗时")

# B. 概览
add(16, before["ui"]["fileDispatch"], after["ui"]["fileDispatch"], "ms", "单文件选择分发响应替代拖入文件",
    "替代实测", "desktop/proofae9/{before,after}/fixture/ui.json", "没有真实OS拖放事件")
add(17, before["ui"]["folderDispatch"], after["ui"]["folderDispatch"], "ms", "文件夹选择分发响应替代拖入文件夹",
    "替代实测", "desktop/proofae9/{before,after}/fixture/ui.json", "没有真实OS拖放事件")
add(18, before["ui"]["homeRefresh"], after["ui"]["homeRefresh"], "ms", "概览统计刷新",
    source="desktop/proofae9/{before,after}/fixture/ui.json")
add(19, before["ui"]["drawDraft"], after["ui"]["drawDraft"], "ms", "最近草稿列表绘制",
    source="desktop/proofae9/{before,after}/fixture/ui.json")
card_before = next(item for item in before["ui"]["transitions"] if item["round"] == 9)
card_after = next(item for item in after["ui"]["transitions"] if item["round"] == 9)
add(20, {"dispatch_ms": card_before["dispatch"], "first_frame_ms": card_before["render"][0]},
    {"dispatch_ms": card_after["dispatch"], "first_frame_ms": card_after["render"][0]},
    "ms", "第9轮概览卡OpenIngest到收卡页首帧", "实测", "desktop/proofae9/{before,after}/fixture/ui.json; tools/perf1216/DesktopProbe.cs:147")

# C/D. 收卡及整理服务摘要
for item in ingest["rows"]:
    if item["id"] in set(range(21, 32)) | {34, 35, 36, 37, 38, 39, 44, 45, 46, 102, 103}:
        if item["id"] == 44:
            undo_values = []
            for name, revision in [("baseline-results.json", "8ce381a"), ("after-results.json", "ae9bd48")]:
                raw = read(INGEST_ROOT / name)
                if raw["source_revision"] != revision:
                    raise SystemExit("撤销耗时证据版本不符")
                undo = next(result for result in raw["results"] if result["name"] == "sorter-same-volume-move-and-undo")
                if undo["undo_restored"] != 16:
                    raise SystemExit("撤销数量不符")
                undo_values.append(undo["undo_elapsed_ms"])
            add(44, *undo_values, "ms", "16文件同卷移动后真实撤销，16项均恢复", "实测", "ingest-ae9bd48/{baseline,after}-results.json")
        elif item["id"] == 37:
            benchmark = final_fix["benchmarks"]["suffix-sort"]["manifest"]
            before = benchmark["summary"]["mixed-A"]["8ce381a"]
            after = benchmark["summary"]["mixed-A"][final_fix["benchmark_side"]]
            add(37,
                {"elapsed_ms_median": before["elapsed_ms_median"], "mib_s_median": before["throughput_mib_s_median"],
                 "runs": before["runs"], "files_per_run": 13},
                {"elapsed_ms_median": after["elapsed_ms_median"], "mib_s_median": after["throughput_mib_s_median"],
                 "runs": after["runs"], "files_per_run": 13}, "ms / MiB/s",
                f"最终提交{final_fix['commit'][:8]}真实mixed-A后缀整理ABBA", "实测",
                final_fix["benchmarks"]["suffix-sort"]["manifest_path"],
                f"mixed-A最终提交判定={final_fix['benchmarks']['suffix-sort']['mixed_A_final_verdict']}；中位变化{final_fix['benchmarks']['suffix-sort']['mixed_A_elapsed_change_percent']}%；不以mixed-B抵销或把负结果判通过")
        elif item["id"] == 38:
            benchmark = final_fix["benchmarks"]["same-volume-direction-move"]["manifest"]["summary"]
            final_side = final_fix["benchmark_side"]
            add(38,
                {"photos_A_ms": benchmark["photos-A"]["8ce381a"]["elapsed_ms_median"],
                 "photos_B_ms": benchmark["photos-B"]["8ce381a"]["elapsed_ms_median"],
                 "photos_A_runs": benchmark["photos-A"]["8ce381a"]["runs"],
                 "photos_B_runs": benchmark["photos-B"]["8ce381a"]["runs"], "files_per_run": 9},
                {"photos_A_ms": benchmark["photos-A"][final_side]["elapsed_ms_median"],
                 "photos_B_ms": benchmark["photos-B"][final_side]["elapsed_ms_median"],
                 "photos_A_runs": benchmark["photos-A"][final_side]["runs"],
                 "photos_B_runs": benchmark["photos-B"][final_side]["runs"], "files_per_run": 9},
                "ms/9JPG", f"最终提交{final_fix['commit'][:8]}同卷整理；A基线/修复各{benchmark['photos-A']['8ce381a']['runs']}/{benchmark['photos-A'][final_side]['runs']}次，B各{benchmark['photos-B']['8ce381a']['runs']}/{benchmark['photos-B'][final_side]['runs']}次；每组9 JPG", "实测",
                final_fix["benchmarks"]["same-volume-direction-move"]["manifest_path"],
                "跑分与最终提交同SHA；源与输出SHA逐项匹配，D盘静稳；样本/设备范围有限")
        elif "before" in item:
            add(item["id"], item["before"], item["after"], item["unit"], item["scope"], item["kind"],
                "ingest-ae9bd48/summary.json", item.get("reason", ""))
        else:
            no_data(item["id"], item["scope"], "汇总只有功能执行结论，没有耗时原始数字", "ingest-ae9bd48/summary.json",
                    "现有记录只证明16项撤销流程运行，未保存独立计时")
no_data(32, "收完后打开目标文件夹", "固定版桌面自动化未测Shell打开动作", "desktop/proofae9", "#23目的地建夹耗时不等同于打开文件夹")
no_data(33, "收卡完成后跳转素材整理", "固定版桌面自动化没有串接收卡完成与整理导航", "desktop/proofae9", "#2/#3单独页面切入耗时")
add(40, scroll_abba["aggregate"]["before_median_list_update_ms"], scroll_abba["aggregate"]["after_median_list_update_ms"], "ms", "素材整理1000分组行ListView绑定后UpdateLayout耗时，非1000文件行；3组独立配对中位数", "实测", "desktop/scroll-fix-abba/summary.json; tools/perf1216/DesktopProbe.cs:463")
def scroll_metrics(value):
    gaps = deltas(value["scroll"])
    return {"list_items": value["scrollListItems"], "sample_count": len(value["scroll"]),
            "median_frame_ms": median(gaps), "max_frame_ms": round(max(gaps), 4),
            "start_offset": value["scrollStartOffset"], "requested_displacement_px": value["scrollRequestedDistance"],
            "end_offset": value["scrollOffset"]}
add(41, {"list_items": 1000, "sample_count_per_run": 64, "independent_pairs": 3,
         "median_frame_ms": scroll_abba["aggregate"]["before_median_of_pair_medians_ms"],
         "max_frame_ms": scroll_abba["aggregate"]["before_median_of_pair_max_ms"], "start_offset": 0,
         "requested_displacement_px": 630, "end_offset": 630},
    {"list_items": 1000, "sample_count_per_run": 64, "independent_pairs": 3,
     "median_frame_ms": scroll_abba["aggregate"]["after_median_of_pair_medians_ms"],
     "max_frame_ms": scroll_abba["aggregate"]["after_median_of_pair_max_ms"], "start_offset": 0,
     "requested_displacement_px": 630, "end_offset": 630},
    "ms/frame;count;px", "同素材1000分组行ListView滚动；3个独立Release构建配对，每次64帧Rendering时间戳，0→630px", "实测",
    "desktop/scroll-fix-abba/summary.json; tools/perf1216/summarize_scroll_fix.py:1",
    "中位及最大间隔按3次配对中位数汇总；隔离桌面回调，不等同物理显示器FPS")
for index, scope, replacement in [
    (42, "素材整理缩略图生成", "水印预览图解码属于不同功能路径"),
    (43, "素材整理缩略图缓存命中", "水印图像解码数据不是整理缩略图缓存命中数据"),
]:
    if index in (42, 43):
        paired_value = watermark_pair_rows[index]
        no_data(index, scope, "素材整理分组列表无缩略图生成/缓存功能；配对数据测的是水印输入页WinRT72px系统缩略图，不是Sorter路径，故目标项不适用且不计为实测",
                "revision-proof/after-ae9bd48/winui/src/MediaTools.WinUI/Pages/SorterPage.xaml; watermark-real-paired-ae9/summary.json",
                f"异功能WinRT系统缩略图冷热缓存配对替代：{paired_value['before']} → {paired_value['after']} {paired_value['unit']}")
    else:
        no_data(index, scope, "固定版整理页未加载千行素材并采集该行为；拒绝借用水印预览数据", "desktop/proofae9", replacement)

# E. 时间线摘要
for item in timeline["rows"]:
    if item["id"] == 52:
        memory_values = []
        for name, revision in [("baseline-results.json", "8ce381a"), ("after-results.json", "ae9bd48")]:
            raw = read(TIMELINE_ROOT / name)
            if raw["side"] != revision:
                raise SystemExit("读稿内存证据版本不符")
            sample = raw["results"]["48_read"]
            memory_values.append({"managed_delta_bytes": sample["managed_after"] - sample["managed_before"],
                                  "working_set_delta_bytes": sample["working_set_after"] - sample["working_set_before"]})
        add(52, *memory_values, "bytes", "20K片段读稿前后托管堆/工作集增量，非峰值内存", "实测", "timeline-ae9bd48/{baseline,after}-results.json", "两点采样不证明瞬时峰值，也不是转换全流程内存峰值")
    elif item["id"] == 53:
        encrypted_path = "encrypted-decrypt-ae9-run2/interleaved/summary.json"
        encrypted = read(EVIDENCE / encrypted_path)
        if not encrypted["valid"] or len(encrypted["results"]) != 6:
            raise SystemExit("加密草稿配对校验失败")
        if [entry["revision"] for entry in encrypted["results"]] != [BEFORE_COMMIT, AFTER_COMMIT, AFTER_COMMIT, BEFORE_COMMIT, BEFORE_COMMIT, AFTER_COMMIT]:
            raise SystemExit("加密草稿交错顺序不符")
        for entry in encrypted["results"]:
            if not entry["success"] or entry["segments"] != 106 or entry["encrypted_sha256"] != encrypted["input_sha256"] or entry["copy_sha256"] != encrypted["input_sha256"]:
                raise SystemExit("加密样本一致性校验失败")
        for side, revision in [("before", BEFORE_COMMIT), ("after", AFTER_COMMIT)]:
            timings = [entry["elapsed_ms"] for entry in encrypted["results"] if entry["revision"] == revision]
            if len(timings) != 3 or median(timings) != encrypted["paired_medians_ms"][side]:
                raise SystemExit(f"加密草稿计时不一致：{side}")
        add(53, encrypted["paired_medians_ms"]["before"], encrypted["paired_medians_ms"]["after"], "ms",
            f"真实加密草稿单样本 {encrypted['input_bytes']} B，组件 {encrypted['component_version']}，每版3次独立进程按A-B-B-A-A-B交错测Stage4DraftReader.Read中位数",
            "实测", encrypted_path, "6次各106片段且密文/副本SHA匹配；不含进程启动和复制。先A三次再B三次含冷初始化的46.8017/45.0902ms仅为补充，见encrypted-decrypt-ae9-paired.json，不能称交错测试；单样本不足以证明普遍提速。")
    else:
        add(item["id"], item["before"], item["after"], item["unit"], item["scope"], item["kind"],
            "timeline-ae9bd48/summary.json", item.get("reason", ""))

# F. LUT 测量
for index, key, unit, scope in [(54, "library", "ms", "LUT列表加载"),
                                (55, "favorite", "ms", "收藏排序"),
                                (56, "parse", "ms", "33^3 cube解析"),
                                (57, "export", "ms", "4路导出总耗时"),
                                (60, "extract", "ms", "视频抽帧"),
                                (61, "decode", "ms", "大图预览解码"),
                                (62, "cancel", "ms", "取消到返回")]:
    if key in ("library", "favorite"):
        bvals, avals = before["ui"].get(key, []), after["ui"].get(key, [])
    else:
        bvals, avals = before["lut"].get(key, []), after["lut"].get(key, [])
    add(index, median(bvals if isinstance(bvals, list) else [bvals]),
        median(avals if isinstance(avals, list) else [avals]), unit, scope,
        source="desktop/proofae9/{before,after}/fixture/{ui,lut}.json")
add(58, median(before["lut"]["gpu"]["durations"]), median(after["lut"]["gpu"]["durations"]),
    "ms/frame", "GPU每帧处理耗时；33帧探针，不是完整视频播放FPS", source="desktop/proofae9/{before,after}/fixture/lut.json",
    reason="探针给出处理耗时与帧数，未录制实际播放呈现帧率")
add(59, median(before["lut"]["cpu"]["durations"]), median(after["lut"]["cpu"]["durations"]),
    "ms/frame", "CPU回退每帧处理耗时；33帧", source="desktop/proofae9/{before,after}/fixture/lut.json")

# G. 批量水印：25张真实Windows图片固定同一跑器、代码版本配对。
real = {entry["degree"]: entry for entry in watermark["comparisons"] if entry["group"] == "real_windows_web"}
synthetic = {entry["degree"]: entry for entry in watermark["comparisons"] if entry["group"] == "synthetic"}
paired_rows = watermark_pair_rows
for index in sorted(set(range(63, 75)) & set(paired_rows)):
    item = paired_rows[index]
    if index in (42, 43):
        no_data(index, item["scope"], "WinRT72px系统文件缩略图缓存读取不等同素材整理分组列表缩略图；不将同数值误记为目标功能实测",
                "watermark-real-paired-ae9/summary.json", f"不同WinRT文件缩略图缓存路径配对数值：{item['before']} -> {item['after']} {item['unit']}")
        continue
    if index == 74:
        add(index, item["before"], item["after"], item["unit"], item["scope"], item["kind"],
            "watermark-real-paired-ae9/summary.json", "Windows照片样本，原EXIF可能缺失；不外推相机/GPS完整元数据保留")
    else:
        limitations = {63: "服务层非UI；含25张不同哈希Windows Web图片", 64: "软件位图解码，不是UI预览首帧", 67: "双PNG缓存复制，不是预设持久化操作", 68: "100预设ID的深拷贝微基准，不是用户界面切换全流程", 69: "25张照片WIC EXIF显示尺寸读头，不是页面方向UI判定全流程", 70: "版本前串行、版本后双路；输出SHA150/150逐源匹配，效率差异含并发策略变化，不应纯归因单一代码改动", 71: "单图导出三轮中位", 72: "RenderAsync启动后立即取消，不是批量中段取消", 73: "一次同名避让测试，文本Render替代回调，样本量有限"}
        add(index, item["before"], item["after"], item["unit"], item["scope"], item["kind"],
            "watermark-real-paired-ae9/summary.json", limitations[index])
add(65, median(deltas(before["ui"]["zoom"])), median(deltas(after["ui"]["zoom"])), "ms/event",
    "缩放事件探针间隔中位数，不是渲染FPS", "替代实测", "desktop/proofae9/{before,after}/fixture/ui.json",
    "缺少实际屏幕呈现帧时间戳")
add(66, median(deltas(before["ui"]["pan"])), median(deltas(after["ui"]["pan"])), "ms/event",
    "平移事件探针间隔中位数，不是渲染FPS", "替代实测", "desktop/proofae9/{before,after}/fixture/ui.json",
    "缺少实际屏幕呈现帧时间戳")
# H. 老板键
no_data(75, "全局热键响应", "没有注入真实系统热键并记录按键至窗口动作时间", "desktop/proofae9", "#14仅程序化命令面板响应")
add(76, median([x["hide"] for x in before["ui"]["windows"]]),
    median([x["hide"] for x in after["ui"]["windows"]]), "ms", "窗口隐藏程序化动作", "替代实测",
    "desktop/proofae9/{before,after}/fixture/ui.json", "不是全局热键到隐藏端到端")
add(77, median([x["restore"] for x in before["ui"]["windows"]]),
    median([x["restore"] for x in after["ui"]["windows"]]), "ms", "窗口恢复程序化动作", "替代实测",
    "desktop/proofae9/{before,after}/fixture/ui.json", "不是全局热键到恢复端到端")
add(78, before["ui"]["bossInit"], after["ui"]["bossInit"], "ms", "老板键控制器初始化/冷探测",
    source="desktop/proofae9/{before,after}/fixture/ui.json")
add(79, before["ui"]["trayDispatch"], after["ui"]["trayDispatch"], "ms", "托盘回调分发耗时",
    "替代实测", "desktop/proofae9/{before,after}/fixture/ui.json", "未实测真实托盘鼠标点击链路")

# I. 通用
add(80, before["cold"]["startup"], after["cold"]["startup"], "ms", "冷启动到探针首屏", source="desktop/proofae9/{before,after}/fixture/cold.json")
add(81, before["warm"]["startup"], after["warm"]["startup"], "ms", "热启动到探针首屏", source="desktop/proofae9/{before,after}/fixture/warm.json")
add(82, before["cold"].get("idleCorePercent", "N/A"), after["cold"].get("idleCorePercent", "N/A"),
    "%", "空闲CPU探针读数", source="desktop/proofae9/{before,after}/fixture/cold.json")
add(83, before["warm"].get("workingSet", "N/A"), after["warm"].get("workingSet", "N/A"),
    "bytes", "热启动空闲工作集", source="desktop/proofae9/{before,after}/fixture/warm.json")
add(84, {"first_working_bytes": before["ui"]["memory"][0]["working"],
         "last_working_bytes": before["ui"]["memory"][-1]["working"],
         "delta_bytes": before["ui"]["memory"][-1]["working"] - before["ui"]["memory"][0]["working"],
         "first_handles": before["ui"]["memory"][0]["handles"], "last_handles": before["ui"]["memory"][-1]["handles"]},
    {"first_working_bytes": after["ui"]["memory"][0]["working"],
     "last_working_bytes": after["ui"]["memory"][-1]["working"],
     "delta_bytes": after["ui"]["memory"][-1]["working"] - after["ui"]["memory"][0]["working"],
     "first_handles": after["ui"]["memory"][0]["handles"], "last_handles": after["ui"]["memory"][-1]["handles"]},
    "bytes/handles", "8轮页面往返前后工作集和句柄变化", source="desktop/proofae9/{before,after}/fixture/ui.json",
    reason="仅短时8轮差值，不构成长时间无泄漏证明")
for index, scope in [(85, "同步IO阻塞UI代码清单"), (86, "UI线程重活代码清单"), (87, "重复计算代码清单"),
                     (88, "事件订阅泄漏静态审计"), (89, "DispatcherTimer停用静态审计"), (90, "图片解码缓存策略代码清单")]:
    if static:
        value = static["items"][str(index)]
        if not value["findings"] or value["source_revision"] != AFTER_COMMIT:
            raise SystemExit(f"静态审查{index}缺少证据或版本不符")
        findings = {"finding_count": len(value["findings"]), "verdict": value["verdict"],
                    "findings": [{"file": finding["file"], "lines": finding["lines"], "note": finding["note"]} for finding in value["findings"]]}
        add(index, "N/A：未对8ce做同规格静态审查", findings, "finding", scope, "源码审查", f"review-ae9bd48/static.json#items.{index}", "仅对AE9源码的定向检查与风险清单，不构成运行态无阻塞/无泄漏结论")
    else:
        no_data(index, scope, "AE9静态审查结果文件尚未生成，不能以旧工作树审查替代",
                "review-ae9bd48/static.json", "需对ae9bd48源码运行定向rg/调用链审查并留档")
for index, key, scope in [(91, "save", "设置保存"), (92, "theme", "主题切换"), (93, "resize", "窗口缩放重排")]:
    add(index, median(before["ui"].get(key, [])), median(after["ui"].get(key, [])), "ms", scope,
        source="desktop/proofae9/{before,after}/fixture/ui.json")
add(94, {"width_px": before["ui"]["transitions"][0]["width"], "height_px": before["ui"]["transitions"][0]["height"]},
    {"width_px": after["ui"]["transitions"][0]["width"], "height_px": after["ui"]["transitions"][0]["height"]},
    "px", "探针视口尺寸；没有多DPI缩放/清晰度对照", "替代实测",
    "desktop/proofae9/{before,after}/fixture/ui.json", "视口尺寸不证明高DPI渲染性能")
add(95, median(before["ui"].get("theme", [])), median(after["ui"].get("theme", [])), "ms",
    "主题切换耗时（深浅切换具体方向未在探针标记）", "替代实测",
    "desktop/proofae9/{before,after}/fixture/ui.json", "无法从该值区分深色到浅色与浅色到深色")
no_data(96, "系统剪贴板粘贴响应", "探针测的是程序内部命令分发，未写入系统剪贴板后真实粘贴", "desktop/proofae9", "#16文件选择分发非剪贴板响应")
no_data(97, "文件粘贴导入速度", "没有用资源管理器复制文件并在应用内粘贴导入", "desktop/proofae9", "#21收卡元数据检测不等同粘贴导入")
no_data(98, "真实拖放全流程", "固定版探针无OS拖放事件注入及全流程时间戳", "desktop/proofae9", "#16/#17分发延迟仅作入口替代")
add(99, median(before["ui"].get("error", [])), median(after["ui"].get("error", [])), "ms",
    "异常日志写入耗时探针", source="desktop/proofae9/{before,after}/fixture/ui.json")
add(100, before["ui"]["exitMs"], after["ui"]["exitMs"], "ms", "桌面进程退出到完成", source="desktop/proofae9/{before,after}/fixture/ui.json")
add(101, {"copy_count": before["ui"]["copy"]["count"], "elapsed_ms": before["ui"]["copy"]["elapsed"],
          "max_ui_gap_ms": max(before["ui"]["copy"]["gaps"])},
    {"copy_count": after["ui"]["copy"]["count"], "elapsed_ms": after["ui"]["copy"]["elapsed"],
     "max_ui_gap_ms": max(after["ui"]["copy"]["gaps"])}, "count/ms", "320文件复制期间UI计时器响应替代后台阻塞验证",
    "替代实测", "desktop/proofae9/{before,after}/fixture/ui.json", "不是所有后台任务的通用证明")

ids = [row["id"] for row in rows]
if len(rows) != 103 or sorted(ids) != list(range(1, 104)):
    raise SystemExit(f"性能矩阵行数/编号异常：{len(rows)}，重复={sorted({i for i in ids if ids.count(i) > 1})}")
rows.sort(key=lambda item: item["id"])
for row in rows:
    if row["kind"] == "实测" and (row["before"] is None or row["after"] is None or "N/A" in str(row["before"]) or "N/A" in str(row["after"])):
        raise SystemExit(f"实测行{row['id']}含缺失值，不得假通过")
    if row["kind"] == "源码审查" and not isinstance(row["after"], dict):
        raise SystemExit(f"源码审查行{row['id']}缺少审查明细")
    if row["kind"] == "未测" and not row["reason"]:
        raise SystemExit(f"未测行{row['id']}缺少原因")
result = {
    "generated_at": datetime.datetime.now().astimezone().isoformat(),
    "code_before": BEFORE_COMMIT,
    "code_after": AFTER_COMMIT,
    "evidence_version": f"historical 103-item audit plus committed repair proof {final_fix['commit']}",
    "targeted_followup_commit": "35e9d3ec827704092be2b9014022afb7ad02a216",
    "final_fix_commit": final_fix["commit"],
    "final_fix_tree": final_fix["tree"],
    "final_commit_proof": "repair-final/final-proof.json",
    "rows": rows,
    "evidence": {
        "desktop_before": "desktop/proofae9/before/fixture",
        "desktop_after": "desktop/proofae9/after/fixture",
        "scroll_remeasurement_final_commit": final_fix["scroll"]["summary_path"],
        "scroll_fix_independent_pairs": "desktop/scroll-fix-abba/summary.json",
        "same_volume_move_fix": final_fix["benchmarks"]["same-volume-direction-move"]["manifest_path"],
        "suffix_sort_final_commit_test": final_fix["benchmarks"]["suffix-sort"]["manifest_path"],
        "final_commit_proof": "repair-final/final-proof.json",
        "ingest": "ingest-ae9bd48/summary.json",
        "timeline": "timeline-ae9bd48/summary.json",
        "encrypted": encrypted_path,
        "watermark_paired": "watermark-real-paired-ae9/summary.json",
        "watermark_single_revision_supplement": "watermark-real-samples-ae9bd48/summary.json",
        "static_review": "review-ae9bd48/static.json" if static else None,
    },
    "limitations": [
        "矩阵中的替代实测和单版本实测不等于代码版本前后性能差异。",
        "水印版本配对实样为25张不同哈希Windows Web图片，逐源名150个输出哈希比较一致；#42/#43是WinRT水印路径替代数据而非Sorter缩略图。",
        "review-ae9bd48/static.json 是固定版本只读源码定向检查清单，不构成全量穷尽、运行态无阻塞/无泄漏证明。",
    ],
}
(EVIDENCE / "performance-103-summary.json").write_text(json.dumps(result, ensure_ascii=False, indent=2), encoding="utf-8")
with (EVIDENCE / "performance-matrix-final.md").open("w", encoding="utf-8") as output:
    output.write("# 103项性能总表\n\n")
    output.write("优化前后列仅在同类、同版本基准下可比较；‘N/A’表示未测，不代表通过。\n\n")
    output.write("|编号|优化前|优化后/当前实测|单位|分类|范围|证据|未测原因/边界|\n|---:|---|---|---|---|---|---|---|\n")
    for row in rows:
        def fmt(value):
            return json.dumps(value, ensure_ascii=False, separators=(",", ":")) if isinstance(value, (dict, list)) else str(value)
        cells = [row["id"], fmt(row["before"]), fmt(row["after"]), row["unit"], row["kind"],
                 row["scope"], row["source"], row["reason"]]
        output.write("|" + "|".join(str(cell).replace("|", "\\|").replace("\n", " ") for cell in cells) + "|\n")

with (EVIDENCE / "performance-coverage.md").open("w", encoding="utf-8") as output:
    output.write("# 103项证据覆盖说明\n\n")
    output.write(f"历史基准前版本 `{BEFORE_COMMIT}`；原性能审计固定后版 `{AFTER_COMMIT}`；本次修复最终提交 `{final_fix['commit']}` tree `{final_fix['tree']}`。\n\n")
    output.write(f"本次修复性能与回归证据绑定提交 `{final_fix['commit']}`。第38项同卷整理样本数量按矩阵逐组列明；第40–41项为3个独立Release构建配对，均1000组、64帧、0→630px。\n\n")
    output.write("每项按矩阵中的分类区分实测、替代实测、单版本实测、源码审查和未测。未测原因与可用替代证据逐项列出；替代证据不代表目标功能已通过。\n\n")
    output.write("|编号|分类|范围|结论边界/未测原因|替代证据|\n|---:|---|---|---|---|\n")
    for row in rows:
        replacement = row["before"].get("replacement", "") if isinstance(row["before"], dict) else ""
        output.write(f"|{row['id']}|{row['kind']}|{row['scope']}|{row['reason']}|{replacement}|\n")
    output.write("\n## 已作废旧证据参考\n\n")
    output.write("以下文件只保留作历史记录，不用于本表结论：`performance-matrix.md`（旧矩阵字段映射）、`ingest/summary.json` 与 `timeline/summary.json`（旧工作树服务基准）、`watermark/summary.json` 及其 `final-before/final-after` 原始报告（旧版本标记/重复素材夹具）、`desktop/pair4`、`desktop/pair5`、`desktop/pair6` 与 `desktop/run1`–`run3`（旧工作树 UI/重复素材运行）。源码固定版 UI 只引用 `proofae9/{before,after}`；服务只引用 `ingest-ae9bd48`、`timeline-ae9bd48` 和 `watermark-real-samples-ae9bd48`。\n\n")
    output.write("开发期/静稳不合格ABBA均在目录`VOID.txt`标作废。第38项只引用final-proof.json所列最终提交原始样本报告；其中物理队列超阈的ABBA区块按整块排除。滚动三组配对汇总与最终提交SHA见`desktop/scroll-fix-abba/summary.json`。\n")
    output.write("## 旧失败运行日志\n\n")
    output.write("最终成功测试之外的失败构建/夹具尝试已集中移入 `obsolete/failed-runs/`，每份保留 SHA256，并由 `manifest.json` 逐文件标注作废原因。日志不得用于判定最终构建或功能回归通过。原加密草稿真实路径已从回归日志脱敏，计时和断言保持不变，见 `privacy-redaction.json`。\n")
    output.write("本次补证据的未完成探针尝试另有各自目录内 `VOID.txt` 标记，不得与指定清洁ABBA及`desktop/realScrollFinalFix/`证据混用。\n")
    output.write("\n## 原24项N/A逐项处置\n\n")
    output.write("旧清单来自本轮交接复核记录，非重新构造的旧JSON；24项为任一侧曾缺数的项目，不意味着当前均可判通过。\n\n")
    output.write("|原缺数编号|现分类|现处置|证据|\n|---:|---|---|---|\n")
    for index in [15, 16, 17, 28, 32, 33, 40, 41, 42, 43, 53, 54, 55, 59, 75, 81, 82, 83, 85, 86, 88, 89, 96, 97]:
        row = next(entry for entry in rows if entry["id"] == index)
        output.write(f"|{index}|{row['kind']}|{row['scope']}；{row['reason']}|{row['source']}|\n")

print("rows", len(rows), "measured", sum(row["kind"] == "实测" for row in rows),
      "substitute", sum(row["kind"] == "替代实测" for row in rows),
      "single_revision", sum(row["kind"] == "单版本实测" for row in rows),
      "source_review", sum(row["kind"] == "源码审查" for row in rows),
      "unmeasured", sum(row["kind"] == "未测" for row in rows))
