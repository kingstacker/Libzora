#!/usr/bin/env python3
"""Compare baseline/shared TTS scheduling with reproducible, offline synthesis delays."""
import argparse
import json
from pathlib import Path
import subprocess
import tempfile
from xml.sax.saxutils import escape


def run(command, root):
    result = subprocess.run(command, cwd=root, capture_output=True, text=True)
    if result.returncode:
        print(result.stdout, result.stderr, flush=True)
        result.check_returncode()
    return result.stdout


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--baseline-ref", required=True, help="Git commit before the buffer change")
    parser.add_argument("--runs", type=int, default=3)
    parser.add_argument("--output", type=Path, required=True, help="New JSON evidence file")
    args = parser.parse_args()
    if args.output.exists():
        parser.error("The output must not already exist")
    if not 1 <= args.runs <= 10:
        parser.error("Choose 1 to 10 runs")
    root = Path(__file__).resolve().parent.parent
    baseline = run(["git", "rev-parse", "--verify", args.baseline_ref + "^{commit}"], root).strip()
    results = {"baselineRef": baseline, "method": "offline delays: 350/1600/650/1400/900ms, two generation slots, 800ms playback, ten distinct 181-character segments", "baseline": [], "buffered": []}
    with tempfile.TemporaryDirectory(prefix="libzora-tts-metrics-") as temporary:
        # macOS /var is a symlink; canonical paths keep NuGet's generated
        # transitive project-reference paths consistent with MSBuild.
        work = Path(temporary).resolve()
        for variant in ("baseline", "buffered"):
            directory = work / variant
            directory.mkdir()
            program = (root / "tests/Libzora.Tts.Benchmarks/Program.cs").read_text()
            namespace = "BaselineTts" if variant == "baseline" else "Libzora.ApplicationServices.Tts"
            (directory / "Program.cs").write_text(program.replace("using BenchmarkTts;", "using " + namespace + ";"))
            if variant == "baseline":
                sources = list((root / "src/Libzora.Application/Tts").glob("TtsService*.cs"))
                sources.append(root / "src/Libzora.Application/Tts/ReaderTtsDocument.cs")
                sources.append(root / "src/Libzora.Infrastructure/Tts/TtsPlaybackQueue.cs")
                tracked = set(run(["git", "ls-tree", "-r", "--name-only", baseline], root).splitlines())
                for source in sources:
                    path = source.relative_to(root).as_posix()
                    if path not in tracked:
                        continue
                    content = run(["git", "show", baseline + ":" + path], root)
                    content = content.replace("namespace Libzora.ApplicationServices.Tts;", "namespace BaselineTts;")
                    if source.name == "TtsPlaybackQueue.cs":
                        content = "using Libzora.Infrastructure;\n" + content.replace("namespace Libzora.Infrastructure;", "namespace BaselineTts;")
                    (directory / source.name).write_text(content)
            reference = escape(str(root / "src/Libzora.Application/Libzora.Application.csproj"), {'"': "&quot;"})
            (directory / "Metrics.csproj").write_text(
                '<Project Sdk="Microsoft.NET.Sdk"><PropertyGroup><OutputType>Exe</OutputType><TargetFramework>net10.0</TargetFramework>'
                '<ImplicitUsings>enable</ImplicitUsings><Nullable>enable</Nullable></PropertyGroup><ItemGroup>'
                f'<ProjectReference Include="{reference}" /></ItemGroup></Project>')
            run(["dotnet", "build", str(directory / "Metrics.csproj"), "-nodeReuse:false", "--nologo"], root)
            for _ in range(args.runs):
                output = run(["dotnet", "run", "--no-build", "--project", str(directory / "Metrics.csproj")], root)
                result = json.loads(output.strip().splitlines()[-1])
                results[variant].append(result)
                print(variant, json.dumps(result), flush=True)
    args.output.parent.mkdir(parents=True, exist_ok=True)
    args.output.write_text(json.dumps(results, indent=2) + "\n")


if __name__ == "__main__":
    main()
