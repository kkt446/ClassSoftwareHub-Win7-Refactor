# 文件行数护栏：src 下任何 .cs 不得超过 800 行。
# 用途：把"大文件拆分"的成果变成常态，新增/回涨的大文件直接在 CI 变红。
# 退出码：0 = 全部合规；1 = 有超限文件（列出清单）。
# 可调：$Max 行；排除 bin/obj。
param(
    [int]$Max = 800,
    [string]$Root = ""
)

$ErrorActionPreference = 'Stop'

if ([string]::IsNullOrEmpty($Root)) {
    # 默认相对本脚本上一级 = 仓库根，再取 src
    $Root = Join-Path (Split-Path -Parent $PSScriptRoot) 'src'
}

if (-not (Test-Path $Root)) {
    Write-Host "行数护栏：找不到目录 $Root" -ForegroundColor Red
    exit 2
}

$repoRoot = Split-Path -Parent $Root
$rows = @()
Get-ChildItem -Path $Root -Recurse -Filter *.cs |
    Where-Object { $_.FullName -notmatch '\\(bin|obj)\\' } |
    ForEach-Object {
        # 用 ReadAllLines().Length 计"物理行数"（含空行），与全仓库拆分口径一致。
        # ⛔ 别用 Measure-Object -Line —— 它不计空行，会让逼近上限的文件蒙混过关。
        $n = ([System.IO.File]::ReadAllLines($_.FullName)).Length
        $rows += [pscustomobject]@{ Lines = $n; Path = $_.FullName.Substring($repoRoot.Length + 1) }
    }

$over = @($rows | Where-Object { $_.Lines -gt $Max })
if ($over.Count -gt 0) {
    Write-Host ("行数护栏：{0} 个 .cs 超过 {1} 行" -f $over.Count, $Max) -ForegroundColor Red
    $over | Sort-Object Lines -Descending | ForEach-Object { Write-Host ("  {0,5}  {1}" -f $_.Lines, $_.Path) }
    exit 1
}

# 通过时顺带报告当前最大行数，留个可见趋势（与判定同一口径）
$maxNow = 0
if ($rows.Count -gt 0) { $maxNow = ($rows | Measure-Object -Maximum Lines).Maximum }
Write-Host ("行数护栏：通过（阈值 {0}，当前最大 {1}）" -f $Max, $maxNow) -ForegroundColor Green
exit 0
