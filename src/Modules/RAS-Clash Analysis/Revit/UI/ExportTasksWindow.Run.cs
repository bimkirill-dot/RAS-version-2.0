using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Threading;
using RASv2.ClashAnalysis.Export;
using RASv2.ClashAnalysis.Logic;

namespace RASv2.ClashAnalysis.UI
{
    /// <summary>
    /// Выгрузка и статусы строк (DECISIONS.md модуля, «Окно хода — снова», 07.11.2026): ▷ — окно хода (ExportRunWindow: NWC и NWF,
    /// шаг, время, «Отмена»); после — итог запуска каждой строки ветки файлом в папке задачи (RunStates), в списке — значки у галочек
    /// функций (зелёный — без ошибок, красный — ошибки и ↻ — повторить только их, жёлтый — модель изменилась после NWC, «?» — Revit
    /// Server дату не сообщил), «Запуск» и «Время». Плагин только предупреждает — что выгружать, решает человек.
    /// </summary>
    public partial class ExportTasksWindow : IRunView
    {
        private sealed class RunRequest
        {
            /// <summary>Строки запуска: одна — ▷; несколько — «Запустить вместе» (11.11.2026).</summary>
            public List<ExportTask> Tasks;
            public ExportTask Task
            {
                get => Tasks[0];
                set => Tasks = new List<ExportTask> { value };
            }
            /// <summary>«Повторить ошибки» — только эти NWC и NWF; null — всё.</summary>
            public HashSet<string> Only;
            public RowRun Previous;
            /// <summary>По расписанию — без вопросов и в этом Revit (не фоновом); null — человек рядом.</summary>
            public Unattended Unattended;
            /// <summary>Запуск кончился (итог; null — не начат) — следующий в цепочке (расписание, повтор ошибок по частям).</summary>
            public Action<RunOutcome> Done;
        }

        /// <summary>Строка ветки в запуске: её NWC и NWF, когда пошла, когда кончилась (время строки — для «Времени»).</summary>
        private sealed class RowLive
        {
            public HashSet<string> Paths;
            public DateTime? Start;
            public DateTime? End;
        }

        private readonly Dictionary<ExportTask, RowLive> _live = new Dictionary<ExportTask, RowLive>();
        private List<NwcProgress> _runItems = new List<NwcProgress>();
        // окно хода текущего запуска: ход — в него, по пути — время строк
        private ExportRunWindow _runWindow;

        // ── статусы: файлы состояния задач, даты NWC и моделей — в фоне, с запасом на повторные перестройки списка ──
        private readonly Dictionary<string, RunStateFile> _states = new Dictionary<string, RunStateFile>(StringComparer.OrdinalIgnoreCase);
        private readonly Dictionary<string, DateTime?> _nwcTimes = new Dictionary<string, DateTime?>(StringComparer.OrdinalIgnoreCase);
        private readonly Dictionary<string, (DateTime? Date, bool Answered, DateTime At)> _modelDates =
            new Dictionary<string, (DateTime?, bool, DateTime)>(StringComparer.OrdinalIgnoreCase);
        private int _statusGeneration;

        private sealed class RowPlan
        {
            public RowItem Item;
            public string StatePath;
            public List<string> Paths;
            public List<(ExportModel Model, string Nwc)> Models;
        }

        /// <summary>Что у строки: её NWC и NWF (как у ▷), модели с их NWC, файл состояния задачи.</summary>
        private RowPlan PlanOf(RowItem item)
        {
            var jobs = NwcRunPlan.Build(item.Item, Settings, RevitYear, new List<string>());
            var nwf = NwfRunPlan.Build(item.Item, Settings);
            return new RowPlan
            {
                Item = item, StatePath = RunStates.PathOf(item.Item),
                Paths = jobs.Select(j => j.NwcPath).Concat(nwf.Select(n => n.NwfPath)).Distinct(StringComparer.OrdinalIgnoreCase).ToList(),
                Models = jobs.Select(j => (j.Model, j.NwcPath)).ToList(),
            };
        }

        /// <summary>Статусы строк: сначала из того, что уже известно, затем — свежее из файлов и с серверов.</summary>
        private void LoadStatus(List<RowItem> items)
        {
            var generation = ++_statusGeneration;
            var plans = new List<RowPlan>();
            foreach (var item in items)
            {
                try
                {
                    plans.Add(PlanOf(item));
                }
                catch (Exception ex)
                {
                    RASv2.Core.Log.Write("ClashAnalysis", "Задачи выгрузки: статус строки — " + item.Name, ex);
                }
            }
            ApplyStatus(plans);
            var year = RevitYear;
            Task.Run(async () =>
            {
                var states = plans.Select(p => p.StatePath).Where(p => p != null).Distinct(StringComparer.OrdinalIgnoreCase)
                    .ToDictionary(p => p, RunStates.Load, StringComparer.OrdinalIgnoreCase);
                var nwcs = new Dictionary<string, DateTime?>(StringComparer.OrdinalIgnoreCase);
                foreach (var path in plans.SelectMany(p => p.Models.Select(m => m.Nwc)).Distinct(StringComparer.OrdinalIgnoreCase))
                {
                    if (generation != _statusGeneration) return;
                    try { nwcs[path] = File.Exists(path) ? File.GetLastWriteTime(path) : (DateTime?)null; }
                    catch (Exception) { nwcs[path] = null; }
                }
                // файлы и даты NWC — сразу (статус, запуск, время), даты моделей — следом: сервер отвечает дольше
                Post(generation, () =>
                {
                    foreach (var s in states) _states[s.Key] = s.Value;
                    foreach (var n in nwcs) _nwcTimes[n.Key] = n.Value;
                    ApplyStatus(plans);
                });
                Dictionary<string, (DateTime?, bool, DateTime)> known;
                lock (_modelDates) known = _modelDates.ToDictionary(k => k.Key, k => k.Value, StringComparer.OrdinalIgnoreCase);
                // дата модели — свежая в пределах 3 минут: список перестраивается после каждой галочки
                var models = plans.SelectMany(p => p.Models.Select(m => m.Model))
                    .Where(m => !string.IsNullOrWhiteSpace(m.Path) && !(known.TryGetValue(m.Path, out var k) && DateTime.Now - k.Item3 < TimeSpan.FromMinutes(3)))
                    .GroupBy(m => m.Path, StringComparer.OrdinalIgnoreCase).Select(g => g.First()).ToList();
                if (models.Count == 0) return;
                var gate = new SemaphoreSlim(6);
                await Task.WhenAll(models.Select(async m =>
                {
                    await gate.WaitAsync().ConfigureAwait(false);
                    try
                    {
                        var d = await ModelDates.GetAsync(m, year).ConfigureAwait(false);
                        lock (_modelDates) _modelDates[m.Path] = (d.Date, d.Answered, DateTime.Now);
                    }
                    finally
                    {
                        gate.Release();
                    }
                })).ConfigureAwait(false);
                Post(generation, () => ApplyStatus(plans));
            });
        }

        private void Post(int generation, Action action) =>
            Dispatcher.BeginInvoke(new Action(() =>
            {
                if (generation == _statusGeneration) action();
            }));

        private void ApplyStatus(List<RowPlan> plans)
        {
            foreach (var p in plans)
            {
                var file = p.StatePath != null && _states.TryGetValue(p.StatePath, out var f) ? f : null;
                var run = RunStates.Find(file, p.Item.Item);
                var estimate = RunStates.EstimateRow(p.Item.Item, file, t => t == p.Item.Item ? p.Paths : RowPaths(t), out var source);
                List<ModelCheck> checks;
                lock (_modelDates)
                    checks = p.Models.Select(m =>
                    {
                        var has = _modelDates.TryGetValue(m.Model.Path ?? "", out var d);
                        return new ModelCheck
                        {
                            Name = ExportNames.BareName(m.Model.Path), Model = has ? d.Date : null, Answered = !has || d.Answered,
                            Nwc = _nwcTimes.TryGetValue(m.Nwc, out var n) ? n : null,
                        };
                    }).ToList();
                // дату модели ещё не спросили — не «?»: подождать ответа
                var changed = RunStates.Changed(checks.Where(c => c.Model != null || !c.Answered), out var unknown);
                // NWC изменившихся — по имени модели (порядок проверок — как у моделей строки)
                p.Item.ChangedNwc = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
                for (var i = 0; i < checks.Count; i++)
                    if (changed.Contains(checks[i].Name)) p.Item.ChangedNwc[checks[i].Name] = p.Models[i].Nwc;
                p.Item.Paths = p.Paths;
                p.Item.SetStatus(run, changed, unknown, RunStates.EstimateText(estimate),
                    estimate == null ? (p.Paths.Count == 0 ? null : "Ещё не выгружалось — время появится после первой выгрузки")
                    : "Примерно: " + source);
            }
            UpdateWarnings();
        }

        // ── запуск ──

        /// <summary>«Запустить» (▷): несохранённые правки — сначала вопрос; дальше — окно хода.</summary>
        private void Run_Click(object sender, RoutedEventArgs e)
        {
            var task = RowOf(sender).Item;
            if (!Leave()) return;
            // новая строка, от сохранения которой отказались, — исчезла
            if (!_roots.SelectMany(r => r.Self()).Contains(task)) return;
            Start(new RunRequest { Task = task });
        }

        // выгрузка поставлена в Revit и ещё не началась — второй ▷ не ставит вторую
        private bool _starting;
        // фоновый запуск идёт (галочка «Запускать задачи в фоновом Revit»); новые — в очередь, по одному
        private NwcRunner.Session _session;
        private readonly List<RunRequest> _queue = new List<RunRequest>();

        /// <summary>Выгрузка — в Revit: окно немодальное, Revit API — внешним событием, когда Revit свободен (InRevit).</summary>
        private void Start(RunRequest request)
        {
            if (_session != null)
            {
                // тот же запуск уже ждёт — второй раз не ставить
                if (!_queue.Any(q => q.Tasks.SequenceEqual(request.Tasks) && q.Only == null && request.Only == null)) _queue.Add(request);
                ShowBanner("В очереди: " + string.Join(", ", _queue.Select(q => "«" + RunTitle(q) + "»")) +
                           " — запустится после текущей выгрузки.");
                return;
            }
            if (InRevit == null)
            {
                RunOne(request);
                return;
            }
            if (_starting) return;
            _starting = true;
            InRevit(ui =>
            {
                _starting = false;
                Revit = ui;
                RunOne(request);
            });
        }

        /// <summary>
        /// ↻ у красного треугольника функции: заново — только её ошибки (NWC — эти NWC и NWF, в которые они входят; NWF — только
        /// NWF с ошибками). Tag кнопки — «NWC» / «NWF»; «Все» — общая ↻ в кнопках строки (разработчик, 08.11.2026: «общая круглая
        /// стрелочка — повторить все ошибки»): NWC и NWF с ошибками одним запуском (у включённых функций — как их ↻).
        /// </summary>
        private void Retry_Click(object sender, RoutedEventArgs e)
        {
            var row = RowOf(sender);
            var tag = (string)((FrameworkElement)sender).Tag;
            var kinds = tag != "Все" ? new[] { tag } : new[]
            {
                row.NwcRetryVisibility == Visibility.Visible ? "NWC" : null, row.NwfRetryVisibility == Visibility.Visible ? "NWF" : null,
                row.RvtRetryVisibility == Visibility.Visible ? "RVT" : null,
                row.ResaveRetryVisibility == Visibility.Visible ? "RESAVE" : null,
            };
            var errors = row.LastRun?.Errors.Where(x => kinds.Contains(RunStates.KindOf(x.Path))).ToList();
            if (errors == null || errors.Count == 0) return;
            if (!Leave()) return;
            Start(new RunRequest
            {
                Task = row.Item, Previous = row.LastRun,
                Only = new HashSet<string>(errors.Select(x => x.Path), StringComparer.OrdinalIgnoreCase),
            });
        }

        private static string RunTitle(RunRequest request) =>
            (request.Tasks.Count == 1 ? request.Task.Name : "Вместе: " + string.Join(", ", request.Tasks.Select(t => t.Name))) +
            (request.Only != null ? " — повтор ошибок" : "");

        private void RunOne(RunRequest request)
        {
            if (ExportBackground.Load() && request.Unattended == null)
            {
                RunBackground(request);
                return;
            }
            RunOutcome outcome = null;
            var title = RunTitle(request);
            try
            {
                _runWindow = new ExportRunWindow(title, w =>
                {
                    outcome = NwcRunner.Run(w, this, Revit as Autodesk.Revit.UI.UIApplication, request.Tasks, Settings, RevitYear, request.Only,
                        (items, journal) =>
                        {
                            w.SetItems(items, journal);
                            StartLive(request, items);
                        }, request.Unattended);
                    return outcome != null;
                }) { Owner = this };
                // окно хода — обычное (не ShowDialog: тот выключает и Revit): выгрузка идёт здесь же, в вызове от Revit (Revit занят);
                // закончилась — окно с итогом остаётся, Revit свободен. Список, пока идёт, не правится
                IsEnabled = false;
                try
                {
                    _runWindow.Show();
                    _runWindow.RunNow();
                }
                finally
                {
                    IsEnabled = true;
                }
            }
            catch (Exception ex)
            {
                RASv2.Core.Log.Write("ClashAnalysis", "Выгрузка: не запустилась — " + title, ex);
                // по расписанию окно ждало бы человека — причина в итог
                if (request.Unattended != null) request.Unattended.Refused = "не запустилась: " + ex.Message;
                else
                    MessageBox.Show(this, "Выгрузка не запустилась: " + ex.Message + "\nПодробности — в журнале плагина.", Title,
                        MessageBoxButton.OK, MessageBoxImage.Error);
            }
            finally
            {
                // по расписанию окно хода не ждёт человека
                if (request.Unattended != null) _runWindow?.Close();
                _runWindow = null;
            }
            if (outcome != null) Finish(request, outcome);
            _live.Clear();
            _runItems = new List<NwcProgress>();
            // итог — в значки, «Запуск», «Время»
            Refresh();
            request.Done?.Invoke(outcome);
        }

        // ── фоновый запуск (разработчик, 13.11.2026: «поставить задачу на исполнение и при этом пойти создавать дальше задачи») ──

        /// <summary>
        /// План и вопросы — здесь, в вызове от Revit; модели — фоновому Revit; дальше Revit свободен: ход — по таймеру, готовые NWC,
        /// копии и NWF — в фоновом потоке, итог — в строки. Список задач не выключается; новые запуски — в очередь.
        /// </summary>
        private void RunBackground(RunRequest request)
        {
            var title = RunTitle(request);
            NwcRunner.Session session = null;
            try
            {
                _runWindow = new ExportRunWindow(title, null) { Owner = this };
                _runWindow.Show();
                _runWindow.Paint();
                var window = _runWindow;
                session = NwcRunner.Begin(window, Revit as Autodesk.Revit.UI.UIApplication, request.Tasks, Settings, RevitYear, request.Only,
                    (items, journal) =>
                    {
                        window.SetItems(items, journal);
                        StartLive(request, items);
                    }, true);
                if (session == null)
                {
                    // не начато (причина показана) — окно хода не нужно
                    window.Close();
                    _runWindow = null;
                    request.Done?.Invoke(null);
                    Next();
                    return;
                }
                _session = session;
                window.Started();
                session.Send();
                // пропуски — строками окна (здесь же, в вызове от Revit)
                session.Local(this);
            }
            catch (Exception ex)
            {
                RASv2.Core.Log.Write("ClashAnalysis", "Выгрузка: не запустилась — " + title, ex);
                MessageBox.Show(this, "Выгрузка не запустилась: " + ex.Message + "\nПодробности — в журнале плагина.", Title,
                    MessageBoxButton.OK, MessageBoxImage.Error);
                if (session == null)
                {
                    _runWindow?.Close();
                    _runWindow = null;
                    request.Done?.Invoke(null);
                    Next();
                    return;
                }
                session.Broke(ex, this);
                Complete(request, session);
                return;
            }
            Follow(request, session);
        }

        /// <summary>Ход фоновых Revit — раз в секунду, вне вызова от Revit; закончили — готовые NWC, копии, NWF в фоновом потоке.</summary>
        private void Follow(RunRequest request, NwcRunner.Session session)
        {
            var timer = new DispatcherTimer(DispatcherPriority.Background, Dispatcher) { Interval = TimeSpan.FromSeconds(1) };
            timer.Tick += (s, e) =>
            {
                bool finished;
                try
                {
                    finished = session.Tick(this);
                }
                catch (Exception ex)
                {
                    timer.Stop();
                    session.Broke(ex, this);
                    Complete(request, session);
                    return;
                }
                _runWindow?.Tick();
                if (!finished) return;
                timer.Stop();
                var view = new ThreadView(this, Dispatcher);
                Task.Run(() =>
                {
                    try
                    {
                        session.After(view);
                    }
                    catch (Exception ex)
                    {
                        view.Error = ex;
                    }
                }).ContinueWith(t => Dispatcher.BeginInvoke(new Action(() =>
                {
                    if (view.Error != null) session.Broke(view.Error, this);
                    Complete(request, session);
                })));
            };
            timer.Start();
        }

        /// <summary>Фоновый запуск кончился: журнал, итог в строки и в файл задачи, окно хода — с итогом; дальше — очередь.</summary>
        private void Complete(RunRequest request, NwcRunner.Session session)
        {
            RunOutcome outcome = null;
            try
            {
                outcome = session.Close();
            }
            catch (Exception ex)
            {
                RASv2.Core.Log.Write("ClashAnalysis", "Выгрузка: итог не записан — " + RunTitle(request), ex);
            }
            _runWindow?.Done();
            _runWindow = null;
            _session = null;
            try
            {
                if (outcome != null) Finish(request, outcome);
            }
            catch (Exception ex)
            {
                RASv2.Core.Log.Write("ClashAnalysis", "Выгрузка: итог в строки не записан — " + RunTitle(request), ex);
            }
            _live.Clear();
            _runItems = new List<NwcProgress>();
            Refresh();
            request.Done?.Invoke(outcome);
            Next();
        }

        /// <summary>Следующий из очереди; очередь пуста — убрать надпись о ней.</summary>
        private void Next()
        {
            if (_queue.Count == 0)
            {
                if (Banner.Text.StartsWith("В очереди", StringComparison.Ordinal)) Banner.Visibility = Visibility.Collapsed;
                return;
            }
            var next = _queue[0];
            _queue.RemoveAt(0);
            if (_queue.Count == 0 && Banner.Text.StartsWith("В очереди", StringComparison.Ordinal)) Banner.Visibility = Visibility.Collapsed;
            // строку, пока ждала, удалили — пропустить
            var all = _roots.SelectMany(r => r.Self()).ToList();
            next.Tasks = next.Tasks.Where(all.Contains).ToList();
            if (next.Tasks.Count == 0)
            {
                Next();
                return;
            }
            Start(next);
        }

        /// <summary>Фоновый запуск идёт — окно задач не закрывается (иначе итог некуда записать).</summary>
        private bool MayCloseRun()
        {
            if (_session == null) return true;
            MessageBox.Show(this, "Идёт выгрузка в фоновом Revit" + (_queue.Count > 0 ? $" (и {_queue.Count} в очереди)" : "") +
                                  ". Окно задач закроется, когда она кончится; остановить — «Отмена» в окне хода.", Title,
                MessageBoxButton.OK, MessageBoxImage.Information);
            return false;
        }

        /// <summary>Ход из фонового потока (готовые NWC, копии, NWF) — в окно через Dispatcher; ждать — просто ждать.</summary>
        private sealed class ThreadView : IRunView
        {
            private readonly IRunView _ui;
            private readonly Dispatcher _dispatcher;
            public Exception Error;

            public ThreadView(IRunView ui, Dispatcher dispatcher)
            {
                _ui = ui;
                _dispatcher = dispatcher;
            }

            public void Changed(NwcProgress p) => _dispatcher.BeginInvoke(new Action(() => _ui.Changed(p)));

            public void Pump(int milliseconds) => Thread.Sleep(milliseconds);

            public bool Cancelled => _ui.Cancelled;
        }

        /// <summary>Что пойдёт в запуск — по строкам ветки: у каждой её NWC, NWF и RVT; строка запуска — с начала.</summary>
        private void StartLive(RunRequest request, List<NwcProgress> items)
        {
            _runItems = items;
            _live.Clear();
            var inRun = new HashSet<string>(items.Select(p => p.Job.NwcPath), StringComparer.OrdinalIgnoreCase);
            // RVT строки — по её модели (NWC тот же путь; {Дата} в папке RVT — время запуска, заново не вычислить)
            var rvtOf = items.Where(p => p.Job.RvtPath != null).ToDictionary(p => p.Job.NwcPath, p => p.Job.RvtPath, StringComparer.OrdinalIgnoreCase);
            var resaveOf = items.Where(p => p.Job.Resave).ToDictionary(p => p.Job.NwcPath, p => RunStates.ResaveKey(p.Job.Model.Path), StringComparer.OrdinalIgnoreCase);
            // «Запустить вместе» — у каждой строки запуска только её NWC и NWF (одна строка — всё, что в запуске)
            foreach (var start in request.Tasks)
                foreach (var row in start.Self())
                {
                    if (_live.ContainsKey(row)) continue;
                    var isStart = row == start;
                    var paths = new HashSet<string>(RowPaths(row).Where(inRun.Contains), StringComparer.OrdinalIgnoreCase);
                    if (isStart && request.Tasks.Count == 1) paths.UnionWith(inRun);
                    if (row.Settings.MakeRvt || isStart)
                        foreach (var n in paths.ToList())
                            if (rvtOf.TryGetValue(n, out var rvt)) paths.Add(rvt);
                    if (row.Settings.Resave || isStart)
                        foreach (var n in paths.ToList())
                            if (resaveOf.TryGetValue(n, out var key)) paths.Add(key);
                    if (paths.Count == 0) continue;
                    _live[row] = new RowLive { Paths = paths, Start = isStart ? DateTime.Now : (DateTime?)null };
                }
        }

        private List<string> RowPaths(ExportTask row) =>
            NwcRunPlan.Build(row, Settings, RevitYear, new List<string>()).Select(j => j.NwcPath)
                .Concat(NwfRunPlan.Build(row, Settings).Select(n => n.NwfPath)).ToList();

        /// <summary>Итог — каждой строке ветки (и в файл задачи — его видят все); время NWC и NWF — для «Времени».</summary>
        private void Finish(RunRequest request, RunOutcome outcome)
        {
            var itemTimes = new Dictionary<string, double>(StringComparer.OrdinalIgnoreCase);
            foreach (var p in outcome.Items.Where(p => p.Time > TimeSpan.Zero)) itemTimes[p.Job.NwcPath] = p.Time.TotalSeconds;
            ItemResult Result(NwcState s) => s == NwcState.Done ? ItemResult.Done : s == NwcState.Failed ? ItemResult.Failed : ItemResult.Skipped;
            // модель — NWC и RVT по отдельности (одно открытие, две функции; 08.11.2026): NWC выключена — пропуск
            var results = outcome.Items.Select(p => (p.Job.NwcPath, p.Job.ModelName,
                p.Job.Off && !p.Job.IsNwf ? ItemResult.Skipped : Result(p.Nwc ?? p.State),
                p.Job.Off && !p.Job.IsNwf ? p.Job.NwcSkip ?? p.Job.Skip ?? "выгрузка NWC выключена (галочка «NWC»)" : p.NwcNote ?? p.Note ?? p.Job.Skip)).ToList();
            results.AddRange(outcome.Items.Where(p => p.Job.RvtPath != null).Select(p => (p.Job.RvtPath, p.Job.ModelName,
                Result(p.Rvt ?? p.State), p.RvtNote ?? p.Note ?? p.Job.Skip)));
            results.AddRange(outcome.Items.Where(p => p.Job.Resave).Select(p => (RunStates.ResaveKey(p.Job.Model.Path), p.Job.ModelName,
                Result(p.Resave ?? p.State), p.ResaveNote ?? p.Note ?? p.Job.Skip)));
            // повтор ошибок: NWC, которую не повторяли (повтор только RVT), — не в итог
            if (request.Only != null) results.RemoveAll(r => RunStates.KindOf(r.Item1) == "NWC" && !request.Only.Contains(r.Item1));
            var now = DateTime.Now;
            var records = new List<RowRun>();
            foreach (var pair in _live)
            {
                var row = pair.Key;
                var live = pair.Value;
                var isStart = request.Tasks.Contains(row);
                // вместе — у строки запуска своё время (её NWC и NWF), не всего запуска
                var seconds = isStart && request.Tasks.Count == 1 ? outcome.Elapsed.TotalSeconds
                    : live.Start != null ? ((live.End ?? now) - live.Start.Value).TotalSeconds : 0;
                var previous = request.Only != null ? (row == request.Task ? request.Previous : FindRun(row)) : null;
                records.Add(RunStates.Record(row, live.Paths, results, outcome.Started, seconds, outcome.Journal,
                    isStart ? outcome.Notes : null, request.Only, previous, itemTimes));
            }
            var times = outcome.Items.Where(p => p.State == NwcState.Done && p.Time > TimeSpan.Zero)
                .Select(p => new ItemTime { Path = p.Job.NwcPath, Seconds = p.Time.TotalSeconds, At = now }).ToList();
            // строки разных задач — в файлы своих задач
            foreach (var group in records.Zip(_live.Keys, (r, row) => (r, path: RunStates.PathOf(row))).Where(x => x.path != null)
                         .GroupBy(x => x.path, StringComparer.OrdinalIgnoreCase))
                Save(group.Key, group.Select(x => x.r).ToList(), times);
        }

        private void Save(string path, List<RowRun> records, List<ItemTime> times)
        {
            try
            {
                RunStates.Save(path, records, times);
                _states[path] = RunStates.Load(path);
            }
            catch (Exception ex)
            {
                // не записалось на сервер — хотя бы у себя до закрытия окна
                RASv2.Core.Log.Write("ClashAnalysis", "Задачи выгрузки: состояние запуска не записано — " + path, ex);
                if (!_states.TryGetValue(path, out var file)) _states[path] = file = new RunStateFile();
                foreach (var r in records)
                {
                    file.Rows.RemoveAll(x => string.Equals(x.Key, r.Key, StringComparison.OrdinalIgnoreCase));
                    file.Rows.Add(r);
                }
                ShowBanner("Итог выгрузки не записан в папку задачи (" + ex.Message + ") — у коллег статус не обновится.");
            }
        }

        private RowRun FindRun(ExportTask row)
        {
            var path = RunStates.PathOf(row);
            return path != null && _states.TryGetValue(path, out var f) ? RunStates.Find(f, row) : null;
        }

        // ── несколько строк: Ctrl / Shift / Ctrl+A — пакетное копирование и удаление (разработчик, 07.11.2026) ──

        /// <summary>Ctrl+щелчок — добавить или убрать строку, Shift+щелчок — все строки от прежней до этой (как в проводнике).</summary>
        private void Pick(ExportTask item, bool range)
        {
            if (_picked.Count == 0)
            {
                // выбранная строка с правками в панели — сначала вопрос
                if (_selected != null && !Leave()) return;
                if (_selected != null && _roots.SelectMany(r => r.Self()).Contains(_selected))
                {
                    _picked.Add(_selected);
                    _anchor = _selected;
                }
            }
            var order = _items.Select(i => i.Item).ToList();
            if (range && _anchor != null && order.Contains(_anchor))
            {
                int a = order.IndexOf(_anchor), b = order.IndexOf(item);
                foreach (var t in order.Skip(Math.Min(a, b)).Take(Math.Abs(a - b) + 1))
                    if (!_picked.Contains(t)) _picked.Add(t);
            }
            else
            {
                if (!_picked.Remove(item)) _picked.Add(item);
                _anchor = item;
            }
            ShowPicked();
        }

        /// <summary>Справа — «Выбрано: N строк», их список и «Копировать», «Удалить»; одна строка — её настройки, как обычно.</summary>
        private void ShowPicked()
        {
            if (_picked.Count <= 1)
            {
                var one = _picked.FirstOrDefault();
                _picked.Clear();
                Show(one);
                return;
            }
            _selected = null;
            _panel = null;
            var n = _picked.Count;
            var rows = ExportNodes.Rows(_roots, new HashSet<ExportTask>()).Where(r => _picked.Contains(r.Item)).ToList();
            var box = new System.Windows.Controls.StackPanel { Margin = new Thickness(24, 18, 24, 18) };
            box.Children.Add(new System.Windows.Controls.TextBlock
            {
                Text = $"Выбрано: {n} {ExportTask.RowsWord(n)}", FontSize = 14, FontWeight = FontWeights.SemiBold,
            });
            box.Children.Add(new System.Windows.Controls.TextBlock
            {
                Text = string.Join("\n", rows.Take(15).Select(r => r.Number + "   " + r.Item.Name)) + (rows.Count > 15 ? "\n…" : ""),
                Foreground = (System.Windows.Media.Brush)FindResource("Muted"), TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 8, 0, 16),
            });
            var buttons = new System.Windows.Controls.WrapPanel();
            // «Запустить вместе» (разработчик, 11.11.2026): одна NWC — один раз на все выбранные строки; снятые галочкой — не запускаются
            var together = ExportTask.Outermost(_roots, _picked).Where(t => !t.IsSkipped).ToList();
            var run = new System.Windows.Controls.Button
            {
                Content = "▷  Запустить вместе", Style = (Style)FindResource("PrimaryButton"), MinWidth = 150, Margin = new Thickness(0, 0, 8, 8),
                IsEnabled = together.Count > 1,
                ToolTip = together.Count > 1
                    ? "Одним запуском: каждая модель открывается один раз; та же модель у другой строки в другой папке — копией NWC. NWF — у каждой строки свои"
                    : "Выберите хотя бы две строки (не подзадачи друг друга)",
            };
            System.Windows.Controls.ToolTipService.SetShowOnDisabled(run, true);
            run.Click += (s, e) =>
            {
                if (!Leave()) return;
                var all = _roots.SelectMany(r => r.Self()).ToList();
                var tasks = together.Where(all.Contains).ToList();
                if (tasks.Count > 0) Start(new RunRequest { Tasks = tasks });
            };
            buttons.Children.Add(run);
            var copy =new System.Windows.Controls.Button { Content = "Копировать", MinWidth = 120, Margin = new Thickness(0, 0, 8, 8) };
            copy.Click += (s, e) => CopyPicked();
            var delete = new System.Windows.Controls.Button { Content = "Удалить", MinWidth = 120, Margin = new Thickness(0, 0, 8, 8) };
            delete.Click += (s, e) => DeletePicked();
            var clear = new System.Windows.Controls.Button
            {
                Content = "Снять выбор", Style = (Style)FindResource("LinkButton"), VerticalAlignment = VerticalAlignment.Center,
                Margin = new Thickness(4, 0, 0, 8),
            };
            clear.Click += (s, e) => ClearPicked();
            buttons.Children.Add(copy);
            buttons.Children.Add(delete);
            buttons.Children.Add(clear);
            box.Children.Add(buttons);
            Side.Content = box;
            foreach (var i in _items) i.IsSelected = _picked.Contains(i.Item);
        }

        private void ClearPicked()
        {
            _picked.Clear();
            Show(null);
        }

        /// <summary>Копии выбранных — с подзадачами, «(2)» в названии; подзадача — под своей строкой, задача — в конец; сразу на сервер.</summary>
        private void CopyPicked()
        {
            if (_picked.Count == 0) return;
            var copies = ExportTask.CopyRows(_roots, _picked, NextOrder);
            foreach (var top in copies.Select(ExportNodes.Root).Distinct().ToList()) SaveTop(top);
            foreach (var c in copies.Where(c => c.Parent != null)) _collapsed.Remove(c.Parent);
            // выбраны — копии: видно, что появилось, их можно сразу удалить, если лишние
            var all = _roots.SelectMany(r => r.Self()).ToList();
            _picked.Clear();
            _picked.AddRange(copies.Where(all.Contains));
            Refresh();
            ShowPicked();
        }

        /// <summary>Удалить выбранные (с подзадачами) — после вопроса; задача — её файл на сервере, подзадача — из своей задачи.</summary>
        private void DeletePicked()
        {
            var rows = ExportTask.Outermost(_roots, _picked);
            if (rows.Count == 0) return;
            var inner = rows.Sum(t => t.Descendants);
            var text = $"Удалить {rows.Count} {ExportTask.RowsWord(rows.Count)}" + (inner > 0 ? $" и {inner} {ExportTask.SubtasksWord(inner)} в них" : "") + "?\n\n" +
                       string.Join("\n", rows.Take(12).Select(t => "• " + t.Name)) + (rows.Count > 12 ? "\n…" : "");
            if (MessageBox.Show(this, text, Title, MessageBoxButton.YesNo, MessageBoxImage.Question, MessageBoxResult.No) != MessageBoxResult.Yes) return;
            var touched = new List<ExportTask>();
            foreach (var t in rows)
            {
                if (t.Parent != null)
                {
                    var root = ExportNodes.Root(t);
                    ExportNodes.RemoveRow(t);
                    if (!touched.Contains(root)) touched.Add(root);
                    continue;
                }
                try
                {
                    _store.DeleteProject(t);
                    _roots.Remove(t);
                }
                catch (Exception ex)
                {
                    RASv2.Core.Log.Write("ClashAnalysis", "Задачи выгрузки: задача не удалена с сервера — " + t.Name, ex);
                    MessageBox.Show(this, "Задача «" + t.Name + "» не удалена: " + ex.Message, Title, MessageBoxButton.OK, MessageBoxImage.Error);
                }
            }
            foreach (var root in touched.Where(_roots.Contains)) SaveTop(root);
            _picked.Clear();
            Refresh();
            Show(null);
        }

        /// <summary>Ctrl+A — выбрать все строки списка, Delete — удалить выбранные, Esc — снять выбор (не когда печатают в панели).</summary>
        private void Window_PreviewKeyDown(object sender, System.Windows.Input.KeyEventArgs e)
        {
            for (var f = System.Windows.Input.Keyboard.FocusedElement as DependencyObject; f != null; f = System.Windows.Media.VisualTreeHelper.GetParent(f))
                if (f == Side || f is System.Windows.Controls.TextBox) return;
            var ctrl = System.Windows.Input.Keyboard.Modifiers == System.Windows.Input.ModifierKeys.Control;
            if (e.Key == System.Windows.Input.Key.A && ctrl && _items.Count > 1)
            {
                if (_picked.Count == 0 && _selected != null && !Leave()) return;
                _picked.Clear();
                _picked.AddRange(_items.Select(i => i.Item));
                ShowPicked();
                e.Handled = true;
            }
            else if (e.Key == System.Windows.Input.Key.Delete && _picked.Count > 1)
            {
                DeletePicked();
                e.Handled = true;
            }
            else if (e.Key == System.Windows.Input.Key.Escape && _picked.Count > 0)
            {
                ClearPicked();
                e.Handled = true;
            }
        }

        // ── ход — в окно хода; по пути — когда строки ветки пошли и кончились ──

        void IRunView.Changed(NwcProgress p)
        {
            var now = DateTime.Now;
            foreach (var live in _live.Values.Where(l => l.Paths.Contains(p.Job.NwcPath)))
            {
                if (p.State == NwcState.Working && live.Start == null) live.Start = now;
                if (live.End == null && _runItems.Where(x => live.Paths.Contains(x.Job.NwcPath)).All(Finished))
                {
                    live.Start = live.Start ?? now;
                    live.End = now;
                }
            }
            _runWindow?.Changed(p);
        }

        void IRunView.Pump(int milliseconds) => _runWindow?.Pump(milliseconds);

        bool IRunView.Cancelled => _runWindow?.Cancelled == true;

        private static bool Finished(NwcProgress p) => p.State == NwcState.Done || p.State == NwcState.Failed || p.State == NwcState.Skipped;
    }
}
