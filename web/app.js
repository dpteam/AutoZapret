/* ==========================================================================
   AutoZapret — клиентская часть интерфейса.

   Правила:
     * общение с ядром ТОЛЬКО через chrome.webview.postMessage;
     * наружу уходит { action: "...", ... }, внутрь приходит { type: "...", ... };
     * никакой бизнес-логики: только отрисовка состояния и сбор пользовательского ввода;
     * тяжёлые перерисовки — с дебаунсом, иначе UI умирает на потоке логов.
   ========================================================================== */

(function () {
    "use strict";

    // ------------------------------------------------------------ транспорт

    var host = window.chrome && window.chrome.webview ? window.chrome.webview : null;

    function send(action, payload) {
        if (!host) {
            console.warn("chrome.webview недоступен — сообщение не отправлено:", action);
            return;
        }
        var message = payload || {};
        message.action = action;
        host.postMessage(message);
    }

    // ------------------------------------------------------------ состояние

    var state = {};
    var logLines = [];
    var logRenderTimer = null;
    var saveTimer = null;
    var pendingSettings = {};
    var netSpeedTimer = null;
    var proxyTimer = null;
    var engineDownloadBound = false;

    // ------------------------------------------------------------- локализация
    //
    // Ключ словаря — русский исходный текст (подход gettext: msgid = исходная
    // строка). Почему так, а не data-i18n на каждом узле: разметка уже написана
    // по-русски, и расставлять ключи по 650 строкам — это сотни правок, каждая
    // из которых может сломать вёрстку. Здесь же ноль изменений в HTML.
    //
    // Что переводится: интерфейс — подписи, кнопки, подсказки, заголовки.
    // Что НЕ переводится: тексты, которые присылает движок (диагностика, логи,
    // названия проверок). Они рождаются в C# и живут в русском.
    var i18nDict = null;          // null = русский, перевод не нужен
    var i18nLang = "ru";
    var lastPreflight = [];       // последняя проверка готовности
    var elevationHintShown = false;

    function t(source) {
        if (!i18nDict || !source) return source;

        var value = i18nDict[source];
        return typeof value === "string" ? value : source;
    }

    /// <summary>Шаблон с подстановками: tf("{0} из {1}", a, b).</summary>
    function tf(source) {
        var text = t(source);
        for (var i = 1; i < arguments.length; i++) {
            text = text.split("{" + (i - 1) + "}").join(String(arguments[i]));
        }
        return text;
    }

    // ------------------------------------------------------- занятые кнопки
    //
    // Кнопка, которая на время операции меняет подпись и блокируется, обязана
    // вернуться в исходное состояние. Раньше каждая делала это сама, и половина
    // забывала: «Пересоздаю…» оставалось висеть уже после того, как hosts был
    // пересоздан, и человек жал кнопку снова, не понимая, сработало ли.
    //
    // Поэтому состояние кнопки хранится здесь, а не в замыкании обработчика.
    // Только из общего места можно сбросить всё разом: после отказа в правах,
    // при исключении в ядре, по таймауту.
    var busyButtons = {};

    /// Заблокировать кнопку с новой подписью.
    ///
    /// timeoutMs — страховка. Если ответ потерялся (ранний return, исключение,
    /// отмена UAC), кнопка сама вернётся и напишет в консоль, вместо того чтобы
    /// остаться «занятой» до перезапуска программы.
    function busyBtn(id, label, timeoutMs) {
        var el = document.getElementById(id);
        if (!el) return;

        if (!busyButtons[id]) {
            busyButtons[id] = { label: el.textContent, timer: 0 };
        } else if (busyButtons[id].timer) {
            clearTimeout(busyButtons[id].timer);
            busyButtons[id].timer = 0;
        }

        el.disabled = true;
        el.textContent = label;

        var wait = timeoutMs || 30000;

        busyButtons[id].timer = setTimeout(function () {
            console.warn("кнопка " + id + " не получила ответа за " + wait + " мс");
            idleBtn(id);
        }, wait);
    }

    /// Вернуть кнопку в исходное состояние.
    function idleBtn(id) {
        var el = document.getElementById(id);
        var saved = busyButtons[id];
        if (!el || !saved) return;

        if (saved.timer) clearTimeout(saved.timer);
        delete busyButtons[id];

        el.disabled = false;
        el.textContent = saved.label;
    }

    /// Сбросить все занятые кнопки.
    function idleAllButtons() {
        Object.keys(busyButtons).forEach(idleBtn);
    }

    // ------------------------------------------------- опасное подтверждение
    //
    // Зачем своё окно, а не window.confirm: у системного диалога нет способа
    // заставить человека ПОДОЖДАТЬ. А ожидание — единственное, что работает
    // против «нажал не думая»: предупреждения читают первые два раза.
    //
    // Порядок строго такой (со слов заказчика, «как в Xiaomi»):
    //   1. «Отмена» доступна сразу — уйти можно в любой момент;
    //   2. «ОК» заблокирована и показывает обратный отсчёт;
    //   3. после согласия — ВТОРОЕ предупреждение, короткое и злое;
    //   4. только потом действие.
    //
    // Отсчёт не блокирует интерфейс: это setTimeout, а не sleep, — иначе
    // окно замирало бы и человек решил бы, что программа повисла.
    var dangerTimer = null;
    var dangerCallback = null;
    var dangerSecondStage = false;

    /// opts: { title, text, extra, wait, confirm, onConfirm }
    function dangerConfirm(opts) {
        var overlay = document.getElementById("danger-overlay");
        if (!overlay) {
            // разметки нет — не оставляем человека без возможности подтвердить
            if (window.confirm((opts.text || "") + "\n\n" + (opts.confirm || "")) && opts.onConfirm) {
                opts.onConfirm();
            }
            return;
        }

        var title = document.getElementById("danger-title");
        var text = document.getElementById("danger-text");
        var extra = document.getElementById("danger-extra");
        var ok = document.getElementById("danger-ok");
        var hint = document.getElementById("danger-hint");

        if (title) title.textContent = opts.title || t("Вы точно уверены?");
        if (text) text.textContent = opts.text || "";
        if (extra) extra.textContent = "";        // показывается после согласия
        if (hint) hint.textContent = opts.hint || "";

        dangerCallback = opts;
        dangerSecondStage = false;

        var wait = Math.max(0, opts.wait || 0);

        if (ok) {
            // wait = 0 — это «подтверждение без отсчёта», и кнопка обязана быть
            // доступна сразу. Иначе она осталась бы заблокированной навсегда:
            // отсчёт, который её включает, просто не запустится.
            ok.disabled = wait > 0;
            ok.textContent = wait > 0 ? "Подождите " + wait + "…" : t("Да, продолжить");
        }

        overlay.style.display = "flex";

        // фокус на «Отмену»: если человек нажмёт Enter не читая, он отменит,
        // а не подтвердит. Это осознанно несимметрично.
        var cancel = document.getElementById("danger-cancel");
        if (cancel) { try { cancel.focus(); } catch (e) { } }

        if (wait > 0) startDangerCountdown(wait);
    }

    function startDangerCountdown(seconds) {
        var ok = document.getElementById("danger-ok");
        var left = seconds;

        if (dangerTimer) clearInterval(dangerTimer);

        dangerTimer = setInterval(function () {
            left--;

            if (left > 0) {
                if (ok) ok.textContent = "Подождите " + left + "…";
                return;
            }

            clearInterval(dangerTimer);
            dangerTimer = null;

            if (ok) {
                ok.disabled = false;
                ok.textContent = t("Да, я понимаю риск");
            }
        }, 1000);
    }

    function closeDanger() {
        var overlay = document.getElementById("danger-overlay");
        if (overlay) overlay.style.display = "none";

        if (dangerTimer) { clearInterval(dangerTimer); dangerTimer = null; }

        dangerCallback = null;
        dangerSecondStage = false;
    }

    function bindDanger() {
        var cancel = document.getElementById("danger-cancel");
        if (cancel) cancel.addEventListener("click", function () { closeDanger(); });

        var ok = document.getElementById("danger-ok");
        if (ok) ok.addEventListener("click", function () {
            if (ok.disabled) return;               // отсчёт ещё идёт

            var opts = dangerCallback;
            if (!opts) { closeDanger(); return; }

            // Два этапа в одном обработчике, а не в двух: второй обработчик,
            // добавленный «поверх» первого, срабатывал бы вместе с ним —
            // окно закрывалось бы и одновременно заново показывало текст.
            // Этап хранится в флаге, и это единственное место, где он меняется.
            var extra = document.getElementById("danger-extra");

            if (!dangerSecondStage && extra && opts.extra) {
                dangerSecondStage = true;

                extra.textContent = opts.extra;
                ok.disabled = true;
                ok.textContent = t("Понятно, продолжить");

                // задержка без отсчёта: подтверждение уже получено, и заставлять
                // ждать второй раз — издевательство, а не забота
                setTimeout(function () { ok.disabled = false; }, 400);
                return;
            }

            closeDanger();
            if (opts.onConfirm) opts.onConfirm();
        });

        // Esc = отмена. Привычка сильнее кнопки, и это безопасное действие.
        document.addEventListener("keydown", function (e) {
            var overlay = document.getElementById("danger-overlay");
            if (!overlay || overlay.style.display === "none") return;
            if (e.key === "Escape") { e.preventDefault(); closeDanger(); }
        });
    }

    function applyLanguage(lang, json) {
        i18nLang = lang === "en" ? "en" : "ru";

        if (i18nLang === "en" && json) {
            try {
                var parsed = JSON.parse(json);
                i18nDict = parsed && typeof parsed === "object" ? parsed : null;
            } catch (e) {
                console.warn("словарь перевода не разобран:", e);
                i18nDict = null;
            }
        } else {
            i18nDict = null;
        }

        document.documentElement.lang = i18nLang;
        translateDom();

        // динамические подписи (статус, подсказки движка) уже отрисованы
        // по-русски — перерисуем из последнего состояния
        if (state && state.version) renderState(state);

        // Списки стратегий пересобираем отдельно: подписи групп, заголовки и
        // счётчики секций строятся в момент отрисовки, поэтому translateDom
        // их не видит — после смены языка они остались бы русскими.
        if (strategyItems.length > 0) renderStrategies(strategyItems);
        if (strategySections.length > 0) renderSections(strategySections, strategyItems);
    }

    /// <summary>
    /// Переводит статический текст в разметке: текстовые узлы, placeholder и title.
    /// Пробелы по краям сохраняются, чтобы не поехала вёрстка.
    /// </summary>
    function translateDom() {
        if (!i18nDict) return;

        var walker = document.createTreeWalker(document.body, NodeFilter.SHOW_TEXT, null);
        var nodes = [];

        while (walker.nextNode()) {
            var node = walker.currentNode;
            var parent = node.parentNode;

            // внутри тега script лежит весь app.js — его переводить нельзя
            if (parent && (parent.nodeName === "SCRIPT" || parent.nodeName === "STYLE")) continue;
            nodes.push(node);
        }

        for (var i = 0; i < nodes.length; i++) {
            var value = nodes[i].nodeValue;
            if (!value || !/[А-Яа-яЁё]/.test(value)) continue;

            var key = value.replace(/\s+/g, " ").trim();
            var translated = i18nDict[key];
            if (typeof translated !== "string") continue;

            var lead = value.match(/^\s*/)[0];
            var trail = value.match(/\s*$/)[0];
            nodes[i].nodeValue = lead + translated + trail;
        }

        var withPlaceholder = document.querySelectorAll("[placeholder]");
        for (var p = 0; p < withPlaceholder.length; p++) {
            var ph = withPlaceholder[p].getAttribute("placeholder");
            var phKey = ph.replace(/\s+/g, " ").trim();
            if (i18nDict[phKey]) withPlaceholder[p].setAttribute("placeholder", i18nDict[phKey]);
        }

        var withTitle = document.querySelectorAll("[title]");
        for (var k = 0; k < withTitle.length; k++) {
            var ti = withTitle[k].getAttribute("title");
            var tiKey = ti.replace(/\s+/g, " ").trim();
            if (i18nDict[tiKey]) withTitle[k].setAttribute("title", i18nDict[tiKey]);
        }
    }

    // ------------------------------------------------------------ навигация

    function showScreen(name) {
        if (name !== "settings") hideSecret();
        var screens = document.querySelectorAll(".screen");
        for (var i = 0; i < screens.length; i++) {
            screens[i].classList.toggle("active", screens[i].id === "screen-" + name);
        }
        var navs = document.querySelectorAll(".nav-item");
        for (var j = 0; j < navs.length; j++) {
            navs[j].classList.toggle("active", navs[j].getAttribute("data-screen") === name);
        }
        document.querySelector(".content").scrollTop = 0;

        // экраны с данными подтягивают их при открытии
        if (name === "diag") {
            send("fakes.quic");
        }
        if (name === "lists") {
            send("lists.get", { kind: "general" });
            send("lists.get", { kind: "exclude" });
            send("lists.catalog");
            send("fakes.scan");
        }
        if (name === "fixes") {
            // Карточка hosts переехала сюда, поэтому её данные нужны здесь.
            // Иначе экран открывается пустым, а человек думает, что наборов нет.
            send("hosts.fixes");
            send("hosts.raw.get");
            send("fixes.list");
        }
        if (proxyTimer) { clearInterval(proxyTimer); proxyTimer = null; }
        if (name === "proxy" && state.platform !== "linux") {
            send("proxy.state");
            proxyTimer = setInterval(function () { if (!document.hidden) send("proxy.state"); }, 2000);
        }
        if (name === "settings") {
            // Карточка HTTP-прокси живёт в настройках: порт, адрес и
            // переменные окружения. Без запроса она открывается с «—».
            send("httpproxy.state");
            send("httpproxy.envState");
        }
        if (name === "logs") {
            // логи запрашиваем при входе: экран не должен открываться пустым
            // и ждать, пока человек догадается нажать «Обновить»
            send("logs.get");
        }
        if (name === "home") {
            // DNS и служба теперь на главной: карточки должны открываться
            // с настоящим состоянием, а не с «—» до первого захода
            send("browser.doh.get");
            send("sysdns.get");
            send("doh.get");
            send("service.get");
            send("onboarding.state");
        }
        if (name === "diag") {
            // идёт ли уже проверка: экран должен открываться с этим знанием,
            // иначе кнопки выглядят свободными, а нажатие молча отклоняется
            send("diag.state");
            send("own.state");
            send("own.compat");
            send("diag.targets", { engine: diagTestEngineKey() });
        }

        // скорость сети нужна только на главной: опрос раз в секунду
        // на других экранах — лишний трафик моста впустую
        updateNetSpeedPolling(name === "home");
    }

    /// <summary>
    /// Опрос скорости сети раз в секунду, только пока открыта главная.
    /// Первый замер всегда нулевой (разница с прошлым), поэтому подпись
    /// показываем после второго ответа — иначе «0 Б/с» выглядит как поломка.
    /// </summary>
    function updateNetSpeedPolling(active) {
        if (netSpeedTimer) { clearInterval(netSpeedTimer); netSpeedTimer = null; }

        var el = document.getElementById("net-speed");
        if (!active) { if (el) el.textContent = "—"; return; }

        send("net.speed");
        netSpeedTimer = setInterval(function () { send("net.speed"); }, 1000);
    }

    function renderNetSpeed(msg) {
        var el = document.getElementById("net-speed");
        if (!el) return;

        if (!msg.ok) { el.textContent = "нет данных"; return; }

        el.textContent = "↓ " + msg.downText + "   ↑ " + msg.upText;
    }

    function initNav() {
        var navs = document.querySelectorAll(".nav-item");
        for (var i = 0; i < navs.length; i++) {
            (function (item) {
                item.addEventListener("click", function () {
                    showScreen(item.getAttribute("data-screen"));
                });
            })(navs[i]);
        }
        var gotos = document.querySelectorAll("[data-goto]");
        for (var j = 0; j < gotos.length; j++) {
            (function (item) {
                item.addEventListener("click", function () {
                    showScreen(item.getAttribute("data-goto"));
                });
            })(gotos[j]);
        }
    }

    // ------------------------------------------------------------ отрисовка

    function text(id, value) {
        var el = document.getElementById(id);
        if (el) el.textContent = (value === undefined || value === null || value === "") ? "—" : value;
    }

    /// Записать число в поле ввода, не затирая то, что человек как раз набирает.
    function setNumber(id, value) {
        var el = document.getElementById(id);
        if (!el) return;

        if (value === undefined || value === null) return;

        // Поле в фокусе и его значение уже разошлось с сохранённым — значит
        // идёт набор. Перезапись вернула бы старое число под курсор.
        if (document.activeElement === el && el.value !== String(value)) return;

        el.value = String(value);
    }

    /// Поле-число: при изменении отправляет настройку, при мусоре возвращает прежнее.
    function bindNumber(id, key, min, max) {
        var el = document.getElementById(id);
        if (!el) return;

        el.addEventListener("change", function () {
            var v = parseInt(el.value, 10);

            if (!isNaN(v) && v >= min && v <= max) {
                var patch = {};
                patch[key] = v;
                queueSave(patch);
            } else {
                // Возврат к сохранённому значению: молча «исправить» на min
                // значит показать число, которого человек не вводил.
                el.value = state[key] === undefined ? "" : String(state[key]);
            }
        });
    }

    function applySimpleMode(on) {
        // Простой режим: только то, что нужно каждый день. Всё остальное помечено
        // data-advanced в разметке и скрывается через CSS — так список скрытого
        // живёт рядом с самим элементом, а не в двух местах.
        document.body.classList.toggle("simple", !!on);

        var hint = document.getElementById("simple-hint");
        if (hint) {
            hint.textContent = on
                ? "Скрыты: движок, режим списков, канал обновлений, пресеты, hosts и фейки"
                : "Показаны все настройки";
        }
    }

    /// <summary>
    /// Верхний блок главного экрана: «нет прав администратора» и результаты
    /// проверки готовности. Один контейнер на два случая — человеку всё равно,
    /// из какого места пришла проблема, важно что делать дальше.
    /// </summary>
    function renderAlerts(s) {
        var box = document.getElementById("p0-alerts");
        if (!box) return;

        var parts = [];

        // ---- нет прав администратора (Windows) или root (Linux)
        //
        // Причина разная, и говорить одно и то же нельзя: на Linux нет ни
        // WinDivert, ни UAC, и совет «перезапустить от админа» там не значит
        // ничего. Человек должен прочитать, что именно нужно сделать.
        if (s && s.admin === false) {
            var isLinux = s.platform === "linux";

            var title = isLinux
                ? t("Запущено без прав root — обход не включится.")
                : t("Запущено без прав администратора — обход не включится.");

            var hint = isLinux
                ? t("nfqws открывает сокет к ядру и ставит правила iptables — это разрешено только root.")
                : t("Драйвер WinDivert загружается только от администратора.");

            var action = isLinux
                ? '<div class="row-hint mono" style="margin-top:6px">sudo ./AutoZapret</div>'
                : '<button class="btn primary" id="btn-restart-admin" style="margin-top:8px">' +
                  t("Перезапустить от админа") + '</button>';

            parts.push(
                '<div class="notice warn" style="margin-bottom:10px">' +
                '<span>!</span><div style="flex:1">' +
                '<div>' + title + '</div>' +
                '<div class="row-hint" style="margin-top:4px">' + hint + '</div>' +
                action +
                '</div></div>');
        }

        // ---- проблемы готовности, если они есть
        if (lastPreflight.length > 0) {
            var rows = lastPreflight.map(function (p) {
                var cls = p.level === "blocker" ? "diag-bad" : "diag-warn";
                return '<div class="diag-row">' +
                    '<span class="badge ' + (p.level === "blocker" ? "bad" : "warn") + '">' +
                    (p.level === "blocker" ? "!" : "?") + '</span>' +
                    '<span class="name ' + cls + '">' + escapeHtml(p.title || "") + '</span>' +
                    '<span class="verdict">' + escapeHtml(p.hint || "") + '</span>' +
                    '</div>';
            }).join("");

            parts.push(
                '<div class="notice warn" style="margin-bottom:10px">' +
                '<span>!</span><div style="flex:1">' +
                '<div>' + t("Проверка готовности нашла проблемы:") + '</div>' +
                '<div class="diag-list" style="margin-top:8px">' + rows + '</div>' +
                '</div></div>');
        }

        box.innerHTML = parts.join("");
        box.style.display = parts.length > 0 ? "" : "none";
    }

    function setSwitch(id, on) {
        var el = document.getElementById(id);
        if (!el) return;
        el.classList.toggle("on", !!on);
        if (el.getAttribute("role") === "switch") el.setAttribute("aria-checked", String(!!on));
    }

    function isSwitchOn(id) {
        var el = document.getElementById(id);
        return el ? el.classList.contains("on") : false;
    }

    function setSelect(id, value) {
        var el = document.getElementById(id);
        if (el && value !== undefined && value !== null) el.value = value;
    }

    // ------------------------------------------------------------ тема
    //
    // Три темы, переключение атрибутом на <html>: dark (по умолчанию),
    // light, oled. В CSS всё уже разведено по переменным, здесь только
    // выбор и запоминание.
    //
    // Дублируем выбор в localStorage: состояние от ядра приходит чуть позже
    // первой отрисовки, и без этого окно успевает мигнуть тёмным перед
    // светлой темой — каждый запуск. Настройка всё равно главная: если
    // localStorage и settings.json разошлись, побеждает состояние.

    var THEME_KEY = "az-theme";
    var THEMES = { dark: 1, light: 1, oled: 1 };
    var currentTheme = "";

    function applyTheme(name) {
        if (!THEMES[name]) name = "dark";

        var root = document.documentElement;
        if (name === "dark") root.removeAttribute("data-theme");
        else root.setAttribute("data-theme", name);

        currentTheme = name;

        try { localStorage.setItem(THEME_KEY, name); } catch (e) { }
    }

    function restoreTheme() {
        var saved = "";
        try { saved = localStorage.getItem(THEME_KEY) || ""; } catch (e) { }
        if (THEMES[saved]) applyTheme(saved);
    }

    var GAME_FILTER_LABEL = {
        "off": "Выключен",
        "tcp": "TCP",
        "udp": "UDP",
        "tcp+udp": "TCP и UDP"
    };

    var PROTECTION_LABEL = {
        "off": "Обход выключен",
        "starting": "Запуск…",
        "running": "Обход включён",
        "stopping": "Остановка…",
        "error": "Ошибка"
    };

    /// Ядро присылает состояние проводами: "on", "off", "starting", "stopping",
    /// "error". Интерфейс сравнивает с "running" — раньше это не совпадало, и
    /// подсветка кнопки, зелёная точка и подпись ВКЛ не включались никогда.
    /// Нормализация в одном месте, чтобы значения не разъехались снова.
    function normalizeProtection(raw) {
        if (raw === "on") return "running";
        if (raw === "off" || !raw) return "off";
        return raw;
    }

    var i18nRequested = "";

    function requestLanguage(lang) {
        if (i18nRequested === lang) return;
        i18nRequested = lang;
        send("i18n.get", { lang: lang });
    }

    function renderState(s) {
        var previous = state;
        state = s || {};

        // язык пришёл в настройках — подтягиваем словарь один раз на смену
        if (s.language && s.language !== i18nLang) requestLanguage(s.language);

        // тема: каждая перерисовка не должна дёргать localStorage, поэтому
        // сравниваем с текущей
        if (s.theme && s.theme !== currentTheme) applyTheme(s.theme);

        text("env-mode", s.portable ? "portable" : "installed");
        text("env-admin", t(s.admin ? "администратор" : "без прав админа"));

        // главная
        var protection = normalizeProtection(s.protection);
        var byService = !!s.serviceRunning;
        var changing = !!s.selectionBusy || protection === "starting" || protection === "stopping";
        var changed = previous.strategyId !== s.strategyId || previous.engineKind !== s.engineKind;
        if (changed) lastPreflight = [];

        text("status-text", t(byService ? "Обход включён службой" : (PROTECTION_LABEL[protection] || protection)));

        var detail;
        if (byService) detail = t("Управление доступно ниже в разделе «Служба Windows».");
        else if (protection === "running") detail = (s.activeEngineKind ? engineName(s.activeEngineKind) + " · " : "") +
            tf("Стратегия: {0} · {1}", s.activeStrategy || "—", fmtUptime(s.uptimeSec));
        else if (!s.engineReady) detail = s.engineProblem || t("Движок не установлен");
        else if (protection === "error") detail = s.protectionError || t("Ошибка");
        else detail = tf("Движок {0} готов", s.engineVersion || "?");
        text("status-detail", detail);
        var pending = protection === "running" && !byService &&
            ((s.activeStrategyId && s.activeStrategyId !== s.strategyId) ||
             (s.activeEngineKind && s.activeEngineKind !== s.engineKind));
        document.getElementById("selection-status").textContent = s.selectionBusy ? t("Применяем выбор…") : pending ?
            t("Выбор сохранён. Чтобы применить его, выключите и снова включите обход.") : "";
        if (!byService) hideServiceStale();

        // предупреждение о проблеме с движком
        var notice = document.getElementById("p0-notice");
        if (notice) {
            var show = !s.engineReady;
            notice.style.display = show ? "" : "none";
            if (show) {
                // Главный сценарий для нового человека: движка нет.
                // Раньше здесь была команда для консоли — это ровно тот
                // «пердолинг», от которого GUI и должен избавлять.
                document.getElementById("p0-notice-text").textContent =
                    t("Движок не установлен. Его можно скачать прямо здесь — без консоли и без git.");

                var block = document.getElementById("p0-engine-download");
                if (block) block.style.display = "flex";
            }
        }

        var dot = document.getElementById("status-dot");
        if (dot) {
            dot.className = "status-dot" +
                (protection === "running" || byService ? " on" :
                 protection === "starting" || protection === "stopping" ? " busy" :
                 protection === "error" ? " err" : "");
        }

        var power = document.getElementById("power");
        if (power) {
            var running = protection === "running" || byService;

            power.classList.toggle("on", running);
            power.classList.toggle("busy", protection === "starting" || protection === "stopping");
            power.classList.toggle("error", protection === "error");

            // Служба держит обход — наша кнопка не имеет права ничего запускать
            power.disabled = byService || changing || (!running && (!s.engineReady || !canStartSelection()));
            power.classList.toggle("service", byService);

            // Подпись внутри кнопки и подсветка всей шапки: состояние видно и без
            // чтения строки статуса. Класс на .hero нужен, чтобы светился и текст.
            var caption = document.getElementById("power-caption");
            if (caption) {
                caption.textContent = t(
                    byService ? "СЛУЖБА" :
                    protection === "running" ? "ВКЛ" :
                    protection === "starting" ? "СТАРТ" :
                    protection === "stopping" ? "СТОП" :
                    protection === "error" ? "ОШИБКА" : "ВЫКЛ");
            }

            var hero = document.querySelector(".hero");
            if (hero) hero.classList.toggle("on", running);

            // для скринридеров: кнопка сообщает состояние, а не только вид
            power.setAttribute("aria-pressed", running ? "true" : "false");

            var svg = power.querySelector("svg");
            if (svg) {
                svg.innerHTML = running
                    ? '<rect x="6" y="6" width="12" height="12" rx="2" fill="currentColor" stroke="none"/>'
                    : '<path d="M12 3.5v8" /><path d="M6.2 6.9a8 8 0 1 0 11.6 0" />';
            }
        }

        // Старый каталог недоступен до прихода списка для нового движка.
        var sel = document.getElementById("strategy-select");
        if (previous.engineKind && previous.engineKind !== s.engineKind) {
            strategyItems = [];
            strategySections = [];
            renderSections([], []);
        }
        if (sel && (changed || sel.value !== (s.strategyId || "") || !!previous.selectionBusy !== !!s.selectionBusy || previous.protection !== s.protection)) {
            if (previous.engineKind !== s.engineKind) document.getElementById("strategy-search").value = "";
            renderStrategies(strategyItems);
        }

        // Списки внутри карточек секций показывают то же, что выбрано сейчас:
        // иначе первый пункт секции читается как текущий выбор.
        if (changed) syncSectionSelects(s.strategyId);
        document.getElementById("set-engine").disabled = !!changing || s.platform === "linux";
        document.querySelectorAll("#sections-list button").forEach(function (btn) {
            btn.disabled = !!changing || !btn.previousElementSibling.value;
        });

        // результат последнего скана для выбранной стратегии: человек выбирает
        // её здесь, значит и «проверена / 6 из 6 / счёт 98» должно быть здесь,
        // а не на другом экране
        var scanEl = document.getElementById("strategy-scan");
        if (scanEl) {
            scanEl.textContent = s.scan || t("Не проверялась подбором");
            scanEl.className = "row-hint " +
                (s.scan ? (s.scanGood ? (s.scanFresh ? "diag-ok" : "diag-warn") : "diag-warn") : "dim");
        }

        text("game-filter", GAME_FILTER_LABEL[s.gameFilter] || s.gameFilter);
        text("proxy-state", t(s.proxyRunning ? "включён" : "выключен"));

        // какой движок работает — видно сразу на главной, без захода в настройки
        var engineLabel = !s.engineReady ? t("не установлен") : s.engineVersion || t("Готов");
        text("home-engine", engineLabel);

        // настройки
        setSelect("set-engine", s.engineKind);
        if (pendingSettings.autoStart === undefined) setSwitch("set-auto-start", s.autoStartProtect);
        if (s.platform === "linux") {
            ["proxy-toggle", "btn-proxy-test", "btn-secret-show", "btn-secret-regen", "set-cf-proxy",
             "btn-secret-apply", "btn-proxy-free-port", "set-proxy-host", "set-proxy-secret",
             "btn-proxy-copy", "btn-proxy-open"].forEach(function (id) {
                var linuxEl = document.getElementById(id);
                if (linuxEl) linuxEl.disabled = true;
            });
            text("proxy-status-line", t("На Linux недоступно"));
        }

        var engHint = document.getElementById("engine-hint");
        if (engHint) {
            if (s.engineKind === "own") {
                // Честно: winws не нужен, но драйвер общий — без него никак.
                engHint.textContent = s.engineOwn
                    ? t("свой движок - те же стратегии, но перехват наш. Драйвер WinDivert общий")
                    : (s.engineOwnReason || t("свой движок недоступен"));
                engHint.className = "row-hint " + (s.engineOwn ? "" : "diag-bad");
            } else if (s.engineKind === "v2") {
                engHint.textContent = s.engineV2
                    ? t("zapret 2 — новее, но lua-скрипты чувствительны к версии")
                    : (s.engineV2Reason || t("zapret 2 не установлен"));
                engHint.className = "row-hint " + (s.engineV2 ? "" : "diag-bad");
            } else {
                engHint.textContent = t("zapret 1 — проверенный, совместимый");
                engHint.className = "row-hint";
            }
        }
        setSelect("set-game-filter", s.gameFilter);
        setSelect("set-ipset-mode", s.ipsetMode);
        var hostEl = document.getElementById("set-proxy-host");
        if (hostEl && pendingSettings.proxyHost === undefined && document.activeElement !== hostEl)
            hostEl.value = s.proxyHost || "127.0.0.1";
        applyProxyHostWarning();

        var portEl = document.getElementById("set-proxy-port");
        if (portEl && pendingSettings.proxyPort === undefined && document.activeElement !== portEl) portEl.value = s.proxyPort;
        if (pendingSettings.cfProxy === undefined) setSwitch("set-cf-proxy", s.cfProxy);

        var relayEl = document.getElementById("set-proxy-relay");
        if (relayEl && pendingSettings.proxyRelay === undefined && document.activeElement !== relayEl) relayEl.value = s.proxyRelay || "";
        setSwitch("set-simple-mode", s.simpleMode);
        applySimpleMode(s.simpleMode);
        setSwitch("set-minimize-to-tray", s.minimizeToTray);
        setSwitch("set-start-minimized", s.startMinimized);
        if (pendingSettings.captureFakes === undefined) setSwitch("set-capture-fakes", s.captureFakes === true);
        var captureStatus = document.getElementById("capture-fakes-status");
        if (captureStatus) {
            captureStatus.textContent = s.captureFakesStatus || "";
            captureStatus.className = "row-hint " +
                (s.captureFakes && s.captureFakesStatus && s.captureFakesStatus.indexOf("работает") === 0
                    ? "diag-ok"
                    : (s.captureFakes ? "diag-warn" : ""));
        }

        var quicSelect = document.getElementById("own-quic-fake");
        if (quicSelect && s.ownQuicFake !== undefined && hasOption(quicSelect, s.ownQuicFake))
            quicSelect.value = s.ownQuicFake;

        setSwitch("set-update-engine", s.updateEngine);
        setSwitch("set-update-app", s.updateApp);
        setSwitch("set-update-lists", s.updateLists);

        var channel = document.getElementById("set-update-channel");
        if (channel && s.updateChannel && channel.value !== s.updateChannel) {
            channel.value = s.updateChannel;
            invalidateAppUpdate();
        }

        if (pendingSettings.reconnectOnStrategy === undefined) setSwitch("set-reconnect", s.reconnectOnStrategy !== false);

        // «Применять стратегию сразу» — про службу, поэтому состояние тоже
        // приходит вместе с настройками, а не отдельным сообщением.
        setSwitch("service-apply-toggle", s.serviceRestartOnStrategy === true);

        // Цели проверки: переключатель + сколько доменов реально проверятся.
        setSwitch("diag-own-targets", s.probeOwnList === true);
        send("diag.targets", { engine: diagTestEngineKey() });

        // Пороги автопилота. Значение пишем и в value, и не трогаем, если
        // человек как раз редактирует поле (иначе ввод затирается каждым
        // обновлением состояния).
        setNumber("set-auto-cooldown", s.autoPilotCooldown);
        setNumber("set-auto-max", s.autoPilotMaxPerHour);
        setNumber("set-auto-targets", s.autoPilotMinTargets);

        // о программе
        text("about-version", s.version);
        text("about-os", s.os);
        text("about-admin", t(s.admin ? "администратор" : "обычный пользователь"));
        text("about-portable", s.portable ? "portable (рядом с exe)" : "installed (LocalAppData)");
        text("about-datadir", s.dataDir);
        text("about-webview2", s.webview2);

        var langSelect = document.getElementById("set-language");
        if (langSelect && s.language) langSelect.value = s.language;

        // Поле выбора молча ставит первый пункт, если такого значения нет:
        // проверяем, что тема из настроек реально есть в списке
        var themeSelect = document.getElementById("set-theme");
        if (themeSelect && s.theme && hasOption(themeSelect, s.theme)) themeSelect.value = s.theme;

        renderAlerts(s);
    }

    function fmtUptime(sec) {
        sec = Math.max(0, sec | 0);
        var h = Math.floor(sec / 3600);
        var m = Math.floor((sec % 3600) / 60);
        var s = sec % 60;
        if (h > 0) return tf("{0} ч {1} мин", h, m);
        if (m > 0) return tf("{0} мин {1} с", m, s);
        return tf("{0} с", s);
    }

    function engineName(kind) {
        return kind === "own" ? t("свой движок") : kind === "v2" ? "zapret 2" : "zapret 1";
    }

    /// Результат смены движка. Раньше при отказе список молча возвращался
    /// к прежнему пункту, и это выглядело как «выбрал, а оно перекинуло на
    /// первый». Теперь причина видна прямо под списком.
    function renderEngineResult(msg) {
        var el = document.getElementById("engine-result");
        if (!el) return;

        el.textContent = msg.message || "";
        el.className = "row-hint " + (msg.ok ? "diag-ok" : "diag-bad");

        // Успешное переключение — не новость навсегда: строка живёт несколько
        // секунд, иначе она висит до перезапуска и мешает читать подсказку.
        if (msg.ok) {
            setTimeout(function () {
                if (el.textContent === msg.message) {
                    el.textContent = "";
                    el.className = "row-hint";
                }
            }, 4000);
        }
    }

    /**
     * К какой группе относится стратегия — для <optgroup> в общем списке.
     *
     * Правило ОДНО на весь интерфейс: по нему группируется список и по нему же
     * карточка узких секций. Две копии правила означали бы, что «YouTube» в
     * списке и «YouTube» в карточке — разные наборы, и человек выберет не то.
     *
     * `games` и `general` сильнее остальных целей: такая стратегия обходит
     * широко, и в узкой группе она выглядела бы как «только YouTube», хотя
     * трогает весь трафик. Ошибка в эту сторону дешевле: широкая стратегия в
     * «Общем обходе» никого не удивит.
     */
    function sectionOf(item) {
        var targets = (item && item.targets) || [];

        var has = function (name) { return targets.indexOf(name) >= 0; };

        if (has("games") || has("general")) return "general";
        if (has("youtube") || has("video")) return "video";
        if (has("discord")) return "discord";
        return "general";
    }

    /**
     * Пункт списка стратегий.
     *
     * Подпись собирается в одном месте, потому что стратегия показывается в
     * двух списках (общий и секция): разошедшиеся подписи читаются как разные
     * стратегии с одинаковым id.
     */
    function strategyOption(s) {
        var opt = document.createElement("option");
        opt.value = s.id;

        var label = s.name;
        if (s.recommended) label = "★ " + label;
        if (s.custom) label += " · " + t("Своя");
        if (s.converted) label += " · v1 → v2";
        // Свой движок: часть стратегий он исполняет не полностью. Такую
        // стратегию всё равно даём выбрать (иначе список выглядит мёртвым),
        // но подписываем — человек видит причину до запуска, а не после.
        opt.disabled = s.convertedOk === false;
        if (s.compatible === false || opt.disabled) label += " · " + t("Несовместима");
        if (s.compatible === false && s.note) opt.title = s.note;
        else opt.title = s.note || s.id;

        opt.textContent = label;
        return opt;
    }

    function renderStrategies(items) {
        var sel = document.getElementById("strategy-select");
        if (!sel) return;

        var wanted = state.strategyId === undefined ? sel.value : state.strategyId;
        var search = document.getElementById("strategy-search");
        var query = search.value.trim().toLowerCase();
        search.placeholder = t("Поиск по названию, сайту или ID");
        var changing = !!state.selectionBusy || state.protection === "starting" || state.protection === "stopping";
        document.getElementById("strategy-v1-toggle-row").style.display = state.engineKind === "v2" ? "" : "none";

        // Список запоминаем здесь же, а не только в обработчике сообщения:
        // по нему ищет выбранную стратегию selectedStrategy(), и кнопки
        // «Копировать»/«Удалить свою»/«Поделиться» включаются именно по ней.
        // Держать копию списка в двух местах — значит однажды получить
        // «кнопка не нажимается, хотя стратегия выбрана».
        strategyItems = items || [];
        sel.innerHTML = "";
        var count = 0;
        var selected = null;
        items = strategyItems.filter(function (item) {
            if (item.id === wanted) selected = item;
            var matched = !query || [item.name, item.id, item.note, (item.targets || []).join(" ")]
                .join(" ").toLowerCase().indexOf(query) >= 0;
            if (matched) count++;
            return matched || item.id === wanted;
        });
        text("strategy-count", query && !count ? t("Нет совпадений") : tf("Найдено: {0} из {1}", count, strategyItems.length));
        sel.disabled = changing || !count;
        search.disabled = changing || !strategyItems.length;
        if (!selected) {
            var empty = new Option(strategyItems.length ? t("Выберите стратегию") : t("Нет доступных стратегий"), "");
            empty.disabled = true;
            sel.appendChild(empty);
        }

        // Группы по целям. Каталог — это 141 строка подряд, и в нём не видно,
        // что стратегия про YouTube, а что про Discord: приходилось читать
        // каждое имя. Группы собираем одним проходом, чтобы порядок внутри
        // каждой остался прежним (рекомендованные — там, где их поставил
        // каталог, а не пересортированы по алфавиту).
        var groups = [
            { id: "video", title: t("YouTube и видео"), items: [] },
            { id: "discord", title: t("Discord"), items: [] },
            { id: "general", title: t("Общий обход"), items: [] }
        ];

        items.forEach(function (s) {
            var where = sectionOf(s);

            for (var g = 0; g < groups.length; g++) {
                if (groups[g].id !== where) continue;
                groups[g].items.push(s);
                break;
            }
        });

        groups.forEach(function (group) {
            // Пустой optgroup — это заголовок, под которым ничего нет.
            if (group.items.length === 0) return;

            var box = document.createElement("optgroup");
            box.label = group.title;

            group.items.forEach(function (s) {
                box.appendChild(strategyOption(s));
            });

            sel.appendChild(box);
        });

        // Пустая строка — явное приглашение выбрать стратегию, без подстановки первого пункта.
        sel.value = selected ? selected.id : "";
        sel.title = selected ? selected.name : "";
        updateStrategyNote(strategyItems);
        updateCustomButtons();
        if (!changing && normalizeProtection(state.protection) !== "running" && !state.serviceRunning)
            document.getElementById("power").disabled = !state.engineReady || !canStartSelection();
    }

    /**
     * Карточка «YouTube и Discord»: узкие секции каталога.
     *
     * Секция трогает только свои домены (свой hostlist), поэтому выбор в ней —
     * это НЕ «включить обход». Именно поэтому предупреждение стоит в самой
     * карточке: человек, который ждал «интернет заработал», иначе решит, что
     * обход не работает.
     *
     * Секции приходят из ядра (`strategy.list` → `sections`), а не собираются
     * здесь: правило отбора одно и живёт в C#, где его проверяет selftest.
     */
    function renderSections(sections, items) {
        var card = document.getElementById("card-sections");
        var list = document.getElementById("sections-list");
        if (!card || !list) return;

        list.innerHTML = "";

        // Нет файла секций — нет и карточки. Пустая рамка с заголовком читается
        // как «секции сломались», хотя их просто нет в поставке.
        if (!sections || sections.length === 0) {
            card.style.display = "none";
            return;
        }

        // Карта id → стратегия: в секции лежат только id, и без карты список
        // назывался бы «stressozz.Yv01» вместо человеческого имени.
        var byId = {};
        (items || []).forEach(function (s) { byId[s.id] = s; });

        sections.forEach(function (sec) {
            var block = document.createElement("div");

            var head = document.createElement("div");
            head.className = "row";

            var left = document.createElement("div");

            var title = document.createElement("div");
            title.className = "row-label";
            title.textContent = sec.title || sec.id;
            left.appendChild(title);

            var count = document.createElement("div");
            count.className = "row-hint";
            count.textContent = tf("стратегий: {0}", sec.count || 0);
            left.appendChild(count);

            head.appendChild(left);

            var actions = document.createElement("div");
            actions.className = "section-actions";

            var select = null;

            // Ноль стратегий — это не «пустой список», а объяснение: у чужого
            // движка note говорит, под какой движок секция собрана. Кнопка без
            // единого пункта выглядела бы как рабочая.
            if ((sec.count || 0) > 0) {
                select = document.createElement("select");
                select.setAttribute("aria-label", sec.title || sec.id);
                var prompt = new Option(t("Выберите стратегию"), "");
                prompt.disabled = true;
                select.appendChild(prompt);
                select.setAttribute("data-section-id", sec.id || "");

                (sec.ids || []).forEach(function (id) {
                    var item = byId[id];

                    if (item) {
                        select.appendChild(strategyOption(item));
                        return;
                    }

                    // id есть, а стратегии в присланном списке нет (её скрыл
                    // фильтр движка). Показываем сам id: пропущенный пункт
                    // сдвинул бы выбор на соседний, и «Выбрать» отправил бы
                    // не ту стратегию.
                    var only = document.createElement("option");
                    only.value = id;
                    only.textContent = id;
                    only.disabled = true;
                    select.appendChild(only);
                });

                var pick = document.createElement("button");
                pick.className = "btn primary";
                pick.type = "button";
                pick.textContent = t("Выбрать");
                pick.disabled = true;
                select.addEventListener("change", function () { pick.disabled = !!state.selectionBusy || !select.value; });

                // Значение читается в момент нажатия: если запомнить его при
                // отрисовке, выбор в соседней секции отправлял бы не то, что
                // человек видит на экране.
                pick.addEventListener("click", function () {
                    if (!select.value) return;
                    send("strategy.select", { id: select.value });
                });

                actions.appendChild(select);
                actions.appendChild(pick);
            }

            head.appendChild(actions);
            block.appendChild(head);

            if (sec.note) {
                var note = document.createElement("div");
                note.className = "row-hint";
                note.style.paddingBottom = "9px";
                note.textContent = sec.note;
                block.appendChild(note);
            }

            list.appendChild(block);
        });

        card.style.display = "";

        // В карточке должно стоять то, что выбрано на самом деле: иначе первый
        // пункт секции читается как текущий выбор.
        syncSectionSelects(state.strategyId);
    }

    /// Показать в списках секций ту стратегию, которая выбрана сейчас.
    function syncSectionSelects(id) {
        var list = document.getElementById("sections-list");
        if (!list) return;

        var selects = list.querySelectorAll("select[data-section-id]");

        for (var i = 0; i < selects.length; i++) {
            // Только если такая стратегия в секции есть: без проверки select
            // молча ставит ПЕРВЫЙ пункт, и карточка врёт о текущем выборе.
            selects[i].value = id && hasOption(selects[i], id) ? id : "";
            selects[i].nextElementSibling.disabled = !!state.selectionBusy || !selects[i].value;
        }
    }

    function hasOption(select, value) {
        for (var i = 0; i < select.options.length; i++) {
            if (select.options[i].value === value) return true;
        }
        return false;
    }

    /**
     * Найти выбранную стратегию в последнем списке.
     *
     * Нужно кнопкам «Копировать»/«Удалить свою»/«Поделиться»: они работают с
     * тем, что выбрано, и должны быть недоступны, когда не выбрано ничего.
     * Флаг `custom` приходит с сервера — по нему и решается, можно ли удалять.
     */
    function selectedStrategy() {
        var sel = document.getElementById("strategy-select");
        if (!sel || !sel.value) return null;

        for (var i = 0; i < strategyItems.length; i++)
            if (strategyItems[i].id === sel.value) return strategyItems[i];

        return null;
    }

    function canStartSelection() {
        var selected = selectedStrategy();
        return !!selected && selected.convertedOk !== false && selected.compatible !== false;
    }

    function updateCustomButtons() {
        var found = selectedStrategy();

        var del = document.getElementById("btn-delete-strategy");
        if (del) del.disabled = !found || !found.custom;

        var copy = document.getElementById("btn-copy-strategy");
        if (copy) copy.disabled = !found;

        var share = document.getElementById("btn-share-strategy");
        if (share) share.disabled = !found;
    }

    function updateStrategyNote(items) {
        var sel = document.getElementById("strategy-select");
        var row = document.getElementById("row-strategy-note");
        if (!sel || !row || !items) return;
        var found = null;
        for (var i = 0; i < items.length; i++) if (items[i].id === sel.value) { found = items[i]; break; }
        if (found) {
            text("strategy-note", [found.note, found.id, tf("Профилей: {0}", found.profiles || 0)].filter(Boolean).join(" · "));
            row.style.display = "";
        } else {
            document.getElementById("strategy-note").textContent = "";
            row.style.display = "none";
        }
    }

    // ------------------------------------------------------------ логи

    // ------------------------------------------------------------ свои стратегии

    function initCustomStrategies() {
        var pick = document.getElementById("btn-import-bats");
        var file = document.getElementById("file-import-bats");

        if (pick && file) {
            pick.addEventListener("click", function () { file.click(); });

            file.addEventListener("change", function () {
                var chosen = file.files ? Array.prototype.slice.call(file.files) : [];
                file.value = "";   // иначе повторный выбор той же папки не сработает
                if (!chosen.length) return;

                // Больше 200 .bat — это уже целый чужой архив. Перебирать его
                // в интерфейсе незачем, а чтение займёт минуты.
                if (chosen.length > 200) chosen = chosen.slice(0, 200);

                text("custom-strategies-status", "Читаю файлов: " + chosen.length + "…");

                readBats(chosen, 0, [], function (files) {
                    if (!files.length) {
                        text("custom-strategies-status", "В выбранной папке нет .bat");
                        return;
                    }

                    text("custom-strategies-status", "Разбираю файлов: " + files.length + "…");
                    send("strategy.importBats", { files: files });
                });
            });
        }

        var exportButton = document.getElementById("btn-export-bats");

        if (exportButton) exportButton.addEventListener("click", function () {
            // Свой движок исполняет набор zapret 1, поэтому экспортируем v1.
            var engine = state.engineKind === "v2" ? "v2" : "v1";

            exportButton.disabled = true;
            exportButton.textContent = "Экспортирую…";

            text("custom-strategies-status", "Записываю .bat…");
            send("strategy.exportBats", { engine: engine });
        });

        var tune = document.getElementById("btn-tune-fakes");

        if (tune) tune.addEventListener("click", function () {
            // Пока идёт подбор, кнопка — это «Остановить». Иначе единственный
            // способ прекратить перебор на тысячу файлов — закрыть программу.
            if (tuneRunning) {
                tune.disabled = true;
                tune.textContent = "Останавливаю…";
                send("strategy.tuneCancel");
                return;
            }

            var select = document.getElementById("strategy-select");
            var id = select ? select.value : "";

            if (!id) {
                text("custom-strategies-status", "Сначала выберите стратегию");
                return;
            }

            setTuneRunning(true);
            clearCustomLog();
            showTuneProgress(0, 0, "");
            text("custom-strategies-status", "Подбираю фейк: это долго, до нескольких минут");
            send("strategy.tuneFakes", { id: id, max: 30, save: true });
        });

        // ---- обмен одним файлом
        var share = document.getElementById("btn-share-strategy");

        if (share) share.addEventListener("click", function () {
            var found = selectedStrategy();

            if (!found) {
                text("custom-strategies-status", "Сначала выберите стратегию");
                return;
            }

            var authorField = document.getElementById("share-author");
            var author = authorField ? authorField.value.trim() : "";

            share.disabled = true;
            text("custom-strategies-status", "Готовлю файл…");

            send("strategy.share", { id: found.id, author: author });
        });

        var importConf = document.getElementById("btn-import-conf");
        var confFile = document.getElementById("file-import-conf");

        if (importConf && confFile) {
            importConf.addEventListener("click", function () { confFile.click(); });

            confFile.addEventListener("change", function () {
                var chosen = confFile.files ? Array.prototype.slice.call(confFile.files) : [];
                confFile.value = "";
                if (!chosen.length) return;

                // Больше 50 файлов — это уже архив. Читать его в интерфейсе
                // незачем, а каждый файл проверяется отдельно.
                if (chosen.length > 50) chosen = chosen.slice(0, 50);

                // Чистим ДО чтения: readTexts пишет в этот же журнал «файл
                // больше 512 КБ, пропущен», и очистка после чтения стирала бы
                // именно те строки, ради которых журнал и нужен.
                clearCustomLog();
                text("custom-strategies-status", "Читаю файлов: " + chosen.length + "…");

                readTexts(chosen, 0, [], function (files) {
                    if (!files.length) {
                        text("custom-strategies-status", "Ни один файл не прочитался");
                        return;
                    }

                    text("custom-strategies-status", "Проверяю файлов: " + files.length + "…");
                    send("strategy.importConf", { files: files });
                });
            });
        }

        // ---- копия и удаление
        var copy = document.getElementById("btn-copy-strategy");

        if (copy) copy.addEventListener("click", function () {
            var found = selectedStrategy();

            if (!found) {
                text("custom-strategies-status", "Сначала выберите стратегию");
                return;
            }

            copy.disabled = true;
            text("custom-strategies-status", "Копирую…");

            send("strategy.duplicate", { id: found.id, name: found.name + " (копия)" });
        });

        var remove = document.getElementById("btn-delete-strategy");

        if (remove) remove.addEventListener("click", function () {
            var found = selectedStrategy();

            if (!found) {
                text("custom-strategies-status", "Сначала выберите стратегию");
                return;
            }

            if (!found.custom) {
                text("custom-strategies-status",
                     "Это стратегия набора движка: её вернёт обновление набора");
                return;
            }

            if (!window.confirm(
                "Удалить свою стратегию «" + found.name + "»?\n\n" +
                "Она исчезнет из списка. Стратегии набора движка останутся.\n" +
                "Если она уже сохранена файлом — файл не тронется.")) return;

            remove.disabled = true;
            text("custom-strategies-status", "Удаляю…");

            send("strategy.delete", { id: found.id });
        });

        updateCustomButtons();
    }

    /**
     * Прочитать выбранные файлы как текст (UTF-8).
     *
     * `.azconf.json` — это JSON, и кодировка у него одна. Ограничение размера
     * не «на всякий случай»: файл на 100 МБ от чужого человека подвесит окно.
     */
    function readTexts(list, index, acc, done) {
        if (index >= list.length) { done(acc); return; }

        var file = list[index];

        if (file.size > 512 * 1024) {
            appendCustomLog("! " + file.name + ": файл больше 512 КБ, пропущен");
            readTexts(list, index + 1, acc, done);
            return;
        }

        var reader = new FileReader();

        reader.onload = function () {
            acc.push({ name: file.name, text: String(reader.result || "") });
            readTexts(list, index + 1, acc, done);
        };

        reader.onerror = function () {
            appendCustomLog("! " + file.name + ": не прочитался");
            readTexts(list, index + 1, acc, done);
        };

        reader.readAsText(file, "utf-8");
    }

    var tuneRunning = false;

    function setTuneRunning(on) {
        tuneRunning = on;

        var button = document.getElementById("btn-tune-fakes");
        if (!button) return;

        button.disabled = false;
        button.textContent = on ? "Остановить" : "Подобрать";

        if (!on) hideTuneProgress();
    }

    function showTuneProgress(index, total, file) {
        var box = document.getElementById("tune-progress");
        var fill = document.getElementById("tune-fill");
        var line = document.getElementById("tune-line");

        if (box) box.style.display = "";
        if (fill) fill.style.width = total > 0 ? Math.round(index * 100 / total) + "%" : "0%";

        if (line) {
            line.textContent = total > 0
                ? "проверяю " + index + " из " + total + ": " + file
                : (file || "готовлю перебор…");
        }
    }

    function hideTuneProgress() {
        var box = document.getElementById("tune-progress");
        if (box) box.style.display = "none";

        var fill = document.getElementById("tune-fill");
        if (fill) fill.style.width = "0%";
    }

    /**
     * Прочитать выбранные .bat в текст.
     *
     * Читаем в двоичном виде, а не readAsText: .bat из старых сборок бывает
     * в cp1251 или cp866, и «прочитать как UTF-8» превратило бы кириллицу в
     * ромбики. Командная строка winws при этом ASCII, поэтому на разбор это
     * не влияет, но заметки и пути — влияет.
     */
    function readBats(list, index, acc, done) {
        if (index >= list.length) { done(acc); return; }

        var file = list[index];

        if (!/\.bat$/i.test(file.name || "") || file.size > 512 * 1024) {
            readBats(list, index + 1, acc, done);
            return;
        }

        var reader = new FileReader();

        reader.onload = function () {
            acc.push({ name: file.name, text: decodeBat(reader.result) });
            readBats(list, index + 1, acc, done);
        };

        reader.onerror = function () { readBats(list, index + 1, acc, done); };

        reader.readAsArrayBuffer(file);
    }

    function decodeBat(buffer) {
        if (!buffer) return "";

        var bytes = new Uint8Array(buffer);
        var value = decodeWith(bytes, "utf-8");

        // Символ замены — признак неверной кодировки: настоящий .bat его не
        // содержит, а кириллица в комментариях при ошибке даёт именно его.
        if (value.indexOf("\uFFFD") >= 0) {
            var win = decodeWith(bytes, "windows-1251");

            if (win.indexOf("\uFFFD") < 0) value = win;
            else {
                var oem = decodeWith(bytes, "ibm866");
                if (oem.indexOf("\uFFFD") < 0) value = oem;
            }
        }

        return value;
    }

    function decodeWith(bytes, encoding) {
        try { return new TextDecoder(encoding).decode(bytes); }
        catch (e) { return new TextDecoder("utf-8").decode(bytes); }
    }

    function appendCustomLog(line) {
        var box = document.getElementById("custom-strategies-log");
        if (!box || !line) return;

        box.style.display = "";
        box.textContent += (box.textContent ? "\n" : "") + line;
        box.scrollTop = box.scrollHeight;
    }

    function clearCustomLog() {
        var box = document.getElementById("custom-strategies-log");
        if (!box) return;

        box.textContent = "";
        box.style.display = "none";
    }

    function renderImportedBats(msg) {
        var added = msg.added || 0;
        var total = msg.total || 0;
        var warnings = msg.warnings || [];

        if (!added) {
            text("custom-strategies-status",
                 warnings.length ? "Ничего не добавлено: " + warnings[0]
                                 : "Ничего не добавлено");
        } else {
            text("custom-strategies-status",
                 "Добавлено стратегий: " + added + ", всего своих: " + total);
        }

        warnings.forEach(function (w) { appendCustomLog("! " + w); });
    }

    function renderExportedBats(msg) {
        var button = document.getElementById("btn-export-bats");

        if (button) {
            button.disabled = false;
            button.textContent = "Экспортировать";
        }

        var count = msg.count || 0;

        if (!count) {
            text("custom-strategies-status", "Нечего экспортировать");
        } else {
            text("custom-strategies-status",
                 "Записано файлов: " + count + " — " + (msg.dir || ""));
        }

        (msg.warnings || []).forEach(function (w) { appendCustomLog("! " + w); });
    }

    function renderShared(msg) {
        var share = document.getElementById("btn-share-strategy");
        if (share) share.disabled = false;

        if (!msg.ok) {
            text("custom-strategies-status", "Не получилось: " + (msg.error || "неизвестная причина"));
            return;
        }

        text("custom-strategies-status", "Файл готов: " + msg.file);
        appendCustomLog("файл: " + msg.path);
    }

    function renderImportedConf(msg) {
        var added = msg.added || 0;
        var warnings = msg.warnings || [];

        if (!added) {
            text("custom-strategies-status",
                 warnings.length ? "Не принят: " + warnings[0] : "Нечего добавлять");
        } else {
            text("custom-strategies-status",
                 "Добавлено стратегий: " + added + ", всего своих: " + (msg.total || 0));
        }

        warnings.forEach(function (w) { appendCustomLog("! " + w); });
    }

    function renderDeleted(msg) {
        var remove = document.getElementById("btn-delete-strategy");
        if (remove) remove.disabled = false;

        if (!msg.ok) {
            text("custom-strategies-status", "Не удалилось: " + (msg.error || "неизвестная причина"));
            return;
        }

        text("custom-strategies-status", "Стратегия удалена");
    }

    function renderDuplicated(msg) {
        var copy = document.getElementById("btn-copy-strategy");
        if (copy) copy.disabled = false;

        if (!msg.ok) {
            text("custom-strategies-status", "Не скопировалось: " + (msg.error || "неизвестная причина"));
            return;
        }

        text("custom-strategies-status", "Скопировано — выберите копию в списке, чтобы поправить");

        // Выбираем копию сразу: иначе человек ищет её в списке из сотни строк
        // и не находит, потому что имя отличается одним словом.
        var select = document.getElementById("strategy-select");
        if (select && hasOption(select, msg.id)) {
            select.value = msg.id;
            send("strategy.select", { id: msg.id });
            updateStrategyNote(strategyItems);
            updateCustomButtons();
        }
    }

    function renderTuned(msg) {        setTuneRunning(false);

        (msg.warnings || []).forEach(function (w) { appendCustomLog("! " + w); });

        if (msg.cancelled) {
            var done = "Остановлено: проверено " + (msg.tested || 0) + " из " + (msg.planned || 0);

            if (msg.ok) {
                text("custom-strategies-status",
                     done + ". Лучший найденный: " + msg.best + " (счёт " + msg.score + ")" +
                     (msg.saved ? " — сохранено как своя стратегия" : ""));
            } else {
                text("custom-strategies-status", done + ". Рабочего фейка не нашлось");
            }

            // Остановили, но проверенное уже есть: показываем, чтобы найденное
            // не пропало. Это же правило записано для перебора стратегий.
            renderTuneAttempts(msg);

            return;
        }

        if (!msg.ok) {
            var reason = msg.error || "неизвестная причина";

            // «процесс 0/20» в разбивке значит, что движок не поднялся. Совет
            // про права экономит человеку поиск причины в стратегии.
            if (msg.breakdown && msg.breakdown.indexOf("процесс 0/") >= 0)
                reason += ". Движок не запустился — нужны права администратора";

            text("custom-strategies-status", "Подбор не удался: " + reason);
            return;
        }

        var line = "Лучший фейк: " + msg.best + " (счёт " + msg.score + ")";

        if (msg.saved) line += " · сохранено как своя стратегия";

        text("custom-strategies-status", line);
        appendCustomLog("готово: " + msg.best);

        renderTuneAttempts(msg);
    }

    // Все проверенные варианты, с возможностью оставить любой.
    //
    // Раньше показывался только победитель, и это выглядело как «выбора нет»:
    // человек не видел, что перебрано ещё десять файлов с близким счётом.
    // Победитель по счёту — не всегда то, что нужно: у кого-то ломается голос
    // Discord, и вариант с меньшим счётом, но открытым discord.media полезнее.
    function renderTuneAttempts(msg) {
        var box = document.getElementById("tune-results");
        var list = document.getElementById("tune-attempts");
        if (!box || !list) return;

        var items = msg.attempts || [];

        // Один вариант — показывать нечего: это не выбор, а единственный ответ.
        if (items.length < 2) {
            box.style.display = "none";
            list.innerHTML = "";
            return;
        }

        list.innerHTML = "";

        items.forEach(function (a) {
            var best = a.file === msg.best;
            var div = document.createElement("div");
            div.className = "diag-row";

            var mark = a.total > 0 && a.ok === a.total ? "OK" : (a.ok > 0 ? "~" : "✕");
            var cls = a.total > 0 && a.ok === a.total ? "ok" : (a.ok > 0 ? "warn" : "bad");

            // Вариант, не прошедший НИ ОДНОЙ цели, оставить нельзя: это
            // заведомо нерабочая стратегия, и сохранять её как «свою» —
            // значит выдать человеку поломку под видом результата.
            var canKeep = a.ok > 0;

            div.innerHTML =
                '<span class="badge ' + cls + '">' + mark + '</span>' +
                '<span class="name">' + escapeHtml(a.file) + '</span>' +
                '<span class="verdict">' + a.ok + '/' + a.total + ' · счёт ' + a.score + '</span>' +
                '<button class="btn" data-tune-file="' + escapeHtml(a.file) + '"' +
                ((best || !canKeep) ? ' disabled' : '') + '>' +
                (best ? 'лучший' : (canKeep ? 'Оставить' : 'не работает')) + '</button>';

            list.appendChild(div);
        });

        box.style.display = "";

        var buttons = list.querySelectorAll("button[data-tune-file]");
        for (var i = 0; i < buttons.length; i++) {
            bindTunePick(buttons[i]);
        }
    }

    // Отдельная функция, а не замыкание внутри цикла: в старом стиле страницы
    // `this` в обработчике статический анализатор считает необъявленной
    // переменной, и проверка UI падает. Кнопку передаём параметром.
    function bindTunePick(button) {
        if (!button) return;

        button.addEventListener("click", function () {
            var file = button.getAttribute("data-tune-file");
            if (!file) return;

            button.disabled = true;
            button.textContent = "Сохраняю…";

            send("strategy.tunePick", { file: file });
        });
    }

    function renderTunePicked(msg) {
        text("custom-strategies-status",
             msg.ok
                ? "Оставлен вариант: " + msg.file + (msg.saved ? " — сохранён как своя стратегия" : "")
                : "Не удалось оставить вариант: " + (msg.error || "неизвестная причина"));
    }

    function escapeHtml(s) {
        return String(s)
            .replace(/&/g, "&amp;")
            .replace(/</g, "&lt;")
            .replace(/>/g, "&gt;")
            .replace(/"/g, "&quot;")
            .replace(/'/g, "&#39;");
    }

    function renderLogs() {
        logRenderTimer = null;
        var view = document.getElementById("log-view");
        if (!view) return;

        var html = [];
        for (var i = 0; i < logLines.length; i++) {
            var raw = logLines[i];
            // формат: "HH:mm:ss.fff LEVEL  CAT    message"
            var m = /^(\d{2}:\d{2}:\d{2}\.\d{3})\s+(\S+)\s+(\S+)\s?(.*)$/.exec(raw);
            if (!m) {
                html.push('<div class="log-line">' + escapeHtml(raw) + '</div>');
                continue;
            }
            var cls = "log-line";
            if (m[2] === "WARN") cls += " warn";
            else if (m[2] === "ERROR") cls += " error";
            else if (m[2] === "DEBUG") cls += " debug";
            else cls += " info";

            html.push('<div class="' + cls + '">' +
                '<span class="t">' + escapeHtml(m[1]) + '</span> ' +
                '<span class="c">' + escapeHtml(m[3]) + '</span> ' +
                '<span class="m">' + escapeHtml(m[4]) + '</span>' +
                '</div>');
        }

        var atBottom = view.scrollHeight - view.scrollTop - view.clientHeight < 60;
        view.innerHTML = html.join("");
        if (atBottom) view.scrollTop = view.scrollHeight;
    }

    function scheduleLogRender() {
        if (logRenderTimer) return;
        // дебаунс: поток логов не должен перерисовывать DOM на каждую строку
        logRenderTimer = setTimeout(renderLogs, 250);
    }

    function onLogEntry(entry) {
        logLines.push(entry);
        if (logLines.length > 1500) logLines.splice(0, logLines.length - 1500);
        scheduleLogRender();
    }

    // ------------------------------------------------------------ настройки

    function queueSave(patch) {
        for (var k in patch) {
            if (Object.prototype.hasOwnProperty.call(patch, k)) pendingSettings[k] = patch[k];
        }
        if (saveTimer) clearTimeout(saveTimer);
        saveTimer = setTimeout(flushSave, 300);
    }

    function flushSave() {
        saveTimer = null;
        var payload = pendingSettings;
        pendingSettings = {};
        send("settings.set", payload);
    }

    var strategyItems = [];

    // Последние узкие секции (YouTube / Discord). Хранятся, чтобы пересобрать
    // карточку при смене языка: её подписи и счётчики строятся в момент
    // отрисовки, а translateDom переводит только текстовые узлы разметки.
    var strategySections = [];

    // Выбор стратегий для перебора галочками: список приходит из C# для
    // выбранного движка (diag.targets), здесь только отметки.
    var diagStrategies = { engine: "", items: [], selected: {}, loaded: false };
    var diagStrategyFilter = "";
    var diagPickerBusy = false;

    // ------------------------------------------------------------ служба

    function bindService() {
        var install = document.getElementById("btn-service-install");
        if (install) install.addEventListener("click", function () {
            if (!window.confirm(
                "Установить службу AutoZapret?\n\n" +
                "Она будет запускать обход при загрузке системы — до входа в Windows,\n" +
                "и продолжит работать после выхода из сессии.\n\n" +
                "Нужны права администратора. Удалить можно кнопкой «Удалить».")) return;

            setServiceBusy(true);
            send("service.install", { auto: true });
        });

        var uninstall = document.getElementById("btn-service-uninstall");
        if (uninstall) uninstall.addEventListener("click", function () {
            if (!window.confirm(
                "Удалить службу AutoZapret?\n\n" +
                "Обход перестанет работать до входа в систему и после выхода из неё.\n" +
                "Обычный режим (кнопка на главной) останется как был.")) return;

            setServiceBusy(true);
            send("service.uninstall");
        });

        var start = document.getElementById("btn-service-start");
        if (start) start.addEventListener("click", function () {
            setServiceBusy(true);
            send("service.start");
        });

        var stop = document.getElementById("btn-service-stop");
        if (stop) stop.addEventListener("click", function () {
            setServiceBusy(true);
            send("service.stop");
        });

        var restart = document.getElementById("btn-service-restart");
        if (restart) restart.addEventListener("click", function () {
            // Подтверждение не нужно: это обратимое действие, и его же просили
            // ради скорости. Но объясняем, что именно произойдёт, — служба
            // на секунды перестанет обходить, соединения порвутся.
            setServiceBusy(true);

            var note = document.getElementById("service-note");
            if (note) {
                note.textContent = "Перезапускаю службу: обход прервётся на несколько секунд…";
                note.className = "row-hint";
            }

            send("service.restart");
        });

        var applyNow = document.getElementById("service-apply-toggle");
        if (applyNow) applyNow.addEventListener("click", function () {
            var next = !applyNow.classList.contains("on");

            applyNow.classList.toggle("on", next);
            queueSave({ serviceRestartOnStrategy: next });
        });
    }

    /// Пока операция идёт, кнопки не нажимаются: sc start/stop занимают
    /// секунды, и повторное нажатие запускает вторую операцию поверх первой.
    function setServiceBusy(busy) {
        ["btn-service-install", "btn-service-start", "btn-service-restart",
         "btn-service-stop", "btn-service-uninstall"]
            .forEach(function (id) {
                var b = document.getElementById(id);
                if (b) b.disabled = busy;
            });
    }

    // Состояния службы приходят из C# строками. Переводим известные,
    // остальное показываем как есть: там бывает «остановлена (проблема: …)»,
    // и подставлять перевод в такой текст нельзя.
    var SERVICE_STATES = {
        "не установлена": "не установлена",
        "работает": "работает",
        "остановлена": "остановлена",
        "запускается…": "запускается…",
        "останавливается…": "останавливается…"
    };

    function renderService(msg) {
        setServiceBusy(false);

        var state = document.getElementById("service-state");
        if (state) {
            var raw = msg.state || "—";
            state.textContent = SERVICE_STATES[raw] ? t(SERVICE_STATES[raw]) : raw;
            state.className = "tag " + (msg.running ? "diag-ok" : (msg.installed ? "diag-warn" : ""));
        }

        // Все четыре кнопки видны ВСЕГДА — их и просили четыре.
        //
        // Раньше неуместные прятались, и карточка выглядела по-разному в
        // зависимости от состояния: то две кнопки, то три. Человек, который
        // просил «Установить, Удалить, Запустить, Остановить», видел не то,
        // что просил. Недоступное действие теперь просто неактивно — на месте
        // и с объяснением, а не исчезает.
        var install = document.getElementById("btn-service-install");
        if (install) {
            install.style.display = "";
            install.disabled = !!msg.installed;
        }

        var uninstall = document.getElementById("btn-service-uninstall");
        if (uninstall) {
            uninstall.style.display = "";
            uninstall.disabled = !msg.installed;
        }

        var start = document.getElementById("btn-service-start");
        if (start) {
            start.style.display = "";
            start.disabled = !msg.installed || !!msg.running || !!msg.pending;
        }

        var stop = document.getElementById("btn-service-stop");
        if (stop) {
            stop.style.display = "";
            stop.disabled = !msg.installed || !msg.running || !!msg.pending;
        }

        // «Перезапустить» доступно и когда служба работает, и когда стоит:
        // перезапуск остановленной — это просто запуск, и человек, нажавший
        // его, ожидает службу работающей. Недоступно только во время
        // перехода: `sc start` в этот момент ответит 1056.
        var restart = document.getElementById("btn-service-restart");
        if (restart) {
            restart.style.display = "";
            restart.disabled = !msg.installed || !!msg.pending;
        }

        // Переключатель «применять сразу» имеет смысл только при
        // установленной службе: без неё применять нечего.
        var applyRow = document.getElementById("row-service-apply");
        if (applyRow) applyRow.style.display = msg.installed ? "" : "none";

        var note = document.getElementById("service-note");
        if (note && msg.problem) {
            note.textContent = msg.problem;
            note.className = "row-hint diag-warn";
        }
    }

    function renderServiceResult(msg) {
        var note = document.getElementById("service-note");
        if (note) {
            note.textContent = msg.message || "";
            note.className = "row-hint " + (msg.ok ? "diag-ok" : "diag-bad");
        }

        // Служба перезапущена или остановлена — расхождение «в окне одна
        // стратегия, в службе другая» снято, подсказку убираем.
        if (msg.ok && (msg.action === "restart" || msg.action === "stop" || msg.action === "start"))
            hideServiceStale();
    }

    /**
     * Служба читает настройки только при старте.
     *
     * Пока она работает, смена стратегии в окне до неё не доходит: в списке
     * новая, а обход идёт по старой. Снаружи это «поменял стратегию, и не
     * помогло». Поэтому прямо над списком появляется подсказка с кнопкой.
     */
    function renderServiceStale(msg) {
        var row = document.getElementById("row-strategy-service");
        var hint = document.getElementById("strategy-service-hint");

        if (!row || !hint) return;

        if (!msg.strategy) { hideServiceStale(); return; }

        row.style.display = "";

        hint.textContent = tf("Чтобы применить «{0}», перезапустите службу в разделе «Служба Windows» ниже.", msg.strategy);
    }

    function hideServiceStale() {
        var row = document.getElementById("row-strategy-service");
        if (row) row.style.display = "none";
    }

    function renderOwnCompat(msg) {
        var select = document.getElementById("own-strategy");
        if (!select) return;

        var strategies = msg.strategies || [];

        // Оставляем первым пунктом «своя техника» и перестраиваем остальное.
        // Неподдерживаемые показываем тоже, но с пометкой: человек должен
        // видеть, почему стратегии из списка нет, а не гадать.
        select.innerHTML = '<option value="">' + t("— своя техника —") + "</option>";

        strategies.forEach(function (s) {
            var option = document.createElement("option");
            option.value = s.id;
            option.textContent = s.ok
                ? s.id + " — " + s.summary
                : s.id + " — не исполнить (" + s.summary + ")";
            option.disabled = !s.ok;
            select.appendChild(option);
        });
    }

    function initSettings() {
        var gf = document.getElementById("set-game-filter");
        if (gf) gf.addEventListener("change", function () { queueSave({ gameFilter: gf.value }); });

        var eng = document.getElementById("set-engine");
        if (eng) eng.addEventListener("change", function () {
            if (saveTimer) { clearTimeout(saveTimer); flushSave(); }
            send("engine.select", { kind: eng.value });
        });

        var auto = document.getElementById("auto-toggle");
        if (auto) auto.addEventListener("click", function () {
            var next = !auto.classList.contains("on");
            auto.classList.toggle("on", next);
            send("auto.toggle", { enabled: next });
        });

        var presets = document.getElementById("presets-toggle");
        if (presets) presets.addEventListener("click", function () {
            var next = !presets.classList.contains("on");
            presets.classList.toggle("on", next);
            send("presets.enable", { enabled: next });
        });

        var autostart = document.getElementById("autostart-toggle");
        if (autostart) autostart.addEventListener("click", function () {
            var next = !autostart.classList.contains("on");
            autostart.classList.toggle("on", next);
            autostart.disabled = true;
            send("autostart.set", { enabled: next });
        });

        var presetsReload = document.getElementById("btn-presets-reload");
        if (presetsReload) presetsReload.addEventListener("click", function () { send("presets.reload"); });

        var presetsFile = document.getElementById("btn-presets-file");
        if (presetsFile) presetsFile.addEventListener("click", function () { send("presets.openFile"); });

        var im = document.getElementById("set-ipset-mode");
        if (im) im.addEventListener("change", function () { queueSave({ ipsetMode: im.value }); });

        var strategy = document.getElementById("strategy-select");
        var search = document.getElementById("strategy-search");
        search.addEventListener("input", function () { renderStrategies(strategyItems); });
        search.addEventListener("keydown", function (event) {
            if (event.key === "Enter" && !strategy.disabled) strategy.focus();
        });
        if (strategy) {
            strategy.addEventListener("change", function () {
                if (saveTimer) { clearTimeout(saveTimer); flushSave(); }
                send("strategy.select", { id: strategy.value });
                updateStrategyNote(strategyItems);
                updateCustomButtons();
            });
        }

        // Показывать ли стратегии zapret 1 при движке v2. По умолчанию нет:
        // их 141, и список становится вдвое длиннее.
        var v1Toggle = document.getElementById("strategy-v1-toggle");
        if (v1Toggle) {
            v1Toggle.addEventListener("change", function () {
                send("strategy.list", { includeV1: v1Toggle.checked });
            });
        }

        var port = document.getElementById("set-proxy-port");
        if (port) {
            port.addEventListener("change", function () {
                var v = parseInt(port.value, 10);
                if (!isNaN(v) && v >= 1 && v <= 65535) queueSave({ proxyPort: v });
                else port.value = state.proxyPort || 1443;
            });
        }

        var hostField = document.getElementById("set-proxy-host");
        if (hostField) {
            hostField.addEventListener("input", applyProxyHostWarning);
            hostField.addEventListener("change", function () {
                var value = hostField.value.trim() || "127.0.0.1";

                if (!validProxyHost(value)) {
                    showToast(t("Введите IP-адрес, например 127.0.0.1 или 0.0.0.0"));
                    hostField.value = state.proxyHost || "127.0.0.1";
                    applyProxyHostWarning();
                    return;
                }

                hostField.value = value;
                applyProxyHostWarning();
                queueSave({ proxyHost: value });
            });
        }

        var freePort = document.getElementById("btn-proxy-free-port");
        if (freePort) freePort.addEventListener("click", function () {
            var hostValue = hostField ? hostField.value.trim() : "";
            var portValue = port ? parseInt(port.value, 10) : NaN;

            busyBtn("btn-proxy-free-port", t("Ищу…"), 10000);
            send("proxy.freePort", {
                host: hostValue || state.proxyHost || "127.0.0.1",
                from: isNaN(portValue) ? (state.proxyPort || 1443) : portValue
            });
        });

        var secretInput = document.getElementById("set-proxy-secret");

        function applySecretInput() {
            if (!secretInput) return;

            var value = secretInput.value.trim();
            if (!value) {
                showToast(t("Введите секрет из 32 hex-символов"));
                return;
            }

            send("secret.set", { value: value });
        }

        var secretApply = document.getElementById("btn-secret-apply");
        if (secretApply) secretApply.addEventListener("click", applySecretInput);
        if (secretInput) secretInput.addEventListener("keydown", function (ev) {
            if (ev.key === "Enter") applySecretInput();
        });

        var relay = document.getElementById("set-proxy-relay");
        if (relay) relay.addEventListener("change", function () {
            // пробелы и переводы строк — почти всегда «скопировал с хвостом»
            queueSave({ proxyRelay: relay.value.trim() });
        });

        // Пороги автопилота: каждое поле — одно число в допустимом диапазоне.
        // Недопустимое возвращаем к сохранённому, а не «исправляем молча»:
        // человек должен видеть, что ввод не принят.
        bindNumber("set-auto-cooldown", "autoPilotCooldown", 0, 600);
        bindNumber("set-auto-max", "autoPilotMaxPerHour", 0, 20);
        bindNumber("set-auto-targets", "autoPilotMinTargets", 1, 10);

        var cfCheck = document.getElementById("btn-cfproxy-test");
        if (cfCheck) cfCheck.addEventListener("click", function () {
            var hint = document.getElementById("cfproxy-state");

            cfCheck.disabled = true;
            cfCheck.textContent = "Проверяю…";

            if (hint) {
                hint.textContent = "проверяю домены пула…";
                hint.className = "row-hint";
            }

            send("cfproxy.check");
        });

        var relayTest = document.getElementById("btn-relay-test");
        if (relayTest) relayTest.addEventListener("click", function () {
            var field = document.getElementById("set-proxy-relay");
            var hint = document.getElementById("relay-test-state");
            var value = field ? field.value.trim() : "";

            if (!value) {
                if (hint) {
                    hint.textContent = "Сначала укажите домен релея";
                    hint.className = "row-hint diag-bad";
                }
                return;
            }

            relayTest.disabled = true;
            relayTest.textContent = "Проверяю…";

            if (hint) {
                hint.textContent = "проверяю туннель…";
                hint.className = "row-hint";
            }

            send("relay.test", { relay: value });
        });

        var theme = document.getElementById("set-theme");
        if (theme) theme.addEventListener("change", function () {
            // применяем сразу, не дожидаясь ответа ядра: переключение темы —
            // это рисование, а не операция с сетью
            applyTheme(theme.value);
            queueSave({ theme: theme.value });
        });

        // Простой режим: один слушатель, а не два.
        //
        // Раньше здесь был bindSwitch (он переключает класс «on» и сохраняет)
        // и ВТОРОЙ слушатель на тот же клик, который звал
        // applySimpleMode(!contains("on")). Но первый уже переключил класс —
        // то есть второй применял ПРОТИВОПОЛОЖНОЕ только что установленному:
        // включил простой режим — все настройки развернулись. До round-trip
        // (~300 мс) состояние было инвертировано.
        var simple = document.getElementById("set-simple-mode");
        if (simple) simple.addEventListener("click", function () {
            var next = !simple.classList.contains("on");
            simple.classList.toggle("on", next);
            applySimpleMode(next);
            queueSave({ simpleMode: next });
        });

        bindSwitch("set-auto-start", "autoStart");
        bindSwitch("set-reconnect", "reconnectOnStrategy");
        bindSwitch("set-minimize-to-tray", "minimizeToTray");
        bindSwitch("set-start-minimized", "startMinimized");
        bindSwitch("set-update-engine", "updateEngine");
        bindSwitch("set-update-app", "updateApp");
        bindSwitch("set-update-lists", "updateLists");
        bindSwitch("set-cf-proxy", "cfProxy");
        bindSwitch("set-capture-fakes", "captureFakes");

        var reveal = document.getElementById("btn-secret-show");
        reveal.addEventListener("click", function () {
            if (reveal.getAttribute("aria-pressed") === "true") { hideSecret(); return; }
            reveal.setAttribute("aria-pressed", "true");
            reveal.textContent = t("Скрыть");
            send("secret.show");
            secretTimer = setTimeout(hideSecret, 15000);
        });
        window.addEventListener("blur", hideSecret);
        var regen = document.getElementById("btn-secret-regen");
        if (regen) regen.addEventListener("click", function () {
            // секрет — это часть ссылки прокси: после смены все старые ссылки мертвы
            if (!window.confirm(
                "Секрет — часть ссылки подключения. После смены все уже розданные " +
                "ссылки перестанут работать, и устройства нужно будет подключить заново.\r\n\r\n" +
                "Сгенерировать новый секрет?")) return;

            hideSecret();
            send("secret.regenerate");
        });
    }

    function validProxyHost(value) {
        var host = (value || "").trim();
        if (!host) return false;
        if (host.toLowerCase() === "localhost") return true;

        if (host.length > 2 && host[0] === "[" && host[host.length - 1] === "]")
            host = host.substring(1, host.length - 1);

        var ipv4 = host.match(/^(\d{1,3})\.(\d{1,3})\.(\d{1,3})\.(\d{1,3})$/);
        if (ipv4) {
            for (var i = 1; i <= 4; i++) {
                if (parseInt(ipv4[i], 10) > 255) return false;
            }
            return true;
        }

        return host.indexOf(":") >= 0 && /^[0-9a-fA-F:.]+$/.test(host);
    }

    function applyProxyHostWarning() {
        var box = document.getElementById("proxy-host-warn");
        if (!box) return;

        var el = document.getElementById("set-proxy-host");
        var host = el ? el.value.trim() : (state.proxyHost || "127.0.0.1");
        var local = host === "" || host === "127.0.0.1" || host === "localhost" ||
                    host === "::1" || host === "[::1]";

        box.style.display = local ? "none" : "";
    }

    var secretTimer = null;
    function hideSecret() {
        clearTimeout(secretTimer);

        var input = document.getElementById("set-proxy-secret");
        if (input) {
            input.type = "password";
            input.value = "";
            input.placeholder = "••••••••";
        }

        var reveal = document.getElementById("btn-secret-show");
        if (reveal) {
            reveal.setAttribute("aria-pressed", "false");
            reveal.textContent = t("Показать");
        }
    }

    function bindSwitch(id, field) {
        var el = document.getElementById(id);
        if (!el) return;
        el.addEventListener("click", function () {
            var next = !el.classList.contains("on");
            setSwitch(id, next);
            var patch = {};
            patch[field] = next;
            queueSave(patch);
        });
    }

    // ------------------------------------------------------------ кнопки

    function initDiag() {
        var sys = document.getElementById("btn-diag-sys");
        if (sys) sys.addEventListener("click", function () {
            sys.disabled = true;
            sys.textContent = "Проверяю…";
            document.getElementById("diag-sys-result").innerHTML = "";
            send("diag.system");
        });

        var bundle = document.getElementById("btn-diag-bundle");
        if (bundle) bundle.addEventListener("click", function () {
            bundle.disabled = true;
            bundle.textContent = "Собираю…";
            send("diag.bundle");
        });

        var bundleDeep = document.getElementById("btn-diag-bundle-deep");
        if (bundleDeep) bundleDeep.addEventListener("click", function () {
            bundleDeep.disabled = true;
            bundleDeep.textContent = "Собираю расширенный…";

            var progress = document.getElementById("bundle-progress");
            if (progress) { progress.textContent = "собираю…"; progress.style.display = ""; }

            var box = document.getElementById("diag-bundle-result");
            if (box) box.style.display = "none";

            send("diag.bundleDeep");
        });

        var bundleFolder = document.getElementById("btn-diag-bundle-folder");
        if (bundleFolder) bundleFolder.addEventListener("click", function () { send("diag.bundleFolder"); });

        var probe = document.getElementById("btn-diag-probe");
        if (probe) probe.addEventListener("click", function () {
            probe.disabled = true;
            probe.textContent = "Проверяю…";
            send("diag.probe");
        });

        var dnsCheck = document.getElementById("btn-diag-dns");
        if (dnsCheck) dnsCheck.addEventListener("click", function () {
            dnsCheck.disabled = true;
            dnsCheck.textContent = "Проверяю…";
            document.getElementById("diag-dns-result").style.display = "none";
            send("dns.check");
        });

        var deep = document.getElementById("btn-diag-deep");
        if (deep) deep.addEventListener("click", function () {
            deep.disabled = true;
            deep.textContent = "Определяю…";
            send("diag.deep");
        });

        var tcp16 = document.getElementById("btn-diag-tcp16");
        if (tcp16) tcp16.addEventListener("click", function () {
            var count = parseInt(document.getElementById("diag-tcp16-count").value, 10) || 8;
            tcp16.disabled = true;
            tcp16.textContent = "Проверяю…";
            document.getElementById("diag-tcp16-result").style.display = "none";
            send("diag.tcp16", { count: count });
        });

        var test = document.getElementById("btn-diag-test");
        if (test) test.addEventListener("click", function () {
            if (diagSelectedCount() === 0) {
                showToast(t("Отметьте хотя бы одну стратегию"));
                return;
            }

            var ids = [];
            for (var i = 0; i < diagStrategies.items.length; i++) {
                if (diagStrategies.selected[diagStrategies.items[i].id]) ids.push(diagStrategies.items[i].id);
            }

            // Пустая строка — «как в настройках»: не навязываем движок тому,
            // кто его уже выбрал осознанно.
            var engineSel = document.getElementById("diag-test-engine");
            var engine = engineSel ? engineSel.value : "";

            test.disabled = true;
            test.textContent = t("Идёт перебор…");
            document.getElementById("diag-test-progress").style.display = "";
            document.getElementById("diag-test-result").style.display = "none";
            send("diag.test", { ids: ids, engine: engine });
        });

        var testEngine = document.getElementById("diag-test-engine");
        if (testEngine) testEngine.addEventListener("change", function () {
            diagStrategies.loaded = false;
            renderDiagPicker();
            send("diag.targets", { engine: diagTestEngineKey() });
        });

        var testSearch = document.getElementById("diag-test-search");
        if (testSearch) testSearch.addEventListener("input", function () {
            diagStrategyFilter = testSearch.value;
            renderDiagPicker();
        });

        var testAll = document.getElementById("btn-diag-test-all");
        if (testAll) testAll.addEventListener("click", function () {
            diagStrategies.items.forEach(function (item) { diagStrategies.selected[item.id] = true; });
            syncDiagPickerStates();
            updateDiagSelectedHint();
            updateDiagTestButton();
        });

        var testNone = document.getElementById("btn-diag-test-none");
        if (testNone) testNone.addEventListener("click", function () {
            diagStrategies.selected = {};
            syncDiagPickerStates();
            updateDiagSelectedHint();
            updateDiagTestButton();
        });

        var testGroups = document.getElementById("diag-test-groups");
        if (testGroups) testGroups.addEventListener("change", function (ev) {
            var target = ev.target;
            if (!target || target.type !== "checkbox") return;

            var id = target.getAttribute("data-strategy");
            if (id) {
                if (target.checked) diagStrategies.selected[id] = true;
                else delete diagStrategies.selected[id];
            } else {
                var groupKey = target.getAttribute("data-group");
                var purpose = target.getAttribute("data-purpose");
                var checked = target.checked;
                diagStrategies.items.forEach(function (item) {
                    if ((item.group || "other") !== groupKey) return;
                    if (purpose && strategyPurpose(item) !== purpose) return;
                    if (checked) diagStrategies.selected[item.id] = true;
                    else delete diagStrategies.selected[item.id];
                });
            }

            syncDiagPickerStates();
            updateDiagSelectedHint();
            updateDiagTestButton();
        });

        // Цели для проверки: свои домены или встроенный набор.
        //
        // Настройка сохраняется сразу, но замер при этом не сбрасывается вручную:
        // перебор сам увидит, что сохранённая базовая линия меряла другие цели,
        // и замерит заново. Так человек не получит сравнение разных вещей.
        var ownTargets = document.getElementById("diag-own-targets");

        if (ownTargets) ownTargets.addEventListener("click", function () {
            var next = !ownTargets.classList.contains("on");

            ownTargets.classList.toggle("on", next);
            queueSave({ probeOwnList: next });

            // Спрашиваем заново: число доменов и предупреждения считает C#,
            // и после переключения они другие.
            send("diag.targets", { engine: diagTestEngineKey() });
        });

        var netcap = document.getElementById("btn-diag-netcap");
        if (netcap) netcap.addEventListener("click", function () {
            netcap.disabled = true;
            netcap.textContent = "Слушаю…";
            document.getElementById("diag-netcap-result").style.display = "none";
            send("diag.netcap", { seconds: 8 });
        });

        var explain = document.getElementById("btn-diag-explain");
        if (explain) explain.addEventListener("click", function () {
            var sel = document.getElementById("strategy-select");
            var id = sel ? sel.value : "";

            explain.disabled = true;
            explain.textContent = "Запускаю с отладкой…";
            document.getElementById("diag-explain-result").style.display = "none";
            send("diag.explain", { id: id, seconds: 8 });
        });

        var apply = document.getElementById("btn-diag-apply");
        if (apply) apply.addEventListener("click", function () {
            if (!lastBestStrategy) return;
            send("strategy.select", { id: lastBestStrategy });
            showScreen("home");
        });

        var cancel = document.getElementById("btn-diag-cancel");
        if (cancel) cancel.addEventListener("click", function () {
            cancel.disabled = true;
            cancel.textContent = "Отменяю…";
            send("diag.cancel");
        });

        // ---- свой движок
        var ownStart = document.getElementById("btn-own-start");
        if (ownStart) ownStart.addEventListener("click", function () {
            ownStart.disabled = true;
            ownStart.textContent = "Запускаю…";

            send("own.start", {
                tech: document.getElementById("own-tech").value,
                strategy: (document.getElementById("own-strategy") || { value: "" }).value,
                position: parseInt(document.getElementById("own-position").value, 10) || 1,
                repeats: parseInt(document.getElementById("own-repeats").value, 10) || 6,
                overlap: parseInt(document.getElementById("own-overlap").value, 10) || 0,
                seconds: parseInt(document.getElementById("own-seconds").value, 10) || 30,
                dry: document.getElementById("own-dry").classList.contains("on"),
                badsum: document.getElementById("own-badsum").classList.contains("on"),
                badseq: document.getElementById("own-badseq").classList.contains("on"),
                md5sig: document.getElementById("own-md5sig").classList.contains("on"),
                datanoack: document.getElementById("own-datanoack").classList.contains("on"),
                filter: document.getElementById("own-filter").classList.contains("on"),
                profiles: document.getElementById("own-filter").classList.contains("on") &&
                    !!document.getElementById("own-profiles") &&
                    document.getElementById("own-profiles").classList.contains("on"),
                fakeswap: !document.getElementById("own-fakeswap") ||
                    document.getElementById("own-fakeswap").classList.contains("on"),
                quicFake: (document.getElementById("own-quic-fake") || { value: "" }).value
            });
        });

        var ownStop = document.getElementById("btn-own-stop");
        if (ownStop) ownStop.addEventListener("click", function () {
            ownStop.disabled = true;
            ownStop.textContent = "Останавливаю…";
            send("own.stop");
        });

        var ownDry = document.getElementById("own-dry");
        if (ownDry) ownDry.addEventListener("click", function () {
            ownDry.classList.toggle("on");
        });

        // Fooling и смена QUIC-фейка: независимые переключатели
        ["own-badsum", "own-badseq", "own-md5sig", "own-datanoack", "own-fakeswap"].forEach(function (id) {
            var el = document.getElementById(id);
            if (el) el.addEventListener("click", function () { el.classList.toggle("on"); });
        });

        var quicFake = document.getElementById("own-quic-fake");
        if (quicFake) quicFake.addEventListener("change", function () {
            queueSave({ ownQuicFake: quicFake.value });
        });

        var ownFilter = document.getElementById("own-filter");
        if (ownFilter) ownFilter.addEventListener("click", function () {
            ownFilter.classList.toggle("on");
            syncOwnProfiles();
        });

        syncOwnProfiles();

        function syncOwnProfiles() {
            // Профили без фильтра бессмысленны: все три претендуют на один
            // TCP/443, и «google» забрал бы весь трафик. Гасим переключатель
            // и говорим почему — иначе выглядит как «нажал, ничего не изменилось».
            var filter = document.getElementById("own-filter");
            var profiles = document.getElementById("own-profiles");
            if (!filter || !profiles) return;

            var allowed = filter.classList.contains("on");

            profiles.classList.toggle("disabled", !allowed);
            profiles.setAttribute("aria-disabled", allowed ? "false" : "true");
            profiles.title = allowed ? "" : "Сначала включите «Только свои цели»";
        }
        var ownCompare = document.getElementById("btn-own-compare");
        if (ownCompare) ownCompare.addEventListener("click", function () {
            ownCompare.disabled = true;
            ownCompare.textContent = "Сравниваю…";

            document.getElementById("own-compare-result").style.display = "none";
            document.getElementById("diag-test-progress").style.display = "";

            send("own.compare");
        });
    }

    /// DNS: три операции, которые раньше жили в диагностике, а теперь на
    /// главной. Отдельная функция, потому что экран один, а карточка другая —
    /// искать привязку «кнопки главной» внутри initDiag больше не нужно.
    function initDns() {
        var dohOn = document.getElementById("btn-browser-doh-on");
        if (dohOn) dohOn.addEventListener("click", function () {
            dohOn.disabled = true;
            dohOn.textContent = "Включаю…";
            send("browser.doh.enable");
        });

        var dohOff = document.getElementById("btn-browser-doh-off");
        if (dohOff) dohOff.addEventListener("click", function () {
            dohOff.disabled = true;
            dohOff.textContent = "Выключаю…";
            send("browser.doh.disable");
        });

        var sysOn = document.getElementById("btn-sysdns-on");
        if (sysOn) sysOn.addEventListener("click", function () {
            // Переключение DNS системы — не мгновенное и требует админа,
            // поэтому спрашиваем о ПОСЛЕДСТВИИ, а не «вы уверены?».
            if (!window.confirm(
                "DNS всех программ будет переключён на 127.0.0.1 (наш резолвер с DoH).\n\n" +
                "Нужны права администратора. Прежние серверы запомнятся,\n" +
                "вернуть можно кнопкой «Вернуть DNS».")) return;

            sysOn.disabled = true;
            sysOn.textContent = "Включаю…";
            send("sysdns.enable");
        });

        var sysOff = document.getElementById("btn-sysdns-off");
        if (sysOff) sysOff.addEventListener("click", function () {
            sysOff.disabled = true;
            sysOff.textContent = "Возвращаю…";
            send("sysdns.disable");
        });

        var flush = document.getElementById("btn-dns-flush");
        if (flush) flush.addEventListener("click", function () {
            flush.disabled = true;
            flush.textContent = "Сбрасываю…";
            send("dns.flush");
        });

        var dohSelect = document.getElementById("doh-server-select");
        if (dohSelect) dohSelect.addEventListener("change", function () {
            if (dohSelect.value) send("doh.select", { uri: dohSelect.value });
        });

        var dohAuto = document.getElementById("btn-doh-autopick");
        if (dohAuto) dohAuto.addEventListener("click", function () {
            var st = document.getElementById("doh-autopick-status");
            if (state.platform === "linux") {
                if (st) { st.textContent = "На Linux автоподбор DoH не поддерживается"; st.className = "row-hint diag-warn"; }
                return;
            }
            dohAuto.disabled = true;
            dohAuto.textContent = "Подбираю…";
            if (st) { st.textContent = "Проверяю DoH-серверы…"; st.className = "row-hint"; }
            send("doh.autopick");
        });

        var dohSave = document.getElementById("btn-doh-save");
        if (dohSave) dohSave.addEventListener("click", function () {
            var input = document.getElementById("doh-user-input");
            dohSave.disabled = true;
            dohSave.textContent = "Сохраняю…";
            send("doh.save", { text: input ? input.value : "" });
        });

        var dohReload = document.getElementById("btn-doh-reload");
        if (dohReload) dohReload.addEventListener("click", function () {
            send("doh.get");
        });
    }

    function renderDohState(msg) {
        var save = document.getElementById("btn-doh-save");
        if (save) { save.disabled = false; save.textContent = "Сохранить список"; }

        var input = document.getElementById("doh-user-input");
        if (input && document.activeElement !== input && typeof msg.userText === "string")
            input.value = msg.userText;

        var file = document.getElementById("doh-user-file");
        if (file && msg.userFile) file.textContent = msg.userFile;

        var select = document.getElementById("doh-server-select");
        if (select && msg.items) {
            select.innerHTML = "";

            var found = false;
            msg.items.forEach(function (s) {
                var opt = document.createElement("option");
                opt.value = s.uri;
                opt.textContent = s.title + " — " + s.uri;
                if (s.uri === msg.selected) { opt.selected = true; found = true; }
                select.appendChild(opt);
            });

            // Выбранного URL может не быть в списке (например, его убрали из
            // личного файла). Добавляем отдельным пунктом, чтобы select не
            // молча показал первый сервер вместо выбранного.
            if (!found && msg.selected) {
                var extra = document.createElement("option");
                extra.value = msg.selected;
                extra.textContent = msg.selected;
                extra.selected = true;
                select.appendChild(extra);
            }
            if (msg.selected) select.value = msg.selected;
        }

        var status = document.getElementById("doh-status");
        if (status) {
            if (msg.report) {
                status.textContent = msg.report;
                status.className = "row-hint diag-ok";
            } else {
                var parts = ["выбран: " + (msg.selected || "—")];
                if (msg.upstream) parts.push("отвечает: " + msg.upstream);
                status.textContent = parts.join(" · ");
                status.className = "row-hint";
            }
        }
    }

    function renderDohAutopick(msg) {
        var btn = document.getElementById("btn-doh-autopick");
        var running = !!msg.running;

        if (btn) {
            btn.disabled = running;
            btn.textContent = running ? "Подбираю…" : "Автоподбор";
        }

        var st = document.getElementById("doh-autopick-status");
        if (!st) return;

        var text = msg.report || "";
        st.textContent = text;
        st.className = "row-hint" + (!running && text ? (msg.ok ? " diag-ok" : " diag-warn") : "");
    }

    function renderDnsFlushed(msg) {
        var btn = document.getElementById("btn-dns-flush");
        if (btn) { btn.disabled = false; btn.textContent = "Сбросить кэш"; }

        var status = document.getElementById("dns-flush-status");
        if (!status) return;

        status.textContent = msg.message || "";
        status.className = "row-hint " + (msg.ok ? "diag-ok" : "diag-bad");
    }

    /// Таблица сравнения техник: та же логика, что у подбора стратегий,
    /// но другая шкала — здесь нет процесса, который может умереть.
    function renderCompare(msg) {
        var btn = document.getElementById("btn-own-compare");
        if (btn) { btn.disabled = false; btn.textContent = "Сравнить"; }

        document.getElementById("diag-test-progress").style.display = "none";

        var box = document.getElementById("own-compare-result");
        var body = document.getElementById("own-compare-body");
        if (!box || !body) return;

        body.innerHTML = "";

        if (!msg.ok) {
            var summaryEl = document.getElementById("own-compare-summary");
            if (summaryEl) {
                summaryEl.textContent = msg.error || "не получилось";
                summaryEl.className = "row-hint diag-bad";
            }
            box.style.display = "";
            return;
        }

        (msg.items || []).forEach(function (t, index) {
            var tr = document.createElement("tr");
            if (index === 0 && t.okCount > 0) tr.className = "best";

            var mark = t.okCount === t.total ? "🟢" : (t.okCount > 0 ? "🟡" : "🔴");
            var scoreCls = t.score >= 80 ? "diag-ok" : (t.score >= 50 ? "diag-warn" : "diag-bad");

            var failed = (t.failed && t.failed.length > 0)
                ? '<div class="detail">не прошло: ' + t.failed.join(", ") + "</div>" : "";
            var reasons = (t.reasons && t.okCount === 0)
                ? '<div class="detail">почему: ' + t.reasons + "</div>" : "";

            tr.innerHTML =
                "<td>" + mark + "</td>" +
                "<td>" + t.name +
                    '<div class="detail">' + (t.breakdown || "") + "</div>" +
                    failed + reasons +
                    (t.error ? '<div class="detail diag-bad">' + t.error + "</div>" : "") +
                "</td>" +
                "<td>" + t.okCount + "/" + t.total + "</td>" +
                "<td>" + (t.okCount > 0 ? t.avgMs + " ms" : "—") + "</td>" +
                "<td class=\"" + scoreCls + "\"><b>" + (t.score || 0) + "</b></td>";

            body.appendChild(tr);
        });

        var summaryEl = document.getElementById("own-compare-summary");
        if (summaryEl) {
            summaryEl.textContent = msg.summary || "";
            summaryEl.className = "row-hint " + (msg.cancelled ? "diag-warn" : "");
        }

        // Лучшая техника — в дропдаун одним нажатием. Искать её глазами в
        // таблице и потом вручную переключать селектор — лишний шаг.
        var bestBtn = document.getElementById("btn-own-best");
        if (bestBtn) {
            var best = (msg.items || [])[0];

            if (best && best.okCount > 0) {
                bestBtn.style.display = "";
                bestBtn.disabled = false;
                bestBtn.textContent = "Применить «" + best.name + "»";

                bestBtn.onclick = function () {
                    var sel = document.getElementById("own-tech");
                    if (sel) sel.value = best.name;
                    bestBtn.textContent = "Выбрано: " + best.name;
                    bestBtn.disabled = true;
                };
            } else {
                bestBtn.style.display = "none";
            }
        }

        box.style.display = "";
    }

    /// Состояние своего движка: кнопки и строка со счётчиками.
    function renderOwnState(msg) {
        var start = document.getElementById("btn-own-start");
        if (start) {
            start.disabled = !!msg.running;
            start.textContent = msg.running ? "Работает…" : "Запустить";
        }

        var stop = document.getElementById("btn-own-stop");
        if (stop) {
            stop.disabled = !msg.running;
            stop.textContent = "Остановить";
        }

        var status = document.getElementById("own-status");
        if (!status) return;

        if (msg.error) {
            status.textContent = msg.error + (msg.summary ? " · " + msg.summary : "");
            status.className = "row-hint diag-bad";
            return;
        }

        status.textContent = (msg.running ? "работает · " : "") + (msg.summary || "");
        status.className = "row-hint " + (msg.running ? "diag-ok" : "");
    }

    function renderSystemDns(msg) {
        // Кнопки по id, а не по переменной из чужой области видимости.
        //
        // Здесь стояло `if (on) { on.disabled = false; ... }`, где `on`
        // объявлена в другой функции. Под "use strict" это ReferenceError,
        // и renderSystemDns умирала на первой строке: статус не обновлялся,
        // кнопки навсегда оставались в «Включаю…», а причина отказа не
        // показывалась — человек видел «включил, а ничего не произошло».
        var on = document.getElementById("btn-sysdns-on");
        if (on) { on.disabled = false; on.textContent = "Включить"; }

        var off = document.getElementById("btn-sysdns-off");
        if (off) { off.disabled = false; off.textContent = "Вернуть DNS"; }

        var status = document.getElementById("sysdns-status");
        if (!status) return;

        if (!msg.ok) {
            status.textContent = msg.error || "не получилось";
            status.className = "row-hint diag-bad";
            return;
        }

        // Опасное состояние важнее любой статистики: система смотрит на нас,
        // а мы молчим. Это «нет интернета» целиком — пишем прямо.
        if (msg.problem) {
            status.textContent = msg.problem;
            status.className = "row-hint diag-bad";
            return;
        }

        var parts = [];
        parts.push(msg.pointed ? msg.target : "системный DNS: провайдера (не переключён)");
        parts.push("резолвер: " + (msg.status || "—"));
        if (msg.upstream) parts.push("DoH: " + msg.upstream);

        // Запасные серверы видно поимённо: человек должен знать, что именно
        // спасёт его, если программа закроется или упадёт.
        if (msg.pointed) {
            parts.push(msg.fallbacks
                ? "запасной: " + msg.fallbacks
                : "запасного нет — при падении программы DNS пропадёт");
        }

        status.textContent = parts.join(" · ");
        status.className = "row-hint " + (msg.enabled ? "diag-ok" : "");
    }

    // ------------------------------------------------------------ Secure DNS браузеров

    function renderBrowserDoh(msg) {
        var on = document.getElementById("btn-browser-doh-on");
        if (on) { on.disabled = false; on.textContent = "Включить"; }

        var off = document.getElementById("btn-browser-doh-off");
        if (off) { off.disabled = false; off.textContent = "Выключить"; }

        var status = document.getElementById("browser-doh-status");
        if (status) {
            // report приходит после действия, summary — при чтении состояния
            status.textContent = msg.report ? msg.report.replace(/\n/g, " · ") : (msg.summary || "");
            status.className = "row-hint " + (msg.changed ? "diag-ok" : "");
        }

        var list = document.getElementById("browser-doh-list");
        if (!list || !msg.items) return;

        list.innerHTML = "";

        msg.items.forEach(function (b) {
            var div = document.createElement("div");
            div.className = "diag-row";
            div.innerHTML =
                '<span class="badge ' + (b.on ? "ok" : "warn") + '">' + (b.on ? "OK" : "—") + '</span>' +
                '<span class="name">' + b.name + '</span>' +
                '<span class="verdict">' + (b.on ? "Secure DNS включён" : "системный DNS") + '</span>' +
                '<span class="detail">' + (b.detail || "") + '</span>';
            list.appendChild(div);
        });
    }

    // Кнопки, которые запускают проверки: пока одна идёт, остальные недоступны.
    // Иначе «Проверить сеть» и «Подобрать» запускаются вместе и спорят за winws.
    var diagRunIds = [
        "btn-diag-sys", "btn-diag-bundle", "btn-diag-bundle-deep",
        "btn-diag-probe", "btn-diag-deep", "btn-diag-tcp16", "btn-diag-test",
        "btn-diag-dns"
    ];

    /**
     * Подсказка «по каким целям проверяем».
     *
     * Число доменов приходит из C#, а не считается здесь: правила отбора
     * (исключения `!`, шаблоны `*.`, адреса) живут в одном месте. Посчитай
     * мы здесь второй раз — цифра в подсказке разошлась бы с тем, что реально
     * проверяется.
     */
    function diagTestEngineKey() {
        var sel = document.getElementById("diag-test-engine");
        var raw = sel ? sel.value : "";
        if (raw === "v2") return "v2";
        if (raw === "v1") return "v1";
        return state.engineKind === "v2" ? "v2" : "v1";
    }

    /** К какой узкой цели относится стратегия — то же правило, что у sectionOf. */
    function strategyPurpose(item) {
        var targets = (item && item.targets) || [];
        var has = function (name) { return targets.indexOf(name) >= 0; };

        if (has("games") || has("general")) return "general";
        if (has("youtube") || has("video")) return "video";
        if (has("discord")) return "discord";
        return "general";
    }

    function strategyGroupTitle(key) {
        if (key === "custom") return t("Свои стратегии");
        if (key === "flowseal") return "Flowseal (zapret 1)";
        if (key === "stressozz") return "StressOzz";
        if (key === "mods") return "Zapret-Mods";
        if (key === "ganwo") return "DNS GANWO";
        if (key === "youtube") return "YouTube QUIC";
        if (key === "zapret2") return "Flowseal (zapret 2)";
        if (key === "zapret") return "Zapret";
        return t("Прочие");
    }

    function strategyPurposeTitle(purpose) {
        if (purpose === "video") return t("YouTube и видео");
        if (purpose === "discord") return t("Discord");
        return t("Общий обход");
    }

    function diagSelectedCount() {
        var data = diagStrategies;
        var count = 0;
        for (var i = 0; i < data.items.length; i++) {
            if (data.selected[data.items[i].id]) count++;
        }
        return count;
    }

    function updateDiagSelectedHint() {
        var hint = document.getElementById("diag-test-selected-hint");
        if (!hint) return;

        var data = diagStrategies;
        var total = data.items.length;
        var selected = diagSelectedCount();

        if (!data.loaded) {
            hint.textContent = t("Загружаю список стратегий…");
            hint.className = "row-hint";
            return;
        }

        if (total === 0) {
            hint.textContent = t("Для этого движка нет стратегий");
            hint.className = "row-hint diag-warn";
            return;
        }

        hint.className = "row-hint" + (selected === 0 ? " diag-warn" : "");
        hint.textContent = selected === 0
            ? tf("Ничего не выбрано — отметьте хотя бы одну стратегию (всего {0})", total)
            : tf("Выбрано: {0} из {1} · движок {2}", selected, total, data.engine === "v2" ? "zapret 2" : "zapret 1");
    }

    function updateDiagTestButton() {
        var btn = document.getElementById("btn-diag-test");
        if (!btn || diagPickerBusy) return;
        btn.disabled = diagSelectedCount() === 0;
    }

    function syncDiagPickerStates() {
        var box = document.getElementById("diag-test-groups");
        if (!box) return;

        var checks = box.querySelectorAll('input[type="checkbox"]');
        for (var i = 0; i < checks.length; i++) {
            var check = checks[i];
            var id = check.getAttribute("data-strategy");

            if (id) {
                check.checked = !!diagStrategies.selected[id];
                continue;
            }

            var groupKey = check.getAttribute("data-group");
            var purpose = check.getAttribute("data-purpose");
            var total = 0;
            var on = 0;

            for (var j = 0; j < diagStrategies.items.length; j++) {
                var item = diagStrategies.items[j];
                if ((item.group || "other") !== groupKey) continue;
                if (purpose && strategyPurpose(item) !== purpose) continue;
                total++;
                if (diagStrategies.selected[item.id]) on++;
            }

            check.checked = total > 0 && on === total;
            check.indeterminate = on > 0 && on < total;
        }
    }

    function renderDiagPicker() {
        var box = document.getElementById("diag-test-groups");
        if (!box) return;
        box.innerHTML = "";

        var data = diagStrategies;
        var query = (diagStrategyFilter || "").trim().toLowerCase();

        if (!data.loaded) {
            var loading = document.createElement("div");
            loading.className = "strategy-empty";
            loading.textContent = t("Загружаю список стратегий…");
            box.appendChild(loading);
            updateDiagSelectedHint();
            updateDiagTestButton();
            return;
        }

        var items = data.items.filter(function (item) {
            if (!query) return true;
            return [item.name, item.id, item.note, (item.targets || []).join(" ")]
                .join(" ").toLowerCase().indexOf(query) >= 0;
        });

        if (items.length === 0) {
            var empty = document.createElement("div");
            empty.className = "strategy-empty";
            empty.textContent = t("Нет совпадений");
            box.appendChild(empty);
            updateDiagSelectedHint();
            updateDiagTestButton();
            return;
        }

        var groupOrder = ["custom", "flowseal", "stressozz", "mods", "ganwo", "youtube", "zapret2", "zapret", "other"];
        var groups = {};

        items.forEach(function (item) {
            var key = item.group || "other";
            if (!groups[key]) groups[key] = { key: key, items: [] };
            groups[key].items.push(item);
        });

        var orderedKeys = groupOrder.slice();
        Object.keys(groups).forEach(function (key) {
            if (orderedKeys.indexOf(key) < 0) orderedKeys.push(key);
        });

        orderedKeys.forEach(function (key) {
            var group = groups[key];
            if (!group) return;

            var groupBox = document.createElement("div");
            groupBox.className = "strategy-group";

            var head = document.createElement("label");
            head.className = "strategy-group-head";

            var groupCheck = document.createElement("input");
            groupCheck.type = "checkbox";
            groupCheck.setAttribute("data-group", key);
            head.appendChild(groupCheck);

            var title = document.createElement("span");
            title.textContent = strategyGroupTitle(key);
            head.appendChild(title);

            var count = document.createElement("span");
            count.className = "strategy-group-count";
            count.textContent = String(group.items.length);
            head.appendChild(count);

            groupBox.appendChild(head);

            var byPurpose = { video: [], discord: [], general: [] };
            group.items.forEach(function (item) {
                var p = strategyPurpose(item);
                if (!byPurpose[p]) byPurpose[p] = [];
                byPurpose[p].push(item);
            });

            ["video", "discord", "general"].forEach(function (purpose) {
                var subItems = byPurpose[purpose];
                if (!subItems || subItems.length === 0) return;

                var sub = document.createElement("div");
                sub.className = "strategy-sub";

                var subHead = document.createElement("label");
                subHead.className = "strategy-sub-head";

                var subCheck = document.createElement("input");
                subCheck.type = "checkbox";
                subCheck.setAttribute("data-group", key);
                subCheck.setAttribute("data-purpose", purpose);
                subHead.appendChild(subCheck);

                var subTitle = document.createElement("span");
                subTitle.textContent = strategyPurposeTitle(purpose);
                subHead.appendChild(subTitle);

                var subCount = document.createElement("span");
                subCount.className = "strategy-group-count";
                subCount.textContent = String(subItems.length);
                subHead.appendChild(subCount);

                sub.appendChild(subHead);

                var list = document.createElement("div");
                list.className = "strategy-items";

                subItems.forEach(function (item) {
                    var label = document.createElement("label");
                    label.className = "strategy-item";
                    label.title = item.note || item.id;

                    var check = document.createElement("input");
                    check.type = "checkbox";
                    check.setAttribute("data-strategy", item.id);
                    label.appendChild(check);

                    var name = document.createElement("span");
                    name.textContent = (item.recommended ? "★ " : "") + item.name;
                    if (item.custom) name.className = "strategy-custom";
                    label.appendChild(name);

                    list.appendChild(label);
                });

                sub.appendChild(list);
                groupBox.appendChild(sub);
            });

            box.appendChild(groupBox);
        });

        syncDiagPickerStates();
        updateDiagSelectedHint();
        updateDiagTestButton();
    }

    function renderDiagTargets(msg) {
        // Список стратегий для галочек приходит тем же сообщением. Сверяем
        // движок: ответ на смену выбора мог прийти уже после переключения,
        // и чужой список заменил бы отмеченные галочки.
        if (msg && msg.items && typeof msg.engine === "string" && msg.engine === diagTestEngineKey()) {
            var data = diagStrategies;
            var incoming = msg.items || [];
            var same = data.loaded && data.engine === msg.engine && data.items.length === incoming.length;

            if (same) {
                for (var k = 0; k < incoming.length; k++) {
                    if (data.items[k].id !== incoming[k].id) { same = false; break; }
                }
            }

            data.engine = msg.engine;
            data.items = incoming;
            data.loaded = true;

            if (!same) {
                data.selected = {};
                data.items.forEach(function (item) { data.selected[item.id] = true; });
            } else {
                data.items.forEach(function (item) {
                    if (data.selected[item.id] === undefined) data.selected[item.id] = true;
                });
            }

            renderDiagPicker();
        }

        var hint = document.getElementById("diag-own-targets-hint");
        if (!hint) return;

        if (!msg.own) {
            hint.textContent = "Цели — встроенный набор: youtube, discord, google, twitch";
            return;
        }

        if (!msg.count) {
            hint.textContent = "Своих доменов нет — проверятся встроенные цели. " +
                               "Добавьте их на экране «Списки»";
            return;
        }

        var line = "Проверю " + msg.count + " " + plural(msg.count, "домен", "домена", "доменов");

        // «usable» — сколько всего пригодно. Если больше, чем проверим, говорим
        // прямо: иначе человек считает, что проверен весь список.
        if (msg.usable > msg.count)
            line += " из " + msg.usable + " в списке (потолок " + msg.max + ")";

        if (msg.note) line += " · " + msg.note;

        hint.textContent = line;
    }

    /** Русское склонение: 1 домен, 2 домена, 5 доменов. */
    function plural(n, one, few, many) {
        var mod10 = n % 10;
        var mod100 = n % 100;

        if (mod10 === 1 && mod100 !== 11) return one;
        if (mod10 >= 2 && mod10 <= 4 && (mod100 < 10 || mod100 >= 20)) return few;

        return many;
    }

    function setDiagBusy(running, title) {
        var card = document.getElementById("diag-run-card");
        if (card) card.style.display = running ? "" : "none";

        if (running) text("diag-run-title", "Идёт проверка: " + (title || ""));

        diagPickerBusy = !!running;

        diagRunIds.forEach(function (id) {
            var b = document.getElementById(id);
            if (b) b.disabled = !!running;
        });

        if (!running) updateDiagTestButton();

        var cancel = document.getElementById("btn-diag-cancel");
        if (cancel) {
            cancel.disabled = !running;
            cancel.textContent = running ? "Отменить" : "Отменить";
        }
    }

    function showDiagBusy(message) {
        var hint = document.getElementById("diag-busy-hint");
        if (!hint) return;

        hint.textContent = message || "";
        hint.style.display = message ? "" : "none";

        if (message) {
            window.setTimeout(function () {
                hint.style.display = "none";
            }, 7000);
        }
    }

    // Всплывающее сообщение поверх любого экрана.
    //
    // Раньше ответ ядра «здесь не поддержано» приходил типом notice, которого
    // в этом switch нет: он попадал в default и уходил в console.debug. То есть
    // человек нажимал кнопку и не получал ничего — а это неотличимо от
    // «программа сломалась».
    var toastTimer = null;

    function showToast(message) {
        var el = document.getElementById("toast");
        if (!el) return;

        el.textContent = message || "";
        el.classList.add("visible");

        if (toastTimer) window.clearTimeout(toastTimer);

        toastTimer = window.setTimeout(function () {
            el.classList.remove("visible");
        }, 6000);
    }

    var lastBestStrategy = null;

    function renderBundle(msg) {
        var btn = document.getElementById("btn-diag-bundle");
        if (btn) { btn.disabled = false; btn.textContent = t("Собрать архив"); }

        var deep = document.getElementById("btn-diag-bundle-deep");
        if (deep) { deep.disabled = false; deep.textContent = t("Расширенный отчёт"); }

        var box = document.getElementById("diag-bundle-result");
        if (!box) return;

        if (!msg.ok) {
            box.innerHTML = '<div class="advice">Не удалось собрать архив: ' + (msg.error || "?") + '</div>';
            box.style.display = "";
            return;
        }

        box.innerHTML =
            '<div class="row-hint diag-ok" style="margin-bottom:6px">' +
            'Готово: ' + msg.size + ', файлов ' + (msg.entries || []).length +
            '</div>' +
            '<div class="row-hint" style="word-break:break-all">' + msg.path + '</div>';
        box.style.display = "";
    }

    function renderAutoStart(msg) {
        var toggle = document.getElementById("autostart-toggle");
        if (toggle) {
            toggle.classList.toggle("on", !!msg.enabled);
            toggle.disabled = false;
        }

        var hint = document.getElementById("autostart-hint");
        if (hint) hint.textContent = msg.text || (msg.enabled ? "Включён" : "Выключен");

        var note = document.getElementById("autostart-note");
        if (note) {
            if (msg.stale) {
                note.style.display = "";
                note.innerHTML =
                    "<b>Автозапуск указывает не на этот файл.</b><br>" +
                    "Прописан: " + (msg.target || "?") + "<br>" +
                    "Сейчас: " + (msg.exe || "?") + "<br>" +
                    "Выключите и включите автозапуск снова, чтобы исправить.";
            } else if (msg.enabled && msg.method === "RunKey") {
                note.style.display = "";
                note.innerHTML =
                    "Автозапуск через реестр: Windows будет спрашивать UAC при каждом " +
                    "включении обхода. Через планировщик заданий запроса нет.";
            } else {
                note.style.display = "none";
            }
        }

        setSwitch("set-auto-start", !!msg.protectAtStart);
    }

    function renderPresets(msg) {
        setSwitch("presets-toggle", !!msg.enabled);

        var box = document.getElementById("presets-list");
        if (!box) return;

        var items = msg.items || [];
        box.innerHTML = "";

        if (items.length === 0) {
            box.innerHTML = '<div class="row-hint">Пресетов нет — файл пуст или не найден</div>';
            return;
        }

        items.forEach(function (p) {
            var div = document.createElement("div");
            div.className = "diag-row";

            var state = p.active ? "активен" : (p.running ? "процесс запущен" : "");
            var changes = [];
            if (p.strategy) changes.push("стратегия " + p.strategy);
            if (p.gameFilter) changes.push("порты " + p.gameFilter);

            div.innerHTML =
                '<span class="badge ' + (p.active ? "ok" : (p.enabled ? "" : "warn")) + '">' +
                (p.active ? "ON" : (p.enabled ? "·" : "—")) + '</span>' +
                '<span class="name">' + escapeHtml(p.name) + '</span>' +
                '<span class="verdict">' + escapeHtml(changes.length ? changes.join(", ") : "ничего не меняет") +
                (state ? " · " + state : "") + '</span>' +
                '<span class="detail">' + escapeHtml((p.processes || []).join(", ")) + '</span>';

            div.style.cursor = "pointer";
            div.title = p.enabled ? "Нажмите, чтобы выключить" : "Нажмите, чтобы включить";
            div.addEventListener("click", function () {
                send("presets.set", { id: p.id, enabled: !p.enabled });
            });

            box.appendChild(div);
        });

        var active = document.getElementById("presets-active");
        if (active) {
            active.textContent = msg.active
                ? "Активный пресет: " + msg.active
                : "Активный пресет: нет";
        }
    }

    function renderSysResult(msg) {
        var btn = document.getElementById("btn-diag-sys");
        if (btn) { btn.disabled = false; btn.textContent = "Проверить всё"; }

        var box = document.getElementById("diag-sys-result");
        if (!box) return;

        var items = msg.items || [];
        box.innerHTML = "";

        // Квадратами: 14 строк в столбик — это длинная простыня, в которой
        // глаз не находит проблему. Плитки в сетке видно целиком, а проблемные
        // всё равно подсвечены цветом.
        var grid = document.createElement("div");
        grid.className = "check-grid";

        items.forEach(function (c) {
            var badge = c.status === "Ok" ? "ok" : (c.status === "Warn" ? "warn" : (c.status === "Fail" ? "bad" : ""));

            var tile = document.createElement("div");
            tile.className = "check-tile " + badge;
            tile.title = (c.detail || "") + (c.advice ? " — " + c.advice : "");

            tile.innerHTML =
                '<div class="check-head"><span class="badge ' + badge + '">' +
                    (c.status === "Ok" ? "OK" : (c.status === "Skip" ? "—" : "!")) + '</span>' +
                    '<span class="check-name">' + c.name + '</span></div>' +
                '<div class="check-detail">' + (c.detail || "") + '</div>';

            grid.appendChild(tile);
            box.appendChild(grid);

            if (c.advice) {
                var adv = document.createElement("div");
                adv.className = "advice";
                adv.style.margin = "6px 0";
                adv.innerHTML = c.advice;
                box.appendChild(adv);
            }
        });

        if (msg.summary) {
            var sum = document.createElement("div");
            sum.className = "row-hint " + (msg.problems > 0 ? "diag-bad" : (msg.warnings > 0 ? "diag-warn" : "diag-ok"));
            sum.style.marginTop = "10px";
            sum.textContent = msg.summary;
            box.appendChild(sum);
        }

        box.style.display = "";
    }

    // Проверка DNS на подмену.
    //
    // Показываем ОБА ответа рядом, а не только вердикт: человек, который видит
    // «системный 0.0.0.0, DoH 140.82.121.4», понимает причину сразу, а
    // «подмена найдена» без чисел заставляет верить на слово.
    function renderDnsCheck(msg) {
        var btn = document.getElementById("btn-diag-dns");
        if (btn) { btn.disabled = false; btn.textContent = "Проверить"; }

        var box = document.getElementById("diag-dns-result");
        var list = document.getElementById("diag-dns-list");
        if (!box || !list) return;

        var items = msg.items || [];
        list.innerHTML = "";

        items.forEach(function (r) {
            var bad = r.verdict === "stub" || r.verdict === "no-system" || r.verdict === "no-doh";
            var note = r.verdict === "differs" ? "~" : (bad ? "✕" : "OK");

            var div = document.createElement("div");
            div.className = "diag-row";
            div.innerHTML =
                '<span class="badge ' + (bad ? "bad" : (r.verdict === "differs" ? "warn" : "ok")) + '">' + note + '</span>' +
                '<span class="name">' + r.host + '</span>' +
                '<span class="verdict ' + (bad ? "diag-bad" : (r.verdict === "differs" ? "diag-warn" : "diag-ok")) + '">' +
                (r.system || "нет ответа") + '</span>' +
                '<span class="detail">DoH: ' + (r.doh || "нет ответа") + (r.detail ? " · " + r.detail : "") + '</span>';
            list.appendChild(div);
        });

        var summary = document.getElementById("diag-dns-summary");
        if (summary) {
            summary.textContent = msg.summary || "";
            summary.className = "row-hint " + (msg.problem ? "diag-bad" : "");
        }

        box.style.display = "";
    }

    function renderProbeResult(msg) {
        var box = document.getElementById("diag-probe-result");
        var list = document.getElementById("diag-probe-list");
        var btn = document.getElementById("btn-diag-probe");
        if (btn) { btn.disabled = false; btn.textContent = "Проверить"; }
        if (!box || !list) return;

        var items = msg.items || [];
        list.innerHTML = "";

        items.forEach(function (t) {
            var ok = t.ok;
            var div = document.createElement("div");
            div.className = "diag-row";
            div.innerHTML =
                '<span class="badge ' + (ok ? "ok" : "bad") + '">' + (ok ? "OK" : "✕") + '</span>' +
                '<span class="name">' + t.name + '</span>' +
                '<span class="verdict ' + (ok ? "diag-ok" : "diag-bad") + '">' +
                    (ok ? "открывается" : "заблокировано") + '</span>' +
                '<span class="detail">' + (t.detail || "") + '</span>';
            list.appendChild(div);
        });

        document.getElementById("diag-probe-summary").innerHTML = msg.summary || "";
        box.style.display = "";
    }

    function renderTcp16(msg) {
        var btn = document.getElementById("btn-diag-tcp16");
        if (btn) { btn.disabled = false; btn.textContent = "Проверить"; }

        var box = document.getElementById("diag-tcp16-result");
        var list = document.getElementById("diag-tcp16-list");
        var verdict = document.getElementById("diag-tcp16-verdict");
        if (!box || !list) return;

        list.innerHTML = "";

        (msg.items || []).forEach(function (r) {
            var cls = r.survived ? "ok" : (r.blocked ? "bad" : "warn");
            var text = r.survived
                ? "пережило " + Math.round(r.bytes / 1024) + " КБ"
                : (r.blocked ? "ОБРЫВ на " + Math.round(r.bytes / 1024) + " КБ" : (r.detail || "—"));

            var div = document.createElement("div");
            div.className = "diag-row";
            div.innerHTML =
                '<span class="badge ' + cls + '">' + (r.survived ? "OK" : "!") + '</span>' +
                '<span class="name">' + r.provider + '</span>' +
                '<span class="verdict">' + text + '</span>' +
                '<span class="detail">' + r.ip + ":" + r.port + '</span>';
            list.appendChild(div);
        });

        if (verdict) verdict.innerHTML = msg.verdict || "";

        box.style.display = "";
    }

    /// <summary>
    /// Результат сниффера: сколько пакетов, разобран ли TLS и что это значит.
    /// Здесь же ответ «драйвер вообще работает?», а не только список домены.
    /// </summary>
    function renderNetCap(msg) {
        var btn = document.getElementById("btn-diag-netcap");
        if (btn) { btn.disabled = false; btn.textContent = "Слушать 8 с"; }

        var box = document.getElementById("diag-netcap-result");
        if (!box) return;

        text("diag-netcap-summary", msg.summary || "");

        var verdict = document.getElementById("diag-netcap-verdict");
        if (verdict) {
            verdict.textContent = msg.verdict || "";
            verdict.className = "advice " + (msg.ok && msg.total > 0 ? "diag-ok" : "diag-bad");
        }

        var snis = document.getElementById("diag-netcap-snis");
        if (snis) {
            var list = msg.snis || [];
            snis.textContent = list.length > 0 ? "SNI: " + list.join(", ") : "";
            snis.style.display = list.length > 0 ? "" : "none";
        }

        box.style.display = "";
    }

    /// <summary>
    /// Отладочный прогон: что winws сделал с нашими соединениями.
    /// Показываем его слова как есть — это единственный источник правды,
    /// когда «движок запущен, а не работает».
    /// </summary>
    function renderExplain(msg) {
        var btn = document.getElementById("btn-diag-explain");
        if (btn) { btn.disabled = false; btn.textContent = "Объяснить выбранную"; }

        var box = document.getElementById("diag-explain-result");
        if (!box) return;

        var summary = document.getElementById("diag-explain-summary");
        if (summary) {
            if (!msg.ok) {
                summary.textContent = "не получилось: " + (msg.error || "?");
                summary.className = "row-hint diag-bad";
            } else {
                var probes = (msg.probes || []).join(" · ");
                summary.textContent = msg.name + ": " + msg.okCount + "/" + msg.total +
                    (probes ? " · " + probes : "") +
                    (msg.file ? " · файл: " + msg.file : "");
                summary.className = "row-hint " + (msg.okCount > 0 ? "diag-ok" : "diag-warn");
            }
        }

        var log = document.getElementById("diag-explain-log");
        if (log) {
            var lines = msg.engine || [];
            log.textContent = lines.length > 0
                ? lines.join("\n")
                : "winws не сказал ни слова про пакеты — значит правила не применились " +
                  "(не совпал фильтр) либо он не считает это ошибкой";
        }

        var stages = document.getElementById("diag-explain-stages");
        if (stages) {
            stages.innerHTML = "";

            // «до» — чтобы видеть вклад обхода, а не гадать
            var before = msg.stagesBefore || [];
            if (before.length > 0) {
                var head = document.createElement("div");
                head.className = "row-hint";
                head.textContent = "без обхода: " + before.map(function (b) {
                    return b.name + " — " + b.verdict;
                }).join(" · ");
                stages.appendChild(head);
            }

            (msg.stages || []).forEach(function (s) {
                var div = document.createElement("div");
                div.className = "diag-row";

                var cls = s.tlsOk ? "ok" : (s.tcpOk ? "bad" : "warn");

                div.innerHTML =
                    '<span class="badge ' + cls + '">' + (s.tlsOk ? "OK" : "!") + '</span>' +
                    '<span class="name">' + s.name + '</span>' +
                    '<span class="verdict ' + (s.tlsOk ? "diag-ok" : "diag-bad") + '">' + s.verdict + '</span>' +
                    '<span class="detail">DNS: ' + (s.dns || "?") +
                        ' · TCP: ' + (s.tcp || "?") + ' · TLS: ' + (s.tls || "?") +
                        (s.note ? '<br>! ' + s.note : "") + '</span>';

                stages.appendChild(div);
            });
        }

        box.style.display = "";
    }

    function renderDeepResult(msg) {
        var box = document.getElementById("diag-deep-result");
        var list = document.getElementById("diag-deep-list");
        var advice = document.getElementById("diag-deep-advice");
        var btn = document.getElementById("btn-diag-deep");
        if (btn) { btn.disabled = false; btn.textContent = "Определить"; }
        if (!box || !list) return;

        var items = msg.items || [];
        list.innerHTML = "";
        advice.innerHTML = "";

        items.forEach(function (t) {
            var cls = t.ok ? "ok" : (t.kind === "TIMEOUT" ? "warn" : "bad");
            var div = document.createElement("div");
            div.className = "diag-row";
            div.innerHTML =
                '<span class="badge ' + cls + '">' + (t.ok ? "OK" : t.kind) + '</span>' +
                '<span class="name">' + t.name + '</span>' +
                '<span class="verdict">' + t.russian + '</span>' +
                '<span class="detail">' + (t.detail || "") + '</span>';
            list.appendChild(div);
        });

        (msg.advice || []).forEach(function (a) {
            var div = document.createElement("div");
            div.className = "advice";
            div.innerHTML = "<b>" + a.kind + "</b> — " + a.russian +
                '<div class="hint">' + a.suggest.join(" · ") + "</div>";
            advice.appendChild(div);
        });

        box.style.display = "";
    }

    /// <summary>
    /// Прогресс подбора стратегий: полоса, «N из M», прошедшее время и мини-лог.
    /// Раньше здесь висела одна строка текста, и отличить «работает» от «повисло»
    /// было нельзя — а подбор идёт минутами.
    /// </summary>
    function renderTestProgress(msg) {
        var box = document.getElementById("diag-test-progress");
        if (box) box.style.display = "";

        var status = document.getElementById("diag-test-status");
        if (status) {
            var parts = [];
            if (msg.index && msg.total) parts.push(msg.index + " / " + msg.total);
            if (msg.line) parts.push(msg.line);
            if (typeof msg.elapsedSec === "number" && msg.elapsedSec > 0) {
                parts.push("(" + fmtUptime(msg.elapsedSec) + ")");
            }
            status.textContent = parts.join(" · ");
        }

        var fill = document.getElementById("diag-test-fill");
        if (fill && msg.index && msg.total) {
            fill.style.width = Math.min(100, Math.round(msg.index * 100 / msg.total)) + "%";
        } else if (fill && msg.done) {
            fill.style.width = "100%";
        }

        // мини-лог: держим последние строки, чтобы видеть движение
        var log = document.getElementById("diag-test-log");
        if (log && msg.line) {
            var line = document.createElement("div");
            line.textContent = msg.line;
            log.appendChild(line);

            while (log.childNodes.length > 8) log.removeChild(log.firstChild);
            log.scrollTop = log.scrollHeight;
        }
    }

    function renderTestResult(msg) {
        var btn = document.getElementById("btn-diag-test");
        diagPickerBusy = false;
        if (btn) { btn.textContent = t("Подобрать"); updateDiagTestButton(); }

        document.getElementById("diag-test-progress").style.display = "none";
        var box = document.getElementById("diag-test-result");
        var body = document.getElementById("diag-test-body");
        if (!box || !body) return;

        var items = msg.items || [];
        body.innerHTML = "";
        lastBestStrategy = null;

        items.forEach(function (s, index) {
            var tr = document.createElement("tr");
            if (index === 0 && s.okCount > 0) { tr.className = "best"; lastBestStrategy = s.id; }

            var mark = s.okCount === s.total ? "🟢" : (s.okCount > 0 ? "🟡" : "🔴");
            var failed = (s.failed && s.failed.length > 0)
                ? '<div class="detail">не прошло: ' + escapeHtml(s.failed.join(", ")) + "</div>" : "";
            var breakdown = s.breakdown
                ? '<div class="detail">' + escapeHtml(s.breakdown) + "</div>" : "";

            // почему не пробило: таймаут, DNS, TLS, сброс.
            // «0/4» без причины заставляет перебирать стратегии бесконечно.
            var reasons = (s.reasons && s.okCount === 0)
                ? '<div class="detail">почему: ' + escapeHtml(s.reasons) + "</div>" : "";

            // Подтверждение победителя: «проверена ещё раз 2 из 3».
            //
            // Показываем только когда подтверждали (confirmRequired > 0) и только
            // для того, кто прошёл всё: у остальных повторять нечего.
            // Без этой строки «🟢 6/6 счёт 98» ничего не говорит о том, что
            // стратегию проверили повторно, — а именно это отличает «пробило
            // один раз» от «держится».
            var confirm = "";
            if (s.confirmRequired > 0) {
                var ok = s.confirmRounds >= s.confirmRequired;
                var cls = ok ? "diag-ok" : "diag-warn";
                var total = s.confirmTotal || s.confirmRequired;

                confirm = '<div class="detail ' + cls + '">' +
                    (ok ? "проверена повторно: " : "повторная проверка не прошла: ") +
                    s.confirmRounds + " из " + total + " заходов" +
                    (ok ? "" : " (нужно " + s.confirmRequired + ") — в работе может подвести") +
                    "</div>";
            }

            var scoreCls = s.score >= 80 ? "diag-ok" : (s.score >= 50 ? "diag-warn" : "diag-bad");

            tr.innerHTML =
                "<td>" + mark + "</td>" +
                "<td>" + escapeHtml(s.name) + failed + reasons + breakdown + confirm + "</td>" +
                "<td>" + s.okCount + "/" + s.total + "</td>" +
                "<td>" + (s.okCount > 0 ? s.avgMs + " ms" : "—") + "</td>" +
                "<td class=\"" + scoreCls + "\"><b>" + (s.score || 0) + "</b></td>";
            body.appendChild(tr);
        });

        var summaryEl = document.getElementById("diag-test-summary");
        if (summaryEl) {
            summaryEl.textContent = msg.summary || "";
            summaryEl.className = "row-hint " + (msg.cancelled ? "diag-warn" : "");
        }

        var apply = document.getElementById("btn-diag-apply");
        if (apply) {
            apply.style.display = lastBestStrategy ? "" : "none";
            apply.disabled = false;
            apply.textContent = "Применить лучшую";
        }

        box.style.display = "";
    }

    function initLists() {
        bindList("general");
        bindList("exclude");
        bindListFile("general");
        bindListFile("exclude");
        bindAnyList();

        bindAction("btn-update-ipset", "lists.updateIpset", "Обновляю…",
            "Список IP-подсетей будет скачан заново и заменён. Ваши домены не пострадают. Продолжить?");

        bindAction("btn-update-exclude", "lists.updateExclude", "Дополняю…",
            "Список исключений будет дополнен из интернета. Ваши строки останутся, " +
            "но новые домены добавятся. Продолжить?");

        bindAction("btn-update-ipset-exclude", "lists.updateIpsetExclude", "Восстанавливаю…",
            "Список локальных сетей будет ПЕРЕЗАПИСАН стандартным набором (10/8, 192.168/16 и т.д.). " +
            "Ваши правки в этом файле пропадут. Продолжить?");

        bindAction("btn-fakes-scan", "fakes.scan", "Сканирую…");

        var genButton = document.getElementById("btn-fake-generate");
        if (genButton) genButton.addEventListener("click", function () {
            var sni = document.getElementById("fake-sni");
            var type = document.getElementById("fake-type");
            var box = document.getElementById("fake-result");

            if (!sni || sni.value.trim().length === 0) {
                if (box) {
                    box.textContent = "Введите домен, например example.com";
                    box.className = "row-hint diag-bad";
                    box.style.display = "";
                }
                if (sni) sni.focus();
                return;
            }

            genButton.disabled = true;
            genButton.textContent = "Собираю…";
            if (box) box.style.display = "none";

            send("fakes.generate", { sni: sni.value, type: type ? type.value : "tls" });
        });

        var captureButton = document.getElementById("btn-fake-capture");
        if (captureButton) captureButton.addEventListener("click", function () {
            var sni = document.getElementById("fake-sni");
            var type = document.getElementById("fake-type");
            var box = document.getElementById("fake-result");

            if (!sni || sni.value.trim().length === 0) {
                if (box) {
                    box.textContent = "Введите домен, например example.com";
                    box.className = "row-hint diag-bad";
                    box.style.display = "";
                }
                if (sni) sni.focus();
                return;
            }

            captureButton.disabled = true;
            captureButton.textContent = "Снимаю…";
            if (box) box.style.display = "none";

            send("fakes.capture", { sni: sni.value, type: type ? type.value : "tls" });
        });

        var checkButton = document.getElementById("btn-fake-check");
        if (checkButton) checkButton.addEventListener("click", function () {
            var target = document.getElementById("fake-check-target");
            var type = document.getElementById("fake-check-type");
            var status = document.getElementById("fake-check-status");

            if (!target || target.value.trim().length === 0) {
                if (status) {
                    status.textContent = "Укажите домен или имя .bin из библиотеки";
                    status.className = "row-hint diag-bad";
                    status.style.display = "";
                }
                if (target) target.focus();
                return;
            }

            checkButton.disabled = true;
            checkButton.textContent = "Проверяю…";

            var cancelBtn = document.getElementById("btn-fake-check-cancel");
            if (cancelBtn) {
                cancelBtn.style.display = "";
                cancelBtn.disabled = false;
                cancelBtn.textContent = "Остановить";
            }

            var result = document.getElementById("fake-check-result");
            if (result) result.style.display = "none";

            if (status) {
                status.textContent = "запускаю проверку…";
                status.className = "row-hint";
                status.style.display = "";
            }

            send("fakes.check", {
                target: target.value.trim(),
                type: type ? type.value : "auto"
            });
        });

        var checkCancel = document.getElementById("btn-fake-check-cancel");
        if (checkCancel) checkCancel.addEventListener("click", function () {
            checkCancel.disabled = true;
            checkCancel.textContent = "Останавливаю…";
            send("fakes.check.cancel");
        });

        var search = document.getElementById("fakes-search");
        if (search) {
            var timer = null;
            search.addEventListener("input", function () {
                if (timer) clearTimeout(timer);
                // дебаунс: библиотека на 1671 файл не должна искаться на каждую букву
                timer = setTimeout(function () {
                    send("fakes.search", { query: search.value });
                }, 250);
            });
        }

        bindEngineDownload();
    }

    /// <summary>
    /// Скачивание движка по кнопке. Для нового человека это первое действие
    /// в приложении, поэтому статус пишется прямо рядом с кнопкой, а не в логи.
    ///
    /// Обработчик навешен на документ, а не на саму кнопку: notice с кнопкой
    /// может быть перерисован (например, при отсутствии моста), и прямой
    /// addEventListener тихо терялся бы вместе со старым элементом.
    /// </summary>
    function bindEngineDownload() {
        if (engineDownloadBound) return;
        engineDownloadBound = true;

        document.addEventListener("click", function (event) {
            var target = event.target;
            if (!target || typeof target.closest !== "function") return;

            // кнопка перезапуска с правами (делегирование — блок перерисовывается)
            if (target.closest("#btn-restart-admin")) {
                var adminButton = target.closest("#btn-restart-admin");
                adminButton.disabled = true;
                adminButton.textContent = t("Перезапускаюсь…");
                send("app.restartElevated");
                return;
            }

            if (!target.closest("#btn-engine-download")) return;

            if (activeUpdate) return;

            var status = document.getElementById("engine-download-status");
            if (status) { status.textContent = ""; status.className = "row-hint"; }

            startUpdate("engine", "download", "engine.download", "engine-download");
        });
    }

    function renderEngineProgress(msg) {
        if (!currentUpdate(msg) || activeUpdate.mode !== "download") return;
        if (msg.done) finishUpdate();
        else armUpdateTimeout();
        var status = document.getElementById("engine-download-status");
        if (!status) return;

        status.textContent = msg.line || "";

        if (msg.done) {
            status.className = "row-hint " + (msg.ok ? "diag-ok" : "diag-bad");
            if (!msg.ok) status.textContent = t("Не удалось:") + " " + (msg.error || "?");
        }
    }

    function renderFakeGenerated(msg) {
        var button = document.getElementById("btn-fake-generate");
        if (button) { button.disabled = false; button.textContent = "Собрать"; }

        var captureButton = document.getElementById("btn-fake-capture");
        if (captureButton) { captureButton.disabled = false; captureButton.textContent = "Снять с сайта"; }

        var box = document.getElementById("fake-result");
        if (!box) return;

        box.style.display = "";

        if (!msg.ok) {
            box.className = "row-hint diag-bad";
            box.textContent = "Не получилось: " + (msg.error || msg.reason || "неизвестная ошибка");
            return;
        }

        var parts = ["Готово: " + msg.file,
            (msg.type === "quic" ? "QUIC Initial" : "TLS ClientHello") + ", " + msg.size + " Б"];

        if (msg.sni) parts.push("SNI " + msg.sni);

        if (msg.source) parts.push(msg.source);
        else if (msg.keyShare) parts.push("ключ " + msg.keyShare);

        if (msg.folder) parts.push("сохранено: " + msg.folder);

        box.className = "row-hint diag-ok";
        box.textContent = parts.join(" · ");

        if (msg.detail) {
            box.textContent += " · " + msg.detail;
        }

        // список фейков устарел — обновим, чтобы новый файл был виден
        send("fakes.scan");
    }

    /// Список QUIC-фейков для ручного выбора в карточке своего движка.
    /// Строится из того же ответа библиотеки, без отдельного запроса.
    function populateQuicFakes(items, forced) {
        var select = document.getElementById("own-quic-fake");
        if (!select) return;

        var current = forced !== undefined && forced !== null && forced !== ""
            ? forced
            : (select.value || state.ownQuicFake || "");
        var quic = (items || []).filter(function (p) {
            return p.valid && (p.kindCode === "QuicInitial" || p.kind === "QUIC");
        });

        select.innerHTML = "";
        var base = document.createElement("option");
        base.value = "";
        base.textContent = "— ротация из библиотеки —";
        select.appendChild(base);

        quic.forEach(function (p) {
            var opt = document.createElement("option");
            opt.value = p.file;
            opt.textContent = p.file + (p.sni ? " · " + p.sni : "") + (p.source === "user" ? " · свой" : "");
            select.appendChild(opt);
        });

        if (current && !hasOption(select, current)) {
            var extra = document.createElement("option");
            extra.value = current;
            extra.textContent = current + " · выбран";
            select.appendChild(extra);
        }

        select.value = hasOption(select, current) ? current : "";
    }

    function renderFakeCheck(msg) {
        var button = document.getElementById("btn-fake-check");
        var cancelBtn = document.getElementById("btn-fake-check-cancel");
        var status = document.getElementById("fake-check-status");
        var box = document.getElementById("fake-check-result");
        var body = document.getElementById("fake-check-body");

        if (msg.running) {
            if (button) { button.disabled = true; button.textContent = "Проверяю…"; }
            if (cancelBtn) { cancelBtn.style.display = ""; cancelBtn.disabled = false; cancelBtn.textContent = "Остановить"; }
            if (status) {
                status.style.display = "";
                status.className = "row-hint";
                status.textContent = msg.line || "проверка идёт…";
            }
            return;
        }

        if (button) { button.disabled = false; button.textContent = "Проверить"; }
        if (cancelBtn) { cancelBtn.style.display = "none"; }

        if (!status || !box || !body) return;

        status.style.display = "";

        if (msg.error) {
            status.textContent = msg.error;
            status.className = "row-hint " + (msg.cancelled ? "diag-warn" : "diag-bad");
            box.style.display = "none";
            return;
        }

        status.textContent = msg.summary || "";
        status.className = "row-hint diag-ok";

        body.innerHTML = "";

        (msg.items || []).forEach(function (item) {
            var tr = document.createElement("tr");
            var mark = item.verdict === "пробит" ? "🟢" :
                (item.verdict === "не пробит" ? "🔴" : (item.verdict === "сломался" ? "🟠" : "⚪"));
            var verdictCls = item.verdict === "пробит" ? "diag-ok" :
                (item.verdict === "не пробит" || item.verdict === "сломался" ? "diag-bad" : "");
            var before = item.beforeOk ? "открыт" : ("нет" + (item.beforeError ? ": " + item.beforeError : ""));
            var after = item.afterOk ? "открыт" : ("нет" + (item.afterError ? ": " + item.afterError : ""));

            tr.innerHTML =
                "<td>" + mark + "</td>" +
                "<td>" + escapeHtml(item.name) + '<div class="detail">' + escapeHtml(item.url || "") + "</div></td>" +
                "<td>" + escapeHtml(before) + "</td>" +
                "<td>" + escapeHtml(after) + "</td>" +
                "<td class=\"" + verdictCls + "\"><b>" + escapeHtml(item.verdict || "") + "</b></td>";

            body.appendChild(tr);
        });

        var summaryEl = document.getElementById("fake-check-summary");
        if (summaryEl) {
            summaryEl.textContent = (msg.summary || "") +
                (msg.fake ? " · фейк: " + msg.fake : "") +
                (msg.source ? " · источник: " + msg.source : "");
            summaryEl.className = "row-hint";
        }

        box.style.display = "";
    }

    function renderFakes(msg) {
        var summary = document.getElementById("fakes-summary");
        var list = document.getElementById("fakes-list");
        if (!summary || !list) return;

        var items = msg.items || [];
        var total = msg.total || items.length;
        var shown = msg.shown || items.length;

        var text = "файлов: " + total + ", валидных: " + (msg.valid || 0);
        if (shown < total) text += " · показано " + shown;
        if (msg.query) text += " · поиск: «" + msg.query + "»";
        summary.textContent = text;

        // Ручной выбор QUIC-фейка наполняется отдельным полным списком
        // (fakes.quic), а не результатами поиска: поиск сузил бы выбор до одного.

        list.innerHTML = "";

        if (items.length === 0) {
            var empty = document.createElement("div");
            empty.className = "diag-row";
            empty.textContent = msg.query ? "ничего не найдено" : "фейков нет";
            list.appendChild(empty);
            list.style.display = "";
            return;
        }

        items.forEach(function (p) {
            var div = document.createElement("div");
            div.className = "diag-row";
            var badge = p.valid ? "ok" : "bad";
            div.innerHTML =
                '<span class="badge ' + badge + '">' + escapeHtml(p.valid ? p.kind : "✕") + '</span>' +
                '<span class="name">' + escapeHtml(p.file) + '</span>' +
                '<span class="verdict">' + escapeHtml(p.valid ? (p.sni || "—") : p.reason) + '</span>' +
                '<span class="detail">' + p.size + " б</span>";
            list.appendChild(div);
        });

        list.style.display = "";
    }

    function bindAnyList() {
        var sel = document.getElementById("list-any-select");
        var input = document.getElementById("list-any-input");
        if (!sel || !input) return;

        sel.addEventListener("change", function () {
            if (sel.value) send("lists.get", { kind: sel.value });
        });

        var save = document.getElementById("btn-list-any-save");
        if (save) save.addEventListener("click", function () {
            if (!sel.value) return;
            save.disabled = true;
            send("lists.save", { kind: sel.value, text: input.value });
            setTimeout(function () { save.disabled = false; }, 500);
        });

        var reload = document.getElementById("btn-list-any-reload");
        if (reload) reload.addEventListener("click", function () {
            if (sel.value) send("lists.get", { kind: sel.value });
        });

        var check = document.getElementById("btn-list-any-check");
        if (check) check.addEventListener("click", function () {
            send("lists.stats", { kind: sel.value, text: input.value });
        });

        var dupes = document.getElementById("btn-list-any-dedupe");
        if (dupes) dupes.addEventListener("click", function () {
            send("lists.dedupe", { kind: sel.value, text: input.value });
        });

        var importBtn = document.getElementById("btn-list-any-import");
        var file = document.getElementById("file-list-any");
        if (importBtn && file) importBtn.addEventListener("click", function () { file.click(); });

        if (file) file.addEventListener("change", function () {
            var chosen = file.files && file.files[0];
            if (chosen) importIntoTextarea(chosen, input, "any");
            file.value = "";
        });

        input.addEventListener("dragover", function (e) { e.preventDefault(); input.classList.add("drop"); });
        input.addEventListener("dragleave", function () { input.classList.remove("drop"); });
        input.addEventListener("drop", function (e) {
            e.preventDefault();
            input.classList.remove("drop");
            if (!e.dataTransfer || !e.dataTransfer.files || !e.dataTransfer.files.length) return;
            importIntoTextarea(e.dataTransfer.files[0], input, "any");
        });

        var restore = document.getElementById("btn-lists-restore-bundled");
        if (restore) restore.addEventListener("click", function () {
            restore.disabled = true;
            restore.textContent = "Восстанавливаю…";
            send("lists.restoreBundled");
        });

        var checkUpd = document.getElementById("btn-lists-check-updates");
        if (checkUpd) checkUpd.addEventListener("click", function () {
            checkUpd.disabled = true;
            checkUpd.textContent = "Проверяю…";
            send("lists.checkUpdates");
        });

        // поиск по большому списку: на ipset в 33 000 строк без этого
        // не найти нужную подсеть глазами
        var find = document.getElementById("btn-list-any-find");
        if (find) find.addEventListener("click", function () { findInAnyList(); });

        var filter = document.getElementById("list-any-filter");
        if (filter) {
            filter.addEventListener("input", updateAnyListCount);
            filter.addEventListener("keydown", function (e) {
                if (e.key === "Enter") { e.preventDefault(); findInAnyList(); }
            });
        }

        if (input) input.addEventListener("input", updateAnyListCount);
    }

    /// Найти следующее совпадение и выделить его в поле.
    function findInAnyList() {
        var input = document.getElementById("list-any-input");
        var filter = document.getElementById("list-any-filter");
        if (!input || !filter) return;

        var query = filter.value.trim();
        if (!query) { input.focus(); return; }

        var text = input.value || "";
        var from = input.selectionEnd || 0;
        var index = text.toLowerCase().indexOf(query.toLowerCase(), from);

        // дошли до конца — начинаем сначала, чтобы «Найти» всегда находило
        if (index < 0) index = text.toLowerCase().indexOf(query.toLowerCase(), 0);
        if (index < 0) { updateAnyListCount(); return; }

        input.focus();
        input.setSelectionRange(index, index + query.length);

        // прокручиваем так, чтобы найденная строка оказалась в середине
        var before = text.substring(0, index);
        var line = before.split("\n").length - 1;
        var lineHeight = parseFloat(window.getComputedStyle(input).lineHeight) || 16;

        input.scrollTop = Math.max(0, line * lineHeight - input.clientHeight / 2);

        updateAnyListCount();
    }

    function renderListUpdates(msg) {
        var btn = document.getElementById("btn-lists-check-updates");
        if (btn) { btn.disabled = false; btn.textContent = "Проверить обновления"; }

        var hint = document.getElementById("lists-bundled-hint");
        if (hint && msg.summary) {
            hint.textContent = msg.summary;
            hint.className = "row-hint " + ((msg.outdated || 0) > 0 ? "diag-warn" : "diag-ok");
        }

        var box = document.getElementById("lists-updates-list");
        if (!box) return;

        box.innerHTML = "";

        (msg.items || []).forEach(function (u) {
            var div = document.createElement("div");
            div.className = "diag-row";

            var cls = !u.reachable ? "warn" : (u.changed ? "warn" : "ok");

            div.innerHTML =
                '<span class="badge ' + cls + '">' + (!u.reachable ? "—" : (u.changed ? "!" : "OK")) + '</span>' +
                '<span class="name">' + u.name + '</span>' +
                '<span class="verdict">' + (u.note || "") + '</span>' +
                '<span class="detail">' + u.file + '</span>';

            box.appendChild(div);
        });

        box.style.display = "";
    }

    function renderBundledLists(msg) {
        var btn = document.getElementById("btn-lists-restore-bundled");
        if (btn) { btn.disabled = false; btn.textContent = "Восстановить из поставки"; }

        var hint = document.getElementById("lists-bundled-hint");
        if (hint && msg.message) {
            hint.textContent = msg.message;
            hint.className = "row-hint " + ((msg.restored || 0) > 0 ? "diag-ok" : "");
        }
    }

    function renderListCatalog(msg) {
        var sel = document.getElementById("list-any-select");
        if (!sel) return;

        var current = sel.value;
        sel.innerHTML = "";

        (msg.items || []).forEach(function (k) {
            var opt = document.createElement("option");
            opt.value = k.id;
            opt.textContent = k.title + (k.lines ? " · " + k.lines + " стр." : " · пусто");
            opt.title = k.note || "";
            sel.appendChild(opt);
        });

        // hasOption: если прежнего id в новом каталоге нет, присваивание
        // молча поставит ПЕРВЫЙ пункт — та же грабля, что и в списке стратегий.
        if (current && hasOption(sel, current)) sel.value = current;
        else if (sel.options.length > 0) sel.value = sel.options[0].value;

        // в подписи — сколько вшито в поставку: человек должен знать, что
        // запас есть, ещё до того, как сеть отвалится
        var note = document.getElementById("list-any-note");
        if (note && msg.bundled) {
            note.textContent = "В поставке: " + msg.bundled +
                (msg.bundledReady ? "" : " (вшитых списков нет)");
        }

        if (sel.value) send("lists.get", { kind: sel.value });
    }

    function bindList(kind) {
        var input = document.getElementById("list-" + kind + "-input");
        var save = document.getElementById("btn-list-" + kind + "-save");
        var reload = document.getElementById("btn-list-" + kind + "-reload");
        if (!input || !save || !reload) return;

        save.addEventListener("click", function () {
            save.disabled = true;
            send("lists.save", { kind: kind, text: input.value });
            setTimeout(function () { save.disabled = false; }, 400);
        });

        reload.addEventListener("click", function () {
            send("lists.get", { kind: kind });
        });

        // дубли и мусор: считаем на сервере, потому что правила валидации
        // (домен, CIDR, `!` для исключений) уже написаны в C# — второй
        // экземпляр правил в JS разошёлся бы с ними на первой же правке
        var dupes = document.getElementById("btn-list-" + kind + "-dedupe");
        if (dupes) dupes.addEventListener("click", function () {
            send("lists.dedupe", { kind: kind, text: input.value });
        });

        var check = document.getElementById("btn-list-" + kind + "-check");
        if (check) check.addEventListener("click", function () {
            send("lists.stats", { kind: kind, text: input.value });
        });
    }

    /// <summary>
    /// Импорт доменов из файла: кнопка и перетаскивание прямо в поле.
    ///
    /// Файл читается в браузере, а не в приложении: не нужен ни диалог выбора
    /// файла на стороне C#, ни передача пути — только текст, который и так
    /// уходит в «Сохранить». Работает одинаково и на Android, где никакого
    /// диалога Windows нет.
    ///
    /// Содержимое ДОБАВЛЯЕТСЯ к текущему, а не заменяет его: случайно
    /// перетащить не тот файл и потерять свой список — слишком легко.
    /// </summary>
    function bindListFile(kind) {
        var input = document.getElementById("list-" + kind + "-input");
        var button = document.getElementById("btn-list-" + kind + "-import");
        var file = document.getElementById("file-list-" + kind);
        if (!input) return;

        if (button && file) button.addEventListener("click", function () { file.click(); });

        if (file) file.addEventListener("change", function () {
            var chosen = file.files && file.files[0];
            if (chosen) importIntoTextarea(chosen, input, kind);
            file.value = "";   // иначе повторный выбор того же файла не сработает
        });

        input.addEventListener("dragover", function (e) {
            e.preventDefault();
            input.classList.add("drop");
        });

        input.addEventListener("dragleave", function () { input.classList.remove("drop"); });

        input.addEventListener("drop", function (e) {
            e.preventDefault();
            input.classList.remove("drop");
            if (!e.dataTransfer || !e.dataTransfer.files || !e.dataTransfer.files.length) return;
            importIntoTextarea(e.dataTransfer.files[0], input, kind);
        });

        // вставка большого текста из буфера тоже должна работать без сюрпризов
        if (button) button.title = "Домены добавятся к уже введённым";
    }

    function importIntoTextarea(file, textarea, kind) {
        // защита от перетаскивания exe/архива: нам нужен только текст
        if (file.size > 4 * 1024 * 1024) {
            setListHint(kind, "файл слишком большой (" + Math.round(file.size / 1024) + " КБ)", true);
            return;
        }

        var reader = new FileReader();

        reader.onload = function () {
            var raw = String(reader.result || "");

            // BOM и CRLF: файлы из Блокнота приходят именно так
            if (raw.charCodeAt(0) === 0xFEFF) raw = raw.substring(1);
            var text = raw.replace(/\r\n/g, "\n").replace(/\r/g, "\n").trim();

            if (text.length === 0) {
                setListHint(kind, "файл пуст", true);
                return;
            }

            var existing = textarea.value.replace(/\s+$/, "");
            textarea.value = existing.length > 0 ? existing + "\n" + text : text;

            var lines = text.split("\n").length;
            setListHint(kind, "добавлено " + lines + " строк из " + file.name + " — не забудьте «Сохранить»", false);
        };

        reader.onerror = function () {
            setListHint(kind, "не удалось прочитать файл", true);
        };

        reader.readAsText(file, "UTF-8");
    }

    function setListHint(kind, message, bad) {
        var hint = document.getElementById("list-" + kind + "-hint");
        if (!hint) return;
        hint.textContent = message;
        hint.className = "row-hint " + (bad ? "diag-bad" : "diag-ok");
    }

    function bindAction(id, action, busyText, confirmText) {
        var el = document.getElementById(id);
        if (!el) return;
        el.addEventListener("click", function () {
            // Подтверждение там, где откат неочевиден: hosts, перезапись исключений,
            // новый секрет прокси. Спрашиваем о ПОСЛЕДСТВИИ, а не «вы уверены?».
            if (confirmText && !window.confirm(confirmText)) return;

            busyBtn(id, busyText);
            send(action);
        });
    }

    function renderLists(msg) {
        var kind = msg.kind;

        // Списки движка (основной, Google, ipset) показываются в общем
        // редакторе: отдельных полей для них нет, и раньше обработчик молча
        // выходил, оставляя пустое поле. Именно поэтому «не редачится».
        if (kind !== "general" && kind !== "exclude") {
            renderAnyList(msg);
            return;
        }

        var input = document.getElementById("list-" + kind + "-input");
        var hint = document.getElementById("list-" + kind + "-hint");
        if (!input) return;

        // не затираем то, что пользователь печатает прямо сейчас
        if (document.activeElement !== input) input.value = msg.text || "";

        if (hint) {
            var parts = [];
            parts.push("записей: " + (msg.count || 0));
            if (msg.excluded > 0) parts.push("исключений: " + msg.excluded);
            if (msg.invalid > 0) parts.push("некорректных: " + msg.invalid);
            hint.textContent = parts.join(" · ");
        }
    }

    // Общий редактор: текст, подпись с размерами и предупреждение о том,
    // что скачиваемый список перезапишется при обновлении.
    function renderAnyList(msg) {
        var input = document.getElementById("list-any-input");
        if (!input) return;

        if (document.activeElement !== input) input.value = msg.text || "";

        var meta = document.getElementById("list-any-meta");
        if (meta) {
            var parts = [];
            if (msg.file) parts.push(msg.file);
            parts.push("строк: " + (msg.lines || 0));
            if (msg.bytes) parts.push(Math.round(msg.bytes / 1024) + " КБ");
            parts.push(msg.user ? "личный список" : "скачиваемый — обновление перезапишет");

            meta.textContent = parts.join(" · ");
            meta.className = "row-hint mono " + (msg.user ? "" : "diag-warn");
        }

        var desc = document.getElementById("list-any-desc");
        if (desc) desc.textContent = msg.note || "";

        updateAnyListCount();
    }

    // Сколько строк в поле и сколько совпадений с поиском: на ipset с 33 000
    // строк иначе непонятно, что ты вообще видишь.
    function updateAnyListCount() {
        var input = document.getElementById("list-any-input");
        var label = document.getElementById("list-any-count");
        if (!input || !label) return;

        var text = input.value || "";
        var lines = text.length === 0 ? 0 : text.split(/\r?\n/).length;

        var filter = document.getElementById("list-any-filter");
        var query = filter ? filter.value.trim().toLowerCase() : "";

        if (!query) {
            label.textContent = "строк в поле: " + lines;
            label.className = "row-hint mono";
            return;
        }

        var matches = 0;
        text.split(/\r?\n/).forEach(function (line) {
            if (line.toLowerCase().indexOf(query) >= 0) matches++;
        });

        label.textContent = "строк в поле: " + lines + " · совпадений: " + matches;
        label.className = "row-hint mono " + (matches > 0 ? "diag-ok" : "diag-warn");
    }

    function renderListStatus(msg) {
        var el = document.getElementById("list-update-status");
        if (!el) return;
        el.textContent = msg.message || "";
        el.className = "row-hint " + (msg.ok ? "diag-ok" : "diag-bad");
    }

    function setHostsDirty(dirty) {
        var note = document.getElementById("hosts-raw-dirty");
        if (note) note.style.display = dirty ? "" : "none";

        var save = document.getElementById("btn-hosts-raw-save");
        if (save) save.classList.toggle("pulse", !!dirty);
    }

    function initHosts() {
        var gotoHosts = document.getElementById("btn-goto-hosts");
        if (gotoHosts) gotoHosts.addEventListener("click", function () { showScreen("fixes"); });
        var apply = document.getElementById("btn-hosts-apply");
        if (apply) apply.addEventListener("click", function () {
            // hosts — системный файл. Предупреждаем о пути и о том, что свои записи целы.
            if (!window.confirm(
                "Будет изменён системный файл hosts " +
                "(C:\\Windows\\System32\\drivers\\etc\\hosts).\n\n" +
                "Ваши записи сохранятся, блок AutoZapret добавится отдельной секцией.")) return;

            var verify = document.getElementById("hosts-verify");
            busyBtn("btn-hosts-apply", "Собираю…");
            send("hosts.apply", { verify: verify ? verify.checked : false });
        });

        var check = document.getElementById("btn-hosts-check");
        if (check) check.addEventListener("click", function () {
            busyBtn("btn-hosts-check", "Проверяю…");
            send("hosts.check");
        });

        var restore = document.getElementById("btn-hosts-restore");
        if (restore) restore.addEventListener("click", function () {
            if (!window.confirm(
                "hosts вернётся из резервной копии, сделанной при первом изменении.\n\n" +
                "Записи, добавленные после этого момента, исчезнут.")) return;

            busyBtn("btn-hosts-restore", "Восстанавливаю…");
            send("hosts.restore");
        });

        // мягкая чистка: убрать только наш блок, не трогая чужие записи
        var clean = document.getElementById("btn-hosts-clean");
        if (clean) clean.addEventListener("click", function () {
            busyBtn("btn-hosts-clean", "Чищу…");
            send("hosts.clean");
        });

        // полный сброс: остаётся только localhost
        var reset = document.getElementById("btn-hosts-reset");
        if (reset) reset.addEventListener("click", function () {
            // Здесь то самое окно с отсчётом: действие необратимо кнопкой
            // «назад», а window.confirm такой возможности не даёт вовсе.
            dangerConfirm({
                title: t("Пересоздать hosts?"),
                text: t("Останется только 127.0.0.1 localhost. Все остальные записи пропадут."),
                hint: t("Резервная копия сохранится: вернуть прежнее можно кнопкой «Восстановить»"),
                wait: 5,
                extra: t("Ну ладно, я предупредил. Резервная копия есть, но проверьте её до перезагрузки — после неё вернуть будет нечего, если она не создалась."),
                onConfirm: function () {
                    busyBtn("btn-hosts-reset", "Пересоздаю…");
                    send("hosts.reset");
                }
            });
        });

        // ---- редактор hosts
        var rawReload = document.getElementById("btn-hosts-raw-reload");
        if (rawReload) rawReload.addEventListener("click", function () { send("hosts.raw.get"); });

        var rawInput = document.getElementById("hosts-raw-input");
        if (rawInput) rawInput.addEventListener("input", function () { setHostsDirty(true); });

        var rawCheck = document.getElementById("btn-hosts-raw-check");
        if (rawCheck) rawCheck.addEventListener("click", function () {
            checkHostsText(document.getElementById("hosts-raw-input").value);
        });

        var rawDedupe = document.getElementById("btn-hosts-raw-dedupe");
        if (rawDedupe) rawDedupe.addEventListener("click", function () {
            send("hosts.dedupe", { text: document.getElementById("hosts-raw-input").value });
        });

        var rawSave = document.getElementById("btn-hosts-raw-save");
        if (rawSave) rawSave.addEventListener("click", function () {
            var text = document.getElementById("hosts-raw-input").value;

            if (!window.confirm(
                "Записать этот текст в системный файл hosts?\n\n" +
                "Резервная копия уже создана (или создастся сейчас).")) return;

            busyBtn("btn-hosts-raw-save", "Сохраняю…");
            send("hosts.raw.save", { text: text });
        });

        var fixApply = document.getElementById("btn-hosts-fixes-apply");
        if (fixApply) fixApply.addEventListener("click", function () {
            var chosen = [];

            document.querySelectorAll("#hosts-fixes-list input[data-fix-id]").forEach(function (box) {
                if (box.checked) chosen.push(box.getAttribute("data-fix-id"));
            });

            if (chosen.length === 0) {
                var status = document.getElementById("hosts-fixes-status");
                if (status) {
                    status.textContent = "Отметьте галочками, что добавить";
                    status.className = "row-hint diag-warn";
                }
                return;
            }

            // Блокировки (0.0.0.0) могут сломать приложение: предупреждаем ДО
            // применения, а не после.
            //
            // Текст НЕ говорит «реклама и трекеры»: под 0.0.0.0 попадают и
            // другие наборы — например, ловушки кэшей YouTube. Человек,
            // которому предложили «заблокировать рекламу» при попытке ускорить
            // видео, решит, что нажал не туда, и отменит.
            var risky = [];
            chosen.forEach(function (id) {
                var box = document.querySelector('#hosts-fixes-list input[data-fix-id="' + id + '"]');
                if (box && box.getAttribute("data-careful") === "1") risky.push(box.getAttribute("data-fix-name"));
            });

            if (risky.length > 0 && !window.confirm(
                "В выбранном есть блокировки (0.0.0.0):\n" +
                risky.join(", ") + "\n\n" +
                "Такие записи отправляют имена в никуда. Иногда это именно то, что\n" +
                "нужно (реклама, серверы-ловушки), но бывает, что реклама и аналитика —\n" +
                "часть логики входа, и приложение перестаёт пускать.\n\n" +
                "Применяем в редактор — вы увидите все записи и сможете убрать лишнее\n" +
                "до сохранения. Продолжить?")) return;

            busyBtn("btn-hosts-fixes-apply", "Применяю…");

            send("hosts.fixes.applyMany", {
                ids: chosen,
                text: document.getElementById("hosts-raw-input").value
            });
        });

        // Обновить известные наборы из сети. Скачанное ложится в кэш и дальше
        // применяется без сети — hosts нужен именно тогда, когда сети нет.
        var fixUpdate = document.getElementById("btn-hosts-fixes-update");
        if (fixUpdate) fixUpdate.addEventListener("click", function () {
            busyBtn("btn-hosts-fixes-update", "Обновляю…", 60000);

            var status = document.getElementById("hosts-fixes-status");
            if (status) {
                status.textContent = "Скачиваю наборы…";
                status.className = "row-hint";
            }

            send("hosts.fixes.update");
        });

        var selectAll = document.getElementById("btn-hosts-fixes-all");        if (selectAll) selectAll.addEventListener("click", function () {
            document.querySelectorAll("#hosts-fixes-list input[data-fix-id]").forEach(function (b) { b.checked = true; });
            updateFixesSelected();
        });

        var selectNone = document.getElementById("btn-hosts-fixes-none");
        if (selectNone) selectNone.addEventListener("click", function () {
            document.querySelectorAll("#hosts-fixes-list input[data-fix-id]").forEach(function (b) { b.checked = false; });
            updateFixesSelected();
        });

        // ---- свой набор hosts
        var fixSave = document.getElementById("btn-hosts-fix-save");
        if (fixSave) fixSave.addEventListener("click", function () {
            var name = document.getElementById("hosts-fix-name");
            var lines = document.getElementById("hosts-fix-lines");

            var text = name ? name.value.trim() : "";
            var body = lines ? lines.value : "";

            if (!text) { fixStatus("Нужно название набора", "diag-bad"); return; }
            if (!body.trim()) { fixStatus("Вставьте строки hosts: «адрес имя»", "diag-bad"); return; }

            fixSave.disabled = true;
            fixStatus("Сохраняю…", "");

            send("hosts.fix.save", { name: text, lines: body });
        });

        var fixClear = document.getElementById("btn-hosts-fix-clear");
        if (fixClear) fixClear.addEventListener("click", function () {
            var name = document.getElementById("hosts-fix-name");
            var lines = document.getElementById("hosts-fix-lines");

            if (name) name.value = "";
            if (lines) lines.value = "";

            fixStatus("", "");
        });
    }

    /// Счётчик выбранного: видно, сколько применять, не открывая список глазами.
    function updateFixesSelected() {
        var label = document.getElementById("hosts-fixes-selected");
        if (!label) return;

        var boxes = document.querySelectorAll("#hosts-fixes-list input[data-fix-id]");
        var chosen = 0;

        boxes.forEach(function (b) { if (b.checked) chosen++; });

        label.textContent = boxes.length === 0
            ? ""
            : "выбрано " + chosen + " из " + boxes.length;

        label.className = "row-hint mono " + (chosen > 0 ? "diag-ok" : "");
    }

    // локальная проверка: дубли и конфликты считаем по тому, что в поле,
    // не дожидаясь ответа ядра — так видно результат прямо при правке
    function checkHostsText(text) {
        var rows = 0, hosts = 0;
        var byHost = {};

        String(text || "").split(/\r?\n/).forEach(function (line) {
            var t = line.trim();
            if (!t || t.charAt(0) === "#") return;

            var hash = t.indexOf("#");
            if (hash > 0) t = t.substring(0, hash).trim();

            var parts = t.split(/[\s\t]+/);
            if (parts.length < 2) return;

            rows++;

            for (var i = 1; i < parts.length; i++) {
                var h = parts[i].toLowerCase();
                if (!h || h === "localhost") continue;

                if (!byHost[h]) { byHost[h] = []; hosts++; }
                if (byHost[h].indexOf(parts[0]) < 0) byHost[h].push(parts[0]);
            }
        });

        var conflicts = [];
        Object.keys(byHost).forEach(function (h) {
            if (byHost[h].length > 1) conflicts.push(h + " → " + byHost[h].join(", "));
        });

        var summary = document.getElementById("hosts-raw-summary");
        if (summary) {
            summary.textContent = "записей " + rows + ", имён " + hosts +
                (conflicts.length ? ", имён с несколькими адресами " + conflicts.length : "");
            summary.className = "row-hint " + (conflicts.length ? "diag-warn" : "diag-ok");
        }

        var box = document.getElementById("hosts-raw-problems");
        if (!box) return;

        box.innerHTML = "";

        conflicts.slice(0, 10).forEach(function (c) {
            var div = document.createElement("div");
            div.className = "diag-row";
            div.innerHTML = '<span class="badge warn">!</span>' +
                '<span class="name mono">' + c + '</span>' +
                '<span class="verdict">одно имя, разные адреса</span>';
            box.appendChild(div);
        });

        box.style.display = conflicts.length ? "" : "none";
    }

    // ---- редактор hosts: полный текст и разбор от ядра
    function renderHostsRaw(msg) {
        idleBtn("btn-hosts-raw-save");
        idleBtn("btn-hosts-raw-reload");

        var status = document.getElementById("hosts-raw-status");

        if (!msg.ok) {
            if (status) {
                status.textContent = msg.error || "не удалось прочитать hosts";
                status.className = "row-hint diag-bad";
            }
            return;
        }

        var input = document.getElementById("hosts-raw-input");
        if (input && typeof msg.text === "string" && input.value.trim() !== msg.text.trim()) {
            input.value = msg.text;
        }

        checkHostsText(msg.text || "");
        setHostsDirty(false);

        if (status) {
            status.textContent = msg.summary || "";
            status.className = "row-hint";
        }

        send("hosts.fixes");
    }

    /// Отчёт об обновлении наборов: по строке на набор, удачные и неудачные.
    ///
    /// Отдельно от renderHostsFixes: там список галочек, а здесь результат
    /// операции. Смешивать нельзя — список перерисовывается из C# отдельным
    /// сообщением, и если писать отчёт в тот же контейнер, он исчезнет.
    function renderHostsUpdated(msg) {
        idleBtn("btn-hosts-fixes-update");

        var status = document.getElementById("hosts-fixes-status");
        if (!status) return;

        var items = msg.items || [];
        var ok = msg.ok || 0;
        var total = msg.total || items.length;

        if (total === 0) {
            status.textContent = "Известных наборов нет";
            status.className = "row-hint diag-warn";
            return;
        }

        var bad = [];
        items.forEach(function (r) {
            if (!r.ok) bad.push(r.name + ": " + (r.error || "ошибка"));
        });

        if (bad.length === 0) {
            status.textContent = "Обновлено наборов: " + ok + " из " + total;
            status.className = "row-hint diag-ok";
            return;
        }

        // Частичный успех — самый частый случай: GitHub доступен, зеркало нет.
        // Пишем и то, и другое, иначе «не обновилось» без причины.
        status.textContent = "Обновлено " + ok + " из " + total + " · не вышло: " + bad.join("; ");
        status.className = "row-hint " + (ok > 0 ? "diag-warn" : "diag-bad");
    }

    /** Строка состояния своего набора hosts. */
    function fixStatus(message, cls) {
        var el = document.getElementById("hosts-fix-status");

        if (!el) return;

        el.textContent = message || "";
        el.className = "row-hint" + (cls ? " " + cls : "");
    }

    function renderHostsFixSaved(msg) {
        var button = document.getElementById("btn-hosts-fix-save");
        if (button) button.disabled = false;

        if (!msg.ok) {
            fixStatus(msg.error || "не сохранил", "diag-bad");
            return;
        }

        var name = document.getElementById("hosts-fix-name");
        var lines = document.getElementById("hosts-fix-lines");

        if (name) name.value = "";
        if (lines) lines.value = "";

        fixStatus("Набор сохранён — он в списке выше, с пометкой «свой»", "diag-ok");
    }

    function renderHostsFixDeleted(msg) {
        if (!msg.ok) {
            fixStatus(msg.error || "не удалил", "diag-bad");
            return;
        }

        fixStatus("Набор удалён. Записи, уже добавленные в hosts, остались", "");
    }

    function renderHostsFixes(msg) {        var list = document.getElementById("hosts-fixes-list");
        if (!list) return;

        list.innerHTML = "";

        var items = msg.items || [];

        if (items.length === 0) {
            var empty = document.createElement("div");
            empty.className = "row-hint";
            empty.textContent = "фиксов нет";
            list.appendChild(empty);
            updateFixesSelected();
            return;
        }

        items.forEach(function (f) {
            // три вида: статичный фикс, вшитый файл, скачиваемый список
            var kind = f.remote ? "remote" : (f.bundled ? "bundled" : "fix");

            // У скачиваемых в бейдже не «сеть», а состояние: скачан ли и когда.
            // Иначе список всегда выглядит одинаково, и человек нажимает
            // «применить», не зная, что именно применит.
            var badge = kind === "remote"
                ? (f.state || "сеть")
                : (kind === "bundled" ? (f.state || "поставка") : "фикс");

            // Своя запись помечена: иначе не понять, откуда набор и почему он
            // не вернётся обновлением поставки.
            var ownBadge = f.custom ? '<span class="badge">свой</span>' : "";

            // Сколько записей даст набор — до нажатия. «200 записей» отличается
            // от «0 записей» задолго до применения.
            var count = "";
            if (f.count > 0) count = '<span class="badge">' + f.count + " записей</span>";

            var row = document.createElement("label");
            row.className = "fix-row";

            row.innerHTML =
                '<input type="checkbox" data-fix-id="' + escapeHtml(f.id) + '"' +
                    ' data-careful="' + (f.careful ? "1" : "0") + '"' +
                    ' data-fix-name="' + escapeHtml(f.name || "") + '">' +
                '<span class="fix-body">' +
                    '<span class="fix-head">' +
                        '<span class="fix-name">' + escapeHtml(f.name) + '</span>' +
                        '<span class="badge">' + escapeHtml(badge) + '</span>' +
                        ownBadge +
                        count +
                        (f.careful ? '<span class="badge warn">блокировки</span>' : '') +
                    '</span>' +
                    (f.note ? '<span class="fix-note">' + escapeHtml(f.note) + '</span>' : '') +
                '</span>';

            // Свой набор можно удалить прямо здесь: он живёт отдельным файлом,
            // и без кнопки человек ищет его на диске.
            if (f.custom) {
                var del = document.createElement("button");
                del.className = "btn danger fix-del";
                del.type = "button";
                del.textContent = "×";
                del.title = "удалить свой набор";
                del.setAttribute("data-del-fix", f.id);

                del.addEventListener("click", function (e) {
                    e.preventDefault();
                    e.stopPropagation();

                    if (!window.confirm("Удалить свой набор «" + f.name + "»?\n\n" +
                        "Записи, уже добавленные в hosts, останутся — набор только " +
                        "перестанет предлагаться.")) return;

                    send("hosts.fix.delete", { id: f.id });
                });

                row.appendChild(del);
            }

            list.appendChild(row);
        });

        list.querySelectorAll("input[data-fix-id]").forEach(function (box) {
            box.addEventListener("change", updateFixesSelected);
        });

        updateFixesSelected();
    }

    /// Паки исправлений: домены в личный список обхода, правило — профилем
    /// к стратегии. Показываем, что именно проверено и чем пак может помешать:
    /// «нажал, стало хуже, а меня не предупредили» — это наша ошибка, не его.
    function renderFixPacks(msg) {
        var list = document.getElementById("fixes-packs-list");
        if (!list) return;

        list.innerHTML = "";

        var items = msg.items || [];

        if (items.length === 0) {
            var empty = document.createElement("div");
            empty.className = "row-hint";
            empty.textContent = "паков нет";
            list.appendChild(empty);
            updatePacksSelected();
            return;
        }

        items.forEach(function (p) {
            var kindBadge = p.isHostlist
                ? '<span class="badge">домены</span>'
                : '<span class="badge">правило</span>';

            var count = p.count > 0
                ? '<span class="badge">' + p.count +
                  (p.isHostlist ? " доменов" : " аргументов") + "</span>"
                : "";

            // Проверено — это не «доверьтесь», а что именно было измерено.
            // Без этой строки пак выглядит как реклама.
            var checked = p.checked
                ? '<span class="fix-note">проверено: ' + p.checked + "</span>"
                : "";

            var warn = p.warning
                ? '<span class="fix-note diag-warn">' + p.warning + "</span>"
                : "";

            var row = document.createElement("label");
            row.className = "fix-row";

            row.innerHTML =
                '<input type="checkbox" data-pack-id="' + p.id + '"' +
                    ' data-pack-name="' + String(p.name || "").replace(/"/g, "&quot;") + '">' +
                '<span class="fix-body">' +
                    '<span class="fix-head">' +
                        '<span class="fix-name">' + p.name + "</span>" +
                        kindBadge +
                        count +
                    "</span>" +
                    (p.note ? '<span class="fix-note">' + p.note + "</span>" : "") +
                    warn +
                    checked +
                "</span>";

            list.appendChild(row);
        });

        list.querySelectorAll("input[data-pack-id]").forEach(function (box) {
            box.addEventListener("change", updatePacksSelected);
        });

        updatePacksSelected();
    }

    function updatePacksSelected() {
        var label = document.getElementById("fixes-selected");
        if (!label) return;

        var boxes = document.querySelectorAll("#fixes-packs-list input[data-pack-id]");
        var chosen = 0;

        boxes.forEach(function (b) { if (b.checked) chosen++; });

        label.textContent = boxes.length === 0
            ? ""
            : "выбрано " + chosen + " из " + boxes.length;

        label.className = "row-hint mono " + (chosen > 0 ? "diag-ok" : "");
    }

    function initFixPacks() {
        var all = document.getElementById("btn-fixes-all");
        var none = document.getElementById("btn-fixes-none");
        var apply = document.getElementById("btn-fixes-apply");

        if (all) all.addEventListener("click", function () {
            document.querySelectorAll("#fixes-packs-list input[data-pack-id]").forEach(function (b) { b.checked = true; });
            updatePacksSelected();
        });

        if (none) none.addEventListener("click", function () {
            document.querySelectorAll("#fixes-packs-list input[data-pack-id]").forEach(function (b) { b.checked = false; });
            updatePacksSelected();
        });

        if (apply) apply.addEventListener("click", function () {
            var ids = [];
            var names = [];
            var warnings = [];

            document.querySelectorAll("#fixes-packs-list input[data-pack-id]").forEach(function (b) {
                if (!b.checked) return;
                ids.push(b.getAttribute("data-pack-id"));
                names.push(b.getAttribute("data-pack-name"));
            });

            if (ids.length === 0) {
                var st = document.getElementById("fixes-status");
                if (st) {
                    st.textContent = "Отметьте галочками, что применить";
                    st.className = "row-hint diag-warn";
                }
                return;
            }

            // Предупреждение показываем ДО применения, а не после: пак с
            // правилом для игры меняет то, чем человек пользуется сейчас.
            if (!window.confirm(
                "Применить: " + names.join(", ") + "?\n\n" +
                "Домены уйдут в личный список обхода (list-general-user.txt) — " +
                "его видно на экране «Списки».\n" +
                "Правило игры станет отдельной стратегией: её надо будет выбрать " +
                "на главной, само оно не включится.")) return;

            busyBtn("btn-fixes-apply", "Применяю…");
            send("fixes.apply", { ids: ids });
        });
    }

    function renderHosts(msg) {
        // Кнопки возвращаем по id, а не через переменную из другого замыкания:
        // раньше здесь стояла ссылка на `apply` из initHosts, которой в этой
        // области видимости нет — под "use strict" это ReferenceError, и вся
        // функция умирала на первой строке. Симптом ровно тот, на который
        // жалуются: «Пересоздаю…» висит, статус не обновляется, кнопка
        // «Обновить» больше не нажимается.
        idleBtn("btn-hosts-apply");
        idleBtn("btn-hosts-check");
        idleBtn("btn-hosts-restore");
        idleBtn("btn-hosts-clean");
        idleBtn("btn-hosts-reset");

        var status = document.getElementById("hosts-status");
        if (status) {
            status.textContent = msg.message || "";
            status.className = "row-hint " + (msg.ok ? (msg.warn ? "diag-warn" : "diag-ok") : "diag-bad");
        }

        var box = document.getElementById("hosts-conflicts");
        if (!box) return;

        var conflicts = msg.conflicts || [];
        box.innerHTML = "";

        if (conflicts.length === 0) { box.style.display = "none"; return; }

        conflicts.forEach(function (c) {
            var div = document.createElement("div");
            div.className = "diag-row";
            div.innerHTML =
                '<span class="badge warn">≠</span>' +
                '<span class="name">' + c.host + '</span>' +
                '<span class="verdict">' + c.ips.join(" / ") + '</span>' +
                '<span class="detail">' + c.chosen + ' · ' + c.reason + '</span>';
            box.appendChild(div);
        });

        box.style.display = "";
    }

    function renderIpstat(msg) {
        var el = document.getElementById("ipset-state");
        if (el) el.textContent = msg.text || "—";
    }

    function initProxy() {
        document.getElementById("proxy-state").addEventListener("click", function () { showScreen("proxy"); });
        var toggle = document.getElementById("proxy-toggle");
        if (toggle) toggle.addEventListener("click", function () {
            var next = !toggle.classList.contains("on");
            toggle.disabled = true;
            if (saveTimer) { clearTimeout(saveTimer); flushSave(); }
            send("proxy.toggle", { enabled: next });
        });

        var copy = document.getElementById("btn-proxy-copy");
        if (copy) copy.addEventListener("click", function () { send("proxy.copyLink"); });

        var open = document.getElementById("btn-proxy-open");
        if (open) open.addEventListener("click", function () { send("proxy.openLink"); });

        var test = document.getElementById("btn-proxy-test");
        if (test) test.addEventListener("click", function () {
            if (saveTimer) { clearTimeout(saveTimer); flushSave(); }
            busyBtn("btn-proxy-test", t("Проверяю…"), 150000);
            var box = document.getElementById("proxy-test-result");
            box.style.display = "";
            box.textContent = t("Ждём ответ Telegram…");
            send("proxy.test");
        });
    }

    function renderProxy(msg) {
        var running = !!msg.running;
        setSwitch("proxy-toggle", running);
        document.getElementById("proxy-toggle").disabled = !!msg.busy;
        text("proxy-state", t(running ? "включён" : "выключен"));
        document.getElementById("proxy-status-line").className = "row-hint" + (running ? " diag-ok" : "");

        text("proxy-status-line", msg.statusLine || (running ? "работает" : "выключен"));
        text("proxy-address", (msg.host || "127.0.0.1") + ":" + (msg.port || 1443));
        text("proxy-active", msg.active || 0);
        text("proxy-total", msg.total || 0);
        text("proxy-failed", msg.failed || 0);
        text("proxy-rejected", msg.rejected || 0);

        // Сменили адрес или порт, пока прокси работает: говорим, что новая
        // пара применится после перезапуска (обычно ядро уже перезапускает
        // само, но при занятом порте показывает ошибку и старую пару).
        var portChanged = running && msg.configuredPort && msg.configuredPort !== msg.port;
        var hostChanged = running && msg.configuredHost && msg.host && msg.configuredHost !== msg.host;
        document.getElementById("proxy-port-note").textContent = (portChanged || hostChanged)
            ? tf("Будет применено после перезапуска прокси: {0}:{1}",
                 msg.configuredHost || msg.host || "127.0.0.1",
                 msg.configuredPort || msg.port || 1443)
            : "";

        // Подсказка важнее счётчика: «отказов 2» ничего не говорит,
        // а «ссылка устарела» — говорит всё.
        var hint = document.getElementById("proxy-reject-hint");
        if (hint) {
            if (msg.rejectHint) {
                hint.textContent = msg.rejectHint;
                hint.className = "row-hint diag-warn";
                hint.style.display = "";
            } else {
                hint.textContent = "";
                hint.style.display = "none";
            }
        }

        if (msg.error) {
            var line = document.getElementById("proxy-status-line");
            if (line) { line.textContent = msg.error; line.className = "row-hint diag-bad"; }
        }
    }

    // -------------------------------------------------- HTTP-прокси для программ
    //
    // Отдельная карточка: этот прокси понимает HTTPS_PROXY и CONNECT, то есть
    // его понимают curl, git, npm, pip и любая программа с настройкой прокси.
    // Telegram-прокси выше говорит MTProto и программам не виден вовсе.

    // Последнее состояние от ядра. Нужно обработчикам, которым нужны текущие
    // значения полей, а не только то, что нарисовано на экране.
    var httpProxyLast = {};

    function httpProxyPortValue() {
        var el = document.getElementById("set-http-proxy-port");
        var v = el ? parseInt(el.value, 10) : NaN;

        if (isNaN(v) || v < 1024 || v > 65535) return httpProxyLast.port || 12334;
        return v;
    }

    function httpProxyBindValue() {
        var el = document.getElementById("set-http-proxy-bind");
        return el ? el.value : (httpProxyLast.bind || "127.0.0.1");
    }

    function httpProxyDohValue() {
        var el = document.getElementById("set-http-proxy-doh");
        return el ? el.classList.contains("on") : httpProxyLast.doh !== false;
    }

    function applyHttpProxyBindWarning() {
        var box = document.getElementById("http-proxy-bind-warn");
        if (!box) return;
        box.style.display = httpProxyBindValue() === "0.0.0.0" ? "" : "none";
    }

    function initHttpProxy() {
        var toggle = document.getElementById("http-proxy-toggle");
        if (toggle) toggle.addEventListener("click", function () {
            var next = !toggle.classList.contains("on");

            // Подсветку меняем сразу (человек должен видеть отклик), но
            // состояние придёт из ядра: порт может быть занят, и тогда
            // «включено» окажется ложью — renderHttpProxy вернёт как есть.
            toggle.classList.toggle("on", next);
            send("httpproxy.toggle", { enabled: next });
        });

        var quick = document.getElementById("btn-http-proxy-quick");
        if (quick) quick.addEventListener("click", function () {
            if (httpProxyLast && httpProxyLast.running) {
                // Прокси уже работает — остался только шаг с переменными.
                busyBtn("btn-http-proxy-quick", "Прописываю…");
                send("httpproxy.env", { mode: "set" });
                return;
            }

            busyBtn("btn-http-proxy-quick", "Включаю…", 30000);
            send("httpproxy.toggle", { enabled: true, applyEnv: true });
        });

        var port = document.getElementById("set-http-proxy-port");
        if (port) port.addEventListener("change", function () {
            var v = parseInt(port.value, 10);

            if (isNaN(v) || v < 1024 || v > 65535) {
                port.value = httpProxyLast.port || 12334;
                showToast(t("Порт — от 1024 до 65535"));
                return;
            }

            send("httpproxy.set", { port: v, bind: httpProxyBindValue(), doh: httpProxyDohValue() });
        });

        var bind = document.getElementById("set-http-proxy-bind");
        if (bind) bind.addEventListener("change", function () {
            // 0.0.0.0 — это доступ из локальной сети, а пароля у прокси нет.
            // Спрашиваем о последствии, а не «вы уверены?».
            if (bind.value === "0.0.0.0" && !window.confirm(
                "Открыть прокси для всей локальной сети?\n\n" +
                "Любой в этой сети сможет ходить в интернет через ваш компьютер.\n" +
                "Пароля у прокси нет.")) {
                bind.value = httpProxyLast.bind || "127.0.0.1";
                applyHttpProxyBindWarning();
                return;
            }

            applyHttpProxyBindWarning();
            send("httpproxy.set", {
                port: httpProxyPortValue(),
                bind: bind.value,
                doh: httpProxyDohValue()
            });
        });

        var doh = document.getElementById("set-http-proxy-doh");
        if (doh) doh.addEventListener("click", function () {
            var next = !doh.classList.contains("on");
            doh.classList.toggle("on", next);

            send("httpproxy.set", {
                port: httpProxyPortValue(),
                bind: httpProxyBindValue(),
                doh: next
            });
        });

        var copy = document.getElementById("btn-http-proxy-copy");
        if (copy) copy.addEventListener("click", function () {
            // Копирует хост: в WebView2 на data-URL navigator.clipboard
            // может быть запрещён, а WinForms Clipboard работает всегда.
            // Тот же путь, что у кнопки копирования ссылки Telegram.
            var cmd = document.getElementById("http-proxy-command");
            send("clipboard.set", { text: cmd ? cmd.textContent : "" });

            copy.textContent = "Скопировано";
            window.setTimeout(function () { copy.textContent = t("Копировать"); }, 1500);
        });

        var envSet = document.getElementById("btn-http-proxy-env-set");
        if (envSet) envSet.addEventListener("click", function () {
            busyBtn("btn-http-proxy-env-set", "Прописываю…", 15000);
            busyBtn("btn-http-proxy-env-clear", "…", 15000);

            // Поле называется mode, а НЕ action: send() сам ставит
            // message.action = <имя действия>, и поле action в payload
            // молча затирается. С ним «Убрать» отправляло бы то же, что
            // «Прописать», — кнопка делала бы обратное написанному.
            send("httpproxy.env", { mode: "set" });
        });

        var envClear = document.getElementById("btn-http-proxy-env-clear");
        if (envClear) envClear.addEventListener("click", function () {
            busyBtn("btn-http-proxy-env-clear", "Убираю…", 15000);
            busyBtn("btn-http-proxy-env-set", "…", 15000);
            send("httpproxy.env", { mode: "clear" });
        });

        var probe = document.getElementById("btn-http-proxy-probe");
        if (probe) probe.addEventListener("click", function () {
            busyBtn("btn-http-proxy-probe", "Проверяю…", 12000);

            var hint = document.getElementById("http-proxy-probe-state");
            if (hint) { hint.textContent = "проверяю туннель…"; hint.className = "row-hint"; }

            send("httpproxy.probe");
        });

        // Плашка «прописано, а прокси не работает»: два выхода, оба явные.
        var staleOn = document.getElementById("btn-http-proxy-stale-on");
        if (staleOn) staleOn.addEventListener("click", function () {
            send("httpproxy.toggle", { enabled: true });
        });

        var staleClear = document.getElementById("btn-http-proxy-stale-clear");
        if (staleClear) staleClear.addEventListener("click", function () {
            busyBtn("btn-http-proxy-stale-clear", "Убираю…", 15000);
            send("httpproxy.env", { mode: "clear" });
        });

        bindSwitch("set-http-proxy-keep", "httpKeepOnExit");
    }

    function renderHttpProxy(msg) {
        httpProxyLast = msg;

        idleBtn("btn-http-proxy-quick");

        var running = !!msg.running;

        setSwitch("http-proxy-toggle", running);

        var line = document.getElementById("http-proxy-status");
        if (line) {
            if (msg.error) {
                line.textContent = msg.error;
                line.className = "row-hint diag-bad";
            } else if (running) {
                line.textContent = "работает на " + (msg.bind || "127.0.0.1") + ":" + msg.port +
                    (msg.desync ? ", свой разрез" : ", режет движок");
                line.className = "row-hint diag-ok";
            } else {
                line.textContent = "выключен";
                line.className = "row-hint";
            }
        }

        // Поле порта не перебиваем, пока в нём печатают: иначе цифра
        // «допрыгивает» до сохранённой посреди набора.
        var port = document.getElementById("set-http-proxy-port");
        if (port && document.activeElement !== port) port.value = msg.port || 12334;

        var bind = document.getElementById("set-http-proxy-bind");
        if (bind && msg.bind && hasOption(bind, msg.bind)) bind.value = msg.bind;

        setSwitch("set-http-proxy-doh", msg.doh !== false);
        setSwitch("set-http-proxy-keep", !!msg.keepOnExit);

        applyHttpProxyBindWarning();

        var cmd = document.getElementById("http-proxy-command");
        if (cmd && msg.hint) cmd.textContent = msg.hint;

        text("http-proxy-total", msg.total || 0);
        text("http-proxy-active", msg.active || 0);
        text("http-proxy-bytes",
            (msg.bytesDownText || "0") + " ↓ / " + (msg.bytesUpText || "0") + " ↑");

        var err = document.getElementById("http-proxy-error");
        if (err) {
            var errLine = msg.error || msg.lastError || "";
            err.textContent = errLine;
            err.className = "row-hint diag-bad";
            err.style.display = errLine ? "" : "none";
        }

        var stale = document.getElementById("http-proxy-stale");
        if (stale) {
            stale.style.display = msg.stale ? "" : "none";

            var addr = document.getElementById("http-proxy-stale-addr");
            if (addr) addr.textContent = "127.0.0.1:" + (msg.port || 12334);
        }

        renderHttpProxyEnv(msg);
    }

    /// Состояние переменных окружения. Одна и та же отрисовка для
    /// `httpproxy` и `httpproxy.envState`: поля в сообщениях совпадают,
    /// и две копии разошлись бы в поведении.
    function renderHttpProxyEnv(msg) {
        idleBtn("btn-http-proxy-env-set");
        idleBtn("btn-http-proxy-env-clear");
        idleBtn("btn-http-proxy-stale-clear");

        var set = !!msg.envSet;

        var line = document.getElementById("http-proxy-env-state");
        if (line) {
            if (set) {
                line.textContent = "прописано в систему: HTTPS_PROXY, HTTP_PROXY, NO_PROXY";
                line.className = "row-hint diag-ok";
            } else {
                line.textContent = "не прописано";
                line.className = "row-hint";
            }
        }

        // Прежнее значение — не мелочь: человек должен видеть, что его
        // корпоративный прокси не потерян, а сохранён и вернётся.
        var prev = document.getElementById("http-proxy-env-prev");
        if (prev) {
            var parts = [];

            if (msg.prevHttps) parts.push("HTTPS_PROXY=" + msg.prevHttps);
            if (msg.prevHttp) parts.push("HTTP_PROXY=" + msg.prevHttp);
            if (msg.prevNoProxy) parts.push("NO_PROXY=" + msg.prevNoProxy);

            if (parts.length > 0) {
                prev.textContent = "прежнее значение сохранено: " + parts.join(" · ") +
                                   " — вернётся по кнопке «Убрать»";
                prev.className = "row-hint diag-warn";
                prev.style.display = "";
            } else {
                prev.textContent = "";
                prev.style.display = "none";
            }
        }

        // Прописать можно только работающий прокси: адрес мёртвого порта
        // оставит программы без интернета, и виноват будет обход.
        var setBtn = document.getElementById("btn-http-proxy-env-set");
        if (setBtn) setBtn.disabled = !(msg.proxyRunning || msg.running);

        var clearBtn = document.getElementById("btn-http-proxy-env-clear");
        if (clearBtn) clearBtn.disabled = !set;
    }

    function renderHttpProxyProbe(msg) {
        idleBtn("btn-http-proxy-probe");

        var hint = document.getElementById("http-proxy-probe-state");
        if (!hint) return;

        hint.textContent = msg.message || (msg.ok ? "прокси отвечает" : (msg.error || "не отвечает"));
        hint.className = "row-hint " + (msg.ok ? "diag-ok" : "diag-bad");
    }

    function renderProxyTest(msg) {
        idleBtn("btn-proxy-test");

        var box = document.getElementById("proxy-test-result");
        if (!box) return;

        box.innerHTML = "";
        (msg.steps || []).forEach(function (s) {
            var div = document.createElement("div");
            div.className = "diag-row";
            div.innerHTML =
                '<span class="badge ' + (s.ok ? "ok" : "bad") + '">' + (s.ok ? "OK" : "✕") + '</span>' +
                '<span class="name">' + escapeHtml(s.name || "") + '</span>' +
                '<span class="verdict ' + (s.ok ? "diag-ok" : "diag-bad") + '">' + escapeHtml(s.detail || "") + '</span>';
            box.appendChild(div);
        });

        if (msg.advice) {
            var adv = document.createElement("div");
            adv.className = "advice";
            adv.textContent = msg.advice;
            box.appendChild(adv);
        }

        box.style.display = "";
    }

    /// Проверка релея: одна строка результата и кнопка обратно в рабочее
    /// состояние. Раньше такие проверки оставляли кнопку в «Проверяю…»,
    /// если ответ не приходил — теперь любой ответ возвращает её.
    function renderRelayTest(msg) {
        var btn = document.getElementById("btn-relay-test");
        if (btn) { btn.disabled = false; btn.textContent = t("Проверить"); }

        var hint = document.getElementById("relay-test-state");
        if (!hint) return;

        hint.textContent = msg.detail || "";
        hint.className = "row-hint " + (msg.ok ? "diag-ok" : "diag-bad");
    }

    // ------------------------------------------------------------ справка

    var relayWorkerCode = "";

    /// Инструкция «как сделать свой воркер». Код приходит от ядра (вшит в exe):
    /// копия в разметке разошлась бы с настоящей, и человек скопировал бы
    /// устаревший воркер.
    function openRelayHelp() {
        var overlay = document.getElementById("relay-help");
        if (!overlay) return;

        overlay.style.display = "flex";

        var state = document.getElementById("relay-help-state");
        if (state) { state.textContent = ""; state.className = "danger-hint"; }

        send("relay.docs");
    }

    function closeRelayHelp() {
        var overlay = document.getElementById("relay-help");
        if (overlay) overlay.style.display = "none";
    }

    function renderRelayDocs(msg) {
        relayWorkerCode = msg.code || "";

        var pre = document.getElementById("relay-help-code");
        if (pre) pre.textContent = relayWorkerCode || t("Код не вшит в сборку");

        if (!msg.ok) {
            var state = document.getElementById("relay-help-state");
            if (state) {
                state.textContent = msg.detail || "";
                state.className = "danger-hint diag-bad";
            }
        }
    }

    function initRelayHelp() {
        var open = document.getElementById("btn-relay-help");
        if (open) open.addEventListener("click", openRelayHelp);

        var close = document.getElementById("relay-help-close");
        if (close) close.addEventListener("click", closeRelayHelp);

        var overlay = document.getElementById("relay-help");
        if (overlay) overlay.addEventListener("click", function (e) {
            // клик по затемнению закрывает, клик по окну — нет
            if (e.target === overlay) closeRelayHelp();
        });

        document.addEventListener("keydown", function (e) {
            if (e.key === "Escape") closeRelayHelp();
        });

        var copy = document.getElementById("relay-help-copy");
        if (copy) copy.addEventListener("click", function () {
            if (!relayWorkerCode) return;

            // Копирует хост: в WebView2 на data-URL navigator.clipboard
            // может быть запрещён, а WinForms Clipboard работает всегда.
            send("clipboard.set", { text: relayWorkerCode });

            copy.textContent = "Скопировано";
            window.setTimeout(function () { copy.textContent = t("Скопировать код"); }, 1500);
        });

        var openSite = document.getElementById("relay-help-open");
        if (openSite) openSite.addEventListener("click", function () {
            send("open.url", { url: "https://dash.cloudflare.com/?to=/:account/workers-and-pages" });
        });
    }

    var activeUpdate = null;
    var updateAvailable = { app: false, engine: false };
    var updateSerial = 0;
    var progressTarget = null;

    function currentUpdate(msg) {
        return activeUpdate && (msg.requestId === undefined || msg.requestId === activeUpdate.requestId);
    }

    var updateControls = {
        app: { check: "btn-upd-app-check", install: "btn-upd-app-install" },
        engine: { check: "btn-upd-engine-check", install: "btn-upd-engine-install" }
    };

    function refreshUpdateButtons() {
        ["app", "engine"].forEach(function (target) {
            var mode = activeUpdate && activeUpdate.target === target && activeUpdate.mode;
            var check = document.getElementById(updateControls[target].check);
            var install = document.getElementById(updateControls[target].install);
            check.disabled = !!activeUpdate;
            check.textContent = t(mode === "check" ? "Проверяю…" : "Проверить");
            install.disabled = !!activeUpdate || !updateAvailable[target];
            install.style.display = updateAvailable[target] || mode === "install" ? "" : "none";
            install.textContent = t(mode === "install" ? "Обновляю…" : "Обновить");
        });
        var download = document.getElementById("btn-engine-download");
        download.disabled = !!activeUpdate;
        download.textContent = t(activeUpdate && activeUpdate.mode === "download" ? "Скачиваю…" : "Скачать движок");
        document.getElementById("set-update-channel").disabled = !!activeUpdate;
    }

    function updateHint(target, message, style) {
        var el = document.getElementById("upd-" + target + "-state");
        el.textContent = message;
        el.className = "row-hint " + (style || "");
    }

    function updateProgress(target, line, style) {
        progressTarget = target;
        var el = document.getElementById("upd-progress");
        el.textContent = line || "";
        el.style.display = line ? "" : "none";
        el.className = "row-hint " + (style || "");
    }

    function invalidateAppUpdate() {
        if (activeUpdate && activeUpdate.target === "app") activeUpdate.stale = true;
        updateAvailable.app = false;
        updateHint("app", t("проверка не выполнялась"));
        if (progressTarget === "app") updateProgress(null, "");
        refreshUpdateButtons();
    }

    function armUpdateTimeout() {
        var op = activeUpdate;
        clearTimeout(op.timer);
        op.timer = setTimeout(function () {
            if (activeUpdate === op) failUpdate(t("Время ожидания ответа истекло. Проверьте обновления ещё раз."), true);
        }, op.mode === "check" ? 60000 : 300000);
    }

    function finishUpdate() {
        clearTimeout(activeUpdate.timer);
        activeUpdate = null;
        refreshUpdateButtons();
    }

    function failUpdate(message, timeout) {
        var op = activeUpdate;
        if (op.mode === "download") {
            renderEngineProgress({ done: true, ok: false, error: message });
            return;
        }
        if (timeout) updateAvailable[op.target] = false;
        if (!op.stale) {
            updateHint(op.target, message, "diag-bad");
            updateProgress(op.target, op.mode === "install" ? message : "", "diag-bad");
        }
        finishUpdate();
    }

    function startUpdate(target, mode, action, errorAction) {
        if (activeUpdate || (mode === "install" && !updateAvailable[target])) return;
        if (target === "app" && mode === "install" &&
            !confirm(t("Программа закроется, обновится и запустится снова. Продолжить?"))) return;
        activeUpdate = { target: target, mode: mode, errorAction: errorAction, requestId: ++updateSerial };
        if (mode !== "install") updateAvailable[target] = false;
        updateProgress(null, "");
        updateHint(target, t(mode === "check" ? "Проверяю…" : mode === "install" ? "Обновляю…" : "проверка не выполнялась"));
        refreshUpdateButtons();
        armUpdateTimeout();
        send(action, {requestId: activeUpdate.requestId});
    }

    function renderOnboarding(msg) {
        var card = document.getElementById("onboarding-card");
        if (!card) return;

        var show = !!msg.show && state.platform !== "linux";
        card.style.display = show ? "" : "none";
    }

    function initOnboarding() {
        var browserDoh = document.getElementById("btn-onboarding-browser-doh");
        if (browserDoh) browserDoh.addEventListener("click", function () {
            var button = document.getElementById("btn-browser-doh-on");
            if (button) button.click();
            else send("browser.doh.enable");
        });

        var sysdns = document.getElementById("btn-onboarding-sysdns");
        if (sysdns) sysdns.addEventListener("click", function () {
            // Через настоящую кнопку: у неё есть подтверждение последствия,
            // и подсказка не должна включать системный DNS молча.
            var button = document.getElementById("btn-sysdns-on");
            if (button) button.click();
            else send("sysdns.enable");
        });

        var http = document.getElementById("btn-onboarding-http");
        if (http) http.addEventListener("click", function () {
            showScreen("settings");
            var card = document.getElementById("card-http-proxy");
            if (card) card.scrollIntoView({block: "center"});
        });

        var tg = document.getElementById("btn-onboarding-tg");
        if (tg) tg.addEventListener("click", function () { showScreen("proxy"); });

        var done = document.getElementById("btn-onboarding-done");
        if (done) done.addEventListener("click", function () {
            send("onboarding.done");
            renderOnboarding({show: false});
        });
    }

    var windivertBusy = false;

    function renderWindivertState(msg) {
        var info = (msg && msg.info) || {};
        var state = info.state || "unknown";
        var label = state === "running" ? t("работает")
            : state === "stopped" ? t("остановлен")
            : state === "not-installed" ? t("не установлен")
            : t("неизвестно");

        var status = document.getElementById("windivert-state");
        if (status) {
            status.textContent = label + (info.fileExists === false ? " · " + t("нет файла драйвера") : "");
            status.className = "row-hint " + (state === "running" ? "diag-ok"
                : state === "stopped" ? "diag-warn" : info.fileExists === false ? "diag-bad" : "dim");
        }

        var path = document.getElementById("windivert-path");
        if (path) {
            path.textContent = info.image ? t("загружен из:") + " " + info.image : "";
            path.title = info.expected || "";
        }

        ["btn-windivert-install", "btn-windivert-reinstall", "btn-windivert-uninstall"].forEach(function (id) {
            var button = document.getElementById(id);
            if (button) button.disabled = windivertBusy;
        });
    }

    function renderWindivertResult(msg) {
        windivertBusy = false;
        var status = document.getElementById("windivert-state");
        if (status && msg.message) {
            status.textContent = msg.message;
            status.className = "row-hint " + (msg.ok ? "diag-ok" : "diag-bad");
        }
        send("windivert.state");
    }

    function initWindivert() {
        function bind(action) {
            var button = document.getElementById("btn-windivert-" + action);
            if (!button) return;
            button.addEventListener("click", function () {
                if (windivertBusy) return;
                windivertBusy = true;
                renderWindivertState({info: {state: "unknown"}});
                var status = document.getElementById("windivert-state");
                if (status) {
                    status.textContent = action === "uninstall" ? t("Удаляю драйвер…")
                        : action === "install" ? t("Устанавливаю драйвер…")
                        : t("Переустанавливаю драйвер…");
                    status.className = "row-hint diag-warn";
                }
                send("windivert.action", {action: action});
            });
        }
        bind("install");
        bind("reinstall");
        bind("uninstall");
    }

    function initUpdates() {
        refreshUpdateButtons();
        function bindUpdate(target, mode, action, errorAction) {
            document.getElementById(updateControls[target][mode]).addEventListener("click", function () {
                startUpdate(target, mode, action, errorAction);
            });
        }
        bindUpdate("app", "check", "upd.app.check", "upd-app");
        bindUpdate("app", "install", "upd.app.install", "upd-app-install");
        bindUpdate("engine", "check", "upd.engine.check", "upd-engine");
        bindUpdate("engine", "install", "upd.engine.install", "upd-install");

        var channel = document.getElementById("set-update-channel");
        if (channel) channel.addEventListener("change", function () {
            invalidateAppUpdate();
            queueSave({ updateChannel: channel.value });
            clearTimeout(saveTimer);
            flushSave();
        });

        var language = document.getElementById("set-language");
        if (language) language.addEventListener("change", function () {
            queueSave({ language: language.value });
        });
    }

    function renderUpdateState(msg) {
        if (!currentUpdate(msg) || activeUpdate.mode !== "check" || activeUpdate.target !== msg.target) return;
        if (activeUpdate.stale) { finishUpdate(); return; }
        updateAvailable[msg.target] = !!(msg.ok && msg.hasUpdate);
        updateHint(msg.target, msg.message || (msg.ok ? "" : t("Ошибка")),
            msg.ok ? (msg.hasUpdate ? "diag-warn" : "diag-ok") : "diag-bad");
        updateProgress(null, "");
        finishUpdate();
    }

    function renderUpdateProgress(msg) {
        var op = activeUpdate;
        if (!currentUpdate(msg) || op.mode === "download" || (msg.target && msg.target !== op.target)) return;
        if (!msg.done) {
            armUpdateTimeout();
            if (!op.stale) updateProgress(op.target, msg.line);
            return;
        }
        if (op.mode === "check" && msg.ok) return;
        if (!msg.ok) { failUpdate(msg.line || t("Ошибка")); return; }
        updateAvailable[op.target] = false;
        if (!op.stale) {
            updateHint(op.target, msg.line || t("Обновление завершено"), "diag-ok");
            updateProgress(op.target, msg.line, "diag-ok");
        }
        finishUpdate();
    }

    function renderAuto(msg) {
        setSwitch("auto-toggle", !!msg.enabled);

        var hint = document.getElementById("auto-hint");
        if (hint) {
            if (!msg.enabled) {
                hint.textContent = "Сам проверяет обход и переключает стратегию при поломке";
                hint.className = "row-hint";
            } else if (!msg.protectionRunning) {
                hint.textContent = "Включите обход — автопилот работает только с запущенным обходом";
                hint.className = "row-hint diag-warn";
            } else {
                hint.textContent = "Автопилот (ИИ-оркестратор) включён · сеть " + (msg.network || "?");
                hint.className = "row-hint diag-ok";
            }
        }

        var box = document.getElementById("auto-status");
        if (!box) return;

        var parts = [];
        if (msg.state) parts.push(msg.state);
        if (msg.message) parts.push(msg.message);

        // Пауза после переключения — видимая, а не «почему не переключает».
        // Без неё человек видит «не пробило» и ждёт, что вот-вот переключится.
        // Показываем ТОЛЬКО при включённом автопилоте: иначе после выключения
        // в карточке остаётся «ещё 30 мин» и выглядит как «не выключился».
        if (msg.enabled && msg.cooldown > 0) {
            parts.push("пауза перед переключением: ещё " + msg.cooldown + " мин");
        }

        if (msg.enabled && msg.lastSwitch) parts.push("последнее переключение: " + msg.lastSwitch);

        if (msg.enabled && msg.aiGenomes > 0) {
            parts.push("ИИ: геномов " + msg.aiGenomes +
                (msg.aiEvolved > 0 ? " (эволюций " + msg.aiEvolved + ")" : "") +
                ", поколение " + (msg.aiGeneration || 0));
        }
        if (msg.enabled && msg.aiTop) parts.push("рейтинг: " + msg.aiTop);

        if (msg.nextCheck) parts.push("следующая проверка: " + msg.nextCheck);

        box.textContent = parts.join(" · ");
        box.className = "row-hint " + (msg.state === "Failed" ? "diag-bad" : "");
        box.style.display = parts.length > 0 ? "" : "none";
    }

    function initButtons() {
        var power = document.getElementById("power");
        if (power) power.addEventListener("click", function () { send("toggle"); });

        var hide = document.getElementById("btn-hide");
        if (hide) hide.addEventListener("click", function () { send("tray.hide"); });

        var exit = document.getElementById("btn-exit");
        if (exit) exit.addEventListener("click", function () { send("app.exit"); });

        var refresh = document.getElementById("btn-log-refresh");
        if (refresh) refresh.addEventListener("click", function () { send("logs.get"); });

        var folder = document.getElementById("btn-log-folder");
        if (folder) folder.addEventListener("click", function () { send("logs.openFolder"); });

        var clear = document.getElementById("btn-log-clear");
        if (clear) clear.addEventListener("click", function () { send("logs.clear"); });
    }

    // ------------------------------------------------------------ входящие

    function onMessage(event) {
        var msg = event.data;
        if (!msg || typeof msg !== "object") return;

        switch (msg.type) {
            case "state":
                renderState(msg);
                break;

            case "navigate":
                showScreen(msg.screen);
                break;

            case "strategies":
                if (msg.engineKind && state.engineKind && msg.engineKind !== state.engineKind) break;
                if (typeof msg.strategyId === "string") state.strategyId = msg.strategyId;
                if (typeof msg.includeV1 === "boolean") document.getElementById("strategy-v1-toggle").checked = msg.includeV1;
                strategyItems = msg.items || [];
                strategySections = msg.sections || [];
                renderStrategies(strategyItems);

                // Узкие секции (YouTube / Discord) приходят тем же сообщением:
                // отдельное действие моста ради карточки не нужно.
                renderSections(strategySections, strategyItems);
                break;

            case "strategy.imported":
                renderImportedBats(msg);
                break;

            case "strategy.exported":
                renderExportedBats(msg);
                break;

            case "strategy.tuneProgress":
                appendCustomLog(msg.line || "");
                break;

            case "strategy.tuneStep":
                showTuneProgress(msg.index || 0, msg.total || 0, msg.file || "");
                break;

            case "strategy.tuned":
                renderTuned(msg);
                break;

            case "strategy.tunePicked":
                renderTunePicked(msg);
                break;

            case "cfproxy.state":
            {
                var btn = document.getElementById("btn-cfproxy-test");
                if (btn) { btn.disabled = false; btn.textContent = "Проверить пул"; }

                var hint = document.getElementById("cfproxy-state");

                if (hint) {
                    hint.textContent = msg.summary || "";
                    hint.className = "row-hint " + (msg.ok ? "diag-ok" : "diag-bad");
                }

                break;
            }

            case "strategy.shared":
                renderShared(msg);
                break;

            case "strategy.importedConf":
                renderImportedConf(msg);
                break;

            case "strategy.deleted":
                renderDeleted(msg);
                break;

            case "strategy.duplicated":
                renderDuplicated(msg);
                break;

            case "engine.result":
                renderEngineResult(msg);
                break;

            case "diag.probe":
                renderProbeResult(msg);
                break;

            case "dns.check":
                renderDnsCheck(msg);
                break;

            case "diag.system":
                renderSysResult(msg);
                break;

            case "diag.bundle":
                renderBundle(msg);
                break;

            case "diag.bundleProgress":
            {
                var progress = document.getElementById("bundle-progress");
                if (progress) { progress.textContent = msg.line || ""; progress.style.display = ""; }
                break;
            }

            case "presets":
                renderPresets(msg);
                break;

            case "autostart":
                renderAutoStart(msg);
                break;

            case "diag.deep":
                renderDeepResult(msg);
                break;

            case "diag.netcap":
                renderNetCap(msg);
                break;

            case "diag.explain":
                renderExplain(msg);
                break;

            case "diag.tcp16":
                renderTcp16(msg);
                break;

            case "diag.progress":
                renderTestProgress(msg);
                break;

            case "diag.state":
                setDiagBusy(!!msg.running, msg.title || "");
                break;

            case "diag.targets":
                renderDiagTargets(msg);
                break;

            case "browser.doh":
                renderBrowserDoh(msg);
                break;

            case "doh":
                renderDohState(msg);
                break;

            case "doh.autopick":
                renderDohAutopick(msg);
                break;

            case "sysdns":
                renderSystemDns(msg);
                break;

            case "own.state":
                renderOwnState(msg);
                break;

            case "own.compare":
                renderCompare(msg);
                break;

            case "own.compat":
                renderOwnCompat(msg);
                break;

            case "service":
                renderService(msg);
                break;

            case "service.result":
                renderServiceResult(msg);
                break;

            case "service.stale":
                renderServiceStale(msg);
                break;

            case "dns.flushed":
                renderDnsFlushed(msg);
                break;

            case "diag.busy":
                showDiagBusy(msg.message || "Уже идёт другая проверка");
                break;

            case "relay.test":
                renderRelayTest(msg);
                break;

            case "relay.docs":
                renderRelayDocs(msg);
                break;

            case "clipboard.set":
                if (!msg.ok) console.warn("буфер обмена: " + (msg.detail || "ошибка"));
                break;

            case "diag.test":
                renderTestResult(msg);
                break;

            case "lists":
                renderLists(msg);
                break;

            case "lists.status":
                renderListStatus(msg);
                break;

            case "hosts":
                renderHosts(msg);
                break;

            case "hosts.raw":
                renderHostsRaw(msg);
                break;

            case "hosts.edited":
            {
                var input = document.getElementById("hosts-raw-input");
                if (input && typeof msg.text === "string") {
                    input.value = msg.text;
                    checkHostsText(msg.text);
                }

                setHostsDirty(true);

                var st = document.getElementById("hosts-raw-status");
                if (st) {
                    st.textContent = (msg.summary || "") +
                        " · проверьте список и нажмите «Сохранить в hosts»";
                    st.className = "row-hint diag-warn";
                }

                // тот же отчёт дублируем в карточке фиксов: кнопка нажимается там
                var fs = document.getElementById("hosts-fixes-status");
                if (fs) {
                    fs.textContent = msg.summary || "";
                    fs.className = "row-hint " + (msg.partial ? "diag-warn" : "diag-ok");
                }

                // человек нажал «Применить» в карточке наборов, а редактор ниже:
                // без прокрутки он не видит, что изменения появились
                if (input && input.scrollIntoView) input.scrollIntoView({block: "center"});

                idleBtn("btn-hosts-fixes-apply");
                break;
            }

            case "hosts.fixes":
                renderHostsFixes(msg);
                break;

            case "fixes.packs":
                renderFixPacks(msg);
                break;

            case "fixes.applied":
            {
                var fixSt = document.getElementById("fixes-status");

                if (fixSt) {
                    fixSt.textContent = msg.summary || "";
                    fixSt.className = "row-hint " + (msg.ok ? "diag-ok" : "diag-warn");
                }

                idleBtn("btn-fixes-apply");

                // Создалась стратегия — обновляем список на главной, иначе
                // человек ищет её там и не находит: список пришёл при старте.
                if (msg.created && msg.created.length > 0) {
                    send("strategy.list");
                }

                break;
            }

            case "hosts.fixes.updated":
                renderHostsUpdated(msg);
                break;

            case "hosts.fix.saved":
                renderHostsFixSaved(msg);
                break;

            case "hosts.fix.deleted":
                renderHostsFixDeleted(msg);
                break;

            case "lists.stats":
            {
                var hint = document.getElementById("list-" + (msg.kind || "general") + "-hint");
                if (hint) {
                    hint.textContent = msg.stats || "";
                    hint.className = "row-hint " + ((msg.duplicates || 0) > 0 ? "diag-warn" : "diag-ok");
                }
                break;
            }

            case "lists.edited":
            {
                var target = document.getElementById("list-" + (msg.kind || "general") + "-input");
                if (target && typeof msg.text === "string") target.value = msg.text;

                var hint = document.getElementById("list-" + (msg.kind || "general") + "-hint");
                if (hint) { hint.textContent = msg.summary || ""; hint.className = "row-hint diag-ok"; }
                break;
            }

            case "lists.catalog":
                renderListCatalog(msg);
                break;

            case "lists.bundled":
                renderBundledLists(msg);
                break;

            case "lists.updates":
                renderListUpdates(msg);
                break;

            case "auto":
                renderAuto(msg);
                break;

            case "lists.ipset":
                renderIpstat(msg);
                break;

            case "fakes":
                renderFakes(msg);
                break;

            case "proxy":
                renderProxy(msg);
                break;

            case "proxy.secret":
                if (document.getElementById("btn-secret-show").getAttribute("aria-pressed") === "true") {
                    var secretEl = document.getElementById("set-proxy-secret");
                    if (secretEl) {
                        secretEl.type = "text";
                        secretEl.value = msg.value || "";
                    }
                }
                break;

            case "proxy.secretResult":
            {
                var secretStatus = document.getElementById("proxy-secret-status");
                if (msg.ok) {
                    hideSecret();
                    if (secretStatus) {
                        secretStatus.textContent = t("Секрет обновлён");
                        secretStatus.className = "row-hint diag-ok";
                    }
                    showToast(msg.regenerated ? t("Новый секрет сгенерирован") : t("Секрет сохранён"));
                } else {
                    if (secretStatus) {
                        secretStatus.textContent = msg.error || t("Не удалось изменить секрет");
                        secretStatus.className = "row-hint diag-bad";
                    }
                    showToast(msg.error || t("Не удалось изменить секрет"));
                }
                break;
            }

            case "proxy.freePortResult":
            {
                idleBtn("btn-proxy-free-port");
                if (msg.ok) {
                    var freePortEl = document.getElementById("set-proxy-port");
                    if (freePortEl) freePortEl.value = msg.port;
                    var freeHostEl = document.getElementById("set-proxy-host");
                    if (freeHostEl && msg.host && document.activeElement !== freeHostEl)
                        freeHostEl.value = msg.host;
                    applyProxyHostWarning();
                    showToast(tf("Порт изменён на {0}", msg.port));
                } else {
                    showToast(msg.error || t("Не нашёл свободный порт"));
                }
                break;
            }

            case "httpproxy":
                renderHttpProxy(msg);
                break;

            case "httpproxy.envState":
                renderHttpProxyEnv(msg);
                break;

            case "httpproxy.env":
                idleBtn("btn-http-proxy-env-set");
                idleBtn("btn-http-proxy-env-clear");
                idleBtn("btn-http-proxy-stale-clear");

                if (msg.message) showToast(msg.message);
                break;

            case "httpproxy.probe":
                renderHttpProxyProbe(msg);
                break;

            case "httpproxy.result":
                // Ответ на включение/смену настроек: состояние придёт
                // отдельным сообщением, здесь — только причина, если не вышло.
                idleBtn("btn-http-proxy-quick");
                if (msg.message) showToast(msg.message);
                break;

            case "proxy.test":
                renderProxyTest(msg);
                break;

            case "upd.state":
                renderUpdateState(msg);
                break;

            case "upd.progress":
                renderUpdateProgress(msg);
                break;

            case "windivert.state":
                renderWindivertState(msg);
                break;

            case "windivert.result":
                renderWindivertResult(msg);
                break;

            case "onboarding":
                renderOnboarding(msg);
                break;

            case "net.speed":
                renderNetSpeed(msg);
                break;

            case "fakes.generated":
                renderFakeGenerated(msg);
                break;

            case "fakes.check":
                renderFakeCheck(msg);
                break;

            case "fakes.quic":
                populateQuicFakes(msg.items || [], msg.selected || "");
                break;

            case "i18n":
                applyLanguage(msg.lang, msg.json);
                break;

            case "engine.progress":
                renderEngineProgress(msg);
                break;

            case "preflight":
                lastPreflight = msg.items || [];
                renderAlerts(state);
                break;

            case "needs.elevation":
                elevationHintShown = true;
                if (document.getElementById("btn-service-install").disabled &&
                    document.getElementById("btn-service-uninstall").disabled) send("service.get");
                renderAlerts(state);
                break;

            case "logs":
                logLines = msg.lines || [];
                text("log-file", msg.file);
                renderLogs();
                break;

            case "log":
                if (msg.line) onLogEntry(msg.line);
                break;

            case "info":
                text("about-version", msg.version);
                text("about-os", msg.os);
                text("about-admin", msg.admin ? "администратор" : "обычный пользователь");
                text("about-portable", msg.portable ? "portable (рядом с exe)" : "installed (LocalAppData)");
                text("about-datadir", msg.dataDir);
                text("about-webview2", msg.webview2);
                break;

            case "error":
                console.warn("ошибка от ядра:", msg.message);
                if (msg.requestId !== undefined && !currentUpdate(msg)) break;
                if (activeUpdate && msg.action === activeUpdate.errorAction) {
                    failUpdate(msg.message || t("Ошибка"));
                    showToast(msg.message || t("Ошибка"));
                    break;
                }
                if (msg.action === "proxy-test") renderProxyTest({ advice: msg.message || t("Ошибка") });
                if (msg.action === "proxy-toggle") document.getElementById("proxy-toggle").disabled = false;
                if (msg.action === "secret.show") hideSecret();
                if (msg.action && msg.action.indexOf("svc-") === 0) send("service.get");

                // Долгая операция упала до терминального сообщения: кнопка
                // осталась бы в «Останавливаю…» навсегда, и человек решил бы,
                // что программа зависла.
                if (msg.action === "fake-tune") {
                    setTuneRunning(false);
                    text("custom-strategies-status", "Подбор прерван ошибкой: " + (msg.message || ""));
                }

                // Три кнопки, у которых НЕТ своего терминального render:
                // diag.netcap, diag.explain, own.compare. При исключении в
                // RunDiag ядро шлёт только этот тост, а их renderNetCap /
                // renderExplain / renderCompare не вызываются — кнопка навсегда
                // остаётся disabled («Слушаю…», «Сравниваю…»).
                setDiagBusy(false, "");

                [
                    ["btn-diag-netcap", "Слушать 8 с"],
                    ["btn-diag-explain", "Объяснить выбранную"],
                    ["btn-own-compare", "Сравнить"]
                ].forEach(function (pair) {
                    var el = document.getElementById(pair[0]);
                    if (el) { el.disabled = false; el.textContent = pair[1]; }
                });

                // Ошибка должна быть видна, а не только в консоли: у неё не
                // всегда есть свой блок на странице (например, ответ на
                // действие, которого на этом экране нет).
                showToast(msg.message || t("Ошибка"));
                break;

            case "notice":
                // Ядро сообщает, что действие здесь не поддержано, или даёт
                // подсказку, которой нет своего места в разметке.
                showToast(msg.text || msg.message || "");
                break;

            default:
                console.debug("неизвестное сообщение:", msg.type);
        }
    }

    // ------------------------------------------------------------ старт

    function boot() {
        restoreTheme();

        initNav();
        bindDanger();
        initDns();
        bindService();
        initSettings();
        initDiag();
        initCustomStrategies();
        initLists();
        initHosts();
        initFixPacks();
        initProxy();
        initHttpProxy();
        initRelayHelp();
        initUpdates();
        initWindivert();
        initOnboarding();
        initButtons();

        // главная открыта с самого начала — опрос скорости надо запустить сразу,
        // иначе цифра появится только после перехода на другой экран и обратно
        updateNetSpeedPolling(true);

        if (host) {
            host.addEventListener("message", onMessage);
            send("ready");
        } else {
            document.getElementById("p0-notice").innerHTML =
                '<span>⚠</span><div>Мост с приложением недоступен: страница открыта вне WebView2.</div>';
        }

        // Ctrl+W / Alt+F4 не должны закрывать окно мимо логики трея
        window.addEventListener("keydown", function (e) {
            if ((e.ctrlKey && e.key === "w") || (e.altKey && e.key === "F4")) e.preventDefault();
        });
    }

    if (document.readyState === "loading") {
        document.addEventListener("DOMContentLoaded", boot);
    } else {
        boot();
    }

    // Отладочная точка входа: позволяет проверить перевод в обычном браузере,
    // без моста WebView2 (в CI и при ручной проверке вёрстки). Ничего не
    // включает и не меняет настройки — только применяет словарь.
    window.azDebug = {
        // Состояние, которое пришло от ядра. Нужно для проверки в браузере:
        // иначе «движок не установлен» не отличить от «поле не пришло».
        state: function () { return state; },
        applyLanguage: applyLanguage,
        t: t,
        tf: tf,
        translateDom: translateDom,
        renderAlerts: renderAlerts,
        setPreflight: function (items) { lastPreflight = items || []; },
        // окно опасного подтверждения — для проверки глазами и для тестов:
        // без этого его нельзя вызвать вручную, не нажимая настоящую кнопку
        dangerConfirm: dangerConfirm,
        // список стратегий: проверяется «не слетел ли выбор при перестройке»
        renderStrategies: renderStrategies,
        // узкие секции: проверяется, что при пустом списке карточка скрыта
        renderSections: renderSections,
        sectionOf: sectionOf,
        renderState: renderState,
        // Свои стратегии: импорт/экспорт/подбор фейка. Нужны для проверки в браузере:
        // без моста эти ветки иначе не запустить вовсе, и «кнопка молчит» не поймать.
        renderImportedBats: renderImportedBats,
        renderExportedBats: renderExportedBats,
        renderTuned: renderTuned,
        renderShared: renderShared,
        renderImportedConf: renderImportedConf,
        renderDeleted: renderDeleted,
        renderDuplicated: renderDuplicated,
        updateCustomButtons: updateCustomButtons,
        selectedStrategy: selectedStrategy,
        setTuneRunning: setTuneRunning,
        showTuneProgress: showTuneProgress,
        appendCustomLog: appendCustomLog,
        decodeBat: decodeBat,
        // карточка DNS: проверяется, что опасное состояние видно и кнопки
        // возвращаются из «Включаю…»
        renderSystemDns: renderSystemDns,
        // карточка службы: проверяется, что все четыре кнопки на месте
        renderService: renderService,
        renderHostsFixes: renderHostsFixes,
        renderHostsFixSaved: renderHostsFixSaved,
        renderHostsFixDeleted: renderHostsFixDeleted,
        renderDiagTargets: renderDiagTargets,
        // Результаты перебора стратегий: нужно проверять, что строка про
        // подтверждение победителя действительно появляется и говорит правду.
        renderTestResult: renderTestResult,
        // Паки исправлений: проверяем, что предупреждение и «что проверено»
        // видны до применения, а не прячутся в логе.
        renderFixPacks: renderFixPacks,
        plural: plural,
        renderServiceStale: renderServiceStale,
        renderServiceResult: renderServiceResult,
        // список фиксов hosts: проверяется, что наборы и счётчики видны
        renderHostsFixes: renderHostsFixes,
        // тема: проверяется «светлая и OLED включаются, тёмная снимает атрибут»
        applyTheme: applyTheme,
        // справка по релею: открывается без моста, чтобы проверять вёрстку
        openRelayHelp: openRelayHelp,
        closeRelayHelp: closeRelayHelp,
        // HTTP-прокси для программ: проверяется, что опасное состояние
        // «прописано, а прокси не работает» действительно показывается
        // плашкой, а не только пишется в лог.
        renderHttpProxy: renderHttpProxy,
        renderHttpProxyEnv: renderHttpProxyEnv,
        renderHttpProxyProbe: renderHttpProxyProbe,
        missingKeys: function () {
            // какие русские строки в разметке остались без перевода
            if (!i18nDict) return [];
            var out = [];
            var walker = document.createTreeWalker(document.body, NodeFilter.SHOW_TEXT, null);
            while (walker.nextNode()) {
                var node = walker.currentNode;
                var parent = node.parentNode;
                if (parent && (parent.nodeName === "SCRIPT" || parent.nodeName === "STYLE")) continue;
                var value = node.nodeValue;
                if (!value || !/[А-Яа-яЁё]/.test(value)) continue;
                var key = value.replace(/\s+/g, " ").trim();
                if (!i18nDict[key]) out.push(key);
            }
            return out;
        }
    };
})();
