# Убирает из проекта мусор: старые сборки, временные тестовые папки, логи, дубликаты.
# Всё уходит в Корзину Windows (можно восстановить).
# Запуск:  pwsh -File tools/Clean-Workspace.ps1          — только показать, что будет удалено
#          pwsh -File tools/Clean-Workspace.ps1 -Apply   — удалить в Корзину
param([switch]$Apply)
$ErrorActionPreference = 'Stop'
$root = Split-Path -Parent $PSScriptRoot
Add-Type -AssemblyName Microsoft.VisualBasic

# НЕ трогаем: src, docs, tools, installer, deploy, evidence (в git), .git,
# .tools/dotnet, .tools/inno, .tools/browser-extension (нужны для сборки),
# .tools/server-private, .tools/account-server, .tools/github-repo, папки шрифтов, скрипты.
$targets = [System.Collections.Generic.List[string]]::new()
function Add([string]$pattern) {
    Get-ChildItem -Path (Join-Path $root $pattern) -Force -ErrorAction SilentlyContinue | ForEach-Object { $targets.Add($_.FullName) }
}

# Корень: дубликат логотипа (тот же файл, что src/DIPlayer/Assets/bulldog-logo.png)
Add 'Noir French Bulldog Mobster Cutout.png'

# dist: старые установщики, архивы и промежуточные тестовые сборки.
# Оставляем самую свежую сборку 0.4.13 (zip) и серверный пакет.
foreach ($p in 'DIPlayer-Setup-*.exe','SHA256SUMS*.txt','DIPlayer-0.4.11-*','DIPlayer-0.4.12-*') { Add "dist/$p" }
Get-ChildItem (Join-Path $root 'dist') -Directory -Filter 'DIPlayer-0.4.13-*' -ErrorAction SilentlyContinue | ForEach-Object { $targets.Add($_.FullName) }
Add 'dist/DIPlayer-0.4.13-motion-win-x64.zip'

# .tools: архивы старых деплоев, установщик Inno (уже распакован в .tools/inno), логи, выгрузки страниц
foreach ($p in '*.tar.gz','innosetup-*.exe','*.log','*-log-size.txt','*-evidence.txt',
               'album-data-*.json','album-search.json','album-page.html','album-search.html','release-data-*.json',
               'readme-preview.html','check-artifacts','release-artifacts','startup-smoke') { Add ".tools/$p" }
# .tools: одноразовые прогоны проверок и превью (папки с GUID и *-preview/*-probe/*-ready и т.п.)
$scratchDirs = Get-ChildItem (Join-Path $root '.tools') -Directory -Force | Where-Object {
    $_.Name -match '-[0-9a-f]{8}(-[0-9a-f]{4}){3}-[0-9a-f]{12}$' -or
    $_.Name -match '-[0-9a-f]{32}$' -or
    $_.Name -match '(preview|probe|ready|harness|regression|recovery|evidence|tests|check|diagnosis)(-app|-images)?$' -or
    $_.Name -match '^(activation|brand|interaction|inline-import|release|update-view|volume-release|layout|logo|rounded|polish|lyrics-ui|dark-menu|library-|tray-icon|youtube-|clip-live|backdrop-ffmpeg|discord-ready|startup-diagnosis)'
}
$keep = 'dotnet','inno','browser-extension','server-private','account-server','github-repo','coolvetica','dirty-stains','the-bold-font'
$scratchDirs | Where-Object { $keep -notcontains $_.Name } | ForEach-Object { $targets.Add($_.FullName) }

$targets = $targets | Sort-Object -Unique
$total = 0L
foreach ($t in $targets) {
    $size = if (Test-Path -LiteralPath $t -PathType Container) { (Get-ChildItem -LiteralPath $t -Recurse -File -Force -ErrorAction SilentlyContinue | Measure-Object Length -Sum).Sum } else { (Get-Item -LiteralPath $t -Force).Length }
    $total += [long]$size
    '{0,10:N1} MB  {1}' -f ($size / 1MB), $t.Substring($root.Length + 1)
}
'Итого: {0:N0} MB в {1} объектах' -f ($total / 1MB), $targets.Count

if (-not $Apply) { "`nЭто предпросмотр. Чтобы удалить в Корзину, запусти с -Apply."; return }
foreach ($t in $targets) {
    if (Test-Path -LiteralPath $t -PathType Container) {
        [Microsoft.VisualBasic.FileIO.FileSystem]::DeleteDirectory($t, 'OnlyErrorDialogs', 'SendToRecycleBin')
    } elseif (Test-Path -LiteralPath $t) {
        [Microsoft.VisualBasic.FileIO.FileSystem]::DeleteFile($t, 'OnlyErrorDialogs', 'SendToRecycleBin')
    }
}
'Готово: всё перенесено в Корзину.'
