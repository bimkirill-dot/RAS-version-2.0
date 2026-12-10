using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.ComponentModel;
using System.IO;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using RASv2.ClashAnalysis.Export;
using RASv2.ClashAnalysis.Logic;
using RASv2.ClashAnalysis.Site.Logic;

namespace RASv2.ClashAnalysis.UI
{
    /// <summary>
    /// Настройки задачи или подзадачи «Задач выгрузки» — боковая панель главного окна (разработчик, 03.11.2026; разделы — по
    /// разработчику): «Общее» — название, папка задачи; «Экспорт» — вид, папка для NWC, модели, «Настройки NWC Exporter»; «NWF» —
    /// «Формировать NWF», имя, проверки, скрыть, папка; «Отчёты» — «Формировать отчёты», формат, папка. Каждая настройка — своя или
    /// от уровня выше; у задачи верхнего уровня всё своё. Правятся копии: «Сохранить» применяет к строке (Saved — главное окно пишет
    /// на сервер), «Отменить» — Cancelled.
    /// </summary>
    public partial class ExportTaskPanel : UserControl, INotifyPropertyChanged
    {
        /// <summary>
        /// Строка таблицы моделей (разработчик, 09.11.2026: «табличным видом; галочка — принудительно отключить; имя NWC; дата
        /// изменения»): галочка, модель, имя NWC, блок, версия Revit, когда изменена; в подсказке — путь, имя RVT, отдел, NWC выгружена.
        /// </summary>
        public sealed class ModelRow : INotifyPropertyChanged
        {
            public event PropertyChangedEventHandler PropertyChanged;
            private readonly ExportSettings _common;
            private DateTime? _modified;
            private DateTime? _nwcTime;
            private bool _grey;

            private void Notify(params string[] names)
            {
                foreach (var n in names) PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(n));
            }

            /// <summary>Когда изменена модель (Revit Server — сведения о модели, файл — дата файла); не известна — null.</summary>
            public DateTime? Modified
            {
                get => _modified;
                set
                {
                    _modified = value;
                    Notify(nameof(DateText), nameof(ModifiedText), nameof(NwcStale), nameof(Tip));
                }
            }

            /// <summary>Модель не изменялась в выбранный срок — NWC актуален, строка серая.</summary>
            public bool Grey
            {
                get => _grey;
                set
                {
                    if (_grey == value) return;
                    _grey = value;
                    Notify(nameof(RowOpacity), nameof(Tip));
                }
            }

            /// <summary>Галочка у модели: снята — не делается совсем (ExportModel.Off).</summary>
            public bool On
            {
                get => !Model.Off;
                set
                {
                    Model.Off = !value;
                    Notify(nameof(On), nameof(RowOpacity), nameof(Tip));
                }
            }

            /// <summary>Когда записана NWC модели (в фоне); нет — null.</summary>
            public DateTime? NwcTime
            {
                get => _nwcTime;
                set
                {
                    _nwcTime = value;
                    Notify(nameof(Tip), nameof(NwcStale));
                }
            }

            /// <summary>Модель — файл (не Revit Server): у неё есть папка в проводнике.</summary>
            public bool IsFileModel => !string.IsNullOrEmpty(Model.Path) && !Model.Path.StartsWith("RSN://", StringComparison.OrdinalIgnoreCase);

            /// <summary>В каких подзадачах модель — у задачи с подзадачами (ставит панель); иначе пусто.</summary>
            public string Subtasks { get; set; } = "";

            /// <summary>Где NWC, имя RVT — по строке панели (ставит панель).</summary>
            public string NwcFile { get; set; }
            public string RvtName { get; set; }

            public double RowOpacity => _grey || Model.Off ? 0.4 : 1;
            public string NwcName => ExportNodes.NwcNameOf(Model, _common);
            public string Block => ExportNodes.BlockOf(Model, _common) is string b && b.Length > 0 ? b : "—";
            /// <summary>
            /// Где модель (разработчик, 09.11.2026: вместо версии Revit — «путь на Revit Server»): Revit Server — сервер и папки, без
            /// «RSN://»; файл — папка.
            /// </summary>
            public string PathText
            {
                get
                {
                    var folder = Folder;
                    return folder.StartsWith("RSN://", StringComparison.OrdinalIgnoreCase) ? folder.Substring("RSN://".Length) : folder;
                }
            }
            /// <summary>Модель изменилась после выгрузки NWC — дата NWC жёлтым.</summary>
            public bool NwcStale => _nwcTime != null && _modified != null && _modified > _nwcTime;
            public string ModifiedText => _modified == null ? "—" : _modified.Value.ToString("dd.MM.yyyy HH:mm");

            /// <summary>Подсказка строки: путь, имя NWC и когда выгружена, имя RVT, отдел; отключена или не проходит отбор — почему серая.</summary>
            public string Tip
            {
                get
                {
                    var lines = new List<string> { Path + (Model.Year > 0 ? " (Revit " + Model.Year + ")" : "") };
                    // когда выгружена — не пишется (разработчик, 09.11.2026: «уберём „выгружалась / не выгружалась“»)
                    lines.Add("NWC: " + NwcName + ".nwc");
                    if (ExportNodes.IsReadyNwc(Model))
                        lines.Add("Готовая NWC подрядчика: модель не открывается, файл копируется в папку NWC задачи. Двойной щелчок — выбрать другой файл");
                    else if (!string.IsNullOrEmpty(RvtName)) lines.Add("RVT: " + RvtName + ".rvt");
                    var department = ExportNames.Department(Path, _common.Departments.Select(d => d.Department));
                    if (department.Length > 0) lines.Add("Отдел: " + department);
                    if (NwcStale) lines.Add("Модель изменилась после выгрузки NWC");
                    if (Model.Off) lines.Add("Отключена — не делается: ни NWC, ни RVT, ни пересохранение; в NWF этой строки не входит");
                    else if (_grey) lines.Add("Не изменялась в выбранный срок — пропускается отбором «Экспортировать модели, отредактированные…»");
                    return string.Join("\n", lines);
                }
            }
            public string DateText => _modified == null ? "" : "  ·  изм. " + _modified.Value.ToString("dd.MM.yyyy HH:mm");
            public ExportModel Model { get; }

            public ModelRow(ExportSettings common, ExportModel model)
            {
                _common = common;
                Model = model;
            }

            /// <summary>Какой получится NWC: «0000_01_01_S1_KJ01_01_M3.nwc».</summary>
            public string Nwc => "NWC: " + ExportNodes.NwcNameOf(Model, _common) + ".nwc";

            public string Path => Model.Path;
            public string Folder => new FileRow(Path).Folder;

            public string DisplayName
            {
                get
                {
                    var n = new FileRow(Path).Name;
                    return n.EndsWith(".rvt", StringComparison.OrdinalIgnoreCase) ? n.Substring(0, n.Length - 4) : n;
                }
            }
        }

        /// <summary>Формат отчёта в выпадающем списке: название, как в Navisworks, и галочка.</summary>
        public sealed class FormatItem
        {
            public string Name { get; set; }
            public bool On { get; set; }
        }

        private readonly ExportTask _task;
        private readonly ExportTask _parent;
        private readonly ExportSettings _common;
        private readonly List<ModelRow> _models = new List<ModelRow>();
        private readonly ObservableCollection<FileRow> _tests = new ObservableCollection<FileRow>();
        private readonly ObservableCollection<HideSet> _hide = new ObservableCollection<HideSet>();
        private readonly List<ExportTask> _imported = new List<ExportTask>();
        private readonly InheritField _folder, _nwc, _nwf, _report, _view, _rvt;
        private readonly bool _hasView;
        private readonly bool _ready;
        private readonly string _opened;
        /// <summary>Галочки «удалять перед сохранением RVT» (18.11.2026).</summary>
        private readonly RvtRemoveChecks _rvtRemove;
        private bool _modelsOwn, _testsOwn, _hideOwn, _formatsOwn, _editedOwn, _showModels, _deleteEmptyOwn;
        // строки списка моделей, как сейчас показаны (для дат и серых)
        private List<ModelRow> _shownRows = new List<ModelRow>();
        /// <summary>Строки таблицы после поиска и отборов — то, что видно.</summary>
        private List<ModelRow> _visibleRows = new List<ModelRow>();
        /// <summary>
        /// Галочки моделей у задачи с подзадачами, ещё не сохранённые: путь → снята (18.11.2026); по «Сохранить» — во все подзадачи,
        /// где модель есть (ExportNodes.SetModelsOff).
        /// </summary>
        private readonly Dictionary<string, bool> _pendingOff = new Dictionary<string, bool>(StringComparer.OrdinalIgnoreCase);
        // даты изменения моделей — на время работы Revit (по пути)
        private static readonly Dictionary<string, DateTime> KnownDates = new Dictionary<string, DateTime>(StringComparer.OrdinalIgnoreCase);
        private readonly List<FormatItem> _formats = ExportNodes.ReportFormatNames.Select(n => new FormatItem { Name = n }).ToList();
        // свои параметры выгрузки (null — от уровня выше или общие); _exportEdits — для «Отмена с правками спрашивает»
        private ExportOverride _export;
        private int _exportEdits;
        // свои «Настройки RVT» и «Настройки пересохранения» (null — от уровня выше или общие)
        private RvtOptions _rvtOptions;
        private ResaveOptions _resaveOptions;
        private string _serverFolder;

        public event PropertyChangedEventHandler PropertyChanged;

        /// <summary>Корзина и правка имени NWC у моделей — только у своего списка.</summary>
        public Visibility ModelsEditVisibility => _modelsOwn ? Visibility.Visible : Visibility.Collapsed;
        /// <summary>Столбец «Подзадача» — только у задачи с подзадачами.</summary>
        public Visibility SubVisibility => _modelsOwn ? Visibility.Collapsed : Visibility.Visible;
        public GridLength SubColumn => _modelsOwn ? new GridLength(0) : new GridLength(_cols[ModelColumns.Sub]);
        public GridLength BlockColumn => new GridLength(_cols[ModelColumns.Block]);
        public GridLength DateColumn => new GridLength(_cols[ModelColumns.Date]);

        /// <summary>Ширины столбцов таблицы моделей — свои у компьютера (18.11.2026).</summary>
        private ModelColumns _cols = ModelColumns.Load();
        // начало перетаскивания границы: ширины, ширины на экране, где была мышь
        private ModelColumns _dragFrom;
        private Dictionary<string, double> _dragPx;
        private double _dragX;
        public string ModelOnTip => _modelsOwn
            ? "Снята — модель не делается: ни NWC, ни RVT, ни пересохранение. Выделено несколько — у всех выделенных"
            : "Ставится во всех подзадачах, где модель есть (по «Сохранить»). Выделено несколько — у всех выделенных";

        /// <summary>Что сделало сохранение сверх правок строки (свой отбор подзадач снят) — окно покажет в новой панели; null — ничего.</summary>
        public string SavedNote { get; private set; }

        /// <summary>Строка сведений внизу панели.</summary>
        public void ShowInfo(string text) => Info.Text = text ?? "";

        /// <summary>Галочки у моделей — только у своего списка (как корзина).</summary>
        public bool ModelsOwn => _modelsOwn;

        // порядок таблицы моделей: по чему и по убыванию ли (щелчок по заголовку)
        private string _sortKey = "Name";
        private bool _sortDown;

        /// <summary>Названия соседей по уровню — название не должно повторяться (две одинаковые строки не различить).</summary>
        public IReadOnlyCollection<string> TakenNames { get; set; } = new string[0];

        /// <summary>Версия Revit — серверы Revit Server для «Добавить модели…» берутся из её настроек (RSN.ini).</summary>
        public int RevitYear { get; set; } = 2026;

        public ExportTaskPanel(ExportTask task, ExportSettings common)
        {
            RASv2.Core.WindowTheme.Apply(this);
            InitializeComponent();
            MakeSections();
            _rvtRemove = new RvtRemoveChecks(RvtRemoveBox, Any_Changed);
            _task = task;
            _parent = task.Parent;
            _common = common;
            var s = task.Settings;
            TaskName.Text = task.Name;
            DataContext = this;

            // модели — свои у строки без подзадач; у строки с подзадачами — из подзадач, только смотреть (12.11.2026)
            _modelsOwn = task.Children.Count == 0;
            if (_modelsOwn) _models.AddRange(Copies(ExportNodes.ModelsOf(task) ?? new List<ExportModel>()).Select(m => new ModelRow(common, m)));
            _testsOwn = _parent == null || s.TestsFiles != null;
            TestsList.ItemsSource = _tests;
            FillTests(_testsOwn ? s.TestsFiles ?? ExportNodes.TestsOf(task) : ExportNodes.TestsOf(_parent));
            _hideOwn = _parent == null || s.HideSets != null;
            HideList.ItemsSource = _hide;
            FillHide(_hideOwn ? s.HideSets ?? ExportNodes.HideSetsOf(task) : ExportNodes.HideSetsOf(_parent));
            _editedOwn = _parent == null || s.Edited != null;
            FillEdited(_editedOwn ? s.Edited : ExportNodes.EditedOf(_parent));
            InitSchedule(s);
            _formatsOwn = _parent == null || s.ReportFormats != null;
            FillFormats(_formatsOwn ? s.ReportFormats ?? ExportNodes.FormatsOf(task) : ExportNodes.FormatsOf(_parent));
            Formats.ItemsSource = _formats;
            _export = s.Export?.Clone();

            // «Формировать NWF» и имя NWF — свои у строки; у строки с подзадачами галочка недоступна
            MakeNwf.IsChecked = s.MakeNwf && task.Children.Count == 0;
            MakeNwf.IsEnabled = task.Children.Count == 0;
            RunTests.IsChecked = !s.NoTestsRun;
            // «Удалять пустые» — от строки выше, пока у подзадачи не щёлкнули своё (11.11, 12.11.2026)
            _deleteEmptyOwn = _parent == null || s.DeleteEmptyReports != null;
            DeleteEmptyReports.IsChecked = _deleteEmptyOwn ? s.DeleteEmptyReports == true : ExportNodes.DeletesEmptyReports(_parent);
            ShowDeleteEmpty();
            MakeReports.IsChecked = s.MakeReports && task.Children.Count == 0;
            // «Экспортировать NWC» и «Экспортировать RVT» — те же выключатели, что в списке задач (08.11.2026)
            MakeNwc.IsChecked = !s.NoNwc;
            MakeRvt.IsChecked = s.MakeRvt;
            Resave.IsChecked = s.Resave;
            _rvtOptions = s.Rvt?.Clone();
            _resaveOptions = s.ResaveOptions?.Clone();
            NwfName.Text = s.NwfName ?? "";
            _folder = Field(Folder, FolderFrom, FolderLink, x => x.Folder, ExportNodes.FolderOf, false, FolderBrowse);
            // папки NWC, NWF, отчётов — полным путём (разработчик, 07–08.11.2026: «пишем полный путь к папкам; в полях — тоже полный»):
            // короткие (от папки задачи, как было) — показываются целиком и так и сохранятся
            _nwc = Field(NwcFolder, NwcFrom, NwcLink, x => x.NwcFolder, ExportNodes.NwcFolderOf, true, NwcBrowse, NwcChips);
            _nwf = Field(NwfFolder, NwfFrom, NwfLink, x => x.NwfFolder, ExportNodes.NwfFolderOf, true, NwfBrowse, NwfChips);
            _report = Field(ReportFolder, ReportFrom, ReportLink, x => x.ReportFolder, ExportNodes.ReportFolderOf, true, ReportBrowse, ReportChips);
            _rvt = Field(RvtFolder, RvtFrom, RvtLink, x => x.RvtFolder, ExportNodes.RvtFolderOf, true, RvtBrowse, RvtChips);
            // вид — нигде не задан — «по общим настройкам» (разработчик, 02.11.2026), и у задачи верхнего уровня тоже
            var viewOwner = _parent == null ? null : ExportNodes.OwnerOf(_parent, x => x.ViewName);
            _view = new InheritField(ViewName, ViewFrom, ViewLink, null, s.ViewName,
                _parent == null ? common.Nwc.ViewName : ExportNodes.ViewOf(_parent, common),
                viewOwner == null ? "По общим настройкам" : "от «" + viewOwner.Name + "»", Changed);
            _hasView = common.Nwc.Scope == NwcScope.View;
            ViewRow.Visibility = _hasView ? Visibility.Visible : Visibility.Collapsed;

            // где строка в дереве: «в «Высокая критичность» · ArmanQala»
            PathInfo.Text = _parent == null ? "задача" : "в " + string.Join(" · ", Ancestors().Select((a, i) => i == 0 ? "«" + a.Name + "»" : a.Name));

            // новая строка и копия: сразу печатать название
            if (string.IsNullOrEmpty(task.Name))
                Loaded += (o, e) =>
                {
                    TaskName.Focus();
                    TaskName.SelectAll();
                };
            _ready = true;
            ShowModels();
            ShowTests();
            ShowHide();
            ShowFormats();
            ShowEdited();
            ShowSchedule();
            ShowExport();
            ShowRvtOptions();
            ShowResaveOptions();
            _opened = State();
        }

        /// <summary>Закрыть окно настроек: сохранено или правок нет — да; иначе — спросить (разбор 02.11.2026: «Отмена» молча теряла правки).</summary>
        internal static bool MayClose(Window window, bool clean) =>
            clean || MessageBox.Show(window, "Закрыть без сохранения? Правки пропадут.", window.Title, MessageBoxButton.YesNo,
                MessageBoxImage.Question, MessageBoxResult.No) == MessageBoxResult.Yes;

        /// <summary>Строка «своё или от уровня выше»; у задачи верхнего уровня — всегда своё, без ссылки.</summary>
        /// <param name="path">Папка внутри папки задачи: показать полным путём (своё — от папки этой строки, от строки выше — от её папки).</param>
        private InheritField Field(TextBox box, TextBlock from, Button link, Func<NodeSettings, string> field, Func<ExportTask, string> of,
            bool path, params FrameworkElement[] extras)
        {
            var top = _parent == null;
            string Full(string value, ExportTask at) =>
                !path || value == null ? value : ExportNodes.InProject(ExportNodes.FolderOf(at), value);
            var own = top ? field(_task.Settings) ?? of(_task) : field(_task.Settings);
            var f = new InheritField(box, from, link, extras, Full(own, _task),
                top ? "" : Full(of(_parent), _parent), Source(x => field(x)), Changed);
            // полный путь длинный — целиком в подсказке
            box.SetBinding(ToolTipProperty, new System.Windows.Data.Binding("Text") { Source = box });
            ToolTipService.SetShowOnDisabled(box, true);
            if (top) from.Visibility = link.Visibility = Visibility.Collapsed;
            return f;
        }

        /// <summary>От кого настройка: «от «ArmanQala»»; выше нигде не задана — «по умолчанию».</summary>
        private string Source(Func<NodeSettings, object> field)
        {
            var owner = _parent == null ? null : ExportNodes.OwnerOf(_parent, field);
            return owner == null ? "по умолчанию" : "от «" + owner.Name + "»";
        }

        /// <summary>Всё, что правится в окне, — строкой: «Отмена» с правками спрашивает.</summary>
        private string State() => string.Join("|", TaskName.Text, _modelsOwn,
            string.Join(";", _models.Select(m => m.Path + ">" + m.Model.NwcName + ">" + m.Model.Block + ">" + m.Model.Off)),
            string.Join(";", _pendingOff.Select(p => p.Key + ">" + p.Value)), _testsOwn,
            string.Join(";", _tests.Select(r => r.Path)), _hideOwn, string.Join(";", _hide.Select(h => h.Xml)), _formatsOwn, string.Join(";", Checked()), _export == null, _exportEdits, _editedOwn, EditedOn.IsChecked, EditedMode.SelectedIndex,
            EditedDate1.Text, EditedDate2.Text,
            MakeNwf.IsChecked, RunTests.IsChecked, MakeReports.IsChecked, DeleteEmptyReports.IsChecked, _deleteEmptyOwn, NwfName.Text, Own(_folder), Own(_nwc), Own(_nwf), Own(_report), Own(_view), _imported.Count,
            MakeNwc.IsChecked, MakeRvt.IsChecked, Own(_rvt), Resave.IsChecked, _rvtOptions == null, _resaveOptions == null, _exportEdits, RvtAuditBox.IsChecked, RvtWorksetsBox.SelectedIndex,
            RvtOverwriteBox.IsChecked, RvtTrimBox.Text, _rvtRemove.State, RvtDwgBox.SelectedIndex, ResaveCompactBox.IsChecked, ResaveAuditBox.IsChecked, ResaveBackupBox.Text,
            _schedOwn, SchedOn.IsChecked, SchedDate.Text, SchedTime.Text, SchedRepeat.SelectedIndex, SchedEvery.Text, SchedUnit.SelectedIndex,
            string.Concat(_schedDays.Select(b => b.IsChecked == true ? "1" : "0")), SchedNever.IsChecked, SchedUntilOn.IsChecked, SchedUntil.Text,
            SchedCountOn.IsChecked, SchedCount.Text);

        private static string Own(InheritField f) => f.Value ?? "\u0001";

        private void Changed()
        {
            if (_ready) UpdateExamples();
        }

        private void Any_Changed(object sender, RoutedEventArgs e)
        {
            Changed();
            if (_ready) ShowEdited();
            if (_ready) ShowBackupNote();
        }

        private static IEnumerable<ExportModel> Copies(IEnumerable<ExportModel> models) =>
            models.Select(m => m.Clone());

        // ── модели: свои или из подзадач ──

        private List<ExportModel> EffectiveModels() => _modelsOwn ? _models.Select(m => m.Model).ToList() : ExportNodes.ModelsOf(_task);

        private IEnumerable<ExportTask> Ancestors()
        {
            for (var a = _parent; a != null; a = a.Parent) yield return a;
        }

        private void ShowModels()
        {
            AddModels.Visibility = _modelsOwn ? Visibility.Visible : Visibility.Collapsed;
            // у строки с подзадачами — «из подзадач»: добавляются и убираются там; галочки — и здесь, во всех подзадачах (18.11.2026)
            ModelsFrom.Text = _modelsOwn ? "" : "из подзадач — добавлять и убирать в них; галочка здесь — во всех подзадачах";
            foreach (var p in new[] { nameof(ModelsEditVisibility), nameof(ModelsOwn), nameof(SubVisibility), nameof(SubColumn), nameof(ModelOnTip),
                         nameof(WideTableVisibility), nameof(PathColumn) })
                PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(p));
            Regroup();
        }


        private void ModelsShow_Click(object sender, RoutedEventArgs e)
        {
            _showModels = !_showModels;
            Regroup();
        }

        /// <summary>Модели — таблицей, по выбранному столбцу (по умолчанию — по имени); из подзадач — только смотреть.</summary>
        private void Regroup()
        {
            var rows = _modelsOwn ? _models : Copies(ExportNodes.ModelsOf(_task)).Select(m => new ModelRow(_common, m)).ToList();
            var rvt = _parent == null && _task.Settings.Rvt == null ? _common.Rvt : ExportNodes.RvtOptionsOf(_task, _common);
            foreach (var r in rows)
            {
                // из подзадач — NWC там, где её выгружает подзадача
                r.NwcFile = ExportNodes.NwcPath(_modelsOwn ? _task : ExportNodes.LeafWith(_task, r.Model.Path), r.Model, _common);
                r.RvtName = ExportNodes.RvtNameOf(r.Model, rvt);
                if (_modelsOwn) continue;
                // ещё не сохранённая галочка задачи; в каких подзадачах модель
                if (_pendingOff.TryGetValue(r.Model.Path, out var off)) r.Model.Off = off;
                r.Subtasks = string.Join(", ", ExportNodes.LeavesWith(_task, r.Model.Path).Select(t => t.Name));
            }
            var sorted = Sorted(rows);
            if (_modelsOwn)
            {
                _models.Clear();
                _models.AddRange(sorted);
            }
            _shownRows = sorted;
            LoadModelDates(sorted);
            ModelsSummary.Text = sorted.Count + " " + ExportTask.ModelsWord(sorted.Count);
            // свой раздел — таблица видна всегда (было — «Показать» / «Скрыть»)
            ModelsShow.Visibility = Visibility.Collapsed;
            // своя таблица — видна и пустой («+» — в ней); от строки выше и пустая — не нужна
            ModelsPanel.Visibility = sorted.Count > 0 || _modelsOwn ? Visibility.Visible : Visibility.Collapsed;
            ShowFiltered();
            UpdateExamples();
        }

        // ── поиск и отборы таблицы моделей (разработчик, 18.11.2026) ──

        /// <summary>Видимые строки — по поиску и «Только отключённые»; выделение остаётся у тех, что видны.</summary>
        private void ShowFiltered()
        {
            var query = (ModelsSearch.Text ?? "").Trim();
            var onlyOff = ModelsOnlyOff.IsChecked == true;
            var kept = new HashSet<ModelRow>(ModelsList.SelectedItems.OfType<ModelRow>());
            // без замены букв: «AR» латиницей — не «АР» (разработчик, 18.11.2026); регистр не важен
            bool Has(string text) => !string.IsNullOrEmpty(text) && text.IndexOf(query, StringComparison.OrdinalIgnoreCase) >= 0;
            _visibleRows = _shownRows.Where(r =>
                (!onlyOff || r.Model.Off)
                && (query.Length == 0 || Has(r.DisplayName) || Has(r.NwcName) || Has(r.Block))).ToList();
            ModelsList.ItemsSource = null;
            ModelsList.ItemsSource = _visibleRows;
            foreach (var r in _visibleRows.Where(kept.Contains)) ModelsList.SelectedItems.Add(r);
            UpdateRemove();
            var filtered = _visibleRows.Count != _shownRows.Count;
            ModelsEmpty.Text = _shownRows.Count == 0 ? (_modelsOwn ? "Моделей нет — «+» справа вверху" : "Моделей нет") : "Ничего не найдено";
            ModelsEmpty.Visibility = _visibleRows.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
            ModelsSearchClear.Visibility = query.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
            ModelsSelectAll.IsEnabled = _visibleRows.Count > 0;
            ShowSortHeads();
        }

        /// <summary>
        /// Итог над таблицей: «72 модели · 6 откл.», найдено не всё — «2 из 72 моделей · 6 откл.» (разработчик, 18.11.2026: вынесен
        /// из шапки столбца «Модель»).
        /// </summary>
        private void ShowTotal()
        {
            var n = _shownRows.Count;
            var off = _shownRows.Count(r => r.Model.Off);
            var found = _visibleRows.Count != n;
            ModelsTotal.Text = (found ? _visibleRows.Count + " из " + n + " " + ExportTask.Word(n, "модели", "моделей", "моделей")
                                      : n + " " + ExportTask.ModelsWord(n))
                               + (off > 0 ? " · " + off + " откл." : "");
            if (_sections.Count > 0) ShowSectionSummaries();
        }

        private void ModelsSearch_Changed(object sender, RoutedEventArgs e)
        {
            if (ModelsSearchHint == null || ModelsList == null) return; // во время InitializeComponent
            ModelsSearchHint.Visibility = string.IsNullOrEmpty(ModelsSearch.Text) && !ModelsSearch.IsKeyboardFocused ? Visibility.Visible : Visibility.Collapsed;
            if (e is TextChangedEventArgs) ShowFiltered();
        }

        private void ModelsSearchClear_Click(object sender, RoutedEventArgs e)
        {
            ModelsSearch.Text = "";
            ModelsSearch.Focus();
        }

        private void ModelsFilter_Changed(object sender, RoutedEventArgs e)
        {
            if (ModelsList == null) return; // во время InitializeComponent
            ShowFiltered();
        }

        // ── меню строки модели по правой кнопке (разработчик, 18.11.2026) ──

        private static ModelRow RowOf(object sender) => (sender as FrameworkElement)?.DataContext as ModelRow;

        private void ModelOpenFolder_Click(object sender, RoutedEventArgs e)
        {
            var row = RowOf(sender);
            if (row == null) return;
            FolderDialog.Open(Owner, ExportNodes.IsReadyNwc(row.Model) || row.IsFileModel ? Path.GetDirectoryName(row.Path) : null, note => Info.Text = note);
        }

        private void ModelCopyPath_Click(object sender, RoutedEventArgs e)
        {
            var row = RowOf(sender);
            if (row == null) return;
            try
            {
                Clipboard.SetText(row.Path);
                Info.Text = "Путь скопирован: " + row.Path;
            }
            catch (Exception ex) when (ex is System.Runtime.InteropServices.ExternalException || ex is InvalidOperationException)
            {
                Info.Text = "Буфер обмена занят — путь не скопирован, попробуйте ещё раз.";
            }
        }

        /// <summary>«Открыть NWC» — в Navisworks (как двойной щелчок по файлу); NWC ещё нет — сказать, где её ждать.</summary>
        private void ModelOpenNwc_Click(object sender, RoutedEventArgs e)
        {
            var row = RowOf(sender);
            if (row == null) return;
            var nwc = row.NwcFile;
            if (string.IsNullOrEmpty(nwc) || !File.Exists(nwc))
            {
                ShowError("NWC ещё нет" + (string.IsNullOrEmpty(nwc) ? " — у строки не задана папка NWC." : ": " + nwc));
                return;
            }
            try
            {
                System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(nwc) { UseShellExecute = true });
            }
            catch (Exception ex)
            {
                ShowError("NWC не открылась: " + nwc + " — " + ex.Message);
            }
        }

        private void ModelOpenNwcFolder_Click(object sender, RoutedEventArgs e)
        {
            var row = RowOf(sender);
            if (row == null) return;
            FolderDialog.Open(Owner, string.IsNullOrEmpty(row.NwcFile) ? null : Path.GetDirectoryName(row.NwcFile), note => Info.Text = note);
        }

        /// <summary>«Выделить все» — то, что видно (вместо Ctrl+A — разработчик, 18.11.2026).</summary>
        private void ModelsSelectAll_Click(object sender, RoutedEventArgs e) => ModelsList.SelectAll();

        private void ModelsUnselect_Click(object sender, RoutedEventArgs e) => ModelsList.UnselectAll();


        private List<ModelRow> Sorted(IEnumerable<ModelRow> rows)
        {
            Func<ModelRow, object> key = _sortKey == "Nwc" ? r => r.NwcName
                : _sortKey == "Block" ? r => (object)ExportNodes.BlockOf(r.Model, _common)
                : _sortKey == "Path" ? r => r.PathText
                : _sortKey == "Sub" ? r => r.Subtasks
                : _sortKey == "Date" ? r => r.Modified ?? DateTime.MinValue
                : (Func<ModelRow, object>)(r => r.DisplayName);
            IComparer<object> cmp = Comparer<object>.Create((a, b) => a is string sa && b is string sb
                ? ExportNodes.NaturalCompare(sa, sb) : Comparer<object>.Default.Compare(a, b));
            return (_sortDown ? rows.OrderByDescending(key, cmp) : rows.OrderBy(key, cmp)).ToList();
        }

        /// <summary>Заголовки таблицы моделей: стрелка — у столбца, по которому порядок.</summary>
        private void ShowSortHeads()
        {
            ShowTotal();
            foreach (var (b, name) in new[] { (SortName, "Модель"), (SortNwc, "Имя NWC"), (SortBlock, "Блок"), (SortSub, "Подзадача"), (SortPath, "Путь"), (SortDate, "Изменена") })
                b.Content = name + ((string)b.Tag == _sortKey ? (_sortDown ? " ↓" : " ↑") : "");
        }

        /// <summary>Щелчок по заголовку — порядок по столбцу; ещё раз — обратный.</summary>
        private void ModelsSort_Click(object sender, RoutedEventArgs e)
        {
            var key = (string)((FrameworkElement)sender).Tag;
            _sortDown = key == _sortKey && !_sortDown;
            _sortKey = key;
            Regroup();
        }

        /// <summary>Галочка у модели — своё у списка: снята — модель не делается совсем (09.11.2026).</summary>
        private void ModelOn_Click(object sender, RoutedEventArgs e)
        {
            var row = (ModelRow)((FrameworkElement)sender).DataContext;
            var on = ((CheckBox)sender).IsChecked == true;
            // у одной из выделенных (Ctrl, Shift, Ctrl+A) — у всех выделенных (разработчик, 12.11.2026: «пакетно отключать модели»)
            var rows = ModelsList.SelectedItems.Count > 1 && ModelsList.SelectedItems.Contains(row)
                ? ModelsList.SelectedItems.OfType<ModelRow>().ToList() : new List<ModelRow> { row };
            foreach (var r in rows)
            {
                r.On = on;
                // у задачи с подзадачами — запомнить: по «Сохранить» — во все подзадачи, где модель есть (18.11.2026)
                if (!_modelsOwn) _pendingOff[r.Model.Path] = !on;
            }
            Changed();
            if (ModelsOnlyOff.IsChecked == true) ShowFiltered();
            else ShowSortHeads();
        }

        /// <summary>
        /// «+» у моделей — меню (разработчик, 12.11.2026: готовые NWC подрядчика): модели Revit (с Revit Server или из папки) или
        /// готовые NWC — их Revit не открывает, плагин копирует в папку NWC задачи (ReadyNwc).
        /// </summary>
        private void AddModels_Click(object sender, RoutedEventArgs e)
        {
            var button = (Button)sender;
            var menu = new ContextMenu { PlacementTarget = button, Placement = System.Windows.Controls.Primitives.PlacementMode.Bottom };
            var revit = new MenuItem { Header = "Модели Revit…" };
            revit.Click += (s, a) => AddRevitModels();
            // «NWC…» (разработчик, 12.11.2026: «вместо „Готовые NWC подрядчика“ — просто NWC»)
            var ready = new MenuItem { Header = "NWC…" };
            ready.Click += (s, a) => AddReadyNwc();
            menu.Items.Add(revit);
            menu.Items.Add(ready);
            // меню — свойством кнопки: так оно берёт кисти окна (тема Revit)
            button.ContextMenu = menu;
            menu.IsOpen = true;
        }

        /// <summary>Готовые NWC: файлы «.nwc»; имя NWC — имя файла (выберут потом другой файл — имя в папке NWC то же).</summary>
        private void AddReadyNwc()
        {
            var dialog = new Microsoft.Win32.OpenFileDialog { Filter = "NWC (*.nwc)|*.nwc", Multiselect = true, Title = "Готовые NWC подрядчика" };
            if (dialog.ShowDialog(Owner) != true) return;
            var picked = dialog.FileNames.Select(f => new ExportModel { Path = f, NwcName = ExportNames.BareName(f) }).ToList();
            var list = _models.Select(m => m.Model).ToList();
            var added = ExportNodes.AddModels(list, picked);
            foreach (var m in list.Skip(_models.Count)) _models.Add(new ModelRow(_common, m));
            Info.Text = added == picked.Count ? "" : "Уже есть: " + (picked.Count - added) + " " + ExportTask.ModelsWord(picked.Count - added) + ".";
            _showModels = true;
            Regroup();
        }

        /// <summary>Двойной щелчок по готовой NWC — другой файл подрядчика; имя NWC в папке — прежнее, при запуске файл скопируется.</summary>
        private void ModelsList_DoubleClick(object sender, System.Windows.Input.MouseButtonEventArgs e)
        {
            if (!_modelsOwn || !(ModelsList.SelectedItem is ModelRow row) || !ExportNodes.IsReadyNwc(row.Model)) return;
            var dialog = new Microsoft.Win32.OpenFileDialog
            {
                Filter = "NWC (*.nwc)|*.nwc", Title = "Другой файл для «" + ExportNodes.NwcNameOf(row.Model, _common) + "»",
                InitialDirectory = System.IO.Path.GetDirectoryName(row.Model.Path), FileName = System.IO.Path.GetFileName(row.Model.Path),
            };
            if (dialog.ShowDialog(Owner) != true) return;
            if (_models.Any(m => m != row && string.Equals(m.Model.Path, dialog.FileName, StringComparison.OrdinalIgnoreCase)))
            {
                Info.Text = "Этот файл уже есть в списке.";
                return;
            }
            var model = row.Model.Clone();
            model.Path = dialog.FileName;
            if (string.IsNullOrWhiteSpace(model.NwcName)) model.NwcName = ExportNodes.NwcNameOf(row.Model, _common);
            _models[_models.IndexOf(row)] = new ModelRow(_common, model);
            Info.Text = "Файл заменён — скопируется в папку NWC при запуске.";
            Regroup();
        }

        private void AddRevitModels()
        {
            List<ExportModel> picked;
            try
            {
                // окно Revit «Открыть» из плагина Revit Server не показывает (проверка разработчика, 02.11.2026) — своё окно; с
                // папки, откуда добавляли в прошлый раз
                var picker = new ModelPickerWindow(RevitYear, _serverFolder ?? ExportNodes.StartServerFolder(_task)) { Owner = Owner }.Free();
                if (picker.ShowDialog() != true) return;
                picked = picker.Picked;
                var server = picked.Select(m => ExportNodes.ServerFolderOf(m.Path)).FirstOrDefault(f => f.Length > 0);
                if (server != null) _serverFolder = server;
            }
            catch (Exception ex)
            {
                // исключение сквозь вложенный ShowDialog роняет Revit (CLAUDE.md, «Правила, о которые уже спотыкались»)
                RASv2.Core.Log.Write("ClashAnalysis", "Задачи выгрузки: выбор моделей не открылся", ex);
                ShowError("Окно выбора моделей не открылось — подробности в журнале плагина.");
                return;
            }
            var list = _models.Select(m => m.Model).ToList();
            var added = ExportNodes.AddModels(list, picked);
            foreach (var m in list.Skip(_models.Count)) _models.Add(new ModelRow(_common, m));
            Info.Text = added == picked.Count ? "" : "Уже есть: " + (picked.Count - added) + " " + ExportTask.ModelsWord(picked.Count - added) + ".";
            _showModels = true;
            Regroup();
        }

        private void DeleteModel_Click(object sender, RoutedEventArgs e)
        {
            _models.Remove((ModelRow)((FrameworkElement)sender).DataContext);
            Regroup();
        }

        // ── пакетное удаление (разработчик, 05.11.2026): выделить (Ctrl, Shift, Ctrl+A) — «Убрать выбранные (N)» или Delete ──

        private void UpdateRemove()
        {
            var n = _modelsOwn ? ModelsList.SelectedItems.Count : 0;
            ModelsRemove.Content = "Убрать выбранные (" + n + ")";
            ModelsRemove.Visibility = n > 0 ? Visibility.Visible : Visibility.Collapsed;
            // строка над таблицей — только когда в ней что-то есть: «от «…»» и «Изменить» у подзадачи или «Убрать выбранные»
            ModelsHeadRow.Visibility = !_modelsOwn || n > 0 ? Visibility.Visible : Visibility.Collapsed;
        }

        private void ModelsList_SelectionChanged(object sender, SelectionChangedEventArgs e) => UpdateRemove();

        private void ModelsList_KeyDown(object sender, KeyEventArgs e)
        {
            if (e.Key != Key.Delete || !_modelsOwn || ModelsList.SelectedItems.Count == 0) return;
            e.Handled = true;
            RemoveSelected_Click(sender, e);
        }

        private void RemoveSelected_Click(object sender, RoutedEventArgs e)
        {
            if (!_modelsOwn) return;
            var selected = new HashSet<ModelRow>(ModelsList.SelectedItems.Cast<ModelRow>());
            if (selected.Count == 0) return;
            _models.RemoveAll(selected.Contains);
            Info.Text = "Убрано: " + selected.Count + " " + ExportTask.ModelsWord(selected.Count) + ".";
            Regroup();
        }

        // ── файлы проверок: свои или от уровня выше ──

        private void FillTests(IEnumerable<string> files)
        {
            _tests.Clear();
            foreach (var f in files ?? new List<string>()) _tests.Add(new FileRow(f));
        }

        // от уровня выше — именами в строку; свои — списком с корзинами
        private void ShowTests()
        {
            TestsPanel.Visibility = _testsOwn ? Visibility.Visible : Visibility.Collapsed;
            ((FrameworkElement)TestsInline.Parent).Visibility = !_testsOwn || _tests.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
            TestsInline.Text = _tests.Count == 0 ? "файлов нет" : string.Join(", ", _tests.Select(r => r.Name));
            TestsInline.Foreground = (System.Windows.Media.Brush)FindResource(_tests.Count == 0 ? "Muted" : "Fg");
            TestsFrom.Text = _testsOwn ? "" : Source(x => x.TestsFiles);
            TestsLink.Content = _testsOwn ? "Вернуть " + Source(x => x.TestsFiles) : "Изменить";
            TestsLink.Visibility = _parent == null ? Visibility.Collapsed : Visibility.Visible;
        }

        // «Изменить» — свои, начиная с файлов уровня выше; «Вернуть» — снова от уровня выше
        private void TestsLink_Click(object sender, RoutedEventArgs e)
        {
            _testsOwn = !_testsOwn;
            FillTests(ExportNodes.TestsOf(_parent));
            ShowTests();
        }

        private void AddTests_Click(object sender, RoutedEventArgs e)
        {
            var dialog = new Microsoft.Win32.OpenFileDialog { Filter = "Проверки Navisworks (*.xml)|*.xml", Multiselect = true };
            if (dialog.ShowDialog(Owner) != true) return;
            foreach (var f in dialog.FileNames)
                if (!_tests.Any(r => string.Equals(r.Path, f, StringComparison.OrdinalIgnoreCase))) _tests.Add(new FileRow(f));
            ShowTests();
        }

        private void DeleteTests_Click(object sender, RoutedEventArgs e)
        {
            _tests.Remove((FileRow)((FrameworkElement)sender).DataContext);
            ShowTests();
        }

        // ── скрыть: поисковые наборы Navisworks; свои или от уровня выше ──

        private void FillHide(IEnumerable<HideSet> sets)
        {
            _hide.Clear();
            foreach (var s in sets ?? new List<HideSet>()) _hide.Add(s.Clone());
        }

        // от уровня выше — названиями через «;»; свои — наборами с условиями и корзинами
        private void ShowHide()
        {
            HidePanel.Visibility = _hideOwn ? Visibility.Visible : Visibility.Collapsed;
            ((FrameworkElement)HideInline.Parent).Visibility = !_hideOwn || _hide.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
            HideInline.Text = _hide.Count == 0 ? "ничего" : string.Join("; ", _hide.Select(h => h.Name));
            HideInline.ToolTip = _hide.Count == 0 ? null : string.Join("\n", _hide.Select(h => h.Name + ": " + h.Text));
            HideInline.Foreground = (System.Windows.Media.Brush)FindResource(_hide.Count == 0 ? "Muted" : "Fg");
            HideFrom.Text = _hideOwn ? "" : Source(x => x.HideSets);
            HideLink.Content = _hideOwn ? "Вернуть " + Source(x => x.HideSets) : "Изменить";
            HideLink.Visibility = _parent == null ? Visibility.Collapsed : Visibility.Visible;
        }

        // «Изменить» — свои, начиная с правил уровня выше; «Вернуть» — снова от уровня выше
        private void HideLink_Click(object sender, RoutedEventArgs e)
        {
            _hideOwn = !_hideOwn;
            FillHide(ExportNodes.HideSetsOf(_parent));
            ShowHide();
        }

        /// <summary>
        /// Правила — из файла поисковых наборов Navisworks («Наборы» → «Экспорт поисковых наборов»): все поисковые наборы файла;
        /// такие же уже есть — мимо; простые наборы выбора (список элементов) не годятся — пропускаются с сообщением.
        /// </summary>
        private void AddHide_Click(object sender, RoutedEventArgs e)
        {
            var dialog = new Microsoft.Win32.OpenFileDialog { Filter = "Поисковые наборы или поиск Navisworks (*.xml)|*.xml" };
            if (dialog.ShowDialog(Owner) != true) return;
            try
            {
                List<HideSet> sets;
                int skipped;
                using (var stream = File.OpenRead(dialog.FileName))
                    sets = SearchSets.Read(stream, out skipped, Path.GetFileNameWithoutExtension(dialog.FileName));
                var added = 0;
                foreach (var s in sets)
                {
                    if (_hide.Any(h => h.Xml == s.Xml)) continue;
                    _hide.Add(s);
                    added++;
                }
                ShowError("");
                Info.Text = "Добавлено правил: " + added + (sets.Count > added ? ", уже были: " + (sets.Count - added) : "") +
                            (skipped > 0 ? "; простые наборы выбора не годятся — пропущено: " + skipped : "") + ".";
                ShowHide();
            }
            catch (Exception ex)
            {
                RASv2.Core.Log.Write("ClashAnalysis", "Задачи выгрузки: поисковые наборы не прочитаны", ex);
                ShowError(ex is InvalidDataException ? ex.Message : "Файл не прочитан: " + ex.Message);
            }
        }

        private void DeleteHide_Click(object sender, RoutedEventArgs e)
        {
            _hide.Remove((HideSet)((FrameworkElement)sender).DataContext);
            ShowHide();
        }

        // ── форматы: выпадающий список с галочками; свои или от уровня выше ──

        private void FillFormats(IEnumerable<string> names)
        {
            var set = new HashSet<string>(names ?? new List<string>(), StringComparer.OrdinalIgnoreCase);
            foreach (var f in _formats) f.On = set.Contains(f.Name);
            Formats.Items.Refresh();
        }

        private List<string> Checked() => _formats.Where(f => f.On).Select(f => f.Name).ToList();

        private void ShowFormats()
        {
            Formats.IsEnabled = _formatsOwn;
            var on = Checked();
            Formats.Text = on.Count == 0 ? "не выбраны" : string.Join(", ", on);
            FormatsFrom.Text = _formatsOwn ? "" : Source(x => x.ReportFormats);
            FormatsLink.Content = _formatsOwn ? "Вернуть " + Source(x => x.ReportFormats) : "Изменить";
            FormatsLink.Visibility = _parent == null ? Visibility.Collapsed : Visibility.Visible;
            if (_ready) UpdateExamples();
        }

        private void Format_Changed(object sender, RoutedEventArgs e)
        {
            if (_ready) ShowFormats();
        }

        // выбор строки списка подставил бы её название в поле — вместо него список отмеченных
        private void Formats_Closed(object sender, EventArgs e)
        {
            Formats.SelectedItem = null;
            ShowFormats();
        }

        private void FormatsLink_Click(object sender, RoutedEventArgs e)
        {
            _formatsOwn = !_formatsOwn;
            if (!_formatsOwn) FillFormats(ExportNodes.FormatsOf(_parent));
            ShowFormats();
        }

        // ── отбор моделей по дате изменения: свой или от уровня выше ──

        private static readonly string[] EditedModes = { ModelDateFilter.After, ModelDateFilter.Before, ModelDateFilter.Between };

        private void FillEdited(ModelDateFilter f)
        {
            f = f ?? new ModelDateFilter();
            EditedOn.IsChecked = f.On;
            EditedMode.SelectedIndex = Math.Max(0, Array.IndexOf(EditedModes, f.Mode));
            EditedDate1.Text = f.From?.ToString("dd.MM.yyyy") ?? "";
            EditedDate2.Text = f.To?.ToString("dd.MM.yyyy") ?? "";
        }

        private ModelDateFilter CollectEdited() => new ModelDateFilter
        {
            On = EditedOn.IsChecked == true, Mode = EditedModes[Math.Max(0, EditedMode.SelectedIndex)],
            From = DateOf(EditedDate1), To = EditedMode.SelectedIndex == 2 ? DateOf(EditedDate2) : null,
        };

        private void ShowEdited()
        {
            EditedOn.IsEnabled = _editedOwn;
            var on = _editedOwn && EditedOn.IsChecked == true;
            EditedMode.IsEnabled = EditedDate1.IsEnabled = EditedDate2.IsEnabled = EditedPick1.IsEnabled = EditedPick2.IsEnabled = on;
            var period = EditedMode.SelectedIndex == 2;
            EditedSince.Visibility = EditedDash.Visibility = EditedDate2Box.Visibility = period ? Visibility.Visible : Visibility.Collapsed;
            EditedFromText.Text = _editedOwn ? "" : Source(x => x.Edited);
            EditedLink.Content = _editedOwn ? "Вернуть " + Source(x => x.Edited) : "Изменить";
            EditedLink.Visibility = _parent == null ? Visibility.Collapsed : Visibility.Visible;
            // у задачи верхнего уровня «от «…»» и «Изменить» нет — и места под них не держать
            EditedSide.Visibility = _parent == null ? Visibility.Collapsed : Visibility.Visible;
            if (_parent == null) Grid.SetRow(EditedWrap, 0);
            UpdateGrey();
        }

        /// <summary>Дата из поля «дд.мм.гггг»; не дата — null.</summary>
        private static DateTime? DateOf(TextBox box) =>
            DateTime.TryParseExact(box.Text.Trim(), "dd.MM.yyyy", System.Globalization.CultureInfo.InvariantCulture,
                System.Globalization.DateTimeStyles.None, out var d) ? d : (DateTime?)null;

        /// <summary>Календарь под значком: выбрали день — он в поле.</summary>
        private void PickDate_Click(object sender, RoutedEventArgs e)
        {
            var button = (Button)sender;
            var box = (TextBox)button.Tag;
            // шрифт — плагина: иначе календарь берёт шрифт значка-кнопки (Segoe MDL2 Assets), а в нём нет цифр и букв — квадратики
            var calendar = new System.Windows.Controls.Calendar
            {
                SelectedDate = DateOf(box), DisplayDate = DateOf(box) ?? DateTime.Today,
                FontFamily = new System.Windows.Media.FontFamily("Segoe UI"), FontSize = 13,
            };
            var popup = new System.Windows.Controls.Primitives.Popup
            {
                PlacementTarget = button, Placement = System.Windows.Controls.Primitives.PlacementMode.Bottom, StaysOpen = false,
                Child = new Border
                {
                    Background = (System.Windows.Media.Brush)FindResource("Bg"), BorderBrush = (System.Windows.Media.Brush)FindResource("Line"),
                    BorderThickness = new Thickness(1), CornerRadius = new CornerRadius(4), Padding = new Thickness(4), Child = calendar,
                },
            };
            calendar.SelectedDatesChanged += (s, a) =>
            {
                if (calendar.SelectedDate != null) box.Text = calendar.SelectedDate.Value.ToString("dd.MM.yyyy");
                popup.IsOpen = false;
            };
            popup.IsOpen = true;
        }

        /// <summary>«Удалять пустые»: у подзадачи — «от «…»» или «Вернуть от «…»»; у задачи — ничего.</summary>
        private void ShowDeleteEmpty()
        {
            DeleteEmptySide.Visibility = _parent == null ? Visibility.Collapsed : Visibility.Visible;
            if (_parent == null) return;
            DeleteEmptyFrom.Text = _deleteEmptyOwn ? "" : Source(x => x.DeleteEmptyReports);
            DeleteEmptyLink.Content = "Вернуть " + Source(x => x.DeleteEmptyReports);
            DeleteEmptyLink.Visibility = _deleteEmptyOwn ? Visibility.Visible : Visibility.Collapsed;
        }

        // щёлкнули галочку у подзадачи — значение своё (12.11.2026: «чтобы у каждой подзадачи тоже можно было отключить»)
        private void DeleteEmptyReports_Click(object sender, RoutedEventArgs e)
        {
            if (_deleteEmptyOwn) return;
            _deleteEmptyOwn = true;
            ShowDeleteEmpty();
            Changed();
        }

        private void DeleteEmptyLink_Click(object sender, RoutedEventArgs e)
        {
            _deleteEmptyOwn = false;
            DeleteEmptyReports.IsChecked = ExportNodes.DeletesEmptyReports(_parent);
            ShowDeleteEmpty();
            Changed();
        }

        private void EditedLink_Click(object sender, RoutedEventArgs e)
        {
            _editedOwn = !_editedOwn;
            if (!_editedOwn) FillEdited(ExportNodes.EditedOf(_parent));
            ShowEdited();
        }

        /// <summary>Строки моделей, не изменявшихся в выбранный срок, — серые (NWC актуален).</summary>
        private void UpdateGrey()
        {
            var f = _editedOwn ? CollectEdited() : ExportNodes.EditedOf(_parent);
            foreach (var r in _shownRows) r.Grey = f != null && !f.Passes(r.Modified);
        }

        /// <summary>
        /// Даты изменения моделей — в фоне: Revit Server — из кэша окна выбора или сведений о модели (по версии модели; не известна
        /// — версия этого Revit), файл — дата файла. Пришло — строка серая или нет по отбору.
        /// </summary>
        private async void LoadModelDates(List<ModelRow> rows)
        {
            try
            {
                // продолжение после ответа сервера — в потоке панели: без контекста WPF оно ушло бы в чужой поток и тронуло
                // строки оттуда (вне Revit — переполнение стека, в Revit упал бы Revit; так же — окно выбора моделей)
                if (!(System.Threading.SynchronizationContext.Current is System.Windows.Threading.DispatcherSynchronizationContext))
                    System.Threading.SynchronizationContext.SetSynchronizationContext(new System.Windows.Threading.DispatcherSynchronizationContext(Dispatcher));
                foreach (var r in rows)
                {
                    if (KnownDates.TryGetValue(r.Path, out var known))
                    {
                        r.Modified = known;
                        continue;
                    }
                    DateTime? date = null;
                    if (ExportNodes.IsServerPath(r.Path))
                    {
                        var parts = r.Path.Trim().Substring("RSN://".Length).Split('/');
                        var host = parts[0];
                        var folder = parts.Skip(1).Take(parts.Length - 2).ToList();
                        var name = parts[parts.Length - 1];
                        var year = r.Model.Year > 0 ? r.Model.Year : RevitYear;
                        if (ServerCache.Of(host).TryGet(year, folder, out var contents, out _))
                            date = contents.Models.FirstOrDefault(m => string.Equals(m.Name, name, StringComparison.OrdinalIgnoreCase))?.Modified;
                        if (date == null)
                        {
                            try
                            {
                                date = (await RevitServerClient.ModelInfoAsync(host, year, folder, name)).DateModified;
                            }
                            catch (Exception)
                            {
                                // сервер не ответил — даты нет, строка не серая
                            }
                        }
                    }
                    else
                    {
                        var path = r.Path;
                        date = await System.Threading.Tasks.Task.Run(() => File.Exists(path) ? File.GetLastWriteTime(path) : (DateTime?)null);
                    }
                    if (date == null) continue;
                    KnownDates[r.Path] = date.Value;
                    r.Modified = date;
                }
                UpdateGrey();
                // когда выгружена NWC — для подсказки строки
                foreach (var r in rows.Where(x => NwcRunPlan.IsRooted(x.NwcFile)))
                {
                    var file = r.NwcFile;
                    r.NwcTime = await System.Threading.Tasks.Task.Run(() =>
                    {
                        try { return File.Exists(file) ? File.GetLastWriteTime(file) : (DateTime?)null; }
                        catch (Exception) { return null; }
                    });
                }
            }
            catch (Exception ex)
            {
                RASv2.Core.Log.Write("ClashAnalysis", "Задачи выгрузки: даты изменения моделей", ex);
            }
        }

        // ── параметры выгрузки: по общим настройкам или свои (то же окно, что шестерёнка) ──

        private void ShowExport()
        {
            var owner = _parent == null ? null : ExportNodes.OwnerOf(_parent, x => x.Export);
            var inherited = owner == null ? "По общим настройкам" : "от «" + owner.Name + "»";
            ExportFrom.Text = _export != null ? "Свои" : inherited;
            ExportReset.Content = "Вернуть " + (owner == null ? "по общим настройкам" : inherited);
            ExportReset.Visibility = _export != null ? Visibility.Visible : Visibility.Collapsed;
        }

        private void ExportEdit_Click(object sender, RoutedEventArgs e)
        {
            // начать с того, что действует сейчас: своих, уровня выше или общих
            var current = _export != null ? _export.ApplyTo(_common) : (_parent == null ? _common : ExportNodes.ExportOf(_parent, _common)).Clone();
            try
            {
                var name = TaskName.Text.Trim().Length > 0 ? TaskName.Text.Trim() : "новая строка";
                if (new ExportSettingsWindow(current, name) { Owner = Owner }.Free().ShowDialog() != true) return;
            }
            catch (Exception ex)
            {
                // исключение сквозь вложенный ShowDialog роняет Revit (CLAUDE.md, «Правила, о которые уже спотыкались»)
                RASv2.Core.Log.Write("ClashAnalysis", "Задачи выгрузки: параметры выгрузки задачи не открылись", ex);
                ShowError("Окно параметров выгрузки не открылось — подробности в журнале плагина.");
                return;
            }
            _export = ExportOverride.From(current);
            _exportEdits++;
            ShowExport();
        }

        private void ExportReset_Click(object sender, RoutedEventArgs e)
        {
            _export = null;
            _exportEdits++;
            ShowExport();
        }

        // ── «Настройки RVT»: по общим или свои (08.11.2026) ──

        /// <summary>
        /// «Настройки RVT» — поля здесь же (разработчик, 08.11.2026: «не отдельным окном — прямо тут, как у NWC»): по общим или уровня
        /// выше — серые, со значениями оттуда; свои — правятся.
        /// </summary>
        private void ShowRvtOptions()
        {
            var owner = _parent == null ? null : ExportNodes.OwnerOf(_parent, x => x.Rvt);
            var inherited = owner == null ? "По общим настройкам" : "от «" + owner.Name + "»";
            RvtOptionsFrom.Text = _rvtOptions != null ? "Свои" : inherited;
            RvtOptionsEdit.Visibility = _rvtOptions != null ? Visibility.Collapsed : Visibility.Visible;
            RvtOptionsReset.Content = "Вернуть " + (owner == null ? "по общим настройкам" : inherited);
            RvtOptionsReset.Visibility = _rvtOptions != null ? Visibility.Visible : Visibility.Collapsed;
            var o = _rvtOptions ?? InheritedRvt();
            RvtAuditBox.IsChecked = o.Audit;
            RvtWorksetsBox.SelectedIndex = o.KeepWorksets ? 0 : 1;
            RvtOverwriteBox.IsChecked = o.Overwrite;
            RvtTrimBox.Text = o.TrimAfter ?? "";
            _rvtRemove.Fill(o);
            RvtDwgBox.SelectedIndex = o.Dwg >= 0 && o.Dwg <= 2 ? o.Dwg : 0;
            RvtOptionsBox.IsEnabled = _rvtOptions != null;
            RvtOptionsBox.Opacity = _rvtOptions != null ? 1 : 0.55;
        }

        private RvtOptions InheritedRvt() => (_parent == null ? _common.Rvt : ExportNodes.RvtOptionsOf(_parent, _common)) ?? new RvtOptions();

        private void RvtOptionsEdit_Click(object sender, RoutedEventArgs e)
        {
            // начать с того, что действует сейчас: уровня выше или общих
            _rvtOptions = InheritedRvt().Clone();
            _exportEdits++;
            ShowRvtOptions();
        }

        private void RvtOptionsReset_Click(object sender, RoutedEventArgs e)
        {
            _rvtOptions = null;
            _exportEdits++;
            ShowRvtOptions();
        }

        // ── «Настройки пересохранения»: по общим или свои (08.11.2026) ──

        private void ShowResaveOptions()
        {
            var owner = _parent == null ? null : ExportNodes.OwnerOf(_parent, x => x.ResaveOptions);
            var inherited = owner == null ? "По общим настройкам" : "от «" + owner.Name + "»";
            ResaveOptionsFrom.Text = _resaveOptions != null ? "Свои" : inherited;
            ResaveOptionsEdit.Visibility = _resaveOptions != null ? Visibility.Collapsed : Visibility.Visible;
            ResaveOptionsReset.Content = "Вернуть " + (owner == null ? "по общим настройкам" : inherited);
            ResaveOptionsReset.Visibility = _resaveOptions != null ? Visibility.Visible : Visibility.Collapsed;
            var o = _resaveOptions ?? InheritedResave();
            ResaveCompactBox.IsChecked = o.Compact;
            ResaveAuditBox.IsChecked = o.Audit;
            ResaveBackupBox.Text = o.BackupFolder ?? "";
            ResaveOptionsBox.IsEnabled = _resaveOptions != null;
            ResaveOptionsBox.Opacity = _resaveOptions != null ? 1 : 0.55;
            ShowBackupNote();
        }

        // путь по умолчанию — в подсказке (под полем он занимал пять строк)
        private void ShowBackupNote()
        {
            ResaveBackupNote.Text = ResaveBackupBox.Text.Trim().Length == 0 ? "Пусто — на этом компьютере" : "";
            ResaveBackupNote.ToolTip = ResaveOptions.DefaultBackupDir;
        }

        private ResaveOptions InheritedResave() => (_parent == null ? _common.Resave : ExportNodes.ResaveOptionsOf(_parent, _common)) ?? new ResaveOptions();

        private void ResaveOptionsEdit_Click(object sender, RoutedEventArgs e)
        {
            _resaveOptions = InheritedResave().Clone();
            _exportEdits++;
            ShowResaveOptions();
        }

        private void ResaveOptionsReset_Click(object sender, RoutedEventArgs e)
        {
            _resaveOptions = null;
            _exportEdits++;
            ShowResaveOptions();
        }

        // ── примеры ──

        /// <summary>Примеры — по блокам моделей строки (как в окне сейчас); блоков нет — «S1».</summary>
        private void UpdateExamples()
        {
            var models = EffectiveModels();
            // NWF строка не собирает — имя бледным, пример папки — без файла
            // галочка снята — раздел серый и не правится (разработчик, 03.11.2026); у строки с подзадачами галочек нет, а поля
            // задаются для подзадач — правятся
            var leaf = _task.Children.Count == 0;
            var makes = MakeNwf.IsChecked == true;
            // отчёты — и без «NWF», по готовой NWF строки (08.11.2026): тогда имя и папка NWF нужны — найти её
            var reports = MakeReports.IsChecked == true;
            MakeReports.IsEnabled = leaf;
            var nwfOn = !leaf || makes || reports;
            var reportsOn = !leaf || reports;
            NwfFields.IsEnabled = nwfOn;
            NwfFields.Opacity = nwfOn ? 1 : 0.45;
            ReportFields.IsEnabled = reportsOn;
            ReportFields.Opacity = reportsOn ? 1 : 0.45;
            // RVT — как NWC, у любой строки; у строки с подзадачами папка задаётся и для них
            var rvtOn = !leaf || MakeRvt.IsChecked == true;
            RvtFields.IsEnabled = rvtOn;
            RvtFields.Opacity = rvtOn ? 1 : 0.45;
            // {Блок} — общий блок моделей строки; разные — для примера первый из них (сохранить с {Блок} не даст проверка)
            var blocks = models.Select(m => ExportNodes.BlockOf(m, _common)).Where(b => b.Length > 0)
                .Distinct(StringComparer.OrdinalIgnoreCase).ToList();
            var block = blocks.FirstOrDefault() ?? "S1";
            // {Отдел} — так же: общий отдел моделей строки; для примера — первый из них
            var department = models.Select(m => ExportNodes.DepartmentOf(m, _common)).FirstOrDefault(d => d.Length > 0) ?? "KJ";
            var root = Folder.Text.Trim();
            // примеров под папками NWC и NWF нет (разработчик, 07.11.2026: «пример просто уберём, он не нужен»)

            var on = Checked();
            var format = on.Contains("HTML") ? "HTML" : on.FirstOrDefault() ?? "";
            var report = ExportNodes.InProject(root, ExportNames.Fill(ReportFolder.Text, ExportNodes.Labels(block, null, _common, DateTime.Now, format, department)));
            ReportExample.Text = report.Length == 0 ? "Папка не задана" : "Пример: " + report;
            ReportExample.ToolTip = report;
        }

        /// <summary>Имя NWF, как сейчас в окне: своё или название строки.</summary>
        private string NwfNameText() => (NwfName.Text.Trim().Length > 0 ? NwfName.Text : TaskName.Text).Trim();

        /// <summary>Метка под строкой — в строку, в место курсора.</summary>
        private void Chip_Click(object sender, RoutedEventArgs e)
        {
            var button = (Button)sender;
            if (!(button.Tag is TextBox box)) return;
            var label = (string)button.Content;
            var at = Math.Min(box.CaretIndex, box.Text.Length);
            box.Text = box.Text.Insert(at, label);
            box.Focus();
            box.CaretIndex = at + label.Length;
        }

        // ── «Обзор» ──

        private void BrowseProject_Click(object sender, RoutedEventArgs e)
        {
            var path = FolderDialog.Pick(Owner, Folder.Text, "Папка проекта");
            if (path != null) Folder.Text = path;
        }

        /// <summary>«Открыть папку» у поля пути — и у пути от строки выше; короткий путь — от папки задачи, пусто у копий — по умолчанию.</summary>
        private void OpenFolder_Click(object sender, RoutedEventArgs e)
        {
            var box = (TextBox)((Button)sender).Tag;
            var text = box.Text.Trim();
            if (box == ResaveBackupBox && text.Length == 0) text = ResaveOptions.DefaultBackupDir;
            else if (box != Folder && text.Length > 0) text = ExportNodes.InProject(Folder.Text, text);
            FolderDialog.Open(Owner, text, note => Info.Text = note);
        }

        /// <summary>
        /// Папка NWC / NWF / отчётов — полным путём (разработчик, 07.11.2026: «пишем полный путь к папкам; в полях для задания пути
        /// тоже пишется полный путь»; было — внутри папки задачи коротко). Открывается с папки в поле, нет — с папки задачи.
        /// </summary>
        private void Browse_Click(object sender, RoutedEventArgs e)
        {
            var box = (TextBox)((Button)sender).Tag;
            var current = ExportNodes.InProject(Folder.Text, box.Text);
            var start = Directory.Exists(current) ? current : Folder.Text.Trim().TrimEnd(System.IO.Path.DirectorySeparatorChar);
            var path = FolderDialog.Pick(Owner, start, "Папка");
            if (path != null) box.Text = path;
        }

        // ── экспорт и импорт ──

        /// <summary>Свои настройки, как сейчас в окне; от уровня выше — null.</summary>
        private NodeSettings Collect() => new NodeSettings
        {
            Models = _modelsOwn ? _models.Select(m => m.Model).ToList() : null,
            TestsFiles = _testsOwn ? _tests.Select(r => r.Path).ToList() : null,
            HideSets = _hideOwn ? _hide.Select(h => h.Clone()).ToList() : null,
            MakeReports = MakeReports.IsChecked == true,
            NwfName = NwfName.Text.Trim().Length > 0 ? NwfName.Text.Trim() : null,
            MakeNwf = MakeNwf.IsChecked == true,
            NoTestsRun = RunTests.IsChecked != true,
            DeleteEmptyReports = _deleteEmptyOwn ? DeleteEmptyReports.IsChecked == true : (bool?)null,
            // выключатели «NWC» и «RVT» — и в списке задач, и здесь (08.11.2026)
            NoNwc = MakeNwc.IsChecked != true,
            MakeRvt = MakeRvt.IsChecked == true,
            RvtFolder = _rvt.Value,
            Resave = Resave.IsChecked == true,
            Rvt = _rvtOptions == null ? null : CollectRvt(),
            ResaveOptions = _resaveOptions == null ? null : new ResaveOptions
            {
                Compact = ResaveCompactBox.IsChecked == true, Audit = ResaveAuditBox.IsChecked == true, BackupFolder = ResaveBackupBox.Text.Trim(),
            },
            Skipped = _task.Settings.Skipped,
            Folder = _folder.Value,
            NwcFolder = _nwc.Value,
            NwfFolder = _nwf.Value,
            ReportFolder = _report.Value,
            ReportFormats = _formatsOwn ? Checked() : null,
            Edited = _editedOwn ? CollectEdited() : null,
            Schedule = CollectSchedule(),
            Export = _export?.Clone(),
            ViewName = _hasView ? _view.Value : _task.Settings.ViewName,
            ServerFolder = _serverFolder ?? _task.Settings.ServerFolder,
        };

        /// <summary>Свои настройки RVT строки — как сейчас в окне.</summary>
        private RvtOptions CollectRvt()
        {
            var r = new RvtOptions
            {
                Audit = RvtAuditBox.IsChecked == true, KeepWorksets = RvtWorksetsBox.SelectedIndex != 1, Overwrite = RvtOverwriteBox.IsChecked == true,
                TrimAfter = RvtTrimBox.Text.Trim(), Dwg = Math.Max(0, RvtDwgBox.SelectedIndex),
            };
            _rvtRemove.Read(r);
            return r;
        }

        private void Export_Click(object sender, RoutedEventArgs e)
        {
            var error = Validate();
            ShowError(error ?? "");
            if (error != null) return;
            var dialog = new Microsoft.Win32.SaveFileDialog
            {
                Filter = ExportFiles.Filter,
                FileName = string.Concat(TaskName.Text.Trim().Select(c => Path.GetInvalidFileNameChars().Contains(c) ? '_' : c)) + ".json",
            };
            if (dialog.ShowDialog(Owner) != true) return;
            try
            {
                var copy = _task.Copy();
                copy.Name = TaskName.Text.Trim();
                copy.Settings = Collect();
                foreach (var t in _imported) copy.Add(t.Copy());
                ExportFiles.Save(dialog.FileName, _parent == null ? ExportFiles.FromTop(copy) : ExportFiles.FromTask(copy));
                Info.Text = "Сохранено: " + Path.GetFileName(dialog.FileName);
            }
            catch (Exception ex)
            {
                RASv2.Core.Log.Write("ClashAnalysis", "Задачи выгрузки: экспорт не записан", ex);
                ShowError("Файл не записан: " + ex.Message);
            }
        }

        /// <summary>Задача или подзадача из файла — подзадачей сюда (с вложенными); добавится по «Сохранить».</summary>
        private void Import_Click(object sender, RoutedEventArgs e)
        {
            var dialog = new Microsoft.Win32.OpenFileDialog { Filter = ExportFiles.Filter };
            if (dialog.ShowDialog(Owner) != true) return;
            try
            {
                var file = ExportFiles.Load(dialog.FileName);
                if (file.Kind == ExportFile.Common)
                {
                    ShowError("В файле — общие настройки, а не задача: их открывают в шестерёнке.");
                    return;
                }
                var taken = _task.Children.Concat(_imported).Select(c => c.Name);
                _imported.Add(file.Kind == ExportFile.Project ? ExportFiles.ToTop(file.ProjectData, taken) : ExportFiles.ToTask(file.TaskData, taken));
                ShowError("");
                Info.Text = "Добавятся по «Сохранить»: " + string.Join(", ", _imported.Select(t => t.Name));
            }
            catch (Exception ex)
            {
                RASv2.Core.Log.Write("ClashAnalysis", "Задачи выгрузки: импорт не прочитан", ex);
                ShowError(ex is InvalidDataException ? ex.Message : "Файл не прочитан: " + ex.Message);
            }
        }

        // ── сохранить и отменить: решает главное окно (запись на сервер, перестройка дерева) ──

        /// <summary>Строка записана в дерево (настройки применены) — главное окно пишет задачу на сервер.</summary>
        public event EventHandler Saved;
        /// <summary>«Отменить» — главное окно открывает строку заново (новую несохранённую — убирает).</summary>
        public event EventHandler Cancelled;

        /// <summary>Панель узкая — «от «…»» и «Изменить» под значением, а не справа (разработчик, 03.11.2026: «на любой ширине — удобно»).</summary>
        public bool Narrow { get; private set; }

        /// <summary>
        /// Столбцы «Имя NWC» и «Путь» таблицы моделей — всегда (разработчик, 12.11.2026: «в списке моделей должен быть столбец с именем
        /// NWC» — на узкой панели они прятались, 09.11.2026); не помещается — многоточием, целиком — в подсказке строки.
        /// </summary>
        public Visibility NwcTableVisibility => Visibility.Visible;
        // у задачи с подзадачами вместо «Пути» — «Подзадача» (18.11.2026): путь — в подсказке строки
        public Visibility WideTableVisibility => _modelsOwn ? Visibility.Visible : Visibility.Collapsed;
        public GridLength NwcColumn => new GridLength(_cols[ModelColumns.Nwc], GridUnitType.Star);
        public GridLength PathColumn => _modelsOwn ? new GridLength(_cols[ModelColumns.Path], GridUnitType.Star) : new GridLength(0);

        // ── ширина столбцов таблицы моделей мышью (разработчик, 18.11.2026) ──

        /// <summary>Ширины видимых столбцов на экране — по шапке.</summary>
        private Dictionary<string, double> ColumnsPx()
        {
            var c = ModelsHeadGrid.ColumnDefinitions;
            var px = new Dictionary<string, double>
            {
                [ModelColumns.Name] = c[1].ActualWidth, [ModelColumns.Nwc] = c[2].ActualWidth, [ModelColumns.Block] = c[3].ActualWidth,
                [ModelColumns.Date] = c[6].ActualWidth,
            };
            if (_modelsOwn) px[ModelColumns.Path] = c[5].ActualWidth;
            else px[ModelColumns.Sub] = c[4].ActualWidth;
            return px;
        }

        private void ShowColumns()
        {
            foreach (var p in new[] { nameof(NwcColumn), nameof(PathColumn), nameof(BlockColumn), nameof(SubColumn), nameof(DateColumn) })
                PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(p));
        }

        private void ColumnGrip_DragStarted(object sender, System.Windows.Controls.Primitives.DragStartedEventArgs e)
        {
            _dragFrom = _cols.Clone();
            _dragPx = ColumnsPx();
            _dragX = Mouse.GetPosition(ModelsHeadGrid).X;
        }

        /// <summary>От начала перетаскивания, а не по шагам: шаги отстают от раскладки — граница уезжала бы от мыши.</summary>
        private void ColumnGrip_DragDelta(object sender, System.Windows.Controls.Primitives.DragDeltaEventArgs e)
        {
            if (_dragFrom == null) return;
            var cols = _dragFrom.Clone();
            cols.Drag((string)((FrameworkElement)sender).Tag, Mouse.GetPosition(ModelsHeadGrid).X - _dragX, _dragPx);
            _cols = cols;
            ShowColumns();
        }

        private void ColumnGrip_DragCompleted(object sender, System.Windows.Controls.Primitives.DragCompletedEventArgs e)
        {
            if (_dragFrom == null) return;
            _dragFrom = null;
            _cols.Save();
        }

        private void ColumnGrip_DoubleClick(object sender, MouseButtonEventArgs e)
        {
            _cols.Reset((string)((FrameworkElement)sender).Tag);
            _cols.Save();
            ShowColumns();
            e.Handled = true;
        }

        /// <summary>Есть полоса прокрутки — строки уже шапки на её ширину: шапке справа тот же отступ, столбцы — над своими.</summary>
        private void ModelsList_ScrollChanged(object sender, ScrollChangedEventArgs e)
        {
            var sv = e.OriginalSource as ScrollViewer;
            if (sv == null) return;
            var bar = sv.Template?.FindName("PART_VerticalScrollBar", sv) as FrameworkElement;
            var w = sv.ComputedVerticalScrollBarVisibility == Visibility.Visible && bar != null ? bar.ActualWidth : 0;
            var m = ModelsHeadGrid.Margin;
            if (Math.Abs(m.Right - (3 + w)) > 0.5) ModelsHeadGrid.Margin = new Thickness(m.Left, m.Top, 3 + w, m.Bottom);
        }

        private void Panel_SizeChanged(object sender, SizeChangedEventArgs e)
        {
            var narrow = e.NewSize.Width < 760;
            if (narrow == Narrow) return;
            Narrow = narrow;
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(Narrow)));
        }

        /// <summary>В панели есть несохранённые правки.</summary>
        public bool Dirty => State() != _opened;

        /// <summary>Окно, где стоит панель, — хозяин диалогов.</summary>
        private new Window Owner => Window.GetWindow(this);

        private void Save_Click(object sender, RoutedEventArgs e)
        {
            if (TrySave()) Saved?.Invoke(this, EventArgs.Empty);
        }

        /// <summary>
        /// Что не так — красным внизу и окном поверх (разработчик, 07.11.2026: «предупреждение выходит красным где-то внизу, незаметно —
        /// пусть выходит в отдельном окошке»); пусто — только убрать строку.
        /// </summary>
        private void ShowError(string text)
        {
            Error.Text = text ?? "";
            if (string.IsNullOrEmpty(text)) return;
            var owner = Window.GetWindow(this);
            if (owner != null) MessageBox.Show(owner, text, "Менеджер задач", MessageBoxButton.OK, MessageBoxImage.Warning);
            else MessageBox.Show(text, "Менеджер задач", MessageBoxButton.OK, MessageBoxImage.Warning);
        }

        private void Cancel_Click(object sender, RoutedEventArgs e) => Cancelled?.Invoke(this, EventArgs.Empty);

        /// <summary>Журнал последней выгрузки строки — его даёт список задач (итог запуска в папке задачи); null — не выгружали.</summary>
        public Func<string> LastJournal { get; set; }

        /// <summary>«Журнал выгрузки»: журнал последней выгрузки строки; нет — папка «Журналы выгрузки» задачи; нет и её — сказать.</summary>
        private void Journal_Click(object sender, RoutedEventArgs e)
        {
            var journal = LastJournal?.Invoke();
            var folder = ExportNodes.FolderOf(ExportNodes.Root(_task));
            // без папки задачи журналы — только на этом компьютере
            var dir = NwcRunPlan.IsRooted(folder) ? Path.Combine(folder, "Журналы выгрузки") : RASv2.ClashAnalysis.Export.NwcRunner.JournalDir;
            var target = !string.IsNullOrEmpty(journal) && File.Exists(journal) ? journal : dir != null && Directory.Exists(dir) ? dir : null;
            if (target == null)
            {
                var owner = Window.GetWindow(this);
                const string text = "Журналов выгрузки ещё нет — строку не выгружали.";
                if (owner != null) MessageBox.Show(owner, text, "Менеджер задач", MessageBoxButton.OK, MessageBoxImage.Information);
                else MessageBox.Show(text, "Менеджер задач", MessageBoxButton.OK, MessageBoxImage.Information);
                return;
            }
            try
            {
                System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(target) { UseShellExecute = true });
            }
            catch (Exception ex)
            {
                ShowError("Не открылось: " + target + " — " + ex.Message);
            }
        }

        /// <summary>Проверить и применить к строке дерева; ошибка — строкой внизу панели и false.</summary>
        public bool TrySave()
        {
            var error = Validate();
            ShowError(error ?? "");
            if (error != null) return false;
            if (!ResaveConsent(ExportNodes.ScheduleOf(_task))) return false;

            // проверки по всему дереву (имена NWC, строки с NWF) — на уже применённых настройках; ошибка — вернуть как было
            var name = _task.Name;
            var settings = _task.Settings;
            var editedBefore = ExportNodes.EditedOf(_task);
            // подзадачи меняются тоже (галочки моделей, свой отбор «отредактированные») — как было, чтобы вернуть при ошибке
            var below = _task.Self().Where(t => t != _task).ToDictionary(t => t, t => t.Settings.Clone());
            _task.Name = TaskName.Text.Trim();
            _task.Settings = Collect();
            foreach (var t in _imported) _task.Add(t);
            SavedNote = null;
            if (!_modelsOwn && _pendingOff.Count > 0) ExportNodes.SetModelsOff(_task, _pendingOff);
            // отбор «отредактированные» задачи изменился — и подзадачам: их свой снимается (разработчик, 18.11.2026)
            if (_task.Children.Count > 0 && !ModelDateFilter.Same(editedBefore, ExportNodes.EditedOf(_task)))
            {
                var reset = ExportNodes.InheritEdited(_task);
                if (reset > 0)
                    SavedNote = "Отбор «отредактированные» — и подзадачам: у " + reset + " " + ExportTask.Word(reset, "подзадачи", "подзадач", "подзадач")
                                + " был свой, теперь — от «" + _task.Name + "».";
            }
            var root = ExportNodes.Root(_task);
            error = root.Self().Select(t => ExportNodes.CheckNwcNames(t, _common)).FirstOrDefault(x => x != null)
                    ?? ExportNodes.CheckNwf(root, _common);
            if (error != null)
            {
                foreach (var t in _imported) _task.Remove(t);
                _task.Name = name;
                _task.Settings = settings;
                foreach (var b in below) b.Key.Settings = b.Value;
                SavedNote = null;
                ShowError(error);
                return false;
            }
            _imported.Clear();
            _pendingOff.Clear();
            return true;
        }

        // ── расписание (разработчик, 18.11.2026; DECISIONS.md модуля, «Расписание задач») ──

        private bool _schedOwn, _schedFilling;
        private readonly List<CheckBox> _schedDays = new List<CheckBox>();
        private static readonly string[] DayNames = { "Пн", "Вт", "Ср", "Чт", "Пт", "Сб", "Вс" };

        private void InitSchedule(NodeSettings s)
        {
            for (var d = 1; d <= 7; d++)
            {
                var box = new CheckBox { Content = DayNames[d - 1], Tag = d, Margin = new Thickness(0, 2, 12, 2) };
                box.Checked += Sched_Changed;
                box.Unchecked += Sched_Changed;
                _schedDays.Add(box);
                SchedDays.Children.Add(box);
            }
            _schedOwn = _parent == null || s.Schedule != null;
            FillSchedule(_schedOwn ? s.Schedule : ExportNodes.ScheduleOf(_parent));
        }

        /// <summary>В поля; нет расписания — по умолчанию (сегодня в 22:00, каждую неделю), «включено» снято.</summary>
        private void FillSchedule(ExportSchedule x)
        {
            _schedFilling = true;
            var v = x ?? ExportSchedule.New(DateTime.Now);
            SchedOn.IsChecked = x != null && x.On;
            SchedDate.Text = v.Start.ToString("dd.MM.yyyy");
            SchedTime.Text = v.Start.ToString("HH:mm");
            SchedRepeat.SelectedIndex = v.Every > 0 ? 1 : 0;
            SchedEvery.Text = Math.Max(1, v.Every).ToString();
            SchedUnit.SelectedIndex = Math.Max(0, Array.IndexOf(ExportSchedule.Units, v.Unit));
            var days = v.WeekDays;
            foreach (var b in _schedDays) b.IsChecked = days.Contains((int)b.Tag);
            SchedNever.IsChecked = v.Until == null && v.Count <= 0;
            SchedUntilOn.IsChecked = v.Until != null;
            SchedCountOn.IsChecked = v.Until == null && v.Count > 0;
            SchedUntil.Text = v.Until?.ToString("dd.MM.yyyy") ?? "";
            SchedCount.Text = v.Count > 0 ? v.Count.ToString() : "";
            _schedFilling = false;
        }

        private static bool TryTime(string text, out TimeSpan time) =>
            TimeSpan.TryParseExact((text ?? "").Trim(), new[] { @"h\:mm", @"hh\:mm" }, System.Globalization.CultureInfo.InvariantCulture, out time)
            && time < TimeSpan.FromDays(1);

        /// <summary>Из полей; что не так — в problem (тогда null).</summary>
        private ExportSchedule ReadSchedule(out string problem)
        {
            problem = null;
            var date = DateOf(SchedDate);
            if (date == null) problem = "Расписание: дата начала — дд.мм.гггг.";
            else if (!TryTime(SchedTime.Text, out _)) problem = "Расписание: время — чч:мм, например 22:00.";
            if (problem != null) return null;
            TryTime(SchedTime.Text, out var time);
            var x = new ExportSchedule { On = SchedOn.IsChecked == true, Start = date.Value + time };
            if (SchedRepeat.SelectedIndex == 1)
            {
                if (!int.TryParse(SchedEvery.Text.Trim(), out var every) || every < 1)
                {
                    problem = "Расписание: «каждые» — число от 1.";
                    return null;
                }
                x.Every = every;
                x.Unit = ExportSchedule.Units[Math.Max(0, SchedUnit.SelectedIndex)];
                if (x.Unit == ExportSchedule.Week) x.Days = _schedDays.Where(b => b.IsChecked == true).Select(b => (int)b.Tag).ToList();
                if (SchedUntilOn.IsChecked == true)
                {
                    x.Until = DateOf(SchedUntil);
                    if (x.Until == null) problem = "Расписание: «до» — дата дд.мм.гггг.";
                }
                else if (SchedCountOn.IsChecked == true)
                {
                    if (!int.TryParse(SchedCount.Text.Trim(), out var count) || count < 1) problem = "Расписание: «после … запусков» — число от 1.";
                    else x.Count = count;
                }
            }
            problem = problem ?? x.Problem();
            return problem == null ? x : null;
        }

        /// <summary>Своё расписание строки для сохранения: от строки выше — null; у задачи без расписания (не включали) — null.</summary>
        private ExportSchedule CollectSchedule()
        {
            if (!_schedOwn) return null;
            var x = ReadSchedule(out _);
            if (_parent == null && x != null && !x.On && _task.Settings.Schedule == null) return null;
            return x;
        }

        /// <summary>Какое расписание будет у строки после сохранения — своё или от строки выше.</summary>
        private ExportSchedule EffectiveSchedule() => _schedOwn ? ReadSchedule(out _) : ExportNodes.ScheduleOf(_parent);

        private void ShowSchedule()
        {
            if (!_ready) return;
            SchedOn.IsEnabled = _schedOwn;
            var on = _schedOwn && SchedOn.IsChecked == true;
            var repeat = SchedRepeat.SelectedIndex == 1;
            SchedBody.IsEnabled = on;
            SchedBody.Opacity = _schedOwn && SchedOn.IsChecked != true ? 0.55 : 1;
            SchedEvery.Visibility = SchedUnit.Visibility = repeat ? Visibility.Visible : Visibility.Collapsed;
            SchedDays.Visibility = repeat && SchedUnit.SelectedIndex == 2 ? Visibility.Visible : Visibility.Collapsed;
            SchedEndRow.Visibility = repeat ? Visibility.Visible : Visibility.Collapsed;
            SchedUntil.IsEnabled = SchedUntilPick.IsEnabled = SchedUntilOn.IsChecked == true;
            SchedCount.IsEnabled = SchedCountOn.IsChecked == true;
            // «каждые 2 недели», «каждые 5 недель»
            var n = int.TryParse(SchedEvery.Text.Trim(), out var every) && every > 0 ? every : 1;
            var forms = new[] { new[] { "час", "часа", "часов" }, new[] { "день", "дня", "дней" }, new[] { "неделю", "недели", "недель" }, new[] { "месяц", "месяца", "месяцев" } };
            for (var i = 0; i < 4; i++) ((ComboBoxItem)SchedUnit.Items[i]).Content = ExportTask.Word(n, forms[i][0], forms[i][1], forms[i][2]);
            var c = int.TryParse(SchedCount.Text.Trim(), out var count) && count > 0 ? count : 5;
            SchedCountWord.Text = ExportTask.Word(c, "запуска", "запусков", "запусков");
            // от строки выше и «Изменить» — как у остальных настроек
            var owner = _parent == null ? null : ExportNodes.OwnerOf(_parent, x => x.Schedule);
            var source = owner == null ? "у строк выше расписания нет" : "от «" + owner.Name + "»";
            SchedFrom.Text = _schedOwn ? "" : source;
            SchedLink.Content = _schedOwn ? "Вернуть " + (owner == null ? "(без расписания)" : source) : "Изменить";
            SchedLink.Visibility = _parent == null ? Visibility.Collapsed : Visibility.Visible;
            SchedNext.Text = ScheduleNote();
            ShowSectionSummaries();
        }

        /// <summary>«Ближайшие: пт 20.11 22:00 · пт 27.11 22:00 · …» — проверка словами, что настроено то, что хотел.</summary>
        private string ScheduleNote()
        {
            ExportSchedule x;
            string problem = null;
            if (_schedOwn) x = ReadSchedule(out problem);
            else x = ExportNodes.ScheduleOf(_parent);
            if (problem != null) return problem;
            if (x == null) return _parent == null ? "Расписания нет — выгрузка только по ▷." : "У строк выше расписания нет — выгрузка только по ▷.";
            if (!x.On) return _parent == null || _schedOwn ? "Выключено — по расписанию не выполняется." : "У строки выше расписание выключено.";
            var next = x.Upcoming(DateTime.Now, 3);
            return x.Describe() + ". " + (next.Count == 0 ? "Запусков больше нет." : "Ближайшие: " + string.Join(" · ", next.Select(ExportSchedule.Full)) + (x.Every > 0 && next.Count == 3 ? " …" : ""));
        }

        private void Sched_Changed(object sender, RoutedEventArgs e)
        {
            if (_schedFilling) return;
            ShowSchedule();
            Changed();
        }

        private void SchedLink_Click(object sender, RoutedEventArgs e)
        {
            _schedOwn = !_schedOwn;
            var inherited = ExportNodes.ScheduleOf(_parent);
            if (_schedOwn)
            {
                // своё — от того, что было сверху, включённое (обычно меняют время или выключают)
                var start = inherited?.Clone() ?? ExportSchedule.New(DateTime.Now);
                start.On = true;
                FillSchedule(start);
            }
            else FillSchedule(inherited);
            ShowSchedule();
            Changed();
        }

        /// <summary>Расписание: что не так в полях (своё и включено).</summary>
        private string ValidateSchedule()
        {
            if (!_schedOwn || SchedOn.IsChecked != true) return null;
            ReadSchedule(out var problem);
            return problem;
        }

        /// <summary>
        /// Пересохранение по расписанию — без вопроса; согласие — здесь, при сохранении (разработчик, 18.11.2026): расписание включено
        /// (изменилось или пересохранение только что включили) и в ветке есть пересохранение.
        /// </summary>
        private bool ResaveConsent(ExportSchedule before)
        {
            var after = EffectiveSchedule();
            if (after == null || !after.On) return true;
            var resaveBefore = _task.Self().Any(t => t.Settings.Resave);
            var resaveAfter = Resave.IsChecked == true || _task.Self().Any(t => t != _task && t.Settings.Resave);
            if (!resaveAfter || ExportSchedule.Same(before, after) && resaveBefore) return true;
            var next = after.NextAfter(DateTime.Now);
            var text = "По расписанию модели будут пересохраняться на место без вопроса" + (next != null ? $" (ближайший запуск — {ExportSchedule.Full(next.Value)})" : "") + ".\n\n" +
                       "У коллег, которые работают с этими моделями, несинхронизированные изменения пропадут, локальные копии придётся создать заново. " +
                       "Пусть к этому времени все синхронизируются и закрывают модели.\n\nСохранить расписание?";
            return MessageBox.Show(Owner, text, "Расписание и пересохранение", MessageBoxButton.YesNo, MessageBoxImage.Warning, MessageBoxResult.No) == MessageBoxResult.Yes;
        }

        // ── разделы сворачиваются (разработчик, 18.11.2026): что свёрнуто — на компьютере, одно на все задачи ──

        private static HashSet<string> _folded;
        private static string FoldedPath => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "RAS_v_2.0", "RAS-Clash Analysis", "Свёрнутые разделы.txt");
        private readonly List<(string Title, StackPanel Body, TextBlock Arrow, TextBlock Summary)> _sections =
            new List<(string, StackPanel, TextBlock, TextBlock)>();

        private static HashSet<string> Folded()
        {
            if (_folded != null) return _folded;
            _folded = new HashSet<string>();
            try
            {
                if (File.Exists(FoldedPath))
                    foreach (var line in File.ReadAllLines(FoldedPath)) if (line.Trim().Length > 0) _folded.Add(line.Trim());
            }
            catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException)
            {
                // не прочитался — всё развёрнуто
            }
            return _folded;
        }

        private static void SaveFolded()
        {
            try
            {
                Directory.CreateDirectory(Path.GetDirectoryName(FoldedPath));
                File.WriteAllLines(FoldedPath, _folded);
            }
            catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException)
            {
                // не записалось — до закрытия Revit помнится и так
            }
        }

        /// <summary>Заголовок раздела и всё под ним до следующего — в свой блок; щелчок по заголовку — свернуть / развернуть.</summary>
        private void MakeSections()
        {
            var head = (Style)FindResource("SectionHead");
            var all = Sections.Children.Cast<UIElement>().ToList();
            Sections.Children.Clear();
            StackPanel body = null;
            foreach (var c in all)
            {
                if (c is Border b && b.Style == head)
                {
                    body = new StackPanel();
                    Sections.Children.Add(b);
                    Sections.Children.Add(body);
                    Wire(b, body);
                    continue;
                }
                if (body == null) Sections.Children.Add(c);
                else body.Children.Add(c);
            }
            foreach (var s in _sections) Fold(s.Title, Folded().Contains(s.Title), false);
        }

        private void Wire(Border head, StackPanel body)
        {
            var title = head.Child as TextBlock ?? (head.Child as Panel)?.Children.OfType<TextBlock>().FirstOrDefault(t => t.Style == (Style)FindResource("SectionTitle"));
            if (title == null) return;
            var name = title.Text;
            var arrow = new TextBlock
            {
                FontFamily = new System.Windows.Media.FontFamily("Segoe MDL2 Assets"), FontSize = 10, Width = 18, VerticalAlignment = VerticalAlignment.Center,
            };
            arrow.SetResourceReference(TextBlock.ForegroundProperty, "Muted");
            var summary = new TextBlock { FontSize = 12, Margin = new Thickness(10, 0, 0, 0), VerticalAlignment = VerticalAlignment.Center, TextTrimming = TextTrimming.CharacterEllipsis };
            summary.SetResourceReference(TextBlock.ForegroundProperty, "Muted");
            // стрелка — перед названием, сводка — после него
            var parent = (Panel)VisualTreeHelperParent(title, head);
            var row = new DockPanel { LastChildFill = true };
            if (parent == null)
            {
                head.Child = null;
                DockPanel.SetDock(arrow, Dock.Left);
                DockPanel.SetDock(title, Dock.Left);
                row.Children.Add(arrow);
                row.Children.Add(title);
                row.Children.Add(summary);
                head.Child = row;
            }
            else
            {
                var at = parent.Children.IndexOf(title);
                parent.Children.Remove(title);
                DockPanel.SetDock(arrow, Dock.Left);
                DockPanel.SetDock(title, Dock.Left);
                row.Children.Add(arrow);
                row.Children.Add(title);
                row.Children.Add(summary);
                parent.Children.Insert(at, row);
            }
            head.Background = System.Windows.Media.Brushes.Transparent;
            head.Cursor = System.Windows.Input.Cursors.Hand;
            head.ToolTip = "Свернуть или развернуть раздел";
            head.MouseLeftButtonUp += (s, e) =>
            {
                Fold(name, body.Visibility == Visibility.Visible, true);
                e.Handled = true;
            };
            _sections.Add((name, body, arrow, summary));
        }

        // заголовок «Общее» — DockPanel с «где строка в дереве» справа; остальные — одно название
        private static object VisualTreeHelperParent(TextBlock title, Border head) => head.Child == title ? null : title.Parent;

        private void Fold(string title, bool folded, bool remember)
        {
            foreach (var s in _sections.Where(x => x.Title == title))
            {
                s.Body.Visibility = folded ? Visibility.Collapsed : Visibility.Visible;
                s.Arrow.Text = folded ? "\uE76C" : "\uE70D";
            }
            if (remember)
            {
                if (folded) Folded().Add(title);
                else Folded().Remove(title);
                SaveFolded();
            }
            ShowSectionSummaries();
        }

        /// <summary>Свёрнутый раздел — коротко, что в нём: «Расписание — каждую пт в 22:00», «Модели (72 · 6 откл.)».</summary>
        private void ShowSectionSummaries()
        {
            foreach (var s in _sections)
            {
                if (s.Body.Visibility == Visibility.Visible)
                {
                    s.Summary.Text = "";
                    continue;
                }
                switch (s.Title)
                {
                    case "Расписание":
                        var x = _schedOwn ? ReadSchedule(out _) : ExportNodes.ScheduleOf(_parent);
                        s.Summary.Text = x == null ? "нет" : !x.On ? "выключено" : x.Describe();
                        break;
                    case "Модели":
                        s.Summary.Text = ModelsTotal.Text;
                        break;
                    default:
                        s.Summary.Text = "";
                        break;
                }
            }
        }

        /// <summary>Что не так в окне — первой ошибкой; null — всё верно.</summary>
        private string Validate()
        {
            var name = ExportNodes.CheckName(TaskName.Text, TakenNames);
            if (name != null) return name;
            // папка задачи не обязательна (разработчик, 09.11.2026: «для пересохранения папки не нужны»): без неё NWC, NWF, отчёты и
            // RVT пропускаются с причиной, если им не задан полный путь
            if (_formatsOwn && Checked().Count == 0) return "Нужен хотя бы один формат отчётов.";
            if (_editedOwn && EditedOn.IsChecked == true)
            {
                if (DateOf(EditedDate1) == null || EditedMode.SelectedIndex == 2 && DateOf(EditedDate2) == null)
                    return "Отредактированные модели: дата — дд.мм.гггг.";
                if (EditedMode.SelectedIndex == 2 && DateOf(EditedDate1) > DateOf(EditedDate2))
                    return "Отредактированные модели: начало периода позже конца.";
            }
            if (_hasView && _view.Own && ViewName.Text.Trim().Length == 0) return "Нужно имя вида для выгрузки.";
            var schedule = ValidateSchedule();
            if (schedule != null) return schedule;
            return (_testsOwn ? ExportNodes.CheckTestsFiles(_tests.Select(r => r.Path).ToList(), TestNames) : null)
                   ?? (MakeNwf.IsChecked == true ? ExportNodes.CheckNwfName(NwfNameText()) : null)
                   ?? (_nwc.Own ? ExportNodes.CheckNwcFolder(NwcFolder.Text) : null)
                   ?? (_nwf.Own ? ExportNodes.CheckNwfFolder(NwfFolder.Text) : null)
                   ?? (_report.Own ? ExportNodes.CheckReportFolder(ReportFolder.Text) : null)
                   ?? (_rvt.Own ? ExportNodes.CheckRvtFolder(RvtFolder.Text) : null);
        }

        /// <summary>Названия проверок файла (.xml Clash Detective) — тем же чтением, что на сайте («Категории проверок»).</summary>
        internal static IEnumerable<string> TestNames(string file)
        {
            using (var stream = File.OpenRead(file))
                return TestCategories.NamesFromXml(stream);
        }
    }
}
