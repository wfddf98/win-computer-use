param(
    [switch]$InstallGlobal
)

$ErrorActionPreference = 'Stop'
$root = Split-Path -Parent $MyInvocation.MyCommand.Path
$binDir = Join-Path $root 'bin'
$srcDir = Join-Path $root 'src'
New-Item -ItemType Directory -Force -Path $binDir | Out-Null

$fw = 'C:\Windows\Microsoft.NET\Framework64\v4.0.30319'
$csc = Join-Path $fw 'csc.exe'
if (-not (Test-Path $csc)) {
    throw "csc.exe not found at $csc"
}

# 1. Generate official UIA3 COM Interop directly from system UIAutomationCore.dll
$interopDll = Join-Path $binDir 'Interop.UIAutomationClient.dll'
if (-not (Test-Path $interopDll)) {
    Write-Host '[1/3] Generating Interop.UIAutomationClient.dll from UIAutomationCore.dll...'
    Add-Type -TypeDefinition @"
using System;
using System.Reflection;
using System.Runtime.InteropServices;

public class WinPilotTlbGen {
    [DllImport("oleaut32.dll", CharSet = CharSet.Unicode, PreserveSig = false)]
    static extern void LoadTypeLibEx(string strTypeLibName, int regKind, [MarshalAs(UnmanagedType.Interface)] out object pptlib);

    class Sink : ITypeLibImporterNotifySink {
        public void ReportEvent(ImporterEventKind eventKind, int eventCode, string eventMsg) {}
        public Assembly ResolveRef(object typeLib) { return null; }
    }

    public static void Generate(string dllPath, string outDll) {
        object tlb;
        LoadTypeLibEx(dllPath, 2, out tlb);
        var conv = new TypeLibConverter();
        var ab = conv.ConvertTypeLibToAssembly(tlb, outDll, TypeLibImporterFlags.SafeArrayAsSystemArray, new Sink(), null, null, "UIAutomationClient", null);
        ab.Save(System.IO.Path.GetFileName(outDll));
    }
}
"@
    Push-Location $binDir
    try {
        [WinPilotTlbGen]::Generate('C:\Windows\System32\UIAutomationCore.dll', $interopDll)
    } finally {
        Pop-Location
    }
}

# 2. Compile x64 optimized winpilot.exe
Write-Host '[2/3] Compiling x64 native WinPilot engine...'
$outExe = Join-Path $binDir 'winpilot.exe'
$sources = Get-ChildItem -Path $srcDir -Filter '*.cs' | ForEach-Object { $_.FullName }

& $csc /nologo /target:exe /platform:x64 /optimize+ /utf8output `
    /r:"$interopDll" `
    /r:"System.Drawing.dll" `
    /r:"$fw\System.Runtime.dll" `
    /r:"$fw\System.Runtime.WindowsRuntime.dll" `
    /r:"C:\Windows\System32\WinMetadata\Windows.Foundation.winmd" `
    /r:"C:\Windows\System32\WinMetadata\Windows.Graphics.winmd" `
    /r:"C:\Windows\System32\WinMetadata\Windows.Media.winmd" `
    /r:"C:\Windows\System32\WinMetadata\Windows.Storage.winmd" `
    /r:"C:\Windows\System32\WinMetadata\Windows.Globalization.winmd" `
    /out:"$outExe" $sources

if ($LASTEXITCODE -ne 0) {
    throw "Compilation failed with exit code $LASTEXITCODE"
}

Write-Host "[OK] Built: $outExe ($((Get-Item $outExe).Length) bytes)"

if ($InstallGlobal) {
    $globalBin = Join-Path $env:USERPROFILE '.gemini\config\bin\winpilot'
    Write-Host "[3/3] Installing globally to $globalBin ..."
    New-Item -ItemType Directory -Force -Path $globalBin | Out-Null
    $dstExe = Join-Path $globalBin 'winpilot.exe'
    $dstDll = Join-Path $globalBin 'Interop.UIAutomationClient.dll'

    # Clean up any leftover previous hot-swapped binary
    Get-ChildItem -Path $globalBin -Filter 'winpilot.exe.old.*' -ErrorAction SilentlyContinue | ForEach-Object {
        try { Remove-Item -Force $_.FullName -ErrorAction SilentlyContinue } catch {}
    }

    # If winpilot.exe is currently running (e.g. hosted by an MCP client), rename it aside atomically so copy always succeeds
    try {
        Copy-Item -Force $outExe $dstExe -ErrorAction Stop
    } catch {
        $bak = "$dstExe.old.$([DateTimeOffset]::UtcNow.ToUnixTimeMilliseconds())"
        Move-Item -Force $dstExe $bak
        Copy-Item -Force $outExe $dstExe
        Write-Host "[INFO] Hot-swapped running binary (moved active v1 image to $(Split-Path -Leaf $bak)). Reconnect MCP server to load v2.0."
    }

    if (-not (Test-Path $dstDll)) {
        Copy-Item -Force $interopDll $dstDll
    }
    Write-Host "[OK] Installed global binary: $dstExe"

    $skillSrc = Join-Path $root 'skill'
    if (Test-Path (Join-Path $skillSrc 'SKILL.md')) {
        $globalSkill = Join-Path $env:USERPROFILE '.gemini\config\skills\win-computer-use'
        New-Item -ItemType Directory -Force -Path (Join-Path $globalSkill 'references') | Out-Null
        Copy-Item -Force (Join-Path $skillSrc 'SKILL.md') (Join-Path $globalSkill 'SKILL.md')
        $cheatSrc = Join-Path $skillSrc 'references\tool-cheatsheet.md'
        if (Test-Path $cheatSrc) {
            Copy-Item -Force $cheatSrc (Join-Path $globalSkill 'references\tool-cheatsheet.md')
        }
        Write-Host "[OK] Installed companion skill: $globalSkill"
    }
}
