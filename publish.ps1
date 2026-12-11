#requires -Version 5.1
[CmdletBinding()]
param(
    [string]$Configuration = 'Release',
    [switch]$NoMinify
)

$ErrorActionPreference = 'Stop'
$root = Split-Path -Parent $MyInvocation.MyCommand.Path
Set-Location $root

$csproj = Join-Path $root 'PixivArtworkSync.csproj'
$appName = 'PixivArtworkSync'

# ---------------------------------------------------------------- version

$version = (Select-String -Path $csproj -Pattern '<Version>([^<]+)</Version>').Matches[0].Groups[1].Value.Trim()
if (-not $version) { throw "无法从 $csproj 读取版本号" }

# ---------------------------------------------------------------- tools

function Find-Tool([string]$name) {
    $cmd = Get-Command $name -ErrorAction SilentlyContinue
    if ($cmd) { return $cmd.Source }

    foreach ($candidate in @(
        (Join-Path $root "node_modules\.bin\$name.cmd"),
        (Join-Path $env:APPDATA "npm\$name.cmd")
    )) {
        if (Test-Path -LiteralPath $candidate) { return $candidate }
    }
    return $null
}

$esbuild = if ($NoMinify) { $null } else { Find-Tool 'esbuild' }
$htmlMinifier = if ($NoMinify) { $null } else { Find-Tool 'html-minifier-terser' }
$minifyStatus = if ($NoMinify) { '已跳过（-NoMinify）' }
    elseif ($esbuild -and $htmlMinifier) { 'esbuild + html-minifier-terser' }
    elseif ($esbuild) { '仅 esbuild' }
    elseif ($htmlMinifier) { '仅 html-minifier-terser' }
    else { '已跳过（缺少工具）' }

if (-not $NoMinify) {
    if (-not $esbuild) {
        Write-Warning '未找到 esbuild，跳过 JS / CSS / 页面内联脚本压缩（不会自动安装）。'
    }
    if (-not $htmlMinifier) {
        Write-Warning '未找到 html-minifier-terser，跳过 HTML 压缩（不会自动安装）。'
    }
    if (-not $esbuild -and -not $htmlMinifier) {
        Write-Host '压缩工具均不可用，本次将发布未压缩的前端文件。' -ForegroundColor Yellow
    }
}

# ---------------------------------------------------------------- publish

$stage = Join-Path $root "bin\$Configuration\publish-stage"
$dist = Join-Path $root "bin\$Configuration\dist"
$appDir = Join-Path $dist $appName
$zipPath = Join-Path $dist "$appName-v$version-win-x64.zip"
$minifyTemp = Join-Path ([IO.Path]::GetTempPath()) ("pas-minify-" + [Guid]::NewGuid().ToString('N'))

function Invoke-Tool([string]$tool, [string[]]$toolArgs) {
    $output = & $tool @toolArgs 2>&1
    if ($LASTEXITCODE -ne 0) {
        throw (($output | Out-String).Trim())
    }
}

function Minify-InlineModules([string]$html, [string]$tempDir) {
    $pattern = [regex]'(?s)<script\b[^>]*\btype=(?:"module"|''module''|module)(?=[\s>])[^>]*>(.*?)</script>'
    $match = $pattern.Match($html)
    if (-not $match.Success) { return $html }

    $source = Join-Path $tempDir 'inline.js'
    $target = Join-Path $tempDir 'inline.min.js'
    [IO.File]::WriteAllText($source, $match.Groups[1].Value, [Text.UTF8Encoding]::new($false))
    Remove-Item -LiteralPath $target -Force -ErrorAction SilentlyContinue

    try {
        Invoke-Tool $esbuild @(
            $source, '--minify', '--format=esm', '--target=es2020',
            '--charset=utf8', '--legal-comments=none', "--outfile=$target"
        )
        if (-not (Test-Path -LiteralPath $target)) { return $html }
        $minified = [IO.File]::ReadAllText($target)
        if (-not $minified) { return $html }
        return $html.Substring(0, $match.Groups[1].Index) + $minified +
               $html.Substring($match.Groups[1].Index + $match.Groups[1].Length)
    }
    catch {
        Write-Warning "内联脚本压缩失败，保留原内容：$($_.Exception.Message)"
        return $html
    }
}

function Minify-WebAssets([string]$wwwroot) {
    if (-not $esbuild) { return }

    $files = Get-ChildItem -LiteralPath $wwwroot -Recurse -File |
        Where-Object { $_.Extension -in '.js', '.css' }

    foreach ($file in $files) {
        $ext = $file.Extension
        $relative = $file.FullName.Substring($wwwroot.Length).TrimStart([IO.Path]::DirectorySeparatorChar, [IO.Path]::AltDirectorySeparatorChar)
        $target = Join-Path $minifyTemp (($relative -replace '[\\/]', '_') + '.min' + $ext)
        Remove-Item -LiteralPath $target -Force -ErrorAction SilentlyContinue

        $toolArgs = @(
            $file.FullName, '--minify', '--target=es2020',
            '--charset=utf8', '--legal-comments=none', "--outfile=$target"
        )
        if ($ext -eq '.js') { $toolArgs = @($file.FullName, '--minify', '--format=esm', '--target=es2020', '--charset=utf8', '--legal-comments=none', "--outfile=$target") }

        try {
            Invoke-Tool $esbuild $toolArgs
            if ((Test-Path -LiteralPath $target) -and (Get-Item -LiteralPath $target).Length -gt 0) {
                Copy-Item -LiteralPath $target -Destination $file.FullName -Force
            }
        }
        catch {
            Write-Warning "压缩失败，保留原文件：$($file.FullName) — $($_.Exception.Message)"
        }
    }
}

function Minify-WebHtml([string]$wwwroot) {
    if (-not $esbuild -and -not $htmlMinifier) { return }

    $preHtml = Join-Path $minifyTemp 'html-pre'
    $outHtml = Join-Path $minifyTemp 'html-out'
    New-Item -ItemType Directory -Path $preHtml -Force | Out-Null
    if ($htmlMinifier) { New-Item -ItemType Directory -Path $outHtml -Force | Out-Null }

    $htmlFiles = Get-ChildItem -LiteralPath $wwwroot -File -Filter '*.html'
    foreach ($file in $htmlFiles) {
        $html = [IO.File]::ReadAllText($file.FullName)
        if ($esbuild) { $html = Minify-InlineModules $html $minifyTemp }
        [IO.File]::WriteAllText((Join-Path $preHtml $file.Name), $html, [Text.UTF8Encoding]::new($false))
    }

    $finalDir = $preHtml
    if ($htmlMinifier) {
        try {
            Invoke-Tool $htmlMinifier @(
                '--input-dir', $preHtml, '--output-dir', $outHtml, '--file-ext', 'html',
                '--collapse-whitespace', '--remove-comments', '--remove-redundant-attributes',
                '--remove-attribute-quotes', '--use-short-doctype',
                '--minify-css', 'true', '--minify-js', 'false'
            )
            $finalDir = $outHtml
        }
        catch {
            Write-Warning "HTML 压缩失败，保留未压缩版本：$($_.Exception.Message)"
        }
    }

    foreach ($file in Get-ChildItem -LiteralPath $finalDir -File -Filter '*.html') {
        Copy-Item -LiteralPath $file.FullName -Destination (Join-Path $wwwroot $file.Name) -Force
    }
}

function Ensure-File([string]$relative) {
    $source = Join-Path $root $relative
    $target = Join-Path $stage $relative
    if ((Test-Path -LiteralPath $source) -and -not (Test-Path -LiteralPath $target)) {
        $parent = Split-Path -Parent $target
        if ($parent) { New-Item -ItemType Directory -Path $parent -Force | Out-Null }
        Copy-Item -LiteralPath $source -Destination $target -Recurse -Force
    }
}

try {
    if (Test-Path -LiteralPath $stage) { Remove-Item -LiteralPath $stage -Recurse -Force }

    Write-Host "==> 发布 v$version ($Configuration)" -ForegroundColor Cyan
    dotnet publish $csproj -c $Configuration -o $stage --nologo
    if ($LASTEXITCODE -ne 0) { throw 'dotnet publish 失败' }

    $exe = Join-Path $stage "$appName.exe"
    if (-not (Test-Path -LiteralPath $exe)) { throw "发布目录缺少 $appName.exe" }

    # 保持与历史 GitHub Release 压缩包一致的文件构成。
    Ensure-File 'README.md'
    Ensure-File 'LICENSE'
    Ensure-File 'Settings.sample.json'
    Ensure-File 'tools'

    $stageWwwroot = Join-Path $stage 'wwwroot'
    $sourceWwwroot = [IO.Path]::GetFullPath((Join-Path $root 'wwwroot'))
    if ([IO.Path]::GetFullPath($stageWwwroot) -eq $sourceWwwroot) {
        throw '压缩目标指向了源码 wwwroot，已中止以避免覆盖原始文件'
    }

    if (-not $NoMinify -and (Test-Path -LiteralPath $stageWwwroot)) {
        New-Item -ItemType Directory -Path $minifyTemp -Force | Out-Null
        Minify-WebAssets $stageWwwroot
        Minify-WebHtml $stageWwwroot
    }

    New-Item -ItemType Directory -Path $dist -Force | Out-Null
    if (Test-Path -LiteralPath $appDir) { Remove-Item -LiteralPath $appDir -Recurse -Force }
    Copy-Item -LiteralPath $stage -Destination $appDir -Recurse -Force

    if (Test-Path -LiteralPath $zipPath) { Remove-Item -LiteralPath $zipPath -Force }
    Add-Type -AssemblyName System.IO.Compression.FileSystem
    [IO.Compression.ZipFile]::CreateFromDirectory(
        $appDir, $zipPath, [IO.Compression.CompressionLevel]::Optimal, $true)

    $zip = Get-Item -LiteralPath $zipPath
    $hash = (Get-FileHash -LiteralPath $zipPath -Algorithm SHA256).Hash
    Write-Host ''
    Write-Host '==> 完成' -ForegroundColor Green
    Write-Host "版本:   v$version"
    Write-Host "压缩:   $minifyStatus"
    Write-Host "目录:   $appDir"
    Write-Host "压缩包: $zipPath"
    Write-Host "大小:   $([math]::Round($zip.Length / 1KB, 1)) KB"
    Write-Host "SHA256: $hash"
}
finally {
    if (Test-Path -LiteralPath $minifyTemp) {
        Remove-Item -LiteralPath $minifyTemp -Recurse -Force -ErrorAction SilentlyContinue
    }
    if (Test-Path -LiteralPath $stage) {
        Remove-Item -LiteralPath $stage -Recurse -Force -ErrorAction SilentlyContinue
    }
}
