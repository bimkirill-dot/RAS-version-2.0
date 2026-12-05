using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using Autodesk.Revit.DB;
using Autodesk.Revit.UI;
using RASv2.Core;
using RASv2.RebarRecords.UI;

namespace RASv2.RebarRecords
{
    /// <summary>
    /// Кнопка «Записи арматуры»: очистить записи «вида представления» у стержней, которые на виде не видны, — и вернуть их из
    /// файла записей. Порядок — MODULE.md модуля.
    /// </summary>
    public sealed class RecordsApp
    {
        public static RecordsApp Instance { get; private set; }

        private IModuleContext _context;

        public void Start(IModuleContext context)
        {
            Instance = this;
            _context = context;
            Cleaner.DataDir = context.LocalDataDir;
            var button = context.AddButton("Clean", "Записи арматуры", typeof(CleanCommand),
                "Очистить лишние записи «вида представления» арматуры на видах и вернуть их из файла", icon: "RebarRecords");
            button.LongDescription = "Стержни, которых на виде не видно, но у которых записана настройка «вида представления», " +
                                     "раздувают модель. Отметьте виды — «Анализ» покажет, где таких записей много, «Очистить» " +
                                     "сохранит их в файл и уберёт, «Восстановить» вернёт из файла. Откройте все рабочие наборы.";
        }

        public void Run(UIApplication app)
        {
            var uidoc = app.ActiveUIDocument;
            if (uidoc == null || uidoc.Document.IsFamilyDocument)
            {
                TaskDialog.Show(Cleaner.Title, "Откройте проект (не семейство) и запустите ещё раз.");
                return;
            }
            Cleaner cleaner = null;
            try
            {
                cleaner = new Cleaner(uidoc.Document);
                Run(app, uidoc, cleaner);
            }
            catch (Exception ex)
            {
                _context.Log.Error("Записи арматуры: остановка с ошибкой", ex);
                // незавершённая группа транзакций откатывается при выходе из using — модель как до запуска
                var report = "";
                try
                {
                    cleaner?.Errors.Add("остановка с ошибкой: " + ex);
                    report = cleaner?.WriteReport();
                }
                catch (Exception)
                {
                    // отчёт не записался — сообщение ниже всё равно покажем
                }
                TaskDialog.Show(Cleaner.Title,
                    "Инструмент остановился с ошибкой; незавершённые изменения отменены.\n\n" + ex.Message +
                    (string.IsNullOrEmpty(report) ? "" : "\n\nОтчёт: " + report));
            }
        }

        private static void Run(UIApplication app, UIDocument uidoc, Cleaner cleaner)
        {
            var doc = uidoc.Document;

            // 0. все рабочие наборы должны быть открыты: стержни закрытых наборов не видны на видах
            var closed = cleaner.ClosedWorksets();
            if (closed.Count > 0)
            {
                Final("Откройте все рабочие наборы. Модель не изменена.",
                    "Стержни в закрытых наборах на видах не видны, и инструмент снял бы их нужные записи.\n\n" +
                    "Закрыты: " + string.Join(", ", closed.Take(20)) + (closed.Count > 20 ? $" … ещё {closed.Count - 20}" : "") +
                    "\n\n«Совместная работа» → «Рабочие наборы» → выделить все → «Открыть», затем запустить ещё раз.", null);
                return;
            }

            // 1. «Выбор видов»: отмечены выделенные в диспетчере виды (лист — виды на нём); «Очистить» — проверка занятых
            var selected = new HashSet<long>(Cleaner.SelectedViews(doc, uidoc.Selection.GetElementIds()).Select(v => v.Id.Value));
            var all = Cleaner.AllViews(doc);
            var byId = all.ToDictionary(v => v.Id.Value);
            var rows = all.Select(v => new ViewRow
            {
                Id = v.Id.Value,
                Name = v.Name,
                Kind = Cleaner.KindName(v),
                KindOrder = Cleaner.KindOrder(v),
                Checked = selected.Contains(v.Id.Value)
            }).ToList();
            var picker = new ViewPickerWindow(rows, app.MainWindowHandle)
            {
                CheckBusy = chosen => Cleaner.Busy(doc, chosen.Select(r => byId[r.Id]))
                    .Select(b => new BusyView { Row = chosen.First(r => r.Id == b.Key.Id.Value), Owner = b.Value }).ToList()
            };
            var rowById = rows.ToDictionary(r => r.Id);
            picker.RunAnalysis = chosen => Analyze(doc, chosen.Select(r => byId[r.Id]).ToList(), rowById, picker);
            if (picker.ShowDialog() != true) return;
            var views = picker.CheckedRows.Select(r => byId[r.Id]).OrderBy(v => v.Id.Value).ToList();
            if (picker.Action == PickAction.Restore)
            {
                Restore(app, doc, cleaner, views);
                return;
            }
            cleaner.Scope = views.Count == all.Count ? $"вся модель ({all.Count} видов)" : $"выбранные виды ({views.Count} из {all.Count})";

            // 2. подсчёт
            using (var form = new ProgressForm())
            {
                form.Show(new RevitWindow(app.MainWindowHandle));
                var ok = cleaner.Scan(views, form.Step);
                form.Close();
                if (!ok)
                {
                    TaskDialog.Show(Cleaner.Title, "Подсчёт отменён. Модель не изменена.");
                    return;
                }
            }
            if (cleaner.NothingVisible)
            {
                var r = cleaner.WriteReport(new[] { "ни одного видимого стержня с записью — Revit не показывает стержни на видах" });
                Final("Очистка не начата: Revit не показывает стержни на видах. Модель не изменена.",
                    "Записи есть, а видимых стержней с записями — ни одного. Так бывает, если закрыты рабочие наборы " +
                    "или модель открыта без видов. Проверьте и запустите ещё раз.", r);
                return;
            }
            var cleanable = cleaner.Cleanable.ToList();
            var skipped = cleaner.Views.Count(v => v.Skip != null && v.Invisible > 0);
            if (cleanable.Count == 0)
            {
                var r = cleaner.WriteReport();
                Final("Лишних записей нет.",
                    $"Видов просмотрено: {cleaner.Views.Count}. Записи есть только у видимых стержней" +
                    (skipped > 0 ? $"; пропущено видов: {skipped} (причины — в отчёте)." : "."), r);
                return;
            }

            // 3. совместная работа
            var obstacles = cleaner.Obstacles();
            if (obstacles.Count > 0)
            {
                var r = cleaner.WriteReport(obstacles);
                Final("Очистка не начата: нужные виды заняты или устарели. Модель не изменена.",
                    string.Join("\n", obstacles.Take(15)) + (obstacles.Count > 15 ? $"\n… ещё {obstacles.Count - 15}" : "") +
                    "\n\nПопросите владельцев синхронизироваться с освобождением (или обновите модель) и запустите ещё раз.",
                    r);
                return;
            }

            // 4. «Очистить?»
            var invisible = cleanable.Sum(v => v.Invisible);
            var keep = cleaner.Views.Sum(v => v.VisibleCount);
            var ask = new TaskDialog(Cleaner.Title)
            {
                MainInstruction = "Очистить?",
                MainContent = $"Видов с лишними записями: {cleanable.Count}\n" +
                              $"Записей у невидимых стержней (очистить): {invisible}\n" +
                              $"Записей у видимых стержней (не трогаем): {keep}\n" +
                              (skipped > 0 ? $"Пропущено видов: {skipped} (причины — в отчёте)\n" : "") +
                              "\nДальше — куда сохранить файл записей: из него их можно вернуть («Восстановить»). " +
                              "Отменить очистку — Ctrl+Z до синхронизации.",
                CommonButtons = TaskDialogCommonButtons.Cancel
            };
            ask.AddCommandLink(TaskDialogCommandLinkId.CommandLink1, "Очистить");
            if (ask.Show() != TaskDialogResult.CommandLink1) return;

            // 5. файл записей — куда скажет BIM-специалист; имя — как у файла Revit; есть и от этой модели — дополняется
            var path = AskBackupPath(app, cleaner);
            if (path == null)
            {
                TaskDialog.Show(Cleaner.Title, "Очистка отменена: файл записей не выбран. Модель не изменена.");
                return;
            }
            var kept = cleaner.WriteBackup(path);

            // 6. занять виды без запросов
            var notTaken = cleaner.Checkout();
            if (notTaken.Count > 0)
            {
                var r = cleaner.WriteReport(notTaken);
                Final("Очистка не начата: не все виды удалось занять. Модель не изменена.",
                    string.Join("\n", notTaken.Take(15)) + (notTaken.Count > 15 ? $"\n… ещё {notTaken.Count - 15}" : "") +
                    "\n\nЗанятые сейчас у вас виды освободятся при синхронизации с освобождением.", r);
                return;
            }

            // 6–7. очистка и сверка
            bool done;
            using (var form = new ProgressForm())
            {
                form.Show(new RevitWindow(app.MainWindowHandle));
                done = cleaner.Clean(form.Step);
                form.Close();
            }
            var report = cleaner.WriteReport();
            if (!done)
            {
                Final("Очистка отменена. Модель не изменена.",
                    cleaner.Errors.Count > 0 ? string.Join("\n", cleaner.Errors.Take(10)) : "", report);
                return;
            }

            // 8. итог
            var cleared = cleaner.Views.Sum(v => v.Cleared);
            var restored = cleaner.Views.Sum(v => v.Restored);
            var left = cleaner.Views.Sum(v => v.Left);
            Final($"Очищено записей: {cleared} на {cleanable.Count} видах.",
                (restored > 0 ? $"Восстановлено при сверке: {restored}.\n" : "") +
                (left > 0 ? $"Не удалось очистить: {left} (список — в отчёте).\n" : "") +
                (cleaner.Errors.Count > 0 ? $"Ошибок: {cleaner.Errors.Count} (в отчёте).\n" : "") +
                $"Файл записей до очистки: {cleaner.BackupPath}" + (kept > 0 ? $" (дополнен, прежних записей в нём {kept})" : "") + "\n\n" +
                (cleaner.Workshared
                    ? "Сразу синхронизируйтесь с центральной моделью с освобождением: до этого очищенные виды заняты у вас."
                    : "Модель не совместная — синхронизация не нужна."),
                report);
        }

        /// <summary>
        /// «Анализ» из «Выбора видов»: тот же подсчёт, что перед очисткой, без изменений модели. Для каждого вида с лишними
        /// записями — стержни, которых на нём не видно, и виды, где они видны и записаны (среди проверенных). null — отменили.
        /// </summary>
        private static Analysis Analyze(Document doc, List<View> views, Dictionary<long, ViewRow> rowById, System.Windows.Window owner)
        {
            var c = new Cleaner(doc) { Scope = $"анализ ({views.Count} видов)" };
            bool ok;
            using (var form = new ProgressForm())
            {
                form.Text = "Анализ";
                form.Show(new RevitWindow(new System.Windows.Interop.WindowInteropHelper(owner).Handle));
                ok = c.Scan(views.OrderBy(v => v.Id.Value).ToList(), form.Step);
                form.Close();
            }
            if (!ok) return null;
            var a = new Analysis { Checked = views.Count, Time = c.ScanTime };
            if (c.NothingVisible)
            {
                a.Refusal = "Записи есть, а видимых стержней с записями — ни одного: похоже, Revit не показывает стержни на видах " +
                            "(закрыты рабочие наборы или модель открыта без видов). Проверьте и запустите ещё раз.";
                return a;
            }

            // где каждый стержень виден и записан
            var seen = new Dictionary<long, List<string>>();
            foreach (var v in c.Views)
                foreach (var e in v.Entries.Where(x => x.Visible))
                {
                    if (!seen.TryGetValue(e.RebarId.Value, out var list)) seen[e.RebarId.Value] = list = new List<string>();
                    list.Add(v.View.Name);
                }
            var names = new Dictionary<long, string>();
            string Bar(ElementId id)
            {
                if (!names.TryGetValue(id.Value, out var n))
                    names[id.Value] = n = $"{id.Value} · {doc.GetElement(id)?.Name}";
                return n;
            }

            var report = new System.Text.StringBuilder();
            report.AppendLine($"Анализ записей «вида представления» арматуры — {doc.Title}, {DateTime.Now:dd.MM.yyyy HH:mm}");
            report.AppendLine($"Проверено видов: {views.Count}. Модель не менялась.");
            report.AppendLine("Лишняя запись — стержень на виде не виден, а настройка «вида представления» у него на этом виде записана.");
            foreach (var v in c.Views.Where(x => x.Invisible > 0).OrderByDescending(x => x.Invisible))
            {
                var av = new AnalysisView
                {
                    Row = rowById[v.View.Id.Value],
                    Extra = v.Invisible,
                    Keep = v.VisibleCount,
                    Note = v.Skip != null ? "не очистится" : null
                };
                report.AppendLine();
                report.AppendLine($"{v.Name} (Id {v.View.Id.Value}) — лишних записей {v.Invisible}, у видимых стержней {v.VisibleCount}" +
                                  (v.Skip != null ? $"; не очистится: {v.Skip}" : ""));
                foreach (var e in v.Entries.Where(x => !x.Visible).OrderBy(x => x.RebarId.Value))
                {
                    seen.TryGetValue(e.RebarId.Value, out var where);
                    var bar = new AnalysisBar
                    {
                        Bar = Bar(e.RebarId),
                        VisibleOn = where == null ? "— (на проверенных видах не виден)"
                            : string.Join("; ", where.Take(3)) + (where.Count > 3 ? $"; ещё {where.Count - 3}" : ""),
                        VisibleOnAll = where == null ? null : string.Join("\n", where)
                    };
                    av.Bars.Add(bar);
                    report.AppendLine($"    {bar.Bar}\tвиден на: {(where == null ? "—" : string.Join("; ", where))}");
                }
                a.Views.Add(av);
            }
            if (a.Views.Count > 0)
            {
                try
                {
                    a.ReportPath = c.WriteText("анализ", report.ToString());
                }
                catch (Exception)
                {
                    // без файла — список всё равно в окне
                }
            }
            return a;
        }

        /// <summary>Куда сохранить файл записей. Файл от другой модели — только после «Заменить». null — отказались.</summary>
        private static string AskBackupPath(UIApplication app, Cleaner cleaner)
        {
            while (true)
            {
                using (var d = new System.Windows.Forms.SaveFileDialog
                       {
                           Title = "Куда сохранить файл записей (есть файл этой модели — дополню)",
                           Filter = "Файл записей (*.txt)|*.txt",
                           FileName = cleaner.DefaultFileName(),
                           InitialDirectory = Cleaner.LastFolder(),
                           OverwritePrompt = false,
                           AddExtension = true
                       })
                {
                    if (d.ShowDialog(new RevitWindow(app.MainWindowHandle)) != System.Windows.Forms.DialogResult.OK) return null;
                    if (!System.IO.File.Exists(d.FileName) || cleaner.SameModel(d.FileName)) return d.FileName;
                    var td = new TaskDialog(Cleaner.Title)
                    {
                        MainInstruction = "Этот файл записей — от другой модели",
                        MainContent = d.FileName + "\n\nЗаменить его записями этой модели? Прежние записи из него пропадут.",
                        CommonButtons = TaskDialogCommonButtons.Cancel
                    };
                    td.AddCommandLink(TaskDialogCommandLinkId.CommandLink1, "Заменить");
                    td.AddCommandLink(TaskDialogCommandLinkId.CommandLink2, "Выбрать другой файл");
                    var r = td.Show();
                    if (r == TaskDialogResult.CommandLink1) return d.FileName;
                    if (r != TaskDialogResult.CommandLink2) return null;
                }
            }
        }

        /// <summary>
        /// «Восстановить»: файл записей → что можно вернуть на выбранных видах → «Восстановить?» → занятые виды — стоп →
        /// занять → вернуть одним действием → итог и отчёт.
        /// </summary>
        private static void Restore(UIApplication app, Document doc, Cleaner files, List<View> views)
        {
            string path;
            using (var d = new System.Windows.Forms.OpenFileDialog
                   {
                       Title = "Файл записей, из которого восстановить",
                       Filter = "Файл записей (*.txt)|*.txt|Все файлы|*.*",
                       FileName = files.DefaultFileName(),
                       InitialDirectory = Cleaner.LastFolder()
                   })
            {
                if (d.ShowDialog(new RevitWindow(app.MainWindowHandle)) != System.Windows.Forms.DialogResult.OK) return;
                path = d.FileName;
            }
            Cleaner.SetLastFolder(System.IO.Path.GetDirectoryName(path));
            var records = Cleaner.ReadRecords(path);
            if (records.Count == 0)
            {
                Final("В файле нет записей.", path + "\n\nНужен файл, который сохраняет «Очистить».", null);
                return;
            }
            var other = !files.SameModel(path);

            var rs = new Restorer(doc);
            using (var form = new ProgressForm())
            {
                form.Text = Restorer.Title;
                form.Show(new RevitWindow(app.MainWindowHandle));
                try
                {
                    rs.Prepare(views, records, form.Step);
                }
                catch (OperationCanceledException)
                {
                    form.Close();
                    TaskDialog.Show(Restorer.Title, "Отменено. Модель не изменена.");
                    return;
                }
                form.Close();
            }
            var skipped = string.Join("\n", rs.Skipped.Select(kv => $"Пропущено — {kv.Key}: {kv.Value}"));
            if (rs.Count == 0)
            {
                Final("Возвращать нечего. Модель не изменена.",
                    $"Записей в файле: {rs.InFile}, для выбранных видов: {rs.ForViews}.\n" + skipped, rs.Report(files, path));
                return;
            }

            var busy = rs.Busy();
            if (busy.Count > 0)
            {
                Final("Восстановление не начато: виды заняты. Модель не изменена.",
                    string.Join("\n", busy.Take(15).Select(b => $"«{b.Key.Name}» — занят у {b.Value}")) +
                    (busy.Count > 15 ? $"\n… ещё {busy.Count - 15}" : "") +
                    "\n\nПопросите их синхронизироваться с освобождением и запустите ещё раз.", rs.Report(files, path));
                return;
            }

            var ask = new TaskDialog(Restorer.Title)
            {
                MainInstruction = "Восстановить?",
                MainContent = (other ? "Внимание: файл записан для другой модели (строка «модель:» в файле).\n\n" : "") +
                              $"Вернуть записей: {rs.Count} на {rs.Plans.Count} видах\n" + skipped +
                              "\n\nВозвращаются только стержням, которые на виде сейчас видны и своей записи не имеют. " +
                              "Отменить — Ctrl+Z до синхронизации.",
                CommonButtons = TaskDialogCommonButtons.Cancel
            };
            ask.AddCommandLink(TaskDialogCommandLinkId.CommandLink1, "Восстановить");
            if (ask.Show() != TaskDialogResult.CommandLink1) return;

            var notTaken = rs.Checkout();
            if (notTaken.Count > 0)
            {
                Final("Восстановление не начато: не все виды удалось занять. Модель не изменена.",
                    string.Join("\n", notTaken.Take(15)) + (notTaken.Count > 15 ? $"\n… ещё {notTaken.Count - 15}" : ""),
                    rs.Report(files, path));
                return;
            }

            bool done;
            using (var form = new ProgressForm())
            {
                form.Text = Restorer.Title;
                form.Show(new RevitWindow(app.MainWindowHandle));
                done = rs.Run(form.Step);
                form.Close();
            }
            var report = rs.Report(files, path);
            if (!done)
            {
                Final("Восстановление отменено. Модель не изменена.", string.Join("\n", rs.Errors.Take(10)), report);
                return;
            }
            Final($"Восстановлено записей: {rs.Plans.Sum(p => p.Restored)} на {rs.Plans.Count} видах.",
                (rs.Errors.Count > 0 ? $"Замечаний: {rs.Errors.Count} (в отчёте).\n" : "") + skipped + "\n\n" +
                (doc.IsWorkshared && !doc.IsDetached
                    ? "Синхронизируйтесь с освобождением всех занятых элементов и рабочих наборов."
                    : "Модель не совместная — синхронизация не нужна."),
                report);
        }

        private static void Final(string instruction, string content, string report)
        {
            var td = new TaskDialog(Cleaner.Title)
            {
                MainInstruction = instruction,
                MainContent = content,
                CommonButtons = TaskDialogCommonButtons.Close
            };
            if (!string.IsNullOrEmpty(report))
                td.AddCommandLink(TaskDialogCommandLinkId.CommandLink1, "Открыть отчёт", report);
            if (td.Show() == TaskDialogResult.CommandLink1)
            {
                try
                {
                    Process.Start(new ProcessStartInfo(report) { UseShellExecute = true });
                }
                catch (Exception)
                {
                    // не открылся — путь виден в окне
                }
            }
        }
    }
}
