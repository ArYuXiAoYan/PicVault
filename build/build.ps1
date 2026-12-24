#requires -Version 5.1
<#
  PicVault 构建脚本
  用法： powershell -ExecutionPolicy Bypass -File build\build.ps1 [-Version 1.0.0]
  产物： dist\PicVault.exe（含依赖 DLL）
         release\PicVault-<版本>-win64.zip
#>
[CmdletBinding()]
param(
    [string]$Version = "1.2.3",
    [switch]$SkipZip
)

$ErrorActionPreference = 'Stop'
$repo = Split-Path -Parent $PSScriptRoot
Set-Location $repo

function Step($m) { Write-Host "==> $m" -ForegroundColor Cyan }
function Fail($m) { Write-Host "!!  $m" -ForegroundColor Red; exit 1 }

# ---------- 1. 编译器 ----------
Step "定位 csc.exe"
$cscCandidates = @(
    "$env:WINDIR\Microsoft.NET\Framework64\v4.0.30319\csc.exe",
    "$env:WINDIR\Microsoft.NET\Framework\v4.0.30319\csc.exe"
)
$csc = $cscCandidates | Where-Object { Test-Path $_ } | Select-Object -First 1
if (-not $csc) { Fail "找不到 csc.exe，需要 .NET Framework 4.x" }
$fx = Split-Path -Parent $csc
Write-Host "    $csc"

# ---------- 2. WebView2 SDK ----------
Step "准备 WebView2 SDK"
$vendor = Join-Path $repo 'build\vendor'
$need = @(
    'Microsoft.Web.WebView2.Core.dll',
    'Microsoft.Web.WebView2.WinForms.dll',
    'WebView2Loader.dll'
)
$missing = $need | Where-Object { -not (Test-Path (Join-Path $vendor $_)) }
if ($missing) {
    $ver = '1.0.2903.40'
    $tmp = Join-Path $env:TEMP ("wv2_" + [guid]::NewGuid().ToString('N'))
    New-Item -ItemType Directory -Force -Path $tmp | Out-Null
    Write-Host "    下载 Microsoft.Web.WebView2 $ver ..."
    $nupkg = Join-Path $tmp 'wv2.zip'
    Invoke-WebRequest "https://www.nuget.org/api/v2/package/Microsoft.Web.WebView2/$ver" -OutFile $nupkg -TimeoutSec 180
    Expand-Archive $nupkg -DestinationPath (Join-Path $tmp 'x') -Force
    New-Item -ItemType Directory -Force -Path $vendor | Out-Null
    Copy-Item (Join-Path $tmp 'x\lib\net462\Microsoft.Web.WebView2.Core.dll') $vendor -Force
    Copy-Item (Join-Path $tmp 'x\lib\net462\Microsoft.Web.WebView2.WinForms.dll') $vendor -Force
    Copy-Item (Join-Path $tmp 'x\runtimes\win-x64\native\WebView2Loader.dll') $vendor -Force
    Remove-Item $tmp -Recurse -Force -ErrorAction SilentlyContinue
} else {
    Write-Host "    已存在，跳过下载"
}

# ---------- 3. 编译 ----------
Step "编译 dist\PicVault.exe"
$dist = Join-Path $repo 'dist'
New-Item -ItemType Directory -Force -Path $dist | Out-Null
$csArgs = @(
    '/target:winexe'
    "/out:$dist\PicVault.exe"
    "/resource:$repo\web\index.html,index.html"
    "/resource:$repo\src\app.ico,app.ico"
    "/win32icon:$repo\src\app.ico"
    '/optimize+'
    '/r:System.dll'
    '/r:System.Core.dll'
    '/r:System.Windows.Forms.dll'
    '/r:System.Drawing.dll'
    '/r:System.Web.Extensions.dll'
    '/r:System.Management.dll'
    '/r:Microsoft.VisualBasic.dll'
    '/r:System.Xaml.dll'
    "/r:$fx\WPF\PresentationCore.dll"
    "/r:$fx\WPF\WindowsBase.dll"
    "/r:$vendor\Microsoft.Web.WebView2.Core.dll"
    "/r:$vendor\Microsoft.Web.WebView2.WinForms.dll"
    "$repo\src\PicVaultNative.cs"
)
& $csc @csArgs
if ($LASTEXITCODE -ne 0) { Fail "编译失败" }

$need | ForEach-Object { Copy-Item (Join-Path $vendor $_) $dist -Force }
$exe = Get-Item "$dist\PicVault.exe"
Write-Host ("    PicVault.exe {0:N0} 字节" -f $exe.Length)

# ---------- 4. 打包 ----------
if (-not $SkipZip) {
    Step "打包 release"
    $rel = Join-Path $repo 'release'
    New-Item -ItemType Directory -Force -Path $rel | Out-Null
    $zip = Join-Path $rel "PicVault-$Version-win64.zip"
    if (Test-Path $zip) { Remove-Item $zip -Force }

    Add-Type -AssemblyName System.IO.Compression
    Add-Type -AssemblyName System.IO.Compression.FileSystem
    $fs = [System.IO.File]::Open($zip, [System.IO.FileMode]::Create)
    $ar = New-Object System.IO.Compression.ZipArchive($fs, [System.IO.Compression.ZipArchiveMode]::Create)
    foreach ($f in (Get-ChildItem $dist -File)) {
        $e = $ar.CreateEntry("PicVault/" + $f.Name, [System.IO.Compression.CompressionLevel]::Optimal)
        $s = $e.Open()
        $b = [IO.File]::ReadAllBytes($f.FullName)
        $s.Write($b, 0, $b.Length)
        $s.Dispose()
    }
    $readme = Join-Path $repo 'README.md'
    if (Test-Path $readme) {
        $e = $ar.CreateEntry("PicVault/README.md", [System.IO.Compression.CompressionLevel]::Optimal)
        $s = $e.Open(); $b = [IO.File]::ReadAllBytes($readme); $s.Write($b, 0, $b.Length); $s.Dispose()
    }
    $ar.Dispose(); $fs.Dispose()
    Write-Host ("    {0} ({1:N0} 字节)" -f (Split-Path $zip -Leaf), (Get-Item $zip).Length)
}

Step "完成"
