using System;
using System.Collections.Generic;
using Android.Content;
using Android.Content.PM;

namespace AutoZapret.Android
{
    /// <summary>
    /// Какие приложения заворачивать в туннель.
    ///
    /// Три режима, как у ByeByeDPI и как принято в Android-обходчиках:
    ///   * all    — весь телефон (по умолчанию);
    ///   * only   — только выбранные (белый список);
    ///   * except — все, кроме выбранных (чёрный список).
    ///
    /// Зачем это вообще: банковские приложения и госуслуги часто ругаются на
    /// активный VPN и на «подозрительный» маршрут. Человек должен иметь
    /// возможность пустить через обход только то, что действительно блокируют.
    /// </summary>
    public static class AppSelection
    {
        public const string ModeAll = "all";
        public const string ModeOnly = "only";
        public const string ModeExcept = "except";

        public static string LoadMode(Context context)
        {
            ISharedPreferences prefs = context.GetSharedPreferences("autozapret", FileCreationMode.Private);
            string mode = prefs.GetString("app_mode", ModeAll);

            if (mode != ModeOnly && mode != ModeExcept) mode = ModeAll;

            return mode;
        }

        public static HashSet<string> LoadApps(Context context)
        {
            ISharedPreferences prefs = context.GetSharedPreferences("autozapret", FileCreationMode.Private);
            return Parse(prefs.GetString("app_list", ""));
        }

        public static void Save(Context context, string mode, IEnumerable<string> apps)
        {
            if (mode != ModeOnly && mode != ModeExcept) mode = ModeAll;

            List<string> list = new List<string>(apps ?? new string[0]);
            list.Sort(StringComparer.Ordinal);

            ISharedPreferences prefs = context.GetSharedPreferences("autozapret", FileCreationMode.Private);

            using (ISharedPreferencesEditor editor = prefs.Edit())
            {
                editor.PutString("app_mode", mode);
                editor.PutString("app_list", string.Join(",", list.ToArray()));
                editor.Apply();
            }
        }

        /// <summary>
        /// Человеческое название режима — для журнала и отчёта.
        ///
        /// Зачем не печатать `all`/`only`/`except` как есть: человек читает
        /// отчёт на телефоне и не обязан помнить, что `except` — это «все,
        /// кроме выбранных». Один раз непонятая строка стоит дороже, чем
        /// три строки перевода.
        /// </summary>
        public static string DescribeMode(string mode)
        {
            if (mode == ModeOnly) return "только выбранные";
            if (mode == ModeExcept) return "все, кроме выбранных";

            return "весь телефон";
        }

        /// <summary>
        /// Оставить в списке только реально установленные приложения.
        ///
        /// ПОЧЕМУ ЭТО ОТДЕЛЬНЫЙ ШАГ, А НЕ `try/catch` ВОКРУГ Add*Application.
        /// `AddAllowedApplication`/`AddDisallowedApplication` бросают
        /// NameNotFoundException, если пакета нет: его удалили или переименовали.
        /// Прежний код глушил это пустым `catch`, и приложение молча не
        /// попадало в туннель (или молча из него не исключалось) — по
        /// интерфейсу такого не видно вообще.
        ///
        /// Плюс это единственный способ отличить «человек ещё ничего не выбрал»
        /// от «выбрал, но все выбранные удалены»: в обоих случаях применить
        /// нечего, и сервис обязан отказаться, а не завернуть весь телефон.
        ///
        /// `skipped` (может быть null) получает пакеты, которых на устройстве
        /// нет, — их сервис называет в журнале одной строкой каждый.
        /// </summary>
        public static List<string> ResolveInstalled(Context context, IEnumerable<string> packages, List<string> skipped)
        {
            List<string> result = new List<string>();

            if (packages == null) return result;

            PackageManager manager = context == null ? null : context.PackageManager;

            foreach (string package in packages)
            {
                if (string.IsNullOrEmpty(package)) continue;

                // Нет менеджера пакетов — не выдумываем отказ: пусть решает
                // сам Builder, у него на этот случай есть свой catch.
                bool exists = manager == null;

                if (manager != null)
                {
                    try
                    {
                        manager.GetPackageInfo(package, 0);
                        exists = true;
                    }
                    catch
                    {
                        // NameNotFoundException и любая ошибка доступа означают
                        // одно и то же для нашей задачи: подтвердить установку
                        // нельзя, значит пакет не применим.
                        exists = false;
                    }
                }

                if (exists) result.Add(package);
                else if (skipped != null) skipped.Add(package);
            }

            result.Sort(StringComparer.Ordinal);

            return result;
        }

        public static HashSet<string> Parse(string value)
        {
            HashSet<string> result = new HashSet<string>(StringComparer.Ordinal);

            if (string.IsNullOrEmpty(value)) return result;

            foreach (string part in value.Split(','))
            {
                string item = part.Trim();
                if (item.Length > 0) result.Add(item);
            }

            return result;
        }

        /// <summary>
        /// Человеческое имя приложения. LoadLabel сам достаёт строку из ресурсов
        /// пакета; GetApplicationLabel на некоторых прошивках возвращает пустоту
        /// для приложений, установленных в другом профиле.
        /// </summary>
        private static string LabelOf(PackageManager manager, ApplicationInfo info)
        {
            try
            {
                string label = info.LoadLabel(manager);

                if (!string.IsNullOrEmpty(label)) return label;
            }
            catch
            {
                // ниже — запасной вариант
            }

            try
            {
                string label = manager.GetApplicationLabel(info);

                if (!string.IsNullOrEmpty(label)) return label;
            }
            catch
            {
            }

            return info.PackageName;
        }

        /// <summary>Установленные приложения с человеческими названиями.</summary>
        public static List<AppEntry> Installed(Context context)
        {
            List<AppEntry> result = new List<AppEntry>();

            try
            {
                PackageManager manager = context.PackageManager;

                HashSet<string> seen = new HashSet<string>(StringComparer.Ordinal);
                string ownPackage = context.PackageName;

                void AddApp(ApplicationInfo info)
                {
                    string package = info?.PackageName;
                    if (string.IsNullOrEmpty(package) || package == ownPackage || !seen.Add(package)) return;
                    result.Add(new AppEntry(package, LabelOf(manager, info)));
                }

                void AddLauncher(string category)
                {
                    try
                    {
                        using Intent launcher = new Intent(Intent.ActionMain);
                        launcher.AddCategory(category);
                        IList<ResolveInfo> activities = manager.QueryIntentActivities(launcher, PackageInfoFlags.MetaData);
                        if (activities == null) return;
                        foreach (ResolveInfo resolve in activities) AddApp(resolve?.ActivityInfo?.ApplicationInfo);
                    }
                    catch
                    {
                        // Ошибка одной категории не должна скрыть приложения другой.
                    }
                }

                // Две категории в одном Intent потребовали бы от приложения сразу обе.
                AddLauncher(Intent.CategoryLauncher);
                if (TvMode.IsTelevision(context))
                {
                    AddLauncher(Intent.CategoryLeanbackLauncher);

                    // В Salute TV у StarTube вообще нет MAIN: его открывает ссылка на видео.
                    // Запрос локальный, не открывает браузер и не обращается к сети.
                    using Intent video = new Intent(Intent.ActionView,
                        global::Android.Net.Uri.Parse("https://www.youtube.com/watch"));
                    // MATCH_DEFAULT_ONLY на Salute TV 13 оставляет один браузер.
                    var handlers = manager.QueryIntentActivities(video, PackageInfoFlags.MatchAll | PackageInfoFlags.ResolvedFilter);
                    if (handlers != null)
                        foreach (ResolveInfo handler in handlers)
                            if (handler?.ActivityInfo != null && handler.Filter?.CountDataAuthorities() > 0)
                                AddApp(handler.ActivityInfo.ApplicationInfo);

                    const string youtubeTv = "com.google.android.youtube.tv";
                    if (!seen.Contains(youtubeTv))
                    {
                        ApplicationInfo info = manager.GetApplicationInfo(youtubeTv, 0);
                        if (info != null && info.Enabled) AddApp(info);
                    }
                }
            }
            catch
            {
                // Пакет отсутствует или недоступен: сохраняем уже найденные приложения.
            }

            result.Sort(delegate (AppEntry a, AppEntry b)
            {
                return string.Compare(a.Label, b.Label, StringComparison.CurrentCultureIgnoreCase);
            });

            return result;
        }
    }

    public sealed class AppEntry
    {
        public readonly string Package;
        public readonly string Label;

        public AppEntry(string package, string label)
        {
            Package = package;
            Label = label;
        }
    }
}
