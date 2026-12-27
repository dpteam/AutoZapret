using System;
using System.Collections.Generic;
using System.IO;
using System.Net;
using System.Text;

namespace AutoZapret.Core
{
    /// <summary>DoH-сервер, который мы умеем спрашивать.</summary>
    public sealed class DohServer
    {
        public string Uri;
        public string Title;

        /// <summary>
        /// true — адрес в URI уже IP, резолвить нечего (работает всегда).
        /// false — в URI имя: чтобы к нему подключиться, нужен bootstrap через
        /// уже работающий IP-сервер, иначе получается «нужен DNS, чтобы узнать
        /// адрес DNS».
        /// </summary>
        public bool ByIp;
    }

    /// <summary>
    /// Список DoH-серверов.
    ///
    /// Порядок не случайный: сначала те, чей адрес известен как IP. Они работают
    /// даже при полностью подменённом DNS, и именно через них мы узнаём адреса
    /// остальных (bootstrap). Провайдеры блокируют по-разному, поэтому список
    /// длинный — российские, международные, AdGuard, Яндекс, Quad9, OpenDNS,
    /// а также публичные Smart DNS / DoH, которыми пользуются для обхода
    /// геоблокировок (ИИ, Spotify и т.п.).
    ///
    /// Список хранится в данных, а не только в коде: `assets/doh/servers.txt`
    /// (поставка) и `data/state/doh-user.txt` (личные строки, их можно править
    /// прямо в окне на карточке DNS). Формат строки:
    ///
    ///     https://dns.example.com/dns-query | Подпись
    ///     dns.example.com
    ///
    /// Без схемы и пути домен превращается в `https://ДОМЕН/dns-query`.
    /// </summary>
    public static class DohServers
    {
        private static readonly object Gate = new object();
        private static List<DohServer> _cached;

        /// <summary>Личный список пользователя. Переживает обновления программы.</summary>
        public static string UserFile
        {
            get { return Path.Combine(Paths.StateDir, "doh-user.txt"); }
        }

        /// <summary>Список из поставки; если файла нет, работает встроенный резерв.</summary>
        public static string BundledFile
        {
            get { return Path.Combine(Paths.BaseDir, "assets", "doh", "servers.txt"); }
        }

        /// <summary>Первый URL, который мы порекомендуем браузеру.</summary>
        public static string Recommended()
        {
            return "https://1.1.1.1/dns-query";
        }

        /// <summary>Сбросить кэш после правки списка.</summary>
        public static void Invalidate()
        {
            lock (Gate) _cached = null;
        }

        /// <summary>Все серверы: поставка (или встроенный резерв) + личные строки.</summary>
        public static List<DohServer> All()
        {
            lock (Gate)
            {
                if (_cached == null) _cached = LoadAll();
                return new List<DohServer>(_cached);
            }
        }

        /// <summary>
        /// Серверы в порядке попыток: выбранный — первым, остальные следом.
        /// Если выбранный URL валиден, но его уже нет в списке, он всё равно
        /// остаётся первым: человек выбрал его осознанно.
        /// </summary>
        public static List<DohServer> Ordered(string preferred)
        {
            List<DohServer> all = All();
            string wanted = NormalizeUri(preferred);
            if (wanted.Length == 0) return all;

            int index = -1;
            for (int i = 0; i < all.Count; i++)
            {
                if (string.Equals(all[i].Uri, wanted, StringComparison.OrdinalIgnoreCase))
                {
                    index = i;
                    break;
                }
            }

            List<DohServer> result = new List<DohServer>();

            if (index >= 0)
            {
                result.Add(all[index]);
                for (int i = 0; i < all.Count; i++)
                    if (i != index) result.Add(all[i]);
            }
            else
            {
                int ignored;
                DohServer extra = ParseLine(wanted, out ignored);
                if (extra != null) result.Add(extra);
                result.AddRange(all);
            }

            return result;
        }

        /// <summary>Нормализованный URL или пустая строка, если это не DoH-URL.</summary>
        public static string NormalizeUri(string raw)
        {
            int ignored;
            DohServer server = ParseLine(raw, out ignored);
            return server == null ? "" : server.Uri;
        }

        /// <summary>Найти сервер по URL.</summary>
        public static DohServer Find(string uri)
        {
            string wanted = NormalizeUri(uri);
            if (wanted.Length == 0) return null;

            foreach (DohServer server in All())
                if (string.Equals(server.Uri, wanted, StringComparison.OrdinalIgnoreCase)) return server;

            return null;
        }

        // ------------------------------------------------------------------ parse

        /// <summary>
        /// Разобрать многострочный список. Возвращает валидные серверы без
        /// дублей; ignored — сколько непустых строк не распознано.
        /// </summary>
        public static List<DohServer> ParseText(string text, out int ignored)
        {
            ignored = 0;
            List<DohServer> result = new List<DohServer>();
            HashSet<string> seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            if (string.IsNullOrEmpty(text)) return result;

            foreach (string raw in text.Replace("\r\n", "\n").Replace('\r', '\n').Split('\n'))
            {
                string line = raw.Trim();
                if (line.Length == 0 || line[0] == '#' || line[0] == ';') continue;

                int bad;
                DohServer server = ParseLine(line, out bad);

                if (server == null)
                {
                    ignored++;
                    continue;
                }

                if (!seen.Add(server.Uri)) continue;
                result.Add(server);
            }

            return result;
        }

        /// <summary>
        /// Разобрать одну строку: URL [| подпись], либо просто домен.
        /// null — строка не похожа на DoH-адрес.
        /// </summary>
        public static DohServer ParseLine(string raw, out int ignored)
        {
            ignored = 0;
            if (string.IsNullOrEmpty(raw)) return null;

            string line = raw.Trim();
            if (line.Length == 0 || line[0] == '#' || line[0] == ';') return null;

            // Запрещаем пробелы/переводы строк в адресе: они бы поехали в URI.
            string endpoint = line;
            string title = "";

            int pipe = line.IndexOf('|');
            if (pipe >= 0)
            {
                endpoint = line.Substring(0, pipe).Trim();
                title = line.Substring(pipe + 1).Trim();
            }

            if (endpoint.Length == 0 || endpoint.Length > 512) return null;

            foreach (char c in endpoint)
                if (char.IsWhiteSpace(c) || char.IsControl(c)) return null;

            string value = endpoint;

            if (value.IndexOf("://", StringComparison.Ordinal) < 0)
            {
                if (value.IndexOf('/') < 0)
                {
                    value = "https://" + value + "/dns-query";
                }
                else
                {
                    value = "https://" + value;
                }
            }

            Uri uri;
            if (!Uri.TryCreate(value, UriKind.Absolute, out uri)) return null;
            if (!string.Equals(uri.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase)) return null;
            if (string.IsNullOrEmpty(uri.Host)) return null;

            // Убираем фрагмент: он не нужен и ломает сравнение URL.
            string normalized = uri.GetLeftPart(UriPartial.Query);

            if (title.Length == 0) title = uri.Host;
            else if (title.Length > 80) title = title.Substring(0, 80);

            bool byIp;
            IPAddress parsed;
            byIp = IPAddress.TryParse(uri.Host, out parsed);

            return new DohServer { Uri = normalized, Title = title, ByIp = byIp };
        }

        // ------------------------------------------------------------------ files

        /// <summary>Текст личного списка (пусто, если файла ещё нет).</summary>
        public static string UserText()
        {
            string text = AtomicFile.ReadAllTextOrNull(UserFile);
            return text ?? "";
        }

        /// <summary>
        /// Сохранить личный список. Возвращает число валидных серверов;
        /// ignored — сколько строк не распознано. Файл пишется атомарно.
        /// </summary>
        public static int SaveUserList(string text, out int ignored)
        {
            List<DohServer> parsed = ParseText(text ?? "", out ignored);

            // Храним ровно то, что написал человек, только приводим концы строк
            // к одному виду, чтобы редактор и файл не спорили.
            string normalized = (text ?? "").Replace("\r\n", "\n").Replace('\r', '\n');
            if (normalized.Length > 0 && !normalized.EndsWith("\n", StringComparison.Ordinal))
                normalized += "\n";

            AtomicFile.WriteAllText(UserFile, normalized);
            Invalidate();

            Log.Info("DNS", "личный список DoH сохранён: серверов " + parsed.Count +
                            (ignored > 0 ? ", непонятных строк " + ignored : ""));

            return parsed.Count;
        }

        private static List<DohServer> LoadAll()
        {
            List<DohServer> result = new List<DohServer>();
            HashSet<string> seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            // Поставка: если файл есть — читаем его, иначе встроенный резерв.
            List<DohServer> bundled = null;

            try
            {
                if (File.Exists(BundledFile))
                {
                    int ignored;
                    bundled = ParseText(File.ReadAllText(BundledFile, Encoding.UTF8), out ignored);
                }
            }
            catch (Exception ex)
            {
                Log.Warn("DNS", "список DoH из поставки не прочитан: " + ex.Message);
            }

            if (bundled == null || bundled.Count == 0) bundled = BuiltIn();

            foreach (DohServer server in bundled)
                if (seen.Add(server.Uri)) result.Add(server);

            // Личные строки идут следом, дубли не нужны.
            try
            {
                if (File.Exists(UserFile))
                {
                    int ignored;
                    List<DohServer> extra = ParseText(File.ReadAllText(UserFile, Encoding.UTF8), out ignored);
                    int added = 0;

                    foreach (DohServer server in extra)
                    {
                        if (!seen.Add(server.Uri)) continue;
                        result.Add(server);
                        added++;
                    }

                    if (ignored > 0)
                        Log.Warn("DNS", "в личном списке DoH непонятных строк: " + ignored);
                }
            }
            catch (Exception ex)
            {
                Log.Warn("DNS", "личный список DoH не прочитан: " + ex.Message);
            }

            return result;
        }

        /// <summary>Встроенный резерв на случай, если файла поставки рядом нет.</summary>
        private static List<DohServer> BuiltIn()
        {
            List<DohServer> list = new List<DohServer>();

            // ---- по IP: не требуют DNS вообще
            Add(list, "https://1.1.1.1/dns-query", "Cloudflare 1.1.1.1");
            Add(list, "https://1.0.0.1/dns-query", "Cloudflare 1.0.0.1");
            Add(list, "https://8.8.8.8/dns-query", "Google 8.8.8.8");
            Add(list, "https://8.8.4.4/dns-query", "Google 8.8.4.4");
            Add(list, "https://9.9.9.9/dns-query", "Quad9 9.9.9.9");
            Add(list, "https://149.112.112.112/dns-query", "Quad9 149.112.112.112");
            Add(list, "https://94.140.14.14/dns-query", "AdGuard 94.140.14.14");
            Add(list, "https://94.140.15.15/dns-query", "AdGuard 94.140.15.15");
            Add(list, "https://208.67.222.222/dns-query", "OpenDNS 208.67.222.222");
            Add(list, "https://77.88.8.8/dns-query", "Яндекс 77.88.8.8");

            // ---- по имени: подключаемся к IP, полученному через bootstrap,
            //      но SNI и сертификат проверяются по имени
            Add(list, "https://cloudflare-dns.com/dns-query", "Cloudflare (имя)");
            Add(list, "https://dns.google/dns-query", "Google (имя)");
            Add(list, "https://dns.quad9.net/dns-query", "Quad9 (имя)");
            Add(list, "https://dns.adguard.com/dns-query", "AdGuard (имя)");
            Add(list, "https://dns.alidns.com/dns-query", "AliDNS");
            Add(list, "https://dns.comss.one/dns-query", "Comss");
            Add(list, "https://dns.astracat.network/dns-query", "AstraCat");
            Add(list, "https://dns.mafioznik.xyz/dns-query", "mafioznik.xyz");
            Add(list, "https://dns.malw.link/dns-query", "malw.link");
            Add(list, "https://free.shecan.ir/dns-query", "Shecan (IR)");
            Add(list, "https://dns.zapret.moe/dns-query", "zapret.moe");
            Add(list, "https://dns.wlrus.cfd/dns-query", "wlrus.cfd");
            Add(list, "https://dns.dagami.ru/dns-query", "dagami.ru");
            Add(list, "https://dns.magicdns.ru/dns-query", "MagicDNS");
            Add(list, "https://common.dot.dns.yandex.net/dns-query", "Яндекс DoT-имя");
            Add(list, "https://dns.nextdns.io/dns-query", "NextDNS");
            Add(list, "https://doh.cleanbrowsing.org/doh/security-filter/", "CleanBrowsing");
            Add(list, "https://doh.opendns.com/dns-query", "OpenDNS (имя)");
            Add(list, "https://wikimedia-dns.org/dns-query", "Wikimedia");
            Add(list, "https://xbox-dns.ru/dns-query", "xbox-dns.ru");
            Add(list, "https://dns.bezmezhau.com/dns-query", "bezmezhau (BY)");
            Add(list, "https://dns.dns-ai.ru/dns-query", "dns-ai.ru");
            Add(list, "https://frd4wvnobp.cloudflare-gateway.com/dns-query", "Cloudflare Gateway");

            // ---- публичные Smart DNS / DoH из списка пользователя
            Add(list, "https://dns.geodema.love/dns-query", "geodema.love");
            Add(list, "https://d.webshiftvpn.ru/dns-query", "WebShift VPN");
            Add(list, "https://w.quic.best/dns-query", "quic.best");
            Add(list, "https://dns.zombiez.ru/dns-query", "zombiez.ru");
            Add(list, "https://dns.commonnet.work/dns-query", "commonnet.work");
            Add(list, "https://eu.geohide.ru/dns-query", "GeoHide EU");
            Add(list, "https://dns.semqka.xyz/dns-query", "semqka.xyz");
            Add(list, "https://tamaev-gifts.xyz/dns-query", "tamaev-gifts.xyz");
            Add(list, "https://api.magicinfo.art/dns-query", "MagicInfo");
            Add(list, "https://de.magicdns.ru/dns-query", "MagicDNS DE");
            Add(list, "https://dns-ai.ru/dns-query", "dns-ai.ru");

            return list;
        }

        private static void Add(List<DohServer> list, string uri, string title)
        {
            int ignored;
            DohServer server = ParseLine(uri + "|" + title, out ignored);
            if (server != null) list.Add(server);
        }
    }
}
