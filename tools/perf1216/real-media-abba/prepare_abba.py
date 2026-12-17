import hashlib
import json
import os
from pathlib import Path

ROOT = Path(__file__).resolve().parents[3]
EVIDENCE = ROOT / "evidence/mediatools-perf-1216/real-media-abba"
MANIFEST = json.loads((EVIDENCE / "source-manifest.json").read_text(encoding="utf-8-sig"))
def configured_path(name):
    value = os.environ.get(name, "").strip()
    if not value:
        raise RuntimeError(f"请设置环境变量 {name}")
    return Path(value).expanduser().resolve()


VIDEO_ROOT = configured_path("MEDIATOOLS_ABBA_VIDEO_STAGE_ROOT")
PHOTO_ROOT = configured_path("MEDIATOOLS_ABBA_PHOTO_STAGE_ROOT")
VIDEO_ORIGIN = configured_path("MEDIATOOLS_ABBA_VIDEO_SOURCE_ROOT")
PHOTO_ORIGIN = configured_path("MEDIATOOLS_ABBA_PHOTO_SOURCE_ROOT")


def sha(path):
    with path.open("rb") as stream:
        return hashlib.file_digest(stream, "sha256").hexdigest().upper()


verified = []
for entry in MANIFEST:
    root = VIDEO_ROOT if entry["kind"] == "video" else PHOTO_ROOT
    staged = root / entry["name"]
    original = VIDEO_ORIGIN / entry["name"] if entry["kind"] == "video" else PHOTO_ORIGIN / entry["source_group"]
    if not staged.is_file() or not original.is_file() or staged.stat().st_size != entry["bytes"]:
        raise RuntimeError("缺失或尺寸改变：" + entry["name"])
    staged_hash = sha(staged)
    original_hash = sha(original)
    if staged_hash != entry["sha256"] or original_hash != staged_hash:
        raise RuntimeError("来源SHA不一致：" + entry["name"])
    verified.append({key: entry[key] for key in entry if key not in ("source_match",)}
                    | {"original_sha256": original_hash, "staged_sha256": staged_hash})

videos = sorted((item for item in verified if item["kind"] == "video" and 60_000_000 <= item["bytes"] <= 70_000_000), key=lambda item: item["name"])
if len(videos) < 8:
    raise RuntimeError("没有8个大小相近的真实MP4样本")
photo_files = sorted((item for item in verified if item["kind"] == "photo" and item["name"].startswith("MVIMG_")),
                     key=lambda item: item["bytes"], reverse=True)
if len(photo_files) != 18 or len({item["sha256"] for item in photo_files}) != 18:
    raise RuntimeError("相机照片数或唯一SHA不符合预期")

photo_sets = {"A": [], "B": []}
sizes = {"A": 0, "B": 0}
for item in photo_files:
    key = min((key for key in ("A", "B") if len(photo_sets[key]) < 9), key=lambda name: sizes[name])
    photo_sets[key].append(item)
    sizes[key] += item["bytes"]
sets = {"mixed-A": videos[:4] + photo_sets["A"], "mixed-B": videos[4:8] + photo_sets["B"],
        "photos-A": photo_sets["A"], "photos-B": photo_sets["B"]}
for name, items in sets.items():
    if len({item["sha256"] for item in items}) != len(items):
        raise RuntimeError("输入文件不是内容不同：" + name)

program = ROOT / "tools/perf1216/real-media-abba/RealMediaBench.cs"
report = {
    "code_before": "8ce381a2b5a67579c3074540c91d2ef1877d2257",
    "code_under_test": "35e9d3ec827704092be2b9014022afb7ad02a216",
    "scorer_sha256": sha(program),
    "source_verification": "source-verification.json",
    "originals_are_read_only": True,
    "files": verified,
    "cohorts": {name: {"files": items, "count": len(items), "bytes": sum(item["bytes"] for item in items)}
                for name, items in sets.items()},
    "abba_order": ["8ce381a", "35e9d3e", "35e9d3e", "8ce381a"],
    "blocks": 2,
}
(EVIDENCE / "workload-selection.json").write_text(json.dumps(report, ensure_ascii=False, indent=2), encoding="utf-8")
print(json.dumps({"inputs": len(verified), "unique_sha256": len({item["sha256"] for item in verified}),
    "cohorts": {name: {"count": value["count"], "bytes": value["bytes"]} for name, value in report["cohorts"].items()},
    "scorer_sha256": report["scorer_sha256"]}, indent=2))
