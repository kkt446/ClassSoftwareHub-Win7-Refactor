# 按功能拆分 第三批：剩余功能全部归位
# 支持目录整体移动（SlideSync -> Features\PptResume\SlideSync）
$ErrorActionPreference = 'Stop'
$root = Split-Path -Parent $PSScriptRoot
$src = Join-Path $root 'src'
$features = Join-Path $src 'Features'

# 功能 -> 源相对路径列表（文件或目录）
$map = [ordered]@{
  'PptResume' = @(
    'Pages\Tools\PptResumePage.axaml','Pages\Tools\PptResumePage.axaml.cs',
    'Services\PptResumeService.cs','Services\PptTouch.cs',
    'Pages\PptTouchPage.axaml','Pages\PptTouchPage.axaml.cs',
    'Views\PptMenuWindow.axaml','Views\PptMenuWindow.axaml.cs',
    'SlideSync')
  'HubAi' = @('Pages\HubAiPage.axaml','Pages\HubAiPage.axaml.cs','Pages\HubAiSettingsPage.axaml','Pages\HubAiSettingsPage.axaml.cs')
  'Sidebar' = @(
    'Pages\SidebarAppsPage.axaml','Pages\SidebarAppsPage.axaml.cs',
    'Pages\SidebarLayoutPage.axaml','Pages\SidebarLayoutPage.axaml.cs',
    'Pages\SidebarLibraryPage.axaml','Pages\SidebarLibraryPage.axaml.cs',
    'Pages\SidebarLookPage.axaml','Pages\SidebarLookPage.axaml.cs',
    'Pages\SidebarToolsPage.axaml','Pages\SidebarToolsPage.axaml.cs',
    'Views\AppPickerWindow.axaml','Views\AppPickerWindow.axaml.cs')
  'Software' = @(
    'Pages\SoftwarePage.axaml','Pages\SoftwarePage.axaml.cs',
    'Pages\DownloadsPage.axaml','Pages\DownloadsPage.axaml.cs',
    'Pages\DetailPage.axaml','Pages\DetailPage.axaml.cs')
  'Docs' = @('Pages\DocLibraryPage.axaml','Pages\DocLibraryPage.axaml.cs','Pages\DocArticlePage.axaml','Pages\DocArticlePage.axaml.cs')
  'SettingsFeature' = @('Pages\SettingsPage.axaml','Pages\SettingsPage.axaml.cs')
  'Shell' = @('Pages\ShellPage.axaml','Pages\ShellPage.axaml.cs','Pages\ToolHostPage.axaml','Pages\ToolHostPage.axaml.cs','Pages\ToolsPage.axaml','Pages\ToolsPage.axaml.cs')
  'Welcome' = @('Pages\WelcomePage.axaml','Pages\WelcomePage.axaml.cs')
  'SystemTools' = @(
    'Pages\SystemTweaksPage.axaml','Pages\SystemTweaksPage.axaml.cs',
    'Pages\SystemFeaturesPage.axaml','Pages\SystemFeaturesPage.axaml.cs',
    'Pages\SystemRepairPage.axaml','Pages\SystemRepairPage.axaml.cs',
    'Pages\PageFilePage.axaml','Pages\PageFilePage.axaml.cs',
    'Pages\GhostFilePage.axaml','Pages\GhostFilePage.axaml.cs',
    'Pages\UninstallPage.axaml','Pages\UninstallPage.axaml.cs',
    'Pages\StartupPage.axaml','Pages\StartupPage.axaml.cs',
    'Pages\AppDataPage.axaml','Pages\AppDataPage.axaml.cs')
  'Feedback' = @(
    'Pages\FeedbackPage.axaml','Pages\FeedbackPage.axaml.cs',
    'Pages\FeedbackFormPage.axaml','Pages\FeedbackFormPage.axaml.cs',
    'Views\QqFeedback.cs','Views\QqFeedbackFlyoutWindow.axaml','Views\QqFeedbackFlyoutWindow.axaml.cs',
    'Views\QqFeedbackGuideWindow.axaml','Views\QqFeedbackGuideWindow.axaml.cs')
  'Legal' = @('Pages\LegalPage.axaml','Pages\LegalPage.axaml.cs')
  'Dictionary' = @('Pages\DictionaryPage.axaml','Pages\DictionaryPage.axaml.cs')
  'Changelog' = @('Pages\ChangelogPage.axaml','Pages\ChangelogPage.axaml.cs')
  'AutoShutdown' = @('Pages\AutoShutdownPage.axaml','Pages\AutoShutdownPage.axaml.cs')
  'VirtualKeyboard' = @('Pages\VirtualKeyboardPage.axaml','Pages\VirtualKeyboardPage.axaml.cs')
  'LogViewer' = @('Pages\LogViewerPage.axaml','Pages\LogViewerPage.axaml.cs','Views\LogDetailWindow.axaml','Views\LogDetailWindow.axaml.cs')
  'Submit' = @('Pages\SubmitPage.axaml','Pages\SubmitPage.axaml.cs')
  'Guards' = @(
    'Pages\MachineCheckPage.axaml','Pages\MachineCheckPage.axaml.cs',
    'Pages\ProcessGuardPage.axaml','Pages\ProcessGuardPage.axaml.cs',
    'Pages\EasiNoteGuardPage.axaml','Pages\EasiNoteGuardPage.axaml.cs')
  'About' = @('Pages\AboutPage.axaml','Pages\AboutPage.axaml.cs','Pages\ExperimentalPage.axaml','Pages\ExperimentalPage.axaml.cs','Views\AboutAmbientWindow.axaml','Views\AboutAmbientWindow.axaml.cs')
}

# 追加到已有功能
$append = [ordered]@{
  'Markdown'   = @('Views\MarkdownStudioWindow.axaml','Views\MarkdownStudioWindow.axaml.cs','Views\MarkdownStageWindow.axaml','Views\MarkdownStageWindow.axaml.cs','Views\MarkdownWindow.axaml','Views\MarkdownWindow.axaml.cs')
  'FileSearch' = @('Views\FileSearchView.axaml','Views\FileSearchView.axaml.cs','Views\FileSearchWindow.axaml','Views\FileSearchWindow.axaml.cs')
  'QrCode'     = @('Views\QrShareWindow.axaml','Views\QrShareWindow.axaml.cs')
  'Encoding'   = @('Views\HashCheckWindow.axaml','Views\HashCheckWindow.axaml.cs')
  'Sidebar'    = @('Views\ToolSidebarWindow.axaml','Views\ToolSidebarWindow.axaml.cs','Views\ToolPaletteWindow.axaml','Views\ToolPaletteWindow.axaml.cs')
}

function Move-One($feature, $rel) {
    $from = Join-Path $src $rel
    if (-not (Test-Path -LiteralPath $from)) { return $false }
    $destDir = Join-Path $features $feature
    if (-not (Test-Path -LiteralPath $destDir)) { New-Item -ItemType Directory $destDir -Force | Out-Null }
    $to = Join-Path $destDir (Split-Path $rel -Leaf)
    Move-Item -LiteralPath $from -Destination $to -Force
    return $true
}

$moved = 0; $missing = @()
foreach ($feature in $map.Keys) {
    foreach ($rel in $map[$feature]) {
        if (Move-One $feature $rel) { $moved++ } else { $missing += $rel }
    }
}
foreach ($feature in $append.Keys) {
    foreach ($rel in $append[$feature]) {
        if (Move-One $feature $rel) { $moved++ } else { $missing += $rel }
    }
}
Write-Output ("已移动 {0} 项" -f $moved)
if ($missing.Count -gt 0) { Write-Output ("未找到: {0}" -f ($missing -join ' | ')) }
