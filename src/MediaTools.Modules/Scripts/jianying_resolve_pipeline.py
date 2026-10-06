#!/usr/bin/env python3
import argparse
import ctypes
import json
import os
import shutil
import struct
import subprocess
import sys
import tempfile
from pathlib import Path


EXPORT_DECRYPT = "?decrypt@EncryptUtils@lvve@@QEAA?AV?$basic_string@DU?$char_traits@D@std@@V?$allocator@D@2@@std@@AEBV34@0AEA_N@Z"
APP_NAME = "剪映转达芬奇"

try:
    sys.stdout.reconfigure(encoding="utf-8", errors="replace")
    sys.stderr.reconfigure(encoding="utf-8", errors="replace")
except Exception:
    pass


def log(message):
    print(message, flush=True)


def emit(event, **data):
    payload = {"event": event}
    payload.update(data)
    print("JSON:" + json.dumps(payload, ensure_ascii=False), flush=True)


def progress(percent, message):
    """输出 PROGRESS 行，供 C# 侧 ResolveConversionService 解析成界面进度条。

    曾经的 bug：本脚本只 emit("JSON:...") 事件，从不输出 PROGRESS，
    而 C# 侧只认PROGRESS: 前缀 —— 于是剪映转换全程进度条停在 0%，
    转换其实正常完成（XML 有产出），极易被当成卡死。
    与 sort_selected_folder_by_orientation.py 的 ProgressReporter 保持同一协议。
    percent 用小数（round(x,1)）也没问题，C# 侧按 double 解析。
    """
    print(
        "PROGRESS:" + json.dumps({"percent": percent, "message": message}, ensure_ascii=False),
        flush=True,
    )


def is_json_file(path):
    try:
        text = Path(path).read_text(encoding="utf-8-sig")
        json.loads(text)
        return True
    except Exception:
        return False


def find_draft_json(input_path):
    path = Path(input_path)
    if path.is_file():
        return path
    direct = path / "draft_content.json"
    if direct.exists():
        return direct
    matches = list(path.rglob("draft_content.json"))
    if not matches:
        raise FileNotFoundError("没有找到 draft_content.json")
    matches.sort(key=lambda p: (0 if p.parent == path else 1, len(str(p))))
    return matches[0]


def newest_jianying_app_dir():
    root = Path(os.environ.get("LOCALAPPDATA", "")) / "JianyingPro" / "Apps"
    if not root.exists():
        root = Path.home() / "AppData" / "Local" / "JianyingPro" / "Apps"
    if not root.exists():
        raise FileNotFoundError("没有找到剪映安装目录")
    candidates = [p for p in root.iterdir() if p.is_dir() and list(p.glob("videoeditor.dll_d_*"))]
    if not candidates:
        raise FileNotFoundError("剪映安装目录里没有找到 videoeditor.dll")
    candidates.sort(key=lambda p: p.stat().st_mtime, reverse=True)
    return candidates[0]


def prepare_dll_bridge(app_dir):
    app_dir = Path(app_dir)
    bridge = Path(tempfile.gettempdir()) / ("jy_dll_bridge_" + app_dir.name)
    bridge.mkdir(parents=True, exist_ok=True)
    for source in app_dir.glob("*.dll_d_*"):
        target_name = source.name.split(".dll_d_", 1)[0] + ".dll"
        target = bridge / target_name
        if target.exists():
            continue
        try:
            os.link(str(source), str(target))
        except Exception:
            shutil.copy2(str(source), str(target))
    return bridge


class MsvcStringFactory:
    def __init__(self):
        self._keepers = []

    def make(self, data):
        if isinstance(data, str):
            data = data.encode("utf-8")
        buf = ctypes.create_string_buffer(32)
        if len(data) <= 15:
            ctypes.memmove(ctypes.addressof(buf), data, len(data))
            struct.pack_into("<Q", buf, 16, len(data))
            struct.pack_into("<Q", buf, 24, 15)
        else:
            raw = ctypes.create_string_buffer(data + b"\0")
            self._keepers.append(raw)
            struct.pack_into("<Q", buf, 0, ctypes.addressof(raw))
            struct.pack_into("<Q", buf, 16, len(data))
            struct.pack_into("<Q", buf, 24, len(data))
        self._keepers.append(buf)
        return buf

    @staticmethod
    def read(buf):
        size = struct.unpack_from("<Q", buf, 16)[0]
        cap = struct.unpack_from("<Q", buf, 24)[0]
        if size <= 0 or size > 256 * 1024 * 1024:
            return b""
        ptr = ctypes.addressof(buf) if cap <= 15 else struct.unpack_from("<Q", buf, 0)[0]
        return ctypes.string_at(ptr, size)


def decrypt_draft(encrypted_path, output_path):
    app_dir = newest_jianying_app_dir()
    bridge = prepare_dll_bridge(app_dir)
    log(f"使用剪映解密组件：{app_dir}")
    try:
        os.add_dll_directory(str(bridge))
    except Exception:
        pass
    try:
        ctypes.WinDLL("kernel32").SetDllDirectoryW(str(bridge))
    except Exception:
        pass

    dll_path = bridge / "videoeditor.dll"
    if not dll_path.exists():
        raise FileNotFoundError("没有找到 videoeditor.dll")

    lib = ctypes.CDLL(str(dll_path))
    fn = getattr(lib, EXPORT_DECRYPT)
    fn.restype = None
    fn.argtypes = [ctypes.c_void_p, ctypes.c_void_p, ctypes.c_void_p, ctypes.c_void_p, ctypes.POINTER(ctypes.c_bool)]

    factory = MsvcStringFactory()
    ret = ctypes.create_string_buffer(32)
    encrypted = factory.make(Path(encrypted_path).read_bytes())
    params = factory.make(b"{}")
    ok = ctypes.c_bool(False)
    fn(None, ctypes.byref(ret), ctypes.byref(encrypted), ctypes.byref(params), ctypes.byref(ok))
    plain = factory.read(ret)
    if not ok.value or not plain.startswith(b"{"):
        raise RuntimeError("剪映草稿解密失败")
    Path(output_path).write_bytes(plain)
    return output_path


def run_converter(converter, draft_json, output_xml, report, include_audio=True):
    cmd = [sys.executable, str(converter), str(draft_json), "-o", str(output_xml), "--report", str(report), "--summary"]
    if not include_audio:
        cmd.append("--no-video-audio")
    log("生成基础 XML...")
    env = os.environ.copy()
    env["PYTHONIOENCODING"] = "utf-8"
    env["PYTHONUTF8"] = "1"
    proc = subprocess.run(cmd, text=True, encoding="utf-8", errors="replace", stdout=subprocess.PIPE, stderr=subprocess.PIPE, env=env)
    if proc.stdout:
        for line in proc.stdout.splitlines():
            log(line)
    if proc.returncode != 0:
        raise RuntimeError(proc.stderr.strip() or "转换器运行失败")


def decode_path_url(url):
    from urllib.parse import unquote
    s = url
    for prefix in ("file://localhost/", "file:///", "file://"):
        if s.lower().startswith(prefix):
            s = s[len(prefix):]
            break
    s = unquote(s)
    if len(s) > 2 and s[1:3] == ":/":
        s = s.replace("/", "\\")
    return s


def encode_fcp_url(local_path):
    from urllib.parse import quote
    norm = str(local_path).replace("\\", "/")
    return "file://localhost/" + "/".join(quote(part, safe="").replace("%20", " ") for part in norm.split("/"))


def parse_tc(tc):
    import re
    m = re.match(r"^(\d\d):(\d\d):(\d\d)[:;](\d\d)$", tc or "")
    if not m:
        return None
    return tuple(int(x) for x in m.groups())


def ndf_frame(tc, fps=60):
    parsed = parse_tc(tc)
    if not parsed:
        return 0
    hh, mm, ss, ff = parsed
    return (((hh * 60 + mm) * 60 + ss) * fps + ff)


def dropped_frames_before(tc):
    parsed = parse_tc(tc)
    if not parsed:
        return 0
    hh, mm, _ss, _ff = parsed
    total_minutes = hh * 60 + mm
    return 4 * (total_minutes - total_minutes // 10)


def frame_to_ndf_tc(frame, fps=60):
    frame = max(0, int(round(frame)))
    hh, rem = divmod(frame, fps * 3600)
    mm, rem = divmod(rem, fps * 60)
    ss, ff = divmod(rem, fps)
    return f"{hh:02d}:{mm:02d}:{ss:02d}:{ff:02d}"


def find_ffprobe(script_dir):
    candidates = [
        script_dir.parent / "tools" / "ffprobe.exe",
        script_dir.parent.parent / "_tools" / "ffmpeg" / "ffmpeg-8.1.1-essentials_build" / "bin" / "ffprobe.exe",
        Path("ffprobe"),
    ]
    for item in candidates:
        if str(item) == "ffprobe" or item.exists():
            return str(item)
    return "ffprobe"


def read_timecode(ffprobe, local_path, cache):
    if local_path in cache:
        return cache[local_path]
    try:
        proc = subprocess.run(
            [ffprobe, "-v", "error", "-print_format", "json", "-show_format", "-show_streams", local_path],
            text=True,
            encoding="utf-8",
            errors="replace",
            stdout=subprocess.PIPE,
            stderr=subprocess.PIPE,
        )
        data = json.loads(proc.stdout) if proc.stdout.strip() else {}
        tc = ""
        for stream in data.get("streams", []):
            tc = (stream.get("tags") or {}).get("timecode") or ""
            if tc:
                break
        if not tc:
            tc = ((data.get("format") or {}).get("tags") or {}).get("timecode") or ""
    except Exception:
        tc = ""
    cache[local_path] = tc
    return tc


def patch_xml(input_xml, output_xml, ffprobe, mode="df"):
    import re
    text = Path(input_xml).read_text(encoding="utf-8")

    text = re.sub(
        r"<pathurl>(.*?)</pathurl>",
        lambda m: "<pathurl>" + encode_fcp_url(decode_path_url(m.group(1))).replace("&", "&amp;") + "</pathurl>",
        text,
    )

    file_defs = {m.group(1): m.group(0) for m in re.finditer(r'<file id="([^"]+)">[\s\S]*?</file>', text)}
    expanded = 0

    def expand_clip(match):
        nonlocal expanded
        clip_id, body = match.group(1), match.group(2)
        full = re.search(r'<file id="([^"]+)">[\s\S]*?</file>', body)
        short = re.search(r'<file id="([^"]+)"\s*/>', body)
        old_id = full.group(1) if full else (short.group(1) if short else "")
        if not old_id or old_id not in file_defs:
            return match.group(0)
        expanded += 1
        file_block = re.sub(r'^<file id="[^"]+">', f'<file id="{old_id}_{expanded}_{re.sub(r"[^A-Za-z0-9_-]", "_", clip_id)}">', file_defs[old_id])
        source_name = re.search(r"<name>(.*?)</name>", file_block)
        new_body = body
        if source_name:
            new_body = re.sub(r"<name>.*?</name>", f"<name>{source_name.group(1)}</name>", new_body, count=1)
        if full:
            new_body = re.sub(r'<file id="[^"]+">[\s\S]*?</file>', file_block, new_body, count=1)
        else:
            new_body = re.sub(r'<file id="[^"]+"\s*/>', file_block, new_body, count=1)
        return f'<clipitem id="{clip_id}">{new_body}</clipitem>'

    text = re.sub(r'<clipitem id="([^"]+)">([\s\S]*?)</clipitem>', expand_clip, text)

    def split_media(match):
        clip_id, body = match.group(1), match.group(2)
        mt = re.search(r"<sourcetrack>[\s\S]*?<mediatype>(.*?)</mediatype>[\s\S]*?</sourcetrack>", body)
        new_body = body
        if mt and mt.group(1) == "video":
            new_body = re.sub(r"\s*<audio>\s*<channelcount>[\s\S]*?</audio>", "", new_body)
        elif mt and mt.group(1) == "audio":
            new_body = re.sub(r"\s*<video>\s*<samplecharacteristics>[\s\S]*?</video>", "", new_body)
        return f'<clipitem id="{clip_id}">{new_body}</clipitem>'

    text = re.sub(r'<clipitem id="([^"]+)">([\s\S]*?)</clipitem>', split_media, text)

    tc_cache = {}
    timecodes = 0

    def add_timecode(match):
        nonlocal timecodes
        block = match.group(0)
        url = re.search(r"<pathurl>(.*?)</pathurl>", block)
        if not url:
            return block
        local = decode_path_url(url.group(1))
        tc = read_timecode(ffprobe, local, tc_cache)
        if not tc:
            return block
        drop = dropped_frames_before(tc)
        frame = ndf_frame(tc, 60) - drop
        use_df = mode == "df"
        tc_string = re.sub(r":(\d\d)$", r";\1", tc) if use_df else frame_to_ndf_tc(frame, 60)
        display = "DF" if use_df else "NDF"
        ntsc = "TRUE" if use_df else "FALSE"
        timecode_xml = (
            "\n              <timecode>\n"
            "                <rate>\n"
            "                  <timebase>60</timebase>\n"
            f"                  <ntsc>{ntsc}</ntsc>\n"
            "                </rate>\n"
            f"                <string>{tc_string}</string>\n"
            f"                <frame>{frame}</frame>\n"
            f"                <displayformat>{display}</displayformat>\n"
            "              </timecode>"
        )
        if "<timecode>" in block:
            block = re.sub(r"\s*<timecode>[\s\S]*?</timecode>", timecode_xml, block, count=1)
        else:
            block = re.sub(r"(\s*<media>)", timecode_xml + r"\1", block, count=1)
        if use_df:
            block = block.replace("<ntsc>FALSE</ntsc>", "<ntsc>TRUE</ntsc>")
        timecodes += 1
        return block

    text = re.sub(r'<file id="[^"]+">[\s\S]*?</file>', add_timecode, text)
    Path(output_xml).write_text(text, encoding="utf-8")
    path_urls = re.findall(r"<pathurl>(.*?)</pathurl>", text)
    unique_paths = sorted(set(decode_path_url(url) for url in path_urls))
    missing = [p for p in unique_paths if not Path(p).exists()]
    return {
        "expanded": expanded,
        "timecodes": timecodes,
        "clips": len(re.findall(r"<clipitem ", text)),
        "video": len(re.findall(r"<mediatype>video</mediatype>", text)),
        "audio": len(re.findall(r"<mediatype>audio</mediatype>", text)),
        "paths": len(unique_paths),
        "missing": len(missing),
        "missing_sample": missing[:10],
    }


def parse_output_types(value):
    allowed = {"audio_df", "audio_comp", "video_df"}
    selected = {item.strip() for item in (value or "").split(",") if item.strip()}
    if not selected:
        selected = {"audio_df"}
    unknown = selected - allowed
    if unknown:
        raise ValueError("未知输出类型：" + ", ".join(sorted(unknown)))
    return selected


def convert_project(input_path, output_dir, output_types=None):
    output_types = parse_output_types(",".join(sorted(output_types)) if isinstance(output_types, set) else output_types)
    script_dir = Path(__file__).resolve().parent
    converter = script_dir / "jianying_to_resolve.py"
    if not converter.exists():
        converter = Path(__file__).resolve().parents[2] / "_tools" / "jianying_to_resolve" / "jianying_to_resolve.py"
    if not converter.exists():
        raise FileNotFoundError("没有找到 jianying_to_resolve.py")

    draft_json = find_draft_json(input_path)
    draft_name = draft_json.parent.name if draft_json.name == "draft_content.json" else draft_json.stem
    output_dir = Path(output_dir) if output_dir else draft_json.parent
    output_dir.mkdir(parents=True, exist_ok=True)

    working_json = output_dir / f"{draft_name}_draft_content.decrypted.json"
    progress(5, "读取草稿...")
    if is_json_file(draft_json):
        working_json = draft_json
        log("草稿是明文 JSON。")
    else:
        log("草稿已加密，开始自动解密...")
        progress(20, "解密草稿（需要剪映 videoeditor.dll）...")
        decrypt_draft(draft_json, working_json)
        log(f"已写出明文草稿：{working_json}")

    report = output_dir / f"{draft_name}_resolve.report.txt"
    ffprobe = find_ffprobe(script_dir)
    final_xml = ""
    backup_xml = ""
    pure_video_xml = ""
    final_stats = {}
    backup_stats = {}
    video_stats = {}

    with tempfile.TemporaryDirectory(prefix="jy_resolve_xml_") as tmp:
        tmp_dir = Path(tmp)
        needs_audio_xml = "audio_df" in output_types or "audio_comp" in output_types
        if needs_audio_xml:
            progress(35, "生成基础 XML...")
            base_xml = tmp_dir / f"{draft_name}_resolve_base.xml"
            run_converter(converter, working_json, base_xml, report, include_audio=True)
            log("修正带音频 XML 的达芬奇媒体路径、音视频声明和相机 DF 时间码...")
            if "audio_df" in output_types:
                progress(55, "写入达芬奇媒体路径与 DF 时间码...")
                final_xml = output_dir / f"{draft_name}_resolve_带音频_DF最终版.xml"
                final_stats = patch_xml(base_xml, final_xml, ffprobe, mode="df")
            if "audio_comp" in output_types:
                progress(70, "生成偏移补偿备用 XML...")
                backup_xml = output_dir / f"{draft_name}_resolve_带音频_偏移补偿备用.xml"
                backup_stats = patch_xml(base_xml, backup_xml, ffprobe, mode="comp")

        if "video_df" in output_types:
            progress(80, "生成纯视频 XML...")
            base_video = tmp_dir / f"{draft_name}_resolve_video_base.xml"
            video_report = output_dir / f"{draft_name}_resolve_video.report.txt"
            run_converter(converter, working_json, base_video, video_report, include_audio=False)
            log("修正不带音频 XML 的达芬奇媒体路径和相机 DF 时间码...")
            pure_video_xml = output_dir / f"{draft_name}_resolve_纯视频测试.xml"
            video_stats = patch_xml(base_video, pure_video_xml, ffprobe, mode="df")
            if not needs_audio_xml:
                report = video_report

    progress(90, "写出转换摘要...")
    summary = {
        "draft": str(draft_json),
        "decrypted": str(working_json),
        "final_xml": str(final_xml),
        "backup_xml": str(backup_xml),
        "pure_video_xml": str(pure_video_xml),
        "report": str(report),
        "final_stats": final_stats,
        "backup_stats": backup_stats,
        "video_stats": video_stats,
    }
    summary_path = output_dir / f"{draft_name}_resolve_summary.json"
    summary_path.write_text(json.dumps(summary, ensure_ascii=False, indent=2), encoding="utf-8")
    emit("done", **summary, summary=str(summary_path))
    return summary


def main():
    parser = argparse.ArgumentParser(description=APP_NAME)
    parser.add_argument("--input", required=True, help="剪映工程文件夹或 draft_content.json")
    parser.add_argument("--output", default="", help="输出目录，默认写到工程旁边")
    parser.add_argument("--no-audio", action="store_true", help="不生成音频轨")
    parser.add_argument("--output-types", default="", help="逗号分隔：audio_df,audio_comp,video_df")
    args = parser.parse_args()
    try:
        output_types = args.output_types
        if args.no_audio and not output_types:
            output_types = "video_df"
        summary = convert_project(args.input, args.output, output_types=output_types)
        log("转换完成。")
        recommended = summary.get("final_xml") or summary.get("backup_xml") or summary.get("pure_video_xml") or ""
        log("推荐导入：" + recommended)
        return 0
    except Exception as exc:
        emit("error", message=str(exc))
        print("转换失败：" + str(exc), file=sys.stderr, flush=True)
        return 1


if __name__ == "__main__":
    raise SystemExit(main())
