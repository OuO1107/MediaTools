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
    require("CAP_PROP_ORIENTATION_AUTO" in script and "sideways = bool(sideways) !=" in script,
            "视觉按原始像素取帧，并换算到显示坐标")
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
    require('if (options.OrientationMode == 1) tools += "|" + ToolFingerprint(python);' in service,
            "快速 Scan／Preview／RunNative 的缓存键不依赖未使用的 Python")
    require("FileShare.Read)" in service and "!file.Review" in service and "script-unconfirmed" in service,
            "活动写入／未确认属性／Review 结果不入缓存")
    require(service.count("if (!SourceMatches(file))") >= 4 and "source_matches_plan(plan)" in script,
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
    require(not re.search(r"(?:File|Directory)\.Move\(", service)
            and not any(isinstance(node, ast.Call) and isinstance(node.func, ast.Attribute)
                        and node.func.attr in {"move", "rename", "replace"}
                        for node in ast.walk(tree)),
            "F1 C#／Python 整理链无另行绕过 Review 的移动出口")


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
    expression = expression.replace("MediaOrientation.Square", "'square'")
    for field, name in [("Review", "review"), ("Category", "category"), ("DisplayWidth", "width"),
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

    def forbidden_decode(*args):
        raise AssertionError("明确元数据错误进入帧解码／内容分析")

    functions = classifier_namespace(script, forbidden_decode)
    gate = content_gate()
    fast, visual, reviews, conflicts = 0, 0, 0, 0
    for row in rows:
        width, height, rotation = (int(row[key]) for key in ("width", "height", "rotation"))
        result = functions["classify_with_mode"](Path(row["source_name"]), width, height, rotation, "accurate", 5)
        needs_visual = eval(gate, {"__builtins__": {}}, {
            "review": False, "error": "", "category": result[0],
            "width": int(row["display_width"]), "height": int(row["display_height"]), "rotation": rotation})
        fast += not needs_visual
        visual += needs_visual
        reviews += result[0] == "review"
        conflicts += row["original_conflict"] == "1" and result[0] == row["expected_category"]
        require(result[:3] == (row["expected_category"], int(row["display_width"]), int(row["display_height"]))
                and result[3] == "metadata_final" and result[4:] == (0, 0.0, "") and not needs_visual,
                "二修元数据终判／零抽帧：" + row["source_name"])
    require((fast, visual, reviews, conflicts) == (48, 0, 0, 8),
            "二修48条汇总：快速链48／内容分析0／需人工确认0／原冲突定案8")
    cases = [
        ({"review": False, "error": "", "category": "square", "width": 1080, "height": 1080, "rotation": 0}, True),
        ({"review": True, "error": "", "category": "square", "width": 1080, "height": 1080, "rotation": 0}, False),
        ({"review": False, "error": "unsupported display matrix", "category": "square", "width": 1080, "height": 1080, "rotation": 0}, False),
        ({"review": False, "error": "", "category": "unknown", "width": 0, "height": 0, "rotation": 0}, False),
        ({"review": False, "error": "", "category": "square", "width": 1080, "height": 1080, "rotation": 90}, False),
    ]
    require(all(eval(gate, {"__builtins__": {}}, values) == expected for values, expected in cases),
            "二修 C# 含糊条件边界：仅有效未旋转方形；Review／错误／未知／已旋转均不抽帧")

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

    # 明确元数据面对相反视觉、低置信、缺 OpenCV，仍必须在视觉入口前返回。
    scenarios = [(True, 90, 1000.0, ""), (None, 0, 0.0, "accurate mode low confidence"),
                 (None, 0, 0.0, "accurate mode unavailable: OpenCV import failed")]
    for scenario in scenarios:
        calls = []

        def detector(*args):
            calls.append(args)
            return scenario

        current = classifier_namespace(script, detector)
        result = current["classify_with_mode"](Path("明确元数据.mp4"), 1920, 1080, 0, "accurate", 5)
        require(result[0] == "horizontal" and result[3] == "metadata_final" and not result[-1] and not calls,
                "二修明确元数据隔离视觉结果：" + (scenario[-1] or "相反视觉"))

    calls = []

    def ambiguous_detector(*args):
        calls.append(args)
        return None, 0, 0.0, "accurate mode low confidence"

    current = classifier_namespace(script, ambiguous_detector)
    result = current["classify_with_mode"](Path("含糊方形.mp4"), 1080, 1080, 0, "accurate", 5)
    require(result[0] == "review" and len(calls) == 1,
            "二修含糊边界：有效正方形且旋转0才可内容分析，低置信留待人工确认")
    require(current["classify_with_mode"](Path("已旋转方形.mp4"), 1080, 1080, 90, "accurate", 5)[0] == "square"
            and len(calls) == 1, "二修旋转明确的正方形保持元数据分类，不抽帧")
    require(current["classify_with_mode"](Path("无尺寸.mp4"), None, None, 0, "accurate", 5)[0] == "review"
            and current["classify_with_mode"](Path("异常旋转.mp4"), 1920, 1080, 45, "accurate", 5)[0] == "review"
            and len(calls) == 1, "二修缺尺寸／非正交旋转原地待确认，不进入内容分析")

    _, identify = csharp_method(service, "IdentifyFiles")
    require(identify.index("Probe(file,") < identify.index("RequiresContentAnalysis(file)")
            < identify.index("IdentifyAccurate(root, ambiguous,")
            and "IdentifyAccurate(root, pending," not in identify,
            "二修 C# 必须先元数据探测，只把含糊子集交 Python")
    candidate = re.search(r"foreach\s*\(MediaFile file in pending\)\s*if\s*\(RequiresContentAnalysis\(file\)\)\s*ambiguous.Add\(file\);", identify)
    require(candidate is not None and "foreach (MediaFile file in ambiguous)" in identify,
            "二修 Python 不可用的 Review 降级仅作用于含糊子集")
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
            "二修 OpenCV 预检延迟至含糊内容入口，明确元数据整批无导入／预热")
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
    # B1 加上逐字守卫，权限修改不能夹带隐藏启动／热键接线回退。
    protected = ["src/MediaTools.App/App.cs", "src/MediaTools.App/MainWindow.cs",
                 "src/MediaTools.Modules/BossKey/BossKeyService.cs", "src/MediaTools.Core/Shell/StartupService.cs"]
    unchanged = all(subprocess.run(["git", "diff", "e6c11d8", "--", name], cwd=ROOT,
                                  capture_output=True, text=True, check=True).stdout == "" for name in protected)
    require(unchanged, "二修 B1：启动／隐藏HWND／全局热键／自启四文件与 e6c11d8 逐字相同")
    print("路径统计（理论分流，非实机耗时）：改前快速0／内容48；改后快速48／内容0；Review0；原冲突8全部定案。")


def main() -> None:
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--phase", choices=["a-p1", "v-p0", "v-p1", "b1", "all"], default="a-p1")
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
    print(f"通过断言总数：{PASS_COUNT}")
    print(f"静态自检通过：{args.phase}；未构建 C#，未执行 WPF／真实媒体验收。")


if __name__ == "__main__":
    main()
