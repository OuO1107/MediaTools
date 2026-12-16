import datetime
import hashlib
import json
import pathlib
import re
import subprocess
import sys

REPO = pathlib.Path(r"D:\muse\MediaTools-debug")
EVIDENCE = REPO / "evidence/mediatools-perf-1216/repair-final"
PYTHON = sys.executable
DOTNET = pathlib.Path(r"C:\Program Files\dotnet\dotnet.exe")
CREATE_NO_WINDOW = getattr(subprocess, "CREATE_NO_WINDOW", 0x08000000)


def sha(path):
    return hashlib.sha256(path.read_bytes()).hexdigest().upper()


def git(*args):
    return subprocess.check_output(["git", "-C", str(REPO), *args], text=True).strip()


def run_to_log(command, log, timeout):
    with log.open("wb") as stream:
        completed = subprocess.run(command, cwd=REPO, stdin=subprocess.DEVNULL,
                                   stdout=stream, stderr=subprocess.STDOUT,
                                   creationflags=CREATE_NO_WINDOW, timeout=timeout)
    return completed.returncode


def main():
    commit = git("rev-parse", "HEAD")
    tree = git("rev-parse", "HEAD^{tree}")
    tracked_source_status = git("status", "--porcelain", "--", "winui/src", "winui/tests").strip()
    if tracked_source_status:
        raise SystemExit("提交后回归拒绝脏产品/测试源码：" + tracked_source_status)

    output = EVIDENCE / "regressions" / commit
    if output.exists():
        raise SystemExit(f"final regression output already exists; commit identity must be unique: {output}")
    output.mkdir(parents=True, exist_ok=False)
    build_log = output / "MediaTools-WinUI-Release-build.log"
    overhaul_log = output / "StudioOverhaulSelfTest.log"
    shell_log = output / "StudioShellSelfTest.log"
    overhaul_fixture = EVIDENCE / "fixtures" / (commit + "-overhaul")
    shell_fixture = EVIDENCE / "fixtures" / (commit + "-shell")

    build_command = [str(DOTNET), "build", "winui/MediaTools.WinUI.sln", "-c", "Release",
                     "-p:Platform=x64", "-m:1", "--nologo", "-v", "minimal"]
    if run_to_log(build_command, build_log, 600) != 0:
        raise SystemExit(f"提交后Release构建失败，日志：{build_log}")
    build_text = build_log.read_text(encoding="utf-8-sig", errors="replace")
    if "0 个警告" not in build_text or "0 个错误" not in build_text:
        raise SystemExit(f"提交后Release构建有警告或错误，日志：{build_log}")

    overhaul_command = [str(DOTNET), "run", "--project", "winui/tests/StudioOverhaulSelfTest.csproj",
                        "-c", "Release", "--", str(overhaul_fixture)]
    if run_to_log(overhaul_command, overhaul_log, 900) != 0:
        raise SystemExit(f"StudioOverhaulSelfTest失败，日志：{overhaul_log}")
    overhaul_text = overhaul_log.read_text(encoding="utf-8-sig", errors="replace")
    if "全部通过：95 项" not in overhaul_text:
        raise SystemExit(f"StudioOverhaulSelfTest未报告95项通过，日志：{overhaul_log}")

    shell_command = [str(DOTNET), "run", "--project", "winui/tests/StudioShellSelfTestRunner/StudioShellSelfTest.csproj",
                     "-c", "Release", "--", str(shell_fixture)]
    if run_to_log(shell_command, shell_log, 900) != 0:
        raise SystemExit(f"StudioShellSelfTest失败，日志：{shell_log}")
    shell_text = shell_log.read_text(encoding="utf-8-sig", errors="replace")
    sorter_match = re.search(r"PASS_SORTER_PAGE_SUPPORT checks=(\d+)", shell_text)
    shell_match = re.search(r"PASS_STUDIO_SHELL checks=(\d+)", shell_text)
    if sorter_match is None or int(sorter_match.group(1)) != 50:
        raise SystemExit(f"SorterPageSupportSelfTest未报告50项通过，日志：{shell_log}")
    if shell_match is None or int(shell_match.group(1)) != 98:
        raise SystemExit(f"StudioShellSelfTest未报告98项通过，日志：{shell_log}")

    report = {
        "at_local": datetime.datetime.now().astimezone().isoformat(),
        "commit": commit,
        "tree": tree,
        "branch": git("branch", "--show-current"),
        "regression_commit": commit,
        "product_sources_clean": True,
        "build": {"command": "dotnet build winui/MediaTools.WinUI.sln -c Release -p:Platform=x64 -m:1 --nologo -v minimal",
                  "zero_warnings": True, "zero_errors": True,
                  "log": str(build_log.relative_to(REPO)), "log_sha256": sha(build_log)},
        "tests": {
            "StudioOverhaulSelfTest": {"count": 95, "passed": True,
                                       "command": "dotnet run --project winui/tests/StudioOverhaulSelfTest.csproj -c Release -- <final-commit fixture>",
                                       "fixture": str(overhaul_fixture), "log": str(overhaul_log.relative_to(REPO)),
                                       "log_sha256": sha(overhaul_log)},
            "SorterPageSupportSelfTest": {"count": 50, "passed": True,
                                          "command": "dotnet run --project winui/tests/StudioShellSelfTestRunner/StudioShellSelfTest.csproj -c Release -- <final-commit fixture>",
                                          "fixture": str(shell_fixture), "log": str(shell_log.relative_to(REPO)),
                                          "log_sha256": sha(shell_log)},
            "StudioShellSelfTest": {"count": 98, "passed": True,
                                    "command": "dotnet run --project winui/tests/StudioShellSelfTestRunner/StudioShellSelfTest.csproj -c Release -- <final-commit fixture>",
                                    "fixture": str(shell_fixture), "log": str(shell_log.relative_to(REPO)),
                                    "log_sha256": sha(shell_log)},
        },
    }
    result = output / "regression-summary.json"
    result.write_text(json.dumps(report, ensure_ascii=False, indent=2), encoding="utf-8")
    print(json.dumps({"commit": commit, "tree": tree, "log_folder": str(output),
                      "counts": {name: value["count"] for name, value in report["tests"].items()}}, ensure_ascii=False))


if __name__ == "__main__":
    main()
