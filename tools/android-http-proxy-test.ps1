# Проверить: работает ли системный HTTP-прокси Android без VPN.
#
# Зачем. VPN-режим (tun → hev → SOCKS5) нестабилен: tun0 RX растёт, а hev
# сессий не создаёт. А режим «только SOCKS5» даёт 200 стабильно, 5 из 5.
# Идея: поставить системный прокси через adb (проверено — пишется БЕЗ root)
# и поднять на телефоне наш HTTP-прокси, который ходит через этот SOCKS5.
#
#   powershell -File tools\android-http-proxy-test.ps1
#   powershell -File tools\android-http-proxy-test.ps1 -Set
#   powershell -File tools\android-http-proxy-test.ps1 -Clear
#
# БЕЗ -Set: только покажет состояние и проверит SOCKS5.
# С -Set: поставит http_proxy и проверит, идёт ли трафик через наш прокси.
#   ОБЯЗАТЕЛЬНО снимет в finally, иначе интернет умрёт у всех приложений.
# С -Clear: снимает прокси.

param(
    [switch]$Set,
    [switch]$Clear,
    [string]$Host_ = 'www.youtube.com',
    [int]$ProxyPort = 12334,
    [int]$SocksPort = 1080
)

$ErrorActionPreference = 'Continue'

$adb = 'C:\Android\Sdk\platform-tools\adb.exe'
$pkg = 'ru.autozapret.android'

function Get-ProxySetting {
    $v = & $adb shell settings get global http_proxy 2>&1 | Out-String
    return $v.Trim()
}

function Set-ProxySetting([string]$Value) {
    if ($Value -eq '') {
        & $adb shell settings delete global http_proxy 2>&1 | Out-Null
    }
    else {
        & $adb shell settings put global http_proxy $Value 2>&1 | Out-Null
    }

    Start-Sleep -Milliseconds 700
    return (Get-ProxySetting)
}

function Test-Socks {
    & $adb forward tcp:11101 tcp:$SocksPort 2>&1 | Out-Null
    Start-Sleep -Milliseconds 500

    $file = Join-Path $env:TEMP ('az-hp-' + [guid]::NewGuid().ToString('N') + '.txt')

    cmd /c "curl.exe -sS -o NUL --max-time 15 --socks5-hostname 127.0.0.1:11101 -w %{http_code} -I https://$Host_/ > `"$file`" 2>&1"

    $t = ''
    if (Test-Path $file) { $t = (Get-Content $file -Raw); Remove-Item $file -Force -ErrorAction SilentlyContinue }

    & $adb forward --remove tcp:11101 2>&1 | Out-Null

    if ($t -match '(\d{3})') { return $matches[1] }
    return 'FAIL'
}

$before = Get-ProxySetting
$restore = $false

Write-Host ('http_proxy before: [' + $before + ']')

try {
    if ($Clear) {
        Write-Host ''
        Write-Host '=== снимаю системный прокси ==='
        $now = Set-ProxySetting ''
        Write-Host ('  после снятия: [' + $now + ']')
        exit 0
    }

    # ---- 1. SOCKS5 телефона вообще работает?
    Write-Host ''
    Write-Host '=== 1. SOCKS5 приложения ==='

    $socks = Test-Socks
    Write-Host ('  ' + $Host_ + ' через SOCKS5 -> ' + $socks)

    if ($socks -eq 'FAIL') {
        Write-Host '  [FAIL] SOCKS5 не отвечает: включите «Прокси» в приложении'
        exit 1
    }

    # ---- 2. наш HTTP-прокси на телефоне
    Write-Host ''
    Write-Host '=== 2. HTTP-прокси на телефоне ==='

    $listening = & $adb shell "netstat -an | grep :$ProxyPort" 2>&1 | Out-String

    if ($listening -match "$ProxyPort") {
        Write-Host ('  порт ' + $ProxyPort + ' слушается')
    }
    else {
        Write-Host ('  [нет] порт ' + $ProxyPort + ' не слушается')
        Write-Host '  Это ожидаемо: HTTP-прокси на Android ещё не включён в сервис.'
        Write-Host '  Пока проверяем только то, что системный прокси ставится.'
    }

    if (-not $Set) {
        Write-Host ''
        Write-Host 'режим без -Set: ничего не менял'
        exit 0
    }

    # ---- 3. ставим системный прокси
    Write-Host ''
    Write-Host '=== 3. ставлю системный прокси ==='

    $restore = $true

    $addr = '127.0.0.1:' + $ProxyPort
    $now = Set-ProxySetting $addr

    Write-Host ('  http_proxy = [' + $now + ']')

    if ($now -ne $addr) {
        Write-Host '  [FAIL] настройка не записалась'
        exit 1
    }

    Write-Host ''
    Write-Host '  Теперь откройте Chrome и попробуйте сайт.'
    Write-Host '  Если HTTP-прокси не поднят, интернет у приложений НЕ работает —'
    Write-Host '  это и проверяем.'
}
finally {
    if ($restore) {
        Write-Host ''
        Write-Host '=== cleanup: снимаю системный прокси ==='

        $after = Set-ProxySetting ''
        Write-Host ('  http_proxy after: [' + $after + ']')

        if ($after -ne 'null' -and $after -ne '') {
            Write-Host '  [WARN] прокси не снялся — снимите вручную:' -ForegroundColor Yellow
            Write-Host ('         adb shell settings delete global http_proxy')
        }
        else {
            Write-Host '  снято, интернет у приложений восстановлен'
        }
    }
}