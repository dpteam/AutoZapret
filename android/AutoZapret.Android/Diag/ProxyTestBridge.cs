using System;
using System.Diagnostics;
using System.Threading;
using AutoZapret.Proxy;
using Org.Json;

namespace AutoZapret.Android.Diag
{
    /// <summary>Тот же запрос и проверка ответа, что в диагностике Windows.</summary>
    internal static class ProxyTestBridge
    {
        /// <summary>DC по умолчанию: 2 — тот, через который ходит большинство клиентов.</summary>
        private const int DefaultDc = 2;

        /// <summary>
        /// 1 = проверка уже идёт. Два одновременных запроса не просто дублируют
        /// работу: каждый занимает соединение прокси и маршрут к Telegram, и
        /// второй замер врёт в сторону «не дошло».
        /// </summary>
        private static int _running;

        /// <summary>
        /// Взяли действие — обязаны отправить результат. Не взяли — вернуть false.
        /// </summary>
        public static bool Handle(MainActivity owner, string action, JSONObject msg)
        {
            if (!string.Equals(action, "proxy.test", StringComparison.Ordinal)) return false;

            int dc = msg != null ? msg.OptInt("dc", DefaultDc) : DefaultDc;

            // Ноль и отрицательное число — это не «проверь DC 0», а пустое поле
            // в интерфейсе. Допустимые DC — 1..5 (у Telegram их пять).
            if (dc < 1 || dc > 5) dc = DefaultDc;

            if (Interlocked.CompareExchange(ref _running, 1, 0) != 0)
            {
                // Молча проигнорировать — значит оставить кнопку в «…».
                owner.EmitLog("PROXY: проверка уже идёт — повторный запрос отклонён");
                Fail(owner, action, "проверка уже идёт", 0, 0, false);
                return true;
            }

            // Приведение к ThreadStart обязательно: без него анонимный делегат
            // неоднозначен между ThreadStart и ParameterizedThreadStart (CS0121).
            Thread thread = new Thread((ThreadStart)delegate { Run(owner, action, dc); })
            {
                IsBackground = true,
                Name = "proxy-test"
            };

            try
            {
                thread.Start();
            }
            catch (Exception ex)
            {
                // Поток не поднялся — это тоже терминальный исход, а не тишина.
                Interlocked.Exchange(ref _running, 0);
                owner.EmitLog("PROXY: поток проверки не запустился — " + ex.GetType().Name);
                Fail(owner, action, "не удалось запустить проверку: " + ex.Message, 0, 0, false);
            }

            return true;
        }

        // ------------------------------------------------------------- прогон

        private static void Run(MainActivity owner, string action, int dc)
        {
            Stopwatch watch = Stopwatch.StartNew();

            int port = 0;
            bool viaSocks = false;
            string answer = "";
            string error = "";

            try
            {
                port = TgProxyHost.Port;

                // Секрет берём здесь же, но никуда не печатаем: это ключ.
                string secretHex = TgProxyHost.Secret;

                // Точного адреса апстрима снаружи прокси не видно (он живёт в
                // приватном поле `TgProxyServer`). Честный доступный признак —
                // «обход поднят»: именно в этом состоянии сервис передаёт
                // прокси локальный SOCKS5 (`ZapretVpnService.UpstreamForTg`),
                // а без обхода апстрим пустой и прокси ходит напрямую.
                viaSocks = ZapretVpnService.IsRunning;

                if (!TgProxyHost.IsRunning || port <= 0)
                {
                    error = "прокси не запущен";
                }
                else if (secretHex == null || secretHex.Length != 32)
                {
                    error = "секрет прокси не создан — включите прокси заново";
                }
                else
                {
                    owner.EmitLog("PROXY: сквозная проверка 127.0.0.1:" + port +
                                  " (DC " + dc + ", " + (viaSocks ? "через обход" : "напрямую") + ")");

                    error = TelegramRoundtrip.Check(port, secretHex, dc);
                    if (error == null) answer = TelegramRoundtrip.Answer;
                }
            }
            catch (Exception ex)
            {
                // Исключение внутри потока не должно уносить ответ с собой:
                // снаружи это выглядело бы как «нажал и ничего».
                answer = "";
                error = ex.GetType().Name + ": " + ex.Message;
            }
            finally
            {
                Interlocked.Exchange(ref _running, 0);
            }

            watch.Stop();

            bool ok = answer.Length > 0;

            if (ok) error = "";

            try
            {
                if (ok)
                {
                    owner.EmitLog("PROXY: Telegram ответил " + answer + " · " +
                                  watch.ElapsedMilliseconds + " мс · порт " + port);
                }
                else
                {
                    owner.EmitLog("PROXY: сквозная проверка не прошла — " + error +
                                  (port > 0 ? " · порт " + port : ""));
                }

                JSONObject payload = new JSONObject();
                payload.Put("ok", ok);
                payload.Put("ms", (int)watch.ElapsedMilliseconds);
                payload.Put("viaSocks", viaSocks);
                payload.Put("port", port);
                payload.Put("answer", answer);
                payload.Put("error", error);

                owner.EmitResult(action, payload);
            }
            catch
            {
                // Экран уже мог быть уничтожен (человек закрыл приложение).
                // Отправлять больше некуда, и падать здесь незачем.
            }
        }

        // ---------------------------------------------------------- отказы

        /// <summary>
        /// Терминальное сообщение об отказе. Не бросает: вызывается и из catch,
        /// и второе исключение здесь уронило бы поток без ответа.
        /// </summary>
        private static void Fail(MainActivity owner, string action, string reason,
                                 int port, int elapsedMs, bool viaSocks)
        {
            try
            {
                JSONObject payload = new JSONObject();
                payload.Put("ok", false);
                payload.Put("ms", elapsedMs);
                payload.Put("viaSocks", viaSocks);
                payload.Put("port", port);
                payload.Put("answer", "");
                payload.Put("error", reason);

                owner.EmitResult(action, payload);
            }
            catch
            {
            }
        }
    }
}
