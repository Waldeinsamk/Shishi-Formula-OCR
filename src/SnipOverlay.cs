// SPDX-License-Identifier: AGPL-3.0-only
using System;
using System.Drawing;
using System.Drawing.Imaging;
using System.Windows.Forms;

// 在内存里冻结虚拟桌面。遮罩、边框和提示只画在窗口上，不写入返回的图片。
internal sealed class SnipOverlay : Form
{
    private static readonly Color Blue = Color.FromArgb(40, 94, 216);
    private readonly Rectangle desktop;
    private readonly Bitmap frame;
    private readonly Font helpFont;
    private readonly Font sizeFont;
    private readonly Point initialPointer;
    private Point anchor;
    private Point pointer;
    private bool selecting;
    private Rectangle selection;

    // 主窗体隐藏后从 UI 线程调用。返回值由调用方释放，取消时返回 null。
    public new static Bitmap Capture()
    {
        Rectangle bounds = SystemInformation.VirtualScreen;
        using (Bitmap frozen = new Bitmap(bounds.Width, bounds.Height, PixelFormat.Format24bppRgb))
        {
            // 一次复制所有显示器，左侧或上方副屏可有负的屏幕坐标。
            using (Graphics g = Graphics.FromImage(frozen))
                g.CopyFromScreen(bounds.Location, Point.Empty, bounds.Size, CopyPixelOperation.SourceCopy);

            // 只从原始位图裁切。对话框及桌面快照随即释放，不写临时文件。
            using (SnipOverlay overlay = new SnipOverlay(bounds, frozen))
            {
                if (overlay.ShowDialog() != DialogResult.OK) return null;
                return frozen.Clone(overlay.selection, PixelFormat.Format24bppRgb);
            }
        }
    }

    // 禁用窗体自动缩放，配合主程序的 PerMonitorV2 清单让一个坐标单位对应一个像素。
    private SnipOverlay(Rectangle bounds, Bitmap frozen)
    {
        desktop = bounds;
        frame = frozen;
        initialPointer = Cursor.Position;
        AutoScaleMode = AutoScaleMode.None;
        FormBorderStyle = FormBorderStyle.None;
        StartPosition = FormStartPosition.Manual;
        ShowInTaskbar = false;
        TopMost = true;
        Cursor = Cursors.Cross;
        DoubleBuffered = true;
        MaximumSize = bounds.Size;
        Bounds = bounds;
        helpFont = new Font("SimSun", 11f, FontStyle.Regular, GraphicsUnit.Point);
        sizeFont = new Font("Times New Roman", 11f, FontStyle.Bold, GraphicsUnit.Point);
    }

    // 创建窗口时系统可能按起始显示器调整窗口边界，再次对齐桌面原点和尺寸。
    protected override void OnShown(EventArgs e)
    {
        base.OnShown(e);
        Bounds = desktop;
        Activate();
    }

    // 将左上角为负的桌面坐标换算成位图坐标，提示标签也使用相同的坐标系。
    private Point ToLocal(Point p)
    {
        return new Point(p.X - desktop.Left, p.Y - desktop.Top);
    }

    // 将任意方向的拖动转成图像范围内的矩形，右边界与下边界为开区间。
    private static Rectangle CropBounds(Point a, Point b, Size size)
    {
        int left = Math.Min(a.X, b.X), top = Math.Min(a.Y, b.Y);
        int right = Math.Max(a.X, b.X), bottom = Math.Max(a.Y, b.Y);
        if (right >= size.Width - 1) right = size.Width;
        if (bottom >= size.Height - 1) bottom = size.Height;
        return Rectangle.Intersect(new Rectangle(Point.Empty, size), Rectangle.FromLTRB(left, top, right, bottom));
    }

    // 按下鼠标左键后捕获指针，离开起始屏幕也能继续拖动。右键始终取消。
    protected override void OnMouseDown(MouseEventArgs e)
    {
        if (e.Button == MouseButtons.Right) { CancelSelection(); return; }
        if (e.Button != MouseButtons.Left || selecting) return;
        anchor = pointer = e.Location;
        selecting = true;
        base.Capture = true;
        selection = Rectangle.Empty;
        Invalidate();
    }

    // 拖动时更新预览，不重复读取桌面，以免截入遮罩或随页面变化。
    protected override void OnMouseMove(MouseEventArgs e)
    {
        if (!selecting || pointer == e.Location) return;
        pointer = e.Location;
        selection = CropBounds(anchor, pointer, frame.Size);
        Invalidate();
    }

    // 松开时按最后一个坐标确认。误点或没有面积的选区允许重新框选。
    protected override void OnMouseUp(MouseEventArgs e)
    {
        if (!selecting || e.Button != MouseButtons.Left) return;
        selection = CropBounds(anchor, e.Location, frame.Size);
        selecting = false;
        base.Capture = false;
        if (selection.Width >= 2 && selection.Height >= 2)
            DialogResult = DialogResult.OK;
        else
        {
            selection = Rectangle.Empty;
            Invalidate();
        }
    }

    // 按 Esc 或切换到别的应用时退出，避免置顶窗口继续遮住桌面。
    protected override bool ProcessCmdKey(ref Message msg, Keys keyData)
    {
        if (keyData != Keys.Escape) return base.ProcessCmdKey(ref msg, keyData);
        CancelSelection();
        return true;
    }

    protected override void OnDeactivate(EventArgs e)
    {
        base.OnDeactivate(e);
        if (Visible && DialogResult == DialogResult.None) CancelSelection();
    }

    // 所有取消路径都解除指针捕获，确保不会返回未完成的选区。
    private void CancelSelection()
    {
        selecting = false;
        base.Capture = false;
        DialogResult = DialogResult.Cancel;
    }

    // 先按原始像素绘制背景，再给选区以外的区域加半透明遮罩。
    protected override void OnPaint(PaintEventArgs e)
    {
        Graphics g = e.Graphics;
        g.DrawImageUnscaled(frame, Point.Empty);
        using (Region outside = new Region(ClientRectangle))
        using (Brush shade = new SolidBrush(Color.FromArgb(102, 9, 18, 39)))
        {
            if (selecting) outside.Exclude(selection);
            g.FillRegion(shade, outside);
        }

        // 确保提示在鼠标所在显示器内，方便不同位置的副屏操作。
        Point screenPoint = selecting
            ? new Point(pointer.X + desktop.Left, pointer.Y + desktop.Top)
            : initialPointer;
        Rectangle screen = Screen.FromPoint(screenPoint).Bounds;
        screen.Location = ToLocal(screen.Location);
        int gap = Math.Max(8, (int)Math.Round(10 * g.DpiX / 96));
        if (!selecting)
        {
            DrawTag(g, "拖动框选一个公式，松开识别    Esc 或右键取消", helpFont,
                    Color.FromArgb(24, 35, 59), screen, gap, false);
            return;
        }

        // 在线框外显示宽高。所有装饰仅存在于窗体绘图表面。
        if (selection.Width < 1 || selection.Height < 1) return;
        using (Pen outline = new Pen(Blue, Math.Max(2f, 2f * g.DpiX / 96f)))
            g.DrawRectangle(outline, selection.Left - 1, selection.Top - 1,
                            selection.Width + 1, selection.Height + 1);
        string size = selection.Width + " × " + selection.Height + " px";
        DrawTag(g, size, sizeFont, Blue, screen, gap, true);
    }

    // 优先将尺寸放在选框上方，空间不够时改放下方，最后限制到当前屏幕内部。
    private void DrawTag(Graphics g, string text, Font font, Color color, Rectangle screen, int gap, bool size)
    {
        const TextFormatFlags flags = TextFormatFlags.SingleLine | TextFormatFlags.NoPrefix |
                                      TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter;
        Size label = TextRenderer.MeasureText(g, text, font, new Size(4096, 512), flags);
        label.Width += 2 * gap;
        label.Height += gap;
        int x = screen.Left + (screen.Width - label.Width) / 2;
        int y = screen.Top + 4 * gap;
        if (size)
        {
            x = selection.Left;
            y = selection.Top - label.Height - gap;
            if (y < screen.Top + gap) y = selection.Bottom + gap;
        }
        x = Math.Max(screen.Left + gap, Math.Min(x, screen.Right - label.Width - gap));
        y = Math.Max(screen.Top + gap, Math.Min(y, screen.Bottom - label.Height - gap));
        Rectangle tag = new Rectangle(new Point(x, y), label);
        using (Brush fill = new SolidBrush(color)) g.FillRectangle(fill, tag);
        TextRenderer.DrawText(g, text, font, tag, Color.White, flags);
    }

    // 窗口关闭后销毁字体资源。原始桌面位图由 Capture 的 using 语句管理。
    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            if (helpFont != null) helpFont.Dispose();
            if (sizeFont != null) sizeFont.Dispose();
        }
        base.Dispose(disposing);
    }
}
