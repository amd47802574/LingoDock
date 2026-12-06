param(
    [string]$OutputRoot = "F:\desktop\草稿文件\dsh产物"
)

$ErrorActionPreference = "Stop"
$projectDir = Split-Path -Parent $MyInvocation.MyCommand.Path
$version = "1.3.0"
$deliveryDir = Join-Path $OutputRoot "LingoDock"
$publishDir = Join-Path $deliveryDir "_publish"
$portableDir = Join-Path $deliveryDir "LingoDock-便携版"
$zipPath = Join-Path $deliveryDir "LingoDock-$version-win-x64.zip"

New-Item -ItemType Directory -Path $deliveryDir -Force | Out-Null
if (Test-Path $publishDir) {
    $resolvedPublish = [IO.Path]::GetFullPath($publishDir)
    $resolvedRoot = [IO.Path]::GetFullPath($deliveryDir) + [IO.Path]::DirectorySeparatorChar
    if (-not $resolvedPublish.StartsWith($resolvedRoot, [StringComparison]::OrdinalIgnoreCase)) {
        throw "Refusing to delete publish directory outside delivery root: $resolvedPublish"
    }
    Remove-Item -LiteralPath $publishDir -Recurse -Force
}

dotnet publish (Join-Path $projectDir "LingoDock.csproj") `
    -c Release `
    -r win-x64 `
    --self-contained true `
    -p:PublishSingleFile=true `
    -p:IncludeNativeLibrariesForSelfExtract=true `
    -p:EnableCompressionInSingleFile=true `
    -p:DebugType=None `
    -p:DebugSymbols=false `
    -o $publishDir

if (Test-Path $portableDir) {
    Remove-Item -LiteralPath $portableDir -Recurse -Force
}

New-Item -ItemType Directory -Path $portableDir -Force | Out-Null
Copy-Item -Path (Join-Path $publishDir "*") -Destination $portableDir -Recurse -Force
Copy-Item -LiteralPath (Join-Path $projectDir "README.md") -Destination (Join-Path $portableDir "README.md") -Force
Copy-Item -LiteralPath (Join-Path $projectDir "LICENSE") -Destination (Join-Path $portableDir "LICENSE") -Force

$readmeText = @"
LingoDock · 词坞  v$version

双击 LingoDock.exe 启动。
- 默认英译中；输入中文自动切换为中译英，并显示拼音
- Ctrl + Alt + E：显示 / 隐藏
- Ctrl + Alt + D：显示并聚焦搜索框
- 鼠标移到屏幕边缘窄条：展开
- 标题栏图钉：保持展开
- 托盘右键：显示主窗口、开机自启动、退出 LingoDock
- 低内存驻留：侧边隐藏后自动释放工作集

英文和中文查词结果首次来自在线词典，之后会缓存在本机。
"@

Set-Content -LiteralPath (Join-Path $portableDir "使用说明.txt") -Value $readmeText -Encoding UTF8

if (Test-Path $zipPath) {
    Remove-Item -LiteralPath $zipPath -Force
}

Compress-Archive -Path (Join-Path $portableDir "*") -DestinationPath $zipPath -CompressionLevel Optimal

$resolvedPublish = [IO.Path]::GetFullPath($publishDir)
$resolvedRoot = [IO.Path]::GetFullPath($deliveryDir) + [IO.Path]::DirectorySeparatorChar
if ((Test-Path $publishDir) -and $resolvedPublish.StartsWith($resolvedRoot, [StringComparison]::OrdinalIgnoreCase)) {
    Remove-Item -LiteralPath $publishDir -Recurse -Force
}

Write-Output "Portable: $portableDir"
Write-Output "Zip:       $zipPath"
