import argparse
import datetime
import hashlib
import json
import pathlib
import subprocess

REPO = pathlib.Path(r"D:\muse\MediaTools-debug")
EVIDENCE = REPO / "evidence/mediatools-perf-1216"
ROOT = EVIDENCE / "repair-final"


def read(path):
    return json.loads(path.read_text(encoding="utf-8-sig"))


def sha(path):
    return hashlib.sha256(path.read_bytes()).hexdigest().upper()


def git(*args):
    return subprocess.check_output(["git", *args], cwd=REPO, text=True).strip()


def main():
    parser = argparse.ArgumentParser()
    parser.add_argument("--build-log", required=True)
    parser.add_argument("--overhaul-log", required=True)
    parser.add_argument("--shell-log", required=True)
    parser.add_argument("--move-manifest", required=True)
    parser.add_argument("--suffix-manifest", required=True)
    args = parser.parse_args()

    commit = git("rev-parse", "HEAD")
    tree = git("rev-parse", "HEAD^{tree}")
    expected_remote = git("rev-parse", "refs/remotes/origin/feat/main-1216")
    if commit != expected_remote:
        raise SystemExit(f"final HEAD must be pushed to origin/feat/main-1216 before proof; local={commit} remote-tracking={expected_remote}")
    if git("status", "--porcelain", "--", "winui/src", "winui/tests", "winui/Directory.Build.props",
           "winui/src/MediaTools.WinUI/app.manifest", "tools/perf1216/build_version.py", "tools/perf1216/BUILD_VERSION.md").strip():
        raise SystemExit("product/test/version policy source tree is dirty; final evidence cannot bind to HEAD")

    build_log = REPO / args.build_log
    overhaul_log = REPO / args.overhaul_log
    shell_log = REPO / args.shell_log
    build_text = build_log.read_text(encoding="utf-8-sig", errors="replace")
    overhaul_text = overhaul_log.read_text(encoding="utf-8-sig", errors="replace")
    shell_text = shell_log.read_text(encoding="utf-8-sig", errors="replace")
    regression_summary_path = EVIDENCE / "regressions" / commit / "regression-summary.json"
    regression_summary = read(regression_summary_path)
    if regression_summary["commit"] != commit or regression_summary["tree"] != tree:
        raise SystemExit("regression summary is not tied to final commit/tree")
    if not regression_summary.get("version_builds") or regression_summary["version_builds"][-1]["label"] != "final commit MediaTools WinUI Release":
        raise SystemExit("versioned final app build record missing")
    if "0 个警告" not in build_text or "0 个错误" not in build_text:
        raise SystemExit("final commit product Release build is not clean")
    if "全部通过：95 项" not in overhaul_text:
        raise SystemExit("final commit StudioOverhaulSelfTest did not report 95 passes")
    if "PASS_SORTER_PAGE_SUPPORT checks=50" not in shell_text:
        raise SystemExit("final commit SorterPageSupportSelfTest did not report 50 passes")
    if "PASS_STUDIO_SHELL checks=98" not in shell_text:
        raise SystemExit("final commit StudioShellSelfTest did not report 98 passes")

    app_version = regression_summary["app_version"]
    assembly_info = REPO / regression_summary["build"]["assembly_info"]
    generated_assembly = assembly_info.read_text(encoding="utf-8-sig")
    if sha(assembly_info).upper() != regression_summary["build"]["assembly_info_sha256"].upper() \
            or f'AssemblyInformationalVersionAttribute("{app_version}+' not in generated_assembly:
        raise SystemExit("generated assembly version does not match the final versioned build")
    tests = {
        "StudioOverhaulSelfTest": {"check_count": 95, "passed": True, "log": args.overhaul_log, "log_sha256": sha(overhaul_log)},
        "SorterPageSupportSelfTest": {"check_count": 50, "passed": True, "log": args.shell_log, "log_sha256": sha(shell_log)},
        "StudioShellSelfTest": {"check_count": 98, "passed": True, "log": args.shell_log, "log_sha256": sha(shell_log)},
    }

    benchmarks = {}
    for name, relative in [("same-volume-direction-move", args.move_manifest), ("suffix-sort", args.suffix_manifest)]:
        manifest_path = REPO / relative
        report = read(manifest_path)
        if report["scorer_commit"] != commit or report["code_under_test_commit"] != commit:
            raise SystemExit(f"{name} benchmark commit mismatch")
        if report["comparison_type"] != "8ce381a_vs_final_commit" or report["optimized_overlay_sha256"]:
            raise SystemExit(f"{name} benchmark is not a no-overlay final-commit comparison")
        if not report["staged_sources_unchanged"]:
            raise SystemExit(f"{name} source staging changed during benchmark")
        expected_operation = name
        if any(run["scenario"] != expected_operation for run in report["runs"]):
            raise SystemExit(f"{name} run manifest has a different scenario")
        if any(run["runner_result"]["source_revision"] != commit or run["runner_result"]["runner_sha256"] != report["scorer_sha256"]
               for run in report["runs"]):
            raise SystemExit(f"{name} scorer/run revision fingerprint mismatch")
        if any(run["operation_result"].get("sha_match") is not True for run in report["runs"]):
            raise SystemExit(f"{name} file output hashes did not all match")
        if any(run["system_load_error_count"] or not run["disk_settle"]["quiet"] for run in report["runs"]):
            raise SystemExit(f"{name} load/settle sampling incomplete")
        invalid = []
        for summary in report["summary"]:
            if len(summary["valid_abba_blocks"]) < 2:
                raise SystemExit(f"{name}/{summary['cohort']} has fewer than two valid paired blocks")
            if set(summary["by_revision"]) != {"8ce381a", report["benchmark_side"]}:
                raise SystemExit(f"{name}/{summary['cohort']} side labels mismatch")
            if summary["excluded_abba_blocks"]:
                invalid.append({"cohort": summary["cohort"], "blocks": summary["excluded_abba_blocks"]})
        if name == "same-volume-direction-move":
            cohort_counts = {row["cohort"]: row["by_revision"] for row in report["summary"]}
            if set(cohort_counts) != {"photos-A", "photos-B"}:
                raise SystemExit("same-volume benchmark must include A and B real photo cohorts")
            for cohort, values in cohort_counts.items():
                baseline = values["8ce381a"]["elapsed_ms_median"]
                fixed = values[report["benchmark_side"]]["elapsed_ms_median"]
                if fixed > baseline:
                    raise SystemExit(f"same-volume median regressed for {cohort}: {baseline} -> {fixed} ms")
        benchmarks[name] = {
            "manifest_path": relative,
            "manifest_sha256": sha(manifest_path),
            "baseline_commit": report["baseline_commit"],
            "final_commit": report["code_under_test_commit"],
            "baseline_tree": report["side_builds"]["8ce381a"]["tree"],
            "final_tree": report["side_builds"][report["benchmark_side"]]["tree"],
            "scorer_sha256": report["scorer_sha256"],
            "project_sha256": report["project_sha256"],
            "runner_sha256": report["runner_sha256"],
            "benchmark_side": report["benchmark_side"],
            "runs": len(report["runs"]),
            "valid_abba_blocks": {row["cohort"]: row["valid_abba_blocks"] for row in report["summary"]},
            "excluded_abba_blocks": invalid,
            "summary": report["summary"],
        }

    suffix_summary = next(row for row in benchmarks["suffix-sort"]["summary"] if row["cohort"] == "mixed-A")
    suffix_before = suffix_summary["by_revision"]["8ce381a"]["elapsed_ms_median"]
    suffix_after = suffix_summary["by_revision"][benchmarks["suffix-sort"]["benchmark_side"]]["elapsed_ms_median"]
    suffix_regressed = suffix_after > suffix_before
    benchmarks["suffix-sort"]["mixed_A_final_verdict"] = "unresolved_performance_regression" if suffix_regressed else "no_regression_in_measured_sample"
    benchmarks["suffix-sort"]["mixed_A_elapsed_change_percent"] = round(100 * (suffix_after / suffix_before - 1), 3)
    benchmarks["suffix-sort"]["mixed_A_negative_result_disclosed"] = suffix_regressed

    push_record_path = ROOT / "push" / (commit + ".json")
    if not push_record_path.is_file():
        raise SystemExit("normal push record missing; refusing to write a final proof")
    push = json.loads(push_record_path.read_text(encoding="utf-8-sig"))
    if push["commit"] != commit or not push["pushed"] or push["force_used"]:
        raise SystemExit("normal push proof does not match final HEAD")
    scroll_path = EVIDENCE / "desktop/scroll-fix-abba/summary.json"
    scroll = json.loads(scroll_path.read_text(encoding="utf-8-sig"))
    if scroll["code_after"] != commit or len(scroll["pairs"]) != 3 or not scroll["aggregate"]["no_regression"]:
        raise SystemExit("final-commit scroll ABBA evidence missing, stale or regressing")
    if any(pair["after"]["source_revision"] != commit or pair["after"]["overlay_sha256"] for pair in scroll["pairs"]):
        raise SystemExit("scroll runs must execute final committed source directly, no overlay")
    proof = {
        "generated_local": datetime.datetime.now().astimezone().isoformat(),
        "commit": commit,
        "tree": tree,
        "branch": git("branch", "--show-current"),
        "origin_feat_main_1216_tracking": expected_remote,
        "push": {"record": str(push_record_path.relative_to(REPO)), "pushed": push["pushed"],
                 "force_used": push["force_used"], "command": "git push origin HEAD:refs/heads/feat/main-1216",
                 "origin_tip_after": push["origin_tip_after"]},
        "benchmark_commit": commit,
        "regression_commit": commit,
        "benchmark_side": "final-" + commit[:12],
        "app_version": app_version,
        "version_build_records": regression_summary["version_builds"],
        "build": {"command": "versioned tools/perf1216/build_version.py wrapper for every project build",
                  "zero_warnings_errors": True, "log": args.build_log, "log_sha256": sha(build_log),
                  "version": regression_summary["build"]["app_version"],
                  "assembly_info": regression_summary["build"]["assembly_info"],
                  "assembly_info_sha256": regression_summary["build"]["assembly_info_sha256"],
                  "manifest_version": regression_summary["build"]["manifest_version"]},
        "regression_tests": tests,
        "benchmarks": benchmarks,
        "scroll": {"summary_path": str(scroll_path.relative_to(REPO)), "summary_sha256": sha(scroll_path),
                   "pairs": len(scroll["pairs"]), "aggregate": scroll["aggregate"],
                   "no_overlay": True},
    }
    ROOT.mkdir(parents=True, exist_ok=True)
    output = ROOT / "final-proof.json"
    output.write_text(json.dumps(proof, ensure_ascii=False, indent=2), encoding="utf-8")
    repair_summary = ROOT / "repair-summary.md"
    move_a = benchmarks["same-volume-direction-move"]["summary"]
    move_photos = {row["cohort"]: row["by_revision"] for row in move_a}
    suffix_a = next(row["by_revision"] for row in benchmarks["suffix-sort"]["summary"] if row["cohort"] == "mixed-A")
    suffix_before = suffix_a["8ce381a"]["elapsed_ms_median"]
    suffix_final = suffix_a[benchmarks["suffix-sort"]["benchmark_side"]]["elapsed_ms_median"]
    suffix_change = 100 * (suffix_final / suffix_before - 1)
    scroll_change = scroll["aggregate"]["median_percent_change"]
    repair_summary.write_text(
        "# 最终提交回退修复复核\n\n"
        f"- 最终提交：`{commit}`；tree：`{tree}`；应用版本 `v{app_version}`；已普通推送到 `origin/feat/main-1216`，未强推。\n"
        f"- 同卷快速方向整理真实JPG：A 8次/侧，中位 `{move_photos['photos-A']['8ce381a']['elapsed_ms_median']:.3f}→{move_photos['photos-A'][benchmarks['same-volume-direction-move']['benchmark_side']]['elapsed_ms_median']:.3f}ms`；B 10次/侧，中位 `{move_photos['photos-B']['8ce381a']['elapsed_ms_median']:.3f}→{move_photos['photos-B'][benchmarks['same-volume-direction-move']['benchmark_side']]['elapsed_ms_median']:.3f}ms`。源与输出SHA逐项一致。\n"
        f"- 后缀整理 mixed-A：最终提交ABBA中位 `{suffix_before:.3f}→{suffix_final:.3f}ms`（`{suffix_change:+.3f}%`）。"
        + ("这是仍存在的最终代码性能负结果，明确未解决，不得判通过。\n" if suffix_change > 0 else "此固定样本中位未见回退；范围仅限此样本。\n")
        + f"- 千行滚动：三组独立提交后二进制配对，1000组/64帧/0→630px。中位 `{scroll['aggregate']['before_median_of_pair_medians_ms']:.4f}→{scroll['aggregate']['after_median_of_pair_medians_ms']:.4f}ms`（`{scroll_change:+.3f}%`）；最大间隔变化`{scroll['aggregate']['max_percent_change']:+.3f}%`。\n"
        f"- 最终提交回归：StudioOverhaul {tests['StudioOverhaulSelfTest']['check_count']}项、SorterPageSupport {tests['SorterPageSupportSelfTest']['check_count']}项、StudioShell {tests['StudioShellSelfTest']['check_count']}项；Release构建0警告/0错误。原始日志路径及SHA见`final-proof.json`。\n"
        + "- 功能复核：覆盖的文件动作、撤销、同名冲突、方向识别及摘要回归均通过，未发现确定性功能回归。证据仅覆盖列明样本与用例，不构成所有103项全测通过。\n",
        encoding="utf-8")
    print(json.dumps({"proof": str(output), "commit": commit, "benchmark_runs":
                      {name: value["runs"] for name, value in benchmarks.items()},
                      "tests": {name: data["check_count"] for name, data in tests.items()}}, ensure_ascii=False))


if __name__ == "__main__":
    main()
