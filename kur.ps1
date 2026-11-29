# ClaudeRevit kurulum betigi
# 1) Revit eklentisini derler (.NET 10 SDK)
# 2) Revit 2027 eklenti tanim dosyasini (.addin) yazar
# 3) Claude Desktop ayarina 'claude-revit' koprusunu ekler (once yedek alir)

# -NoBuild: derleme yapma, bin\ClaudeRevit.dll hazır (laptop: .NET SDK gerekmez)
param([switch]$NoBuild)
$ErrorActionPreference = 'Stop'
$root     = $PSScriptRoot
$revitDir = 'C:\Program Files\Autodesk\Revit 2027'
$addinId  = '0110af73-ff0f-4a80-8f02-f4db8249f8f1'

function Step($t) { Write-Host ''; Write-Host "== $t" -ForegroundColor Cyan }
function Ok($t)   { Write-Host "   OK  $t" -ForegroundColor Green }
function Fail($t) { Write-Host ''; Write-Host "HATA: $t" -ForegroundColor Red; exit 1 }

Write-Host 'ClaudeRevit kurulumu' -ForegroundColor White

# ---------------------------------------------------------------- 1. kontroller
Step 'Kontroller'

if (-not $NoBuild) {
if (-not (Get-Command dotnet -ErrorAction SilentlyContinue)) {
    Fail '.NET bulunamadi. .NET 10 SDK kurun: https://dotnet.microsoft.com/download/dotnet/10.0'
}
$sdks = & dotnet --list-sdks 2>$null
if (-not ($sdks | Where-Object { $_ -match '^10\.' })) {
    Fail '.NET 10 SDK kurulu degil (sadece calisma zamani var). Indir: https://dotnet.microsoft.com/download/dotnet/10.0  ->  SDK, Windows x64 Installer'
}
Ok ".NET SDK: $(($sdks | Where-Object { $_ -match '^10\.' } | Select-Object -Last 1))"
}

if (-not (Test-Path (Join-Path $revitDir 'RevitAPI.dll'))) { Fail "RevitAPI.dll bulunamadi: $revitDir" }
Ok "Revit 2027: $revitDir"

$node = (Get-Command node -ErrorAction SilentlyContinue).Source
if (-not $node) { Fail 'Node.js bulunamadi. https://nodejs.org adresinden LTS surumunu kurun.' }
Ok "Node.js: $node ($(& node --version))"

while (Get-Process -Name Revit -ErrorAction SilentlyContinue) {
    Write-Host "   Revit acik. Lutfen Revit'i kapatin, sonra Enter'a basin..." -ForegroundColor Yellow
    [void](Read-Host)
}
while (Get-Process -Name claude -ErrorAction SilentlyContinue) {
    Write-Host '   Claude acik. Sistem tepsisinden Claude > Quit ile tamamen kapatin, sonra Enter...' -ForegroundColor Yellow
    [void](Read-Host)
}
Ok 'Revit ve Claude kapali'

# ---------------------------------------------------------------- 2. derleme
Step 'Eklenti derleniyor (ilk seferde 1-2 dakika surebilir)'
$bin = Join-Path $root 'bin'
if ($NoBuild) { Ok 'derleme atlandi (-NoBuild)' } else {
& dotnet build (Join-Path $root 'src\ClaudeRevit.csproj') -c Release -o $bin "-p:RevitDir=$revitDir" -nologo -v:minimal
if ($LASTEXITCODE -ne 0) { Fail 'Derleme basarisiz. Yukaridaki hata mesajini Claude''a gonderin.' }
}
$dll = Join-Path $bin 'ClaudeRevit.dll'
if (-not (Test-Path $dll)) { Fail "Derleme bitti ama $dll yok." }
Ok $dll

# ---------------------------------------------------------------- 3. .addin dosyasi
Step 'Revit 2027 eklenti tanimi yaziliyor'
$addinDir = Join-Path $env:APPDATA 'Autodesk\Revit\Addins\2027'
New-Item -ItemType Directory -Force -Path $addinDir | Out-Null
$addinXml = @"
<?xml version="1.0" encoding="utf-8"?>
<RevitAddIns>
  <AddIn Type="Application">
    <Name>ClaudeRevit</Name>
    <Assembly>$dll</Assembly>
    <AddInId>$addinId</AddInId>
    <FullClassName>ClaudeRevit.App</FullClassName>
    <VendorId>CLAUDEREVIT</VendorId>
    <VendorDescription>ClaudeRevit - Claude MCP bridge</VendorDescription>
  </AddIn>
</RevitAddIns>
"@
$addinPath = Join-Path $addinDir 'ClaudeRevit.addin'
[System.IO.File]::WriteAllText($addinPath, $addinXml, (New-Object System.Text.UTF8Encoding $false))
Ok $addinPath

# ---------------------------------------------------------------- 4. Claude ayari
Step 'Claude Desktop ayari guncelleniyor'
$bridge = Join-Path $root 'bridge\revit-bridge.js'

# Claude Desktop'un GERCEKTEN okudugu klasoru bul. Olasi yerler:
#   %LOCALAPPDATA%\Claude-Data\claude_<paket>\           (yeni surumler; README.txt burada)
#   %LOCALAPPDATA%\Packages\Claude_*\LocalCache\Roaming\Claude\   (MSIX sanal klasoru)
#   %APPDATA%\Claude\                                    (eski surumler; artik sadece kalinti olabilir)
# Hangisinde Claude'un kendi dosyalari (config.json / Preferences / Local State) en yeniyse o kullaniliyor demektir.
$cands = @()
$dataRoot = Join-Path $env:LOCALAPPDATA 'Claude-Data'
if (Test-Path $dataRoot) { $cands += Get-ChildItem $dataRoot -Directory -ErrorAction SilentlyContinue | ForEach-Object FullName }
$pkgRoot = Join-Path $env:LOCALAPPDATA 'Packages'
if (Test-Path $pkgRoot) {
    $cands += Get-ChildItem $pkgRoot -Directory -Filter 'Claude*' -ErrorAction SilentlyContinue |
              ForEach-Object { Join-Path $_.FullName 'LocalCache\Roaming\Claude' } | Where-Object { Test-Path $_ }
}
$cands += Join-Path $env:APPDATA 'Claude'

$best = $null; $bestTime = [datetime]::MinValue
foreach ($d in $cands) {
    foreach ($f in 'config.json', 'Preferences', 'Local State') {
        $p = Join-Path $d $f
        if (Test-Path $p) {
            $t = (Get-Item $p).LastWriteTime
            if ($t -gt $bestTime) { $bestTime = $t; $best = $d }
        }
    }
}
if (-not $best) {
    $best = Join-Path $env:APPDATA 'Claude'
    Write-Host "   Claude veri klasoru bulunamadi (Claude hic acilmamis olabilir). Varsayilan: $best" -ForegroundColor Yellow
}
$cfgPath = Join-Path $best 'claude_desktop_config.json'
New-Item -ItemType Directory -Force -Path $best | Out-Null

if (Test-Path $cfgPath) {
    $backup = "$cfgPath.yedek-$(Get-Date -Format yyyyMMdd-HHmmss)"
    Copy-Item $cfgPath $backup
    Ok "Yedek: $backup"
}

# JSON'u Node ile duzenle: diger tum anahtarlar oldugu gibi kalir (PowerShell 5.1 ConvertTo-Json diziler/Turkce karakterlerde sorun cikarabiliyor).
$js = @'
const fs = require('fs');
const [file, nodeExe, bridge] = process.argv.slice(2);
let cfg = {};
if (fs.existsSync(file)) {
  const t = fs.readFileSync(file, 'utf8').replace(/^﻿/, '');
  if (t.trim()) cfg = JSON.parse(t);
}
if (!cfg.mcpServers || typeof cfg.mcpServers !== 'object') cfg.mcpServers = {};
cfg.mcpServers['claude-revit'] = { command: nodeExe, args: [bridge] };
fs.writeFileSync(file, JSON.stringify(cfg, null, 2), 'utf8');
'@
$jsFile = Join-Path $env:TEMP 'claude-revit-config.js'
[System.IO.File]::WriteAllText($jsFile, $js, (New-Object System.Text.UTF8Encoding $false))
& $node $jsFile $cfgPath $node $bridge
if ($LASTEXITCODE -ne 0) { Fail "Claude ayar dosyasi guncellenemedi ($cfgPath). Dosya bozuksa yedekten geri alin." }
Remove-Item $jsFile -ErrorAction SilentlyContinue
Ok $cfgPath

# ---------------------------------------------------------------- bitti
Write-Host ''
Write-Host 'Kurulum tamam.' -ForegroundColor Green
Write-Host '  1) Claude uygulamasini acin.'
Write-Host "  2) Revit 2027'yi acin. Guvenlik penceresi cikarsa 'Always Load' secin."
Write-Host '  3) Bir proje acin ve Claude sohbetine "hazir" yazin.'
