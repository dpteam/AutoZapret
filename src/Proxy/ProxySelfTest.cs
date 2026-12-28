using System;
using System.Collections.Generic;
using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Threading;
using AutoZapret.Core;

namespace AutoZapret.Proxy
{
    /// <summary>Сквозной запрос плюс диагностика транспорта при отказе.</summary>
    public static class ProxySelfTest
    {
        public sealed class Step
        {
            public string Name = "";
            public bool Ok;
            public string Detail = "";
            public bool Roundtrip;
        }

        public static List<Step> Run(int dc, bool verbose, string relay = null, bool cfProxy = true,
                                     TgProxyServer live = null, string secret = null, CancellationToken token = default)
        {
            var steps = new List<Step>();
            UpstreamRoutes.Wake();
            try
            {
                var watch = System.Diagnostics.Stopwatch.StartNew();
                var liveAddress = IPAddress.Loopback;
                if (live != null && !string.IsNullOrEmpty(live.Host))
                {
                    IPAddress parsed;
                    if (IPAddress.TryParse(live.Host, out parsed)) liveAddress = parsed;
                    if (liveAddress.Equals(IPAddress.Any)) liveAddress = IPAddress.Loopback;
                    else if (liveAddress.Equals(IPAddress.IPv6Any)) liveAddress = IPAddress.IPv6Loopback;
                }
                string error = live == null ? TelegramRoundtrip.Temporary(dc, relay, cfProxy, token: token)
                    : TelegramRoundtrip.Check(live.Port, secret, dc, token, liveAddress);
                var step = new Step {
                    Name = live == null ? "Временный прокси → Telegram" : "Прокси на порту " + live.Port + " → Telegram",
                    Roundtrip = true, Ok = error == null,
                    Detail = error ?? (TelegramRoundtrip.Answer + " · DC " + dc + " · " + watch.ElapsedMilliseconds + " мс")
                };
                steps.Add(step);
                if (verbose) Log.Info("PROXY", step.Name + ": " + step.Detail);
                if (!step.Ok && !token.IsCancellationRequested && dc >= 1 && dc <= 5)
                {
                    if (!string.IsNullOrEmpty(relay)) steps.Add(StepRelay(relay, dc, verbose));
                    else
                    {
                        using var extra = CancellationTokenSource.CreateLinkedTokenSource(token);
                        extra.CancelAfter(TimeSpan.FromSeconds(30));
                        Step tls = StepDirectTls(dc, verbose, extra.Token);
                        steps.Add(tls);
                        if (tls.Ok && !extra.IsCancellationRequested) steps.Add(StepWsUpgrade(dc, verbose, extra.Token));
                    }
                }
                return steps;
            }
            finally { UpstreamRoutes.Wake(); }
        }

        /// <summary>
        /// Шаг «внешний релей»: туннель + TLS к Telegram + /apiws.
        ///
        /// Отдельный шаг, а не часть второго: когда он падает, человек должен
        /// видеть, что дело в релее, а не в прокси — чинятся они в разных местах.
        /// </summary>
        private static Step StepRelay(string relay, int dc, bool verbose)
        {
            Step step = new Step { Name = "внешний релей" };

            List<string> domains = DcTable.WsDomains(dc, false);
            string domain = domains.Count > 0 ? domains[0] : "kws2.web.telegram.org";

            DateTime started = DateTime.UtcNow;

            string error = WsTunnel.Probe(relay, domain, 12000);

            long ms = (long)(DateTime.UtcNow - started).TotalMilliseconds;

            if (error == null)
            {
                step.Ok = true;
                step.Detail = WsTunnel.Describe(relay) + " -> " + domain + " за " + ms + " мс";
            }
            else
            {
                step.Detail = error;
            }

            if (verbose) Log.Info("PROXY", "шаг 0: " + (step.Ok ? "ok" : "FAIL") + " " + step.Detail);

            return step;
        }

        // ------------------------------------------------------------ 1: TLS

        private static Step StepDirectTls(int dc, bool verbose, CancellationToken token)
        {
            Step step = new Step { Name = "TCP+TLS до Telegram" };

            // Тот же порядок, что у реального подключения: иначе проверка
            // говорит «ок» по первому домену, а прокси в работе ходит через
            // другой — и «проверка прошла, а не работает» снова.
            List<string> domains = UpstreamRoutes.Order(dc, false, DcTable.WsDomains(dc, false));

            string error = "";

            foreach (string domain in domains)
            {
                if (token.IsCancellationRequested) break;
                try
                {
                    using (TcpClient client = new TcpClient())
                    {
                        using var stop = token.Register(client.Dispose);
                        IAsyncResult ar = client.BeginConnect(domain, 443, null, null);
                        if (!ar.AsyncWaitHandle.WaitOne(8000))
                        {
                            error = domain + ": таймаут TCP";
                            UpstreamRoutes.Fail(dc, false, domain, true);
                            continue;
                        }
                        client.EndConnect(ar);

                        client.ReceiveTimeout = client.SendTimeout = 8000;
                        using (SslStream ssl = new SslStream(client.GetStream(), false, GatewayCheck.ValidateTelegram))
                        {
                            ssl.AuthenticateAsClient(domain);

                            step.Ok = true;
                            step.Detail = domain + " — " + ssl.SslProtocol;

                            UpstreamRoutes.Remember(dc, false, domain);
                        }
                    }

                    break;
                }
                catch (Exception ex)
                {
                    error = domain + ": " + Short(ex);
                    UpstreamRoutes.Fail(dc, false, domain, false);
                }
            }

            if (!step.Ok) step.Detail = error;

            if (verbose) Log.Info("PROXY", "шаг 1: " + (step.Ok ? "ok" : "FAIL") + " " + step.Detail);
            return step;
        }

        // ------------------------------------------------------------- 2: WS

        private static Step StepWsUpgrade(int dc, bool verbose, CancellationToken token)
        {
            Step step = new Step { Name = "WebSocket /apiws" };

            // Тот же порядок, что у реального подключения, иначе проверка
            // говорит «ок» по одному домену, а прокси ходит через другой.
            List<string> domains = UpstreamRoutes.Order(dc, false, DcTable.WsDomains(dc, false));

            string error = "";

            foreach (string domain in domains)
            {
                if (token.IsCancellationRequested) break;
                try
                {
                    using (TcpClient client = new TcpClient())
                    {
                        using var stop = token.Register(client.Dispose);
                        IAsyncResult ar = client.BeginConnect(domain, 443, null, null);
                        if (!ar.AsyncWaitHandle.WaitOne(8000))
                        {
                            error = domain + ": таймаут TCP";
                            UpstreamRoutes.Fail(dc, false, domain, true);
                            continue;
                        }
                        client.EndConnect(ar);

                        client.ReceiveTimeout = client.SendTimeout = 8000;
                        using (SslStream ssl = new SslStream(client.GetStream(), false, GatewayCheck.ValidateTelegram))
                        {
                            ssl.AuthenticateAsClient(domain);

                            string wsError;
                            WsClient ws = WsClient.Connect(ssl, domain, DcTable.WsPath, 8000, out wsError);

                            if (ws == null)
                            {
                                error = domain + ": " + wsError;
                                UpstreamRoutes.Fail(dc, false, domain, false);
                                continue;
                            }

                            step.Ok = true;
                            step.Detail = domain + DcTable.WsPath + " — 101";

                            UpstreamRoutes.Remember(dc, false, domain);

                            ws.Close();
                        }
                    }

                    break;
                }
                catch (Exception ex)
                {
                    error = domain + ": " + Short(ex);
                    UpstreamRoutes.Fail(dc, false, domain, false);
                }
            }

            if (!step.Ok) step.Detail = error;

            if (verbose) Log.Info("PROXY", "шаг 2: " + (step.Ok ? "ok" : "FAIL") + " " + step.Detail);
            return step;
        }

        public static byte[] BuildClientInit(byte[] secret, int dc, MtProtoTag tag = MtProtoTag.Intermediate)
        {
            byte[] init = new byte[64];
            using (System.Security.Cryptography.RandomNumberGenerator rng =
                   System.Security.Cryptography.RandomNumberGenerator.Create())
            {
                rng.GetBytes(init);
            }

            byte[] prekey = new byte[32];
            Buffer.BlockCopy(init, 8, prekey, 0, 32);
            byte[] key = MtProtoHandshake.DeriveKey(prekey, secret);

            byte[] iv = new byte[16];
            Buffer.BlockCopy(init, 40, iv, 0, 16);

            byte[] tail = new byte[8];
            byte[] marker = tag == MtProtoTag.Padded ? MtProtoHandshake.TagPadded :
                tag == MtProtoTag.Abridged ? MtProtoHandshake.TagAbridged : MtProtoHandshake.TagIntermediate;
            Buffer.BlockCopy(marker, 0, tail, 0, 4);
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

        private static string Short(Exception ex)
        {
            Exception inner = ex;
            while (inner.InnerException != null) inner = inner.InnerException;
            string message = inner.Message;
            if (message.Length > 90) message = message.Substring(0, 87) + "…";
            return inner.GetType().Name + ": " + message;
        }
    }
}
