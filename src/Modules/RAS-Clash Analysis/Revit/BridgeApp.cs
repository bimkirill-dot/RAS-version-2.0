using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Windows.Interop;
using Autodesk.Revit.DB;
using Autodesk.Revit.UI;
using Autodesk.Revit.UI.Events;
using RASv2.ClashAnalysis.Bridge;
using RASv2.ClashAnalysis.Export;
using RASv2.ClashAnalysis.Logic;
using RASv2.ClashAnalysis.Reports;
using RASv2.ClashAnalysis.Showing;
using RASv2.ClashAnalysis.UI;
using RASv2.Core;

namespace RASv2.ClashAnalysis
{
    /// <summary>
    /// Работа модуля: мост (просьбы сайта), очередь в Revit, личный вид, «Настройки вида» на ленте. События Revit —
    /// через ядро (PRINCIPLES.md, раздел 4).
    /// </summary>
    internal sealed class BridgeApp
    {
        /// <summary>
        /// Свой сайт — адрес от ядра (RasPaths.SiteOf; PRINCIPLES.md, раздел 4: адреса — не в коде модуля); просьбы моста — только
        /// с него (и с этого компьютера), «Коллизии элемента» открывают его. Нет адреса — сайт на этом компьютере.
        /// </summary>
        private string _site = "http://localhost:5080";
        private static readonly TimeSpan StatusEvery = TimeSpan.FromSeconds(2);

        public static BridgeApp Instance { get; private set; }

        private ModuleLog _log;
        private int _year;
        private string _settingsPath;
        private volatile ViewSettings _settings = new ViewSettings();
        private BridgeServer _server;
        private ShowQueue _queue;
        private ClashViews _views;
        private volatile byte[] _status;
        private DateTime _statusAt;
        // «Задачи выгрузки» — общее хранилище на сервере (Data\RAS-Clash Analysis\Задачи выгрузки): видят все специалисты
        private string _exportDir;
        // этот Revit запущен фоновым выгрузчиком NWC (модели своей версии для Revit другой версии) — иначе null
        private NwcWorker _worker;
        // этот Revit открыт планировщиком Windows — выгрузка по расписанию (18.11.2026); иначе — обычный: пропуски при запуске, уведомления
        private bool _scheduled;
        private bool _scheduleStarted, _scheduleChecked;
        private UIApplication _app;
        private System.Threading.Timer _waker;
        private System.Windows.Threading.DispatcherTimer _toasts;
        // Revit без человека (фоновый выгрузчик, расписание): окна других плагинов — закрывать, «неподписанная надстройка» — «Всегда
        // загружать» (08.12.2026)
        private WindowSweeper _sweeper;
        private volatile IntPtr _mainWindow;

        internal void Start(IModuleContext context)
        {
            Instance = this;
            _log = context.Log;
            if (!string.IsNullOrEmpty(context.SiteAddress)) _site = context.SiteAddress;
            _year = context.RevitYear;
            _settingsPath = Path.Combine(context.UserDataDir, "view-settings.json");
            _settings = ViewSettings.Load(_settingsPath);
            // задачи и общие настройки «Менеджера задач» — у каждого свои (разработчик, 08.11.2026: «отменим многопользовательскую
            // лабуду — пусть у каждого пользователя будут свои задачи»): %AppData%\RAS_v_2.0\RAS-Clash Analysis\Задачи выгрузки; было —
            // общая папка на сервере; оттуда — один раз только общие настройки (задачи — нет: 09.11.2026, у нового пользователя
            // в первый же раз оказывались чужие задачи)
            _exportDir = Path.Combine(context.UserDataDir, "Задачи выгрузки");
            TakeShared(Path.Combine(context.SharedDataDir, "Задачи выгрузки"), _exportDir);
            var window = IntPtr.Zero;
            try { window = context.Application.MainWindowHandle; }
            catch (Exception) { /* окна ещё нет — Revit вперёд выходить не будет, остальное работает */ }
            _views = new ClashViews(Environment.UserName, _log);
            _queue = new ShowQueue((app, request) => ClashShow.Run(app, request, _views, _settings), window, _log);
            _status = BridgeProtocol.Write(new StatusReply { Revit = _year });

            // ← прицел: из Revit на сайт (разработчик, 20.10.2026: «вот на ней уже можно и прицел»)
            var clashes = context.AddButton("ElementClashes", "Коллизии\nэлемента", typeof(ElementClashesCommand),
                "Открыть на сайте коллизий все коллизии выделенного элемента (в связи — выделите клавишей Tab)", icon: "ElementClashes");
            clashes.LongDescription = "Выделите элемент — в модели или в связи (Tab) — и нажмите: браузер откроет его коллизии во всех статусах. " +
                                      "Коллизий нет — сайт так и напишет.";

            var ids = context.AddButton("LinkedId", "ID элемента\nсвязи", typeof(ElementIdCommand),
                "Показать номер (ID) выделенного элемента связи — выделите его клавишей Tab; номер можно скопировать", icon: "LinkedId");
            ids.LongDescription = "«ID выбранного» Revit не показывает номер элемента в связи. Выделите элемент в связи (Tab) и нажмите — " +
                                  "откроется окно с номером. Выделено несколько — номера всех; элемент самой модели — тоже.";

            var settings = context.AddButton("ViewSettings", "Настройки\nвида", typeof(ViewSettingsCommand),
                "Как открывать коллизию по «Показать в Revit»: тип вида, категории элементов, обрезка, покраска, прозрачность, стиль, предупреждения", icon: "ViewSettings");
            settings.AvailabilityClassName = typeof(AlwaysAvailable).FullName;
            settings.LongDescription = "Настройки — ваши, у коллег свои. На сайте коллизий «Показать в Revit» открывает личный вид: " +
                                       "3D, план, разрез или «Авто» по элементам; закрыли вкладку вида — он удаляется из модели.";

            // «Задачи выгрузки» (DECISIONS.md модуля): нужна и в пустом Revit — модели выгрузка открывает сама
            var export = context.AddButton("ExportTasks", "Задачи\nвыгрузки", typeof(ExportTasksCommand),
                "Задачи выгрузки NWC: проекты, блоки, критичность — папки, вид, модели", icon: "ExportTasks");
            export.AvailabilityClassName = typeof(AlwaysAvailable).FullName;
            export.LongDescription = "Создайте задачу (проект) и подзадачи (блоки) — выгрузка NWC пройдёт сама: копия модели без связей, " +
                                     "вид по шаблону отдела, NWC в папку по общим правилам. Открытый проект не нужен.";

            var events = context.Events;
            events.Idling(OnIdling);
            if (NwcWorker.Requested(_year))
            {
                _worker = new NwcWorker(_year, _log);
                _worker.Start();
            }
            events.DocumentOpened((s, e) => _views.Opened(e.Document));
            events.DocumentClosing((s, e) => _views.Closing(e.Document));

            _scheduled = _worker == null && Environment.GetEnvironmentVariable(ScheduleBook.EnvVar) == "1";
            if (_scheduled) _log.Info("Расписание: Revit открыт планировщиком Windows — выгрузит, что пора, и закроется");
            if (_worker != null || _scheduled)
            {
                WindowSweeper.HookOwnWindows();
                _sweeper = new WindowSweeper(System.Diagnostics.Process.GetCurrentProcess().Id, () => _mainWindow, m => _log.Info("Revit без человека: " + m));
            }
            // фоновый выгрузчик и Revit по расписанию — без моста: «Показать в Revit» с сайта не должна уйти в свёрнутый Revit без человека
            if (_worker != null || _scheduled) return;
            _server = BridgeServer.Start(_site, () => _status, _queue.Ask, _log);
            if (_server != null) _log.Info("Мост запущен: 127.0.0.1:" + _server.Port + ", сайт — " + _site);
        }

        internal void Stop()
        {
            _server?.Dispose();
            _sweeper?.Dispose();
        }

        /// <summary>«Коллизии элемента»: выделенное — на сайт; ничего не выделено — подсказка.</summary>
        internal void OpenElementClashes(UIDocument uidoc)
        {
            try
            {
                if (uidoc == null)
                {
                    TaskDialog.Show("Коллизии элемента", "Откройте модель и выделите элемент.");
                    return;
                }
                var hint = ElementClashes.Open(uidoc, _site);
                if (hint != null) TaskDialog.Show("Коллизии элемента", hint);
            }
            catch (Exception ex)
            {
                _log.Error("Коллизии элемента: сайт не открыт", ex);
                TaskDialog.Show("Коллизии элемента", "Не удалось открыть сайт коллизий — подробности в журнале плагина («О плагине» → «Показать журнал ошибок»).");
            }
        }

        /// <summary>«ID элемента связи»: номера выделенного — окном; ничего не выделено — подсказка.</summary>
        internal void ShowElementIds(UIApplication app)
        {
            const string title = "ID элемента связи";
            try
            {
                var uidoc = app.ActiveUIDocument;
                if (uidoc == null)
                {
                    TaskDialog.Show(title, "Откройте модель и выделите элемент.");
                    return;
                }
                var items = ElementIds.Selected(uidoc, out var wholeLinks);
                if (items.Count == 0)
                {
                    TaskDialog.Show(title, wholeLinks > 0
                        ? "Выделена связь целиком. Выделите элемент внутри связи: наведите на него и нажимайте Tab, пока он не подсветится, затем щёлкните."
                        : "Выделите элемент в связи (клавишей Tab) и нажмите «ID элемента связи» ещё раз.");
                    return;
                }
                var window = new ElementIdWindow(items);
                new WindowInteropHelper(window).Owner = app.MainWindowHandle;
                window.ShowDialog();
            }
            catch (Exception ex)
            {
                _log.Error("ID элемента связи: окно не открылось", ex);
                TaskDialog.Show(title, "Не удалось показать номер — подробности в журнале плагина («О плагине» → «Показать журнал ошибок»).");
            }
        }

        /// <summary>Окно «Настройки вида»; сохранённое действует со следующего «Показать в Revit».</summary>
        internal void ShowSettings(IntPtr owner, Document doc)
        {
            try
            {
                // список категорий — из открытой модели, в контексте команды (окно модальное)
                var window = new ViewSettingsWindow(_settings, doc == null || doc.IsFamilyDocument ? null : (Func<List<CategoryItem>>)(() => ClashCategories.List(doc)));
                if (owner != IntPtr.Zero) new WindowInteropHelper(window).Owner = owner;
                if (window.ShowDialog() != true) return;
                window.Result.Save(_settingsPath);
                _settings = window.Result;
            }
            catch (Exception ex)
            {
                _log.Error("Настройки вида не сохранены", ex);
                TaskDialog.Show("RAS-Clash Analysis", "Настройки вида не сохранены — подробности в журнале плагина («О плагине» → «Показать журнал ошибок»).");
            }
        }

        /// <summary>
        /// Своей папки ещё нет — общие настройки (шестерёнка) из прежней общей папки на сервере копией, как начальные (общая папка не
        /// меняется). Задачи не копируются (разработчик, 09.11.2026: «пользователь первый раз открывает менеджер задач, а у него уже
        /// есть какие-то задачи») — новый пользователь начинает с пустого списка. Не вышло — по умолчанию: причина — в журнал плагина.
        /// </summary>
        private void TakeShared(string shared, string mine)
        {
            try
            {
                if (Directory.Exists(mine)) return;
                var common = Path.Combine(shared, "Общие настройки.json");
                if (!File.Exists(common)) return;
                Directory.CreateDirectory(mine);
                File.Copy(common, Path.Combine(mine, "Общие настройки.json"), false);
                _log.Info("Менеджер задач: общие настройки — из прежней общей папки " + shared + " в свою " + mine);
            }
            catch (Exception ex)
            {
                _log.Error("Менеджер задач: общие настройки из прежней общей папки не скопированы — " + shared, ex);
            }
        }

        // «Менеджер задач» — немодальный (разработчик, 08.11.2026: «чтобы с Revit можно было взаимодействовать, пока открыто окно»):
        // одно окно на Revit; Revit API из него — внешним событием (RevitCalls)
        private ExportTasksWindow _tasksWindow;
        private RevitCalls _revitCalls;

        internal void ShowExportTasks(UIApplication app)
        {
            try
            {
                if (_tasksWindow != null)
                {
                    if (_tasksWindow.WindowState == System.Windows.WindowState.Minimized) _tasksWindow.WindowState = System.Windows.WindowState.Normal;
                    _tasksWindow.Activate();
                    return;
                }
                // внешнее событие создаётся здесь — внутри команды Revit
                if (_revitCalls == null) _revitCalls = new RevitCalls((what, ex) => _log.Error(what, ex));
                var calls = _revitCalls;
                var window = new ExportTasksWindow(new ExportStore(_exportDir, Environment.UserName))
                {
                    RevitYear = _year, Revit = app, InRevit = action => calls.Post(ui => action(ui)),
                };
                // без владельца: своё окно на панели задач — Revit сворачивается отдельно (разработчик, 08.11.2026: «хочу сворачивать
                // Revit»); вложенные окна Revit не выключают (RevitFree)
                UI.RevitFree.RevitWindow = app.MainWindowHandle;
                window.WindowStartupLocation = System.Windows.WindowStartupLocation.CenterScreen;
                window.ShowInTaskbar = true;
                window.Closed += (s, e) => _tasksWindow = null;
                _tasksWindow = window;
                window.Show();
            }
            catch (Exception ex)
            {
                _log.Error("Задачи выгрузки: окно не открылось", ex);
                TaskDialog.Show("Задачи выгрузки", "Окно не открылось — подробности в журнале плагина («О плагине» → «Показать журнал ошибок»).");
            }
        }

        private void OnIdling(object sender, IdlingEventArgs e)
        {
            if (!(sender is UIApplication app)) return;
            if (_sweeper != null && _mainWindow == IntPtr.Zero) _mainWindow = app.MainWindowHandle;
            _worker?.OnIdling(app);
            _app = app;
            if (_scheduled && !_scheduleStarted)
            {
                _scheduleStarted = true;
                StartScheduled(app);
            }
            else if (!_scheduled && _worker == null && !_scheduleChecked)
            {
                _scheduleChecked = true;
                CheckSchedule(app);
            }
            _queue.EnsureEvent();
            _views.OnIdling();
            if (DateTime.UtcNow - _statusAt < StatusEvery) return;
            _statusAt = DateTime.UtcNow;
            _status = BridgeProtocol.Write(Status(app));
        }

        // ── расписание «Менеджера задач» (DECISIONS.md модуля, «Расписание задач», 18.11.2026) ──

        /// <summary>
        /// Revit открыт планировщиком Windows: свернуться, открыть «Менеджер задач» (свёрнутым), выгрузить, что пора, — по очереди, без
        /// вопросов; потом закрыться. Свёрнутый Revit без мыши может не взяться за внешнее событие — будить пустым сообщением.
        /// </summary>
        private void StartScheduled(UIApplication app)
        {
            try
            {
                var main = app.MainWindowHandle;
                ShowWindow(main, ShowMinNoActive);
                _waker = new System.Threading.Timer(_ => PostMessage(main, 0, IntPtr.Zero, IntPtr.Zero), null, TimeSpan.FromSeconds(2), TimeSpan.FromSeconds(2));
                ShowExportTasks(app);
                if (_tasksWindow == null)
                {
                    Exit(app, "окно «Менеджера задач» не открылось");
                    return;
                }
                _tasksWindow.WindowState = System.Windows.WindowState.Minimized;
                _tasksWindow.RunScheduled(() => Exit(app, "выгрузка по расписанию закончена"));
            }
            catch (Exception ex)
            {
                _log.Error("Расписание: выгрузка не запустилась", ex);
                Exit(app, "ошибка");
            }
        }

        private void Exit(UIApplication app, string why)
        {
            _waker?.Dispose();
            _log.Info("Расписание: " + why + " — Revit закрывается");
            try
            {
                app.PostCommand(RevitCommandId.LookupPostableCommandId(PostableCommand.ExitRevit));
            }
            catch (Exception ex)
            {
                _log.Error("Расписание: Revit не закрылся", ex);
            }
        }

        /// <summary>
        /// Обычный Revit, при запуске: учёт расписаний и запись в планировщике — по задачам; пропущенные и выполненные с ошибками —
        /// одним окном; дальше раз в 30 с — уведомление, если выгрузка по расписанию кончилась, пока Revit открыт.
        /// </summary>
        private void CheckSchedule(UIApplication app)
        {
            try
            {
                // внешнее событие — здесь (в простое Revit можно): кнопки окна пропусков открывают «Менеджер задач» уже не из Revit
                if (_revitCalls == null) _revitCalls = new RevitCalls((what, ex) => _log.Error(what, ex));
                var roots = new ExportStore(_exportDir, Environment.UserName).LoadProjects();
                ScheduleTask.Update(roots, (what, ex) => _log.Error(what, ex));
                var book = ScheduleBook.Load();
                var now = DateTime.Now;
                var notices = ScheduleBook.Due(book, roots, now).Where(d => d.Missed)
                    .Select(d => new ScheduleNotice { Key = d.Entry.Key, Name = d.Entry.Name, MissedAt = d.At }).ToList();
                foreach (var e in book.Entries.Where(e => !e.Notified && e.DoneAt != null))
                {
                    e.Notified = true;
                    if (e.Errors > 0 || (e.Notes?.Count ?? 0) > 0) notices.Add(new ScheduleNotice { Key = e.Key, Name = e.Name, Result = e });
                }
                ScheduleBook.Save(book);
                if (notices.Count > 0)
                {
                    var window = new ScheduleWindow(notices, n => WithTasks(app, w => w.RunOwnerNow(n.Key)), Skip, OpenJournal,
                        n => WithTasks(app, w => w.RetryOwner(n.Key)));
                    new WindowInteropHelper(window).Owner = app.MainWindowHandle;
                    window.Show();
                }
            }
            catch (Exception ex)
            {
                _log.Error("Расписание: проверка при запуске Revit не прошла", ex);
            }
            _toasts = new System.Windows.Threading.DispatcherTimer { Interval = TimeSpan.FromSeconds(30) };
            _toasts.Tick += (s, e) => Toasts();
            _toasts.Start();
        }

        /// <summary>«Не выполнять» — пропущенный запуск обработан, ждать следующего; что ответить в окне.</summary>
        private string Skip(ScheduleNotice n)
        {
            try
            {
                var roots = new ExportStore(_exportDir, Environment.UserName).LoadProjects();
                var book = ScheduleBook.Load();
                var e = book.Entries.FirstOrDefault(x => x.Key == n.Key);
                if (e != null && n.MissedAt != null && e.Handled < n.MissedAt.Value) e.Handled = n.MissedAt.Value;
                ScheduleBook.Save(book);
                var owner = ScheduleBook.Owners(roots).FirstOrDefault(o => ScheduleBook.KeyOf(o) == n.Key);
                var next = owner == null ? null : ScheduleBook.NextOf(book, owner, DateTime.Now);
                return "Не выполняется. " + (next != null ? "Следующий запуск — " + ExportSchedule.Full(next.Value) + "." : "Запусков по расписанию больше нет.");
            }
            catch (Exception ex)
            {
                _log.Error("Расписание: «Не выполнять» не записано", ex);
                return "Не записалось — окно появится при следующем запуске Revit.";
            }
        }

        /// <summary>«Менеджер задач» — открыть (или вперёд) и сделать в нём что-то.</summary>
        private void WithTasks(UIApplication app, Action<ExportTasksWindow> action)
        {
            try
            {
                ShowExportTasks(app);
                if (_tasksWindow != null) action(_tasksWindow);
            }
            catch (Exception ex)
            {
                _log.Error("Расписание: «Менеджер задач» не открылся", ex);
            }
        }

        private void OpenJournal(string path)
        {
            try
            {
                System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(path) { UseShellExecute = true });
            }
            catch (Exception ex)
            {
                _log.Error("Расписание: журнал не открылся — " + path, ex);
            }
        }

        /// <summary>Выгрузка по расписанию кончилась, пока этот Revit открыт, — уведомление внизу справа.</summary>
        private void Toasts()
        {
            try
            {
                var path = ScheduleBook.FilePath;
                if (!File.Exists(path)) return;
                var book = ScheduleBook.Load();
                var fresh = book.Entries.Where(e => !e.Notified && e.DoneAt != null).ToList();
                if (fresh.Count == 0) return;
                foreach (var e in fresh) e.Notified = true;
                ScheduleBook.Save(book);
                foreach (var e in fresh) new ScheduleToast(e, OpenJournal).Show();
            }
            catch (Exception ex)
            {
                _toasts?.Stop();
                _log.Error("Расписание: уведомление не показано", ex);
            }
        }

        private const int ShowMinNoActive = 7;
        [System.Runtime.InteropServices.DllImport("user32.dll")] private static extern bool ShowWindow(IntPtr hWnd, int nCmdShow);
        [System.Runtime.InteropServices.DllImport("user32.dll")] private static extern bool PostMessage(IntPtr hWnd, uint msg, IntPtr wParam, IntPtr lParam);

        /// <summary>Открытые модели и их связи — для индикатора на сайте (мост отвечает из своего потока, без Revit API).</summary>
        private StatusReply Status(UIApplication app)
        {
            var reply = new StatusReply { Revit = _year };
            var active = app.ActiveUIDocument?.Document;
            foreach (Document doc in app.Application.Documents)
            {
                if (doc.IsLinked || doc.IsFamilyDocument) continue;
                var item = new OpenDocument { Title = doc.Title, Active = active != null && doc.Equals(active) };
                item.Links.AddRange(new FilteredElementCollector(doc).OfClass(typeof(RevitLinkType)).Cast<RevitLinkType>()
                    .Select(t => ModelNames.Bare(t.Name)));
                reply.Documents.Add(item);
            }
            return reply;
        }
    }
}
