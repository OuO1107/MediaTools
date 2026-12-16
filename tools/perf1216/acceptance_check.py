import datetime
import hashlib
import json
import pathlib
import statistics
import subprocess

REPO = pathlib.Path(r"D:\muse\MediaTools-debug")
EVIDENCE = REPO / "evidence/mediatools-perf-1216"
CHECKS = []


def read(path):
    return json.loads(path.read_text(encoding="utf-8-sig"))


def check(item, passed, title, evidence, facts, gaps=None):
    CHECKS.append({"item": item, "status": "pass" if passed else "gap", "title": title,
                   "evidence": evidence, "facts": facts, "gaps": gaps or []})


matrix = read(EVIDENCE / "performance-103-summary.json")
rows = matrix["rows"]
ids = [row["id"] for row in rows]
coverage = (EVIDENCE / "performance-coverage.md").read_text(encoding="utf-8-sig")
coverage_section = coverage.split("## 原24项N/A逐项处置", 1)[1].split("## ", 1)[0]
coverage_lines = [line for line in coverage_section.splitlines()
                  if line.startswith("|") and len(line.split("|")) > 4
                  and line.split("|")[1].isdigit() and int(line.split("|")[1]) in
                  [15,16,17,28,32,33,40,41,42,43,53,54,55,59,75,81,82,83,85,86,88,89,96,97]]
na_detail = all(all(cell.strip() for cell in line.split("|")[2:5]) for line in coverage_lines)
before_ui = read(EVIDENCE / "desktop/proofae9/before/fixture/ui.json")
after_ui = read(EVIDENCE / "desktop/proofae9/after/fixture/ui.json")
before_timeline = read(EVIDENCE / "timeline-ae9bd48/baseline-results.json")
after_timeline = read(EVIDENCE / "timeline-ae9bd48/after-results.json")
before_read, after_read = before_timeline["results"]["48_read"], after_timeline["results"]["48_read"]
decrypt = read(EVIDENCE / "encrypted-decrypt-ae9-run2/interleaved/summary.json")
item40 = next(row for row in rows if row["id"] == 40)
item41 = next(row for row in rows if row["id"] == 41)
item52 = next(row for row in rows if row["id"] == 52)
item53 = next(row for row in rows if row["id"] == 53)
def frame_stats(report):
    samples = report["scroll"]
    gaps = [right - left for left, right in zip(samples, samples[1:])]
    return {"list_items": report["scrollListItems"], "sample_count": len(samples),
            "median_frame_ms": round(statistics.median(gaps), 4), "max_frame_ms": round(max(gaps), 4),
            "start_offset": report["scrollStartOffset"],
            "requested_displacement_px": report["scrollRequestedDistance"], "end_offset": report["scrollOffset"]}
scroll_before, scroll_after = before_ui["scroll"], after_ui["scroll"]
scroll_abba = read(EVIDENCE / "desktop/scroll-fix-abba/summary.json")
scroll_aggregate = scroll_abba["aggregate"]
frame_before = {"list_items": 1000, "sample_count_per_run": 64, "independent_pairs": 3,
                "median_frame_ms": scroll_aggregate["before_median_of_pair_medians_ms"],
                "max_frame_ms": scroll_aggregate["before_median_of_pair_max_ms"], "start_offset": 0,
                "requested_displacement_px": 630, "end_offset": 630}
frame_after = {"list_items": 1000, "sample_count_per_run": 64, "independent_pairs": 3,
               "median_frame_ms": scroll_aggregate["after_median_of_pair_medians_ms"],
               "max_frame_ms": scroll_aggregate["after_median_of_pair_max_ms"], "start_offset": 0,
               "requested_displacement_px": 630, "end_offset": 630}
mapping = {
    "ids_1_to_103_once": len(rows) == 103 and sorted(ids) == list(range(1, 104)),
    "24_original_na_rows_have_reason_and_replacement": len(coverage_lines) == 24 and na_detail,
    "40_list_update_layout_matches_three_pairs": item40["before"] == scroll_aggregate["before_median_list_update_ms"]
        and item40["after"] == scroll_aggregate["after_median_list_update_ms"],
    "41_scroll_three_final_commit_pairs_same_count_displacement_and_no_regression": (
        len(scroll_abba["pairs"]) == 3 and scroll_aggregate["no_regression"]
        and all(pair["before"]["source_revision"] == "8ce381a2b5a67579c3074540c91d2ef1877d2257"
                and pair["after"]["source_revision"] == subprocess.check_output(["git", "-C", str(REPO), "rev-parse", "HEAD"], text=True).strip()
                and not pair["before"]["overlay_sha256"] and not pair["after"]["overlay_sha256"]
                and pair["before"]["build_zero_warnings_errors"] and pair["after"]["build_zero_warnings_errors"]
                and pair["before"]["metrics"]["list_items"] == pair["after"]["metrics"]["list_items"] == 1000
                and pair["before"]["metrics"]["sample_count"] == pair["after"]["metrics"]["sample_count"] == 64
                and pair["before"]["metrics"]["start_offset"] == pair["after"]["metrics"]["start_offset"] == 0
                and pair["before"]["metrics"]["requested_displacement_px"] == pair["after"]["metrics"]["requested_displacement_px"] == 630
                and pair["before"]["metrics"]["end_offset"] == pair["after"]["metrics"]["end_offset"] == 630
                for pair in scroll_abba["pairs"])
        and item41["before"] == frame_before and item41["after"] == frame_after),
    "52_reader_memory_fields_match": (item52["before"]["managed_delta_bytes"] == before_read["managed_after"] - before_read["managed_before"]
                                      and item52["after"]["managed_delta_bytes"] == after_read["managed_after"] - after_read["managed_before"]
                                      and item52["before"]["working_set_delta_bytes"] == before_read["working_set_after"] - before_read["working_set_before"]
                                      and item52["after"]["working_set_delta_bytes"] == after_read["working_set_after"] - after_read["working_set_before"]),
    "53_interleaved_raw_medians_match": (item53["before"] == decrypt["paired_medians_ms"]["before"]
                                         and item53["after"] == decrypt["paired_medians_ms"]["after"]
                                         and "A-B-B-A-A-B" in decrypt["protocol"]),
}
check(1, all(mapping.values()), "矩阵编号及40/41/52/53字段映射",
      ["performance-103-summary.json", "performance-coverage.md", "desktop/proofae9/*/fixture/ui.json",
          "desktop/scroll-fix-abba/summary.json", "desktop/scrollFinalCommit{A,B,C}/before,after/fixture/scroll.json",
       "timeline-ae9bd48/{baseline,after}-results.json", "encrypted-decrypt-ae9-run2/interleaved/summary.json"], mapping)

scroll_builds = [{"pair": pair["pair"],
                  "before_revision": pair["before"]["source_revision"], "after_revision": pair["after"]["source_revision"],
                  "before_tree": pair["before"]["source_tree"], "after_tree": pair["after"]["source_tree"],
                  "before_dll_sha256": pair["before"]["runtime_dll_sha256"], "after_dll_sha256": pair["after"]["runtime_dll_sha256"],
                  "build_zero_warnings_errors": pair["before"]["build_zero_warnings_errors"] and pair["after"]["build_zero_warnings_errors"],
                  "same_1000_items_64_ticks_0_to_630px": pair["before"]["metrics"]["list_items"] == pair["after"]["metrics"]["list_items"] == 1000
                      and pair["before"]["metrics"]["sample_count"] == pair["after"]["metrics"]["sample_count"] == 64
                      and pair["before"]["metrics"]["start_offset"] == pair["after"]["metrics"]["start_offset"] == 0
                      and pair["before"]["metrics"]["requested_displacement_px"] == pair["after"]["metrics"]["requested_displacement_px"] == 630
                      and pair["before"]["metrics"]["end_offset"] == pair["after"]["metrics"]["end_offset"] == 630}
                 for pair in scroll_abba["pairs"]]
scroll_ok = len(scroll_builds) == 3 and scroll_aggregate["no_regression"]
scroll_ok = scroll_ok and all(row["before_revision"] == "8ce381a2b5a67579c3074540c91d2ef1877d2257"
                              and row["after_revision"] == "35e9d3ec827704092be2b9014022afb7ad02a216"
                              and row["before_dll_sha256"] and row["after_dll_sha256"]
                              and row["build_zero_warnings_errors"] and row["same_1000_items_64_ticks_0_to_630px"]
                              for row in scroll_builds)
check(7, scroll_ok, "滚动探针等样本数及等位移三组独立配对", "desktop/scroll-fix-abba/summary.json", scroll_builds)

abba = read(EVIDENCE / "real-media-abba/run-20261216-151438/run-manifest.json")
abba_builds_ok = all(item["bench_dll_sha256"] and item["commit"] ==
                     ("8ce381a2b5a67579c3074540c91d2ef1877d2257" if key == "8ce381a" else "35e9d3ec827704092be2b9014022afb7ad02a216")
                     for key, item in abba["side_builds"].items())
abba_run_ok = len(abba["runs"]) == 48 and abba["staged_sources_unchanged"] and abba_builds_ok
abba_run_ok = abba_run_ok and all(row["runner_result"]["source_revision"] == abba["side_builds"][row["side"]]["commit"]
                                   and row["runner_result"]["runner_sha256"] == abba["scorer_sha256"]
                                   and row["system_load_sample_count"] > 0 and row["system_load_error_count"] == 0
                                   and row["operation_result"].get("sha_match") is True for row in abba["runs"])
cohort_sources = {name: {item["name"]: item["sha256"] for item in cohort["files"]}
                  for name, cohort in read(EVIDENCE / "real-media-abba/workload-selection.json")["cohorts"].items()}
cohort_counts = {name: len(source_map) for name, source_map in cohort_sources.items()}
cohort_unique_hashes = {name: len(set(source_map.values())) for name, source_map in cohort_sources.items()}
abba_input_ok = cohort_counts == {"mixed-A": 13, "mixed-B": 13, "photos-A": 9, "photos-B": 9} and cohort_unique_hashes == cohort_counts
abba_input_ok = abba_input_ok and abba["baseline_commit"] == "8ce381a2b5a67579c3074540c91d2ef1877d2257" and abba["code_under_test_commit"] == "35e9d3ec827704092be2b9014022afb7ad02a216"
abba_ok = abba_run_ok and abba_input_ok and abba["scorer_commit"] == "35e9d3ec827704092be2b9014022afb7ad02a216"
void_manifest = (EVIDENCE / "real-media-abba/run-20261216-141926/VOID.txt").read_text(encoding="utf-8-sig")
check(8, abba_ok and "作废" in void_manifest, "真实不同文件48轮ABBA/哈希/磁盘CPU遥测", "real-media-abba/run-20261216-151438/run-manifest.json; run-20261216-141926/VOID.txt",
      {"run_count": len(abba["runs"]), "summary": abba["summary"],
       "cohort_counts": cohort_counts, "cohort_unique_hashes": cohort_unique_hashes,
       "sample_count": sum(row["system_load_sample_count"] for row in abba["runs"]),
       "sample_errors": sum(row["system_load_error_count"] for row in abba["runs"]),
       "disk_instance_scope": "D: shares the sampled physical disk instance 2 D: E:",
       "staged_sources_unchanged": abba["staged_sources_unchanged"]})

final_proof = read(EVIDENCE / "repair-final/final-proof.json")
final_move = final_proof["benchmarks"]["same-volume-direction-move"]
move_manifest = read(REPO / final_move["manifest_path"])
move_rows = move_manifest["runs"]
sort_fix_counts = {f"{row['cohort']}/{side}": row["by_revision"][side]["runs"]
                   for row in final_move["summary"] for side in ("8ce381a", final_move["benchmark_side"])}
sort_fix_medians = {row["cohort"]: {"8ce381a": row["by_revision"]["8ce381a"]["elapsed_ms_median"],
                                   "final": row["by_revision"][final_move["benchmark_side"]]["elapsed_ms_median"]}
                    for row in final_move["summary"]}
sort_fix_runs_ok = (len(move_rows) == 32 and all(run["operation_result"]["sha_match"] is True
                    and run["system_load_error_count"] == 0 and run["disk_settle"]["quiet"]
                    for run in move_rows))
sort_fix_medians_no_regression = all(value["final"] <= value["8ce381a"] for value in sort_fix_medians.values())
sort_fix_ok = (final_proof["commit"] == final_proof["benchmark_commit"]
               and move_manifest["code_under_test_commit"] == final_proof["commit"]
               and not move_manifest["optimized_overlay_sha256"]
               and all(final_move["valid_abba_blocks"].get(row["cohort"], []).__len__() >= 2
                       for row in final_move["summary"])
               and sort_fix_runs_ok and sort_fix_medians_no_regression)
check(9, sort_fix_ok, "最终提交同卷整理真实样本ABBA不回退", final_move["manifest_path"],
      {"final_commit": final_proof["commit"], "runs": len(move_rows), "valid_abba_blocks": final_move["valid_abba_blocks"],
       "samples_per_cohort_side": sort_fix_counts, "medians_ms": sort_fix_medians,
       "median_delta_percent": {group: round(100 * (values["final"] / values["8ce381a"] - 1), 3)
                                for group, values in sort_fix_medians.items()},
       "outputs_sha_match": all(run["operation_result"]["sha_match"] for run in move_rows),
       "final_commit_no_overlay": not move_manifest["optimized_overlay_sha256"]})

final_suffix = final_proof["benchmarks"]["suffix-sort"]
suffix_manifest = read(REPO / final_suffix["manifest_path"])
suffix_summary = next(row for row in final_suffix["summary"] if row["cohort"] == "mixed-A")
suffix_before = suffix_summary["by_revision"]["8ce381a"]["elapsed_ms_median"]
suffix_after = suffix_summary["by_revision"][final_suffix["benchmark_side"]]["elapsed_ms_median"]
suffix_negative_disclosed = final_proof["commit"] == final_proof["benchmark_commit"] \
    and suffix_manifest["code_under_test_commit"] == final_proof["commit"] \
    and suffix_after > suffix_before \
    and any(token in coverage for token in ("最终代码性能回退", "仍有负结果", "未解决回退")) \
    and not suffix_manifest["optimized_overlay_sha256"]
check(11, suffix_negative_disclosed, "最终提交后缀整理负结果ABBA未静默判通过", final_suffix["manifest_path"],
      {"commit": final_proof["commit"], "mixed_A_baseline_median_ms": suffix_before,
       "mixed_A_final_median_ms": suffix_after, "still_regresses": suffix_after > suffix_before,
       "negative_result_explicitly_disclosed": suffix_negative_disclosed})

unmeasured = [row for row in rows if row["kind"] == "未测"]
na_rows = [row for row in rows if "N/A" in str(row["before"]) or "N/A" in str(row["after"])]
check(2, len(coverage_lines) == 24 and na_detail,
      "原始复核点的N/A逐项说明",
      "performance-coverage.md §原24项N/A逐项处置",
      {"original_na_count": len(coverage_lines), "current_unmeasured_count": len(unmeasured),
       "current_rows_with_na": [row["id"] for row in na_rows], "all_reasons_and_alternatives_present": na_detail})

expected_versions = {
    "before": ("8ce381a2b5a67579c3074540c91d2ef1877d2257", "0b8ea94c3ce2d8e9c56221c613a057a9d6bc5f6d"),
    "after": ("ae9bd484f807dce260ee8263bfad45d9fe5fd661", "7bdecd086325a0e610be3744a04be3844e169912"),
}
versions = []
for side, (commit, tree) in expected_versions.items():
    folder = EVIDENCE / "desktop/proofae9" / side
    manifest = read(folder / "sources.json")
    runtime = read(folder / "fixture/ui.json")
    DLL = folder / "winui/src/MediaTools.WinUI/bin/x64/Release/net10.0-windows10.0.26100.0/win-x64/MediaTools.WinUI.dll"
    mismatches = []
    instrumented_probe_files = {"winui\\src\\MediaTools.WinUI\\MainWindow.xaml.cs",
                                "winui\\src\\MediaTools.WinUI\\MainWindow.Visuals.cs"}
    probe_instrumentation = []
    for relative, digest in manifest["source_files"].items():
        raw_source = (folder / relative).read_bytes()
        manifest_sha_ok = hashlib.sha256(raw_source).hexdigest() == digest
        local = raw_source.replace(b"\r\n", b"\n")
        if relative.endswith("MainWindow.xaml.cs"):
            local = local.replace(b"        RunDesktopProbe();\n", b"")
        elif relative.endswith("MainWindow.Visuals.cs"):
            local = local.replace(b"        MainWindow.WireCalls++;\n", b"")
        normalized_source_sha_ok = hashlib.sha256(local).hexdigest() == digest
        expected_instrumentation_file = relative in instrumented_probe_files
        git_file = subprocess.check_output(["git", "-C", str(REPO), "show",
                                           f"{commit}:{relative.replace(chr(92), chr(47))}"])
        if local != git_file:
            mismatches.append(relative + ":source")
        if not manifest_sha_ok and not (expected_instrumentation_file and local == git_file):
            mismatches.append(relative + ":manifest")
        if expected_instrumentation_file:
            probe_instrumentation.append({"file": relative, "instrumentation_removed_matches_git_commit": local == git_file,
                                          "test_probe_present": raw_source != local,
                                          "manifest_hash_scope": "source archive before DesktopProbe instrumentation"})
    build_log = (folder / "build.log").read_text(encoding="utf-8-sig", errors="replace")
    screenshots = {name: (folder / "fixture" / f"{name}.png").is_file()
                   for name in ["home", "ingest", "sorter", "timeline", "lut", "watermark", "bosskey", "settings"]}
    versions.append({"side": side, "commit_marker": (folder / "commit.txt").read_text().strip(),
                     "expected_commit": commit, "tree": manifest["tree"], "expected_tree": tree,
                     "source_files": len(manifest["source_files"]), "source_hash_mismatches": mismatches,
                     "test_probe_instrumentation_removed_matches_source_archive": probe_instrumentation,
                     "probe_sha_matches": hashlib.sha256((folder / "winui/src/MediaTools.WinUI/DesktopProbe.cs").read_bytes()).hexdigest() == manifest["desktop_probe_sha256"],
                     "DLL_sha_matches_runtime_report": hashlib.sha256(DLL.read_bytes()).hexdigest() == runtime["dll"],
                     "runtime_source_revision": runtime["source_revision"], "runtime_source_tree": runtime["source_tree"],
                     "ui_transitions": len(runtime["transitions"]), "empty_render_transitions": sum(not entry["render"] for entry in runtime["transitions"]),
                     "build_zero_warnings_errors": "0 个警告" in build_log and "0 个错误" in build_log,
                     "screenshot_count": sum(screenshots.values()), "screenshots": screenshots})
version_ok = all(item["commit_marker"] == item["expected_commit"] and item["tree"] == item["expected_tree"]
                 and item["runtime_source_revision"] == item["expected_commit"] and item["runtime_source_tree"] == item["expected_tree"]
                 and not item["source_hash_mismatches"] and item["probe_sha_matches"] and item["DLL_sha_matches_runtime_report"]
                 and item["ui_transitions"] == 70 and item["empty_render_transitions"] == 0
                 and item["build_zero_warnings_errors"] and item["screenshot_count"] == 8 for item in versions)
check(3, version_ok, "固定版本与源码/探针/二进制/运行报告/截图完整链",
      "desktop/proofae9/{before,after}/{commit.txt,sources.json,build.log,fixture}", versions)

paired_dir = EVIDENCE / "watermark-real-paired-ae9"
paired = read(paired_dir / "summary.json")
comparisons = read(paired_dir / "per-source-output-comparison.json")
source_manifest = read(paired_dir / "source-manifest.json")
source_items = source_manifest if isinstance(source_manifest, list) else source_manifest.get("files", source_manifest.get("items", []))
source_hashes = {item["name"]: item["sha256"].upper() for item in source_items}
comparison_rows = []
for row in comparisons:
    before_hash = row.get("baseline_output_sha256", row.get("before_output_sha256"))
    after_hash = row.get("output_sha256", row.get("after_output_sha256"))
    source_name = row["source_name"]
    comparison_rows.append({"side": row["side"], "repeat": row["repetition"], "source": source_name,
                            "source_hash_matches_manifest": source_hashes.get(source_name) == row["source_sha256"].upper(),
                            "has_before_after_hash": bool(before_hash and after_hash),
                            "before_equals_after": bool(before_hash and after_hash and before_hash.upper() == after_hash.upper()),
                            "tool_match_flag": row["matches"]})
paired_hash_ok = len(comparisons) == 150 and all(row["source_hash_matches_manifest"] and row["has_before_after_hash"]
                                                  and row["before_equals_after"] and row["tool_match_flag"] for row in comparison_rows)
real_summary = read(EVIDENCE / "watermark-real-samples-ae9bd48/summary.json")
raw = read(EVIDENCE / "watermark-real-samples-ae9bd48/raw-results.json")
real_source_hashes = {item["name"]: item["sha256"].upper() for item in real_summary["real_samples"]["files"]}
single_revision_runs = []
for degree in ("1", "2"):
    for run in raw["real_windows_web"][degree]["measurements"]:
        if run["scenario"] != "G70_export_100_jpeg":
            continue
        mapping = {item["source_name"]: item for item in run["output_manifest"]}
        single_revision_runs.append({"degree": int(degree), "repeat": run["repetition"], "source_count": run["output_count"],
                                     "source_hashes_match": set(mapping) == set(real_source_hashes) and all(mapping[name]["source_sha256"].upper() == real_source_hashes[name] for name in real_source_hashes),
                                     "unique_output_hashes": len({item["output_sha256"].upper() for item in mapping.values()})})
single_real_ok = real_summary["real_samples"]["count"] == 25 and real_summary["real_samples"]["unique_hashes"] == 25 and len(single_revision_runs) == 6 and all(item["source_count"] == 25 and item["source_hashes_match"] and item["unique_output_hashes"] == 25 for item in single_revision_runs)
check(4, paired_hash_ok and single_real_ok and paired["all_output_comparisons_match"], "逐来源名输入哈希/前后输出哈希",
      "watermark-real-paired-ae9/{source-manifest.json,per-source-output-comparison.json,summary.json}; watermark-real-samples-ae9bd48/raw-results.json",
      {"before_commit": paired["code_before"], "after_commit": paired["code_after"], "sources": len(source_hashes),
       "pair_comparisons": len(comparisons), "every_pair_source_before_after_hash_matches": paired_hash_ok,
       "real_windows_unique_inputs": real_summary["real_samples"]["unique_hashes"], "single_revision_runs": single_revision_runs,
       "scope": "real Windows Web photos are 25 images from 12 resolutions; AE9 serial/parallel comparison is not a code-version comparison"})

obsolete = read(EVIDENCE / "obsolete/failed-runs/manifest.json")
obsolete_rows = []
for item in obsolete["items"]:
    path = EVIDENCE / item["file"]
    digest = hashlib.sha256(path.read_bytes()).hexdigest() if path.is_file() else None
    obsolete_rows.append({"file": item["file"], "exists": path.is_file(), "hash_matches_manifest": digest == item["sha256"],
                          "explicitly_marked_obsolete": any(token in item["status"] for token in ("作废", "历史失败", "失败"))})
manifest_names = {item["file"].split("/")[-1] for item in obsolete["items"]}
unindexed = []
for path in EVIDENCE.iterdir():
    if path.is_file() and path.suffix.lower() in (".log", ".txt") and path.name not in manifest_names:
        text = path.read_text(encoding="utf-8", errors="replace").lower()
        tokens = [token for token in ("msb3027", "unhandled exception", "build failed", "生成失败") if token in text]
        if tokens:
            unindexed.append({"file": path.name, "failure_tokens": tokens})
coverage_text = (EVIDENCE / "performance-coverage.md").read_text(encoding="utf-8-sig")
old_refs = ["performance-matrix.md", "ingest/summary.json", "timeline/summary.json", "watermark/summary.json", "desktop/pair6", "desktop/run1"]
old_evidence_labeled_obsolete = all(reference in coverage_text for reference in old_refs)
obsolete_ok = all(row["exists"] and row["hash_matches_manifest"] and row["explicitly_marked_obsolete"] for row in obsolete_rows) and not unindexed and old_evidence_labeled_obsolete
check(5, obsolete_ok, "失败日志哈希/作废标记与旧版结论隔离", "obsolete/failed-runs/{manifest.json,*.log}; performance-coverage.md §已作废旧证据参考",
      {"obsolete_file_count": len(obsolete_rows), "manifest_checks": obsolete_rows, "unindexed_root_failure_logs": unindexed,
       "old_worktree_and_duplicate_input_reports_marked_obsolete": old_evidence_labeled_obsolete})

remote_ref = subprocess.check_output(["git", "-C", str(REPO), "show-ref", "refs/remotes/origin/feat/main-1216"], text=True).split()[0]
local_head = subprocess.check_output(["git", "-C", str(REPO), "rev-parse", "HEAD"], text=True).strip()
requested = "ae9bd484f807dce260ee8263bfad45d9fe5fd661"
previous_remote = "eb90a2eb5cd3935c02f4c26e3c4f0e90a73bc3ff"
merge_commit = "35e9d3ec827704092be2b9014022afb7ad02a216"
merge_base = subprocess.check_output(["git", "-C", str(REPO), "merge-base", previous_remote, requested], text=True).strip()
proof_path = EVIDENCE / "repair-final/final-proof.json"
final_proof = read(proof_path)
current_commit = subprocess.check_output(["git", "-C", str(REPO), "rev-parse", "HEAD"], text=True).strip()
push_record_path = REPO / final_proof["push"]["record"]
push_record = read(push_record_path)
final_in_remote = subprocess.run(["git", "-C", str(REPO), "merge-base", "--is-ancestor", current_commit, remote_ref]).returncode == 0
kept_requested = subprocess.run(["git", "-C", str(REPO), "merge-base", "--is-ancestor", requested, current_commit]).returncode == 0
kept_previous = subprocess.run(["git", "-C", str(REPO), "merge-base", "--is-ancestor", previous_remote, current_commit]).returncode == 0
kept_merge = subprocess.run(["git", "-C", str(REPO), "merge-base", "--is-ancestor", merge_commit, current_commit]).returncode == 0
merge_ok = current_commit == remote_ref and final_in_remote and kept_requested and kept_previous and kept_merge \
    and push_record["commit"] == current_commit and push_record["pushed"] and push_record["force_used"] is False
check(6, merge_ok, "最终修复提交普通推送并保留既有历史", "repair-final/push/*.json; git merge-base",
      {"final_commit": current_commit, "origin_feat_main_1216": remote_ref,
       "requested_ae9bd48_preserved": kept_requested, "previous_eb90a2e_preserved": kept_previous,
       "35e9d3e_merge_preserved": kept_merge, "force_used": push_record["force_used"],
       "push_record": str(push_record_path.relative_to(REPO)), "merge_base_previous_remote_vs_request": merge_base})
final_commit_ok = final_proof["commit"] == final_proof["benchmark_commit"] == final_proof["regression_commit"] == current_commit
final_tree = subprocess.check_output(["git", "-C", str(REPO), "rev-parse", f"{current_commit}^{{tree}}"], text=True).strip()
final_tree_ok = final_proof["tree"] == final_proof.get("tree", "") == final_tree
proof_tests_ok = (final_proof["regression_tests"]["StudioOverhaulSelfTest"]["check_count"] == 95
                  and final_proof["regression_tests"]["SorterPageSupportSelfTest"]["check_count"] == 50
                  and final_proof["regression_tests"]["StudioShellSelfTest"]["check_count"] == 98)
for test in final_proof["regression_tests"].values():
    log_path = REPO / test["log"]
    proof_tests_ok = proof_tests_ok and test["passed"] and log_path.is_file() \
        and hashlib.sha256(log_path.read_bytes()).hexdigest().upper() == test["log_sha256"].upper()
proof_build_ok = final_proof["build"]["zero_warnings_errors"] \
    and hashlib.sha256((REPO / final_proof["build"]["log"]).read_bytes()).hexdigest().upper() == final_proof["build"]["log_sha256"].upper()
proof_bench_ok = all(bench["final_commit"] == current_commit and bench["baseline_commit"] == "8ce381a2b5a67579c3074540c91d2ef1877d2257"
                     and hashlib.sha256((REPO / bench["manifest_path"]).read_bytes()).hexdigest().upper() == bench["manifest_sha256"].upper()
                     for bench in final_proof["benchmarks"].values())
check(10, final_commit_ok and final_tree_ok and proof_tests_ok and proof_build_ok and proof_bench_ok,
      "最终提交/tree/构建日志/95-50-98回归日志/ABBA证据绑定一致", "repair-final/final-proof.json",
      {"commit": final_proof["commit"], "tree": final_proof["tree"],
       "benchmark_commit": final_proof["benchmark_commit"], "regression_commit": final_proof["regression_commit"],
       "current_commit": current_commit, "final_tests": final_proof["regression_tests"],
       "build": final_proof["build"],
       "benchmarks": {name: {"manifest": report["manifest_path"], "manifest_sha256": report["manifest_sha256"],
                              "runs": report["runs"], "valid_blocks": report["valid_abba_blocks"],
                              "excluded_blocks": report["excluded_abba_blocks"]}
                      for name, report in final_proof["benchmarks"].items()}})

suffix_proof = final_proof["benchmarks"]["suffix-sort"]
suffix_row = next(row for row in rows if row["id"] == 37)
suffix_mix_a = next(row for row in suffix_proof["summary"] if row["cohort"] == "mixed-A")
suffix_before = suffix_mix_a["by_revision"]["8ce381a"]["elapsed_ms_median"]
suffix_after = suffix_mix_a["by_revision"][suffix_proof["benchmark_side"]]["elapsed_ms_median"]
suffix_is_negative = suffix_after > suffix_before
suffix_wording_ok = ((suffix_is_negative and suffix_proof["mixed_A_final_verdict"] == "unresolved_performance_regression"
                      and "mixed-B不得抵销" in suffix_row["reason"])
                     or (not suffix_is_negative and suffix_proof["mixed_A_final_verdict"] == "no_regression_in_measured_sample"))
suffix_check = suffix_row["before"]["elapsed_ms_median"] == suffix_before \
    and suffix_row["after"]["elapsed_ms_median"] == suffix_after \
    and suffix_proof["final_commit"] == final_proof["commit"] \
    and suffix_proof["mixed_A_negative_result_disclosed"] == suffix_is_negative and suffix_wording_ok
check(11, suffix_check, "最终提交mixed-A后缀整理ABBA负结果如实裁决", suffix_proof["manifest_path"],
      {"final_commit": final_proof["commit"], "before_median_ms": suffix_before, "final_median_ms": suffix_after,
       "change_percent": suffix_proof["mixed_A_elapsed_change_percent"],
       "verdict": suffix_proof["mixed_A_final_verdict"], "negative_reported": suffix_proof["mixed_A_negative_result_disclosed"],
       "matrix_values_match_raw": suffix_check})

result = {"generated_at": datetime.datetime.now().astimezone().isoformat(),
          "scope": "read-only verification of the requested evidence corrections and final commit",
          "conclusion": "补证据各项核验通过" if all(item["status"] == "pass" for item in CHECKS) else "存在证据缺口；不得视为全项确认",
          "checks": CHECKS}
output = EVIDENCE / "review-ae9bd48/acceptance-check.json"
output.write_text(json.dumps(result, ensure_ascii=False, indent=2), encoding="utf-8")
print(json.dumps({"path": str(output), "conclusion": result["conclusion"],
                  "checks": {item["item"]: item["status"] for item in CHECKS}}, ensure_ascii=False))
