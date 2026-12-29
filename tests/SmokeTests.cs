// SPDX-License-Identifier: AGPL-3.0-only
// 拾式基础回归测试。编译为 x64 控制台程序，入口为 SmokeTests，程序旁放置 app 目录。
// 全程离线，只处理发行包内的示例和本次创建的临时文件，不调用截屏、系统剪贴板或 Office 应用。
using System;
using System.Drawing;
using System.Drawing.Imaging;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;
using System.Windows.Forms;
using System.Xml.Linq;

internal static class SmokeTests
{
    // 与桌面程序使用同一份原生推理库，仅修改本次测试进程的查找路径。
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool SetDllDirectory(string path);

    // 测试输入包含分数、上标、非 ASCII 字符以及一条不应出现在展示树中的 LaTeX 注解。
    private const string TestTex = @"\frac{\alpha}{x^2}";
    private const string TestMath =
        "<math xmlns='http://www.w3.org/1998/Math/MathML' display='block'><semantics>" +
        "<mfrac><mi>α</mi><msup><mi>x</mi><mn>2</mn></msup></mfrac>" +
        "<annotation encoding='application/x-tex'>" + TestTex + "</annotation></semantics></math>";

    // 断言在 Release 构建中同样生效，失败时给出可定位的检查项。
    private static void Require(bool condition, string detail)
    {
        if (!condition) throw new InvalidOperationException(detail);
    }

    // 仅验证有实质数学内容，允许等价命令、空格和字体变化，不把该检查当作准确率评测。
    private static bool HasMath(string value)
    {
        return !String.IsNullOrWhiteSpace(value) && value.Length <= 8000 &&
               value.IndexOf('\uFFFD') < 0 && value.Count(Char.IsLetterOrDigit) >= 2 &&
               value.IndexOfAny(new[] { '=', '\\', '+', '-', '^', '_', '/' }) >= 0;
    }

    // 双模型标志由两条独立推理路径共同产生。检查默认读法、备选读法和逐字符校对位置。
    private static void CheckReadings(FormulaEngine.Candidate result, string label)
    {
        Require(result != null && HasMath(result.Text), label + "缺少有效公式");
        var review = result.Review;
        Require(review != null && review.paired, label + "没有完成双模型识别");
        var choices = review.choices;
        Require(choices != null && choices.Length >= 2, label + "缺少第二模型结果");
        Require(choices[0].latex == result.Text, label + "默认公式与首个候选不一致");
        foreach (var item in choices)
        {
            Require(HasMath(item.latex), label + "候选缺少可用内容");
            Require(item.marks != null, label + "缺少校对标记集合");
            foreach (var mark in item.marks)
            {
                Require(mark.start >= 0 && mark.length > 0 &&
                        mark.start <= item.latex.Length - mark.length &&
                        item.latex.Substring(mark.start, mark.length) == mark.token,
                        label + "校对标记未指向对应的原始字符");
            }
        }
    }

    // 用无损编码在同一进程中比较增强前后原图，避免测试误改输入。
    private static byte[] Encode(Bitmap source)
    {
        using (var memory = new MemoryStream())
        {
            source.Save(memory, ImageFormat.Png);
            return memory.ToArray();
        }
    }

    // 按固定编号加载随附示例，不枚举目录、不读取外部文档。用生产管线验证清晰图与模糊图。
    private static void CheckModels()
    {
        Require(SecondEngine.IsAvailable, "第二模型或其运行库缺失");
        for (int number = 1; number <= 5; number++)
        {
            string file = "example" + number + ".png";
            string label = file + "  ";
            string path = Path.Combine(FormulaEngine.Assets, "ui", file);
            using (var source = FormulaEngine.Load(File.ReadAllBytes(path)))
            {
                byte[] before = Encode(source);
                var info = ImageQuality.Inspect(source);
                Require(info.Level >= 0 && info.Level <= 3 &&
                        !Double.IsNaN(info.Blur) && !Double.IsInfinity(info.Blur),
                        label + "模糊检测结果越界");
                // 前四张是清晰示例，第五张是随程序提供的模糊示例，仅判断是否需要增强。
                bool expectBlur = number == 5;
                Require((info.Level > 0) == expectBlur, label + "模糊检测与样例类别不符");
                if (expectBlur)
                {
                    Require(!String.IsNullOrWhiteSpace(info.Hint), label + "缺少模糊提示");
                    using (var enhanced = ImageQuality.Enhance(source, info))
                    {
                        Require(!Object.ReferenceEquals(source, enhanced) && enhanced.Size == source.Size,
                                label + "增强图必须是独立的同尺寸副本");
                        Require(!Encode(enhanced).SequenceEqual(before), label + "增强没有产生变化");
                    }
                }

                // 通过实际的复核流程调用两个本地模型，避免把同一模型的二次识别误算作独立复核。
                var result = FormulaEngine.ReadBest(source, null);
                CheckReadings(result, label);
                Require(result.Review.level == info.Level, label + "复核结果中的模糊等级不一致");
                Require(Encode(source).SequenceEqual(before), label + "原始位图被改写");
                Console.WriteLine("[通过] {0}双模型识别，模糊等级 {1}", label, info.Level);
            }
        }
    }

    // 在透明画布的非中心位置放入半透明和不透明笔画，用于检验紧裁切、边距和白底合成。
    private static void CheckPng(string directory)
    {
        byte[] input;
        using (var sample = new Bitmap(16, 12, PixelFormat.Format32bppArgb))
        {
            sample.SetPixel(4, 2, Color.FromArgb(128, 0, 0, 0));
            sample.SetPixel(7, 4, Color.Black);
            input = Encode(sample);
        }
        const int dpi = 300, margin = 10;
        foreach (bool white in new[] { false, true })
        {
            string file = Path.Combine(directory, white ? "white.png" : "alpha.png");
            Size size = PngFile.Save(file, input, white, dpi);
            using (var actual = new Bitmap(file))
            {
                Require(size == actual.Size && size == new Size(4 + 2 * margin, 3 + 2 * margin),
                        "PNG 裁切范围或留白异常");
                Require(Math.Abs(actual.HorizontalResolution - dpi) < 1, "PNG 分辨率异常");
                Color corner = actual.GetPixel(0, 0);
                Color edge = actual.GetPixel(margin, margin);
                Color ink = actual.GetPixel(margin + 3, margin + 2);
                Require(ink.ToArgb() == Color.Black.ToArgb(), "PNG 实心笔画缺失");
                if (white)
                {
                    Require(corner.ToArgb() == Color.White.ToArgb(), "PNG 白底留白异常");
                    Require(edge.ToArgb() == Color.FromArgb(255, 127, 127, 127).ToArgb(),
                            "PNG 半透明边缘与白底合成错误");
                }
                else
                {
                    Require(corner.A == 0 && edge.A == 128, "PNG 透明通道丢失");
                }
            }
        }
        Console.WriteLine("[通过] PNG 透明底、白底、透明边缘、留白与分辨率");
    }

    // 只校验内存中的 MathML，确认分数、上标和希腊字母都在，注解没有重复显示。
    private static void CheckMathMl(string value)
    {
        XNamespace m = "http://www.w3.org/1998/Math/MathML";
        var root = XElement.Parse(value);
        Require(root.Name == m + "math" && root.Descendants(m + "mfrac").Count() == 1 &&
                root.Descendants(m + "msup").Count() == 1 && root.Value == "αx2",
                "MathML 展示结构或文字异常");
    }

    // DataObject 在本进程内构造及读取，不调用 Clipboard，不要求 Word 或 MathType 正在运行。
    private static void CheckTransfer()
    {
        foreach (bool forMathType in new[] { false, true })
        {
            var data = EquationExport.MakeClipboard(TestMath, TestTex, forMathType);
            string text = data.GetData(DataFormats.UnicodeText, false) as string;
            Require(!String.IsNullOrEmpty(text), "缺少 Unicode 文本回退");
            if (forMathType) Require(text.All(c => c < 128), "旧版 MathType 文本未转义");
            CheckMathMl(text);
            foreach (string format in new[] { "MathML", "MathML Presentation" })
            {
                using (var stream = data.GetData(format, false) as MemoryStream)
                {
                    Require(stream != null, "缺少内存格式 " + format);
                    string value = Encoding.Unicode.GetString(stream.ToArray());
                    Require(value.Length > 0 && value[value.Length - 1] == '\0', "MathML 缺少结束符");
                    CheckMathMl(value.TrimEnd('\0'));
                }
            }
        }
        Console.WriteLine("[通过] Word 与 MathType 的内存交换格式");
    }

    // 仅当系统确实缺少 Office 公式转换器时跳过此项。其他异常仍视为回归失败。
    private static void CheckDocx(string directory)
    {
        string path = Path.Combine(directory, "equation.docx");
        try { EquationExport.SaveDocx(path, TestMath); }
        catch (FileNotFoundException ex)
        {
            if (ex.Message.IndexOf("MML2OMML.XSL", StringComparison.OrdinalIgnoreCase) < 0) throw;
            Console.WriteLine("[跳过] 未安装 Office 公式转换器 MML2OMML.XSL");
            return;
        }

        // 解包本次生成的文档，检查原生 Office Math 树，不启动 Word 进程。
        using (var file = File.OpenRead(path))
        using (var doc = new ZipArchive(file, ZipArchiveMode.Read))
        {
            var part = doc.GetEntry("word/document.xml");
            Require(part != null && doc.GetEntry("[Content_Types].xml") != null &&
                    doc.GetEntry("_rels/.rels") != null, "DOCX 包缺少正文或关系文件");
            using (var stream = part.Open())
            {
                XNamespace m = "http://schemas.openxmlformats.org/officeDocument/2006/math";
                var xml = XDocument.Load(stream);
                Require(xml.Descendants(m + "oMath").Count() == 1 &&
                        xml.Descendants(m + "f").Any() && xml.Descendants(m + "sSup").Any(),
                        "DOCX 中未找到可编辑的分数和上标");
            }
        }
        Console.WriteLine("[通过] DOCX 原生 Office Math 结构");
    }

    // 用唯一子目录隔离测试产物。只删除本次创建的三个指定文件，不做递归清理。
    [STAThread]
    public static int Main()
    {
        Console.OutputEncoding = new UTF8Encoding(false);
        try
        {
            Require(Environment.Is64BitProcess, "请使用 x64 编译选项");
            Require(SetDllDirectory(FormulaEngine.Assets), "无法设置随附推理库路径");
            CheckModels();
            CheckTransfer();
            string directory = Path.Combine(AppDomain.CurrentDomain.BaseDirectory,
                                            "smoke-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(directory);
            try
            {
                CheckPng(directory);
                CheckDocx(directory);
            }
            finally
            {
                foreach (string name in new[] { "white.png", "alpha.png", "equation.docx" })
                    File.Delete(Path.Combine(directory, name));
                Directory.Delete(directory, false);
            }
            Console.WriteLine("[通过] 所有可用检查均已完成");
            return 0;
        }
        catch (Exception error)
        {
            Console.Error.WriteLine("[失败] " + error.Message);
            return 1;
        }
    }
}
