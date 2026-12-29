// SPDX-License-Identifier: AGPL-3.0-only
// Pix2Text-MFR 1.5 只做独立识别。主模型的输出、候选分数和历史记录均不参与这里的推理。
using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Imaging;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Web.Script.Serialization;

internal static class SecondEngine
{
    // 目录以当前程序为准，不依赖快捷方式的工作目录。宿主需先将 app 设为 DLL 搜索目录。
    const int Size=384, VocabSize=1868, MaxTokens=1024;
    static readonly string App=Path.Combine(AppDomain.CurrentDomain.BaseDirectory,"app");
    static readonly string Models=Path.Combine(App,"second");
    static readonly UTF8Encoding Utf8=new UTF8Encoding(false,true);
    static readonly Lazy<byte[][]> Table=new Lazy<byte[][]>(LoadTokens);

    [DllImport("SecondInference.dll", CallingConvention=CallingConvention.Cdecl, ExactSpelling=true)]
    static extern int RecognizeSecond([MarshalAs(UnmanagedType.LPWStr)] string folder,
        [In] float[] pixels, int pixelCount, [Out] int[] ids, int capacity,
        [Out] byte[] message, int messageLength);

    // 轻量检查只查看文件，不在 UI 线程装载大模型。实际加载失败时由 Read 给出原因。
    public static bool IsAvailable
    {
        get {
            return Environment.Is64BitProcess && File.Exists(Path.Combine(App,"SecondInference.dll"))
                && File.Exists(Path.Combine(App,"onnxruntime.dll"))
                && File.Exists(Path.Combine(Models,"encoder_model.onnx"))
                && File.Exists(Path.Combine(Models,"decoder_model.onnx"))
                && File.Exists(Path.Combine(Models,"tokenizer.json"));
        }
    }

    // 根据 tokenizer.json 的原始词表重建 ByteLevel BPE 的字节映射。分词合并规则仅用于编码，
    // 解码时要先连接各词元的字节，再统一解释为 UTF-8，避免把跨词元的字符拆坏。
    sealed class Bpe { public Dictionary<string,int> vocab {get;set;} }
    sealed class Tokenizer { public Bpe model {get;set;} }
    static byte[][] LoadTokens()
    {
        var config=new JavaScriptSerializer().Deserialize<Tokenizer>(
            File.ReadAllText(Path.Combine(Models,"tokenizer.json"),Utf8));
        var vocab=config.model.vocab;
        if(vocab.Count!=VocabSize || vocab["<s>"]!=1 || vocab["</s>"]!=2)
            throw new InvalidDataException("第二模型的词表版本不匹配。");
        var symbols=new Dictionary<char,byte>();
        int next=256;
        for(int i=0;i<256;i++){
            bool direct=(i>=33&&i<=126)||(i>=161&&i<=172)||i>=174;
            symbols.Add((char)(direct?i:next++),(byte)i);
        }
        var result=new byte[VocabSize][];
        foreach(var pair in vocab){
            if(pair.Value<5)continue;
            var bytes=new byte[pair.Key.Length];
            for(int i=0;i<bytes.Length;i++)bytes[i]=symbols[pair.Key[i]];
            result[pair.Value]=bytes;
        }
        return result;
    }

    // 模型输出以空格分隔数学原子。仅压缩冗余间距，保留命令与后一个字母之间的边界，
    // 例如不能把反斜杠命令 alpha 和变量 x 拼成一个名为 alphax 的命令。
    static bool Letter(char c){return (c>='a'&&c<='z')||(c>='A'&&c<='Z');}
    static string Compact(string raw)
    {
        var result=new StringBuilder(raw.Length);
        bool command=false;
        for(int i=0;i<raw.Length;){
            char c=raw[i++];
            if(Char.IsWhiteSpace(c))continue;
            if(c=='\\'&&i<raw.Length){
                if(raw[i]=='!'){i++;continue;}
                result.Append(c);
                command=Letter(raw[i]);
                if(!command)result.Append(raw[i++]);
                else while(i<raw.Length && Letter(raw[i]))result.Append(raw[i++]);
            }else{
                if(command&&Letter(c))result.Append(' ');
                command=false;
                result.Append(c);
            }
        }
        return result.ToString().Trim();
    }

    // 为每一行或列计算双三次重采样权重。缩小时增大滤波半径，尽量保留分数线和细小角标。
    sealed class Filter
    {
        internal readonly int[] First=new int[Size];
        internal readonly double[][] Weight=new double[Size][];
        public Filter(int source){
            double scale=source/(double)Size,radius=Math.Max(1,scale);
            for(int i=0;i<Size;i++){
                double center=(i+.5)*scale;
                int first=First[i]=Math.Max(0,(int)Math.Floor(center-2*radius+.5));
                int end=Math.Min(source,(int)Math.Floor(center+2*radius+.5));
                double[] weights=Weight[i]=new double[end-first];
                double sum=0;
                for(int j=first;j<end;j++){
                    double t=Math.Abs(j+.5-center)/radius;
                    double k=t<1?((1.5*t-2.5)*t*t+1):t<2?(((-.5*t+2.5)*t-4)*t+2):0;
                    sum+=k;
                    weights[j-first]=k;
                }
                for(int j=0;j<weights.Length;j++)weights[j]/=sum;
            }
        }
    }
    static byte Clip(double v){return (byte)Math.Max(0,Math.Min(255,(int)(v+.5)));}

    // 透明层与白纸合成。按整张图亮度判断深色背景，去掉过宽留白，不强制裁掉原有的小边距。
    static float[] Prepare(Bitmap original)
    {
        int w=original.Width,h=original.Height;
        if(w<3||h<3||w>20000||h>20000||(long)w*h>24000000)
            throw new InvalidDataException("请截取清晰的单个公式。");
        byte[] pixels=new byte[w*h*3];
        using(var copy=new Bitmap(w,h,PixelFormat.Format24bppRgb)){
            using(var g=Graphics.FromImage(copy)){g.Clear(Color.White);g.DrawImage(original,new Rectangle(0,0,w,h),0,0,w,h,GraphicsUnit.Pixel);}
            var d=copy.LockBits(new Rectangle(0,0,w,h),ImageLockMode.ReadOnly,copy.PixelFormat);
            try{
                for(int y=0;y<h;y++)Marshal.Copy(IntPtr.Add(d.Scan0,d.Stride*y),pixels,w*3*y,w*3);
            }finally{copy.UnlockBits(d);}
        }
        int min=255,max=0;long sum=0;
        for(int j=0;j<pixels.Length;j+=3){
            int value=(29*pixels[j]+150*pixels[j+1]+77*pixels[j+2]+128)>>8;
            min=Math.Min(min,value);max=Math.Max(max,value);sum+=value;
        }
        if(max-min<25)throw new InvalidDataException("第二模型没有找到清晰笔画。");
        bool inverse=sum<128L*w*h;
        int x0=w,y0=h,x1=0,y1=0;
        for(int y=0;y<h;y++)for(int x=0;x<w;x++){
            int j=(y*w+x)*3;
            int value=(29*pixels[j]+150*pixels[j+1]+77*pixels[j+2]+128)>>8;
            if((inverse?max-value:value-min)*255>=(max-min)*220)continue;
            x0=Math.Min(x0,x);y0=Math.Min(y0,y);x1=Math.Max(x1,x+1);y1=Math.Max(y1,y+1);
        }
        if(x1-x0<3||y1-y0<3)throw new InvalidDataException("第二模型未找到完整的公式。");
        int margin=Math.Max(3,(y1-y0)/10);
        x0=Math.Max(0,x0-margin);y0=Math.Max(0,y0-margin);
        x1=Math.Min(w,x1+margin);y1=Math.Min(h,y1+margin);

        // 按官方 DeiT 配置直接缩放到正方形，先做水平方向的抗混叠，再做垂直方向的重采样。
        int rows=y1-y0;
        var fx=new Filter(x1-x0);
        var fy=new Filter(rows);
        var tmp=new byte[rows*Size*3];
        for(int y=0;y<rows;y++)for(int x=0;x<Size;x++){
            int j=((y+y0)*w+x0+fx.First[x])*3;
            double b=0,g=0,r=0;
            foreach(double weight in fx.Weight[x]){
                b+=weight*pixels[j++];g+=weight*pixels[j++];r+=weight*pixels[j++];
            }
            int target=(y*Size+x)*3;
            tmp[target]=Clip(r);tmp[target+1]=Clip(g);tmp[target+2]=Clip(b);
        }
        // RGB 三个平面依次存储，均值和标准差均为 0.5。归一化区间为负一到正一。
        var values=new float[3*Size*Size];
        for(int y=0;y<Size;y++)for(int x=0;x<Size;x++){
            int j=(fy.First[y]*Size+x)*3;
            double r=0,g=0,b=0;
            foreach(double weight in fy.Weight[y]){
                r+=weight*tmp[j];g+=weight*tmp[j+1];b+=weight*tmp[j+2];j+=Size*3;
            }
            int n=y*Size+x;
            float sign=inverse?-1f:1f;
            values[n]=sign*(Clip(r)/127.5f-1f);
            values[n+Size*Size]=sign*(Clip(g)/127.5f-1f);
            values[n+2*Size*Size]=sign*(Clip(b)/127.5f-1f);
        }
        return values;
    }

    // 在后台线程执行。失败会明确报告原因，不向调用者返回部分结果或借用主模型的输出。
    public static string Read(Bitmap image)
    {
        if(image==null)throw new ArgumentNullException("image");
        if(!IsAvailable)throw new FileNotFoundException("第二模型不完整，请检查 app 目录下的组件。");
        float[] input=Prepare(image);
        byte[][] vocab=Table.Value;
        var output=new int[MaxTokens];
        var message=new byte[1024];
        int n=RecognizeSecond(Models,input,input.Length,output,output.Length,message,message.Length);
        if(n<0)throw new InvalidDataException(Encoding.UTF8.GetString(message).TrimEnd('\0'));
        var bytes=new List<byte>(n*4);
        for(int i=0;i<n;i++){
            int id=output[i];
            if(id<5||id>=vocab.Length||vocab[id]==null)
                throw new InvalidDataException("第二模型的词元超出字典范围。");
            bytes.AddRange(vocab[id]);
        }
        string text=Compact(Utf8.GetString(bytes.ToArray()));
        if(String.IsNullOrWhiteSpace(text))throw new InvalidDataException("第二模型未识别出公式。");
        return text;
    }
}
