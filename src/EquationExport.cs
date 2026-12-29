// SPDX-License-Identifier: AGPL-3.0-only
// 公式交换与导出。只处理界面生成的单个 MathML 节点，不启动 Office 或接触系统剪贴板。
using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Text;
using System.Windows.Forms;
using System.Xml;
using System.Xml.Linq;
using System.Xml.Xsl;

internal static class EquationExport
{
    // 命名空间分别对应 MathML、Office Math 和 Word 段落。
    private static readonly XNamespace Mml = "http://www.w3.org/1998/Math/MathML";
    private static readonly XNamespace Omml = "http://schemas.openxmlformats.org/officeDocument/2006/math";
    private static readonly XNamespace Word = "http://schemas.openxmlformats.org/wordprocessingml/2006/main";

    // 仅保留展示公式需要的元素和排版属性，移除网页样式、链接以及脚本入口。
    private static readonly HashSet<string> Elements = new HashSet<string>((
        "math mrow mi mn mo mtext ms mspace mfrac msqrt mroot mstyle mphantom mpadded " +
        "mfenced menclose msub msup msubsup munder mover munderover mmultiscripts " +
        "mprescripts none mtable mtr mtd mlabeledtr maligngroup malignmark").Split(' '));
    private static readonly HashSet<string> Attributes = new HashSet<string>((
        "display displaystyle mathvariant mathsize scriptlevel stretchy symmetric largeop " +
        "movablelimits form fence separator separators accent accentunder lspace rspace " +
        "minsize maxsize width depth height voffset linethickness bevelled open close " +
        "notation align rowalign columnalign rowspacing columnspacing rowlines columnlines " +
        "columnwidth columnspan rowspan frame equalrows equalcolumns").Split(' '));

    // 禁用 DTD、外部实体和外部解析器，防止 XML 读取本机文件或访问网络。
    private static XmlReaderSettings ReaderSettings()
    {
        return new XmlReaderSettings {
            DtdProcessing = DtdProcessing.Prohibit, XmlResolver = null,
            IgnoreProcessingInstructions = true, IgnoreComments = true,
            MaxCharactersInDocument = 512 * 1024
        };
    }

    // 从 KaTeX 的 semantics 包装中提取可编辑的展示树，避免 LaTeX 注解在 Word 重复显示。
    private static XElement Presentation(string mathml)
    {
        if (String.IsNullOrWhiteSpace(mathml) || mathml.Length > 512 * 1024)
            throw new InvalidDataException("公式为空或过长。请先检查预览。");
        XElement root;
        using (var input = new StringReader(mathml.Replace("&nbsp;", "&#160;")))
        using (var reader = XmlReader.Create(input, ReaderSettings()))
            root = XElement.Load(reader, LoadOptions.None);
        if (root.Name.LocalName != "math")
            throw new InvalidDataException("未找到公式。请先检查预览。");

        // 提前限制嵌套深度，避免复杂输入耗尽系统样式表的递归栈。
        if (root.Descendants().Any(x => x.Ancestors().Skip(64).Any()))
            throw new InvalidDataException("公式的嵌套层数过多，可改为复制 LaTeX。");

        // 只保留第一条排版分支，舍弃包括 annotation-xml 在内的全部替代编码。
        foreach (var wrapper in root.Descendants().Where(x => x.Name.LocalName == "semantics").Reverse().ToList())
        {
            var first = wrapper.Elements().FirstOrDefault();
            if (first == null) throw new InvalidDataException("公式没有可导出的内容。");
            wrapper.ReplaceWith(first);
        }

        // 统一命名空间，去掉所有不参与公式排版的属性。
        foreach (var element in root.DescendantsAndSelf())
        {
            if ((element.Name.Namespace != Mml && element.Name.Namespace != XNamespace.None) ||
                !Elements.Contains(element.Name.LocalName))
                throw new InvalidDataException("该公式的结构暂不支持导出，可改为复制 LaTeX。");
            element.Name = Mml + element.Name.LocalName;
            element.Attributes().Where(a => a.Name.Namespace != XNamespace.None ||
                !Attributes.Contains(a.Name.LocalName)).Remove();
        }
        if (!root.Elements().Any() || String.IsNullOrWhiteSpace(root.Value))
            throw new InvalidDataException("没有识别到可导出的公式内容。");
        return root;
    }

    // MathType 旧版可能读取 ANSI 文本，用 XML 数字引用保留希腊字母、中文和补充平面字符。
    private static string AsciiMathML(string xml)
    {
        var result = new StringBuilder(xml.Length);
        for (int i = 0; i < xml.Length; i++)
        {
            if (xml[i] < 128) result.Append(xml[i]);
            else
            {
                int code = Char.ConvertToUtf32(xml, i);
                result.Append("&#").Append(code.ToString(CultureInfo.InvariantCulture)).Append(';');
                if (code > 65535) i++;
            }
        }
        return result.ToString();
    }

    // 构造 Windows 数据对象。由窗口线程在用户点击复制后统一提交，测试时不改动剪贴板。
    public static DataObject MakeClipboard(string mathml, string latex, bool forMathType)
    {
        var data = new DataObject();
        // 只有 MathType 在缺少预览 XML 时允许尝试直接解析 TeX。
        if (forMathType && String.IsNullOrWhiteSpace(mathml) && !String.IsNullOrWhiteSpace(latex))
        {
            string code = latex.Trim();
            if (!code.StartsWith("$") && !code.StartsWith(@"\(") && !code.StartsWith(@"\["))
                code = @"\(" + code + @"\)";
            data.SetData(DataFormats.UnicodeText, true, code);
            return data;
        }

        // Office 的注册格式要求 UTF-16LE。用内存流传递原始字节，防止 WinForms 序列化字符串对象。
        string xml = Presentation(mathml).ToString(SaveOptions.DisableFormatting);
        byte[] bytes = Encoding.Unicode.GetBytes(xml + "\0");
        data.SetData("MathML", false, new MemoryStream(bytes, false));
        data.SetData("MathML Presentation", false, new MemoryStream(bytes, false));
        data.SetData(DataFormats.UnicodeText, true, forMathType ? AsciiMathML(xml) : xml);
        return data;
    }

    // 只查找本机 Office 安装目录中的转换器，支持即点即用、MSI 以及 32 位 Office。
    private static XslCompiledTransform LoadOfficeTransform()
    {
        string[] programFolders = {
            Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles),
            Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86),
            Environment.GetEnvironmentVariable("ProgramW6432")
        };
        foreach (string folder in programFolders.Where(s => !String.IsNullOrEmpty(s)).Distinct())
        foreach (string kind in new[] { @"Microsoft Office\root", "Microsoft Office" })
        foreach (string version in new[] { "Office16", "Office15", "Office14", "Office12" })
        {
            string path = Path.Combine(folder, kind, version, "MML2OMML.XSL");
            if (!File.Exists(path)) continue;
            var transform = new XslCompiledTransform();
            using (var stream = File.OpenRead(path))
            using (var reader = XmlReader.Create(stream, ReaderSettings()))
                transform.Load(reader, XsltSettings.Default, null);
            return transform;
        }
        throw new FileNotFoundException("未找到桌面版 Office 的 MML2OMML.XSL，请使用复制到 Word 功能。");
    }

    // 仅在首次导出时加载本机转换器，复制功能不依赖安装 Office。
    private static readonly Lazy<XslCompiledTransform> OfficeTransform =
        new Lazy<XslCompiledTransform>(LoadOfficeTransform);

    // 估算数学符号的水平占位，单位为当前字号的 em。运算符预留两侧间距，避免将源码长度当成排版宽度。
    private static double TokenEm(string value)
    {
        double width = 0;
        foreach (char c in value)
        {
            if (Char.IsLowSurrogate(c) || c == '\u200B' || c == '\u2062') continue;
            if (c == '\u2061' || Char.IsWhiteSpace(c)) width += .23;
            else if ("=+−±×÷<>≥≤≈→↦∈∉≠∑∏".IndexOf(c) >= 0) width += 1.22;
            else if ("([{)]},.;:ilj'|".IndexOf(c) >= 0) width += .4;
            else if ("mMWwΩ∞".IndexOf(c) >= 0 || (c >= '\u3000' && !Char.IsSurrogate(c))) width += .92;
            else width += Char.IsUpper(c) ? .74 : .58;
        }
        return width;
    }

    // 分数、上下限和上下标沿竖向堆叠。矩阵和多行公式只需为每列最宽的单元格留位。
    private static double WidthEm(XElement node)
    {
        string tag = node.Name.LocalName;
        if (tag == "mtable")
        {
            var columns = new List<double>();
            foreach (var row in node.Elements())
            {
                int col = 0;
                foreach (var cell in row.Elements())
                {
                    if (columns.Count == col) columns.Add(0);
                    columns[col] = Math.Max(columns[col], WidthEm(cell));
                    col++;
                }
            }
            return columns.Sum() + Math.Max(0, columns.Count - 1);
        }
        if (tag == "mspace") return .35;
        if (!node.HasElements) return TokenEm(node.Value);
        double[] parts = node.Elements().Select(WidthEm).ToArray();
        double side = parts.Skip(1).DefaultIfEmpty().Max();
        switch (tag)
        {
            case "msub": case "msup": case "msubsup": return parts[0] + .75 * side + .1;
            case "munder": case "mover": case "munderover": return Math.Max(parts[0], .75 * side) + .15;
            case "mfrac": return parts.Max() + .35;
            case "msqrt": case "mroot": return parts.Sum() + .9;
            case "mfenced": return parts.Sum() + 1.2;
            default: return parts.Sum();
        }
    }

    // 12 磅、A4 竖向双侧各 1 英寸边距的版心约 37.6 em，取 85% 为切换阈值，给字体与运算符间距留余量。
    private static XElement PageLayout(double width)
    {
        if (width <= 32)
            return new XElement(Word + "sectPr", new XElement(Word + "pgSz",
                new XAttribute(Word + "w", 11906), new XAttribute(Word + "h", 16838)));

        // A4 横向。宽式使用约 17 毫米左右边距，特别宽的式子改用半英寸边距。所有长度均为 twip。
        int margin = width > 54 ? 720 : 960;
        return new XElement(Word + "sectPr",
            new XElement(Word + "pgSz", new XAttribute(Word + "w", 16838),
                new XAttribute(Word + "h", 11906), new XAttribute(Word + "orient", "landscape")),
            new XElement(Word + "pgMar", new XAttribute(Word + "top", 1134),
                new XAttribute(Word + "right", margin), new XAttribute(Word + "bottom", 1134),
                new XAttribute(Word + "left", margin), new XAttribute(Word + "header", 567),
                new XAttribute(Word + "footer", 567), new XAttribute(Word + "gutter", 0)));
    }

    // 调用本地样式表构造 Office Math 节点，再包入 Word 居中段落。
    private static XElement WordDocument(string mathml)
    {
        var formula = Presentation(mathml);
        formula.SetAttributeValue("display", "block");
        var output = new XDocument();
        using (var input = formula.CreateReader())
        using (var writer = output.CreateWriter())
            OfficeTransform.Value.Transform(input, null, writer);
        if (output.Root == null || !output.Descendants(Omml + "oMath").Any() ||
            !output.Descendants(Omml + "t").Any())
            throw new InvalidDataException("未能生成有效的 Word 公式，请检查预览。");

        // 保留原生 OMML 结构，允许在 Word 中继续修改分式、上下标和根号。
        return new XElement(Word + "document",
            new XAttribute(XNamespace.Xmlns + "w", Word.NamespaceName),
            new XAttribute(XNamespace.Xmlns + "m", Omml.NamespaceName),
            new XElement(Word + "body",
                new XElement(Word + "p",
                    new XElement(Word + "pPr", new XElement(Word + "jc", new XAttribute(Word + "val", "center"))),
                    output.Root),
                PageLayout(WidthEm(formula))));
    }

    // 将单个 XML 部件按 UTF-8 写入 DOCX 压缩包，避免编码声明和实际字节不一致。
    private static void WritePart(ZipArchive archive, string name, XElement xml)
    {
        using (var part = archive.CreateEntry(name).Open())
        using (var writer = XmlWriter.Create(part, new XmlWriterSettings { Encoding = new UTF8Encoding(false) }))
            xml.Save(writer);
    }

    // 创建只含正文的标准 DOCX，不嵌入图片、宏、外部链接或原始截图。
    public static void SaveDocx(string path, string mathml)
    {
        var document = WordDocument(mathml);
        XNamespace types = "http://schemas.openxmlformats.org/package/2006/content-types";
        XNamespace rels = "http://schemas.openxmlformats.org/package/2006/relationships";
        var content = new XElement(types + "Types",
            new XElement(types + "Default", new XAttribute("Extension", "rels"),
                new XAttribute("ContentType", "application/vnd.openxmlformats-package.relationships+xml")),
            new XElement(types + "Default", new XAttribute("Extension", "xml"),
                new XAttribute("ContentType", "application/xml")),
            new XElement(types + "Override", new XAttribute("PartName", "/word/document.xml"),
                new XAttribute("ContentType", "application/vnd.openxmlformats-officedocument.wordprocessingml.document.main+xml")));
        var relationships = new XElement(rels + "Relationships",
            new XElement(rels + "Relationship", new XAttribute("Id", "rId1"),
                new XAttribute("Type", "http://schemas.openxmlformats.org/officeDocument/2006/relationships/officeDocument"),
                new XAttribute("Target", "word/document.xml")));

        // 保存对话框负责询问覆盖。先完整写入同目录临时文件，再替换，避免中断损坏已有文档。
        string target = Path.GetFullPath(path);
        string temp = Path.Combine(Path.GetDirectoryName(target), Guid.NewGuid().ToString("N") + ".tmp");
        var stream = new FileStream(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None);
        try
        {
            using (stream)
            using (var archive = new ZipArchive(stream, ZipArchiveMode.Create))
            {
                WritePart(archive, "[Content_Types].xml", content);
                WritePart(archive, "_rels/.rels", relationships);
                WritePart(archive, "word/document.xml", document);
            }
            if (File.Exists(target)) File.Replace(temp, target, null);
            else File.Move(temp, target);
        }
        finally
        {
            if (File.Exists(temp)) File.Delete(temp);
        }
    }
}
