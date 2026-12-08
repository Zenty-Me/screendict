<#
    ScreenDict build script: no NuGet, no MSBuild, plain Roslyn csc + .NET Framework 4.x + Windows SDK winmd.
    Usage: powershell -NoProfile -ExecutionPolicy Bypass -File .\build.ps1 -Target App
#>
[CmdletBinding()]
param(
    [ValidateSet("Contracts", "Core", "Net", "Ocr", "Capture", "Selection", "Popup", "Bench", "App")]
    [string]$Target = "App",
    [string]$OutDir = (Join-Path $env:TEMP 'screendict-build'),
    [string]$Version = '',
    [switch]$DebugBuild
)

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'

$repoRoot = (Resolve-Path -LiteralPath $PSScriptRoot).Path.TrimEnd('\')

function Fail([string]$message) {
    Write-Host "ERROR: $message" -ForegroundColor Red
    exit 1
}

# --- guard: never build inside the repo -------------------------------------
$outFull = $OutDir
if (-not [System.IO.Path]::IsPathRooted($outFull)) { $outFull = Join-Path $repoRoot $outFull }
$outFull = [System.IO.Path]::GetFullPath($outFull).TrimEnd('\')
if ($outFull.Equals($repoRoot, [StringComparison]::OrdinalIgnoreCase) -or
    $outFull.StartsWith($repoRoot + '\', [StringComparison]::OrdinalIgnoreCase)) {
    Fail "OutDir '$outFull' is inside the repo ('$repoRoot'); build output must live outside the repo."
}

# --- toolchain detection ----------------------------------------------------
$csc = $null
$vswhere = Join-Path ${env:ProgramFiles(x86)} 'Microsoft Visual Studio\Installer\vswhere.exe'
if (Test-Path -LiteralPath $vswhere) {
    $vsPath = & $vswhere -latest -products * -requires Microsoft.Component.MSBuild -property installationPath 2>$null |
        Select-Object -First 1
    if ($vsPath) {
        $candidate = Join-Path $vsPath.Trim() 'MSBuild\Current\Bin\Roslyn\csc.exe'
        if (Test-Path -LiteralPath $candidate) { $csc = $candidate }
    }
}
if (-not $csc) {
    $fallback = 'D:\VisualStudio\MSBuild\Current\Bin\Roslyn\csc.exe'
    if (Test-Path -LiteralPath $fallback) { $csc = $fallback }
}
if (-not $csc) { Fail 'Roslyn csc.exe not found (checked vswhere output and D:\VisualStudio\MSBuild\Current\Bin\Roslyn\csc.exe).' }

$winmd = $null
$unionRoot = Join-Path ${env:ProgramFiles(x86)} 'Windows Kits\10\UnionMetadata'
if (Test-Path -LiteralPath $unionRoot) {
    $versionDirs = Get-ChildItem -LiteralPath $unionRoot -Directory |
        Where-Object { Test-Path -LiteralPath (Join-Path $_.FullName 'Windows.winmd') } |
        Sort-Object -Property @{ Expression = { try { [version]$_.Name } catch { [version]'0.0' } } } -Descending
    if ($versionDirs) { $winmd = Join-Path $versionDirs[0].FullName 'Windows.winmd' }
}
if (-not $winmd) { Fail "Windows.winmd not found under '$unionRoot'." }

$fxDir = 'C:\Windows\Microsoft.NET\Framework64\v4.0.30319'
if (-not (Test-Path -LiteralPath $fxDir)) { Fail "64-bit .NET Framework directory not found: $fxDir" }

$references = @(
    $winmd,
    (Join-Path $fxDir 'System.Runtime.dll'),
    (Join-Path $fxDir 'System.Runtime.WindowsRuntime.dll'),
    (Join-Path $fxDir 'System.Runtime.InteropServices.WindowsRuntime.dll'),
    (Join-Path $fxDir 'System.Net.Http.dll'),
    (Join-Path $fxDir 'System.Web.Extensions.dll'),
    (Join-Path $fxDir 'System.Windows.Forms.dll'),
    (Join-Path $fxDir 'System.Drawing.dll'),
    (Join-Path $fxDir 'System.Core.dll'),
    (Join-Path $fxDir 'System.dll')
)
foreach ($ref in $references) {
    if (-not (Test-Path -LiteralPath $ref)) { Fail "Missing reference assembly: $ref" }
}

# --- WPF: only the two targets that host WPF content -------------------------
if ($Target -eq 'App' -or $Target -eq 'Popup') {
    $wpfReferences = @(
        (Join-Path $fxDir 'WPF\PresentationCore.dll'),
        (Join-Path $fxDir 'WPF\PresentationFramework.dll'),
        (Join-Path $fxDir 'WPF\WindowsBase.dll'),
        (Join-Path $fxDir 'WPF\WindowsFormsIntegration.dll'),
        (Join-Path $fxDir 'System.Xaml.dll')
    )
    foreach ($ref in $wpfReferences) {
        if (-not (Test-Path -LiteralPath $ref)) { Fail "Missing WPF reference assembly: $ref" }
    }
    $references += $wpfReferences
}

# --- target definition: roots (recursive *.cs), explicit files, kind ---------
$roots = @()
$explicit = @()
switch ($Target) {
    'Contracts' { $explicit = @('src\Core\Contracts.cs');  $asmKind = 'library'; $asmName = 'ScreenDict.Contracts.dll'; $manifest = $false }
    'Core'      { $roots = @('src\Core');                   $asmKind = 'library'; $asmName = 'ScreenDict.Core.dll';      $manifest = $false }
    'Net'       { $roots = @('src\Net');   $explicit = @('src\Core\Contracts.cs', 'src\Core\UpdatePolicy.cs'); $asmKind = 'library'; $asmName = 'ScreenDict.Net.dll';   $manifest = $false }
    'Ocr'       { $roots = @('src\Ocr');   $explicit = @('src\Core\Contracts.cs'); $asmKind = 'library'; $asmName = 'ScreenDict.Ocr.dll';   $manifest = $false }
    'Capture'   { $roots = @('src\Capture'); $explicit = @('src\Core\Contracts.cs'); $asmKind = 'library'; $asmName = 'ScreenDict.Capture.dll'; $manifest = $false }
    'Selection' { $roots = @('src\UI\Selection'); $explicit = @('src\Core\Contracts.cs'); $asmKind = 'library'; $asmName = 'ScreenDict.Selection.dll'; $manifest = $false }
    'Popup'     { $roots = @('src\UI\Popup'); $explicit = @('src\Core\Contracts.cs', 'src\Core\TextRules.cs', 'src\Core\ToolbarSampling.cs'); $asmKind = 'library'; $asmName = 'ScreenDict.Popup.dll'; $manifest = $false }
    'Bench'     { $roots = @('src\Core', 'src\Capture', 'src\Ocr', 'src\Net', 'tools\Bench'); $asmKind = 'exe'; $asmName = 'Bench.exe'; $manifest = $true }
    'App'       { $roots = @('src\Core', 'src\Capture', 'src\Ocr', 'src\Net', 'src\UI', 'src\App'); $asmKind = 'winexe'; $asmName = 'ScreenDict.exe'; $manifest = $true }
    default     { Fail "Unhandled target '$Target'." }
}

$sources = New-Object System.Collections.Generic.HashSet[string]([StringComparer]::OrdinalIgnoreCase)
foreach ($rel in $roots) {
    $dir = Join-Path $repoRoot $rel
    if (-not (Test-Path -LiteralPath $dir)) { continue }
    Get-ChildItem -LiteralPath $dir -Filter *.cs -File -Recurse | ForEach-Object { [void]$sources.Add($_.FullName) }
}
foreach ($rel in $explicit) {
    $file = Join-Path $repoRoot $rel
    if (-not (Test-Path -LiteralPath $file)) { Fail "Missing source file: $file" }
    [void]$sources.Add($file)
}
if ($sources.Count -eq 0) { Fail "No source files found for target '$Target'." }
$sourceFiles = @($sources | Sort-Object)

if (-not (Test-Path -LiteralPath $outFull)) { [void](New-Item -ItemType Directory -Path $outFull -Force) }
$outFile = Join-Path $outFull $asmName

# --- argument assembly ------------------------------------------------------
$rspPath = Join-Path $env:TEMP ("screendict-{0}.rsp" -f [Guid]::NewGuid().ToString('N'))
$pdbPath = Join-Path $env:TEMP ("screendict-{0}.pdb" -f [Guid]::NewGuid().ToString('N'))
$asmInfoPath = $null

if ($Target -eq 'App' -or $Target -eq 'Bench') {
    $verText = $Version
    if ([string]::IsNullOrWhiteSpace($verText)) {
        $verFile = Join-Path $repoRoot 'VERSION'
        if (Test-Path -LiteralPath $verFile) {
            $verText = (Get-Content -LiteralPath $verFile -Raw).Trim()
        }
        else {
            $verText = '0.0.0'
        }
    }
    $verText = $verText.Trim().TrimStart('v', 'V')
    if ($verText -notmatch '^\d+\.\d+\.\d+(\.\d+)?$') {
        Fail "Invalid version '$verText'; expected major.minor.patch[.revision]."
    }
    $ver4 = if ($verText.Split('.').Count -eq 3) { "$verText.0" } else { $verText }
    $asmInfoPath = Join-Path $env:TEMP ("screendict-ver-{0}.cs" -f [Guid]::NewGuid().ToString('N'))
    $asmInfo = @"
using System.Reflection;
[assembly: AssemblyVersion("$ver4")]
[assembly: AssemblyFileVersion("$ver4")]
[assembly: AssemblyInformationalVersion("$verText")]
"@
    [System.IO.File]::WriteAllText($asmInfoPath, $asmInfo + "`r`n", (New-Object System.Text.UTF8Encoding($false)))
}

$lines = New-Object System.Collections.Generic.List[string]
$lines.Add('-nologo')
$lines.Add('-utf8output')
$lines.Add('-langversion:7.3')
$lines.Add('-platform:x64')
$lines.Add("-target:$asmKind")
$lines.Add(('"-out:{0}"' -f $outFile))
if ($manifest) { $lines.Add(('"-win32manifest:{0}"' -f (Join-Path $repoRoot 'app.manifest'))) }
if ($Target -eq 'App') {
    $iconPath = Join-Path $repoRoot 'assets\screendict.ico'
    if (Test-Path -LiteralPath $iconPath) { $lines.Add(('"-win32icon:{0}"' -f $iconPath)) }
}
if ($DebugBuild) {
    $lines.Add('-debug:portable')
    $lines.Add(('"-pdb:{0}"' -f $pdbPath))
}
else {
    $lines.Add('-optimize+')
}
foreach ($ref in $references) { $lines.Add(('"-reference:{0}"' -f $ref)) }
foreach ($src in $sourceFiles) { $lines.Add(('"{0}"' -f $src)) }
if ($asmInfoPath) { $lines.Add(('"{0}"' -f $asmInfoPath)) }

try {
    [System.IO.File]::WriteAllText($rspPath, ($lines -join "`r`n") + "`r`n", (New-Object System.Text.UTF8Encoding($false)))

    Write-Host ("Building {0} -> {1}" -f $Target, $outFile)
    & $csc "@$rspPath"
    if ($LASTEXITCODE -ne 0) { exit $LASTEXITCODE }
}
finally {
    Remove-Item -LiteralPath $rspPath -Force -ErrorAction SilentlyContinue
    Remove-Item -LiteralPath $pdbPath -Force -ErrorAction SilentlyContinue
    if ($asmInfoPath) { Remove-Item -LiteralPath $asmInfoPath -Force -ErrorAction SilentlyContinue }
}

$info = Get-Item -LiteralPath $outFile
Write-Host ("OK {0} ({1:N0} bytes)" -f $info.FullName, $info.Length) -ForegroundColor Green
exit 0