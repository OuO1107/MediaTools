#!/usr/bin/env python3
"""Copy videos from a selected folder into orientation folders.

Default behavior is dry-run. Use --execute to copy files.
"""

from __future__ import annotations

import argparse
import csv
import importlib.util
import json
import math
import os
import re
import shutil
import subprocess
import sys
import threading
import time
from concurrent.futures import ThreadPoolExecutor, as_completed
from dataclasses import dataclass
from datetime import datetime
from pathlib import Path


# 使用明确的可信同目录文件，兼容父进程以及 python -I 的隔离导入。
_manifest_spec = importlib.util.spec_from_file_location("_orientation_sort_manifest", Path(__file__).with_name("sort_manifest.py"))
_manifest_module = importlib.util.module_from_spec(_manifest_spec)
_manifest_spec.loader.exec_module(_manifest_module)
SortManifest = _manifest_module.SortManifest
file_fingerprint = _manifest_module.file_fingerprint
verified_remove = _manifest_module.verified_remove
FileVerificationError = _manifest_module.FileVerificationError
standalone_manifest = _manifest_module.standalone_manifest
BATCH_DIRECTORY = _manifest_module.BATCH_DIRECTORY
check_path = _manifest_module.check_path


VIDEO_EXTENSIONS = {
    ".mp4",
    ".mov",
    ".m4v",
    ".avi",
    ".mkv",
    ".webm",
    ".wmv",
    ".mpg",
    ".mpeg",
    ".mts",
    ".m2ts",
    ".3gp",
    ".flv",
    ".ts",
    ".vob",
    ".rm",
    ".rmvb",
}

IMAGE_EXTENSIONS = {
    ".jpg", ".jpeg", ".png", ".webp", ".bmp", ".gif", ".tif", ".tiff", ".heic", ".heif",
    ".dng", ".arw", ".cr2", ".cr3", ".nef", ".orf", ".rw2", ".raf", ".srw", ".pef",
}

CATEGORY_NAMES = {
    "horizontal": "横版素材",
    "vertical": "竖版素材",
    "square": "方版素材",
    "review": "需人工确认",
    "unknown": "无法识别",
}

MIN_WORKERS = 1
MAX_WORKERS = 32
_THREAD_STATE = threading.local()
_CV2_MODULE = None
_PREFLIGHT_ERROR = ""
_PREFLIGHT_LOCK = threading.Lock()
_PREFLIGHT_DONE = False


@dataclass
class VideoPlan:
    group_name: str
    group_folder: Path
    source: Path
    destination: Path
    category: str
    category_name: str
    width: int | None
    height: int | None
    rotation: int
    display_width: int | None
    display_height: int | None
    status: str
    archive_destination: Path | None = None
    error: str = ""
    orientation_source: str = "metadata"
    visual_rotation: int = 0
    visual_score: float = 0.0
    source_length: int = -1
    source_mtime_ns: int = -1
    identify_ms: float = 0.0
    visual_ms: float = 0.0
    ffprobe_processes: int = 0
    was_copied: bool = False


def parse_args() -> argparse.Namespace:
    parser = argparse.ArgumentParser(
        description="Copy videos into 横版素材/竖版素材 folders from a selected folder."
    )
    parser.add_argument("root", help="Selected folder to scan.")
    mode = parser.add_mutually_exclusive_group()
    mode.add_argument("--execute", action="store_true", help="Actually copy files.")
    parser.add_argument("--manifest", type=Path, help="扩充父进程已创建且已加锁的整批 manifest.json；仅限 --execute。")
    mode.add_argument("--dry-run", action="store_true", help="Only report what would happen. Default.")
    parser.add_argument(
        "--identify-json",
        action="store_true",
        help="Read-only identify mode. Emit one JSON object per video and never write a report or copy files.",
    )
    inputs = parser.add_mutually_exclusive_group()
    inputs.add_argument("--sources-stdin", action="store_true", help="从标准输入 JSON 路径数组读取本次只读识别子集。")
    inputs.add_argument("--identified-stdin", action="store_true", help="从标准输入读取本会话已识别结果，执行前重新核对源文件状态。")
    parser.add_argument(
        "--group-mode",
        choices=["auto", "selected", "date"],
        default="auto",
        help="auto: date folders when found, otherwise selected folder. selected: all videos under selected folder. date: only videos under date folders.",
    )
    parser.add_argument(
        "--orientation-mode",
        choices=["fast", "accurate"],
        default="fast",
        help="快速模式按元数据归类；准确模式全量内容核查，矛盾、低置信或核查不可用时原位待确认。",
    )
    parser.add_argument(
        "--accurate-samples",
        type=int,
        default=5,
        help="Frame samples per video in accurate mode. Recommended: 3, 5, 8, or 10. Default: 5.",
    )
    parser.add_argument(
        "--date-folder-regex",
        default=r"^\d{4,6}$",
        help=r"Regex for date folders under root. Default: ^\d{4,6}$",
    )
    parser.add_argument(
        "--skip-existing",
        action="store_true",
        help="Skip destination files that already exist even when size differs.",
    )
    parser.add_argument(
        "--overwrite-mismatched",
        action="store_true",
        help="仅兼容只读预览；执行时拒绝此参数，分类目标始终不得覆盖。",
    )
    parser.add_argument(
        "--delete-originals-after-verify",
        action="store_true",
        help="执行并核对源文件与分类副本 SHA256 相同后，仅删除视频原件。",
    )
    parser.add_argument(
        "--report-dir",
        default="_orientation_sort_reports",
        help="Report folder under the selected root.",
    )
    parser.add_argument("--ffprobe", default="ffprobe", help="ffprobe executable path.")
    parser.add_argument(
        "--workers",
        type=int,
        default=8,
        help="Parallel workers for probing/copying. Range: 1-32. Default: 8.",
    )
    return parser.parse_args()


def normalize_workers(workers: int) -> int:
    return min(MAX_WORKERS, max(MIN_WORKERS, workers))


def normalize_accurate_samples(samples: int) -> int:
    return min(10, max(3, samples))


class ProgressReporter:
    def __init__(self, total_units: int, output=None) -> None:
        self.total_units = max(0, total_units)
        self.completed_units = 0
        self.output = output or sys.stdout

    def emit(self, stage: str, message: str, current: int = 0, total: int = 0) -> None:
        percent = 0.0
        if self.total_units > 0:
            percent = min(100.0, round(self.completed_units * 100.0 / self.total_units, 1))
        print(
            "PROGRESS:"
            + json.dumps(
                {
                    "stage": stage,
                    "message": message,
                    "current": current,
                    "total": total,
                    "completed": self.completed_units,
                    "total_units": self.total_units,
                    "percent": percent,
                },
                ensure_ascii=False,
            ),
            file=self.output,
            flush=True,
        )

    def advance(self, stage: str, message: str, current: int, total: int) -> None:
        self.completed_units += 1
        self.emit(stage, message, current, total)


def is_video(path: Path) -> bool:
    return path.is_file() and path.suffix.lower() in VIDEO_EXTENSIONS


def is_category_folder(folder_name: str, batch_name: str = "") -> bool:
    name = folder_name.casefold()
    return (name == BATCH_DIRECTORY.casefold()
            or any(name.endswith(suffix.casefold()) for suffix in (*CATEGORY_NAMES.values(), "原素材"))
            or any(name == extension[1:] or (batch_name and name == (batch_name + extension[1:]).casefold())
                   for extension in IMAGE_EXTENSIONS))


def safe_group_name(folder: Path) -> str:
    return folder.name.strip() or "已选文件夹"


def iter_source_videos(root: Path, progress: ProgressReporter | None = None) -> list[Path]:
    videos: list[Path] = []
    checked = 0
    _manifest_module.canonical_root(root)
    for current_root, dirs, files in os.walk(root):
        current = Path(current_root)
        safe_dirs = []
        for name in dirs:
            if not is_category_folder(name, current.name):
                check_path(root, current / name)
                safe_dirs.append(name)
        dirs[:] = safe_dirs
        for filename in files:
            checked += 1
            if progress and checked % 128 == 0:
                progress.emit("scan", f"枚举素材目录：已检查 {checked} 个文件", checked, 0)
            candidate = current / filename
            if candidate.suffix.lower() in VIDEO_EXTENSIONS | IMAGE_EXTENSIONS:
                check_path(root, candidate)
                if candidate.is_file():
                    videos.append(candidate)
    if progress:
        progress.emit("scan", f"枚举完成：检查 {checked} 个文件，找到 {len(videos)} 个视频", checked, checked)
    return sorted(videos, key=lambda item: str(item).lower())


def first_relative_part(root: Path, source: Path) -> str:
    try:
        relative = source.relative_to(root)
    except ValueError:
        return ""
    if len(relative.parts) <= 1:
        return ""
    return relative.parts[0]


def resolve_group(root: Path, source: Path, date_pattern: re.Pattern[str], group_mode: str) -> tuple[str, Path, Path] | None:
    root_name = safe_group_name(root)
    root_is_date = bool(date_pattern.search(root.name))

    if group_mode == "selected" or root_is_date:
        return root_name, root, source.relative_to(root)

    first_part = first_relative_part(root, source)
    if first_part and date_pattern.search(first_part):
        group_folder = root / first_part
        return first_part, group_folder, source.relative_to(group_folder)

    if group_mode == "date":
        return None

    return root_name, root, source.relative_to(root)


def probe_video(path: Path, ffprobe: str) -> tuple[int | None, int | None, int, str, int | None, int | None]:
    cmd = [
        ffprobe,
        "-v",
        "error",
        "-select_streams",
        "v:0",
        "-show_entries",
        "stream=width,height,sample_aspect_ratio,display_aspect_ratio:stream_tags=rotate:stream_side_data=rotation,displaymatrix",
        "-of",
        "json",
        str(path),
    ]
    try:
        completed = subprocess.run(
            cmd,
            check=False,
            capture_output=True,
            text=True,
            encoding="utf-8",
            errors="replace",
            timeout=15,
        )
    except subprocess.TimeoutExpired:
        return None, None, 0, "ffprobe timed out after 15 seconds", None, None
    except OSError as exc:
        return None, None, 0, str(exc), None, None

    if completed.returncode != 0:
        return None, None, 0, completed.stderr.strip() or f"ffprobe exited {completed.returncode}", None, None

    try:
        data = json.loads(completed.stdout or "{}")
    except json.JSONDecodeError as exc:
        return None, None, 0, f"invalid ffprobe json: {exc}", None, None

    streams = data.get("streams") if isinstance(data, dict) else None
    if not isinstance(streams, list) or not streams or not isinstance(streams[0], dict):
        return None, None, 0, "no valid first video stream", None, None

    stream = streams[0]
    width = stream.get("width")
    height = stream.get("height")
    rotation = 0

    try:
        width = int(width) if width else None
        height = int(height) if height else None
        if not width or not height or width <= 0 or height <= 0:
            raise ValueError("invalid first video stream dimensions")
        rotation = read_rotation(stream)
        display_width, display_height = width, height
        aspect = read_aspect_ratio(stream.get("sample_aspect_ratio"))
        if aspect is not None:
            display_width = round(width * aspect)
        else:
            aspect = read_aspect_ratio(stream.get("display_aspect_ratio"))
            if aspect is not None:
                display_width = round(height * aspect)
        if not 0 < display_width <= 2147483647:
            raise ValueError("invalid display dimensions")
    except (TypeError, ValueError, OverflowError) as exc:
        valid_width = width if isinstance(width, int) and width > 0 else None
        valid_height = height if isinstance(height, int) and height > 0 else None
        return valid_width, valid_height, rotation, str(exc), None, None

    return width, height, rotation, "", display_width, display_height


def read_aspect_ratio(value: object) -> float | None:
    try:
        numerator, denominator = (float(part) for part in str(value).split(":"))
        ratio = numerator / denominator
        return ratio if numerator > 0 and denominator > 0 and math.isfinite(ratio) else None
    except (ValueError, ZeroDivisionError):
        return None


def read_rotation(stream: dict) -> int:
    candidates: list[object] = []
    tags = stream.get("tags") or {}
    if not isinstance(tags, dict):
        raise ValueError("invalid rotation tags")
    if "rotate" in tags:
        candidates.append(tags["rotate"])
    for side_data in stream.get("side_data_list") or []:
        if not isinstance(side_data, dict):
            raise ValueError("invalid display side data")
        if "displaymatrix" in side_data:
            rows = [row.split(":", 1)[1] for row in str(side_data["displaymatrix"]).splitlines() if ":" in row]
            values = [int(value) for row in rows for value in row.split()]
            if len(values) != 9:
                raise ValueError("invalid display matrix")
            a, b, u, c, d, v, _x, _y, w = values
            a, b, c, d = (value / 65536 for value in (a, b, c, d))
            if (u != 0 or v != 0 or w != 1073741824
                    or abs(a * d - b * c - 1) > 0.0001
                    or abs(a * c + b * d) > 0.0001
                    or abs(abs(a) + abs(b) - 1) > 0.0001
                    or abs(abs(c) + abs(d) - 1) > 0.0001):
                raise ValueError("unsupported display matrix; manual review required")
        if "rotation" in side_data:
            candidates.append(side_data["rotation"])

    selected = 0
    for candidate in candidates:
        angle = float(candidate) % 360
        if not math.isfinite(angle) or abs(angle - round(angle / 90) * 90) > 0.01:
            raise ValueError("non-right-angle rotation; manual review required")
        selected = round(angle / 90) * 90 % 360
    return selected


def classify(width: int | None, height: int | None, rotation: int) -> tuple[str, int | None, int | None]:
    display_width = width
    display_height = height
    if rotation in {90, 270}:
        display_width, display_height = display_height, display_width

    if not display_width or not display_height or display_width <= 0 or display_height <= 0:
        return "unknown", display_width, display_height
    if display_width > display_height:
        return "horizontal", display_width, display_height
    if display_height > display_width:
        return "vertical", display_width, display_height
    return "square", display_width, display_height


def requires_content_analysis(width: int | None, height: int | None, rotation: int) -> bool:
    """准确模式核查所有视频；不再按形状或旋转筛掉候选。"""
    return True


def _rotate_frame(cv2, image, angle: int):
    if angle == 0:
        return image
    if angle == 90:
        return cv2.rotate(image, cv2.ROTATE_90_CLOCKWISE)
    if angle == 180:
        return cv2.rotate(image, cv2.ROTATE_180)
    return cv2.rotate(image, cv2.ROTATE_90_COUNTERCLOCKWISE)


def _score_orientation_frame(cv2, frame, cascades: tuple) -> dict[int, float]:
    frontal, profile, upper = cascades
    height, width = frame.shape[:2]
    scale = 720 / max(width, height)
    if scale < 1:
        frame = cv2.resize(frame, (int(width * scale), int(height * scale)))
    gray = cv2.cvtColor(frame, cv2.COLOR_BGR2GRAY)
    gray = cv2.equalizeHist(gray)
    scores: dict[int, float] = {}
    for angle in (0, 90, 180, 270):
        rotated = _rotate_frame(cv2, gray, angle)
        frame_height, frame_width = rotated.shape[:2]
        min_size = max(20, int(min(frame_height, frame_width) * 0.04))
        faces = list(frontal.detectMultiScale(rotated, 1.06, 3, minSize=(min_size, min_size)))
        profiles = list(profile.detectMultiScale(rotated, 1.06, 3, minSize=(min_size, min_size)))
        profiles += list(profile.detectMultiScale(cv2.flip(rotated, 1), 1.06, 3, minSize=(min_size, min_size)))
        upper_bodies = list(
            upper.detectMultiScale(
                rotated,
                1.04,
                2,
                minSize=(max(28, min_size), max(40, min_size)),
            )
        )
        score = 0.0
        area = max(1, frame_width * frame_height)
        score += sum((w * h) / area * 1000 for _, _, w, h in faces) * 3 + len(faces) * 8
        score += sum((w * h) / area * 1000 for _, _, w, h in profiles) * 2 + len(profiles) * 5
        score += sum((w * h) / area * 1000 for _, _, w, h in upper_bodies) * 0.5 + len(upper_bodies)
        scores[angle] = score
    return scores


def preflight_accurate_mode() -> str:
    """整批开始前确认 OpenCV 与级联可用，并预热当前线程的分类器。"""
    global _CV2_MODULE, _PREFLIGHT_ERROR
    try:
        import cv2  # type: ignore
    except Exception as exc:
        _PREFLIGHT_ERROR = f"accurate mode unavailable: OpenCV import failed: {exc}"
        return _PREFLIGHT_ERROR

    _CV2_MODULE = cv2
    paths = [
        Path(cv2.data.haarcascades) / "haarcascade_frontalface_default.xml",
        Path(cv2.data.haarcascades) / "haarcascade_profileface.xml",
        Path(cv2.data.haarcascades) / "haarcascade_upperbody.xml",
    ]
    missing = [str(path) for path in paths if not path.is_file()]
    if missing:
        _PREFLIGHT_ERROR = "accurate mode unavailable: missing OpenCV cascades: " + ", ".join(missing)
        return _PREFLIGHT_ERROR
    classifiers, error = _thread_classifiers(cv2, paths)
    if error:
        _PREFLIGHT_ERROR = error
        return error
    _PREFLIGHT_ERROR = ""
    return ""


def _thread_classifiers(cv2, paths: list[Path] | None = None) -> tuple[tuple, str]:
    cached = getattr(_THREAD_STATE, "classifiers", None)
    if cached is not None:
        return cached, ""
    if paths is None:
        paths = [
            Path(cv2.data.haarcascades) / "haarcascade_frontalface_default.xml",
            Path(cv2.data.haarcascades) / "haarcascade_profileface.xml",
            Path(cv2.data.haarcascades) / "haarcascade_upperbody.xml",
        ]
    classifiers = tuple(cv2.CascadeClassifier(str(path)) for path in paths)
    if any(classifier.empty() for classifier in classifiers):
        return (), "accurate mode unavailable: failed to load OpenCV cascades"
    _THREAD_STATE.classifiers = classifiers
    return classifiers, ""


def ensure_content_analysis_ready() -> None:
    """准确模式首个视频触发整批预检；快速模式不调用。"""
    global _PREFLIGHT_DONE
    with _PREFLIGHT_LOCK:
        if not _PREFLIGHT_DONE:
            preflight_error = preflight_accurate_mode()
            _PREFLIGHT_DONE = True
            if preflight_error:
                print(preflight_error + "; 准确模式内容核查不可用，回退为视频全人工确认，原位保留", file=sys.stderr, flush=True)


def detect_content_axis(path: Path, sample_count: int, rotation: int = 0) -> tuple[bool | None, int, float, str]:
    """关闭自动旋转，固定在原始像素坐标检测；调用方换算到显示坐标。"""
    ensure_content_analysis_ready()
    if _PREFLIGHT_ERROR:
        return None, 0, 0.0, _PREFLIGHT_ERROR
    cv2 = _CV2_MODULE
    if cv2 is None:
        return None, 0, 0.0, "accurate mode unavailable: OpenCV was not preflighted"

    cascades, error = _thread_classifiers(cv2)
    if error:
        return None, 0, 0.0, error

    cap = cv2.VideoCapture(str(path))
    if not cap.isOpened():
        cap.release()
        return None, 0, 0.0, "accurate mode unavailable: cannot open video"

    auto_rotation = getattr(cv2, "CAP_PROP_ORIENTATION_AUTO", None)
    if auto_rotation is not None:
        disabled = cap.set(auto_rotation, 0) and cap.get(auto_rotation) == 0
    else:
        disabled = False
    if rotation in {90, 180, 270} and not disabled:
        cap.release()
        return None, 0, 0.0, "cannot confirm raw-pixel rotation coordinates; manual review required"

    frame_count = int(cap.get(cv2.CAP_PROP_FRAME_COUNT) or 0)
    sample_count = normalize_accurate_samples(sample_count)
    if frame_count > 0:
        if sample_count == 3:
            positions = [0.2, 0.5, 0.8]
        elif sample_count == 5:
            positions = [0.15, 0.35, 0.5, 0.65, 0.85]
        else:
            positions = [(index + 1) / (sample_count + 1) for index in range(sample_count)]
        indices = [max(0, min(frame_count - 1, int(frame_count * item))) for item in positions]
    else:
        indices = [index * 12 for index in range(sample_count)]

    totals = {0: 0.0, 90: 0.0, 180: 0.0, 270: 0.0}
    sampled = 0
    for index in indices:
        cap.set(cv2.CAP_PROP_POS_FRAMES, index)
        ok, frame = cap.read()
        if not ok:
            continue
        sampled += 1
        frame_scores = _score_orientation_frame(cv2, frame, cascades)
        for angle, score in frame_scores.items():
            totals[angle] += score
    cap.release()

    if sampled == 0:
        return None, 0, 0.0, "accurate mode unavailable: no frames sampled"

    upright = totals[0] + totals[180]
    sideways = totals[90] + totals[270]
    best_angle = max(totals, key=totals.get)
    confidence = abs(sideways - upright)
    if sideways >= 50 and sideways >= upright * 1.35:
        return True, best_angle, confidence, ""
    if upright >= 50 and upright >= sideways * 1.35:
        return False, best_angle, confidence, ""
    return None, best_angle, confidence, "accurate mode low confidence"


def classify_with_mode(
    path: Path,
    width: int | None,
    height: int | None,
    rotation: int,
    orientation_mode: str,
    accurate_samples: int,
) -> tuple[str, int | None, int | None, str, int, float, str]:
    category, display_width, display_height = classify(width, height, rotation)
    if orientation_mode != "accurate":
        return category, display_width, display_height, "metadata", 0, 0.0, ""

    # 每个视频均进入既有内容链，缺尺寸或异常旋转也不能静默按元数据放行。
    try:
        sideways, visual_rotation, visual_score, visual_error = detect_content_axis(path, accurate_samples, rotation)
    except Exception as exc:
        sideways, visual_rotation, visual_score = None, 0, 0.0
        visual_error = f"accurate mode unavailable: content analysis failed: {exc}"
    if sideways is None:
        unavailable = visual_error.startswith("accurate mode unavailable:")
        return ("review", display_width, display_height,
                "accurate_unavailable_review" if unavailable else "visual_low_confidence_review",
                visual_rotation, visual_score,
                ("准确模式内容核查不可用，回退人工确认，原位保留；" if unavailable else "内容核查拿不准，原位保留待人工确认；")
                + (visual_error or "no reliable content conclusion"))
    if visual_error or category == "unknown" or rotation not in {0, 90, 180, 270}:
        return ("review", display_width, display_height, "metadata_unknown_review", visual_rotation, visual_score,
                visual_error or "invalid metadata dimensions or rotation; manual review required")
    # 内容检测在原始像素坐标；先换算到元数据定义的显示坐标，再核对横竖。
    sideways = bool(sideways) != (rotation in {90, 270})
    visual_category = category
    if sideways:
        visual_category = "vertical" if category == "horizontal" else "horizontal" if category == "vertical" else "square"
    if visual_category != category:
        return ("review", display_width, display_height, "visual_conflict_review", visual_rotation, visual_score,
                f"accurate mode conflict: metadata {category}, visual {visual_category}; 原位保留待人工确认")
    return category, display_width, display_height, "visual_agrees_metadata_v5", visual_rotation, visual_score, ""


def build_plan(root: Path, args: argparse.Namespace, sources: list[Path] | None = None,
               progress: ProgressReporter | None = None, identified: dict[str, dict] | None = None) -> list[VideoPlan]:
    date_pattern = re.compile(args.date_folder_regex)
    if sources is None:
        sources = iter_source_videos(root)

    def make_plan(source: Path) -> VideoPlan | None:
        group = resolve_group(root, source, date_pattern, args.group_mode)
        if group is None:
            return None
        group_name, group_folder, relative_inside_group = group
        started = time.perf_counter()
        image = source.suffix.lower() in IMAGE_EXTENSIONS
        try:
            source_stat = source.stat()
            source_length, source_mtime_ns = source_stat.st_size, source_stat.st_mtime_ns
        except OSError:
            source_length, source_mtime_ns = -1, -1
        inherited = identified.get(str(source)) if identified is not None else None
        visual_ms = 0.0
        ffprobe_processes = 0
        if inherited is not None:
            width, height = inherited.get("width"), inherited.get("height")
            rotation = inherited.get("rotation", 0)
            display_width, display_height = inherited.get("display_width"), inherited.get("display_height")
            category = inherited.get("category", "review")
            orientation_source = inherited.get("orientation_source") or "session_identify"
            visual_rotation, visual_score, visual_error = 0, 0.0, ""
            error = inherited.get("error") or ""
            if inherited.get("review") or category not in {*CATEGORY_NAMES, "image"}:
                category = "review"
            if not image and category != "review":
                expected_source = "visual_agrees_metadata_v5" if args.orientation_mode == "accurate" else "metadata"
                if category not in {"horizontal", "vertical", "square"} or orientation_source != expected_source:
                    category = "review"
                    error = "识别清单不含当前模式的有效结论，原位保留待人工确认"
            if (source_length < 0 or inherited.get("source_length") != source_length
                    or inherited.get("source_mtime_ns") != source_mtime_ns):
                category = "review"
                error = "source changed after session identify; manual review required"
        else:
            width, height, rotation, error = None, None, 0, ""
            visual_rotation, visual_score, visual_error = 0, 0.0, ""
            display_width, display_height = None, None
            if image:
                category, orientation_source = "image", "extension"
            else:
                width, height, rotation, error, pixel_display_width, pixel_display_height = probe_video(source, args.ffprobe)
                ffprobe_processes = 1
                visual_started = time.perf_counter()
                category, display_width, display_height, orientation_source, visual_rotation, visual_score, visual_error = classify_with_mode(
                    source, pixel_display_width, pixel_display_height, rotation, args.orientation_mode, args.accurate_samples,
                )
                if args.orientation_mode == "accurate" and requires_content_analysis(pixel_display_width, pixel_display_height, rotation):
                    visual_ms = (time.perf_counter() - visual_started) * 1000
        if image:
            # 外部 image 标签不能把视频伪装成图片；真实图片也不采纳任何媒体元数据。
            width, height, rotation, display_width, display_height = None, None, 0, None, None
            orientation_source = "extension"
            if category != "review":
                category = "image"
        if error or category == "unknown":
            category = "review"
        if visual_error:
            error = f"{error}; {visual_error}".strip("; ")
        category_name = source.suffix.lstrip(".").lower() if category == "image" else CATEGORY_NAMES[category]
        destination = group_folder / (group_folder.name + category_name) / relative_inside_group
        archive_destination = group_folder / (group_folder.name + "原素材") / relative_inside_group
        status = "planned"
        if category == "review":
            category_name = "需人工确认（原位保留）"
            destination = source
            archive_destination = None
            status = "manual_review_original_kept"

        if status != "manual_review_original_kept" and destination.exists():
            source_size = source.stat().st_size
            destination_size = destination.stat().st_size
            if source_size == destination_size:
                status = "exists_same_size"
            elif args.skip_existing:
                status = "exists_different_size_skipped"
            else:
                status = "exists_different_size_not_copied"

        return VideoPlan(
            group_name=group_name,
            group_folder=group_folder,
            source=source,
            destination=destination,
            category=category,
            category_name=category_name,
            width=width,
            height=height,
            rotation=rotation,
            display_width=display_width,
            display_height=display_height,
            status=status,
            archive_destination=archive_destination,
            error=error,
            orientation_source=orientation_source,
            visual_rotation=visual_rotation,
            visual_score=round(visual_score, 2),
            source_length=source_length,
            source_mtime_ns=source_mtime_ns,
            identify_ms=(time.perf_counter() - started) * 1000,
            visual_ms=visual_ms,
            ffprobe_processes=ffprobe_processes,
        )

    workers = normalize_workers(args.workers)
    if workers == 1 or len(sources) <= 1:
        plans = []
        total = len(sources)
        for index, source in enumerate(sources, 1):
            plans.append(make_plan(source))
            if progress:
                progress.advance("identify", f"识别方向 {index}/{total}：{source.name}", index, total)
    else:
        plans = [None] * len(sources)
        with ThreadPoolExecutor(max_workers=workers) as executor:
            futures = {executor.submit(make_plan, source): (index, source) for index, source in enumerate(sources)}
            done = 0
            total = len(sources)
            for future in as_completed(futures):
                index, source = futures[future]
                plans[index] = future.result()
                done += 1
                if progress:
                    progress.advance("identify", f"识别方向 {done}/{total}：{source.name}", done, total)
    return [plan for plan in plans if plan is not None]


def emit_identify_json(plans: list[VideoPlan]) -> None:
    """输出只读识别结果；不创建目录、不写 CSV、不复制或删除素材。"""
    for plan in plans:
        print(
            json.dumps(
                {
                    "source": str(plan.source),
                    "group_name": plan.group_name,
                    "group_folder": str(plan.group_folder),
                    "category": plan.category,
                    "category_name": plan.category_name,
                    "width": plan.width,
                    "height": plan.height,
                    "rotation": plan.rotation,
                    "display_width": plan.display_width,
                    "display_height": plan.display_height,
                    "orientation_source": plan.orientation_source,
                    "visual_rotation": plan.visual_rotation,
                    "visual_score": plan.visual_score,
                    "review": plan.category in {"review", "unknown"},
                    "error": plan.error,
                    "source_length": plan.source_length,
                    "source_mtime_ns": plan.source_mtime_ns,
                    "identify_ms": plan.identify_ms,
                    "visual_ms": plan.visual_ms,
                    "ffprobe_processes": plan.ffprobe_processes,
                },
                ensure_ascii=False,
            ),
            flush=True,
        )


def source_matches_plan(plan: VideoPlan) -> bool:
    """每次复制与删除前核对状态，不能只相信会话缓存。"""
    try:
        state = plan.source.stat()
        return plan.source_length >= 0 and state.st_size == plan.source_length and state.st_mtime_ns == plan.source_mtime_ns
    except OSError:
        return False


def keep_plan_for_review(plan: VideoPlan, error: str = "source changed before or during write; manual review required") -> None:
    plan.category = "review"
    plan.category_name = "需人工确认（原位保留）"
    plan.status = "manual_review_original_kept"
    plan.error = error
    plan.destination = plan.source


def archive_classified_original(plan: VideoPlan, manifest: SortManifest | None = None) -> bool:
    if plan.category in {"review", "unknown"} or plan.archive_destination is None:
        return False
    if manifest is None:
        with standalone_manifest(plan.group_folder) as journal:
            return archive_classified_original(plan, journal)
    manifest.ensure_writable()
    manifest.check_paths(plan.source, plan.destination)
    manifest.check_paths(plan.source, plan.archive_destination)
    if not source_matches_plan(plan) or not plan.destination.is_file():
        plan.status = "archive_source_or_copy_unverified"
        plan.error = "分类副本或原件状态无法确认，原件保留原位"
        return False
    source_hash, length = file_fingerprint(plan.source)
    if file_fingerprint(plan.destination) != (source_hash, length):
        plan.status = "archive_existing_copy_content_mismatch"
        plan.error = "分类副本 SHA256 不匹配，原件保留原位"
        return False
    if not source_matches_plan(plan):
        keep_plan_for_review(plan)
        return False
    plan.archive_destination.parent.mkdir(parents=True, exist_ok=True)
    entry_id = manifest.begin("Archive", plan.source, plan.archive_destination, source_hash, length)
    try:
        manifest.ensure_writable()
        manifest.check_paths(plan.source, plan.archive_destination)
        # 保留既有无覆盖硬链接归置；源路径的移除改为持有并核验同一文件句柄。
        os.link(plan.source, plan.archive_destination)
    except FileExistsError:
        manifest.mark(entry_id, "NotApplied")
        plan.status = "archive_target_exists_source_kept"
        plan.error = "原素材归置目标已存在，未覆盖，源文件保留"
        return False
    try:
        if not source_matches_plan(plan):
            raise OSError("归置前原件状态改变")
        manifest.ensure_writable()
        manifest.check_paths(plan.source, plan.archive_destination)
        manifest.check_paths(plan.source, plan.destination)
        verified_remove(plan.source, plan.archive_destination, source_hash, length, same_file=True)
    except BaseException as exc:
        # 两处均在时不能猜测已归置，也不能为清理而删除任意一份。
        plan.status = "archive_failed_source_kept"
        plan.error = f"原素材归置未确认完成，保留 Pending: {exc}"
        raise
    manifest.mark(entry_id, "Applied")
    plan.status = "original_archived"
    return True


def execute_plan(plans: list[VideoPlan], execute: bool, workers: int, progress: ProgressReporter | None = None,
                 archive_originals: bool = False, manifest: SortManifest | None = None) -> None:
    if not execute or not plans:
        return
    if manifest is None:
        root = Path(os.path.commonpath([str(plan.group_folder) for plan in plans]))
        with standalone_manifest(root) as journal:
            execute_plan(plans, execute, workers, progress, archive_originals, journal)
        return

    def copy_plan(plan: VideoPlan) -> VideoPlan:
        manifest.ensure_writable()
        if plan.category in {"review", "unknown"}:
            keep_plan_for_review(plan, plan.error)
            return plan
        if is_video(plan.source) and (plan.category not in {"horizontal", "vertical", "square"}
                                     or plan.orientation_source not in {"metadata", "visual_agrees_metadata_v5"}):
            keep_plan_for_review(plan, "视频缺少当前策略的有效识别结论，原位保留待人工确认")
            return plan
        if not source_matches_plan(plan):
            keep_plan_for_review(plan)
            return plan
        if plan.status == "manual_review_original_kept" or plan.source == plan.destination:
            return plan
        manifest.check_paths(plan.source, plan.destination)
        if os.path.lexists(plan.destination):
            # 已有分类件不属于本轮 Copy；只可能在内容核对后归置原件。
            return existing_copy(plan)
        source_hash, length = file_fingerprint(plan.source)
        if not source_matches_plan(plan):
            keep_plan_for_review(plan)
            return plan
        plan.destination.parent.mkdir(parents=True, exist_ok=True)
        entry_id = manifest.begin("Copy", plan.source, plan.destination, source_hash, length)
        manifest.ensure_writable()
        manifest.check_paths(plan.source, plan.destination)
        try:
            target = plan.destination.open("xb")
        except FileExistsError:
            # Pending 落盘后被外部抢先创建：本次排他创建明确未发生。
            manifest.mark(entry_id, "NotApplied")
            return existing_copy(plan)
        with target:
            with plan.source.open("rb") as source:
                shutil.copyfileobj(source, target)
            target.flush()
            shutil.copystat(plan.source, plan.destination)
            os.fsync(target.fileno())
        if file_fingerprint(plan.destination) != (source_hash, length):
            plan.status = "copy_verification_failed"
            plan.error = "分类副本 SHA256 核验失败，保留 Pending，原件不动"
            raise OSError(plan.error)
        manifest.mark(entry_id, "Applied")
        plan.status = "copied"
        plan.was_copied = True
        if not source_matches_plan(plan):
            keep_plan_for_review(plan)
            return plan
        if archive_originals:
            archive_classified_original(plan, manifest)
        return plan

    def existing_copy(plan: VideoPlan) -> VideoPlan:
        if plan.destination.is_file() and plan.destination.stat().st_size == plan.source.stat().st_size:
            plan.status = "exists_same_size"
            if archive_originals:
                archive_classified_original(plan, manifest)
        else:
            plan.status = "exists_different_size_not_copied"
        return plan

    workers = normalize_workers(workers)
    if workers == 1 or len(plans) <= 1:
        total = len(plans)
        for index, plan in enumerate(plans, 1):
            copy_plan(plan)
            if progress:
                progress.advance("copy", f"复制分类 {index}/{total}：{plan.source.name}", index, total)
        return

    stopped = threading.Event()

    def copy_unless_stopped(plan: VideoPlan) -> VideoPlan:
        if stopped.is_set():
            return plan
        try:
            return copy_plan(plan)
        except BaseException:
            stopped.set()
            raise

    with ThreadPoolExecutor(max_workers=workers) as executor:
        futures = {executor.submit(copy_unless_stopped, plan): plan for plan in plans}
        done = 0
        total = len(plans)
        try:
            for future in as_completed(futures):
                plan = future.result()
                done += 1
                if progress:
                    progress.advance("copy", f"复制分类 {done}/{total}：{plan.source.name}", done, total)
        except BaseException:
            stopped.set()
            for future in futures:
                future.cancel()
            raise


def write_report(root: Path, report_dir_name: str, plans: list[VideoPlan]) -> Path:
    report_dir = root / report_dir_name
    report_dir.mkdir(parents=True, exist_ok=True)
    timestamp = datetime.now().strftime("%Y%m%d_%H%M%S")
    report_path = report_dir / f"orientation_sort_{timestamp}.csv"
    with report_path.open("w", newline="", encoding="utf-8-sig") as handle:
        writer = csv.DictWriter(
            handle,
            fieldnames=[
                "group_name",
                "group_folder",
                "category_name",
                "status",
                "width",
                "height",
                "rotation",
                "display_width",
                "display_height",
                "orientation_source",
                "visual_rotation",
                "visual_score",
                "source",
                "destination",
                "archive_destination",
                "error",
            ],
        )
        writer.writeheader()
        for plan in plans:
            writer.writerow(
                {
                    "group_name": plan.group_name,
                    "group_folder": str(plan.group_folder),
                    "category_name": plan.category_name,
                    "status": plan.status,
                    "width": plan.width or "",
                    "height": plan.height or "",
                    "rotation": plan.rotation,
                    "display_width": plan.display_width or "",
                    "display_height": plan.display_height or "",
                    "orientation_source": plan.orientation_source,
                    "visual_rotation": plan.visual_rotation,
                    "visual_score": plan.visual_score,
                    "source": str(plan.source),
                    "destination": str(plan.destination),
                    "archive_destination": str(plan.archive_destination)
                    if plan.status == "original_archived" and plan.archive_destination else "",
                    "error": plan.error,
                }
            )
    return report_path


def summarize(plans: list[VideoPlan]) -> dict[str, dict[str, int]]:
    summary: dict[str, dict[str, int]] = {}
    for plan in plans:
        group_summary = summary.setdefault(plan.group_name, {})
        group_summary[plan.category_name] = group_summary.get(plan.category_name, 0) + 1
    return summary


def verify(plans: list[VideoPlan], progress: ProgressReporter | None = None) -> tuple[int, int]:
    ok = 0
    missing_or_bad = 0
    total = len(plans)
    for index, plan in enumerate(plans, 1):
        if plan.status == "original_archived":
            source_ok = (plan.archive_destination is not None and plan.archive_destination.is_file()
                         and not plan.source.exists()
                         and plan.archive_destination.stat().st_size == plan.destination.stat().st_size)
        else:
            source_ok = (plan.destination.exists() and plan.source.exists()
                         and plan.source.stat().st_size == plan.destination.stat().st_size)
        if source_ok:
            ok += 1
        else:
            missing_or_bad += 1
        if progress:
            progress.advance("verify", f"校验副本 {index}/{total}：{plan.source.name}", index, total)
    return ok, missing_or_bad


def delete_verified_originals(plans: list[VideoPlan], progress: ProgressReporter | None = None,
                              manifest: SortManifest | None = None) -> tuple[int, int]:
    if manifest is None and plans:
        root = Path(os.path.commonpath([str(plan.group_folder) for plan in plans]))
        with standalone_manifest(root) as journal:
            return delete_verified_originals(plans, progress, journal)
    deleted = 0
    skipped = 0
    total = len(plans)
    for index, plan in enumerate(plans, 1):
        if plan.category in {"review", "unknown"} or not is_video(plan.source):
            skipped += 1
            if plan.category in {"review", "unknown"}:
                keep_plan_for_review(plan, plan.error)
            else:
                plan.status = "image_original_kept"
            if progress:
                progress.advance("delete", f"删除原位置素材 {index}/{total}：需人工确认，保留原片", index, total)
            continue
        if plan.orientation_source not in {"metadata", "visual_agrees_metadata_v5"}:
            skipped += 1
            keep_plan_for_review(plan, "视频缺少当前策略的有效识别结论，原位保留待人工确认")
            continue
        if plan.source == plan.destination:
            skipped += 1
            if progress:
                progress.advance("delete", f"删除原位置素材 {index}/{total}：跳过同路径", index, total)
            continue
        manifest.ensure_writable()
        manifest.check_paths(plan.source, plan.destination)
        if source_matches_plan(plan) and plan.destination.is_file():
            source_hash, length = file_fingerprint(plan.source)
            if file_fingerprint(plan.destination) != (source_hash, length):
                plan.status = "delete_copy_content_mismatch"
                plan.error = "分类副本 SHA256 不匹配，未删除原件"
                skipped += 1
                continue
            entry_id = manifest.begin("Delete", plan.source, plan.destination, source_hash, length)
            # Pending 后的内容核验与删除使用同一源句柄，同时保护恢复备份。
            try:
                if not source_matches_plan(plan):
                    raise FileVerificationError("删除前原件状态改变")
                manifest.ensure_writable()
                manifest.check_paths(plan.source, plan.destination)
                verified_remove(plan.source, plan.destination, source_hash, length)
            except FileVerificationError:
                manifest.mark(entry_id, "NotApplied")
                plan.status = "delete_verification_changed"
                plan.error = "删除前文件发生变化，未删除原件"
                skipped += 1
                continue
            manifest.mark(entry_id, "Applied")
            plan.status = "original_deleted_after_verify"
            deleted += 1
        else:
            skipped += 1
        if progress:
            progress.advance("delete", f"删除原位置素材 {index}/{total}：{plan.source.name}", index, total)
    return deleted, skipped


def read_input_manifest(root: Path, args: argparse.Namespace) -> tuple[list[Path] | None, dict[str, dict] | None]:
    """只接收所选根目录内的清单，不落临时文件，不重新枚举已给定的集合。"""
    if not args.sources_stdin and not args.identified_stdin:
        return None, None
    if hasattr(sys.stdin, "reconfigure"):
        sys.stdin.reconfigure(encoding="utf-8", errors="strict")
    data = json.load(sys.stdin)
    if not isinstance(data, list):
        raise ValueError("stdin manifest must be an array")
    sources: list[Path] = []
    identified = {} if args.identified_stdin else None
    seen: set[Path] = set()
    for item in data:
        if args.identified_stdin and not isinstance(item, dict):
            raise ValueError("identified stdin manifest entries must be objects")
        value = item.get("source") if args.identified_stdin and isinstance(item, dict) else item
        if not isinstance(value, str):
            raise ValueError("stdin manifest contains an invalid source")
        source = Path(os.path.abspath(Path(value).expanduser()))
        check_path(root, source)
        if source in seen:
            continue
        seen.add(source)
        sources.append(source)
        if identified is not None:
            identified[str(source)] = item
    return sources, identified


def run_sort(root: Path, args: argparse.Namespace, plans: list[VideoPlan], result: dict,
             manifest: SortManifest | None) -> int:
    execute = bool(args.execute)
    input_sources, identified = read_input_manifest(root, args)
    identify_output = sys.stderr if args.identify_json else None
    scan_progress = ProgressReporter(0, output=identify_output)
    if not args.identify_json:
        scan_progress.emit("scan", "正在扫描素材文件...", 0, 0)
    date_pattern = re.compile(args.date_folder_regex)
    sources = [
        source
        for source in (input_sources if input_sources is not None
                       else iter_source_videos(root, scan_progress if args.identify_json else None))
        if resolve_group(root, source, date_pattern, args.group_mode) is not None
    ]
    units_per_video = 1
    if execute:
        units_per_video += 2
    if execute and args.delete_originals_after_verify:
        units_per_video += 1
    progress = ProgressReporter(len(sources) * units_per_video + 1, output=identify_output)
    if progress:
        progress.emit("scan", f"扫描完成：找到 {len(sources)} 个待处理视频", 0, len(sources))

    plans.extend(build_plan(root, args, sources, progress, identified))
    if args.identify_json:
        emit_identify_json(plans)
        return 0
    execute_plan(plans, execute, args.workers, progress,
                 archive_originals=execute and not args.delete_originals_after_verify, manifest=manifest)

    deleted = 0
    delete_skipped = 0
    ok: int | None = None
    missing_or_bad: int | None = None
    pre_delete_ok: int | None = None
    pre_delete_missing_or_bad: int | None = None
    if args.delete_originals_after_verify:
        pre_delete_ok, pre_delete_missing_or_bad = verify(plans, progress)
        if pre_delete_missing_or_bad:
            print(
                f"ERROR: verification failed before deletion: ok {pre_delete_ok}, "
                f"missing_or_bad {pre_delete_missing_or_bad}",
                file=sys.stderr,
            )
            return 1
        deleted, delete_skipped = delete_verified_originals(plans, progress, manifest)
    elif execute:
        ok, missing_or_bad = verify(plans, progress)

    report_path = write_report(root, args.report_dir, plans)
    result["report_path"] = str(report_path)
    progress.advance("report", f"写入整理报告：{report_path}", 1, 1)
    summary = summarize(plans)

    print(f"Root: {root}")
    print(f"Mode: {'execute' if execute else 'dry-run'}")
    print(f"Groups: {len(summary)}")
    print(f"Videos found: {len(plans)}")
    print(f"Report: {report_path}")
    print("")
    print("Counts by folder:")
    for group_name in sorted(summary):
        counts = summary[group_name]
        parts = [f"{name} {count}" for name, count in sorted(counts.items()) if count]
        if not parts:
            parts = ["无视频"]
        print(f"  {group_name}: " + ", ".join(parts))

    status_counts: dict[str, int] = {}
    for plan in plans:
        status_counts[plan.status] = status_counts.get(plan.status, 0) + 1
    print("")
    print("Status:")
    for status, count in sorted(status_counts.items()):
        print(f"  {status}: {count}")

    if execute:
        if args.delete_originals_after_verify:
            print("")
            print(
                f"Verify same-size copies before deletion: ok {pre_delete_ok}, "
                f"missing_or_bad {pre_delete_missing_or_bad}"
            )
            print(f"Deleted verified originals: {deleted}, skipped {delete_skipped}")
            return 0 if pre_delete_missing_or_bad == 0 else 1

        print("")
        print(f"Verify same-size copies: ok {ok}, missing_or_bad {missing_or_bad}")
        return 0 if missing_or_bad == 0 else 1

    return 0


def main() -> int:
    if hasattr(sys.stdout, "reconfigure"):
        sys.stdout.reconfigure(encoding="utf-8", errors="replace")
        sys.stderr.reconfigure(encoding="utf-8", errors="replace")
    args = parse_args()
    root = Path(os.path.abspath(Path(args.root).expanduser()))
    if not root.is_dir():
        print(f"ERROR: folder not found: {root}", file=sys.stderr)
        return 2
    execute = bool(args.execute)
    if execute and args.overwrite_mismatched:
        print("ERROR: --overwrite-mismatched 不允许用于 --execute；未创建批次、未执行任何文件动作", file=sys.stderr)
        return 2
    if args.identify_json and execute:
        print("ERROR: --identify-json cannot be combined with --execute", file=sys.stderr)
        return 2
    if args.delete_originals_after_verify and not execute:
        print("ERROR: --delete-originals-after-verify requires --execute", file=sys.stderr)
        return 2
    if args.identified_stdin and (not execute or args.identify_json):
        print("ERROR: --identified-stdin requires --execute", file=sys.stderr)
        return 2
    if args.manifest is not None and not execute:
        print("ERROR: --manifest requires --execute", file=sys.stderr)
        return 2
    manifest = None
    plans: list[VideoPlan] = []
    result = {"copied": 0, "skipped": 0, "review": 0, "report_path": "", "manifest_path": ""}
    exit_code = 1
    try:
        if execute:
            manifest = SortManifest(root, args.manifest)
            result["manifest_path"] = str(manifest.path)
        exit_code = run_sort(root, args, plans, result, manifest)
        if any(plan.error and plan.category not in {"review", "unknown"} for plan in plans):
            exit_code = 1
        if manifest is not None and manifest.has_pending():
            exit_code = 1
    except KeyboardInterrupt:
        exit_code = 130
        print("ERROR: 整理已取消；保留 manifest 和尚未确认的 Pending 动作", file=sys.stderr, flush=True)
    except Exception as exc:
        exit_code = 1
        print(f"ERROR: 整理失败，保留 manifest 供检查: {exc}", file=sys.stderr, flush=True)
    finally:
        if manifest is not None:
            try:
                manifest.finish(exit_code == 0)
            except Exception as exc:
                exit_code = 1
                print(f"ERROR: 无法保存批次结束状态，原有清单保留: {exc}", file=sys.stderr, flush=True)
            finally:
                manifest.close()
        if not args.identify_json:
            result.update(copied=sum(plan.was_copied for plan in plans),
                          skipped=sum(not plan.was_copied and plan.category != "review" for plan in plans),
                          review=sum(plan.category == "review" for plan in plans))
            print("RESULT:" + json.dumps(result, ensure_ascii=False), flush=True)
    return exit_code


if __name__ == "__main__":
    raise SystemExit(main())
