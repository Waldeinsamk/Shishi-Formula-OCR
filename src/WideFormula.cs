// SPDX-License-Identifier: AGPL-3.0-only
// 宽式识别。结合整图和白色间隙处的分段推理，不查公式库，也不从样例名称推断符号。
using System;
using System.IO;
using System.Drawing;
using System.Drawing.Imaging;
using System.Text.RegularExpressions;
using System.Linq;
using System.Collections.Generic;

internal static partial class FormulaEngine
{
    // 仅用于同一图片的候选排序，不能用作公式正确率。
    internal sealed class Candidate
    {
        public string Text,Method="整图",Alternative,AltMethod;
        public int Count;
        public double Quality;
        public bool Wide,SmallPrint;
        public List<Spot> Marks=new List<Spot>();
        public ReviewInfo Review;
    }
    sealed class Cut { public int X; public double Merit; public string End; }

    // 去掉没有换行和列分隔的单格数组外壳，恢复三角函数及标准字号。保留数学语义和完整矩阵。
    static string Clean(string text)
    {
        var shell=Regex.Match(text,@"^\\begin\{array\}\{[clr]\}\{(.*)\}\\end\{array\}$");
        if(shell.Success&&!shell.Groups[1].Value.Contains(@"\\")&&!text.Contains("&")&&
            !shell.Groups[1].Value.Contains(@"\end{array}"))text=shell.Groups[1].Value;
        text=Regex.Replace(text,@"\\mathrm\{(cos|sin|tan|cot|ln|log|exp)\}(?=[A-Za-z])",@"\$1 ");
        text=Regex.Replace(text,@"\\mathrm\{(cos|sin|tan|cot|ln|log|exp)\}",@"\$1");
        // 当模型把撇号放入上标时，显式写为 prime，避免渲染器再抬高一个层级。
        text=text.Replace("^{'}",@"^{\prime}").Replace("^{''}",@"^{\prime\prime}");
        // 重复的上下标操作符不带底数，保留原来的操作符和唯一参数。
        text=Regex.Replace(text,@"([_^])\{\1([A-Za-z0-9])\}","$1{$2}");
        return Regex.Replace(text,@"\\(?:textstyle|scriptstyle|scriptscriptstyle)(?![A-Za-z])\s*","").Trim();
    }
    // 筛掉局部缺失的大括号、未闭合环境和不能在分段边界组合的 TeX 命令。
    static bool Sound(string text)
    {
        int depth=0;
        for(int i=0;i<text.Length;i++){
            if(text[i]=='\\'){i++;continue;}
            if(text[i]=='{')depth++;
            if(text[i]=='}'&&--depth<0)return false;
        }
        return depth==0&&Regex.Matches(text,@"\\left(?![A-Za-z])").Count==Regex.Matches(text,@"\\right(?![A-Za-z])").Count
          &&Regex.Matches(text,@"\\begin\{").Count==Regex.Matches(text,@"\\end\{").Count;
    }

    // 计算原图明暗投影，间隙只选完全没有前景笔画的列和行。
    sealed class Layout {
        public int w,h,x0,x1,y0,y1;
        public int[] col,row;
        public byte[] ink;
        public Layout(Bitmap bmp) {
            w=bmp.Width;h=bmp.Height;
            col=new int[w];row=new int[h];ink=Grey(bmp);
            int lo=255,hi=0;long sum=0;
            foreach(byte v in ink){lo=Math.Min(lo,v);hi=Math.Max(hi,v);sum+=v;}
            bool inv=sum<128L*ink.Length;
            x0=w;y0=h;x1=y1=0;
            for(int y=0;y<h;++y)for(int x=0;x<w;++x){
                int k=y*w+x,v=ink[k];
                bool hasInk=(inv?hi-v:v-lo)*255<(hi-lo)*211;
                ink[k]=(byte)(hasInk?1:0);
                if(!hasInk)continue;
                col[x]++;row[y]++;
                x0=Math.Min(x0,x);y0=Math.Min(y0,y);x1=Math.Max(x+1,x1);y1=Math.Max(y+1,y1);
            }
        }
        public int Width{get{return x1-x0;}}
        public int Height{get{return y1-y0;}}
        // 行间大空白兼顾上下标；要求上下两侧都有宽而完整的内容。
        public int BreakRow(){
            int best=0,where=-1;
            for(int y=y0;y<y1;){
                if(row[y]>0){y++;continue;}
                int a=y;
                while(y<y1&&row[y]==0)y++;
                if(y-a>best&&a-y0>.22*Height&&y1-y>.22*Height){best=y-a;where=(a+y)/2;}
            }
            if(best<Math.Max(4,.096*Height))return -1;
            for(int i=0;i<2;i++){
                int left=w,right=0;
                for(int y=i==0?y0:where;y<(i==0?where:y1);y++)
                for(int x=x0;x<x1;x++)if(ink[y*w+x]!=0){left=Math.Min(left,x);right=Math.Max(right,x);}
                if(right-left<.31*Width)return -1;
            }
            return where;
        }
        // 扫描两边都有空列的独立墨迹块。分数线必须连续，且线上、线下各有一块文字。
        public IEnumerable<Rectangle> FractionBoxes(){
            for(int x=x0;x<x1;){
                int start=x;
                while(x<x1&&col[x]>0)x++;
                int end=x;
                while(x<x1&&col[x]==0)x++;
                int width=end-start;
                if(width<Math.Max(5,.10*Height)||width>2*Height)continue;
                int top=y1,bottom=y0,line=-1,last=-1,blocks=0;
                bool active=false;
                for(int y=y0;y<y1;y++){
                    int n=0;
                    for(int k=start;k<end;k++)n+=ink[y*w+k];
                    if(n>0&&!active)blocks++;
                    active=n>0;
                    if(n>0){top=Math.Min(top,y);bottom=y+1;}
                    if(n<.95*width)continue;
                    if(line<0)line=y;
                    last=y;
                }
                int ht=bottom-top;
                if(blocks<3||line<0||ht<.32*Height||last-line>.12*ht)continue;
                if(line-top<.20*ht||bottom-last<.20*ht)continue;
                yield return Rectangle.FromLTRB(start,top,end,bottom);
            }
        }
        // 判断分数线两侧是否有一对贴近的窄高括号，避免把真正的组合数直接改成分式。
        public bool InParentheses(Rectangle box){
            foreach(int step in new[]{-1,1}){
                int x=step<0?box.Left-1:box.Right;
                int gap=0;
                while(x>=x0&&x<x1&&col[x]==0){x+=step;gap++;}
                if(gap>.28*box.Height)return false;
                int top=y1,bottom=y0,n=0;
                while(x>=x0&&x<x1&&col[x]>0){
                    for(int y=y0;y<y1;y++)if(ink[y*w+x]!=0){
                        top=Math.Min(top,y);bottom=Math.Max(bottom,y+1);
                    }
                    x+=step;n++;
                }
                int h=bottom-top;
                if(h<.68*box.Height||h>1.50*box.Height||n>.46*h)return false;
                if(Math.Abs(top+bottom-box.Top-box.Bottom)>.38*box.Height)return false;
                // 圆括号中部外凸、两端内收。按朝外方向计算墨迹重心，拒绝直线和无关字母。
                double edge=0,mid=0;
                int ec=0,mc=0;
                for(int j=1;j<=n;j++)for(int y=top;y<bottom;y++){
                    if(ink[y*w+x-step*j]==0)continue;
                    double d=Math.Abs((y+.5-top)/h-.5);
                    if(d>.32){edge+=j;ec++;}
                    if(d<.12){mid+=j;mc++;}
                }
                if(ec==0||mc==0||edge/ec-mid/mc<n*.14)return false;
            }
            return true;
        }
        // 通过横竖笔画检出孤立的等号和加号，额外保留高括号前的安全断点。
        public List<Cut> Cuts(){
            var cuts=new List<Cut>();
            for(int x=x0;x<x1;){
                int start=x;
                while(x<x1&&col[x]!=0)x++;
                int end=x;
                while(x<x1&&col[x]==0)x++;
                if(start==x0||end==x1)continue;
                int prev=start-1;
                while(prev>=x0&&col[prev]==0)prev--;
                int top=y1,bottom=y0,lines=0,blocks=0;bool was=false;
                for(int y=y0;y<y1;y++){
                    int dark=0;for(int j=start;j<end;j++)dark+=ink[y*w+j];
                    if(dark>0){top=Math.Min(top,y);bottom=Math.Max(bottom,y+1);}
                    if(dark>=.86*(end-start))lines++;
                    if(dark>0&&!was)blocks++;
                    was=dark>0;
                }
                int width=end-start,height=bottom-top;
                double ratio=height/(double)width,center=((start+end)/2.0-x0)/Width;
                if(center<.13||center>.81)continue;
                int before=(prev+start+1)/2,after=(x+end)/2;
                // 紧挨窄高括号的空白可把整个括号表达式保留在一个区域内。
                if(height>.82*Height&&ratio>3&&blocks==1&&center<.53&&start-prev>2)
                    cuts.Add(new Cut{X=before,Merit=3.6-Math.Abs(center-.42),End=""});
                if(width<.10*Height||width>.72*Height||lines==0||start-prev<2||x-end<1)continue;
                bool eq=blocks==2&&ratio>.17&&ratio<.67&&lines>=2;
                bool plus=blocks==1&&ratio>.76&&ratio<1.26&&lines<.28*height&&col.Skip(start).Take(width).Max()>=height*.92;
                if(!eq&&!plus)continue;
                cuts.Add(new Cut{X=after,Merit=(eq?3.1:2.45)-Math.Abs(center-.48)*2,End=eq?"=":"+"});
            }
            return cuts.OrderByDescending(c=>c.Merit).ToList();
        }
    }
    // 独立识别小块，断点已在原图空白处，保留全部非空像素。局部失败不覆盖整图结果。
    static Candidate Segment(Bitmap bmp,Rectangle region,int mode){
        try{
            using(var cut=bmp.Clone(region,PixelFormat.Format32bppArgb)){
                int status;
                var part=Decode(Prepare(cut,mode),out status);
                if(part==null||!Sound(part.Text)||part.Text.Contains(@"\begin{array}"))return null;
                return part;
            }
        }catch(InvalidDataException){return null;}
    }
    // 断点位于运算符后。必须由识别器读出该运算符，不能假定丢失的内容。
    static Candidate Join(Candidate a,Candidate b,string ending,bool rows){
        if(a==null||b==null)return null;
        string left=a.Text,right=b.Text;
        // 某些断点位于大括号内部。左右片段的定界符类型相符时才合并不可见的半边括号。
        if(!rows&&left.EndsWith(@"\right.",StringComparison.Ordinal)){
            var close=Regex.Match(right,@"\\(?:big|Big|bigg|Bigg)r?(\]|\)|\\\})$");
            if(!close.Success)return null;
            string open=close.Groups[1].Value=="]"?"[":close.Groups[1].Value==")"?"(":@"\{";
            if(!left.Contains(@"\left"+open))return null;
            left=left.Substring(0,left.Length-7);
            right=right.Substring(0,close.Index)+@"\right"+close.Groups[1].Value;
        }
        if(ending!=""&&!left.TrimEnd('}', ' ').EndsWith(ending,StringComparison.Ordinal))return null;
        if(!rows&&(right.StartsWith("^")||right.StartsWith("_")||right.StartsWith("=")))return null;
        string text=rows?@"\begin{aligned}&"+left+@"\\&"+right+@"\end{aligned}":left+" "+right;
        if(!Sound(text))return null;
        // 仅在完整语句中转移低置信度位置，确保号段与清理后的 LaTeX 相符。
        var marks=MoveSpots(a.Text,left,a.Marks,rows?@"\begin{aligned}&".Length:0);
        marks.AddRange(MoveSpots(b.Text,right,b.Marks,text.Length-right.Length-(rows?@"\end{aligned}".Length:0)));
        return new Candidate{Text=text,Method=rows?"分行":"分段",Count=a.Count+b.Count,Marks=marks,
            Quality=(a.Quality*a.Count+b.Quality*b.Count)/(a.Count+b.Count)};
    }
    // 原图宽度压缩到 384 像素后，细分数线很容易消失。仅在不同结果有歧义时做局部核验。
    static void VerifyFractions(Bitmap bmp,Layout layout,List<Candidate> choices){
        if(choices.Count<2||!choices.Any(c=>c.Text.Contains(@"\frac")||c.Text.Contains(@"\binom")))return;
        var regions=layout.FractionBoxes().OrderByDescending(b=>layout.InParentheses(b))
            .ThenByDescending(b=>b.Height).Take(5);
        var seen=new HashSet<string>();
        foreach(var box in regions){
            var detail=Segment(bmp,box,0);
            // 局部结果中的细小标点可能消失，证据不足时不给任何候选加权。
            if(detail==null||detail.Quality<=-.07||!detail.Text.StartsWith(@"\frac{"))continue;
            string frac=detail.Text,binom=@"\binom"+frac.Substring(5);
            if(layout.InParentheses(box)){
                // 只在分子、分母和左右括号均已核对，且只命中一处时，恢复原图中的分数线。
                foreach(var c in choices){
                    // 整图保留原始读数，供用户手动对照；多个组合数或同名分式属于歧义情形。
                    if(c.Method!="分段"||Regex.Matches(c.Text,@"\\binom\{").Count!=1)continue;
                    int pos=c.Text.IndexOf(binom,StringComparison.Ordinal);
                    if(pos<0||c.Text.LastIndexOf(binom,StringComparison.Ordinal)!=pos||c.Text.Contains(frac))continue;
                    string adjusted=c.Text.Substring(0,pos)+@"\left("+frac+@"\right)"+c.Text.Substring(pos+binom.Length);
                    c.Marks=MoveSpots(c.Text,adjusted,c.Marks);
                    c.Text=adjusted;
                }
            }
            // 可独立读出的局部公式只为已有候选提供证据，不自行补写字符或运算符。
            if(!seen.Add(frac)||!choices.Any(c=>c.Text.Contains(frac)))continue;
            foreach(var c in choices)if(!c.Text.Contains(frac))c.Quality-=.055;
        }
    }
    // 只在横向内容密集的公式上使用额外推理，普通短式继续走原有快速路径。
    static Candidate ReadLayout(Bitmap bmp,Action onRetry){
        Candidate whole=null;
        InvalidDataException failure=null;
        try{whole=Whole(bmp,onRetry);}catch(InvalidDataException ex){failure=ex;}
        if(bmp.Width>=bmp.Height*2&&bmp.Width>=300&&(whole==null||whole.Count>=80)){
            var layout=new Layout(bmp);
            if(layout.Width>=layout.Height*4&&layout.Height>7){
                int row=layout.BreakRow();
                var choices=new List<Candidate>();
                if(whole!=null&&Sound(whole.Text))choices.Add(whole);
                if(row>0){
                    var a=Segment(bmp,new Rectangle(0,0,bmp.Width,row),0);
                    var b=Segment(bmp,new Rectangle(0,row,bmp.Width,bmp.Height-row),0);
                    var combined=Join(a,b,"",true);
                    if(combined!=null)choices.Add(combined);
                }else if(layout.Width>=layout.Height*9){
                    var cuts=layout.Cuts();
                    foreach(var c in cuts.Take(3)){
                        var a=Segment(bmp,new Rectangle(0,0,c.X,bmp.Height),0);
                        var b=Segment(bmp,new Rectangle(c.X,0,bmp.Width-c.X,bmp.Height),0);
                        var combined=Join(a,b,c.End,false);
                        if(combined!=null){
                            // 两段可信度接近时，优先选择较短的最长片段，减少极细笔画的缩放损失。
                            double aspect=(double)Math.Max(c.X-layout.x0,layout.x1-c.X)/layout.Height;
                            combined.Quality-=.002*Math.Max(0,aspect-8);
                            choices.Add(combined);
                        }
                    }
                }
                if(row<0&&layout.Width>=layout.Height*9)VerifyFractions(bmp,layout,choices);
                if(choices.Count>0){
                    var best=choices.OrderByDescending(c=>c.Quality).First();
                    best.Wide=true;
                    // 细节密集且原始笔画像素有限时提醒核对，不把启发式阈值解释为准确率。
                    best.SmallPrint=layout.Height<76||layout.Width<best.Count*6;
                    var other=choices.Where(c=>c.Method!=best.Method&&c.Text!=best.Text).OrderByDescending(c=>c.Quality).FirstOrDefault();
                    if(other!=null){best.Alternative=other.Text;best.AltMethod=other.Method;}
                    return best;
                }
            }
        }
        if(whole!=null)return whole;
        throw failure;
    }
}
