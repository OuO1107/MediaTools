"""保留原生异常和调试输出；最小化启动，只在本项目证据目录落盘。"""
import ctypes
from ctypes import wintypes as w
from datetime import datetime
import json
import os
from pathlib import Path
import time

ROOT = Path(__file__).resolve().parents[1]
OUT = ROOT / '.git/studio-final/startup-native.json'
kernel = ctypes.WinDLL('kernel32', use_last_error=True)


class StartupInfo(ctypes.Structure):
    _fields_ = [('cb', w.DWORD), ('reserved', w.LPWSTR), ('desktop', w.LPWSTR),
                ('title', w.LPWSTR), ('x', w.DWORD), ('y', w.DWORD), ('cx', w.DWORD),
                ('cy', w.DWORD), ('chars_x', w.DWORD), ('chars_y', w.DWORD),
                ('fill', w.DWORD), ('flags', w.DWORD), ('show', w.WORD),
                ('reserved_size', w.WORD), ('reserved_ptr', ctypes.c_void_p),
                ('stdin', w.HANDLE), ('stdout', w.HANDLE), ('stderr', w.HANDLE)]


class ProcessInfo(ctypes.Structure):
    _fields_ = [('process', w.HANDLE), ('thread', w.HANDLE), ('pid', w.DWORD), ('tid', w.DWORD)]


class DebugEvent(ctypes.Structure):
    _fields_ = [('code', w.DWORD), ('pid', w.DWORD), ('tid', w.DWORD),
                ('padding', w.DWORD), ('data', ctypes.c_ubyte * 160)]


kernel.CreateProcessW.argtypes = [w.LPCWSTR, w.LPWSTR, ctypes.c_void_p, ctypes.c_void_p,
    w.BOOL, w.DWORD, ctypes.c_void_p, w.LPCWSTR, ctypes.POINTER(StartupInfo), ctypes.POINTER(ProcessInfo)]
kernel.ReadProcessMemory.argtypes = [w.HANDLE, ctypes.c_void_p, ctypes.c_void_p, ctypes.c_size_t, ctypes.c_void_p]
kernel.CloseHandle.argtypes = [w.HANDLE]


def main():
    from studio_virtual_display import virtual_display
    left, top, _, _ = virtual_display()['work']
    os.environ['MEDIATOOLS_INITIAL_RECT'] = f'{left + 60},{top + 60},1770,1200'
    executable = ROOT / 'winui/src/MediaTools.WinUI/bin/x64/Debug/net10.0-windows10.0.26100.0/win-x64/MediaTools.WinUI.exe'
    startup = StartupInfo(cb=ctypes.sizeof(StartupInfo), flags=1, show=7)
    process = ProcessInfo()
    assert kernel.CreateProcessW(str(executable), None, None, None, False, 2, None,
        str(executable.parent), ctypes.byref(startup), ctypes.byref(process)), ctypes.get_last_error()
    events = []

    def read(address, length):
        buffer = ctypes.create_string_buffer(length)
        if not address or not kernel.ReadProcessMemory(process.process, address, buffer, length, None):
            return b''
        return buffer.raw

    deadline = time.monotonic() + 25
    while time.monotonic() < deadline:
        event = DebugEvent()
        if not kernel.WaitForDebugEvent(ctypes.byref(event), 500):
            continue
        data = bytes(event.data)
        continuation = 0x10002
        if event.code == 1:
            code = int.from_bytes(data[:4], 'little')
            events.append({'exception': hex(code), 'first_chance': int.from_bytes(data[152:156], 'little')})
            continuation = 0x10002 if code == 0x80000003 else 0x80010001
            if code == 0xc000027b:
                pointers = int.from_bytes(data[32:40], 'little')
                count = int.from_bytes(data[40:48], 'little')
                records = read(pointers, min(count, 20) * 8)
                for offset in range(0, len(records), 8):
                    record = read(int.from_bytes(records[offset:offset+8], 'little'), 56)
                    events.append({'stowed': record.hex()})
                    if len(record) >= 24 and int.from_bytes(record[12:16], 'little') & 3 == 2:
                        message = read(int.from_bytes(record[16:24], 'little'), 2048)
                        events.append({'message': message.decode('utf-16-le', errors='replace').split('\0')[0]})
        elif event.code == 8:
            address = int.from_bytes(data[:8], 'little')
            unicode = int.from_bytes(data[8:10], 'little')
            length = int.from_bytes(data[10:12], 'little')
            message = read(address, min(length, 16000) * (2 if unicode else 1))
            events.append({'debug': message.decode('utf-16-le' if unicode else 'utf-8', errors='replace').rstrip('\0')})
        elif event.code == 5:
            events.append({'exit': hex(int.from_bytes(data[:4], 'little'))})
        kernel.ContinueDebugEvent(event.pid, event.tid, continuation)
        if event.code == 5:
            break
    else:
        kernel.DebugActiveProcessStop(process.pid)
        events.append({'still_running_pid': process.pid})
    kernel.CloseHandle(process.thread)
    kernel.CloseHandle(process.process)
    OUT.parent.mkdir(parents=True, exist_ok=True)
    OUT.write_text(json.dumps({'at': datetime.now().astimezone().isoformat(), 'pid': process.pid,
        'events': events}, ensure_ascii=False, indent=2), encoding='utf-8')
    print(OUT)
    for event in events:
        if 'debug' in event or 'message' in event or 'stowed' in event or 'exit' in event:
            print(event)


if __name__ == '__main__':
    main()
