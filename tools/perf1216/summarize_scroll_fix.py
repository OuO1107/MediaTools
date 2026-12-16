import datetime
import hashlib
import json
import pathlib
import statistics
import subprocess

REPO = pathlib.Path(r"D:\muse\MediaTools-debug")
EVIDENCE = REPO / "evidence/mediatools-perf-1216"
PAIRS = {f"pair-{letter}": (f"desktop/scrollFinalCommit{letter}/before", f"desktop/scrollFinalCommit{letter}/after")
         for letter in "ABC"}
BASELINE = "8ce381a2b5a67579c3074540c91d2ef1877d2257"
FIXED = subprocess.check_output(["git", "-C", str(REPO), "rev-parse", "HEAD"], text=True).strip()
FIXED_TREE = subprocess.check_output(["git", "-C", str(REPO), "rev-parse", "HEAD^{tree}"], text=True).strip()
if subprocess.check_output(["git", "-C", str(REPO), "status", "--porcelain", "--", "winui/src", "winui/tests"], text=True).strip():
    raise SystemExit("product/test sources must be committed before scroll verification")


def read(folder):
    return json.loads((folder / "fixture/scroll.json").read_text(encoding="utf-8-sig"))


def stats(report):
    values = report["scroll"]
    gaps = [right - left for left, right in zip(values, values[1:])]
    return {"list_items": report["scrollListItems"], "sample_count": len(values), "interval_count": len(gaps),
            "median_frame_ms": round(statistics.median(gaps), 4), "max_frame_ms": round(max(gaps), 4),
            "start_offset": report["scrollStartOffset"], "requested_displacement_px": report["scrollRequestedDistance"],
            "end_offset": report["scrollOffset"]}


pair_results = []
overlay_hashes = None
for pair, folders in PAIRS.items():
    sides = {}
    for side, relative, revision in [("before", folders[0], BASELINE), ("after", folders[1], FIXED)]:
        folder = EVIDENCE / relative
        raw = read(folder)
        source_manifest = json.loads((folder / "sources.json").read_text(encoding="utf-8-sig"))
        build_log = (folder / "build.log").read_text(encoding="utf-8-sig", errors="replace")
        executable = folder / "winui/src/MediaTools.WinUI/bin/x64/Release/net10.0-windows10.0.26100.0/win-x64/MediaTools.WinUI.exe"
        original = json.loads(subprocess.check_output(["git", "show", f"{revision}:winui/src/MediaTools.WinUI/Pages/SorterPage.xaml"])) if False else None
        actual_overlay = source_manifest.get("source_overlay_sha256", {})
        if actual_overlay:
            raise SystemExit(f"{pair}/{side}: committed source comparison cannot use overlays")
        if (folder / "commit.txt").read_text(encoding="ascii").strip() != revision or raw["source_revision"] != revision:
            raise SystemExit(f"{pair}/{side}: source revision mismatch")
        if source_manifest["tree"] != raw["source_tree"]:
            raise SystemExit(f"{pair}/{side}: source tree mismatch")
        if hashlib.sha256((folder / "winui/src/MediaTools.WinUI/DesktopProbe.cs").read_bytes()).hexdigest() != source_manifest["desktop_probe_sha256"]:
            raise SystemExit(f"{pair}/{side}: probe hash mismatch")
        if raw["desktop_probe_sha256"] != source_manifest["desktop_probe_sha256"]:
            raise SystemExit(f"{pair}/{side}: runtime probe hash mismatch")
    if side == "after" and (raw["source_tree"] != FIXED_TREE or revision != FIXED):
        raise SystemExit(f"{pair}/{side}: runtime is not the current final commit/tree")
        if raw["scrollListItems"] != 1000 or raw["scrollSampleCount"] != 64 or len(raw["scroll"]) != 64:
            raise SystemExit(f"{pair}/{side}: sample count/list count mismatch")
        if raw["scrollStartOffset"] != 0 or raw["scrollRequestedDistance"] != 630 or raw["scrollOffset"] != 630:
            raise SystemExit(f"{pair}/{side}: scroll displacement mismatch")
        if "0 个警告" not in build_log or "0 个错误" not in build_log:
            raise SystemExit(f"{pair}/{side}: build warnings or errors")
        sides[side] = {"evidence_path": relative + "/fixture/scroll.json", "source_revision": revision,
                       "source_tree": source_manifest["tree"],
                       "desktop_probe_sha256": source_manifest["desktop_probe_sha256"],
                       "runtime_dll_sha256": raw["dll"],
                       "overlay_sha256": actual_overlay, "build_zero_warnings_errors": True,
                       "list_update_ms": raw["list"],
                       "metrics": stats(raw)}
    pair_results.append({"pair": pair, "before": sides["before"], "after": sides["after"],
                         "median_delta_percent": round(100 * (sides["after"]["metrics"]["median_frame_ms"] /
                                                               sides["before"]["metrics"]["median_frame_ms"] - 1), 4),
                         "max_delta_percent": round(100 * (sides["after"]["metrics"]["max_frame_ms"] /
                                                            sides["before"]["metrics"]["max_frame_ms"] - 1), 4)})

before_median = statistics.median(pair["before"]["metrics"]["median_frame_ms"] for pair in pair_results)
after_median = statistics.median(pair["after"]["metrics"]["median_frame_ms"] for pair in pair_results)
before_max = statistics.median(pair["before"]["metrics"]["max_frame_ms"] for pair in pair_results)
after_max = statistics.median(pair["after"]["metrics"]["max_frame_ms"] for pair in pair_results)
before_list = statistics.median(pair["before"]["list_update_ms"] for pair in pair_results)
after_list = statistics.median(pair["after"]["list_update_ms"] for pair in pair_results)
if after_median > before_median or after_max > before_max:
    raise SystemExit("aggregate scroll metric regressed")
summary = {"generated_local": datetime.datetime.now().astimezone().isoformat(),
           "code_before": BASELINE, "code_after": FIXED, "same_item_count": 1000,
           "code_after_tree": FIXED_TREE,
           "same_sample_count_per_run": 64, "same_displacement_pixels": 630,
           "metric": "CompositionTarget.Rendering callback intervals in an isolated desktop, not display-present FPS",
           "overlay_sha256": overlay_hashes, "pairs": pair_results,
           "aggregate": {"independent_pairs": len(pair_results), "each_side_runs": len(pair_results),
                         "before_median_of_pair_medians_ms": before_median,
                         "after_median_of_pair_medians_ms": after_median,
                         "median_percent_change": round(100 * (after_median / before_median - 1), 4),
                         "before_median_of_pair_max_ms": before_max,
                         "after_median_of_pair_max_ms": after_max,
                          "before_median_list_update_ms": before_list,
                          "after_median_list_update_ms": after_list,
                         "max_percent_change": round(100 * (after_max / before_max - 1), 4),
                         "no_regression": after_median <= before_median and after_max <= before_max}}
output = EVIDENCE / "desktop/scroll-fix-abba/summary.json"
output.parent.mkdir(parents=True, exist_ok=True)
output.write_text(json.dumps(summary, ensure_ascii=False, indent=2), encoding="utf-8")
print(json.dumps({"path": str(output), "aggregate": summary["aggregate"]}, ensure_ascii=False))
