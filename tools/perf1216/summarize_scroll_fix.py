import datetime
import hashlib
import json
import pathlib
import statistics
import subprocess

REPO = pathlib.Path(r"D:\muse\MediaTools-debug")
EVIDENCE = REPO / "evidence/mediatools-perf-1216"
PAIRS = {f"pair-{letter}": (f"desktop/scrollFinalCommit{letter}/before",
                             f"desktop/scrollFinalCommit{letter}/after") for letter in "ABC"}
BASELINE = "8ce381a2b5a67579c3074540c91d2ef1877d2257"
FIXED = subprocess.check_output(["git", "-C", str(REPO), "rev-parse", "HEAD"], text=True).strip()
FIXED_TREE = subprocess.check_output(["git", "-C", str(REPO), "rev-parse", "HEAD^{tree}"], text=True).strip()
if subprocess.check_output(["git", "-C", str(REPO), "status", "--porcelain", "--", "winui/src", "winui/tests"], text=True).strip():
    raise SystemExit("product/test sources must be committed before scroll verification")


def read_report(folder):
    return json.loads((folder / "fixture/scroll.json").read_text(encoding="utf-8-sig"))


def metrics(report):
    times = report["scroll"]
    gaps = [right - left for left, right in zip(times, times[1:])]
    return {"list_items": report["scrollListItems"], "sample_count": len(times),
            "interval_count": len(gaps), "median_frame_ms": round(statistics.median(gaps), 4),
            "max_frame_ms": round(max(gaps), 4), "start_offset": report["scrollStartOffset"],
            "requested_displacement_px": report["scrollRequestedDistance"], "end_offset": report["scrollOffset"]}


pair_results = []
for pair_name, pair_paths in PAIRS.items():
    pair = {}
    for side, relative_path, revision in (("before", pair_paths[0], BASELINE), ("after", pair_paths[1], FIXED)):
        folder = EVIDENCE / relative_path
        report = read_report(folder)
        manifest = json.loads((folder / "sources.json").read_text(encoding="utf-8-sig"))
        build_log = (folder / "build.log").read_text(encoding="utf-8-sig", errors="replace")
        if manifest["commit"] != revision or report["source_revision"] != revision:
            raise SystemExit(f"{pair_name}/{side}: runtime commit mismatch")
        if manifest["tree"] != report["source_tree"]:
            raise SystemExit(f"{pair_name}/{side}: runtime tree mismatch")
        if side == "after" and report["source_tree"] != FIXED_TREE:
            raise SystemExit(f"{pair_name}/after: runtime is not the current HEAD tree")
        if manifest.get("source_overlay_sha256", {}) != {}:
            raise SystemExit(f"{pair_name}/{side}: source overlay is forbidden in final evidence")
        probe_hash = hashlib.sha256((folder / "winui/src/MediaTools.WinUI/DesktopProbe.cs").read_bytes()).hexdigest()
        if probe_hash != manifest["desktop_probe_sha256"] or report["desktop_probe_sha256"] != probe_hash:
            raise SystemExit(f"{pair_name}/{side}: probe hash mismatch")
        if report["scrollListItems"] != 1000 or report["scrollSampleCount"] != 64 or len(report["scroll"]) != 64:
            raise SystemExit(f"{pair_name}/{side}: sample or item count mismatch")
        if (report["scrollStartOffset"], report["scrollRequestedDistance"], report["scrollOffset"]) != (0, 630, 630):
            raise SystemExit(f"{pair_name}/{side}: same displacement assertion failed")
        if "0 个警告" not in build_log or "0 个错误" not in build_log:
            raise SystemExit(f"{pair_name}/{side}: build did not pass cleanly")
        version_build = json.loads((folder / "build-version.json").read_text(encoding="utf-8-sig"))
        if version_build["source_commit"] != revision or version_build["status"] != "pass":
            raise SystemExit(f"{pair_name}/{side}: versioned build record mismatch")
        pair[side] = {"evidence_path": relative_path + "/fixture/scroll.json", "source_revision": revision,
                      "source_tree": report["source_tree"], "probe_sha256": probe_hash,
                      "runtime_dll_sha256": report["dll"], "build_zero_warnings_errors": True,
                      "overlay_sha256": {}, "app_version": version_build["version"],
                      "build_version_record": version_build,
                      "list_update_ms": report["list"], "metrics": metrics(report)}
    pair_results.append({"pair": pair_name, "before": pair["before"], "after": pair["after"],
                         "median_delta_percent": round(100 * (pair["after"]["metrics"]["median_frame_ms"] /
                                                               pair["before"]["metrics"]["median_frame_ms"] - 1), 4),
                         "max_delta_percent": round(100 * (pair["after"]["metrics"]["max_frame_ms"] /
                                                            pair["before"]["metrics"]["max_frame_ms"] - 1), 4)})

before_median = statistics.median(pair["before"]["metrics"]["median_frame_ms"] for pair in pair_results)
after_median = statistics.median(pair["after"]["metrics"]["median_frame_ms"] for pair in pair_results)
before_max = statistics.median(pair["before"]["metrics"]["max_frame_ms"] for pair in pair_results)
after_max = statistics.median(pair["after"]["metrics"]["max_frame_ms"] for pair in pair_results)
before_list = statistics.median(pair["before"]["list_update_ms"] for pair in pair_results)
after_list = statistics.median(pair["after"]["list_update_ms"] for pair in pair_results)
no_regression = after_median <= before_median and after_max <= before_max
if not no_regression:
    raise SystemExit(f"aggregate scroll regression: median {before_median}->{after_median}; max {before_max}->{after_max}")

summary = {"generated_local": datetime.datetime.now().astimezone().isoformat(),
           "code_before": BASELINE, "code_after": FIXED, "code_after_tree": FIXED_TREE,
           "source_revision_kind": "git-committed archives; no overlay",
           "same_item_count": 1000, "same_sample_count_per_run": 64, "same_displacement_pixels": 630,
           "metric": "CompositionTarget.Rendering callback intervals on isolated virtual desktops; not physical display-present FPS",
           "pairs": pair_results,
           "aggregate": {"independent_pairs": len(pair_results), "each_side_runs": len(pair_results),
                         "before_median_of_pair_medians_ms": before_median, "after_median_of_pair_medians_ms": after_median,
                         "median_percent_change": round(100 * (after_median / before_median - 1), 4),
                         "before_median_of_pair_max_ms": before_max, "after_median_of_pair_max_ms": after_max,
                         "before_median_list_update_ms": before_list, "after_median_list_update_ms": after_list,
                         "max_percent_change": round(100 * (after_max / before_max - 1), 4),
                         "no_regression": no_regression}}
output = EVIDENCE / "desktop/scroll-fix-abba/summary.json"
output.parent.mkdir(parents=True, exist_ok=True)
output.write_text(json.dumps(summary, ensure_ascii=False, indent=2), encoding="utf-8")
print(json.dumps({"path": str(output), "aggregate": summary["aggregate"]}, ensure_ascii=False))
