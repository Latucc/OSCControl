using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Runtime.InteropServices;
using System.Windows.Forms;

namespace OscControl
{
    internal sealed class MainForm : Form
    {
        private List<MonitorInfo> monitors;
        private MonitorInfo current;
        private ComboBox monitorBox;
        private Label monitorLabel;
        private Label percentLabel;
        private Label statusLabel;
        private BrightnessBar bar;
        private Timer applyTimer;
        private uint maximum = 100;
        private bool syncing;
        private bool dirty;
        private readonly float scale;

        /// <summary>初始化主窗口。</summary>
        public MainForm(float scale)
        {
            this.scale = scale;
            Text = "LG 显示器控制";
            ClientSize = new Size(Units(440), Units(202));
            FormBorderStyle = FormBorderStyle.FixedSingle;
            MaximizeBox = false;
            StartPosition = FormStartPosition.CenterScreen;
            BackColor = Color.FromArgb(243, 244, 246);
            Font = new Font("Microsoft YaHei UI", 9F);
            DoubleBuffered = true;
            AutoScaleMode = AutoScaleMode.None;
            BuildUi();
            LoadMonitors();
        }

        /// <summary>把逻辑像素换算为当前 DPI 像素。</summary>
        private int Units(int value)
        {
            return (int)Math.Round(value * scale);
        }

        /// <summary>把逻辑矩形换算为当前 DPI 矩形。</summary>
        private Rectangle Rect(int x, int y, int width, int height)
        {
            return new Rectangle(Units(x), Units(y), Units(width), Units(height));
        }

        /// <summary>创建界面控件。</summary>
        private void BuildUi()
        {
            monitorBox = new ComboBox();
            monitorBox.Bounds = Rect(32, 26, 376, 26);
            monitorBox.DropDownStyle = ComboBoxStyle.DropDownList;
            monitorBox.FlatStyle = FlatStyle.Flat;
            monitorBox.Font = new Font("Microsoft YaHei UI", 9F);
            monitorBox.Visible = false;
            monitorBox.SelectedIndexChanged += MonitorChanged;
            Controls.Add(monitorBox);
            monitorLabel = MakeLabel("正在检测显示器…", 32, 28, 376, 20, 9F, false, Color.FromArgb(107, 114, 128));
            Controls.Add(monitorLabel);
            Label caption = MakeLabel("亮度", 32, 66, 200, 26, 11.5F, true, Color.FromArgb(31, 41, 55));
            Controls.Add(caption);
            percentLabel = MakeLabel("--", 280, 54, 128, 38, 20F, true, Color.FromArgb(37, 99, 235));
            percentLabel.TextAlign = ContentAlignment.MiddleRight;
            Controls.Add(percentLabel);
            bar = new BrightnessBar();
            bar.Bounds = Rect(32, 104, 376, 44);
            bar.ValueChanged += BarChanged;
            bar.ValueCommitted += BarCommitted;
            Controls.Add(bar);
            statusLabel = MakeLabel("正在检测显示器…", 24, 174, 392, 18, 8.5F, false, Color.FromArgb(156, 163, 175));
            statusLabel.BackColor = Color.Transparent;
            Controls.Add(statusLabel);
            applyTimer = new Timer();
            applyTimer.Interval = 120;
            applyTimer.Tick += delegate { applyTimer.Stop(); ApplyBrightness(); };
        }

        /// <summary>创建具有指定样式的标签。</summary>
        private Label MakeLabel(string text, int x, int y, int width, int height, float size, bool bold, Color color)
        {
            Label label = new Label();
            label.Text = text;
            label.Bounds = Rect(x, y, width, height);
            label.Font = new Font("Microsoft YaHei UI", size, bold ? FontStyle.Bold : FontStyle.Regular);
            label.ForeColor = color;
            label.BackColor = Color.White;
            label.AutoSize = false;
            return label;
        }

        /// <summary>绘制窗口内的白色卡片。</summary>
        protected override void OnPaint(PaintEventArgs e)
        {
            base.OnPaint(e);
            e.Graphics.SmoothingMode = SmoothingMode.AntiAlias;
            float scale = e.Graphics.DpiX / 96f;
            RectangleF card = new RectangleF(16 * scale, 12 * scale, 408 * scale, 150 * scale);
            using (GraphicsPath path = Painter.Round(card, 14 * scale))
            using (SolidBrush brush = new SolidBrush(Color.White))
            using (Pen pen = new Pen(Color.FromArgb(229, 231, 235)))
            {
                e.Graphics.FillPath(brush, path);
                e.Graphics.DrawPath(pen, path);
            }
        }

        /// <summary>检测并载入显示器列表。</summary>
        private void LoadMonitors()
        {
            monitors = Monitors.Enumerate();
            if (monitors.Count == 0)
            {
                bar.Enabled = false;
                percentLabel.Text = "--";
                statusLabel.Text = "未检测到支持 DDC/CI 的显示器";
                statusLabel.ForeColor = Color.FromArgb(220, 38, 38);
                return;
            }
            syncing = true;
            foreach (MonitorInfo monitor in monitors) monitorBox.Items.Add(monitor.Label());
            monitorBox.Visible = monitors.Count > 1;
            monitorLabel.Visible = monitors.Count == 1;
            monitorBox.SelectedIndex = 0;
            syncing = false;
            SelectMonitor(0);
        }

        /// <summary>切换到指定显示器并读取亮度。</summary>
        private void SelectMonitor(int index)
        {
            applyTimer.Stop();
            current = monitors[index];
            monitorLabel.Text = current.Label();
            uint value, max;
            if (!Monitors.ReadVcp(current.Handle, 0x10, out value, out max))
            {
                bar.Enabled = false;
                percentLabel.Text = "--";
                statusLabel.Text = "无法读取亮度";
                statusLabel.ForeColor = Color.FromArgb(220, 38, 38);
                return;
            }
            maximum = max;
            syncing = true;
            bar.Maximum = (int)max;
            bar.Value = (int)value;
            syncing = false;
            UpdatePercent();
            bar.Enabled = true;
            dirty = false;
            statusLabel.Text = "DDC/CI 已连接";
            statusLabel.ForeColor = Color.FromArgb(156, 163, 175);
        }

        /// <summary>计算当前亮度百分比。</summary>
        private int Percent()
        {
            return maximum == 0 ? 0 : (int)Math.Round(bar.Value * 100.0 / maximum);
        }

        /// <summary>刷新百分比文本。</summary>
        private void UpdatePercent()
        {
            percentLabel.Text = Percent() + "%";
        }

        /// <summary>亮度条拖动时延迟写入显示器。</summary>
        private void BarChanged(object sender, EventArgs e)
        {
            UpdatePercent();
            if (syncing) return;
            dirty = true;
            applyTimer.Stop();
            applyTimer.Start();
        }

        /// <summary>亮度条松开时立即写入显示器。</summary>
        private void BarCommitted(object sender, EventArgs e)
        {
            if (syncing) return;
            applyTimer.Stop();
            ApplyBrightness();
        }

        /// <summary>设置显示器亮度。</summary>
        private void ApplyBrightness()
        {
            if (current == null) return;
            uint value = (uint)Math.Round(bar.Value * (double)maximum / bar.Maximum);
            try
            {
                if (!Monitors.WriteVcp(current.Handle, 0x10, value))
                    throw new Win32Exception(Marshal.GetLastWin32Error());
                dirty = false;
                statusLabel.Text = "已设置为 " + Percent() + "%";
                statusLabel.ForeColor = Color.FromArgb(22, 163, 74);
            }
            catch (Exception ex)
            {
                statusLabel.Text = "设置失败：" + ex.Message;
                statusLabel.ForeColor = Color.FromArgb(220, 38, 38);
            }
        }

        /// <summary>响应显示器下拉选择变化。</summary>
        private void MonitorChanged(object sender, EventArgs e)
        {
            if (syncing || monitorBox.SelectedIndex < 0) return;
            SelectMonitor(monitorBox.SelectedIndex);
        }

        /// <summary>关闭前写入未应用的亮度并释放句柄。</summary>
        protected override void OnFormClosing(FormClosingEventArgs e)
        {
            applyTimer.Stop();
            if (dirty) ApplyBrightness();
            if (monitors != null) foreach (MonitorInfo monitor in monitors) Monitors.Destroy(monitor);
            base.OnFormClosing(e);
        }
    }

    internal static class Program
    {
        /// <summary>程序入口。</summary>
        [STAThread]
        private static void Main()
        {
            Native.SetProcessDPIAware();
            Application.EnableVisualStyles();
            Application.SetCompatibleTextRenderingDefault(false);
            float scale;
            using (Graphics graphics = Graphics.FromHwnd(IntPtr.Zero)) scale = graphics.DpiX / 96f;
            Application.Run(new MainForm(scale));
        }
    }
}
