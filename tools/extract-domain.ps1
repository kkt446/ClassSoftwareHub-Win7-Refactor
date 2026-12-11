# 把 AppSettings 等纯数据类从 SettingsStore.cs 抽到 Domain/AppSettings.cs。
# 命名空间保持不变（ClassSoftwareHub.Desktop.Services），只挪物理位置 → 全项目引用零改动。
$ErrorActionPreference = 'Stop'
$root = Split-Path $PSScriptRoot -Parent
$ss   = Join-Path $root 'src\Services\SettingsStore.cs'
$dom  = Join-Path $root 'src\Domain'
$lines = [System.IO.File]::ReadAllLines($ss)

# 1-based → 0-based：
#   保留头 L1-8  = [0..7]      (using + namespace)
#   抽走   L9-857 = [8..856]   (SidebarFooterKeys 注释起，到 AnnounceDevice 结束}止)
#   保留尾 L858- = [857..]     (空行 + SettingsStore 注释 + 类体)
$head  = $lines[0..7]
$moved = $lines[8..856]
$tail  = $lines[857..($lines.Length-1)]

# 校验锚点，防止行号漂移抽错
if ($lines[13] -notmatch 'class SidebarFooterKeys') { throw "L14 不是 SidebarFooterKeys: $($lines[13])" }
if ($lines[25] -notmatch 'class AppSettings')       { throw "L26 不是 AppSettings: $($lines[25])" }
if ($lines[856] -notmatch '^\}')                     { throw "L857 不是闭合花括号: $($lines[856])" }
if ($lines[859] -notmatch 'class SettingsStore')      { throw "L860 不是 SettingsStore: $($lines[859])" }

New-Item -ItemType Directory -Force -Path $dom | Out-Null
$sb = New-Object System.Text.StringBuilder
[void]$sb.AppendLine('// 从 SettingsStore.cs 抽出的**纯数据**设置类型（架构 Domain 层）。')
[void]$sb.AppendLine('// ⚠️ 命名空间故意仍是 Services —— 全项目 554 处引用按它认，改不得（阶段 5 再统一迁）。')
[void]$sb.AppendLine('// 这些类是 settings.json 的**存档格式**：加字段=默认值兜底，删/改名=老用户丢设置。')
[void]$sb.AppendLine('using System;')
[void]$sb.AppendLine('using System.Collections.Generic;')
[void]$sb.AppendLine()
[void]$sb.AppendLine('namespace ClassSoftwareHub.Desktop.Services;')
[void]$sb.AppendLine()
foreach ($l in $moved) { [void]$sb.AppendLine($l) }
[System.IO.File]::WriteAllText((Join-Path $dom 'AppSettings.cs'), $sb.ToString(), (New-Object System.Text.UTF8Encoding($true)))

# 重写 SettingsStore.cs = 头 + 尾（尾自带 namespace 之后，头已含 namespace，避免重复）
$out2 = New-Object System.Collections.Generic.List[string]
$out2.AddRange([string[]]$head)
$out2.Add('')
$out2.AddRange([string[]]$tail)
# 头里已有 namespace 行；tail 里从空行开始（L858 空行 + L859 注释），中间会出现两个 namespace？不会——head[7]=namespace，tail 无 namespace。
[System.IO.File]::WriteAllText($ss, ($out2 -join "`r`n") + "`r`n", (New-Object System.Text.UTF8Encoding($true)))

"抽出行数: $($moved.Count)"
"新文件 Domain/AppSettings.cs: $((Get-Content (Join-Path $dom 'AppSettings.cs') | Measure-Object -Line).Lines) 行"
"SettingsStore.cs 现在: $($out2.Count) 行"
