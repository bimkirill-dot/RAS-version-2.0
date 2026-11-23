using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Windows;
using Autodesk.Revit.DB;
using Autodesk.Revit.UI;
using RASv2.ClashAnalysis.Logic;

namespace RASv2.ClashAnalysis.Export
{
    /// <summary>Где виден ход выгрузки — окно хода: строка изменилась, подождать не замирая, «Отмена».</summary>
    internal interface IRunView
    {
        void Changed(NwcProgress p);
        void Pump(int milliseconds);
        bool Cancelled { get; }
    }

    /// <summary>Чем кончился запуск: NWC и NWF с итогом, несостыковки плана, журнал (общий — в папке задачи — или свой).</summary>
    internal sealed class RunOutcome
    {
        public List<NwcProgress> Items { get; } = new List<NwcProgress>();
        public List<string> Notes { get; } = new List<string>();
        public string Journal { get; set; }
        public DateTime Started { get; set; }
        public TimeSpan Elapsed { get; set; }
    }

    /// <summary>
    /// Запуск по расписанию — без человека (разработчик, 18.11.2026): вопросов нет — пересохранение идёт (согласие дано при сохранении
    /// расписания), нет готовых NWC — без них, файл проверок изменился — проверки не заменяются (только прогон); что сказать человеку
    /// — в Notes, не начато — в Refused.
    /// </summary>
    internal sealed class Unattended
    {
        public string Refused;
        public List<string> Notes { get; } = new List<string>();
    }

    /// <summary>
    /// «Запустить» у строки «Задач выгрузки»: план (что выгружать, что нет и почему, несостыковки) → сразу журнал → NWC (свои и
    /// фоновых Revit) → NWF → копия журнала в папку задачи. Ход — в окно хода (ExportRunWindow; убиралось в список задач и
    /// вернулось 07.11.2026). Журналы — %LocalAppData%\RAS_v_2.0\Logs\Выгрузка NWC (у каждого свои) и
    /// «Журналы выгрузки» в папке задачи (видны всем).
    /// </summary>
    internal static class NwcRunner
    {
        public static string JournalDir => Path.Combine(Path.GetDirectoryName(RASv2.Core.Log.FilePath), "Выгрузка NWC");

        /// <param name="only">«Повторить ошибки»: только эти NWC и NWF (и NWF, в которых эти NWC); null — всё.</param>
        /// <param name="planned">Что пойдёт в запуск — до начала: список раскладывает по строкам.</param>
        /// <returns>null — не начато (причина показана).</returns>
        /// <param name="tasks">Строки запуска: одна — ▷ у строки; несколько — «Запустить вместе» (11.11.2026): одна NWC — один раз, та же
        /// модель у другой задачи в другой папке — копией (NwcRunPlan.Merge), NWF — у каждой свои.</param>
        public static RunOutcome Run(Window owner, IRunView view, UIApplication ui, IList<ExportTask> tasks, ExportSettings common, int year,
            ICollection<string> only, Action<List<NwcProgress>, string> planned, Unattended unattended = null)
        {
            var s = Begin(owner, ui, tasks, common, year, only, planned, false, unattended);
            if (s == null) return null;
            try
            {
                s.Send();
                s.Local(view);
                // свои закончены — ждать фоновые
                while (!s.Tick(view)) view.Pump(1000);
                s.After(view);
            }
            catch (Exception ex)
            {
                s.Broke(ex, view);
            }
            return s.Close();
        }

        /// <summary>
        /// План, вопросы, журнал, шапка — в вызове от Revit; дальше — Session: Send, Local (свои модели — здесь же), Tick (ход фоновых),
        /// After (готовые NWC, копии, NWF — без Revit API), Close. background — все модели фоновому Revit, и своей версии тоже
        /// (разработчик, 13.11.2026: галочка «Запускать задачи в фоновом Revit»): этот Revit и список задач свободны.
        /// </summary>
        /// <returns>null — не начато (причина показана).</returns>
        public static Session Begin(Window owner, UIApplication ui, IList<ExportTask> tasks, ExportSettings common, int year,
            ICollection<string> only, Action<List<NwcProgress>, string> planned, bool background, Unattended unattended = null)
        {
            const string title = "Выгрузка NWC";
            if (ui == null)
            {
                if (unattended != null)
                {
                    unattended.Refused = "выгрузка работает только в Revit";
                    return null;
                }
                MessageBox.Show(owner, "Выгрузка работает только в Revit.", title, MessageBoxButton.OK, MessageBoxImage.Information);
                return null;
            }
            var task = tasks[0];
            var notes = new List<string>();
            var started = DateTime.Now;
            var jobs = NwcRunPlan.Merge(tasks.Select(t => NwcRunPlan.Build(t, common, year, notes, null, started)).ToList(), notes);
            // NWF строк с галочкой «Формировать NWF» — после NWC (DECISIONS.md модуля, «Этап 2 — сборка NWF»); у каждой задачи — свои
            var nwfOf = new Dictionary<NwfPlan, ExportTask>();
            var nwfPlans = new List<NwfPlan>();
            foreach (var t in tasks)
                foreach (var n in NwfRunPlan.Build(t, common))
                    if (!nwfPlans.Any(x => string.Equals(x.NwfPath, n.NwfPath, StringComparison.OrdinalIgnoreCase)))
                    {
                        nwfPlans.Add(n);
                        nwfOf[n] = t;
                    }
            if (only != null)
            {
                // повтор: NWC — только если её путь в списке, RVT — так же (повтор RVT не выгружает NWC заново)
                var rvtNames = new HashSet<string>(only.Where(o => RunStates.KindOf(o) == "RVT").Select(ExportNodes.FileName), StringComparer.OrdinalIgnoreCase);
                foreach (var j in jobs)
                {
                    if (!only.Contains(j.NwcPath) && !j.Off) j.Off = true;
                    if (j.Resave && !only.Contains(RunStates.ResaveKey(j.Model.Path))) j.Resave = false;
                    // RVT — и по имени файла: в папке RVT может быть {Дата} — у повтора она своя
                    if (j.RvtPath != null && !only.Contains(j.RvtPath) && !rvtNames.Contains(ExportNodes.FileName(j.RvtPath))) j.RvtPath = null;
                }
                jobs = jobs.Where(j => !j.Off || j.RvtPath != null || j.Resave).ToList();
                nwfPlans = nwfPlans.Where(n => only.Contains(n.NwfPath) || n.Nwcs.Any(only.Contains)).ToList();
            }
            // копия без своей исходной в запуске — выгружается сама
            foreach (var j in jobs.Where(j => j.CopyOf != null && !jobs.Contains(j.CopyOf))) j.CopyOf = null;
            // пересохранение заменяет модели на месте — спросить (разработчик, 08.11.2026: «окно-предупреждение»)
            var resave = jobs.Where(j => j.Resave && j.Skip == null).ToList();
            if (resave.Count > 0)
            {
                var text = $"Будут пересохранены на место {resave.Count} {ExportTask.ModelsWord(resave.Count)}:\n" +
                           string.Join("\n", resave.Take(15).Select(j => "• " + j.ModelName)) + (resave.Count > 15 ? "\n…" : "") +
                           "\n\nУ коллег, которые работают с этими моделями, прежние локальные копии перестанут синхронизироваться: " +
                           "несинхронизированные изменения пропадут, локальные копии придётся создать заново. Пусть все синхронизируются и закроют модели.\n\n" +
                           "Перед заменой прежние модели копируются в папку резервных копий: " + resave[0].BackupDir + "\n\nПродолжить?";
                if (unattended != null)
                    notes.Add($"По расписанию: пересохранение {resave.Count} {ExportTask.ModelsWord(resave.Count)} — без вопроса (согласие — при сохранении расписания)");
                else if (MessageBox.Show(owner, text, "Пересохранение моделей", MessageBoxButton.YesNo, MessageBoxImage.Warning, MessageBoxResult.No) != MessageBoxResult.Yes)
                    return null;
            }
            // готовой NWC нет ни у подрядчика, ни в папке — спросить (разработчик, 12.11.2026: «такой NWC больше нет — всё равно выгрузить?»)
            var lost = ReadyNwc.Lost(jobs, File.Exists);
            if (lost.Count > 0)
            {
                var text = $"Нет {lost.Count} {(lost.Count == 1 ? "готовой NWC" : "готовых NWC")} — ни файла подрядчика, ни NWC в папке:\n" +
                           string.Join("\n", lost.Take(15).Select(j => "• " + j.Ready)) + (lost.Count > 15 ? "\n…" : "") +
                           "\n\nNWF соберутся без них. Всё равно выгрузить?";
                if (unattended != null)
                {
                    var line = $"Нет {lost.Count} {(lost.Count == 1 ? "готовой NWC" : "готовых NWC")} — NWF собраны без них: " +
                               string.Join(", ", lost.Take(5).Select(j => Path.GetFileName(j.Ready))) + (lost.Count > 5 ? "…" : "");
                    notes.Add("По расписанию: " + line);
                    unattended.Notes.Add(line);
                }
                else if (MessageBox.Show(owner, text, "Готовые NWC", MessageBoxButton.YesNo, MessageBoxImage.Warning, MessageBoxResult.No) != MessageBoxResult.Yes)
                    return null;
            }
            // замена NWC — сказать, что будет, с путями (разработчик, 23.11.2026: «добавляем стороннюю NWC — пусть плагин пишет, что
            // сделает, пути и так далее»)
            var replace = Replacements(tasks, jobs, nwfPlans, nwfOf);
            if (replace.Count > 0)
            {
                var text = "Будет заменено:\n\n" + string.Join("\n\n", replace.Take(10)) + (replace.Count > 10 ? $"\n\n… и ещё {replace.Count - 10}" : "") +
                           "\n\nПродолжить?";
                if (unattended != null)
                {
                    var line = $"Замена NWC: {replace.Count(r => !r.Left)}, остаются в NWF лишние модели: {replace.Count(r => r.Left)} — подробно в журнале";
                    notes.Add("По расписанию: " + line);
                    unattended.Notes.Add(line);
                }
                else if (MessageBox.Show(owner, text, "Замена NWC", MessageBoxButton.YesNo, MessageBoxImage.Warning, MessageBoxResult.Yes) != MessageBoxResult.Yes)
                    return null;
            }
            foreach (var t in tasks) AskTests(owner, t, nwfPlans.Where(n => nwfOf[n] == t).ToList(), unattended);
            var todo = jobs.Count(j => j.Skip == null) + nwfPlans.Count(n => n.Skip == null);
            if (todo == 0)
            {
                var why = jobs.Count == 0 && nwfPlans.Count == 0
                    ? (tasks.Count == 1 ? "у «" + task.Name + "» и её подзадач нет моделей." : "у выбранных строк нет моделей.") : "всё пропускается:\n" +
                          string.Join("\n", jobs.Select(j => "• " + j.ModelName + " — " + j.Skip)
                              .Concat(nwfPlans.Select(n => "• " + ExportNodes.FileName(n.NwfPath) + " — " + n.Skip)));
                if (unattended != null) unattended.Refused = "выгружать нечего: " + why;
                else MessageBox.Show(owner, "Выгружать нечего: " + why, title, MessageBoxButton.OK, MessageBoxImage.Information);
                return null;
            }

            // без вопроса «Начать?» (разработчик, 04.11.2026: «после нажатия сразу выгрузка начинается»): пропуски с причинами и
            // несостыковки — в подсказке к статусу строки и в журнале
            var root = ExportNodes.Root(task);
            var journalPath = Path.Combine(JournalDir, $"{DateTime.Now:yyyy-MM-dd HH-mm-ss} {Safe(root.Name)}{(root == task ? "" : " — " + Safe(task.Name))}" +
                                                       (tasks.Count > 1 ? $" и ещё {tasks.Count - 1}" : "") + ".log");
            ExportJournal journal;
            try
            {
                journal = new ExportJournal(journalPath);
            }
            catch (Exception ex)
            {
                RASv2.Core.Log.Write("ClashAnalysis", "Выгрузка NWC: журнал не создан — " + journalPath, ex);
                if (unattended != null) unattended.Refused = "журнал выгрузки не создался: " + ex.Message;
                else MessageBox.Show(owner, "Журнал выгрузки не создался: " + ex.Message, title, MessageBoxButton.OK, MessageBoxImage.Error);
                return null;
            }
            if (replace.Count > 0)
            {
                journal.Line("Замена NWC (предупреждение перед запуском):");
                foreach (var r in replace)
                    foreach (var l in r.ToString().Split('\n'))
                        journal.Line("  " + l);
                journal.Line("");
            }
            var outcome = new RunOutcome { Journal = journalPath, Started = DateTime.Now };
            outcome.Notes.AddRange(notes);
            try
            {
                var runTitle = string.Join(" + ", tasks.Select(NwcExporter.Title)) + (only != null ? " — повтор ошибок" : "");
                var exporter = new NwcExporter(ui, journal, year, common.ParallelCopies);
                var items = jobs.Select(j => new NwcProgress { Job = j }).ToList();

                // модели другой версии Revit — фоновому Revit их версии (разработчик, 05.11.2026: «пусть плагин запускает Revit 2023»):
                // Revit Server — по версии хранилища, файл — по версии самого файла; свои — здесь, а в фоновом запуске — тоже фоновому
                var byYear = items.Where(p => p.Job.Skip == null && p.Job.CopyOf == null && p.Job.Ready == null)
                    .GroupBy(p => NwcWorkers.RunYear(p.Job.Model, FileYear(p.Job.Model), year)).ToList();
                var local = background ? new List<NwcProgress>() : byYear.Where(g => g.Key == year).SelectMany(g => g).ToList();
                var others = background ? byYear : byYear.Where(g => g.Key != year).ToList();
                if (background) journal.Line($"Запуск в фоновом Revit (галочка в настройках этого компьютера): все модели — фоновым Revit, этот Revit {year} свободен");
                foreach (var g in others.Where(g => !File.Exists(NwcRemote.RevitExe(g.Key))))
                    foreach (var p in g)
                        p.Job.Skip = $"модель Revit {g.Key} — на этом компьютере нет Revit {g.Key}";
                others = others.Where(g => File.Exists(NwcRemote.RevitExe(g.Key))).ToList();
                // своих моделей нет — экспортёр этого Revit не нужен (Revit 2026 со сломанным экспортёром отдаёт модели 2023 Revit 2023);
                // только RVT — экспортёр не нужен (08.11.2026)
                var needNwc = local.Where(p => !p.Job.Off).ToList();
                if (needNwc.Count > 0 && !OptionalFunctionalityUtils.IsNavisworksExporterAvailable())
                {
                    foreach (var p in needNwc) p.Job.Skip = $"в этом Revit {year} нет модуля экспорта Navisworks (NWC) — установите «Navisworks NWC Export Utility» для Revit {year}";
                    journal.Error($"в Revit {year} нет модуля экспорта Navisworks (NWC): {needNwc.Count} {ExportTask.ModelsWord(needNwc.Count)} не выгружаются");
                    local = local.Except(needNwc).ToList();
                }
                // шапка — после раскладки: пропуски «нет Revit …», «нет модуля экспорта» — уже в плане
                exporter.Header(runTitle, common, jobs.Where(j => j.CopyOf == null && j.Ready == null).ToList(), notes);
                NwcReady.Header(journal, jobs.Where(j => j.Ready != null).ToList());
                NwcCopies.Header(journal, jobs.Where(j => j.CopyOf != null).ToList());
                NwfStage.Header(journal, nwfPlans);
                var nwfItems = NwfStage.Items(nwfPlans);
                outcome.Items.AddRange(items.Concat(nwfItems));
                planned?.Invoke(outcome.Items, journalPath);
                return new Session
                {
                    Journal = journal, JournalPath = journalPath, Outcome = outcome, Exporter = exporter, Items = items, Here = local,
                    Others = others, NwfPlans = nwfPlans, NwfItems = nwfItems, NwfOf = nwfOf, Tasks = tasks, RunTitle = runTitle,
                    Common = common,
                };
            }
            catch (Exception)
            {
                journal.Dispose();
                throw;
            }
        }

        /// <summary>Запуск после плана: что отдано фоновым Revit, что осталось сделать, итог. Методы — в порядке вызова.</summary>
        internal sealed class Session
        {
            internal ExportJournal Journal;
            internal string JournalPath;
            internal RunOutcome Outcome;
            internal NwcExporter Exporter;
            internal List<NwcProgress> Items, Here, NwfItems;
            internal List<IGrouping<int, NwcProgress>> Others;
            internal List<NwfPlan> NwfPlans;
            internal Dictionary<NwfPlan, ExportTask> NwfOf;
            internal IList<ExportTask> Tasks;
            internal string RunTitle;
            internal ExportSettings Common;
            private readonly System.Diagnostics.Stopwatch _clock = System.Diagnostics.Stopwatch.StartNew();
            private List<NwcRemote> _remotes = new List<NwcRemote>();
            private readonly List<string> _remoteJournals = new List<string>();

            /// <summary>Модели других версий (в фоновом запуске — все) — фоновым Revit.</summary>
            public void Send()
            {
                _remotes = Others.Select(g =>
                {
                    var path = Path.ChangeExtension(JournalPath, null) + $" — Revit {g.Key}.log";
                    _remoteJournals.Add(path);
                    return NwcRemote.Send(g.Key, g.ToList(), RunTitle, path, Common.ParallelCopies, Journal);
                }).Where(r => r != null).ToList();
            }

            /// <summary>Свои модели — здесь (Revit API); ход фоновых — между шагами своих. Пропуски — тоже здесь: строки окна.</summary>
            public void Local(IRunView view)
            {
                var mine = Items.Where(p => p.Job.Skip != null || Here.Contains(p)).ToList();
                if (mine.Count == 0) return;
                Exporter.Run(mine, p =>
                {
                    Poll(view);
                    view.Changed(p);
                }, () => Cancelled(view));
            }

            /// <summary>Ход фоновых — в строки; «Отмена» — им. true — все фоновые закончили.</summary>
            public bool Tick(IRunView view)
            {
                Cancelled(view);
                Poll(view);
                return _remotes.All(r => r.Finished);
            }

            /// <summary>NWC готовы (свои и фоновых) — копии для других задач, затем NWF; остановили — NWF не собираются. Без Revit API.</summary>
            public void After(IRunView view)
            {
                NwcReady.Run(Items, Tasks, Journal, view.Changed, view.Cancelled);
                NwcCopies.Run(Items, Journal, view.Changed, view.Cancelled);
                if (view.Cancelled) NwfStage.Stopped(NwfItems, view.Changed);
                else NwfStage.Run(NwfPlans, NwfItems, Journal, view.Changed, () => view.Cancelled, view.Pump);
                foreach (var t in Tasks)
                {
                    var mine = NwfPlans.Select((n, i) => (n, NwfItems[i])).Where(x => NwfOf[x.n] == t).ToList();
                    RememberTests(t, mine, Journal);
                    RememberModels(t, mine, Journal);
                }
            }

            /// <summary>Ошибка сквозь окно уронила бы Revit: то, что не кончилось, — ошибкой, причина — в журнал и ras.log.</summary>
            public void Broke(Exception ex, IRunView view)
            {
                RASv2.Core.Log.Write("ClashAnalysis", "Выгрузка NWC: запуск оборвался", ex);
                Journal.Error("запуск оборвался: " + ex.Message, ex);
                _remotes.ForEach(r => r.Cancel());
                foreach (var p in Outcome.Items.Where(p => p.State == NwcState.Waiting || p.State == NwcState.Working))
                {
                    p.State = NwcState.Failed;
                    p.Note = "запуск оборвался: " + ex.Message;
                    view.Changed(p);
                }
            }

            /// <summary>Время, копия журнала — в папку каждой задачи запуска; журнал закрыт.</summary>
            public RunOutcome Close()
            {
                Outcome.Elapsed = _clock.Elapsed;
                using (Journal)
                {
                    foreach (var folder in Tasks.Select(t => ExportNodes.FolderOf(ExportNodes.Root(t))).Distinct(StringComparer.OrdinalIgnoreCase))
                    {
                        var shared = ShareJournal(Journal, folder);
                        if (shared != null && Outcome.Journal == JournalPath) Outcome.Journal = shared;
                        foreach (var path in _remoteJournals.Where(File.Exists)) ShareFile(Journal, path, folder);
                    }
                }
                return Outcome;
            }

            private void Poll(IRunView view)
            {
                foreach (var r in _remotes) r.Poll(view.Changed);
            }

            private bool Cancelled(IRunView view)
            {
                if (view.Cancelled) _remotes.ForEach(r => r.Cancel());
                return view.Cancelled;
            }
        }

        /// <summary>
        /// Файл проверок строки сменился с прошлой сборки её NWF — спросить (разработчик, 08.11.2026): «Да» — проверки в NWF заменятся
        /// новыми (результаты, статусы и комментарии прежних коллизий пропадут), «Нет» — прежние остаются, только прогон.
        /// </summary>
        private static void AskTests(Window owner, ExportTask task, List<NwfPlan> plans, Unattended unattended)
        {
            var path = RunStates.PathOf(task);
            if (path == null) return;
            var state = RunStates.Load(path);
            foreach (var p in plans.Where(p => p.Skip == null && p.Tests.Count > 0))
            {
                p.TestsSignature = RunStates.TestsSignature(p.Tests);
                var was = RunStates.TestsChanged(state, p.NwfPath, p.TestsSignature);
                if (was == null || !File.Exists(p.NwfPath)) continue;
                var text = $"Файл проверок у «{p.Row.Name}» изменился с прошлой сборки NWF ({was.At:dd.MM.yyyy HH:mm}).\n\n" +
                           "Сейчас: " + string.Join(", ", p.Tests.Select(Path.GetFileName)) + "\n" +
                           (was.Files.Count > 0 ? "Было: " + string.Join(", ", was.Files.Select(Path.GetFileName)) + "\n" : "") +
                           $"\nПроверки в NWF «{Path.GetFileName(p.NwfPath)}» заменятся новыми — результаты, статусы и комментарии прежних коллизий пропадут.\n\n" +
                           "Да — заменить. Нет — оставить прежние проверки (только прогон).";
                // по расписанию — не заменять: прежние статусы и комментарии в NWF не пропадают (разработчик, 18.11.2026)
                if (unattended != null)
                {
                    p.ReplaceTests = false;
                    unattended.Notes.Add($"Проверки не заменены у «{p.Row.Name}»: файл проверок изменился — заменить можно ▷ вручную");
                    continue;
                }
                p.ReplaceTests = MessageBox.Show(owner, text, "Файл проверок изменился", MessageBoxButton.YesNo, MessageBoxImage.Warning,
                    MessageBoxResult.No) == MessageBoxResult.Yes;
            }
        }

        /// <summary>
        /// С какими файлами проверок собрана NWF — в состояние задачи (после сборки без ошибки). «Нет» в вопросе — прежняя подпись
        /// остаётся: в следующий раз спросит снова.
        /// </summary>
        private static void RememberTests(ExportTask task, List<(NwfPlan Plan, NwcProgress Item)> nwfs, ExportJournal journal)
        {
            var path = RunStates.PathOf(task);
            if (path == null) return;
            var state = RunStates.Load(path);
            var marks = new List<NwfTests>();
            foreach (var (p, item) in nwfs)
            {
                if (item.State != NwcState.Done || p.Tests.Count == 0) continue;
                var known = state.Tests.Any(x => string.Equals(x.Nwf, p.NwfPath, StringComparison.OrdinalIgnoreCase));
                if (known && !p.ReplaceTests && RunStates.TestsChanged(state, p.NwfPath, p.TestsSignature) != null) continue;
                marks.Add(new NwfTests { Nwf = p.NwfPath, Signature = p.TestsSignature ?? RunStates.TestsSignature(p.Tests), Files = p.Tests.ToList() });
            }
            if (marks.Count == 0) return;
            try
            {
                RunStates.Save(path, new RowRun[0], new ItemTime[0], marks);
            }
            catch (Exception ex)
            {
                journal.Line("какие файлы проверок у NWF — не записано: " + ex.Message);
            }
        }

        /// <summary>Что заменится: готовые NWC в папке задачи и модели в NWF (по записи после прошлой сборки NWF).</summary>
        private static List<NwcReplacement> Replacements(IList<ExportTask> tasks, IList<NwcJob> jobs, IList<NwfPlan> plans, Dictionary<NwfPlan, ExportTask> nwfOf)
        {
            try
            {
                var states = tasks.Select(t => (Task: t, Path: RunStates.PathOf(t))).Where(x => x.Path != null)
                    .ToDictionary(x => x.Task, x => RunStates.Load(x.Path));
                var known = states.Values.SelectMany(s => s.Ready ?? new List<ReadyCopy>()).ToList();
                var list = NwcReplace.Folder(jobs, known, File.Exists, ReadyNwc.StampOf);
                foreach (var p in plans)
                {
                    if (!nwfOf.TryGetValue(p, out var t) || !states.TryGetValue(t, out var state)) continue;
                    var last = (state.Models ?? new List<NwfModels>()).LastOrDefault(m => string.Equals(m.Nwf, p.NwfPath, StringComparison.OrdinalIgnoreCase));
                    list.AddRange(NwcReplace.Nwf(p, last, File.Exists));
                }
                return list;
            }
            catch (Exception ex)
            {
                RASv2.Core.Log.Write("ClashAnalysis", "Замена NWC: предупреждение не собрано", ex);
                return new List<NwcReplacement>();
            }
        }

        /// <summary>Какие NWC в NWF — в состояние задачи после её сборки (для предупреждения о замене в следующий раз).</summary>
        private static void RememberModels(ExportTask task, List<(NwfPlan Plan, NwcProgress Item)> nwfs, ExportJournal journal)
        {
            var path = RunStates.PathOf(task);
            if (path == null) return;
            try
            {
                var state = RunStates.Load(path);
                var marks = nwfs.Where(x => x.Item.State == NwcState.Done && !x.Plan.ReportsOnly)
                    .Select(x => NwcReplace.After(x.Plan, (state.Models ?? new List<NwfModels>()).LastOrDefault(m =>
                        string.Equals(m.Nwf, x.Plan.NwfPath, StringComparison.OrdinalIgnoreCase)), File.Exists))
                    .ToList();
                if (marks.Count > 0) RunStates.Save(path, new RowRun[0], new ItemTime[0], models: marks);
            }
            catch (Exception ex)
            {
                journal.Line("какие модели в NWF — не записано: " + ex.Message);
            }
        }

        /// <summary>Версия Revit файла модели (не Revit Server): из самого файла; не прочитался — 0 (выгружает этот Revit).</summary>
        private static int FileYear(ExportModel model)
        {
            if (ExportNodes.IsServerPath(model.Path) || !File.Exists(model.Path)) return 0;
            try
            {
                return int.TryParse(BasicFileInfo.Extract(model.Path).Format, out var y) ? y : 0;
            }
            catch (Exception)
            {
                return 0;
            }
        }

        /// <summary>Журнал фонового Revit — тоже в «Журналы выгрузки» папки задачи.</summary>
        private static void ShareFile(ExportJournal journal, string path, string taskFolder)
        {
            if (string.IsNullOrWhiteSpace(taskFolder)) return;
            try
            {
                var dir = Path.Combine(taskFolder, "Журналы выгрузки");
                Directory.CreateDirectory(dir);
                File.Copy(path, Path.Combine(dir, Path.GetFileName(path)), true);
            }
            catch (Exception ex)
            {
                journal.Line("копия журнала фонового Revit в папку задачи не записана: " + ex.Message);
            }
        }

        /// <summary>
        /// Копия журнала — в «Журналы выгрузки» папки задачи: коллеги видят, что и когда выгружалось. Путь копии; не вышло — null
        /// (причина — в журнал).
        /// </summary>
        private static string ShareJournal(ExportJournal journal, string taskFolder)
        {
            if (string.IsNullOrWhiteSpace(taskFolder)) return null;
            try
            {
                var dir = Path.Combine(taskFolder, "Журналы выгрузки");
                var target = Path.Combine(dir, Path.GetFileName(journal.FilePath));
                journal.Line("копия журнала: " + target);
                Directory.CreateDirectory(dir);
                File.WriteAllText(target, journal.ReadAll(), new UTF8Encoding(true));
                return target;
            }
            catch (Exception ex)
            {
                journal.Line("копия журнала в папку задачи не записана: " + ex.Message);
                return null;
            }
        }

        private static string Safe(string name)
        {
            var bad = Path.GetInvalidFileNameChars();
            return new string((name ?? "").Select(c => bad.Contains(c) ? '_' : c).ToArray()).Trim();
        }
    }
}
