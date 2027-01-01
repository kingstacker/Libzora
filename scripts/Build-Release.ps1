[CmdletBinding()]
param(
    [Parameter(Mandatory = $true)]
    [ValidatePattern('^\d+\.\d+\.\d+(?:-[0-9A-Za-z.-]+)?$')]
    [string]$Version,

    [string]$OutputRoot,

    [switch]$SkipInstaller,

    [ValidateNotNullOrEmpty()]
    [ValidateSet('auto', 'full-beta', 'production', IgnoreCase = $false)]
    [string]$AccountChannel = 'auto'
)

$ErrorActionPreference = 'Stop'
Set-StrictMode -Version Latest

$isStableVersion = $Version -match '^[0-9]+\.[0-9]+\.[0-9]+\z'
if ($AccountChannel -eq 'production' -and -not $isStableVersion) {
    throw 'Production accounts require a stable X.Y.Z version.'
}
$productionAccounts = if ($isStableVersion -and $AccountChannel -ne 'full-beta') { 'true' } else { 'false' }

$repositoryRoot = Split-Path -Parent $PSScriptRoot
if ($productionAccounts -eq 'false') {
    & python -I (Join-Path $PSScriptRoot 'check-beta-config.py')
    if ($LASTEXITCODE -ne 0) { throw 'Invalid Beta configuration.' }
}
if ([string]::IsNullOrWhiteSpace($OutputRoot)) {
    $OutputRoot = Join-Path $repositoryRoot "artifacts\release\$Version"
}

function Assert-RepositoryDotnetSdk {
    param(
        [Parameter(Mandatory = $true)]
        [string]$RepositoryRoot
    )

    $globalJsonPath = Join-Path $RepositoryRoot 'global.json'
    if (-not (Test-Path -LiteralPath $globalJsonPath -PathType Leaf)) {
        throw "global.json was not found: $globalJsonPath"
    }

    $requiredSdk = ((Get-Content -LiteralPath $globalJsonPath -Raw) | ConvertFrom-Json).sdk.version
    if ([string]::IsNullOrWhiteSpace($requiredSdk)) {
        throw "Could not read .NET SDK version from $globalJsonPath"
    }

    $dotnetCommand = Get-Command dotnet -ErrorAction SilentlyContinue
    if ($null -eq $dotnetCommand) {
        throw "dotnet was not found. Install .NET SDK $requiredSdk as specified by global.json."
    }

    Push-Location $RepositoryRoot
    try {
        $actualSdk = (& dotnet --version 2>$null)
        if ($LASTEXITCODE -ne 0) {
            throw "dotnet could not select SDK $requiredSdk. Install that exact SDK version."
        }
    }
    finally {
        Pop-Location
    }

    if ($actualSdk -ne $requiredSdk) {
        throw "Libzora uses one .NET SDK version: $requiredSdk from global.json; found $actualSdk."
    }

    # Workload manifests can override the SDK's patched Mono runtime version.
    # The desktop solution initializes the pinned set without mobile workloads.
    $requiredWorkload = ((Get-Content -LiteralPath $globalJsonPath -Raw) | ConvertFrom-Json).sdk.workloadVersion
    if ([string]::IsNullOrWhiteSpace($requiredWorkload)) {
        throw "Could not read .NET workload version from $globalJsonPath"
    }
    Push-Location $RepositoryRoot
    try {
        $actualWorkload = (& dotnet workload --version 2>$null)
        if ($LASTEXITCODE -ne 0 -or $actualWorkload -ne $requiredWorkload) {
            throw "Install workload set $requiredWorkload from global.json with: dotnet workload restore Libzora.sln"
        }
    }
    finally {
        Pop-Location
    }
}

Assert-RepositoryDotnetSdk -RepositoryRoot $repositoryRoot

$OutputRoot = [System.IO.Path]::GetFullPath($OutputRoot)
if (Test-Path -LiteralPath $OutputRoot) {
    throw "Output directory already exists: $OutputRoot"
}

$publishDirectory = Join-Path $OutputRoot "Libzora-$Version-win-x64"
New-Item -ItemType Directory -Path $publishDirectory -Force | Out-Null

$projectPath = Join-Path $repositoryRoot 'src\Libzora.Desktop.Windows\Libzora.Desktop.Windows.csproj'
if (-not (Test-Path -LiteralPath $projectPath -PathType Leaf)) {
    throw "Avalonia desktop project was not found: $projectPath"
}
$publishArguments = @(
    'publish', $projectPath,
    '-c', 'Release',
    '-p:Platform=x64',
    '-r', 'win-x64',
    '--self-contained', 'true',
    "-p:Version=$Version",
    "-p:LibzoraProductionAccounts=$productionAccounts",
    '-o', $publishDirectory
)

Push-Location $repositoryRoot
try {
    & dotnet @publishArguments
    if ($LASTEXITCODE -ne 0) {
        throw "dotnet publish failed with exit code $LASTEXITCODE"
    }
}
finally {
    Pop-Location
}

$applicationPath = Join-Path $publishDirectory 'Libzora.exe'
$licensePath = Join-Path $publishDirectory 'LICENSE'
if (-not (Test-Path -LiteralPath $applicationPath -PathType Leaf)) {
    throw "Published output does not contain Libzora.exe: $applicationPath"
}
if (-not (Test-Path -LiteralPath $licensePath -PathType Leaf)) {
    throw "Published output does not contain LICENSE: $licensePath"
}

$mcpProjectPath = Join-Path $repositoryRoot 'src\Libzora.McpServer\Libzora.McpServer.csproj'
if (-not (Test-Path -LiteralPath $mcpProjectPath -PathType Leaf)) {
    throw "MCP server project was not found: $mcpProjectPath"
}

function Get-DepsLibraryVersions {
    param(
        [Parameter(Mandatory = $true)]
        [string]$DepsJsonPath
    )

    $deps = Get-Content -LiteralPath $DepsJsonPath -Raw -Encoding UTF8 | ConvertFrom-Json
    $versions = @{}
    if ($null -ne $deps.targets) {
        foreach ($targetProp in $deps.targets.PSObject.Properties) {
            if ($null -eq $targetProp.Value) { continue }
            foreach ($libProp in $targetProp.Value.PSObject.Properties) {
                if ($libProp.Name -match '^([^/]+)/(.+)$') {
                    $versions[$Matches[1]] = $Matches[2]
                }
            }
        }
    }
    return $versions
}

function Merge-McpPayload {
    param(
        [Parameter(Mandatory = $true)]
        [string]$AppPayloadDirectory,

        [Parameter(Mandatory = $true)]
        [string]$McpPublishDirectory
    )

    if (-not (Test-Path -LiteralPath $AppPayloadDirectory -PathType Container)) {
        throw "Desktop payload directory does not exist: $AppPayloadDirectory"
    }
    $mcpExecutable = Join-Path $McpPublishDirectory 'Libzora.McpServer.exe'
    if (-not (Test-Path -LiteralPath $mcpExecutable -PathType Leaf)) {
        throw "Published output does not contain Libzora.McpServer.exe: $mcpExecutable"
    }

    $appDepsPath = Join-Path $AppPayloadDirectory 'Libzora.deps.json'
    $mcpDepsPath = Join-Path $McpPublishDirectory 'Libzora.McpServer.deps.json'
    $allowedVersionDifferences = @('Microsoft.ML.OnnxRuntime', 'Microsoft.ML.OnnxRuntime.Managed')
    if ((Test-Path -LiteralPath $appDepsPath -PathType Leaf) -and (Test-Path -LiteralPath $mcpDepsPath -PathType Leaf)) {
        $appVersions = Get-DepsLibraryVersions -DepsJsonPath $appDepsPath
        $mcpVersions = Get-DepsLibraryVersions -DepsJsonPath $mcpDepsPath
        foreach ($name in $mcpVersions.Keys) {
            if ($appVersions.ContainsKey($name) -and $appVersions[$name] -ne $mcpVersions[$name] -and ($allowedVersionDifferences -notcontains $name)) {
                throw "Conflicting dependency version for $name between desktop ($($appVersions[$name])) and MCP ($($mcpVersions[$name]))."
            }
        }
    }

    $mcpRootWithSlash = [System.IO.Path]::GetFullPath($McpPublishDirectory).TrimEnd('\', '/') + [System.IO.Path]::DirectorySeparatorChar
    $addedFiles = 0
    $deduplicatedFiles = 0
    [int64]$deduplicatedBytes = 0

    foreach ($file in Get-ChildItem -LiteralPath $McpPublishDirectory -Recurse -File) {
        $relativePath = $file.FullName.Substring($mcpRootWithSlash.Length)
        if ($relativePath -match '(^|[\\/])ThirdParty([\\/]|$)' -or $file.Name -in @('LICENSE', 'THIRD-PARTY-NOTICES.md')) {
            continue
        }
        $targetPath = Join-Path $AppPayloadDirectory $relativePath
        if (-not (Test-Path -LiteralPath $targetPath)) {
            $targetParent = Split-Path -Parent $targetPath
            if (-not (Test-Path -LiteralPath $targetParent -PathType Container)) {
                New-Item -ItemType Directory -Path $targetParent -Force | Out-Null
            }
            Copy-Item -LiteralPath $file.FullName -Destination $targetPath -Force
            $addedFiles++
        }
        else {
            $deduplicatedFiles++
            $deduplicatedBytes += $file.Length
        }
    }

    $savedMb = [math]::Round($deduplicatedBytes / 1MB, 1)
    Write-Host "Merged MCP server into ${AppPayloadDirectory}: added $addedFiles files, deduplicated $deduplicatedFiles files ($savedMb MB saved)."
}

$mcpStagingDirectory = Join-Path $OutputRoot ".mcp-publish-$Version"
New-Item -ItemType Directory -Path $mcpStagingDirectory -Force | Out-Null
$mcpPublishArguments = @(
    'publish', $mcpProjectPath,
    '-c', 'Release',
    '-f', 'net10.0-windows10.0.19041.0',
    '-p:Platform=x64',
    '-r', 'win-x64',
    '--self-contained', 'true',
    "-p:Version=$Version",
    "-p:LibzoraProductionAccounts=$productionAccounts",
    '-o', $mcpStagingDirectory
)

try {
    Push-Location $repositoryRoot
    try {
        & dotnet @mcpPublishArguments
        if ($LASTEXITCODE -ne 0) {
            throw "MCP server publish failed with exit code $LASTEXITCODE"
        }
    }
    finally {
        Pop-Location
    }

    Merge-McpPayload -AppPayloadDirectory $publishDirectory -McpPublishDirectory $mcpStagingDirectory
}
finally {
    if (Test-Path -LiteralPath $mcpStagingDirectory) {
        Remove-Item -LiteralPath $mcpStagingDirectory -Recurse -Force
    }
}

$mcpApplicationPath = Join-Path $publishDirectory 'Libzora.McpServer.exe'
if (-not (Test-Path -LiteralPath $mcpApplicationPath -PathType Leaf)) {
    throw "Published output does not contain Libzora.McpServer.exe: $mcpApplicationPath"
}

$converterStage = Join-Path $OutputRoot ('.calibre-publish-' + [Guid]::NewGuid().ToString('N'))
New-Item -ItemType Directory -Path $converterStage -ErrorAction Stop | Out-Null
try {
    & python -I (Join-Path $PSScriptRoot 'bundle-calibre-converter.py') `
        --rid win-x64 --output $converterStage
    if ($LASTEXITCODE -ne 0) { throw 'Calibre converter packaging failed.' }
    & python -I (Join-Path $PSScriptRoot 'split-calibre-components.py') `
        --rid win-x64 --version $Version --bundle $converterStage `
        --payload $publishDirectory --output-root $OutputRoot
    if ($LASTEXITCODE -ne 0) { throw 'Calibre component separation failed.' }
}
finally {
    if (Test-Path -LiteralPath $converterStage) {
        Remove-Item -LiteralPath $converterStage -Recurse -Force
    }
}

$portableArchive = Join-Path $OutputRoot "Libzora-$Version-win-x64-portable.zip"
Compress-Archive -Path (Join-Path $publishDirectory '*') -DestinationPath $portableArchive -CompressionLevel Optimal

# Check both the finished portable ZIP and the exact source tree passed to Inno Setup.
foreach ($manifestSource in @($portableArchive, (Join-Path $publishDirectory 'CalibreConverter\manifest.json'))) {
    & python -I (Join-Path $PSScriptRoot 'split-calibre-components.py') `
        --rid win-x64 --version $Version --output-root $OutputRoot --verify-manifest $manifestSource
    if ($LASTEXITCODE -ne 0) { throw 'Packaged Calibre component verification failed.' }
}

if (-not $SkipInstaller) {
    $compiler = Get-Command 'ISCC.exe' -ErrorAction SilentlyContinue
    if ($null -eq $compiler) {
        $knownCompilerPaths = @(
            @(
                (Join-Path $env:LOCALAPPDATA 'Programs\Inno Setup 6\ISCC.exe'),
                (Join-Path ${env:ProgramFiles(x86)} 'Inno Setup 6\ISCC.exe'),
                (Join-Path $env:ProgramFiles 'Inno Setup 6\ISCC.exe')
            ) | Where-Object { -not [string]::IsNullOrWhiteSpace($_) -and (Test-Path -LiteralPath $_ -PathType Leaf) }
        )
        if ($knownCompilerPaths.Count -eq 0) {
            throw 'ISCC.exe was not found. Install Inno Setup 6 or use -SkipInstaller.'
        }
        $compilerPath = $knownCompilerPaths[0]
    }
    else {
        $compilerPath = $compiler.Source
    }

    $installerScript = Join-Path $repositoryRoot 'installer\Libzora.iss'
    $numericVersion = (($Version -split '-', 2)[0]) + '.0'
    & $compilerPath "/DMyAppVersion=$Version" "/DMyNumericVersion=$numericVersion" "/DSourceDir=$publishDirectory" "/DOutputDir=$OutputRoot" $installerScript
    if ($LASTEXITCODE -ne 0) {
        throw "Inno Setup failed with exit code $LASTEXITCODE"
    }
}

$releaseFiles = Get-ChildItem -LiteralPath $OutputRoot -File |
    Where-Object { $_.Extension -in '.exe', '.zip' } |
    Sort-Object Name

if (-not $SkipInstaller -and -not ($releaseFiles.Name -contains "Libzora-$Version-win-x64-setup.exe")) {
    throw 'The installer was not generated.'
}

$checksumPath = Join-Path $OutputRoot 'SHA256SUMS.txt'
$checksums = foreach ($file in $releaseFiles) {
    $hash = (Get-FileHash -LiteralPath $file.FullName -Algorithm SHA256).Hash.ToLowerInvariant()
    "$hash *$($file.Name)"
}
[System.IO.File]::WriteAllLines($checksumPath, $checksums, [System.Text.UTF8Encoding]::new($false))

Write-Host "Release artifacts created at $OutputRoot"
Get-ChildItem -LiteralPath $OutputRoot -File | Select-Object Name, Length
