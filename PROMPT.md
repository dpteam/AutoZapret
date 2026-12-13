# PROMPT.md — бриф AutoZapret

> Живой документ. Обновляется по мере решений. Полный план — [`ROADMAP.md`](ROADMAP.md),
> правила — [`AGENTS.md`](AGENTS.md), для пользователя — [`README.md`](README.md).

---

## Что делаем

GUI «всё-в-одном» для обхода DPI на Windows:

1. **Обёртка над zapret** — `winws.exe` (zapret 1) и `winws2.exe` (zapret 2),
   со всеми стратегиями из Flowseal и Zapret-Manager, плюс автоподбор.
2. **Свой Telegram WS-прокси** — замена `tg-ws-proxy` на C#, внутри того же процесса.
3. **Трей** — закрытие окна сворачивает в трей, быстрый вкл/выкл, выход только из трея.
4. **Менеджер списков и фейков** — hostlist/ipset/hosts + библиотека `.bin`-payload'ов.

**Задача со звёздочкой (самый конец):** свой аналог zapret с поддержкой его конфигов —
см. `ROADMAP.md` §P10.

---

## Стек (не меняется)

| | |
|---|---|
| Язык | C# |
| Рантайм | **.NET 9** (`net9.0-windows`), **x64**, self-contained single-file |
| UI | **WebView2** (HTML+CSS+JS в ресурсах), WinForms-хост |
| Мост | `chrome.webview.postMessage` |
| Сборка | `build.cmd` (разработка) + `publish.cmd` (self-contained) |
| Трей | `NotifyIcon`, иконка с генерируемым оверлеем |

Форму проекта смотрим в `../NFSWorldServer2` — там уже решены: WebView2 в ресурсах,
`postMessage`-мост, `refs/` в `.gitignore`, `--selftest`.

**Windows 7/8.1 не поддерживаются:** .NET 9 требует Windows 10 1607+.

---

## Источники

### Конфиги и стратегии

- https://github.com/Flowseal/zapret-discord-youtube — **оба каталога**: 22 стратегии v1
  (ветка до тега `1.10.4`) и **27 стратегий v2** на `winws2` (тег `2.0.0`; 24 из них —
  `.bat` набора, ещё 3 — режимы `youtube_ws` из `service.bat`, которых отдельными
  файлами нет)
- https://github.com/SnAnVl/zapret-discord-youtube/tree/zapret2 — старый форк zapret2;
  источником v2 больше не является (отстал от Flowseal и не знает блобов `quic_google2/3`)
- https://github.com/StressOzz/Zapret-Manager — каталог v1-v10, Yv01-Yv33, Dv1-Dv17, Gv1-Gv4 + автоподбор

### Бинарники

- https://github.com/bol-van/zapret-win-bundle — `zapret-winws\winws.exe` (движок v1),
  `elevator.exe`, `killall.exe`, `windivert.filter\`
- https://github.com/Flowseal/zapret-discord-youtube — `bin\winws2.exe`, `lua\`,
  `cygwin1.dll`, `WinDivert.dll/.sys`, фейки `.bin`, `lists\`

Flowseal 26.11.2026 перешёл на zapret2 и удалил `winws.exe`, поэтому движок v1
берётся из бандла bol-van. `winws2.exe` и `lua\` обязаны быть из ОДНОГО архива:
`NFQWS2_COMPAT_VER` связывает exe и скрипты жёстко.

### Прокси

- https://github.com/Flowseal/tg-ws-proxy — протокол, который портируем

### Списки и hosts

- https://github.com/V3nilla/IPSets-For-Bypass-in-Russia — `ipset-all.txt` (33 336 CIDR), `exclude-domains.txt`
- https://info.dns.malw.link/hosts — hosts для объединения

### Идеи

- https://gitlab.com/klondike0x/fluxroute — **GPL-3.0: берём только идеи, код копировать нельзя**

### Локально в `refs/`

| | |
|---|---|
| `TLSpack/` | 1630 готовых фейков `.bin` по доменам, включая `whitelist/` |
| `_Add1/` | Go-генератор TLS/QUIC payload'ов (utls/uquic) — «станок» для фейков |
| `Zapret.ico` | иконка проекта |
| `photo_2026-11-04_00-39-47.jpg` | заметка про снятие QUIC Initial через Wireshark |

Будущие `_Add2`, `_Add3`… — складывать сюда же, разбирать и заносить в `docs/research/`.

---

## Текущий статус

- [x] Клонированы все источники в `refs/`
- [x] Проведено исследование → `docs/research/` (6 разборов, ~400 КБ)
- [x] Собран `ROADMAP.md` (P0-P12)
- [x] Создан `.git` + `.gitignore` + `.gitattributes` (`refs/`, `engine/`, `bin/`, `data/state/` исключены)
- [x] Первый коммит `7e471cd`
- [x] **P0 — фундамент** (окно + трей + настройки + логи + `--selftest`) — `RESULT: ok`
- [x] **P1 — движок zapret v1** (22 стратегии, парсер, запуск, базовая линия, перебор)
- [x] **P3 — списки и фейки** (менеджер, обновление, валидатор `.bin`, экран готовы)
- [x] **P2 — UI** (5 экранов, импорт доменов перетаскиванием, простой режим, скорость сети)
- [x] **P4 — диагностика** (probe / deep / перебор / 12 проверок / TCP16-20 / ZIP / счёт / пресеты)
- [x] **P5 — обновления** (движок + приложение + CI + SHA-256 + каналы + автопроверка)
- [~] **P6 — Telegram-прокси** (крипто + сервер + экран; в этой сети TCP до Telegram заблокирован)
- [x] **P7 — zapret2** (48 стратегий: 22 v1 + 26 v2 от Flowseal 2.0.0, переключатель движка, проверено вживую)
- [~] **P9 — полировка** (hosts-менеджер с умным дедупом и проверкой IP готов)
- [x] **P8 — оркестратор** (Thompson Sampling + Wilson, автопилот, статистика по сетям)
- [ ] P10 ⭐ — свой движок
- [ ] P11 ⭐ — Mihomo / Xray (комбайн)
- [ ] P12 ⭐ — Android-версия (самое последнее)

---

## Решения, которые уже приняты

| Вопрос | Решение |
|---|---|
| Запускать `.bat` или `winws` напрямую | **Напрямую**, с массивом аргументов. `.bat` — только импорт стратегий |
| Стратегии в коде или в данных | **В JSON** (`assets/strategies/*.json`), аргументы — массив токенов |
| `window.external` / COM-мост | **Нет.** Только `chrome.webview.postMessage` |
| «ИИ» через LLM | **Нет.** Thompson Sampling + эволюция, без провайдеров и ключей |
| Код FluxRoute | **Не копируем** — GPL-3.0. Только идеи |
| WinDivert внутрь exe | **Нет.** Отдельными файлами рядом (LGPLv3) |
| x86-сборка | **Нет.** Только x64 — 32-битного `winws` не существует |

---

## Открытые вопросы

1. **Тулчейн:** стоковый `csc.exe` (C# 5, без `?.`, `$""`, `nameof`) или `dotnet build`
   с `LangVersion=7.3` и `TargetFramework=net48` (SDK 9.0.320 установлен)?
2. **Движок в v1.0:** только zapret 1, или сразу оба?
3. **Бинарники:** шипить 58 МБ в инсталлятор или качать при первом запуске?
4. **Порт прокси:** 1443 (как у Flowseal) или другой?
5. **Fake-TLS (`ee`-секрет) в прокси:** нужен или только `dd`?
6. **Оркестратор (P8) в v1.0:** нужен или отложить?
7. **Язык UI:** только RU или RU+EN сразу?
8. **Брендинг:** `AutoZapret` + `refs/Zapret.ico` — фиксируем?
9. **Права:** всегда elevated или `asInvoker` + повышение на операции?
10. **Hosts-апдейтер:** отдельная вкладка или часть «Списков»?

---

## Правила работы

1. **Сначала читаем `docs/research/`**, потом пишем код. Там уже разобраны все грабли.
2. **Одна фаза — один коммит.** Не смешивать P1 и P2 в одном изменении.
3. **`build.cmd` должен быть зелёным** перед коммитом. `--selftest` → `RESULT: ok`.
4. **Все `.md` — UTF-8.** Все `.ps1` — **UTF-8 с BOM** (иначе PowerShell 5.1 ломается на кириллице).
5. **Никаких секретов в логах**, никаких приватных данных на публичных экранах.
6. **`refs/`, `engine/`, `bin/`, `data/state/` в git не попадают.**
7. **Новая фича = запись в `ROADMAP.md`** с чек-боксами, а не «сделал и забыл».
8. **Задавать вопросы**, а не догадываться. См. «Открытые вопросы» выше.
