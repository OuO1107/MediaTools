#!/usr/bin/env python3
"""素材续单静态验收：只解析源码与 diff，不构建、不运行应用或媒体链。"""

from __future__ import annotations

import argparse
import ast
import hashlib
import json
import os
from pathlib import Path
import re
import subprocess


ROOT = Path(__file__).resolve().parents[1]
SNAPSHOT = ROOT / "backups/tid-xc-mediatools-fix-1125-r2/entry-hashes.json"


def read(name: str) -> str:
    return (ROOT / name).read_text(encoding="utf-8-sig")


def require(condition: bool, message: str) -> None:
    if not condition:
        raise AssertionError(message)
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
    }
    require(set(changed) <= allowed, "开工后受跟踪改动均在续单文件清单内")
    require("src/MediaTools.App/app.manifest" not in changed, "app.manifest 与开工逐字相同")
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
    delete_guard = python_if(delete_plan, 'plan.category == "review" or not is_video(plan.source)')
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
    print(f"静态自检通过：{args.phase}；未构建 C#，未执行 WPF／真实媒体验收。")


if __name__ == "__main__":
    main()
