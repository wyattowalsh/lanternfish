#!/usr/bin/env python3
"""Compile Lanternfish managed sources against legacy UWP and Windows SDK metadata.

Requires Python 3, .NET SDK 10.0.405 and the portable Release assemblies built
by the normal test projects. XAML field declarations are synthesized solely
for managed type checking; no XAML compiler, WinMDExp, native C++, ILC, package
activation or Xbox behavior is verified.
"""
import argparse
import hashlib
import json
import os
from pathlib import Path
import shutil
import subprocess
import urllib.request
import xml.etree.ElementTree as ET
import zipfile

SDK = "10.0.405"
UWP = "6.2.14"
WINSDK = "10.0.26100.1"
MVVM = "8.2.2"
XAML_NS = "http://schemas.microsoft.com/winfx/2006/xaml"

def included_sources(project):
    return [
        project.parent / e.attrib["Include"].replace(chr(92), "/")
        for e in ET.parse(project).getroot().iter()
        if e.tag.split("}")[-1] == "Compile" and "Include" in e.attrib
    ]

def fetch_package(cache, name, version):
    key = name.lower() + "." + version
    archive = cache / (key + ".nupkg")
    if not archive.exists():
        url = f"https://api.nuget.org/v3-flatcontainer/{name.lower()}/{version}/{key}.nupkg"
        temp = archive.with_suffix(".partial")
        with urllib.request.urlopen(url, timeout=90) as response, temp.open("wb") as output:
            shutil.copyfileobj(response, output)
        temp.replace(archive)
    folder = cache / key
    if not folder.exists():
        with zipfile.ZipFile(archive) as package:
            package.extractall(folder)
    return folder, hashlib.sha256(archive.read_bytes()).hexdigest()

def xaml_declarations(root, output):
    lines = []
    count = 0
    for path in sorted((root / "XboxMusicPlayer").rglob("*.xaml")):
        if any(part in ("obj", "bin") for part in path.parts):
            continue
        el = ET.parse(path).getroot()
        cls = el.attrib.get("{" + XAML_NS + "}Class")
        if not cls:
            continue
        namespace, name = cls.rsplit(".", 1)
        lines.append(f"namespace {namespace} {{ partial class {name} {{ private void InitializeComponent() {{}}")
        seen = set()

        def visit(element, root_node=False):
            nonlocal count
            tag = element.tag.split("}")[-1]
            if tag in ("ControlTemplate", "DataTemplate", "ItemsPanelTemplate", "Style"):
                return
            field = element.attrib.get("{" + XAML_NS + "}Name") or element.attrib.get("Name")
            if field and not root_node and field not in seen:
                seen.add(field)
                uri = element.tag.split("}")[0][1:] if "}" in element.tag else ""
                if uri.startswith("using:"):
                    typ = "global::" + uri[6:] + "." + tag
                elif tag in ("Storyboard", "DoubleAnimation", "ColorAnimation", "ObjectAnimationUsingKeyFrames", "DoubleAnimationUsingKeyFrames", "ThemeAnimation", "RepositionThemeAnimation"):
                    typ = "global::Windows.UI.Xaml.Media.Animation." + tag
                elif tag in ("CompositeTransform", "TranslateTransform", "ScaleTransform", "RotateTransform", "TransformGroup", "SolidColorBrush", "ImageBrush", "RectangleGeometry"):
                    typ = "global::Windows.UI.Xaml.Media." + tag
                elif tag in ("Rectangle", "Ellipse", "Path", "Line", "Polygon", "Polyline"):
                    typ = "global::Windows.UI.Xaml.Shapes." + tag
                elif tag in ("Run", "Span", "Hyperlink", "LineBreak"):
                    typ = "global::Windows.UI.Xaml.Documents." + tag
                elif tag in ("VisualState", "VisualStateGroup", "Setter", "FrameworkElement", "UIElement"):
                    typ = "global::Windows.UI.Xaml." + tag
                else:
                    typ = "global::Windows.UI.Xaml.Controls." + tag
                lines.append(f"private {typ} {field} = null!;")
                count += 1
            for child in element:
                visit(child)

        visit(el, True)
        lines.append("} }")
    output.write_text("\n".join(lines) + "\n", encoding="utf-8")
    return count

def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--source-root", type=Path, required=True)
    parser.add_argument("--out", type=Path, required=True)
    parser.add_argument("--package-cache", type=Path, required=True)
    parser.add_argument("--nuget-root", type=Path, default=Path(os.environ.get("NUGET_PACKAGES", Path.home() / ".nuget/packages")))
    parser.add_argument("--dotnet", default="dotnet")
    args = parser.parse_args()
    root, out, cache = (p.resolve() for p in (args.source_root, args.out, args.package_cache))
    out.mkdir(parents=True, exist_ok=True)
    cache.mkdir(parents=True, exist_ok=True)
    dotnet = Path(shutil.which(args.dotnet) or args.dotnet).resolve()
    version = subprocess.check_output([str(dotnet), "--version"], cwd=root, text=True).strip()
    if version != SDK:
        raise RuntimeError(f"Expected SDK {SDK}; got {version}")
    csc = dotnet.parent / "sdk" / SDK / "Roslyn/bincore/csc.dll"
    if not csc.is_file():
        raise FileNotFoundError(csc)
    commit = subprocess.check_output(["git", "rev-parse", "HEAD"], cwd=root, text=True).strip()
    if subprocess.check_output(["git", "status", "--porcelain"], cwd=root, text=True):
        raise RuntimeError("Expected a clean source checkout")
    uwp, uwp_hash = fetch_package(cache, "Microsoft.NETCore.UniversalWindowsPlatform", UWP)
    windows, windows_hash = fetch_package(cache, "Microsoft.Windows.SDK.CPP", WINSDK)
    mvvm, mvvm_hash = fetch_package(cache, "CommunityToolkit.Mvvm", MVVM)
    winmd = windows / "c/UnionMetadata/10.0.26100.0/Windows.winmd"
    refs = sorted((uwp / "ref/uap10.0.15138").glob("*.dll")) + [winmd]
    if len(refs) < 100 or not winmd.is_file():
        raise RuntimeError("Missing legacy UWP reference set or unified Windows metadata")
    portable = root / "Lanternfish.Player.Logic/bin/Release/netstandard2.0/Lanternfish.Player.Logic.dll"
    personal = root / "Lanternfish.Personal/bin/Release/netstandard2.0/Lanternfish.Personal.dll"
    extras = [portable, personal, mvvm / "lib/netstandard2.0/CommunityToolkit.Mvvm.dll"]
    dependencies = [
        ("system.text.json", "6.0.11", "System.Text.Json.dll"),
        ("system.memory", "4.5.4", "System.Memory.dll"),
        ("system.buffers", "4.5.1", "System.Buffers.dll"),
        ("system.runtime.compilerservices.unsafe", "6.0.0", "System.Runtime.CompilerServices.Unsafe.dll"),
        ("microsoft.bcl.asyncinterfaces", "6.0.0", "Microsoft.Bcl.AsyncInterfaces.dll"),
        ("system.threading.tasks.extensions", "4.5.4", "System.Threading.Tasks.Extensions.dll"),
        ("system.text.encodings.web", "6.0.1", "System.Text.Encodings.Web.dll"),
    ]
    for package, ver, filename in dependencies:
        if not any(ref.name == filename for ref in refs):
            extras.append(args.nuget_root.resolve() / package / ver / "lib/netstandard2.0" / filename)
    generator = mvvm / "analyzers/dotnet/roslyn4.3/cs/CommunityToolkit.Mvvm.SourceGenerators.dll"
    effect_sources = included_sources(root / "TrivialiVisualizerEffect/TrivialiVisualizerEffect.csproj")
    app_sources = included_sources(root / "XboxMusicPlayer/XboxMusicPlayer.csproj")
    stub = out / "xaml.generated.cs"
    stub_fields = xaml_declarations(root, stub)
    checks = []

    def compile(name, sources, dependencies, defines, target="library", analyzers=()):
        destination = out / (name + (".winmdobj" if target == "winmdobj" else ".dll"))
        inputs = [*refs, *dependencies, *sources, *analyzers]
        if any(not path.is_file() for path in inputs):
            raise FileNotFoundError([str(p) for p in inputs if not p.is_file()])
        command = [str(dotnet), str(csc), "-nologo", "-nostdlib+", "-langversion:9.0",
                   "-nullable:enable", "-unsafe+", f"-target:{target}",
                   f"-define:{defines}", f"-out:{destination}"]
        command.extend("-r:" + str(path) for path in refs + list(dependencies))
        command.extend("-analyzer:" + str(path) for path in analyzers)
        command.extend(map(str, sources))
        result = subprocess.run(command, cwd=out, text=True, capture_output=True, timeout=180)
        (out / (name + ".log")).write_text(result.stdout + result.stderr, encoding="utf-8")
        checks.append({"name": name, "exit": result.returncode, "source_count": len(sources),
                       "warning_lines": sum("warning CS" in line for line in result.stdout.splitlines())})
        print(name, "exit", result.returncode)
        result.check_returncode()
        return destination

    for config, defines in (("debug", "DEBUG,TRACE,NETFX_CORE,WINDOWS_UWP"),
                            ("release", "TRACE,NETFX_CORE,WINDOWS_UWP")):
        compile("effect-" + config, effect_sources, [portable], defines, target="winmdobj")
        # The actual WinMD export step requires Windows. A plain managed effect
        # reference is used ONLY to check the app's C# member/type references.
        effect = compile("effect-reference-" + config, effect_sources, [portable], defines)
        compile("app-" + config, app_sources + [stub], [*extras, effect], defines, analyzers=[generator])

    summary = {"commit": commit, "sdk": version, "uwp_package": UWP, "windows_sdk_package": WINSDK,
               "mvvm_package": MVVM, "package_sha256": {"uwp": uwp_hash, "windows_sdk_cpp": windows_hash, "mvvm": mvvm_hash},
               "app_project_sources": len(app_sources), "effect_project_sources": len(effect_sources),
               "synthetic_xaml_fields": stub_fields, "checks": checks,
               "scope": "Managed reference-assembly compilation only; no Windows build, XAML compiler, WinMDExp, ILC, C++ or runtime execution."}
    (out / "summary.json").write_text(json.dumps(summary, indent=2) + "\n", encoding="utf-8")
    print(json.dumps(summary))

if __name__ == "__main__":
    main()
