param(
    [switch]$Rebuild,
    [switch]$Uninstall,
    [string]$TargetDir = ""
)

$ErrorActionPreference = "Stop"

if (-not $TargetDir) {
    $TargetDir = Join-Path $env:USERPROFILE ".gemini\config\plugins\pc-control"
}

Write-Host "=== PC Control Plugin Installer for Antigravity ===" -ForegroundColor Cyan

if (-not [Environment]::Is64BitOperatingSystem) {
    throw "This plugin requires 64-bit Windows."
}

if ($Uninstall) {
    if (-not (Test-Path $TargetDir)) {
        Write-Host "Plugin is not installed at: $TargetDir" -ForegroundColor Yellow
        exit 0
    }
    try {
        Remove-Item -Path $TargetDir -Recurse -Force -ErrorAction Stop
        Write-Host "Uninstalled PC Control plugin from: $TargetDir" -ForegroundColor Green
    } catch {
        Write-Host "Could not remove all files (pc-control-mcp.exe may currently be running in Antigravity)." -ForegroundColor Yellow
        Write-Host "Disable or uninstall 'PC Control' from Antigravity Customizations, then re-run this command." -ForegroundColor Yellow
        throw
    }
    exit 0
}

$scriptRoot = Split-Path -Parent $MyInvocation.MyCommand.Path
$sourceDir = Join-Path $scriptRoot "pc-control"
if (-not (Test-Path (Join-Path $sourceDir "plugin.json"))) {
    # Fallback when install.ps1 is inside the plugin root or repo installer\ folder
    $parentOfScript = Split-Path -Parent $scriptRoot
    if (Test-Path (Join-Path $scriptRoot "plugin.json")) {
        $sourceDir = $scriptRoot
    } elseif ($parentOfScript -and (Test-Path (Join-Path $parentOfScript "plugin.json"))) {
        $sourceDir = $parentOfScript
    } else {
        throw "Could not locate plugin.json under '$sourceDir'."
    }
}

$manifest = Get-Content (Join-Path $sourceDir "plugin.json") -Raw | ConvertFrom-Json
Write-Host ("Installing {0} v{1} -> {2}" -f $manifest.displayName, $manifest.version, $TargetDir)

$parentDir = Split-Path -Parent $TargetDir
if (-not (Test-Path $parentDir)) {
    New-Item -ItemType Directory -Path $parentDir -Force | Out-Null
}
if (-not (Test-Path $TargetDir)) {
    New-Item -ItemType Directory -Path $TargetDir -Force | Out-Null
}

# Copy static plugin files and subdirectories
$itemsToCopy = @("plugin.json", "mcp_config.json", "README.md", "build.ps1", "agents", "assets", "skills", "src")
foreach ($item in $itemsToCopy) {
    $srcPath = Join-Path $sourceDir $item
    if (Test-Path $srcPath) {
        $dstPath = Join-Path $TargetDir $item
        if (Test-Path $dstPath) {
            Remove-Item -Path $dstPath -Recurse -Force
        }
        Copy-Item -Path $srcPath -Destination $dstPath -Recurse -Force
    }
}

# Unblock copied files in case the zip was downloaded from the internet (Mark of the Web)
Get-ChildItem -Path $TargetDir -Recurse -File -ErrorAction SilentlyContinue | ForEach-Object {
    try { Unblock-File -Path $_.FullName -ErrorAction SilentlyContinue } catch {}
}

$targetBinDir = Join-Path $TargetDir "bin"
$targetExe = Join-Path $targetBinDir "pc-control-mcp.exe"
$sourceExe = Join-Path $sourceDir "bin\pc-control-mcp.exe"
$needsUpgradeRestart = $false

if ($Rebuild -or (-not (Test-Path $sourceExe))) {
    Write-Host "Building native MCP server from source (src\PcControlMcp.cs + src\OcrEngine.cs + src\SafetyOverlay.cs)..." -ForegroundColor Cyan
    & powershell.exe -NoProfile -ExecutionPolicy Bypass -File (Join-Path $TargetDir "build.ps1")
    if ($LASTEXITCODE -ne 0) {
        throw "Build failed with exit code $LASTEXITCODE."
    }
} else {
    if (-not (Test-Path $targetBinDir)) {
        New-Item -ItemType Directory -Path $targetBinDir -Force | Out-Null
    }
    Get-ChildItem -Path $targetBinDir -Filter "pc-control-mcp.old*.exe" -ErrorAction SilentlyContinue | Remove-Item -Force -ErrorAction SilentlyContinue

    if (Test-Path $targetExe) {
        try {
            Remove-Item -Path $targetExe -Force -ErrorAction Stop
        } catch {
            $backupName = "pc-control-mcp.old." + [DateTimeOffset]::UtcNow.ToUnixTimeSeconds() + ".exe"
            Rename-Item -Path $targetExe -NewName $backupName -Force
            $needsUpgradeRestart = $true
            Write-Host "Existing MCP server was running and was rotated to $backupName." -ForegroundColor Yellow
        }
    }

    Copy-Item -Path $sourceExe -Destination $targetExe -Force
    try { Unblock-File -Path $targetExe -ErrorAction SilentlyContinue } catch {}
}

# Verify installed binary via self-test
Write-Host "Verifying installed MCP server..." -ForegroundColor Cyan
$selfTestRaw = & $targetExe --self-test
if ($LASTEXITCODE -ne 0) {
    throw "Installed binary failed --self-test (exit code $LASTEXITCODE)."
}
$selfTest = $selfTestRaw | ConvertFrom-Json
if (-not $selfTest.is_64bit) {
    throw "Installed binary is not running as 64-bit."
}

Write-Host ""
Write-Host ("SUCCESS! {0} v{1} is installed." -f $manifest.displayName, $manifest.version) -ForegroundColor Green
Write-Host ("Location: {0}" -f $TargetDir)
Write-Host ("Detected monitors: {0} ({1}x{2} virtual desktop)" -f $selfTest.monitors.Count, $selfTest.virtual_screen.width, $selfTest.virtual_screen.height)
Write-Host ""
if ($needsUpgradeRestart) {
    Write-Host "Note: Because an older version was already running, toggle 'PC Control' off/on in Antigravity Customizations (or restart MCP servers) to load v$($manifest.version)." -ForegroundColor Yellow
} else {
    Write-Host "Antigravity will discover the plugin automatically (no restart required)." -ForegroundColor Cyan
    Write-Host "Try asking Antigravity: 'List my open windows and take a screenshot of the active window'"
}
