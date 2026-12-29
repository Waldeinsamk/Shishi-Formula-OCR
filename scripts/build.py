# SPDX-License-Identifier: AGPL-3.0-only
"""从仓库源码构建 Windows x64 便携版。仅依赖 Python 3.10+ 标准库及本机编译工具。"""

import argparse
import os
import shutil
import subprocess
import tarfile
import tempfile
import zipfile
from pathlib import Path

from restore import digest, restore

ROOT = Path(__file__).resolve().parents[1]
VERSION = "1.4.0"
RELEASE = f"Shishi-{VERSION}-win-x64"
NATIVE = "runtimes/win-x64/native/"
UI_FILES = ("index.html", "style.css", "desk.js", "review.js", "png.js", "surface.svg",
            "example1.png", "example2.png", "example3.png", "example4.png", "example5.png")
FRAMEWORK = ("System.Drawing", "System.Windows.Forms", "System.Web.Extensions",
             "System.Xml.Linq", "System.IO.Compression")


def visual_studio() -> Path:
    """查找带有 x64 C++ 编译器的 Visual Studio 或 Build Tools。"""
    if os.environ.get("VSINSTALLDIR"):
        env = Path(os.environ["VSINSTALLDIR"]) / "VC/Auxiliary/Build/vcvars64.bat"
        if env.is_file():
            return env
    finder = Path(os.environ["ProgramFiles(x86)"]) / "Microsoft Visual Studio/Installer/vswhere.exe"
    if finder.is_file():
        location = subprocess.check_output(
            [str(finder), "-latest", "-products", "*", "-requires",
             "Microsoft.VisualStudio.Component.VC.Tools.x86.x64", "-property", "installationPath", "-utf8"],
            encoding="utf-8-sig"
        ).strip()
        if location:
            env = Path(location) / "VC/Auxiliary/Build/vcvars64.bat"
            if env.is_file():
                return env
    raise RuntimeError("Install Visual Studio 2022 or later with Desktop development with C++.")


def unpack(packages: dict[str, Path], app: Path, sdk: Path) -> None:
    """从已校验的 NuGet/npm 包中只取所需文件，不安装全局包也不执行安装钩子。"""
    with zipfile.ZipFile(packages["microsoft.ml.onnxruntime.1.22.1.nupkg"]) as archive:
        for name in ("onnxruntime.dll", "onnxruntime_providers_shared.dll"):
            (app / name).write_bytes(archive.read(NATIVE + name))
        (sdk / "onnxruntime.lib").write_bytes(archive.read(NATIVE + "onnxruntime.lib"))
        for name in archive.namelist():
            if name.startswith("build/native/include/") and name.endswith(".h"):
                (sdk / Path(name).name).write_bytes(archive.read(name))
    with zipfile.ZipFile(packages["microsoft.web.webview2.1.0.3405.78.nupkg"]) as archive:
        for module in ("Core", "WinForms"):
            name = "Microsoft.Web.WebView2." + module + ".dll"
            (app / name).write_bytes(archive.read("lib/net462/" + name))
        (app / "WebView2Loader.dll").write_bytes(archive.read(NATIVE + "WebView2Loader.dll"))
    fonts = app / "ui/fonts"
    fonts.mkdir(parents=True)
    with tarfile.open(packages["katex-0.16.22.tgz"], "r:gz") as archive:
        for item in archive:
            if not item.isfile():
                continue
            if item.name in ("package/dist/katex.min.js", "package/dist/katex.min.css"):
                out = app / "ui" / Path(item.name).name
            elif item.name.startswith("package/dist/fonts/KaTeX_") and item.name.endswith(".woff2"):
                out = fonts / Path(item.name).name
            else:
                continue
            with archive.extractfile(item) as stream:
                out.write_bytes(stream.read())
    if len(list(fonts.glob("*.woff2"))) != 20:
        raise RuntimeError("KaTeX font bundle incomplete.")


def install_assets(files: dict[str, Path], app: Path) -> None:
    """复制原版模型、声明和本地界面。构建阶段以外没有下载逻辑。"""
    for name, source in files.items():
        if name.startswith(("model/", "second/")):
            destination = app / name
            destination.parent.mkdir(exist_ok=True)
            shutil.copyfile(source, destination)
    for name in UI_FILES:
        shutil.copyfile(ROOT / "ui" / name, app / "ui" / name)
    for name in ("LICENSE", "NOTICE"):
        shutil.copyfile(ROOT / "licenses" / f"Pix2Text-MFR-{name}.txt",
                        app / "second" / ("LICENSE" if name == "LICENSE" else "NOTICE.txt"))
    licenses = app / "licenses"
    licenses.mkdir()
    for file in (ROOT / "licenses").glob("*.txt"):
        shutil.copyfile(file, licenses / file.name)
    for name in ("LICENSE", "THIRD_PARTY_NOTICES.md"):
        shutil.copyfile(ROOT / name, app.parent / name)
    shutil.copyfile(ROOT / "docs/manual.html", app.parent / "使用说明.html")


def compile_all(app: Path, sdk: Path, test: bool) -> None:
    """调用两套本机编译器，检查每一步的退出状态。"""
    csc = Path(os.environ["WINDIR"]) / "Microsoft.NET/Framework64/v4.0.30319/csc.exe"
    cmd = Path(os.environ["WINDIR"]) / "System32/cmd.exe"
    if not csc.is_file():
        raise RuntimeError("The 64-bit .NET Framework C# compiler is required.")
    subprocess.run([str(cmd), "/d", "/c", r"scripts\native.cmd", str(sdk), str(app),
                    str(visual_studio())], cwd=ROOT, check=True)
    refs = ["/r:" + name + ".dll" for name in FRAMEWORK]
    refs.extend("/r:" + str(app / ("Microsoft.Web.WebView2." + part + ".dll"))
                for part in ("Core", "WinForms"))
    compiler = [str(csc), "/nologo", "/platform:x64", "/optimize+", "/codepage:65001"] + refs
    sources = [str(f.relative_to(ROOT)) for f in sorted((ROOT / "src").glob("*.cs"))]
    subprocess.run(compiler + ["/target:winexe", r"/win32manifest:src\app.manifest",
                   r"/win32icon:src\icon.ico", "/out:" + str(app.parent / "拾式.exe")] + sources,
                   cwd=ROOT, check=True)
    if test:
        # 只在构建临时目录运行，打包时不包含测试程序及其产物。
        checker = app.parent / "SmokeTests.exe"
        subprocess.run(compiler + ["/target:exe", "/main:SmokeTests", "/out:" + str(checker),
                       r"tests\SmokeTests.cs"] + sources, cwd=ROOT, check=True)
        subprocess.run([str(checker)], cwd=app.parent, check=True)
        checker.unlink()


def package(folder: Path, dist: Path) -> Path:
    """构建独立的便携包，并提供同一份源码。禁止把凭据、测试日志或未跟踪文件打进发布包。"""
    dist.mkdir(parents=True, exist_ok=True)
    target = dist / (RELEASE + ".zip")
    paths = (ROOT / "scripts/sources.txt").read_text(encoding="utf-8").splitlines()
    with zipfile.ZipFile(target, "w", zipfile.ZIP_DEFLATED, compresslevel=4) as z:
        for f in sorted(folder.rglob("*")):
            if f.is_file():
                z.write(f, RELEASE + "/" + f.relative_to(folder).as_posix())
        for name in paths:
            src = (ROOT / name).resolve()
            if not name or not src.is_relative_to(ROOT) or not src.is_file():
                raise ValueError("Invalid source item: " + name)
            z.write(src, RELEASE + "/source/" + name)
    with zipfile.ZipFile(target) as z:
        if z.testzip() is not None:
            raise RuntimeError("ZIP verification failed")
    (dist / (target.name + ".sha256")).write_text(digest(target) + "  " + target.name + "\n",
                                                encoding="ascii")
    return target


def main() -> None:
    """构建输出使用全新目录；重复执行不会混入旧 DLL。"""
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--cache", type=Path, default=ROOT / ".cache", help="dependency cache")
    parser.add_argument("--offline", action="store_true", help="never download files")
    parser.add_argument("--fetch-only", action="store_true", help="verify and cache dependencies only")
    parser.add_argument("--test", action="store_true", help="run smoke tests after building")
    parser.add_argument("--pack", action="store_true", help="produce a portable zip and SHA-256 file")
    args = parser.parse_args()
    if not args.fetch_only and os.name != "nt":
        parser.error("Build on Windows x64.")
    files = restore(args.cache, args.offline)
    if args.fetch_only:
        return
    build = ROOT / "build"
    build.mkdir(exist_ok=True)
    stage = Path(tempfile.mkdtemp(prefix="x64-", dir=build))
    sdk, folder = stage / "sdk", stage / RELEASE
    sdk.mkdir()
    app = folder / "app"
    app.mkdir(parents=True)
    unpack(files, app, sdk)
    install_assets(files, app)
    compile_all(app, sdk, args.test)
    print("Application:", folder / "拾式.exe")
    if args.pack:
        print("Package:", package(folder, ROOT / "dist"))


if __name__ == "__main__":
    main()
