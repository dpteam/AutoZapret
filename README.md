<div align="center">

<picture>
  <source media="(prefers-color-scheme: dark)" srcset="assets/logo.png">
  <img src="assets/logo-mark.png" alt="AutoZapret" width="128" height="128">
</picture>

# AutoZapret

**Обход блокировок для Windows одним окном.**

zapret внутри, Telegram-прокси рядом, `.bat`-магии снаружи.

[![Windows](https://img.shields.io/badge/Windows-10%20(1607%2B)%20%7C%2011-0078D6?style=flat-square&logo=windows&logoColor=white)](#требования)
[![.NET](https://img.shields.io/badge/.NET-self--contained-512BD4?style=flat-square&logo=dotnet&logoColor=white)](#требования)
[![Лицензия](https://img.shields.io/badge/лицензия-MIT-00D68F?style=flat-square)](#лицензии)
[![Стратегий](https://img.shields.io/badge/стратегий-154-55AAFF?style=flat-square)](#что-внутри)
[![CI](https://img.shields.io/badge/CI-26%2F26-00D68F?style=flat-square)](#разработка)

</div>

---

> **Это не VPN.** AutoZapret не меняет ваш IP и не отправляет трафик через чужой сервер.
> Он обходит систему глубокого анализа трафика (DPI) — ровно как [zapret](https://github.com/bol-van/zapret).
> Никаких подписок, аккаунтов и серверов.

---

## Быстрый старт

**Установщик** — для большинства людей:

1. Скачайте `AutoZapret-<версия>-setup.exe` из [последнего релиза](https://github.com/dpteam/AutoZapret/releases/latest).
2. Запустите — права администратора для установки не нужны.
3. Откройте **AutoZapret** из меню «Пуск».
4. Нажмите **⏻ Включить обход** и подтвердите UAC — движку нужен драйвер WinDivert.
5. Откройте YouTube или Discord.

**Портативный архив** — без установки:

1. Скачайте `AutoZapret-portable.zip` и распакуйте в папку без пробелов, например `C:\AutoZapret`.
2. Правый клик по `AutoZapret.exe` → **Запуск от имени администратора**.
3. Нажмите **⏻ Включить обход**.

Не работает? **Диагностика → Подобрать стратегию** — программа переберёт стратегии
именно на вашей сети.

---

## Что внутри

| | Возможность | Коротко |
|---|---|---|
| 🛡 | **Обход DPI** | 154 стратегии для zapret 1 и 27 для zapret 2: Flowseal, StressOzz, Zapret-Mods, DNS GANWO и наши узкие секции YouTube / Discord |
| 🧠 | **Автоподбор** | Перебирает стратегии на вашей сети (галочки по категориям, подкатегориям или отдельным стратегиям), запоминает победителя и не повторяет провалы. Сторож следит за деградацией: пауза, потолок в час, проверка результата |
| ✈️ | **Telegram-прокси** | MTProto-over-WebSocket внутри процесса — Telegram работает без VPN. Адрес, порт (с подбором свободного) и секрет меняются прямо на экране **Telegram**; запоминает маршруты, резолвит имена через DoH, ловит мёртвый апстрим за 10 с |
| 🧪 | **Фейки** | Ручной QUIC-фейк, генератор TLS/QUIC по домену, съём настоящих TLS/QUIC с сайтов и проверка «фейк → доступные сайты» |
| ⚙️ | **Движки** | zapret 1 (`winws`), zapret 2 (`winws2` + Lua) и свой движок на WinDivert |
| 📋 | **Списки и hosts** | Обновление ipset и hostlist одной кнопкой; записи hosts — на экране **Исправления и hosts**: наборы, редактор файла и источники рядом, видно, что попадёт в файл |
| 🚀 | **Первый запуск** | Подсказка на главной: включить DoH в браузерах и DNS для всех программ, затем HTTP-прокси для программ и Telegram-прокси |
| 🔍 | **Диагностика** | 14 проверок, тип блокировки вместо «открылось / нет», тест обрыва на 16–20 КБ, DNS-подмены |
| 🎨 | **Интерфейс** | Тёмная и светлая темы, WebView2, без системных окон WinForms |

---

## Первый запуск: что стоит знать

**Обход уже покрывает популярные сайты.** В личном списке доменов
(**Списки → «Мои домены»**) лежат RuTracker, MEGA, Gofile, SoundCloud,
Hugging Face и другие — они работают сразу.

**TCP timestamps.** Если выбрана стратегия с меткой `ts` и сайты не открываются,
включите один раз в терминале от администратора:

```powershell
netsh int tcp set global timestamps=enabled
```

**Антивирус может ругаться на `WinDivert64.sys`.** Это драйвер перехвата, а не
вирус. Добавьте папку AutoZapret в исключения или отключите проверку PUA.
Подписанного сертификата у драйвера нет — это ограничение WinDivert.

**Поменяли стратегию, а обход идёт по старой?** Служба Windows читает настройки
только при старте: **Главная → Служба Windows → Перезапустить**.

**Обновление движка не может заменить `WinDivert64.sys`** («файл занят»)? Драйвер
держит служба `WinDivert`, поэтому файл и не освобождается. В **Настройки →
Драйвер WinDivert** есть **Переустановить**: служба останавливается и удаляется,
затем создаётся заново уже из файла рядом с движком. То же из консоли
администратора: `AutoZapret.exe --windivert reinstall` (есть ещё `install`,
`uninstall`, `status`).

---

## Есть вопрос

| Что нужно | Куда смотреть |
|---|---|
| Подробная инструкция, стратегии, фейки, hosts, DNS, Telegram- и HTTP-прокси | [docs/reference.md](docs/reference.md) |
| Android и Android TV | [android/README.md](android/README.md) |
| Linux (nfqws, тот же интерфейс в браузере) | [docs/reference.md#linux](docs/reference.md#linux) |
| План и история проекта | [ROADMAP.md](ROADMAP.md) |

---

## Требования

- **Windows 10 (1607+) или Windows 11, x64** — Windows 7/8.1 не поддерживаются
- **.NET устанавливать не нужно** — он уже внутри exe
- **Microsoft Edge WebView2 Runtime** — есть в Windows 11; для Windows 10
  [скачать здесь](https://go.microsoft.com/fwlink/p/?LinkId=2124703)
- **Права администратора** — без них WinDivert не перехватывает пакеты

---

## Разработка

```bat
build.cmd                                  :: быстрая сборка (нужен .NET 9 SDK)
publish.cmd                                :: self-contained single-file (~48 МБ)
powershell -File tools\ci-local.ps1        :: полный локальный CI (+артефакт)
AutoZapret.exe --selftest                  :: проверки, пишет selftest.txt
```

Правило проекта: не коммитить, если `tools\ci-local.ps1` не зелёный.
Подробности — [docs/reference.md#разработка](docs/reference.md#сборка-из-исходников).

---

## Лицензии

AutoZapret — **MIT**. В основе — [zapret](https://github.com/bol-van/zapret) (MIT)
и [zapret-win-bundle](https://github.com/bol-van/zapret-win-bundle) (MIT),
стратегии — [Flowseal](https://github.com/Flowseal/zapret-discord-youtube) и
[StressOzz](https://github.com/StressOzz/Zapret-Manager) (MIT).
[WinDivert](https://github.com/basil00/Divert) (LGPL-3.0) поставляется отдельными
файлами и не встраивается в exe.

Полный список — [docs/reference.md#лицензии-и-авторы](docs/reference.md#лицензии-и-авторы).
Код FluxRoute (GPL-3.0) не копировался — только идеи и переосмысленная реализация.
