// SPDX-License-Identifier: AGPL-3.0-only
// 以图像笔画边缘的实际扩散宽度估计模糊程度，不读取 DPI、文件名、路径或识别结果。
using System;
using System.Drawing;
using System.Drawing.Imaging;
using System.Runtime.InteropServices;

internal static class ImageQuality
{
    // Blur 是像素尺度的近似边缘扩散量，不能解释为 OCR 准确率或拍摄参数。
    public sealed class Result {
        public int Level;
        public double Blur;
        public string Hint;
        internal double Noise;
        // 0 表示未发现明确方向，1 表示横向拖影，2 表示纵向拖影。
        internal int Axis;
    }

    // 只读扫描原图，以标准亮度权重转灰度。透明黑字铺白底，透明白字铺黑底。
    static byte[] Gray(Bitmap bmp) {
        if(bmp==null)throw new ArgumentNullException("bmp");
        int w=bmp.Width,h=bmp.Height,n=checked(w*h);
        byte[] gray=new byte[n],row=new byte[checked(4*w)],alpha=null;
        long visible=0,light=0;
        var data=bmp.LockBits(new Rectangle(0,0,w,h),ImageLockMode.ReadOnly,PixelFormat.Format32bppArgb);
        try{
            for(int y=0;y<h;y++){
                Marshal.Copy(IntPtr.Add(data.Scan0,y*data.Stride),row,0,row.Length);
                for(int x=0;x<w;x++){
                    int i=y*w+x,j=x*4,a=row[j+3];
                    int g=(row[j]*29+row[j+1]*150+row[j+2]*77+128)>>8;
                    gray[i]=(byte)g;
                    if(a!=255){
                        if(alpha==null)alpha=new byte[n];
                        alpha[i]=(byte)(255-a);
                    }
                    visible+=a;light+=g*a;
                }
            }
        }finally{bmp.UnlockBits(data);}
        // 对大部分区域透明、可见笔画偏亮的图片选择深色底，避免白色笔画消失。
        if(alpha!=null){
            int bg=visible<.65*255*n&&light>160*visible?0:255;
            for(int i=0;i<n;i++)gray[i]=(byte)((gray[i]*(255-alpha[i])+bg*alpha[i]+127)/255);
        }
        return gray;
    }

    // 直方图取分位数，不排序全图。小规模离群点、极暗孤点不会单独决定对比度。
    static int Quantile(int[] hist,int start,double fraction) {
        int total=0;
        for(int i=start;i<hist.Length;i++)total+=hist[i];
        int rank=Math.Max(1,(int)Math.Ceiling(total*fraction));
        for(int i=start;i<hist.Length;i++)if((rank-=hist[i])<=0)return i;
        return 0;
    }
    static int[] Histogram(byte[] gray) {
        int[] h=new int[256];
        foreach(byte b in gray)h[b]++;
        return h;
    }

    // 通过对角高频残差的较低分位估计平坦区噪声，减轻文字边缘对估计的影响。
    static double NoiseFloor(byte[] a,int w) {
        int[] hist=new int[511];
        for(int i=w+1;i<a.Length;i+=2)
            if(i%w!=0)hist[Math.Abs(a[i]-a[i-1]-a[i-w]+a[i-w-1])]++;
        return Quantile(hist,0,.32)/.824;
    }

    // 仅统计接近轴向的边缘。每个方向分别观察亮到暗、暗到亮的斜率，
    // 防止一条孤立亮边、裁切边框或几粒噪声造成方向性误判。
    sealed class AxisEdges {
        readonly int[] all=new int[256],up=new int[256],down=new int[256];
        public void Add(int gradient){
            int g=(Math.Abs(gradient)+4)/8;
            all[g]++;
            if(gradient>0)up[g]++;else down[g]++;
        }
        public int ReliableSlope(int floor,int total){
            int count=0;
            for(int i=floor;i<256;i++)count+=all[i];
            if(count<Math.Max(64,total*.09))return 0;
            int slope=Quantile(all,floor,.955);
            int positive=0,negative=0;
            for(int i=Math.Max(floor,slope/2);i<256;i++){
                positive+=up[i];negative+=down[i];
            }
            if(Math.Min(positive,negative)<Math.Max(12,count*.025))return 0;
            return slope;
        }
    }

    // 梯度用 Sobel 核。中间的对称差分避免单像素反锯齿变化被当成模糊。
    public static Result Inspect(Bitmap bmp) {
        var a=Gray(bmp);
        int w=bmp.Width,h=bmp.Height;
        int[] hist=Histogram(a);
        int lo=Quantile(hist,0,.001),hi=Quantile(hist,0,.999);
        var result=new Result{Hint=""};
        if(w<3||h<3||hi-lo<20){
            result.Hint="可用的边缘较少，请检查图片是否包含完整公式。";
            return result;
        }
        result.Noise=NoiseFloor(a,w);
        if(result.Noise>=4)a=Smooth(a,w,.52);
        int[] edges=new int[256];
        int peak=0;
        var horizontal=new AxisEdges();
        var vertical=new AxisEdges();
        for(int y=1;y<h-1;y++)for(int x=1;x<w-1;x++){
            int p=y*w+x;
            int dx=a[p-w+1]-a[p-w-1]+2*(a[p+1]-a[p-1])+a[p+w+1]-a[p+w-1];
            int dy=a[p+w-1]-a[p-w-1]+2*(a[p+w]-a[p-w])+a[p+w+1]-a[p-w+1];
            int g=(int)(Math.Sqrt(dx*dx+dy*dy)/8+.5);
            edges[g]++;
            if(g>peak)peak=g;
            // 排除斜线交叉处的混合梯度，以免将笔画方向当作相机的运动方向。
            if(Math.Abs(dx)>2*Math.Abs(dy))horizontal.Add(dx);
            else if(Math.Abs(dy)>2*Math.Abs(dx))vertical.Add(dy);
        }
        // 忽略背景与微弱噪声，取显著边缘中较强的一组，降低细线相互重叠的影响。
        int floor=Math.Max(3,Math.Max(peak/12,(int)Math.Min(22,1.5*result.Noise)));
        int slope=Quantile(edges,floor,.955);
        int edgeCount=0;
        for(int i=floor;i<edges.Length;i++)edgeCount+=edges[i];
        if(slope==0||edgeCount<36){
            result.Hint="有效边缘较少，请检查公式是否完整。";
            return result;
        }
        // 理想阶跃经高斯平滑后的中心斜率与扩散宽度成反比，扣除差分核的固有宽度。
        double width=.39894228*(hi-lo)/slope;
        result.Blur=Math.Sqrt(Math.Max(0,width*width-.65*.65));

        // 当另一方向仍然锐利时，用较弱方向的阶跃斜率估计一维拖影长度，
        // 再由均匀盒核的离散方差折算为像素宽度。证据不足时沿用整体估计。
        int sx=horizontal.ReliableSlope(floor,edgeCount),sy=vertical.ReliableSlope(floor,edgeCount);
        int sharp=Math.Max(sx,sy),weak=Math.Min(sx,sy);
        if(weak>0&&sharp>=1.9*weak&&sharp>=.285*(hi-lo)&&weak<=.245*(hi-lo)){
            result.Axis=sx<sy?1:2;
            double length=(double)(hi-lo)/weak;
            result.Blur=Math.Max(result.Blur,Math.Sqrt((length*length-1)/12));
        }
        result.Level=result.Blur<.77?0:result.Blur<1.5?1:result.Blur<2.75?2:3;
        switch(result.Level){
            case 1:result.Hint="图片略模糊，请核对上下标和撇号。";break;
            case 2:result.Hint="图片明显模糊，建议放大原文后重新截图。";break;
            case 3:result.Hint="图片严重模糊，细小符号可能缺失，建议换用清晰原图。";break;
        }
        if(result.Axis!=0)
            result.Hint=(result.Axis==1?"疑似横向拖影":"疑似纵向拖影")+"，请重点核对细笔画和上下标。";
        return result;
    }

    // 一维高斯核分两次卷积，边界采用最近像素延拓，不在紧贴图边的笔画旁引入黑线。
    static byte[] Smooth(byte[] a,int w,double sigma,int axis=0) {
        int radius=(int)Math.Ceiling(2.65*sigma),h=a.Length/w;
        double[] k=new double[2*radius+1];
        double sum=0;
        for(int i=-radius;i<=radius;i++)sum+=(k[i+radius]=Math.Exp(-.5*i*i/(sigma*sigma)));
        for(int i=0;i<k.Length;i++)k[i]/=sum;
        // 检出拖影后只沿扩散方向计算锐化用的低频分量，保护另一方向的清晰边缘。
        var temp=axis==2?a:new byte[a.Length];
        if(axis!=2)for(int y=0;y<h;y++)for(int x=0;x<w;x++){
            double v=0;
            for(int d=-radius;d<=radius;d++)
                v+=k[d+radius]*a[y*w+Math.Min(w-1,Math.Max(0,x+d))];
            temp[y*w+x]=(byte)(v+.5);
        }
        if(axis==1)return temp;
        var b=new byte[a.Length];
        for(int y=0;y<h;y++)for(int x=0;x<w;x++){
            double v=0;
            for(int d=-radius;d<=radius;d++)
                v+=k[d+radius]*temp[Math.Min(h-1,Math.Max(0,y+d))*w+x];
            b[y*w+x]=(byte)(v+.5);
        }
        return b;
    }

    // 生成独立增强副本。清晰图直接复制，未确认模糊时不进行锐化。
    public static Bitmap Enhance(Bitmap bmp,Result info) {
        if(info==null)info=Inspect(bmp);
        if(info.Level<=0)return (Bitmap)bmp.Clone();
        int w=bmp.Width,h=bmp.Height;
        byte[] a=Gray(bmp);
        // 仅在噪声明显时混入轻度平滑，给高对比细笔画保留更多原始信息。
        if(info.Noise>=3){
            var soft=Smooth(a,w,.62);
            for(int i=0;i<a.Length;i++){
                int d=soft[i]-a[i];
                a[i]=(byte)Math.Round(a[i]+d*(Math.Abs(d)>2*info.Noise?.20:.65));
            }
        }
        // 有界的反锐化掩模加上温和的对比度拉伸。保留连续灰阶，避免阈值化抹去小数点。
        int[] hist=Histogram(a);
        int lo=Quantile(hist,0,.001),hi=Quantile(hist,0,.999);
        double mid=(lo+hi)/2.0;
        double gain=Math.Min(1.34,Math.Max(1.0,255.0/Math.Max(1,hi-lo)));
        double radius=Math.Max(.9,Math.Min(2.7,info.Blur*.95));
        double strength=info.Level==1?.85:info.Level==2?1.35:1.65;
        var smooth=Smooth(a,w,radius,info.Axis);
        // 在新位图上填充像素，不锁定原图的写权限。输出同尺寸、不反转黑底。
        var output=new Bitmap(w,h,PixelFormat.Format32bppArgb);
        try{
            var data=output.LockBits(new Rectangle(0,0,w,h),ImageLockMode.WriteOnly,PixelFormat.Format32bppArgb);
            try{
                byte[] row=new byte[4*w];
                for(int y=0;y<h;y++){
                    for(int x=0;x<w;x++){
                        int i=y*w+x;
                        double d=a[i]-smooth[i];
                        double detail=Math.Sign(d)*Math.Max(0,Math.Abs(d)-Math.Min(8,.75*info.Noise));
                        double value=mid+(a[i]-mid+strength*detail)*gain;
                        byte v=(byte)Math.Max(0,Math.Min(255,Math.Round(value)));
                        row[4*x]=row[4*x+1]=row[4*x+2]=v;row[4*x+3]=255;
                    }
                    Marshal.Copy(row,0,IntPtr.Add(data.Scan0,y*data.Stride),row.Length);
                }
            }finally{output.UnlockBits(data);}
            return output;
        }catch{output.Dispose();throw;}
    }
}
