#requires -Version 5.1
<#
  PicVault 构建脚本
  用法： powershell -ExecutionPolicy Bypass -File build\build.ps1 [-Version 1.3.2]
  产物： dist\PicVault.exe（含依赖 DLL）
         release\PicVault-<版本>-win64.zip（含 exe、依赖 DLL、mpcbe-filters\、README、LICENSE、NOTICE.md）

  需要：
    · .NET Framework 4.x 的 csc.exe（Windows 自带）
    · lib\DirectShowLib.dll（仓库自带）
    · dist\mpcbe-filters\ 下 18 个 MPC-BE 滤镜 .ax（可直接从 release 的 zip 解压得到）
#>
[CmdletBinding()]
param(
    [string]$Version = "1.3.2",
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
Write-Host "    $csc"
$fx = Split-Path -Parent $csc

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

$dslib = Join-Path $repo 'lib\DirectShowLib.dll'
if (-not (Test-Path $dslib)) { Fail "缺少 lib\DirectShowLib.dll" }

# ---------- 3. 编译（在 ASCII 临时目录里编译，避免中文路径让 csc 报 CS2021） ----------
Step "编译 dist\PicVault.exe"
$dist = Join-Path $repo 'dist'
New-Item -ItemType Directory -Force -Path $dist | Out-Null

$work = Join-Path $env:TEMP ("pvbuild_" + [guid]::NewGuid().ToString('N'))
New-Item -ItemType Directory -Force -Path $work | Out-Null
try {
    Copy-Item (Join-Path $repo 'src\PicVaultNative.cs') (Join-Path $work 'PicVaultNative.cs') -Force
    Copy-Item (Join-Path $repo 'src\MpcPlayer.cs')      (Join-Path $work 'MpcPlayer.cs') -Force
    Copy-Item (Join-Path $repo 'src\SubtitleSupport.cs') (Join-Path $work 'SubtitleSupport.cs') -Force
    Copy-Item (Join-Path $repo 'src\VideoBar.cs')       (Join-Path $work 'VideoBar.cs') -Force
    Copy-Item (Join-Path $repo 'src\app.ico')           (Join-Path $work 'app.ico') -Force
    Copy-Item (Join-Path $repo 'web\index.html')        (Join-Path $work 'index.html') -Force
    foreach ($f in $need) { Copy-Item (Join-Path $vendor $f) (Join-Path $work $f) -Force }
    Copy-Item $dslib (Join-Path $work 'DirectShowLib.dll') -Force

    $csArgs = @(
        '/nologo'
        '/target:winexe'
        '/platform:x64'
        '/optimize+'
        '/out:PicVault.exe'
        '/win32icon:app.ico'
        '/res:index.html,index.html'
        '/res:app.ico,app.ico'
        '/r:DirectShowLib.dll'
        '/r:Microsoft.Web.WebView2.Core.dll'
        '/r:Microsoft.Web.WebView2.WinForms.dll'
        "/r:$fx\System.dll"
        "/r:$fx\System.Core.dll"
        "/r:$fx\System.Drawing.dll"
        "/r:$fx\System.Windows.Forms.dll"
        "/r:$fx\System.Management.dll"
        "/r:$fx\System.Xml.dll"
        "/r:$fx\System.IO.Compression.dll"
        "/r:$fx\System.IO.Compression.FileSystem.dll"
        "/r:$fx\System.Net.Http.dll"
        "/r:$fx\Microsoft.VisualBasic.dll"
        "/r:$fx\WPF\PresentationCore.dll"
        "/r:$fx\WPF\WindowsBase.dll"
        "/r:$fx\WPF\PresentationFramework.dll"
        "/r:$fx\System.Xaml.dll"
        'PicVaultNative.cs'
        'MpcPlayer.cs'
        'SubtitleSupport.cs'
        'VideoBar.cs'
    )
    Push-Location $work
    try { & $csc @csArgs } finally { Pop-Location }
    if ($LASTEXITCODE -ne 0) { Fail "编译失败" }
    Copy-Item (Join-Path $work 'PicVault.exe') (Join-Path $dist 'PicVault.exe') -Force
} finally {
    Remove-Item $work -Recurse -Force -ErrorAction SilentlyContinue
}

$need | ForEach-Object { Copy-Item (Join-Path $vendor $_) $dist -Force }
Copy-Item $dslib (Join-Path $dist 'DirectShowLib.dll') -Force
$oldWeb = Join-Path $dist 'web'
if (Test-Path $oldWeb) { Remove-Item $oldWeb -Recurse -Force }
$exe = Get-Item (Join-Path $dist 'PicVault.exe')
Write-Host ("    PicVault.exe {0:N0} 字节" -f $exe.Length)

# ---------- 4. 打包 ----------
if (-not $SkipZip) {
    Step "打包 release"
    $filters = Join-Path $dist 'mpcbe-filters'
    $axs = @()
    if (Test-Path $filters) { $axs = @(Get-ChildItem $filters -Filter *.ax -File) }
    if ($axs.Count -ne 18) {
        Fail "dist\mpcbe-filters 里应有 18 个 .ax（当前 $($axs.Count) 个）。可从已有 release 包解压得到。"
    }

    $rel = Join-Path $repo 'release'
    New-Item -ItemType Directory -Force -Path $rel | Out-Null
    $zip = Join-Path $rel "PicVault-$Version-win64.zip"
    if (Test-Path $zip) { Remove-Item $zip -Force }

    Add-Type -AssemblyName System.IO.Compression
    Add-Type -AssemblyName System.IO.Compression.FileSystem
    $fs = [System.IO.File]::Open($zip, [System.IO.FileMode]::Create)
    $ar = New-Object System.IO.Compression.ZipArchive($fs, [System.IO.Compression.ZipArchiveMode]::Create)
    function Add-File($path, $entryName) {
        $e = $ar.CreateEntry($entryName, [System.IO.Compression.CompressionLevel]::Optimal)
        $s = $e.Open()
        $b = [IO.File]::ReadAllBytes($path)
        $s.Write($b, 0, $b.Length)
        $s.Dispose()
    }
    foreach ($f in (Get-ChildItem $dist -File)) {
        if ($f.Name -like '*.pdb') { continue }
        Add-File $f.FullName ("PicVault/" + $f.Name)
    }
    foreach ($ax in $axs) {
        Add-File $ax.FullName ("PicVault/mpcbe-filters/" + $ax.Name)
    }
    $readme = Join-Path $repo 'README.md'
    if (Test-Path $readme) { Add-File $readme 'PicVault/README.md' }
    # GPLv3 要求随二进制分发许可全文；NOTICE 标注随包的 MPC-BE 第三方组件归属与源码获取方式
    foreach ($doc in @('LICENSE', 'NOTICE.md')) {
        $p = Join-Path $repo $doc
        if (-not (Test-Path $p)) { Fail "缺少 $doc（GPLv3 分发需要随包附带）" }
        Add-File $p ('PicVault/' + $doc)
    }
    $ar.Dispose(); $fs.Dispose()
    Write-Host ("    {0} ({1:N0} 字节)" -f (Split-Path $zip -Leaf), (Get-Item $zip).Length)
}

Step "完成"
