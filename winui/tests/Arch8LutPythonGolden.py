import hashlib
import importlib.util
import json
from pathlib import Path
import re
import sys
from datetime import datetime

import numpy as np


def golden(values, size, mode):
    axis = np.arange(size, dtype=np.float64) / (size - 1)
    blue, green, red = np.meshgrid(axis, axis, axis, indexing="ij")
    identity = np.stack((red, green, blue), axis=-1).reshape(-1, 3)
    mapped = np.clip(values.astype(np.float64).reshape(-1, 3), 0, 1)
    weights = np.array([0.2126, 0.7152, 0.0722])
    luminance = identity @ weights[:, None]
    mapped_luminance = mapped @ weights[:, None]
    if mode == "original":
        return mapped
    chroma_mix = np.clip(1.37 * (1 - 0.29 * 0.45) * 0.85, 0, 2)
    light_mix = np.clip(1.63 * (1 - 0.29 * 0.35), 0, 2)
    color = identity + ((mapped - mapped_luminance) - (identity - luminance)) * chroma_mix
    color += luminance - color @ weights[:, None]
    if mode == "color":
        return np.clip(color, 0, 1)
    if mode == "rebuild":
        light_mix = min(light_mix, 0.35)
    target = luminance + (mapped_luminance - luminance) * light_mix
    if mode == "light":
        return np.clip(identity + target - luminance, 0, 1)
    rebuilt = color + target - luminance
    return np.clip(rebuilt + target - rebuilt @ weights[:, None], 0, 1)


def main():
    pipeline, source, evidence = map(Path, sys.argv[1:])
    spec = importlib.util.spec_from_file_location("arch8_existing_lut_pipeline", pipeline)
    module = importlib.util.module_from_spec(spec)
    sys.dont_write_bytecode = True
    spec.loader.exec_module(module)
    module.require_dependencies()
    source_hash = hashlib.sha256(source.read_bytes()).hexdigest()
    lut = module.LutCube.load(str(source))
    records = []
    for mode in ("color", "light", "original", "rebuild"):
        target = evidence / f"separated-{mode}.cube"
        arguments = ["--action", "export", "--input", str(source), "--output", str(target),
                     "--mode", mode, "--color-strength", "137", "--light-strength", "163",
                     "--protect", "29", "--slog-conservative"]
        assert module.main(arguments) == 0, mode
        data = target.read_bytes()
        text = data.decode("utf-8", errors="strict")
        assert not data.startswith(b"\xef\xbb\xbf") and module.MODE_LABELS[mode] in text
        rows = text.splitlines()[4:]
        assert len(rows) == 33**3
        assert all(re.fullmatch(r"\d+\.\d{6} \d+\.\d{6} \d+\.\d{6}", row) for row in rows)
        assert text.splitlines()[2:4] == ["DOMAIN_MIN 0.000000 0.000000 0.000000", "DOMAIN_MAX 1.000000 1.000000 1.000000"]
        exported = np.array([[float(value) for value in row.split()] for row in rows], dtype=np.float64)
        expected = golden(lut.values, lut.size, mode)
        error = float(np.max(np.abs(exported - expected)))
        assert error <= 1e-6, (mode, error)
        target_hash = hashlib.sha256(data).hexdigest()
        assert module.main(arguments) == 1
        assert hashlib.sha256(target.read_bytes()).hexdigest() == target_hash
        records.append({"Mode": mode, "MaximumError": error, "Sha256": target_hash, "Path": str(target)})
    assert hashlib.sha256(source.read_bytes()).hexdigest() == source_hash
    summary = {"Timestamp": datetime.now().astimezone().isoformat(), "Python": sys.executable,
               "Numpy": np.__version__, "MaximumError": max(record["MaximumError"] for record in records),
               "Utf8NoBom": True, "SixDecimals": True, "CollisionRejected": True, "SourceUnchanged": True,
               "SourceSha256": source_hash, "Modes": records, "PreviewLut": str(evidence / "separated-color.cube")}
    (evidence / "python-golden.json").write_text(json.dumps(summary, ensure_ascii=False, indent=2), encoding="utf-8")
    print(json.dumps(summary, ensure_ascii=False))


if __name__ == "__main__":
    main()
