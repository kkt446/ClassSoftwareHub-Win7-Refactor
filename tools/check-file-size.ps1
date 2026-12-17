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

$over = @()
Get-ChildItem -Path $Root -Recurse -Filter *.cs |
    Where-Object { $_.FullName -notmatch '\\(bin|obj)\\' } |
    ForEach-Object {
        $n = (Get-Content $_.FullName -Encoding UTF8 | Measure-Object -Line).Lines
        if ($n -gt $Max) {
            $over += [pscustomobject]@{ Lines = $n; Path = $_.FullName.Substring((Split-Path -Parent $Root).Length + 1) }
        }
    }

if ($over.Count -gt 0) {
    Write-Host ("行数护栏：{0} 个 .cs 超过 {1} 行" -f $over.Count, $Max) -ForegroundColor Red
    $over | Sort-Object Lines -Descending | ForEach-Object { Write-Host ("  {0,5}  {1}" -f $_.Lines, $_.Path) }
    exit 1
}

# 通过时顺带报告当前最大行数，留个可见趋势
$maxNow = 0
Get-ChildItem -Path $Root -Recurse -Filter *.cs |
    Where-Object { $_.FullName -notmatch '\\(bin|obj)\\' } |
    ForEach-Object {
        $n = (Get-Content $_.FullName -Encoding UTF8 | Measure-Object -Line).Lines
        if ($n -gt $maxNow) { $maxNow = $n }
    }
Write-Host ("行数护栏：通过（阈值 {0}，当前最大 {1}）" -f $Max, $maxNow) -ForegroundColor Green
exit 0
