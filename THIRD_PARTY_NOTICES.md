# 拾式 1.4 第三方组件声明

拾式自有代码采用 **AGPL-3.0-only**，完整条款见项目根目录的 `LICENSE`。下表列出 Windows x64 版本的外部组件。源代码仓库通过构建脚本获取模型和运行库。分发含这些组件的安装包或便携包时，请一并保留相应许可和声明。下列许可文件位于源码仓的 `licenses/` 或便携包的 `app/licenses/`。

| 组件与来源 | 使用内容 | 许可及随附文件 |
| --- | --- | --- |
| [TeXlet B + QAT](https://huggingface.co/aloudreader/texlet/tree/d4585c397c478745e06eb48be234ee320a8327a8) | 主模型，`onnx/int8/` 下的编码器、解码器、词表与配置 | AGPL-3.0-only，见 `LICENSE`、`TeXlet-NOTICE.txt` 及模型目录的原始声明 |
| [Pix2Text-MFR 1.5](https://huggingface.co/breezedeus/pix2text-mfr-1.5/tree/1cef9f0bdcd6a4c63df7de1311fb0894593340cc) | 独立复核使用的 ONNX 模型、分词器及配置 | 模型卡标注 MIT，见 `Pix2Text-MFR-LICENSE.txt` 和 `Pix2Text-MFR-NOTICE.txt` |
| [Microsoft.ML.OnnxRuntime 1.22.1](https://www.nuget.org/packages/Microsoft.ML.OnnxRuntime/1.22.1) | CPU 推理库、构建所需的 C/C++ 头文件和导入库 | MIT 及内含组件条款，见 `ONNXRuntime.txt`、`ONNXRuntime-Notices.txt` |
| [Microsoft.Web.WebView2 1.0.3405.78](https://www.nuget.org/packages/Microsoft.Web.WebView2/1.0.3405.78) | Core、WinForms 程序集及 x64 加载器 | SDK 包的 BSD 三条款及内含组件声明，见 `WebView2.txt`、`WebView2-Notice.txt` |
| [KaTeX 0.16.22](https://github.com/KaTeX/KaTeX/tree/v0.16.22) | 数学排版 JavaScript 与 CSS | MIT，见 `KaTeX.txt` |
| [KaTeX 0.16.22 字体](https://www.npmjs.com/package/katex/v/0.16.22) | 原版 20 个 WOFF2 字体文件 | SIL OFL 1.1，见 `OFL-1.1.txt` 和 `KaTeX-Fonts-Notice.txt` 中的版权及 12 个保留字体名 |

## 模型来源与再分发

- TeXlet 版权所有 © 2026 The TeXlet authors。其[上游模型卡](https://huggingface.co/aloudreader/texlet/blob/d4585c397c478745e06eb48be234ee320a8327a8/README.md)将代码与发布的权重均指定为 AGPL-3.0-only。TeXlet 作者在 [PP-FormulaNet_plus-S](https://huggingface.co/PaddlePaddle/PP-FormulaNet_plus-S) 基础上替换词表并微调权重。该基础模型版权所有 © PaddlePaddle Authors，见 `Apache-2.0.txt`。拾式使用 TeXlet 发布的原始 ONNX 文件，未再次训练或修改权重。
- Pix2Text-MFR 版权所有 © 2022 BreezeDeus。随附的 MIT 文本取自[发布者的 Pix2Text 仓库](https://github.com/breezedeus/Pix2Text/blob/main/LICENSE)。拾式使用模型卡指定的 1.5 版文件，未修改权重。两个模型的训练集均未随拾式分发，相关数据各有自己的条款。
- 分发 AGPL 覆盖的二进制文件时，请按[许可证第 6 节](https://www.gnu.org/licenses/agpl-3.0.html#section6)提供对应源码和必要的构建脚本。若修改受 AGPL 覆盖的程序，并允许用户经网络与修改版交互，请同时查阅[第 13 节](https://www.gnu.org/licenses/agpl-3.0.html#section13)对提供对应源码的要求。

## 系统和开发工具

Windows、.NET Framework、[WebView2 Runtime](https://learn.microsoft.com/microsoft-edge/webview2/concepts/distribution)、Visual Studio Build Tools、MSVC 和 Windows SDK 由用户或开发者按各自条款安装。发布包中的 WebView2 加载器不包含浏览器运行时。构建目录中的 ONNX Runtime 头文件和导入库来自上述 NuGet 包。另行分发 Microsoft 开发工具或运行库时，请查阅对应版本的[再分发说明](https://learn.microsoft.com/visualstudio/releases/2022/redistribution)。

可编辑 Word 文档导出功能只在本机读取已安装 Office 的 `MML2OMML.XSL`。拾式未捆绑 Office、MathType 或 Windows 系统字体。各组件名称与商标归相应权利人所有。
