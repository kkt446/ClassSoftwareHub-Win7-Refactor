# 校验功能目录归属与 ToolDef.cs 声明的 Group 一致（防止「改了分组没搬文件夹」的漂移）。
# 数据源唯一：src/Data/ToolDef.cs 的 ToolCatalog.All。目录树只是它的镜像。
$ErrorActionPreference = 'Stop'
$root = Split-Path $PSScriptRoot -Parent
$src  = Join-Path $root 'src'

$tooldef = Get-Content (Join-Path $src 'Data\ToolDef.cs') -Raw
$body = $tooldef.Substring($tooldef.IndexOf('class ToolCatalog', [StringComparison]::Ordinal))

$tools = New-Object 'System.Collections.Generic.List[object]'
foreach ($m in [regex]::Matches($body, 'new\s+ToolDef\s*\{(?<b>[\s\S]*?)\n        \}')) {
    $b = $m.Groups['b'].Value
    $id = [regex]::Match($b, 'Id\s*=\s*"([^"]+)"').Groups[1].Value
    if (-not $id) { continue }
    $gm = [regex]::Match($b, 'Group\s*=\s*ToolGroup\.(\w+)')
    $group = if ($gm.Success) { $gm.Groups[1].Value } else { 'Classroom' }
    $pm = [regex]::Match($b, 'Page\s*=\s*typeof\(([^)]+)\)')
    $page = if ($pm.Success) { $f = $pm.Groups[1].Value.Trim(); $f.Substring($f.LastIndexOf('.') + 1) } else { '' }
    $tools.Add([pscustomobject]@{ Id = $id; Group = $group; Page = $page
                                  ; Standalone = [regex]::IsMatch($b, 'Standalone\s*=\s*true') })
}

# 有意的内聚例外：页面虽声明了别的 Group，但按业务域和同族工具放一起，登记在此不判漂移
$carve = @{}
$carve['ppttouch'] = 'PPT 触控与课件续页同属放映域，都在 Classroom/PptResume'

$fail = 0
foreach ($t in $tools) {
    if (-not $t.Page) { continue }
    if ($carve.ContainsKey($t.Id)) { "SKIP  $($t.Id)：$($carve[$t.Id])"; continue }
    $hit = Get-ChildItem $src -Recurse -File -Filter ($t.Page + '.axaml.cs') -ErrorAction SilentlyContinue |
           Where-Object { $_.FullName -notmatch '\\(bin|obj)\\' } | Select-Object -First 1
    if (-not $hit) { "FAIL  找不到页面: $($t.Page) (Id=$($t.Id))"; $fail++; continue }
    $rel = ($hit.FullName.Substring($src.Length + 1)) -replace '\\', '/'

    # 核心判定：页面绝不能落在**错误的 Tools 分组**下。
    # 允许的正确位置：Tools/<自己的Group>/** ；或已升为一级的 Tabs/** ；或跨组容器 Global/**。
    $wrongGroup = ($rel -like 'Tools/*') -and ($rel -notlike "Tools/$($t.Group)/*")
    if ($wrongGroup) { "FAIL  分组漂移: $($t.Id) 声明 Group=$($t.Group)，却在 $rel"; $fail++ }
    else { "PASS  $($t.Id) [$($t.Group)] -> $rel" }
}
''
if ($fail -eq 0) { "OK  目录归属与 ToolCatalog 一致（$($tools.Count) 条已核对）"; exit 0 }
else { "FAIL  发现 $fail 处漂移"; exit 1 }
