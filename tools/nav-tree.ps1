# 按导航层级重排功能目录：Tabs/<一级>、Tools/<分组>/<工具>、Global/<全局>
# 归属**从 ToolDef.cs / ShellPage 的导航声明反推**，不手抄。
# 用法：pwsh tools/nav-tree.ps1            → dry-run 打印计划
#      pwsh tools/nav-tree.ps1 -Apply     → 真正 git mv
param([switch]$Apply)
$ErrorActionPreference = 'Stop'
$root = Split-Path $PSScriptRoot -Parent
$src  = Join-Path $root 'src'
$feat = Join-Path $src 'Features'

# ── 1. 解析 ToolCatalog：Id / Group / Page 类型 ─────────────────────────
$tooldef = Get-Content (Join-Path $src 'Data\ToolDef.cs') -Raw
$catAt = $tooldef.IndexOf('class ToolCatalog', [StringComparison]::Ordinal)
$body  = $tooldef.Substring($catAt)

$tools = New-Object 'System.Collections.Generic.List[object]'
foreach ($m in [regex]::Matches($body, 'new\s+ToolDef\s*\{(?<b>[\s\S]*?)\n        \}')) {
    $b = $m.Groups['b'].Value
    $id = [regex]::Match($b, 'Id\s*=\s*"([^"]+)"').Groups[1].Value
    if (-not $id) { continue }
    $gm = [regex]::Match($b, 'Group\s*=\s*ToolGroup\.(\w+)')
    $group = if ($gm.Success) { $gm.Groups[1].Value } else { 'Classroom' }  # ToolDef.Group 默认值
    $pm = [regex]::Match($b, 'Page\s*=\s*typeof\(([^)]+)\)')
    $page = ''
    if ($pm.Success) { $full = $pm.Groups[1].Value.Trim(); $page = $full.Substring($full.LastIndexOf('.') + 1) }
    $tools.Add([pscustomobject]@{ Id = $id; Group = $group; Page = $page
                                  ; Standalone = [regex]::IsMatch($b, 'Standalone\s*=\s*true') })
}
"ToolCatalog 解析出 $($tools.Count) 条工具"

# ── 2. 页面类型 → 现有 Features 顶层文件夹 ───────────────────────────────
$pageFiles = Get-ChildItem $feat -Recurse -File | Where-Object { $_.Name -like '*.axaml.cs' }
$folderGroups = @{}      # 文件夹 -> 该文件夹承载的工具 Group 集合
foreach ($t in $tools) {
    if (-not $t.Page) { continue }
    $hit = $pageFiles | Where-Object { $_.BaseName -eq ($t.Page + '.axaml') } | Select-Object -First 1
    if (-not $hit) { "  ⚠️ 页面类型找不到文件: $($t.Page) (Id=$($t.Id))"; continue }
    $top = $hit.FullName.Substring($feat.Length + 1).Split('\')[0]
    if (-not $folderGroups.ContainsKey($top)) { $folderGroups[$top] = New-Object 'System.Collections.Generic.HashSet[string]' }
    $folderGroups[$top].Add($t.Group) | Out-Null
}

# ── 3. 归属规则（优先级从高到低） ────────────────────────────────────────
# 一级导航项（ShellPage 的 NavItem / NavLayout.FixedTopLevel）
$tabs = [ordered]@{
    'About' = 'Tabs/About'; 'Announce' = 'Tabs/Announce'; 'Dictionary' = 'Tabs/Dictionary'
    'Docs' = 'Tabs/Docs'; 'FunctionPlot' = 'Tabs/FunctionPlot'; 'HubAi' = 'Tabs/HubAi'
    'Sidebar' = 'Tabs/Sidebar'; 'Software' = 'Tabs/Software'
}
# 有意的内聚例外：不按单一 Group 搬（check-nav-tree.ps1 里也登记，避免被判漂移）
$carve = @{ 'PptResume' = 'Tools/Classroom/PptResume' }   # ppttouch(System) 与课件续页同属 PPT 放映域，不拆

$moves = New-Object 'System.Collections.Generic.List[object]'
$done  = New-Object 'System.Collections.Generic.HashSet[string]'

# 3a. Shell 拆三份
foreach ($p in @(@('ShellPage','Tabs/Home'), @('ToolsPage','Tools/Shared'), @('ToolHostPage','Tools/Shared'))) {
    $moves.Add([pscustomobject]@{ From = "Features/Shell/$($p[0])"; To = $p[1]; Kind = 'page'
                                 ; Why = ($(if ($p[0] -eq 'ShellPage') { '一级：首页' } else { '课堂/系统工具的分组容器' })) })
}
$done.Add('Shell') | Out-Null

# 3b. 一级 tab
foreach ($k in $tabs.Keys) {
    if (-not (Test-Path (Join-Path $feat $k))) { continue }
    $moves.Add([pscustomobject]@{ From = "Features/$k"; To = $tabs[$k]; Kind = 'dir'; Why = '一级导航项' })
    $done.Add($k) | Out-Null
}

# 3c. 例外
foreach ($k in $carve.Keys) {
    if (-not (Test-Path (Join-Path $feat $k))) { continue }
    $moves.Add([pscustomobject]@{ From = "Features/$k"; To = $carve[$k]; Kind = 'dir'; Why = '内聚例外（跨 Group，见 check-nav-tree）' })
    $done.Add($k) | Out-Null
}

# 3d. 按 ToolCatalog 的 Group 分派
foreach ($k in ($folderGroups.Keys | Sort-Object)) {
    if ($done.Contains($k)) { continue }
    $gs = @($folderGroups[$k])
    if ($gs.Count -ne 1) { $dest = "Global/$k"; $why = "⚠️ 跨分组: $($gs -join '+')" }
    else { $dest = "Tools/$($gs[0])/$k"; $why = "ToolCatalog Group=$($gs[0])" }
    $moves.Add([pscustomobject]@{ From = "Features/$k"; To = $dest; Kind = 'dir'; Why = $why })
    $done.Add($k) | Out-Null
}

# 3e. 其余 → Global
foreach ($dir in (Get-ChildItem $feat -Directory)) {
    if ($done.Contains($dir.Name)) { continue }
    $n = $dir.Name
    if ($n -eq 'SettingsFeature') { $dest = 'Global/Settings' } else { $dest = "Global/$n" }
    $moves.Add([pscustomobject]@{ From = "Features/$n"; To = $dest; Kind = 'dir'; Why = '不属于任何导航 tab → 全局能力' })
    $done.Add($n) | Out-Null
}

# ── 4. 输出 ─────────────────────────────────────────────────────────────
''
'=== 搬迁计划 ==='
foreach ($m in ($moves | Sort-Object To)) { '{0,-32} -> {1,-34} # {2}' -f $m.From, $m.To, $m.Why }
''
foreach ($p in @('Tabs','Tools','Global')) {
  '{0,-7}: {1}' -f $p, (($moves | Where-Object { $_.To -like "$p/*" } | Measure-Object).Count)
}

if (-not $Apply) { ''; '（dry-run；加 -Apply 执行）'; exit 0 }

''
'… 执行 git mv'
Push-Location $root
foreach ($m in ($moves | Sort-Object From)) {
    $destDir = Join-Path $src $m.To
    New-Item -ItemType Directory -Force -Path $destDir | Out-Null
    if ($m.Kind -eq 'page') {
        foreach ($ext in @('.axaml', '.axaml.cs')) {
            $p = Join-Path $src ($m.From + $ext)
            if (Test-Path $p) {
                $leaf = (Split-Path $p -LeafBase) -replace '\.axaml$', ''
                git mv ($p -replace '\\','/') ("src/$($m.To)/$leaf$ext") 2>&1 | Out-Null
                if ($LASTEXITCODE -ne 0) { "  ❌ $p" }
            }
        }
    }
    else {
        $from = Join-Path $src $m.From
        if (-not (Test-Path $from)) { continue }
        # 整目录移动：To 已含目标叶子名，直接 mv 到该路径（不再追加 leaf，否则双重嵌套）
        $toPath = "src/$($m.To)" -replace '\\','/'
        New-Item -ItemType Directory -Force -Path (Split-Path $toPath -Parent) | Out-Null
        git mv ($from -replace '\\','/') $toPath 2>&1 | Out-Null
        if ($LASTEXITCODE -ne 0) { "  ❌ $from -> $toPath" }
    }
}
# 空的 Shell 目录删掉；Features 若还有残留则保留并报告
foreach ($d in @((Join-Path $src 'Features/Shell'), $feat)) {
    $left = @(Get-ChildItem $d -Recurse -File -ErrorAction SilentlyContinue)
    if ($left.Count -eq 0) { Remove-Item $d -Recurse -Force }
    elseif ($d -eq $feat) { "⚠️ src/Features 仍有 $($left.Count) 个文件未搬" }
}
Pop-Location
