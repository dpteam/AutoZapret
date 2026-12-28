using System;
using System.Collections.Generic;
using System.Net.Sockets;
using System.Security.Cryptography;
using AutoZapret.Proxy;

namespace AutoZapret.Diag
{
    /// <summary>Проверка Telegram через временный локальный прокси или напрямую через WS.</summary>
    public static class TgProxyProbe
    {
        public static int Run(string[] args)
        {
            int dc = 2;
            bool cfProxy = true;
            bool media = false;
            string socks = "";

            for (int i = 0; i < args.Length; i++)
            {
                if (string.Equals(args[i], "--tg-roundtrip", StringComparison.OrdinalIgnoreCase) &&
                    i + 1 < args.Length)
                {
                    if (!args[i + 1].StartsWith("--", StringComparison.Ordinal)) int.TryParse(args[i + 1], out dc);
                }

                if (string.Equals(args[i], "--no-cfproxy", StringComparison.OrdinalIgnoreCase))
                    cfProxy = false;

                // Медиа-DC: тот же протокол, но в obfuscated2-init номер DC
                // отрицательный. Прокси выбирает другой домен (`kwsN-1`), и
                // заливка файлов идёт именно этим путём — проверять его
                // отдельно от обычного чата обязательно.
                if (string.Equals(args[i], "--media", StringComparison.OrdinalIgnoreCase))
                    media = true;

                // Апстрим через внешний SOCKS5.
                //
                // Нужен, чтобы прогнать НАШ код по тому же пути, что у телефона
                // (там обход — это локальный SOCKS5), не пересобирая APK. Без
                // этого «на ПК работает, на телефоне нет» остаётся загадкой:
                // различий два — сеть и платформа, и разделить их нечем.
                if (string.Equals(args[i], "--socks", StringComparison.OrdinalIgnoreCase) &&
                    i + 1 < args.Length)
                {
                    socks = args[i + 1];
                }
            }

            Console.WriteLine("== сквозная проверка Telegram-прокси (DC " + dc +
                              (media ? ", media" : "") + ") ==");
            Console.WriteLine("   локальный прокси · резерв CfProxy: " + (cfProxy ? "включён" : "выключен"));
            string error = TelegramRoundtrip.Temporary(media ? -dc : dc, null, cfProxy, socks);
            Console.WriteLine(error == null ? "  [ok]   получен " + TelegramRoundtrip.Answer + ", nonce совпадает" : "  [FAIL] " + error);
            return error == null ? 0 : 1;
        }

        /// <summary>
        /// Проверить ТОЛЬКО транспорт: Socks5Client -> TLS -> WsClient -> init -> req_pq.
        ///
        /// Зачем отдельно от `--tg-roundtrip`. Тот проверяет всё сразу, и когда
        /// он красный, непонятно, где искать: в нашем прокси, в WS-клиенте или
        /// в SOCKS5. Здесь ровно один слой, и его ответ однозначен.
        /// </summary>
        public static int RunWsDirect(string[] args)
        {
            string socks = "";
            string domain = "pclead.co.uk";
            int dc = 2;

            for (int i = 0; i < args.Length; i++)
            {
                if (string.Equals(args[i], "--socks", StringComparison.OrdinalIgnoreCase) && i + 1 < args.Length)
                    socks = args[i + 1];

                if (string.Equals(args[i], "--domain", StringComparison.OrdinalIgnoreCase) && i + 1 < args.Length)
                    domain = args[i + 1];

                if (string.Equals(args[i], "--ws-direct", StringComparison.OrdinalIgnoreCase) && i + 1 < args.Length)
                    int.TryParse(args[i + 1], out dc);
            }

            string host = "kws" + dc + "." + domain;

            Console.WriteLine("== только транспорт: " + host + "/apiws ==");
            Console.WriteLine("   SOCKS5: " + (socks.Length > 0 ? socks : "напрямую"));
            Console.WriteLine();

            TcpClient client = null;
            System.Net.Security.SslStream ssl = null;

            try
            {
                string error;

                if (socks.Length > 0)
                {
                    string ph;
                    int pp;

                    if (!Socks5Client.TryParse(socks, out ph, out pp))
                    {
                        Console.WriteLine("  [FAIL] адрес SOCKS5 не разобран");
                        return 1;
                    }

                    client = Socks5Client.Connect(ph, pp, host, 443, 15000, out error);

                    if (client == null)
                    {
                        Console.WriteLine("  [FAIL] SOCKS5: " + error);
                        return 1;
                    }

                    // Nagle обратно включён: наши записи становятся мелкими
                    // сегментами (запрос, кадр init, кадр данных), а обход
                    // обрабатывает первые сегменты соединения. Проверяем, не в
                    // этом ли разница с рабочим клиентом, который пишет
                    // слитно.
                    if (Has(args, "--nagle")) client.NoDelay = false;
                }
                else
                {
                    client = new TcpClient();
                    client.Connect(host, 443);
                }

                Console.WriteLine("  [ok]   TCP");

                ssl = new System.Net.Security.SslStream(client.GetStream(), false,
                                                        GatewayCheck.ValidateRelay);

                // TLS 1.2 — диагностический вариант: у него ClientHello заметно
                // меньше (нет пост-квантового обмена ключами). Если через обход
                // работает только он, значит дело в размере/содержимом
                // ClientHello, а не в нашем коде.
                if (Has(args, "--tls12"))
                {
                    ssl.AuthenticateAsClient(host, null,
                        System.Security.Authentication.SslProtocols.Tls12, false);
                }
                else
                {
                    ssl.AuthenticateAsClient(host);
                }

                Console.WriteLine("  [ok]   TLS (" + ssl.SslProtocol + ")");

                string wsError;
                WsClient ws = WsClient.Connect(ssl, host, "/apiws", 15000, out wsError);

                if (ws == null)
                {
                    Console.WriteLine("  [FAIL] WS: " + wsError);
                    return 1;
                }

                Console.WriteLine("  [ok]   WS 101");

                // Небольшая пауза после апгрейда.
                //
                // Проверяем гипотезу: воркер Cloudflare заканчивает апгрейд
                // раньше, чем открывает сокет к Telegram, и кадр, отправленный
                // в это окно, теряется — ответа не будет никогда. Снаружи это
                // выглядит как «101 получили, дальше тишина».
                if (Has(args, "--pause"))
                {
                    System.Threading.Thread.Sleep(150);
                    Console.WriteLine("  пауза после 101: 150 мс");
                }

                byte[] init = MtProtoHandshake.GenerateRelayInit(dc, false, MtProtoTag.Padded);
                MtProtoHandshake.DeriveRelay(init, out byte[] key, out byte[] iv);
                byte[] packet = TelegramRoundtrip.Request(out byte[] nonce);

                using (AesCtr toRelay = new AesCtr(key, iv))
                {
                    toRelay.Skip(64);
                    toRelay.Transform(packet, 0, packet.Length);
                }

                byte[] packetEncrypted = packet;

                bool manual = Has(args, "--manual");

                Console.WriteLine("  режим отправки: " + (manual ? "ручные кадры" : "WsClient.SendBinary"));

                if (manual)
                {
                    byte[] f1 = BuildRawFrame(init);
                    byte[] f2 = BuildRawFrame(packetEncrypted);

                    if (Has(args, "--coalesce"))
                    {
                        // Одна запись на два кадра: так делает рабочий клиент
                        // (JS пишет подряд, и TCP склеивает их в один сегмент).
                        // Проверяем, не в этом ли разница: обход обрабатывает
                        // первые сегменты соединения, и лишний сегмент может
                        // стоить нам всего потока.
                        byte[] both = new byte[f1.Length + f2.Length];
                        Buffer.BlockCopy(f1, 0, both, 0, f1.Length);
                        Buffer.BlockCopy(f2, 0, both, f1.Length, f2.Length);

                        ssl.Write(both, 0, both.Length);
                        ssl.Flush();

                        Console.WriteLine("  оба кадра отправлены одной записью (" + both.Length + " Б)");
                    }
                    else
                    {
                        ssl.Write(f1, 0, f1.Length);
                        ssl.Flush();
                        ssl.Write(f2, 0, f2.Length);
                        ssl.Flush();
                    }
                }
                else
                {
                    if (!ws.SendBinary(init, 15000))
                    {
                        Console.WriteLine("  [FAIL] init не отправлен");
                        return 1;
                    }

                    if (!ws.SendBinary(packetEncrypted, 15000))
                    {
                        Console.WriteLine("  [FAIL] req_pq не отправлен");
                        return 1;
                    }
                }
                Console.WriteLine("  [ok]   init и req_pq отправлены, жду ответ");

                if (Has(args, "--raw-read"))
                {
                    // Сырое чтение: есть ли ВООБЩЕ байты от сервера. Нужно,
                    // чтобы отделить «сервер молчит» от «наш разбор кадров не
                    // понимает ответ».
                    byte[] raw = new byte[512];
                    ssl.ReadTimeout = 10000;

                    try
                    {
                        int n = ssl.Read(raw, 0, raw.Length);
                        Console.WriteLine("  сырое чтение: " + n + " Б" +
                                          (n > 0 ? ", начало " + MtProtoHandshake.Hex(raw, 0, Math.Min(16, n)) : ""));
                    }
                    catch (Exception ex)
                    {
                        Console.WriteLine("  сырое чтение: " + ex.GetType().Name + ": " + ex.Message);
                    }

                    return 1;
                }

                byte[] reply = ws.ReceiveMessage(20000);

                if (reply == null)
                {
                    Console.WriteLine("  [FAIL] ответа нет: " + (ws.LastError ?? "?") +
                                      (string.IsNullOrEmpty(ws.CloseReason) ? "" : ", " + ws.CloseReason));
                    return 1;
                }

                Console.WriteLine("  [ok]   ответ " + reply.Length + " Б");

                MtProtoHandshake.DeriveRelayReverse(init, out byte[] downKey, out byte[] downIv);
                using (AesCtr fromRelay = new AesCtr(downKey, downIv))
                    fromRelay.Transform(reply, 0, reply.Length);

                string failure = reply.Length < 4 || System.Buffers.Binary.BinaryPrimitives.ReadInt32LittleEndian(reply) != reply.Length - 4
                    ? "некорректная длина ответа" : TelegramRoundtrip.Validate(reply.AsSpan(4), nonce);
                Console.WriteLine(failure == null ? "  [ok]   транспорт: получен resPQ" : "  [FAIL] " + failure);
                return failure == null ? 0 : 1;
            }
            catch (Exception ex)
            {
                Console.WriteLine("  [FAIL] " + ex.GetType().Name + ": " + ex.Message);
                return 1;
            }
            finally
            {
                if (ssl != null) { try { ssl.Dispose(); } catch { } }
                if (client != null) { try { client.Close(); } catch { } }
            }
        }

        /// <summary>Есть ли флаг в аргументах.</summary>
        private static bool Has(string[] args, string flag)
        {
            foreach (string a in args)
                if (string.Equals(a, flag, StringComparison.OrdinalIgnoreCase)) return true;

            return false;
        }

        /// <summary>
        /// Собрать WS-кадр вручную: так же, как это делает рабочий node-тест.
        /// </summary>
        private static byte[] BuildRawFrame(byte[] payload)
        {
            byte[] mask = new byte[4];

            using (RandomNumberGenerator rng = RandomNumberGenerator.Create())
                rng.GetBytes(mask);

            List<byte> frame = new List<byte>(payload.Length + 14);

            frame.Add(0x82);   // FIN + binary

            if (payload.Length < 126)
            {
                frame.Add((byte)(0x80 | payload.Length));
            }
            else
            {
                frame.Add(0x80 | 126);
                frame.Add((byte)((payload.Length >> 8) & 0xFF));
                frame.Add((byte)(payload.Length & 0xFF));
            }

            frame.AddRange(mask);

            for (int i = 0; i < payload.Length; i++)
                frame.Add((byte)(payload[i] ^ mask[i & 3]));

            return frame.ToArray();
        }

    }
}
