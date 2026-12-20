"""在 Session 1 的独立桌面验证拼版页故障隔离和四模式回放。"""

import argparse
import csv
import ctypes
from ctypes import wintypes
from datetime import datetime
import json
import os
from pathlib import Path
import subprocess
import sys
import time
import traceback
from uuid import uuid4
import xml.etree.ElementTree as xml
from zoneinfo import ZoneInfo, ZoneInfoNotFoundError


SCRIPT = Path(__file__).resolve()
REPO = SCRIPT.parents[2]
SESSION = 1
SYSTEM32 = Path(os.environ['SystemRoot']) / 'System32'
KERNEL = ctypes.WinDLL('kernel32', use_last_error=True)
KERNEL.ProcessIdToSessionId.argtypes = [wintypes.DWORD, ctypes.POINTER(wintypes.DWORD)]
KERNEL.ProcessIdToSessionId.restype = wintypes.BOOL
KERNEL.WaitForSingleObject.argtypes = [wintypes.HANDLE, wintypes.DWORD]
try:
    REPORT_ZONE = ZoneInfo('Asia/Shanghai')
except ZoneInfoNotFoundError as error:
    raise SystemExit('当前 Python 缺少 Asia/Shanghai 时区数据，请检查 tzdata。') from error


def now():
    return datetime.now(REPORT_ZONE).isoformat(timespec='seconds')


def session_id(pid):
    sid = wintypes.DWORD()
    if not KERNEL.ProcessIdToSessionId(pid, ctypes.byref(sid)):
        raise ctypes.WinError(ctypes.get_last_error())
    return sid.value


def save(path, value):
    tmp = path.with_suffix('.tmp')
    tmp.write_text(json.dumps(value, ensure_ascii=False, indent=2) + chr(10), encoding='utf-8')
    tmp.replace(path)


def desktop_name():
    from verify_watermark_ui import USER

    USER.GetThreadDesktop.argtypes = [wintypes.DWORD]
    USER.GetThreadDesktop.restype = wintypes.HANDLE
    USER.GetUserObjectInformationW.argtypes = [wintypes.HANDLE, ctypes.c_int, wintypes.LPVOID,
                                               wintypes.DWORD, wintypes.LPVOID]
    name = ctypes.create_unicode_buffer(256)
    handle = USER.GetThreadDesktop(KERNEL.GetCurrentThreadId())
    if not USER.GetUserObjectInformationW(handle, 2, name, ctypes.sizeof(name), None):
        raise ctypes.WinError(ctypes.get_last_error())
    return name.value


def stop_with_evidence(proc, timeout_ms, result):
    from verify_watermark_ui import KERNEL as process_api, stop

    process_api.GetExitCodeProcess.argtypes = [wintypes.HANDLE, ctypes.POINTER(wintypes.DWORD)]
    process_api.GetExitCodeProcess.restype = wintypes.BOOL
    result['processExitCode'] = None
    try:
        if process_api.WaitForSingleObject(proc.process, timeout_ms) == 0:
            code = wintypes.DWORD()
            if not process_api.GetExitCodeProcess(proc.process, ctypes.byref(code)):
                raise ctypes.WinError(ctypes.get_last_error())
            result['processExitCode'] = code.value
    finally:
        # stop 核验实际退出码并释放句柄。超时的进程也由它收尾。
        stop(proc, 0)
    if result['processExitCode'] is None:
        raise TimeoutError(f'隔离进程 PID {proc.pid} 未在时限内完成')


def run_isolated(args, result, *, replay_env=None):
    from verify_watermark_ui import USER, create_process, visible_windows

    name = 'MediaToolsModuleSplit_' + uuid4().hex
    desktop = USER.CreateDesktopW(name, None, None, 0, 0x01ff, None)
    if not desktop:
        raise ctypes.WinError(ctypes.get_last_error())
    try:
        if replay_env is None:
            env = {key: value for key, value in os.environ.items()
                   if not key.upper().startswith(('MEDIATOOLS_', 'MEDIA_TOOLS_'))}
            env.update(MEDIATOOLS_TEST_ROOT=str(args.out),
                       MEDIATOOLS_DIAGNOSTICS_DIRECTORY=str(args.out / 'StartupDiagnostics'),
                       MEDIA_TOOLS_DISABLE_UPDATES='1', MEDIA_TOOLS_TEST_NO_BOSSKEY='1')
            command = ([Path(sys.executable), SCRIPT, '--probe-child', '--out', args.out] if args.probe
                       else [args.exe, '--verify-photo-layout-fault', args.out])
        else:
            env = replay_env
            command = [args.exe]
        proc = create_process(name, command, env)
        result.update(desktop=name, processId=proc.pid, command=list(map(str, command)), processStart=now())
        try:
            result['processSession'] = session_id(proc.pid)
            if result['processSession'] != SESSION:
                raise RuntimeError('被测进程不在 Session 1')
            if not args.probe:
                deadline = time.monotonic() + min(20, args.timeout)
                while time.monotonic() < deadline:
                    windows = visible_windows(desktop, proc.pid)
                    if windows:
                        result['windowHandles'] = windows
                        break
                    if KERNEL.WaitForSingleObject(proc.process, 0) == 0:
                        break
                    time.sleep(0.1)
        finally:
            stop_with_evidence(proc, args.timeout * 1000, result)
        if args.probe:
            child = json.loads((args.out / 'probe-child.json').read_text(encoding='utf-8'))
            if (child['session'] != SESSION or child['desktop'] != name
                    or child['processId'] != proc.pid or result['workerDesktop'] == name):
                raise RuntimeError(f'隔离桌面记录不符 {child}')
        elif not result.get('windowHandles'):
            raise RuntimeError('独立桌面没有被测 WinUI 进程窗口')
    finally:
        USER.CloseDesktop(desktop)


def verify_fault_outputs(out):
    from PIL import Image, ImageChops

    result = out / 'fault-result.txt'
    if not result.is_file() or 'PASS_PHOTO_LAYOUT_FAULT' not in result.read_text(encoding='utf-8-sig'):
        raise RuntimeError(f'异常证伪标记缺失或失败：{result}')
    prompt = out / 'fault-prompt.png'
    after = out / 'after-navigation.png'
    with Image.open(prompt) as first, Image.open(after) as second:
        first.load()
        second.load()
        if first.width < 600 or first.height < 400 or second.width < 600 or second.height < 400:
            raise RuntimeError('真实 WinUI 截图尺寸异常')
        if ImageChops.difference(first.convert('RGB'), second.convert('RGB')).getbbox() is None:
            raise RuntimeError('故障提示和导航后截图完全相同')
    log_files = list((out / 'Logs').glob('*.log'))
    logs = '\n'.join(path.read_text(encoding='utf-8-sig') for path in log_files)
    if not log_files or 'PHOTO_LAYOUT_FAULT_PROBE' not in logs:
        raise RuntimeError(f'应用日志没有 PHOTO_LAYOUT_FAULT_PROBE：{out / "Logs"}')
    return {'result': str(result), 'prompt': str(prompt), 'afterNavigation': str(after),
            'appLogFiles': [str(path) for path in log_files], 'marker': 'PHOTO_LAYOUT_FAULT_PROBE'}


def verify_replay_outputs(out):
    from verify_photolayout_desktop import verify_outputs

    verify_log = out / 'verify.log'
    last_line = verify_log.read_text(encoding='utf-8-sig').rstrip().rsplit('\n', 1)[-1]
    expected = 'PASS_PHOTOLAYOUT_UI'
    if last_line != expected:
        timestamp, _, marker = last_line.partition(' ')
        if marker != expected:
            raise RuntimeError(f'拼版页自检末行缺少 {expected}，详见 {verify_log}')
        datetime.fromisoformat(timestamp)

    log_files = sorted((out / 'Logs').glob('*.log'))
    logs = '\n'.join(path.read_text(encoding='utf-8-sig') for path in log_files)
    suppression_count = logs.count('SUPPRESSED Explorer external desktop side effect')
    launch_count = logs.count('自动打开资源管理器并定位')
    fatal_count = logs.count('FATAL')
    if suppression_count != 1 or launch_count != 0 or fatal_count != 0:
        raise RuntimeError(f'回放日志不满足条件，Explorer 抑制 {suppression_count} 次、已启动 {launch_count} 次、'
                           f'FATAL {fatal_count} 条，详见 {out / "Logs"}')
    verify_outputs(out)
    return {'verifyLog': str(verify_log), 'appLogFiles': [str(path) for path in log_files],
            'explorerSuppressionCount': suppression_count, 'explorerLaunchCount': launch_count,
            'fatalCount': fatal_count}


def run_replay(args, result):
    from verify_photolayout_desktop import prepare

    app_env = prepare(args.out, 'Light')
    app_env['MEDIATOOLS_VERIFY_SUPPRESS_EXPLORER'] = '1'
    result['runner'] = str(REPO / 'tools/verify_photolayout_desktop.py')
    run_isolated(args, result, replay_env=app_env)
    result['replayEvidence'] = verify_replay_outputs(args.out)
    result['suppressedExplorer'] = True


def run_worker(args):
    mode = 'probe' if args.probe else 'four-modes' if args.replay_four_modes else 'fault'
    result = dict(started=now(), workerPid=os.getpid(), workerSession=session_id(os.getpid()), mode=mode)
    try:
        if result['workerSession'] != SESSION:
            raise RuntimeError('运行器不在 Session 1')
        result['workerDesktop'] = desktop_name()
        if args.replay_four_modes:
            run_replay(args, result)
        else:
            run_isolated(args, result)
            if not args.probe:
                result['faultEvidence'] = verify_fault_outputs(args.out)
        result['status'] = 'PASS'
    except Exception:
        result.update(status='FAIL', error=traceback.format_exc())
    result['finished'] = now()
    save(args.out / 'launcher.json', result)
    return 0 if result['status'] == 'PASS' else 1


def hidden(command, check=True):
    return subprocess.run(list(map(str, command)), check=check, capture_output=True, text=True,
                          encoding='mbcs', errors='replace', creationflags=subprocess.CREATE_NO_WINDOW)


def schedule_session_one(args):
    task_name = 'MediaTools-ModuleSplit-' + uuid4().hex
    pythonw = Path(sys.executable).with_name('pythonw.exe').resolve(strict=True)
    identity = hidden([SYSTEM32 / 'whoami.exe', '/user', '/fo', 'csv', '/nh']).stdout.strip()
    sid = next(csv.reader([identity]))[1]
    command_args = [SCRIPT, '--worker', '--out', args.out, '--timeout', args.timeout]
    command_args += ['--probe'] if args.probe else ['--exe', args.exe]
    if args.replay_four_modes:
        command_args.append('--replay-four-modes')
    ns = 'http://schemas.microsoft.com/windows/2004/02/mit/task'
    xml.register_namespace('', ns)
    task = xml.Element(f'{{{ns}}}Task', version='1.2')
    principal = xml.SubElement(xml.SubElement(task, 'Principals'), 'Principal', id='Interactive')
    xml.SubElement(principal, 'UserId').text = sid
    xml.SubElement(principal, 'LogonType').text = 'InteractiveToken'
    xml.SubElement(principal, 'RunLevel').text = 'LeastPrivilege'
    settings = xml.SubElement(task, 'Settings')
    xml.SubElement(settings, 'DisallowStartIfOnBatteries').text = 'false'
    xml.SubElement(settings, 'StopIfGoingOnBatteries').text = 'false'
    xml.SubElement(settings, 'Hidden').text = 'true'
    xml.SubElement(settings, 'ExecutionTimeLimit').text = f'PT{args.timeout + 50}S'
    action = xml.SubElement(xml.SubElement(task, 'Actions', Context='Interactive'), 'Exec')
    xml.SubElement(action, 'Command').text = str(pythonw)
    xml.SubElement(action, 'Arguments').text = subprocess.list2cmdline(list(map(str, command_args)))
    xml.SubElement(action, 'WorkingDirectory').text = str(REPO)
    task_xml = SCRIPT.parent / ('launch-task-' + uuid4().hex + '.xml')
    xml.ElementTree(task).write(task_xml, encoding='utf-16', xml_declaration=True)

    scheduler = SYSTEM32 / 'schtasks.exe'
    try:
        hidden([scheduler, '/Create', '/TN', task_name, '/XML', task_xml])
    finally:
        task_xml.unlink(missing_ok=True)
    try:
        hidden([scheduler, '/Run', '/TN', task_name])
        deadline = time.monotonic() + args.timeout + 45
        while time.monotonic() < deadline:
            if (args.out / 'launcher.json').is_file():
                return
            time.sleep(0.2)
        detail = hidden([scheduler, '/Query', '/TN', task_name, '/V', '/FO', 'LIST'], check=False)
        (args.out / 'scheduler-timeout.txt').write_text(detail.stdout + detail.stderr, encoding='utf-8')
        hidden([scheduler, '/End', '/TN', task_name], check=False)
        raise TimeoutError(f'未收到 Session {SESSION} 运行记录 {args.out}')
    finally:
        hidden([scheduler, '/Delete', '/TN', task_name, '/F'])


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    mode = parser.add_mutually_exclusive_group()
    mode.add_argument('--exe', type=Path, help='本工作树内的 Release x64 MediaTools.WinUI.exe')
    mode.add_argument('--probe', action='store_true', help='只验证 Session 1 隔离桌面启动')
    parser.add_argument('--out', type=Path, required=True, help='evidence/module-split 内的新目录')
    parser.add_argument('--timeout', type=int, default=65, help='被测进程退出超时，秒')
    parser.add_argument('--worker', action='store_true', help=argparse.SUPPRESS)
    parser.add_argument('--probe-child', action='store_true', help=argparse.SUPPRESS)
    parser.add_argument('--replay-four-modes', action='store_true',
                        help='通过仓内桌面回放验证四种拼版和导出，抑制 Explorer 外部桌面副作用')
    args = parser.parse_args()
    args.out = args.out.resolve()
    if SCRIPT.parent not in args.out.parents or args.timeout < 1:
        parser.error('输出目录必须位于 evidence/module-split 内，超时必须大于零')
    sys.dont_write_bytecode = True
    sys.path.insert(0, str(REPO / 'tools'))
    if args.probe_child:
        save(args.out / 'probe-child.json', dict(session=session_id(os.getpid()), processId=os.getpid(),
                                                desktop=desktop_name(), observed=now()))
        return 0
    if not args.probe and args.exe is None:
        parser.error('请指定 --exe 或 --probe')
    if args.probe and args.replay_four_modes:
        parser.error('--probe 不能与 --replay-four-modes 一起使用')
    if args.exe is not None:
        args.exe = args.exe.resolve(strict=True)
        if REPO not in args.exe.parents or args.exe.name != 'MediaTools.WinUI.exe':
            parser.error('请指定本工作树内的 MediaTools.WinUI.exe')
    if args.worker:
        return run_worker(args)

    args.out.mkdir(parents=True, exist_ok=False)
    try:
        if session_id(os.getpid()) == SESSION:
            worker_result = run_worker(args)
            if worker_result:
                return worker_result
        else:
            schedule_session_one(args)
    except subprocess.CalledProcessError as error:
        print(error.stdout + error.stderr, file=sys.stderr)
        raise
    record = json.loads((args.out / 'launcher.json').read_text(encoding='utf-8'))
    print(f'{record["status"]} Session {record["workerSession"]} {args.out / "launcher.json"}')
    if record['status'] != 'PASS':
        print(record['error'], file=sys.stderr)
        return 1
    return 0


if __name__ == '__main__':
    raise SystemExit(main())
