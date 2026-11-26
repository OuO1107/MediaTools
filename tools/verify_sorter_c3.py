#!/usr/bin/env python3
"""三段源码验收：真实合成媒体复现、同批48条双模式计时、隔离搬运与回退冒烟。"""
from __future__ import annotations

import argparse
from collections import Counter
from dataclasses import asdict, replace
from datetime import datetime, timezone
import hashlib
import importlib.util
import json
from pathlib import Path
import shutil
import subprocess
import sys
import threading
import time
from types import SimpleNamespace

ROOT = Path(__file__).resolve().parents[1]
OUT = ROOT / "docs/evidence-xc-mediatools3-1126-c3-r4"
SCRIPT = ROOT / "src/MediaTools.Modules/Scripts/sort_selected_folder_by_orientation.py"
OLD_FIXTURES = ROOT / "docs/evidence-xc-mediatools3-1126/fixtures/261126"
SAMPLES = ("synthetic-6469.MP4", "synthetic-6480.MP4", "synthetic-6483.MP4")


def digest(path):
    return hashlib.sha256(path.read_bytes()).hexdigest()


def save(path, value):
    """重复验收保留旧证据及校验，禁止直接覆盖。"""
    path.parent.mkdir(parents=True, exist_ok=True)
    if path.exists():
        backup = path.parent / "backups/tid-xc-mediatools3-1126-c3-r4" / f"{time.time_ns()}-{path.name}"
        backup.parent.mkdir(parents=True, exist_ok=True)
        shutil.copy2(path, backup)
        backup.with_suffix(backup.suffix + ".sha256").write_text(digest(backup) + "\n")
    path.write_text(json.dumps(value, ensure_ascii=False, indent=2, default=str) + "\n" if not isinstance(value, str) else value)


def load():
    spec = importlib.util.spec_from_file_location("sorter_c3_" + str(time.time_ns()), SCRIPT)
    module = importlib.util.module_from_spec(spec)
    sys.modules[spec.name] = module
    spec.loader.exec_module(module)
    return module


def options(mode="accurate", **overrides):
    values = dict(date_folder_regex=r"^\d{4,6}$", group_mode="selected", orientation_mode=mode,
                  accurate_samples=5, workers=8, ffprobe="ffprobe", skip_existing=False,
                  overwrite_mismatched=False)
    values.update(overrides)
    return SimpleNamespace(**values)


def encode(image, video):
    subprocess.run(["ffmpeg", "-nostdin", "-v", "error", "-y", "-loop", "1", "-i", str(image),
                    "-t", "0.4", "-r", "25", "-c:v", "mpeg4", "-q:v", "2", "-threads", "1",
                    "-pix_fmt", "yuv420p", "-map_metadata", "-1", str(video)], check=True, timeout=30)


def prepare():
    """复用第一段48个视频，不改旧证据；另造精确1920×1080无旋转的矛盾样本。"""
    from PIL import Image, ImageDraw
    batch = OUT / "fixtures/261126"
    special = OUT / "contradictions/261126"
    if not (OUT / "fixture-manifest.json").exists():
        batch.mkdir(parents=True, exist_ok=True)
        files = sorted(p for p in OLD_FIXTURES.iterdir() if p.suffix.lower() == ".mp4")
        assert len(files) == 48
        rows = []
        for source in files:
            target = batch / source.name
            assert not target.exists()
            shutil.copy2(source, target)
            rows.append({"name": source.name, "sha256": digest(source), "bytes": source.stat().st_size})
        special.mkdir(parents=True, exist_ok=True)
        face = Image.open(OUT / "fixture-assets/lena.jpg")
        for index, name in enumerate(SAMPLES):
            image = Image.new("RGB", (1920, 1080), "#183044")
            tile = face.resize((960 - index * 40, 960 - index * 40)).rotate(90 if index != 1 else 270)
            image.paste(tile, ((1920 - tile.width) // 2, 60 + index * 20))
            ImageDraw.Draw(image).text((20, 20), f"SYNTHETIC SIDEWAYS {index + 1}", fill="white")
            frame, video = special / (name + ".png"), special / name
            image.save(frame)
            encode(frame, video)
            video.with_suffix(".XML").write_text(
                '<NonRealTimeMeta><VideoFormat><VideoFrame pixel="1920" numOfVerticalLine="1080"/></VideoFormat></NonRealTimeMeta>\n')
        shutil.copy2(OUT / "fixture-assets/upright-1920.mp4", special / "synthetic-agree.mp4")
        save(OUT / "fixture-manifest.json", {"time": datetime.now(timezone.utc).isoformat(), "synthetic": True,
            "batch": "第一段原48视频逐字节复用；不含原批次20张后缀图片", "batch_files": rows,
            "special": [{"name": p.name, "sha256": digest(p)} for p in sorted(special.glob("*.MP4"))],
            "scope": "公开测试脸图合成1920x1080横倒人物；XML无方向字段；不是主人原片"})
    return batch, special


def instrument(module):
    """仅计数，逐次调用原探测/取帧函数，不注入识别结果。"""
    counts = Counter()
    lock = threading.Lock()
    for name in ("probe_video", "detect_content_axis", "_score_orientation_frame"):
        original = getattr(module, name)

        def counted(*args, _name=name, _original=original, **kwargs):
            with lock:
                counts[_name] += 1
            return _original(*args, **kwargs)

        setattr(module, name, counted)
    return counts


def reproduce():
    _, special = prepare()
    source_hashes = {p.name: digest(p) for p in special.iterdir() if p.is_file()}
    rows = []
    for mode in ("fast", "accurate"):
        module = load()
        counts = instrument(module)
        sources = [special / name for name in SAMPLES] + [special / "synthetic-agree.mp4"]
        t0 = time.perf_counter()
        progress = module.ProgressReporter(len(sources))
        plans = module.build_plan(special, options(mode), sources, progress)
        elapsed = time.perf_counter() - t0
        result = {"mode": mode, "counts": dict(counts), "elapsed_ms": elapsed * 1000,
                  "plans": [{**asdict(p), "destination_is_source": p.destination == p.source} for p in plans]}
        save(OUT / f"reproduction-{mode}.json", result)
        for plan in plans:
            if plan.source.name in SAMPLES:
                assert (plan.width, plan.height, plan.rotation) == (1920, 1080, 0)
                if mode == "accurate":
                    assert plan.category == "review" and plan.destination == plan.source and plan.error
                    assert plan.orientation_source == "visual_conflict_review", asdict(plan)
                else:
                    assert plan.category == "horizontal" and plan.orientation_source == "metadata"
            else:
                assert plan.category == "horizontal"
                if mode == "accurate":
                    assert plan.orientation_source == "visual_agrees_metadata_v5"
        assert counts["detect_content_axis"] == (4 if mode == "accurate" else 0)
        assert counts["_score_orientation_frame"] == (20 if mode == "accurate" else 0)
        rows.append(result)
        print(f"复现 {mode} 通过；{elapsed:.3f}s；{dict(counts)}", flush=True)
    assert source_hashes == {p.name: digest(p) for p in special.iterdir() if p.is_file()}
    save(OUT / "reproduction-summary.json", {"time": datetime.now(timezone.utc).isoformat(),
         "source_sha_unchanged": True, "results": rows, "scope": "真实Python+ffprobe+OpenCV合成夹具；没有主人原片"})


def timing(mode):
    batch, _ = prepare()
    module = load()
    counts = instrument(module)
    work = OUT / f"timing-runs/{time.time_ns()}/{mode}/261126"
    work.mkdir(parents=True)
    # 两种模式输入逐字节一致；计时从目录枚举起，不含复制夹具准备。
    originals = {p.name: digest(p) for p in batch.iterdir()}
    for source in batch.iterdir():
        shutil.copy2(source, work / source.name)
    t0 = time.perf_counter()
    sources = module.iter_source_videos(work)
    t1 = time.perf_counter()
    progress = module.ProgressReporter(len(sources))
    plans = module.build_plan(work, options(mode), sources, progress)
    t2 = time.perf_counter()
    module.execute_plan(plans, True, 8, archive_originals=False)
    t3 = time.perf_counter()
    ok, bad = module.verify(plans)
    t4 = time.perf_counter()
    for plan in plans:
        if plan.category != "review":
            module.archive_classified_original(plan)
    t5 = time.perf_counter()
    report = module.write_report(work, "_orientation_sort_reports", plans)
    t6 = time.perf_counter()
    for plan in plans:
        location = plan.source if plan.source.exists() else plan.archive_destination
        assert digest(location) == originals[plan.source.name]
    data = {"time": datetime.now(timezone.utc).isoformat(), "mode": mode, "workers": 8, "samples": 5,
            "count": len(plans), "input_hashes": originals, "input_total_bytes": sum(p.stat().st_size for p in batch.iterdir()),
            "timing_ms": {"enumerate": (t1-t0)*1000, "identify": (t2-t1)*1000,
                          "copy": (t3-t2)*1000, "verify": (t4-t3)*1000, "archive": (t5-t4)*1000,
                          "report": (t6-t5)*1000, "total": (t6-t0)*1000},
            "counts": dict(counts), "categories": dict(Counter(p.category for p in plans)),
            "orientation_sources": dict(Counter(p.orientation_source for p in plans)),
            "copied": sum(p.was_copied for p in plans), "verify_result": [ok, bad], "report_path": str(report),
            "source_sha_unchanged": True, "source_sha256": digest(SCRIPT),
            "plans": [asdict(p) for p in plans],
            "scope": "Linux Python双模式源码计时，实际ffprobe与OpenCV；不是Windows/C#进程内容器快速路径吞吐"}
    save(OUT / f"timing-{mode}.json", data)
    assert len(plans) == 48 and (ok, bad) == (48, 0)
    assert counts["probe_video"] == 48
    assert counts["detect_content_axis"] == (48 if mode == "accurate" else 0)
    assert counts["_score_orientation_frame"] == (240 if mode == "accurate" else 0), dict(counts)
    print(json.dumps({k: v for k, v in data.items() if k not in {"plans", "input_hashes"}}, ensure_ascii=False, indent=2), flush=True)


def smoke():
    """搬运、删除、陈旧清单和缺OpenCV回退均在私有合成目录执行。"""
    batch, special = prepare()
    module = load()
    work = OUT / f"smoke/{time.time_ns()}/261126"
    work.mkdir(parents=True)
    checks = []

    def check(value, message):
        assert value, message
        checks.append(message)
        print("PASS", message, flush=True)

    for mode in ("fast", "accurate"):
        result = json.loads((OUT / f"reproduction-{mode}.json").read_text())
        current = work / mode
        current.mkdir()
        inherited = {}
        for row in result["plans"]:
            target = current / Path(row["source"]).name
            shutil.copy2(row["source"], target)
            state = target.stat()
            inherited[str(target)] = {**row, "review": row["category"] == "review",
                                     "source_length": state.st_size, "source_mtime_ns": state.st_mtime_ns}
        expected_categories = {Path(row["source"]).name: row["category"] for row in result["plans"]}
        expected_copied = sum(value != "review" for value in expected_categories.values())
        plans = module.build_plan(current, options(mode), list(map(Path, inherited)), identified=inherited)
        check(all(p.category == expected_categories[p.source.name] for p in plans),
              f"{mode}识别→执行交接保持实际分类；不把启发式误判冒充方向通过")
        before = {p.source.name: digest(p.source) for p in plans}
        module.execute_plan(plans, True, 8, archive_originals=True)
        check(sum(p.was_copied for p in plans) == expected_copied, f"{mode}复制数与实际识别清单一致")
        check(all((p.source.exists() and digest(p.source) == before[p.source.name]) if p.category == "review"
                  else (not p.source.exists() and digest(p.archive_destination) == before[p.source.name]) for p in plans),
              f"{mode}成功件归原素材，Review原位，全部原件SHA一致")
        check(module.verify(plans) == (4, 0), f"{mode}归置后校验4/4")
        check(len(module.iter_source_videos(current)) == 4 - expected_copied, f"{mode}复扫跳过分类/原素材目录")

    # 两种模式均接回识别后执行协议；下面只验证清单防护，不重复支付抽帧成本。
    target = work / "delete-positive.mp4"
    shutil.copy2(special / "synthetic-agree.mp4", target)
    positive = json.loads((OUT / "reproduction-accurate.json").read_text())["plans"][-1]
    state = target.stat()
    row = {**positive, "review": False, "source_length": state.st_size, "source_mtime_ns": state.st_mtime_ns}
    plan = module.build_plan(work, options(), [target], identified={str(target): row})[0]
    module.execute_plan([plan], True, 1)
    check(module.delete_verified_originals([plan]) == (1, 0) and not target.exists(), "准确模式有效结论仍支持用户开启删除")
    target = work / "stale.mp4"
    shutil.copy2(special / SAMPLES[0], target)
    state = target.stat()
    for label in ("metadata_final", "visual_agrees_metadata", "extension", "untrusted-metadata-review"):
        row = {"category": "horizontal", "review": False, "orientation_source": label,
               "source_length": state.st_size, "source_mtime_ns": state.st_mtime_ns}
        plan = module.build_plan(work, options(), [target], identified={str(target): row})[0]
        check(plan.category == "review" and plan.destination == target, "准确拒绝陈旧来源：" + label)
    row["category"] = "image"
    row["orientation_source"] = "visual_agrees_metadata_v5"
    check(module.build_plan(work, options(), [target], identified={str(target): row})[0].category == "review", "视频伪造image清单仍拒绝")
    forged = replace(plan, category="image", status="planned", destination=work/"forged.mp4")
    module.execute_plan([forged], True, 1)
    check(forged.category == "review" and not (work/"forged.mp4").exists(), "复制出口拒绝视频伪装图片")

    images = []
    for ext in sorted(module.IMAGE_EXTENSIONS):
        source = work / ("extension-only" + ext)
        source.write_bytes(b"not-a-decodable-image")
        images.append(source)
    plans = module.build_plan(work, options(), images)
    check(len(plans) == 20 and all(p.category == "image" and p.width is None and p.orientation_source == "extension" for p in plans),
          "20种损坏/RAW图片仍只按后缀归类")
    check(all(p.destination.parent.name == work.name + p.source.suffix[1:] for p in plans), "图片批次名+归类名不回退")
    mutable = work / "changed.ARW"
    mutable.write_bytes(b"before")
    plan = module.build_plan(work, options(), [mutable])[0]
    mutable.write_bytes(b"changed-longer")
    module.execute_plan([plan], True, 1)
    check(plan.category == "review" and plan.destination == mutable, "变化源文件不依据陈旧计划复制")
    collision = module.build_plan(work, options(), [images[0]])[0]
    collision.archive_destination.parent.mkdir(parents=True)
    collision.archive_destination.write_bytes(b"old-archive")
    module.execute_plan([collision], True, 1, archive_originals=True)
    check(collision.source.exists() and collision.archive_destination.read_bytes() == b"old-archive", "原素材归置冲突不覆盖不删源")

    # 用独立解释器实际阻断 cv2 导入，走真实 CLI；不修改产品的探测函数。
    fallback = work / "missing-opencv"
    fallback.mkdir()
    fallback_source = fallback / "synthetic.MP4"
    shutil.copy2(special / SAMPLES[0], fallback_source)
    old_sha = digest(fallback_source)
    bootstrap = ('import builtins,runpy,sys\n'
                 'original=builtins.__import__\n'
                 'def guarded(name,*args,**kwargs):\n'
                 '    if name=="cv2": raise ImportError("C3 simulated missing OpenCV")\n'
                 '    return original(name,*args,**kwargs)\n'
                 'builtins.__import__=guarded\n'
                 f'sys.argv=[{str(SCRIPT)!r},{str(fallback)!r},"--execute","--delete-originals-after-verify","--orientation-mode","accurate"]\n'
                 f'runpy.run_path({str(SCRIPT)!r},run_name="__main__")\n')
    process = subprocess.run([sys.executable, "-B", "-c", bootstrap], capture_output=True, text=True, timeout=30)
    save(OUT / "fallback.stdout.log", process.stdout)
    save(OUT / "fallback.stderr.log", process.stderr)
    check(process.returncode == 0 and '"review": 1' in process.stdout and '"copied": 0' in process.stdout,
          "缺OpenCV真实CLI返回Review1/复制0")
    check("准确模式内容核查不可用" in process.stderr and "回退" in process.stderr, "缺OpenCV回退在stderr明确说明")
    check(fallback_source.exists() and digest(fallback_source) == old_sha, "execute+delete也保留缺核查链视频原件")
    report = next(fallback.glob("_orientation_sort_reports/*.csv"))
    check("accurate_unavailable_review" in report.read_text(encoding="utf-8-sig"), "缺核查链原因写入逐文件CSV")
    save(OUT / "functional-smoke.json", {"time": datetime.now(timezone.utc).isoformat(), "passed": len(checks), "checks": checks})


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("phase", choices=["prepare", "reproduce", "timing", "smoke"])
    parser.add_argument("--mode", choices=["accurate", "fast"], default="accurate")
    args = parser.parse_args()
    if args.phase == "prepare":
        prepare()
    elif args.phase == "reproduce":
        reproduce()
    elif args.phase == "timing":
        timing(args.mode)
    else:
        smoke()


if __name__ == "__main__":
    main()
