# 从 Windows 用户/系统字体目录复制 MiSans + 书法字体到 ui/fonts/
# 用法：powershell -File scripts/fetch_misans.ps1
# 字体文件较大且因授权不入库，需本地放置。书法字体(隶书/楷书)若本机未装，
# 可从 https://fonts.alimama.cn/ 免费下载「阿里妈妈刀隶体」「阿里妈妈东方大楷」放入 ui\fonts\，
# 文件名分别为 Lishu-DaoLi.ttf / Kai-DongfangDakai.ttf。未放置时这两个字体自动回退系统描摹。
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
# 书法字体：从本机已安装的阿里妈妈字体复制（可选，缺了会自动回退系统描摹）
$calligraphy = @(
  @{ src = "阿里妈妈刀隶体-Regular.ttf";   out = "Lishu-DaoLi.ttf" },
  @{ src = "阿里妈妈东方大楷_Regular.ttf"; out = "Kai-DongfangDakai.ttf" }
)
foreach ($c in $calligraphy) {
  $out = Join-Path $dest $c.out
  if (Test-Path $out) { Write-Host "have  $($c.out)"; continue }
  foreach ($d in $srcDirs) {
    $p = Join-Path $d $c.src
    if (Test-Path $p) { Copy-Item $p $out; Write-Host "copy  $($c.out)  <- $p"; break }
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
