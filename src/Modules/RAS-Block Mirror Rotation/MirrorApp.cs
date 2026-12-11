using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Windows.Interop;
using Autodesk.Revit.DB;
using Autodesk.Revit.DB.Events;
using Autodesk.Revit.UI;
using Autodesk.Revit.UI.Events;
using RASv2.BlockMirrorRotation.Logic;
using RASv2.BlockMirrorRotation.Revit;
using RASv2.BlockMirrorRotation.UI;
using RASv2.Core;

namespace RASv2.BlockMirrorRotation
{
    /// <summary>
    /// Кнопка «Отразить блок» (DECISIONS.md): проверки → окно → запомнить оформление видов на листах → команда Revit
    /// «Отразить проект» (ось — в её окне) → в простое Revit, когда модель изменилась, — найти отражение по точкам элементов
    /// модели → восстановить (одна группа операций — одно Ctrl+Z) → итог и журнал.
    /// </summary>
    public sealed class MirrorApp
    {
        private const string Title = "Отразить блок";
        // команда Revit ушла, а модель так и не изменилась — через столько ждать перестаём (человек закрыл её окно)
        private static readonly TimeSpan Wait = TimeSpan.FromMinutes(15);

        public static MirrorApp Instance { get; private set; }

        private IModuleContext _context;
        private Pending _pending;
        private ExternalEvent _show;
        private ShowElement _showHandler;

        /// <summary>Запомненное до команды Revit: ждём, когда модель изменится.</summary>
        private sealed class Pending
        {
            public Document Doc;
            public Snapshot Snapshot;
            public bool RenameGrids;
            public DateTime Posted;
            public bool Changed;
            public string Journal;
            // снимки листов: какие листы и куда; не нужны — null
            public List<ElementId> ShotSheets;
            public string ShotsDir;
            public string AfterFolder = "после";
            public MirrorMode Mode = MirrorMode.Full;
            // запомненное отражение, по которому возвращается оформление («Только вернуть»)
            public string SavedPath;
            // предупреждения Revit при отражении: текст → сколько раз (окно предупреждений не показывается)
            public readonly Dictionary<string, int> Warnings = new Dictionary<string, int>();
            // все сообщения Revit (и ошибки) с элементами — показать, где Revit удалил или не отразил
            public readonly List<RevitFailure> Failures = new List<RevitFailure>();
        }

        // приложение, на чьи сбои подписаны на время ожидания «Отразить проект»; не подписаны — null
        private Autodesk.Revit.ApplicationServices.Application _failuresApp;

        public void Start(IModuleContext context)
        {
            Instance = this;
            _context = context;
            var button = context.AddButton("Mirror", "Отразить\nблок", typeof(MirrorCommand),
                "Отразить блок командой Revit «Отразить проект» и вернуть оформление на видах: оси, марки, отметки, размеры, текст",
                icon: "Mirror");
            button.LongDescription = "Откройте файл блока (в нём никто не работает) и нажмите. Плагин запомнит оформление на всех видах " +
                                     "на листах, Revit отразит модель (ось выберите в его окне), а плагин вернёт оформление на место: " +
                                     "концы и кружки осей, имена осей, марки, высотные отметки, размеры, текст. Что не вышло — списком.";
            context.Events.DocumentChanged(OnChanged);
            context.Events.Idling(OnIdling);
        }

        public void Run(UIApplication app)
        {
            try
            {
                var doc = app.ActiveUIDocument?.Document;
                if (doc == null || doc.IsFamilyDocument)
                {
                    TaskDialog.Show(Title, "Откройте файл блока (проект) и нажмите «Отразить блок» в нём.");
                    return;
                }
                if (doc.IsReadOnly)
                {
                    TaskDialog.Show(Title, "Файл открыт только для чтения — отразить его нельзя.");
                    return;
                }
                if (_pending != null && _pending.Doc.IsValidObject && DateTime.Now - _pending.Posted < Wait && !_pending.Changed)
                {
                    // окно «Отразить проект» закрыли без отражения — не ждать 15 минут (проверка 30.11.2026)
                    var answer = TaskDialog.Show(Title, "Плагин ещё ждёт команду Revit «Отразить проект», запущенную раньше.\n\n" +
                                                        "Если её окно закрыто без отражения — перестать ждать и начать заново?",
                                                 TaskDialogCommonButtons.Yes | TaskDialogCommonButtons.No, TaskDialogResult.No);
                    if (answer != TaskDialogResult.Yes) return;
                    Clear();
                    _context.Log.Info("Отразить блок: ожидание «Отразить проект» снято человеком");
                }
                var busy = BusyWorksets(doc, app.Application.Username);
                if (busy != null)
                {
                    TaskDialog.Show(Title, "В файле работают другие: " + busy + ".\nОтражать можно, только когда в файле никто не работает.");
                    return;
                }
                var views = Snapshot.ViewsOnSheets(doc);
                // запомненное отражение («Только вернуть», 24.11.2026)
                var savedPath = SnapshotFile.Find(_context.LocalDataDir, doc);
                // до окна — только начало файла (имя, дата, видов): весь файл (5 МБ) читался до окна, и кнопка ждала (24.11.2026)
                string savedInfo = null;
                if (savedPath != null)
                {
                    try
                    {
                        var head = SnapshotFile.ReadInfo(savedPath);
                        savedInfo = $"«{head.Title}», {new DateTime(head.At):dd.MM.yyyy HH:mm}" + (head.Views > 0 ? ", видов " + head.Views : "");
                    }
                    catch (Exception ex)
                    {
                        _context.Log.Error("Отразить блок: запомненное отражение не прочитано — " + savedPath, ex);
                    }
                }
                // «Только вернуть» по умолчанию — только для запомненного этой модели; чужое (модель сохранена под другим именем)
                // — можно выбрать, но не выбрано (проверка 30.11.2026: на новом блоке по Enter возвращалось бы чужое оформление)
                var own = savedPath != null && string.Equals(savedPath, SnapshotFile.PathFor(_context.LocalDataDir, doc), StringComparison.OrdinalIgnoreCase);
                var window = new MirrorWindow(views.Count, savedInfo, own);
                new WindowInteropHelper(window).Owner = app.MainWindowHandle;
                if (window.ShowDialog() != true) return;
                if (_show == null)
                {
                    // внешнее событие («показать элемент» из итога) создаётся только в команде Revit — здесь, до выбора режима
                    // (проверка 30.11.2026: «Только вернуть» первым запуском — щелчок по строке итога падал, события не было)
                    _showHandler = new ShowElement(_context.Log);
                    _show = ExternalEvent.Create(_showHandler);
                }
                if (window.Mode == MirrorMode.RestoreOnly)
                {
                    SavedRun saved;
                    try
                    {
                        saved = SnapshotFile.Load(savedPath);
                    }
                    catch (Exception ex)
                    {
                        _context.Log.Error("Отразить блок: запомненное отражение не прочитано — " + savedPath, ex);
                        TaskDialog.Show(Title, "Запомненное отражение не прочитано: " + ex.Message);
                        return;
                    }
                    RestoreSaved(app, doc, saved, savedPath, window);
                    return;
                }
                // «Отразить проект» Revit выполняет только на плане: на листе или разрезе переданная команда остаётся в очереди
                // и не выполняется, а следующий запуск падает «more than one command are posted» (12.11.2026, снимки листов)
                var mirrorId = RevitCommandId.LookupPostableCommandId(PostableCommand.MirrorProject);
                if (!app.CanPostCommand(mirrorId))
                {
                    TaskDialog.Show(Title, "Revit сейчас не может выполнить «Отразить проект» — вероятно, ещё ждёт прежнюю команду. " +
                                           "Перезапустите Revit и нажмите «Отразить блок» снова.");
                    return;
                }
                var plan = PlanFor(app.ActiveUIDocument);
                if (plan == null)
                {
                    TaskDialog.Show(Title, "В файле нет ни одного плана — «Отразить проект» Revit выполняет только на плане.");
                    return;
                }
                // быстрая проверка (13.11.2026: прогон всего блока — 16 минут): оформление — только у видов отобранных листов
                if (window.OnlyFilteredOn)
                {
                    var only = new HashSet<ElementId>(SheetShots.Sheets(doc, window.ShotsFilterText).SelectMany(s => s.GetAllPlacedViews()));
                    views = views.Where(v => only.Contains(v.Id)).ToList();
                }

                Snapshot snapshot;
                var progress = new ProgressWindow("Запоминаю оформление", views.Count);
                new WindowInteropHelper(progress).Owner = app.MainWindowHandle;
                progress.Show();
                try
                {
                    snapshot = Snapshot.Capture(doc, views, i => progress.Step(i, views[i].Name));
                }
                finally
                {
                    progress.Close();
                }
                // снимки листов до отражения — модель ещё не тронута; до и после — отдельными галочками (13.11.2026: эталон «до» один)
                List<ElementId> shotSheets = null;
                string shotsDir = null, shotsLine = null;
                if (window.ShotsFilterText != null)
                {
                    var sheets = SheetShots.Sheets(doc, window.ShotsFilterText);
                    shotSheets = sheets.Select(s => s.Id).ToList();
                    shotsDir = ShotsFolder();
                    if (window.ShotsBeforeOn)
                        shotsLine = Shots(app, doc, shotSheets, Path.Combine(shotsDir, "до"), "Снимки листов до отражения");
                    if (!window.ShotsAfterOn) shotSheets = null;
                }
                var journal = new StringBuilder();
                journal.AppendLine($"Отразить блок — {doc.Title}, {DateTime.Now:dd.MM.yyyy HH:mm}, {Environment.UserName}, Revit {_context.RevitYear}, сборка {_context.BuildId}");
                if (window.OnlyFilteredOn) journal.AppendLine($"Быстрая проверка: только виды листов «{window.ShotsFilterText}»");
                if (window.Mode == MirrorMode.MirrorOnly) journal.AppendLine("Только отразить и запомнить — оформление вернуть потом, по листам");
                journal.AppendLine($"Запомнено: видов {snapshot.Views.Count}, осей и уровней {snapshot.Views.Sum(v => v.Datums.Count)}, марок {snapshot.Views.Sum(v => v.Tags.Count)}, " +
                                   $"отметок {snapshot.Views.Sum(v => v.Spots.Count)}, размеров {snapshot.Views.Sum(v => v.Dimensions.Count)}, текстов {snapshot.Views.Sum(v => v.Texts.Count)}, " +
                                   $"прочего {snapshot.Views.Sum(v => v.Others.Count)}; точек модели для поиска отражения — {snapshot.ModelPoints.Count}");
                if (shotsLine != null) journal.AppendLine(shotsLine);
                _pending = new Pending
                {
                    Doc = doc, Snapshot = snapshot, RenameGrids = window.RenameGrids, Posted = DateTime.Now, Journal = journal.ToString(),
                    ShotSheets = shotSheets, ShotsDir = shotsDir, Mode = window.Mode,
                };
                if (!(app.ActiveUIDocument.ActiveView is ViewPlan)) app.ActiveUIDocument.ActiveView = plan;
                _context.Log.Info("Отразить блок: оформление запомнено (" + doc.Title + "), запускаю «Отразить проект» на виде «" + plan.Name + "»");
                // окно предупреждений «Отразить проект» (733 на блоке) не закрывает операцию, пока человек его не закроет: модель
                // уже отражена, а изменения нет — плагин ждал и не восстанавливал (16.11.2026, второй прогон Фм-1)
                if (_failuresApp == null)
                {
                    _failuresApp = app.Application;
                    _failuresApp.FailuresProcessing += OnFailures;
                }
                app.PostCommand(mirrorId);
            }
            catch (Exception ex)
            {
                Clear();
                _context.Log.Error("Отразить блок: не запущено", ex);
                TaskDialog.Show(Title, "Не получилось запустить — подробности в журнале плагина («О плагине» → «Показать журнал ошибок»).");
            }
        }

        /// <summary>План, на котором выполнить «Отразить проект»: открытый, если это план, иначе — план с листа, иначе любой; нет — null.</summary>
        private static ViewPlan PlanFor(UIDocument uidoc)
        {
            if (uidoc.ActiveView is ViewPlan active && !active.IsTemplate) return active;
            var doc = uidoc.Document;
            var plans = new FilteredElementCollector(doc).OfClass(typeof(ViewPlan)).Cast<ViewPlan>()
                .Where(v => !v.IsTemplate && (v.ViewType == ViewType.FloorPlan || v.ViewType == ViewType.EngineeringPlan ||
                                              v.ViewType == ViewType.CeilingPlan))
                .ToList();
            var placed = new HashSet<ElementId>(new FilteredElementCollector(doc).OfClass(typeof(Viewport)).Cast<Viewport>().Select(p => p.ViewId));
            return plans.FirstOrDefault(v => placed.Contains(v.Id)) ?? plans.FirstOrDefault();
        }

        /// <summary>Рабочие наборы, занятые другими (совместная работа); никто не занял — null.</summary>
        private static string BusyWorksets(Document doc, string me)
        {
            if (!doc.IsWorkshared) return null;
            var busy = new FilteredWorksetCollector(doc).OfKind(WorksetKind.UserWorkset)
                .Where(w => !string.IsNullOrEmpty(w.Owner) && !string.Equals(w.Owner, me, StringComparison.OrdinalIgnoreCase))
                .Select(w => "«" + w.Name + "» — " + w.Owner).ToList();
            return busy.Count == 0 ? null : string.Join(", ", busy.Take(5)) + (busy.Count > 5 ? " и ещё " + (busy.Count - 5) : "");
        }

        /// <summary>Больше не ждём «Отразить проект»: забыть запомненное и отписаться от сбоев.</summary>
        private void Clear()
        {
            _pending = null;
            if (_failuresApp == null) return;
            try
            {
                _failuresApp.FailuresProcessing -= OnFailures;
            }
            catch (Exception ex)
            {
                _context.Log.Error("Отразить блок: не отписался от сбоев Revit", ex);
            }
            _failuresApp = null;
        }

        /// <summary>
        /// Пока ждём «Отразить проект»: предупреждения этого файла — в журнал и удалить (окно не показывается); ошибки — решает
        /// человек в окне Revit (например, «Удалить арматуру» — не молча).
        /// </summary>
        private void OnFailures(object sender, FailuresProcessingEventArgs e)
        {
            var p = _pending;
            if (p == null || p.Changed) return;
            var fa = e.GetFailuresAccessor();
            if (!fa.GetDocument().Equals(p.Doc)) return;
            foreach (var m in fa.GetFailureMessages())
            {
                p.Failures.Add(RevitLosses.Of(m));
                if (m.GetSeverity() != FailureSeverity.Warning) continue;
                var text = (m.GetDescriptionText() ?? "").Replace("\r", " ").Replace("\n", " ").Trim();
                p.Warnings.TryGetValue(text, out var n);
                p.Warnings[text] = n + 1;
                fa.DeleteWarning(m);
            }
        }

        private void OnChanged(object sender, DocumentChangedEventArgs e)
        {
            var p = _pending;
            if (p != null && !p.Changed && e.GetDocument().Equals(p.Doc)) p.Changed = true;
        }

        private void OnIdling(object sender, IdlingEventArgs e)
        {
            var p = _pending;
            if (p == null) return;
            if (!p.Doc.IsValidObject)
            {
                Clear();
                return;
            }
            if (!p.Changed)
            {
                if (DateTime.Now - p.Posted > Wait)
                {
                    Clear();
                    _context.Log.Info("Отразить блок: «Отразить проект» так и не изменила модель — перестал ждать");
                }
                return;
            }
            Clear();
            Restore((UIApplication)sender, p);
        }

        private void Restore(UIApplication app, Pending p)
        {
            var doc = p.Doc;
            var journal = new StringBuilder(p.Journal);
            if (p.Warnings.Count > 0)
            {
                journal.AppendLine($"Предупреждения Revit при отражении — {p.Warnings.Values.Sum()} (окно не показано):");
                foreach (var w in p.Warnings.OrderByDescending(w => w.Value).Take(15)) journal.AppendLine($"  · {w.Key} — {w.Value}");
            }
            try
            {
                var now = Snapshot.ModelPointsOf(doc, p.Snapshot.ModelPoints.Keys.ToList());
                var ids = now.Keys.ToList();
                var pairs = ids.Select(id => new PointPair(p.Snapshot.ModelPoints[id].X, p.Snapshot.ModelPoints[id].Y, now[id].X, now[id].Y)).ToList();
                // 1 мм в футах
                const double mm = 0.001 / 0.3048;
                // устойчиво: несколько элементов, сдвинутых Revit не как вся модель, запуск не отвергают (11.12.2026, блок S03 —
                // одна-несколько точек из 613 ушли на 50 мм, и оформление не восстанавливалось вовсе)
                var map = PlanTransform.FitRobust(pairs, mm, out var outliers);
                if (map == null)
                {
                    var plain = PlanTransform.Fit(pairs);
                    if (plain == null)
                    {
                        Fail(app, journal, "Не удалось понять, как Revit отразил модель (мало элементов модели с точкой) — оформление не восстановлено." +
                                           Lost(doc, p, journal));
                        return;
                    }
                    journal.AppendLine(string.Format(CultureInfo.InvariantCulture,
                        "Преобразование по {0} точкам: x' = {1:0.######}x + {2:0.######}y + {3:0.###}; y' = {4:0.######}x + {5:0.######}y + {6:0.###}; расхождение {7:0.####} фут — " +
                        "больше 10 % точек сдвинулись иначе", pairs.Count, plain.A, plain.B, plain.C, plain.D, plain.E, plain.F, plain.Residual));
                    Fail(app, journal, "Модель изменилась, но не как отражение целиком (часть элементов сдвинулась иначе) — оформление не восстановлено. " +
                                       "Если это ошибка, отмените (Ctrl+Z) и пришлите разработчику журнал." + Lost(doc, p, journal));
                    return;
                }
                journal.AppendLine(string.Format(CultureInfo.InvariantCulture,
                    "Преобразование по {0} точкам: x' = {1:0.######}x + {2:0.######}y + {3:0.###}; y' = {4:0.######}x + {5:0.######}y + {6:0.###}; расхождение {7:0.####} фут",
                    pairs.Count - outliers.Count, map.A, map.B, map.C, map.D, map.E, map.F, map.Residual));
                if (outliers.Count > 0)
                    journal.AppendLine($"Сдвинулись не как вся модель — элементов {outliers.Count} (оформление у них может встать не на место, проверьте): " +
                                       string.Join(", ", outliers.OrderByDescending(i => PlanTransform.Miss(map, pairs[i])).Take(30)
                                           .Select(i => string.Format(CultureInfo.InvariantCulture, "{0} ({1:0} мм)", RevitCompat.Value(ids[i]),
                                               PlanTransform.Miss(map, pairs[i]) * 304.8))) + (outliers.Count > 30 ? " …" : ""));
                if (map.IsIdentity(mm) && map.Residual < mm)
                {
                    journal.AppendLine("Модель не отражена — оформление не трогаю.");
                    Save(journal);
                    TaskDialog.Show(Title, p.Mode == MirrorMode.RestoreOnly
                        ? "Модель не отражена относительно запомненного — вероятно, открыт не тот файл или отражение отменили. Оформление не трогаю."
                        : "Отражение отменено — модель и оформление не менялись.");
                    return;
                }
                if (!map.IsMirror(1e-4))
                {
                    Fail(app, journal, "Модель изменилась, но не как отражение целиком (часть элементов сдвинулась иначе) — оформление не восстановлено. " +
                                       "Если это ошибка, отмените (Ctrl+Z) и пришлите разработчику журнал." + Lost(doc, p, journal));
                    return;
                }

                if (p.Mode == MirrorMode.MirrorOnly)
                {
                    var savedPath = SnapshotFile.PathFor(_context.LocalDataDir, doc);
                    var run = new SavedRun
                    {
                        Doc = doc.PathName, Title = doc.Title, At = DateTime.Now.Ticks, Build = _context.BuildId, Views = p.Snapshot.Views.Count, Journal = journal.ToString(),
                        ShotsDir = p.ShotsDir, Warnings = new Dictionary<string, int>(p.Warnings), Failures = p.Failures.ToList(), Snapshot = p.Snapshot,
                    };
                    SnapshotFile.Save(savedPath, run);
                    journal.AppendLine("Только отражено, оформление не возвращалось. Запомненное — " + savedPath);
                    var log = Save(journal);
                    _context.Log.Info("Отразить блок: отражено, оформление запомнено — " + savedPath);
                    TaskDialog.Show(Title, "Модель отражена, оформление запомнено.\n\nСохраните модель. Дальше — «Отразить блок» → «Только вернуть " +
                                           "оформление» на нужных листах; не понравилось — Ctrl+Z и снова.\n\nЖурнал: " + log);
                    return;
                }

                Report report;
                var views = p.Snapshot.Views;
                var progress = new ProgressWindow("Восстанавливаю оформление", views.Count);
                new WindowInteropHelper(progress).Owner = app.MainWindowHandle;
                progress.Show();
                // предупреждения Revit на всё время возврата — без окон: обработчик операции их не все видит, часть Revit
                // присылает уже при сохранении (03.12.2026, разработчик: «снова не подавляются» — окна «опорные элементы
                // некорректны», «зависимости не выполняются» при обработчике у каждой операции)
                var quiet = new Dictionary<string, int>();
                void OnRestoreFailures(object sender, FailuresProcessingEventArgs e)
                {
                    var fa = e.GetFailuresAccessor();
                    if (!fa.GetDocument().Equals(doc)) return;
                    foreach (var m in fa.GetFailureMessages())
                    {
                        if (m.GetSeverity() != FailureSeverity.Warning) continue;
                        var text = (m.GetDescriptionText() ?? "").Replace("\r", " ").Replace("\n", " ").Trim();
                        quiet.TryGetValue(text, out var n);
                        quiet[text] = n + 1;
                        fa.DeleteWarning(m);
                    }
                }
                app.Application.FailuresProcessing += OnRestoreFailures;
                try
                {
                    using (var group = new TransactionGroup(doc, "RAS: оформление после отражения"))
                    {
                        group.Start();
                        try
                        {
                            report = new Restorer(doc, map).Run(p.Snapshot, p.RenameGrids, i => progress.Step(i, views[i].Name));
                        }
                        finally
                        {
                            // и при сбое — сделанное на видах остаётся одним Ctrl+Z (DECISIONS.md: «восстановление прервалось —
                            // сделанное остаётся»; проверка 30.11.2026: без этого откатывались все виды)
                            if (group.HasStarted() && !group.HasEnded())
                            {
                                try { group.Assimilate(); }
                                catch (Exception ex) { _context.Log.Error("Отразить блок: операции восстановления не объединены", ex); }
                            }
                        }
                    }
                }
                finally
                {
                    app.Application.FailuresProcessing -= OnRestoreFailures;
                    progress.Close();
                }
                if (quiet.Count > 0)
                {
                    journal.AppendLine($"Предупреждения Revit при возврате оформления — {quiet.Values.Sum()} (окно не показано):");
                    foreach (var w in quiet.OrderByDescending(w => w.Value).Take(15)) journal.AppendLine($"  · {w.Key} — {w.Value}");
                }
                RevitLosses.AddRows(doc, p.Snapshot, p.Failures, report);
                Sheets(doc, report);
                journal.AppendLine($"Revit при отражении (по его сообщениям): на видах листов удалил {report.RevitDeleted}, предупредил — элемент остался — " +
                                   $"{report.RevitKept}; не на видах листов — {report.RevitElsewhere}");
                journal.AppendLine($"Восстановлено: видов {report.Views} (не вышло {report.ViewsFailed}), развёрнуто обратно (смотрели с другой стороны) {report.ViewsTurned}, " +
                                   $"на них прочего отражено обратно {report.OthersTurned}, размерам возвращены стёртые Revit тексты {report.DimensionTexts}, видов возвращено на место листа {report.Viewports} (сдвинуто внутрь листа {report.ViewportsInside}, раздвинуто {report.ViewportsApart}), заголовков видов {report.Labels}, марок отодвинуто от размеров {report.TagsMoved}, линий разрезов подогнано {report.Sections}, значков разрезов отражено обратно {report.SectionMarks}, осей и уровней {report.Datums}, марок {report.Tags}, " +
                                   $"отметок {report.Spots} (как на листе {report.SpotsOnSheet}, оставлено прежних {report.SpotsKept}), размеров целы {report.Dimensions} " +
                                   $"(на прежнюю сторону листа {report.DimensionsMoved}, из них с элементами по обе стороны или снаружи и не дальше от них {report.DimensionsBoth}, из них снаружи чертежа {report.DimensionsOutside}, отражены вместе с элементами {report.DimensionsMirrored}, " +
                                   $"значения изменились {report.DimensionsChanged}), построено заново {report.DimensionsRebuilt}, текстов {report.Texts}, " +
                                   $"прочее на месте {report.Others}, осей переименовано {report.Renamed}; строк итога {report.Rows.Count + report.RowsDropped}");
                // проверка листов (26.11.2026): по каждому листу — что осталось посмотреть, без снимков
                journal.AppendLine($"Проверка листов: налезаний, которых не было до отражения, — отодвинуто {report.ClashesMoved}, осталось {report.ClashesLeft}; " +
                                   $"значения размеров не как до отражения — {report.DimensionsChanged}; семейств-аннотаций, отражённых Revit, — {report.AnnotationFamilies}");
                foreach (var g in report.Rows.Where(r => r.Problem.StartsWith("налезает") || r.Problem.StartsWith("значения изменились") ||
                                                         r.Problem.StartsWith("семейство отражено"))
                                             .GroupBy(r => r.Sheet))
                    journal.AppendLine($"  лист {g.Key}: налезаний {g.Count(r => r.Problem.StartsWith("налезает"))}, " +
                                       $"значений размеров {g.Count(r => r.Problem.StartsWith("значения изменились"))}, " +
                                       $"семейств-аннотаций {g.Count(r => r.Problem.StartsWith("семейство отражено"))}");
                if (p.ShotSheets != null) journal.AppendLine(Shots(app, doc, p.ShotSheets, Path.Combine(p.ShotsDir, p.AfterFolder), "Снимки листов после восстановления"));
                foreach (var n in report.Notes) journal.AppendLine("  · " + n);
                foreach (var r in report.Rows) journal.AppendLine($"  {r.Sheet} | {r.View} | {r.Element} | {r.Problem}");
                if (report.RowsDropped > 0) journal.AppendLine($"  … и ещё {report.RowsDropped} строк — не показаны");
                var path = Save(journal);
                if (path != null && report.Debug.Count > 0)
                {
                    try
                    {
                        File.WriteAllLines(Path.ChangeExtension(path, null) + " — разбор.txt", report.Debug, Encoding.UTF8);
                    }
                    catch (Exception ex)
                    {
                        _context.Log.Error("Отразить блок: разбор не записан", ex);
                    }
                }
                _context.Log.Info("Отразить блок: оформление восстановлено (" + doc.Title + "), журнал — " + path);
                var window = new ResultWindow(report, path, (view, element) =>
                {
                    _showHandler.Set(doc, view, element);
                    _show.Raise();
                });
                new WindowInteropHelper(window).Owner = app.MainWindowHandle;
                window.Show();
            }
            catch (Exception ex)
            {
                _context.Log.Error("Отразить блок: оформление не восстановлено", ex);
                journal.AppendLine("Ошибка: " + ex);
                var lost = "";
                try { lost = Lost(p.Doc, p, journal); }
                catch (Exception) { /* без списка удалённого */ }
                Save(journal);
                TaskDialog.Show(Title, "Восстановление оформления прервалось — подробности в журнале плагина («О плагине» → «Показать журнал ошибок»). " +
                                       "Отражение осталось; отменить всё — Ctrl+Z." + lost);
            }
        }

        private string ShotsFolder() => Path.Combine(_context.LocalDataDir, "Снимки", DateTime.Now.ToString("yyyy-MM-dd HH-mm-ss"));

        /// <summary>
        /// «Только вернуть оформление» (24.11.2026): по запомненному при отражении — на видах отобранных листов; модель уже
        /// отражена. Одна группа операций — одно Ctrl+Z, запомненное остаётся — можно снова.
        /// </summary>
        private void RestoreSaved(UIApplication app, Document doc, SavedRun saved, string savedPath, MirrorWindow window)
        {
            if (saved?.Snapshot == null)
            {
                TaskDialog.Show(Title, "Запомненного отражения нет — сначала «Только отразить и запомнить оформление».");
                return;
            }
            var snapshot = saved.Snapshot;
            var filter = window.ShotsFilterText;
            if (window.OnlyFilteredOn)
            {
                var only = new HashSet<ElementId>(SheetShots.Sheets(doc, filter).SelectMany(s => s.GetAllPlacedViews()));
                snapshot = snapshot.With(snapshot.Views.Where(v => only.Contains(v.Id)).ToList());
                if (snapshot.Views.Count == 0)
                {
                    TaskDialog.Show(Title, $"На листах «{filter}» нет запомненных видов — проверьте, что написано в поле листов.");
                    return;
                }
            }
            // модель — не отражённая как есть: оформление этих видов уже возвращали и не откатили (25.11.2026: прогон 14–41
            // лёг поверх прогонов листов 14 и 15 — размеры, заменённые прошлым прогоном, строились заново из запомненного).
            // Признак — нет размеров и высотных отметок, которые были до отражения и которые Revit при отражении не удалял
            var removedByRevit = new HashSet<ElementId>((saved.Failures ?? new List<RevitFailure>()).SelectMany(f => f.Ids ?? new List<ElementId>()));
            var expected = snapshot.Views.SelectMany(v => v.Dimensions.Select(d => d.Id).Concat(v.Spots.Select(s => s.Id)))
                .Where(id => !removedByRevit.Contains(id)).ToList();
            var gone = expected.Count(id => doc.GetElement(id) == null);
            if (gone >= 3 && gone * 5 >= expected.Count)
            {
                var ask = new TaskDialog(Title)
                {
                    MainInstruction = "Похоже, оформление этих листов уже возвращали",
                    MainContent = $"Из {expected.Count} размеров и высотных отметок, запомненных до отражения, в модели нет {gone} — их заменил " +
                                  "прошлый прогон «Только вернуть оформление». Поверх него результат будет неверным.\n\n" +
                                  "Сначала отмените прошлый прогон (Ctrl+Z), чтобы модель была как сразу после отражения.",
                    CommonButtons = TaskDialogCommonButtons.Cancel,
                    DefaultButton = TaskDialogResult.Cancel,
                };
                ask.AddCommandLink(TaskDialogCommandLinkId.CommandLink1, "Всё равно вернуть оформление");
                if (ask.Show() != TaskDialogResult.CommandLink1) return;
            }
            List<ElementId> shotSheets = null;
            string shotsDir = null;
            if (window.ShotsAfterOn)
            {
                shotSheets = SheetShots.Sheets(doc, filter ?? "").Select(s => s.Id).ToList();
                shotsDir = saved.ShotsDir != null && Directory.Exists(saved.ShotsDir) ? saved.ShotsDir : ShotsFolder();
            }
            var journal = new StringBuilder();
            journal.AppendLine($"Отразить блок — только вернуть оформление — {doc.Title}, {DateTime.Now:dd.MM.yyyy HH:mm}, {Environment.UserName}, Revit {_context.RevitYear}, сборка {_context.BuildId}");
            journal.AppendLine($"По запомненному при отражении: {savedPath} («{saved.Title}», {new DateTime(saved.At):dd.MM.yyyy HH:mm}, сборка {saved.Build})");
            if (window.OnlyFilteredOn) journal.AppendLine($"Только виды листов «{filter}»: {snapshot.Views.Count} из {saved.Snapshot.Views.Count}");
            journal.AppendLine("— журнал отражения —");
            journal.Append(saved.Journal);
            journal.AppendLine("— конец журнала отражения —");
            var p = new Pending
            {
                Doc = doc, Snapshot = snapshot, RenameGrids = window.RenameGrids, Posted = DateTime.Now, Changed = true, Journal = journal.ToString(),
                ShotSheets = shotSheets, ShotsDir = shotsDir, AfterFolder = "после " + DateTime.Now.ToString("HH-mm-ss"), Mode = MirrorMode.RestoreOnly,
                SavedPath = savedPath,
            };
            // предупреждения Revit — уже в журнале отражения; что он удалил или не отразил — строками итога
            p.Failures.AddRange(saved.Failures ?? new List<RevitFailure>());
            Restore(app, p);
        }

        /// <summary>Лист каждой строки итога (номер и имя); строки — по листам, затем по видам.</summary>
        private static void Sheets(Document doc, Report report)
        {
            var sheets = new Dictionary<ElementId, string>();
            foreach (var vp in new FilteredElementCollector(doc).OfClass(typeof(Viewport)).Cast<Viewport>())
                if (doc.GetElement(vp.SheetId) is ViewSheet sheet) sheets[vp.ViewId] = sheet.SheetNumber + " · " + sheet.Name;
            foreach (var r in report.Rows) r.Sheet = r.ViewId != null && sheets.TryGetValue(r.ViewId, out var s) ? s : "—";
            report.Rows = report.Rows.OrderBy(r => r.Sheet, Comparer<string>.Create(NaturalCompare)).ThenBy(r => r.View).ToList();
        }

        /// <summary>«5 · …» раньше «10 · …»: числа в начале — по значению.</summary>
        private static int NaturalCompare(string a, string b)
        {
            var na = new string(a.TakeWhile(char.IsDigit).ToArray());
            var nb = new string(b.TakeWhile(char.IsDigit).ToArray());
            if (na.Length > 0 && nb.Length > 0 && na != nb) return long.Parse(na).CompareTo(long.Parse(nb));
            return string.Compare(a, b, StringComparison.CurrentCultureIgnoreCase);
        }

        /// <summary>Снимки листов в папку — с ходом; строка для журнала: сколько, куда, что не вышло.</summary>
        private static string Shots(UIApplication app, Document doc, List<ElementId> sheets, string folder, string what)
        {
            var errors = new List<string>();
            int done;
            var progress = new ProgressWindow(what, sheets.Count, "Лист");
            new WindowInteropHelper(progress).Owner = app.MainWindowHandle;
            progress.Show();
            try
            {
                done = SheetShots.Export(doc, sheets, folder, (i, name) => progress.Step(i, name), errors);
            }
            finally
            {
                progress.Close();
            }
            var line = new StringBuilder($"{what}: {done} из {sheets.Count} — {folder}");
            foreach (var e in errors.Take(20)) line.Append(Environment.NewLine + "  снимок не вышел — " + e);
            if (errors.Count > 20) line.Append(Environment.NewLine + "  … и ещё " + (errors.Count - 20));
            return line.ToString();
        }

        /// <summary>
        /// Что Revit сам удалил при отражении — и когда оформление не восстановлено: число в сообщение, номера — в журнал (проверка
        /// 30.11.2026: при сбое о 390 удалённых стержнях не говорилось). Ничего не удалено — пусто.
        /// </summary>
        private static string Lost(Document doc, Pending p, StringBuilder journal)
        {
            var ids = p.Failures.Where(f => f.Ids != null && f.Ids.Count <= RevitLosses.MaxIds).SelectMany(f => f.Ids).Distinct()
                .Where(id => doc.GetElement(id) == null).ToList();
            if (ids.Count == 0) return "";
            journal.AppendLine($"Revit при отражении удалил элементов: {ids.Count} — " + string.Join(", ", ids.Select(RevitCompat.Value)));
            return $"\n\nRevit при отражении сам удалил элементов: {ids.Count} (номера — в журнале).";
        }

        private void Fail(UIApplication app, StringBuilder journal, string message)
        {
            journal.AppendLine(message);
            var path = Save(journal);
            TaskDialog.Show(Title, message + (path != null ? "\n\nЖурнал: " + path : ""));
        }

        /// <summary>Журнал запуска — %LocalAppData%\RAS_v_2.0\RAS-Block Mirror Rotation\Журналы; не записался — null.</summary>
        private string Save(StringBuilder journal)
        {
            try
            {
                var dir = Path.Combine(_context.LocalDataDir, "Журналы");
                Directory.CreateDirectory(dir);
                var path = Path.Combine(dir, "Отразить блок " + DateTime.Now.ToString("yyyy-MM-dd HH-mm-ss") + ".log");
                File.WriteAllText(path, journal.ToString(), Encoding.UTF8);
                return path;
            }
            catch (Exception ex)
            {
                _context.Log.Error("Отразить блок: журнал запуска не записан", ex);
                return null;
            }
        }
    }

    /// <summary>Щелчок по строке итога: открыть вид, выделить и показать элемент (внешнее событие — окно итога немодальное).</summary>
    internal sealed class ShowElement : IExternalEventHandler
    {
        private readonly ModuleLog _log;
        private Document _doc;
        private ElementId _view, _element;

        public ShowElement(ModuleLog log) => _log = log;

        public void Set(Document doc, ElementId view, ElementId element)
        {
            _doc = doc;
            _view = view;
            _element = element;
        }

        public void Execute(UIApplication app)
        {
            try
            {
                var uidoc = app.ActiveUIDocument;
                if (uidoc == null || _doc == null || !_doc.IsValidObject || !uidoc.Document.Equals(_doc)) return;
                if (_view != null && _doc.GetElement(_view) is View view) uidoc.ActiveView = view;
                if (_element == null || _doc.GetElement(_element) == null) return;
                uidoc.Selection.SetElementIds(new List<ElementId> { _element });
                uidoc.ShowElements(_element);
            }
            catch (Exception ex)
            {
                _log.Error("Отразить блок: элемент из итога не показан", ex);
            }
        }

        public string GetName() => "RAS: показать элемент из итога";
    }
}
