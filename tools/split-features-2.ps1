# 按功能拆分 第二批：其余工具页 + 各自的服务/视图
# 规则：只移动**明确只属于某一个功能**的文件；被多个功能共用的（如 AnnounceMessage）留在 Services 里。
$ErrorActionPreference = 'Stop'
$root = Split-Path -Parent $PSScriptRoot
$src = Join-Path $root 'src'
$features = Join-Path $src 'Features'

$map = [ordered]@{
  'Chemistry' = @(
    'Pages\Tools\ChemistryPage.axaml','Pages\Tools\ChemistryPage.axaml.cs','Pages\Tools\FormulaEditor.cs',
    'Services\ChemistryBalancer.cs','Services\ChemicalFavorites.cs','Services\ChemicalNotation.cs','Services\PeriodicTable.cs')
  'Equation' = @(
    'Pages\Tools\EquationPage.axaml','Pages\Tools\EquationPage.axaml.cs','Pages\Tools\EquationEditor.cs',
    'Services\EquationSolver.cs','Services\ExpressionParser.cs','Services\Rational.cs','Services\LinearForm.cs')
  'FunctionPlot' = @(
    'Pages\FunctionPlotPage.axaml','Pages\FunctionPlotPage.axaml.cs',
    'Services\FunctionPlot.cs','Services\FunctionClosedForm.cs','Services\FunctionExact.cs')
  'PickNumber' = @(
    'Pages\Tools\PickNumberToolPage.axaml','Pages\Tools\PickNumberToolPage.axaml.cs',
    'Data\PickNumberConfig.cs','Data\NameRoster.cs',
    'Views\Palette\MiniPickNumber.axaml','Views\Palette\MiniPickNumber.axaml.cs',
    'Views\RosterEditorDialog.axaml','Views\RosterEditorDialog.axaml.cs',
    'Views\RosterSampleDialog.axaml','Views\RosterSampleDialog.axaml.cs')
  'Timer' = @(
    'Pages\Tools\TimerToolPage.axaml','Pages\Tools\TimerToolPage.axaml.cs',
    'Services\ClassroomTimer.cs','Services\TimerAlarm.cs',
    'Views\Palette\MiniTimer.axaml','Views\Palette\MiniTimer.axaml.cs',
    'Views\TimerFullscreenWindow.axaml','Views\TimerFullscreenWindow.axaml.cs')
  'Clock' = @(
    'Pages\Tools\ClockToolPage.axaml','Pages\Tools\ClockToolPage.axaml.cs',
    'Core\ClockPresets.cs','Core\ClockSettings.cs',
    'Views\ClockBackdrop.cs',
    'Views\Palette\MiniClock.axaml','Views\Palette\MiniClock.axaml.cs',
    'Views\ClockFullscreenWindow.axaml','Views\ClockFullscreenWindow.axaml.cs')
  'Message' = @(
    'Pages\Tools\MessageToolPage.axaml','Pages\Tools\MessageToolPage.axaml.cs',
    'Data\MessageConfig.cs',
    'Views\MessageWindow.axaml','Views\MessageWindow.axaml.cs',
    'Views\MessageFullscreenWindow.axaml','Views\MessageFullscreenWindow.axaml.cs',
    'Views\Palette\MiniMessage.axaml','Views\Palette\MiniMessage.axaml.cs')
  'Announce' = @(
    'Pages\Tools\AnnouncePage.axaml','Pages\Tools\AnnouncePage.axaml.cs',
    'Services\AnnounceLanService.cs','Services\AnnounceLanService.TestPage.cs',
    'Services\AnnounceSound.cs','Services\AnnounceTrust.cs',
    'Views\AnnounceWindow.axaml','Views\AnnounceWindow.axaml.cs')
  'Mirror' = @('Pages\Tools\MirrorToolPage.axaml','Pages\Tools\MirrorToolPage.axaml.cs','Core\GithubMirror.cs')
  'DiskMap' = @('Pages\Tools\DiskMapPage.axaml','Pages\Tools\DiskMapPage.axaml.cs','Services\DiskUsage.cs','Services\TreemapLayout.cs')
  'ImageColor' = @('Pages\Tools\ImageColorToolPage.axaml','Pages\Tools\ImageColorToolPage.axaml.cs','Services\IconPalette.cs',
    'Views\ImageColorWindow.axaml','Views\ImageColorWindow.axaml.cs')
  'DotNet' = @('Pages\Tools\DotNetPage.axaml','Pages\Tools\DotNetPage.axaml.cs')
  'FileSearch' = @('Pages\Tools\FileSearchPage.axaml','Pages\Tools\FileSearchPage.axaml.cs')
}

$moved = 0; $missing = @()
foreach ($feature in $map.Keys) {
    $destDir = Join-Path $features $feature
    foreach ($rel in $map[$feature]) {
        $from = Join-Path $src $rel
        if (-not (Test-Path -LiteralPath $from)) { $missing += $rel; continue }
        if (-not (Test-Path -LiteralPath $destDir)) { New-Item -ItemType Directory $destDir -Force | Out-Null }
        Move-Item -LiteralPath $from -Destination (Join-Path $destDir (Split-Path $rel -Leaf)) -Force
        $moved++
    }
}
Write-Output ("已移动 {0} 个文件" -f $moved)
if ($missing.Count -gt 0) { Write-Output ("未找到: {0}" -f ($missing -join ' | ')) }
