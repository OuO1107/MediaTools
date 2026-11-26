#!/usr/bin/env python3
"""C2合成验收：只操作仓内临时图片样本，不构建、不访问用户素材。"""
from __future__ import annotations

from dataclasses import replace
import hashlib
import importlib.util
import json
from pathlib import Path
import shutil
import subprocess
import sys
import time

ROOT = Path(__file__).resolve().parents[1]
OUT = ROOT / "docs/evidence-xc-mediatools3-1126-c2"
SCRIPT = ROOT / "src/MediaTools.Modules/Scripts/sort_selected_folder_by_orientation.py"


def digest(path: Path) -> str:
    return hashlib.sha256(path.read_bytes()).hexdigest()


def load():
    spec = importlib.util.spec_from_file_location("sorter_c2", SCRIPT)
    module = importlib.util.module_from_spec(spec)
    sys.modules[spec.name] = module
    spec.loader.exec_module(module)
    return module


def args(module, root, *, mode="selected"):
    return module.parse_args_for_test(root) if hasattr(module, "parse_args_for_test") else type("Args", (), {
        "date_folder_regex": r"^\d{4,6}$", "group_mode": mode, "orientation_mode": "fast",
        "accurate_samples": 5, "workers": 1, "ffprobe": "must-not-run", "skip_existing": False,
        "overwrite_mismatched": False})()


def run():
    module = load()
    root = OUT / f"functional/{time.time_ns()}/261126"
    (root / "nested").mkdir(parents=True)
    checks = []

    def check(value, label):
        assert value, label
        checks.append(label)

    a = root / "sample.ARW"
    b = root / "nested/sample.JPG"
    review = root / "uncertain.MP4"
    a.write_bytes(b"ARW-test-payload-001")
    b.write_bytes(b"JPEG-test-payload-002")
    review.write_bytes(b"video-test-payload-003")
    digest_before = {p: digest(p) for p in (a, b, review)}
    plans = module.build_plan(root, args(module, root), sorted((a, b, review)))
    check(len(plans) == 3, "计划包含两张图片和一个视频")
    images = [plan for plan in plans if plan.category == "image"]
    videos = [plan for plan in plans if plan.category == "review"]
    check(len(images) == 2 and len(videos) == 1, "后缀图片可归类，视频保留Review")
    check(videos[0].destination == review and videos[0].archive_destination is None,
          "人工确认视频目标仍为源路径且没有原素材归置目标")
    archive_root = root / "261126原素材"
    check(all(plan.archive_destination == archive_root / plan.source.relative_to(root) for plan in images),
          "平铺和子目录图片均归入261126原素材并保留相对层级")

    module.execute_plan(plans, True, 1, archive_originals=True)
    copied = {plan.source.name: plan.destination for plan in images}
    archived = {plan.source.name: plan.archive_destination for plan in images}
    check(all(path.is_file() for path in copied.values()), "两张分类副本均已复制")
    check(all(path.is_file() and not original.exists() for original, path in
              ((a, archived["sample.ARW"]), (b, archived["sample.JPG"]))),
          "成功分类后原件已从批次根/子目录搬至原素材目录")
    check(all(digest(path) == digest_before[original]
              for original, path in ((a, archived["sample.ARW"]),
                                     (b, archived["sample.JPG"]))),
          "归置后原件SHA-256保持一致")
    check(review.exists() and digest(review) == digest_before[review], "Review视频仍原地，内容未变")
    check(digest(copied["sample.ARW"]) == digest_before[a]
          and digest(copied["sample.JPG"]) == digest_before[b], "分类副本数据未损坏")
    check(module.iter_source_videos(root) == [review], "复扫跳过分类目录和261126原素材目录")
    ok, bad = module.verify(plans)
    check((ok, bad) == (3, 0), "批次副本校验识别两张已归置图片与原位Review视频")

    # 删除选项开启时，测试夹具不做新增归置；原件保持既有位置。
    keep_root = OUT / f"delete-enabled/{time.time_ns()}/261126"
    keep_root.mkdir(parents=True)
    keep = keep_root / "keep.NEF"
    keep.write_bytes(b"delete-enabled-test")
    plan = module.build_plan(keep_root, args(module, keep_root), [keep])[0]
    module.execute_plan([plan], True, 1, archive_originals=False)
    check(keep.exists() and plan.archive_destination == keep_root / "261126原素材/keep.NEF"
          and not plan.archive_destination.exists(), "删除开启的原有路径不执行本段新增归置")

    # 目标碰撞：不能覆盖旧归置件，也不能删源。
    collision_root = OUT / f"collision/{time.time_ns()}/261126"
    collision_root.mkdir(parents=True)
    collision = collision_root / "collision.ARW"
    collision.write_bytes(b"new-source")
    plan = module.build_plan(collision_root, args(module, collision_root), [collision])[0]
    plan.destination.parent.mkdir(parents=True)
    plan.destination.write_bytes(collision.read_bytes())
    plan.archive_destination.parent.mkdir(parents=True)
    plan.archive_destination.write_bytes(b"old-archive")
    module.execute_plan([plan], True, 1, archive_originals=True)
    check(collision.exists() and plan.archive_destination.read_bytes() == b"old-archive"
          and plan.status == "archive_target_exists_source_kept",
          "归置目标冲突时不覆盖旧件，源文件原地保留并报告冲突")
    report = module.write_report(root, "_orientation_sort_reports", plans)
    text = report.read_text(encoding="utf-8-sig")
    check("archive_destination" in text and "261126原素材" in text,
          "CSV记录归置目标")

    run_id = time.time_ns()
    cli_root = OUT / f"cli/{run_id}/261126"
    cli_root.mkdir(parents=True)
    cli_source = cli_root / "cli.ARW"
    cli_source.write_bytes(b"actual-cli-extension-only-fixture")
    process = subprocess.run([sys.executable, "-B", str(SCRIPT), str(cli_root), "--execute",
                              "--group-mode", "selected", "--orientation-mode", "fast",
                              "--ffprobe", str(cli_root / "missing-ffprobe")],
                             capture_output=True, text=True, encoding="utf-8", timeout=20)
    cli_stdout = OUT / f"archive-cli-{run_id}.stdout.txt"
    cli_stderr = OUT / f"archive-cli-{run_id}.stderr.txt"
    cli_stdout.write_text(process.stdout, encoding="utf-8")
    cli_stderr.write_text(process.stderr, encoding="utf-8")
    cli_archive = cli_root / "261126原素材/cli.ARW"
    cli_copy = cli_root / "261126arw/cli.ARW"
    check(process.returncode == 0 and not cli_source.exists() and cli_archive.is_file()
          and cli_copy.is_file() and digest(cli_archive) == digest(cli_copy)
          and '\"copied\": 1' in process.stdout,
          "真实CLI execute路径复制分类副本、归置原件并返回成功RESULT")
    return {"passed": len(checks), "checks": checks,
            "cli_output": {"stdout": str(cli_stdout.relative_to(OUT)), "stderr": str(cli_stderr.relative_to(OUT))},
            "scope": "本工作树合成扩展名夹具；未构建、未运行WPF、未触碰用户素材。",
            "root": str(root)}


if __name__ == "__main__":
    result = run()
    OUT.mkdir(parents=True, exist_ok=True)
    evidence = OUT / "archive-smoke.json"
    if evidence.exists():
        backup = OUT / f"backups/tid-xc-mediatools3-1126-c2/{time.time_ns()}-archive-smoke-before-rerun.json"
        backup.parent.mkdir(parents=True, exist_ok=True)
        shutil.copy2(evidence, backup)
    evidence.write_text(json.dumps(result, ensure_ascii=False, indent=2) + "\n", encoding="utf-8")
    print(json.dumps(result, ensure_ascii=False, indent=2))
