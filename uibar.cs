using System;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Windows.Forms;

namespace OscControl
{
    internal static class Painter
    {
        /// <summary>生成圆角矩形路径。</summary>
        public static GraphicsPath Round(RectangleF rect, float radius)
        {
            GraphicsPath path = new GraphicsPath();
            float diameter = radius * 2;
            path.AddArc(rect.X, rect.Y, diameter, diameter, 180, 90);
            path.AddArc(rect.Right - diameter, rect.Y, diameter, diameter, 270, 90);
            path.AddArc(rect.Right - diameter, rect.Bottom - diameter, diameter, diameter, 0, 90);
            path.AddArc(rect.X, rect.Bottom - diameter, diameter, diameter, 90, 90);
            path.CloseFigure();
            return path;
        }
    }

    internal sealed class BrightnessBar : Control
    {
        private int current;
        private int maximum = 100;
        private bool dragging;

        public event EventHandler ValueChanged;
        public event EventHandler ValueCommitted;

        /// <summary>初始化亮度条控件。</summary>
        public BrightnessBar()
        {
            SetStyle(ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer |
                     ControlStyles.UserPaint | ControlStyles.ResizeRedraw | ControlStyles.Selectable, true);
            TabStop = true;
            BackColor = Color.White;
        }

        public int Maximum
        {
            get { return maximum; }
            set
            {
                maximum = Math.Max(1, value);
                current = Math.Min(current, maximum);
                Invalidate();
            }
        }

        public int Value
        {
            get { return current; }
            set { SetValue(value, false); }
        }

        /// <summary>更新数值并按需触发变更事件。</summary>
        private void SetValue(int value, bool commit)
        {
            int next = Math.Max(0, Math.Min(maximum, value));
            if (next != current)
            {
                current = next;
                Invalidate();
                if (ValueChanged != null) ValueChanged(this, EventArgs.Empty);
            }
            if (commit && ValueCommitted != null) ValueCommitted(this, EventArgs.Empty);
        }

        /// <summary>按鼠标横坐标计算数值。</summary>
        private void SetFromX(int x)
        {
            using (Graphics graphics = CreateGraphics())
            {
                float scale = graphics.DpiX / 96f;
                float left = 10 * scale;
                float width = Width - 20 * scale;
                float ratio = (x - left) / Math.Max(1f, width);
                SetValue((int)Math.Round(Math.Max(0f, Math.Min(1f, ratio)) * maximum), false);
            }
        }

        /// <summary>绘制亮度条。</summary>
        protected override void OnPaint(PaintEventArgs e)
        {
            Graphics graphics = e.Graphics;
            graphics.SmoothingMode = SmoothingMode.AntiAlias;
            float scale = graphics.DpiX / 96f;
            float left = 10 * scale;
            float top = (Height - 10 * scale) / 2f;
            float width = Width - 20 * scale;
            float height = 10 * scale;
            if (Focused)
            {
                RectangleF ring = new RectangleF(left - 3 * scale, top - 3 * scale, width + 6 * scale, height + 6 * scale);
                using (GraphicsPath path = Painter.Round(ring, height / 2f + 3 * scale))
                using (Pen pen = new Pen(Color.FromArgb(191, 219, 254), 1.5f * scale)) graphics.DrawPath(pen, path);
            }
            using (GraphicsPath path = Painter.Round(new RectangleF(left, top, width, height), height / 2f))
            using (SolidBrush brush = new SolidBrush(Color.FromArgb(229, 231, 235))) graphics.FillPath(brush, path);
            float ratio = (float)current / maximum;
            if (ratio > 0)
            {
                RectangleF fill = new RectangleF(left, top, Math.Max(height, width * ratio), height);
                Color color = Enabled ? Color.FromArgb(59, 130, 246) : Color.FromArgb(203, 213, 225);
                using (GraphicsPath path = Painter.Round(fill, height / 2f))
                using (SolidBrush brush = new SolidBrush(color)) graphics.FillPath(brush, path);
            }
            float centerX = left + width * ratio;
            float centerY = top + height / 2f;
            float radius = 9 * scale;
            using (SolidBrush shadow = new SolidBrush(Color.FromArgb(32, 59, 130, 246)))
                graphics.FillEllipse(shadow, centerX - radius, centerY - radius + 1.5f * scale, radius * 2, radius * 2);
            using (SolidBrush brush = new SolidBrush(Color.White))
                graphics.FillEllipse(brush, centerX - radius, centerY - radius, radius * 2, radius * 2);
            Color ringColor = Enabled ? Color.FromArgb(59, 130, 246) : Color.FromArgb(203, 213, 225);
            using (Pen pen = new Pen(ringColor, 2 * scale))
                graphics.DrawEllipse(pen, centerX - radius, centerY - radius, radius * 2, radius * 2);
        }

        protected override void OnMouseDown(MouseEventArgs e)
        {
            if (e.Button == MouseButtons.Left)
            {
                Focus();
                dragging = true;
                Capture = true;
                SetFromX(e.X);
            }
            base.OnMouseDown(e);
        }

        protected override void OnMouseMove(MouseEventArgs e)
        {
            if (dragging) SetFromX(e.X);
            base.OnMouseMove(e);
        }

        protected override void OnMouseUp(MouseEventArgs e)
        {
            if (e.Button == MouseButtons.Left && dragging)
            {
                dragging = false;
                Capture = false;
                SetFromX(e.X);
                SetValue(current, true);
            }
            base.OnMouseUp(e);
        }

        protected override void OnKeyDown(KeyEventArgs e)
        {
            if (e.KeyCode == Keys.Left) { SetValue(current - 1, true); e.Handled = true; }
            else if (e.KeyCode == Keys.Right) { SetValue(current + 1, true); e.Handled = true; }
            else if (e.KeyCode == Keys.Home) { SetValue(0, true); e.Handled = true; }
            else if (e.KeyCode == Keys.End) { SetValue(maximum, true); e.Handled = true; }
            base.OnKeyDown(e);
        }
    }

}
