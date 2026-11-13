using System;
using System.IO;

namespace RASv2.ClashAnalysis.Logic
{
    /// <summary>
    /// «Запускать задачи в фоновом Revit» (разработчик, 13.11.2026: «поставить задачу на исполнение и при этом пойти создавать дальше
    /// задачи»): шестерёнка → «Общее». Своя у каждого компьютера, как временная папка: памяти у всех разное. Хранится в
    /// %LocalAppData%; файла нет — выключена (выгрузка в этом Revit, как прежде).
    /// </summary>
    public static class ExportBackground
    {
        public static string SettingPath => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "RAS_v_2.0", "RAS-Clash Analysis", "Фоновый Revit.txt");

        /// <summary>Включена ли; файл не читается — выключена.</summary>
        public static bool Load(string path = null)
        {
            try
            {
                var file = path ?? SettingPath;
                return File.Exists(file) && File.ReadAllText(file).Trim() == "да";
            }
            catch (IOException)
            {
                return false;
            }
            catch (UnauthorizedAccessException)
            {
                return false;
            }
        }

        /// <summary>Записать; выключена — файл убирается.</summary>
        public static void Save(bool on, string path = null)
        {
            var file = path ?? SettingPath;
            if (!on)
            {
                if (File.Exists(file)) File.Delete(file);
                return;
            }
            Directory.CreateDirectory(Path.GetDirectoryName(file));
            File.WriteAllText(file, "да");
        }
    }
}
