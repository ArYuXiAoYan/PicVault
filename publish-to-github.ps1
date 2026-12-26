#requires -Version 5.1
<#
  把 PicVault 推送到 GitHub 仓库（一次性提交，无需本地安装 git）

  准备：
    1. 打开 https://github.com/settings/tokens  →  Generate new token (classic)
       勾选 repo 权限（如果只传公开仓库，public_repo 即可）
    2. 复制生成的 token

  用法：
    powershell -ExecutionPolicy Bypass -File publish-to-github.ps1 -Token ghp_xxx
    powershell -ExecutionPolicy Bypass -File publish-to-github.ps1 -Token ghp_xxx -Repo ArYuXiAoYan/PicVault -Private
    powershell -ExecutionPolicy Bypass -File publish-to-github.ps1 -Token ghp_xxx -CreateRelease

  说明：
    · 仓库不存在会自动创建（默认 public，-Private 改为 private）
    · 会把 web/ src/ build/ screenshots/ README.md LICENSE .gitignore 等提交为一次 commit
    · dist/ build/vendor/ release/*.zip 不提交（.gitignore 已排除）
    · -CreateRelease 会额外建一个 Release 并上传 release\PicVault-<版本>-win64.zip；
      Release 正文自动取 docs\release-notes\v<版本>.md（单版本发行说明，去掉一级标题后
      接在「Windows 桌面版，解压后运行 PicVault.exe。」之后），找不到该文件才用占位说明
    · 若该版本的 Release 已存在，则改为更新正文并替换同名附件
#>
[CmdletBinding()]
param(
    [Parameter(Mandatory = $true)][string]$Token,
    [string]$Repo = "ArYuXiAoYan/PicVault",
    [string]$Branch = "main",
    [string]$Version = "1.3.2",
    [switch]$Private,
    [switch]$CreateRelease
)

$ErrorActionPreference = 'Stop'
$root = $PSScriptRoot
$api = 'https://api.github.com'
$headers = @{
    'Authorization'        = "Bearer $Token"
    'Accept'               = 'application/vnd.github+json'
    'User-Agent'           = 'PicVault-Publish'
    'X-GitHub-Api-Version' = '2022-11-28'
}

function Step($m) { Write-Host "==> $m" -ForegroundColor Cyan }
function Ok($m) { Write-Host "    $m" -ForegroundColor Green }

function Invoke-Api {
    param(
        [string]$Method,
        [string]$Path,
        $Body = $null,
        [switch]$Allow404
    )
    $uri = if ($Path -like 'http*') { $Path } else { "$api$Path" }
    $params = @{ Method = $Method; Uri = $uri; Headers = $headers; TimeoutSec = 60 }
    if ($null -ne $Body) {
        $params.ContentType = 'application/json; charset=utf-8'
        $params.Body = [Text.Encoding]::UTF8.GetBytes(($Body | ConvertTo-Json -Depth 12 -Compress))
    }
    try {
        return Invoke-RestMethod @params
    } catch {
        $code = $null
        try { $code = [int]$_.Exception.Response.StatusCode } catch { }
        if ($Allow404 -and $code -eq 404) { return $null }
        $detail = ''
        try {
            $sr = New-Object IO.StreamReader($_.Exception.Response.GetResponseStream())
            $detail = $sr.ReadToEnd()
        } catch { }
        throw "GitHub API $Method $Path 失败 (HTTP $code)：$detail"
    }
}

# ---------- 1. 校验 token ----------
Step "校验 token"
$me = Invoke-Api GET '/user'
$owner = $Repo.Split('/')[0]
$name = $Repo.Split('/')[1]
Ok ("登录为 " + $me.login + "（仓库目标 " + $owner + "/" + $name + "）")
if ($me.login -ne $owner) {
    Write-Host ("    注意：token 属于 " + $me.login + "，要推送到 " + $owner + " 需要该账号的写权限") -ForegroundColor Yellow
}

# ---------- 2. 确保仓库存在 ----------
Step "检查仓库"
$repoInfo = Invoke-Api GET "/repos/$Repo" -Allow404
if (-not $repoInfo) {
    Write-Host "    仓库不存在，创建中…"
    $repoInfo = Invoke-Api POST '/user/repos' @{
        name    = $name
        private = [bool]$Private
        description = 'PicVault · 本地图片库（Windows 桌面版）'
        auto_init = $false
        has_issues = $true
        has_wiki   = $false
    }
    Ok "已创建 $($repoInfo.full_name)"
    Start-Sleep -Seconds 2
} else {
    Ok "已存在：$($repoInfo.full_name)"
}

# ---------- 3. 收集文件 ----------
Step "收集要提交的文件"
$skipDirs = @('.git', 'dist', 'release', '.vs', '.vscode', '.idea')
$skipPaths = @('build\vendor', 'build\webview2.zip')
$files = Get-ChildItem -Path $root -Recurse -File | Where-Object {
    $rel = $_.FullName.Substring($root.Length).TrimStart('\')
    $parts = $rel.Split('\')
    if ($parts[0] -in $skipDirs) { return $false }
    foreach ($p in $skipPaths) { if ($rel -like "$p*") { return $false } }
    if ($_.Name -in @('Thumbs.db', 'desktop.ini', '.DS_Store')) { return $false }
    return $true
}
Ok ("共 " + $files.Count + " 个文件")

# ---------- 4. 上传 blobs ----------
Step "上传文件内容"
$tree = @()
$i = 0
foreach ($f in $files) {
    $i++
    $rel = $f.FullName.Substring($root.Length).TrimStart('\').Replace('\', '/')
    $b64 = [Convert]::ToBase64String([IO.File]::ReadAllBytes($f.FullName))
    $blob = Invoke-Api POST "/repos/$Repo/git/blobs" @{ content = $b64; encoding = 'base64' }
    $tree += @{ path = $rel; mode = '100644'; type = 'blob'; sha = $blob.sha }
    if ($i % 10 -eq 0 -or $i -eq $files.Count) { Write-Host "    $i / $($files.Count)" }
}

# ---------- 5. 提交 ----------
Step "创建 commit"
$ref = Invoke-Api GET "/repos/$Repo/git/ref/heads/$Branch" -Allow404
$parents = @()
if ($ref) {
    $parents = @($ref.object.sha)
    Ok ("基于现有分支 " + $Branch + " (" + $ref.object.sha.Substring(0,7) + ")")
}

$treeObj = Invoke-Api POST "/repos/$Repo/git/trees" @{ tree = $tree }
$msg = "PicVault $Version · " + (Get-Date -Format 'yyyy-MM-dd HH:mm')
$commit = Invoke-Api POST "/repos/$Repo/git/commits" @{
    message = $msg
    tree    = $treeObj.sha
    parents = $parents
}

if ($ref) {
    Invoke-Api PATCH "/repos/$Repo/git/refs/heads/$Branch" @{ sha = $commit.sha; force = $true } | Out-Null
} else {
    Invoke-Api POST "/repos/$Repo/git/refs" @{ ref = "refs/heads/$Branch"; sha = $commit.sha } | Out-Null
}
Ok ("commit " + $commit.sha.Substring(0,7) + " 已推送到 " + $Branch)

# ---------- 6. 可选 Release ----------
if ($CreateRelease) {
    Step "创建 Release"
    $tag = "v$Version"
    $asset = Join-Path $root "release\PicVault-$Version-win64.zip"
    if (-not (Test-Path $asset)) { Write-Host "    跳过：找不到 $asset" -ForegroundColor Yellow }
    else {
        # Release 正文：优先用该版本的单版本发行说明 docs\release-notes\v<版本>.md（与仓库内文档保持一致）
        $lead = "Windows 桌面版，解压后运行 PicVault.exe。"
        $notePath = Join-Path $root "docs\release-notes\v$Version.md"
        if (Test-Path $notePath) {
            $note = [IO.File]::ReadAllText($notePath, [Text.Encoding]::UTF8).Trim()
            $note = $note -replace '(?m)\A# [^\r\n]*\r?\n+', ''
            $body = $lead + "`n`n" + $note
            Ok "Release 正文取自 docs\release-notes\v$Version.md"
        } else {
            $body = $lead
            Write-Host "    未找到 docs\release-notes\v$Version.md，正文使用占位说明" -ForegroundColor Yellow
        }
        $existing = Invoke-Api GET "/repos/$Repo/releases/tags/$tag" -Allow404
        if ($existing) {
            $rel = Invoke-Api PATCH "/repos/$Repo/releases/$($existing.id)" @{ body = $body }
            Ok "Release $tag 已存在，已更新正文"
            foreach ($a in @($existing.assets)) {
                if ($a.name -eq (Split-Path $asset -Leaf)) { Invoke-Api DELETE "/repos/$Repo/releases/assets/$($a.id)" | Out-Null }
            }
        } else {
            $rel = Invoke-Api POST "/repos/$Repo/releases" @{
                tag_name = $tag
                name     = "PicVault $Version"
                body     = $body
                draft    = $false
                prerelease = $false
            }
        }
        $uploadUrl = ($rel.upload_url -replace '\{.*\}', '') + "?name=" + [uri]::EscapeDataString((Split-Path $asset -Leaf))
        $bytes = [IO.File]::ReadAllBytes($asset)
        Invoke-RestMethod -Method POST -Uri $uploadUrl -Headers @{
            'Authorization'        = "Bearer $Token"
            'User-Agent'           = 'PicVault-Publish'
            'Content-Type'         = 'application/zip'
            'Accept'               = 'application/vnd.github+json'
        } -Body $bytes -TimeoutSec 300 | Out-Null
        Ok "Release $tag 已上传附件"
    }
}

Write-Host ""
Write-Host "仓库地址：https://github.com/$Repo" -ForegroundColor Cyan
