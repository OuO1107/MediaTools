import argparse
import datetime as dt
import ctypes
import hashlib
import json
import os
from pathlib import Path
import shutil
import statistics
import subprocess
import sys
import time
import uuid

REPO = Path(__file__).resolve().parents[3]
EVIDENCE = REPO / "evidence/mediatools-perf-1216/real-media-abba"
sys.path.insert(0, str(REPO / "tools/perf1216"))
from build_version import build as build_with_version
SELECTION = json.loads((EVIDENCE / "workload-selection.json").read_text(encoding="utf-8-sig"))
BEFORE = "8ce381a2b5a67579c3074540c91d2ef1877d2257"
DOTNET = shutil.which("dotnet")
POWERSHELL = shutil.which("powershell.exe")
BASE = EVIDENCE / "source"
BENCH = REPO / "tools/perf1216/real-media-abba/RealMediaBench.csproj"
PROGRAM = REPO / "tools/perf1216/real-media-abba/RealMediaBench.cs"
SAMPLER = REPO / "tools/perf1216/real-media-abba/SystemLoadSampler.ps1"
VERSION_BUILDER = REPO / "tools/perf1216/build_version.py"


def sha(path):
    with path.open("rb") as stream:
        return hashlib.file_digest(stream, "sha256").hexdigest().upper()


def shell(args, cwd=REPO, timeout=600):
    result = subprocess.run(list(map(str, args)), cwd=cwd, stdin=subprocess.DEVNULL,
                            stdout=subprocess.PIPE, stderr=subprocess.STDOUT,
                            creationflags=subprocess.CREATE_NO_WINDOW, timeout=timeout)
    text = result.stdout.decode("utf-8", "replace")
    if result.returncode:
        raise RuntimeError(f"command exit {result.returncode}: {text[-1800:]}")
    return text


def build_side(name, revision, overlay_sources=()):
    folder = BASE / name
    source = folder / "winui"
    if not folder.exists():
        folder.mkdir(parents=True)
        archive = subprocess.check_output(["git", "archive", "--format=tar", revision, "winui"], cwd=REPO)
        archive_path = folder / "source.tar"
        archive_path.write_bytes(archive)
        extract = subprocess.run(["tar.exe", "-xf", str(archive_path), "-C", str(folder)],
                                 stdin=subprocess.DEVNULL, stdout=subprocess.PIPE, stderr=subprocess.STDOUT,
                                 creationflags=subprocess.CREATE_NO_WINDOW)
        if extract.returncode:
            raise RuntimeError(extract.stdout.decode("utf-8", "replace"))
        archive_path.unlink()
    overlay_hashes = {}
    for relative in overlay_sources:
        source_path = REPO / relative
        target_path = folder / "winui" / relative.removeprefix("winui/")
        target_path.parent.mkdir(parents=True, exist_ok=True)
        shutil.copyfile(source_path, target_path)
        overlay_hashes[relative] = sha(source_path)
    commit = shell(["git", "rev-parse", revision]).strip()
    tree = shell(["git", "rev-parse", f"{revision}^{{tree}}"]).strip()
    (folder / "commit.txt").write_text(commit + "\n", encoding="ascii")
    files = {}
    for file in source.rglob("*.cs"):
        if any(part in ("obj", "bin") for part in file.parts):
            continue
        files[file.relative_to(folder).as_posix()] = sha(file)
    manifest = {"commit": commit, "tree": tree, "archive": "git archive " + revision + " winui",
                "source_sha256": files, "source_overlay_sha256": overlay_hashes,
                "scorer_sha256": sha(PROGRAM), "project_sha256": sha(BENCH),
                "version_builder_sha256": sha(VERSION_BUILDER)}
    (folder / "source-manifest.json").write_text(json.dumps(manifest, indent=2), encoding="utf-8")
    output = EVIDENCE / "build" / name / "bin"
    output.mkdir(parents=True, exist_ok=True)
    log = EVIDENCE / "build" / (name + ".log")
    log.parent.mkdir(parents=True, exist_ok=True)
    build_side_version = build_with_version([DOTNET, "build", str(BENCH), "-c", "Release", "-p:Platform=x64",
                                 "-m:1", "--nologo", "-v", "minimal", f"-p:SourceRoot={source / 'src'}",
                                 f"-p:BaseOutputPath={output}{os.sep}"], log,
                                 f"ABBA夹具构建 {name}", shell(["git", "rev-parse", "HEAD"]).strip(), cwd=REPO, timeout=300)
    app = output / "x64/Release/net10.0-windows10.0.26100.0/RealMediaBench.dll"
    if not app.is_file():
        raise FileNotFoundError(app)
    manifest["bench_dll_sha256"] = sha(app)
    manifest["build_version"] = build_side_version
    return app, manifest


def sample_hash_map(root):
    return {path.name: sha(path) for path in root.iterdir() if path.is_file()}


def prepare_test_root(path, source_items, ingest, cohort):
    path.mkdir(parents=True, exist_ok=False)
    for folder in ("CardSource", "CardDestination", "SorterInput", "AppData", "Logs", "Temp"):
        (path / folder).mkdir()
    target = path / "CardSource" / cohort if ingest else path / "SorterInput"
    if ingest:
        target.mkdir()
    started = time.perf_counter_ns()
    for item in source_items:
        source_root = Path(r"D:\muse\mediatools-real-samples\video") if item["kind"] == "video" else Path(r"D:\muse\mediatools-real-samples\photo")
        source = source_root / item["name"]
        if sha(source) != item["sha256"]:
            raise RuntimeError("staged source SHA changed: " + item["name"])
        shutil.copyfile(source, target / item["name"])
        fixture_file = target / item["name"]
        descriptor = os.open(str(fixture_file), os.O_RDWR)
        try:
            os.fsync(descriptor)
        finally:
            os.close(descriptor)
        if sha(target / item["name"]) != item["sha256"]:
            raise RuntimeError("isolated fixture SHA mismatch: " + item["name"])
    return (time.perf_counter_ns() - started) / 1_000_000, target


def query_system():
    command = "$ErrorActionPreference='Stop';$c=Get-CimInstance Win32_PerfFormattedData_PerfOS_Processor|Where-Object {$_.Name -eq '_Total'};$d=Get-CimInstance Win32_PerfFormattedData_PerfDisk_LogicalDisk|Where-Object {$_.Name -eq 'D:'};$p=Get-CimInstance Win32_PerfFormattedData_PerfDisk_PhysicalDisk|Where-Object {$_.Name -match ' D:'}|Select-Object -First 1;[ordered]@{cpu_percent=$c.PercentProcessorTime;disk_name=$d.Name;disk_read_bps=$d.DiskReadBytesPersec;disk_write_bps=$d.DiskWriteBytesPersec;disk_busy_percent=$d.PercentDiskTime;disk_queue=$d.CurrentDiskQueueLength;physical_disk_name=$p.Name;physical_read_bps=$p.DiskReadBytesPersec;physical_write_bps=$p.DiskWriteBytesPersec;physical_busy_percent=$p.PercentDiskTime;physical_queue=$p.CurrentDiskQueueLength;at=[DateTimeOffset]::UtcNow.ToString('o')}|ConvertTo-Json -Compress"
    output = shell([POWERSHELL, "-NoProfile", "-NonInteractive", "-ExecutionPolicy", "Bypass", "-Command", command], timeout=12)
    return json.loads(output.strip().splitlines()[-1])


def wait_for_disk_quiet(timeout_seconds=60):
    deadline = time.monotonic() + timeout_seconds
    samples = []
    quiet_samples = 0
    while time.monotonic() < deadline:
        sample = query_system()
        samples.append(sample)
        if sample.get("cpu_percent", 100) < 20 and sample.get("physical_write_bps", 0) < 1_048_576 \
                and sample.get("physical_busy_percent", 0) < 10 and sample.get("physical_queue", 0) <= 1:
            quiet_samples += 1
            if quiet_samples >= 4:
                return {"quiet": True, "quiet_samples": quiet_samples, "samples": samples}
        else:
            quiet_samples = 0
        time.sleep(0.5)
    return {"quiet": False, "quiet_samples": quiet_samples, "samples": samples}


def summarize_runs(runs, baseline_key="8ce381a", optimized_key="final"):
    grouped = {}
    for row in runs:
        key = (row["scenario"], row["cohort"])
        grouped.setdefault(key, {}).setdefault(row["side"], []).append(row)

    summaries = []
    for (scenario, cohort), sides in sorted(grouped.items()):
        block_rows = {}
        for rows in sides.values():
            for row in rows:
                block_rows.setdefault(row["abba_block"], []).append(row)
        valid_blocks = sorted(block for block, rows in block_rows.items()
                             if len(rows) == 4 and all(row["physical_load_within_threshold"] for row in rows))
        excluded_blocks = {str(block): [row["physical_load_issue"] for row in rows]
                           for block, rows in block_rows.items() if block not in valid_blocks}
        if len(valid_blocks) < 2:
            raise RuntimeError(f"{scenario}/{cohort}: need >=2 clean balanced ABBA blocks; got {valid_blocks}; excluded={excluded_blocks}")
        eligible = {side: [row for row in rows if row["abba_block"] in valid_blocks]
                    for side, rows in sides.items()}
        side_summaries = {}
        for side, rows in eligible.items():
            elapsed = [row["operation_result"]["elapsed_ms"] for row in rows]
            throughput_key = "mib_s" if "mib_s" in rows[0]["operation_result"] else "throughput_mib_s"
            throughput = [row["operation_result"].get(throughput_key) for row in rows]
            throughput = [value for value in throughput if value is not None]
            cpu = [sample["cpu"]["busy_percent"] for row in rows for sample in row["system_load_samples"] if sample.get("cpu")]
            disk_busy = [sample["disk"]["busy_percent"] for row in rows for sample in row["system_load_samples"] if sample.get("disk")]
            disk_write = [sample["disk"]["write_bytes_per_sec"] for row in rows for sample in row["system_load_samples"] if sample.get("disk")]
            queue = [sample["disk"]["queue_length"] for row in rows for sample in row["system_load_samples"] if sample.get("disk")]
            physical_write = [sample["physical_disk"]["write_bytes_per_sec"] for row in rows for sample in row["system_load_samples"] if sample.get("physical_disk")]
            physical_busy = [sample["physical_disk"]["busy_percent"] for row in rows for sample in row["system_load_samples"] if sample.get("physical_disk")]
            physical_queue = [sample["physical_disk"]["queue_length"] for row in rows for sample in row["system_load_samples"] if sample.get("physical_disk")]
            side_summaries[side] = {
                "runs": len(rows),
                "valid_blocks": len(valid_blocks),
                "elapsed_ms_median": round(statistics.median(elapsed), 3),
                "elapsed_ms_min": round(min(elapsed), 3),
                "elapsed_ms_max": round(max(elapsed), 3),
                "throughput_mib_s_median": round(statistics.median(throughput), 3) if throughput else None,
                "machine_cpu_busy_percent_median": round(statistics.median(cpu), 3) if cpu else None,
                "disk_busy_percent_median": round(statistics.median(disk_busy), 3) if disk_busy else None,
                "disk_write_bytes_per_sec_median": round(statistics.median(disk_write), 3) if disk_write else None,
                "disk_queue_length_max": max(queue) if queue else None,
                "physical_disk_write_bytes_per_sec_median": round(statistics.median(physical_write), 3) if physical_write else None,
                "physical_disk_busy_percent_median": round(statistics.median(physical_busy), 3) if physical_busy else None,
                "physical_disk_queue_length_max": max(physical_queue) if physical_queue else None,
                "system_load_sample_count": sum(row["system_load_sample_count"] for row in rows),
                "successful_sample_runs": sum(row["system_load_sample_count"] > 0 and row["system_load_error_count"] == 0 for row in rows),
            }
        baseline = side_summaries.get(baseline_key)
        optimized = side_summaries.get(optimized_key)
        delta = None
        if baseline and optimized:
            delta = {
                "elapsed_median_percent_change": round(100 * (optimized["elapsed_ms_median"] / baseline["elapsed_ms_median"] - 1), 3),
                "throughput_median_percent_change": round(100 * (optimized["throughput_mib_s_median"] / baseline["throughput_mib_s_median"] - 1), 3)
                if baseline["throughput_mib_s_median"] and optimized["throughput_mib_s_median"] else None,
            }
        summaries.append({"scenario": scenario, "cohort": cohort, "by_revision": side_summaries,
                          "valid_abba_blocks": valid_blocks, "excluded_abba_blocks": excluded_blocks,
                          f"{optimized_key}_vs_{baseline_key}": delta})
    return summaries


def main():
    if not DOTNET or not POWERSHELL:
        raise RuntimeError("dotnet/PowerShell required")
    current_commit = shell(["git", "rev-parse", "HEAD"]).strip()
    current_tree = shell(["git", "rev-parse", "HEAD^{tree}"]).strip()
    protected_paths = ["winui/src", "winui/tests", "winui/Directory.Build.props", "winui/src/MediaTools.WinUI/app.manifest",
                       "tools/perf1216/build_version.py", "tools/perf1216/BUILD_VERSION.md", "docs/mediatools-perf-1216-handoff.md",
                       "tools/perf1216/run.py", "tools/perf1216/DesktopProbe.cs", "tools/perf1216/desktop.py",
                       "tools/perf1216/make_matrix.py", "tools/perf1216/acceptance_check.py",
                       "tools/perf1216/summarize_scroll_fix.py",
                       "tools/perf1216/real-media-abba/run.py", "tools/perf1216/real-media-abba/RealMediaBench.cs",
                       "tools/perf1216/real-media-abba/RealMediaBench.csproj",
                       "tools/perf1216/real-media-abba/SystemLoadSampler.ps1"]
    dirty = shell(["git", "status", "--porcelain", "--", *protected_paths]).strip()
    if dirty:
        raise RuntimeError("Product, tests, benchmark or handoff sources must be committed before final testing: " + dirty)
    parser = argparse.ArgumentParser()
    parser.add_argument("--fix-comparison", action="store_true")
    parser.add_argument("--move-workers", type=int)
    parser.add_argument("--only-cohort", choices=("photos-A", "photos-B", "mixed-A", "mixed-B"))
    parser.add_argument("--operation", choices=("same-volume-direction-move", "suffix-sort"))
    arguments = parser.parse_args()
    fix_comparison = arguments.fix_comparison
    if arguments.move_workers is not None and not 1 <= arguments.move_workers <= 32:
        raise RuntimeError("--move-workers must be between 1 and 32")
    label = dt.datetime.now().strftime("run-%Y%m%d-%H%M%S")
    run_root = EVIDENCE / label
    run_root.mkdir(parents=True, exist_ok=False)
    selection = {name: value["files"] for name, value in SELECTION["cohorts"].items()}
    if arguments.move_workers is not None:
        baseline_key, optimized_key = "workers4", f"workers{arguments.move_workers}"
        scenarios = [("same-volume-direction-move", "photos-A", False),
                     ("same-volume-direction-move", "photos-B", False)]
        side = build_side("head-" + current_commit[:12], current_commit)
        sides = {baseline_key: side, optimized_key: side}
    elif fix_comparison:
        baseline_key, optimized_key = "8ce381a", "final-" + current_commit[:12]
        operation = arguments.operation or "same-volume-direction-move"
        default_cohorts = ("photos-A", "photos-B") if operation == "same-volume-direction-move" else ("mixed-A", "mixed-B")
        cohorts = (arguments.only_cohort,) if arguments.only_cohort else default_cohorts
        expected_suffix = "photos-" if operation == "same-volume-direction-move" else "mixed-"
        if any(not cohort.startswith(expected_suffix) for cohort in cohorts):
            raise RuntimeError(f"--only-cohort must match {operation}")
        scenarios = [(operation, cohort, operation == "ingest-copy") for cohort in cohorts]
        sides = {baseline_key: build_side(baseline_key, BEFORE),
                 optimized_key: build_side("head-" + current_commit[:12], current_commit)}
    else:
        baseline_key, optimized_key = "8ce381a", "head-" + current_commit[:12]
        operation = arguments.operation
        if operation is not None:
            if operation == "suffix-sort":
                available = ("mixed-A", "mixed-B")
            else:
                available = ("photos-A", "photos-B")
            cohorts = (arguments.only_cohort,) if arguments.only_cohort else available
            if any(cohort not in available for cohort in cohorts):
                raise RuntimeError(f"--only-cohort must match {operation}")
            scenarios = [(operation, cohort, False) for cohort in cohorts]
        else:
            scenarios = [
                ("ingest-copy", "mixed-A", True), ("ingest-copy", "mixed-B", True),
                ("suffix-sort", "mixed-A", False), ("suffix-sort", "mixed-B", False),
                ("same-volume-direction-move", "photos-A", False), ("same-volume-direction-move", "photos-B", False),
            ]
        sides = {baseline_key: build_side(baseline_key, BEFORE), optimized_key: build_side("head-" + current_commit[:12], current_commit)}
    manifest = {"started_local": dt.datetime.now().astimezone().isoformat(), "label": label,
                "baseline_commit": sides[baseline_key][1]["commit"],
                "code_under_test_commit": current_commit,
                "code_under_test_tree": current_tree,
                "comparison_type": ("final_workers4_vs_workers" + str(arguments.move_workers)
                                    if arguments.move_workers is not None else
                                    "8ce381a_vs_final_commit" if fix_comparison else "8ce381a_vs_final_commit" if arguments.operation else "8ce381a_vs_current_head"),
                "benchmark_side": optimized_key,
                "optimized_overlay_sha256": {},
                "sort_move_workers": {baseline_key: 4, **({optimized_key: arguments.move_workers} if arguments.move_workers is not None else {})},
                "scorer_commit": shell(["git", "rev-parse", "HEAD"]).strip(),
                "scorer_sha256": sha(PROGRAM), "project_sha256": sha(BENCH),
                "runner_sha256": sha(Path(__file__)), "load_sampler_sha256": sha(SAMPLER),
                "version_builder_sha256": sha(VERSION_BUILDER),
                "workload_selection_sha256": sha(EVIDENCE / "workload-selection.json"),
                "dotnet_sdk": shell([DOTNET, "--version"]).strip(),
                "machine": {"platform": sys.platform, "node": os.environ.get("COMPUTERNAME"),
                            "processor_count": os.cpu_count()},
                "source_sample_manifest": str(EVIDENCE / "source-manifest.json"),
                "source_verification": str(EVIDENCE / "source-verification.json"),
                "side_builds": {key: value[1] for key, value in sides.items()},
                "schedule": "four balanced blocks per scenario/cohort: ABBA, BAAB, ABBA, BAAB; each block stays or is dropped whole based on physical queue/write quality",
                "runs": []}
    for scenario, cohort, ingest in scenarios:
        items = selection[cohort]
        order = [baseline_key, optimized_key, optimized_key, baseline_key,
                 optimized_key, baseline_key, baseline_key, optimized_key] * (2 if fix_comparison else 1)
        for index, side in enumerate(order):
            trial = run_root / scenario / cohort / f"trial-{index:02d}-{side}"
            root = trial / "TestRoot"
            setup_ms, sample_root = prepare_test_root(root, items, ingest, cohort)
            stderr_log = trial / "runner.log"
            result_path = root / "perf-results.json"
            revision = sides[side][1]["commit"]
            dll = sides[side][0]
            env = {key: value for key, value in os.environ.items()
                   if not key.upper().startswith(("MEDIATOOLS_", "MEDIA_TOOLS_", "PERF_"))}
            temp = root / "Temp"
            env.update({"MEDIATOOLS_TEST_ROOT": str(root), "MEDIATOOLS_SORTER_STATE": str(root / "sorter-state"),
                        "MEDIA_TOOLS_DRAFT_ROOT": str(root / "Drafts"), "MEDIA_TOOLS_TEST_NO_BOSSKEY": "1",
                        "MEDIA_TOOLS_DISABLE_UPDATES": "1", "TEMP": str(temp), "TMP": str(temp),
                        "PERF_CODE_REV": revision})
            if arguments.move_workers is not None:
                env["PERF_SORT_WORKERS"] = "4" if side == baseline_key else str(arguments.move_workers)
            settle = wait_for_disk_quiet()
            if not settle["quiet"]:
                raise RuntimeError(f"D volume/backing physical disk did not settle after fixture fsync; history={settle['samples'][-8:]}")
            before_system = query_system()
            system_load_path = trial / "system-load.jsonl"
            sampler_stop_path = trial / "system-load.stop"
            sampler_log_path = trial / "system-sampler.log"
            with sampler_log_path.open("wb") as sampler_log:
                sampler = subprocess.Popen([POWERSHELL, "-NoProfile", "-NonInteractive", "-ExecutionPolicy", "Bypass", "-File", str(SAMPLER),
                                            "-OutputPath", str(system_load_path), "-StopPath", str(sampler_stop_path)],
                                           stdin=subprocess.DEVNULL, stdout=subprocess.DEVNULL, stderr=sampler_log,
                                           creationflags=subprocess.CREATE_NO_WINDOW)
            try:
                sample_deadline = time.monotonic() + 30
                while not system_load_path.is_file() or system_load_path.stat().st_size == 0:
                    if sampler.poll() is not None:
                        raise RuntimeError(f"system load sampler exited before first sample; log={sampler_log_path}")
                    if time.monotonic() >= sample_deadline:
                        raise RuntimeError(f"system load sampler produced no initial sample in 30s: {sampler_log_path}")
                    time.sleep(0.1)
                start_utc = dt.datetime.now(dt.timezone.utc).isoformat()
                begin_ns = time.perf_counter_ns()
                with stderr_log.open("wb") as log:
                    process = subprocess.run([DOTNET, str(dll), scenario, cohort, revision, manifest["scorer_sha256"], str(result_path)],
                                             cwd=dll.parent, env=env, stdin=subprocess.DEVNULL,
                                             stdout=log, stderr=subprocess.STDOUT,
                                             creationflags=subprocess.CREATE_NO_WINDOW, timeout=1800)
                elapsed_external_ms = (time.perf_counter_ns() - begin_ns) / 1_000_000
                end_utc = dt.datetime.now(dt.timezone.utc).isoformat()
            finally:
                sampler_stop_path.touch()
                try:
                    sampler.wait(timeout=20)
                except subprocess.TimeoutExpired:
                    sampler.kill()
                    sampler.wait(timeout=5)
                    raise RuntimeError(f"system load sampler did not stop: {sampler_log_path}")
            after_system = query_system()
            if not system_load_path.is_file():
                raise RuntimeError(f"system load sampler produced no samples: {sampler_log_path}")
            system_load_samples = [json.loads(line) for line in system_load_path.read_text(encoding="utf-8-sig").splitlines() if line.strip()]
            system_load_error_count = sum("error" in sample for sample in system_load_samples)
            if not system_load_samples or sampler.returncode != 0 or system_load_error_count:
                raise RuntimeError(f"system load sampling incomplete; samples={len(system_load_samples)}, errors={system_load_error_count}, exit={sampler.returncode}, log={sampler_log_path}")
            if process.returncode != 0:
                raise RuntimeError(f"run failed {scenario} {cohort} {side} trial {index}; log={stderr_log}")
            raw = json.loads(result_path.read_text(encoding="utf-8-sig"))
            if raw["source_revision"] != revision or raw["runner_sha256"] != manifest["scorer_sha256"]:
                raise RuntimeError("run revision/scorer fingerprint mismatch")
            block = index // 4
            block_order = ["ABBA", "BAAB", "ABBA", "BAAB"][block] if block < 4 else "extended"
            physical_peaks = [sample["physical_disk"] for sample in system_load_samples]
            physical_write_peak = max(sample["write_bytes_per_sec"] for sample in physical_peaks)
            physical_queue_peak = max(sample["queue_length"] for sample in physical_peaks)
            physical_load_ok = physical_write_peak < 5_000_000 and physical_queue_peak <= 1
            row = {"scenario": scenario, "cohort": cohort, "side": side, "trial": index,
                   "abba_block": block, "abba_order": block_order,
                   "sample_count": len(items), "setup_copy_ms": setup_ms,
                   "external_process_ms": elapsed_external_ms, "started_utc": start_utc, "ended_utc": end_utc,
                   "system_counters_before": before_system, "system_counters_after": after_system,
                   "disk_settle": {"quiet": settle["quiet"], "sample_count": len(settle["samples"]),
                                   "quiet_sample_count": settle["quiet_samples"],
                                   "max_prior_disk_write_bps": max(sample.get("disk_write_bps", 0) for sample in settle["samples"])},
                   "system_load_samples": system_load_samples,
                   "system_load_sample_file": str(system_load_path.relative_to(run_root)),
                   "system_load_sample_count": len(system_load_samples),
                   "system_load_error_count": system_load_error_count,
                   "physical_load_within_threshold": physical_load_ok,
                   "physical_load_issue": "" if physical_load_ok else f"physical_write_peak={physical_write_peak}; physical_queue_peak={physical_queue_peak}",
                   "operation_result": raw["operation_result"],
                   "runner_result": raw, "log": str(stderr_log.relative_to(run_root))}
            manifest["runs"].append(row)
            (run_root / "manifest.partial.json").write_text(json.dumps(manifest, ensure_ascii=False, indent=2), encoding="utf-8")
            print(scenario, cohort, side, index, "setup_ms", round(setup_ms, 1),
                  "elapsed_ms", round(raw["operation_result"]["elapsed_ms"], 1),
                  "system_cpu", raw["operation_result"].get("system_cpu_busy_percent"),
                  "disk_write_bps_before_after", before_system.get("disk_write_bps"), after_system.get("disk_write_bps"),
                  flush=True)
    staged_before = {item["name"]: item["sha256"] for cohort in selection.values() for item in cohort}
    staged_after = {name: sha(Path(r"D:\muse\mediatools-real-samples\video") / name)
                    if name.upper().endswith(".MP4") else sha(Path(r"D:\muse\mediatools-real-samples\photo") / name)
                    for name in staged_before}
    if staged_before != staged_after:
        raise RuntimeError("staged real sample source changed during benchmark")
    manifest["staged_sources_unchanged"] = True
    manifest["summary"] = summarize_runs(manifest["runs"], baseline_key, optimized_key)
    manifest["finished_local"] = dt.datetime.now().astimezone().isoformat()
    report = run_root / "run-manifest.json"
    report.write_text(json.dumps(manifest, ensure_ascii=False, indent=2), encoding="utf-8")
    print("PASS", report, "runs=" + str(len(manifest["runs"])), flush=True)


if __name__ == "__main__":
    main()
