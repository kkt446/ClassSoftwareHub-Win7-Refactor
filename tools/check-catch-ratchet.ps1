# 空吞 catch 棘轮守卫：src 下 `catch {}`（含无参 `catch { }` / 带参空体）总数
# 只允许减少，不允许增加。基线记在 tools/catch-ratchet.txt（一个整数）。
# 退出码：0 = 当前 <= 基线（若更低，提示可下调基线）；1 = 超过基线（新增空吞，应改）。
# 用法：pwsh tools/check-catch-ratchet.ps1
param(
    [string]$Root = ""
)
$ErrorActionPreference = 'Stop'

$repo = Split-Path -Parent $PSScriptRoot            # tools/ 上一级 = 仓库根
if ([string]::IsNullOrEmpty($Root)) { $Root = Join-Path $repo 'src' }

$baselineFile = Join-Path $PSScriptRoot 'catch-ratchet.txt'
if (-not (Test-Path $baselineFile)) {
    Write-Host "棘轮基线文件缺失：$baselineFile" -ForegroundColor Red
    exit 2
}
[int]$baseline = (Get-Content $baselineFile -Raw).Trim()

$pattern = 'catch\s*(\([^)]*\))?\s*\{\s*\}'
$count = 0
$perFile = @{}
Get-ChildItem -Path $Root -Recurse -Filter *.cs |
    Where-Object { $_.FullName -notmatch '\\(bin|obj)\\' } |
    ForEach-Object {
        $m = [regex]::Matches((Get-Content $_.FullName -Raw -Encoding UTF8), $pattern).Count
        if ($m -gt 0) { $count += $m; $perFile[$_.FullName.Substring($repo.Length + 1)] = $m }
    }

Write-Host ("空吞 catch：当前 {0}｜基线 {1}" -f $count, $baseline)
if ($count -le $baseline) {
    if ($count -lt $baseline) {
        Write-Host ("低于基线 {0} 处 —— 建议把 tools/catch-ratchet.txt 下调到 {1}（棘轮单向收紧）" -f ($baseline - $count), $count) -ForegroundColor Green
    } else {
        Write-Host "棘轮通过（无新增空吞）" -ForegroundColor Green
    }
    exit 0
}

# 超了：按文件列出来，方便定位是谁引入的
Write-Host ("超过基线 {0} 处：新增的空吞 catch 必须改掉（加日志 / 注释说明为何可以不记）" -f ($count - $baseline)) -ForegroundColor Red
$perFile.GetEnumerator() | Sort-Object Value -Descending | Select-Object -First 25 |
    ForEach-Object { Write-Host ("  {0,4}  {1}" -f $_.Value, $_.Key) }
exit 1
