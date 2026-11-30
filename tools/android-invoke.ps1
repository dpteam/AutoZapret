# Вызвать действие моста через adb и напечатать результат из logcat.
#
# ТРИ УРОВНЯ, ГДЕ ЛОМАЮТСЯ КАВЫЧКИ — и почему здесь файл.
#
#   1. внешняя оболочка (PowerShell или cmd) режет `"` в аргументе;
#   2. `adb shell` передаёт строку в `sh`, который снимает свои кавычки;
#   3. `am broadcast` разбирает аргументы собственным парсером и понимает
#      часть JSON как URI — в журнале видно `Intent { ... dat="host": ... }`.
#
# Проверено: при передаче JSON строкой через `--es json` до приложения доходит
# `{action:relay.test,relay:}` — без единой кавычки, и оно честно отвечает
# «не разобрать JSON». Base64 помогает только от третьего уровня: первые два
# успевают исказить уже сам аргумент.
#
# Поэтому JSON читается из ФАЙЛА на хосте и уходит в base64 внутри скрипта, где
# кавычки уже никто не трогает.
#
#   tools\android-invoke.ps1 -JsonFile "$env:TEMP\opencode\action.json"
#   tools\android-invoke.ps1 -Json '{"action":"diag.targets"}'   # без кавычек в значениях

param(
    [string]$Json = "",
    [string]$JsonFile = "",
    [int]$WaitSec = 30,
    [switch]$Quiet
)

$ErrorActionPreference = 'Stop'

$adb = 'C:\Android\Sdk\platform-tools\adb.exe'
$pkg = 'ru.autozapret.android'

if ($JsonFile.Length -gt 0) {
    if (-not (Test-Path $JsonFile)) {
        Write-Host "[FAIL] нет файла: $JsonFile"
        exit 2
    }

    $Json = [System.IO.File]::ReadAllText($JsonFile, [System.Text.Encoding]::UTF8)
}

$Json = $Json.Trim()

if ($Json.Length -eq 0) {
    Write-Host '[FAIL] пустой JSON: укажите -Json или -JsonFile'
    exit 2
}

$packed = [Convert]::ToBase64String([System.Text.Encoding]::UTF8.GetBytes($Json))

$ErrorActionPreference = 'Continue'

& $adb logcat -c 2>&1 | Out-Null

$out = & $adb shell "am broadcast -a $pkg.INVOKE -p $pkg --es json64 '$packed'" 2>&1

if (-not $Quiet) {
    Write-Host '--- broadcast ---'
    $out | ForEach-Object { Write-Host "  $_" }
}

Start-Sleep -Seconds $WaitSec

$logs = & $adb logcat -d 2>&1

$ErrorActionPreference = 'Stop'

$ours = @($logs | Select-String -Pattern 'AutoZapret:' | Select-Object -Last 40)

if (-not $Quiet) {
    Write-Host '--- logcat ---'

    if ($ours.Count -eq 0) {
        Write-Host '  (строк AutoZapret нет: буфер прокрутился или приложение не ответило)' -ForegroundColor Yellow
    }

    foreach ($line in $ours) {
        Write-Host ('  ' + ([string]$line.Line -replace '^.*?AutoZapret: ', ''))
    }
}
