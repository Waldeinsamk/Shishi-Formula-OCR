// SPDX-License-Identifier: AGPL-3.0-only
// 拾式桌面入口。仅从程序随附的 app 目录装入托管组件和本地计算库。
using System;
using System.Diagnostics;
using System.Drawing;
using System.IO;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Text.RegularExpressions;
using System.Threading.Tasks;
using System.Web.Script.Serialization;
using System.Windows.Forms;
using Microsoft.Web.WebView2.Core;
using Microsoft.Web.WebView2.WinForms;

static class Program
{
    [DllImport("kernel32.dll",CharSet=CharSet.Unicode)]
    static extern bool SetDllDirectory(string path);
    [STAThread] static void Main()
    {
        // 在载入窗口类型前配置固定的依赖路径，支持移动整个文件夹。
        SetDllDirectory(FormulaEngine.Assets);
        AppDomain.CurrentDomain.AssemblyResolve+=(s,a)=>{
            string name=new AssemblyName(a.Name).Name;
            if(name!="Microsoft.Web.WebView2.Core"&&name!="Microsoft.Web.WebView2.WinForms")return null;
            return Assembly.LoadFrom(Path.Combine(FormulaEngine.Assets,name+".dll"));
        };
        Application.EnableVisualStyles();
        Application.SetCompatibleTextRenderingDefault(false);
        try { RunWindow(); }
        catch(Exception ex) { Failure(ex); }
    }
    [MethodImpl(MethodImplOptions.NoInlining)]
    static void RunWindow()
    {
        CoreWebView2Environment.SetLoaderDllFolderPath(FormulaEngine.Assets);
        using(var main=new Desk()) Application.Run(main);
    }
    internal static void Failure(Exception ex)
    {
        MessageBox.Show("请保留拾式.exe 同目录的 app 文件夹，并确认系统已安装 Microsoft Edge WebView2 运行时。\n\n"+ex.Message,
            "拾式启动失败",MessageBoxButtons.OK,MessageBoxIcon.Error);
    }
}

internal sealed partial class Desk : Form
{
    // 全局快捷键只在程序开启且注册成功时有效，不修改系统设置。
    [DllImport("user32.dll")] static extern bool RegisterHotKey(IntPtr h,int id,uint modifiers,uint key);
    [DllImport("user32.dll")] static extern bool UnregisterHotKey(IntPtr h,int id);
    const int HotId=7180;
    const string Entry="https://shishi.local/index.html";
    readonly WebView2 browser=new WebView2();
    readonly JavaScriptSerializer json=new JavaScriptSerializer{MaxJsonLength=36*1024*1024,RecursionLimit=18};
    bool registered=false,ready,busy,modal;
    class Command
    {
        public string action { get; set; }
        public string latex { get; set; }
        public string mathml { get; set; }
        public string image { get; set; }
        public int dpi { get; set; }
        public bool white { get; set; }
        public int sample { get; set; }
    }

    // 依据当前工作区选择初始尺寸，保留系统的原生标题栏与窗口操作。
    public Desk()
    {
        Text="拾式 1.4   ·   公式识别";
        Icon=Icon.ExtractAssociatedIcon(Application.ExecutablePath);
        AutoScaleMode=AutoScaleMode.None;
        StartPosition=FormStartPosition.CenterScreen;
        BackColor=Color.FromArgb(246,248,252);
        Rectangle space=Screen.FromPoint(Cursor.Position).WorkingArea;
        float scale;
        using(var g=CreateGraphics())scale=g.DpiX/96f;
        MinimumSize=new Size(Math.Min((int)(716*scale),space.Width),Math.Min((int)(535*scale),space.Height));
        Size=new Size(Math.Min((int)(1196*scale),space.Width-20),Math.Min((int)(826*scale),space.Height-24));
        browser.Dock=DockStyle.Fill;
        browser.DefaultBackgroundColor=BackColor;
        Controls.Add(browser);
    }

    // WebView2 只显示包内界面。禁止外部导航、弹窗与文件下载，不启动本地服务器。
    protected override async void OnShown(EventArgs e)
    {
        base.OnShown(e);
        try
        {
            string profile=Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),"ShishiMath","View");
            var env=await CoreWebView2Environment.CreateAsync(null,profile);
            if(IsDisposed)return;
            await browser.EnsureCoreWebView2Async(env);
            var web=browser.CoreWebView2;
            web.SetVirtualHostNameToFolderMapping("shishi.local",Path.Combine(FormulaEngine.Assets,"ui"),CoreWebView2HostResourceAccessKind.Deny);
            web.Settings.AreDevToolsEnabled=false;
            web.Settings.AreDefaultContextMenusEnabled=false;
            web.Settings.AreBrowserAcceleratorKeysEnabled=false;
            web.Settings.AreHostObjectsAllowed=false;
            web.Settings.IsStatusBarEnabled=false;
            web.Settings.IsZoomControlEnabled=false;
            web.Settings.IsPinchZoomEnabled=false;
            web.NavigationStarting+=(a,b)=>{b.Cancel=b.Uri!=Entry;};
            web.NewWindowRequested+=(a,b)=>{b.Handled=true;};
            web.DownloadStarting+=(a,b)=>{b.Cancel=true;};
            web.PermissionRequested+=(a,b)=>{b.State=CoreWebView2PermissionState.Deny;};
            web.WebMessageReceived+=OnMessage;
            web.NavigationCompleted+=(a,b)=>{
                if(!b.IsSuccess && !ready){Program.Failure(new IOException("本地界面加载失败。"));Close();}
            };
            web.Navigate(Entry);
        }
        catch(Exception ex) { if(!IsDisposed){Program.Failure(ex); Close();} }
    }

    // 将界面消息延后到消息循环处理，避免在浏览器回调内嵌套文件或截图对话框。
    void OnMessage(object sender, CoreWebView2WebMessageReceivedEventArgs args)
    {
        if(args.Source!=Entry || IsDisposed)return;
        try
        {
            var req=json.Deserialize<Command>(args.TryGetWebMessageAsString());
            if(req!=null) BeginInvoke((Action)(()=>Dispatch(req)));
        }
        catch(Exception) { Send(new {kind="error",message="无法读取该内容，请尝试截取更小的图片。"}); }
    }
    void Send(object payload)
    {
        if(!IsDisposed && browser.CoreWebView2!=null)browser.CoreWebView2.PostWebMessageAsJson(json.Serialize(payload));
    }

    // 只有用户主动选择图片、执行粘贴或截图时才读取相应内容。
    async void Dispatch(Command cmd)
    {
        if(IsDisposed||modal||busy)return;
        try
        {
            switch(cmd.action)
            {
                case "ready":
                    if(ready)return;
                    ready=true;
                    registered=RegisterHotKey(Handle,HotId,0x4003,(uint)Keys.Q);
                    Send(new {kind="init",hotkey=registered});
                    return;
                case "open":
                    byte[] data=SelectFile();
                    if(data!=null) await ProcessImage(()=>FormulaEngine.Load(data));
                    return;
                case "sample":
                    if(cmd.sample<1||cmd.sample>5)return;
                    string path=Path.Combine(FormulaEngine.Assets,"ui","example"+cmd.sample+".png");
                    await ProcessImage(()=>FormulaEngine.Load(File.ReadAllBytes(path)),cmd.sample);
                    return;
                case "drop":
                    if(String.IsNullOrEmpty(cmd.image)||cmd.image.Length>32*1024*1024)
                        throw new InvalidDataException("请使用 24 MB 以内的图片。");
                    await ProcessImage(()=>FormulaEngine.Load(Convert.FromBase64String(cmd.image)));
                    return;
                case "paste":
                    var bitmap=ReadClipboardImage();
                    await ProcessImage(()=>bitmap);
                    return;
                case "snip": await Snip();return;
                case "tex":
                    if(String.IsNullOrWhiteSpace(cmd.latex))return;
                    Clipboard.SetDataObject(cmd.latex,true,8,65);
                    Send(new {kind="notice",message="LaTeX 已复制"}); return;
                case "word":
                case "math":
                    bool mt=cmd.action=="math";
                    var obj=EquationExport.MakeClipboard(cmd.mathml,cmd.latex,mt);
                    Clipboard.SetDataObject(obj,true,8,65);
                    Send(new {kind="notice",message=mt?"已复制，请在 MathType 编辑窗口按 Ctrl + V":"已复制，请在 Word 正文按 Ctrl + V"});return;
                case "save": Save(cmd.mathml);return;
                case "pngStyles":
                    // 仅从包内固定位置读取公式字体，不允许网页传入资源路径。
                    try { Send(new {kind="pngStyles",css=LoadMathStyles()}); }
                    catch(Exception){Send(new{kind="pngError",message="无法加载本地公式字体，请检查 app 文件夹。"});}
                    return;
                case "png": await SavePng(cmd);return;
            }
        }
        catch(ExternalException) {Send(new {kind="error",message="剪贴板或图像暂时不可用，请稍后再试。"});}
        catch(Exception ex) {Send(new {kind="error",message=ex.Message});}
    }

    // 文件对话框限制入口类型，实际图像尺寸会在解码后再次检查。
    byte[] SelectFile()
    {
        modal=true;
        try
        {
            using(var dialog=new OpenFileDialog {Title="打开一张公式图片",Filter="公式图片|*.png;*.jpg;*.jpeg;*.bmp",RestoreDirectory=true})
            {
                if(dialog.ShowDialog(this)!=DialogResult.OK)return null;
                if(new FileInfo(dialog.FileName).Length>24*1024*1024)throw new InvalidDataException("图片超过 24 MB，请裁剪后再试。");
                return File.ReadAllBytes(dialog.FileName);
            }
        }
        finally{modal=false;}
    }
    static Bitmap ReadClipboardImage()
    {
        // 优先保留 PNG 的透明背景，再兼容系统截图工具提供的 DIB 位图。
        var clip=Clipboard.GetDataObject();
        if(clip!=null && clip.GetDataPresent("PNG"))
        {
            var stream=clip.GetData("PNG") as MemoryStream;
            if(stream!=null && stream.Length<=24*1024*1024)
            {
                try{return FormulaEngine.Load(stream.ToArray());}
                catch(ArgumentException) { }
            }
        }
        using(var img=Clipboard.GetImage())
        {
            if(img==null)throw new InvalidDataException("剪贴板中没有图片。请先截图，或点击“打开图片”。");
            return FormulaEngine.Flatten(img);
        }
    }

    // 截图时隐藏主窗口，等待桌面合成完成。任何退出路径都还原主窗口。
    async Task Snip()
    {
        if(!ready||busy||modal)return;
        modal=true;
        var old=WindowState;
        Bitmap result=null;
        try
        {
            Hide();
            await Task.Delay(190);
            if(IsDisposed)return;
            result=SnipOverlay.Capture();
        }
        finally
        {
            modal=false;
            if(!IsDisposed){Show();WindowState=old==FormWindowState.Minimized?FormWindowState.Normal:old;Activate();}
        }
        if(result!=null)await ProcessImage(()=>result);
    }

    // 本地推理在工作线程执行。先显示原图，失败时清除旧结果以免复制到上一条公式。
    async Task ProcessImage(Func<Bitmap> get,int sample=0)
    {
        busy=true;
        Send(new{kind="busy"});
        try
        {
            using(var image=await Task.Run(get))
            {
                string view=await Task.Run(()=>FormulaEngine.Preview(image));
                Send(new{kind="source",image=view,w=image.Width,h=image.Height,sample=sample});
                var watch=Stopwatch.StartNew();
                // 只在第一次失败后提示重试。新输入继续沿用首遍快速识别。
                bool retried=false;
                string failure=null;
                try
                {
                    var match=await Task.Run(()=>FormulaEngine.Verify(image,()=>{
                        retried=true;
                        if(!IsDisposed)BeginInvoke((Action)(()=>{if(busy)Send(new {kind="retrying"});}));
                    },(quality,enhanced)=>{
                        // 先发清晰度结果和增强图，让用户在双模型推理期间就能对照细笔画。
                        if(!IsDisposed)BeginInvoke((Action)(()=>{if(busy)Send(new{kind="quality",hint=quality.Hint,
                            level=quality.Level,spread=quality.Blur,enhanced=enhanced});}));
                    }));
                    // 候选均来自当前图片；不把模型内部打分显示成准确率。
                    Send(new{kind="result",latex=match.Text,ms=watch.ElapsedMilliseconds,retried=retried,
                        wide=match.Wide,small=match.SmallPrint,method=match.Method,alternative=match.Alternative,other=match.AltMethod,review=match.Review});
                }
                catch(InvalidDataException ex){failure=ex.Message;}
                if(failure!=null)
                {
                    // 识别未完成时不返回截断的公式。保留原始分辨率供手动框选。
                    string forCrop=await Task.Run(()=>FormulaEngine.ForCrop(image));
                    Send(new{kind="failed",message=failure,image=forCrop});
                }
            }
        }
        catch(DllNotFoundException) { Send(new{kind="failed",message="未加载本地引擎。请检查 app 文件夹和微软 VC++ x64 运行库。"}); }
        catch(InvalidDataException ex){Send(new{kind="failed",message=ex.Message});}
        catch(InvalidOperationException ex){Send(new{kind="failed",message=ex.Message});}
        catch(Exception){Send(new{kind="failed",message="无法识别这张图片。请检查图片格式，或重新截取单个清晰公式。"});}
        finally {busy=false;}
    }

    // 仅在用户确认保存位置后，新建或替换单公式 Word 文档。
    void Save(string xml)
    {
        modal=true;
        try
        {
            using(var picker=new SaveFileDialog {Title="保存可编辑的 Word 公式",Filter="Word 文档|*.docx",DefaultExt="docx",
                AddExtension=true,OverwritePrompt=true,FileName="公式-"+DateTime.Now.ToString("yyyyMMdd-HHmmss"),RestoreDirectory=true})
            {
                if(picker.ShowDialog(this)!=DialogResult.OK)return;
                EquationExport.SaveDocx(picker.FileName,xml);
                Send(new {kind="notice",message="已保存可编辑的 Word 文档"});
            }
        }
        finally {modal=false;}
    }
    // 导出时将 KaTeX 的样式和 WOFF2 字体内嵌在同一张离屏图上，支持完全离线渲染。
    static string LoadMathStyles()
    {
        string ui=Path.Combine(FormulaEngine.Assets,"ui");
        string styles=File.ReadAllText(Path.Combine(ui,"katex.min.css"));
        return Regex.Replace(styles,@"src:url\(fonts/(KaTeX_[a-zA-Z0-9_-]+\.woff2)\)[^;}]*",m=>{
            byte[] bytes=File.ReadAllBytes(Path.Combine(ui,"fonts",m.Groups[1].Value));
            return "src:url(data:font/woff2;base64,"+Convert.ToBase64String(bytes)+") format('woff2')";
        });
    }

    // PNG 目标路径始终来自 Windows 保存对话框。取消时保留导出预览，允许继续调整。
    async Task SavePng(Command cmd)
    {
        modal=true;
        try
        {
            if((cmd.dpi!=300&&cmd.dpi!=600)||String.IsNullOrEmpty(cmd.image)||cmd.image.Length>32*1024*1024)
                throw new InvalidDataException("图片过大，请选择 300 dpi 或分段导出。");
            byte[] data=Convert.FromBase64String(cmd.image);
            string file;
            using(var picker=new SaveFileDialog {Title="保存公式图片",Filter="PNG 图片 (*.png)|*.png",
                DefaultExt="png",AddExtension=true,OverwritePrompt=true,RestoreDirectory=true,
                FileName="公式-"+DateTime.Now.ToString("yyyyMMdd-HHmmss")+".png"})
            {
                if(picker.ShowDialog(this)!=DialogResult.OK){ Send(new{kind="pngCancelled"});return; }
                file=picker.FileName;
            }
            // 编码与落盘在后台完成，界面仅在实际写入成功后提示尺寸。
            Size size=await Task.Run(()=>PngFile.Save(file,data,cmd.white,cmd.dpi));
            Send(new{kind="pngDone",w=size.Width,h=size.Height});
        }
        catch(InvalidDataException ex){Send(new{kind="pngError",message=ex.Message});}
        catch(UnauthorizedAccessException){Send(new{kind="pngError",message="没有写入权限，请换一个保存位置。"});}
        catch(IOException){Send(new{kind="pngError",message="无法写入文件，请检查文件是否被占用或换个名称。"});}
        catch(Exception){Send(new{kind="pngError",message="PNG 保存失败，请调整分辨率后重试。"});}
        finally{modal=false;}
    }

    // 快捷键在程序退出时释放，无后台驻留。
    protected override void WndProc(ref Message m)
    {
        if(m.Msg==0x0312 && m.WParam.ToInt32()==HotId && ready && !busy && !modal)
        {
            if(WindowState==FormWindowState.Minimized)WindowState=FormWindowState.Normal;
            Dispatch(new Command{action="snip"});return;
        }
        base.WndProc(ref m);
    }
    protected override void OnFormClosed(FormClosedEventArgs e)
    {
        if(registered)UnregisterHotKey(Handle,HotId);
        base.OnFormClosed(e);
    }
}
