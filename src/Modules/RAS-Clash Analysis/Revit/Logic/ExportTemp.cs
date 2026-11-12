using System;
using System.IO;

namespace RASv2.ClashAnalysis.Logic
{
    /// <summary>
    /// Временная папка выгрузки: копии моделей с Revit Server, NWC до замены прежней, сборка NWF (разработчик, 12.11.2026: «в
    /// шестерёнке, в „Общем“ — менять папку для временной выгрузки моделей»). Своя у каждого компьютера, не общая настройка: диски у
    /// всех разные. Хранится в %LocalAppData%; пусто — обычная временная папка Windows. Плагин работает в подпапке «RAS_v_2.0\NWC»
    /// выбранной папки — чужие файлы рядом не мешают. Выбранной нет и не создаётся (нет диска, нет прав) — обычная, с пояснением.
    /// </summary>
    public static class ExportTemp
    {
        private const string Sub = @"RAS_v_2.0\NWC";

        /// <summary>Обычная временная папка Windows — когда своя не задана или недоступна.</summary>
        public static string DefaultRoot => Path.Combine(Path.GetTempPath(), Sub);

        /// <summary>Файл настройки этого компьютера.</summary>
        public static string SettingPath => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "RAS_v_2.0", "RAS-Clash Analysis", "Временная папка.txt");

        /// <summary>Выбранная папка; не задана или файл не читается — пусто.</summary>
        public static string Load(string path = null)
        {
            try
            {
                var file = path ?? SettingPath;
                return File.Exists(file) ? File.ReadAllText(file).Trim() : "";
            }
            catch (IOException)
            {
                return "";
            }
            catch (UnauthorizedAccessException)
            {
                return "";
            }
        }

        /// <summary>Записать выбранную папку; пусто — файл убирается (снова обычная).</summary>
        public static void Save(string folder, string path = null)
        {
            var file = path ?? SettingPath;
            var value = (folder ?? "").Trim();
            if (value.Length == 0)
            {
                if (File.Exists(file)) File.Delete(file);
                return;
            }
            Directory.CreateDirectory(Path.GetDirectoryName(file));
            File.WriteAllText(file, value);
        }

        /// <summary>Где плагин работает при выбранной папке (её подпапка «RAS_v_2.0\NWC»); пусто — обычная.</summary>
        public static string RootOf(string folder)
        {
            var f = (folder ?? "").Trim();
            return f.Length == 0 ? DefaultRoot : Path.Combine(f, Sub);
        }

        /// <summary>Папка для этой выгрузки: выбранная, если её можно создать; иначе обычная — и note: почему.</summary>
        public static string Resolve(string folder, Func<string, bool> usable, out string note)
        {
            note = null;
            var root = RootOf(folder);
            if (root == DefaultRoot || usable(root)) return root;
            note = "выбранная временная папка «" + folder.Trim() + "» недоступна на этом компьютере — взята обычная: " + DefaultRoot;
            return DefaultRoot;
        }

        /// <summary>Папку можно создать (или она есть).</summary>
        public static bool CanUse(string root)
        {
            try
            {
                Directory.CreateDirectory(root);
                return true;
            }
            catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException || ex is NotSupportedException || ex is ArgumentException)
            {
                return false;
            }
        }

        /// <summary>Папка для этой выгрузки по настройке этого компьютера.</summary>
        public static string Root => Resolve(Load(), CanUse, out _);

        /// <summary>Поле окна: пусто или полный путь (C:\…, \\сервер\…) без недопустимых знаков; null — всё верно.</summary>
        public static string Check(string folder)
        {
            var f = (folder ?? "").Trim();
            if (f.Length == 0) return null;
            if (f.IndexOfAny(Path.GetInvalidPathChars()) >= 0 || f.IndexOf('*') >= 0 || f.IndexOf('?') >= 0)
                return "Временная папка: недопустимые знаки в пути.";
            var rooted = f.StartsWith(@"\\", StringComparison.Ordinal) ||
                         f.Length >= 3 && char.IsLetter(f[0]) && f[1] == ':' && (f[2] == '\\' || f[2] == '/');
            return rooted ? null : "Временная папка — полный путь: «D:\\Temp» или «\\\\сервер\\папка».";
        }
    }
}
