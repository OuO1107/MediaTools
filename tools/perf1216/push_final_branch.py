import datetime
import json
import pathlib
import subprocess
import sys

REPO = pathlib.Path(r"D:\muse\MediaTools-debug")
EVIDENCE = REPO / "evidence/mediatools-perf-1216/repair-final"
BRANCH = "feat/main-1216"
CREATE_NO_WINDOW = getattr(subprocess, "CREATE_NO_WINDOW", 0x08000000)


def call(args, timeout=120):
    return subprocess.run(args, cwd=REPO, stdin=subprocess.DEVNULL, stdout=subprocess.PIPE,
                          stderr=subprocess.STDOUT, creationflags=CREATE_NO_WINDOW, timeout=timeout)


commit = subprocess.check_output(["git", "rev-parse", "HEAD"], cwd=REPO, text=True).strip()
branch = subprocess.check_output(["git", "branch", "--show-current"], cwd=REPO, text=True).strip()
if branch != BRANCH:
    raise SystemExit(f"refusing to push from unexpected branch {branch}")
protected = ["winui/src", "winui/tests", "winui/Directory.Build.props", "winui/src/MediaTools.WinUI/app.manifest",
             "tools/perf1216/build_version.py", "tools/perf1216/BUILD_VERSION.md"]
if subprocess.check_output(["git", "status", "--porcelain", "--", *protected], cwd=REPO, text=True).strip():
    raise SystemExit("product/test/version policy sources must be clean before push")

fetch = call(["git", "fetch", "origin", "feat/main-1216"])
if fetch.returncode != 0:
    raise SystemExit("pre-push fetch failed; inspect network/credentials before retry")
old_tip = subprocess.check_output(["git", "rev-parse", "refs/remotes/origin/feat/main-1216"], cwd=REPO, text=True).strip()
common = subprocess.check_output(["git", "merge-base", old_tip, commit], cwd=REPO, text=True).strip()
preserved = ["35e9d3ec827704092be2b9014022afb7ad02a216", "ae9bd484f807dce260ee8263bfad45d9fe5fd661",
             "eb90a2eb5cd3935c02f4c26e3c4f0e90a73bc3ff"]
for revision in preserved:
    if subprocess.run(["git", "merge-base", "--is-ancestor", revision, commit], cwd=REPO,
                      creationflags=CREATE_NO_WINDOW).returncode != 0:
        raise SystemExit(f"final commit lost required history {revision}; refusing push")
if old_tip != common and old_tip != commit:
    raise SystemExit(f"remote advanced/diverged; refusing to guess: tracking={old_tip}, merge-base={common}")

attempts = [{"attempt": "pre-push-fetch", "command": ["git", "fetch", "origin", "feat/main-1216"],
             "exit_code": fetch.returncode, "force_used": False,
             "output": fetch.stdout.decode("utf-8", "replace") if fetch.stdout else ""}]
push_command = ["git", "push", "origin", "HEAD:refs/heads/feat/main-1216"]
for attempt in range(1, 3):
    result = call(push_command)
    output = result.stdout.decode("utf-8", "replace")
    attempts.append({"attempt": attempt, "command": push_command, "exit_code": result.returncode,
                     "force_used": False, "output": output})
    if result.returncode == 0:
        break
    if attempt == 1:
        fetched = call(["git", "fetch", "origin", "feat/main-1216"])
        fetch_output = fetched.stdout.decode("utf-8", "replace")
        attempts.append({"attempt": "fetch-retry", "command": ["git", "fetch", "origin", "feat/main-1216"],
                         "exit_code": fetched.returncode, "force_used": False, "output": fetch_output})
        if fetched.returncode != 0:
            break
        remote_tip = subprocess.check_output(["git", "rev-parse", "refs/remotes/origin/feat/main-1216"], cwd=REPO, text=True).strip()
        if subprocess.run(["git", "merge-base", "--is-ancestor", remote_tip, commit], cwd=REPO,
                          creationflags=CREATE_NO_WINDOW).returncode != 0:
            attempts.append({"attempt": "stop", "reason": "remote advanced beyond local commit; no automatic merge/rebase"})
            break

final_remote = subprocess.check_output(["git", "rev-parse", "refs/remotes/origin/feat/main-1216"], cwd=REPO, text=True).strip()
if any(item.get("exit_code") == 0 and item.get("attempt") in (1, 2) for item in attempts):
    verify_fetch = call(["git", "fetch", "origin", "feat/main-1216"])
    attempts.append({"attempt": "post-push-verification-fetch", "command": ["git", "fetch", "origin", "feat/main-1216"],
                     "exit_code": verify_fetch.returncode, "force_used": False,
                     "output": verify_fetch.stdout.decode("utf-8", "replace")})
    if verify_fetch.returncode == 0:
        final_remote = subprocess.check_output(["git", "rev-parse", "refs/remotes/origin/feat/main-1216"], cwd=REPO, text=True).strip()
sent = any(item.get("exit_code") == 0 and item.get("attempt") in (1, 2) for item in attempts)
record = {"timestamp_local": datetime.datetime.now().astimezone().isoformat(), "branch": branch,
          "commit": commit, "prior_origin_tip": old_tip, "origin_tip_after": final_remote,
          "merge_base_before": common, "normal_push_only": True, "force_used": False,
          "history_preserved": preserved, "attempts": attempts, "pushed": sent and final_remote == commit}
folder = EVIDENCE / "push"
folder.mkdir(parents=True, exist_ok=True)
path = folder / (commit + ".json")
path.write_text(json.dumps(record, ensure_ascii=False, indent=2), encoding="utf-8")
print(json.dumps({"pushed": record["pushed"], "commit": commit, "origin_tip_after": final_remote,
                  "record": str(path), "force_used": False, "attempts": attempts}, ensure_ascii=False))
if not record["pushed"]:
    sys.exit(1)
