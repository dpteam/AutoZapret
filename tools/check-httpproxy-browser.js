// Проверка карточки HTTP-прокси в НАСТОЯЩЕМ браузере (headless Chrome).
//
// Зачем: статические проверки видят только текст разметки. Здесь страница
// реально загружается, boot() отрабатывает, и мы вызываем renderHttpProxy
// с подставными состояниями — ровно так, как это сделал бы мост. Заодно
// проверяется, что кнопки шлют правильные действия: именно этого не видно
// в исходниках, и именно из-за этого «кнопка не работает».
//
//   node tools/check-httpproxy-browser.js
//
// Файл страницы — артефакт в корне, в git не едет.
const fs = require("fs");
const os = require("os");
const path = require("path");
const { execFileSync } = require("child_process");

const root = path.join(__dirname, "..");

// 1. Собрать страницу так же, как сборка: тема и app.js внутри.
const html = fs.readFileSync(path.join(root, "web", "ui.html"), "utf8");
const theme = fs.readFileSync(path.join(root, "web", "theme.css"), "utf8");
const app = fs.readFileSync(path.join(root, "web", "app.js"), "utf8");

let page = html.replace("/*{{THEME}}*/", () => theme);
page = page.replace("//{{APP}}", () => app);

// 2. Подставной мост ДО app.js: иначе host === null, boot() уйдёт в ветку
//    «страница открыта вне WebView2», и половина обработчиков не навесится.
const stub =
    "<script>window.chrome={webview:{" +
    "postMessage:function(m){window.__sent=window.__sent||[];window.__sent.push(m);}," +
    "addEventListener:function(){},removeEventListener:function(){}}};</script>";

page = page.replace("<head>", "<head>" + stub);

const test = `
<script>
function el(id) { return document.getElementById(id); }
function shown(id) { var e = el(id); return !!e && e.style.display !== "none"; }

function assert(name, ok, detail) {
    el("test-output").textContent +=
        (ok ? "PASS " : "FAIL ") + name + (detail ? " :: " + detail : "") + "\\n";
}

function sent(action) {
    return (window.__sent || []).filter(function (m) { return m.action === action; });
}

window.addEventListener("load", function () { setTimeout(run, 60); });

function run() {
    if (!window.azDebug || !window.azDebug.renderHttpProxy) {
        el("test-output").textContent = "FAIL нет azDebug.renderHttpProxy\\n";
        return;
    }

    try {
        // ---- 1. работает, ничего не прописано
        azDebug.renderHttpProxy({
            enabled: true, running: true, port: 12334, bind: "127.0.0.1",
            desync: true, doh: true, total: 12, active: 2,
            bytesUpText: "1.0 КБ", bytesDownText: "2.0 КБ",
            hint: 'setx HTTPS_PROXY "http://127.0.0.1:12334"',
            lastError: "", error: "", stale: false, envSet: false,
            envHttps: "", envHttp: "", envNoProxy: "",
            prevHttps: "", prevHttp: "", prevNoProxy: "", keepOnExit: false
        });

        assert("включён — переключатель подсвечен",
            el("http-proxy-toggle").classList.contains("on"));
        assert("статус говорит «работает» и называет порт",
            el("http-proxy-status").textContent.indexOf("работает") >= 0 &&
            el("http-proxy-status").textContent.indexOf("12334") >= 0,
            el("http-proxy-status").textContent);
        assert("счётчик соединений", el("http-proxy-total").textContent === "12",
            el("http-proxy-total").textContent);
        assert("активных", el("http-proxy-active").textContent === "2");
        assert("байты вниз и вверх",
            el("http-proxy-bytes").textContent.indexOf("2.0 КБ") >= 0 &&
            el("http-proxy-bytes").textContent.indexOf("1.0 КБ") >= 0,
            el("http-proxy-bytes").textContent);
        assert("команда подставлена в блок",
            el("http-proxy-command").textContent.indexOf("setx HTTPS_PROXY") >= 0,
            el("http-proxy-command").textContent.slice(0, 30));
        assert("плашки «прописано, а не работает» нет", !shown("http-proxy-stale"));
        assert("прежнее значение не показано", !shown("http-proxy-env-prev"));
        assert("состояние: не прописано",
            el("http-proxy-env-state").textContent.indexOf("не прописано") >= 0,
            el("http-proxy-env-state").textContent);

        // ---- 2. выключен + ошибка запуска (порт занят)
        azDebug.renderHttpProxy({
            enabled: true, running: false, port: 12334, bind: "127.0.0.1",
            desync: false, doh: true, total: 0, active: 0,
            bytesUpText: "0", bytesDownText: "0",
            hint: "", lastError: "", error: "порт 12334 уже занят",
            stale: false, envSet: false, keepOnExit: false
        });

        assert("выключен — переключатель снят",
            !el("http-proxy-toggle").classList.contains("on"));
        assert("ошибка словами видна в статусе",
            el("http-proxy-status").textContent.indexOf("занят") >= 0,
            el("http-proxy-status").textContent);
        assert("ошибка в отдельной строке видна", shown("http-proxy-error"));

        // ---- 3. опасное состояние: прописано в систему, прокси не работает
        azDebug.renderHttpProxy({
            enabled: false, running: false, port: 12334, bind: "127.0.0.1",
            desync: false, doh: true, total: 0, active: 0,
            bytesUpText: "0", bytesDownText: "0",
            hint: "", lastError: "", error: "",
            stale: true, envSet: true, keepOnExit: false,
            envHttps: "http://127.0.0.1:12334", envHttp: "http://127.0.0.1:12334",
            envNoProxy: "localhost,127.0.0.1,::1"
        });

        assert("плашка «прописано, а не работает» показана", shown("http-proxy-stale"));
        assert("в плашке назван адрес",
            el("http-proxy-stale-addr").textContent.indexOf("12334") >= 0,
            el("http-proxy-stale-addr").textContent);
        assert("состояние: прописано в систему",
            el("http-proxy-env-state").textContent.indexOf("прописано") >= 0,
            el("http-proxy-env-state").textContent);
        assert("«Убрать» доступна, когда прописано",
            el("btn-http-proxy-env-clear").disabled === false);

        // ---- 4. чужое прежнее значение сохранено и показано
        azDebug.renderHttpProxy({
            enabled: true, running: true, port: 12334, bind: "127.0.0.1",
            desync: true, doh: true, total: 1, active: 0,
            bytesUpText: "0", bytesDownText: "0",
            hint: "", lastError: "", error: "",
            stale: false, envSet: true, keepOnExit: false,
            envHttps: "http://127.0.0.1:12334", envHttp: "http://127.0.0.1:12334",
            envNoProxy: "localhost,127.0.0.1,::1",
            prevHttps: "http://corp.example:3128",
            prevHttp: "http://corp.example:3128",
            prevNoProxy: "intranet.example"
        });

        assert("прежнее значение показано и обещает возврат",
            shown("http-proxy-env-prev") &&
            el("http-proxy-env-prev").textContent.indexOf("corp.example:3128") >= 0 &&
            el("http-proxy-env-prev").textContent.indexOf("вернётся") >= 0,
            el("http-proxy-env-prev").textContent);

        // ---- 5. адрес мёртвого прокси прописать нельзя
        azDebug.renderHttpProxyEnv({
            envSet: false, proxyRunning: false,
            prevHttps: "", prevHttp: "", prevNoProxy: ""
        });
        assert("прокси не запущен — «Прописать» недоступна",
            el("btn-http-proxy-env-set").disabled === true);

        azDebug.renderHttpProxyEnv({
            envSet: false, proxyRunning: true,
            prevHttps: "", prevHttp: "", prevNoProxy: ""
        });
        assert("прокси работает — «Прописать» доступна",
            el("btn-http-proxy-env-set").disabled === false);

        // ---- 6. выбор 0.0.0.0 показывает предупреждение о локальной сети
        el("set-http-proxy-bind").value = "0.0.0.0";
        azDebug.renderHttpProxy({
            enabled: true, running: true, port: 12334, bind: "0.0.0.0",
            desync: true, doh: true, total: 0, active: 0,
            bytesUpText: "0", bytesDownText: "0",
            hint: "", lastError: "", error: "",
            stale: false, envSet: false, keepOnExit: false
        });
        assert("0.0.0.0 — предупреждение показано", shown("http-proxy-bind-warn"));

        el("set-http-proxy-bind").value = "127.0.0.1";
        azDebug.renderHttpProxy({
            enabled: true, running: true, port: 12334, bind: "127.0.0.1",
            desync: true, doh: true, total: 0, active: 0,
            bytesUpText: "0", bytesDownText: "0",
            hint: "", lastError: "", error: "",
            stale: false, envSet: false, keepOnExit: false
        });
        assert("127.0.0.1 — предупреждение скрыто", !shown("http-proxy-bind-warn"));

        // ---- 7. результат проверки прокси: оба исхода
        azDebug.renderHttpProxyProbe({ ok: true, ms: 42, message: "Прокси отвечает: 200 за 42 мс" });
        assert("успешная проверка видна",
            el("http-proxy-probe-state").textContent.indexOf("200") >= 0,
            el("http-proxy-probe-state").textContent);

        azDebug.renderHttpProxyProbe({
            ok: false, ms: 0, error: "на порту никто не слушает",
            message: "Проверка не прошла: на порту никто не слушает"
        });
        assert("неудачная проверка объясняет причину",
            el("http-proxy-probe-state").textContent.indexOf("никто не слушает") >= 0,
            el("http-proxy-probe-state").textContent);

        // ---- 8. копирование идёт через хост
        window.__sent = [];
        el("btn-http-proxy-copy").click();
        var copy = sent("clipboard.set");
        assert("«Копировать» шлёт clipboard.set с командой",
            copy.length === 1 && copy[0].text.indexOf("setx HTTPS_PROXY") >= 0,
            JSON.stringify(copy));

        // ---- 9. переключатель шлёт явный enabled
        window.__sent = [];
        el("http-proxy-toggle").click();
        var toggle = sent("httpproxy.toggle");
        assert("переключатель шлёт httpproxy.toggle с enabled",
            toggle.length === 1 && typeof toggle[0].enabled === "boolean",
            JSON.stringify(toggle));

        // ---- 10. «Прописать» и «Убрать» шлют httpproxy.env с РАЗНЫМ mode
        //
        // Проверяем именно mode, а не action: поле action транспорт затирает
        // именем действия, и «Убрать» молча превращалось бы в «Прописать».
        window.__sent = [];
        el("btn-http-proxy-env-set").disabled = false;
        el("btn-http-proxy-env-set").click();
        var envSetMsg = sent("httpproxy.env");
        assert("«Прописать в систему» шлёт mode=set",
            envSetMsg.length === 1 && envSetMsg[0].mode === "set",
            JSON.stringify(envSetMsg));

        window.__sent = [];
        el("btn-http-proxy-env-clear").disabled = false;
        el("btn-http-proxy-env-clear").click();
        var envClearMsg = sent("httpproxy.env");
        assert("«Убрать» шлёт mode=clear (а не set!)",
            envClearMsg.length === 1 && envClearMsg[0].mode === "clear",
            JSON.stringify(envClearMsg));

        // ---- 11. «Проверить» шлёт httpproxy.probe
        window.__sent = [];
        el("btn-http-proxy-probe").click();
        assert("«Проверить» шлёт httpproxy.probe",
            sent("httpproxy.probe").length === 1, JSON.stringify(sent("httpproxy.probe")));

        // ---- 12. плашка: кнопки ведут на включение и на снятие
        window.__sent = [];
        el("http-proxy-stale").style.display = "";
        el("btn-http-proxy-stale-on").click();
        assert("плашка: «Включить прокси» шлёт toggle enabled=true",
            sent("httpproxy.toggle").length === 1 && sent("httpproxy.toggle")[0].enabled === true,
            JSON.stringify(sent("httpproxy.toggle")));

        window.__sent = [];
        el("btn-http-proxy-stale-clear").click();
        assert("плашка: «Убрать» шлёт mode=clear",
            sent("httpproxy.env").length === 1 && sent("httpproxy.env")[0].mode === "clear",
            JSON.stringify(sent("httpproxy.env")));

    } catch (e) {
        el("test-output").textContent += "FAIL исключение :: " + e.message + "\\n";
    }
}
</script>
`;

page = page.replace("</body>", test + '<pre id="test-output"></pre></body>');

// 3. Прогнать headless Chrome и прочитать результат из DOM.
//
// Страница пишется во ВРЕМЕННЫЙ каталог, а не в корень репозитория, и
// удаляется в finally. Раньше файл оставался в корне, и `git add -A`
// затягивал его в коммит — ровно та же грабля, что с сообщением коммита.
// Убирать надо и при падении браузера: иначе мусор копится от прогона
// к прогону, и однажды его заметят в релизном архиве.
const candidates = [
    "C:\\Program Files\\Google\\Chrome\\Application\\chrome.exe",
    "C:\\Program Files (x86)\\Microsoft\\Edge\\Application\\msedge.exe"
];

const browser = candidates.find((p) => fs.existsSync(p));

if (!browser) {
    console.log("[skip] нет Chrome/Edge — проверка в браузере пропущена");
    process.exit(0);
}

const target = path.join(os.tmpdir(), "autozapret-httpproxy-test-" + process.pid + ".html");

let out;

try {
    fs.writeFileSync(target, page, "utf8");

    out = execFileSync(browser, [
        "--headless=new",
        "--disable-gpu",
        "--no-sandbox",
        "--virtual-time-budget=5000",
        "--dump-dom",
        "file:///" + target.replace(/\\/g, "/")
    ], { encoding: "utf8", maxBuffer: 64 * 1024 * 1024, timeout: 90000 });
} finally {
    try { fs.unlinkSync(target); } catch { }
}

const m = out.match(/<pre id="test-output">([\s\S]*?)<\/pre>/);

if (!m) {
    console.error("нет блока с результатом — страница не догрузилась");
    process.exit(1);
}

const text = m[1]
    .replace(/&lt;/g, "<").replace(/&gt;/g, ">").replace(/&amp;/g, "&")
    .replace(/&quot;/g, '"');

const lines = text.split("\n").filter((l) => l.trim().length > 0);
const failed = lines.filter((l) => l.indexOf("FAIL") === 0);

console.log(lines.join("\n"));
console.log("");
console.log("проверок: " + lines.length + ", провалов: " + failed.length);

process.exit(failed.length === 0 && lines.length > 0 ? 0 : 1);
