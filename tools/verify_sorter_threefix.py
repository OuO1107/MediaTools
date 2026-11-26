#!/usr/bin/env python3
"""三修本地合成夹具：真实 ffprobe 对照；不构建、不读主人素材。"""
from __future__ import annotations

import argparse
from collections import Counter
from datetime import datetime, timezone
import hashlib
import importlib.util
import json
from pathlib import Path
import shutil
import statistics
import subprocess
import sys
import time
from types import SimpleNamespace

ROOT = Path(__file__).resolve().parents[1]
OUT = ROOT / "docs/evidence-xc-mediatools3-1126"
SOURCE = Path("src/MediaTools.Modules/Scripts/sort_selected_folder_by_orientation.py")
BEFORE = ROOT / SOURCE.parent / "backups/tid-xc-mediatools3-1126" / SOURCE.name
SAMPLES = ("C20261126_6469.MP4", "C20261126_6480.MP4", "C20261126_6483.MP4")


def digest(path):
    return hashlib.sha256(path.read_bytes()).hexdigest()


def write_evidence(path, text):
    """允许重复运行；覆盖既有证据前，先在同目录备份并记录校验值。"""
    if path.exists():
        backup = path.parent / "backups/tid-xc-mediatools3-1126" / f"{time.time_ns()}-{path.name}"
        backup.parent.mkdir(parents=True, exist_ok=True)
        shutil.copy2(path, backup)
        backup.with_name(backup.name + ".sha256").write_text(digest(backup) + "  " + backup.name + "\n")
    path.write_text(text, encoding="utf-8")


def load(path, name):
    spec = importlib.util.spec_from_file_location(name, path)
    module = importlib.util.module_from_spec(spec)
    sys.modules[name] = module
    spec.loader.exec_module(module)
    return module


def prepare():
    """图像里的箭头、头和身体均有明确上下；横尺寸包住横倒人物。"""
    from PIL import Image, ImageDraw
    batch = OUT / "fixtures/261126"
    if (OUT / "fixture-manifest.json").exists():
        return batch
    batch.mkdir(parents=True, exist_ok=False)
    assets = OUT / "fixtures/assets"
    assets.mkdir(parents=True)
    variants = {}
    for kind, size, sideways in (("sideways", (180, 320), True),
                                 ("upright", (180, 320), False),
                                 ("landscape", (320, 180), False),
                                 ("inverse", (320, 180), True)):
        image = Image.new("RGB", size, "#183044")
        draw = ImageDraw.Draw(image)
        x, y = size[0] // 2, size[1] // 3
        draw.ellipse((x - 14, y - 28, x + 14, y), fill="#ffdcaf")
        draw.line((x, y, x, y + 60), fill="white", width=9)
        draw.line((x - 28, y + 27, x + 28, y + 27), fill="white", width=7)
        draw.line((x, y + 60, x - 25, y + 95), fill="white", width=7)
        draw.line((x, y + 60, x + 25, y + 95), fill="white", width=7)
        draw.text((12, 12), "UP ^", fill="#ffdb00")
        if sideways:
            image = image.rotate(90, expand=True)
        frame, video = assets / f"{kind}.png", assets / f"{kind}.mp4"
        image.save(frame)
        subprocess.run(["ffmpeg", "-v", "error", "-y", "-loop", "1", "-i", str(frame),
                        "-t", "0.24", "-r", "25", "-c:v", "mpeg4", "-q:v", "2", "-threads", "1",
                        "-pix_fmt", "yuv420p", str(video)], check=True, timeout=30)
        variants[kind] = video
    records = []
    for index in range(48):
        kind = "sideways" if index < 3 else ("sideways", "upright", "landscape", "inverse")[index % 4]
        name = SAMPLES[index] if index < 3 else f"fixture_{index:02d}_{kind}.mp4"
        path = batch / name
        shutil.copyfile(variants[kind], path)
        records.append({"name": name, "kind": kind, "sha256": digest(path),
                        "content_expected": "vertical" if kind in {"sideways", "upright"} else "horizontal"})
    extensions = ("jpg", "jpeg", "png", "webp", "bmp", "gif", "tif", "tiff", "heic", "heif",
                  "dng", "arw", "cr2", "cr3", "nef", "orf", "rw2", "raf", "srw", "pef")
    for index, ext in enumerate(extensions):
        # 故意不放可解析的图片头：归类成功只能来自扩展名。
        path = batch / f"image_{index:02d}.{ext.upper()}"
        path.write_bytes((f"extension-only-{ext}\n" * 4096).encode())
        records.append({"name": path.name, "kind": "image", "sha256": digest(path)})
    (OUT / "fixture-manifest.json").write_text(json.dumps({
        "time": datetime.now(timezone.utc).isoformat(), "synthetic": True,
        "note": "样本名只代表主人描述的矛盾类型，不是主人原片或其精确元数据。",
        "files": records}, ensure_ascii=False, indent=2) + "\n", encoding="utf-8")
    return batch


def options(**overrides):
    values = dict(date_folder_regex=r"^\d{4,6}$", group_mode="selected", orientation_mode="accurate",
                  accurate_samples=5, workers=8, ffprobe="ffprobe", skip_existing=False,
                  overwrite_mismatched=False)
    values.update(overrides)
    return SimpleNamespace(**values)


def inherited_images(batch, files):
    rows = {}
    for path in files:
        if path.suffix.lower() != ".mp4":
            state = path.stat()
            rows[str(path)] = dict(category="image", review=False, source_length=state.st_size,
                                   source_mtime_ns=state.st_mtime_ns, orientation_source="extension")
    return rows


def measured(module, batch, repeats=7):
    values, last_plans = [], None
    for _ in range(repeats):
        started = time.perf_counter()
        files = sorted(p for p in batch.iterdir() if p.is_file())
        enumerated = time.perf_counter()
        # 旧 C# 原本就把图片交接为 image；两版本都喂同一份有效图片清单，避免多计旧版图片探测。
        plans = module.build_plan(batch, options(), files, identified=inherited_images(batch, files))
        identified = time.perf_counter()
        module.execute_plan(plans, False, 8)
        ended = time.perf_counter()
        values.append({"enumerate_ms": (enumerated-started)*1000,
                       "identify_ms": (identified-enumerated)*1000,
                       "dry_run_write_ms": (ended-identified)*1000, "total_ms": (ended-started)*1000})
        last_plans = plans
    return {"runs": values, "median": {key: statistics.median(row[key] for row in values) for key in values[0]},
            "categories": dict(Counter(plan.category for plan in last_plans)),
            "ffprobe_processes": sum(plan.ffprobe_processes for plan in last_plans),
            "samples": [{"name": plan.source.name, "category": plan.category,
                         "source": plan.orientation_source, "status": plan.status,
                         "destination_is_source": plan.destination == plan.source,
                         "width": plan.width, "height": plan.height} for plan in last_plans if plan.source.name in SAMPLES]}


def copy_images(module, batch, label, repeats=7):
    values = []
    files = [p for p in batch.iterdir() if p.is_file() and p.suffix.lower() != ".mp4"]
    run_id = time.time_ns()
    for index in range(repeats):
        copy_root = OUT / f"copy-runs/{label}-{run_id}-{index}/261126"
        copy_root.mkdir(parents=True, exist_ok=False)
        copied_inputs = []
        for source in files:
            target = copy_root / source.name
            shutil.copyfile(source, target)
            copied_inputs.append(target)
        plans = module.build_plan(copy_root, options(), copied_inputs,
                                  identified=inherited_images(copy_root, copied_inputs))
        started = time.perf_counter()
        module.execute_plan(plans, True, 8)
        elapsed = (time.perf_counter() - started) * 1000
        assert all(plan.was_copied and digest(plan.source) == digest(plan.destination) for plan in plans)
        values.append(elapsed)
    return {"runs_ms": values, "median_ms": statistics.median(values), "files": len(files),
            "bytes": sum(p.stat().st_size for p in files), "sha256_verified": True}


def regression():
    """静态定界 C# 的两阶段分流，再实跑两条分流实际调用的同一种 ffprobe 命令。"""
    before = load(BEFORE, "sorter_regression_before")
    after = load(ROOT / SOURCE, "sorter_regression_after")
    import runpy
    checks = runpy.run_path(str(ROOT / "tools/verify_recognition_static.py"))
    csharp_method = checks["csharp_method"]
    older = (OUT / "e6c11d8-SorterService.cs.txt").read_text()
    current_before = (ROOT / "src/MediaTools.Modules/Sorter/backups/tid-xc-mediatools3-1126/SorterService.cs").read_text()
    _, old_identify = csharp_method(older, "IdentifyFiles")
    _, two_identify = csharp_method(current_before, "IdentifyFiles")
    assert old_identify.index("IdentifyAccurate(root, pending,") < old_identify.index("Probe(file,")
    assert two_identify.index("Probe(file,") < two_identify.index("RequiresContentAnalysis(file)") < two_identify.index("IdentifyAccurate(root, ambiguous,")
    gate = csharp_method(current_before, "RequiresContentAnalysis")[1]
    assert "file.DisplayWidth == file.DisplayHeight" in gate and "file.Rotation == 0" in gate
    can_probe = csharp_method((ROOT / "src/MediaTools.Modules/Sorter/Probing/ContainerHeaderProbe.cs").read_text(), "CanProbe")[0]
    assert '".wmv"' not in can_probe
    folder = OUT / f"regression/{time.time_ns()}/261126"
    folder.mkdir(parents=True, exist_ok=False)
    seed = folder / "square-00.wmv"
    subprocess.run(["ffmpeg", "-v", "error", "-y", "-f", "lavfi", "-i", "color=c=gray:s=128x128:r=25",
                    "-t", "0.24", "-c:v", "wmv2", "-threads", "1", str(seed)], check=True, timeout=30)
    files = [seed]
    for index in range(1, 16):
        target = folder / f"square-{index:02d}.wmv"
        shutil.copyfile(seed, target)
        files.append(target)
    from concurrent.futures import ThreadPoolExecutor
    rows = []
    # 相同次序交错运行，保留每轮值；不注入sleep，不计省略的画面检测成本。
    for repeat in range(5):
        for label, passes in (("e6c11d8", 1), ("0504434", 2), ("after", 0)):
            started = time.perf_counter()
            process_count = 0
            if passes:
                for _ in range(passes):
                    with ThreadPoolExecutor(max_workers=8) as executor:
                        values = list(executor.map(lambda path: before.probe_video(path, "ffprobe"), files))
                    assert all(row[0:4] == (128, 128, 0, "") for row in values)
                    process_count += len(files)
            else:
                plans = after.build_plan(folder, options(), files)
                assert len(plans) == 16 and all(plan.category == "review" and plan.destination == plan.source for plan in plans)
            rows.append({"repeat": repeat, "label": label, "identify_probe_ms": (time.perf_counter()-started)*1000,
                         "ffprobe_processes": process_count})
    result = {"time": datetime.now(timezone.utc).isoformat(), "fixtures": 16, "workers": 8,
              "scope": "C#分流由真实源码静态核对；ffprobe进程成本实跑。未执行C#，不代表整应用耗时。",
              "excluded": "一修/二修相同的Python启动、内容检测、源状态检查、复制/报告等成本不计；没有内容检测器替身计时。",
              "rows": rows, "median_ms": {label: statistics.median(row["identify_probe_ms"] for row in rows if row["label"] == label)
                                            for label in ("e6c11d8", "0504434", "after")}}
    write_evidence(OUT / "double-probe-regression.json", json.dumps(result, ensure_ascii=False, indent=2)+"\n")
    print(json.dumps(result, ensure_ascii=False, indent=2))


def smoke():
    """真实执行仅操作本工作树内的合成素材，验证复制、删除、复扫、陈旧清单。"""
    from dataclasses import replace
    batch = prepare()
    module = load(ROOT / SOURCE, "sorter_smoke")
    checks = []

    def check(value, message):
        assert value, message
        checks.append(message)

    run_id = time.time_ns()
    work = OUT / f"smoke/{run_id}/261126"
    work.mkdir(parents=True, exist_ok=False)
    for source in batch.iterdir():
        if source.is_file():
            shutil.copyfile(source, work / source.name)
    original = {p.name: digest(p) for p in work.iterdir()}
    # 现行三修链先做元数据探测；本夹具显式使用不存在的 ffprobe，固定验证
    # 探测不可用时的人工回退。内容检测仍禁止调用，避免依赖本机 OpenCV 环境。
    def forbidden(*args, **kwargs):
        raise AssertionError("人工回退夹具不应调用内容检测")
    module.detect_content_axis = forbidden
    module.ensure_content_analysis_ready = forbidden
    for mode in ("fast", "accurate"):
        plans = module.build_plan(
            work,
            options(orientation_mode=mode, ffprobe=str(work / "不存在的ffprobe")),
        )
        check(len(plans) == 68, f"{mode}枚举48视频和20图片")
        videos = [p for p in plans if p.source.suffix.lower() == ".mp4"]
        images = [p for p in plans if p.source.suffix.lower() != ".mp4"]
        check(all(p.category == "review" and p.destination == p.source and p.error for p in videos), f"{mode}全部视频明确原位待确认")
        check(all(p.category == "image" and p.width is None and p.height is None and p.orientation_source == "extension" for p in images), f"{mode}损坏/RAW图片仅按后缀，无媒体尺寸")
        check(all(p.destination.parent.name == "261126" + p.source.suffix.lower()[1:] for p in images), f"{mode}图片目录名带批次前缀")
        module.execute_plan(plans, True, 8)
        check(sum(p.was_copied for p in plans) == (20 if mode == "fast" else 0), f"{mode}仅首次复制20张图片，复跑跳过")
        deleted, skipped = module.delete_verified_originals(plans)
        check(deleted == 0 and skipped == 68, f"{mode}删除选项不能删待确认视频和图片原件")
        check(all(digest(work/name) == sha for name, sha in original.items()), f"{mode}68个原件SHA不变")
        check(len(module.iter_source_videos(work)) == 68, f"{mode}复扫跳过20个新输出目录")
    # 旧目录也不得滚成多层输出；普通后缀相似目录必须保留。
    (work / "arw").mkdir()
    (work / "arw/old.ARW").write_bytes(b"legacy")
    (work / "myarw").mkdir()
    (work / "myarw/user.ARW").write_bytes(b"user")
    enumerated = module.iter_source_videos(work)
    check(len(enumerated) == 69 and work/"myarw/user.ARW" in enumerated and work/"arw/old.ARW" not in enumerated,
          "兼容旧目录且不把用户myarw目录误跳过")
    source = work / SAMPLES[0]
    state = source.stat()
    stale = {str(source): dict(category="horizontal", review=False, width=320, height=180,
                               display_width=320, display_height=180, rotation=0,
                               orientation_source="metadata_final", source_length=state.st_size, source_mtime_ns=state.st_mtime_ns)}
    plan = module.build_plan(work, options(), [source], identified=stale)[0]
    check(plan.category == "review" and plan.destination == source, "二修旧metadata_final清单不能绕过安全门")
    stale[str(source)]["category"] = "image"
    plan = module.build_plan(work, options(), [source], identified=stale)[0]
    check(plan.category == "review", "伪造image标签也不能使MP4按图片收纳")
    forged = replace(plan, category="horizontal", destination=work/"261126横版素材/forged.mp4", status="planned")
    module.execute_plan([forged], True, 1)
    check(forged.destination == source and forged.category == "review" and not (work/"261126横版素材").exists(),
          "复制出口拒绝正常枚举伪造的视频计划，未建分类目录")
    deletion = replace(plan, category="horizontal", destination=work/"forged.mp4", status="copied")
    shutil.copyfile(source, deletion.destination)
    check(module.delete_verified_originals([deletion])[0] == 0 and source.exists(), "删除出口拒绝正常枚举伪造的视频计划")
    mutable = work / "changed.ARW"
    mutable.write_bytes(b"before")
    pending = module.build_plan(work, options(), [mutable])[0]
    mutable.write_bytes(b"after-and-size-changed")
    module.execute_plan([pending], True, 1)
    check(pending.category == "review" and pending.destination == mutable,
          "图片复制前仍核对文件系统状态，变化的原件不能依据旧计划复制")
    dated_root = OUT / f"auto-group/{run_id}"
    dated_batch = dated_root / "261126"
    dated_batch.mkdir(parents=True, exist_ok=False)
    dated_image = dated_batch / "check.ARW"
    dated_image.write_bytes(b"extension-only")
    dated_plan = module.build_plan(dated_root, options(group_mode="auto"), [dated_image])[0]
    check(dated_plan.destination == dated_batch / "261126arw/check.ARW",
          "从父目录自动分组时，六位261126批次仍在批次内生成261126arw")
    report = module.write_report(work, "_orientation_sort_reports", plans)
    check(report.is_file() and "需人工确认" in report.read_text(encoding="utf-8-sig"), "CSV真实写出人工确认原因")
    # 真实命令行、标准输入和RESULT闭环。目录只含合成MP4，源文件不因--delete改变。
    cli = OUT / f"smoke-cli/{run_id}/261126"
    cli.mkdir(parents=True, exist_ok=False)
    shutil.copyfile(source, cli / source.name)
    cli_source = cli/source.name
    proc = subprocess.run([sys.executable, "-B", str(ROOT/SOURCE), str(cli), "--execute", "--orientation-mode", "accurate",
                           "--delete-originals-after-verify", "--ffprobe", str(cli/"不存在的ffprobe")],
                          capture_output=True, text=True, encoding="utf-8", timeout=20)
    write_evidence(OUT/"cli-smoke.stdout.txt", proc.stdout)
    write_evidence(OUT/"cli-smoke.stderr.txt", proc.stderr)
    check(proc.returncode == 0 and cli_source.is_file() and '"review": 1' in proc.stdout and '"copied": 0' in proc.stdout,
          "真实CLI无ffprobe也明确Review，execute+delete保持原片")
    result = {"time": datetime.now(timezone.utc).isoformat(), "passed": len(checks), "checks": checks,
              "scope": "只运行Python源码与本工作树合成素材；未构建/运行WPF，未触主人素材。"}
    write_evidence(OUT/"functional-smoke.json", json.dumps(result, ensure_ascii=False, indent=2)+"\n")
    print(json.dumps(result, ensure_ascii=False, indent=2))


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--phase", choices=("before", "after", "regression", "smoke"), required=True)
    args = parser.parse_args()
    OUT.mkdir(parents=True, exist_ok=True)
    if args.phase == "regression":
        regression()
        return
    if args.phase == "smoke":
        smoke()
        return
    batch = prepare()
    module = load(BEFORE if args.phase == "before" else ROOT / SOURCE, f"sorter_{args.phase}")
    result = {"time": datetime.now(timezone.utc).isoformat(), "phase": args.phase,
              "scope": "本机 Python 真实源码 + 合成文件 + 真实 ffprobe；不是 WPF/C# 耗时或真机证明",
              "source_sha256": digest(Path(module.__file__)), "workers": 8,
              "batch": measured(module, batch), "image_copy": copy_images(module, batch, args.phase)}
    write_evidence(OUT / f"timing-{args.phase}.json", json.dumps(result, ensure_ascii=False, indent=2)+"\n")
    print(json.dumps(result, ensure_ascii=False, indent=2))


if __name__ == "__main__":
    main()
