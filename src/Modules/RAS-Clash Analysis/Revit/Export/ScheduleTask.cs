using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text;
using RASv2.ClashAnalysis.Logic;

namespace RASv2.ClashAnalysis.Export
{
    /// <summary>
    /// Запись в планировщике Windows (разработчик, 18.11.2026: «Revit закрыт — Windows запускает Revit свёрнутым, он выгружает и
    /// закрывается»): одна на компьютер — на ближайший запуск всех расписаний; после запуска, сохранения расписания и при открытии
    /// Revit — переставляется на следующий. Без прав администратора (schtasks, задание текущего пользователя).
    /// </summary>
    internal static class ScheduleTask
    {
        private static readonly object Gate = new object();
        // что уже поставлено этим Revit — второй раз schtasks не звать
        private static DateTime? _set;
        private static bool _known;

        /// <summary>Revit для запуска по расписанию — самый новый установленный; модели другой версии он отдаёт Revit их версии.</summary>
        public static string RevitExe() => new[] { 2026, 2023 }.Select(NwcRemote.RevitExe).FirstOrDefault(File.Exists);

        /// <summary>
        /// Учёт расписаний — по задачам (новые и изменённые — с этого момента), запись в планировщике — на ближайший запуск.
        /// Ошибка — в журнал плагина (выгрузка по расписанию тогда не начнётся сама, пропуск покажется при запуске Revit).
        /// </summary>
        public static DateTime? Update(IEnumerable<ExportTask> roots, Action<string, Exception> log)
        {
            lock (Gate)
            {
                try
                {
                    var book = ScheduleBook.Load();
                    var list = roots.ToList();
                    ScheduleBook.Sync(book, list, DateTime.Now);
                    ScheduleBook.Save(book);
                    var wake = ScheduleBook.Wake(book, list, DateTime.Now);
                    if (_known && _set == wake) return wake;
                    var problem = Set(wake);
                    if (problem != null) log?.Invoke("Менеджер задач: расписание не поставлено в планировщик Windows — " + problem, null);
                    else
                    {
                        _set = wake;
                        _known = true;
                    }
                    return wake;
                }
                catch (Exception ex)
                {
                    log?.Invoke("Менеджер задач: расписание не обновлено", ex);
                    return null;
                }
            }
        }

        /// <summary>Поставить запись на when; null — убрать. Не вышло — причина, вышло — null.</summary>
        private static string Set(DateTime? when)
        {
            if (when == null)
            {
                Run($"/Delete /TN \"{ScheduleBook.TaskName}\" /F", out _);
                return null;
            }
            var exe = RevitExe();
            if (exe == null) return "на этом компьютере нет Revit 2023 и 2026";
            var xml = ScheduleBook.TaskXml(when.Value, exe, Environment.UserDomainName + "\\" + Environment.UserName);
            var file = Path.Combine(Path.GetTempPath(), "ras-schedule-" + Guid.NewGuid().ToString("N").Substring(0, 8) + ".xml");
            try
            {
                File.WriteAllText(file, xml, Encoding.Unicode);
                return Run($"/Create /TN \"{ScheduleBook.TaskName}\" /XML \"{file}\" /F", out var output) == 0 ? null : "schtasks: " + output;
            }
            finally
            {
                try { File.Delete(file); } catch (Exception) { /* временный файл — не важно */ }
            }
        }

        private static int Run(string args, out string output)
        {
            var info = new ProcessStartInfo("schtasks.exe", args)
            {
                UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardError = true,
            };
            using (var p = Process.Start(info))
            {
                var text = p.StandardOutput.ReadToEnd() + p.StandardError.ReadToEnd();
                if (!p.WaitForExit(20000))
                {
                    try { p.Kill(); } catch (Exception) { /* уже закрылся */ }
                    output = "не ответил за 20 с";
                    return -1;
                }
                output = text.Trim();
                return p.ExitCode;
            }
        }
    }
}
