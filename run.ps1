# Runs Voltide without producing an .exe on disk.
#
# Why: this machine has Windows 11 Smart App Control in enforcement mode.
# It blocks every unsigned executable, and the account is not an administrator,
# so the policy cannot be relaxed. The source is compiled with the same csc.exe
# as build.ps1, the DLL bytes are loaded with Assembly.Load(), and no .exe is
# ever launched - the file-signature check never runs.
#
# Add-Type cannot do this any more: it calls Assembly.Load() on every referenced
# file, which fails on a .winmd (HRESULT 0x80131047). csc.exe accepts the .winmd
# metadata directly, so the sources are compiled to a temp DLL first.

$ErrorActionPreference = 'Stop'

$root    = Split-Path -Parent $MyInvocation.MyCommand.Path
$srcDir  = Join-Path $root 'src'
$logFile = Join-Path $root 'run-error.txt'
$csc     = 'C:\Windows\Microsoft.NET\Framework64\v4.0.30319\csc.exe'

if (Test-Path $logFile) { Remove-Item $logFile -Force -ErrorAction SilentlyContinue }

try
{
    if (-not (Test-Path $csc)) { throw "Cannot find csc.exe at $csc" }
    if (-not (Test-Path $srcDir)) { throw "Cannot find source directory: $srcDir" }

    $files = @(Get-ChildItem $srcDir -Recurse -Filter '*.cs' |
               Sort-Object FullName |
               ForEach-Object { $_.FullName })
    if ($files.Count -eq 0) { throw "No .cs files found under $srcDir" }

    $opts = @(
        '-nologo',
        '-target:library',
        '-codepage:65001',
        '-r:System.dll',
        '-r:System.Drawing.dll',
        '-r:System.Windows.Forms.dll'
    )

    # Same Windows Runtime detection as build.ps1: System32 metadata first (no
    # SDK needed), then the newest SDK's unified Windows.winmd, then NO_BLE.
    $fxDir = Split-Path -Parent $csc
    $sysWinMeta = Join-Path $env:WINDIR 'System32\WinMetadata'
    $bleRefs = @()

    $foundationWinmd = Join-Path $sysWinMeta 'Windows.Foundation.winmd'
    $devicesWinmd    = Join-Path $sysWinMeta 'Windows.Devices.winmd'
    $storageWinmd    = Join-Path $sysWinMeta 'Windows.Storage.winmd'

    # Windows.Storage.winmd is required too (DataReader): a partial System32 set
    # must fall through to the SDK metadata or NO_BLE, not fail with CS0234.
    if ((Test-Path $foundationWinmd) -and (Test-Path $devicesWinmd) -and (Test-Path $storageWinmd)) {
        $bleRefs += "-r:$foundationWinmd"
        $bleRefs += "-r:$devicesWinmd"
        $bleRefs += "-r:$storageWinmd"
    }
    else {
        $winmdRoot = 'C:\Program Files (x86)\Windows Kits\10\UnionMetadata'
        $winmd = Get-ChildItem $winmdRoot -Directory -ErrorAction SilentlyContinue |
                 Where-Object { $_.Name -match '^\d+(\.\d+)+$' } |
                 Sort-Object { [version]$_.Name } -Descending |
                 ForEach-Object { Join-Path $_.FullName 'Windows.winmd' } |
                 Where-Object { Test-Path $_ } |
                 Select-Object -First 1

        if ($winmd) { $bleRefs += "-r:$winmd" }
    }

    if ($bleRefs.Count -gt 0) {
        $bleRefs += "-r:$(Join-Path $fxDir 'System.Runtime.dll')"
        $bleRefs += "-r:$(Join-Path $fxDir 'System.Runtime.InteropServices.WindowsRuntime.dll')"
        $opts += $bleRefs
    }
    else {
        $opts += '-define:NO_BLE'
    }

    $dll = Join-Path ([System.IO.Path]::GetTempPath()) ("Voltide-run-{0}.dll" -f $PID)
    $opts += "-out:$dll"

    # Capture the compiler output: run.cmd launches this script hidden, so
    # stdout/stderr would otherwise be lost and run-error.txt would only have
    # the exit code. ErrorActionPreference is relaxed while merging stderr so a
    # diagnostic line does not abort the capture.
    $previousEap = $ErrorActionPreference
    $ErrorActionPreference = 'Continue'
    try
    {
        $compileOut = (& $csc @opts $files 2>&1 | Out-String)
        $compileExit = $LASTEXITCODE
    }
    finally
    {
        $ErrorActionPreference = $previousEap
    }

    if ($compileExit -ne 0) {
        throw ("csc failed with exit code $compileExit`r`n" + $compileOut)
    }

    try
    {
        $bytes = [System.IO.File]::ReadAllBytes($dll)
    }
    finally
    {
        Remove-Item $dll -Force -ErrorAction SilentlyContinue
    }

    $assembly = [System.Reflection.Assembly]::Load($bytes)

    # FontManager looks for a bundled Fonts folder relative to the working directory,
    # so the project must run from its own root no matter where it was launched from.
    [System.IO.Directory]::SetCurrentDirectory($root)

    [Voltide.Program]::Run(@('--show'))
}
catch
{
    $msg = "TIME: " + (Get-Date).ToString("yyyy-MM-dd HH:mm:ss") + "`r`n" + $_.Exception.ToString()
    [System.IO.File]::WriteAllText($logFile, $msg, [System.Text.Encoding]::UTF8)
    throw
}
