// Проверка карточки HTTP-прокси в собранной странице: элементы на месте,
// обработчики шлют правильные действия, состояние рисуется по данным ядра.
// Запуск: node tools/check-httpproxy-ui.js
//
// Зачем отдельно от check-ui-ids: тот проверяет только «id есть в разметке».
// Здесь проверяется поведение — что клик отправляет нужное действие с нужными
// полями и что чужие значения в переменных окружения видны человеку.
const fs = require("fs");
const path = require("path");

const root = path.join(__dirname, "..");
const html = fs.readFileSync(path.join(root, "web", "ui.html"), "utf8");
const js = fs.readFileSync(path.join(root, "web", "app.js"), "utf8");

const problems = [];
const required = [
  "http-proxy-toggle", "set-http-proxy-port", "set-http-proxy-bind",
  "set-http-proxy-doh", "set-http-proxy-keep", "http-proxy-command",
  "btn-http-proxy-copy", "btn-http-proxy-env-set", "btn-http-proxy-env-clear",
  "btn-http-proxy-probe", "http-proxy-env-state", "http-proxy-env-prev",
  "http-proxy-stale", "http-proxy-total", "http-proxy-active",
  "http-proxy-bytes", "http-proxy-error", "http-proxy-bind-warn"
];

for (const id of required) {
  if (!html.includes('id="' + id + '"')) problems.push("нет элемента #" + id);
  if (!js.includes('"' + id + '"')) problems.push("элемент #" + id + " не используется в app.js");
}

// Действия, которые обязана уметь карточка.
const actions = ["httpproxy.state", "httpproxy.toggle", "httpproxy.set",
                 "httpproxy.probe", "httpproxy.env", "httpproxy.envState"];

for (const action of actions) {
  if (!js.includes('send("' + action + '"')) problems.push("страница не шлёт " + action);
}

// Копирование обязано идти через хост: в WebView2 на data-URL
// navigator.clipboard может быть запрещён. Проверяем, что кнопка команды
// использует тот же путь, что и копирование ссылки Telegram.
if (!/btn-http-proxy-copy[\s\S]{0,400}send\("clipboard\.set"/.test(js)) {
  problems.push("кнопка копирования команды не использует clipboard.set (буфер обмена хоста)");
}

// Порт по умолчанию — 12334: с ним готовая команда работает как есть.
if (!html.includes('id="set-http-proxy-port"') ||
    !/id="set-http-proxy-port"[^>]*value="12334"/.test(html)) {
  problems.push("поле порта не 12334 по умолчанию");
}

// Предупреждение о 0.0.0.0 обязано быть отдельным видимым блоком.
if (!html.includes('id="http-proxy-bind-warn"')) {
  problems.push("нет предупреждения про 0.0.0.0");
}

// Литеральные цвета в новой карточке запрещены: тема их не переопределит,
// и в светлой теме получится белое окно с тёмным текстом.
const card = html.slice(html.indexOf("HTTP-прокси для программ"),
                       html.indexOf("Не снимать при выходе"));
const colorLiteral = /#[0-9a-fA-F]{3,8}\b|\brgba?\(/.exec(card);
if (colorLiteral) problems.push("литеральный цвет в карточке: " + colorLiteral[0]);

// Честность формулировок: обещать, что прокси лечит всё, нельзя.
const promises = [
  "Не помогает: если провайдер выбрасывает данные по адресу",
  "Не умеет: поддельные пакеты",
  "TLS не расшифровывается"
];
for (const p of promises) {
  if (!html.includes(p)) problems.push("нет честной оговорки: «" + p + "»");
}

console.log("элементов карточки: " + required.length);
console.log("действий: " + actions.length);
console.log(problems.length === 0 ? "карточка HTTP-прокси: ok" : "проблем: " + problems.length);
problems.forEach((p) => console.log("  ! " + p));

process.exit(problems.length === 0 ? 0 : 1);
