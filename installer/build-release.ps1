$ErrorActionPreference = "Stop"

$installerDir = Split-Path -Parent $MyInvocation.MyCommand.Path
$repoRoot = Split-Path -Parent $installerDir
$distDir = Join-Path $repoRoot "dist"
$srcFile = Join-Path $installerDir "PcControlInstaller.cs"
$fxDir = Join-Path $env:SystemRoot "Microsoft.NET\Framework64\v4.0.30319"
$csc = Join-Path $fxDir "csc.exe"

if (-not (Test-Path $csc)) {
    throw "Built-in .NET Framework 64-bit compiler not found at $csc"
}

$manifestPath = Join-Path $repoRoot "plugin.json"
if (-not (Test-Path $manifestPath)) {
    throw "Plugin manifest not found at $manifestPath"
}

$manifest = Get-Content $manifestPath -Raw | ConvertFrom-Json
$version = $manifest.version
if ([string]::IsNullOrWhiteSpace($version)) {
    throw "plugin.json is missing a valid version field."
}

$binExe = Join-Path $repoRoot "bin\pc-control-mcp.exe"
if (-not (Test-Path $binExe)) {
    throw "Compiled MCP server binary not found at $binExe. Run build.ps1 first."
}

if (-not (Test-Path $distDir)) {
    New-Item -ItemType Directory -Path $distDir -Force | Out-Null
}

$outZip = Join-Path $distDir ("pc-control-v{0}.zip" -f $version)
$outZipSha = $outZip + ".sha256"
$outExe = Join-Path $distDir ("pc-control-v{0}-installer.exe" -f $version)
$outExeSha = $outExe + ".sha256"

$tempRoot = Join-Path $env:TEMP ("pc-control-release-build-" + [Guid]::NewGuid().ToString("N"))
$payloadStage = Join-Path $tempRoot "payload"
$zipStage = Join-Path $tempRoot "zip-root"
$zipPluginStage = Join-Path $zipStage "pc-control"
$payloadZip = Join-Path $tempRoot "pc-control-payload.zip"

try {
    New-Item -ItemType Directory -Path $payloadStage -Force | Out-Null
    New-Item -ItemType Directory -Path $zipStage -Force | Out-Null

    # Stage clean plugin files from repo root (excluding .git, dist, installer, .gitignore, *.old*.exe, *.tmp.exe)
    $rootFiles = @("plugin.json", "mcp_config.json", "README.md", "build.ps1")
    foreach ($rf in $rootFiles) {
        $src = Join-Path $repoRoot $rf
        if (-not (Test-Path $src)) {
            throw "Required plugin file missing: $src"
        }
        Copy-Item -Path $src -Destination (Join-Path $payloadStage $rf) -Force
    }

    $rootDirs = @("agents", "assets", "bin", "skills", "src")
    foreach ($rd in $rootDirs) {
        $srcSub = Join-Path $repoRoot $rd
        if (-not (Test-Path $srcSub)) {
            throw "Required plugin directory missing: $srcSub"
        }
        $srcSubFull = (Get-Item $srcSub).FullName.TrimEnd('\') + '\'
        Get-ChildItem -Path $srcSub -Recurse -File | ForEach-Object {
            if ($_.Name -like "*.old*.exe" -or $_.Name -like "*.tmp.exe") {
                return
            }
            $rel = $_.FullName.Substring($srcSubFull.Length)
            $dst = Join-Path (Join-Path $payloadStage $rd) $rel
            $dstParent = Split-Path -Parent $dst
            if (-not (Test-Path $dstParent)) {
                New-Item -ItemType Directory -Path $dstParent -Force | Out-Null
            }
            Copy-Item -Path $_.FullName -Destination $dst -Force
        }
    }

    Add-Type -AssemblyName System.IO.Compression.FileSystem

    # 1. Build distributable ZIP (install.bat, install.ps1, INSTALL.txt, pc-control\...)
    foreach ($instFile in @("install.bat", "install.ps1", "INSTALL.txt")) {
        $srcInst = Join-Path $installerDir $instFile
        if (-not (Test-Path $srcInst)) {
            throw "Required installer helper missing: $srcInst"
        }
        Copy-Item -Path $srcInst -Destination (Join-Path $zipStage $instFile) -Force
    }
    Copy-Item -Path $payloadStage -Destination $zipPluginStage -Recurse -Force

    if (Test-Path $outZip) { Remove-Item -Path $outZip -Force }
    [System.IO.Compression.ZipFile]::CreateFromDirectory($zipStage, $outZip, [System.IO.Compression.CompressionLevel]::Optimal, $false)

    $zipHash = (Get-FileHash -Path $outZip -Algorithm SHA256).Hash.ToLowerInvariant()
    "$zipHash  $(Split-Path -Leaf $outZip)" | Set-Content -Path $outZipSha -Encoding Ascii

    # 2. Build embedded payload zip + single-file installer EXE
    [System.IO.Compression.ZipFile]::CreateFromDirectory($payloadStage, $payloadZip, [System.IO.Compression.CompressionLevel]::Optimal, $false)

    if (Test-Path $outExe) { Remove-Item -Path $outExe -Force }
    & $csc `
        /nologo `
        /target:exe `
        /platform:x64 `
        /optimize+ `
        /out:$outExe `
        /r:System.dll `
        /r:System.Core.dll `
        /r:System.IO.Compression.dll `
        /r:System.IO.Compression.FileSystem.dll `
        /r:System.Web.Extensions.dll `
        ("/resource:" + $payloadZip + ",pc-control-payload.zip") `
        $srcFile

    if ($LASTEXITCODE -ne 0) {
        throw "Installer compilation failed with exit code $LASTEXITCODE"
    }

    $exeHash = (Get-FileHash -Path $outExe -Algorithm SHA256).Hash.ToLowerInvariant()
    "$exeHash  $(Split-Path -Leaf $outExe)" | Set-Content -Path $outExeSha -Encoding Ascii

    $zipInfo = Get-Item $outZip
    $exeInfo = Get-Item $outExe
    Write-Output ("BUILT_ZIP: {0} ({1:N0} bytes)" -f $zipInfo.FullName, $zipInfo.Length)
    Write-Output ("ZIP_SHA256: {0}" -f $zipHash)
    Write-Output ("BUILT_INSTALLER: {0} ({1:N0} bytes)" -f $exeInfo.FullName, $exeInfo.Length)
    Write-Output ("INSTALLER_SHA256: {0}" -f $exeHash)
} finally {
    if (Test-Path $tempRoot) {
        Remove-Item -Path $tempRoot -Recurse -Force -ErrorAction SilentlyContinue
    }
}
