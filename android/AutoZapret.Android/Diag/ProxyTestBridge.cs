using System;
using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Threading;
using AutoZapret.Proxy;
using Org.Json;

namespace AutoZapret.Android.Diag
{
    /// <summary>
    /// Сквозная проверка Telegram-прокси — обработчик `proxy.test`.
    ///
    /// ПОЧЕМУ НЕ «ПРОЦЕСС ЖИВ» И НЕ «HANDSHAKE OK»
    ///   Прокси отвечает клиенту 64 байтами своего init сразу после разбора
    ///   клиентского. Это доказывает только «мы умеем читать заголовок»: байты
    ///   взяты из нашего же буфера, до Telegram они не доходили. Проверка,
    ///   которая на этом останавливается, зелёная и при полностью нерабочем
    ///   маршруте — ровно так и было: «handshake принят, ответ 64 байта»,
    ///   а Telegram в это время висел на «Соединение…».
    ///
    /// ЧТО ДЕЛАЕМ ЗДЕСЬ
    ///   1. подключаемся к УЖЕ РАБОТАЮЩЕМУ прокси на `TgProxyHost.Port`
    ///      (не поднимаем свой: проверять надо тот, которым человек пользуется);
    ///   2. шлём obfuscated2 init с dd-тегом, как настоящий клиент Telegram;
    ///   3. шлём `req_pq_multi` — первый запрос любого клиента, ключ не нужен;
    ///   4. ждём `resPQ#05162463`.
    ///
    /// `resPQ` доказывает всю цепочку: разбор handshake, криптографию обоих
    /// направлений, нарезку на кадры, маршрут (свой релей или пул CfProxy) и
    /// сам Telegram. Всё, что короче, не доказывает ничего.
    ///
    /// Секрет прокси не попадает ни в журнал, ни в результат: он читается из
    /// `TgProxyHost.Secret` и живёт только в памяти этого метода.
    /// </summary>
    internal static class ProxyTestBridge
    {
        private const uint ReqPqMulti = 0xbe7e8ef1;
        private const uint ResPq = 0x05162463;

        /// <summary>DC по умолчанию: 2 — тот, через который ходит большинство клиентов.</summary>
        private const int DefaultDc = 2;

        /// <summary>Подключение к локальному порту: это петля, дольше ждать нечего.</summary>
        private const int ConnectTimeoutMs = 5000;

        /// <summary>
        /// Ожидание ответа Telegram. Прокси сам перебирает маршруты (релей,
        /// пул CfProxy, прямой), и на плохой сети это занимает десятки секунд —
        /// таймаут меньше давал бы ложное «не работает».
        /// </summary>
        private const int ReadTimeoutMs = 45000;

        private const int WriteTimeoutMs = 20000;

        /// <summary>Потолок длины кадра MTProto: защита от мусора вместо длины.</summary>
        private const int MaxFrame = 4 * 1024 * 1024;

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

                    answer = Roundtrip(port, secretHex, dc, out error);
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

        // -------------------------------------------------- сквозной запрос

        /// <summary>
        /// Клиент -> наш прокси -> (релей / пул CfProxy / напрямую) -> Telegram.
        /// Возвращает имя конструктора ответа (`resPQ#05162463`) или пустую
        /// строку, а причину отказа кладёт в `error`.
        /// </summary>
        private static string Roundtrip(int port, string secretHex, int dc, out string error)
        {
            error = "";

            byte[] secret = TgProxyServer.ParseSecret(secretHex);

            if (secret == null)
            {
                error = "секрет не разобран (нужно 32 hex-символа)";
                return "";
            }

            byte[] init = BuildClientInit(secret, dc);
            TcpClient client = new TcpClient();

            try
            {
                client.NoDelay = true;

                if (!TryConnect(client, port))
                {
                    error = "прокси не принимает соединение на 127.0.0.1:" + port;
                    return "";
                }

                client.ReceiveTimeout = ReadTimeoutMs;
                client.SendTimeout = WriteTimeoutMs;

                NetworkStream stream = client.GetStream();

                stream.Write(init, 0, init.Length);
                stream.Flush();

                string why;

                // ---- 1. init от прокси
                byte[] serverInit = ReadExact(stream, 64, out why);

                if (serverInit == null)
                {
                    // Сюда приходит и «handshake отклонён» (прокси закрывает
                    // молча), и «не смог дойти до Telegram»: до ответа клиенту
                    // прокси уже открывает апстрим, и его отказ виден только так.
                    error = "прокси закрыл соединение на handshake (" + why + ")";
                    return "";
                }

                string tag;
                int gotDc;

                if (!ReadServerInit(serverInit, out tag, out gotDc))
                {
                    error = "init прокси не разобран";
                    return "";
                }

                if (tag != "dddddddd")
                {
                    error = "прокси объявил тег " + tag +
                            " вместо dddddddd — Telegram разберёт поток другим форматом длины";
                    return "";
                }

                // ---- 2. настоящий запрос
                byte[] key = MtProtoHandshake.DeriveKey(Slice(init, 8, 32), secret);
                byte[] iv = Slice(init, 40, 16);

                byte[] packet = BuildReqPq();

                using (AesCtr toProxy = new AesCtr(key, iv))
                {
                    // Первые 64 байта keystream уже израсходованы самим init.
                    toProxy.Skip(MtProtoHandshake.HandshakeLen);
                    toProxy.Transform(packet, 0, packet.Length);
                }

                stream.Write(packet, 0, packet.Length);
                stream.Flush();

                // ---- 3. ответ
                //
                // Поток от прокси зашифрован ключом клиента, поэтому длину кадра
                // нельзя читать из сырых байтов: сначала расшифровка. Именно на
                // этом спотыкался и сам тест — он брал четыре зашифрованных
                // байта за длину и объявлял «не тот формат» там, где всё верно.
                byte[] rev = new byte[48];

                for (int i = 0; i < 48; i++)
                    rev[i] = init[8 + 47 - i];

                byte[] downKey = MtProtoHandshake.DeriveKey(Slice(rev, 0, 32), secret);
                byte[] downIv = Slice(rev, 32, 16);

                using (AesCtr fromProxy = new AesCtr(downKey, downIv))
                {
                    byte[] header = ReadExact(stream, 4, out why);

                    if (header == null)
                    {
                        error = "ответа нет (" + why +
                                "): данные не дошли до Telegram или ответ не вернулся";
                        return "";
                    }

                    fromProxy.Transform(header, 0, 4);

                    int frameLen = (header[0] | (header[1] << 8) |
                                    (header[2] << 16) | (header[3] << 24)) & 0x7FFFFFFF;

                    if (frameLen <= 0 || frameLen > MaxFrame)
                    {
                        error = "неправдоподобная длина ответа: " + frameLen;
                        return "";
                    }

                    byte[] body = ReadExact(stream, frameLen, out why);

                    if (body == null)
                    {
                        error = "ответ оборвался на " + frameLen + " Б (" + why + ")";
                        return "";
                    }

                    fromProxy.Transform(body, 0, body.Length);

                    // Тело ответа — незашифрованное MTProto-сообщение:
                    //   auth_key_id(8) + msg_id(8) + length(4) + body
                    // Конструктор лежит в теле сообщения, то есть на 20.
                    if (body.Length < 24)
                    {
                        error = "ответ короче заголовка MTProto: " + body.Length + " Б";
                        return "";
                    }

                    uint ctor = (uint)(body[20] | (body[21] << 8) |
                                       (body[22] << 16) | (body[23] << 24));

                    if (ctor == ResPq) return "resPQ#05162463";

                    error = "ответ разобран, но конструктор 0x" + ctor.ToString("x8") +
                            " вместо resPQ (0x05162463)";
                    return "";
                }
            }
            catch (Exception ex)
            {
                error = Describe(ex);
                return "";
            }
            finally
            {
                try { client.Close(); } catch { }
            }
        }

        /// <summary>
        /// Подключение с таймаутом. `TcpClient.Connect` на недоступном адресе
        /// может висеть десятки секунд, а нам нужен ответ за секунды.
        /// </summary>
        private static bool TryConnect(TcpClient client, int port)
        {
            IAsyncResult ar = client.BeginConnect(IPAddress.Loopback, port, null, null);

            if (!ar.AsyncWaitHandle.WaitOne(ConnectTimeoutMs))
            {
                // Недостроенное соединение надо закрыть: иначе оно висит
                // в SYN_SENT и держит дескриптор.
                try { client.Close(); } catch { }
                return false;
            }

            try
            {
                client.EndConnect(ar);
                return true;
            }
            catch
            {
                return false;
            }
        }

        /// <summary>
        /// Причина отказа словами. Имя класса исключения человеку ничего не
        /// говорит: «TaskCanceledException» не отвечает на вопрос, ждать,
        /// менять маршрут или звонить провайдеру.
        /// </summary>
        private static string Describe(Exception ex)
        {
            SocketException se = ex as SocketException;

            if (se == null && ex.InnerException != null)
                se = ex.InnerException as SocketException;

            if (se != null)
            {
                switch (se.SocketErrorCode)
                {
                    case SocketError.TimedOut:
                        return "таймаут: ответа нет за " + (ReadTimeoutMs / 1000) + " с";

                    case SocketError.ConnectionRefused:
                        return "порт закрыт — прокси не слушает";

                    case SocketError.ConnectionReset:
                        return "соединение сброшено";

                    case SocketError.NetworkUnreachable:
                    case SocketError.HostUnreachable:
                        return "сеть недоступна";
                }
            }

            return ex.GetType().Name + ": " + ex.Message;
        }

        /// <summary>
        /// Прочитать ровно `count` байт. null — не дочитали, причина в `why`:
        /// «закрыто» и «таймаут» чинятся по-разному, и путать их нельзя.
        /// </summary>
        private static byte[] ReadExact(NetworkStream stream, int count, out string why)
        {
            why = "";

            byte[] buffer = new byte[count];
            int read = 0;

            try
            {
                while (read < count)
                {
                    int n = stream.Read(buffer, read, count - read);

                    if (n <= 0)
                    {
                        why = "закрыто после " + read + " Б из " + count;
                        return null;
                    }

                    read += n;
                }

                return buffer;
            }
            catch (Exception ex)
            {
                why = Describe(ex);
                return null;
            }
        }

        // -------------------------------------------------------- init и запрос

        /// <summary>
        /// Расшифровать хвост init прокси: там тег протокола и DC.
        ///
        /// Ключ — из prekey||iv самого init, секрет не нужен: это наш init,
        /// и он не зависит от секрета клиента.
        /// </summary>
        private static bool ReadServerInit(byte[] serverInit, out string tag, out int dc)
        {
            tag = "";
            dc = 0;

            try
            {
                byte[] key = Slice(serverInit, 8, 32);
                byte[] iv = Slice(serverInit, 40, 16);

                byte[] tail = Slice(serverInit, 56, 8);

                using (AesCtr ctr = new AesCtr(key, iv))
                {
                    ctr.Skip(56);
                    ctr.Transform(tail, 0, 8);
                }

                tag = MtProtoHandshake.Hex(tail, 0, 4);
                dc = tail[4] | (tail[5] << 8);

                if (dc > 32767) dc -= 65536;

                return true;
            }
            catch
            {
                return false;
            }
        }

        /// <summary>
        /// 64-байтовый init как у клиента Telegram: dd-тег, DC в хвосте.
        ///
        /// Собрано здесь, а не взято из `TgProxyProbe`, по двум причинам:
        /// там помощники приватные, и там же `Run` поднимает СВОЙ прокси на
        /// свободном порту. Проверять надо работающий — иначе «прокси
        /// работает» будет означать «свежесобранный прокси на этой машине
        /// работает», а человек пользуется другим экземпляром.
        /// </summary>
        private static byte[] BuildClientInit(byte[] secret, int dc)
        {
            byte[] init = new byte[64];

            using (RandomNumberGenerator rng = RandomNumberGenerator.Create())
                rng.GetBytes(init);

            byte[] key = MtProtoHandshake.DeriveKey(Slice(init, 8, 32), secret);
            byte[] iv = Slice(init, 40, 16);

            byte[] tail = new byte[8];
            Buffer.BlockCopy(MtProtoHandshake.TagPadded, 0, tail, 0, 4);
            tail[4] = (byte)(dc & 0xFF);
            tail[5] = (byte)((dc >> 8) & 0xFF);

            using (AesCtr ctr = new AesCtr(key, iv))
            {
                ctr.Skip(56);
                ctr.Transform(tail, 0, 8);
            }

            Buffer.BlockCopy(tail, 0, init, 56, 8);
            return init;
        }

        /// <summary>
        /// `req_pq_multi` в intermediate-формате.
        ///
        /// Незашифрованное MTProto-сообщение: auth_key_id = 0, message_id,
        /// длина, тело. Ключ не нужен — это первый запрос рукопожатия, его
        /// шлёт любой клиент до авторизации.
        /// </summary>
        private static byte[] BuildReqPq()
        {
            byte[] nonce = new byte[16];

            using (RandomNumberGenerator rng = RandomNumberGenerator.Create())
                rng.GetBytes(nonce);

            byte[] body = new byte[20];
            WriteUInt32(body, 0, ReqPqMulti);
            Buffer.BlockCopy(nonce, 0, body, 4, 16);

            byte[] msg = new byte[20 + body.Length];

            // auth_key_id = 0 — 8 байт нулей уже на месте
            ulong msgId = ((ulong)DateTimeOffset.UtcNow.ToUnixTimeSeconds()) << 32;

            WriteUInt64(msg, 8, msgId);
            WriteUInt32(msg, 16, (uint)body.Length);
            Buffer.BlockCopy(body, 0, msg, 20, body.Length);

            byte[] framed = new byte[4 + msg.Length];
            WriteUInt32(framed, 0, (uint)msg.Length);
            Buffer.BlockCopy(msg, 0, framed, 4, msg.Length);

            return framed;
        }

        private static void WriteUInt32(byte[] buffer, int offset, uint value)
        {
            buffer[offset] = (byte)(value & 0xFF);
            buffer[offset + 1] = (byte)((value >> 8) & 0xFF);
            buffer[offset + 2] = (byte)((value >> 16) & 0xFF);
            buffer[offset + 3] = (byte)((value >> 24) & 0xFF);
        }

        private static void WriteUInt64(byte[] buffer, int offset, ulong value)
        {
            for (int i = 0; i < 8; i++)
                buffer[offset + i] = (byte)((value >> (i * 8)) & 0xFF);
        }

        private static byte[] Slice(byte[] source, int offset, int count)
        {
            byte[] result = new byte[count];
            Buffer.BlockCopy(source, offset, result, 0, count);
            return result;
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
