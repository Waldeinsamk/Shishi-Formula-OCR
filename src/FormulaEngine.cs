// SPDX-License-Identifier: AGPL-3.0-only
// 根据 TeXlet 的公开配置处理单幅公式图。图片和张量均留在进程内存中。
using System;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;
using System.Web.Script.Serialization;

internal static partial class FormulaEngine
{
    // 声明固定的本机推理接口，避免从用户输入加载库或模型。
    [DllImport("Inference.dll", CallingConvention=CallingConvention.Cdecl, ExactSpelling=true)]
    static extern int RecognizeScored([MarshalAs(UnmanagedType.LPWStr)] string folder,
        [In] float[] pixels, [Out] int[] ids, int capacity, [Out] byte[] error, int length,
        [Out] float[] metrics,int metricCount);
    const int Side=384;
    internal static readonly string Assets=Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "app");
    static readonly string ModelDir=Path.Combine(Assets, "model");
    sealed class DictionaryInfo { public string[] vocab { get; set; } }
    static readonly Lazy<string[]> Alphabet=new Lazy<string[]>(()=>
        new JavaScriptSerializer().Deserialize<DictionaryInfo>(
        File.ReadAllText(Path.Combine(ModelDir,"tokenizer_meta.json"),Encoding.UTF8)).vocab);

    // 文件统一解码后去除透明通道和附带信息，限制异常尺寸，保证流关闭后仍可使用。
    internal static Bitmap Load(byte[] data)
    {
        if(data.Length>24*1024*1024) throw new InvalidDataException("图片超过 24 MB，请截取单个公式。");
        using(var input=new MemoryStream(data,false))
        using(var source=Image.FromStream(input,false,false))
            return Flatten(source);
    }
    internal static Bitmap Flatten(Image original)
    {
        int w=original.Width,h=original.Height;
        if(w<3||h<3||w>20000||h>20000||(long)w*h>24000000)
            throw new InvalidDataException("图片尺寸不合适，请重新框选单个公式。");
        var image=new Bitmap(w,h,PixelFormat.Format32bppArgb);
        using(Graphics g=Graphics.FromImage(image))
        {
            g.Clear(Color.White);
            g.DrawImage(original,new Rectangle(0,0,w,h),0,0,w,h,GraphicsUnit.Pixel);
        }
        return image;
    }

    // 为界面生成限宽缩略图，减少剪贴板大图在历史列表中占用的内存。
    internal static string Preview(Bitmap input)
    {
        double scale=Math.Min(1.0,Math.Min(3200.0/input.Width,900.0/input.Height));
        using(var view=new Bitmap(Math.Max(1,(int)(input.Width*scale)),Math.Max(1,(int)(input.Height*scale))))
        using(var stream=new MemoryStream())
        {
            using(var g=Graphics.FromImage(view))
            {
                g.InterpolationMode=InterpolationMode.HighQualityBicubic;
                g.DrawImage(input,new Rectangle(0,0,view.Width,view.Height));
            }
            view.Save(stream,ImageFormat.Png);
            return "data:image/png;base64,"+Convert.ToBase64String(stream.ToArray());
        }
    }

    // 失败后为手动裁剪保留原始采样率；超大图片使用已发送的预览以控制内存占用。
    internal static string ForCrop(Bitmap input)
    {
        if((input.Width<=3200&&input.Height<=900)||(long)input.Width*input.Height>6000000)return null;
        using(var stream=new MemoryStream())
        {
            input.Save(stream,ImageFormat.Png);
            if(stream.Length>24*1024*1024)return null;
            return "data:image/png;base64,"+Convert.ToBase64String(stream.ToArray());
        }
    }

    // 对每行按亮度加权转灰度，正确处理 Bitmap 每行的字节跨度。
    static byte[] Grey(Bitmap bmp)
    {
        int w=bmp.Width,h=bmp.Height;
        byte[] line=new byte[w*4],image=new byte[w*h];
        var rect=new Rectangle(0,0,w,h);
        BitmapData data=bmp.LockBits(rect,ImageLockMode.ReadOnly,PixelFormat.Format32bppArgb);
        try
        {
            for(int y=0;y<h;++y)
            {
                Marshal.Copy(IntPtr.Add(data.Scan0,data.Stride*y),line,0,line.Length);
                for(int x=0;x<w;++x)
                    image[y*w+x]=(byte)((29*line[x*4]+150*line[x*4+1]+77*line[x*4+2]+128)>>8);
            }
        }
        finally { bmp.UnlockBits(data); }
        return image;
    }

    // 仅对失败后的重试处理贯穿边界的细格线。需有至少两条相距较远的线，
    // 且每条覆盖九成以上的图宽或图高，避免把普通负号、分数线当作背景。
    static void RepairRules(byte[] grey,int w,int h,bool horizontal,int cut)
    {
        int rows=horizontal?h:w,columns=horizontal?w:h;
        int step=horizontal?1:w,pitch=horizontal?w:1;
        var rule=new bool[rows];
        int first=rows,last=-1,total=0;
        for(int i=0;i<rows;i++)
        {
            int dark=0;
            for(int k=i*pitch,j=0;j<columns;j++,k+=step)
                if(grey[k]<=cut)dark++;
            if(dark*10>=columns*9)
            {
                rule[i]=true;
                first=Math.Min(first,i);last=i;total++;
            }
        }
        if(last-first<Math.Max(7,rows/3)||total>rows/4)return;
        // 仅修补薄线。相邻两侧同为黑色时，保留穿过网格的公式笔画。
        for(int i=first;i<=last;i++)
        {
            if(!rule[i])continue;
            int begin=i;
            while(i<last&&rule[i+1])i++;
            if(i-begin>2)continue;
            for(int j=0;j<columns;j++)
            {
                int a=begin>0?grey[(begin-1)*pitch+j*step]:255;
                int b=i+1<rows?grey[(i+1)*pitch+j*step]:255;
                for(int row=begin;row<=i;row++)grey[row*pitch+j*step]=(byte)Math.Max(a,b);
            }
        }
    }

    // 用预处理后的亮度构造供 GDI+ 缩放的裁剪区。只改内存副本，原图仍可用于对照。
    static Bitmap GreyCrop(byte[] grey,int stride,Rectangle box)
    {
        var bmp=new Bitmap(box.Width,box.Height,PixelFormat.Format32bppArgb);
        var rect=new Rectangle(0,0,box.Width,box.Height);
        BitmapData data=bmp.LockBits(rect,ImageLockMode.WriteOnly,PixelFormat.Format32bppArgb);
        int[] row=new int[box.Width];
        try
        {
            for(int y=0;y<box.Height;y++)
            {
                int offset=(box.Y+y)*stride+box.X;
                for(int x=0;x<row.Length;x++)row[x]=unchecked((int)0xff000000)|grey[offset+x]*65793;
                Marshal.Copy(row,0,IntPtr.Add(data.Scan0,y*data.Stride),row.Length);
            }
        }
        finally{bmp.UnlockBits(data);}
        return bmp;
    }

    // 首遍沿用原始截图管线，只有解码不完整时才改变输入。
    internal static float[] Prepare(Bitmap image)
    {
        return Prepare(image,0);
    }
    static float[] Prepare(Bitmap image,int mode)
    {
        int w=image.Width,h=image.Height,lo=255,hi=0;
        byte[] grey=Grey(image);
        long sum=0;
        foreach(byte v in grey) { lo=Math.Min(lo,v); hi=Math.Max(hi,v); sum+=v; }
        if(hi-lo<25) throw new InvalidDataException("没有找到清晰的笔画，请增大对比度或重新截图。");
        bool inverse=sum<128L*grey.Length;
        if(mode!=0)
        {
            // 重试一去除规则线并拉伸对比度，重试二进一步提亮较浅的背景。
            int range=hi-lo;
            for(int k=0;k<grey.Length;k++)
                grey[k]=(byte)((inverse?hi-grey[k]:grey[k]-lo)*255/range);
            RepairRules(grey,w,h,true,210);
            RepairRules(grey,w,h,false,210);
            if(mode==2)
                for(int k=0;k<grey.Length;k++)grey[k]=(byte)Math.Max(0,Math.Min(255,(grey[k]-23)*255/112));
            inverse=false;lo=0;hi=255;
        }
        int left=w,top=h,right=-1,bottom=-1;
        for(int y=0;y<h;++y)
        for(int x=0;x<w;++x)
        {
            int v=grey[y*w+x];
            if((inverse?hi-v:v-lo)*255>=(hi-lo)*200) continue;
            if(x<left)left=x; if(x>right)right=x;
            if(y<top)top=y; if(y>bottom)bottom=y;
        }
        int cw=right-left+1,ch=bottom-top+1;
        if(ch<3||cw<3||Math.Max(cw,ch)>Math.Min(ch,cw)*100)
            throw new InvalidDataException("未检测到完整公式，请保留上下标和分式边缘。");

        // 依据模型的 UniMERNet 预处理，保留长宽比、居中补黑边，再做归一化。
        int edge=mode==2?5:0;
        double scale=(double)(Side-2*edge)/Math.Max(cw,ch);
        int dw=(int)Math.Round(scale*cw),dh=(int)Math.Round(scale*ch);
        var bounds=new Rectangle(left,top,cw,ch);
        using(var crop=mode==0?image.Clone(bounds,PixelFormat.Format32bppArgb):GreyCrop(grey,w,bounds))
        using(var resized=new Bitmap(dw,dh,PixelFormat.Format32bppArgb))
        using(var attrs=new ImageAttributes())
        {
            attrs.SetWrapMode(WrapMode.TileFlipXY);
            using(var g=Graphics.FromImage(resized))
            {
                g.InterpolationMode=mode==1?InterpolationMode.HighQualityBilinear:InterpolationMode.HighQualityBicubic;
                g.PixelOffsetMode=PixelOffsetMode.Half;
                g.DrawImage(crop,new Rectangle(0,0,dw,dh),0,0,cw,ch,GraphicsUnit.Pixel,attrs);
            }
            byte[] pixels=Grey(resized);
            var tensor=Enumerable.Repeat(-0.7931f/0.1738f,Side*Side).ToArray();
            // 第二次重试在笔画旁留出白边，避免上下标与黑色补边粘连。
            if(edge>0)
                for(int y=(Side-dh)/2-edge;y<(Side-dh)/2+dh+edge;y++)
                for(int x=(Side-dw)/2-edge;x<(Side-dw)/2+dw+edge;x++)
                    tensor[y*Side+x]=(1f-0.7931f)/0.1738f;
            for(int y=0;y<dh;++y)
            for(int x=0;x<dw;++x)
            {
                float v=pixels[y*dw+x];
                if(inverse) v=255-v;
                tensor[(y+(Side-dh)/2)*Side+x+(Side-dw)/2]=(v/255f-0.7931f)/0.1738f;
            }
            return tensor;
        }
    }

    // 最多执行首遍和两次重试。只允许模型完整退出的结果进入剪贴板和 Word 导出。
    internal static string Read(Bitmap bmp)
    {
        return Read(bmp,null);
    }
    internal static string Read(Bitmap bmp,Action onRetry)
    {
        return ReadBest(bmp,onRetry).Text;
    }
    static Candidate Whole(Bitmap bmp,Action onRetry)
    {
        bool loop=false,limit=false;
        for(int mode=0;mode<3;mode++)
        {
            if(mode==1&&onRetry!=null)onRetry();
            float[] input;
            try{input=Prepare(bmp,mode);}
            catch(InvalidDataException){if(mode==0)throw;continue;}
            int status;
            Candidate candidate=Decode(input,out status);
            if(candidate!=null)return candidate;
            if(status==-3)loop=true;
            if(status==-2)limit=true;
        }
        if(loop)throw new InvalidDataException("识别出现重复，已自动重试。请框选公式，避开边框、编号和正文。");
        if(limit)throw new InvalidDataException("未能完整识别。请裁掉无关内容，较长的多行公式可分行识别。");
        throw new InvalidDataException("未能读出完整符号。请框选一个清晰公式，保留上下标和根号。");
    }

    // 合并原子词元。命令后遇到字母必须保留分隔空格，例如 \alpha x。
    static Candidate Decode(float[] pixels,out int status)
    {
        var ids=new int[1024];
        var error=new byte[1024];
        float[] scores=new float[3+3*ids.Length];
        int count=status=RecognizeScored(ModelDir,pixels,ids,ids.Length,error,error.Length,scores,scores.Length);
        if(count==-2||count==-3||count==0)return null;
        if(count<0)throw new InvalidOperationException("推理失败。"+Encoding.UTF8.GetString(error).TrimEnd('\0'));
        string[] vocab=Alphabet.Value;
        var result=new StringBuilder();
        var marks=new System.Collections.Generic.List<Spot>();
        bool command=false;
        for(int i=0;i<count;++i)
        {
            if(ids[i]<4||ids[i]>=vocab.Length)return null;
            string part=vocab[ids[i]];
            // 负间距和最外层小号字是截图版式痕迹，去掉后交给排版器使用论文公式的标准间距。
            if(part==@"\!" || (result.Length==0 && part==@"\scriptstyle"))continue;
            if(command&&Char.IsLetter(part[0]))result.Append(' ');
            // 保留源码中的候选位置。后续清理命令和拼接分段时通过符号对齐重新定位。
            int index=3+3*i,runner=(int)scores[index+1];
            if(scores[index]<.68f && scores[index+2]>.20f && runner>=4 && runner<vocab.Length
                && Significant(part) && Significant(vocab[runner]))
                marks.Add(new Spot{start=result.Length,length=part.Length,token=part,
                    suggestion=vocab[runner],reason="相近符号的模型分值接近"});
            result.Append(part);
            command=part.Length>1&&part[0]=='\\'&&Char.IsLetter(part[part.Length-1]);
        }
        string text=Clean(result.ToString().Trim());
        if(String.IsNullOrWhiteSpace(text))return null;
        return new Candidate{Text=text,Quality=scores[0]+.055*scores[2]+.004*scores[1],Count=count,
            Marks=MoveSpots(result.ToString(),text,marks)};
    }
}
