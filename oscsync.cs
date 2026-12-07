using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.IO;
using System.Management;
using System.Runtime.InteropServices;
using System.Windows.Forms;
using Microsoft.Win32;

namespace OscControl
{
    internal sealed class TrayContext : ApplicationContext
    {
        private const string RunKey = @"Software\Microsoft\Windows\CurrentVersion\Run";
        private const string RunName = "OSCControlSync";
        private readonly NotifyIcon tray;
        private readonly Icon icon;
        private readonly IntPtr iconHandle;
        private readonly Timer timer;
        private readonly MenuItem followItem;
        private readonly MenuItem autoStartItem;
        private readonly BrightnessPopup popup;
        private readonly System.Threading.EventWaitHandle showEvent;
        private readonly List<MonitorInfo> monitors = new List<MonitorInfo>();
        private readonly object monitorLock = new object();
        private readonly float scale;
        private volatile bool following = true;
        private bool autoStart = true;
        private int manualValue;
        private int lastScan;
        private double builtInMaxNits = 500;
        private double externalMaxNits = 300;
        private readonly ManagementEventWatcher watcher;

        /// <summary>初始化托盘同步程序。</summary>
        public TrayContext(bool openPopup, System.Threading.EventWaitHandle showEvent)
        {
            this.showEvent = showEvent;
            LoadConfig();
            using (Graphics graphics = Graphics.FromHwnd(IntPtr.Zero)) scale = graphics.DpiX / 96f;
            iconHandle = CreateIconHandle();
            using (Icon source = Icon.FromHandle(iconHandle)) icon = (Icon)source.Clone();
            tray = new NotifyIcon();
            tray.Icon = icon;
            tray.Text = "LG 亮度同步";
            tray.Visible = true;
            tray.MouseClick += TrayClick;
            followItem = new MenuItem("跟随系统", ToggleFollow);
            followItem.Checked = following;
            autoStartItem = new MenuItem("开机自启", ToggleAutoStart);
            autoStartItem.Checked = autoStart;
            ApplyAutoStartSetting();
            MenuItem exitItem = new MenuItem("退出", delegate { ExitThread(); });
            tray.ContextMenu = new ContextMenu(new MenuItem[] { followItem, new MenuItem("-"), autoStartItem, new MenuItem("-"), exitItem });
            popup = new BrightnessPopup(this, scale);
            timer = new Timer();
            timer.Interval = 500;
            timer.Tick += Tick;
            try
            {
                watcher = new ManagementEventWatcher(new ManagementScope("root\\WMI"),
                    new WqlEventQuery("SELECT * FROM WmiMonitorBrightnessEvent"));
                watcher.EventArrived += BrightnessArrived;
                watcher.Start();
                Log("watcher started");
            }
            catch (Exception ex)
            {
                Log("watcher failed: " + ex.Message);
            }
            timer.Start();
            if (openPopup) ShowPopup();
        }

        /// <summary>接收 WMI 亮度事件并直接写入显示器。</summary>
        private void BrightnessArrived(object sender, EventArrivedEventArgs e)
        {
            try
            {
                object value = e.NewEvent["Brightness"];
                if (value == null) return;
                int brightness = Convert.ToInt32(value);
                if (!following) return;
                if (!Apply(MapBrightness(brightness))) Log("event write failed " + brightness);
            }
            catch (Exception ex)
            {
                Log(ex.ToString());
            }
        }

        /// <summary>定时扫描显示器并处理面板显示请求。</summary>
        private void Tick(object sender, EventArgs e)
        {
            try
            {
                if (showEvent.WaitOne(0)) ShowPopup();
                if (monitors.Count == 0 && Environment.TickCount - lastScan > 5000)
                {
                    lastScan = Environment.TickCount;
                    ScanMonitors();
                }
            }
            catch (Exception ex)
            {
                Log(ex.ToString());
            }
        }

        /// <summary>重新扫描支持 DDC/CI 的外接显示器。</summary>
        private void ScanMonitors()
        {
            List<MonitorInfo> found = Monitors.Enumerate();
            lock (monitorLock)
            {
                foreach (MonitorInfo monitor in monitors) Monitors.Destroy(monitor);
                monitors.Clear();
                monitors.AddRange(found);
            }
            Log("monitors: " + found.Count);
            foreach (MonitorInfo monitor in found)
                Log("  " + monitor.Device + " model=" + monitor.Model + " max=" + monitor.Maximum + " cur=" + monitor.Current);
        }

        /// <summary>把百分比亮度写入所有外接显示器。</summary>
        private bool Apply(int percent)
        {
            bool success = true;
            lock (monitorLock)
            {
                foreach (MonitorInfo monitor in monitors)
                {
                    uint maximum = monitor.Maximum == 0 ? 100 : monitor.Maximum;
                    uint value = (uint)Math.Round(percent * (double)maximum / 100.0);
                    if (!Monitors.WriteVcp(monitor.Handle, 0x10, value))
                    {
                        Log("write failed on " + monitor.Device);
                        success = false;
                    }
                }
            }
            return success;
        }

        /// <summary>写入亮度。</summary>
        public void ManualChanged(int percent)
        {
            if (monitors.Count == 0)
            {
                ScanMonitors();
                if (monitors.Count == 0)
                {
                    Log("no monitor for manual");
                    return;
                }
            }
            manualValue = percent;
            if (!Apply(percent))
            {
                Log("manual write failed");
                return;
            }
            Log("manual set " + percent);
        }

        /// <summary>打开跟随系统并立即同步当前亮度。</summary>
        public void ResumeFollowing()
        {
            int current = ReadSystemBrightness();
            if (current < 0)
            {
                Log("WMI read failed");
                return;
            }
            following = true;
            if (monitors.Count == 0) ScanMonitors();
            if (monitors.Count == 0)
            {
                Log("no monitor for follow");
                return;
            }
            if (!Apply(MapBrightness(current)))
            {
                Log("follow write failed");
                return;
            }
            Log("follow on at " + current);
        }

        /// <summary>显示亮度调节滑条。</summary>
        public void ShowPopup()
        {
            if (monitors.Count == 0) ScanMonitors();
            if (monitors.Count == 0)
            {
                Log("no monitor for popup");
                return;
            }
            int value = manualValue;
            lock (monitorLock)
            {
                uint current, maximum;
                if (Monitors.ReadVcp(monitors[0].Handle, 0x10, out current, out maximum) && maximum > 0)
                    value = (int)Math.Round(current * 100.0 / maximum);
            }
            if (value < 0) value = 0;
            manualValue = value;
            popup.ShowPanel(value);
        }

        /// <summary>读取配置文件。</summary>
        private void LoadConfig()
        {
            try
            {
                string path = Path.Combine(Application.StartupPath, "OSCControl.ini");
                if (!File.Exists(path))
                {
                    SaveConfig();
                    Log("config created");
                    return;
                }
                foreach (string line in File.ReadAllLines(path))
                {
                    string text = line.Trim();
                    if (text.Length == 0 || text.StartsWith(";") || text.StartsWith("#") || text.StartsWith("[")) continue;
                    int index = text.IndexOf('=');
                    if (index <= 0) continue;
                    string key = text.Substring(0, index).Trim();
                    double number;
                    if (!double.TryParse(text.Substring(index + 1).Trim(), out number)) continue;
                    if (string.Equals(key, "Follow", StringComparison.OrdinalIgnoreCase)) following = number != 0;
                    else if (string.Equals(key, "AutoStart", StringComparison.OrdinalIgnoreCase)) autoStart = number != 0;
                    else if (string.Equals(key, "BuiltInMaxNits", StringComparison.OrdinalIgnoreCase))
                    {
                        if (number > 0) builtInMaxNits = number;
                    }
                    else if (string.Equals(key, "ExternalMaxNits", StringComparison.OrdinalIgnoreCase))
                    {
                        if (number > 0) externalMaxNits = number;
                    }
                }
                Log("config follow=" + following + " autostart=" + autoStart + " builtin=" + builtInMaxNits + " external=" + externalMaxNits);
            }
            catch (Exception ex)
            {
                Log("config: " + ex.Message);
            }
        }

        /// <summary>保存配置文件。</summary>
        private void SaveConfig()
        {
            try
            {
                string path = Path.Combine(Application.StartupPath, "OSCControl.ini");
                File.WriteAllText(path,
                    "[General]\r\n" +
                    "Follow=" + (following ? 1 : 0) + "\r\n" +
                    "AutoStart=" + (autoStart ? 1 : 0) + "\r\n" +
                    "[Luminance]\r\n" +
                    "BuiltInMaxNits=" + builtInMaxNits + "\r\n" +
                    "ExternalMaxNits=" + externalMaxNits + "\r\n");
            }
            catch (Exception ex)
            {
                Log("config save: " + ex.Message);
            }
        }

        /// <summary>按配置写入或删除开机自启项。</summary>
        private void ApplyAutoStartSetting()
        {
            try
            {
                using (RegistryKey key = Registry.CurrentUser.OpenSubKey(RunKey, true))
                {
                    if (key == null) return;
                    if (autoStart)
                    {
                        string expected = "\"" + Application.ExecutablePath + "\"";
                        if (!string.Equals(key.GetValue(RunName) as string, expected, StringComparison.OrdinalIgnoreCase))
                            key.SetValue(RunName, expected);
                    }
                    else
                    {
                        key.DeleteValue(RunName, false);
                    }
                }
            }
            catch (Exception ex)
            {
                Log("autostart: " + ex.Message);
            }
        }

        /// <summary>按屏幕最大亮度把内置屏百分比换算为外接屏百分比。</summary>
        private int MapBrightness(int builtInPercent)
        {
            if (externalMaxNits <= 0) return builtInPercent;
            double ratio = builtInPercent / 100.0 * builtInMaxNits / externalMaxNits;
            if (ratio > 1) ratio = 1;
            if (ratio < 0) ratio = 0;
            return (int)Math.Round(ratio * 100);
        }

        /// <summary>读取 Windows 内置显示器当前亮度。</summary>
        private static int ReadSystemBrightness()
        {
            try
            {
                using (ManagementObjectSearcher searcher = new ManagementObjectSearcher(
                    "root\\WMI", "SELECT CurrentBrightness FROM WmiMonitorBrightness"))
                using (ManagementObjectCollection results = searcher.Get())
                {
                    foreach (ManagementObject item in results)
                    {
                        using (item)
                        {
                            object value = item["CurrentBrightness"];
                            if (value != null) return Convert.ToInt32(value);
                        }
                    }
                }
            }
            catch (Exception ex)
            {
                Log("WMI: " + ex.Message);
            }
            return -1;
        }

        /// <summary>处理托盘图标左键点击。</summary>
        private void TrayClick(object sender, MouseEventArgs e)
        {
            if (e.Button == MouseButtons.Left) ShowPopup();
        }

        /// <summary>切换跟随系统开关。</summary>
        private void ToggleFollow(object sender, EventArgs e)
        {
            bool enable = !followItem.Checked;
            followItem.Checked = enable;
            following = enable;
            SaveConfig();
            if (enable) ResumeFollowing();
            else Log("follow off");
        }

        /// <summary>切换开机自启。</summary>
        private void ToggleAutoStart(object sender, EventArgs e)
        {
            autoStart = !autoStartItem.Checked;
            autoStartItem.Checked = autoStart;
            SaveConfig();
            ApplyAutoStartSetting();
        }

        /// <summary>写入诊断日志。</summary>
        private static void Log(string text)
        {
            try
            {
                string directory = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "OSCControl");
                Directory.CreateDirectory(directory);
                File.AppendAllText(Path.Combine(directory, "sync.log"), DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss ") + text + Environment.NewLine);
            }
            catch
            {
            }
        }

        /// <summary>生成托盘的太阳图标。</summary>
        private static IntPtr CreateIconHandle()
        {
            using (Bitmap bitmap = new Bitmap(32, 32))
            {
                using (Graphics graphics = Graphics.FromImage(bitmap))
                {
                    graphics.SmoothingMode = SmoothingMode.AntiAlias;
                    graphics.Clear(Color.Transparent);
                    Color color = Color.FromArgb(245, 158, 11);
                    using (SolidBrush brush = new SolidBrush(color)) graphics.FillEllipse(brush, 9, 9, 14, 14);
                    using (Pen pen = new Pen(color, 2.5f))
                    {
                        for (int i = 0; i < 8; i++)
                        {
                            double angle = i * Math.PI / 4;
                            float cos = (float)Math.Cos(angle);
                            float sin = (float)Math.Sin(angle);
                            graphics.DrawLine(pen, 16 + cos * 10f, 16 + sin * 10f, 16 + cos * 14.5f, 16 + sin * 14.5f);
                        }
                    }
                }
                return bitmap.GetHicon();
            }
        }

        /// <summary>退出前释放资源。</summary>
        protected override void ExitThreadCore()
        {
            timer.Stop();
            timer.Dispose();
            if (watcher != null)
            {
                try
                {
                    watcher.Stop();
                    watcher.Dispose();
                }
                catch
                {
                }
            }
            popup.Dispose();
            tray.Visible = false;
            tray.Dispose();
            icon.Dispose();
            DestroyIcon(iconHandle);
            foreach (MonitorInfo monitor in monitors) Monitors.Destroy(monitor);
            base.ExitThreadCore();
        }

        [DllImport("user32.dll")]
        private static extern bool DestroyIcon(IntPtr handle);
    }

    internal sealed class BrightnessPopup : Form
    {
        private const int WsExLayered = 0x80000;
        private const int WsExToolWindow = 0x80;
        private const int UlwAlpha = 2;
        private const byte AcSrcAlpha = 1;

        [StructLayout(LayoutKind.Sequential)]
        private struct NativePoint { public int X; public int Y; }

        [StructLayout(LayoutKind.Sequential)]
        private struct NativeSize { public int CX; public int CY; }

        [StructLayout(LayoutKind.Sequential, Pack = 1)]
        private struct BlendFunction
        {
            public byte BlendOp;
            public byte BlendFlags;
            public byte SourceConstantAlpha;
            public byte AlphaFormat;
        }

        [DllImport("user32.dll")] private static extern IntPtr GetDC(IntPtr hWnd);
        [DllImport("user32.dll")] private static extern int ReleaseDC(IntPtr hWnd, IntPtr hDC);
        [DllImport("gdi32.dll")] private static extern IntPtr CreateCompatibleDC(IntPtr hDC);
        [DllImport("gdi32.dll")] private static extern bool DeleteDC(IntPtr hDC);
        [DllImport("gdi32.dll")] private static extern IntPtr SelectObject(IntPtr hDC, IntPtr hObject);
        [DllImport("gdi32.dll")] private static extern bool DeleteObject(IntPtr hObject);
        [DllImport("user32.dll")] private static extern bool UpdateLayeredWindow(IntPtr hwnd, IntPtr hdcDst,
            ref NativePoint pptDst, ref NativeSize psize, IntPtr hdcSrc, ref NativePoint pptSrc,
            int crKey, ref BlendFunction pblend, int dwFlags);

        private readonly TrayContext context;
        private readonly float scale;
        private readonly int width;
        private readonly int height;
        private readonly Timer applyTimer;
        private readonly Timer dragTimer;
        private int current;
        private bool dragging;
        private bool dirty;

        /// <summary>初始化透明滑条面板。</summary>
        public BrightnessPopup(TrayContext context, float scale)
        {
            this.context = context;
            this.scale = scale;
            width = Units(64);
            height = Units(200);
            FormBorderStyle = FormBorderStyle.None;
            ShowInTaskbar = false;
            TopMost = false;
            StartPosition = FormStartPosition.Manual;
            ClientSize = new Size(width, height);
            KeyPreview = true;
            applyTimer = new Timer();
            applyTimer.Interval = 120;
            applyTimer.Tick += delegate { applyTimer.Stop(); Commit(); };
            dragTimer = new Timer();
            dragTimer.Interval = 200;
            dragTimer.Tick += delegate { CheckDrag(); };
            dragTimer.Start();
            Deactivate += delegate { ClosePanel(); };
        }

        /// <summary>启用分层透明窗口。</summary>
        protected override System.Windows.Forms.CreateParams CreateParams
        {
            get
            {
                System.Windows.Forms.CreateParams result = base.CreateParams;
                result.ExStyle |= WsExLayered | WsExToolWindow;
                return result;
            }
        }

        /// <summary>把逻辑像素换算为当前 DPI 像素。</summary>
        private int Units(int value)
        {
            return (int)Math.Round(value * scale);
        }

        /// <summary>显示滑条并定位到任务栏上方。</summary>
        public void ShowPanel(int percent)
        {
            current = Clamp(percent);
            dirty = false;
            dragging = false;
            Capture = false;
            applyTimer.Stop();
            Rectangle area = Screen.FromPoint(Cursor.Position).WorkingArea;
            Left = area.Right - width - Units(24);
            Top = area.Bottom - height - Units(24);
            Show();
            Render();
            Activate();
        }

        /// <summary>限制亮度百分比范围。</summary>
        private static int Clamp(int value)
        {
            return Math.Max(0, Math.Min(100, value));
        }

        /// <summary>按纵坐标更新亮度。</summary>
        private void SetFromY(int y)
        {
            float top = Units(14);
            float span = height - Units(28);
            float ratio = 1f - (y - top) / Math.Max(1f, span);
            int next = (int)Math.Round(Math.Max(0f, Math.Min(1f, ratio)) * 100);
            if (next == current) return;
            current = next;
            dirty = true;
            Render();
        }

        /// <summary>按方向键调整亮度。</summary>
        private void ChangeValue(int delta)
        {
            int next = Clamp(current + delta);
            if (next == current) return;
            current = next;
            dirty = true;
            Render();
            applyTimer.Stop();
            Commit();
        }

        /// <summary>提交当前滑条值。</summary>
        private void Commit()
        {
            if (!dirty) return;
            dirty = false;
            context.ManualChanged(current);
        }

        /// <summary>结束拖动并隐藏面板。</summary>
        private void ClosePanel()
        {
            applyTimer.Stop();
            if (dragging)
            {
                dragging = false;
                Capture = false;
            }
            Commit();
            Hide();
        }

        /// <summary>鼠标按键已松开时结束拖动。</summary>
        private void CheckDrag()
        {
            if (!dragging) return;
            if ((Control.MouseButtons & MouseButtons.Left) == MouseButtons.Left) return;
            dragging = false;
            Capture = false;
            applyTimer.Stop();
            Commit();
        }

        protected override void OnMouseCaptureChanged(EventArgs e)
        {
            if (!Capture && dragging)
            {
                dragging = false;
                applyTimer.Stop();
                Commit();
            }
            base.OnMouseCaptureChanged(e);
        }

        protected override void OnMouseDown(MouseEventArgs e)
        {
            if (e.Button == MouseButtons.Left)
            {
                dragging = true;
                Capture = true;
                Focus();
                SetFromY(e.Y);
                applyTimer.Stop();
                applyTimer.Start();
            }
            base.OnMouseDown(e);
        }

        protected override void OnMouseMove(MouseEventArgs e)
        {
            if (dragging)
            {
                SetFromY(e.Y);
                applyTimer.Stop();
                applyTimer.Start();
            }
            base.OnMouseMove(e);
        }

        protected override void OnMouseUp(MouseEventArgs e)
        {
            if (e.Button == MouseButtons.Left && dragging)
            {
                dragging = false;
                Capture = false;
                SetFromY(e.Y);
                applyTimer.Stop();
                Commit();
            }
            base.OnMouseUp(e);
        }

        protected override void OnKeyDown(KeyEventArgs e)
        {
            if (e.KeyCode == Keys.Escape)
            {
                ClosePanel();
                e.Handled = true;
            }
            else if (e.KeyCode == Keys.Up)
            {
                ChangeValue(1);
                e.Handled = true;
            }
            else if (e.KeyCode == Keys.Down)
            {
                ChangeValue(-1);
                e.Handled = true;
            }
            base.OnKeyDown(e);
        }

        protected override void OnMouseWheel(MouseEventArgs e)
        {
            if (e.Delta > 0) ChangeValue(1);
            else if (e.Delta < 0) ChangeValue(-1);
            base.OnMouseWheel(e);
        }

        /// <summary>释放定时器资源。</summary>
        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                applyTimer.Dispose();
                dragTimer.Dispose();
            }
            base.Dispose(disposing);
        }

        /// <summary>绘制透明滑条位图并更新分层窗口。</summary>
        private void Render()
        {
            using (Bitmap bitmap = new Bitmap(width, height, PixelFormat.Format32bppArgb))
            {
                using (Graphics graphics = Graphics.FromImage(bitmap))
                {
                    graphics.SmoothingMode = SmoothingMode.AntiAlias;
                    graphics.Clear(Color.Transparent);
                    float top = Units(14);
                    float bottom = height - Units(14);
                    float centerX = width / 2f;
                    float trackWidth = Units(32);
                    RectangleF track = new RectangleF(centerX - trackWidth / 2f, top, trackWidth, bottom - top);
                    using (GraphicsPath trackPath = Painter.Round(track, trackWidth / 2f))
                    {
                        using (SolidBrush brush = new SolidBrush(Color.FromArgb(200, 255, 255, 255)))
                            graphics.FillPath(brush, trackPath);
                        float ratio = current / 100f;
                        if (ratio > 0)
                        {
                            float fillHeight = (bottom - top) * ratio;
                            RectangleF fill = new RectangleF(track.X, bottom - fillHeight, trackWidth, fillHeight);
                            GraphicsState state = graphics.Save();
                            graphics.SetClip(trackPath);
                            using (SolidBrush brush = new SolidBrush(Color.FromArgb(235, 0, 0, 0)))
                                graphics.FillRectangle(brush, fill);
                            graphics.Restore(state);
                        }
                        using (Pen pen = new Pen(Color.FromArgb(90, 0, 0, 0), Math.Max(1f, Units(1))))
                            graphics.DrawPath(pen, trackPath);
                    }
                }
                Premultiply(bitmap);
                UpdateLayered(bitmap);
            }
        }

        /// <summary>把直通透明度转换为预乘透明度。</summary>
        private static void Premultiply(Bitmap bitmap)
        {
            Rectangle bounds = new Rectangle(0, 0, bitmap.Width, bitmap.Height);
            BitmapData data = bitmap.LockBits(bounds, ImageLockMode.ReadWrite, PixelFormat.Format32bppArgb);
            byte[] buffer = new byte[data.Stride * bitmap.Height];
            Marshal.Copy(data.Scan0, buffer, 0, buffer.Length);
            for (int i = 0; i < buffer.Length; i += 4)
            {
                int alpha = buffer[i + 3];
                if (alpha == 255) continue;
                if (alpha == 0)
                {
                    buffer[i] = 0;
                    buffer[i + 1] = 0;
                    buffer[i + 2] = 0;
                }
                else
                {
                    buffer[i] = (byte)(buffer[i] * alpha / 255);
                    buffer[i + 1] = (byte)(buffer[i + 1] * alpha / 255);
                    buffer[i + 2] = (byte)(buffer[i + 2] * alpha / 255);
                }
            }
            Marshal.Copy(buffer, 0, data.Scan0, buffer.Length);
            bitmap.UnlockBits(data);
        }

        /// <summary>用位图更新分层窗口内容与位置。</summary>
        private void UpdateLayered(Bitmap bitmap)
        {
            IntPtr screenDc = GetDC(IntPtr.Zero);
            IntPtr memoryDc = CreateCompatibleDC(screenDc);
            IntPtr hBitmap = bitmap.GetHbitmap(Color.FromArgb(0));
            IntPtr oldBitmap = SelectObject(memoryDc, hBitmap);
            NativeSize size = new NativeSize();
            size.CX = width;
            size.CY = height;
            NativePoint source = new NativePoint();
            NativePoint destination = new NativePoint();
            destination.X = Left;
            destination.Y = Top;
            BlendFunction blend = new BlendFunction();
            blend.SourceConstantAlpha = 255;
            blend.AlphaFormat = AcSrcAlpha;
            UpdateLayeredWindow(Handle, screenDc, ref destination, ref size, memoryDc, ref source, 0, ref blend, UlwAlpha);
            SelectObject(memoryDc, oldBitmap);
            DeleteObject(hBitmap);
            DeleteDC(memoryDc);
            ReleaseDC(IntPtr.Zero, screenDc);
        }
    }

    internal static class Program
    {
        /// <summary>程序入口，保证单实例运行。</summary>
        [STAThread]
        private static void Main(string[] args)
        {
            bool created;
            using (System.Threading.Mutex mutex = new System.Threading.Mutex(true, "Local\\OSCControlSync", out created))
            {
                if (!created)
                {
                    try
                    {
                        using (System.Threading.EventWaitHandle handle = System.Threading.EventWaitHandle.OpenExisting("Local\\OSCControlShowPopup"))
                            handle.Set();
                    }
                    catch
                    {
                    }
                    return;
                }
                Native.SetProcessDPIAware();
                Application.EnableVisualStyles();
                Application.SetCompatibleTextRenderingDefault(false);
                bool openPopup = args.Length > 0 && args[0] == "--popup";
                using (System.Threading.EventWaitHandle handle = new System.Threading.EventWaitHandle(false, System.Threading.EventResetMode.AutoReset, "Local\\OSCControlShowPopup"))
                    Application.Run(new TrayContext(openPopup, handle));
            }
        }
    }
}
