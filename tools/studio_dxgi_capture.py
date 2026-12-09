"""按设备名和物理坐标选取 VDD 的 DXGI 输出，拒绝默认索引猜测。"""
import ctypes
from ctypes import wintypes as windows
import json
import uuid

from studio_virtual_display import virtual_display


class OutputDescription(ctypes.Structure):
    _fields_ = [('name', windows.WCHAR * 32), ('rect', windows.RECT),
                ('attached', windows.BOOL), ('rotation', windows.UINT), ('monitor', windows.HMONITOR)]


def invoke(pointer, slot, result_type, argument_types, *arguments):
    table = ctypes.cast(pointer, ctypes.POINTER(ctypes.POINTER(ctypes.c_void_p))).contents
    return ctypes.WINFUNCTYPE(result_type, ctypes.c_void_p, *argument_types)(table[slot])(pointer, *arguments)


def dxgi_outputs():
    identity = (ctypes.c_ubyte * 16).from_buffer_copy(uuid.UUID('7b7166ec-21c7-44ae-b21a-c9ae321ae369').bytes_le)
    factory = ctypes.c_void_p()
    result = ctypes.windll.dxgi.CreateDXGIFactory(ctypes.byref(identity), ctypes.byref(factory))
    assert result == 0, f'CreateDXGIFactory 失败：{result:#x}'
    outputs = []
    try:
        adapter_index = 0
        while True:
            adapter = ctypes.c_void_p()
            result = invoke(factory, 7, ctypes.c_long, [windows.UINT, ctypes.POINTER(ctypes.c_void_p)], adapter_index, ctypes.byref(adapter))
            if result & 0xffffffff == 0x887a0002:
                break
            assert result == 0, f'EnumAdapters 失败：{result:#x}'
            try:
                output_index = 0
                while True:
                    output = ctypes.c_void_p()
                    result = invoke(adapter, 7, ctypes.c_long, [windows.UINT, ctypes.POINTER(ctypes.c_void_p)], output_index, ctypes.byref(output))
                    if result & 0xffffffff == 0x887a0002:
                        break
                    assert result == 0, f'EnumOutputs 失败：{result:#x}'
                    try:
                        description = OutputDescription()
                        result = invoke(output, 7, ctypes.c_long, [ctypes.POINTER(OutputDescription)], ctypes.byref(description))
                        assert result == 0, f'GetDesc 失败：{result:#x}'
                        outputs.append({'adapter_idx': adapter_index, 'output_idx': output_index,
                            'device': description.name, 'attached': bool(description.attached),
                            'rect': [description.rect.left, description.rect.top, description.rect.right, description.rect.bottom]})
                    finally:
                        invoke(output, 2, windows.ULONG, [])
                    output_index += 1
            finally:
                invoke(adapter, 2, windows.ULONG, [])
            adapter_index += 1
    finally:
        invoke(factory, 2, windows.ULONG, [])
    return outputs


def capture_target(rect):
    display = virtual_display()
    outputs = dxgi_outputs()
    matches = [output for output in outputs if output['attached'] and output['device'] == display['display']
               and output['rect'] == display['monitor']]
    assert len(matches) == 1, f'VDD 与 DXGI 未唯一匹配：{outputs}'
    selected = matches[0]
    left, top, right, bottom = rect
    origin_x, origin_y, edge_x, edge_y = selected['rect']
    assert origin_x <= left < right <= edge_x and origin_y <= top < bottom <= edge_y, '采集区域越出 VDD'
    return selected | {'display': display, 'all_outputs': outputs,
        'offset_x': left - origin_x, 'offset_y': top - origin_y,
        'width': right - left, 'height': bottom - top}


def capture_arguments(target):
    source = (f"ddagrab=output_idx={target['output_idx']}:framerate=60:dup_frames=0:draw_mouse=0:"
              f"offset_x={target['offset_x']}:offset_y={target['offset_y']}:video_size={target['width']}x{target['height']}")
    return ['-init_hw_device', f"d3d11va=desktop:{target['adapter_idx']}", '-filter_hw_device', 'desktop',
            '-filter_complex', source, '-an', '-c:v', 'h264_nvenc', '-preset', 'p1', '-tune', 'll',
            '-rc', 'constqp', '-qp', '18', '-bf', '0', '-fps_mode', 'passthrough', '-enc_time_base', '1:1000000']


if __name__ == '__main__':
    print(json.dumps(capture_target(virtual_display()['monitor']), ensure_ascii=False, indent=2))
