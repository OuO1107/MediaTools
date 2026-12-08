#!/usr/bin/env python3
"""整理清单合成验收；只在显式传入的项目内证据根目录生成样本和日志。"""
from __future__ import annotations

import argparse
import builtins
from contextlib import ExitStack
from datetime import datetime
import hashlib
import importlib.util
import io
import json
from pathlib import Path
import os
import shutil
import subprocess
import sys
import threading
import time
from unittest.mock import patch
import uuid

ROOT = Path(__file__).resolve().parents[1]
SCRIPT = ROOT / "src/MediaTools.Modules/Scripts/sort_selected_folder_by_orientation.py"
MANIFEST_MODULE = SCRIPT.with_name("sort_manifest.py")


def now():
    return datetime.now().astimezone().isoformat()


def digest(path):
    with path.open("rb") as stream:
        return hashlib.file_digest(stream, "sha256").hexdigest()


def write_json(path, value):
    path.write_text(json.dumps(value, ensure_ascii=False, indent=2) + "\n", encoding="utf-8")


def load_sorter():
    sys.dont_write_bytecode = True
    spec = importlib.util.spec_from_file_location("sorter_undo_verification", SCRIPT)
    module = importlib.util.module_from_spec(spec)
    sys.modules[spec.name] = module
    spec.loader.exec_module(module)
    return module


def cli(folder, log_folder, *extra):
    command = [sys.executable, "-I", "-B", str(SCRIPT), str(folder), "--group-mode", "selected", *extra]
    process = subprocess.run(command, cwd=ROOT, capture_output=True, text=True, encoding="utf-8", timeout=45)
    (log_folder / "stdout.txt").write_text(process.stdout, encoding="utf-8")
    (log_folder / "stderr.txt").write_text(process.stderr, encoding="utf-8")
    write_json(log_folder / "command.json", {"time": now(), "command": command, "exit_code": process.returncode})
    results = [json.loads(line[7:]) for line in process.stdout.splitlines() if line.startswith("RESULT:")]
    return process, results[-1] if results else {}


def validate_manifest(path, root):
    value = json.loads(path.read_text(encoding="utf-8-sig"))
    assert set(value) == {"SchemaVersion", "RunId", "Root", "CreatedAt", "State", "Entries"}, value
    assert value["SchemaVersion"] == 1
    assert len(value["RunId"]) == 32 and uuid.UUID(hex=value["RunId"]).hex == value["RunId"].lower()
    assert Path(value["Root"]).is_absolute() and Path(value["Root"]) == root.resolve()
    assert datetime.fromisoformat(value["CreatedAt"]).utcoffset() is not None
    assert value["State"] in {"Running", "Completed", "Interrupted", "Undoing", "Undone", "UndoStopped"}
    for index, entry in enumerate(value["Entries"], 1):
        assert set(entry) == {"Id", "Kind", "Source", "Target", "Sha256", "Length", "State", "UndoState"}, entry
        assert entry["Id"] == index and entry["Kind"] in {"Copy", "Archive", "Delete"}
        assert all(Path(entry[key]).is_absolute() for key in ("Source", "Target"))
        assert len(entry["Sha256"]) == 64 and all(c in "0123456789abcdef" for c in entry["Sha256"])
        assert type(entry["Length"]) is int and entry["Length"] >= 0
        assert entry["State"] in {"Pending", "Applied", "NotApplied"}
        assert entry["UndoState"] in {"None", "Pending", "Applied"}
    return value


def case_default(folder):
    root = folder / "261127"
    root.mkdir()
    source = root / "sample.ARW"
    review = root / "review.MP4"
    source.write_bytes(b"extension-only-raw-fixture-001")
    review.write_bytes(b"invalid-video-review-fixture-002")
    original_sha = digest(source)
    review_sha = digest(review)
    process, result = cli(root, folder, "--execute", "--ffprobe", str(root / "missing-ffprobe"))
    assert process.returncode == 0, process.stderr
    assert result.get("manifest_path"), "真实 CLI RESULT 缺少 manifest_path"
    path = Path(result["manifest_path"])
    assert path.parent.parent == root / "_orientation_sort_batches"
    manifest = validate_manifest(path, root)
    assert path.parent.name.endswith("-" + manifest["RunId"])
    assert manifest["State"] == "Completed"
    assert [entry["Kind"] for entry in manifest["Entries"]] == ["Copy", "Archive"]
    for entry in manifest["Entries"]:
        assert entry["State"] == "Applied" and entry["UndoState"] == "None"
        assert entry["Sha256"] == original_sha and entry["Length"] == len(b"extension-only-raw-fixture-001")
        assert digest(Path(entry["Target"])) == original_sha
    assert not source.exists() and digest(review) == review_sha
    assert result["copied"] == 1 and result["review"] == 1
    module = load_sorter()
    (path.parent / "excluded.ARW").write_bytes(b"must-not-be-enumerated")
    assert module.iter_source_videos(root) == [review], "复扫必须排除分类、原素材和批次目录"
    return {"manifest": str(path), "source_sha256": original_sha, "review_sha256": review_sha, "result": result}


def manifest_in(root):
    paths = list((root / "_orientation_sort_batches").glob("*/manifest.json"))
    assert len(paths) == 1, paths
    return paths[0], validate_manifest(paths[0], root)


def case_readonly(folder):
    records = []
    for mode in ("--dry-run", "--identify-json"):
        work = folder / mode.lstrip("-")
        work.mkdir()
        source = work / "sample.ARW"
        source.write_bytes(b"read-only-image-fixture")
        original = digest(source)
        process, result = cli(work, work, mode)
        assert process.returncode == 0, process.stderr
        assert not (work / "_orientation_sort_batches").exists()
        assert digest(source) == original
        if mode == "--identify-json":
            assert set(p.name for p in work.iterdir()) == {source.name, "stdout.txt", "stderr.txt", "command.json"}
        else:
            assert result["manifest_path"] == ""
        records.append({"mode": mode, "source_sha256": original})
    return {"checks": records}


def case_existing(folder):
    root = folder / "261127"
    root.mkdir()
    source = root / "existing.ARW"
    source.write_bytes(b"existing-identical-classified-fixture")
    original = digest(source)
    target = root / "261127arw" / source.name
    target.parent.mkdir()
    shutil.copyfile(source, target)
    process, result = cli(root, folder, "--execute")
    assert process.returncode == 0, process.stderr
    path, manifest = manifest_in(root)
    assert [entry["Kind"] for entry in manifest["Entries"]] == ["Archive"], manifest
    assert manifest["Entries"][0]["State"] == "Applied" and manifest["State"] == "Completed"
    assert not source.exists() and digest(target) == original and result["copied"] == 0
    return {"manifest": str(path), "sha256": original, "result": result}


def make_video(root):
    # 沿用 threefix：Pillow 合成有上下标记的帧，再用本机 ffmpeg 生成短视频。
    from PIL import Image, ImageDraw
    frame = root / "frame.png"
    image = Image.new("RGB", (320, 180), "#183044")
    draw = ImageDraw.Draw(image)
    draw.ellipse((146, 32, 174, 60), fill="#ffdcaf")
    draw.line((160, 60, 160, 120), fill="white", width=9)
    draw.text((12, 12), "UP ^", fill="#ffdb00")
    image.save(frame)
    video = root / "sample.mp4"
    command = ["ffmpeg", "-v", "error", "-y", "-loop", "1", "-i", str(frame), "-t", "0.24", "-r", "25",
               "-c:v", "mpeg4", "-q:v", "2", "-threads", "1", "-pix_fmt", "yuv420p", str(video)]
    process = subprocess.run(command, cwd=ROOT, capture_output=True, text=True, encoding="utf-8", timeout=30)
    write_json(root.parent / "ffmpeg.json", {"time": now(), "command": command, "exit_code": process.returncode,
                                            "stdout": process.stdout, "stderr": process.stderr})
    assert process.returncode == 0, process.stderr
    # 帧只作视频构建资产，不作为此次整理输入；仍留在证据根目录内。
    frame.rename(root.parent / "frame.png")
    return video


def case_delete(folder):
    root = folder / "261127"
    root.mkdir()
    source = make_video(root)
    original = digest(source)
    image = root / "keep.NEF"
    review = root / "review.MP4"
    image.write_bytes(b"extension-only-image-is-not-deleted")
    review.write_bytes(b"invalid-review-video-is-not-deleted")
    image_sha, review_sha = digest(image), digest(review)
    process, result = cli(root, folder, "--execute", "--delete-originals-after-verify", "--workers", "4")
    assert process.returncode == 0, process.stderr
    path, manifest = manifest_in(root)
    deletes = [entry for entry in manifest["Entries"] if entry["Kind"] == "Delete"]
    assert len(deletes) == 1 and len(manifest["Entries"]) == 3, manifest
    assert deletes[0]["Source"] == str(source) and deletes[0]["Sha256"] == original
    assert digest(Path(deletes[0]["Target"])) == original and not source.exists()
    assert all(entry["State"] == "Applied" for entry in manifest["Entries"])
    assert manifest["State"] == "Completed" and digest(image) == image_sha and digest(review) == review_sha
    assert not any(entry["Kind"] == "Archive" or entry["Source"] == str(review) for entry in manifest["Entries"])
    return {"manifest": str(path), "video_sha256": original, "image_sha256": image_sha,
            "review_sha256": review_sha, "result": result}


def invoke_worker(folder, mode):
    command = [sys.executable, "-I", "-B", str(Path(__file__).resolve()), "--evidence-root", str(folder)]
    if mode == "lock-probe":
        request = json.loads((folder / "lock-request.json").read_text(encoding="utf-8"))
        # 证据目录包含锁本身；日志另放子目录，避免覆盖真实整理 CLI 输出。
        command[command.index("--evidence-root") + 1] = str(folder.parent)
        command.extend(["--probe-lock", request["path"]])
        if request["expect_locked"]:
            command.append("--expect-locked")
    else:
        command.extend(["--worker", mode])
    process = subprocess.run(command, cwd=ROOT, capture_output=True, text=True, encoding="utf-8", timeout=60)
    (folder / "stdout.txt").write_text(process.stdout, encoding="utf-8")
    (folder / "stderr.txt").write_text(process.stderr, encoding="utf-8")
    write_json(folder / "command.json", {"time": now(), "command": command, "exit_code": process.returncode})
    return process


def wait_for_signal(path, process=None, timeout=20):
    deadline = time.monotonic() + timeout
    while time.monotonic() < deadline:
        if path.exists():
            return True
        if process is not None and process.poll() is not None:
            return False
        time.sleep(0.02)
    raise TimeoutError(f"等待文件同步信号超时: {path}")


def external_writer_worker(folder):
    module = load_sorter()
    request = json.loads((folder / "writer-request.json").read_text(encoding="utf-8"))
    root, source, manifest_path = (Path(request[key]) for key in ("root", "source", "manifest"))
    assert root.is_relative_to(folder.parent) and source.is_relative_to(root)
    assert manifest_path.is_relative_to(root)
    original_open = Path.open
    observation = {"time": now(), "pid": os.getpid(), "reached_gate": False, "request": request}

    def gated_source_open(path, mode="r", *args, **kwargs):
        stream = original_open(path, mode, *args, **kwargs)
        if path == source and mode == "rb" and not observation["reached_gate"]:
            observation.update(reached_gate=True, reached_at=now(),
                               disk_manifest_at_gate=validate_manifest(manifest_path, root))
            # 同步门原子发布，避免父进程读到只创建尚未写完的 JSON。
            ready = folder / "ready.json"
            temporary = folder / "ready.json.tmp"
            write_json(temporary, observation)
            os.replace(temporary, ready)
            try:
                wait_for_signal(folder / "release.json", timeout=40)
            except BaseException:
                stream.close()
                raise
        return stream

    args = [str(SCRIPT), str(root), "--execute", "--manifest", str(manifest_path),
            "--group-mode", "selected", "--workers", "1", "--sources-stdin",
            "--ffprobe", str(root / "missing-ffprobe")]
    try:
        with ExitStack() as stack:
            stack.enter_context(patch.object(Path, "open", gated_source_open))
            stack.enter_context(patch.object(sys, "argv", args))
            stack.enter_context(patch.object(sys, "stdin", io.StringIO(json.dumps([str(source)]))))
            code = module.main()
        observation["exit_code"] = code
        return code
    finally:
        observation["finished_at"] = now()
        write_json(folder / "writer-result.json", observation)


def worker(folder, mode):
    if mode == "external-writer":
        return external_writer_worker(folder)
    module = load_sorter()
    root = folder / "261127"
    source = root / ("sample.mp4" if mode.startswith("delete-") else "sample.ARW")
    target = root / ("261127横版素材" if mode.startswith("delete-") else "261127arw") / source.name
    observation = {"mode": mode, "time": now(), "injected": False}
    original_open, original_replace = Path.open, os.replace
    original_copy = shutil.copyfileobj
    original_protected_open = module._manifest_module.open_protected_file
    source_bytes_before_run = source.read_bytes() if mode in {"delete-source-race", "archive-source-replace-race"} else None

    def observe(kind):
        path, manifest = manifest_in(root)
        assert manifest["Entries"][-1]["Kind"] == kind
        assert manifest["Entries"][-1]["State"] == "Pending", "文件动作前必须先持久化 Pending"
        observation.update(injected=True, manifest=str(path), before_action=manifest)
        write_json(folder / "hook.json", observation)

    def exclusive_race(path, mode="r", *args, **kwargs):
        if path == target and mode == "xb":
            observe("Copy")
            with builtins.open(path, "xb") as stream:
                stream.write(b"concurrent-writer-content-must-not-be-overwritten")
        return original_open(path, mode, *args, **kwargs)

    def failing_delete_open_file(stream):
        # 持有的真实源句柄已经核验；只在新系统删除边界注入相同取消/I/O故障。
        assert os.path.samestat(os.fstat(stream.fileno()), source.stat())
        observe("Delete" if mode.startswith("delete-") else "Archive")
        if mode == "cancel":
            raise KeyboardInterrupt("验证注入：句柄删除前取消")
        raise OSError("验证注入：源文件句柄删除失败")

    def failing_replace(src, dst):
        if Path(dst).name == "manifest.json" and not observation["injected"]:
            value = json.loads(Path(src).read_text(encoding="utf-8"))
            entries = value["Entries"]
            expected = "Applied" if mode == "persist-applied" else "Pending"
            if entries and entries[-1]["State"] == expected:
                observation.update(injected=True, time=now(), attempted=value)
                write_json(folder / "hook.json", observation)
                raise OSError("验证注入：manifest 原子替换失败")
        return original_replace(src, dst)

    def failing_copy(src, dst, *args, **kwargs):
        observe("Copy")
        dst.write(src.read(5))
        dst.flush()
        raise OSError("验证注入：复制部分内容后失败")

    def changed_copy(path, **kwargs):
        # Delete 的 Pending 已落盘、备份句柄打开前，真实改写可恢复副本。
        if path == target and not observation["injected"]:
            _, manifest = manifest_in(root)
            if manifest["Entries"] and manifest["Entries"][-1]["Kind"] == "Delete":
                observe("Delete")
                with builtins.open(target, "r+b") as stream:
                    original = stream.read(1)
                    stream.seek(0)
                    stream.write(bytes([original[0] ^ 1]))
        return original_protected_open(path, **kwargs)

    class SourceRaceReader:
        """在真实备份读取期间改写或替换源文件，不伪造摘要或删除结果。"""
        def __init__(self, stream):
            self.stream = stream

        def __enter__(self):
            self.stream.__enter__()
            return self

        def __exit__(self, *args):
            return self.stream.__exit__(*args)

        def __getattr__(self, name):
            return getattr(self.stream, name)

        def read(self, *args, **kwargs):
            if not observation["injected"]:
                observe("Delete" if mode.startswith("delete-") else "Archive")
                before = source.stat()
                backup = os.fstat(self.stream.fileno())
                replacement = bytearray(source_bytes_before_run)
                replacement[0] ^= 1
                observation.update(replacement_sha256=hashlib.sha256(replacement).hexdigest(),
                                   replacement_length=len(replacement), mutation_succeeded=False,
                                   mutation_kind="replace" if mode == "archive-source-replace-race" else "write",
                                   source_file_id_before=[before.st_dev, before.st_ino],
                                   backup_file_id=[backup.st_dev, backup.st_ino])
                try:
                    replacement_path = folder / "replacement.ARW" if mode == "archive-source-replace-race" else source
                    with original_open(replacement_path, "xb" if replacement_path != source else "r+b") as stream:
                        stream.write(replacement)
                        stream.flush()
                        os.fsync(stream.fileno())
                    if replacement_path != source:
                        os.replace(replacement_path, source)
                    observation["mutation_succeeded"] = True
                    observation["source_after_mutation_sha256"] = digest(source)
                    after = source.stat()
                    observation["source_file_id_after"] = [after.st_dev, after.st_ino]
                except OSError as exc:
                    observation["mutation_blocked"] = f"{type(exc).__name__}: {exc}"
                write_json(folder / "hook.json", observation)
            return self.stream.read(*args, **kwargs)

    race_target = root / "261127原素材" / source.name if mode == "archive-source-replace-race" else target
    race_kind = "Archive" if mode == "archive-source-replace-race" else "Delete"

    def source_race_open(path, **kwargs):
        stream = original_protected_open(path, **kwargs)
        if path == race_target and not observation["injected"]:
            _, manifest = manifest_in(root)
            if (manifest["Entries"] and manifest["Entries"][-1]["Kind"] == race_kind
                    and manifest["Entries"][-1]["State"] == "Pending"):
                return SourceRaceReader(stream)
        return stream

    barrier, guard = threading.Barrier(4, timeout=15), threading.Lock()
    active, peak = 0, 0

    def concurrent_copy(src, dst, *args, **kwargs):
        nonlocal active, peak
        with guard:
            active += 1
            peak = max(peak, active)
        try:
            barrier.wait()
            return original_copy(src, dst, *args, **kwargs)
        finally:
            with guard:
                active -= 1

    args = [str(SCRIPT), str(root), "--execute", "--group-mode", "selected", "--workers", "1"]
    if mode.startswith("delete-"):
        args.append("--delete-originals-after-verify")
    else:
        args.extend(["--ffprobe", str(root / "missing-ffprobe")])
    if mode == "parallel":
        args[args.index("--workers") + 1] = "4"
    with ExitStack() as stack:
        if mode == "race":
            stack.enter_context(patch.object(Path, "open", exclusive_race))
        elif mode in {"archive-fail", "cancel", "delete-fail"}:
            stack.enter_context(patch.object(module._manifest_module, "delete_open_file", failing_delete_open_file))
        elif mode.startswith("persist-"):
            stack.enter_context(patch.object(os, "replace", failing_replace))
        elif mode == "copy-fail":
            stack.enter_context(patch.object(shutil, "copyfileobj", failing_copy))
        elif mode == "delete-mismatch":
            stack.enter_context(patch.object(module._manifest_module, "open_protected_file", changed_copy))
        elif mode in {"delete-source-race", "archive-source-replace-race"}:
            stack.enter_context(patch.object(module._manifest_module, "open_protected_file", source_race_open))
        elif mode == "parallel":
            stack.enter_context(patch.object(shutil, "copyfileobj", concurrent_copy))
        stack.enter_context(patch.object(sys, "argv", args))
        code = module.main()
    observation.update(finished_at=now(), exit_code=code, peak_parallel_copies=peak)
    write_json(folder / "hook.json", observation)
    return code


def case_fault(folder, mode):
    root = folder / "261127"
    root.mkdir()
    source = make_video(root) if mode.startswith("delete-") else root / "sample.ARW"
    if not mode.startswith("delete-"):
        source.write_bytes(b"synthetic-original-that-must-remain-recoverable")
    original = digest(source)
    process = invoke_worker(folder, mode)
    assert process.returncode == (130 if mode == "cancel" else 1), process.stderr
    path, manifest = manifest_in(root)
    hook = json.loads((folder / "hook.json").read_text(encoding="utf-8"))
    assert hook["injected"] and digest(source) == original
    assert manifest["State"] == "Interrupted", manifest
    entries = manifest["Entries"]
    if mode in {"archive-fail", "cancel"}:
        assert [(entry["Kind"], entry["State"]) for entry in entries] == [("Copy", "Applied"), ("Archive", "Pending")]
        assert digest(Path(entries[1]["Target"])) == original
    elif mode == "race":
        assert [(entry["Kind"], entry["State"]) for entry in entries] == [("Copy", "NotApplied")]
        assert Path(entries[0]["Target"]).read_bytes() == b"concurrent-writer-content-must-not-be-overwritten"
    elif mode == "persist-pending":
        assert entries == [] and not (root / "261127arw/sample.ARW").exists()
    elif mode in {"persist-applied", "copy-fail"}:
        assert [(entry["Kind"], entry["State"]) for entry in entries] == [("Copy", "Pending")]
        if mode == "persist-applied":
            assert digest(Path(entries[0]["Target"])) == original
        else:
            assert Path(entries[0]["Target"]).stat().st_size == 5
    elif mode.startswith("delete-"):
        assert [(entry["Kind"], entry["State"]) for entry in entries] == [
            ("Copy", "Applied"), ("Delete", "Pending" if mode == "delete-fail" else "NotApplied")]
        if mode == "delete-fail":
            assert digest(Path(entries[1]["Target"])) == original
        else:
            assert digest(Path(entries[1]["Target"])) != original
    return {"manifest": str(path), "source_sha256": original, "exit_code": process.returncode,
            "hook": str(folder / "hook.json"), "note": "故障由独立 -I 子进程在文件系统边界注入，不代表操作系统真实故障。"}


def case_source_race(folder, mode):
    root = folder / "261127"
    root.mkdir()
    is_delete = mode == "delete-source-race"
    source = make_video(root) if is_delete else root / "sample.ARW"
    if not is_delete:
        source.write_bytes(b"synthetic-original-before-source-path-replacement")
    original = digest(source)
    process = invoke_worker(folder, mode)
    path, manifest = manifest_in(root)
    hook = json.loads((folder / "hook.json").read_text(encoding="utf-8"))
    kind = "Delete" if is_delete else "Archive"
    entries = [entry for entry in manifest["Entries"] if entry["Kind"] == kind]
    result = {"time": now(), "mode": mode, "manifest": str(path), "hook": str(folder / "hook.json"),
              "source": str(source), "original_sha256": original, "exit_code": process.returncode,
              "source_exists": source.exists(), "source_sha256": digest(source) if source.exists() else None,
              "replacement_sha256": hook.get("replacement_sha256"),
              "mutation_succeeded": hook.get("mutation_succeeded"), "action_entries": entries,
              "backup_sha256": {entry["Target"]: digest(Path(entry["Target"])) for entry in entries}}
    # 先落观测证据再断言，失败也能看见被删除的新内容摘要及 Applied 记录。
    write_json(folder / "race-result.json", result)
    assert hook["injected"], f"未进入 {kind} Pending 后的备份读取窗口，不能声称覆盖了竞态"
    assert len(entries) == 1 and all(value == original for value in result["backup_sha256"].values()), result
    if not is_delete:
        assert hook["source_file_id_before"] == hook["backup_file_id"], "替换前必须已建立真实硬链接"
    if hook["mutation_succeeded"]:
        assert hook["source_after_mutation_sha256"] == hook["replacement_sha256"] != original, hook
        if not is_delete:
            assert hook["source_file_id_after"] != hook["source_file_id_before"], "必须真实替换源路径而非仅改写"
        assert result["source_exists"] and result["source_sha256"] == hook["replacement_sha256"], (
            "备份 hash 期间已成功写入或替换的新源内容被删除；详见 race-result.json", result)
        assert entries[0]["State"] != "Applied", result
    else:
        assert hook.get("mutation_blocked"), hook
    return result


def case_external(folder):
    root = folder / "261127"
    root.mkdir()
    source = root / "sample.ARW"
    source.write_bytes(b"parent-created-manifest-child-extension")
    original = digest(source)
    module = load_sorter()
    parent = module.SortManifest(root)
    batch_lock = None
    try:
        # 父进程已有一项实际分类动作，子进程不能清空，也不能从 Id=1 重编。
        prior = root / "261127原素材/parent.ARW"
        prior.parent.mkdir()
        prior.write_bytes(b"parent-classified-fixture")
        target = root / "261127arw/parent.ARW"
        target.parent.mkdir()
        entry = parent.begin("Copy", prior, target, digest(prior), prior.stat().st_size)
        shutil.copyfile(prior, target)
        parent.mark(entry, "Applied")
        before = json.loads(parent.path.read_text(encoding="utf-8"))
        # 模拟 C# 已让出 writer、仍保留主锁的准确子进程阶段。
        parent.close()
        batch_lock = module._manifest_module.ManifestFileLock(Path(str(parent.path) + ".lock"))
        request = {"path": str(parent.path) + ".lock", "expect_locked": True}
        locked = folder / "locked"
        locked.mkdir()
        write_json(locked / "lock-request.json", request)
        assert invoke_worker(locked, "lock-probe").returncode == 0, "另一个进程必须拿不到独立批次锁"
        process, result = cli(root, folder, "--execute", "--manifest", str(parent.path))
        assert process.returncode == 0, process.stderr
        manifest = validate_manifest(parent.path, root)
        assert manifest["RunId"] == before["RunId"] and manifest["CreatedAt"] == before["CreatedAt"]
        assert manifest["Entries"][0] == before["Entries"][0]
        assert [entry["Kind"] for entry in manifest["Entries"]] == ["Copy", "Copy", "Archive"]
        assert manifest["State"] == "Completed" and result["manifest_path"] == str(parent.path)
        assert len(list((root / "_orientation_sort_batches").iterdir())) == 1
    finally:
        parent.close()
        if batch_lock is not None:
            batch_lock.close()
    request["expect_locked"] = False
    unlock = folder / "unlocked"
    unlock.mkdir()
    write_json(unlock / "lock-request.json", request)
    assert invoke_worker(unlock, "lock-probe").returncode == 0, "结束后应释放锁"
    return {"manifest": str(parent.path), "source_sha256": original, "result": result,
            "note": "父进程锁使用相同 Win32 FileShare.None 语义；未执行 C#。"}


def case_external_two_writers(folder):
    root = folder / "261127"
    root.mkdir()
    sources = [root / f"writer-{index}.ARW" for index in (1, 2)]
    for index, source in enumerate(sources, 1):
        source.write_bytes(f"synthetic-external-writer-{index}-content".encode())
    original_sha = {str(source): digest(source) for source in sources}
    module = load_sorter()
    parent = module.SortManifest(root)
    try:
        prior = root / "261127原素材/parent.ARW"
        target = root / "261127arw/parent.ARW"
        prior.parent.mkdir()
        target.parent.mkdir()
        prior.write_bytes(b"parent-entry-must-survive-two-writers")
        entry_id = parent.begin("Copy", prior, target, digest(prior), prior.stat().st_size)
        shutil.copyfile(prior, target)
        parent.mark(entry_id, "Applied")
        path = parent.path
        initial = validate_manifest(path, root)
        write_json(folder / "initial-manifest.json", initial)
    finally:
        parent.close()

    # 只模拟父进程持主锁；活动写者必须由产品自行排他，测试不替它加 writer 锁。
    lock = module._manifest_module.ManifestFileLock(Path(str(path) + ".lock"))
    processes, log_streams, workers = [], [], []

    def start_writer(index):
        work = folder / f"writer-{index + 1}"
        work.mkdir()
        write_json(work / "writer-request.json", {"time": now(), "root": str(root),
                                                  "source": str(sources[index]), "manifest": str(path)})
        command = [sys.executable, "-I", "-B", str(Path(__file__).resolve()),
                   "--evidence-root", str(work), "--worker", "external-writer"]
        stdout = (work / "stdout.txt").open("w", encoding="utf-8")
        stderr = (work / "stderr.txt").open("w", encoding="utf-8")
        log_streams.extend([stdout, stderr])
        process = subprocess.Popen(command, cwd=ROOT, stdout=stdout, stderr=stderr)
        processes.append(process)
        workers.append(work)
        write_json(work / "command.json", {"time": now(), "command": command, "pid": process.pid})
        return process, work

    second_ready, after_second, final = False, None, None
    try:
        first, first_folder = start_writer(0)
        assert wait_for_signal(first_folder / "ready.json", first), "第一写者未到达真实源文件读取窗口"
        first_ready = json.loads((first_folder / "ready.json").read_text(encoding="utf-8"))
        assert first_ready["disk_manifest_at_gate"] == initial, first_ready
        second, second_folder = start_writer(1)
        second_ready = wait_for_signal(second_folder / "ready.json", second)
        if second_ready:
            # 两者均已读 Running；让第二写者先完成，随后第一写者用旧内存状态继续。
            write_json(second_folder / "release.json", {"time": now()})
        second.wait(timeout=20)
        after_second = validate_manifest(path, root)
        write_json(folder / "after-second-manifest.json", after_second)
        write_json(first_folder / "release.json", {"time": now()})
        first.wait(timeout=20)
        final = validate_manifest(path, root)
        write_json(folder / "final-manifest.json", final)
    finally:
        for work in workers:
            write_json(work / "release.json", {"time": now(), "cleanup": True})
        for process, work in zip(processes, workers):
            try:
                process.wait(timeout=10)
            except subprocess.TimeoutExpired:
                process.kill()
                process.wait(timeout=10)
            command_record = json.loads((work / "command.json").read_text(encoding="utf-8"))
            command_record.update(finished_at=now(), exit_code=process.returncode)
            write_json(work / "command.json", command_record)
        for stream in log_streams:
            stream.close()
        lock.close()

    lost = [entry for entry in after_second["Entries"] if entry not in final["Entries"]]
    result = {"time": now(), "manifest": str(path), "original_sha256": original_sha,
              "first_exit_code": first.returncode, "second_exit_code": second.returncode,
              "first_pid": first.pid, "second_pid": second.pid, "second_reached_gate": second_ready,
              "lost_entries": lost, "initial_entries": initial["Entries"],
              "after_second_entries": after_second["Entries"], "final_entries": final["Entries"],
              "second_source_exists": sources[1].exists(),
              "second_source_sha256": digest(sources[1]) if sources[1].exists() else None,
              "note": "两个独立 -I 进程运行真实 --manifest CLI；文件信号只控制源读取顺序，不替换锁或清单保存。"}
    problems = []
    if second.returncode == 0 or second_ready:
        problems.append("第一写者活动期间第二写者未被立即拒绝")
    if after_second != initial:
        problems.append("第二写者被拒绝前已改写父清单")
    if lost:
        problems.append("先落盘的 Entries 被另一写者覆盖丢失")
    if not sources[1].exists() or digest(sources[1]) != original_sha[str(sources[1])]:
        problems.append("第二写者不应执行素材动作")
    if first.returncode != 0 or final["Entries"][:len(initial["Entries"])] != initial["Entries"]:
        problems.append("第一写者失败或父进程 Entries 被改变")
    if [(entry["Kind"], entry["State"]) for entry in final["Entries"][len(initial["Entries"]):]] != [
            ("Copy", "Applied"), ("Archive", "Applied")]:
        problems.append("第一写者的完整动作记录不符")
    result["problems"] = problems
    write_json(folder / "race-result.json", result)
    assert not problems, (problems, str(folder / "race-result.json"))
    return result


def case_existing_mismatch(folder):
    root = folder / "261127"
    root.mkdir()
    source = root / "sample.ARW"
    source.write_bytes(b"source-data")
    target = root / "261127arw" / source.name
    target.parent.mkdir()
    target.write_bytes(b"target-data")  # 同长度内容不同，不能归置或删除原件。
    original, target_sha = digest(source), digest(target)
    process, result = cli(root, folder, "--execute")
    assert process.returncode == 1, process.stderr
    path, manifest = manifest_in(root)
    assert manifest["Entries"] == [] and manifest["State"] == "Interrupted"
    assert digest(source) == original and digest(target) == target_sha
    return {"manifest": str(path), "source_sha256": original, "target_sha256": target_sha, "result": result}


def case_parallel(folder):
    root = folder / "261127"
    root.mkdir()
    originals = {}
    for index in range(4):
        source = root / f"parallel-{index}.ARW"
        source.write_bytes((f"parallel-fixture-{index}\n" * 8192).encode())
        originals[str(source)] = digest(source)
    process = invoke_worker(folder, "parallel")
    assert process.returncode == 0, process.stderr
    path, manifest = manifest_in(root)
    assert len(manifest["Entries"]) == 8 and manifest["State"] == "Completed"
    assert all(entry["State"] == "Applied" and entry["Sha256"] == originals[entry["Source"]]
               and digest(Path(entry["Target"])) == entry["Sha256"] for entry in manifest["Entries"])
    hook = json.loads((folder / "hook.json").read_text(encoding="utf-8"))
    assert hook["peak_parallel_copies"] == 4, hook
    return {"manifest": str(path), "original_sha256": originals, "peak_parallel_copies": hook["peak_parallel_copies"]}


def case_reject_overwrite(folder):
    root = folder / "261127"
    root.mkdir()
    source = root / "sample.ARW"
    source.write_bytes(b"overwrite-option-must-be-rejected-before-actions")
    original = digest(source)
    process, _ = cli(root, folder, "--execute", "--overwrite-mismatched")
    assert process.returncode == 2 and "--overwrite-mismatched" in process.stderr
    assert list(root.iterdir()) == [source] and digest(source) == original
    return {"source_sha256": original, "exit_code": process.returncode, "manifest_created": False}


def directory_link(link, target, evidence):
    try:
        link.symlink_to(target, target_is_directory=True)
        write_json(evidence, {"time": now(), "kind": "symlink", "link": str(link), "target": str(target)})
    except OSError:
        if os.name != "nt":
            raise
        command = ["cmd.exe", "/d", "/c", "mklink", "/J", str(link), str(target)]
        process = subprocess.run(command, cwd=ROOT, capture_output=True, text=True, encoding="utf-8", errors="replace", timeout=10)
        write_json(evidence, {"time": now(), "kind": "junction", "command": command,
                              "exit_code": process.returncode, "stdout": process.stdout, "stderr": process.stderr})
        assert process.returncode == 0, process.stderr


def case_reparse(folder, mode):
    real = folder / "261127"
    real.mkdir()
    outside = folder / "outside"
    outside.mkdir()
    source = real / "sample.ARW"
    source.write_bytes(b"reparse-boundary-original-fixture")
    original = digest(source)
    if mode == "root":
        root = folder / "selected-link"
        directory_link(root, real, folder / "link.json")
    else:
        root = real
        link = root / ("261127arw" if mode == "target" else "nested")
        directory_link(link, outside, folder / "link.json")
    process, result = cli(root, folder, "--execute")
    assert process.returncode == 1, process.stderr
    assert digest(source) == original and list(outside.iterdir()) == []
    if mode == "root":
        assert not (real / "_orientation_sort_batches").exists()
        path = None
    else:
        path, manifest = manifest_in(real)
        assert manifest["State"] == "Interrupted" and manifest["Entries"] == []
    return {"manifest": str(path) if path else None, "source_sha256": original, "result": result,
            "link": str(folder / "link.json")}


def case_external_reject(folder):
    module = load_sorter()
    checks = []
    for mode in ("location", "run-id", "root", "outside-source", "outside-target", "batch-source", "duplicate", "reparse-target"):
        work = folder / mode
        work.mkdir()
        root = work / "261127"
        root.mkdir()
        source = root / "sample.ARW"
        source.write_bytes(b"invalid-parent-manifest-must-not-write-material")
        original = digest(source)
        parent = module.SortManifest(root)
        try:
            path = parent.path
            value = json.loads(path.read_text(encoding="utf-8"))
            parent.close()  # 负例必须真的走到协议校验，不能被父写者锁提前挡住而假绿。
            if mode == "location":
                path = root / "manifest.json"
            elif mode == "run-id":
                value["RunId"] = "0" * 32
            elif mode == "root":
                value["Root"] = str(work)
            elif mode in {"outside-source", "outside-target", "batch-source", "reparse-target"}:
                entry_source = work / "outside.ARW" if mode == "outside-source" else source
                entry_target = work / "outside-copy.ARW" if mode == "outside-target" else root / "261127arw/sample.ARW"
                if mode == "batch-source":
                    entry_source = parent.path.parent / "forbidden.ARW"
                if mode == "reparse-target":
                    destination = work / "outside"
                    destination.mkdir()
                    directory_link(root / "261127arw", destination, work / "link.json")
                value["Entries"] = [{"Id": 1, "Kind": "Copy", "Source": str(entry_source), "Target": str(entry_target),
                                     "Sha256": original, "Length": source.stat().st_size, "State": "Pending", "UndoState": "None"}]
            text = json.dumps(value, ensure_ascii=False, indent=2) + "\n"
            if mode == "duplicate":
                text = text.replace('"SchemaVersion": 1,', '"SchemaVersion": 1, "SchemaVersion": 1,', 1)
            path.write_text(text, encoding="utf-8")
            before = path.read_bytes()
            process, _ = cli(root, work, "--execute", "--manifest", str(path))
            assert process.returncode == 1, (mode, process.stderr)
            assert path.read_bytes() == before and digest(source) == original, mode
            assert not (root / "261127原素材").exists(), mode
            assert not (root / "261127arw/sample.ARW").exists(), mode
            checks.append({"mode": mode, "exit_code": process.returncode, "manifest": str(path), "source_sha256": original})
        finally:
            parent.close()
    return {"checks": checks}


CASES = {"default": case_default, "readonly": case_readonly, "existing": case_existing,
         "reject-overwrite": case_reject_overwrite, "reject-external": case_external_reject,
         **{"reparse-" + mode: (lambda folder, mode=mode: case_reparse(folder, mode)) for mode in ("root", "source", "target")},

         "existing-mismatch": case_existing_mismatch, "external": case_external, "delete": case_delete,
         **{mode: (lambda folder, mode=mode: case_source_race(folder, mode)) for mode in
            ("delete-source-race", "archive-source-replace-race")},
         "external-two-writers": case_external_two_writers,
         **{mode: (lambda folder, mode=mode: case_fault(folder, mode)) for mode in
            ("race", "archive-fail", "cancel", "copy-fail", "persist-pending", "persist-applied", "delete-fail", "delete-mismatch")},
         "parallel": case_parallel}


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--evidence-root", required=True, type=Path)
    parser.add_argument("--case", choices=["all", *CASES], default="all")
    parser.add_argument("--probe-lock", type=Path, help="供 C# 互操作测试：尝试获取传入证据目录内的同一个排他锁。")
    parser.add_argument("--expect-locked", action="store_true", help="配合 --probe-lock，预期另一个进程已持锁。")
    parser.add_argument("--worker", choices=["parallel", "race", "archive-fail", "cancel", "copy-fail",
                                            "persist-pending", "persist-applied", "delete-fail", "delete-mismatch",
                                            "delete-source-race", "archive-source-replace-race", "external-writer"],
                        help=argparse.SUPPRESS)
    args = parser.parse_args()
    output = args.evidence_root.expanduser().resolve()
    common_git = subprocess.run(["git", "rev-parse", "--path-format=absolute", "--git-common-dir"],
                                cwd=ROOT, capture_output=True, text=True, check=True).stdout.strip()
    b1_evidence = Path(common_git).resolve() / "studio-arch8-b1"
    arch8_b3_evidence = Path(common_git).resolve() / "studio-arch8-b3"
    if output == ROOT or not (output.is_relative_to(ROOT) or output.is_relative_to(b1_evidence)
                              or output == arch8_b3_evidence or output.is_relative_to(arch8_b3_evidence)):
        parser.error("--evidence-root 必须是项目内专用子目录或本仓 arch8 专用证据目录")
    if args.probe_lock is not None:
        path = Path(os.path.abspath(args.probe_lock))
        if not path.is_relative_to(output) or not path.parent.is_dir():
            parser.error("--probe-lock 必须位于传入证据根目录内的既有目录中")
        module = load_sorter()
        module._manifest_module.check_no_reparse(path)
        try:
            lock = module._manifest_module.ManifestFileLock(path)
        except OSError:
            locked = True
        else:
            lock.close()
            locked = False
        print(json.dumps({"time": now(), "path": str(path), "locked": locked, "expected_locked": args.expect_locked}, ensure_ascii=False))
        raise SystemExit(0 if locked == args.expect_locked else 1)
    if args.worker:
        raise SystemExit(worker(output, args.worker))
    output.mkdir(parents=True, exist_ok=True)
    run = output / (datetime.now().astimezone().strftime("%Y%m%d-%H%M%S") + "-" + uuid.uuid4().hex)
    run.mkdir()
    evidence = {"started_at": now(), "state": "Running", "scope": "仅项目内合成样本；不是 C#/UI 撤销验收；未构建。",
                "source_sha256": {str(SCRIPT): digest(SCRIPT), str(Path(__file__).resolve()): digest(Path(__file__).resolve())}, "cases": []}
    if MANIFEST_MODULE.exists():
        evidence["source_sha256"][str(MANIFEST_MODULE)] = digest(MANIFEST_MODULE)
    path = run / "evidence.json"
    write_json(path, evidence)
    try:
        for name, function in CASES.items():
            if args.case not in {"all", name}:
                continue
            folder = run / name
            folder.mkdir()
            result = function(folder)
            evidence["cases"].append({"name": name, "finished_at": now(), "state": "Passed", **result})
            write_json(path, evidence)
        evidence["state"] = "Passed"
    except BaseException as exc:
        evidence["state"] = "Failed"
        evidence["error"] = f"{type(exc).__name__}: {exc}"
        raise
    finally:
        evidence["finished_at"] = now()
        write_json(path, evidence)
        print(json.dumps({"state": evidence["state"], "evidence": str(path), "passed": len(evidence["cases"])}, ensure_ascii=False))


if __name__ == "__main__":
    main()
