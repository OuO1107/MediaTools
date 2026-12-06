#!/usr/bin/env python3
"""沿用段5账本白名单口径，精确归属一个会话；不读配置、凭据或请求正文。"""

import argparse
from datetime import datetime
import hashlib
import json
import os
from pathlib import Path
import re
from zoneinfo import ZoneInfo

WINUI = Path(__file__).resolve().parents[1]


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--session", required=True)
    parser.add_argument("--task", required=True)
    args = parser.parse_args()
    if not re.fullmatch(r"[a-z0-9-]+", args.task):
        parser.error("任务号只能使用小写字母、数字和连字符")
    base = WINUI / "evidence" / args.task
    if not base.is_dir():
        parser.error("只能写已有任务证据目录")
    now = datetime.now(ZoneInfo("Asia/Shanghai"))
    ledger = Path("/home/hatch/.config/magpie/usage.jsonl")
    report = {"task_id": args.task, "at": now.isoformat(timespec="seconds"),
              "ledger": str(ledger), "session_sha256": hashlib.sha256(args.session.encode()).hexdigest(),
              "scope": "session/native_session精确匹配；只计已落盘，含可归属子代理；不计在途/末条回复，不估算金额"}
    rows = []
    if ledger.is_file():
        snapshot_hash = hashlib.sha256()
        with ledger.open("rb") as stream:
            size = os.fstat(stream.fileno()).st_size
            remaining = size
            number = 0
            while remaining:
                line = stream.readline(remaining)
                if not line:
                    break
                remaining -= len(line)
                snapshot_hash.update(line)
                number += 1
                if not line.endswith(b"\n"):
                    continue
                try:
                    item = json.loads(line)
                except (ValueError, UnicodeDecodeError):
                    continue
                if not isinstance(item, dict) or args.session not in (item.get("session"), item.get("native_session")):
                    continue
                counts = {key: item.get(key) for key in ("in", "out", "cache_read", "cache_write")}
                valid = all(isinstance(v, int) and not isinstance(v, bool) and v >= 0 for v in counts.values())
                rows.append({"line": number, "at": item.get("t"), "status": item.get("status"),
                             "subagent": bool(item.get("subagent")), "counts_valid": valid, **counts})
        report.update(snapshot_bytes=size - remaining, snapshot_sha256=snapshot_hash.hexdigest())
    report["matched_rows"] = rows
    report["matched_count"] = len(rows)
    if rows and all(row["counts_valid"] for row in rows):
        report["totals"] = {kind: {key: sum(row[key] for row in rows if row["subagent"] == is_subagent)
                                   for key in ("in", "out", "cache_read", "cache_write")}
                            for kind, is_subagent in (("main", False), ("subagent", True))}
        report["result"] = "PARTIAL_RECORDED_USAGE_ONLY"
    else:
        report.update(result="NOT_COLLECTED", reason="没有精确可归属且计数完整的账本记录；未知不作零")
    target = base / ("usage-" + now.strftime("%Y%m%d-%H%M%S-%f") + ".json")
    target.write_text(json.dumps(report, ensure_ascii=False, indent=2) + "\n")
    print(json.dumps({k: v for k, v in report.items() if k != "matched_rows"}, ensure_ascii=False, indent=2))
    print("证据：" + str(target.relative_to(WINUI.parent)))


if __name__ == "__main__":
    main()
