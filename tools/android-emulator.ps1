# Эмулятор Android для проверок, которые не требуют реального DPI.
#
# ЧТО ЭМУЛЯТОР ЛОВИТ И ЧЕГО НЕ ЛОВИТ — прочитать до того, как поверить
# результату.
#
# Ловит (и это половина наших граблей):
#   * падения при старте: JNI_OnLoad в libhev -> SIGABRT, .so без PT_INTERP
#     -> SIGSEGV при «успешном» ProcessBuilder.Start();
#   * VpnService: TUN, маршруты, protect(fd), отсутствие default-маршрута
#     при addDisallowedApplication;
#   * DNS: mapdns, fake-ip, резолв через туннель;
#   * жизненный цикл: уведомление после StopForeground, ANR на Join,
#     плитка в шторке, поворот;
#   * мост и WebView: postMessage, скрытые падения обработчиков;
#   * logcat без телефона под рукой и с воспроизводимым состоянием.
#
# НЕ ловит:
#   * САМ ОБХОД. Эмулятор не имеет bridged-сети: трафик гостя идёт через
#     QEMU user-mode NAT (slirp), то есть TCP-соединение гостя терминируется
#     на хосте и открывается заново из стека Windows. Разрез ClientHello
#     внутри гостя до провода НЕ доходит, DPI видит сегментацию хост-машины.
#     Поэтому «в эмуляторе всё открылось» не значит ничего, а «не открылось»
#     может значить блокировку хоста;
#   * arm64-специфику: эмулятор x86_64, телефон arm64. Наши .so для x86_64
#     собраны, но это другой машинный код.
#
# Запуск:
#   powershell -File tools\android-emulator.ps1 -Start          # поднять и дождаться загрузки
#   powershell -File tools\android-emulator.ps1 -Start -Install # плюс поставить APK
#   powershell -File tools\android-emulator.ps1 -Stop
#   powershell -File tools\android-emulator.ps1 -Status

param(
    [switch]$Start,
    [switch]$Stop,
    [switch]$Status,
    [switch]$Install,
    [switch]$Wipe,
    [string]$Name = 'az36',
    [int]$BootTimeoutSec = 420,
    # swiftshader_indirect — рисовать на CPU (работает на RDP и без драйвера);
    # auto/host — если есть аппаратный OpenGL и нужна скорость.
    [string]$Gpu = 'swiftshader_indirect',
    [switch]$ShowKernel,
    [switch]$NoWindow
)

$ErrorActionPreference = 'Continue'

$root = (Resolve-Path (Join-Path $PSScriptRoot '..')).Path

$sdk     = 'C:\Android\sdk'
$emulator = Join-Path $sdk 'emulator\emulator.exe'
$adb      = Join-Path $sdk 'platform-tools\adb.exe'
$avdmanager = Join-Path $sdk 'cmdline-tools\12.0\bin\avdmanager.bat'

# AVD — на NVMe, а не «где больше места» и не на любой SSD.
#
# Замерено 14.12.2026 на этой машине. Сначала AVD был положен на V:
# (HGST HUS726060ALE614, 5.5 ТБ, механический HDD) — места там 140 ГБ.
# Эмулятор не загружался: `apexd` разжимал каждый compressed APEX по
# 7 секунд (`Processing compressed APEX /system/apex/com.android.tethering.capex`
# -> следующая строка через 7.07 с), `post-fs-data` наступил только на 85-й
# секунде, adb оставался `offline` минутами. Эмулятор делает тысячи мелких
# случайных чтений, и на HDD это упирается в позиционирование головки.
#
# D: (XPG GAMMIX S11 Pro) — NVMe, самый быстрый диск на машине. C: тоже SSD,
# но SATA (MIREX001T): разница не в «крутится / не крутится», а в очереди и
# латентности на мелких случайных чтениях, которых у эмулятора тысячи.
# Места на D: 63 ГБ, AVD нужно 8-14 ГБ, поэтому «меньше свободного» здесь
# не проблема.
$avdHome = 'D:\AndroidAvd'

$image = 'system-images;android-36;default;x86_64'
$device = 'pixel_6'

function Fail([string]$text) {
    Write-Host "[FAIL] $text"
    exit 1
}

function Info([string]$text) {
    Write-Host "  $text"
}

# Записать ключи в config.ini эмулятора, ЗАМЕНЯЯ прежние значения.
#
# Файл эмулятора — плоский `ключ=значение` без гарантий уникальности, и
# дописывание давало по два значения на ключ (см. вызов ниже). Здесь каждое
# значение заменяется на месте, порядок остальных строк сохраняется.
function Set-AvdConfig([string]$Path, [hashtable]$Values) {
    if (-not (Test-Path $Path)) { return }

    $lines = @(Get-Content $Path -Encoding UTF8)
    $seen = @{}

    $out = New-Object System.Collections.ArrayList

    foreach ($line in $lines) {
        if ($line -match '^\s*([A-Za-z0-9._]+)\s*=') {
            $key = $Matches[1]

            if ($Values.ContainsKey($key)) {
                # Пишем значение только при первом вхождении ключа; повторные
                # строки того же ключа выбрасываем, иначе дубль вернётся.
                if (-not $seen.ContainsKey($key)) {
                    $out.Add("$key=$($Values[$key])") | Out-Null
                    $seen[$key] = $true
                }

                continue
            }
        }

        $out.Add($line) | Out-Null
    }

    foreach ($key in $Values.Keys) {
        if (-not $seen.ContainsKey($key)) { $out.Add("$key=$($Values[$key])") | Out-Null }
    }

    [System.IO.File]::WriteAllLines($Path, [string[]]$out, (New-Object System.Text.UTF8Encoding($false)))
}

# ------------------------------------------------------------------ проверки

if (-not (Test-Path $emulator)) {
    Fail "нет эмулятора: $emulator`n       поставить: sdkmanager `"emulator`""
}

if (-not (Test-Path $adb)) {
    Fail "нет adb: $adb`n       поставить: sdkmanager `"platform-tools`""
}

if (-not (Test-Path (Join-Path $sdk "system-images\android-36\default\x86_64"))) {
    Fail "нет образа системы: $image`n       поставить: sdkmanager `"$image`""
}

# Переменные окружения нужны и avdmanager, и эмулятору, иначе AVD уедет
# в профиль на C: и место кончится там, где его меньше всего.
$env:ANDROID_SDK_ROOT = $sdk
$env:ANDROID_HOME     = $sdk
$env:ANDROID_AVD_HOME = $avdHome

if (-not (Test-Path $avdHome)) {
    try { New-Item -ItemType Directory -Path $avdHome -Force | Out-Null }
    catch { Fail "не создал $avdHome : $($_.Exception.Message)" }
}

# ------------------------------------------------------------------ status

function Get-Device([string]$serial) {
    # Ищем именно эмулятор: на машине может быть подключён и телефон,
    # и тогда `adb shell` без -s попадёт в него, а не в эмулятор.
    #
    # `offline` НЕ считаем найденным. Это застрявшая запись в кэше
    # adb-сервера: проверено 14.12.2026 — эмулятор вообще не слушал порт
    # 5554/5555, а `adb devices` минутами показывал `emulator-5554 offline`,
    # и скрипт считал, что устройство есть.
    $list = & $adb devices 2>&1

    foreach ($line in $list) {
        if ($line -match '^(emulator-\d+)\s+device$') { return $Matches[1] }
    }

    return $null
}

# Поднят ли порт эмулятора.
#
# ВАЖНО: это НЕ значит «гость загрузился». Порт 5555 — host-прокси
# эмулятора к adbd внутри гостя, и слушать он начинает сразу, ещё до
# готовности Android. Проверено 14.12.2026: порт был поднят, а `adb devices`
# минутами показывал `offline`, потому что adbd в госте ещё не стартовал.
# Признак готовности ровно один — `adb devices` = `device` И
# `sys.boot_completed` = 1.
function Test-EmulatorPort([int]$Port = 5555) {
    $c = Get-NetTCPConnection -LocalPort $Port -State Listen -ErrorAction SilentlyContinue
    return [bool]$c
}

if ($Status) {
    $serial = Get-Device

    if ($serial) {
        Info "эмулятор запущен: $serial"

        $boot = (& $adb -s $serial shell getprop sys.boot_completed 2>&1) -join ''
        Info "boot_completed: $($boot.Trim())"

        $pkg = (& $adb -s $serial shell pm list packages ru.autozapret 2>&1) -join ''
        Info "пакет: $(if ($pkg.Trim()) { $pkg.Trim() } else { 'не установлен' })"
    }
    else {
        Info 'эмулятор не запущен (adb не видит устройства в состоянии device)'

        # Порт слушает даже мёртвый/загружающийся экземпляр: это host-прокси,
        # а не признак готовности гостя. Полезно знать, занят ли он чужим.
        if (Test-EmulatorPort) {
            $c = Get-NetTCPConnection -LocalPort 5555 -State Listen -ErrorAction SilentlyContinue |
                 Select-Object -First 1

            $who = if ($c) { (Get-Process -Id $c.OwningProcess -ErrorAction SilentlyContinue).ProcessName } else { '?' }

            Info "порт 5555 занят ($who) — экземпляр поднимается или завис"
        }
    }

    Info "AVD: $(Get-ChildItem $avdHome -Filter '*.ini' -ErrorAction SilentlyContinue | ForEach-Object { $_.BaseName })"

    exit 0
}

# ------------------------------------------------------------------ stop

if ($Stop) {
    $serial = Get-Device

    if ($serial) {
        # `adb emu kill` — штатное выключение: гость успевает сбросить
        # userdata. Убийство процесса оставляет недописанный образ, и
        # следующий старт ругается на «повреждённую файловую систему».
        & $adb -s $serial emu kill 2>&1 | Out-Null

        for ($i = 0; $i -lt 30; $i++) {
            Start-Sleep -Milliseconds 500
            if (-not (Get-Device)) { break }
        }

        if (Get-Device) {
            Write-Host '  не выключился штатно — завершаю процесс'
            Get-Process -Name 'qemu-system*' -ErrorAction SilentlyContinue |
                ForEach-Object { $_.Kill() }
        }

        Info 'эмулятор остановлен'
    }
    else {
        Info 'эмулятор и не был запущен'
    }

    exit 0
}

# ------------------------------------------------------------------ AVD

$avdIni = Join-Path $avdHome "$Name.ini"

if ($Wipe -and (Test-Path $avdIni)) {
    Info "удаляю AVD $Name (wipe)"
    Remove-Item $avdIni -Force -ErrorAction SilentlyContinue
    Remove-Item (Join-Path $avdHome "$Name.avd") -Recurse -Force -ErrorAction SilentlyContinue
}

if (-not (Test-Path $avdIni)) {
    Info "создаю AVD $Name на $image"

    # `--device pixel_6` задаёт экран и плотность: без него берётся
    # дефолт, и вёрстка проверяется на несуществующем телефоне.
    $out = & $avdmanager create avd -n $Name -k $image -d $device --force 2>&1
    $code = $LASTEXITCODE

    $out | ForEach-Object { Write-Host "    $_" }

    if ($code -ne 0 -or -not (Test-Path $avdIni)) {
        Fail "avdmanager не создал AVD (код $code)"
    }

    # Побольше памяти: приложение с WebView и туннелем на дефолтных
    # 1536 МБ падает по OOM при первой же загрузке страницы.
    #
    # ВАЖНО: ключи ПЕРЕЗАПИСЫВАЮТСЯ, а не дописываются.
    #
    # Первая версия делала `Add-Content`, и в config.ini оказалось по два
    # значения одного ключа: `hw.ramSize=1536M` и `hw.ramSize=4096`,
    # `hw.gpu.enabled=no` и `=yes`. Файл — не JSON, «последнее значение
    # выигрывает» никто не гарантирует, а диагностировать это тяжело:
    # эмулятор молча берёт одно из двух.
    Set-AvdConfig -Path (Join-Path $avdHome "$Name.avd\config.ini") -Values @{
        'hw.ramSize'               = '4096'
        'vm.heapSize'              = '512'
        'disk.dataPartition.size'  = '8G'
        'hw.keyboard'              = 'yes'
        'hw.gpu.enabled'           = 'yes'
        'hw.gpu.mode'              = 'auto'
    }

    Info 'config.ini: 4 ГБ RAM, 8 ГБ данных, клавиатура'
}

# ------------------------------------------------------------------ start

if (-not $Start) {
    Info 'нечего делать: укажите -Start, -Stop, -Status или -Install'
    exit 0
}

$serial = Get-Device

if (-not $serial) {
    Info "запускаю эмулятор $Name"

    # Чистый adb-сервер: застрявшие записи `offline` от прошлых запусков
    # сбивают ожидание и создают ощущение, что устройство есть.
    & $adb kill-server 2>&1 | Out-Null

    # -no-snapshot: холодная загрузка каждый раз. Снимок состояния ускоряет
    # старт, но прячет «работает только после перезагрузки» и тащит мусор
    # от прошлых сессий — а нам нужна воспроизводимость, не скорость.
    #
    # -gpu: на RDP-сессии `auto` даёт чёрное окно, потому что аппаратного
    # OpenGL нет. `swiftshader_indirect` рисует на CPU и работает всегда.
    # В интерактивной сессии с нормальным драйвером можно `-Gpu auto`.
    #
    # -no-boot-anim: анимация загрузки жрёт CPU, которое нужно гостю.
    $args = @(
        '-avd', $Name,
        '-no-snapshot',
        '-no-boot-anim',
        '-gpu', $(if ($Gpu) { $Gpu } else { 'swiftshader_indirect' }),
        '-memory', '4096'
    )

    if ($ShowKernel) { $args += '-show-kernel' }
    if ($NoWindow)  { $args += '-no-window' }

    # Запуск отдельным процессом: emulator.exe висит всё время работы,
    # и ждать его напрямую значит заблокировать скрипт.
    $emuLog = Join-Path $avdHome "emu-$Name.log"

    Start-Process -FilePath $emulator -ArgumentList $args `
        -RedirectStandardOutput $emuLog -RedirectStandardError "$emuLog.err" `
        -WindowStyle Minimized | Out-Null

    Info "лог эмулятора: $emuLog"

    # Ждём появления устройства и загрузки ОС. `adb wait-for-device`
    # возвращается, когда поднялся adbd, а это ещё ДО готовности системы:
    # `pm install` в этот момент падает на «system not ready».
    $deadline = (Get-Date).AddSeconds($BootTimeoutSec)
    $serial = $null
    $booted = $false
    $lastReport = 0

    while ((Get-Date) -lt $deadline) {
        Start-Sleep -Seconds 5

        $elapsed = [int]($BootTimeoutSec - ($deadline - (Get-Date)).TotalSeconds)

        if (-not $serial) { $serial = Get-Device }

        if ($serial) {
            $boot = (& $adb -s $serial shell getprop sys.boot_completed 2>&1) -join ''

            if ($boot.Trim() -eq '1') { $booted = $true; break }
        }
        elseif ($elapsed - $lastReport -ge 30) {
            # Раз в 30 с говорим, на чём стоим. Порт 5555 — только host-прокси
            # эмулятора: он слушает и до готовности Android, поэтому по нему
            # нельзя судить, загрузился ли гость. Единственный признак —
            # adb-состояние `device`.
            $lastReport = $elapsed
            Info "[$elapsed с] adb: $(((& $adb devices 2>&1) -join ' ').Trim())"
        }
    }

    if (-not $booted) {
        Fail ("эмулятор не загрузился за $BootTimeoutSec с`n" +
              "       лог: $emuLog`n" +
              "       adb: $(((& $adb devices 2>&1) -join ' ').Trim())`n" +
              "       частые причины: AVD на медленном диске (нужен SSD/NVMe), " +
              "нехватка RAM, чужой экземпляр на 5554")
    }

    Info "загрузился: $serial"
}
else {
    Info "уже запущен: $serial"
}

# Экран эмулятора может быть погашен, а `uiautomator dump` на погашенном
# экране отдаёт шторку уведомлений вместо приложения.
& $adb -s $serial shell input keyevent KEYCODE_WAKEUP 2>&1 | Out-Null
& $adb -s $serial shell settings put system screen_off_timeout 1800000 2>&1 | Out-Null

# ------------------------------------------------------------------ install

if ($Install) {
    $apk = Get-ChildItem (Join-Path $root 'android\AutoZapret.Android\bin\Release') -Recurse -Filter '*-Signed.apk' -ErrorAction SilentlyContinue |
           Sort-Object LastWriteTime -Descending |
           Select-Object -First 1

    if (-not $apk) {
        $apk = Get-ChildItem (Join-Path $root 'android\AutoZapret.Android\bin') -Recurse -Filter '*.apk' -ErrorAction SilentlyContinue |
               Sort-Object LastWriteTime -Descending |
               Select-Object -First 1
    }

    if (-not $apk) {
        Fail "не нашёл APK в android\AutoZapret.Android\bin`n       собрать: tools\android-pipeline.ps1"
    }

    Info "ставлю $($apk.Name) ($([math]::Round($apk.Length/1MB,1)) МБ)"

    $out = & $adb -s $serial install -r -g $apk.FullName 2>&1
    $out | ForEach-Object { Write-Host "    $_" }

    if (($out -join ' ') -notmatch 'Success') {
        Fail 'установка не удалась'
    }

    Info 'установлен'
}

Info ''
Info 'ПОМНИТЬ: обход в эмуляторе не проверяется.'
Info 'Сеть гостя идёт через QEMU NAT, поэтому разрез ClientHello до DPI не доходит.'
Info 'Здесь проверяются запуск, VpnService, DNS, жизненный цикл и UI.'

exit 0
