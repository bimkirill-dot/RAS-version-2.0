using System.Collections.Generic;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using RASv2.ClashAnalysis.Logic;

namespace RASv2.ClashAnalysis.UI
{
    /// <summary>
    /// «Задачи выгрузки» (DECISIONS.md модуля, «Дерево задач с наследованием», «Боковая панель» — 03.11.2026): слева — задачи из
    /// общего хранилища на сервере, под задачей — подзадачи любой глубины; справа — настройки выбранной строки (ExportTaskPanel).
    /// Строка — номер, название, краткая информация, «Запустить», «+» (подзадача), копия (у подзадачи), корзина; щелчок — её
    /// настройки справа. Новая строка («+», копия) — сразу в панели, на сервер — по «Сохранить». Ушли со строки или закрыли окно с
    /// несохранёнными правками — вопрос. Перенос — перетаскиванием внутри своего уровня (порядковый номер задач — общий).
    /// </summary>
    public partial class ExportTasksWindow : Window
    {
        /// <summary>
        /// Ширины столбцов таблицы — общие у шапки и строк: узко — «Время» скрывается (название, модели, выключатели и запуск —
        /// всегда). Столбец «Проверки» убран 08.11.2026 (разработчик).
        /// </summary>
        public sealed class TableLayout : System.ComponentModel.INotifyPropertyChanged
        {
            public event System.ComponentModel.PropertyChangedEventHandler PropertyChanged;
            private bool _time = true;
            public GridLength Time => _time ? new GridLength(72) : new GridLength(0);
            public Visibility TimeVisibility => _time ? Visibility.Visible : Visibility.Collapsed;

            // «🕓» — ближайший запуск по расписанию (18.11.2026): ни у одной строки расписания нет — столбца нет
            private bool _schedule;
            public GridLength Schedule => _schedule ? new GridLength(92) : new GridLength(0);
            public Visibility ScheduleVisibility => _schedule ? Visibility.Visible : Visibility.Collapsed;

            public void ShowSchedule(bool on)
            {
                if (on == _schedule) return;
                _schedule = on;
                PropertyChanged?.Invoke(this, new System.ComponentModel.PropertyChangedEventArgs(null));
            }

            /// <summary>Ширина таблицы — какие столбцы показывать.</summary>
            public void Fit(double width)
            {
                var time = width >= 812;
                if (time == _time) return;
                _time = time;
                PropertyChanged?.Invoke(this, new System.ComponentModel.PropertyChangedEventArgs(null));
            }
        }

        private readonly TableLayout _layout = new TableLayout();

        /// <summary>Строка окна: задача или подзадача.</summary>
        public sealed class RowItem : System.ComponentModel.INotifyPropertyChanged
        {
            public event System.ComponentModel.PropertyChangedEventHandler PropertyChanged;

            public TreeRow Row { get; set; }
            public RowColumns Columns { get; set; }
            public TableLayout Layout { get; set; }
            public bool Collapsed { get; set; }
            public bool HasInner { get; set; }
            private bool _selected;

            /// <summary>Выбрана — меняется без перестройки списка (строки не прыгают, прокрутка на месте).</summary>
            public bool IsSelected
            {
                get => _selected;
                set
                {
                    if (_selected == value) return;
                    _selected = value;
                    PropertyChanged?.Invoke(this, new System.ComponentModel.PropertyChangedEventArgs(nameof(IsSelected)));
                }
            }

            public ExportTask Item => Row.Item;
            public string Number => Row.Number;
            public bool IsTop => Item.Parent == null;
            // галочка «делать» — у подзадач; снята у неё или выше — строка серая
            public Visibility DoVisibility => IsTop ? Visibility.Collapsed : Visibility.Visible;
            public bool DoChecked => !Item.Settings.Skipped;
            public double RowOpacity => Item.IsSkipped ? 0.45 : 1;
            public string DoTip => Item.Settings.Skipped ? "Не делается при запуске строки выше — включить" : "Делается при запуске строки выше — выключить";
            public string Name => Item.Name;
            public double NameSize => IsTop ? 15 : 13;
            public FontWeight NameWeight => Row.Level <= 1 ? FontWeights.SemiBold : FontWeights.Normal;
            // задачи — с промежутком сверху, подзадачи — плотно; отступ уровня (20) — внутри столбца «Название», номер — ровным столбцом слева
            // задача — с промежутком сверху (группы задач — отдельно), подзадачи — плотно под ней
            public Thickness RowMargin => new Thickness(0, IsTop ? (Row.Number == "1" ? 2 : 14) : 0, 0, 1);
            // линия дерева: от стрелки строки выше — вниз вдоль подзадач (разработчик, 07.11.2026: «выделить задачу над подзадачами —
            // сейчас они сливаются»)
            public Visibility GuideVisibility => Row.Level > 0 ? Visibility.Visible : Visibility.Collapsed;
            // номер (44) + отступ строки выше (20 на уровень) + середина её стрелки (9)
            public Thickness GuideMargin => new Thickness(44 + (Row.Level - 1) * 20 + 9, -5, 0, -6);
            public Thickness Indent => new Thickness(Row.Level * 20, 0, 0, 0);

            // ── столбцы: «—» и значение от строки выше — бледно, «↑» — от строки выше ──
            private Brush Shade(bool muted) => muted ? Muted : Normal;
            public Brush Muted { get; set; }
            public Brush Normal { get; set; }
            public string ModelsText => Columns.Models + (Columns.ModelsFrom != null ? " ↑" : "");
            public string ModelsTip => Columns.ModelsFrom != null ? "от «" + Columns.ModelsFrom + "»" : null;
            public Brush ModelsBrush => Shade(Columns.ModelsFrom != null || Columns.Models == "0");
            // имя NWF — в подсказке у галочки
            public string NwfTip => "Формировать NWF" + (Columns.NwfOn ? ": " + Columns.Nwf : "");

            // ── статус, запуск, время (в фоне: файл состояния задачи, даты NWC и моделей) ──
            private RowRun _run;
            private List<string> _changed = new List<string>();
            private bool _unknown;
            private string _estimate = "", _estimateTip;

            public RowRun LastRun => _run;
            /// <summary>Для «Предупреждений»: изменившиеся модели, дата не известна, NWC и NWF строки.</summary>
            public List<string> Changed => _changed;
            public bool DatesUnknown => _unknown;
            /// <summary>NWC изменившихся моделей по имени — «Выгрузить изменённые».</summary>
            public Dictionary<string, string> ChangedNwc { get; set; } = new Dictionary<string, string>(System.StringComparer.OrdinalIgnoreCase);
            public List<string> Paths { get; set; } = new List<string>();

            public void SetStatus(RowRun run, List<string> changed, bool unknown, string estimate, string estimateTip)
            {
                _run = run;
                _changed = changed ?? new List<string>();
                _unknown = unknown;
                _estimate = estimate;
                _estimateTip = estimateTip;
                Notify();
            }

            private void Notify() => PropertyChanged?.Invoke(this, new System.ComponentModel.PropertyChangedEventArgs(null));

            // значки — рядом с галочкой своей функции (разработчик, 07.11.2026: «статус чего — NWC, NWF, отчётов?»); выключена — без
            // значка
            private const bool Marks = true;
            private StepMark Mark(string kind) => RunStates.MarkOf(_run, kind);
            private static Visibility Show(bool on) => on ? Visibility.Visible : Visibility.Collapsed;
            private bool NwcOn => Columns.NwcState != false;
            private bool NwfOn => Columns.NwfState != false;
            public Visibility NwcOkVisibility => Show(Marks && NwcOn && Mark("NWC") == StepMark.Ok);
            public Visibility NwcErrorVisibility => Show(Marks && NwcOn && Mark("NWC") == StepMark.Errors);
            public Visibility NwcChangedVisibility => Show(Marks && NwcOn && _changed.Count > 0);
            public Visibility NwcUnknownVisibility => Show(Marks && NwcOn && _unknown);
            public Visibility NwcRetryVisibility => Show(Marks && NwcOn && Mark("NWC") == StepMark.Errors);
            public string NwcStatusTip => RunStates.StepTip(_run, "NWC", _changed, _unknown);
            public Visibility NwfOkVisibility => Show(Marks && NwfOn && Mark("NWF") == StepMark.Ok);
            public Visibility NwfErrorVisibility => Show(Marks && NwfOn && Mark("NWF") == StepMark.Errors);
            public Visibility NwfRetryVisibility => Show(Marks && NwfOn && Mark("NWF") == StepMark.Errors);
            private bool RvtOn => Columns.RvtState != false;
            public Visibility RvtOkVisibility => Show(Marks && RvtOn && Mark("RVT") == StepMark.Ok);
            public Visibility RvtErrorVisibility => Show(Marks && RvtOn && Mark("RVT") == StepMark.Errors);
            public Visibility RvtRetryVisibility => Show(Marks && RvtOn && Mark("RVT") == StepMark.Errors);
            public string RvtStatusTip => RunStates.StepTip(_run, "RVT", new List<string>(), false);
            private bool ResaveOn => Columns.ResaveState != false;
            public Visibility ResaveOkVisibility => Show(Marks && ResaveOn && Mark("RESAVE") == StepMark.Ok);
            public Visibility ResaveErrorVisibility => Show(Marks && ResaveOn && Mark("RESAVE") == StepMark.Errors);
            public Visibility ResaveRetryVisibility => Show(Marks && ResaveOn && Mark("RESAVE") == StepMark.Errors);
            public string ResaveStatusTip => RunStates.StepTip(_run, "RESAVE", new List<string>(), false);
            /// <summary>Общая ↻ в кнопках строки — когда есть что повторять у NWC, NWF или RVT (разработчик, 08.11.2026).</summary>
            public Visibility RetryAllVisibility =>
                Show(NwcRetryVisibility == Visibility.Visible || NwfRetryVisibility == Visibility.Visible || RvtRetryVisibility == Visibility.Visible ||
                     ResaveRetryVisibility == Visibility.Visible);
            public string NwfStatusTip => RunStates.StepTip(_run, "NWF", new List<string>(), false);
            // ── расписание: ближайший запуск, подсказка словами, «пропущен» — оранжевым ──
            private string _scheduleText = "", _scheduleTip;
            private Brush _scheduleBrush;
            public string ScheduleText => _scheduleText;
            public string ScheduleTip => _scheduleTip;
            public Brush ScheduleBrush => _scheduleBrush ?? Normal;

            public void SetSchedule(string text, string tip, Brush brush)
            {
                _scheduleText = text ?? "";
                _scheduleTip = tip;
                _scheduleBrush = brush;
                Notify();
            }

            public string RunAt => _run == null ? "" : _run.At.ToString("dd.MM HH:mm");
            public string RunAtTip => _run == null ? null : $"Запускал {_run.By}, {_run.At:dd.MM.yyyy HH:mm}";
            public string TimeText => _estimate;
            public string TimeTip => _estimateTip;

            // Segoe MDL2 Assets: E70D — вниз (развёрнуто), E76C — вправо (свёрнуто)
            public string Arrow => Collapsed ? "\uE76C" : "\uE70D";
            public Visibility ArrowVisibility => HasInner ? Visibility.Visible : Visibility.Hidden;
        }

        /// <summary>Версия Revit — для выбора моделей с Revit Server (настройки серверов — свои у каждой версии).</summary>
        public int RevitYear { get; set; } = 2026;

        /// <summary>
        /// Выполнить в Revit (внешним событием: окно немодальное, Revit API — только в вызове от Revit); параметр действия — UIApplication.
        /// Вне Revit (снимки окна) — null: действие выполняется сразу.
        /// </summary>
        public System.Action<System.Action<object>> InRevit { get; set; }

        /// <summary>Revit (UIApplication) — для выгрузки; вне Revit (снимки окна) — null. object — чтобы окно открывалось без Revit API.</summary>
        public object Revit { get; set; }

        /// <summary>Общие настройки — шестерёнка (из общего хранилища).</summary>
        public ExportSettings Settings { get; private set; } = new ExportSettings();

        private readonly ExportStore _store;
        private readonly List<ExportTask> _roots = new List<ExportTask>();
        private readonly HashSet<ExportTask> _collapsed = new HashSet<ExportTask>();
        private Point _dragStart;
        private bool _dragArmed;
        // выбранная строка и её панель; новая строка, ещё не сохранённая на сервер («+», копия) — _pending
        private ExportTask _selected;
        private ExportTaskPanel _panel;
        private ExportTask _pending;
        private List<RowItem> _items = new List<RowItem>();
        // все строки, и под свёрнутыми, — статус и «Предупреждения» (12.11.2026); в списке — _items, те же объекты
        private List<RowItem> _allItems = new List<RowItem>();
        // несколько выбранных строк (Ctrl / Shift / Ctrl+A) — пакетное копирование и удаление; одна строка — _selected и её панель
        private readonly List<ExportTask> _picked = new List<ExportTask>();
        private ExportTask _anchor;

        /// <summary>Задачи и общие настройки — свои у каждого пользователя (с 08.11.2026; было — общее хранилище на сервере).</summary>
        public ExportTasksWindow(ExportStore store)
        {
            RASv2.Core.WindowTheme.Apply(this);
            InitializeComponent();
            TableHead.DataContext = _layout;
            _store = store;
            try
            {
                var broken = new List<string>();
                Settings = store.LoadCommon();
                _roots.AddRange(store.LoadProjects(broken));
                if (broken.Count > 0) ShowBanner("Не прочитаны файлы задач: " + string.Join(", ", broken) + " — подробности в журнале плагина.");
            }
            catch (System.Exception ex)
            {
                // папка задач не читается — править нельзя: записалось бы поверх того, что не прочитано
                RASv2.Core.Log.Write("ClashAnalysis", "Задачи выгрузки: папка задач не прочитана — " + store.ProjectsDir, ex);
                ShowBanner("Задачи не загрузились — подробности в журнале плагина («О плагине» → «Показать журнал ошибок»).");
                Toolbar.Visibility = Visibility.Collapsed;
                RowsList.IsEnabled = false;
            }
            // по умолчанию — больше (разработчик, 07.11.2026: «окно по стандарту больше, но 90 % — слишком»): 80 % рабочего стола
            var desk = SystemParameters.WorkArea;
            Width = System.Math.Max(MinWidth, desk.Width * 0.8);
            Height = System.Math.Max(MinHeight, desk.Height * 0.85);
            Refresh();
            // закрыть окно с несохранёнными правками — спросить (идёт выгрузка — окно хода поверх, сюда не закрыть)
            Closing += (s, e) => e.Cancel = !MayCloseRun() || !Leave();
        }

        private void ShowBanner(string text)
        {
            Banner.Text = text;
            Banner.Visibility = Visibility.Visible;
        }

        // задачи — по порядковому номеру (разработчик, 02.11.2026: «зачем по алфавиту»): так прочитаны, новые — в конец
        private void Refresh()
        {
            // перестройка списка — с прокруткой на месте
            var offset = TreeScroll.VerticalOffset;
            var muted = (Brush)FindResource("Muted");
            var normal = (Brush)FindResource("Fg");
            var visible = new HashSet<ExportTask>(ExportNodes.Rows(_roots, _collapsed).Select(r => r.Item));
            _allItems = ExportNodes.Rows(_roots, new HashSet<ExportTask>())
                .Select(r => new RowItem
                {
                    Row = r, Columns = ExportNodes.Columns(r), Collapsed = _collapsed.Contains(r.Item), HasInner = r.Item.Children.Count > 0,
                    IsSelected = r.Item == _selected || _picked.Contains(r.Item), Muted = muted, Normal = normal, Layout = _layout,
                })
                .ToList();
            RowsList.ItemsSource = _items = _allItems.Where(i => visible.Contains(i.Item)).ToList();
            try
            {
                ShowSchedules(_allItems);
            }
            catch (System.Exception ex)
            {
                RASv2.Core.Log.Write("ClashAnalysis", "Задачи выгрузки: столбец расписания не заполнен", ex);
            }
            Dispatcher.BeginInvoke(new System.Action(() => TreeScroll.ScrollToVerticalOffset(offset)), System.Windows.Threading.DispatcherPriority.Loaded);
            LoadStatus(_allItems);
        }

        // шапка таблицы — над столбцами строк: появилась полоса прокрутки — у шапки справа столько же места
        private void TreeScroll_ScrollChanged(object sender, ScrollChangedEventArgs e)
        {
            var bar = TreeScroll.ActualWidth - TreeScroll.ViewportWidth;
            TableHead.Margin = new Thickness(0, 0, 4 + System.Math.Max(0, bar), 0);
            _layout.Fit(TreeScroll.ViewportWidth);
        }

        /// <summary>
        /// Задача — на сервер. Коллега сохранил её после того, как окно её прочитало, — спросить: записать поверх или открыть
        /// заново. false — не записана (ошибка или «открыть заново»).
        /// </summary>
        private bool SaveTop(ExportTask top)
        {
            try
            {
                if (_store.SaveProject(top, false, out var who, out var when) == SaveResult.Saved) return true;
                var text = "Задачу «" + top.Name + "» изменил " + (who ?? "коллега") + " в " + when.ToString("HH:mm") +
                           ", пока она была открыта у вас.\n\nДа — записать ваши правки поверх.\nНет — открыть задачу с сервера заново " +
                           "(ваши правки пропадут).";
                if (MessageBox.Show(this, text, Title, MessageBoxButton.YesNo, MessageBoxImage.Warning, MessageBoxResult.No) == MessageBoxResult.Yes)
                    return _store.SaveProject(top, true, out _, out _) == SaveResult.Saved;
                var fresh = _store.Reload(top);
                var at = _roots.IndexOf(top);
                if (at >= 0)
                {
                    if (fresh != null) _roots[at] = fresh;
                    else _roots.RemoveAt(at);
                }
                Refresh();
                return false;
            }
            catch (System.Exception ex)
            {
                RASv2.Core.Log.Write("ClashAnalysis", "Задачи выгрузки: задача не записана на сервер — " + top.Name, ex);
                MessageBox.Show(this, "Задача «" + top.Name + "» не сохранена: " + ex.Message +
                                      "\n\nПравки остались в этом окне — закроете его, и они пропадут.", Title, MessageBoxButton.OK, MessageBoxImage.Error);
                return false;
            }
        }

        private static RowItem RowOf(object sender) => (RowItem)((FrameworkElement)sender).DataContext;

        private List<ExportTask> SiblingsOf(ExportTask task) => task.Parent?.Children ?? _roots;

        // ── выбор строки и панель настроек ──

        /// <summary>
        /// Уйти со строки: правок нет — да; есть (или строка новая) — «Сохранить изменения?»: Да — сохранить (не прошла проверка —
        /// остаться), Нет — правки пропадают (новая строка исчезает), Отмена — остаться.
        /// </summary>
        private bool Leave()
        {
            if (_panel == null || !_panel.Dirty && _pending == null) return true;
            var name = string.IsNullOrWhiteSpace(_selected?.Name) ? "новую строку" : "«" + _selected.Name + "»";
            var answer = MessageBox.Show(this, "Сохранить изменения в " + name + "?", Title, MessageBoxButton.YesNoCancel, MessageBoxImage.Question);
            if (answer == MessageBoxResult.Cancel) return false;
            if (answer == MessageBoxResult.Yes)
            {
                if (!_panel.TrySave()) return false;
                Commit();
                Refresh();
                return true;
            }
            DropPending();
            Refresh();
            return true;
        }

        /// <summary>Открыть настройки строки справа (после Leave); null — пусто.</summary>
        private void Show(ExportTask task)
        {
            _selected = task;
            _panel = null;
            if (task == null) Side.Content = SideEmpty;
            else
            {
                try
                {
                    var panel = new ExportTaskPanel(task, Settings)
                    {
                        RevitYear = RevitYear, TakenNames = SiblingsOf(task).Where(t => t != task).Select(t => t.Name).ToList(),
                        LastJournal = () => FindRun(task)?.Journal,
                    };
                    panel.Saved += (s, e) =>
                    {
                        var note = panel.SavedNote;
                        Commit();
                        Refresh();
                        Show(_selected);
                        if (note != null) _panel?.ShowInfo(note);
                    };
                    panel.Cancelled += (s, e) =>
                    {
                        DropPending();
                        Refresh();
                        Show(_selected);
                    };
                    _panel = panel;
                    Side.Content = panel;
                }
                catch (System.Exception ex)
                {
                    // исключение сквозь разметку панели роняло бы окно (CLAUDE.md, «Правила, о которые уже спотыкались»)
                    RASv2.Core.Log.Write("ClashAnalysis", "Задачи выгрузки: настройки строки не открылись — " + task.Name, ex);
                    _selected = null;
                    Side.Content = SideEmpty;
                    MessageBox.Show(this, "Настройки не открылись — подробности в журнале плагина («О плагине» → «Показать журнал ошибок»).",
                        Title, MessageBoxButton.OK, MessageBoxImage.Error);
                }
            }
            // строка уже в списке — только отметить; новой ещё нет — перестроить
            if (_selected == null || _items.Any(i => i.Item == _selected))
                foreach (var i in _items) i.IsSelected = i.Item == _selected || _picked.Contains(i.Item);
            else Refresh();
        }

        /// <summary>Строка сохранена в панели — задача на сервер; строка уже не новая. Коллега поменял, а открыли заново — её нет в дереве.</summary>
        private void Commit()
        {
            var top = ExportNodes.Root(_selected);
            _pending = null;
            // модели задачи с подзадачами — из подзадач (12.11.2026): своего списка у неё нет, переносить нечего
            ExportNodes.SettleModels(top);
            SaveTop(top);
            if (!_roots.SelectMany(r => r.Self()).Contains(_selected)) _selected = null;
        }

        /// <summary>Новая несохранённая строка — убрать (выбранной становится строка выше).</summary>
        private void DropPending()
        {
            if (_pending == null) return;
            var parent = _pending.Parent;
            if (parent != null) ExportNodes.RemoveRow(_pending);
            else _roots.Remove(_pending);
            if (_selected == _pending) _selected = parent;
            _pending = null;
        }

        /// <summary>Новая строка — в дерево и сразу в панель (название вписывает человек, разработчик, 02.11.2026); на сервер — по «Сохранить».</summary>
        private void Open(ExportTask fresh)
        {
            _pending = fresh;
            Show(fresh);
        }

        private void AddTop_Click(object sender, RoutedEventArgs e)
        {
            if (!Leave()) return;
            var top = ExportTask.NewTop("");
            top.StoreOrder = NextOrder();
            _roots.Add(top);
            Open(top);
        }

        /// <summary>Задача из файла — новой задачей; подзадача из файла — тоже, со своими настройками и по умолчанию; занятое название — «(2)».</summary>
        private void Import_Click(object sender, RoutedEventArgs e)
        {
            if (!Leave()) return;
            var dialog = new Microsoft.Win32.OpenFileDialog { Filter = ExportFiles.Filter };
            if (dialog.ShowDialog(this) != true) return;
            try
            {
                var file = ExportFiles.Load(dialog.FileName);
                if (file.Kind == ExportFile.Common)
                {
                    MessageBox.Show(this, "В файле — общие настройки. Их открывают в шестерёнке → «Импорт…».", Title,
                        MessageBoxButton.OK, MessageBoxImage.Information);
                    return;
                }
                var taken = _roots.Select(r => r.Name);
                var top = file.Kind == ExportFile.Project
                    ? ExportFiles.ToTop(file.ProjectData, taken)
                    : ExportFiles.ToTop(new ProjectFile { Name = file.TaskData.Name, Node = ExportFiles.ToTask(file.TaskData, new string[0]).Settings,
                        Tasks = file.TaskData.Tasks }, taken);
                top.StoreOrder = NextOrder();
                _roots.Add(top);
                SaveTop(top);
                Show(top);
            }
            catch (System.Exception ex)
            {
                RASv2.Core.Log.Write("ClashAnalysis", "Задачи выгрузки: импорт задачи не прочитан", ex);
                MessageBox.Show(this, ex is System.IO.InvalidDataException ? ex.Message : "Файл не прочитан: " + ex.Message,
                    Title, MessageBoxButton.OK, MessageBoxImage.Warning);
            }
        }

        private int NextOrder() => _roots.Count == 0 ? 1 : _roots.Max(r => r.StoreOrder) + 1;

        // новая подзадача — всё от строки выше; модели: первая забирает модели строки, следующие — пустые (12.11.2026)
        private void AddSub_Click(object sender, RoutedEventArgs e)
        {
            var parent = RowOf(sender).Item;
            if (!Leave()) return;
            var sub = ExportNodes.AddSubtask(parent, new ExportTask { Name = "" });
            _collapsed.Remove(parent);
            Open(sub);
        }

        /// <summary>
        /// Копия подзадачи с вложенными — сразу под ней и сразу в панели: переименовать, поменять файл проверок и имя NWF
        /// (разработчик, 03.11.2026: «копируем, переименовываем на „Средняя критичность“»). «Отменить» — копии нет.
        /// </summary>
        private void Copy_Click(object sender, RoutedEventArgs e)
        {
            var task = RowOf(sender).Item;
            if (!Leave()) return;
            var copy = task.Copy();
            var parent = task.Parent;
            if (parent == null)
            {
                // задача — тоже (разработчик, 07.11.2026: «не можем скопировать задачу — нет значка»): в конец списка, новым файлом
                copy.Name = ExportFiles.UniqueName(task.Name, _roots.Select(r => r.Name));
                copy.StoreOrder = NextOrder();
                _roots.Add(copy);
                Open(copy);
                return;
            }
            copy.Name = ExportFiles.UniqueName(task.Name, parent.Children.Select(c => c.Name));
            parent.Add(copy);
            parent.Children.Remove(copy);
            parent.Children.Insert(parent.Children.IndexOf(task) + 1, copy);
            Open(copy);
        }

        private void Toggle_Click(object sender, RoutedEventArgs e)
        {
            var item = RowOf(sender).Item;
            if (!_collapsed.Remove(item)) _collapsed.Add(item);
            Refresh();
        }

        private void Delete_Click(object sender, RoutedEventArgs e) => DeleteRow(RowOf(sender).Item);

        /// <summary>
        /// Правая кнопка мыши по строке — меню (разработчик, 12.11.2026): «Экспортировать…», «Свернуть все», «Свернуть выбранные»,
        /// «Развернуть все», «Развернуть выбранные», «Удалить». Выбрано несколько строк (Ctrl / Shift) и щёлкнули по одной из них —
        /// «выбранные» и «Удалить» — про все выбранные; иначе — про эту строку (с её подзадачами). Выбор строки меню не меняет.
        /// </summary>
        private void Row_RightClick(object sender, MouseButtonEventArgs e)
        {
            e.Handled = true;
            var row = RowOf(sender).Item;
            var many = _picked.Count > 1 && _picked.Contains(row);
            var targets = many ? ExportTask.Outermost(_roots, _picked) : new List<ExportTask> { row };
            var withInner = targets.SelectMany(t => t.Self()).Where(t => t.Children.Count > 0).ToList();
            var all = _roots.SelectMany(r => r.Self()).Where(t => t.Children.Count > 0).ToList();
            var menu = new ContextMenu { PlacementTarget = (UIElement)sender, Placement = System.Windows.Controls.Primitives.PlacementMode.MousePoint };
            void Add(string header, bool enabled, System.Action click)
            {
                var item = new MenuItem { Header = header, IsEnabled = enabled };
                item.Click += (s, a) => click();
                menu.Items.Add(item);
            }
            Add("Экспортировать…", !many, () => ExportRow(row));
            menu.Items.Add(new Separator());
            Add("Свернуть все", all.Any(t => !_collapsed.Contains(t)), () => Collapse(all, true));
            Add("Свернуть выбранные", withInner.Any(t => !_collapsed.Contains(t)), () => Collapse(withInner, true));
            Add("Развернуть все", _collapsed.Count > 0, () => Collapse(all, false));
            Add("Развернуть выбранные", withInner.Any(_collapsed.Contains), () => Collapse(withInner, false));
            menu.Items.Add(new Separator());
            Add(many ? "Удалить выбранные (" + targets.Count + ")" : "Удалить", true, () =>
            {
                if (many) DeletePicked();
                else DeleteRow(row);
            });
            // меню — свойством строки: так оно берёт кисти и образцы окна (тема Revit), как меню в «Истории модели»
            ((FrameworkElement)sender).ContextMenu = menu;
            menu.IsOpen = true;
        }

        // свернуть / развернуть строки (у каждой — свои подзадачи); выбор и прокрутка — на месте
        private void Collapse(IEnumerable<ExportTask> rows, bool collapse)
        {
            foreach (var t in rows.ToList())
            {
                if (collapse) _collapsed.Add(t);
                else _collapsed.Remove(t);
            }
            Refresh();
        }

        /// <summary>«Экспортировать…» в меню строки: задача или подзадача с вложенными — в файл, как «Экспорт…» в её панели.</summary>
        private void ExportRow(ExportTask row)
        {
            // несохранённые правки в панели — сначала вопрос: в файл идёт сохранённое
            if (!Leave()) return;
            if (!_roots.SelectMany(r => r.Self()).Contains(row)) return;
            var dialog = new Microsoft.Win32.SaveFileDialog
            {
                Filter = ExportFiles.Filter,
                FileName = string.Concat((row.Name ?? "").Trim().Select(c => System.IO.Path.GetInvalidFileNameChars().Contains(c) ? '_' : c)) + ".json",
            };
            if (dialog.ShowDialog(this) != true) return;
            try
            {
                var copy = row.Copy();
                ExportFiles.Save(dialog.FileName, row.Parent == null ? ExportFiles.FromTop(copy) : ExportFiles.FromTask(copy));
            }
            catch (System.Exception ex)
            {
                RASv2.Core.Log.Write("ClashAnalysis", "Задачи выгрузки: экспорт не записан — " + row.Name, ex);
                MessageBox.Show(this, "Файл не записан: " + ex.Message, Title, MessageBoxButton.OK, MessageBoxImage.Warning);
            }
        }

        private void DeleteRow(ExportTask task)
        {
            var inner = task.Descendants;
            var text = "Удалить «" + task.Name + "»" + (inner > 0 ? " и " + inner + " " + ExportTask.SubtasksWord(inner) : "") + "?";
            if (MessageBox.Show(this, text, Title, MessageBoxButton.YesNo, MessageBoxImage.Question, MessageBoxResult.No)
                != MessageBoxResult.Yes) return;
            // удаляется выбранная строка или ветка над ней — панель закрывается без вопроса о правках
            var closes = _selected != null && task.Self().Contains(_selected);
            if (closes) _panel = null;
            if (_pending != null && task.Self().Contains(_pending))
            {
                // новая, ещё не сохранённая строка — убрать из дерева (на сервере её нет); удаляют её саму — на этом всё
                var onlyNew = _pending == task;
                DropPending();
                if (onlyNew)
                {
                    Refresh();
                    Show(closes ? null : _selected);
                    return;
                }
            }
            if (task.Parent != null)
            {
                var parent = task.Parent;
                ExportNodes.RemoveRow(task);
                SaveTop(ExportNodes.Root(parent));
            }
            else
            {
                try
                {
                    _store.DeleteProject(task);
                    _roots.Remove(task);
                }
                catch (System.Exception ex)
                {
                    RASv2.Core.Log.Write("ClashAnalysis", "Задачи выгрузки: задача не удалена с сервера — " + task.Name, ex);
                    MessageBox.Show(this, "Задача «" + task.Name + "» не удалена: " + ex.Message, Title, MessageBoxButton.OK,
                        MessageBoxImage.Error);
                }
            }
            // список — заново (строки больше нет), затем — панель
            Refresh();
            if (closes) Show(null);
        }

        private void Settings_Click(object sender, RoutedEventArgs e)
        {
            if (Nested(() => new ExportSettingsWindow(Settings) { Owner = this }.Free().ShowDialog(), "Общие настройки"))
            {
                try
                {
                    _store.SaveCommon(Settings);
                }
                catch (System.Exception ex)
                {
                    RASv2.Core.Log.Write("ClashAnalysis", "Задачи выгрузки: общие настройки не записаны на сервер", ex);
                    MessageBox.Show(this, "Общие настройки не сохранены: " + ex.Message, Title, MessageBoxButton.OK, MessageBoxImage.Error);
                }
                // примеры в панели — по общим настройкам: открыть строку заново, если в ней нет правок
                if (_panel != null && !_panel.Dirty) Show(_selected);
            }
            Refresh();
        }

        /// <summary>Вложенное окно; исключение сквозь вложенный ShowDialog роняет Revit (CLAUDE.md, «Правила, о которые уже спотыкались»).</summary>
        private bool Nested(System.Func<bool?> show, string what)
        {
            try
            {
                return show() == true;
            }
            catch (System.Exception ex)
            {
                RASv2.Core.Log.Write("ClashAnalysis", "Задачи выгрузки: " + what + " — окно не открылось", ex);
                MessageBox.Show(this, what + " не открылись — подробности в журнале плагина («О плагине» → «Показать журнал ошибок»).",
                    Title, MessageBoxButton.OK, MessageBoxImage.Error);
                return false;
            }
        }

        /// <summary>
        /// Значок у функции — щелчок: «Предупреждения» сразу на этой строке (разработчик, 12.11.2026; было — журнал запуска, он теперь
        /// кнопкой «Журнал» в окне).
        /// </summary>
        private void Status_Click(object sender, RoutedEventArgs e) => ShowWarnings(RowOf(sender).Item);

        /// <summary>
        /// ⚠ в верхней ленте — «Предупреждения»: выбрана строка — сразу на ней (разработчик, 12.11.2026: «нажал на задачу, затем на
        /// кнопку — открываются предупреждения по этой задаче»), не выбрана — «Все задачи».
        /// </summary>
        private void Warnings_Click(object sender, RoutedEventArgs e) =>
            ShowWarnings(_selected != null && _roots.SelectMany(r => r.Self()).Contains(_selected) ? _selected : null);

        private Dictionary<ExportTask, WarningGroup> Warnings() =>
            RunWarnings.Build(_allItems.Select(i => new WarningSource
            {
                Task = i.Item, Run = i.LastRun, Paths = i.Paths, Changed = i.Changed, Unknown = i.DatesUnknown, ChangedNwc = i.ChangedNwc,
            }).ToList(), Settings);

        /// <summary>Число на ⚠: ошибки и изменившиеся модели; есть ошибки — красное, только изменения — жёлтое, нет — серый значок без числа.</summary>
        private void UpdateWarnings()
        {
            var groups = Warnings();
            var total = RunWarnings.Total(groups);
            var errors = groups.Values.Sum(g => g.Errors.Count);
            WarningsCount.Text = total > 0 ? total.ToString() : "";
            WarningsCount.Visibility = total > 0 ? Visibility.Visible : Visibility.Collapsed;
            var brush = errors > 0 ? (Brush)FindResource("Error") : total > 0 ? (Brush)FindResource("MarkChanged") : (Brush)FindResource("Muted");
            WarningsGlyph.Foreground = WarningsCount.Foreground = brush;
            WarningsButton.ToolTip = (total == 0 ? "Предупреждения — нет" :
                "Предупреждения: ошибок " + errors + ", изменившихся моделей " + (total - errors)) +
                "\nВыбрана строка — откроется на ней, иначе — по всем задачам";
        }

        private void ShowWarnings(ExportTask start)
        {
            WarningsWindow window;
            try
            {
                window = new WarningsWindow(_roots, Warnings(), start, new HashSet<ExportTask>(_collapsed)) { Owner = this };
                window.ShowDialog();
            }
            catch (System.Exception ex)
            {
                RASv2.Core.Log.Write("ClashAnalysis", "Менеджер задач: окно «Предупреждения»", ex);
                MessageBox.Show(this, "Окно «Предупреждения» не открылось — подробности в журнале плагина.", Title, MessageBoxButton.OK, MessageBoxImage.Warning);
                return;
            }
            // «Выгрузить изменённые» — только NWC изменившихся моделей (и NWF с ними) у выбранных строк или у всех задач
            if (window.ExportTasks != null && window.ExportPaths != null && window.ExportPaths.Count > 0)
            {
                if (!Leave()) return;
                var all = _roots.SelectMany(r => r.Self()).ToList();
                var tasks = window.ExportTasks.Where(all.Contains).ToList();
                if (tasks.Count == 0) return;
                Start(new RunRequest { Tasks = tasks, Previous = FindRun(tasks[0]), Only = window.ExportPaths });
                return;
            }
            // «↻ Повторить ошибки» в окне — как ↻ у строки: только эти файлы
            if (window.RetryTask == null || window.RetryPaths == null || window.RetryPaths.Count == 0) return;
            if (!Leave()) return;
            if (!_roots.SelectMany(r => r.Self()).Contains(window.RetryTask)) return;
            Start(new RunRequest { Task = window.RetryTask, Previous = window.RetryRun, Only = window.RetryPaths });
        }

        /// <summary>
        /// Выключатели списка — NWC, NWF, отчёты (разработчик, 07.11.2026: «выключатель должен быть у всего»; набросок принят): у строки
        /// с подзадачами — сразу у всех ниже; «■» (у подзадач по-разному) — щелчок включает у всех.
        /// </summary>
        private void Flag_Click(object sender, RoutedEventArgs e)
        {
            var box = (CheckBox)sender;
            var row = RowOf(sender);
            var flag = (RowFlag)System.Enum.Parse(typeof(RowFlag), (string)box.Tag);
            var state = flag == RowFlag.Nwc ? row.Columns.NwcState : flag == RowFlag.Nwf ? row.Columns.NwfState
                : flag == RowFlag.Rvt ? row.Columns.RvtState : flag == RowFlag.Resave ? row.Columns.ResaveState : row.Columns.ReportsState;
            var on = state != true;
            var targets = Targets(row.Item);
            Change(targets, () => targets.Select(t => ExportNodes.SetFlag(t, flag, on, Settings)).FirstOrDefault(x => x != null));
        }

        /// <summary>
        /// Галочка у одной из выбранных строк (Ctrl / Shift) — у всех выбранных (разработчик, 12.11.2026: «пакетно снимать галочки с
        /// задач и подзадач»); строка не среди выбранных — только у неё.
        /// </summary>
        private List<ExportTask> Targets(ExportTask row) =>
            _picked.Count > 1 && _picked.Contains(row) ? _picked.ToList() : new List<ExportTask> { row };

        /// <summary>Галочка подзадачи: снята — при ▷ у строки выше не делается и серая (разработчик, 07.11.2026); сразу на сервер.</summary>
        private void Do_Click(object sender, RoutedEventArgs e)
        {
            var task = RowOf(sender).Item;
            var on = ((CheckBox)sender).IsChecked == true;
            // у задачи верхнего уровня галочки нет — пропустить её
            var targets = Targets(task).Where(t => t.Parent != null).ToList();
            Change(targets, () =>
            {
                foreach (var t in targets) t.Settings.Skipped = !on;
                return null;
            });
        }

        /// <summary>
        /// Правка из списка — сразу на сервер. Строка (или строка ниже) открыта в панели с правками, или есть новая несохранённая —
        /// сначала вопрос: иначе «Сохранить» панели вернуло бы прежнее, а новая строка ушла бы на сервер без названия. Ошибка проверки —
        /// сообщением; не записалось — как было. Открытая строка — заново, с новым.
        /// </summary>
        private void Change(ExportTask task, System.Func<string> change) => Change(new List<ExportTask> { task }, change);

        /// <summary>Правка нескольких строк сразу (выбранных) — каждая задача на сервер один раз; не записалась — всё как было.</summary>
        private void Change(List<ExportTask> tasks, System.Func<string> change)
        {
            var rows = tasks.SelectMany(t => t.Self()).Distinct().ToList();
            var all = _roots.SelectMany(r => r.Self()).ToList();
            if (tasks.Count == 0 || (_selected != null && rows.Contains(_selected) || _pending != null) && !Leave() || !tasks.All(all.Contains))
            {
                Refresh();
                return;
            }
            var before = rows.Select(t => t.Settings.Clone()).ToList();
            var error = change();
            if (error != null)
            {
                MessageBox.Show(this, error, Title, MessageBoxButton.OK, MessageBoxImage.Warning);
                Refresh();
                return;
            }
            var saved = true;
            foreach (var root in tasks.Select(ExportNodes.Root).Distinct().ToList())
                saved &= SaveTop(root);
            if (!saved)
                for (var i = 0; i < rows.Count; i++) rows[i].Settings = before[i];
            Refresh();
            if (_selected != null && rows.Contains(_selected)) Show(_roots.SelectMany(r => r.Self()).Contains(_selected) ? _selected : null);
        }

        // перетаскивание строки: нажали на строку (не на кнопку) и повели мышью — перенос внутри своего уровня; нажатие — выбор
        private void Row_MouseDown(object sender, MouseButtonEventArgs e)
        {
            var onButton = e.OriginalSource is DependencyObject d && FindButton(d);
            _dragArmed = !onButton;
            _dragStart = e.GetPosition(this);
            // щелчок по строке (не по кнопке) — её настройки справа; с Ctrl / Shift — выбрать несколько (пакетно копировать, удалить)
            var item = RowOf(sender).Item;
            if (onButton) return;
            var mods = Keyboard.Modifiers;
            if ((mods & (ModifierKeys.Control | ModifierKeys.Shift)) != 0)
            {
                _dragArmed = false;
                Pick(item, (mods & ModifierKeys.Shift) != 0);
                return;
            }
            if (_picked.Count > 0) _picked.Clear();
            else if (item == _selected) return;
            if (!Leave())
            {
                _dragArmed = false;
                return;
            }
            Show(item);
        }

        private void Row_MouseMove(object sender, MouseEventArgs e)
        {
            if (!_dragArmed || e.LeftButton != MouseButtonState.Pressed) return;
            var p = e.GetPosition(this);
            if (System.Math.Abs(p.X - _dragStart.X) < SystemParameters.MinimumHorizontalDragDistance &&
                System.Math.Abs(p.Y - _dragStart.Y) < SystemParameters.MinimumVerticalDragDistance) return;
            _dragArmed = false;
            DragDrop.DoDragDrop((DependencyObject)sender, RowOf(sender).Item, DragDropEffects.Move);
        }

        private void Row_DragOver(object sender, DragEventArgs e)
        {
            var item = e.Data.GetData(typeof(ExportTask)) as ExportTask;
            var row = RowOf(sender);
            e.Effects = item != null && item != row.Item && item.Parent == row.Item.Parent ? DragDropEffects.Move : DragDropEffects.None;
            e.Handled = true;
        }

        private void Row_Drop(object sender, DragEventArgs e)
        {
            var item = e.Data.GetData(typeof(ExportTask)) as ExportTask;
            var row = RowOf(sender);
            var target = row.Item;
            if (item == null || item.Parent != target.Parent) return;
            if (!ExportTask.MoveTo(SiblingsOf(item), item, target)) return;
            if (item.Parent != null) SaveTop(ExportNodes.Root(item));
            else
            {
                // порядковые номера задач — заново; на сервер — у кого номер поменялся
                for (var i = 0; i < _roots.Count; i++)
                {
                    if (_roots[i].StoreOrder == i + 1) continue;
                    _roots[i].StoreOrder = i + 1;
                    SaveTop(_roots[i]);
                }
            }
            Refresh();
        }

        private static bool FindButton(DependencyObject d)
        {
            // Run и прочие элементы текста — не в дереве отображения: их родителя — по логическому дереву
            for (; d != null; d = d is System.Windows.Media.Visual ? System.Windows.Media.VisualTreeHelper.GetParent(d) : LogicalTreeHelper.GetParent(d))
                // и галочка NWF: щелчок по ней — не выбор строки и не перетаскивание
                if (d is System.Windows.Controls.Primitives.ButtonBase) return true;
            return false;
        }
    }
}
