// SPDX-License-Identifier: AGPL-3.0-only
// 将界面中自绘的根号标志直接绘制成 Windows 多尺寸应用图标。
using System;
using System.IO;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
class MakeIcon {
    static void Main(string[] args) {
        var sizes=new int[]{16,24,32,48,64,128,256};
        using(var writer=new BinaryWriter(File.Create(args[0]))){
            writer.Write((short)0);writer.Write((short)1);writer.Write((short)sizes.Length);
            int offset=6+sizes.Length*16;
            foreach(int side in sizes){
                using(var bmp=new Bitmap(side,side))
                using(var g=Graphics.FromImage(bmp))
                using(var p=new GraphicsPath())
                using(var stream=new MemoryStream()){
                    // 按比例缩放路径，圆角底色、白色根号与浅青色横线一致。
                    g.SmoothingMode=SmoothingMode.AntiAlias;
                    g.ScaleTransform(side/40f,side/40f);
                    p.AddArc(0,0,22,22,180,90);p.AddArc(18,0,22,22,270,90);
                    p.AddArc(18,18,22,22,0,90);p.AddArc(0,18,22,22,90,90);p.CloseFigure();
                    using(var brush=new LinearGradientBrush(new Point(2,0),new Point(34,40),Color.FromArgb(131,135,255),Color.FromArgb(79,74,231)))g.FillPath(brush,p);
                    using(var pen=new Pen(Color.White,3.15f)){
                        pen.StartCap=pen.EndCap=LineCap.Round;pen.LineJoin=LineJoin.Round;
                        g.DrawLines(pen,new Point[]{new Point(7,22),new Point(12,19),new Point(17,29),new Point(24,10),new Point(33,10)});
                        pen.Color=Color.FromArgb(139,227,255);g.DrawLine(pen,25,27,32,27);
                    }
                    // 每个分辨率独立保存，以便任务栏和资源管理器选取精确尺寸。
                    bmp.Save(stream,ImageFormat.Png);
                    writer.Write((byte)side);writer.Write((byte)side);writer.Write((short)0);
                    writer.Write((short)1);writer.Write((short)32);writer.Write((int)stream.Length);writer.Write(offset);
                    var next=writer.BaseStream.Position;
                    writer.BaseStream.Position=offset;writer.Write(stream.ToArray());
                    offset+=(int)stream.Length;writer.BaseStream.Position=next;
                }
            }
        }
    }
}
