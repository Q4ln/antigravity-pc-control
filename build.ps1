$ErrorActionPreference = "Stop"

$pluginRoot = Split-Path -Parent $MyInvocation.MyCommand.Path
$srcDir = Join-Path $pluginRoot "src"
$srcFiles = @(Get-ChildItem -Path $srcDir -Filter "*.cs" | Sort-Object Name | ForEach-Object { $_.FullName })
if ($srcFiles.Count -eq 0) {
    throw "No C# source files found in $srcDir"
}

$binDir = Join-Path $pluginRoot "bin"
$outExe = Join-Path $binDir "pc-control-mcp.exe"
$tmpExe = Join-Path $binDir "pc-control-mcp.tmp.exe"
$fxDir = Join-Path $env:SystemRoot "Microsoft.NET\Framework64\v4.0.30319"
$csc = Join-Path $fxDir "csc.exe"
$wpfDir = Join-Path $fxDir "WPF"
$winmdDir = Join-Path $env:SystemRoot "System32\WinMetadata"

if (-not (Test-Path $csc)) {
    throw "Built-in .NET Framework 64-bit compiler not found at $csc"
}

$winmdNames = @(
    "Windows.Foundation.winmd",
    "Windows.Globalization.winmd",
    "Windows.Graphics.winmd",
    "Windows.Media.winmd",
    "Windows.Storage.winmd"
)
$winmdRefs = @()
foreach ($name in $winmdNames) {
    $winmdPath = Join-Path $winmdDir $name
    if (-not (Test-Path $winmdPath)) {
        throw "Required Windows metadata file not found at $winmdPath (Windows 10/11 required for native OCR)."
    }
    $winmdRefs += ("/r:" + $winmdPath)
}

if (-not (Test-Path $binDir)) {
    New-Item -ItemType Directory -Path $binDir | Out-Null
}

if (Test-Path $tmpExe) {
    Remove-Item $tmpExe -Force
}

$cscArgs = @(
    "/nologo",
    "/target:exe",
    "/platform:x64",
    "/optimize+",
    "/out:$tmpExe",
    "/r:System.dll",
    "/r:System.Core.dll",
    "/r:System.Drawing.dll",
    "/r:System.Windows.Forms.dll",
    "/r:System.Web.Extensions.dll",
    "/r:System.Runtime.dll",
    "/r:System.Runtime.WindowsRuntime.dll",
    ("/r:" + (Join-Path $wpfDir "WindowsBase.dll")),
    ("/r:" + (Join-Path $wpfDir "UIAutomationClient.dll")),
    ("/r:" + (Join-Path $wpfDir "UIAutomationTypes.dll"))
) + $winmdRefs + $srcFiles

& $csc @cscArgs

if ($LASTEXITCODE -ne 0) {
    throw "Compilation failed with exit code $LASTEXITCODE"
}

& $tmpExe --self-test | Out-Null
if ($LASTEXITCODE -ne 0) {
    throw "Self-test failed with exit code $LASTEXITCODE"
}

Get-ChildItem -Path $binDir -Filter "pc-control-mcp.old*.exe" -ErrorAction SilentlyContinue | Remove-Item -Force -ErrorAction SilentlyContinue

if (Test-Path $outExe) {
    try {
        Remove-Item $outExe -Force -ErrorAction Stop
    } catch {
        # Live MCP host currently holds the binary open; Windows allows renaming a running exe.
        $backupName = "pc-control-mcp.old." + [DateTimeOffset]::UtcNow.ToUnixTimeSeconds() + ".exe"
        Rename-Item -Path $outExe -NewName $backupName -Force
        Write-Output "Existing binary was in use and renamed to $backupName (restart/toggle the plugin to load the new build)."
    }
}

Move-Item -Path $tmpExe -Destination $outExe -Force
Write-Output "Built and verified $outExe successfully."
