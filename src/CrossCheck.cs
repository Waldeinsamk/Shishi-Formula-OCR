// SPDX-License-Identifier: AGPL-3.0-only
// 双模型交叉核验。所有比较都基于当前位图的实际推理，程序不内置测试图片的参考答案。
using System;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using System.Collections.Generic;
using System.Drawing;
using System.Threading.Tasks;

internal static partial class FormulaEngine
{
    // 坐标以 UTF-16 源码位置为准，与 Windows 和浏览器的选择范围一致。
    public sealed class Spot
    {
        public int start,length;
        public string token,suggestion,reason;
    }
    public sealed class Reading
    {
        public string title,latex;
        public Spot[] marks;
    }
    public sealed class ReviewInfo
    {
        public string hint,state;
        public int level;
        public bool paired;
        public double spread;
        public Reading[] choices;
    }
    sealed class Glyph {public string value,source;public int index;}
    static readonly Regex Symbols=new Regex(@"\\(?:begin|end)\{[a-zA-Z*]+\}(?:\{[lcr|]+\})?|\\[a-zA-Z]+|\\.|[^\s]",RegexOptions.Compiled);
    static readonly Regex Style=new Regex(@"^\\(?:left|right|[bB]igg?[lrm]?|quad|qquad|[!,:; ]|displaystyle|textstyle|scriptstyle|scriptscriptstyle|it|rm|bf|sf|mathrm|mathsf|mathbf|mathit|mathcal|boldsymbol|pmb|text|operatorname|limits|nolimits|thinspace|,|hspace|vphantom)$",RegexOptions.Compiled);
    // 归一化只用来比较，原始候选另行保留。忽略字号、公式环境外壳以及等价命令的写法。
    static string Canonical(string s){
        if(s=="{"||s=="}"||s=="&"||s=="~"||s==@"\\"||s==@"\cal"||s==@"\mathop"||s.StartsWith(@"\begin{")||s.StartsWith(@"\end{")||Style.IsMatch(s))return "";
        switch(s){
            case @"\dfrac":case @"\tfrac":return @"\frac";
            case @"\ne":return @"\neq";
            case @"\le":return @"\leq";
            case @"\ge":return @"\geq";
            case @"\to":return @"\rightarrow";
            case "'":return @"\prime";
            case @"\intercal":return "T";
            case @"\overline":return @"\bar";
            case @"\vert":case @"\lvert":case @"\rvert":return "|";
            case @"\Vert":case @"\lVert":case @"\rVert":return @"\|";
        }
        return s;
    }
    static bool Significant(string s){
        return Canonical(s)!=""&&s!=@"\\"&&s!="."&&s!=","&&s!=";"&&s!=":"&&s!="^"&&s!="_";
    }
    static List<Glyph> Units(string text){
        var parts=new List<Glyph>();
        foreach(Match m in Symbols.Matches(text)){
            string value=Canonical(m.Value);
            if(value.Length!=0)parts.Add(new Glyph{value=value,source=m.Value,index=m.Index});
        }
        return parts;
    }
    // 小规模动态规划建立最小编辑对齐，限制矩阵大小，避免极端输入耗尽内存。
    static int Align(List<Glyph> a,List<Glyph> b,out int[] map,out int[] gaps){
        int n=a.Count,m=b.Count;
        map=Enumerable.Repeat(-1,n).ToArray();
        gaps=Enumerable.Repeat(-1,n+1).ToArray();
        if(n==0||m==0||(long)n*m>1800000)return n+m;
        var z=new int[n+1,m+1];
        for(int i=0;i<=n;i++)z[i,0]=i;
        for(int j=0;j<=m;j++)z[0,j]=j;
        for(int i=1;i<=n;i++)for(int j=1;j<=m;j++){
            int sub=a[i-1].value==b[j-1].value?0:1;
            z[i,j]=Math.Min(z[i-1,j-1]+sub,1+Math.Min(z[i-1,j],z[i,j-1]));
        }
        // 只提示缺口邻近的已有符号，绝不将缺失的字符直接补进公式。
        int x=n,y=m;
        while(x>0||y>0){
            if(x>0&&y>0&&z[x,y]==z[x-1,y-1]+(a[x-1].value==b[y-1].value?0:1)){
                map[--x]=--y;
            }else if(x>0&&z[x,y]==1+z[x-1,y])x--;
            else gaps[x]=--y;
        }
        return z[n,m];
    }
    // 移动低分位置时还要校验字符本身，禁止在拼接后的错误位置上标红。
    static List<Spot> MoveSpots(string src,string dest,List<Spot> marks,int shift=0){
        var result=new List<Spot>();
        if(marks==null||marks.Count==0)return result;
        int[] map=null,gaps;
        List<Glyph> a=null,b=null;
        if(src!=dest){
            a=Units(src);b=Units(dest);
            Align(a,b,out map,out gaps);
        }
        foreach(var mark in marks){
            int pos=mark.start;
            if(map!=null){
                int i=a.FindIndex(t=>t.index==pos);
                if(i<0||map[i]<0)continue;
                pos=b[map[i]].index;
            }
            if(pos<0||pos+mark.length>dest.Length||dest.Substring(pos,mark.length)!=mark.token)continue;
            result.Add(new Spot{start=pos+shift,length=mark.length,token=mark.token,suggestion=mark.suggestion,reason=mark.reason});
        }
        return result;
    }

    // 末尾小标点很容易由模型凭空生成。只有最右边的独立笔画显著高于标点时才清理。
    static bool TallEnd(Bitmap image){
        var layout=new Layout(image);
        if(layout.Height<18)return false;
        int top=layout.y1,bot=layout.y0;
        for(int x=layout.x1-1;x>=layout.x0&&layout.col[x]>0;x--){
            for(int y=layout.y0;y<layout.y1;y++)if(layout.ink[y*layout.w+x]!=0){
                top=Math.Min(top,y);bot=Math.Max(bot,y+1);
            }
        }
        int width=0;
        for(int x=layout.x1-1;x>=layout.x0&&layout.col[x]>0;x--)width++;
        return bot-top+1>=.23*layout.Height||width>=.14*layout.Height;
    }
    // 保留粗体意图，兼容 KaTeX 对小写希腊字母和模拟粗体的处理差异。
    static string Polish(string text,bool tall){
        if(tall&&!text.EndsWith(@"\right.",StringComparison.Ordinal)&&!text.EndsWith(@"\left.",StringComparison.Ordinal)&&
            Regex.IsMatch(text,@"(?<!\\)[.,;]$"))text=text.Substring(0,text.Length-1).TrimEnd();
        text=Regex.Replace(text,@"\\operatorname\{(cos|sin|tan|exp|log|ln|cot)\}",m=>@"\"+m.Groups[1].Value+" ");
        text=Regex.Replace(text,@"\\\\(?=\\end\{(?:array|aligned|cases|matrix|[bpv]matrix)\}$)","");
        text=Regex.Replace(text,@"\\(?:mathbf|pmb)\{(\\(?:alpha|beta|gamma|delta|epsilon|varepsilon|zeta|eta|theta|vartheta|iota|kappa|lambda|mu|nu|xi|pi|rho|sigma|tau|upsilon|phi|varphi|chi|psi|omega|Gamma|Delta|Theta|Lambda|Xi|Pi|Sigma|Upsilon|Phi|Psi|Omega))\}",@"\boldsymbol{$1}");
        return Regex.Replace(text,@"\\pmb\{([a-zA-Z])\}",@"\mathbf{$1}");
    }
    static string RiskPair(string s){
        switch(s){
            case @"\nu":return "v";case @"\rho":return "p";case @"\ell":return "l";
            case @"\prime":return "t";case @"\varepsilon":return @"\epsilon";
            case @"\alpha":return "a";case @"\gamma":return "r";
            case "O":return "0";case "l":return "1";
        }
        return null;
    }
    // 多次推理之间只有局部差异时才精确定位。对整体完全不一致的结果只给出整式提醒。
    static List<Spot> Compare(string text,string other,string label,out double ratio){
        var a=Units(text);var b=Units(other);int[] map,gaps;
        int dist=Align(a,b,out map,out gaps);
        ratio=(double)dist/Math.Max(1,Math.Max(a.Count,b.Count));
        var output=new List<Spot>();
        if(ratio>.34&&dist>2)return output;
        for(int i=0;i<a.Count;i++){
            var token=a[i];
            if(!Significant(token.source))continue;
            if(map[i]<0||a[i].value!=b[map[i]].value){
                string alt=map[i]<0?"":b[map[i]].source;
                output.Add(new Spot{start=token.index,length=token.source.Length,token=token.source,suggestion=alt,
                    reason=map[i]<0?label+"未读出此符号":label+"的读法不同"});
            }
        }
        for(int i=0;i<gaps.Length&&a.Count>0;i++)if(gaps[i]>=0&&Significant(b[gaps[i]].source)){
            var token=a[Math.Max(0,i-1)];
            output.Add(new Spot{start=token.index,length=token.source.Length,token=token.source,
                suggestion="",reason=label+"在这一处附近多读出 "+b[gaps[i]].source});
        }
        return output;
    }
    // 符号结构相近时，才让增强图和不同模型共同支持一次替换。不得把不完整的整式投票成推荐结果。
    static double Distance(string a,string b){
        var x=Units(a);var y=Units(b);int[] map,gaps;
        return (double)Align(x,y,out map,out gaps)/Math.Max(1,Math.Max(x.Count,y.Count));
    }
    static Candidate CheckPass(Bitmap input,int mode){
        try{int status;return Decode(Prepare(input,mode),out status);}
        catch(InvalidDataException){return null;}
    }
    static Reading MakeReading(string title,Candidate current,Candidate peer,Candidate repeat,bool uncertain){
        var marks=new List<Spot>();
        double diff;
        if(peer!=null&&peer!=current)marks.AddRange(Compare(current.Text,peer.Text,"另一模型",out diff));
        if(repeat!=null&&repeat!=current&&repeat!=peer){
            var issues=Compare(current.Text,repeat.Text,"二次识别",out diff);
            if(diff<.14)marks.AddRange(issues);
        }
        marks.AddRange(current.Marks);
        // 对同形异义符号及模糊上标提供额外提示。属于校对建议，不自动更换原字符。
        var tokens=Units(current.Text);
        for(int i=0;i<tokens.Count;i++){
            string s=tokens[i].source,alt=RiskPair(s);
            bool script=i>0&&(tokens[i-1].source=="^"||tokens[i-1].source=="_");
            bool indexed=i+1<tokens.Count&&tokens[i+1].source=="_";
            if(alt!=null&&(s==@"\nu"&&indexed||uncertain&&script&&(s!="\\prime"||i>1&&tokens[i-2].source.StartsWith("\\"))))
                marks.Add(new Spot{start=tokens[i].index,length=s.Length,token=s,suggestion=alt,reason="字形接近，请结合原图确认"});
        }
        return new Reading{title=title,latex=current.Text,
            marks=marks.Where(v=>v.start>=0&&v.start+v.length<=current.Text.Length&&current.Text.Substring(v.start,v.length)==v.token)
                .GroupBy(v=>v.start).Select(g=>g.First()).OrderBy(v=>v.start).Take(25).ToArray()};
    }
    // 使用两个独立模型。第二引擎不可用时保留本机主模型并如实提示，任一模型失败都不覆盖用户图片。
    static string OtherModel(Bitmap image){
        try{
            if(!SecondEngine.IsAvailable)return null;
            var raw=SecondEngine.Read(image);
            if(String.IsNullOrWhiteSpace(raw)||raw.Length>8000)return null;
            var result=Clean(raw);
            return Sound(result)?result:null;
        }catch(Exception){return null;}
    }
    internal static Candidate ReadBest(Bitmap bmp,Action onRetry){
        return Verify(bmp,onRetry,null);
    }
    internal static Candidate Verify(Bitmap bmp,Action onRetry,Action<ImageQuality.Result,string> preview){
        var info=ImageQuality.Inspect(bmp);
        bool blurred=info.Level>0;
        using(var sharp=blurred?ImageQuality.Enhance(bmp,info):null){
            if(preview!=null)preview(info,blurred?Preview(sharp):null);
            // 每个引擎读取自己的位图，避免 GDI+ 并行锁定同一张图。无可用边缘时先由主模型报错。
            var useSecond=SecondEngine.IsAvailable&&(info.Level>0||String.IsNullOrEmpty(info.Hint));
            Task<string> extra=null;
            if(useSecond){
                var copy=(Bitmap)(info.Level>=2?sharp:bmp).Clone();
                extra=Task.Run(()=>{using(copy)return OtherModel(copy);});
            }
            Candidate raw=null,again=null,independent=null;InvalidDataException failure=null;
            try{raw=ReadLayout(bmp,onRetry);}catch(InvalidDataException ex){failure=ex;}
            // 清晰图也用不同的插值再读一次；对模糊图使用去噪、锐化后的图像重新识别。
            if(blurred)again=CheckPass(sharp,0);
            else if(raw!=null)again=CheckPass(bmp,1);
            var second=extra==null?null:extra.GetAwaiter().GetResult();
            if(!String.IsNullOrWhiteSpace(second))independent=new Candidate{Text=second,Method="交叉",Count=Units(second).Count};
            if(raw==null&&again==null&&independent==null)throw failure??new InvalidDataException("无法读出完整公式，请重新截图。");
            bool tall=new[]{raw,again,independent}.Any(c=>c!=null&&Regex.IsMatch(c.Text,@"[.,;]$"))&&TallEnd(bmp);
            foreach(var c in new[]{raw,again,independent})if(c!=null){
                string polished=Polish(c.Text,tall);
                c.Marks=MoveSpots(c.Text,polished,c.Marks);
                c.Text=polished;
            }
            // 独立模型与同图的另一种分割方式完全一致时才提升该候选。避免把单一猜测当成修正。
            var picked=raw??again??independent;
            Candidate split=null;
            if(raw!=null&&!String.IsNullOrWhiteSpace(raw.Alternative)){
                split=new Candidate{Text=Polish(raw.Alternative,tall),Method=raw.AltMethod,Wide=true,SmallPrint=raw.SmallPrint};
                if(independent!=null&&Sound(split.Text)&&Distance(split.Text,independent.Text)==0&&
                    Distance(raw.Text,split.Text)>.0001&&Distance(raw.Text,split.Text)<.15)picked=split;
            }
            // 复核模型和重读结果相互支持且与原式足够接近时，优先采用重读版。
            if(raw!=null&&again!=null&&Sound(again.Text)){
                double delta=Distance(raw.Text,again.Text);
                if(!Sound(raw.Text)||(delta>0&&delta<=.13&&independent!=null&&
                   Distance(again.Text,independent.Text)==0&&again.Quality>=raw.Quality-.045))picked=again;
            }
            var others=new List<Reading>();
            string altName=blurred?"增强识别":"二次识别";
            foreach(var c in new[]{picked,raw,again,independent,split}.Distinct()){
                if(c==null||String.IsNullOrWhiteSpace(c.Text)||c!=independent&&others.Any(u=>u.latex==c.Text))continue;
                string title=c==independent?"Pix2Text · 独立复核":c==again?"TeXlet · "+altName:"TeXlet · "+c.Method;
                others.Add(MakeReading(title,c,c==independent?raw:independent,c==again?raw:again,blurred));
            }
            // 即使主模型首次失败也说明两份结果的实际来源，不把重复执行算作第二个模型。
            bool paired=independent!=null&&(raw!=null||again!=null);
            double difference=paired?Distance(picked==independent?(raw??again).Text:picked.Text,independent.Text):0;
            var state=!paired?"单模型结果":difference==0?"双模型符号一致":difference>.34?"模型差异较大":"双模型有差异";
            picked.Review=new ReviewInfo{hint=info.Hint,level=info.Level,spread=info.Blur,paired=paired,state=state,choices=others.ToArray()};
            if(picked!=raw&&raw!=null){picked.Wide=raw.Wide;picked.SmallPrint=raw.SmallPrint;}
            return picked;
        }
    }
}
