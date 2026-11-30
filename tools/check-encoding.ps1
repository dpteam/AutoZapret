# Проверка кодировок и переводов строк по всему репозиторию.
#
# Зачем отдельным инструментом: именно эта категория ошибок не видна в диффе
# и не ловится компилятором, но ломает всё разом.
#
#   * .cmd/.bat с LF вместо CRLF — cmd.exe неверно разбирает блоки
#     if (...) else (...): скрипт обрывается на середине, «просто так»,
#     с кодом 255 и без внятного сообщения;
#   * русский текст в .cmd — cmd печатает байты как есть, и в консоли
#     получается «ਥ : ..» (UTF-8, прочитанный как OEM);
#   * .ps1 без BOM — Windows PowerShell 5.1 читает файл как ANSI и падает
#     на кириллице («Неожиданный токен }»);
#   * файл, где часть строк CRLF, а часть LF («наполовину так, наполовину так»);
#   * файл, где часть байтов валидный UTF-8, а часть — cp1251: он выглядит
#     нормально в одном редакторе и мусором в другом.
#
# Код возврата: 0 — всё чисто, 1 — есть проблемы.

$ErrorActionPreference = 'Stop'
$root = Split-Path -Parent (Split-Path -Parent $MyInvocation.MyCommand.Path)
Set-Location $root

$problems = 0
$checked = 0

# Каталоги, которые не проверяем: чужой код, артефакты сборки
$skipDirs = @('bin', 'obj', 'publish', 'refs', 'engine', 'data', '.git', 'stage', 'lib')

# .sh здесь обязателен. Без него shell-скрипты не проверялись ВООБЩЕ:
# ни BOM, ни UTF-8, ни переводы строк. Файл, целиком записанный на CRLF,
# выглядел «нормальным», а на роутере давал `$'\r': command not found`.
$textExtensions = @('.cs', '.js', '.html', '.css', '.json', '.md', '.ps1', '.cmd', '.bat', '.sh', '.yml', '.yaml', '.txt', '.xml', '.csproj')

function Fail([string]$message) {
    Write-Host "[FAIL] $message" -ForegroundColor Red
    $script:problems++
}

function Ok([string]$message) {
    Write-Host "[ok]   $message"
}

# Строгий UTF-8: бросает, если встречает невалидную последовательность.
# Именно так ловится «наполовину UTF-8, наполовину cp1251».
$utf8Strict = New-Object System.Text.UTF8Encoding($false, $true)

$files = Get-ChildItem -Recurse -File | Where-Object {
    $rel = $_.FullName.Substring($root.Length).TrimStart('\', '/')
    $parts = $rel -split '[\\/]'

    $skip = $false
    foreach ($p in $parts) {
        if ($p -in $skipDirs) { $skip = $true; break }
    }

    if ($skip) { return $false }

    if ($textExtensions -contains $_.Extension.ToLowerInvariant()) { return $true }

    # Shell-скрипты БЕЗ расширения. В OpenWrt это норма: служба лежит в
    # `etc/init.d/autozapret`, хук — в `etc/hotplug.d/iface/90-autozapret`,
    # и расширения у них нет. Без этой ветки самый важный файл (сама служба)
    # не проверялся вовсе: ни BOM, ни UTF-8, ни переводы строк, ни бит
    # исполнения — а именно он первым сломается на роутере.
    #
    # Признак — shebang в первых двух байтах. Читаем только начало файла.
    if ($_.Length -lt 2) { return $false }

    try {
        $head = New-Object byte[] 2
        $fs = [System.IO.File]::OpenRead($_.FullName)
        try { [void]$fs.Read($head, 0, 2) } finally { $fs.Dispose() }

        return ($head[0] -eq 0x23 -and $head[1] -eq 0x21)   # "#!"
    }
    catch {
        return $false
    }
}

Write-Host "== кодировки и переводы строк =="
Write-Host ""

foreach ($file in $files) {
    $checked++
    $rel = $file.FullName.Substring($root.Length).TrimStart('\', '/')
    $ext = $file.Extension.ToLowerInvariant()
    $bytes = [System.IO.File]::ReadAllBytes($file.FullName)

    if ($bytes.Length -eq 0) { continue }

    # ---- 1. BOM
    $hasBom = $bytes.Length -ge 3 -and $bytes[0] -eq 0xEF -and $bytes[1] -eq 0xBB -and $bytes[2] -eq 0xBF
    $start = if ($hasBom) { 3 } else { 0 }

    # ---- 2. валидность UTF-8 (без BOM-байтов)
    $payload = New-Object byte[] ($bytes.Length - $start)
    [Array]::Copy($bytes, $start, $payload, 0, $payload.Length)

    $isValidUtf8 = $true
    try { [void]$utf8Strict.GetString($payload) }
    catch { $isValidUtf8 = $false }

    # ---- 3. переводы строк
    $crlf = 0
    $lfOnly = 0

    for ($i = 0; $i -lt $bytes.Length; $i++) {
        if ($bytes[$i] -ne 10) { continue }
        if ($i -gt 0 -and $bytes[$i - 1] -eq 13) { $crlf++ } else { $lfOnly++ }
    }

    # ---- 4. не-ASCII байты
    $nonAscii = 0
    for ($i = 0; $i -lt $bytes.Length; $i++) {
        if ($bytes[$i] -gt 127) { $nonAscii++; if ($nonAscii -gt 4) { break } }
    }
    $isAscii = $nonAscii -eq 0

    # ---------------------------------------------------------------- правила

    # .cmd / .bat: CRLF обязателен, русский текст запрещён
    if ($ext -eq '.cmd' -or $ext -eq '.bat') {
        if ($lfOnly -gt 0) {
            Fail ("{0}: {1} строк с LF. cmd.exe требует CRLF, иначе блоки if/else разбираются неверно" -f $rel, $lfOnly)
        }

        if ($nonAscii -gt 0) {
            Fail ("{0}: есть не-ASCII байты. cmd печатает их как OEM — в консоли будет мусор. Только латиница" -f $rel)
        }

        # Скобка в echo внутри блока if (...) закрывает блок ДОСРОЧНО.
        # cmd парсит весь блок целиком, даже если ветка не выполняется, —
        # скрипт умирает на разборе с невнятным сообщением и кодом 255.
        $lineNo = 0
        foreach ($line in [System.IO.File]::ReadAllLines($file.FullName, [System.Text.Encoding]::UTF8)) {
            $lineNo++
            if ($line -notmatch '^\s*echo\s') { continue }
            if ($line -notmatch '[()]') { continue }

            Fail ("{0}:{1}: скобка в echo. Внутри блока if (...) она закрывает блок досрочно. Экранируйте ^( ^) или перепишите текст" -f $rel, $lineNo)
        }

        continue
    }

    # .ps1: UTF-8 с BOM, если есть кириллица (иначе PS 5.1 читает как ANSI)
    if ($ext -eq '.ps1') {
        if (-not $isValidUtf8) {
            Fail ("{0}: файл не является корректным UTF-8 (cp1251/ANSI?)" -f $rel)
        }
        elseif (-not $isAscii -and -not $hasBom) {
            Fail ("{0}: кириллица без BOM. Windows PowerShell 5.1 прочитает как ANSI и сломается" -f $rel)
        }

        if ($lfOnly -gt 0 -and $crlf -gt 0) {
            Fail ("{0}: смешанные переводы строк (CRLF {1}, LF {2})" -f $rel, $crlf, $lfOnly)
        }

        continue
    }

    # .sh: ЛЮБОЙ CRLF — ошибка, а не «допустимая примесь».
    #
    # В общей ветке ниже допускается до 5% «другого» перевода строк, и файл,
    # целиком записанный на CRLF, проходил её насквозь (lfOnly = 0, смеси нет).
    # А ломается именно он: bash на роутере или в Linux читает `\r` как часть
    # команды и отвечает `$'\r': command not found` — то есть «нет такого файла»,
    # хотя файл на месте и `bash -n` на нём молчит.
    if ($ext -eq '.sh') {
        if (-not $isValidUtf8) {
            Fail ("{0}: невалидный UTF-8 — shell прочитает байты как есть" -f $rel)
            continue
        }

        if ($crlf -gt 0) {
            Fail ("{0}: {1} строк с CRLF. Shell требует LF: с `\r` команда не найдётся" -f $rel, $crlf)
        }

        continue
    }

    # всё остальное: UTF-8 обязателен
    if (-not $isValidUtf8) {
        Fail ("{0}: невалидный UTF-8 — скорее всего часть файла в cp1251" -f $rel)
        continue
    }

    # смешанные переводы строк: оба варианта в заметном количестве
    if ($crlf -gt 0 -and $lfOnly -gt 0) {
        $min = [Math]::Min($crlf, $lfOnly)
        $total = $crlf + $lfOnly
        if ($min -gt 2 -and ($min / $total) -gt 0.05) {
            Fail ("{0}: смешанные переводы строк (CRLF {1}, LF {2})" -f $rel, $crlf, $lfOnly)
        }
    }
}

Write-Host ""
Write-Host ("проверено файлов: {0}, проблем: {1}" -f $checked, $problems)

# ---------------------------------------------------------------- .sh скрипты
#
# У shell-скриптов два требования, которых нет у остальных файлов, и оба
# ломаются молча:
#   * LF, а не CRLF — иначе bash говорит "$'\r': command not found", и это
#     читается как «нет такого файла»;
#   * бит исполнения в git — иначе после клона `./install.sh` даёт
#     «Permission denied», хотя файл на месте.
#
# core.fileMode на Windows всегда false, поэтому режим в рабочем каталоге
# ничего не значит: смотреть надо в индекс.

$git = Get-Command git -ErrorAction SilentlyContinue

if ($git) {
    # Не только `*.sh`: в OpenWrt служба и хук лежат БЕЗ расширения
    # (`etc/init.d/autozapret`, `etc/hotplug.d/iface/90-autozapret`), и
    # проверка «есть ли бит исполнения» их пропускала. А без бита после
    # клона `/etc/init.d/autozapret start` отвечает «Permission denied» —
    # и это выглядит как «пакет битый», а не как «режим файла не тот».
    $shellFiles = @(& git ls-files '*.sh' 2>$null)
    $shellFiles += @(& git ls-files 'openwrt/files/etc/init.d/*' 2>$null)
    $shellFiles += @(& git ls-files 'openwrt/files/etc/hotplug.d/*' 2>$null)
    $shellFiles = @($shellFiles | Where-Object { -not [string]::IsNullOrWhiteSpace($_) } | Sort-Object -Unique)

    foreach ($rel in $shellFiles) {
        $entry = & git ls-files -s -- $rel 2>$null

        if ($entry -and $entry -notmatch '^100755') {
            Fail ("{0}: нет бита исполнения в git (режим {1}) — после клона не запустится" -f $rel, $entry.Split()[0])
        }
    }

    if ($shellFiles.Count -gt 0 -and $problems -eq 0) {
        Ok ("shell-скриптов исполняемых: {0}" -f $shellFiles.Count)
    }
}

# ------------------------------------------------------------ синтаксис shell
#
# `bash -n` ловит опечатки, которые иначе всплывут только на роутере или в
# Linux. Уже случалось: `$_19` вместо `${19}` читается как переменная с именем
# `_19`, и проверка архитектуры падала с `arithmetic syntax error` — на живой
# прошивке, а не при разработке.
#
# ГДЕ БРАТЬ bash. `where bash` на Windows отдаёт WSL-лончер
# (`C:\Windows\System32\bash.exe`), а он получает путь в Linux, где диска `E:`
# нет, и отвечает `No such file or directory` — то есть проверка объявляет
# синтаксическую ошибку на правильном файле. Нужен Git Bash: он понимает пути
# Windows. Путь передаём в ПРЯМЫХ слешах — для bash обратный слеш это escape.
#
# Если Git Bash нет — это [skip], а не провал: не у всех он есть, и краснеть
# из-за отсутствия инструмента нельзя (правило проекта «нет файла ≠ нет движка»).

$gitBash = Join-Path ${env:ProgramFiles} 'Git\bin\bash.exe'

if (-not (Test-Path $gitBash)) {
    $gitBash = Join-Path ${env:ProgramFiles(x86)} 'Git\bin\bash.exe'
}

$shellForSyntax = @()

if ($git) {
    $shellForSyntax = @(& git ls-files '*.sh' 2>$null) | Where-Object { -not [string]::IsNullOrWhiteSpace($_) }
}

if ($shellForSyntax.Count -eq 0) {
    # нечего проверять — молчим, чтобы не плодить строк
}
elseif (-not (Test-Path $gitBash)) {
    Ok ("синтаксис shell: skip, нет Git Bash ({0} файлов)" -f $shellForSyntax.Count)
}
else {
    $syntaxBad = 0

    # $ErrorActionPreference = 'Stop' в начале файла превращает stderr внешней
    # программы в terminating error: bash пишет «syntax error» в stderr, и
    # PowerShell роняет ВЕСЬ скрипт на первой же ошибке вместо того, чтобы
    # показать [FAIL]. Проверка при этом выглядит «прошла», хотя не отработала.
    # Ровно та грабля, что записана для `git clone` — глушим на время вызова.
    $savedEap = $ErrorActionPreference
    $ErrorActionPreference = 'Continue'

    try {
        foreach ($rel in $shellForSyntax) {
            $abs = (Join-Path $root $rel) -replace '\\', '/'

            if (-not (Test-Path -LiteralPath (Join-Path $root $rel))) {
                # файл в индексе, но не на диске — это отдельная проблема, не наша
                continue
            }

            $err = & $gitBash -n $abs 2>&1
            $bashCode = $LASTEXITCODE

            if ($bashCode -ne 0) {
                $syntaxBad++
                $first = @($err | ForEach-Object { "$_" }) | Select-Object -First 1
                Fail ("{0}: синтаксическая ошибка shell — {1}" -f $rel, $first)
            }
        }
    }
    finally {
        $ErrorActionPreference = $savedEap
    }

    if ($syntaxBad -eq 0) {
        Ok ("синтаксис shell: {0} файлов" -f $shellForSyntax.Count)
    }
}

if ($problems -eq 0) {
    Write-Host "[ok]   кодировки в порядке"
    exit 0
}

exit 1