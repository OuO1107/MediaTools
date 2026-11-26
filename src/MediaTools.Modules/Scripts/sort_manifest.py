#!/usr/bin/env python3
"""整理动作的先写日志协议；字段与 C# 整批撤销读取器保持一致。"""
from __future__ import annotations

from contextlib import contextmanager
from datetime import datetime
import hashlib
import json
import os
from pathlib import Path
import re
import stat
import threading
import uuid

BATCH_DIRECTORY = "_orientation_sort_batches"


class ManifestError(RuntimeError):
    """清单不可持久化时中止后续动作，不能当作普通文件冲突跳过。"""


def absolute_path(path: Path) -> Path:
    text = str(path)
    if not path.is_absolute() or text.startswith(("\\\\?\\", "\\\\.\\")):
        raise ManifestError(f"路径必须是普通绝对路径: {path}")
    full = Path(os.path.abspath(path))
    if os.name == "nt" and any(part.endswith((" ", ".")) or ":" in part for part in full.parts[1:]):
        raise ManifestError(f"拒绝路径别名或备用数据流: {path}")
    return full


def check_no_reparse(path: Path):
    for index, current in enumerate((path, *path.parents)):
        try:
            attributes = current.lstat()
        except FileNotFoundError:
            continue
        if stat.S_ISLNK(attributes.st_mode) or getattr(attributes, "st_file_attributes", 0) & 0x400:
            raise ManifestError(f"路径经过重解析点: {current}")
        if index and not stat.S_ISDIR(attributes.st_mode):
            raise ManifestError(f"父路径不是目录: {current}")


def canonical_root(root: Path) -> Path:
    root = absolute_path(root)
    check_no_reparse(root)
    if not root.is_dir():
        raise ManifestError(f"整理根目录不存在: {root}")
    return root


def check_path(root: Path, path: Path, *, allow_batch=False) -> Path:
    root, path = absolute_path(root), absolute_path(path)
    if path == root or not path.is_relative_to(root):
        raise ManifestError(f"路径越出整理根目录或指向根目录: {path}")
    relative = path.relative_to(root)
    if not allow_batch and relative.parts[0].casefold() == BATCH_DIRECTORY.casefold():
        raise ManifestError(f"文件动作不能指向批次记录目录: {path}")
    check_no_reparse(path)
    return path


def unique_object(pairs):
    result = {}
    for key, value in pairs:
        if key in result:
            raise ManifestError(f"整理清单包含重复属性: {key}")
        result[key] = value
    return result


def file_fingerprint(path: Path) -> tuple[str, int]:
    """以实际读出的字节计算摘要，并拒绝读取期间变化的文件。"""
    check_no_reparse(path)
    digest = hashlib.sha256()
    length = 0
    with path.open("rb") as stream:
        before = os.fstat(stream.fileno())
        while block := stream.read(1024 * 1024):
            digest.update(block)
            length += len(block)
        after = os.fstat(stream.fileno())
    current = path.stat()
    signature = lambda stat: (stat.st_dev, stat.st_ino, stat.st_size, stat.st_mtime_ns)
    if signature(before) != signature(after) or signature(after) != signature(current) or length != after.st_size:
        raise OSError(f"计算 SHA256 期间文件发生变化: {path}")
    return digest.hexdigest(), length


class ManifestFileLock:
    """Windows 与 FileShare.None 相同；其他平台使用内核排他锁。"""
    def __init__(self, path: Path):
        self._handle = None
        self._stream = None
        if os.name == "nt":
            import ctypes
            from ctypes import wintypes
            kernel = ctypes.WinDLL("kernel32", use_last_error=True)
            kernel.CreateFileW.argtypes = [wintypes.LPCWSTR, wintypes.DWORD, wintypes.DWORD,
                                          wintypes.LPVOID, wintypes.DWORD, wintypes.DWORD, wintypes.HANDLE]
            kernel.CreateFileW.restype = wintypes.HANDLE
            kernel.CloseHandle.argtypes = [wintypes.HANDLE]
            kernel.CloseHandle.restype = wintypes.BOOL
            handle = kernel.CreateFileW(str(path), 0x80000000 | 0x40000000, 0, None, 4, 0x80, None)
            if handle == wintypes.HANDLE(-1).value:
                raise OSError(ctypes.get_last_error(), f"整理清单正被占用或无法加锁: {path}")
            self._handle, self._kernel = handle, kernel
        else:
            import fcntl
            stream = path.open("a+b")
            try:
                fcntl.flock(stream.fileno(), fcntl.LOCK_EX | fcntl.LOCK_NB)
            except BaseException:
                stream.close()
                raise
            self._stream = stream

    def close(self):
        if self._handle is not None:
            self._kernel.CloseHandle(self._handle)
            self._handle = None
        if self._stream is not None:
            self._stream.close()
            self._stream = None


class SortManifest:
    def __init__(self, root: Path, path: Path | None = None):
        self.root = canonical_root(root)
        self._mutex = threading.RLock()
        self._file_lock = None
        self._failure = None
        if path is not None:
            # 父进程已持有同名 .lock；这里只读取并扩充，绝不能再次加锁或重置 Entries。
            self.path = absolute_path(path.expanduser())
            self.data = self._read()
            if self.data["State"] != "Running":
                raise ManifestError("仅可扩充 Running 状态的父进程清单")
            return
        run_id = uuid.uuid4().hex
        created = datetime.now().astimezone()
        batch = self.root / BATCH_DIRECTORY / (created.strftime("%Y%m%d-%H%M%S") + "-" + run_id)
        check_path(self.root, batch, allow_batch=True)
        batch.mkdir(parents=True, exist_ok=False)
        check_path(self.root, batch, allow_batch=True)
        self.path = batch / "manifest.json"
        try:
            lock_path = check_path(self.root, Path(str(self.path) + ".lock"), allow_batch=True)
            self._file_lock = ManifestFileLock(lock_path)
            self.data = {"SchemaVersion": 1, "RunId": run_id, "Root": str(self.root),
                         "CreatedAt": created.isoformat(), "State": "Running", "Entries": []}
            with self._mutex:
                self._save_locked()
        except BaseException:
            self.close()
            raise

    def _check_location(self):
        path = check_path(self.root, self.path, allow_batch=True)
        relative = path.relative_to(self.root)
        if (len(relative.parts) != 3 or relative.parts[0] != BATCH_DIRECTORY or relative.parts[2] != "manifest.json"
                or not re.fullmatch(r"\d{8}-\d{6}-[0-9a-f]{32}", relative.parts[1])):
            raise ManifestError("记录必须位于根目录的标准批次目录中")
        datetime.strptime(relative.parts[1][:15], "%Y%m%d-%H%M%S")

    def check_paths(self, source: Path, target: Path):
        source, target = check_path(self.root, source), check_path(self.root, target)
        if source == target:
            raise ManifestError("记录的源与目标不能相同")
        return source, target

    def _read(self):
        self._check_location()
        with self.path.open("r", encoding="utf-8-sig") as stream:
            data = json.load(stream, object_pairs_hook=unique_object)
        if (not isinstance(data, dict) or set(data) != {"SchemaVersion", "RunId", "Root", "CreatedAt", "State", "Entries"}
                or type(data.get("SchemaVersion")) is not int or data["SchemaVersion"] != 1):
            raise ManifestError("整理清单属性必须完整匹配 SchemaVersion=1 协议")
        if not isinstance(data.get("Root"), str) or canonical_root(Path(data["Root"])) != self.root:
            raise ManifestError("整理清单 Root 与当前根目录不一致")
        if (not isinstance(data.get("RunId"), str) or not re.fullmatch(r"[0-9a-f]{32}", data["RunId"])
                or not self.path.parent.name.endswith("-" + data["RunId"])):
            raise ManifestError("整理清单 RunId 必须为小写 guidN 并匹配批次目录")
        if datetime.fromisoformat(data["CreatedAt"]).utcoffset() is None:
            raise ManifestError("整理清单 CreatedAt 必须带时区 offset")
        if data.get("State") not in {"Running", "Completed", "Interrupted", "Undoing", "Undone", "UndoStopped"}:
            raise ManifestError("整理清单批次状态无效")
        if not isinstance(data.get("Entries"), list):
            raise ManifestError("整理清单 Entries 必须为数组")
        for index, entry in enumerate(data["Entries"], 1):
            if (not isinstance(entry, dict)
                    or set(entry) != {"Id", "Kind", "Source", "Target", "Sha256", "Length", "State", "UndoState"}
                    or type(entry.get("Id")) is not int or entry["Id"] != index
                    or entry.get("Kind") not in {"Copy", "Archive", "Delete"}
                    or entry.get("State") not in {"Pending", "Applied", "NotApplied"}
                    or entry.get("UndoState") not in {"None", "Pending", "Applied"}
                    or type(entry.get("Length")) is not int or not 0 <= entry["Length"] <= 9223372036854775807
                    or not isinstance(entry.get("Sha256"), str) or not re.fullmatch(r"[0-9a-f]{64}", entry["Sha256"])
                    or any(not isinstance(entry.get(key), str) or not Path(entry[key]).is_absolute() for key in ("Source", "Target"))):
                raise ManifestError(f"整理清单第 {index} 条动作无效")
            self.check_paths(Path(entry["Source"]), Path(entry["Target"]))
            if entry["UndoState"] != "None" and (entry["State"] != "Applied" or data["State"] not in {"Undoing", "Undone", "UndoStopped"}):
                raise ManifestError("批次与动作撤销状态矛盾")
        paths = {Path(entry[key]) for entry in data["Entries"] for key in ("Source", "Target")}
        if any(parent in paths for path in paths for parent in path.parents):
            raise ManifestError("清单中文件路径与父目录相互冲突")
        return data

    def ensure_writable(self):
        with self._mutex:
            if self._failure is not None:
                raise ManifestError("清单持久化曾失败，停止后续文件动作") from self._failure
            if self.data["State"] != "Running":
                raise ManifestError("批次不再处于 Running，停止后续文件动作")

    def _save_locked(self, *, finishing=False):
        if not finishing:
            self.ensure_writable()
        temporary = self.path.with_name(self.path.name + "." + uuid.uuid4().hex + ".tmp")
        try:
            self._check_location()
            check_path(self.root, temporary, allow_batch=True)
            with temporary.open("x", encoding="utf-8", newline="\n") as stream:
                json.dump(self.data, stream, ensure_ascii=False, indent=2)
                stream.write("\n")
                stream.flush()
                os.fsync(stream.fileno())
            self._check_location()
            check_path(self.root, temporary, allow_batch=True)
            os.replace(temporary, self.path)
        except BaseException as exc:
            self._failure = exc
            if isinstance(exc, (KeyboardInterrupt, SystemExit)):
                raise
            raise ManifestError(f"整理清单持久化失败: {self.path}: {exc}") from exc
        finally:
            try:
                check_path(self.root, temporary, allow_batch=True)
                temporary.unlink(missing_ok=True)
            except (OSError, ManifestError):
                pass  # 仅清理安全路径下的临时文件；主清单写入错误始终向上抛出。

    def begin(self, kind: str, source: Path, target: Path, sha256: str, length: int) -> int:
        with self._mutex:
            self.ensure_writable()
            if kind not in {"Copy", "Archive", "Delete"}:
                raise ValueError("无效的整理动作")
            source, target = self.check_paths(source, target)
            entry_id = len(self.data["Entries"]) + 1
            self.data["Entries"].append({"Id": entry_id, "Kind": kind,
                "Source": str(source), "Target": str(target),
                "Sha256": sha256, "Length": length, "State": "Pending", "UndoState": "None"})
            self._save_locked()
            return entry_id

    def mark(self, entry_id: int, state: str):
        with self._mutex:
            self.ensure_writable()
            if state not in {"Applied", "NotApplied"}:
                raise ValueError("无效的整理动作结果")
            entry = self.data["Entries"][entry_id - 1]
            if entry["Id"] != entry_id or entry["State"] != "Pending":
                raise ManifestError("只能确认当前 Pending 动作")
            entry["State"] = state
            self._save_locked()

    def has_pending(self):
        with self._mutex:
            return any(entry["State"] == "Pending" for entry in self.data["Entries"])

    def finish(self, succeeded: bool):
        with self._mutex:
            if self._failure is not None:
                # 保存失败后内存可能领先磁盘。仅重新加载已落盘记录并标记中断，不把猜测写回。
                self.data = self._read()
            self.data["State"] = "Completed" if succeeded and self._failure is None and not self.has_pending() else "Interrupted"
            self._save_locked(finishing=True)

    def close(self):
        if self._file_lock is not None:
            self._file_lock.close()
            self._file_lock = None


@contextmanager
def standalone_manifest(root: Path):
    """兼容旧验证脚本直接调用动作函数；CLI 会显式复用同一个整批清单。"""
    manifest = SortManifest(root)
    try:
        try:
            yield manifest
        except BaseException:
            manifest.finish(False)
            raise
        else:
            manifest.finish(True)
    finally:
        manifest.close()
