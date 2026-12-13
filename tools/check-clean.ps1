# Проверка: не запущен ли обход ПРЯМО СЕЙЧАС и откуда он взят.
#
# ЗАЧЕМ ОТДЕЛЬНЫЙ СКРИПТ, А НЕ «ПОМНИТЬ».
# На машине разработчика почти всегда работает копия AutoZapret — своя или
# чужая (служба Flowseal, второй репозиторий, забытый экземпляр). Она держит
# драйвер WinDivert, и это ломает проверки так, что виноватой выглядит
# программа:
#
#   * фильтр WinDivert отдаётся одному обработчику на уровень приоритета,
#     поэтому чужой winws забирает трафик, а наш «работает» и ничего не делает;
#   * сборка падает на занятом файле engine\bin\winws.exe;
#   * --selftest и замеры идут через ЧУЖОЙ движок, то есть мерят не то;
#   * подбор стратегии объявляет рабочие стратегии провалившимися.
#
# Отдельная ловушка: процессов может НЕ быть, а драйвер остаётся загруженным
# из другой копии программы (у kernel-службы нет процесса). Поэтому смотрим
# не только процессы, но и PathName драйвера.
#
# Запуск:
#   powershell -File tools\check-clean.ps1
#   powershell -File tools\check-clean.ps1 -Quiet     # только код возврата
#
# Код возврата: 1 — запущен движок ИЗ ЭТОГО репозитория (это ломает сборку и
# замеры), 0 — всё остальное. Чужая копия и процессы без читаемого пути дают
# предупреждение, но не провал: иначе CI краснел бы из-за законного состояния
# машины (штатная служба zapret), проверку отключили бы, и она перестала бы
# ловить настоящее.
#
# -AllowForeign оставлен ради совместимости с уже написанными вызовами и
# ничего не меняет.

param(
    [switch]$Quiet,
    [switch]$AllowForeign
)

$ErrorActionPreference = 'Continue'

$root = (Resolve-Path (Join-Path $PSScriptRoot '..')).Path

function Say([string]$text) {
    if (-not $Quiet) { Write-Host $text }
}

$busy = New-Object System.Collections.ArrayList
$notes = New-Object System.Collections.ArrayList
$foreign = New-Object System.Collections.ArrayList
$unknown = New-Object System.Collections.ArrayList

# ---------------------------------------------------------------- процессы

$names = @('AutoZapret', 'winws', 'winws2', 'nfqws')

foreach ($name in $names) {
    $procs = @(Get-Process -Name $name -ErrorAction SilentlyContinue)

    foreach ($proc in $procs) {
        $path = ''

        try { $path = $proc.Path } catch { }

        # Путь может быть недоступен: winws запускается с правами администратора,
        # и обычный процесс его путь не читает. Это НЕ повод считать «чисто» —
        # но и не повод красить CI: неизвестно, чей это процесс.
        if ([string]::IsNullOrEmpty($path)) {
            $unknown.Add($name) | Out-Null

            $notes.Add(("  {0,-12} PID {1,-6} {2}" -f $name, $proc.Id,
                'путь недоступен (нужны права администратора)')) | Out-Null

            continue
        }

        $own = $path -like "$root*"

        $notes.Add(("  {0,-12} PID {1,-6} {2}{3}" -f $name, $proc.Id,
            $(if ($own) { 'НАШ репозиторий: ' } else { 'чужая копия: ' }), $path)) | Out-Null

        if ($own) { $busy.Add($name) | Out-Null }
        else { $foreign.Add($name) | Out-Null }
    }
}

# ---------------------------------------------------------------- драйвер

# У kernel-службы нет процесса, поэтому «процессов нет» не значит «драйвер
# выгружен». Смотрим и состояние, и откуда он загружен.
$driverPath = ''

try {
    $driver = Get-CimInstance Win32_SystemDriver -Filter "Name='WinDivert'" -ErrorAction SilentlyContinue

    if ($driver) {
        $driverPath = $driver.PathName

        $state = "$($driver.State)"

        if ($state -ne 'Stopped') {
            $ownDriver = $driverPath -like "*$root*"

            $notes.Add(("  {0,-12} {1,-10} {2}" -f 'WinDivert', $state, $driverPath)) | Out-Null

            if ($ownDriver) {
                $busy.Add('WinDivert') | Out-Null
            }
            else {
                $foreign.Add('WinDivert') | Out-Null
            }
        }
    }
}
catch { }

# ---------------------------------------------------------------- службы

foreach ($svc in @('zapret', 'zapret2')) {
    $q = cmd /c "chcp 437 >nul & sc query $svc 2>&1" 2>$null

    if ($q -and ($q -match 'RUNNING')) {
        $notes.Add(("  {0,-12} служба работает" -f $svc)) | Out-Null

        # Служба Flowseal — законное состояние машины, поэтому это чужая копия,
        # а не наш движок. Но она держит WinDivert так же, как наша.
        $foreign.Add($svc) | Out-Null
    }
}

# ---------------------------------------------------------------- вывод

if ($notes.Count -gt 0) {
    Say 'запущено прямо сейчас:'

    foreach ($line in $notes) { Say $line }
}

if ($busy.Count -eq 0 -and $foreign.Count -eq 0 -and $unknown.Count -eq 0) {
    Say 'чисто: ни AutoZapret, ни winws/winws2, ни драйвер WinDivert'

    exit 0
}

Say ''

if ($busy.Count -gt 0) {
    Say 'ВНИМАНИЕ: запущен движок ИЗ ЭТОГО репозитория — проверки будут мерить ЕГО.'
    Say 'Перед тестами остановить кнопкой «Выключить» в окне программы.'
}

if ($foreign.Count -gt 0) {
    Say 'ВНИМАНИЕ: работает КОПИЯ ИЗ ДРУГОЙ ПАПКИ — она держит WinDivert,'
    Say 'поэтому сборка может упасть на занятом файле, а замеры пойдут через неё.'
    Say 'Остановить: кнопкой в её окне, либо sc stop zapret (и sc stop WinDivert).'
}

if ($unknown.Count -gt 0) {
    Say 'ВНИМАНИЕ: есть процессы, чей путь не прочитать без прав администратора.'
    Say 'Проверить вручную: Get-Process AutoZapret,winws,winws2 | Select Id,Path'
}

Say ''
Say 'Драйвер проверять так (у службы нет процесса):'
Say '  Get-CimInstance Win32_SystemDriver -Filter "Name=''WinDivert''" | Select State,PathName'

# Провал — только свой движок. Чужая копия и неизвестные процессы это
# предупреждение: CI не должен краснеть из-за законного состояния машины,
# иначе проверку отключат и она перестанет ловить настоящее.
if ($busy.Count -gt 0) { exit 1 }

exit 0
