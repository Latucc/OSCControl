import argparse
import ctypes
import sys
from ctypes import wintypes

VCP_BRIGHTNESS = 0x10

user32 = ctypes.WinDLL('user32', use_last_error=True)
dxva2 = ctypes.WinDLL('dxva2', use_last_error=True)


class PHYSICAL_MONITOR(ctypes.Structure):
    _fields_ = [('hPhysicalMonitor', wintypes.HANDLE),
                ('szPhysicalMonitorDescription', wintypes.WCHAR * 128)]


class MONITORINFOEXW(ctypes.Structure):
    _fields_ = [('cbSize', wintypes.DWORD), ('rcMonitor', wintypes.RECT),
                ('rcWork', wintypes.RECT), ('dwFlags', wintypes.DWORD),
                ('szDevice', wintypes.WCHAR * 32)]


class DISPLAY_DEVICEW(ctypes.Structure):
    _fields_ = [('cb', wintypes.DWORD), ('DeviceName', wintypes.WCHAR * 32),
                ('DeviceString', wintypes.WCHAR * 128), ('StateFlags', wintypes.DWORD),
                ('DeviceID', wintypes.WCHAR * 128), ('DeviceKey', wintypes.WCHAR * 128)]


MONITORENUMPROC = ctypes.WINFUNCTYPE(wintypes.BOOL, wintypes.HMONITOR, wintypes.HDC,
                                     ctypes.POINTER(wintypes.RECT), wintypes.LPARAM)
user32.EnumDisplayMonitors.argtypes = [wintypes.HDC, ctypes.c_void_p, MONITORENUMPROC, wintypes.LPARAM]
user32.GetMonitorInfoW.argtypes = [wintypes.HMONITOR, ctypes.POINTER(MONITORINFOEXW)]
user32.EnumDisplayDevicesW.argtypes = [wintypes.LPCWSTR, wintypes.DWORD, ctypes.POINTER(DISPLAY_DEVICEW), wintypes.DWORD]
dxva2.GetNumberOfPhysicalMonitorsFromHMONITOR.argtypes = [wintypes.HMONITOR, ctypes.POINTER(wintypes.DWORD)]
dxva2.GetPhysicalMonitorsFromHMONITOR.argtypes = [wintypes.HMONITOR, wintypes.DWORD, ctypes.POINTER(PHYSICAL_MONITOR)]
dxva2.GetVCPFeatureAndVCPFeatureReply.argtypes = [wintypes.HANDLE, wintypes.BYTE, ctypes.POINTER(wintypes.DWORD),
                                                  ctypes.POINTER(wintypes.DWORD), ctypes.POINTER(wintypes.DWORD)]
dxva2.SetVCPFeature.argtypes = [wintypes.HANDLE, wintypes.BYTE, wintypes.DWORD]
dxva2.DestroyPhysicalMonitor.argtypes = [wintypes.HANDLE]


def read_edid(device_id):
    """从注册表读取 EDID 并解析厂商与型号名。"""
    import winreg
    parts = device_id.split('\\')
    if len(parts) < 2:
        return '', ''
    data = None
    for cls in ('DISPLAY', 'MONITOR'):
        try:
            root = winreg.OpenKey(winreg.HKEY_LOCAL_MACHINE,
                                  f'SYSTEM\\CurrentControlSet\\Enum\\{cls}\\{parts[1]}')
        except OSError:
            continue
        index = 0
        while data is None:
            try:
                instance = winreg.EnumKey(root, index)
            except OSError:
                break
            index += 1
            try:
                with winreg.OpenKey(root, instance + '\\Device Parameters') as k:
                    data = winreg.QueryValueEx(k, 'EDID')[0]
            except OSError:
                pass
        if data:
            break
    if not data or len(data) < 128:
        return '', ''
    value = data[8] << 8 | data[9]
    mfg = ''.join(chr(64 + ((value >> s) & 0x1f)) for s in (10, 5, 0))
    name = ''
    for off in (54, 72, 90, 108):
        block = data[off:off + 18]
        if len(block) == 18 and block[:3] == b'\x00\x00\x00' and block[3] == 0xfc:
            name = block[5:18].split(b'\x0a')[0].decode('ascii', 'ignore').strip()
            break
    return mfg, name


def enumerate_monitors():
    """枚举所有物理显示器并返回句柄与型号信息。"""
    monitors = []

    @MONITORENUMPROC
    def callback(hmonitor, hdc, rect, lparam):
        info = MONITORINFOEXW()
        info.cbSize = ctypes.sizeof(info)
        device = ''
        hardware = ''
        if user32.GetMonitorInfoW(hmonitor, ctypes.byref(info)):
            device = info.szDevice
            dd = DISPLAY_DEVICEW()
            dd.cb = ctypes.sizeof(dd)
            if user32.EnumDisplayDevicesW(device, 0, ctypes.byref(dd), 0):
                hardware = dd.DeviceID
        count = wintypes.DWORD()
        if not dxva2.GetNumberOfPhysicalMonitorsFromHMONITOR(hmonitor, ctypes.byref(count)) or not count.value:
            return True
        array = (PHYSICAL_MONITOR * count.value)()
        if not dxva2.GetPhysicalMonitorsFromHMONITOR(hmonitor, count.value, array):
            return True
        mfg, model = read_edid(hardware) if hardware else ('', '')
        for i in range(count.value):
            monitors.append({'handle': array[i].hPhysicalMonitor,
                             'desc': array[i].szPhysicalMonitorDescription,
                             'device': device, 'mfg': mfg, 'model': model,
                             'hardware': hardware})
        return True

    user32.EnumDisplayMonitors(None, None, callback, 0)
    for i, m in enumerate(monitors):
        m['index'] = i + 1
    return monitors


def get_vcp(handle, code):
    """读取指定 VCP 代码的当前值与最大值。"""
    vcp_type, current, maximum = wintypes.DWORD(), wintypes.DWORD(), wintypes.DWORD()
    if not dxva2.GetVCPFeatureAndVCPFeatureReply(handle, code, ctypes.byref(vcp_type),
                                                 ctypes.byref(current), ctypes.byref(maximum)):
        raise OSError(ctypes.get_last_error(), f'读取 VCP 0x{code:02X} 失败')
    return current.value, maximum.value


def set_vcp(handle, code, value):
    """设置指定 VCP 代码的值。"""
    if not dxva2.SetVCPFeature(handle, code, value):
        raise OSError(ctypes.get_last_error(), f'设置 VCP 0x{code:02X} 失败')


def monitor_label(m):
    """生成显示器显示名称。"""
    name = m['model'] or m['desc']
    return f"#{m['index']} {name} ({m['device']}, {m['mfg']})"


def find_monitors(monitors, args):
    """按参数筛选目标显示器。"""
    if args.monitor:
        chosen = [m for m in monitors if m['index'] == args.monitor]
        if not chosen:
            sys.exit(f'未找到显示器 #{args.monitor}')
        return chosen
    capable = []
    for m in monitors:
        try:
            get_vcp(m['handle'], VCP_BRIGHTNESS)
            capable.append(m)
        except OSError:
            pass
    if not capable:
        sys.exit('没有支持 DDC/CI 亮度控制的显示器')
    return capable if args.all else [capable[0]]


def cmd_list(monitors, args):
    """列出显示器及其亮度状态。"""
    if not monitors:
        print('未检测到显示器')
        return
    for m in monitors:
        try:
            current, maximum = get_vcp(m['handle'], VCP_BRIGHTNESS)
            state = f'亮度 {current}/{maximum}'
        except OSError:
            state = '不支持 DDC/CI'
        print(f"{monitor_label(m)}  {state}")


def cmd_brightness(monitors, args):
    """读取或调整亮度。"""
    targets = find_monitors(monitors, args)
    for m in targets:
        try:
            current, maximum = get_vcp(m['handle'], VCP_BRIGHTNESS)
            if args.value is None:
                print(f'{monitor_label(m)}  亮度 {current}/{maximum}')
                continue
            text = args.value.strip()
            if text[:1] in '+-':
                value = current + int(text)
            else:
                value = int(text)
            value = max(0, min(maximum, value))
            set_vcp(m['handle'], VCP_BRIGHTNESS, value)
            print(f'{monitor_label(m)}  亮度 {current} -> {value}/{maximum}')
        except OSError as e:
            print(f'{monitor_label(m)}  {e}')


def main():
    """解析命令行并分发命令。"""
    options = argparse.ArgumentParser(add_help=False)
    options.add_argument('-m', '--monitor', type=int, default=argparse.SUPPRESS, help='显示器编号')
    options.add_argument('-a', '--all', action='store_true', default=argparse.SUPPRESS, help='操作所有支持的显示器')
    parser = argparse.ArgumentParser(description='LG 显示器 DDC/CI 控制工具')
    parser.add_argument('-m', '--monitor', type=int, help='显示器编号')
    parser.add_argument('-a', '--all', action='store_true', help='操作所有支持的显示器')
    sub = parser.add_subparsers(dest='command', required=True)
    sub.add_parser('list', parents=[options], help='列出显示器')
    p = sub.add_parser('brightness', parents=[options], help='读取或设置亮度')
    p.add_argument('value', nargs='?', help='目标亮度 0-100，或 +N/-N 相对调整')
    args = parser.parse_args()
    args.monitor = getattr(args, 'monitor', None)
    args.all = getattr(args, 'all', False)
    monitors = enumerate_monitors()
    try:
        if args.command == 'list':
            cmd_list(monitors, args)
        else:
            cmd_brightness(monitors, args)
    finally:
        for m in monitors:
            dxva2.DestroyPhysicalMonitor(m['handle'])


if __name__ == '__main__':
    main()
