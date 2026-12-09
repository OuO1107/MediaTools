"""按设备名称定位验收虚拟屏，拒绝把窗口放到物理屏。"""
import ctypes
import json
import subprocess
from ctypes import wintypes as w


class DisplayDevice(ctypes.Structure):
    _fields_ = [('cb', w.DWORD), ('DeviceName', w.WCHAR * 32),
                ('DeviceString', w.WCHAR * 128), ('StateFlags', w.DWORD),
                ('DeviceID', w.WCHAR * 128), ('DeviceKey', w.WCHAR * 128)]


class MonitorInfo(ctypes.Structure):
    _fields_ = [('cbSize', w.DWORD), ('monitor', w.RECT), ('work', w.RECT),
                ('flags', w.DWORD), ('device', w.WCHAR * 32)]


class WindowPlacement(ctypes.Structure):
    _fields_ = [('length', w.UINT), ('flags', w.UINT), ('showCmd', w.UINT),
                ('minPosition', w.POINT), ('maxPosition', w.POINT), ('normal', w.RECT)]


def restore_on_virtual_screen(hwnd):
    """经协调员明确批准的最小化窗口定位例外；不激活、不发送鼠标输入。"""
    display = virtual_display()
    user = ctypes.windll.user32
    handle = w.HWND(hwnd)
    assert user.IsIconic(handle), '仅允许此入口处理最小化窗口'
    foreground = user.GetForegroundWindow()
    left, top, right, bottom = display['work']
    placement = WindowPlacement()
    placement.length = ctypes.sizeof(placement)
    assert user.GetWindowPlacement(handle, ctypes.byref(placement))
    placement.flags = 0
    placement.showCmd = 4  # SW_SHOWNOACTIVATE
    placement.normal = w.RECT(left + 60, top + 60, left + 1830, top + 1260)
    assert user.SetWindowPlacement(handle, ctypes.byref(placement))
    rect = w.RECT()
    assert user.GetWindowRect(handle, ctypes.byref(rect))
    assert left <= rect.left < rect.right <= right and top <= rect.top < rect.bottom <= bottom
    assert user.GetForegroundWindow() == foreground, '前台窗口发生变化'
    return {'display': display, 'window_rect': [rect.left, rect.top, rect.right, rect.bottom],
            'method': 'approved SetWindowPlacement SW_SHOWNOACTIVATE', 'foreground_unchanged': True}


def virtual_display():
    user = ctypes.windll.user32
    ctypes.windll.user32.SetThreadDpiAwarenessContext(ctypes.c_void_p(-4))
    devices = {}
    query = 'Get-CimInstance -Namespace root/wmi -ClassName WmiMonitorID | ForEach-Object { [pscustomobject]@{ Instance=$_.InstanceName; Name= -join ($_.UserFriendlyName | Where-Object {$_ -ne 0} | ForEach-Object {[char]$_}) } } | ConvertTo-Json'
    names = json.loads(subprocess.check_output([r'C:\Program Files\PowerShell\7\pwsh.exe', '-NoProfile', '-Command', query], creationflags=subprocess.CREATE_NO_WINDOW))
    index = 0
    while True:
        adapter = DisplayDevice()
        adapter.cb = ctypes.sizeof(adapter)
        if not user.EnumDisplayDevicesW(None, index, ctypes.byref(adapter), 0):
            break
        monitor = DisplayDevice()
        monitor.cb = ctypes.sizeof(monitor)
        if user.EnumDisplayDevicesW(adapter.DeviceName, 0, ctypes.byref(monitor), 0):
            friendly = next((item['Name'] for item in names if monitor.DeviceID.split('\\')[1] in item['Instance']), monitor.DeviceString)
            devices[adapter.DeviceName] = {'name': friendly,
                                           'monitor_id': monitor.DeviceID,
                                           'device_id': adapter.DeviceID,
                                           'adapter': adapter.DeviceString}
        index += 1
    found = []
    callback_type = ctypes.WINFUNCTYPE(w.BOOL, w.HMONITOR, w.HDC, ctypes.POINTER(w.RECT), w.LPARAM)
    def callback(handle, dc, rect, data):
        info = MonitorInfo()
        info.cbSize = ctypes.sizeof(info)
        user.GetMonitorInfoW(handle, ctypes.byref(info))
        device = devices.get(info.device, {})
        if device.get('device_id', '').lower() == 'root\\mttvdd' and 'MTT1337' in device.get('monitor_id', '') and 'VDD by MTT' in device.get('name', ''):
            found.append(device | {'display': info.device, 'is_primary': bool(info.flags & 1),
                          'monitor': [info.monitor.left, info.monitor.top, info.monitor.right, info.monitor.bottom],
                          'work': [info.work.left, info.work.top,
                          info.work.right, info.work.bottom]})
        return True
    user.EnumDisplayMonitors(None, None, callback_type(callback), 0)
    assert len(found) == 1, f'未唯一定位 VDD by MTT：{devices}'
    return found[0]


if __name__ == '__main__':
    import json
    print(json.dumps(virtual_display(), ensure_ascii=False))
