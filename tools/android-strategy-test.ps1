# Тест техник на Android через НАСТОЯЩИЙ движок (ciadpi), а не через свой разрез.
#
# Зачем отдельный скрипт. Встроенный подбор (NetworkTuner) поднимает свой
# Socks5Proxy и НЕ выставляет ForwardPort, то есть проверяет наш собственный
# разрез на сокете. А приложение при Fake=true работает через ciadpi. Замерено:
# свой разрез проваливает все 14 вариантов, ciadpi открывает youtube за 0.36 с.
# Поэтому здесь техника ставится в настройки и проверяется через SOCKS5
# телефона — ровно тот путь, которым ходит человек в режиме «только прокси».
#
#   powershell -File tools\android-strategy-test.ps1
#   powershell -File tools\android-strategy-test.ps1 -Techniques fake8,split1
#
# Ничего не удаляет и не чистит. В конце возвращает прежнюю технику.

param(
    [string[]]$Techniques = @('off','split1','split2','multisplit','disorder','oob','disorder-oob','fake8','fake-split','fake-disorder'),
    [string[]]$Targets = @('www.youtube.com','discord.com','i.ytimg.com'),
    [int]$Attempts = 2,
    [int]$TimeoutSec = 10,
    [int]$LocalPort = 18081
)

$ErrorActionPreference = 'Continue'

$adb = 'C:\Android\Sdk\platform-tools\adb.exe'
$pkg = 'ru.autozapret.android'
$out = Join-Path $PSScriptRoot '..\artifacts\android-strategy-test'

New-Item -ItemType Directory -Path $out -Force | Out-Null

function Bridge([string]$json) {
    $packed = [Convert]::ToBase64String([System.Text.Encoding]::UTF8.GetBytes($json))
    & $adb shell "am broadcast -a $pkg.INVOKE -p $pkg --es json64 $packed" 2>&1 | Out-Null
}

function Logcat([string]$name) {
    $path = Join-Path $out ($name + '.txt')
    cmd /c "`"$adb`" logcat -d > `"$path`" 2>&1"
    return (Get-Content $path -Raw -ErrorAction SilentlyContinue)
}

# Один замер через SOCKS5 телефона. Имя передаём как имя: движок резолвит сам,
# и именно так он попадает на рабочий адрес (проверено: по имени 200, по
# конкретному IP часть адресов мертва).
function Test-Target([string]$host_) {
    $file = Join-Path $env:TEMP ('az-st-' + [guid]::NewGuid().ToString('N') + '.txt')

    cmd /c "curl.exe -sS -o NUL --max-time $TimeoutSec --socks5-hostname 127.0.0.1:$LocalPort -w `"%{http_code}`" -I https://$host_/ > `"$file`" 2>&1"

    $text = (Get-Content $file -Raw -ErrorAction SilentlyContinue)
    Remove-Item $file -Force -ErrorAction SilentlyContinue

    if (-not $text) { return @{ ok = $false; code = '---' } }

    $t = $text.Trim()

    if ($t -match '^(\d{3})') {
        $code = $matches[1]

        # 451 — блок по закону, не DPI. 5xx — вина сервера, TLS прошёл.
        # 403/404 — TLS прошёл, сервер ответил: это успех обхода.
        if ($code -eq '000') { return @{ ok = $false; code = $code } }

        return @{ ok = $true; code = $code }
    }

    if ($t -match 'timed out') { return @{ ok = $false; code = 'TO' } }
    if ($t -match 'reset') { return @{ ok = $false; code = 'RST' } }
    if ($t -match 'cannot complete SOCKS5') { return @{ ok = $false; code = 'S5' } }

    return @{ ok = $false; code = 'ERR' }
}

$savedTechnique = ''
$proxyWasOn = $false
$results = New-Object System.Collections.ArrayList

try {
    Write-Host '=== подготовка ==='

    # Запоминаем прежнюю технику, чтобы вернуть.
    cmd /c "`"$adb`" shell run-as $pkg cat shared_prefs/autozapret.xml > `"$(Join-Path $out 'prefs-before.xml')`" 2>&1"
    $prefs = Get-Content (Join-Path $out 'prefs-before.xml') -Raw -ErrorAction SilentlyContinue

    if ($prefs -match '<string name="technique">([^<]*)</string>') { $savedTechnique = $matches[1] }
    Write-Host ('  прежняя техника: [' + $savedTechnique + ']')

    # Режим «только прокси»: без VPN, чтобы не мешал tun и не рвался при смене техники.
    Write-Host '  включаю режим «только прокси»'
    Bridge '{"action":"proxy.toggle","enabled":true}'
    Start-Sleep -Seconds 8

    $proxyWasOn = $true

    & $adb forward ("tcp:" + $LocalPort) tcp:1080 2>&1 | Out-Null
    Start-Sleep -Seconds 2

    $probe = Test-Target 'example.com'

    if (-not $probe.ok) {
        Write-Host ('  [FAIL] прокси не отвечает: ' + $probe.code)
        throw 'proxy not answering'
    }

    Write-Host '  прокси отвечает'
    Write-Host ''
    Write-Host ('{0,-16} {1,-20} {2,-8} {3}' -f 'ТЕХНИКА', 'ЦЕЛЬ', 'КОД', 'ИТОГ')

    foreach ($tech in $Techniques) {
        # Ставим технику и перезапускаем прокси, иначе движок останется старым.
        Bridge ('{"action":"settings.set","technique":"' + $tech + '"}')
        Start-Sleep -Seconds 2

        Bridge '{"action":"proxy.toggle","enabled":false}'
        Start-Sleep -Seconds 3
        Bridge '{"action":"proxy.toggle","enabled":true}'
        Start-Sleep -Seconds 6

        # Проверяем, что движок действительно поднялся с новыми флагами.
        $log = Logcat ('tech-' + $tech)
        $line = ($log -split "`n" | Where-Object { $_ -match 'byedpi запущен' } | Select-Object -Last 1)
        $flags = if ($line) { ($line -replace '^.*?byedpi запущен на ', '').Trim() } else { 'нет строки' }

        $passed = 0

        foreach ($tgt in $Targets) {
            $okCount = 0
            $lastCode = '---'

            for ($i = 1; $i -le $Attempts; $i++) {
                $r = Test-Target $tgt
                $lastCode = $r.code
                if ($r.ok) { $okCount++ }
            }

            $ok = ($okCount -ge 1)
            if ($ok) { $passed++ }

            Write-Host ('{0,-16} {1,-20} {2,-8} {3}' -f
                $(if ($tgt -eq $Targets[0]) { $tech } else { '' }),
                $tgt, $lastCode, $(if ($ok) { 'ok ' + $okCount + '/' + $Attempts } else { 'нет' }))
        }

        [void]$results.Add(@{ tech = $tech; flags = $flags; passed = $passed; total = $Targets.Count })

        Write-Host ('                 флаги: ' + $flags)
        Write-Host ''
    }
}
catch {
    Write-Host ('[FAIL] ' + $_.Exception.Message)
}
finally {
    Write-Host '=== итог ==='
    Write-Host ''
    Write-Host ('{0,-16} {1,-10} {2}' -f 'ТЕХНИКА', 'ПРОШЛО', 'ФЛАГИ ДВИЖКА')

    foreach ($r in ($results | Sort-Object { -$_.passed })) {
        Write-Host ('{0,-16} {1,-10} {2}' -f $r.tech, ($r.passed.ToString() + '/' + $r.total), $r.flags)
    }

    Write-Host ''

    # Возвращаем прежнюю технику и гасим прокси.
    if ($savedTechnique) {
        Bridge ('{"action":"settings.set","technique":"' + $savedTechnique + '"}')
        Write-Host ('  техника возвращена: ' + $savedTechnique)
    }

    if ($proxyWasOn) {
        Bridge '{"action":"proxy.toggle","enabled":false}'
        Write-Host '  режим «только прокси» выключен'
    }

    & $adb forward --remove ("tcp:" + $LocalPort) 2>&1 | Out-Null

    Write-Host ('  артефакты: ' + $out)
}
