#!/usr/bin/env python3
"""Check packaging inputs, evaluate all heads and exercise the compiled markers offline."""
from pathlib import Path
from shutil import which
from tempfile import TemporaryDirectory
import subprocess
from xml.sax.saxutils import escape

ROOT = Path(__file__).resolve().parents[1]


def run(*args):
    return subprocess.check_output(["dotnet", *args], cwd=ROOT, text=True).strip()


def check_packaging():
    stable, preview = "1.1.9", "1.1.9-dev.1"
    cases = (
        (stable, None, "production"), (preview, None, "full-beta"),
        (stable, "auto", "production"), (preview, "auto", "full-beta"),
        (stable, "full-beta", "full-beta"), (preview, "full-beta", "full-beta"),
        (stable, "production", "production"), (preview, "production", None),
        (stable, "", None), (stable, "beta", None), (stable, "PRODUCTION", None),
    )
    # Execute only argument handling, stopping before SDK, signing or packaging work.
    with TemporaryDirectory() as work:
        for name in ("build-linux-release.sh", "build-macos-release.sh", "Build-Release.ps1"):
            source = (ROOT / "scripts" / name).read_text(encoding="utf-8")
            windows = name.endswith(".ps1")
            mac = name == "build-macos-release.sh"
            flag = '$productionAccounts' if windows else '"$production_accounts"'
            if source.count(f"-p:LibzoraProductionAccounts={flag}") != 2:
                raise ValueError(f"{name}: desktop and MCP must publish with the same channel")
            if mac and source.count('--account-mode "$account_deployment"') != 2:
                raise ValueError("macOS profile and entitlements must use the selected channel")
            shell = "pwsh" if windows else "bash"
            if not which(shell):
                print(f"Skipping {name} argument checks: {shell} unavailable.")
                continue
            if windows:
                script = Path(work) / name
                script.write_text(source[:source.index("$repositoryRoot =")] + 'Write-Output $productionAccounts\n',
                                  encoding="utf-8")
                command = [shell, "-NoProfile", "-NonInteractive", "-File", script, "-Version"]
            else:
                probe = 'echo "$production_accounts"' + (' "$account_deployment" "$cloud_container"' if mac else '')
                command = [shell, "-c", source[:source.index("repo_root=")] + probe, name]
            for version, channel, mode in cases:
                args = [] if channel is None else (["-AccountChannel", channel] if windows else ["", "", channel])
                result = subprocess.run([*command, version, *args], cwd=work, text=True, capture_output=True)
                expected = "true" if mode == "production" else "false"
                if mac:
                    expected += f" {mode} iCloud.com.kingstacker.libzora" + (".beta" if mode == "full-beta" else "")
                if (result.returncode == 0) != (mode is not None) or (mode and result.stdout.strip() != expected):
                    raise ValueError(f"{name} {version} {channel!r}: expected {mode}, got {result.stdout}{result.stderr}")
            print(f"{name}: {len(cases)} packaging channel checks passed.")


def check():
    check_packaging()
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
if (AccountAvailability.IsAccountAvailable(AccountRegion.China) ||
    AccountAvailability.IsRegistrationAvailable(AccountRegion.China)) return 6;
if (IsProductionBuild != (args[0] == "production")) return 1;
if (IsFullBetaBuild != (args[0] == "beta") || IsDesktopFixture != (args[0] == "fixture")) return 2;
if (IsProductionBuild) {
    Environment.SetEnvironmentVariable(InternationalEnvironmentVariable, AppleStoreKitSandboxServerUrl);
    return DefaultServerUrl(AccountRegion.International) == "https://api.libzora.org" ? 0 : 5;
}
Environment.SetEnvironmentVariable(InternationalEnvironmentVariable, InternationalDefaultServerUrl);
if (IsDesktopFixture) {
    try { _ = DefaultServerUrl(AccountRegion.International); return 3; }
    catch (InvalidOperationException) { }
    Environment.SetEnvironmentVariable(InternationalEnvironmentVariable, null);
}
var expected = IsFullBetaBuild ? "https://sandbox.libzora.org" : LocalDevelopmentServerUrl(AccountRegion.International);
return DefaultServerUrl(AccountRegion.International) == expected ? 0 : 4;
""", encoding="utf-8")
        for config, fixture, production, mode in (
                ("Debug", "false", "false", "beta"), ("Debug", "true", "false", "fixture"),
                ("Release", "false", "false", "beta"), ("Release", "false", "true", "production")):
            run("run", "--project", project, "-c", config, "-p:Version=1.1.9", "-p:NuGetAudit=false",
                f"-p:LibzoraDesktopFixture={fixture}", f"-p:LibzoraProductionAccounts={production}", "--", mode)
    print("Desktop checks passed: 12 evaluated modes and 4 isolated entry points.")


if __name__ == "__main__":
    check()
