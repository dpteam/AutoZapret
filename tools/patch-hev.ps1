# Убирает JNI-обёртку (src/hev-jni.c) из сборки hev-socks5-tunnel
# и сбрасывает флаг SYNC_STOP в init(), чтобы туннель можно было перезапустить.
#
# ЗАЧЕМ ПЕРВОЕ
#   hev-jni.c — мост для Java с JNI_OnLoad. Он делает
#   FindClass("hev/htproxy/TProxyService") и падает, если такого класса нет.
#   Мы hev зовём через P/Invoke (hev_socks5_tunnel_main_from_str), Java-класс
#   нам не нужен и его нет — поэтому загрузка библиотеки завершалась аварийно:
#
#     JNI DETECTED ERROR IN APPLICATION: JNI NewGlobalRef called with
#     pending exception java.lang.ClassNotFoundException:
#     Didn't find class "hev/htproxy/TProxyService"
#     -> Fatal signal 6 (SIGABRT)
#
#   Снаружи это «приложение не запускается» без единого намёка на причину.
#
# ЗАЧЕМ ВТОРОЕ (SYNC_STOP)
#   `hev_socks5_tunnel_stop()` ставит бит SYNC_STOP
#   (hev-socks5-tunnel.c:918), а `hev_socks5_tunnel_init()` его НЕ сбрасывает
#   (:840 ставит только SYNC_SEND). Следующий `hev_socks5_tunnel_run()` на
#   этом бите выходит сразу (:878-879), и `fini()` печатает «tunnel fini».
#
#   Замерено на Infinix X6831 (Android 13, 04.12.2026): первый запуск VPN
#   работает (2584 строки hev.log, десятки tcp-сессий), а после «выключить →
#   включить» в hev.log остаётся РОВНО 5 строк
#   (init → offload → run → fini), tun0 поднят, трафик по `ip route get`
#   уходит в туннель, но сессий ноль. Снаружи — «обход включён, а сайты не
#   открываются». Лечилось только force-stop приложения.
#
#   Почему `atomic_store`, а не «вызвать run() и проигнорировать результат»:
#   после fini() `task_event == NULL`, и run() на строке 881 делает
#   `hev_task_ref(task_event)` → разыменование NULL → SIGSEGV (hev-task.c:55).
#   То есть «дёрнуть run, чтобы снять флаг» — это падение при неудачном
#   стечении, а не безобидный трюк.
#
#   Почему правка в исходнике, а не в нашем C#: `tsync` статический и в
#   динамической таблице `.so` его нет (проверено `llvm-nm -D`), из C# до
#   него не достать.
#
# ПОЧЕМУ ВИДНО НЕ ВСЕГДА
#   CheckJNI включается для debuggable сборок, а Debug-APK именно такая.
#   На релизной сборке тот же баг прошёл бы молча — чинить надо здесь.
#
# ПОЧЕМУ ОТДЕЛЬНЫЙ ФАЙЛ, А НЕ ОДНА СТРОКА В .CMD
#   В .cmd символ % означает переменную: строка вида `$(patsubst $(SRCDIR)/%...`
#   съедалась как `%SRCDIR%`-подобная подстановка, правка не применялась, а
#   ошибка была невидимой. В PowerShell той же беды нет.
#
# Запуск: powershell -File tools\patch-hev.ps1 -Source refs\hev-socks5-tunnel
param(
    [Parameter(Mandatory = $true)]
    [string]$Source
)

$ErrorActionPreference = 'Stop'

$failed = $false

# ---------------------------------------------------------------- 1. Android.mk

$mk = Join-Path $Source 'Android.mk'

if (-not (Test-Path $mk)) { throw "нет файла $mk" }

$old = 'HEV_SOCKS5_TUNNEL_SRC := $(patsubst $(SRCDIR)/%,src/%,$(SRCFILES))'
$new = 'HEV_SOCKS5_TUNNEL_SRC := $(filter-out src/hev-jni.c,$(patsubst $(SRCDIR)/%,src/%,$(SRCFILES)))'

$text = [System.IO.File]::ReadAllText($mk)

if ($text.Contains($new)) {
    Write-Host 'hev-jni.c already excluded'
}
elseif (-not $text.Contains($old)) {
    # Не «пропустить и поехали»: если строка исчезла, значит upstream поменял
    # сборку, и правка не применится. Тогда лучше упасть здесь, чем выпустить
    # APK, который падает на старте у пользователя.
    Write-Host '[FAIL] Android.mk does not contain the expected source line'
    Write-Host '       upstream changed the build; update tools\patch-hev.ps1'
    $failed = $true
}
else {
    [System.IO.File]::WriteAllText($mk, $text.Replace($old, $new))
    Write-Host 'hev-jni.c excluded from build'
}

# ---------------------------------------------------------------- 2. SYNC_STOP

$tunnel = Join-Path $Source 'src\hev-socks5-tunnel.c'

if (-not (Test-Path $tunnel)) { throw "нет файла $tunnel" }

$src = [System.IO.File]::ReadAllText($tunnel)

$badLine  = 'atomic_fetch_or (&tsync, SYNC_SEND);'
$goodLine = 'atomic_store (&tsync, SYNC_SEND);'

if ($src.Contains($goodLine)) {
    Write-Host 'SYNC_STOP reset already patched'
}
elseif ($src.Contains($badLine)) {
    # Проверяем, что это именно строка из init(), а не из stop():
    # в stop() стоит `atomic_fetch_or (&tsync, SYNC_STOP);` — её не трогаем.
    [System.IO.File]::WriteAllText($tunnel, $src.Replace($badLine, $goodLine))
    Write-Host 'SYNC_STOP reset patched (init resets the whole word)'
}
else {
    # Не нашли ожидаемую строку — значит upstream переписал init/stop.
    # Молча продолжать нельзя: без этой правки повторный запуск VPN
    # останется мёртвым, и это будет выглядеть как «программа сломалась».
    Write-Host '[FAIL] hev-socks5-tunnel.c: expected `atomic_fetch_or (&tsync, SYNC_SEND);` not found'
    Write-Host '       upstream changed init(); update tools\patch-hev.ps1'
    $failed = $true
}

if ($failed) { exit 1 }

exit 0
