<#
    deploy-to-ninjatrader.ps1
    Копирует исходники индикаторов из репозитория в папку NinjaTrader, где платформа
    их сама компилирует в NinjaTrader.Custom.dll.

    Нативный поток разработки NinjaTrader:
      1. редактируем .cs здесь, в репозитории (единственный источник правды);
      2. запускаем этот скрипт — он зеркалит .cs в bin\Custom\Indicators\NinjaStudies;
      3. в NinjaScript Editor жмём Compile (F5) — NinjaTrader пересобирает NinjaTrader.Custom.dll.

    Использование:
      powershell -ExecutionPolicy Bypass -File .\deploy-to-ninjatrader.ps1
      # необязательно: -NinjaUserDir "D:\Docs\NinjaTrader 8"
#>

param(
    [string]$NinjaUserDir = "$env:USERPROFILE\Documents\NinjaTrader 8"
)

$ErrorActionPreference = "Stop"

$srcRoot = Join-Path $PSScriptRoot "indicators"
$dstRoot = Join-Path $NinjaUserDir "bin\Custom\Indicators"

if (-not (Test-Path $srcRoot)) { throw "Не найден каталог исходников: $srcRoot" }
if (-not (Test-Path (Join-Path $NinjaUserDir 'bin\Custom'))) {
    throw "Не найдена папка NinjaTrader: $NinjaUserDir (укажи -NinjaUserDir)"
}

New-Item -ItemType Directory -Force -Path $dstRoot | Out-Null

# Полное зеркало: сначала чистим целевую папку, затем копируем все .cs с сохранением подпапок (вкл. Common\).
Get-ChildItem -Path $dstRoot -Recurse -Filter *.cs -ErrorAction SilentlyContinue | Remove-Item -Force

$files = Get-ChildItem -Path $srcRoot -Recurse -Filter *.cs
foreach ($f in $files) {
    $rel = $f.FullName.Substring($srcRoot.Length).TrimStart('\')
    $dst = Join-Path $dstRoot $rel
    New-Item -ItemType Directory -Force -Path (Split-Path $dst) | Out-Null
    Copy-Item $f.FullName $dst -Force
    Write-Host "  -> $rel"
}

Write-Host ""
Write-Host "Скопировано файлов: $($files.Count)"
Write-Host "Цель: $dstRoot"
Write-Host "Теперь в NinjaScript Editor нажми Compile (F5)."
