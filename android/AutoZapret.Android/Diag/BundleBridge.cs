using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using AutoZapret.Android.Engine;
using Org.Json;

namespace AutoZapret.Android.Diag
{
    /// <summary>
    /// `diag.bundle` — собрать архив поддержки и ОПИСАТЬ его содержимое.
    ///
    /// Чем это отличается от `bundle.share` (меню «Поделиться»). Там человек
    /// нажимает кнопку и сразу получает системный диалог отправки — то есть
    /// отправляет файл, не зная, что в нём. Здесь архив только собирается, а
    /// на экран уходит состав: какие файлы, сколько весят, сколько всего.
    /// Человек видит, что именно уйдёт, ДО отправки — это и есть смысл
    /// отдельного действия.
    ///
    /// Второе, зачем этот мост существует: проверка на секреты. Сборщик
    /// (`SupportBundle`) живёт отдельно и может однажды начать складывать в
    /// архив строку вида «tg://proxy?…» с параметром secret из 32 hex-символов.
    /// Такая строка — это готовый доступ к Telegram-прокси человека, и
    /// отправлять её «в поддержку» нельзя. Поэтому здесь каждый текстовый
    /// файл архива просматривается, найденные значения маскируются ПРЯМО
    /// В АРХИВЕ (сборщик при этом не правится — он чужой), а в отчёт попадает только факт находки и имя
    /// файла. Само значение секрета не попадает ни в журнал, ни на экран.
    /// </summary>
    internal static class BundleBridge
    {
        /// <summary>Защита от двойного нажатия: два архива одновременно не нужны.</summary>
        private static int _busy;

        /// <summary>
        /// Значение секрета после `secret=`: 16 байт = 32 hex, плюс возможный
        /// префикс `dd` у ссылки Telegram. Маскируем целиком, оставляя только
        /// имя параметра — по нему видно, что строка была, но не видно ключа.
        /// </summary>
        private static readonly Regex SecretValue =
            new Regex(@"secret=[0-9a-fA-F]{16,}", RegexOptions.IgnoreCase);

        /// <summary>Ссылка Telegram-прокси — считаем отдельно, для отчёта.</summary>
        private static readonly Regex ProxyLink =
            new Regex(@"tg://proxy\?[^\s""']*", RegexOptions.IgnoreCase);

        public static bool Handle(MainActivity owner, string action, JSONObject msg)
        {
            if (action != "diag.bundle") return false;

            // Сборка архива — это чтение файлов и сжатие. В UI-потоке это
            // заметный подлаг, поэтому всегда в свой поток с понятным именем.
            Thread thread = new Thread(new ThreadStart(delegate { Run(owner, action); }));

            thread.IsBackground = true;
            thread.Name = "diag-bundle";
            thread.Start();

            return true;
        }

        private static void Run(MainActivity owner, string action)
        {
            if (Interlocked.CompareExchange(ref _busy, 1, 0) != 0)
            {
                owner.EmitResult(action, Failure("сборка архива уже идёт — дождитесь окончания"));

                return;
            }

            try
            {
                owner.EmitLog("архив: собираю…");

                // Контракт обещает путь в cache/: он приватный для приложения и
                // не требует разрешений на внешнее хранилище. Внешний каталог
                // (`GetExternalFilesDir`) у части прошивок отсутствует.
                string dir = owner.CacheDir != null
                    ? owner.CacheDir.AbsolutePath
                    : owner.FilesDir.AbsolutePath;

                string path = SupportBundle.Build(dir, delegate (string line) { owner.EmitLog(line); });

                if (string.IsNullOrEmpty(path) || !File.Exists(path))
                {
                    owner.EmitLog("архив: не собрался (причина выше)");
                    owner.EmitResult(action, Failure("архив не собрался — причина в журнале"));

                    return;
                }

                // Читаем содержимое целиком: файлов внутри мало и они текстовые.
                List<BundleEntry> entries = ReadEntries(path);

                int masked = 0;
                JSONArray secrets = new JSONArray();

                foreach (BundleEntry entry in entries)
                {
                    if (entry.Text == null) continue;

                    int links = ProxyLink.Matches(entry.Text).Count;
                    int values = SecretValue.Matches(entry.Text).Count;

                    if (values > 0) entry.Text = SecretValue.Replace(entry.Text, "secret=***");

                    if (values == 0 && links == 0) continue;

                    masked += values;

                    JSONObject found = new JSONObject();

                    found.Put("name", entry.Name);
                    found.Put("tgproxy", links);
                    found.Put("secretValues", values);

                    secrets.Put(found);

                    // В журнал — только имя файла и число находок. Само значение
                    // секрета не печатаем нигде: журнал тоже уходит в архив.
                    owner.EmitLog("архив: в " + entry.Name + " найдено секретов: " + values +
                                  (links > 0 ? " (ссылок tg://proxy: " + links + ")" : "") +
                                  " — замаскировано");
                }

                if (masked > 0) Rewrite(path, entries);

                // Описываем ФАКТИЧЕСКИЙ файл: после маскировки размеры могли
                // измениться, а отчёт обязан совпадать с тем, что на диске.
                List<BundleEntry> final = ReadEntries(path, false);

                long size = 0;

                try { size = new FileInfo(path).Length; } catch { }

                JSONArray items = new JSONArray();

                StringBuilder note = new StringBuilder();

                foreach (BundleEntry entry in final)
                {
                    string about = About(entry.Name);

                    JSONObject item = new JSONObject();

                    item.Put("name", entry.Name);
                    item.Put("size", entry.RawSize);
                    item.Put("about", about);

                    items.Put(item);

                    if (note.Length > 0) note.Append("; ");
                    note.Append(entry.Name);

                    if (about.Length > 0) note.Append(" (").Append(about).Append(")");
                }

                note.Append(". Секретов в архиве: ");
                note.Append(masked > 0
                    ? "найдено и замаскировано " + masked
                    : "нет");
                note.Append(". Отправляется только по кнопке «Поделиться».");

                JSONObject payload = new JSONObject();

                payload.Put("ok", true);
                payload.Put("path", path);
                payload.Put("size", size);
                payload.Put("files", final.Count);
                payload.Put("items", items);
                payload.Put("masked", masked);
                payload.Put("secrets", secrets);
                payload.Put("note", note.ToString());

                owner.EmitLog("архив: готов, файлов " + final.Count + ", " + size + " Б" +
                              (masked > 0 ? ", замаскировано " + masked + " секретов" : ""));

                owner.EmitResult(action, payload);
            }
            catch (Exception ex)
            {
                // Терминальное сообщение обязательно: без него кнопка навсегда
                // останется в «…», и это выглядит как зависание программы.
                owner.EmitLog("архив: ошибка " + ex.GetType().Name + ": " + ex.Message);

                owner.EmitResult(action, Failure("сборка упала: " + ex.GetType().Name + ": " + ex.Message));
            }
            finally
            {
                Interlocked.Exchange(ref _busy, 0);
            }
        }

        /// <summary>Один файл внутри архива. `Text` = null для нечитаемого.</summary>
        private sealed class BundleEntry
        {
            public string Name;
            public string Text;
            public long RawSize;
        }

        /// <summary>
        /// Прочитать архив. С `text` = false содержимое не декодируется —
        /// нужно только для размеров и состава.
        /// </summary>
        private static List<BundleEntry> ReadEntries(string path, bool text = true)
        {
            List<BundleEntry> list = new List<BundleEntry>();

            using (FileStream file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read))
            using (ZipArchive zip = new ZipArchive(file, ZipArchiveMode.Read))
            {
                foreach (ZipArchiveEntry entry in zip.Entries)
                {
                    BundleEntry item = new BundleEntry();

                    item.Name = entry.FullName;
                    item.RawSize = entry.Length;

                    if (text)
                    {
                        using (Stream stream = entry.Open())
                        using (StreamReader reader = new StreamReader(stream, new UTF8Encoding(false), true))
                        {
                            item.Text = reader.ReadToEnd();

                            // Двоичный файл маскировать нечем: замена испортит
                            // содержимое. Таких в архиве быть не должно, но
                            // проверка стоит одно сравнение.
                            if (item.Text.IndexOf('\0') >= 0) item.Text = null;
                        }
                    }

                    list.Add(item);
                }
            }

            return list;
        }

        /// <summary>Переписать архив с уже замаскированным текстом.</summary>
        private static void Rewrite(string path, List<BundleEntry> entries)
        {
            string temp = path + ".mask";

            if (File.Exists(temp)) File.Delete(temp);

            try
            {
                using (FileStream file = new FileStream(temp, FileMode.Create, FileAccess.Write))
                using (ZipArchive zip = new ZipArchive(file, ZipArchiveMode.Create))
                {
                    foreach (BundleEntry entry in entries)
                    {
                        ZipArchiveEntry item = zip.CreateEntry(entry.Name, CompressionLevel.Optimal);

                        using (Stream stream = item.Open())
                        using (StreamWriter writer = new StreamWriter(stream, new UTF8Encoding(false)))
                        {
                            writer.Write(entry.Text ?? "");
                        }
                    }
                }

                // Замена через отдельный файл: если запись оборвалась, на диске
                // остался либо старый целый архив, либо новый целый, но не
                // «половина».
                File.Delete(path);
                File.Move(temp, path);
            }
            finally
            {
                if (File.Exists(temp))
                {
                    try { File.Delete(temp); } catch { }
                }
            }
        }

        /// <summary>Что лежит в файле — короткой строкой для экрана.</summary>
        private static string About(string name)
        {
            switch (name)
            {
                case "info.txt": return "версия, устройство, настройки";
                case "app.log": return "журнал приложения";
                case "system.txt": return "сеть и DNS";
                case "logcat.txt": return "logcat, если система разрешила";
                default: return "";
            }
        }

        /// <summary>Терминальный ответ при отказе — с теми же полями, что при успехе.</summary>
        private static JSONObject Failure(string error)
        {
            JSONObject payload = new JSONObject();

            payload.Put("ok", false);
            payload.Put("path", "");
            payload.Put("size", 0);
            payload.Put("files", 0);
            payload.Put("items", new JSONArray());
            payload.Put("masked", 0);
            payload.Put("secrets", new JSONArray());
            payload.Put("error", error ?? "неизвестная причина");
            payload.Put("note", "архив не собран: " + (error ?? "неизвестная причина"));

            return payload;
        }
    }
}
