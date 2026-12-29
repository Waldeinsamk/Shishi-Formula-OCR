// SPDX-License-Identifier: AGPL-3.0-only
// 离线导出公式 PNG。只接受渲染器传来的带透明通道的位图，不读取用户指定的原始图片。
using System;
using System.Drawing;
using System.Drawing.Imaging;
using System.IO;
using System.Runtime.InteropServices;

internal static class PngFile
{
    // PNG 的 IHDR 按网络字节序保存尺寸，在交给解码器前拦截超大位图。
    private static int ReadInt(byte[] data, int p)
    {
        return (data[p] << 24) | (data[p + 1] << 16) | (data[p + 2] << 8) | data[p + 3];
    }

    // 裁切后增加了留白，输入图和输出图都需要做同样的内存限制。
    private static Size CheckedSize(int width, int height)
    {
        if (width < 1 || height < 1 || width > 16384 || height > 16384 || (long)width * height > 24000000)
            throw new InvalidDataException("公式图片尺寸超出限制，请调低导出分辨率或缩短公式。");
        return new Size(width, height);
    }

    // 检查完整签名以及首块名称和长度，不按照扩展名猜测图片格式。
    private static Size ReadHeader(byte[] data)
    {
        byte[] signature = {137, 80, 78, 71, 13, 10, 26, 10, 0, 0, 0, 13, 73, 72, 68, 82};
        if (data == null || data.Length < 33)
            throw new InvalidDataException("未收到完整的 PNG 图片。");
        for (int i = 0; i < signature.Length; i++)
            if (data[i] != signature[i])
                throw new InvalidDataException("图片不是有效的 PNG 格式。");
        return CheckedSize(ReadInt(data, 16), ReadInt(data, 20));
    }

    // 逐行检查透明度，连同 alpha 仅为 1 的抗锯齿边缘一并保留。
    private static Rectangle Bounds(BitmapData src)
    {
        int left = src.Width, top = src.Height, right = -1, bottom = -1;
        byte[] row = new byte[src.Width * 4];
        for (int y = 0; y < src.Height; y++)
        {
            Marshal.Copy(IntPtr.Add(src.Scan0, y * src.Stride), row, 0, row.Length);
            int first = 0, last = src.Width - 1;
            while (first < src.Width && row[first * 4 + 3] == 0) first++;
            if (first == src.Width) continue;
            while (last > first && row[last * 4 + 3] == 0) last--;
            left = Math.Min(left, first);
            right = Math.Max(right, last);
            top = Math.Min(top, y);
            bottom = y;
        }
        if (right < 0) throw new InvalidDataException("导出的公式是透明空图，请先检查预览。");
        return Rectangle.FromLTRB(left, top, right + 1, bottom + 1);
    }

    // 透明底原样复制非预乘 BGRA，白底在原分辨率下合成，不进行缩放或二次平滑。
    private static void CopyRows(BitmapData src, Rectangle box, BitmapData dst, int margin, bool white)
    {
        byte[] row = new byte[dst.Width * 4];
        int begin = margin * 4, count = box.Width * 4;
        for (int y = 0; y < dst.Height; y++)
        {
            int offset = y - margin;
            if (offset >= 0 && offset < box.Height)
            {
                // 保留原始颜色与 alpha。白底按最近整数舍入以避免边缘出现暗线。
                IntPtr start = IntPtr.Add(src.Scan0, (box.Top + offset) * src.Stride + box.Left * 4);
                Marshal.Copy(start, row, begin, count);
                if (white)
                {
                    for (int i = begin; i < begin + count; i += 4)
                    {
                        int alpha = row[i + 3];
                        for (int c = i; c < i + 3; c++)
                            row[c] = (byte)((row[c] * alpha + 255 * (255 - alpha) + 127) / 255);
                        row[i + 3] = 255;
                    }
                }
            }
            else if (y == 0 || offset == box.Height)
            {
                // 顶部和底部行复用整行背景；切换到底边时清除之前的公式像素。
                if (white) for (int i = 0; i < row.Length; i++) row[i] = 255;
                else Array.Clear(row, 0, row.Length);
            }
            Marshal.Copy(row, 0, IntPtr.Add(dst.Scan0, y * dst.Stride), row.Length);
        }
    }

    // 先写入同目录的唯一临时文件，编码完成后才替换目标。失败只清理本次创建的临时文件。
    private static void WriteAtomic(string target, Bitmap result)
    {
        string temp = Path.Combine(Path.GetDirectoryName(target), Guid.NewGuid().ToString("N") + ".tmp");
        var file = new FileStream(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None);
        try
        {
            using (file)
            {
                result.Save(file, ImageFormat.Png);
                file.Flush(true);
            }
            if (File.Exists(target)) File.Replace(temp, target, null);
            else File.Move(temp, target);
        }
        finally
        {
            if (File.Exists(temp)) File.Delete(temp);
        }
    }

    // 返回实际写出的像素宽高，便于调用方显示导出结果。文件覆盖确认由外层保存对话框负责。
    public static Size Save(string path, byte[] png, bool whiteBackground, int dpi)
    {
        if (String.IsNullOrWhiteSpace(path) || !String.Equals(Path.GetExtension(path), ".png", StringComparison.OrdinalIgnoreCase))
            throw new ArgumentException("请选择扩展名为 .png 的文件。");
        if (dpi <= 0) throw new ArgumentOutOfRangeException("dpi", "导出分辨率必须为正数。");
        string target = Path.GetFullPath(path);
        Size expected = ReadHeader(png);
        int margin = Math.Max(1, (int)Math.Round(dpi / 30.0));
        using (var input = new MemoryStream(png, false))
        using (var source = new Bitmap(input, false))
        {
            // 解码后复核格式和像素尺寸。输入流的生命周期覆盖 GDI+ 位图的所有读取。
            if (source.RawFormat.Guid != ImageFormat.Png.Guid || source.Size != expected)
                throw new InvalidDataException("无法正确解码公式图片。");
            const PixelFormat format = PixelFormat.Format32bppArgb;
            BitmapData src = source.LockBits(new Rectangle(Point.Empty, expected), ImageLockMode.ReadOnly, format);
            try
            {
                // 一个物理边距约为 0.85 毫米，在不同 DPI 下保持相近的纸面留白。
                Rectangle bounds = Bounds(src);
                Size size = CheckedSize(bounds.Width + margin * 2, bounds.Height + margin * 2);
                using (var result = new Bitmap(size.Width, size.Height, format))
                {
                    result.SetResolution(dpi, dpi);
                    var dst = result.LockBits(new Rectangle(Point.Empty, size), ImageLockMode.WriteOnly, format);
                    try { CopyRows(src, bounds, dst, margin, whiteBackground); }
                    finally { result.UnlockBits(dst); }
                    WriteAtomic(target, result);
                    return size;
                }
            }
            finally { source.UnlockBits(src); }
        }
    }
}
