$ErrorActionPreference = 'Stop'

$root = Split-Path -Parent $MyInvocation.MyCommand.Path
$csc  = 'C:\Windows\Microsoft.NET\Framework64\v4.0.30319\csc.exe'

if (-not (Test-Path $csc)) {
    throw "Cannot find csc.exe at $csc"
}

$files = Get-ChildItem (Join-Path $root 'src') -Recurse -Filter '*.cs' |
         ForEach-Object { $_.FullName }

if ($files.Count -eq 0) { throw "No .cs files found" }

$opts = @(
    '/codepage:65001',
    '/optimize+',
    '/nologo',
    '/r:System.dll',
    '/r:System.Drawing.dll',
    '/r:System.Windows.Forms.dll'
)

# The Bluetooth provider uses the Windows Runtime projections (BluetoothLEDevice,
# GATT). Those are OS components shipped with Windows 10/11, not NuGet packages:
# the .winmd files are compile-time metadata. A Windows SDK is NOT required - the
# per-feature metadata under System32 is enough.
#
# AsTask()/await are avoided inside the provider, so System.Runtime.WindowsRuntime.dll
# (which needs the unified Windows.winmd metadata) is deliberately NOT referenced.
$fxDir = Split-Path -Parent $csc
$sysWinMeta = Join-Path $env:WINDIR 'System32\WinMetadata'
$bleRefs = @()
$bleState = ''

$foundationWinmd = Join-Path $sysWinMeta 'Windows.Foundation.winmd'
$devicesWinmd    = Join-Path $sysWinMeta 'Windows.Devices.winmd'
$storageWinmd    = Join-Path $sysWinMeta 'Windows.Storage.winmd'

if ((Test-Path $foundationWinmd) -and (Test-Path $devicesWinmd) -and (Test-Path $storageWinmd)) {
    # Per-feature metadata shipped with the OS. DataReader lives in
    # Windows.Storage.Streams, whose metadata is Windows.Storage.winmd.
    # All three are required: a partial set would compile the provider without
    # the Storage reference and fail with CS0234 instead of falling back.
    $bleRefs += "/r:$foundationWinmd"
    $bleRefs += "/r:$devicesWinmd"
    $bleRefs += "/r:$storageWinmd"

    $bleState = 'Bluetooth provider: enabled (System32 WinMetadata)'
}
else {
    # Fallback: the unified metadata from a Windows SDK, newest version wins.
    # Never mix it with the System32 files - both define the same WinRT types,
    # and csc reports duplicate type errors.
    $winmdRoot = 'C:\Program Files (x86)\Windows Kits\10\UnionMetadata'
    $winmd = Get-ChildItem $winmdRoot -Directory -ErrorAction SilentlyContinue |
             Where-Object { $_.Name -match '^\d+(\.\d+)+$' } |
             Sort-Object { [version]$_.Name } -Descending |
             ForEach-Object { Join-Path $_.FullName 'Windows.winmd' } |
             Where-Object { Test-Path $_ } |
             Select-Object -First 1

    if ($winmd) {
        $bleRefs += "/r:$winmd"
        $bleState = 'Bluetooth provider: enabled (Windows SDK UnionMetadata)'
    }
}

if ($bleRefs.Count -gt 0) {
    $bleRefs += "/r:$(Join-Path $fxDir 'System.Runtime.dll')"
    $bleRefs += "/r:$(Join-Path $fxDir 'System.Runtime.InteropServices.WindowsRuntime.dll')"
    $opts += $bleRefs
}
else {
    # No WinRT metadata anywhere: build the rest without the Bluetooth provider.
    $opts += '/define:NO_BLE'
    $bleState = 'Bluetooth provider: disabled (no WinMetadata, NO_BLE)'
}

Write-Host $bleState

$gui  = Join-Path $root 'Voltide.exe'
$test = Join-Path $root 'Voltide-Test.exe'
$ico  = Join-Path $root 'app.ico'

# The icon is generated from the logo geometry by tools\makeicon.ps1; if it is
# missing the build still succeeds, just without a shell icon.
$iconOpt = @()
if (Test-Path $ico) { $iconOpt = @("/win32icon:$ico") }

# Typefaces travel inside the exe, so a single file is enough to distribute.
# Files are staged under ASCII names first: csc's /resource switch mangles
# non-ASCII paths, and one of these is 汉仪旗黑.
$resOpt = @()
$fontDir = Join-Path $root 'Fonts'
if (Test-Path $fontDir) {
    $staging = Join-Path $root 'obj'
    New-Item -ItemType Directory -Path $staging -Force | Out-Null

    $faces = @(
        @{ Source = 'Montserrat-Medium.ttf';   Embed = 'Montserrat-Medium.ttf' },
        @{ Source = 'Montserrat-SemiBold.ttf'; Embed = 'Montserrat-SemiBold.ttf' }
    )

    # The CJK face has a Chinese filename. Spelling it here would break: this script
    # is UTF-8 without BOM and PowerShell 5.1 reads it as ANSI, turning the name into
    # mojibake so Test-Path silently misses the file. Find it by elimination instead.
    $cjk = Get-ChildItem $fontDir -Filter '*.ttf' |
           Where-Object { $_.Name -notlike 'Montserrat*' } |
           Sort-Object Length -Descending |
           Select-Object -First 1

    if ($cjk) { $faces += @{ Source = $cjk.Name; Embed = 'AlibabaPuHuiTi-3-75-SemiBold.ttf' } }

    foreach ($face in $faces) {
        $src = Join-Path $fontDir $face.Source
        if (-not (Test-Path $src)) { continue }

        $staged = Join-Path $staging $face.Embed
        Copy-Item $src $staged -Force
        $resOpt += "/resource:$staged,$($face.Embed)"
    }
}

Write-Host "Compiling GUI ($($files.Count) files)..."

& $csc /target:winexe /out:$gui @opts @iconOpt @resOpt $files
if ($LASTEXITCODE -ne 0) { throw "GUI compile failed" }

Write-Host "Compiling console test build..."

& $csc /target:exe /out:$test @opts @iconOpt @resOpt $files
if ($LASTEXITCODE -ne 0) { throw "Test compile failed" }

Write-Host ""
Write-Host ("GUI  -> {0}  ({1:N0} bytes)" -f $gui,  (Get-Item $gui).Length)
Write-Host ("Test -> {0}  ({1:N0} bytes)" -f $test, (Get-Item $test).Length)
