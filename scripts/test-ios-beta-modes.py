#!/usr/bin/env python3
"""Run real MSBuild guard targets only. Does not produce an app, sign, or launch a simulator."""
from pathlib import Path
import subprocess
import sys

ROOT = Path(__file__).resolve().parents[1]
HEAD = ROOT / "src/Libzora.Mobile.iOS"
BASE = dict(RuntimeIdentifier="ios-arm64", _SdkIsSimulator="false", LibzoraFullBeta="true",
            EnableCodeSigning="false", EnableAppleSignIn="true", EnableIosSyncBuyout="true",
            EnableICloud="true", EnableWidgets="true", BuildIpa="false")
DEBUG = dict(BASE, Configuration="Debug", ICloudContainerEnvironment="Development")
RELEASE = dict(BASE, Configuration="Release", ICloudContainerEnvironment="Production")
# Existing project file is only a sentinel for the Exists() condition. No signing target runs.
SIGN = dict(EnableCodeSigning="true", CodesignProvision="fixture",
            WidgetProvisioningProfile=str(HEAD / "Info.plist"), CodesignKey="Apple Development: fixture")
STORE = dict(RELEASE, **SIGN, LibzoraFullBeta="false", LibzoraProductionAccounts="true")
CASES = [
    (True, DEBUG), (True, RELEASE), (True, dict(DEBUG, **SIGN)),
    (True, dict(RELEASE, **dict(SIGN, CodesignKey="Apple Distribution: fixture"), ArchiveOnBuild="true")),
    (True, dict(STORE, CodesignKey="Apple Distribution: fixture")),
    (False, dict(DEBUG, **SIGN, LibzoraFullBeta="false")),
    (False, dict(DEBUG, ICloudContainerEnvironment="Production")),
    (False, dict(DEBUG, _SdkIsSimulator="true")), (False, dict(DEBUG, ArchiveOnBuild="true")),
    (False, dict(DEBUG, LibzoraProductionAccounts="true")),
    (False, dict(DEBUG, LibzoraOfficialCloudSandbox="true")),
    (False, dict(DEBUG, LibzoraAppleStoreKitSandbox="true")),
    (False, dict(DEBUG, EnableWidgets="false")),
    (False, dict(RELEASE, ICloudContainerEnvironment="Development")),
    (False, dict(RELEASE, **SIGN, ArchiveOnBuild="true")),
    (False, dict(RELEASE, BuildIpa="true")), (False, dict(STORE, Configuration="Debug")),
    (False, dict(STORE, ICloudContainerEnvironment="Development")),
]

if __name__ == "__main__":
    for number, (expected, flags) in enumerate(CASES, 1):
        cmd = ["dotnet", "msbuild", HEAD / "Libzora.Mobile.iOS.csproj", "-nodeReuse:false",
               "-t:ValidateIOSAccountChannel,ValidateFullBeta,ValidateLibzoraProductionAccountBuild",
               *(f"-p:{key}={value}" for key, value in flags.items())]
        result = subprocess.run(cmd, cwd=ROOT, text=True, stdout=subprocess.PIPE, stderr=subprocess.STDOUT)
        if ((result.returncode == 0) != expected
                or not expected and not any(label in result.stdout for label in ("explicit iOS channel", "Beta", "TestFlight", "Production", "production account"))):
            sys.exit(f"Unexpected policy result for case {number}: {result.stdout}")
    print(f"iOS mode checks passed: {len(CASES)}")
