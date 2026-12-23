# Локальный CI: собирает всё, что обычно делает GitHub Actions, и кладёт
# результат в artifacts/. Нужен, когда Actions недоступны (очередь, деградация)
# и просто для быстрой проверки перед коммитом.
#
#   powershell -ExecutionPolicy Bypass -File tools\ci-local.ps1
#   powershell -ExecutionPolicy Bypass -File tools\ci-local.ps1 -Publish
#
# -Publish собирает self-contained single-file (~48 МБ) и кладёт в пакет его.
# Без флага пакет собирается из bin\ (framework-dependent) — быстрее, но
# требует .NET на машине.
#
# Код возврата: 0 — всё зелёное, 1 — есть провал.

[CmdletBinding()]
param(
    [switch]$Publish,
    [switch]$SkipEngine,
    [string]$Version = ""
)

$ErrorActionPreference = 'Continue'

$root = Split-Path -Parent (Split-Path -Parent $MyInvocation.MyCommand.Path)
Set-Location $root

$artifacts = Join-Path $root 'artifacts'
New-Item -ItemType Directory -Path $artifacts -Force | Out-Null

$stamp = Get-Date -Format 'yyyyMMdd-HHmmss'
$log = Join-Path $artifacts "ci-$stamp.log"

if (-not $Version) {
    try {
        $csproj = [xml](Get-Content (Join-Path $root 'AutoZapret.csproj') -Raw -Encoding UTF8)
        $Version = ($csproj.Project.PropertyGroup | Where-Object { $_.Version } |
                    Select-Object -First 1).Version
    } catch { }

    if (-not $Version) { $Version = '0.0.0' }
}

$sha = 'nogit'
try {
    $sha = (& git rev-parse --short HEAD 2>$null)
    if (-not $sha) { $sha = 'nogit' }
} catch { }

$results = New-Object System.Collections.Generic.List[string]
$failed = 0

function Section([string]$title) {
    Write-Host ""
    Write-Host "== $title ==" -ForegroundColor Cyan
    "`r`n== $title ==" | Out-File -FilePath $log -Append -Encoding utf8
}

function Record([string]$name, [bool]$ok, [string]$detail) {
    $mark = if ($ok) { 'ok  ' } else { 'FAIL' }
    $line = "{0} {1} {2}" -f $mark, $name, $detail

    if ($ok) { Write-Host "  $line" -ForegroundColor Green }
    else { Write-Host "  $line" -ForegroundColor Red }

    $line | Out-File -FilePath $log -Append -Encoding utf8
    $results.Add($line)

    if (-not $ok) { $script:failed++ }
}

# Выполняет шаг и возвращает его код возврата, дублируя вывод в лог.
function Invoke-Step([string]$file, [string[]]$arguments) {
    $output = & $file @arguments 2>&1
    $code = $LASTEXITCODE

    $output | Out-Host
    $output | Out-File -FilePath $log -Append -Encoding utf8

    return $code
}

Write-Host "AutoZapret — локальный CI" -ForegroundColor Cyan
Write-Host "   версия : $Version"
Write-Host "   коммит : $sha"
Write-Host "   лог    : $log"

"AutoZapret local CI $stamp / version $Version / commit $sha" |
    Out-File -FilePath $log -Append -Encoding utf8

# ------------------------------------------------------------------ проверки

# Окружение: не запущен ли обход прямо сейчас.
#
# ЗАЧЕМ ЭТО ПЕРВЫМ ШАГОМ. На машине разработчика почти всегда работает копия
# AutoZapret — своя или чужая. Она держит драйвер WinDivert, и тогда:
#   * сборка падает на занятом engine\bin\winws.exe;
#   * замеры идут через ЧУЖОЙ движок (фильтр WinDivert отдаётся одному
#     обработчику на уровень приоритета), то есть мерят не наш код;
#   * подбор объявляет рабочие стратегии провалившимися.
#
# Провалом считаем только СВОЙ движок из этого репозитория (-AllowForeign):
# чужая копия — законное состояние, о ней предупреждаем, но CI не красим.
# Иначе проверку отключат, и она перестанет ловить настоящее.
Section 'окружение'
$code = Invoke-Step 'powershell' @('-NoProfile', '-ExecutionPolicy', 'Bypass',
                                   '-File', 'tools\check-clean.ps1')
Record 'окружение: наш движок не запущен' ($code -eq 0) $(if ($code -eq 0) { '' } else { 'запущен из этого репозитория — сборка и замеры будут врать' })

Section 'workflow-файлы'
$code = Invoke-Step 'powershell' @('-NoProfile', '-ExecutionPolicy', 'Bypass', '-File', 'tools\check-workflows.ps1')
Record 'workflow-файлы' ($code -eq 0) ''

# Версия в csproj против последнего тега. Если csproj ниже тега, собранный exe
# рапортует старую версию, и самообновление зацикливается: предлагает новую,
# ставит, снова видит старую.
Section 'версия'
$code = Invoke-Step 'powershell' @('-NoProfile', '-ExecutionPolicy', 'Bypass', '-File', 'tools\check-version.ps1')
Record 'версия' ($code -eq 0) ''

Section 'кодировки и переводы строк'
$code = Invoke-Step 'powershell' @('-NoProfile', '-ExecutionPolicy', 'Bypass', '-File', 'tools\check-encoding.ps1')
Record 'кодировки' ($code -eq 0) ''

Section 'целостность UI'
if (Get-Command node -ErrorAction SilentlyContinue) {
    $code = Invoke-Step 'node' @('tools\check-ui-ids.js')
    Record 'разметка и app.js' ($code -eq 0) ''

    # Переменные, которые используются, но не объявлены в своей функции.
    # Под "use strict" это ReferenceError, и весь обработчик умирает молча:
    # так «Пересоздаю…» висело вечно, а статус DNS не обновлялся.
    $code = Invoke-Step 'node' @('tools\check-ui-vars.js')
    Record 'объявленные переменные UI' ($code -eq 0) ''

    $code = Invoke-Step 'node' @('tools\add-i18n-keys.js')
    Record 'словарь переводов' ($code -eq 0) ''

    # Каждое действие страницы обязано иметь обработчик в мосте. Иначе
    # кнопка отправляет сообщение в пустоту: ни ошибки, ни эффекта, и искать
    # причину пойдут в HTML, хотя её там нет.
    $code = Invoke-Step 'node' @('tools\check-bridge.js')
    Record 'мост: обработчики' ($code -eq 0) ''

    # Карточка HTTP-прокси: разметка и действия моста. Статическая часть
    # ловит пропавшие id и действия без обработчика, браузерная — то, чего
    # в исходниках не видно: что кнопка шлёт ИМЕННО то, что написано.
    # Уже был случай, когда «Убрать» отправляла `action:"clear"`, а `send()`
    # затирал это поле именем действия — то есть делала обратное.
    $code = Invoke-Step 'node' @('tools\check-httpproxy-ui.js')
    Record 'HTTP-прокси: карточка' ($code -eq 0) ''

    $code = Invoke-Step 'node' @('tools\check-httpproxy-browser.js')
    Record 'HTTP-прокси: кнопки в браузере' ($code -eq 0) ''

    $code = Invoke-Step 'node' @('tools\check-desktop-browser.js')
    Record 'десктоп: выбор движка и проверка Telegram' ($code -eq 0) ''

    $code = Invoke-Step 'node' @('tools\check-android-tv.js')
    Record 'Android TV: навигация с пульта и мобильный экран' ($code -eq 0) ''

    # Каждая опция из каталога обязана существовать в winws.exe.
    #
    # Это не замена --dry-run (он проверяет и значения), а дешёвая проверка
    # на класс ошибок, который иначе всплывает у человека: опция из чужой
    # версии движка или склеенная с значением через пробел
    # (`--dpi-desync-autottl 2:2-12` вместо `=`). winws такую строку не
    # разбирает и отказывается стартовать, а виноватой выглядит стратегия.
    $code = Invoke-Step 'node' @('tools\check-options.js')
    Record 'опции стратегий в движке' ($code -eq 0) ''
} else {
    Write-Host '  [skip] node не найден — проверки UI и переводов пропущены'
    Record 'проверки UI' $true 'skip: нет node'
}

# ------------------------------------------------------------------ поставка

Section 'поставка hosts и списков'

# Вшитые наборы hosts обязаны быть hosts, а не HTML-страницей.
#
# Это уже случалось: скачали «hosts» с сайта, а пришла HTML-заглушка,
# и она уехала в поставку. Валидатор в HostsFixes.Download() её бы
# отбросил, но файл в assets кладут руками — значит проверять надо здесь.
$hostsProblems = @()

foreach ($file in Get-ChildItem (Join-Path $root 'assets\hosts') -Filter '*.txt' -ErrorAction SilentlyContinue) {
    $text = [System.IO.File]::ReadAllText($file.FullName)

    if ($text.TrimStart().StartsWith('<')) {
        $hostsProblems += "$($file.Name): HTML вместо hosts"
        continue
    }

    $entries = @($text -split "`n" | Where-Object { $_ -match '^\s*\d{1,3}(\.\d{1,3}){3}\s+\S' })
    if ($entries.Count -lt 3) {
        $hostsProblems += "$($file.Name): записей $($entries.Count), похоже на обрезанный файл"
    }
}

foreach ($p in $hostsProblems) { Write-Host "  $p" -ForegroundColor Red }

Record 'поставка hosts' ($hostsProblems.Count -eq 0) ("$($hostsProblems.Count) проблем")

# --------------------------------------------------------------------- сборка

Section 'сборка'
$buildOutput = & cmd /c 'build.cmd' 2>&1
$code = $LASTEXITCODE
$buildOutput | Out-Host
$buildOutput | Out-File -FilePath $log -Append -Encoding utf8

$warnings = @($buildOutput | Select-String -Pattern 'warning CS|warning CA|warning IL' |
              ForEach-Object { $_.Line.Trim() } | Sort-Object -Unique)

Record 'build.cmd' ($code -eq 0) ''
Record 'без предупреждений' ($warnings.Count -eq 0) ("$($warnings.Count) шт.")

# ---- Linux-сборка
#
# Зачем отдельно. Десктопный проект берёт `src/**/*.cs` целиком, а
# `linux/AutoZapret.Linux.csproj` перечисляет файлы ЯВНО. Поэтому новый файл
# в `src/` прекрасно собирается на Windows и ломает Linux — причём молча,
# потому что `build.cmd` о нём ничего не знает.
#
# Именно так и случилось: `L7Filter.cs` и `EgressCheck.cs` не попали в
# Linux-csproj, и Linux-версия перестала собираться. Заметил только
# случайно — агент запустил `dotnet build` на Linux-проекте.
#
# Здесь именно СБОРКА, а не selftest: цель — поймать «файл не перечислен»
# и «использован Windows-only API», а не проверить поведение.
Section 'сборка Linux'

$linuxProj = Join-Path $root 'linux\AutoZapret.Linux.csproj'

if (-not (Test-Path $linuxProj)) {
    Record 'сборка Linux' $true 'skip: linux/ нет'
} else {
    $linuxOut = & dotnet build $linuxProj -c Release -v minimal --nologo 2>&1
    $linuxCode = $LASTEXITCODE
    $linuxOut | Out-File -FilePath $log -Append -Encoding utf8

    $linuxErrors = @($linuxOut | Select-String -Pattern 'error ' | ForEach-Object { $_.Line.Trim() })
    $linuxWarn = @($linuxOut | Select-String -Pattern 'warning CS|warning CA' |
                   ForEach-Object { $_.Line.Trim() } | Sort-Object -Unique)

    if ($linuxCode -ne 0) {
        $linuxErrors | Select-Object -First 5 | ForEach-Object { Write-Host "        $_" -ForegroundColor Red }
        Write-Host "        Частая причина: новый файл из src/ не перечислен в linux/AutoZapret.Linux.csproj." -ForegroundColor Yellow
    }

    Record 'сборка Linux' ($linuxCode -eq 0) ''

    # Предупреждения Linux — СВЕДЕНИЕ, а не провал.
    #
    # Проверка «0 предупреждений» здесь была бы всегда красной: в общем коде
    # есть 8 × SYSLIB0014 (`WebRequest` устарел, но работает) и 1 × CA1416
    # (`SingleInstance` использует `EventWaitHandle` — Windows-only, обёрнут
    # в try/catch, поэтому на Linux просто не срабатывает).
    #
    # Провалом они не являются, но и молчать о них нельзя: CA1416 — это
    # реальная «функция не работает на Linux», просто не падение.
    if ($linuxWarn.Count -gt 0) {
        Write-Host "        предупреждений: $($linuxWarn.Count) (известные: SYSLIB0014, CA1416)" -ForegroundColor DarkGray
    }
}

if ($code -ne 0) {
    Write-Host ""
    Write-Host 'Сборка не прошла — дальше проверять нечего.' -ForegroundColor Red
    $results | Out-File -FilePath (Join-Path $artifacts 'last-run.txt') -Encoding utf8
    exit 1
}

# ------------------------------------------------------------------- selftest

$exe = Join-Path $root 'bin\AutoZapret.exe'
$engineReady = Test-Path (Join-Path $root 'engine\bin\winws.exe')

Section 'selftest'
Push-Location (Join-Path $root 'bin')
try {
    & $exe '--selftest' | Out-Null
    $code = $LASTEXITCODE
} finally { Pop-Location }

$selftestFile = Join-Path $root 'bin\selftest.txt'
if (Test-Path $selftestFile) {
    Get-Content $selftestFile -Encoding UTF8 | Out-File -FilePath $log -Append -Encoding utf8
    Get-Content $selftestFile -Encoding UTF8 | Select-String -Pattern 'RESULT|\[FAIL\]' | ForEach-Object { Write-Host ("  " + $_.Line) }
}
Record 'selftest' ($code -eq 0) ''

# Прогон «как на чистом клоне»: GitHub Actions запускает selftest ДО того, как
# скачает движок, и там `bin\engine` существует, но пуст. Новая проверка, которой
# нужен файл из engine\, покраснит сборку — а локально этого не видно, потому что
# движок на месте. Воспроизводим это состояние здесь, а не в CI.
Section 'selftest без движка (как чистый клон)'
$engineDir = Join-Path $root 'bin\engine'
$engineAside = Join-Path $root 'bin\engine.__ci-off'
$cleanCode = 0

try {
    if (Test-Path $engineDir) { Move-Item $engineDir $engineAside -Force }
    New-Item -ItemType Directory -Path $engineDir -Force | Out-Null

    Push-Location (Join-Path $root 'bin')
    try {
        & $exe '--selftest' | Out-Null
        $cleanCode = $LASTEXITCODE
    } finally { Pop-Location }

    if (Test-Path $selftestFile) {
        Get-Content $selftestFile -Encoding UTF8 | Select-String -Pattern 'RESULT|\[FAIL\]' | ForEach-Object { Write-Host ("  " + $_.Line) }
    }
} finally {
    if (Test-Path $engineDir) { Remove-Item $engineDir -Recurse -Force -ErrorAction SilentlyContinue }
    if (Test-Path $engineAside) { Move-Item $engineAside $engineDir -Force }
}

Record 'selftest без движка' ($cleanCode -eq 0) ''

# Режим службы: тело не должно зависать. Если `--service` (без действия) не
# выйдет за пару секунд, SCM убьёт службу с ошибкой 1053 — и человек увидит
# «служба не запустилась» без причины. Проверяем здесь, а не на живой машине.
Section 'режим службы'
$svcCode = -1
$svcWatch = [System.Diagnostics.Stopwatch]::StartNew()

Push-Location (Join-Path $root 'bin')
try {
    & $exe '--service' | Out-Null
    $svcCode = $LASTEXITCODE
} finally { Pop-Location }

$svcWatch.Stop()

# 5 = «это тело службы, запускайте через SCM» — штатный ответ при ручном запуске
$svcOk = ($svcCode -eq 5) -and ($svcWatch.Elapsed.TotalSeconds -lt 10)
Record 'режим службы' $svcOk ("код $svcCode, $([int]$svcWatch.Elapsed.TotalSeconds) с")

Push-Location (Join-Path $root 'bin')
try {
    & $exe '--service' 'status' | Out-Null
    $svcStatus = $LASTEXITCODE
} finally { Pop-Location }

Record 'служба: состояние' ($svcStatus -eq 0) ''

if ($engineReady -and -not $SkipEngine) {
    Section 'selftest (строгий, с движком)'
    Push-Location (Join-Path $root 'bin')
    try {
        & $exe '--selftest' '--require-engine' | Out-Null
        $code = $LASTEXITCODE
    } finally { Pop-Location }

    if (Test-Path $selftestFile) {
        Get-Content $selftestFile -Encoding UTF8 | Out-File -FilePath $log -Append -Encoding utf8
        Get-Content $selftestFile -Encoding UTF8 | Select-String -Pattern 'RESULT|\[FAIL\]' | ForEach-Object { Write-Host ("  " + $_.Line) }
    }
    Record 'selftest (строгий)' ($code -eq 0) ''
} else {
    Record 'selftest (строгий)' $true 'skip: движок не установлен'
}

# ------------------------------------------------- аргументы всех стратегий
#
# Не «прочитать список флагов», а прогнать каждую стратегию через настоящий
# движок с --dry-run: он проверяет имена опций, значения, файлы и форматы.
# Именно так ловится «стратегия есть, а winws её не примет».
#
# ВАЖНО: winws.exe/winws2.exe имеют манифест requireAdministrator. Запуск из
# НЕповышенной консоли показывает окно UAC на КАЖДЫЙ запуск — то есть 44 окна
# на 44 стратегии. Поэтому без прав аудит пропускается, а не мучает человека:
# вручную он запускается через tools\audit.cmd (там ровно один UAC).
$isAdmin = ([Security.Principal.WindowsPrincipal][Security.Principal.WindowsIdentity]::GetCurrent()).IsInRole([Security.Principal.WindowsBuiltInRole]::Administrator)

if ($engineReady -and -not $SkipEngine -and $isAdmin) {
    Section 'аргументы стратегий (dry-run движка)'
    Push-Location $root
    try {
        $audit = & node 'tools\audit-strategies.js' 2>&1
        $code = $LASTEXITCODE
    } finally { Pop-Location }

    $audit | Out-File -FilePath $log -Append -Encoding utf8
    $audit | Select-Object -Last 6 | ForEach-Object { Write-Host ("  " + $_) }
    Record 'стратегии: аргументы' ($code -eq 0) ''
} elseif ($engineReady -and -not $SkipEngine) {
    Record 'стратегии: аргументы' $true 'skip: нужны права администратора (запустите tools\audit.cmd)'
} else {
    Record 'стратегии: аргументы' $true 'skip: движок не установлен'
}

# --------------------------------------------------------------------- отчёт

Section 'расширенный отчёт'
$diagDir = Join-Path $artifacts 'diag'
New-Item -ItemType Directory -Path $diagDir -Force | Out-Null

Push-Location (Join-Path $root 'bin')
try {
    $diagOutput = & $exe '--diag-zip' '--deep' $diagDir 2>&1
    $code = $LASTEXITCODE
} finally { Pop-Location }

$diagOutput | Out-Host
$diagOutput | Out-File -FilePath $log -Append -Encoding utf8
Record 'расширенный отчёт' ($code -eq 0) ''

# --------------------------------------------------------------------- пакет

Section 'пакет'

$stageDir = Join-Path $artifacts "stage-$stamp"

if ($Publish) {
    Write-Host '  publish.cmd (self-contained, до минуты)…'
    $publishOutput = & cmd /c 'publish.cmd' 2>&1
    $code = $LASTEXITCODE
    $publishOutput | Out-Host
    $publishOutput | Out-File -FilePath $log -Append -Encoding utf8
    Record 'publish.cmd' ($code -eq 0) ''
    $source = Join-Path $root 'publish'

    # Установщик собирается из того же publish\, что и пакет. Проверяем его
    # только в полном режиме: ISCC есть не у всех, а сборка занимает минуту.
    $iscc = @(
        'C:\Program Files (x86)\Inno Setup 6\ISCC.exe',
        'C:\Program Files\Inno Setup 6\ISCC.exe'
    ) | Where-Object { Test-Path $_ } | Select-Object -First 1

    if ($iscc) {
        Section 'установщик'
        $code = Invoke-Step 'powershell' @('-NoProfile', '-ExecutionPolicy', 'Bypass',
            '-File', 'tools\build-installer.ps1', '-SkipPublish')
        Record 'сборка установщика' ($code -eq 0) ''

        if ($code -eq 0) {
            $code = Invoke-Step 'powershell' @('-NoProfile', '-ExecutionPolicy', 'Bypass',
                '-File', 'tools\check-installer.ps1')
            Record 'проверка установщика' ($code -eq 0) ''
        }
    }
    else {
        Record 'сборка установщика' $true 'skip: Inno Setup не установлен'
    }
} else {
    $source = Join-Path $root 'bin'
    Write-Host '  без -Publish: пакет из bin\ (нужен установленный .NET)'
}

# Раскладываем только то, что нужно пользователю. Списком, а не «всё из bin»:
# в bin\ лежат obj-хвосты, логи и тестовые файлы, которым в пакете не место.
New-Item -ItemType Directory -Path $stageDir -Force | Out-Null

function Copy-IfExists([string]$relative, [string]$target = '') {
    $from = Join-Path $source $relative
    if (-not (Test-Path $from)) { return $false }

    $to = if ($target) { Join-Path $stageDir $target } else { Join-Path $stageDir $relative }
    $parent = Split-Path -Parent $to
    if ($parent -and -not (Test-Path $parent)) { New-Item -ItemType Directory -Path $parent -Force | Out-Null }

    Copy-Item $from $to -Recurse -Force
    return $true
}

$packaged = @()
if (Copy-IfExists 'AutoZapret.exe') { $packaged += 'AutoZapret.exe' }
if (Copy-IfExists 'WebView2Loader.dll') { $packaged += 'WebView2Loader.dll' }

# Иконка рядом с exe: окно и трей ищут её по этому пути, иначе берут
# уменьшенную копию из exe — в трее это мыло.
if (Copy-IfExists 'AutoZapret.ico') { $packaged += 'AutoZapret.ico' }
elseif (Test-Path (Join-Path $root 'assets\AutoZapret.ico')) {
    Copy-Item (Join-Path $root 'assets\AutoZapret.ico') (Join-Path $stageDir 'AutoZapret.ico') -Force
    $packaged += 'AutoZapret.ico'
}

# framework-dependent сборка без этих файлов не запустится
foreach ($f in @('AutoZapret.dll', 'AutoZapret.runtimeconfig.json', 'AutoZapret.deps.json')) {
    if (Copy-IfExists $f) { $packaged += $f }
}

foreach ($f in @('Microsoft.Web.WebView2.Core.dll', 'Microsoft.Web.WebView2.WinForms.dll')) {
    if (Copy-IfExists $f) { $packaged += $f }
}

if (Copy-IfExists 'assets' 'assets') { $packaged += 'assets\' }

# tools\, licenses\, README и LICENSE лежат в корне репозитория, а не в bin\,
# поэтому копируем их не из $source. Иначе пакет уезжает без fetch-engine.ps1,
# на который ссылается README.
foreach ($name in @('tools', 'licenses')) {
    $from = Join-Path $root $name
    if (-not (Test-Path $from)) { continue }

    Copy-Item $from (Join-Path $stageDir $name) -Recurse -Force
    $packaged += "$name\"
}
if (-not $SkipEngine -and (Copy-IfExists 'engine' 'engine')) { $packaged += 'engine\' }

if (Test-Path (Join-Path $root 'README.md')) {
    Copy-Item (Join-Path $root 'README.md') $stageDir -Force
    $packaged += 'README.md'
}

if (Test-Path (Join-Path $root 'LICENSE')) {
    Copy-Item (Join-Path $root 'LICENSE') $stageDir -Force
    $packaged += 'LICENSE'
}

# Мусор от апдейтеров списков: .bak, .backup, .download.bak, .upd.
# Пользователю это не нужно, а в пакете выглядит как «аварийное состояние».
$junk = @(Get-ChildItem $stageDir -Recurse -File |
          Where-Object { $_.Name -match '\.(bak|backup|upd|tmp-[a-f0-9]+)$' -or $_.Name -in @('strategies.custom.json', 'fixes.user.json') })

foreach ($f in $junk) {
    Remove-Item $f.FullName -Force -ErrorAction SilentlyContinue
}

if ($junk.Count -gt 0) {
    Write-Host ("  убрано мусорных файлов: " + $junk.Count)
    "  убрано мусорных файлов: $($junk.Count)" | Out-File -FilePath $log -Append -Encoding utf8
}

$zipName = "autozapret-$Version-$sha.zip"
$zipPath = Join-Path $artifacts $zipName

# Упаковка через свой pack-zip, а НЕ Compress-Archive.
#
# PowerShell 5.1 пишет в zip обратные слеши (`assets\fixes\packs.json`).
# 7-Zip и WinRAR считают обратный слеш частью имени файла, поэтому после
# распаковки получается один файл со странным именем вместо дерева — и
# программа не находит ни паки исправлений, ни hosts, ни фейки. Снаружи это
# «в паке пусто», хотя все файлы в архиве есть.
#
# Топ-каталог внутри архива: распаковка не рассыпает файлы по текущему
# каталогу, а создаёт один подкаталог (имя без версии — обновление поверх
# старой папки не плодит копии).
$code = Invoke-Step 'powershell' @('-NoProfile', '-ExecutionPolicy', 'Bypass',
    '-File', 'tools\pack-zip.ps1',
    '-Source', $stageDir,
    '-Destination', $zipPath,
    '-Prefix', 'AutoZapret')

if ($code -ne 0) { throw "pack-zip failed with $code" }

Remove-Item $stageDir -Recurse -Force -ErrorAction SilentlyContinue

$zipMb = [Math]::Round((Get-Item $zipPath).Length / 1MB, 1)
Write-Host ("  $zipName  ($zipMb МБ)")
"  состав: " + ($packaged -join ', ') | Out-File -FilePath $log -Append -Encoding utf8

Record 'пакет' $true ("$zipName, $zipMb МБ")

# проверяем сам пакет: движок внутри, мусора нет
if (Get-Command node -ErrorAction SilentlyContinue) {
    Section 'содержимое пакета'
    $code = Invoke-Step 'node' @('tools\check-artifact.js')
    Record 'содержимое пакета' ($code -eq 0) ''
}

# selftest-отчёт и лог кладём рядом с пакетом
if (Test-Path $selftestFile) {
    Copy-Item $selftestFile (Join-Path $artifacts "selftest-$stamp.txt") -Force
}

# --------------------------------------------------------------------- итог

Section 'итог'

$summary = Join-Path $artifacts 'last-run.txt'
$header = "AutoZapret CI $stamp / $Version / $sha / publish=$Publish"
$header | Out-File -FilePath $summary -Encoding utf8
$results | Out-File -FilePath $summary -Append -Encoding utf8

Write-Host ""
foreach ($line in $results) {
    $color = if ($line.StartsWith('ok')) { 'Green' } else { 'Red' }
    Write-Host "  $line" -ForegroundColor $color
}

Write-Host ""
if ($failed -eq 0) {
    Write-Host "ВСЁ ЗЕЛЁНОЕ ($($results.Count) проверок)" -ForegroundColor Green
    Write-Host "   пакет: $zipPath"
    Write-Host "   лог  : $log"
    exit 0
}

Write-Host "ПРОВАЛОВ: $failed из $($results.Count)" -ForegroundColor Red
Write-Host "   лог: $log"
exit 1
