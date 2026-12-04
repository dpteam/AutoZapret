<#
.SYNOPSIS
    Качает движок zapret (winws.exe + WinDivert + cygwin1) в engine\.

.DESCRIPTION
    Источник - git-репозитории, а НЕ zip-архивы. Причина: антивирусы регулярно
    блокируют скачивание zip-архива zapret-win-bundle целиком (внутри лежит
    WinDivert64.sys, который флагуется как RiskTool), хотя отдельные файлы
    проходят спокойно. git clone такой проблемы не создаёт.

    Ставим ОБА движка, каждый — из проекта, который его поддерживает:

      v1 (winws.exe)  <- bol-van/zapret-win-bundle (zapret-winws\winws.exe)
                         Flowseal с 26.11.2026 winws.exe больше не поставляет:
                         он перешёл на zapret2. Бандл ведёт автор zapret, и все
                         43 имени опций наших v1-стратегий в нём есть.
      v2 (winws2.exe) <- Flowseal/zapret-discord-youtube (тег 2.0.0)
                         С 2.0.0 Flowseal сам поставляет zapret2: winws2.exe,
                         полный lua/ (blobs.lua, wssize-compensate.lua,
                         wssize-retry.lua, quic-upgrade.lua) и новые фейки
                         quic_google2/3, tls_google2/3. До этого v2 брали из
                         форка SnAnVl — он с тех пор не двигался, и blobs.lua
                         оттуда падает с `error("N of M blobs failed")` на
                         новых стратегиях. Смешивать lua из разных источников
                         нельзя: NFQWS2_COMPAT_VER жёстко связывает exe и скрипты.

      Общее (cygwin1.dll, WinDivert.dll/.sys, фейки .bin) — берём из Flowseal.
      Дополнения (elevator.exe, killall.exe, windivert.filter/) — из бандла.

    ПОЧЕМУ ТЕГ, А НЕ main.
      `main` — это «что сейчас в ветке», то есть не воспроизводимый источник:
      завтра автор уедет вперёд, и у двух людей с одинаковым тегом нашей
      программы окажутся разные движки. Так уже случилось 26.11.2026: в
      2.0.0-rc2 Flowseal удалил bin\winws.exe, и fetch-engine падал на
      «у Flowseal нет обязательного файла» у всех, кто ставил с чистого клона.
      Тег же — это конкретный коммит: скачанный движок одинаков у всех и
      совпадает с тем, с которым проверялись наши стратегии.
      Меняется только руками, осознанно, вместе с каталогом стратегий.

    Раскладка на выходе:
      engine\bin\        winws.exe, winws2.exe, dll, sys, *.bin фейки
      engine\lua\        скрипты для winws2 (blobs.lua, zapret-*.lua)
      engine\lists\      list-*.txt, ipset-*.txt
      engine\utils\      game_filter.enabled
      engine\version.txt, engine\version2.txt
      engine\manifest.json  (SHA-256 каждого файла)

.PARAMETER Force
    Перекачать, даже если engine уже на месте.

.PARAMETER BundleRef
    Ветка/тег zapret-win-bundle. По умолчанию master.

.PARAMETER FlowsealRef
    Тег zapret-discord-youtube. По умолчанию 2.0.0 — фиксированный тег,
    а не main (см. «ПОЧЕМУ ТЕГ, А НЕ main» выше).

.PARAMETER Zapret2Ref
    Тег zapret-discord-youtube для zapret2. По умолчанию 2.0.0 — тот же, что
    FlowsealRef: NFQWS2_COMPAT_VER жёстко связывает winws2.exe и lua/.
#>
[CmdletBinding()]
param(
    [switch]$Force,
    [string]$BundleRef   = 'master',
    [string]$FlowsealRef = '2.0.0',
    [string]$Zapret2Ref  = '2.0.0'
)

$ErrorActionPreference = 'Stop'

$root    = Split-Path -Parent (Split-Path -Parent $MyInvocation.MyCommand.Path)
$engine  = Join-Path $root 'engine'
$binDir  = Join-Path $engine 'bin'
$listDir = Join-Path $engine 'lists'
$utilDir = Join-Path $engine 'utils'

if (-not $Force -and (Test-Path (Join-Path $binDir 'winws.exe'))) {
    $v = if (Test-Path (Join-Path $engine 'version.txt')) { (Get-Content (Join-Path $engine 'version.txt') -Raw).Trim() } else { '?' }
    Write-Host "[ok] engine уже установлен (версия $v) - пропускаю."
    Write-Host "     Перекачать: tools\fetch-engine.ps1 -Force"
    Write-Host "     (fakes from assets\fakes are topped up only by a full layout: -Force)"
    exit 0
}

# ---------------------------------------------------------------- prerequisites
$git = Get-Command git -ErrorAction SilentlyContinue
if (-not $git) {
    Write-Host "[ERROR] git не найден в PATH." -ForegroundColor Red
    Write-Host "        Скачайте: https://git-scm.com/download/win" -ForegroundColor Red
    Write-Host "        (или задайте GIT_BIN вручную)" -ForegroundColor Red
    exit 1
}

function EnsureDir([string]$path) {
    if (-not (Test-Path $path)) { New-Item -ItemType Directory -Path $path -Force | Out-Null }
}

$temp = Join-Path ([System.IO.Path]::GetTempPath()) ('azengine-' + [Guid]::NewGuid().ToString('N'))

function CloneRepo([string]$url, [string]$dest, [string]$ref) {
    Write-Host "      git clone --depth 1 -b $ref $url"
    # git пишет прогресс в stderr, а PowerShell 5.1 при ErrorActionPreference=Stop
    # считает любую запись в stderr ошибкой. Поэтому глушим stderr и смотрим код возврата.
    $prev = $ErrorActionPreference
    $ErrorActionPreference = 'Continue'
    try {
        & git clone --depth 1 --single-branch --branch $ref --quiet $url $dest 2>$null | Out-Null
        $code = $LASTEXITCODE
    } finally {
        $ErrorActionPreference = $prev
    }
    if ($code -ne 0) { throw "git clone не удался: $url ($ref), код $code" }
}

try {
    EnsureDir $engine
    EnsureDir $binDir
    EnsureDir $listDir
    EnsureDir $utilDir
    EnsureDir $temp

    # ---------------------------------------------------------------- flowseal
    #
    # ВАЖНО: источник бинарников — Flowseal, а не бандл.
    # Причина: Flowseal шипит ПОЛНЫЙ проверенный комплект (winws.exe, cygwin1.dll,
    # WinDivert.dll/.sys и все .bin-фейки) и тестирует свои 22 стратегии именно
    # с этими файлами. Их winws.exe отличается от бандлового (203 КБ против 223 КБ).
    # Смешивать нельзя: получится комбинация, которую никто не проверял.
    #
    # Бандл нужен только для того, чего у Flowseal нет:
    #   elevator.exe, killall.exe, windivert.filter/, lua/ (для zapret2).
    Write-Host "[1/7] конфиги и бинарники Flowseal ($FlowsealRef) ..."
    $flowDir = Join-Path $temp 'flowseal'
    CloneRepo 'https://github.com/Flowseal/zapret-discord-youtube.git' $flowDir $FlowsealRef

    $flowBin = Join-Path $flowDir 'bin'

    # ВАЖНО (изменение 26.11.2026): Flowseal УБРАЛ winws.exe из своего
    # репозитория — он перешёл на zapret2 и оставил только winws2.exe.
    # Проверено клоном: bin\winws.exe отсутствует, есть только winws2.exe.
    #
    # Поэтому обязательных файлов у Flowseal осталось три, а winws.exe (движок
    # v1, на котором работает весь каталог из 141 стратегии) берём из
    # официального бандла bol-van. Он же автор zapret, и его winws.exe —
    # исходный, а не пересобранный: опции те же (проверено по литералам —
    # все 35 имён опций наших стратегий присутствуют).
    $must = @('cygwin1.dll', 'WinDivert.dll', 'WinDivert64.sys')
    foreach ($f in $must) {
        $p = Join-Path $flowBin $f
        if (-not (Test-Path $p)) { throw "у Flowseal нет обязательного файла bin\$f" }
        Copy-Item $p (Join-Path $binDir $f) -Force
        Write-Host "      bin\$f"
    }

    # фейки Flowseal
    $fakeCount = 0
    Get-ChildItem $flowBin -File -Filter '*.bin' | ForEach-Object {
        Copy-Item $_.FullName (Join-Path $binDir $_.Name) -Force
        $fakeCount++
    }
    Write-Host "      bin\*.bin ($fakeCount файлов)"

    # списки
    $listsSrc = Join-Path $flowDir 'lists'
    $listCount = 0
    if (Test-Path $listsSrc) {
        Get-ChildItem $listsSrc -File -Filter '*.txt' | ForEach-Object {
            Copy-Item $_.FullName (Join-Path $listDir $_.Name) -Force
            $listCount++
        }
    }
    Write-Host "      lists\*.txt ($listCount файлов)"

    # версия Flowseal
    $flowVersion = 'unknown'
    $versionFile = Join-Path $flowDir '.service\version.txt'
    if (Test-Path $versionFile) {
        $flowVersion = (Get-Content $versionFile -Raw).Trim()
    } else {
        $serviceBat = Join-Path $flowDir 'service.bat'
        if (Test-Path $serviceBat) {
            $m = Select-String -Path $serviceBat -Pattern 'LOCAL_VERSION=([\d\.]+)' | Select-Object -First 1
            if ($m) { $flowVersion = $m.Matches[0].Groups[1].Value }
        }
    }

    # ---------------------------------------------------------------- zapret2
    #
    # v2 берём из Flowseal, а не из snanvl.
    #
    # ПОЧЕМУ СМЕНИЛИ ИСТОЧНИК (30.11.2026).
    #   До 2.0.0 Flowseal поставлял только v1 (winws.exe), а zapret2 жил в
    #   форке SnAnVl. В 2.0.0-rc2 Flowseal сам перешёл на zapret2: удалил
    #   winws.exe, положил winws2.exe, полный lua/ (с blobs.lua,
    #   wssize-compensate.lua, quic-upgrade.lua) и новые фейки
    #   (quic_google2/3, tls_google2/3). SnAnVl с тех пор не двигался.
    #
    #   Если оставить snanvl, сборка на чистом клоне получится с ПОЛОВИНОЙ
    #   нерабочих стратегий: blobs.lua без quic_google2/3 падает с
    #   `error("N of M blobs failed")`, и «YouTube WS» просто не стартует.
    #   При этом снаружи это выглядит как «стратегия не помогает».
    #
    #   lua из бандла по-прежнему НЕ подходит: там нет blobs.lua, а версии
    #   zapret-lib.lua расходятся. NFQWS2_COMPAT_VER связывает exe и скрипты
    #   жёстко, смешивать нельзя — поэтому lua берём из ТОГО ЖЕ репозитория
    #   и ТОГО ЖЕ тега, откуда и winws2.exe. Разные ref у FlowsealRef и
    #   Zapret2Ref — это ровно тот случай, когда blobs.lua не знает блобов,
    #   которые ждёт exe, и падает с `error("N of M blobs failed")`, то есть
    #   не запускается НИ ОДНА v2-стратегия.
    Write-Host "[2/7] zapret2 ($Zapret2Ref) ..."
    $z2Dir = Join-Path $temp 'zapret2'
    $z2Ok = $true

    # Тот же репозиторий, что и v1: клонировать второй раз незачем (это минуты
    # и лишний трафик). Достаточно взять уже скачанный клон.
    if ($Zapret2Ref -eq $FlowsealRef -and (Test-Path $flowDir)) {
        $z2Dir = $flowDir
        Write-Host "      беру из клона Flowseal ($Zapret2Ref) — тот же репозиторий"
    } else {
        try {
            CloneRepo 'https://github.com/Flowseal/zapret-discord-youtube.git' $z2Dir $Zapret2Ref
        } catch {
            $z2Ok = $false
            Write-Host "      [warn] zapret2 недоступен — останется только v1" -ForegroundColor Yellow
        }
    }

    $z2Version = ''
    if ($z2Ok) {
        $z2Bin = Join-Path $z2Dir 'bin'
        if (Test-Path (Join-Path $z2Bin 'winws2.exe')) {
            Copy-Item (Join-Path $z2Bin 'winws2.exe') (Join-Path $binDir 'winws2.exe') -Force
            Write-Host "      bin\winws2.exe"
        } else {
            Write-Host "      [warn] у zapret2 нет bin\winws2.exe" -ForegroundColor Yellow
        }

        # lua — ЦЕЛИКОМ из zapret2.
        #
        # Копируется каталог, а не список имён. Это принципиально: в 2.0.0
        # появился wssize-retry.lua, на который ссылается стратегия
        # `--lua-init=@"..\lua\wssize-retry.lua"` (YouTube WS). Список имён
        # в скрипте означал бы, что новый файл молча не доедет, и стратегия
        # упадёт на «cannot open» уже у человека.
        $z2Lua = Join-Path $z2Dir 'lua'
        if (Test-Path $z2Lua) {
            $luaDir = Join-Path $engine 'lua'
            if (Test-Path $luaDir) { Remove-Item $luaDir -Recurse -Force }
            Copy-Item $z2Lua $luaDir -Recurse -Force

            # Сверяем не «сколько файлов», а ИМЕНА: каталог целиком скопировать
            # можно, а вот расхождение имён означает, что копирование не удалось
            # (например, файл занят) — и тогда lua неполный, а выглядит полным.
            $luaSrc = @(Get-ChildItem $z2Lua -File -Filter '*.lua' | ForEach-Object { $_.Name })
            $luaDst = @(Get-ChildItem $luaDir -File -Filter '*.lua' | ForEach-Object { $_.Name })
            $luaLost = @($luaSrc | Where-Object { $luaDst -notcontains $_ })
            if ($luaLost.Count -gt 0) {
                throw "lua скопирован не целиком: нет $($luaLost -join ', ')"
            }
            Write-Host "      lua\ ($($luaDst.Count) файлов: $($luaDst -join ', '))"
        }

        # фейки, которых нет ни у кого другого.
        #
        # Без них blobs.lua падает целиком: он грузит ВСЕ блобы разом и
        # проверяет наличие каждого. Один отсутствующий файл — и ни одна
        # стратегия не запускается, хотя все остальные файлы на месте.
        foreach ($fake in @(
            'quic_initial_www_google_com_2.bin',
            'quic_initial_www_google_com_3.bin',
            'tls_clienthello_www_google_com_2.bin',
            'tls_clienthello_www_google_com_3.bin')) {
            $src = Join-Path $z2Bin $fake
            if (Test-Path $src) {
                Copy-Item $src (Join-Path $binDir $fake) -Force
                Write-Host "      bin\$fake"
            } else {
                Write-Host "      [warn] нет $fake — blobs.lua не соберётся" -ForegroundColor Yellow
            }
        }

        # версия zapret2
        #
        # Из .service\version.txt берём как есть, НО автор этот файл обновляет
        # не всегда: в 2.0.0-rc2 там стояло 1.10.4, хотя внутри уже zapret2.
        # Писать в version2.txt «1.10.4» — значит врать в UI: человек выбрал
        # стратегию из 2.0.0, а программа показывает чужой номер.
        #
        # Порядок доверия:
        #   1) ref, если он сам выглядит тегом (`2.0.0`) — это то, что мы
        #      ЯВНО попросили склонировать, и .service\version.txt тут ни при чём;
        #   2) `git describe --tags` — факт из истории: на main после тега он
        #      даёт `2.0.0-N-g<hash>`, то есть «N коммитов после тега»;
        #   3) .service\version.txt — слово автора, если git ничего не сказал.
        #
        # На shallow-клоне (`--depth 1`) describe работает, потому что тег
        # тянется вместе с коммитом, — проверено на 2.0.0 (даёт `2.0.0`).
        $z2VersionFile = Join-Path $z2Dir '.service\version.txt'
        $z2AuthorVersion = ''
        if (Test-Path $z2VersionFile) {
            $z2AuthorVersion = (Get-Content $z2VersionFile -Raw).Trim()
        }
        $z2Version = $z2AuthorVersion

        $z2Describe = ''
        try {
            # stderr глушим: без тегов git пишет `fatal:` и PowerShell считает
            # это ошибкой при ErrorActionPreference=Stop.
            $z2Describe = (& git -C $z2Dir describe --tags 2>&1 | Out-String).Trim()
        } catch {
            $z2Describe = ''
        }

        # `2.0.0-rc2-3-g7b09000` -> `2.0.0-rc2`.
        #
        # Хвост `-<N>-g<hash>` означает «N коммитов после тега», и в номер
        # версии он не входит. Отрезаем ТОЛЬКО его: `-rc2` — часть тега, и
        # жадный разбор по дефису превратил бы 2.0.0-rc2 в 2.0.0.
        $fromTag = ($z2Describe -replace '-\d+-g[0-9a-f]+$', '').TrimStart('v')

        if ($fromTag -match '^\d+\.\d+\.\d+') {
            $z2Version = $fromTag
        }

        # Явный тег в ref — самый сильный факт: мы склонировали ровно его.
        $refVersion = $Zapret2Ref.TrimStart('v')
        if ($refVersion -match '^\d+\.\d+\.\d+') {
            $z2Version = $refVersion
        }

        if ($z2Version.Length -gt 0 -and $z2Version -ne $z2AuthorVersion -and $z2AuthorVersion.Length -gt 0) {
            Write-Host "      версия: $z2Version (в .service\version.txt у автора $z2AuthorVersion)"
        }
    }

    # ---------------------------------------------------------------- bundle
    # Только дополнения, которых нет ни у Flowseal, ни у snanvl.
    Write-Host "[3/7] дополнения из zapret-win-bundle ($BundleRef) ..."
    $bundleDir = Join-Path $temp 'bundle'
    $bundleOk = $true
    try {
        CloneRepo 'https://github.com/bol-van/zapret-win-bundle.git' $bundleDir $BundleRef
    } catch {
        $bundleOk = $false
        Write-Host "      [warn] бандл недоступен — обойдёмся без дополнений" -ForegroundColor Yellow
    }

    if ($bundleOk) {
        $winwsSrc = Join-Path $bundleDir 'zapret-winws'

        # winws.exe — движок v1. Единственный источник: Flowseal его больше
        # не поставляет (перешёл на zapret2). Без него 141 стратегия каталога
        # не запустится, а приложение покажет «движок не установлен».
        $winwsExe = Join-Path $winwsSrc 'winws.exe'
        if (Test-Path $winwsExe) {
            Copy-Item $winwsExe (Join-Path $binDir 'winws.exe') -Force
            Write-Host "      bin\winws.exe (движок v1 из бандла bol-van)"
        } else {
            Write-Host "      [ERROR] в бандле нет zapret-winws\winws.exe" -ForegroundColor Red
            throw "нет winws.exe ни у Flowseal, ни в бандле — движок v1 собрать не из чего"
        }

        foreach ($f in @('elevator.exe', 'killall.exe', 'windivert_delete.cmd', 'enable_timestamps.cmd', '_CMD_ADMIN.cmd')) {
            $p = Join-Path $winwsSrc $f
            if (Test-Path $p) { Copy-Item $p (Join-Path $binDir $f) -Force }
        }

        $filterSrc = Join-Path $winwsSrc 'windivert.filter'
        if (Test-Path $filterSrc) {
            Copy-Item $filterSrc (Join-Path $binDir 'windivert.filter') -Recurse -Force
            Write-Host "      bin\windivert.filter\"
        }

        # фейки бандла — только те, которых нет
        $filesSrc = Join-Path $winwsSrc 'files'
        if (Test-Path $filesSrc) {
            $added = 0
            Get-ChildItem $filesSrc -File | ForEach-Object {
                $dest = Join-Path $binDir $_.Name
                if (-not (Test-Path $dest)) { Copy-Item $_.FullName $dest -Force; $added++ }
            }
            if ($added -gt 0) { Write-Host "      bin\*.bin (+$added из бандла)" }
        }

        # Фейки, которых нет у Flowseal, но которые нужны набору StressOzz.
        # Список явный, а не «все .bin из blockcheck»: в blockcheck лежат
        # фейки для чужих протоколов (isakmp, wireguard, http, dht, zero_*),
        # наш валидатор их не знает и справедливо считает «не TLS/QUIC/STUN».
        # Скопировать всё — значит завалить проверку «все фейки валидны».
        #
        # quic_initial_4pda.to.bin и quic_initial_dbankcloud_ru.bin нужны
        # набору Zapret-Mods (игровые моды peshk0v): без них его QUIC-профили
        # ссылаются на несуществующие файлы, и winws молча ничего не делает.
        $bundleFakes = Join-Path $bundleDir 'blockcheck\zapret\files\fake'
        $extraFakes = @(
            'tls_clienthello_gosuslugi_ru.bin',
            'tls_clienthello_vk_com.bin',
            'quic_initial_4pda.to.bin',
            'quic_initial_dbankcloud_ru.bin'
        )

        if (Test-Path $bundleFakes) {
            $added = 0
            foreach ($f in $extraFakes) {
                $src = Join-Path $bundleFakes $f
                $dest = Join-Path $binDir $f
                if ((Test-Path $src) -and -not (Test-Path $dest)) { Copy-Item $src $dest -Force; $added++ }
            }
            if ($added -gt 0) { Write-Host "      bin\*.bin (+$added для наборов StressOzz и Zapret-Mods)" }
        }

        # 4pda.bin — псевдоним, а не отдельный фейк.
        #
        # Набор Zapret-Mods (игровые моды) ссылается на `%BIN%4pda.bin`, а файла
        # с таким именем нет ни в одном бандле: автор держал его у себя. По роли
        # это TLS ClientHello к 4pda.to в `--dpi-desync-split-seqovl-pattern`,
        # то есть ровно `tls_clienthello_4pda_to.bin`. StressOzz подставлял то же
        # самое, и это записано в tools\import-stressozz.js.
        #
        # Делаем копию с ожидаемым именем, а не правим чужие .bat: правка .bat
        # разошлась бы с оригиналом, а псевдоним виден в каталоге фейков.
        $alias4pda = Join-Path $binDir '4pda.bin'
        $real4pda = Join-Path $binDir 'tls_clienthello_4pda_to.bin'

        if ((Test-Path $real4pda) -and -not (Test-Path $alias4pda)) {
            Copy-Item $real4pda $alias4pda -Force
            Write-Host "      bin\4pda.bin (псевдоним tls_clienthello_4pda_to.bin, нужен Zapret-Mods)"
        }
    }

    # ---------------------------------------------------------------- utils
    Write-Host "[4/7] служебные файлы ..."
    $utilsSrc = Join-Path $flowDir 'utils'
    if (Test-Path $utilsSrc) {
        Get-ChildItem $utilsSrc -File | ForEach-Object {
            Copy-Item $_.FullName (Join-Path $utilDir $_.Name) -Force
        }
    }

    # игровой фильтр по умолчанию выключен
    $gf = Join-Path $utilDir 'game_filter.enabled'
    if (-not (Test-Path $gf)) { Set-Content -Path $gf -Value 'off' -Encoding ASCII -NoNewline }

    # пользовательские списки создаём пустыми, чтобы winws не ругался на отсутствие
    foreach ($name in @('list-general-user.txt', 'list-exclude-user.txt', 'ipset-exclude-user.txt')) {
        $p = Join-Path $listDir $name
        if (-not (Test-Path $p)) { Set-Content -Path $p -Value '' -Encoding ASCII }
    }

    # ---------------------------------------------------------------- fakes top-up
    #
    # Часть фейков есть ТОЛЬКО в assets\fakes (каталог в git), а источники
    # движка их не поставляют: Flowseal кладёт свои bin\*.bin, бандл — свои
    # blockcheck\zapret\files\fake. Стратегия же ссылается на `${BIN}\<имя>.bin`,
    # то есть на engine\bin, и если файла там нет, winws молча ничего не делает:
    # снаружи это «стратегия не помогает», а в логе тишина.
    #
    # Поэтому после раскладки источников дотягиваем недостающее из assets\fakes.
    # Копируем ТОЛЬКО отсутствующие: -Force не должен затирать скачанное из
    # источников (там файлы проверены авторами движка).
    #
    # Имена берём регуляркой по сырому тексту, а не через ConvertFrom-Json:
    # PowerShell считает JSON регистронезависимым и падает на ключах, которые
    # отличаются только регистром, — а JSON это допускает.
    Write-Host "[5/7] фейки из assets\fakes ..."
    $fakesSrc = Join-Path $root 'assets\fakes'
    $stratDir = Join-Path $root 'assets\strategies'

    if (-not (Test-Path $fakesSrc)) {
        Write-Host "      [skip] assets\fakes not found - step skipped"
    } elseif (-not (Test-Path $stratDir)) {
        Write-Host "      [skip] assets\strategies not found - step skipped"
    } else {
        $referenced = New-Object System.Collections.ArrayList
        $seen = @{}
        foreach ($sf in @('strategies.v1.json', 'strategies.v2.json')) {
            $sp = Join-Path $stratDir $sf
            if (-not (Test-Path $sp)) { continue }
            $raw = Get-Content $sp -Raw
            foreach ($m in [regex]::Matches($raw, '[A-Za-z0-9_.\-]+\.bin')) {
                if ($seen.ContainsKey($m.Value)) { continue }
                $seen[$m.Value] = 1
                $referenced.Add($m.Value) | Out-Null
            }
        }

        $copied  = 0
        $missing = New-Object System.Collections.ArrayList
        foreach ($name in $referenced) {
            $dest = Join-Path $binDir $name
            if (Test-Path $dest) { continue }

            $src = Join-Path $fakesSrc $name
            if (Test-Path $src) {
                Copy-Item $src $dest -Force
                $copied++
            } else {
                $missing.Add($name) | Out-Null
            }
        }

        Write-Host "      refs: $($referenced.Count), topped up: $copied, missing everywhere: $($missing.Count)"
        foreach ($name in $missing) {
            Write-Host "      [warn] $name - referenced by a strategy, absent in sources and in assets\fakes" -ForegroundColor Yellow
        }
    }

    # ---------------------------------------------------------------- blobs.lua
    #
    # blobs.lua грузит ВСЕ блобы разом и падает, если хоть одного нет:
    # `error("N of M blobs failed")`. Один отсутствующий .bin — и не
    # запускается НИ ОДНА v2-стратегия, хотя exe, lua и остальные 26 файлов
    # на месте. Снаружи это «стратегия не помогает», в журнале — одна строка
    # про блобы, которую никто не связывает с движком.
    #
    # Поэтому сверяем имена из blobs.lua с тем, что реально лежит в engine\bin.
    # Список берём из самого скрипта, а не из головы: в 2.0.0 он вырос
    # (quic_google2/3, tls_google2/3, stun2, ACTIVE_*), и зашитый список имён
    # отставал бы молча.
    Write-Host "[6/7] blobs.lua против фейков ..."
    $blobsLua = Join-Path $engine 'lua\blobs.lua'
    if (-not (Test-Path $blobsLua)) {
        Write-Host "      [skip] engine\lua\blobs.lua нет - v2 не установлен"
    } else {
        $blobNames = New-Object System.Collections.ArrayList
        $blobSeen = @{}
        foreach ($m in [regex]::Matches((Get-Content $blobsLua -Raw), '"[A-Za-z0-9_.\-]+\.bin"')) {
            $n = $m.Value.Trim('"')
            if ($blobSeen.ContainsKey($n)) { continue }
            $blobSeen[$n] = 1
            $blobNames.Add($n) | Out-Null
        }

        $blobMissing = New-Object System.Collections.ArrayList
        foreach ($n in $blobNames) {
            if (-not (Test-Path (Join-Path $binDir $n))) { $blobMissing.Add($n) | Out-Null }
        }

        Write-Host "      blobs: $($blobNames.Count), отсутствуют: $($blobMissing.Count)"
        if ($blobMissing.Count -gt 0) {
            foreach ($n in $blobMissing) {
                # Откуда именно брать: подсказка должна быть проверяемой,
                # иначе человек ищет файл «где-то у Flowseal».
                $hint = 'в источниках движка нет - искать в Flowseal bin\ и assets\fakes'
                if (Test-Path (Join-Path $fakesSrc $n)) { $hint = 'есть в assets\fakes, но не скопирован' }
                elseif (Test-Path (Join-Path $flowBin $n)) { $hint = 'есть в bin\ Flowseal, но не скопирован' }
                Write-Host "      [ERROR] $n - $hint" -ForegroundColor Red
            }
            throw "blobs.lua не соберётся: нет $($blobMissing.Count) из $($blobNames.Count) блобов. Без них падают ВСЕ v2-стратегии (error N of M blobs failed)"
        }
    }

    # ---------------------------------------------------------------- manifest
    Write-Host "[7/7] считаю SHA-256 ..."
    $entries = @()
    Get-ChildItem $engine -Recurse -File | Where-Object { $_.Name -ne 'manifest.json' } | ForEach-Object {
        $rel = $_.FullName.Substring($engine.Length).TrimStart('\')
        $hash = (Get-FileHash $_.FullName -Algorithm SHA256).Hash.ToLowerInvariant()
        $entries += [pscustomobject]@{ path = $rel; size = $_.Length; sha256 = $hash }
    }

    $bundleCommit = (& git -C $bundleDir rev-parse --short HEAD 2>$null)
    $flowCommit   = (& git -C $flowDir   rev-parse --short HEAD 2>$null)
    $z2Commit     = ''
    if ($z2Ok) { $z2Commit = (& git -C $z2Dir rev-parse --short HEAD 2>$null) }

    $manifest = [pscustomobject]@{
        generatedAt = (Get-Date).ToString('o')
        bundle      = @{ repo = 'bol-van/zapret-win-bundle'; ref = $BundleRef; commit = "$bundleCommit" }
        v1          = @{ repo = 'Flowseal/zapret-discord-youtube'; ref = $FlowsealRef; commit = "$flowCommit"; version = $flowVersion }
        v2          = @{ repo = 'Flowseal/zapret-discord-youtube'; ref = $Zapret2Ref; commit = "$z2Commit"; version = $z2Version }
        fileCount   = $entries.Count
        files       = $entries
    }
    $manifest | ConvertTo-Json -Depth 6 | Set-Content -Path (Join-Path $engine 'manifest.json') -Encoding UTF8

    # ---------------------------------------------------------------- version
    Set-Content -Path (Join-Path $engine 'version.txt') -Value $flowVersion -Encoding ASCII -NoNewline
    if ($z2Version.Length -gt 0) {
        Set-Content -Path (Join-Path $engine 'version2.txt') -Value $z2Version -Encoding ASCII -NoNewline
    }
    Write-Host "готово."

    $binSize  = [int](((Get-ChildItem $binDir  -Recurse -File | Measure-Object Length -Sum).Sum) / 1MB)
    $listSize = [int](((Get-ChildItem $listDir -Recurse -File | Measure-Object Length -Sum).Sum) / 1KB)
    Write-Host ""
    Write-Host "  v1 Flowseal     : $flowVersion ($flowCommit)"
    if ($z2Version.Length -gt 0) {
        Write-Host "  v2 zapret2      : $z2Version ($z2Commit)"
    } else {
        Write-Host "  v2 zapret2      : не установлен"
    }
    Write-Host "  bundle commit   : $bundleCommit"
    Write-Host "  bin\            : $binSize МБ"
    Write-Host "  lists\          : $listSize КБ"
    Write-Host "  файлов в манифесте: $($entries.Count)"
    Write-Host ""
    exit 0
}
catch {
    Write-Host "[ERROR] $($_.Exception.Message)" -ForegroundColor Red
    exit 1
}
finally {
    Remove-Item $temp -Recurse -Force -ErrorAction SilentlyContinue
}
