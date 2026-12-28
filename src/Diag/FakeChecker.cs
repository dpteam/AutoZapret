using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Net;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using AutoZapret.Core;
using AutoZapret.Payloads;
using AutoZapret.Zapret.Own;

namespace AutoZapret.Diag
{
    /// <summary>Одна цель в проверке фейка: было без обхода, стало с фейком.</summary>
    public sealed class FakeCheckItem
    {
        public string Name = "";
        public string Url = "";
        public bool BeforeOk;
        public bool AfterOk;
        public string BeforeError = "";
        public string AfterError = "";
        public string Verdict = "";
        public bool Passive;       // открывался и без обхода

        public bool Passed { get { return !BeforeOk && AfterOk; } }
        public bool Broke { get { return BeforeOk && !AfterOk; } }
    }

    public sealed class FakeCheckResult
    {
        public List<FakeCheckItem> Items = new List<FakeCheckItem>();
        public int Total;
        public int BaselineOk;
        public int AfterOk;
        public int Passed;
        public int Broke;
        public bool Cancelled;
        public string Error = "";

        public string Summary()
        {
            if (Error.Length > 0) return Error;

            string text = "доступно с фейком " + AfterOk + "/" + Total +
                          " (без обхода " + BaselineOk + "/" + Total + ")";

            if (Passed > 0) text += " · пробито новых " + Passed;
            if (Broke > 0) text += " · сломалось " + Broke;

            return text;
        }
    }

    /// <summary>
    /// Проверка «фейк → сколько сайтов доступно и какие пробило».
    ///
    /// Почему именно так, а не «открылся сайт — значит фейк хороший»:
    ///   * без базовой линии нельзя отличить «пробило» от «и так работало»;
    ///   * проверяется один и тот же набор целей до и после;
    ///   * каждый сайт подписан вердиктом: пробит / открывался и так /
    ///     не пробит / сломался.
    ///
    /// TLS-фейк проверяется обычным HTTPS-запросом, QUIC-фейк — запросом
    /// HTTP/3 (VersionExact 3.0): обычный curl ходит по TCP и QUIC-фейк
    /// физически не задействует.
    /// </summary>
    public static class FakeChecker
    {
        public const int DefaultTimeoutSec = 8;

        public static List<ProbeTarget> Targets()
        {
            return ConnectivityProbe.ZapretTargets();
        }

        public static string VerdictFor(bool beforeOk, bool afterOk)
        {
            if (beforeOk && afterOk) return "открывался и так";
            if (!beforeOk && afterOk) return "пробит";
            if (beforeOk && !afterOk) return "сломался";
            return "не пробит";
        }

        /// <summary>
        /// Замер без обхода. Вызывающий обязан гарантировать, что ни один
        /// перехватчик не запущен (иначе это замер не «до», а «после»).
        /// </summary>
        public static FakeCheckResult MeasureBaseline(
            ConnectivityProbe probe, List<ProbeTarget> targets,
            int timeoutSec = DefaultTimeoutSec,
            CancellationToken cancel = default(CancellationToken),
            Action<string> progress = null)
        {
            FakeCheckResult result = new FakeCheckResult { Total = targets.Count };

            if (progress != null) progress("проверяю цели без обхода…");

            ProbeReport report = probe.CheckAll(targets, timeoutSec, 4, cancel);

            if (cancel.IsCancellationRequested)
            {
                result.Cancelled = true;
                return result;
            }

            Dictionary<string, ProbeResult> byName =
                new Dictionary<string, ProbeResult>(StringComparer.OrdinalIgnoreCase);

            foreach (ProbeResult r in report.Results)
                if (!string.IsNullOrEmpty(r.Name)) byName[r.Name] = r;

            foreach (ProbeTarget target in targets)
            {
                ProbeResult r = null;
                byName.TryGetValue(target.Name, out r);

                FakeCheckItem item = new FakeCheckItem
                {
                    Name = target.Name,
                    Url = target.Url,
                    BeforeOk = r != null && r.Ok,
                    BeforeError = r == null ? "не проверено" : (r.Error ?? "")
                };

                if (item.BeforeOk) result.BaselineOk++;
                result.Items.Add(item);
            }

            return result;
        }

        /// <summary>
        /// Прогон с выбранным фейком. Поднимает свой движок с ОДНИМ профилем
        /// (только TCP/443 для TLS или только UDP/443 для QUIC), проверяет
        /// цели и гасит движок. Возвращает отчёт или ошибку старта.
        /// </summary>
        public static ProbeReport RunWithFake(
            string fakePath, PayloadKind kind, List<ProbeTarget> targets,
            int timeoutSec, CancellationToken cancel,
            Action<string> progress, out string error)
        {
            error = "";
            ProbeReport report = new ProbeReport { Total = targets.Count };

            if (string.IsNullOrEmpty(fakePath) || !System.IO.File.Exists(fakePath))
            {
                error = "файл фейка не найден";
                return report;
            }

            bool quic = kind == PayloadKind.QuicInitial;

            TechniqueOptions technique = new TechniqueOptions
            {
                Kind = Technique.Fake,
                Repeats = 6,
                FakeSeqOffset = -66000,
                FakeFile = quic ? "" : fakePath
            };

            OwnProfileSet profiles = new OwnProfileSet();

            OwnProfile profile = new OwnProfile
            {
                Name = quic ? "проверка QUIC-фейка" : "проверка TLS-фейка",
                Technique = technique,
                Filter = null
            };

            if (quic)
            {
                profile.TcpPorts = new List<int>();
                profile.UdpPorts = new List<int> { 443 };
            }
            else
            {
                profile.TcpPorts = new List<int> { 443 };
                profile.UdpPorts = new List<int>();
            }

            profiles.Add(profile);

            OwnEngineOptions options = new OwnEngineOptions
            {
                Technique = technique,
                Profiles = profiles,
                Seconds = 0,
                DryRun = false,
                // Ротацию выключаем: проверяется ровно выбранный файл.
                FakeSwap = false,
                QuicFakeFile = quic ? fakePath : ""
            };

            OwnEngine engine = new OwnEngine(options);
            ManualResetEventSlim started = new ManualResetEventSlim(false);
            bool startFailed = false;
            string startError = null;

            using (CancellationTokenSource engineCancel =
                CancellationTokenSource.CreateLinkedTokenSource(cancel))
            {
                CancellationToken engineToken = engineCancel.Token;

                Thread worker = new Thread(delegate ()
                {
                    string runError = null;
                    try
                    {
                        runError = engine.Run(engineToken, delegate
                        {
                            started.Set();
                        });
                    }
                    catch (Exception ex)
                    {
                        runError = ex.Message;
                    }

                    if (!started.IsSet)
                    {
                        startError = runError ?? "движок не запустился";
                        startFailed = true;
                        started.Set();
                    }
                })
                {
                    IsBackground = true,
                    Name = "fake-check-engine"
                };

                worker.Start();

                if (!started.Wait(10000))
                {
                    try { engineCancel.Cancel(); } catch { }
                    worker.Join(4000);
                    error = "движок не открыл драйвер за 10 секунд";
                    return report;
                }

                if (startFailed)
                {
                    error = startError ?? "движок не запустился";
                    return report;
                }

                try
                {
                    if (progress != null)
                        progress(quic
                            ? "проверяю HTTP/3 с выбранным QUIC-фейком…"
                            : "проверяю HTTPS с выбранным TLS-фейком…");

                    if (quic)
                        report = CheckHttp3All(targets, timeoutSec, cancel);
                    else
                        report = new ConnectivityProbe().CheckAll(targets, timeoutSec, 4, cancel);
                }
                finally
                {
                    // Свой токен: движок обязан умереть до следующего замера,
                    // даже если внешняя проверка завершилась не по отмене.
                    try { engineCancel.Cancel(); } catch { }
                    worker.Join(4000);
                }
            }

            return report;
        }

        /// <summary>Дополняет базовую линию результатами прогона с фейком.</summary>
        public static void ApplyAfter(FakeCheckResult result, ProbeReport after)
        {
            for (int i = 0; i < result.Items.Count; i++)
            {
                FakeCheckItem item = result.Items[i];
                ProbeResult r = null;

                foreach (ProbeResult candidate in after.Results)
                    if (string.Equals(candidate.Name, item.Name, StringComparison.OrdinalIgnoreCase))
                    {
                        r = candidate;
                        break;
                    }

                item.AfterOk = r != null && r.Ok;
                item.AfterError = r == null ? "не проверено" : (r.Error ?? "");
                item.Verdict = VerdictFor(item.BeforeOk, item.AfterOk);
                item.Passive = item.BeforeOk && item.AfterOk;

                if (item.AfterOk) result.AfterOk++;
                if (item.Passed) result.Passed++;
                if (item.Broke) result.Broke++;
            }
        }

        private static ProbeReport CheckHttp3All(
            List<ProbeTarget> targets, int timeoutSec, CancellationToken cancel)
        {
            ProbeReport report = new ProbeReport { Total = targets.Count };

            object gate = new object();
            List<Task> tasks = new List<Task>();

            using (SemaphoreSlim limiter = new SemaphoreSlim(4))
            {
                foreach (ProbeTarget target in targets)
                {
                    ProbeTarget t = target;

                    tasks.Add(Task.Run(() =>
                    {
                        limiter.Wait();
                        try
                        {
                            if (cancel.IsCancellationRequested) return;

                            ProbeResult r = CheckHttp3One(t, timeoutSec);

                            lock (gate)
                            {
                                report.Results.Add(r);
                                if (r.Ok) report.OkCount++;
                            }
                        }
                        finally { limiter.Release(); }
                    }));
                }

                try { Task.WaitAll(tasks.ToArray()); }
                catch (AggregateException) { }
            }

            int sum = 0, n = 0;
            foreach (ProbeResult r in report.Results)
                if (r.Ok) { sum += r.ElapsedMs; n++; }
            report.AvgMs = n == 0 ? 0 : sum / n;

            return report;
        }

        /// <summary>
        /// Один запрос по HTTP/3. MSQUIC встроен в .NET на Windows 11/10;
        /// если система не умеет HTTP/3, честно возвращаем причину, а не
        /// объявляем фейк плохим.
        /// </summary>
        public static ProbeResult CheckHttp3One(ProbeTarget target, int timeoutSec)
        {
            ProbeResult result = new ProbeResult { Name = target.Name };
            Stopwatch sw = Stopwatch.StartNew();

            try
            {
                using (SocketsHttpHandler handler = new SocketsHttpHandler
                {
                    ConnectTimeout = TimeSpan.FromSeconds(timeoutSec),
                    PooledConnectionLifetime = TimeSpan.Zero,
                    AllowAutoRedirect = false
                })
                using (HttpClient client = new HttpClient(handler)
                {
                    Timeout = TimeSpan.FromSeconds(timeoutSec)
                })
                {
                    client.DefaultRequestVersion = HttpVersion.Version30;
                    client.DefaultVersionPolicy = HttpVersionPolicy.RequestVersionExact;

                    using (HttpRequestMessage request = new HttpRequestMessage(HttpMethod.Get, target.Url))
                    using (HttpResponseMessage response = client.Send(
                        request, HttpCompletionOption.ResponseHeadersRead))
                    {
                        result.Status = (int)response.StatusCode;
                        result.ElapsedMs = (int)sw.ElapsedMilliseconds;

                        string host = "";
                        try { host = new Uri(target.Url).Host; } catch { }

                        string location = "";
                        if (response.Headers.Location != null)
                            location = response.Headers.Location.ToString();

                        result.Verdict = ConnectivityProbe.JudgeHttp(result.Status, location, host);
                        result.Ok = result.Verdict == HttpVerdict.Ok;

                        if (!result.Ok)
                            result.Error = result.Verdict == HttpVerdict.Blocked
                                ? "451"
                                : (result.Verdict == HttpVerdict.RedirectSuspect
                                    ? "редирект на чужой домен"
                                    : "статус " + result.Status);
                    }
                }
            }
            catch (Exception ex)
            {
                result.ElapsedMs = (int)sw.ElapsedMilliseconds;
                Exception inner = ex;
                while (inner.InnerException != null) inner = inner.InnerException;

                string message = inner.Message ?? "";
                if (message.IndexOf("HTTP/3", StringComparison.OrdinalIgnoreCase) >= 0 ||
                    message.IndexOf("QUIC", StringComparison.OrdinalIgnoreCase) >= 0 ||
                    message.IndexOf("msquic", StringComparison.OrdinalIgnoreCase) >= 0)
                    result.Error = "HTTP/3 недоступен: " + message;
                else if (ex is TaskCanceledException || ex is OperationCanceledException)
                    result.Error = "таймаут";
                else
                    result.Error = message.Length > 80 ? message.Substring(0, 80) : message;
            }

            return result;
        }

        /// <summary>Быстрая проверка, что фейк-файл подходит для проверки.</summary>
        public static Payload InspectFake(string path)
        {
            Payload payload = PayloadValidator.Inspect(path, "проверка");

            if (!payload.Valid)
                return payload;

            if (payload.Kind != PayloadKind.TlsClientHello && payload.Kind != PayloadKind.QuicInitial)
            {
                payload.Valid = false;
                payload.InvalidReason = "проверять можно только TLS ClientHello или QUIC Initial";
            }

            return payload;
        }

        /// <summary>Разбор ответа на запрос HTTP/3 (для selftest без сети).</summary>
        public static string DescribeSummary(FakeCheckResult result, string fakeLabel)
        {
            if (result == null) return "";
            if (result.Cancelled) return "отменено";
            if (result.Error.Length > 0) return result.Error;

            return "фейк: " + (fakeLabel ?? "") + " · " + result.Summary();
        }
    }
}
