#!/usr/bin/env python3
"""r4 最终源码审计：纯拷＋原卡对照，复核全部原始样本；非 Windows 验收。"""
import argparse
from datetime import datetime
import hashlib
import json
from pathlib import Path
import re
from statistics import median
import sys
from zoneinfo import ZoneInfo

HERE = Path(__file__).resolve().parent
ROOT = HERE.parents[2]
MAXIMUM_COPY_RATIO = 1.25  # 事先在 PROGRESS.md 固定；不沿用已废弃的顺流指纹±5%门禁。


def sha(path):
    return hashlib.sha256(Path(path).read_bytes()).hexdigest()


def section(text, start, end):
    return text[text.index(start):text.index(end, text.index(start))]


def throughput(report):
    data = report["benchmark"]
    groups = {kind: [sample for sample in data["samples"] if sample["Kind"] == kind and not sample["Warmup"]]
              for kind in ("raw-copy", "production-start")}
    if len(data["samples"]) != 22 or data["roundsPerKind"] != 10 or data["mebibytes"] != 256:
        raise ValueError("须为256MiB、每类十轮＋一次预热，不得漏样本")
    for kind, samples in groups.items():
        if len(samples) != 10 or {sample["Round"] for sample in samples} != set(range(1, 11)):
            raise ValueError("每类必须恰好1..10轮，不能混入预热")
        if len([sample for sample in data["samples"] if sample["Kind"] == kind and sample["Warmup"] and sample["Round"] == 0]) != 1:
            raise ValueError("缺少单独预热样本")
    if any(sample["OutputSha256"] != data["inputSha256"] or sample["Seconds"] <= 0 for sample in data["samples"]):
        raise ValueError("样本未独立证明完整性或耗时无效")
    medians = {kind: median(sample["Seconds"] for sample in samples) for kind, samples in groups.items()}
    ratio = medians["production-start"] / medians["raw-copy"]
    return {"result": "PASS" if ratio <= MAXIMUM_COPY_RATIO else "FAIL", "rounds": 10, "warmupsExcluded": True,
            "medianSeconds": medians, "medianMiBPerSecond": {kind: 256 / value for kind, value in medians.items()},
            "productionToRawRatio": ratio, "differencePercent": (ratio - 1) * 100,
            "maximumCopyRatio": MAXIMUM_COPY_RATIO, "meaning": "仅纯拷同量级实测，不是顺流哈希门，不代表真卡或冷盘"}


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    for name in ("service", "benchmark", "legacy", "ui-types"):
        parser.add_argument("--" + name, type=Path, required=True)
    args = parser.parse_args()
    failures = []
    reports = {}
    result = {"at": datetime.now(ZoneInfo("Asia/Shanghai")).isoformat(), "task": "tid-xc-winui-ingestverify-1129r4",
              "checks": {}, "failures": failures,
              "limitations": ["未真机构建", "未运行Windows原生界面/截图", "未测真实卡/读卡器/冷盘吞吐"]}
    try:
        for label, path in vars(args).items():
            data = json.loads(path.read_text())
            reports[label] = data
            changed = []
            for source, info in data.get("sources", {}).items():
                expected = info["sha256"] if isinstance(info, dict) else info
                if sha(source if Path(source).is_absolute() else ROOT / source) != expected:
                    changed.append(source)
            for source, expected in data.get("xaml_sha256", {}).items():
                if sha(ROOT / source) != expected:
                    changed.append(source)
            result["checks"][label] = {"report": str(path.resolve()), "result": data.get("result"), "changed_sources": changed}
            expected_result = "MEASURED_NO_PASS_THRESHOLD" if label == "benchmark" else "PASS_NON_WINDOWS_ONLY"
            if changed or data.get("source_changed_after_snapshot") or data.get("result") != expected_result:
                failures.append(label + "不是已通过的最终源码证据")
            if data.get("failures") or any(step["returncode"] != 0 for step in data.get("steps", [])):
                failures.append(label + "存在失败命令")
        service = reports["service"]
        details = service.get("service_results", {})
        result["service_assertions"] = details.get("assertions")
        result["service_cases"] = len(details.get("cases", []))
        if details.get("result") != "PASS" or details.get("assertions", 0) < 278 or result["service_cases"] < 20:
            failures.append("完整服务案例或断言不足/未通过")
        reopen = service.get("reopen_results", [])
        scenarios = {"not-started", "running", "failed", "passed", "cancelled", "copy-cancelled"}
        result["reopen_scenarios"] = sorted(item["scenario"] for item in reopen)
        if {item.get("scenario") for item in reopen} != scenarios or len(reopen) != 6 or any(
                item.get("result") != "PASS" or item.get("writerProcessId") == item.get("readerProcessId") for item in reopen):
            failures.append("六类独立系统进程重开未全部通过")
        text = "\n".join(step.get("output", "") for step in reports["legacy"].get("steps", []))
        match = re.search(r"PASS (\d+) assertions", text)
        result["legacy_assertions"] = int(match.group(1)) if match else None
        if not match or int(match.group(1)) < 46:
            failures.append("段3旧安全回归不足")
        baseline = json.loads((HERE / "baseline.json").read_text())
        result["changed_protected_sources"] = [path for path, expected in baseline["protected_sources"].items() if sha(ROOT / path) != expected]
        result["protected_source_count"] = len(baseline["protected_sources"])
        if result["changed_protected_sources"]:
            failures.append("非收卡源码发生变化")
        if any(sha(ROOT / item["backup"]) != item["sha256"] for item in baseline["backups"]):
            failures.append("开工备份校验失败")
        original = (HERE / "backups/CardIngestService.cs.before.bak").read_text()
        current = (ROOT / "winui/src/MediaTools.WinUI/Ingest/CardIngestService.cs").read_text()
        stable = all(section(original, start, end) == section(current, start, end) for start, end in (
            ("        private void ValidateRoots", "        private async Task CopyOneAsync"),
            ("        public string GetDestination", "        public Task<IngestSession> StartAsync")))
        result["destination_date_scan_unchanged"] = stable
        if not stable:
            failures.append("日期/显式目的地/枚举规则变化")
        copy = section(current, "        private async Task CopyOneAsync", "        private static void MarkUnfinished")
        copy_code = re.sub(r"//[^\n]*", "", copy)
        result["pure_copy_path"] = not any(token in copy_code for token in ("SHA256", "IncrementalHash", "HashData", "HashForVerification"))
        if not result["pure_copy_path"]:
            failures.append("快速拷贝段仍有哈希路径")
        page = json.loads((HERE / "page-check.json").read_text())
        result["page_check"] = page
        if page.get("result") != "PASS_STATIC_ONLY" or any(sha(ROOT / path) != expected for path, expected in page["sources"].items()):
            failures.append("页面静态检查不是最终源码通过证据")
        measured = throughput(reports["benchmark"])
        result["throughput"] = measured
        if measured["result"] != "PASS":
            failures.append("纯拷同量级对照未通过")
        # 审计器负控：十倍放慢的完整样本必须失败，不修改原始测量或实际生产源码。
        bad = json.loads(json.dumps(reports["benchmark"]))
        for sample in bad["benchmark"]["samples"]:
            if sample["Kind"] == "production-start":
                sample["Seconds"] *= 10
        result["throughput_negative_control_rejected"] = throughput(bad)["result"] == "FAIL"
        if not result["throughput_negative_control_rejected"]:
            failures.append("吞吐负控未被拒绝")
        result["deja_is_gate"] = False
    except (OSError, ValueError, KeyError, TypeError) as error:
        failures.append(type(error).__name__ + ": " + str(error))
    result["result"] = "PASS_NON_WINDOWS_ONLY" if not failures else "FAIL"
    stamp = datetime.now(ZoneInfo("Asia/Shanghai")).strftime("%Y%m%d-%H%M%S-%f")
    target = HERE / ("audit-" + stamp + ".json")
    target.write_text(json.dumps(result, ensure_ascii=False, indent=2) + "\n")
    print(json.dumps(result, ensure_ascii=False, indent=2))
    print("证据：" + str(target))
    return 1 if failures else 0


if __name__ == "__main__":
    sys.exit(main())
