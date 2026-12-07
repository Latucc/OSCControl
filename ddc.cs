using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using System.Text;
using Microsoft.Win32;

namespace OscControl
{
    internal static class Native
    {
        [StructLayout(LayoutKind.Sequential)]
        public struct RECT { public int Left, Top, Right, Bottom; }

        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
        public struct MONITORINFOEX
        {
            public int cbSize;
            public RECT rcMonitor;
            public RECT rcWork;
            public uint dwFlags;
            [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)]
            public string szDevice;
        }

        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
        public struct PHYSICAL_MONITOR
        {
            public IntPtr hPhysicalMonitor;
            [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)]
            public string szPhysicalMonitorDescription;
        }

        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
        public struct DISPLAY_DEVICE
        {
            public int cb;
            [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)]
            public string DeviceName;
            [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)]
            public string DeviceString;
            public int StateFlags;
            [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)]
            public string DeviceID;
            [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)]
            public string DeviceKey;
        }

        public delegate bool MonitorEnumProc(IntPtr hMonitor, IntPtr hdc, IntPtr rect, IntPtr data);

        [DllImport("user32.dll")]
        public static extern bool EnumDisplayMonitors(IntPtr hdc, IntPtr rect, MonitorEnumProc proc, IntPtr data);

        [DllImport("user32.dll", CharSet = CharSet.Unicode)]
        public static extern bool GetMonitorInfo(IntPtr hMonitor, ref MONITORINFOEX info);

        [DllImport("user32.dll", CharSet = CharSet.Unicode)]
        public static extern bool EnumDisplayDevices(string device, uint index, ref DISPLAY_DEVICE info, uint flags);

        [DllImport("user32.dll")]
        public static extern bool SetProcessDPIAware();

        [DllImport("dxva2.dll", SetLastError = true)]
        public static extern bool GetNumberOfPhysicalMonitorsFromHMONITOR(IntPtr hMonitor, ref uint count);

        [DllImport("dxva2.dll", SetLastError = true)]
        public static extern bool GetPhysicalMonitorsFromHMONITOR(IntPtr hMonitor, uint count, [Out] PHYSICAL_MONITOR[] monitors);

        [DllImport("dxva2.dll", SetLastError = true)]
        public static extern bool GetVCPFeatureAndVCPFeatureReply(IntPtr handle, byte code, out uint type, out uint current, out uint maximum);

        [DllImport("dxva2.dll", SetLastError = true)]
        public static extern bool SetVCPFeature(IntPtr handle, byte code, uint value);

        [DllImport("dxva2.dll")]
        public static extern bool DestroyPhysicalMonitor(IntPtr handle);
    }

    internal sealed class MonitorInfo
    {
        public IntPtr Handle;
        public string Device;
        public string Model;
        public uint Current;
        public uint Maximum;

        /// <summary>生成显示器显示名称。</summary>
        public string Label()
        {
            return string.IsNullOrEmpty(Model) ? Device : Model + "  (" + Device + ")";
        }
    }

    internal static class Monitors
    {
        private const byte BrightnessCode = 0x10;
        private static readonly Dictionary<string, string> ModelCache = new Dictionary<string, string>();

        /// <summary>枚举支持 DDC/CI 亮度控制的显示器。</summary>
        public static List<MonitorInfo> Enumerate()
        {
            List<MonitorInfo> all = new List<MonitorInfo>();
            Native.EnumDisplayMonitors(IntPtr.Zero, IntPtr.Zero, delegate(IntPtr hMonitor, IntPtr hdc, IntPtr rect, IntPtr data)
            {
                Native.MONITORINFOEX info = new Native.MONITORINFOEX();
                info.cbSize = Marshal.SizeOf(typeof(Native.MONITORINFOEX));
                string device = "";
                if (Native.GetMonitorInfo(hMonitor, ref info)) device = info.szDevice;
                string hardware = "";
                Native.DISPLAY_DEVICE display = new Native.DISPLAY_DEVICE();
                display.cb = Marshal.SizeOf(typeof(Native.DISPLAY_DEVICE));
                if (device.Length > 0 && Native.EnumDisplayDevices(device, 0, ref display, 0)) hardware = display.DeviceID;
                uint count = 0;
                if (!Native.GetNumberOfPhysicalMonitorsFromHMONITOR(hMonitor, ref count) || count == 0) return true;
                Native.PHYSICAL_MONITOR[] physical = new Native.PHYSICAL_MONITOR[count];
                if (!Native.GetPhysicalMonitorsFromHMONITOR(hMonitor, count, physical)) return true;
                string model = ReadModel(hardware);
                for (int i = 0; i < physical.Length; i++)
                {
                    MonitorInfo monitor = new MonitorInfo();
                    monitor.Handle = physical[i].hPhysicalMonitor;
                    monitor.Device = device;
                    monitor.Model = model;
                    all.Add(monitor);
                }
                return true;
            }, IntPtr.Zero);
            List<MonitorInfo> supported = new List<MonitorInfo>();
            foreach (MonitorInfo monitor in all)
            {
                uint current, maximum;
                if (ReadVcp(monitor.Handle, BrightnessCode, out current, out maximum) && maximum > 0)
                {
                    monitor.Current = current;
                    monitor.Maximum = maximum;
                    supported.Add(monitor);
                }
                else Native.DestroyPhysicalMonitor(monitor.Handle);
            }
            return supported;
        }

        /// <summary>读取指定 VCP 的当前值与最大值。</summary>
        public static bool ReadVcp(IntPtr handle, byte code, out uint current, out uint maximum)
        {
            uint type;
            return Native.GetVCPFeatureAndVCPFeatureReply(handle, code, out type, out current, out maximum);
        }

        /// <summary>设置指定 VCP 的值。</summary>
        public static bool WriteVcp(IntPtr handle, byte code, uint value)
        {
            return Native.SetVCPFeature(handle, code, value);
        }

        /// <summary>释放物理显示器句柄。</summary>
        public static void Destroy(MonitorInfo monitor)
        {
            if (monitor != null && monitor.Handle != IntPtr.Zero) Native.DestroyPhysicalMonitor(monitor.Handle);
        }

        /// <summary>从注册表读取 EDID 并解析型号名。</summary>
        private static string ReadModel(string hardwareId)
        {
            string[] parts = hardwareId.Split('\\');
            if (parts.Length < 2) return "";
            if (ModelCache.ContainsKey(parts[1])) return ModelCache[parts[1]];
            string model = "";
            using (RegistryKey root = Registry.LocalMachine.OpenSubKey(@"SYSTEM\CurrentControlSet\Enum\DISPLAY\" + parts[1]))
            {
                if (root != null)
                {
                    foreach (string name in root.GetSubKeyNames())
                    {
                        using (RegistryKey parameters = root.OpenSubKey(name + @"\Device Parameters"))
                        {
                            if (parameters == null) continue;
                            byte[] edid = parameters.GetValue("EDID") as byte[];
                            if (edid != null && edid.Length >= 128)
                            {
                                model = ParseModel(edid);
                                break;
                            }
                        }
                    }
                }
            }
            ModelCache[parts[1]] = model;
            return model;
        }

        /// <summary>从 EDID 描述块提取型号名。</summary>
        private static string ParseModel(byte[] edid)
        {
            for (int i = 0; i < 4; i++)
            {
                int offset = 54 + i * 18;
                if (edid[offset] == 0 && edid[offset + 1] == 0 && edid[offset + 2] == 0 && edid[offset + 3] == 0xFC)
                {
                    string name = Encoding.ASCII.GetString(edid, offset + 5, 13);
                    int end = name.IndexOf('\n');
                    if (end >= 0) name = name.Substring(0, end);
                    return name.Trim();
                }
            }
            return "";
        }
    }

}
