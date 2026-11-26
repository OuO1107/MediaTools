#!/usr/bin/env python3
"""素材续单静态验收：只解析源码与 diff，不构建、不运行应用或媒体链。"""

from __future__ import annotations

import argparse
import ast
import csv
import hashlib
import json
import os
from pathlib import Path
import re
import subprocess
import xml.etree.ElementTree as ET


ROOT = Path(__file__).resolve().parents[1]
SNAPSHOT = ROOT / "backups/tid-xc-mediatools-fix-1125-r2/entry-hashes.json"
FIXTURE = ROOT / "tools/fixtures/recognition-261125.csv"
PASS_COUNT = 0


def read(name: str) -> str:
    return (ROOT / name).read_text(encoding="utf-8-sig")


def require(condition: bool, message: str) -> None:
    global PASS_COUNT
    if not condition:
        raise AssertionError(message)
    PASS_COUNT += 1
    print("PASS", message)


def check_brackets(name: str) -> None:
    text = read(name)
    # 屏蔽注释、普通／逐字字符串和字符常量，再检查源码分隔符。
    masked = re.sub(
        r'//[^\n]*|/\*.*?\*/|@"(?:""|[^"])*"|"(?:\\.|[^"\\])*"|\'(?:\\.|[^\'\\])*\'',
        " ", text, flags=re.S,
    )
    stack = []
    pairs = {")": "(", "]": "[", "}": "{"}
    for char in masked:
        if char in "([{":
            stack.append(char)
        elif char in pairs:
            if not stack or stack.pop() != pairs[char]:
                raise AssertionError(f"源码括号不匹配：{name}")
    require(not stack, f"C# 分隔符检查：{name}（不代表 C# 编译通过）")


def check_base() -> None:
    snapshot = json.loads(SNAPSHOT.read_text())
    changed = []
    for name, digest in snapshot.items():
        path = ROOT / name
        if not path.exists() or hashlib.sha256(path.read_bytes()).hexdigest() != digest:
            changed.append(name)
    allowed = {
        "src/MediaTools.Modules/Sorter/Probing/ContainerHeaderProbe.cs",
        "src/MediaTools.Modules/Sorter/Probing/MediaProbeChain.cs",
        "src/MediaTools.Modules/Sorter/SorterService.cs",
        "src/MediaTools.Modules/Sorter/SorterModels.cs",
        "src/MediaTools.Modules/Scripts/sort_selected_folder_by_orientation.py",
        "src/MediaTools.Core/Platform/ExternalProcessRunner.cs",
        "src/MediaTools.App/Views/SorterView.cs",
        "src/MediaTools.App/MainWindow.cs",
        "src/MediaTools.App/App.cs",
        "src/MediaTools.App/MainWindow.cs",
        "src/MediaTools.Modules/Resolve/DraftDiscoveryService.cs",
        "tools/perf-baseline/Program.cs",
        "docs/PERF-IMPL-RESULT.md",
        "src/MediaTools.App/app.manifest",
        "src/MediaTools.App/MediaTools.App.csproj",
        "build.ps1",
    }
    require(set(changed) <= allowed, "开工后受跟踪改动均在续单文件清单内")
    manifest = ET.fromstring(read("src/MediaTools.App/app.manifest"))
    execution = manifest.find(".//{urn:schemas-microsoft-com:asm.v3}requestedExecutionLevel")
    project = ET.fromstring(read("src/MediaTools.App/MediaTools.App.csproj"))
    require(execution is not None and execution.get("level") == "asInvoker"
            and execution.get("uiAccess") == "false"
            and project.findtext(".//UACExecutionLevel") == "asInvoker",
            "二修权限合同：manifest／工程均为 asInvoker，uiAccess 保持 false")
    for name in changed:
        if name.endswith(".cs"):
            check_brackets(name)
    script = "src/MediaTools.Modules/Scripts/sort_selected_folder_by_orientation.py"
    for name in (script, "tools/verify_recognition_static.py"):
        compile(read(name), str(ROOT / name), "exec")
        require(True, f"Python compile：{name}（内存编译，无 pycache）")
    env = dict(os.environ, GIT_OPTIONAL_LOCKS="0")
    result = subprocess.run(["git", "diff", "--check"], cwd=ROOT, env=env, text=True, capture_output=True)
    require(result.returncode == 0, "git diff --check：退出 0" + result.stdout + result.stderr)


def check_a_p1() -> None:
    header = read("src/MediaTools.Modules/Sorter/Probing/ContainerHeaderProbe.cs")
    service = read("src/MediaTools.Modules/Sorter/SorterService.cs")
    chain = read("src/MediaTools.Modules/Sorter/Probing/MediaProbeChain.cs")
    script = read("src/MediaTools.Modules/Scripts/sort_selected_folder_by_orientation.py")
    require("videoTracks++ == 0" in header and "bestWidth" not in header, "ISO BMFF 固定第一视频轨，取消最大轨策略")
    require("result.Review = videoTracks > 0" in header and "header.Review" in service,
            "首轨异常 Review 可穿过 ffprobe 回落保留")
    require("result = new MediaProbeResult();" not in chain, "探测链未清空异常原因")
    require("w == 1073741824" in header and "version != 0 && version != 1" in header,
            "tkhd 版本与 2.30 矩阵常量断言")
    require("state.Valid = trackType == 1 && supported" in header and "ref displayWidth, ref displayHeight" in header,
            "MKV 首轨标记与显示字段逐轨隔离")
    require("file.DisplayWidth > 0 ? file.DisplayWidth : file.Width" in service,
            "分类保留容器显示尺寸")
    require("-select_streams v:0" in service and '"v:0"' in script,
            "C#／Python ffprobe 均选择第一视频流")
    require("sample_aspect_ratio,display_aspect_ratio" in service and "sample_aspect_ratio,display_aspect_ratio" in script,
            "两条 ffprobe 链均请求像素／显示比例")
    require("result.TimedOut || result.Failure" in service and "JsonDocument.Parse" in service,
            "ffprobe 失败分类与结构化 JSON 解析已接线")
    classification = next(node for node in ast.parse(script).body
                          if isinstance(node, ast.FunctionDef) and node.name == "classify_with_mode")
    require("CAP_PROP_ORIENTATION_AUTO" in script
            and any(isinstance(node, ast.Call) and isinstance(node.func, ast.Name)
                        and node.func.id == "detect_content_axis" for node in ast.walk(classification)),
            "C3-01 准确分类调用内容链，取帧仍关闭自动旋转")
    tree = ast.parse(script)
    function = next(node for node in tree.body if isinstance(node, ast.FunctionDef) and node.name == "emit_identify_json")
    names = {node.id for node in ast.walk(function) if isinstance(node, ast.Name)}
    require(not names & {"write_report", "execute_plan", "delete_verified_originals"}, "Identify JSON 入口不调用写入／删除入口")


def check_v_p0() -> None:
    service = read("src/MediaTools.Modules/Sorter/SorterService.cs")
    view = read("src/MediaTools.App/Views/SorterView.cs")
    script = read("src/MediaTools.Modules/Scripts/sort_selected_folder_by_orientation.py")
    models = read("src/MediaTools.Modules/Sorter/SorterModels.cs")
    tree = ast.parse(script)
    constants = {node.targets[0].id: ast.literal_eval(node.value) for node in tree.body
                 if isinstance(node, ast.Assign) and isinstance(node.targets[0], ast.Name)
                 and node.targets[0].id in {"MIN_WORKERS", "MAX_WORKERS"}}
    require(constants == {"MIN_WORKERS": 1, "MAX_WORKERS": 32}, "Python 并发范围静态求值为 1–32")
    require("value <= 32" in view and "Math.Min(options.Workers, 32)" in service,
            "UI／C#／Python 共用 1–32 并发口径")
    require("Parallel.For(0, pending.Count" in service and service.count("IdentifyFiles(root, files,") >= 3,
            "Scan／Preview／RunNative 共用有界并行识别入口")
    require(view.count("delegate { return _cancelRequested; }") >= 3,
            "UI 扫描／预览／整理均传取消函数")
    require("summary.Files.AddRange(files)" in service and "List<MediaFile> Files" in models,
            "ScanSummary 保存逐文件识别结果")
    probe = next(node for node in tree.body if isinstance(node, ast.FunctionDef) and node.name == "probe_video")
    calls = [node for node in ast.walk(probe) if isinstance(node, ast.Call)]
    require(any(any(kw.arg == "timeout" and isinstance(kw.value, ast.Constant) and kw.value.value == 15
                    for kw in node.keywords) for node in calls), "Python 单文件 ffprobe 超时为 15 秒")
    require("120000" in service and "process.Kill();" in service, "Python 准确链有 120 秒无进度终止守卫")
    require("_THREAD_STATE.classifiers = classifiers" in script and "preflight_error = preflight_accurate_mode()" in script,
            "OpenCV 整批预检且分类器按工作线程复用")
    require("enumerateTimer.Elapsed" in service and "identifyTimer.Elapsed" in service,
            "枚举与识别阶段分别记录耗时")


def check_v_p1() -> None:
    service = read("src/MediaTools.Modules/Sorter/SorterService.cs")
    script = read("src/MediaTools.Modules/Scripts/sort_selected_folder_by_orientation.py")
    runner = read("src/MediaTools.Core/Platform/ExternalProcessRunner.cs")
    discovery = read("src/MediaTools.Modules/Resolve/DraftDiscoveryService.cs")
    perf = read("tools/perf-baseline/Program.cs")
    key = re.search(r"record struct ProbeCacheKey\((.*?)\);", service, re.S)
    require(key is not None and all(name in key.group(1) for name in
            ["Path", "Length", "LastWriteUtcTicks", "Mode", "Samples", "Detector", "Tools"]),
            "缓存键包含路径、长度、mtime、模式、采样数、探测器与工具标识")
    require("private readonly Dictionary<ProbeCacheKey" in service and "ClearSessionCache" in service,
            "缓存属于服务会话，提供冷扫清空入口")
    require("_cachedPaths.Remove(path)" in service and "LastCacheInvalidations = invalidated" in service,
            "增删改／模式变更会淘汰旧缓存，并单独统计失效")
    identify_source, identify_body = csharp_method(service, "IdentifyFiles")
    require("string tools = ToolFingerprint(ffprobe);" in identify_body
            and 'if (options.OrientationMode == 1) tools += "|" + ToolFingerprint(python)' in identify_source
            and "script-unconfirmed" in identify_source and '"dual-mode-content-v5"' in service,
            "C3-02 缓存绑定实际工具和脚本，策略版本使旧全人工/元数据结论失效")
    require("FileShare.Read)" in service and "!file.Review" in service and "tools.Contains(\"unconfirmed\"" in service,
            "活动写入／未确认属性／Review 结果不入缓存")
    require(len(re.findall(r"if \((?:!file.Review && )?!SourceMatches\(file\)\)", service)) >= 4 and "source_matches_plan(plan)" in script,
            "预览、原生写入、准确交接及 Python 复制／删除前均核对源状态")
    require("--sources-stdin" in service and '"--sources-stdin"' in script
            and "--identified-stdin" in service and '"--identified-stdin"' in script,
            "只读未命中子集与已识别执行清单的双端协议一致")
    require("psi.RedirectStandardInput = true" in runner and "encoding=\"utf-8\"" in script,
            "清单经 UTF-8 标准输入交接，不落临时文件")
    require("RESULT:" in service and "RESULT:" in script and "receivedSummary" in service,
            "准确执行通过本次结构化结果回报，不复用旧 CSV 统计")
    require("expected == RecognitionSignature(result.Files)" in perf,
            "预览逐文件集合／分类签名也参与同集对照")
    require("timelineNames[projectRoot] = names" in discovery and "CollectTimelineNames" in discovery
            and "Regex.Matches" not in discovery, "同次草稿扫描按工程只解析一次清单，id/name 同对象关联")
    require("--recognition-root" in perf and '"session-cold", "session-warm"' in perf
            and "Run-identify-only" in perf and "p95_ms" in perf,
            "现有性能工具扩展冷暖、预览、执行识别段和 p50/p95 输出")
    tree = ast.parse(script)
    main = next(node for node in tree.body if isinstance(node, ast.FunctionDef) and node.name == "main")
    branches = [node for node in main.body if isinstance(node, ast.If) and ast.unparse(node.test) == "args.identify_json"]
    require(any(any(isinstance(node, ast.Return) for node in branch.body) for branch in branches),
            "只读识别分支在执行／报告写入前返回")


def csharp_block_end(masked: str, start: int) -> int:
    depth = 0
    for index in range(start, len(masked)):
        if masked[index] == "{":
            depth += 1
        elif masked[index] == "}":
            depth -= 1
            if depth == 0:
                return index
    raise AssertionError("F1 检查无法确定 C# 代码块边界")


def csharp_method(source: str, name: str, signature: str = "") -> tuple[str, str]:
    # 保持偏移不变，防止注释、日志字符串中的守卫文字冒充可执行条件。
    masked = re.sub(
        r'//[^\n]*|/\*.*?\*/|@"(?:""|[^"])*"|"(?:\\.|[^"\\])*"|\'(?:\\.|[^\'\\])*\'',
        lambda match: " " * len(match.group()), source, flags=re.S,
    )
    pattern = rf"\b(?:public|private)\s+(?:static\s+)?[\w<>]+\s+{name}\s*\(([^{{}};]*)\)\s*\{{"
    matches = [match for match in re.finditer(pattern, masked) if signature in match.group(1)]
    if len(matches) != 1:
        raise AssertionError(f"F1 检查要求唯一的 C# 方法：{name} / {signature}")
    start = matches[0].end() - 1
    end = csharp_block_end(masked, start)
    return source[start + 1:end], masked[start + 1:end]


def target_write_branch(masked: str) -> str:
    match = re.search(
        r"\bstring\s+target\s*=\s*BuildDestination\(file\);\s*"
        r"(?:bool\s+categoryReady\s*=\s*false;\s*)?"
        r"if\s*\(string.IsNullOrEmpty\(target\)\)\s*\{\s*result.Review\+\+;\s*\}\s*else\s*\{",
        masked,
    )
    if match is None:
        return ""
    start = match.end() - 1
    return masked[start + 1:csharp_block_end(masked, start)]


def python_if(function: ast.FunctionDef, expression: str) -> ast.If | None:
    expected = ast.dump(ast.parse(expression, mode="eval").body)
    return next((node for node in ast.walk(function)
                 if isinstance(node, ast.If) and ast.dump(node.test) == expected), None)


def python_statement(branch: ast.If | None, statement: str) -> bool:
    expected = ast.dump(ast.parse(statement).body[0])
    return branch is not None and any(ast.dump(node) == expected for node in branch.body)


def check_f1() -> None:
    service = read("src/MediaTools.Modules/Sorter/SorterService.cs")
    script = read("src/MediaTools.Modules/Scripts/sort_selected_folder_by_orientation.py")
    _, destination = csharp_method(service, "BuildDestination")
    require(re.match(r"\s*if\s*\(file.Review\s*\|\|\s*file.Category\s*==\s*MediaOrientation.Review\)"
                     r"\s*return\s+string.Empty;", destination) is not None,
            "F1 公共目标入口先拦布尔 Review，Unknown／图片／有效分类均不能绕过")
    _, preview = csharp_method(service, "Preview", "ToolStatus python")
    _, native = csharp_method(service, "RunNative")
    accurate_source, accurate = csharp_method(service, "RunAccurate")
    preview_branch = target_write_branch(preview)
    native_branch = target_write_branch(native)
    require("willAdd++;" in preview_branch and "File.Exists(target)" in preview_branch
            and not re.search(r"File\.(?:Copy|Move)\(|Directory.CreateDirectory\(", preview),
            "F1 Preview 空目标只计 Review，目标检查／将新增均在非空分支")
    require(native.count("File.Copy(") == native_branch.count("File.Copy(") == 1
            and native.count("Directory.CreateDirectory(") == native_branch.count("Directory.CreateDirectory(") == 1,
            "F1 RunNative 全部复制／建分类目录均在 Review 空目标门控之后")
    require('category = file.Review ? "review" : file.Category.ToString().ToLowerInvariant()' in accurate_source
            and "review = file.Review" in accurate
            and accurate.index("review = file.Review") < accurate.index("ExternalProcessRunner.RunStreaming(")
            and "--execute --identified-stdin" in accurate_source,
            "F1 准确交接在启动执行前保留布尔 Review，并将分类归一为 review")

    tree = ast.parse(script)
    functions = {node.name: node for node in tree.body if isinstance(node, ast.FunctionDef)}
    make_plan = next(node for node in functions["build_plan"].body
                     if isinstance(node, ast.FunctionDef) and node.name == "make_plan")
    inherited = python_if(make_plan, 'inherited.get("review") or category not in {*CATEGORY_NAMES, "image"}')
    review_plan = python_if(make_plan, 'category == "review"')
    require(python_statement(inherited, 'category = "review"')
            and review_plan is not None and inherited.lineno < review_plan.lineno,
            "F1 Python 已识别清单的布尔 Review 在规划目标前强制转 review")
    require(python_statement(review_plan, "destination = source")
            and python_statement(review_plan, 'status = "manual_review_original_kept"'),
            "F1 Python review 规划目标保持源路径，并设置原位保留状态")
    copy_plan = next(node for node in functions["execute_plan"].body
                     if isinstance(node, ast.FunctionDef) and node.name == "copy_plan")
    copy_guard = python_if(copy_plan, 'plan.status == "manual_review_original_kept" or plan.source == plan.destination')
    copy_writes = [node.lineno for node in ast.walk(copy_plan) if isinstance(node, ast.Call)
                   and ast.unparse(node.func) in {"plan.destination.parent.mkdir", "shutil.copy2"}]
    require(python_statement(copy_guard, "return plan") and len(copy_writes) == 2
            and copy_guard.end_lineno < min(copy_writes),
            "F1 Python 复制出口遇 Review 直接返回，早于 mkdir／copy2")
    delete_plan = functions["delete_verified_originals"]
    delete_guard = python_if(delete_plan, 'plan.category in {"review", "unknown"} or not is_video(plan.source)')
    deletes = [node.lineno for node in ast.walk(delete_plan) if isinstance(node, ast.Call)
               and ast.unparse(node.func) == "plan.source.unlink"]
    require(python_statement(delete_guard, "continue") and len(deletes) == 1
            and delete_guard.end_lineno < deletes[0],
            "F1 Python 删除出口遇 Review 直接 continue，早于原件 unlink")
    require(all(body.index("Enumerate(root,") < body.index("IdentifyFiles(root, files,")
                for body in (preview, native, accurate)) and "!file.Review" in service,
            "F1 Preview→Run 各自重新枚举／识别，Review 不入会话缓存")
    require("if (categoryReady && !options.DeleteOriginalsAfterVerify)" in service
            and "ArchiveClassifiedOriginal(file, target, log)" in service
            and "File.Move(file.Path, archive)" in service
            and not any(isinstance(node, ast.Call) and isinstance(node.func, ast.Attribute)
                        and node.func.attr in {"move", "rename", "replace"}
                        and node.lineno < functions["archive_classified_original"].lineno
                        for node in ast.walk(tree)),
            "C#原素材仅在分类副本就绪且删除关闭后归置；Review不会移动")


def check_b1() -> None:
    app = read("src/MediaTools.App/App.cs")
    window = read("src/MediaTools.App/MainWindow.cs")
    service = read("src/MediaTools.Modules/BossKey/BossKeyService.cs")
    snapshot = json.loads(SNAPSHOT.read_text())
    hidden_start = app.index("if (startMinimized || settings.Startup.StartMinimized)")
    hidden_end = app.index("ShowTrayHint();", hidden_start)
    hidden = app[hidden_start:hidden_end]
    require("new WindowInteropHelper(window).EnsureHandle()" in hidden
            and hidden.index("EnsureHandle()") < hidden.index("window.Hide();"),
            "隐藏启动先建 HWND，再沿用 Hide，不要求先打开软件窗口")
    require(app.index("window.SourceInitialized +=") < hidden_start
            and "StartBossKeyRebindTimer();" in app,
            "建句柄之前已订阅启动重绑与定时器回调")
    require("_source.AddHook(WndProc)" in window and "RegisterHotkey(_windowHandle)" in window,
            "沿用既有 WndProc 与全局快捷键注册链")
    require("window.Show();" in app[hidden_end:] and "Win32.RegisterHotKey" in service,
            "正常显示分支与既有热键实现仍存在")
    startup = "src/MediaTools.Core/Shell/StartupService.cs"
    require(hashlib.sha256((ROOT / startup).read_bytes()).hexdigest() == snapshot[startup],
            "StartupService 与开工逐字相同，未改自启／提权模型")


def classifier_namespace(script: str, detector) -> dict:
    """仅静态提取分类纯函数，注入探测哨兵；不导入媒体模块、不运行媒体或文件链。"""
    tree = ast.parse(script)
    names = {"classify", "requires_content_analysis", "classify_with_mode"}
    nodes = [node for node in tree.body if isinstance(node, ast.FunctionDef) and node.name in names]
    future = ast.ImportFrom(module="__future__", names=[ast.alias(name="annotations")], level=0)
    module = ast.fix_missing_locations(ast.Module(body=[future, *nodes], type_ignores=[]))
    namespace = {"detect_content_axis": detector}
    exec(compile(module, "<静态提取分类函数>", "exec"), namespace)
    return namespace


def content_gate() -> object:
    """静态求值 C# 含糊条件。仅允许布尔／比较表达式，不执行程序集。"""
    service = read("src/MediaTools.Modules/Sorter/SorterService.cs")
    _, body = csharp_method(service, "RequiresContentAnalysis")
    match = re.fullmatch(r"\s*return\s+(.*?);\s*", body, re.S)
    if match is None:
        raise AssertionError("二修 C# 内容分析条件必须是单一布尔返回式")
    expression = match.group(1).replace("string.IsNullOrEmpty(file.Error)", "(not error)")
    expression = expression.replace("false", "False").replace("true", "True")
    expression = expression.replace("MediaOrientation.Square", "'square'")
    for field, name in [("IsVideo", "is_video"), ("Review", "review"), ("Category", "category"), ("DisplayWidth", "width"),
                        ("DisplayHeight", "height"), ("Rotation", "rotation")]:
        expression = expression.replace("file." + field, name)
    expression = expression.replace("&&", " and ").replace("||", " or ")
    expression = " ".join(re.sub(r"!(?!=)", "not ", expression).split())
    tree = ast.parse(expression, mode="eval")
    allowed = (ast.Expression, ast.BoolOp, ast.UnaryOp, ast.Compare, ast.Name, ast.Constant,
               ast.And, ast.Or, ast.Not, ast.Eq, ast.NotEq, ast.Gt, ast.GtE, ast.Lt, ast.LtE, ast.Load)
    if not all(isinstance(node, allowed) for node in ast.walk(tree)):
        raise AssertionError("二修 C# 条件出现未允许的表达式")
    return compile(tree, "<C# 含糊条件静态求值>", "eval")


def check_r2() -> None:
    script = read("src/MediaTools.Modules/Scripts/sort_selected_folder_by_orientation.py")
    service = read("src/MediaTools.Modules/Sorter/SorterService.cs")
    with FIXTURE.open(encoding="utf-8", newline="") as handle:
        rows = list(csv.DictReader(handle))
    require(len(rows) == 48 and len({row["source_name"] for row in rows}) == 48,
            "二修固定夹具：48 条元数据，来源文件名唯一")
    require(sum(row["expected_category"] == "horizontal" for row in rows) == 33
            and sum(row["expected_category"] == "vertical" for row in rows) == 15,
            "二修夹具期望：33 横版／15 竖版，rot0／rot90 分别定案")
    require(sum(row["original_conflict"] == "1" for row in rows) == 8,
            "二修夹具包含原 8 条 accurate mode conflict")

    calls = []

    def confirm_metadata(path, samples, rotation):
        calls.append(path)
        return rotation in {90, 270}, rotation, 100.0, ""

    functions = classifier_namespace(script, confirm_metadata)
    gate = content_gate()
    fast, visual, reviews, conflicts = 0, 0, 0, 0
    for row in rows:
        width, height, rotation = (int(row[key]) for key in ("width", "height", "rotation"))
        result = functions["classify_with_mode"](Path(row["source_name"]), width, height, rotation, "accurate", 5)
        needs_visual = eval(gate, {"__builtins__": {}}, {
            "is_video": True, "review": False, "error": "", "category": result[0],
            "width": int(row["display_width"]), "height": int(row["display_height"]), "rotation": rotation})
        fast_result = functions["classify_with_mode"](Path(row["source_name"]), width, height, rotation, "fast", 5)
        fast += fast_result[0] == row["expected_category"]
        visual += needs_visual
        reviews += result[0] == "review"
        conflicts += row["original_conflict"] == "1" and result[0] == "review"
        require(result[:3] == (row["expected_category"], int(row["display_width"]), int(row["display_height"]))
                and result[3] == "visual_agrees_metadata_v5" and not result[-1] and needs_visual
                and fast_result[0] == row["expected_category"] and len(calls) == visual,
                "C3-03 准确全量核查/快速零核查，明确一致可归类：" + row["source_name"])
    require((fast, visual, reviews, conflicts, len(calls)) == (48, 48, 0, 0, 48),
            "C3-04 48条静态注入一致内容结论：准确48次核查，快速0次；非真实媒体计时")
    cases = [
        ({"is_video": True, "category": "horizontal"}, True),
        ({"is_video": True, "category": "vertical"}, True),
        ({"is_video": True, "category": "square"}, True),
        ({"is_video": True, "category": "review"}, True),
        ({"is_video": False, "category": "image"}, False),
    ]
    require(all(eval(gate, {"__builtins__": {}}, values) == expected for values, expected in cases),
            "C3-05 C# 全视频候选门不再筛形状，图片不进内容链")

    # 用同一哨兵静态回放旧函数，确认夹具会暴露改前每条都抽帧的路径。
    before = ROOT / "src/MediaTools.Modules/Scripts/backups/tid-xc-mediatools2-1125-r2/sort_selected_folder_by_orientation.py"
    if not before.exists():
        result = subprocess.run(["git", "show", "e6c11d8:src/MediaTools.Modules/Scripts/sort_selected_folder_by_orientation.py"],
                                cwd=ROOT, text=True, capture_output=True, check=True)
        original = result.stdout
    else:
        original = before.read_text(encoding="utf-8-sig")
    calls = []

    def old_detector(*args):
        calls.append(args)
        return False, 0, 100.0, ""

    old = classifier_namespace(original, old_detector)
    for row in rows:
        old["classify_with_mode"](Path(row["source_name"]), *(int(row[k]) for k in ("width", "height", "rotation")), "accurate", 5)
    require(len(calls) == 48, "二修改前路径静态回放：快速链0／内容分析48")

    # 相反视觉、低置信和缺 OpenCV 均要经过内容链，再明确转人工。
    scenarios = [(True, 90, 1000.0, ""), (None, 0, 0.0, "accurate mode low confidence"),
                 (None, 0, 0.0, "accurate mode unavailable: OpenCV import failed")]
    for scenario in scenarios:
        calls = []

        def detector(*args):
            calls.append(args)
            return scenario

        current = classifier_namespace(script, detector)
        result = current["classify_with_mode"](Path("明确元数据.mp4"), 1920, 1080, 0, "accurate", 5)
        expected = "visual_conflict_review" if scenario[0] is True else (
            "accurate_unavailable_review" if "unavailable" in scenario[-1] else "visual_low_confidence_review")
        require(result[0] == "review" and result[3] == expected and result[-1] and len(calls) == 1,
                "C3-06 准确核查后的矛盾/低置信/不可用分别标因：" + (scenario[-1] or "相反视觉"))

    calls = []

    def ambiguous_detector(*args):
        calls.append(args)
        return None, 0, 0.0, "accurate mode low confidence"

    current = classifier_namespace(script, ambiguous_detector)
    result = current["classify_with_mode"](Path("含糊方形.mp4"), 1080, 1080, 0, "accurate", 5)
    require(result[0] == "review" and len(calls) == 1,
            "C3-07 方形也核查，低置信原位待确认")
    require(current["classify_with_mode"](Path("已旋转方形.mp4"), 1080, 1080, 90, "accurate", 5)[0] == "review"
            and len(calls) == 2, "C3-08 已旋转方形也核查，不按旋转跳过")
    require(current["classify_with_mode"](Path("无尺寸.mp4"), None, None, 0, "accurate", 5)[0] == "review"
            and current["classify_with_mode"](Path("异常旋转.mp4"), 1920, 1080, 45, "accurate", 5)[0] == "review"
            and len(calls) == 4, "C3-09 缺尺寸/异常旋转也入核查，仍不得自动定案")

    _, identify = csharp_method(service, "IdentifyFiles")
    require(identify.index("RequiresContentAnalysis(file)") < identify.index("IdentifyAccurate(root, ambiguous,")
            < identify.index("HoldForContentReview(file)")
            and re.search(r"if\s*\(!accurateRequested\)\s*Probe\(file,", identify) is not None,
            "C3-10 C# 快速才走元数据，准确先全量核查，链不可用才全人工兜底")
    candidate = re.search(r"foreach\s*\(MediaFile file in pending\)\s*if\s*\(RequiresContentAnalysis\(file\)\)\s*ambiguous.Add\(file\);", identify)
    require(candidate is not None and "foreach (MediaFile file in ambiguous)" in identify,
            "C3-11 准确候选包含全部未命中视频，失败兜底覆盖同一集合")
    _, destination = csharp_method(service, "BuildDestination")
    require(re.search(r"if\s*\(file.Category\s*==\s*MediaOrientation.Unknown\)\s*return string.Empty;", destination) is not None,
            "二修 Unknown 即使漏带 Review 也无目标目录")
    tree = ast.parse(script)
    functions_ast = {node.name: node for node in tree.body if isinstance(node, ast.FunctionDef)}
    require(not any(isinstance(node, ast.Call) and isinstance(node.func, ast.Name)
                    and node.func.id in {"preflight_accurate_mode", "ensure_content_analysis_ready"}
                    for node in ast.walk(functions_ast["build_plan"]))
            and any(isinstance(node, ast.Call) and isinstance(node.func, ast.Name)
                    and node.func.id == "ensure_content_analysis_ready"
                    for node in ast.walk(functions_ast["detect_content_axis"])),
            "C3-12 OpenCV 预检延迟至内容入口，快速模式不导入/预热")
    make_plan = next(node for node in functions_ast["build_plan"].body
                     if isinstance(node, ast.FunctionDef) and node.name == "make_plan")
    unknown = python_if(make_plan, 'error or category == "unknown"')
    require(python_statement(unknown, 'category = "review"'),
            "二修 Python Unknown 统一为 Review，复用原位目标和复制／删除守卫")
    copy_plan = next(node for node in functions_ast["execute_plan"].body
                     if isinstance(node, ast.FunctionDef) and node.name == "copy_plan")
    category_guard = python_if(copy_plan, 'plan.category in {"review", "unknown"}')
    require(python_statement(category_guard, 'keep_plan_for_review(plan, plan.error)')
            and python_statement(category_guard, "return plan")
            and python_statement(functions_ast["keep_plan_for_review"], "plan.destination = plan.source"),
            "二修陈旧计划的 Review／Unknown 在复制出口也强制原位保留")
    require("UAC:            asInvoker" in read("build.ps1"),
            "二修构建报告同步默认权限口径")
    # B1 启动／热键模块仍与 e6c11d8 逐字相同；MainWindow 仅新增独立 Shell-drop 路由，
    # 其中源初始化和 WM_HOTKEY 原有片段必须保持原序与原文。
    protected = ["src/MediaTools.App/App.cs", "src/MediaTools.Modules/BossKey/BossKeyService.cs",
                 "src/MediaTools.Core/Shell/StartupService.cs"]
    unchanged = all(subprocess.run(["git", "diff", "e6c11d8", "--", name], cwd=ROOT,
                                  capture_output=True, text=True, check=True).stdout == "" for name in protected)
    original_window = subprocess.run(["git", "show", "e6c11d8:src/MediaTools.App/MainWindow.cs"],
                                     cwd=ROOT, capture_output=True, text=True, check=True).stdout
    original_init, _ = csharp_method(original_window, "OnSourceInitialized")
    current_init, _ = csharp_method(read("src/MediaTools.App/MainWindow.cs"), "OnSourceInitialized")
    original_wndproc, _ = csharp_method(original_window, "WndProc")
    current_wndproc, _ = csharp_method(read("src/MediaTools.App/MainWindow.cs"), "WndProc")
    hotkey = r"if\s*\(msg\s*==\s*WM_HOTKEY.*?return\s+IntPtr\.Zero;\s*}"
    before_hotkey = re.search(hotkey, original_wndproc, re.S)
    after_hotkey = re.search(hotkey, current_wndproc, re.S)
    require(unchanged and before_hotkey is not None and after_hotkey is not None
            and before_hotkey.group() == after_hotkey.group()
            and current_init.index("_source.AddHook(WndProc)") < current_init.index("DragAcceptFiles")
            < current_init.index("_context.BossKey.RegisterHotkey(_windowHandle)"),
            "三修管理员拖放不改 manifest/权限；老板键注册与原WM_HOTKEY分支逐字保留")
    print("路径统计（静态注入，非真实媒体）：准确内容48/快速内容0；真实矛盾夹具另行实测。")



def check_r3() -> None:
    script = read("src/MediaTools.Modules/Scripts/sort_selected_folder_by_orientation.py")
    service = read("src/MediaTools.Modules/Sorter/SorterService.cs")
    tree = ast.parse(script)
    funcs = {node.name: node for node in tree.body if isinstance(node, ast.FunctionDef)}
    module_constants = {node.targets[0].id: ast.literal_eval(node.value) for node in tree.body
                        if isinstance(node, ast.Assign) and isinstance(node.targets[0], ast.Name)
                        and node.targets[0].id in {"IMAGE_EXTENSIONS", "CATEGORY_NAMES"}}
    require(len(module_constants["IMAGE_EXTENSIONS"]) == 20, "三修保留全部20种图片／RAW后缀")
    folder_ns = dict(module_constants)
    exec(compile(ast.fix_missing_locations(ast.Module(body=[funcs["is_category_folder"]], type_ignores=[])),
                 "<目录跳过静态求值>", "exec"), folder_ns)
    folder = folder_ns["is_category_folder"]
    for ext in sorted(module_constants["IMAGE_EXTENSIONS"]):
        require(folder(ext[1:], "261126") and folder("261126" + ext[1:].upper(), "261126")
                and not folder("my" + ext[1:], "261126"), "三修旧／新图片目录跳过且不误跳普通目录：" + ext)
    require(folder("261126横版素材", "261126") and folder("261126竖版素材", "261126"),
            "三修新视频归类目录仍在二次扫描时跳过")
    make = next(node for node in funcs["build_plan"].body if isinstance(node, ast.FunctionDef))
    calls = {ast.unparse(node.func) for node in ast.walk(make) if isinstance(node, ast.Call)}
    require("probe_video" in calls and "classify_with_mode" in calls
            and not calls & {"detect_content_axis", "ensure_content_analysis_ready"},
            "C3-13 Python规划恢复元数据读取，内容核查由模式分类函数统一分流")
    require('destination = group_folder / (group_folder.name + category_name)' in script,
            "三修Python目录名使用实际批次文件夹名＋归类名")
    _, destination = csharp_method(service, "BuildDestination")
    require("batchName + categoryName" in destination and "file.GroupFolder" in destination,
            "三修C#分类目录也位于批次内，使用批次名＋归类名")
    require(re.search(r"if \(file.IsVideo && file.Category == MediaOrientation.Image\) return string.Empty;", destination) is not None
            and re.search(r"if \(file.IsVideo\) return string.Empty;", destination) is None,
            "C3-14 C#目标出口允许有效视频，仍拒绝视频伪装图片")
    _, run = csharp_method(service, "Run")
    require("RunAccurate(" in run and "RunNative(" in run
            and "options.OrientationMode == 1" in run and "准确模式内容核查不可用" in service,
            "C3-15 整理恢复准确执行链，缺依赖显式回退视频全人工")
    _, identify = csharp_method(service, "IdentifyFiles")
    require("file.SourceStateKnown = TryReadSourceState" in identify
            and "!file.IsVideo && TryReadSourceState" not in identify,
            "C3-16 两种模式的待写视频恢复源状态校验，图片保护保留")
    require("reviews <= 5" in identify and "reviews > 5" in identify,
            "三修日志最多展开5条Review，全部明细仍在CSV")
    require("搬运阶段耗时" in service and "enumerateTimer.Elapsed" in service and "identifyTimer.Elapsed" in service,
            "三修枚举／识别／搬运三段计时均有真实Stopwatch日志")
    require('new Regex("^\\\\d{4,6}$")' in service and 'default=r"^\\d{4,6}$"' in script,
            "三修六位日期261126可被两端自动分组")
    _, skip = csharp_method(service, "IsCategoryFolder")
    require("batchName + category" in skip and "StringComparison.OrdinalIgnoreCase" in skip,
            "三修C#跳过批次前缀图片目录，按父目录精确匹配")
    copy_plan = next(node for node in funcs["execute_plan"].body if isinstance(node, ast.FunctionDef))
    guard = next(node for node in copy_plan.body if isinstance(node, ast.If)
                 and ast.unparse(node.test).startswith("is_video(plan.source)"))
    require(python_statement(guard, "return plan") and 'visual_agrees_metadata_v5' in ast.unparse(guard.test)
            and 'plan.category not in' in ast.unparse(guard.test),
            "C3-17 Python复制出口允许有效视频，拒绝伪造image和陈旧识别来源")
    delete_guard = python_if(funcs["delete_verified_originals"], 'plan.orientation_source not in {"metadata", "visual_agrees_metadata_v5"}')
    require(python_statement(delete_guard, "continue"), "C3-18 删除出口按有效识别来源收窄，Review守卫仍优先")
    calls = []

    def opposite_content(path, samples, rotation):
        calls.append(path)
        return rotation not in {90, 270}, 90, 100.0, ""

    namespace = classifier_namespace(script, opposite_content)
    for mode in ("fast", "accurate"):
        for rotation in (0, 90, 180, 270):
            result = namespace["classify_with_mode"](Path("横竖矛盾.mp4"), 1920, 1080, rotation, mode, 5)
            expected = "review" if mode == "accurate" else "vertical" if rotation in {90, 270} else "horizontal"
            require(result[0] == expected and (bool(result[-1]) if mode == "accurate" else not result[-1])
                    and len(calls) == ((0, 90, 180, 270).index(rotation) + 1 if mode == "accurate" else 0),
                    f"C3-19 相反内容：准确转Review/快速按元数据/旋转{rotation}：{mode}")


def check_c2() -> None:
    window = read("src/MediaTools.App/MainWindow.cs")
    service = read("src/MediaTools.Modules/Sorter/SorterService.cs")
    models = read("src/MediaTools.Modules/Sorter/SorterModels.cs")
    script = read("src/MediaTools.Modules/Scripts/sort_selected_folder_by_orientation.py")
    manifest = ET.fromstring(read("src/MediaTools.App/app.manifest"))
    project = ET.fromstring(read("src/MediaTools.App/MediaTools.App.csproj"))
    level = manifest.find(".//{urn:schemas-microsoft-com:asm.v3}requestedExecutionLevel")
    require(level is not None and level.get("level") == "asInvoker"
            and project.findtext(".//UACExecutionLevel") == "asInvoker",
            "C2保持当前asInvoker声明不变，不以降权换取拖放")
    require("AllowDrop = true" in window and "PreviewDragOver += OnFileDragOver" in window
            and "PreviewDrop += OnFileDrop" in window and "e.Data.GetDataPresent(DataFormats.FileDrop)" in window,
            "C2保留既有WPF/OLE文件拖放接收链")
    require("ChangeWindowMessageFilterEx" in window and "0x0233" in window and "0x004A" in window
            and "0x0049" in window and "MSGFLT_ALLOW" in window and "DragAcceptFiles(_windowHandle, true)" in window,
            "C2仅为当前HWND放行Shell文件拖放消息并登记HDROP")
    source_init, _ = csharp_method(window, "OnSourceInitialized")
    _, wndproc = csharp_method(window, "WndProc")
    _, handler = csharp_method(window, "HandleShellDrop")
    require(source_init.index("_source.AddHook(WndProc)") < source_init.index("ChangeWindowMessageFilterEx")
            < source_init.index("DragAcceptFiles") < source_init.index("RegisterHotkey"),
            "C2窗口句柄创建后装入两条拖放路由，老板键注册仍继续")
    require("if (msg == (int)NativeMethods.WM_DROPFILES)" in wndproc and "HandleShellDrop(wParam)" in wndproc
            and "handled = true" in wndproc,
            "C2按WM_DROPFILES的wParam HDROP处理，保持原生窗口消息泵")
    require("CanAcceptFileDrop(dropped, out reason)" in handler
            and "TryAcceptRoot(dropped[0], true)" in handler
            and "DragFinish(handle)" in handler and "count > 64" in handler,
            "C2复用页面/目录校验，限制批量并总是释放HDROP")
    require("try" in source_init and "catch (Exception ex)" in source_init
            and "WPF/OLE 拖放仍保持启用" in source_init,
            "C2原生筛选器不可用时记日志，不阻断窗口启动或既有WPF/OLE")
    require("Closed += OnWindowClosed" in window and "DragAcceptFiles(_windowHandle, false)" in window
            and "_source.RemoveHook(WndProc)" in window,
            "C2窗口关闭时注销Shell接收并移除本地hook")
    original = subprocess.run(["git", "show", "e6c11d8:src/MediaTools.App/MainWindow.cs"],
                              cwd=ROOT, capture_output=True, text=True, check=True).stdout
    original_wnd, _ = csharp_method(original, "WndProc")
    hotkey_pattern = r"if\s*\(msg\s*==\s*WM_HOTKEY.*?return\s+IntPtr\.Zero;\s*}"
    hotkey_before, hotkey_after = re.search(hotkey_pattern, original_wnd, re.S), re.search(hotkey_pattern, wndproc, re.S)
    protected = ["src/MediaTools.App/App.cs", "src/MediaTools.Modules/BossKey/BossKeyService.cs",
                 "src/MediaTools.Core/Shell/StartupService.cs"]
    unchanged = all(subprocess.run(["git", "diff", "e6c11d8", "--", name], cwd=ROOT,
                                  capture_output=True, text=True, check=True).stdout == "" for name in protected)
    require(unchanged and hotkey_before is not None and hotkey_after is not None
            and hotkey_before.group() == hotkey_after.group()
            and "_context.BossKey.RegisterHotkey(_windowHandle)" in source_init,
            "C2老板键App/服务/自启未改，WM_HOTKEY分支逐字保留")
    require("DragAcceptFiles" in window and "ChangeWindowMessageFilterEx" in window
            and "internal static extern void DragAcceptFiles" in window
            and "0x0233" in window and "HandleShellDrop(wParam)" in window,
            "C2源码具备管理员Shell-drop接收和UIPI逐窗筛选的静态接线")

    # 四个常驻页面的外层滚动器和各类嵌套控件逐项核对；症状没有桌面复现，不添加拦截补丁。
    views = {name: read("src/MediaTools.App/Views/" + name + "View.cs")
             for name in ("Sorter", "Resolve", "BossKey", "Settings")}
    require(all("new ScrollViewer()" in text and "VerticalScrollBarVisibility = ScrollBarVisibility.Auto" in text
                for text in views.values()), "C2四个页面均有Auto外层纵向ScrollViewer")
    require("new ListView()" in views["Sorter"] and "new ListView()" in views["Resolve"]
            and "new ListView()" in views["BossKey"],
            "C2素材结果表、草稿表、绑定窗口表均有内层ListView")
    require("new TextBox()" in views["Sorter"] and "new TextBox()" in views["Resolve"]
            and "_log.ScrollToEnd()" in views["Sorter"] and "_log.ScrollToEnd()" in views["Resolve"],
            "C2两处日志为内层只读TextBox并在追加日志时程序化滚到底")
    combo = read("src/MediaTools.App/Themes/Controls/ComboBox.xaml")
    framework_combo = (ROOT / "docs/evidence-xc-mediatools3-1126-c2/references/WPF-ComboBox.cs.txt").read_text()
    framework_scroll = (ROOT / "docs/evidence-xc-mediatools3-1126-c2/references/WPF-ScrollViewer.cs.txt").read_text()
    require('<ScrollViewer CanContentScroll="True"' in combo and 'VerticalScrollBarVisibility="Auto"' in combo,
            "C2ComboBox弹层有独立滚动器")
    require("RegisterClassHandler(typeof(ComboBox), Mouse.MouseWheelEvent" in framework_combo
            and "if (comboBox.IsKeyboardFocusWithin)" in framework_combo
            and "e.Handled = true;" in framework_combo,
            "C2 WPF ComboBox焦点内滚轮用于选项切换并置Handled（框架源码事实，非业务缺陷）")
    require("protected override void OnMouseWheel(MouseWheelEventArgs e)" in framework_scroll
            and "if (e.Handled) { return; }" in framework_scroll
            and "e.Handled = true;" in framework_scroll,
            "C2 WPF ScrollViewer遵循已Handled路由并消费自身滚轮事件（框架源码事实）")
    app_cs = read("src/MediaTools.App/MainWindow.cs") + "\n".join(views.values())
    require(not re.search(r"(?:Preview)?MouseWheel|OnMouseWheel|WM_MOUSEWHEEL|CaptureMouse\(|Mouse\.Capture", app_cs),
            "C2应用源码没有注册全局/页面级滚轮拦截、捕获或原生滚轮钩子")
    require("PreviewKeyDown" in views["BossKey"] and "e.Handled = true;" in views["BossKey"]
            and not re.search(r"MouseWheel.*Handled", views["BossKey"]),
            "C2老板键录制吞的是键盘事件，不能据此归因为鼠标滚轮")
    require("BeginInvoke" in views["Sorter"] and "BeginInvoke" in views["Resolve"]
            and "Task.Factory.StartNew" in views["Sorter"] and "Task.Factory.StartNew" in views["Resolve"],
            "C2长耗时识别/转换从UI线程调度为后台任务；无证据坐实主线程阻塞")
    sorter_view = read("src/MediaTools.App/Views/SorterView.cs")
    require('"原素材"' in service and 'group_folder.name + "原素材"' in script,
            "C2原件归置目录名为批次名＋原素材")
    require("分类副本成功后原件移入批次“原素材”" in sorter_view
            and "需人工确认的原件始终原地保留" in sorter_view,
            "C2界面开关说明与归置/Review规则一致")
    require('if (categoryReady && !options.DeleteOriginalsAfterVerify)' in service
            and "ArchiveClassifiedOriginal(file, target, log)" in service
            and "File.Move(file.Path, archive)" in service,
            "C2 C#仅归置分类副本成功的原件且删除开启时不走新归置")
    require("archive_originals: bool = False" in script
            and "archive_originals=execute and not args.delete_originals_after_verify" in script,
            "C2 Python仅在执行且删除未开启时归置原件")
    require("File.Exists(archive)" in service and "FileExistsError" in script
            and "os.link(plan.source, plan.archive_destination)" in script,
            "C2归置目标冲突不覆盖；Python以独占硬链接方式避免覆盖")
    require('"原素材"' in service and '"原素材"' in script,
            "C2 C#/Python复扫均排除原素材归置目录")


def main() -> None:
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--phase", choices=["a-p1", "v-p0", "v-p1", "b1", "all", "c2"], default="a-p1")
    args = parser.parse_args()
    check_base()
    check_a_p1()
    if args.phase in {"v-p0", "v-p1", "all"}:
        check_v_p0()
    if args.phase in {"v-p1", "all"}:
        check_v_p1()
        check_f1()
    if args.phase in {"b1", "all"}:
        check_b1()
    if args.phase == "all":
        check_r2()
        check_r3()
    if args.phase == "c2":
        check_c2()
    print(f"通过断言总数：{PASS_COUNT}")
    print(f"静态自检通过：{args.phase}；未构建 C#，未执行 WPF／真实媒体验收。")


if __name__ == "__main__":
    main()
