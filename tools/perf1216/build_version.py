import datetime
import argparse
import hashlib
import json
import os
from pathlib import Path
import re
import subprocess

REPO = Path(__file__).resolve().parents[2]
LEDGER = REPO / "evidence/mediatools-perf-1216/repair-final/build-versions.json"


def reserve(label, revision):
    LEDGER.parent.mkdir(parents=True, exist_ok=True)
    entries = json.loads(LEDGER.read_text(encoding="utf-8")) if LEDGER.exists() else []
    prefix = re.search(r"<VersionPrefix>([\d.]+)</VersionPrefix>",
                       (REPO / "winui/Directory.Build.props").read_text(encoding="utf-8-sig"))
    declared = tuple(map(int, prefix.group(1).split("."))) if prefix else (1, 0, 1)
    previous = tuple(map(int, entries[-1]["version"].split("."))) if entries else declared
    latest = max(declared, previous)
    next_version = (latest[0], latest[1], latest[2] + 1)
    version = ".".join(map(str, next_version))
    if len(next_version) == 3:
        assembly_version = version + ".0"
    else:
        assembly_version = version
    entry = {"version": version, "label": label, "source_commit": revision,
             "assembly_version": assembly_version,
             "reserved_local": datetime.datetime.now().astimezone().isoformat(), "status": "reserved"}
    entries.append(entry)
    LEDGER.write_text(json.dumps(entries, ensure_ascii=False, indent=2), encoding="utf-8")
    return entry


def build(command, log, label, revision, cwd=REPO, timeout=600):
    entry = reserve(label, revision)
    version = entry["version"]
    log = Path(log)
    log.parent.mkdir(parents=True, exist_ok=True)
    manifest_template = (REPO / "winui/src/MediaTools.WinUI/app.manifest").read_text(encoding="utf-8-sig")
    manifest_version = entry["assembly_version"]
    manifest_text, replacements = re.subn(r'(<assemblyIdentity\s+version=")[^"]+("\s+name="MediaTools\.WinUI"\s*/>)',
                                          lambda match: match.group(1) + manifest_version + match.group(2),
                                          manifest_template, count=1)
    if replacements != 1:
        raise RuntimeError("WinUI application manifest version anchor is not unique")
    manifest_output = log.parent / f"application-{version}.manifest"
    manifest_output.write_text(manifest_text, encoding="utf-8")
    command = [str(value) for value in command] + [f"-p:Version={version}", f"-p:VersionPrefix={version}",
        f"-p:AssemblyVersion={manifest_version}", f"-p:FileVersion={manifest_version}",
        f"-p:ApplicationManifest={manifest_output}", f"-p:SourceRevisionId={revision}"]
    try:
        with log.open("wb") as output:
            result = subprocess.run(command, cwd=cwd, stdin=subprocess.DEVNULL, stdout=output,
                stderr=subprocess.STDOUT, creationflags=subprocess.CREATE_NO_WINDOW, timeout=timeout)
        entry["status"] = "pass" if result.returncode == 0 else "failed"
        entry["exit_code"] = result.returncode
    except BaseException:
        entry["status"] = "interrupted"
        raise
    finally:
        entry["command"] = command
        entry["log"] = str(log.relative_to(REPO))
        entry["manifest"] = str(manifest_output.relative_to(REPO))
        entry["manifest_sha256"] = hashlib.sha256(manifest_output.read_bytes()).hexdigest().upper()
        entries = json.loads(LEDGER.read_text(encoding="utf-8"))
        entries[-1] = entry
        LEDGER.write_text(json.dumps(entries, ensure_ascii=False, indent=2), encoding="utf-8")
        log.with_suffix(log.suffix + ".version.json").write_text(json.dumps(entry, ensure_ascii=False, indent=2), encoding="utf-8")
    print(f"构建版本 {version}：{label}，exit={result.returncode}", flush=True)
    if result.returncode:
        raise RuntimeError(f"构建失败：{log}")
    return entry


def cli():
    parser = argparse.ArgumentParser(description="Versioned MediaTools build wrapper")
    parser.add_argument("--repo", default=str(REPO))
    parser.add_argument("--log", required=True)
    parser.add_argument("--label", required=True)
    parser.add_argument("--revision")
    parser.add_argument("command", nargs=argparse.REMAINDER)
    args = parser.parse_args()
    repo = Path(args.repo).resolve()
    if repo != REPO.resolve():
        raise SystemExit("this checkout requires its local repair evidence ledger")
    revision = args.revision or subprocess.check_output(["git", "rev-parse", "HEAD"], cwd=repo, text=True).strip()
    command = args.command[1:] if args.command and args.command[0] == "--" else args.command
    if not command:
        raise SystemExit("provide a build command after --")
    log = Path(args.log)
    if not log.is_absolute():
        log = repo / log
    result = build(command, log, args.label, revision)
    print(json.dumps(result, ensure_ascii=False, indent=2))


if __name__ == "__main__":
    cli()
