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


JSON_PREFIXES = (b"{", b"[")
UTF8_BOM = b"\xef\xbb\xbf"


def stripped_json_prefix(data):
    """去掉 UTF-8 BOM 与前导空白后，返回明文 JSON 的首字节（不是 JSON 就返回空串）。

    旧实现用 startswith(b"{") 判断解密是否成功，明文带 BOM 或被包成数组时会被
    误判成「解密失败」——这是必错的判定，这里改成 BOM/空白/`{`/`[` 全部接受。
    """
    if not data:
        return b""
    head = data
    if head.startswith(UTF8_BOM):
        head = head[len(UTF8_BOM):]
    head = head.lstrip(b" \t\r\n")
    return head[:1]


def looks_like_json(data):
    return stripped_json_prefix(data) in JSON_PREFIXES


def is_json_file(path):
    """廉价判断草稿是否已是明文 JSON：只看头部，绝不整读大文件。"""
    try:
        with open(path, "rb") as stream:
            return looks_like_json(stream.read(4096))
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


# ---------------------------------------------------------------------------
# 剪映解密组件发现
#
# 关键结论（11.8.0.14778 实测）：剪映从 11.7/11.8 起给 EncryptUtils 加了宿主进程
# 白名单（IsCryptoKeyStoreHostProcessAuthorized / isDecryptAuthorized，只放行
# JianyingPro.exe、CapCut.exe、vebun.exe 等自家已签名进程）。外部进程调用
# decrypt() 时不再给出明文——ok 可能仍为 True，但返回空串。
# 因此必须「按版本逐个试」，而不是像旧实现那样只取最新版：
# 旧实现 newest_jianying_app_dir() 永远挑最新安装，装了 11.8 就必然失败。
# ---------------------------------------------------------------------------
COMPONENT_DLL_NAMES = ("videoeditor.dll",)
COMPONENT_GLOB = "videoeditor.dll*"
MAX_APP_DIR_DEPTH = 2
# 显式指定解密组件目录（分号分隔）。现场遇到剪映装在非常规位置、或同时装了多个
# 版本想固定用某一个时用；自动化验证「只装了某个版本」也靠它，不必去动机器上的安装。
COMPONENT_ENV = "MEDIATOOLS_JIANYING_COMPONENTS"


def _version_key(name):
    parts = []
    for chunk in str(name).replace("_", ".").split("."):
        digits = "".join(ch for ch in chunk if ch.isdigit())
        if digits:
            parts.append(int(digits))
    return tuple(parts)


def _expand_app_dirs(root, depth=0):
    """把 root 自身与它下面若干层子目录都当成候选（兼容 Apps/<ver> 与 <安装目录>/<ver>）。"""
    root = Path(root)
    try:
        if not root.is_dir():
            return
    except OSError:
        return
    yield root
    if depth >= MAX_APP_DIR_DEPTH:
        return
    try:
        children = sorted([p for p in root.iterdir() if p.is_dir()])
    except OSError:
        return
    for child in children:
        yield from _expand_app_dirs(child, depth + 1)


def _registry_jianying_roots():
    """从卸载表里捞自定义安装路径（便携版/装到 D 盘的用户靠这一条才能被发现）。"""
    try:
        import winreg
    except Exception:
        return []
    locations = []
    key_paths = (
        (winreg.HKEY_LOCAL_MACHINE, r"SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall"),
        (winreg.HKEY_LOCAL_MACHINE, r"SOFTWARE\WOW6432Node\Microsoft\Windows\CurrentVersion\Uninstall"),
        (winreg.HKEY_CURRENT_USER, r"SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall"),
    )
    for hive, path in key_paths:
        try:
            with winreg.OpenKey(hive, path) as parent:
                count = winreg.QueryInfoKey(parent)[0]
                for index in range(count):
                    try:
                        name = winreg.EnumKey(parent, index)
                        with winreg.OpenKey(parent, name) as item:
                            display = str(_reg_value(item, "DisplayName") or "")
                            if not ("剪映" in display or "jianying" in display.lower() or "capcut" in display.lower()):
                                continue
                            install = str(_reg_value(item, "InstallLocation") or "").strip()
                            if install:
                                locations.append(Path(install))
                            icon = str(_reg_value(item, "DisplayIcon") or "").strip().strip('"')
                            if icon:
                                locations.append(Path(icon).parent)
                    except OSError:
                        continue
        except OSError:
            continue
    return locations


def _reg_value(key, name):
    try:
        import winreg
        return winreg.QueryValueEx(key, name)[0]
    except Exception:
        return None


def _component_override_dirs():
    """读取 MEDIATOOLS_JIANYING_COMPONENTS 指定的组件目录；未设置返回 None。"""
    raw = (os.environ.get(COMPONENT_ENV) or "").strip()
    if not raw:
        return None
    directories = []
    for item in raw.replace("\r", ";").replace("\n", ";").split(";"):
        item = item.strip().strip('"')
        if not item:
            continue
        path = Path(item)
        if path.exists():
            directories.append(path)
    return directories


def jianying_component_candidates():
    """返回所有可能带 videoeditor.dll 的剪映组件目录，按版本从新到旧。"""
    override = _component_override_dirs()
    if override is not None:
        found = []
        for directory in override:
            try:
                if list(directory.glob(COMPONENT_GLOB)):
                    found.append(directory)
            except OSError:
                continue
            # 覆盖项本身也可能就是「安装根 + 版本子目录」的上一层，顺手展开一层。
            for child in _expand_app_dirs(directory, 1):
                if child != directory and child not in found:
                    try:
                        if list(child.glob(COMPONENT_GLOB)):
                            found.append(child)
                    except OSError:
                        continue
        found.sort(key=lambda p: (_version_key(p.name), _safe_mtime(p)), reverse=True)
        return found

    local = os.environ.get("LOCALAPPDATA") or str(Path.home() / "AppData" / "Local")
    roots = [
        Path(local) / "JianyingPro" / "Apps",
        Path(local) / "JianyingPro",
        Path(local) / "Programs" / "JianyingPro",
    ]
    for env in ("ProgramFiles", "ProgramFiles(x86)", "ProgramW6432"):
        value = os.environ.get(env)
        if value:
            roots.append(Path(value) / "JianyingPro")
    roots.extend(_registry_jianying_roots())

    found = []
    seen = set()
    for root in roots:
        for directory in _expand_app_dirs(root):
            key = str(directory).lower()
            if key in seen:
                continue
            seen.add(key)
            try:
                if not list(directory.glob(COMPONENT_GLOB)):
                    continue
            except OSError:
                continue
            found.append(directory)
    found.sort(key=lambda p: (_version_key(p.name), _safe_mtime(p)), reverse=True)
    return found


def _safe_mtime(path):
    try:
        return path.stat().st_mtime
    except OSError:
        return 0.0


def prepare_component_dir(app_dir):
    """把 App 目录准备成可直接 LoadLibrary 的目录。

    常规安装是 `videoeditor.dll_d_<hash>` 这种「藏起来」的名字，必须硬链/复制成
    `videoeditor.dll` 才能加载；便携版安装（如 D:\\HRSoftstore\\Install\\JianyingPro）
    里本来就是 `videoeditor.dll`，直接用原目录，不再造空的桥目录。
    """
    app_dir = Path(app_dir)
    disguised = list(app_dir.glob("*.dll_d_*"))
    if not disguised:
        if any((app_dir / name).exists() for name in COMPONENT_DLL_NAMES):
            return app_dir
        raise FileNotFoundError("组件目录里没有 videoeditor.dll：" + str(app_dir))

    bridge = Path(tempfile.gettempdir()) / ("jy_dll_bridge_" + app_dir.name)
    bridge.mkdir(parents=True, exist_ok=True)
    for source in disguised:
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


class DecryptUnavailable(RuntimeError):
    """组件级不可用（找不到 DLL / 没有导出符号 / 拒绝外部进程），换下一个版本继续试。"""


# 同一次转换里记住已经验证可用的组件，避免每个草稿都重新加载 70MB 的 DLL。
_RESOLVED_COMPONENT = None
_REJECTED_COMPONENTS = {}


def _load_decrypt_function(bridge):
    dll_path = Path(bridge) / "videoeditor.dll"
    if not dll_path.exists():
        raise DecryptUnavailable("组件目录里没有 videoeditor.dll：" + str(dll_path))
    try:
        if hasattr(os, "add_dll_directory"):
            os.add_dll_directory(str(bridge))
    except Exception:
        pass
    try:
        ctypes.WinDLL("kernel32").SetDllDirectoryW(str(bridge))
    except Exception:
        pass
    try:
        lib = ctypes.CDLL(str(dll_path))
    except OSError as exc:
        raise DecryptUnavailable("加载 videoeditor.dll 失败：" + str(exc))
    try:
        fn = getattr(lib, EXPORT_DECRYPT)
    except AttributeError:
        raise DecryptUnavailable(
            "该版本 videoeditor.dll 没有 decrypt 导出符号，解密接口与工具不匹配。")
    fn.restype = None
    fn.argtypes = [ctypes.c_void_p, ctypes.c_void_p, ctypes.c_void_p, ctypes.c_void_p,
                   ctypes.POINTER(ctypes.c_bool)]
    return lib, fn


def _decrypt_with(app_dir, data):
    """用指定版本的组件解一段密文；解不出来返回空 bytes。"""
    bridge = prepare_component_dir(app_dir)
    lib, fn = _load_decrypt_function(bridge)  # 保持 lib 引用，卸载会崩
    factory = MsvcStringFactory()
    ret = ctypes.create_string_buffer(32)
    encrypted = factory.make(data)
    params = factory.make(b"{}")
    ok = ctypes.c_bool(False)
    fn(None, ctypes.byref(ret), ctypes.byref(encrypted), ctypes.byref(params), ctypes.byref(ok))
    plain = factory.read(ret)
    return plain


def decrypt_draft(encrypted_path, output_path):
    """把剪映加密草稿解成明文 JSON。

    按安装版本从新到旧逐个试：11.8 起组件会对外部进程返回空串，只有较早版本
    （本机实测 11.6.0.14508）还能正常解密，而旧版同样支持 jianying_draft_encrypt_v2
    密文格式，所以「用旧版组件解新版草稿」是可行的。
    """
    data = Path(encrypted_path).read_bytes()
    if looks_like_json(data):
        Path(output_path).write_bytes(data)
        return output_path

    global _RESOLVED_COMPONENT
    candidates = []
    if _RESOLVED_COMPONENT is not None:
        candidates.append(Path(_RESOLVED_COMPONENT))
    candidates.extend(d for d in jianying_component_candidates()
                      if str(d).lower() not in {str(c).lower() for c in candidates})

    if not candidates:
        raise FileNotFoundError(
            "本机未检测到剪映解密组件（videoeditor.dll），加密草稿无法解密。"
            "加密草稿只能借用剪映自己安装的解密组件来解，本工具不会、也不该自己实现这套密钥。"
            "请先安装剪映专业版；注意新版剪映（11.7 及以后）已经禁止其它程序调用它的解密组件，"
            "所以要解现有的加密草稿，需要装一份 11.6 或更早版本的剪映，"
            "或者用剪映打开该草稿、另存成不加密的草稿后再转换。")

    reasons = []
    for app_dir in candidates:
        name = str(app_dir)
        if _REJECTED_COMPONENTS.get(name):
            reasons.append("%s：%s" % (app_dir.name, _REJECTED_COMPONENTS[name]))
            continue
        log("尝试剪映解密组件：" + name)
        try:
            plain = _decrypt_with(app_dir, data)
        except DecryptUnavailable as exc:
            _REJECTED_COMPONENTS[name] = str(exc)
            reasons.append("%s：%s" % (app_dir.name, exc))
            continue
        except Exception as exc:  # 组件内部崩溃也不能中断整条链路
            _REJECTED_COMPONENTS[name] = "%s: %s" % (type(exc).__name__, exc)
            reasons.append("%s：%s: %s" % (app_dir.name, type(exc).__name__, exc))
            continue
        if looks_like_json(plain):
            _RESOLVED_COMPONENT = app_dir
            log("使用剪映解密组件：%s（%s）" % (name, app_dir.name))
            Path(output_path).write_bytes(plain)
            return output_path
        detail = "返回空结果" if not plain else "返回内容不是 JSON（%d 字节）" % len(plain)
        _REJECTED_COMPONENTS[name] = detail
        reasons.append("%s：%s" % (app_dir.name, detail))

    raise RuntimeError(
        "剪映草稿解密失败：本机找到了剪映解密组件，但它拒绝把明文交给别的程序。"
        "原因是大白话——剪映从 11.7 起给解密接口加了「宿主进程白名单」"
        "（IsCryptoKeyStoreHostProcessAuthorized / isDecryptAuthorized，只放行 "
        "JianyingPro.exe、CapCut.exe、vebun.exe 这些剪映自家的已签名进程），"
        "外部程序调用只会拿到空结果，所以这不是草稿坏了、也不是本工具没装好。"
        "解决办法：装一份 11.6 或更早版本的剪映（它对任何程序都照常解密，而且能解 11.7/11.8 写出的密文），"
        "或者用剪映打开该草稿另存成不加密草稿。"
        "逐个组件的结果：" + "；".join(reasons))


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
        log("草稿是明文 JSON，无需解密。")
    else:
        log("草稿已加密，开始自动解密...")
        progress(20, "解密草稿（调用本机剪映自带的解密组件）...")
        decrypt_draft(draft_json, working_json)
        if not is_json_file(working_json):
            raise RuntimeError("剪映返回的解密结果不是合法 JSON，已停止转换。")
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
