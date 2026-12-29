# 拾式 · Shishi Formula OCR

Windows 上的离线公式识别工具。框选论文中的公式，在同一窗口对照两套模型的读法，编辑 LaTeX，再复制到 Word、MathType 或导出 PNG。

**[下载 Windows x64 便携版](https://github.com/Waldeinsamk/Shishi-Formula-OCR/releases/download/v1.4.0/Shishi-1.4.0-win-x64.zip)** · [版本与校验值](https://github.com/Waldeinsamk/Shishi-Formula-OCR/releases) · [问题反馈](https://github.com/Waldeinsamk/Shishi-Formula-OCR/issues)

*An offline Windows desktop app for converting a cropped equation into editable LaTeX, MathML, Word equations and high-resolution PNGs. Both OCR models run on the CPU.*

![拾式识别球谐展开式，原图、公式预览、可疑位置和可编辑 LaTeX 在同一屏显示](docs/workspace.png)

## 第一次使用

下载 Releases 中的 Windows 压缩包，完整解压后双击 **拾式.exe**。请保留旁边的 `app` 目录。GitHub 自动生成的 Source code 压缩包只含源码，不能直接启动。

| 操作 | 使用方式 |
| --- | --- |
| 框选公式 | 程序运行时按 **Ctrl + Alt + Q**，拖动鼠标框住一条完整公式。快捷键被占用时，在窗口内按 **F8** |
| 粘贴或打开图片 | **Ctrl + V** 粘贴截图，**Ctrl + O** 选择文件，也可以拖入 PNG、JPG 或 BMP |
| 核对符号 | 点击 **校对结果** 看其他候选，点击 **待核对** 定位或替换一个字符 |
| 检查长式 | 点击 **对照** 同步放大原图与排版，收起左侧栏可以获得更宽的预览 |
| 导出 | 复制 LaTeX 或 MathML，保存为可编辑的 DOCX，或导出透明底、白底的 300 / 600 dpi PNG |

第一次打开可直接点左侧的 **模糊公式** 或 **球谐展开**，用内置图片试一遍。识别结果会随编辑同步更新，红色校对提示不会进入复制内容、Word 文档或图片。

## 双模型校对

当截图有拖影时，分数线、撇号或上下标很容易被读错。拾式保留原图，对检测到的模糊图生成增强副本。两套模型分别在本机推理，再比较数学符号和结构。

~~~mermaid
%% 展示本地识别、候选核对和导出之间的关系
flowchart LR
    A[公式图片] --> B[清晰度检测]
    B --> C[TeXlet]
    B --> D[Pix2Text]
    B -->|模糊| E[增强副本]
    E --> F[二次识别]
    C --> G[候选比较]
    D --> G
    F --> G
    G --> H[人工校对]
    H --> I[复制或导出]
~~~

![对比原图、增强图和不同模型的公式结果](docs/review.png)

**红色是复核提示。** 两个模型可能一起读错，也可能对同一公式采用不同写法。请核对负号、撇号、向量标记、指数、求和上下限，以及形似的拉丁字母和希腊字母。严重模糊时建议放大原文重新截图。

## 运行条件与数据处理

- Windows 10 / 11 x64、.NET Framework 4.8、[WebView2 Runtime](https://developer.microsoft.com/microsoft-edge/webview2/) 和 [VC++ x64 运行库](https://learn.microsoft.com/cpp/windows/latest-supported-vc-redist)。便携版已含模型，无需 Python、GPU、账号或 API 令牌。
- **保存为 Word** 需要本机桌面版 Office 提供的 `MML2OMML.XSL`。复制使用 MathML，粘贴效果取决于接收端。若只粘贴出文字，可以改用 DOCX 或 LaTeX。
- 适用于单条公式截图。请避免整页正文、题号和多栏内容。文件上限为 24 MB、2400 万像素。复杂手写、专用宏和极长表达式仍可能失败。
- 推理与排版在本机完成。程序不会把公式提交给识别网站。`shishi.local` 是 WebView2 映射的本地资源目录。关闭窗口清除会话记录，手动保存的文件和系统剪贴板独立保留。

## 从源码构建

准备 64 位 Windows、Python 3.10 或更新版本，以及 Visual Studio 2022 或更新版本的 **使用 C++ 的桌面开发** 工具，包括 x64 MSVC 与 Windows SDK。构建脚本仅使用 Python 标准库。

~~~powershell
# 克隆仓库并进入项目根目录
git clone https://github.com/Waldeinsamk/Shishi-Formula-OCR.git
Set-Location Shishi-Formula-OCR

# 校验并还原模型和库，编译两个推理模块及桌面程序，运行回归测试后生成 ZIP
py -3 scripts/build.py --test --pack
~~~

首次构建从 Hugging Face、NuGet 和 npm 下载依赖，版本与 SHA-256 固定在 [依赖清单](scripts/dependencies.json)。程序生成在构建日志显示的 `build/` 子目录，便携包和校验文件在 `dist/`。每次构建使用新目录。

~~~powershell
# 先在联网环境准备缓存。可将完整 .cache 目录复制到离线构建机
py -3 scripts/build.py --fetch-only

# 只使用已经校验过的依赖。缺失或哈希不一致会停止构建
py -3 scripts/build.py --offline --test --pack
~~~

测试覆盖五张内置样图、双模型返回、清晰度与增强、PNG 透明度和分辨率、内存中的 MathML 交换格式，以及有 Office 转换器时的 DOCX 公式结构。测试不读取桌面或系统剪贴板。测试通过不能保证所有输入都能正确转写。

| 目录 | 内容 |
| --- | --- |
| [src](src) | C# 桌面窗口、框选、清晰度、校对、Office 与 PNG 导出 |
| [native](native) | C++17 与 ONNX Runtime 的两套推理接口 |
| [ui](ui) | WebView2 本地界面和五张内置样图 |
| [scripts](scripts) | 固定依赖、还原、编译、测试和打包脚本 |
| [tests](tests) | 离线回归测试 |
| [tools](tools) | 图标和侧栏参数曲面的生成代码，常规构建使用仓库内的现成资源 |

## 开源许可

拾式自有代码按 [GNU AGPL v3.0 only](LICENSE) 发布。模型和其他组件保留各自的许可。详见 [第三方声明](THIRD_PARTY_NOTICES.md) 和 [参与开发](CONTRIBUTING.md)。

感谢 [TeXlet](https://huggingface.co/aloudreader/texlet)、[Pix2Text-MFR 1.5](https://huggingface.co/breezedeus/pix2text-mfr-1.5)、[ONNX Runtime](https://github.com/microsoft/onnxruntime) 和 [KaTeX](https://github.com/KaTeX/KaTeX)。
