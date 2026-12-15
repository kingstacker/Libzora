#!/usr/bin/env python3
"""Evaluate all real heads and exercise a tiny offline executable with the same MSBuild markers."""
from pathlib import Path
from tempfile import TemporaryDirectory
import subprocess
from xml.sax.saxutils import escape

ROOT = Path(__file__).resolve().parents[1]


def run(*args):
    return subprocess.check_output(["dotnet", *args], cwd=ROOT, text=True).strip()


def check():
    for head in ("Windows", "MacOS", "Linux"):
        name = f"Libzora.Desktop.{head}"
        project = ROOT / "src" / name / (name + ".csproj")
        for configuration, fixture, production, mode in (
                ("Debug", "false", "false", "full-beta"), ("Debug", "true", "false", "local-fixture"),
                ("Release", "false", "false", "full-beta"), ("Release", "false", "true", "production")):
            actual = run("msbuild", project, f"-p:Configuration={configuration}", f"-p:LibzoraDesktopFixture={fixture}",
                         f"-p:LibzoraProductionAccounts={production}", "-getProperty:LibzoraDesktopMode")
            if actual != mode:
                raise ValueError(f"{head}: expected {mode}, got {actual}")
    with TemporaryDirectory() as work:
        directory = Path(work)
        project = directory / "Libzora.Desktop.MacOS.csproj"
        targets = escape(str(ROOT / "Directory.Build.targets"))
        core = escape(str(ROOT / "src/Libzora.Core/Libzora.Core.csproj"))
        project.write_text(f"""<Project Sdk="Microsoft.NET.Sdk">
          <PropertyGroup>
            <TargetFramework>net10.0</TargetFramework><OutputType>Exe</OutputType>
            <DirectoryBuildTargetsPath>{targets}</DirectoryBuildTargetsPath>
          </PropertyGroup>
          <ItemGroup><ProjectReference Include="{core}" /></ItemGroup>
        </Project>""", encoding="utf-8")
        (directory / "Program.cs").write_text("""
using System;
using Libzora.Core;
using static Libzora.Core.AccountServerEndpoints;
VerifyDesktopChannel();
if (IsProductionBuild != (args[0] == "production")) return 1;
if (IsFullBetaBuild != (args[0] == "beta") || IsDesktopFixture != (args[0] == "fixture")) return 2;
if (IsProductionBuild) {
    Environment.SetEnvironmentVariable(InternationalEnvironmentVariable, AppleStoreKitSandboxServerUrl);
    return DefaultServerUrl(AccountRegion.International) == InternationalDefaultServerUrl ? 0 : 5;
}
Environment.SetEnvironmentVariable(InternationalEnvironmentVariable, InternationalDefaultServerUrl);
if (IsDesktopFixture) {
    try { _ = DefaultServerUrl(AccountRegion.International); return 3; }
    catch (InvalidOperationException) { }
    Environment.SetEnvironmentVariable(InternationalEnvironmentVariable, null);
}
var expected = IsFullBetaBuild ? AppleStoreKitSandboxServerUrl : LocalDevelopmentServerUrl(AccountRegion.International);
return DefaultServerUrl(AccountRegion.International) == expected ? 0 : 4;
""", encoding="utf-8")
        for config, fixture, production, mode in (
                ("Debug", "false", "false", "beta"), ("Debug", "true", "false", "fixture"),
                ("Release", "false", "false", "beta"), ("Release", "false", "true", "production")):
            run("run", "--project", project, "-c", config, "-p:NuGetAudit=false",
                f"-p:LibzoraDesktopFixture={fixture}", f"-p:LibzoraProductionAccounts={production}", "--", mode)
    print("Desktop checks passed: 12 evaluated modes and 4 isolated entry points.")


if __name__ == "__main__":
    check()
