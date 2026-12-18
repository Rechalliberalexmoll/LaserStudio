# 从 Windows 用户/系统字体目录复制 MiSans 到 ui/fonts/
# 用法：powershell -File scripts/fetch_misans.ps1
$ErrorActionPreference = "Stop"
$repo = Split-Path $PSScriptRoot -Parent
$dest = Join-Path $repo "ui\fonts"
New-Item -ItemType Directory -Force -Path $dest | Out-Null

$weights = @("ExtraLight","Light","Normal","Regular","Medium","Demibold","Semibold","Bold","Heavy")
$srcDirs = @(
  (Join-Path $env:LOCALAPPDATA "Microsoft\Windows\Fonts"),
  (Join-Path $env:WINDIR "Fonts")
)
$missing = @()
foreach ($w in $weights) {
  $name = "MiSans-$w.ttf"
  $out = Join-Path $dest $name
  if (Test-Path $out) { Write-Host "have  $name"; continue }
  $found = $null
  foreach ($d in $srcDirs) {
    $p = Join-Path $d $name
    if (Test-Path $p) { $found = $p; break }
  }
  if ($found) {
    Copy-Item $found $out
    Write-Host "copy  $name  <- $found"
  } else {
    $missing += $name
    Write-Host "MISS  $name"
  }
}
if ($missing.Count) {
  Write-Host ""
  Write-Host "未找到：$($missing -join ', ')"
  Write-Host "可从 https://hyperos.mi.com/font/ 下载 MiSans 后放入 ui\fonts\"
  exit 1
}
Write-Host ""
Write-Host "OK -> $dest"
