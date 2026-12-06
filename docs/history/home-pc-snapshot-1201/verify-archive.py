"""只读校验历史原件；可同时核对 Git 归档提交和原快照。"""

import argparse
import hashlib
import json
from datetime import datetime, timedelta, timezone
from pathlib import Path, PurePosixPath
import subprocess


def git(repo, *args):
    return subprocess.run(
        ["git", "-C", str(repo), *args], capture_output=True, check=True
    ).stdout


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--ref", help="额外检查该 Git 提交内的归档原件")
    parser.add_argument("--source", action="store_true", help="重新读取原快照 blob")
    parser.add_argument("--report", type=Path, help="将读数写入指定 JSON 文件")
    args = parser.parse_args()
    archive = Path(__file__).resolve().parent
    manifest = json.loads((archive / "SHA256SUMS.json").read_text(encoding="utf-8"))
    repo = Path(git(archive, "rev-parse", "--show-toplevel").decode().strip())
    rows = []
    for entry in manifest["Files"]:
        relative = PurePosixPath(entry["Path"])
        if relative.is_absolute() or ".." in relative.parts:
            raise ValueError("清单出现归档范围外的路径。")
        raw = (archive / entry["Path"]).read_bytes()
        disk_sha = hashlib.sha256(raw).hexdigest()
        row = {
            "Path": entry["Path"],
            "ExpectedSHA256": entry["SHA256"],
            "DiskSHA256": disk_sha,
            "Bytes": len(raw),
            "DiskMatch": disk_sha == entry["SHA256"] and len(raw) == entry["Bytes"],
        }
        if args.source:
            source_spec = f"{manifest['SourceCommit']}:{entry['Path']}"
            original = git(repo, "cat-file", "blob", source_spec)
            original_blob = git(repo, "rev-parse", source_spec).decode().strip()
            row["SourceSHA256"] = hashlib.sha256(original).hexdigest()
            row["SourceBlob"] = original_blob
            row["SourceMatch"] = (
                original == raw
                and row["SourceSHA256"] == entry["SHA256"]
                and original_blob == entry["SourceBlob"]
            )
        if args.ref:
            archive_spec = f"{args.ref}:{manifest['ArchiveRoot']}/{entry['Path']}"
            committed = git(repo, "cat-file", "blob", archive_spec)
            committed_blob = git(repo, "rev-parse", archive_spec).decode().strip()
            row["CommittedSHA256"] = hashlib.sha256(committed).hexdigest()
            row["CommittedBlob"] = committed_blob
            row["CommittedMatch"] = (
                committed == raw
                and row["CommittedSHA256"] == entry["SHA256"]
                and committed_blob == entry["SourceBlob"]
            )
        rows.append(row)
    count_ok = (
        manifest["FileCount"] == 14
        and len(rows) == 14
        and len({row["Path"] for row in rows}) == 14
    )
    matched = sum(
        row["DiskMatch"]
        and row.get("SourceMatch", True)
        and row.get("CommittedMatch", True)
        for row in rows
    )
    report = {
        "RecordedAt": datetime.now(timezone(timedelta(hours=8))).isoformat(
            timespec="seconds"
        ),
        "SourceCommit": manifest["SourceCommit"],
        "ArchiveCommit": git(repo, "rev-parse", args.ref).decode().strip()
        if args.ref
        else None,
        "SourceChecked": args.source,
        "ExpectedFiles": 14,
        "Checked": len(rows),
        "Matched": matched,
        "Mismatched": len(rows) - matched,
        "Passed": count_ok and matched == 14,
        "Files": rows,
    }
    if args.report:
        args.report.write_text(
            json.dumps(report, ensure_ascii=False, indent=2) + "\n", encoding="utf-8"
        )
    print(json.dumps({key: value for key, value in report.items() if key != "Files"},
                     ensure_ascii=False, indent=2))
    raise SystemExit(0 if report["Passed"] else 1)


if __name__ == "__main__":
    main()
