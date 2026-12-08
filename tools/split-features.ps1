# 按功能拆分：把每个功能相关的文件收进 src\Features\<功能名>\
# 关键：只移动文件、**不改命名空间** —— C# 命名空间不要求与目录一致，
#       Avalonia 的 x:Class / xmlns:using: 也都是按命名空间解析，所以移动不会断编译。
$ErrorActionPreference = 'Stop'
$root = Split-Path -Parent $PSScriptRoot
$src = Join-Path $root 'src'
$features = Join-Path $src 'Features'

# 功能 -> 文件清单（相对 src）
$map = [ordered]@{
  'Regex'        = @('Pages\Tools\RegexToolPage.axaml', 'Pages\Tools\RegexToolPage.axaml.cs')
  'TextTool'     = @('Pages\Tools\TextToolPage.axaml', 'Pages\Tools\TextToolPage.axaml.cs')
  'TextDiff'     = @('Pages\Tools\TextDiffToolPage.axaml', 'Pages\Tools\TextDiffToolPage.axaml.cs', 'Services\TextDiff.cs')
  'Timestamp'    = @('Pages\Tools\TimestampToolPage.axaml', 'Pages\Tools\TimestampToolPage.axaml.cs')
  'UnitConvert'  = @('Pages\Tools\UnitConvertToolPage.axaml', 'Pages\Tools\UnitConvertToolPage.axaml.cs', 'Services\UnitConversion.cs')
  'ColorConvert' = @('Pages\Tools\ColorConvertToolPage.axaml', 'Pages\Tools\ColorConvertToolPage.axaml.cs', 'Services\ColorMath.cs')
  'ImageConvert' = @('Pages\Tools\ImageConvertToolPage.axaml', 'Pages\Tools\ImageConvertToolPage.axaml.cs')
  'Markdown'     = @('Pages\Tools\MarkdownToolPage.axaml', 'Pages\Tools\MarkdownToolPage.axaml.cs', 'Services\MarkdownToHtml.cs')
  'QrCode'       = @('Pages\Tools\QrCodeToolPage.axaml', 'Pages\Tools\QrCodeToolPage.axaml.cs', 'Services\QrCodeImage.cs', 'Services\QrFileShareServer.cs')
  'Encoding'     = @('Pages\Tools\EncodingToolPage.axaml', 'Pages\Tools\EncodingToolPage.axaml.cs')
}

$moved = 0
$missing = @()
foreach ($feature in $map.Keys) {
    $destDir = Join-Path $features $feature
    foreach ($rel in $map[$feature]) {
        $from = Join-Path $src $rel
        if (-not (Test-Path -LiteralPath $from)) { $missing += $rel; continue }
        if (-not (Test-Path -LiteralPath $destDir)) { New-Item -ItemType Directory $destDir -Force | Out-Null }
        $to = Join-Path $destDir (Split-Path $rel -Leaf)
        Move-Item -LiteralPath $from -Destination $to -Force
        $moved++
    }
}

Write-Output ("已移动 {0} 个文件到 src\Features\" -f $moved)
if ($missing.Count -gt 0) { Write-Output ("未找到（跳过）: {0}" -f ($missing -join ', ')) }
Write-Output ''
Write-Output '=== src\Features 结构 ==='
Get-ChildItem $features -Directory | ForEach-Object {
    $n = (Get-ChildItem $_.FullName -File -Recurse | Measure-Object).Count
    Write-Output ('  {0,-14} {1} 个文件' -f $_.Name, $n)
}
