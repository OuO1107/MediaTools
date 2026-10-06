#!/usr/bin/env python3
"""
Convert a Jianying / CapCut desktop draft into an XML timeline that
DaVinci Resolve can import via File > Import Timeline > Import AAF/EDL/XML.

This converter targets the practical edit decision layer: video/audio clips,
timeline positions, source in-points, durations, and basic markers for
unsupported Jianying-only items such as text, stickers, effects, and filters.
"""

from __future__ import annotations

import argparse
import json
import math
import os
import re
import sys
import urllib.parse
import xml.etree.ElementTree as ET
from dataclasses import dataclass, field
from pathlib import Path
from typing import Any, Iterable
from xml.dom import minidom


TIME_UNITS_PER_SECOND = 1_000_000

VIDEO_EXTENSIONS = {
    ".3gp",
    ".avi",
    ".m2ts",
    ".m4v",
    ".mkv",
    ".mov",
    ".mp4",
    ".mpeg",
    ".mpg",
    ".mts",
    ".mxf",
    ".webm",
    ".wmv",
}

AUDIO_EXTENSIONS = {
    ".aac",
    ".aif",
    ".aiff",
    ".flac",
    ".m4a",
    ".mp3",
    ".ogg",
    ".wav",
    ".wma",
}

MEDIA_PATH_KEYS = (
    "path",
    "file_path",
    "filepath",
    "source_path",
    "src_path",
    "local_path",
    "resource_path",
    "material_path",
    "origin_path",
    "import_path",
    "video_path",
    "audio_path",
    "music_path",
    "url",
)

NAME_KEYS = (
    "name",
    "file_name",
    "filename",
    "display_name",
    "material_name",
    "text",
)

TEXT_KEYS = (
    "content",
    "text",
    "words",
    "caption",
    "recognize_text",
    "plain_text",
    "original_text",
)


@dataclass
class WarningItem:
    message: str
    track: str | None = None
    segment_id: str | None = None


@dataclass
class Material:
    material_id: str
    kind: str
    section: str
    name: str
    path: str | None = None
    duration_us: int | None = None
    raw: dict[str, Any] = field(default_factory=dict)


@dataclass
class TimelineClip:
    clip_id: str
    kind: str
    track_index: int
    track_name: str
    material_id: str | None
    name: str
    path: str | None
    target_start_us: int
    target_duration_us: int
    source_start_us: int
    source_duration_us: int | None
    material: Material | None
    raw: dict[str, Any] = field(default_factory=dict)
    embedded_audio: bool = False

    @property
    def target_end_us(self) -> int:
        return self.target_start_us + self.target_duration_us


@dataclass
class Marker:
    name: str
    start_us: int
    duration_us: int
    comment: str


@dataclass
class ConvertResult:
    clips: list[TimelineClip]
    markers: list[Marker]
    warnings: list[WarningItem]
    materials: dict[str, Material]
    draft_name: str
    draft_path: Path
    width: int
    height: int
    fps: float


def parse_args() -> argparse.Namespace:
    parser = argparse.ArgumentParser(
        description="Convert Jianying/CapCut draft_content.json to DaVinci Resolve XML."
    )
    parser.add_argument(
        "input",
        help="Path to a Jianying draft folder or draft_content.json.",
    )
    parser.add_argument(
        "-o",
        "--output",
        help="Output .xml file path. Defaults to a file next to the draft JSON.",
    )
    parser.add_argument(
        "--fps",
        type=float,
        default=None,
        help="Timeline frame rate. If omitted, the tool tries to read it from the draft, then uses 30.",
    )
    parser.add_argument(
        "--width",
        type=int,
        default=None,
        help="Timeline width. If omitted, the tool tries to read it from the draft, then uses 1920.",
    )
    parser.add_argument(
        "--height",
        type=int,
        default=None,
        help="Timeline height. If omitted, the tool tries to read it from the draft, then uses 1080.",
    )
    parser.add_argument(
        "--no-video-audio",
        action="store_true",
        help="Do not create matching audio clips from video segments.",
    )
    parser.add_argument(
        "--no-markers",
        action="store_true",
        help="Do not create timeline markers for unsupported text/effects/stickers.",
    )
    parser.add_argument(
        "--report",
        help="Optional conversion report path. Defaults to a .report.txt next to the XML.",
    )
    parser.add_argument(
        "--summary",
        action="store_true",
        help="Print a compact summary after conversion.",
    )
    return parser.parse_args()


def load_json(path: Path) -> Any:
    text = path.read_text(encoding="utf-8-sig")
    try:
        return json.loads(text)
    except json.JSONDecodeError as exc:
        stripped = text.lstrip()
        if stripped and stripped[0] not in "{[":
            raise ValueError(
                f"{path} is not plain JSON. It looks like an encrypted or encoded "
                "Jianying draft_content.json from a newer desktop version. Open/copy "
                "the draft in Jianying and export a plain draft, or use a decryptor "
                "that supports the matching crypto_key_store.dat."
            ) from exc
        raise


def find_draft_json(input_path: Path) -> Path:
    if input_path.is_file():
        return input_path

    direct = input_path / "draft_content.json"
    if direct.exists():
        return direct

    matches = sorted(input_path.rglob("draft_content.json"))
    if not matches:
        raise FileNotFoundError(f"Cannot find draft_content.json under: {input_path}")
    if len(matches) > 1:
        print("Found multiple draft_content.json files. Using the first one:", file=sys.stderr)
        for match in matches:
            print(f"  {match}", file=sys.stderr)
    return matches[0]


def iter_dict_items(value: Any) -> Iterable[dict[str, Any]]:
    if isinstance(value, list):
        for item in value:
            if isinstance(item, dict):
                yield item
    elif isinstance(value, dict):
        for item in value.values():
            if isinstance(item, dict):
                yield item
            elif isinstance(item, list):
                yield from iter_dict_items(item)


def classify_section(section: str, item: dict[str, Any] | None = None) -> str:
    lower = section.lower()
    item_type = str((item or {}).get("type", "")).lower()
    joined = f"{lower} {item_type}"

    if "video" in joined or lower in {"videos", "video"}:
        return "video"
    if (
        "audio" in joined
        or "music" in joined
        or "sound" in joined
        or lower in {"audios", "audio", "musics", "sounds"}
    ):
        return "audio"
    if "text" in joined or "caption" in joined or "subtitle" in joined:
        return "text"
    if "sticker" in joined:
        return "sticker"
    if "effect" in joined or "filter" in joined or "transition" in joined:
        return "effect"
    return "other"


def first_str(obj: dict[str, Any], keys: Iterable[str]) -> str | None:
    for key in keys:
        value = obj.get(key)
        if isinstance(value, str) and value.strip():
            return value.strip()
    return None


def looks_like_media_path(value: str) -> bool:
    value = value.strip()
    if not value:
        return False
    if value.startswith(("file://", "http://", "https://")):
        return True
    suffix = Path(value.replace("\\", "/")).suffix.lower()
    if suffix in VIDEO_EXTENSIONS or suffix in AUDIO_EXTENSIONS:
        return True
    return bool(re.search(r"[A-Za-z]:[\\/]", value) or "\\" in value or "/" in value)


def find_media_path(obj: dict[str, Any]) -> str | None:
    for key in MEDIA_PATH_KEYS:
        value = obj.get(key)
        if isinstance(value, str) and looks_like_media_path(value):
            return value

    for key, value in obj.items():
        if key in {"cover_path", "thumbnail", "preview_path", "icon_path"}:
            continue
        if isinstance(value, dict):
            nested = find_media_path(value)
            if nested:
                return nested
    return None


def normalize_path(path: str | None, draft_dir: Path) -> str | None:
    if not path:
        return None
    path = path.strip()

    if path.startswith("file://"):
        parsed = urllib.parse.urlparse(path)
        unquoted = urllib.parse.unquote(parsed.path)
        if re.match(r"^/[A-Za-z]:/", unquoted):
            unquoted = unquoted[1:]
        return unquoted.replace("/", os.sep)

    if path.startswith(("http://", "https://")):
        return path

    expanded = os.path.expandvars(os.path.expanduser(path))
    candidate = Path(expanded)
    if not candidate.is_absolute():
        candidate = draft_dir / candidate
    return str(candidate)


def material_name(item: dict[str, Any], fallback: str) -> str:
    name = first_str(item, NAME_KEYS)
    if name:
        return strip_json_text(name)[:120] or fallback

    path = find_media_path(item)
    if path:
        return Path(path.replace("\\", "/")).name or fallback
    return fallback


def as_int(value: Any, default: int = 0) -> int:
    if value is None:
        return default
    if isinstance(value, bool):
        return int(value)
    if isinstance(value, (int, float)):
        if math.isnan(float(value)) or math.isinf(float(value)):
            return default
        return int(round(value))
    if isinstance(value, str):
        stripped = value.strip()
        if not stripped:
            return default
        try:
            return int(round(float(stripped)))
        except ValueError:
            return default
    return default


def time_value(value: Any, default: int = 0) -> int:
    result = as_int(value, default)
    # Some exports use nanoseconds. The common Jianying unit is microseconds.
    if abs(result) > 48 * 60 * 60 * 1_000_000 and result % 1000 == 0:
        return result // 1000
    return result


def find_duration_us(obj: dict[str, Any]) -> int | None:
    for key in ("duration", "duration_us", "total_duration", "source_duration"):
        if key in obj:
            duration = time_value(obj.get(key), 0)
            if duration > 0:
                return duration
    return None


def scan_materials(draft: dict[str, Any], draft_dir: Path) -> dict[str, Material]:
    materials: dict[str, Material] = {}
    root = draft.get("materials")
    if not isinstance(root, dict):
        return materials

    for section, value in root.items():
        for item in iter_dict_items(value):
            material_id = str(item.get("id") or item.get("material_id") or "").strip()
            if not material_id:
                continue
            kind = classify_section(section, item)
            name = material_name(item, material_id)
            path = normalize_path(find_media_path(item), draft_dir)
            materials[material_id] = Material(
                material_id=material_id,
                kind=kind,
                section=section,
                name=name,
                path=path,
                duration_us=find_duration_us(item),
                raw=item,
            )
    return materials


def timerange(obj: dict[str, Any], key: str) -> tuple[int, int]:
    value = obj.get(key)
    if not isinstance(value, dict):
        return 0, 0
    return time_value(value.get("start"), 0), time_value(value.get("duration"), 0)


def find_material_id(segment: dict[str, Any]) -> str | None:
    keys = (
        "material_id",
        "materialID",
        "materialId",
        "ref_id",
        "resource_id",
        "video_id",
        "audio_id",
    )
    for key in keys:
        value = segment.get(key)
        if isinstance(value, str) and value.strip():
            return value.strip()
    refs = segment.get("extra_material_refs")
    if isinstance(refs, list):
        for value in refs:
            if isinstance(value, str) and value.strip():
                return value.strip()
    return None


def normalize_track_type(track: dict[str, Any], material: Material | None) -> str:
    raw = str(track.get("type") or track.get("track_type") or "").lower()
    if "video" in raw:
        return "video"
    if "audio" in raw or "music" in raw or "sound" in raw:
        return "audio"
    if "text" in raw or "caption" in raw or "subtitle" in raw:
        return "text"
    if "sticker" in raw:
        return "sticker"
    if "effect" in raw or "filter" in raw or "transition" in raw:
        return "effect"
    if material:
        return material.kind
    return "other"


def clip_enabled(segment: dict[str, Any]) -> bool:
    for key in ("enable", "enabled", "visible", "is_visible"):
        if key in segment and segment.get(key) is False:
            return False
    for key in ("mute", "muted", "is_mute", "is_muted"):
        if key in segment and segment.get(key) is True:
            return False
    return True


def audio_is_audible(segment: dict[str, Any], material: Material | None) -> bool:
    if not clip_enabled(segment):
        return False
    for obj in (segment, material.raw if material else {}):
        for key in ("volume", "audio_volume", "sound_volume"):
            if key in obj:
                try:
                    return float(obj.get(key)) > 0.0001
                except (TypeError, ValueError):
                    pass
        for key in ("mute", "muted", "is_mute", "is_muted"):
            if key in obj and obj.get(key) is True:
                return False
    return True


def strip_json_text(value: str) -> str:
    value = value.strip()
    if not value:
        return ""
    if value.startswith("{") or value.startswith("["):
        try:
            parsed = json.loads(value)
        except json.JSONDecodeError:
            return value
        collected: list[str] = []
        collect_text(parsed, collected)
        return " ".join(collected).strip() or value
    return value


def collect_text(value: Any, out: list[str]) -> None:
    if isinstance(value, dict):
        for key, item in value.items():
            if key in TEXT_KEYS and isinstance(item, str):
                text = item.strip()
                if text:
                    out.append(text)
            else:
                collect_text(item, out)
    elif isinstance(value, list):
        for item in value:
            collect_text(item, out)


def extract_text(segment: dict[str, Any], material: Material | None) -> str:
    candidates: list[Any] = []
    for key in TEXT_KEYS:
        if key in segment:
            candidates.append(segment.get(key))
    if material:
        for key in TEXT_KEYS:
            if key in material.raw:
                candidates.append(material.raw.get(key))

    texts: list[str] = []
    for value in candidates:
        if isinstance(value, str):
            text = strip_json_text(value)
            if text:
                texts.append(text)
        elif isinstance(value, (dict, list)):
            collect_text(value, texts)
    return " ".join(texts).strip()


def find_number_recursive(value: Any, keys: set[str]) -> float | None:
    if isinstance(value, dict):
        for key, item in value.items():
            if key.lower() in keys and isinstance(item, (int, float, str)):
                try:
                    return float(item)
                except ValueError:
                    continue
        for item in value.values():
            found = find_number_recursive(item, keys)
            if found is not None:
                return found
    elif isinstance(value, list):
        for item in value:
            found = find_number_recursive(item, keys)
            if found is not None:
                return found
    return None


def find_resolution(draft: dict[str, Any]) -> tuple[int | None, int | None]:
    candidates: list[tuple[int, int]] = []

    def walk(value: Any) -> None:
        if isinstance(value, dict):
            lower_keys = {str(key).lower(): key for key in value.keys()}
            width_key = lower_keys.get("width")
            height_key = lower_keys.get("height")
            if width_key and height_key:
                width = as_int(value.get(width_key), 0)
                height = as_int(value.get(height_key), 0)
                if width >= 100 and height >= 100:
                    candidates.append((width, height))
            for item in value.values():
                walk(item)
        elif isinstance(value, list):
            for item in value:
                walk(item)

    top_width = as_int(draft.get("width"), 0)
    top_height = as_int(draft.get("height"), 0)
    if top_width >= 100 and top_height >= 100:
        return top_width, top_height

    # Limit auto-detection to likely timeline/canvas settings. Media materials
    # can contain source dimensions, thumbnails, or covers that should not drive
    # the Resolve timeline size.
    likely_settings = (
        "canvas_config",
        "canvas",
        "config",
        "project_settings",
        "sequence",
        "timeline",
        "video_settings",
        "draft_canvas",
        "resolution",
    )
    for key in likely_settings:
        value = draft.get(key)
        if value is not None:
            walk(value)

    if not candidates:
        return None, None

    # Prefer the largest likely timeline setting inside the selected settings
    # subtree. The command line --width/--height options always override this.
    candidates.sort(key=lambda pair: (pair[0] * pair[1], pair[0]), reverse=True)
    return candidates[0]


def detect_fps(draft: dict[str, Any]) -> float | None:
    fps = find_number_recursive(draft, {"fps", "frame_rate", "framerate"})
    if fps and 1 <= fps <= 240:
        return fps
    return None


def build_timeline(
    draft: dict[str, Any],
    draft_json: Path,
    fps: float | None,
    width: int | None,
    height: int | None,
    include_video_audio: bool,
    include_markers: bool,
) -> ConvertResult:
    warnings: list[WarningItem] = []
    clips: list[TimelineClip] = []
    markers: list[Marker] = []
    draft_dir = draft_json.parent
    materials = scan_materials(draft, draft_dir)

    detected_width, detected_height = find_resolution(draft)
    final_width = width or detected_width or 1920
    final_height = height or detected_height or 1080
    final_fps = fps or detect_fps(draft) or 30.0

    tracks = draft.get("tracks")
    if not isinstance(tracks, list):
        raise ValueError("This draft does not contain a top-level 'tracks' list.")

    for track_index, track in enumerate(tracks, start=1):
        if not isinstance(track, dict):
            continue
        track_name = str(track.get("name") or track.get("id") or f"Track {track_index}")
        segments = track.get("segments")
        if not isinstance(segments, list):
            continue
        for segment_index, segment in enumerate(segments, start=1):
            if not isinstance(segment, dict):
                continue
            if not clip_enabled(segment):
                continue

            material_id = find_material_id(segment)
            material = materials.get(material_id or "")
            kind = normalize_track_type(track, material)
            target_start, target_duration = timerange(segment, "target_timerange")
            source_start, source_duration = timerange(segment, "source_timerange")

            if target_duration <= 0:
                warnings.append(
                    WarningItem(
                        "Skipped segment with empty target duration.",
                        track=track_name,
                        segment_id=str(segment.get("id") or segment_index),
                    )
                )
                continue

            segment_id = str(segment.get("id") or f"t{track_index}s{segment_index}")
            name = material.name if material else str(segment.get("name") or segment_id)
            path = material.path if material else normalize_path(find_media_path(segment), draft_dir)
            clip = TimelineClip(
                clip_id=segment_id,
                kind=kind,
                track_index=track_index,
                track_name=track_name,
                material_id=material_id,
                name=name,
                path=path,
                target_start_us=target_start,
                target_duration_us=target_duration,
                source_start_us=source_start,
                source_duration_us=source_duration or None,
                material=material,
                raw=segment,
            )

            if kind in {"video", "audio"}:
                if not path:
                    warnings.append(
                        WarningItem(
                            f"Clip has no readable media path: {name}",
                            track=track_name,
                            segment_id=segment_id,
                        )
                    )
                if source_duration and abs(source_duration - target_duration) > frame_us(final_fps):
                    warnings.append(
                        WarningItem(
                            f"Retimed clip converted without speed effect: {name}",
                            track=track_name,
                            segment_id=segment_id,
                        )
                    )
                clips.append(clip)

                if (
                    include_video_audio
                    and kind == "video"
                    and path
                    and audio_is_audible(segment, material)
                ):
                    clips.append(
                        TimelineClip(
                            clip_id=f"{segment_id}_audio",
                            kind="audio",
                            track_index=10_000 + track_index,
                            track_name=f"Audio from {track_name}",
                            material_id=material_id,
                            name=f"{name} audio",
                            path=path,
                            target_start_us=target_start,
                            target_duration_us=target_duration,
                            source_start_us=source_start,
                            source_duration_us=source_duration or None,
                            material=material,
                            raw=segment,
                            embedded_audio=True,
                        )
                    )
            else:
                readable = extract_text(segment, material)
                marker_name = {
                    "text": "Jianying text",
                    "sticker": "Jianying sticker",
                    "effect": "Jianying effect",
                }.get(kind, f"Unsupported {kind}")
                comment = readable or name
                warnings.append(
                    WarningItem(
                        f"Unsupported Jianying item preserved as marker: {marker_name}",
                        track=track_name,
                        segment_id=segment_id,
                    )
                )
                if include_markers:
                    markers.append(
                        Marker(
                            name=marker_name,
                            start_us=target_start,
                            duration_us=target_duration,
                            comment=comment[:500],
                        )
                    )

    draft_name = str(draft.get("draft_name") or draft.get("name") or draft_json.parent.name)
    return ConvertResult(
        clips=clips,
        markers=markers,
        warnings=warnings,
        materials=materials,
        draft_name=draft_name,
        draft_path=draft_json,
        width=final_width,
        height=final_height,
        fps=final_fps,
    )


def frame_us(fps: float) -> int:
    return int(round(TIME_UNITS_PER_SECOND / fps))


def us_to_frames(value_us: int, fps: float) -> int:
    return int(round(value_us * fps / TIME_UNITS_PER_SECOND))


def duration_frames(value_us: int, fps: float) -> int:
    if value_us <= 0:
        return 0
    return max(1, us_to_frames(value_us, fps))


def rate_info(fps: float) -> tuple[int, bool]:
    common_ntsc = ((23.976, 24), (29.97, 30), (59.94, 60))
    for rate, timebase in common_ntsc:
        if abs(fps - rate) < 0.02:
            return timebase, True
    return max(1, int(round(fps))), False


def add_text(parent: ET.Element, tag: str, text: Any, **attrs: str) -> ET.Element:
    child = ET.SubElement(parent, tag, attrs)
    child.text = clean_xml_text(str(text))
    return child


def clean_xml_text(value: str) -> str:
    return re.sub(r"[\x00-\x08\x0B\x0C\x0E-\x1F]", "", value)


def add_rate(parent: ET.Element, fps: float) -> None:
    timebase, ntsc = rate_info(fps)
    rate = ET.SubElement(parent, "rate")
    add_text(rate, "timebase", timebase)
    add_text(rate, "ntsc", "TRUE" if ntsc else "FALSE")


def sanitize_xml_id(value: str, prefix: str) -> str:
    value = re.sub(r"[^A-Za-z0-9_.-]+", "_", value.strip())
    value = value.strip("._-")
    if not value:
        value = "item"
    if not re.match(r"^[A-Za-z_]", value):
        value = f"{prefix}_{value}"
    return value[:80]


def file_url(path: str | None) -> str | None:
    if not path:
        return None
    if path.startswith(("http://", "https://")):
        return path
    normalized = path.replace("\\", "/")
    if re.match(r"^[A-Za-z]:/", normalized):
        quoted = urllib.parse.quote(normalized, safe="/:")
        return f"file://localhost/{quoted}"
    quoted = urllib.parse.quote(normalized, safe="/:")
    if normalized.startswith("//"):
        return f"file://localhost{quoted}"
    return f"file://localhost/{quoted}"


def path_key(path: str | None, material_id: str | None, name: str) -> str:
    return path or material_id or name


def build_xmeml(result: ConvertResult) -> ET.Element:
    root = ET.Element("xmeml", {"version": "5"})
    sequence_id = sanitize_xml_id(result.draft_name, "sequence")
    sequence = ET.SubElement(root, "sequence", {"id": sequence_id})
    add_text(sequence, "name", result.draft_name)

    all_end_frames = [us_to_frames(clip.target_end_us, result.fps) for clip in result.clips]
    all_end_frames += [
        us_to_frames(marker.start_us + marker.duration_us, result.fps) for marker in result.markers
    ]
    sequence_duration = max(all_end_frames or [1])
    add_text(sequence, "duration", max(1, sequence_duration))
    add_rate(sequence, result.fps)

    timecode = ET.SubElement(sequence, "timecode")
    add_rate(timecode, result.fps)
    add_text(timecode, "string", "00:00:00:00")
    add_text(timecode, "frame", 0)
    add_text(timecode, "displayformat", "NDF")

    for marker in sorted(result.markers, key=lambda item: item.start_us):
        marker_el = ET.SubElement(sequence, "marker")
        add_text(marker_el, "name", marker.name)
        add_text(marker_el, "comment", marker.comment)
        start_frame = us_to_frames(marker.start_us, result.fps)
        add_text(marker_el, "in", start_frame)
        add_text(marker_el, "out", start_frame + duration_frames(marker.duration_us, result.fps))

    media = ET.SubElement(sequence, "media")
    video = ET.SubElement(media, "video")
    add_video_format(video, result)
    audio = ET.SubElement(media, "audio")
    add_text(audio, "numOutputChannels", 2)
    add_audio_format(audio)

    video_clips = [clip for clip in result.clips if clip.kind == "video"]
    audio_clips = [clip for clip in result.clips if clip.kind == "audio"]

    emitted_files: set[str] = set()
    file_ids = assign_file_ids(result.clips)

    for track_clips in group_tracks(video_clips):
        track_el = ET.SubElement(video, "track")
        for clip in sorted(track_clips, key=lambda item: (item.target_start_us, item.clip_id)):
            add_clipitem(track_el, clip, result, file_ids, emitted_files, "video")

    for track_clips in group_tracks(audio_clips):
        track_el = ET.SubElement(audio, "track")
        add_text(track_el, "enabled", "TRUE")
        add_text(track_el, "locked", "FALSE")
        for clip in sorted(track_clips, key=lambda item: (item.target_start_us, item.clip_id)):
            add_clipitem(track_el, clip, result, file_ids, emitted_files, "audio")

    return root


def add_video_format(video: ET.Element, result: ConvertResult) -> None:
    fmt = ET.SubElement(video, "format")
    sample = ET.SubElement(fmt, "samplecharacteristics")
    add_rate(sample, result.fps)
    add_text(sample, "width", result.width)
    add_text(sample, "height", result.height)
    add_text(sample, "anamorphic", "FALSE")
    add_text(sample, "pixelaspectratio", "square")
    add_text(sample, "fielddominance", "none")


def add_audio_format(audio: ET.Element) -> None:
    fmt = ET.SubElement(audio, "format")
    sample = ET.SubElement(fmt, "samplecharacteristics")
    add_text(sample, "depth", 16)
    add_text(sample, "samplerate", 48000)


def group_tracks(clips: list[TimelineClip]) -> list[list[TimelineClip]]:
    groups: dict[int, list[TimelineClip]] = {}
    for clip in clips:
        groups.setdefault(clip.track_index, []).append(clip)
    return [groups[index] for index in sorted(groups)]


def assign_file_ids(clips: list[TimelineClip]) -> dict[str, str]:
    ids: dict[str, str] = {}
    for index, key in enumerate(
        sorted({path_key(clip.path, clip.material_id, clip.name) for clip in clips}), start=1
    ):
        ids[key] = f"file-{index}"
    return ids


def add_clipitem(
    track_el: ET.Element,
    clip: TimelineClip,
    result: ConvertResult,
    file_ids: dict[str, str],
    emitted_files: set[str],
    media_type: str,
) -> None:
    start = us_to_frames(clip.target_start_us, result.fps)
    dur = duration_frames(clip.target_duration_us, result.fps)
    end = start + dur
    source_in = max(0, us_to_frames(clip.source_start_us, result.fps))
    source_out = source_in + dur

    clipitem_id = sanitize_xml_id(f"clipitem-{clip.clip_id}-{media_type}", "clipitem")
    clipitem = ET.SubElement(track_el, "clipitem", {"id": clipitem_id})
    add_text(clipitem, "name", clip.name)
    add_text(clipitem, "enabled", "TRUE")
    add_text(clipitem, "duration", max(source_out, dur))
    add_rate(clipitem, result.fps)
    add_text(clipitem, "start", start)
    add_text(clipitem, "end", end)
    add_text(clipitem, "in", source_in)
    add_text(clipitem, "out", source_out)

    key = path_key(clip.path, clip.material_id, clip.name)
    file_id = file_ids[key]
    file_el = ET.SubElement(clipitem, "file", {"id": file_id})
    if file_id not in emitted_files:
        add_file_definition(file_el, clip, result, max(source_out, dur), media_type)
        emitted_files.add(file_id)

    source_track = ET.SubElement(clipitem, "sourcetrack")
    add_text(source_track, "mediatype", media_type)
    add_text(source_track, "trackindex", 1)


def add_file_definition(
    file_el: ET.Element,
    clip: TimelineClip,
    result: ConvertResult,
    fallback_duration_frames: int,
    media_type: str,
) -> None:
    add_text(file_el, "name", clip.name)
    url = file_url(clip.path)
    if url:
        add_text(file_el, "pathurl", url)
    add_rate(file_el, result.fps)

    material_duration = clip.material.duration_us if clip.material else None
    if material_duration:
        file_duration = duration_frames(material_duration, result.fps)
    else:
        file_duration = fallback_duration_frames
    add_text(file_el, "duration", max(1, file_duration))

    media = ET.SubElement(file_el, "media")
    if media_type == "video" or (clip.material and clip.material.kind == "video"):
        video = ET.SubElement(media, "video")
        sample = ET.SubElement(video, "samplecharacteristics")
        add_rate(sample, result.fps)
        add_text(sample, "width", result.width)
        add_text(sample, "height", result.height)
        add_text(sample, "anamorphic", "FALSE")
        add_text(sample, "pixelaspectratio", "square")
        add_text(sample, "fielddominance", "none")

    audio = ET.SubElement(media, "audio")
    add_text(audio, "channelcount", 2)
    sample = ET.SubElement(audio, "samplecharacteristics")
    add_text(sample, "depth", 16)
    add_text(sample, "samplerate", 48000)


def pretty_xml(root: ET.Element) -> str:
    rough = ET.tostring(root, encoding="utf-8")
    parsed = minidom.parseString(rough)
    return parsed.toprettyxml(indent="  ", encoding="UTF-8").decode("utf-8")


def write_report(result: ConvertResult, xml_path: Path, report_path: Path) -> None:
    video_count = sum(1 for clip in result.clips if clip.kind == "video")
    audio_count = sum(1 for clip in result.clips if clip.kind == "audio")
    lines = [
        "Jianying to Resolve conversion report",
        "=" * 40,
        f"Draft: {result.draft_name}",
        f"Draft JSON: {result.draft_path}",
        f"XML: {xml_path}",
        f"Timeline: {result.width}x{result.height} @ {result.fps:g} fps",
        f"Video clips: {video_count}",
        f"Audio clips: {audio_count}",
        f"Markers: {len(result.markers)}",
        f"Warnings: {len(result.warnings)}",
        "",
        "Notes:",
        "- Import the XML in DaVinci Resolve with File > Import Timeline > Import AAF/EDL/XML.",
        "- If Resolve asks to relink media, point it to the original素材 folders.",
        "- Jianying effects, transitions, stickers, masks, AI captions styling, and templates are not fully portable.",
        "",
    ]
    if result.warnings:
        lines.append("Warnings:")
        for warning in result.warnings:
            detail = warning.message
            if warning.track:
                detail += f" | track={warning.track}"
            if warning.segment_id:
                detail += f" | segment={warning.segment_id}"
            lines.append(f"- {detail}")

    report_path.write_text("\n".join(lines) + "\n", encoding="utf-8")


def main() -> int:
    args = parse_args()
    input_path = Path(args.input)
    draft_json = find_draft_json(input_path)
    draft = load_json(draft_json)
    if not isinstance(draft, dict):
        raise ValueError("draft_content.json is not a JSON object.")

    output = Path(args.output) if args.output else draft_json.with_name(f"{draft_json.parent.name}_resolve.xml")
    report = Path(args.report) if args.report else output.with_suffix(".report.txt")

    result = build_timeline(
        draft=draft,
        draft_json=draft_json,
        fps=args.fps,
        width=args.width,
        height=args.height,
        include_video_audio=not args.no_video_audio,
        include_markers=not args.no_markers,
    )
    xml_root = build_xmeml(result)
    output.parent.mkdir(parents=True, exist_ok=True)
    output.write_text(pretty_xml(xml_root), encoding="utf-8")
    write_report(result, output, report)

    if args.summary:
        print(f"Created: {output}")
        print(f"Report:  {report}")
        print(f"Clips:   {len(result.clips)}")
        print(f"Markers: {len(result.markers)}")
        print(f"Warnings:{len(result.warnings)}")

    return 0


if __name__ == "__main__":
    try:
        raise SystemExit(main())
    except Exception as exc:
        print(f"Conversion failed: {exc}", file=sys.stderr)
        if os.environ.get("JY_RESOLVE_DEBUG"):
            raise
        raise SystemExit(1)
