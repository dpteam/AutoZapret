# Снять живые данные VPN-режима: куски ClientHello, сессии hev, QUIC или TCP.
#
# Зачем: агенты читают код, но не трогают телефон. Здесь снимается то,
# что видно только на устройстве. Ничего не меняет в системе, кроме
# включения/выключения VPN, и ВСЕГДА выключает его в finally.
#
#   powershell -File tools\android-vpn-capture.ps1
#
# Результат: artifacts\vpn-capture\*.txt и сводка в консоли.

param(
    [string]$Host_ = "https://www.youtube.com",
    [int]$WaitSec = 18
)

$ErrorActionPreference = 'Continue'

$adb = 'C:\Android\Sdk\platform-tools\adb.exe'
$pkg = 'ru.autozapret.android'
$out = Join-Path $PSScriptRoot '..\artifacts\vpn-capture'

New-Item -ItemType Directory -Path $out -Force | Out-Null

function Invoke-Bridge([string]$json) {
    $packed = [Convert]::ToBase64String([System.Text.Encoding]::UTF8.GetBytes($json))
    & $adb shell "am broadcast -a $pkg.INVOKE -p $pkg --es json64 $packed" 2>&1 | Out-Null
}

function Save-Logcat([string]$name) {
    $path = Join-Path $out ($name + '.txt')
    cmd /c "`"$adb`" logcat -d > `"$path`" 2>&1"
    return $path
}

function Save-Hev([string]$name) {
    $path = Join-Path $out ($name + '.hev.log')
    cmd /c "`"$adb`" shell run-as $pkg cat files/hev.log > `"$path`" 2>&1"
    return $path
}

$vpnWasOn = $false

try {
    # ---- 1. Чистый старт: hev не перезапускается в одном процессе (PITFALLS #25)
    Write-Host '[1/6] перезапуск приложения'
    & $adb shell am force-stop $pkg 2>&1 | Out-Null
    Start-Sleep -Seconds 3
    & $adb shell am start -n "$pkg/crc64e9b175a717ffbd8c.MainActivity" 2>&1 | Out-Null
    Start-Sleep -Seconds 8

    # ---- 2. Подробный лог hev
    Write-Host '[2/6] debug-лог hev'
    & $adb shell am force-stop $pkg 2>&1 | Out-Null
    Start-Sleep -Seconds 2

    $xml = "<?xml version='1.0' encoding='utf-8' standalone='yes' ?>" + "`n" +
           "<map>" + "`n" +
           "    <string name=`"hev_log`">debug</string>" + "`n" +
           "</map>" + "`n"

    $tmp = Join-Path $env:TEMP 'opencode\az-prefs.xml'
    [System.IO.File]::WriteAllText($tmp, $xml, (New-Object System.Text.UTF8Encoding($false)))

    cmd /c "`"$adb`" push `"$tmp`" /data/local/tmp/az-prefs.xml > nul 2>&1"
    cmd /c "`"$adb`" shell run-as $pkg cp /data/local/tmp/az-prefs.xml shared_prefs/autozapret.xml" 2>&1 | Out-Null

    & $adb shell am start -n "$pkg/crc64e9b175a717ffbd8c.MainActivity" 2>&1 | Out-Null
    Start-Sleep -Seconds 7

    # ---- 3. Включаем VPN
    Write-Host '[3/6] включаю VPN'
    & $adb logcat -c 2>&1 | Out-Null
    Invoke-Bridge '{"action":"vpn.toggle","enabled":true}'
    Start-Sleep -Seconds 12

    $vpnWasOn = $true

    $state = Save-Logcat 'state-on'
    $hev = Save-Hev 'hev-on'

    # ---- 4. Грузим сайт в Chrome и ловим логи
    Write-Host "[4/6] гружу $Host_"
    & $adb shell am force-stop com.android.chrome 2>&1 | Out-Null
    Start-Sleep -Seconds 2
    & $adb shell am start -a android.intent.action.VIEW -d $Host_ -p com.android.chrome 2>&1 | Out-Null

    Start-Sleep -Seconds $WaitSec

    $load = Save-Logcat 'load'
    $hevLoad = Save-Hev 'hev-load'

    # ---- 5. Что на экране
    Write-Host '[5/6] снимаю экран'
    & $adb shell uiautomator dump /sdcard/az-vpn.xml 2>&1 | Out-Null
    cmd /c "`"$adb`" shell cat /sdcard/az-vpn.xml > `"$(Join-Path $out 'screen.xml')`" 2>&1"

    # ---- 6. Сводка
    Write-Host ''
    Write-Host '=== СВОДКА ==='

    $hevText = if (Test-Path $hevLoad) { Get-Content $hevLoad -Raw } else { '' }
    $hevLines = if ($hevText) { $hevText -split "`n" } else { @() }

    Write-Host ("hev: строк {0}, tcp-сессий {1}, udp-сессий {2}, fini: {3}" -f
        $hevLines.Count,
        ($hevLines | Where-Object { $_ -match 'tcp ->' }).Count,
        ($hevLines | Where-Object { $_ -match 'udp' }).Count,
        $(if ($hevText -match 'tunnel fini') { 'ДА' } else { 'нет' }))

    $logText = if (Test-Path $load) { Get-Content $load -Raw } else { '' }
    $logLines = if ($logText) { $logText -split "`n" } else { @() }

    Write-Host ''
    Write-Host '--- куски ClientHello (это ключ: целый hello или обрывок) ---'
    $chunks = $logLines | Where-Object { $_ -match 'кусок' }
    if ($chunks) {
        $chunks | Select-Object -First 12 | ForEach-Object { Write-Host ('  ' + ($_ -replace '^.*?AutoZapret: ', '').Trim()) }
    } else {
        Write-Host '  (строк про куски нет)'
    }

    Write-Host ''
    Write-Host '--- строки движка ---'
    $eng = $logLines | Where-Object { $_ -match 'byedpi' } | Select-Object -Last 10
    if ($eng) {
        $eng | ForEach-Object { Write-Host ('  ' + ($_ -replace '^.*?byedpi: ', '').Trim()) }
    } else {
        Write-Host '  (нет)'
    }

    Write-Host ''
    Write-Host '--- счётчики ---'
    $cnt = $logLines | Where-Object { $_ -match 'соединений' }
    if ($cnt) { $cnt | ForEach-Object { Write-Host ('  ' + ($_ -replace '^.*?AutoZapret: ', '').Trim()) } }

    Write-Host ''
    Write-Host "файлы: $out"
}
finally {
    # ---- всегда выключаем VPN и убираем свой отладочный ключ
    Write-Host ''
    Write-Host '[cleanup] выключаю VPN и убираю debug-лог'

    if ($vpnWasOn) {
        Invoke-Bridge '{"action":"vpn.toggle","enabled":false}'
        Start-Sleep -Seconds 8
    }

    & $adb shell am force-stop $pkg 2>&1 | Out-Null
    cmd /c "`"$adb`" shell run-as $pkg rm -f shared_prefs/autozapret.xml" 2>&1 | Out-Null
    & $adb forward --remove-all 2>&1 | Out-Null

    $tun = & $adb shell ifconfig tun0 2>&1
    Write-Host ("  tun0: {0}" -f $(if (($tun -join ' ') -match 'inet addr') { 'ЕЩЁ ЕСТЬ' } else { 'нет' }))
}
