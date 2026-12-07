#!/usr/bin/env python3
# coding: utf-8
"""Headless LUT inspection, splitting, and still-image preview.

Numerical definitions are copied unchanged from services_lut.py. The export
loop, formatting, and Chinese mode labels follow workflows_lut.py/pages_lut.py.
Only the CLI, dependency diagnostics, and safe output staging are new.
"""
from __future__ import annotations

import argparse
import json
import math
import os
from pathlib import Path
import re
import shutil
import sys
import tempfile
from typing import TYPE_CHECKING

_missing_dependencies = []
if TYPE_CHECKING:
    import numpy as np
    from PIL import Image
else:
    try:
        import numpy as np
    except ImportError:
        _missing_dependencies.append("numpy")
    try:
        from PIL import Image
    except ImportError:
        _missing_dependencies.append("Pillow")


MODES = ("color", "light", "original", "rebuild")
MODE_LABELS = {
    "color": "只保留颜色",
    "light": "只保留光影",
    "original": "原 LUT 效果",
    "rebuild": "颜色 + 光影重组",
}


def emit(event, **data):
    payload = {"event": event}
    payload.update(data)
    print("JSON:" + json.dumps(payload, ensure_ascii=False), flush=True)


def progress(percent, message):
    print(
        "PROGRESS:" + json.dumps({"percent": percent, "message": message}, ensure_ascii=False),
        flush=True,
    )


class LutCube:
    def __init__(
        self,
        size: int,
        values: np.ndarray,
        title: str = "",
        metadata: str = "",
        domain_min: np.ndarray | None = None,
        domain_max: np.ndarray | None = None,
    ) -> None:
        self.size = size
        self.values = values.reshape((size, size, size, 3))
        self.title = title
        self.metadata = metadata
        self.domain_min = domain_min if domain_min is not None else np.array([0.0, 0.0, 0.0])
        self.domain_max = domain_max if domain_max is not None else np.array([1.0, 1.0, 1.0])

    @classmethod
    def load(cls, path: str) -> "LutCube":
        values: list[list[float]] = []
        metadata: list[str] = []
        size = 0
        title = ""
        domain_min = np.array([0.0, 0.0, 0.0], dtype=np.float32)
        domain_max = np.array([1.0, 1.0, 1.0], dtype=np.float32)

        for raw_line in Path(path).read_text(encoding="utf-8", errors="replace").splitlines():
            line = raw_line.strip()
            if not line:
                continue
            if line.startswith("#"):
                note = line.lstrip("#").strip()
                if note:
                    metadata.append(note)
                continue
            if line.upper().startswith("TITLE"):
                match = re.search(r'"([^"]*)"', line)
                title = match.group(1) if match else line[5:].strip()
                if title:
                    metadata.append(title)
                continue
            if line.upper().startswith("LUT_3D_SIZE"):
                parts = line.split()
                if len(parts) >= 2:
                    size = int(parts[1])
                continue
            if line.upper().startswith("DOMAIN_MIN") or line.upper().startswith("DOMAIN_MAX"):
                parts = line.split()
                if len(parts) >= 4:
                    domain = np.array([float(parts[1]), float(parts[2]), float(parts[3])], dtype=np.float32)
                    if line.upper().startswith("DOMAIN_MIN"):
                        domain_min = domain
                    else:
                        domain_max = domain
                continue
            parts = line.split()
            if len(parts) >= 3:
                try:
                    values.append([float(parts[0]), float(parts[1]), float(parts[2])])
                except ValueError:
                    continue

        if size <= 1 and values:
            size = round(len(values) ** (1 / 3))
        if size <= 1 or len(values) < size * size * size:
            raise ValueError("不是有效的 3D .cube LUT，缺少 LUT_3D_SIZE 或数据不完整。")

        array = np.array(values[: size * size * size], dtype=np.float32)
        return cls(size, array, title, " ".join(metadata), domain_min, domain_max)

    def at(self, r: int, g: int, b: int) -> np.ndarray:
        return self.values[b, g, r]

    def sample(self, rgb: np.ndarray) -> np.ndarray:
        span = self.domain_max - self.domain_min
        span = np.where(np.abs(span) < 0.000001, 1.0, span)
        normalized = np.clip((rgb - self.domain_min) / span, 0, 1)
        coords = normalized * (self.size - 1)
        x = coords[..., 0]
        y = coords[..., 1]
        z = coords[..., 2]
        x0 = np.floor(x).astype(np.int32)
        y0 = np.floor(y).astype(np.int32)
        z0 = np.floor(z).astype(np.int32)
        x1 = np.minimum(self.size - 1, x0 + 1)
        y1 = np.minimum(self.size - 1, y0 + 1)
        z1 = np.minimum(self.size - 1, z0 + 1)
        tx = (x - x0)[..., None]
        ty = (y - y0)[..., None]
        tz = (z - z0)[..., None]

        c000 = self.values[z0, y0, x0]
        c100 = self.values[z0, y0, x1]
        c010 = self.values[z0, y1, x0]
        c110 = self.values[z0, y1, x1]
        c001 = self.values[z1, y0, x0]
        c101 = self.values[z1, y0, x1]
        c011 = self.values[z1, y1, x0]
        c111 = self.values[z1, y1, x1]

        c00 = c000 + (c100 - c000) * tx
        c10 = c010 + (c110 - c010) * tx
        c01 = c001 + (c101 - c001) * tx
        c11 = c011 + (c111 - c011) * tx
        c0 = c00 + (c10 - c00) * ty
        c1 = c01 + (c11 - c01) * ty
        return c0 + (c1 - c0) * tz


def luma(rgb: np.ndarray) -> np.ndarray:
    return rgb[..., 0:1] * 0.2126 + rgb[..., 1:2] * 0.7152 + rgb[..., 2:3] * 0.0722


def preserve_luma(rgb: np.ndarray, target: np.ndarray) -> np.ndarray:
    return rgb + (target - luma(rgb))


def transform_lut_pixels(
    input_rgb: np.ndarray,
    lut_rgb: np.ndarray,
    mode: str,
    color_strength: float,
    light_strength: float,
    protect: float,
    slog_conservative: bool,
) -> np.ndarray:
    lut_rgb = np.clip(lut_rgb, 0, 1)
    if mode == "original":
        return lut_rgb

    y_in = luma(input_rgb)
    y_out = luma(lut_rgb)
    color_mix = np.clip(color_strength * (1.0 - protect * 0.45), 0, 2)
    if slog_conservative:
        color_mix = np.clip(color_mix * 0.85, 0, 2)
    light_mix = np.clip(light_strength * (1.0 - protect * 0.35), 0, 2)
    if slog_conservative and mode == "rebuild":
        light_mix = min(light_mix, 0.35)

    color_rgb = y_in + ((input_rgb - y_in) + ((lut_rgb - y_out) - (input_rgb - y_in)) * color_mix)
    color_rgb = preserve_luma(color_rgb, y_in)
    if mode == "color":
        return np.clip(color_rgb, 0, 1)

    target_luma = y_in + (y_out - y_in) * light_mix
    if mode == "light":
        return np.clip(input_rgb + (target_luma - y_in), 0, 1)

    rebuilt = preserve_luma(color_rgb + (target_luma - y_in), target_luma)
    return np.clip(rebuilt, 0, 1)


def load_preview_image(path: str, max_side: int = 900) -> Image.Image:
    image = Image.open(path).convert("RGB")
    image.thumbnail((max_side, max_side), Image.Resampling.LANCZOS)
    return image


def apply_lut_to_image(
    image: Image.Image,
    lut: LutCube,
    mode: str,
    color_strength: float,
    light_strength: float,
    protect: float,
    slog_conservative: bool,
) -> Image.Image:
    array = np.asarray(image.convert("RGB"), dtype=np.float32) / 255.0
    sampled = lut.sample(array)
    transformed = transform_lut_pixels(array, sampled, mode, color_strength, light_strength, protect, slog_conservative)
    output = (np.clip(transformed, 0, 1) * 255.0 + 0.5).astype(np.uint8)
    return Image.fromarray(output, "RGB")


def save_split_lut(
    lut,
    path,
    mode,
    color_percent=100,
    light_percent=100,
    protect_percent=0,
    slog_conservative=False,
):
    if lut is None:
        raise ValueError("没有加载 LUT。")
    color_strength = color_percent / 100.0
    light_strength = light_percent / 100.0
    protect = protect_percent / 100.0
    slog = slog_conservative
    lines = [
        f'TITLE "{MODE_LABELS[mode]} C{color_percent} L{light_percent} P{protect_percent} - {lut.title or "Separated LUT"}"',
        f"LUT_3D_SIZE {lut.size}",
        "DOMAIN_MIN 0.000000 0.000000 0.000000",
        "DOMAIN_MAX 1.000000 1.000000 1.000000",
    ]
    for b in range(lut.size):
        for g in range(lut.size):
            for r in range(lut.size):
                denom = max(1, lut.size - 1)
                input_rgb = np.array([r / denom, g / denom, b / denom], dtype=np.float32)
                output_rgb = lut.at(r, g, b).astype(np.float32)
                transformed = transform_lut_pixels(input_rgb, output_rgb, mode, color_strength, light_strength, protect, slog)
                lines.append(" ".join(f"{float(np.clip(v, 0, 1)):.6f}" for v in transformed))
    # 原版 workflows_lut.py 使用 ASCII，但中文模式名必然编码失败。
    # 待上游裁定编码；不得静默改英文 TITLE、忽略字符或自行切到 UTF-8。
    # CLI 在临时文件中执行此写入，失败不损坏既有输出，也不报告 completed。
    Path(path).write_text("\n".join(lines) + "\n", encoding="ascii")


class CliParser(argparse.ArgumentParser):
    def error(self, message):
        # argparse's usual SystemExit bypasses the JSON error contract.
        raise ValueError(message)


def percentage(maximum):
    def parse(value):
        try:
            number = int(value)
        except ValueError as exc:
            raise argparse.ArgumentTypeError(f"必须是 0..{maximum} 的整数百分比。") from exc
        if not 0 <= number <= maximum:
            raise argparse.ArgumentTypeError(f"必须是 0..{maximum} 的整数百分比。")
        return number
    return parse


def parse_args(argv=None):
    parser = CliParser(description="分离 LUT（无 Qt，仅静态图片预览）", allow_abbrev=False)
    parser.add_argument("--action", choices=("inspect", "export", "preview"), default="export")
    parser.add_argument("--input", required=True, help="输入 .cube LUT")
    parser.add_argument("--output", help="export 单模式为文件；all/preview 为目录")
    parser.add_argument("--mode", choices=(*MODES, "all"), default="color")
    parser.add_argument("--color-strength", type=percentage(200), default=100)
    parser.add_argument("--light-strength", type=percentage(200), default=100)
    parser.add_argument("--protect", type=percentage(100), default=0)
    parser.add_argument("--slog-conservative", action="store_true")
    parser.add_argument("--image", help="preview 的静态参考图片")
    parser.add_argument("--overwrite", action="store_true", help="允许覆盖输出，但始终禁止覆盖输入")
    args = parser.parse_args(argv)
    if args.action != "inspect" and not args.output:
        parser.error("export/preview 必须指定 --output。")
    if args.action == "preview":
        if not args.image:
            parser.error("preview 必须指定 --image。")
        if args.mode == "all":
            parser.error("preview 仅支持单一 --mode；all 仅用于 export。")
    return args


def require_dependencies():
    if _missing_dependencies:
        raise RuntimeError(
            "缺少 Python 依赖：" + ", ".join(_missing_dependencies)
            + f'。请使用当前 Python 安装："{sys.executable}" -m pip install numpy Pillow（不会自动安装）。'
        )


def input_file(value):
    path = Path(value).expanduser().resolve(strict=True)
    if not path.is_file():
        raise ValueError(f"输入不是文件：{path}")
    return path


def same_file(first, second):
    if first.resolve() == second.resolve():
        return True
    return first.exists() and second.exists() and first.samefile(second)


def preflight_outputs(outputs, sources, overwrite):
    for index, path in enumerate(outputs):
        if any(same_file(path, source) for source in sources):
            raise ValueError(f"输出不能覆盖输入文件（含符号链接、硬链接）：{path}")
        if any(same_file(path, other) for other in outputs[:index]):
            raise ValueError(f"多个输出指向同一文件：{path}")
        exists = path.exists() or path.is_symlink()
        if exists and not overwrite:
            raise FileExistsError(f"输出已存在；需显式 --overwrite：{path}")
        if path.is_symlink():
            raise ValueError(f"不覆盖符号链接输出，请指定普通文件：{path}")
        if exists and not path.is_file():
            raise ValueError(f"输出不是普通文件：{path}")
        for parent in path.parents:
            if (parent.exists() or parent.is_symlink()) and not parent.is_dir():
                raise ValueError(f"输出的父路径不是目录：{parent}")


def publish_outputs(staged, outputs, sources, overwrite):
    # Check the entire batch again after rendering; no early output is published
    # while a later mode may still fail or have an existing-file conflict.
    preflight_outputs(outputs, sources, overwrite)
    if overwrite:
        for source, target in zip(staged, outputs):
            os.replace(source, target)
    else:
        created = []
        try:
            for source, target in zip(staged, outputs):
                # Exclusive creation also protects files created after preflight.
                with target.open("xb") as destination:
                    created.append(target)
                    with source.open("rb") as origin:
                        shutil.copyfileobj(origin, destination)
        except Exception:
            for path in created:
                path.unlink(missing_ok=True)
            raise


def run(args):
    require_dependencies()
    source = input_file(args.input)
    sources = [source]
    modes = MODES if args.mode == "all" else (args.mode,)
    outputs = []
    if args.action != "inspect":
        output = Path(os.path.abspath(os.path.expanduser(args.output)))
        if args.action == "preview":
            sources.append(input_file(args.image))
            outputs = [output / "original.png", output / "preview.png"]
        elif args.mode == "all":
            base = Path(args.input).stem or "lut"
            outputs = [
                output / f"{base}_{mode}_C{args.color_strength:03d}_L{args.light_strength:03d}_P{args.protect:03d}.cube"
                for mode in modes
            ]
        else:
            outputs = [output]
        preflight_outputs(outputs, sources, args.overwrite)

    progress(5, "读取 LUT…")
    lut = LutCube.load(str(source))
    # Keep the permissive reference parser intact; reject nonfinite CLI input
    # separately instead of changing interpolation or emitting NaN/Inf outputs.
    for values in (lut.values, lut.domain_min, lut.domain_max):
        if not all(math.isfinite(float(value)) for value in values.reshape(-1)):
            raise ValueError("LUT 的数据和 DOMAIN 必须是有限数值，不能含 NaN/Infinity。")
    if args.action == "inspect":
        progress(100, "LUT 检查完成")
        emit("completed", title=lut.title, size=lut.size, outputs=[])
        return

    preview_images = None
    if args.action == "preview":
        progress(20, "读取静态参考图片…")
        image = load_preview_image(str(sources[1]))
        preview = apply_lut_to_image(
            image, lut, args.mode,
            args.color_strength / 100.0, args.light_strength / 100.0,
            args.protect / 100.0, args.slog_conservative,
        )
        preview_images = (image, preview)
    outputs[0].parent.mkdir(parents=True, exist_ok=True)
    with tempfile.TemporaryDirectory(prefix=".lut-split-", dir=str(outputs[0].parent)) as directory:
        staged = [Path(directory) / f"{index}{path.suffix}" for index, path in enumerate(outputs)]
        if preview_images is not None:
            preview_images[0].save(staged[0], format="PNG")
            preview_images[1].save(staged[1], format="PNG")
            progress(85, "静态预览已生成")
        else:
            for index, (path, mode) in enumerate(zip(staged, modes)):
                save_split_lut(
                    lut, path, mode,
                    args.color_strength, args.light_strength, args.protect,
                    args.slog_conservative,
                )
                progress(20 + int(65 * (index + 1) / len(modes)), f"已生成：{MODE_LABELS[mode]}")
        publish_outputs(staged, outputs, sources, args.overwrite)

    data = {"title": lut.title, "size": lut.size, "outputs": [str(path) for path in outputs]}
    if preview_images is not None:
        data.update(width=preview_images[0].width, height=preview_images[0].height)
    progress(100, "静态预览完成" if args.action == "preview" else "LUT 导出完成")
    emit("completed", **data)


def main(argv=None):
    for stream in (sys.stdout, sys.stderr):
        reconfigure = getattr(stream, "reconfigure", None)
        if reconfigure is not None:
            reconfigure(encoding="utf-8", errors="replace")
    try:
        run(parse_args(argv))
        return 0
    except Exception as exc:
        message = str(exc).strip() or type(exc).__name__
        if isinstance(exc, UnicodeEncodeError):
            message = "原版 ASCII 导出与中文 TITLE 冲突，编码策略待裁定；未发布输出。" + message
        emit("error", message=message)
        print("LUT 处理失败：" + message, file=sys.stderr, flush=True)
        return 1


if __name__ == "__main__":
    raise SystemExit(main())
