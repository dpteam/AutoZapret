# Сборка и установка Android-приложения — ОДНОЙ командой, под блокировкой.
#
# Зачем блокировка. Несколько агентов работают параллельно, и каждый хочет
# собрать и поставить. `dotnet build` пишет в общий `obj/` и `bin/`, поэтому
# два одновременных прогона портят друг другу сборку (симптом: «файл занят»
# или APK на 0 байт), а два `adb install` подряд оставляют на телефоне не тот
# билд. Блокировка — каталог, который создаётся атомарно: `New-Item` падает,
# если каталог уже есть.
#
#   powershell -File tools\android-ci.ps1            # собрать и поставить
#   powershell -File tools\android-ci.ps1 -NoInstall # только собрать
#   powershell -File tools\android-ci.ps1 -Restart   # собрать, поставить, запустить
#
# Код возврата 0 — успех. Всё, что нужно агенту, печатается в конце.

param(
    [switch]$NoInstall,
    [switch]$Restart,
    [int]$LockTimeoutSec = 900
)

$ErrorActionPreference = 'Stop'

$root = Split-Path -Parent (Split-Path -Parent $MyInvocation.MyCommand.Path)
$lock = Join-Path $env:TEMP 'opencode\az-android-build.lock'

New-Item -ItemType Directory -Path (Split-Path -Parent $lock) -Force | Out-Null

$deadline = (Get-Date).AddSeconds($LockTimeoutSec)
$acquired = $false

while (-not $acquired) {
    try {
        New-Item -ItemType Directory -Path $lock -ErrorAction Stop | Out-Null
        $acquired = $true
    }
    catch {
        if ((Get-Date) -gt $deadline) {
            Write-Host "[FAIL] не дождался блокировки сборки за $LockTimeoutSec с: $lock"
            Write-Host "        Если зависла чужая сборка, удалите каталог вручную."
            exit 3
        }

        Start-Sleep -Seconds 5
    }
}

try {
    $env:ANDROID_HOME = 'C:\Android\Sdk'
    $env:ANDROID_SDK_ROOT = 'C:\Android\Sdk'
    $env:JAVA_HOME = 'C:\Program Files\Zulu\zulu-21\'

    $proj = Join-Path $root 'android\AutoZapret.Android\AutoZapret.Android.csproj'

    $out = & dotnet build $proj -c Debug -v minimal --nologo `
                -p:AndroidSdkDirectory=C:\Android\Sdk 2>&1
    $code = $LASTEXITCODE

    if ($code -ne 0) {
        $out | Select-String -Pattern ': error ' | Select-Object -First 10 |
            ForEach-Object { Write-Host "  $($_.Line.Trim())" }
        Write-Host "[FAIL] сборка Android: $code"
        exit 1
    }

    $warn = @($out | Select-String -Pattern ': warning ' | ForEach-Object { $_.Line.Trim() } | Sort-Object -Unique)

    Write-Host "[ok]   сборка Android"

    if ($warn.Count -gt 0) {
        Write-Host "       предупреждений: $($warn.Count)"
        $warn | Select-Object -First 5 | ForEach-Object { Write-Host "       $_" }
    }

    $apk = Join-Path $root 'android\AutoZapret.Android\bin\Debug\net10.0-android\ru.autozapret.android-Signed.apk'

    if (-not (Test-Path $apk)) {
        Write-Host "[FAIL] APK не найден: $apk"
        exit 1
    }

    Write-Host "       APK: $([int]((Get-Item $apk).Length / 1KB)) КБ"

    & (Join-Path $PSScriptRoot 'check-android-apk.ps1') -Apk $apk
    if ($NoInstall) { exit 0 }

    $adb = 'C:\Android\Sdk\platform-tools\adb.exe'

    if (-not (Test-Path $adb)) { $adb = (Get-Command adb -ErrorAction SilentlyContinue).Source }

    if (-not $adb) {
        Write-Host "[FAIL] adb не найден"
        exit 1
    }

    $devices = @(& $adb devices 2>&1 | Select-String -Pattern '\sdevice$')

    if ($devices.Count -eq 0) {
        Write-Host "[FAIL] ни одного устройства: adb devices пуст"
        exit 1
    }

    # adb пишет прогресс в stderr («Serving...», «All files should be loaded»),
    # а $ErrorActionPreference = 'Stop' превращает это в terminating error и
    # обрывает скрипт на успешной установке. Глушим только на время вызова.
    $savedEap = $ErrorActionPreference
    $ErrorActionPreference = 'Continue'

    try {
        $install = & $adb install -r $apk 2>&1
        $installCode = $LASTEXITCODE
    }
    finally {
        $ErrorActionPreference = $savedEap
    }

    if ($installCode -ne 0 -or ($install -join ' ') -notmatch 'Success') {
        $install | ForEach-Object { Write-Host "  $_" }
        Write-Host "[FAIL] установка: $installCode"
        exit 1
    }

    Write-Host "[ok]   установлено на телефон"

    if ($Restart) {
        $ErrorActionPreference = 'Continue'

        try {
            & $adb shell am force-stop ru.autozapret.android 2>&1 | Out-Null
            & $adb shell am start -n ru.autozapret.android/crc64e9b175a717ffbd8c.MainActivity 2>&1 | Out-Null
        }
        finally {
            $ErrorActionPreference = $savedEap
        }

        Start-Sleep -Seconds 4

        $ErrorActionPreference = 'Continue'

        try { $pid_ = (& $adb shell pidof ru.autozapret.android 2>&1) -join '' }
        finally { $ErrorActionPreference = $savedEap }

        if ($pid_.Trim().Length -eq 0) {
            Write-Host "[FAIL] приложение не запустилось после установки"
            exit 1
        }

        Write-Host "[ok]   приложение запущено, pid $($pid_.Trim())"
    }

    exit 0
}
finally {
    if ($acquired) {
        Remove-Item $lock -Recurse -Force -ErrorAction SilentlyContinue
    }
}
