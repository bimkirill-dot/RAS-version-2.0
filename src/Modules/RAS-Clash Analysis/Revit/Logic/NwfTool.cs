using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Runtime.Serialization;
using System.Runtime.Serialization.Json;

namespace RASv2.ClashAnalysis.Logic
{
    /// <summary>Задание программе сборки NWF (NwfTool\): какой Navisworks, какие NWF и из каких NWC, куда копии NWF до обновления.</summary>
    [DataContract]
    public sealed class NwfToolJob
    {
        /// <summary>Папка Navisworks (Manage / Simulate): Autodesk.Navisworks.Automation.dll — оттуда.</summary>
        [DataMember(Order = 1)] public string NavisworksDir { get; set; }
        /// <summary>Появился файл — «Отмена»: следующие NWF не собираются.</summary>
        [DataMember(Order = 2)] public string CancelFile { get; set; }
        /// <summary>Копии NWF перед обновлением — в ней результаты проверок и статусы коллизий.</summary>
        [DataMember(Order = 3)] public string BackupDir { get; set; }
        [DataMember(Order = 4)] public List<NwfToolItem> Items { get; set; } = new List<NwfToolItem>();
    }

    [DataContract]
    public sealed class NwfToolItem
    {
        [DataMember(Order = 1)] public string Nwf { get; set; }
        [DataMember(Order = 2)] public List<string> Nwcs { get; set; } = new List<string>();
        /// <summary>«Скрыть»: поисковые наборы Navisworks (&lt;selectionset&gt; как в файле экспорта) — найденное скрывается до проверок.</summary>
        [DataMember(Order = 3)] public List<string> HideSets { get; set; } = new List<string>();
        /// <summary>Файлы проверок Clash Detective (.xml) — загружаются, если в NWF проверок ещё нет; затем — прогон всех проверок.</summary>
        [DataMember(Order = 4)] public List<string> Tests { get; set; } = new List<string>();
        /// <summary>Файл проверок сменился и человек согласился заменить: проверки NWF — убрать и загрузить заново.</summary>
        [DataMember(Order = 5)] public bool ReplaceTests { get; set; }
        /// <summary>Отчёты после прогона проверок: формат и папка (папка отчётов строки на время запуска).</summary>
        [DataMember(Order = 6)] public List<NwfToolReport> Reports { get; set; } = new List<NwfToolReport>();
        /// <summary>Настройки отчёта (шестерёнка → «Настройки отчётов»).</summary>
        [DataMember(Order = 7)] public ReportOptions ReportOptions { get; set; }
        /// <summary>Только отчёты: готовая NWF — прогон проверок, отчёты, сохранить; модели не добавлять, не скрывать (08.11.2026).</summary>
        [DataMember(Order = 8)] public bool ReportsOnly { get; set; }
    }

    /// <summary>
    /// Настройки отчёта — как вкладка «Отчёт» Clash Detective (разработчик, 08.11.2026: «добавим в шестерёнку эти настройки из
    /// Navisworks, чтобы при случае можно было настроить»): содержимое, статусы, группы, «только отфильтрованные». Названия — как в
    /// Navisworks 2023 (ru); программа включает в Navisworks поля и статусы с этими названиями.
    /// </summary>
    [DataContract]
    public sealed class ReportOptions
    {
        public static readonly string[] AllFields =
        {
            "Сводка", "Точка конфликта", "Дата обнаружения", "Назначение", "Дата утверждения", "Кем утверждено", "Имя слоя", "Путь к элементу",
            "Идентификатор элемента", "Статус", "Расстояние", "Описание", "Комментарии", "Быстрый показ свойств", "Изображение",
            "Даты моделирования", "Событие моделирования", "Группа конфликтов", "Расположение сетки",
        };
        public static readonly string[] AllStatuses = { "Новая", "Активн.", "Проанализировано", "Утверждено", "Исправлено" };
        public static readonly string[] GroupModes = { "Только заголовки групп", "Только отдельные конфликты", "Все" };

        /// <summary>
        /// Как в Navisworks по умолчанию и ещё «Дата обнаружения» и «Расположение сетки» — их читает сайт коллизий (когда найдена,
        /// где на сетке; без даты сайт берёт её из названия папки).
        /// </summary>
        public static ReportOptions Defaults() => new ReportOptions
        {
            Fields = new List<string> { "Сводка", "Точка конфликта", "Дата обнаружения", "Путь к элементу", "Статус", "Быстрый показ свойств", "Изображение", "Расположение сетки" },
            Statuses = AllStatuses.ToList(), GroupMode = GroupModes[0], FilteredOnly = false,
        };

        [DataMember(Order = 1)] public List<string> Fields { get; set; } = new List<string>();
        [DataMember(Order = 2)] public List<string> Statuses { get; set; } = new List<string>();
        [DataMember(Order = 3)] public string GroupMode { get; set; }
        [DataMember(Order = 4)] public bool FilteredOnly { get; set; }
        /// <summary>
        /// Удалить отчёты проверок без коллизий или со всеми исправленными (галочка строки «Удалять пустые», 11.11.2026; в общих
        /// настройках не задаётся — у строки в задании).
        /// </summary>
        [DataMember(Order = 5, EmitDefaultValue = false)] public bool DeleteEmpty { get; set; }

        public ReportOptions Clone() => new ReportOptions
        {
            Fields = (Fields ?? new List<string>()).ToList(), Statuses = (Statuses ?? new List<string>()).ToList(), GroupMode = GroupMode,
            FilteredOnly = FilteredOnly, DeleteEmpty = DeleteEmpty,
        };
    }

    [DataContract]
    public sealed class NwfToolReport
    {
        /// <summary>Формат — как в Navisworks: «XML», «HTML», «HTML (Табличное представление)», «Текст», «Как точки обзора».</summary>
        [DataMember(Order = 1)] public string Format { get; set; }
        [DataMember(Order = 2)] public string Folder { get; set; }
    }

    /// <summary>
    /// Программа сборки NWF (DECISIONS.md модуля, «Этап 2 — сборка NWF»): Navisworks без окна — только в отдельном процессе
    /// .NET Framework 4.8 x64 (из Revit 2026 напрямую нельзя). Плагин пишет задание файлом, программа отвечает строками:
    /// «@ 2 шаг» — шаг NWF №2, «= 2 ok 12.3 заметка» — NWF №2 готова (ok / fail / skip, секунды), остальное — в журнал.
    /// Общее у плагина и программы — этот файл (исходником); без Revit и Navisworks — проверяется тестами.
    /// </summary>
    public static class NwfTool
    {
        public const string ExeName = "RASv2.ClashAnalysis.NwfTool.exe";
        /// <summary>Модуль программы внутри Navisworks: какие модели в открытой NWF (имя + «.» + разработчик).</summary>
        public const string ModelsPlugin = "RasNwfModels.RASV";
        /// <summary>Модуль программы: скрыть найденное наборами (имена — после файла итога), сами наборы — убрать.</summary>
        public const string HidePlugin = "RasNwfHide.RASV";
        /// <summary>Модуль программы: проверки — «count» (сколько в NWF) или «run» (прогнать все, итог по каждой).</summary>
        public const string TestsPlugin = "RasNwfTests.RASV";
        /// <summary>Модуль программы: отчёт Clash Detective — файл итога, папка, формат.</summary>
        public const string ReportPlugin = "RasNwfReport.RASV";
        /// <summary>Встроенный импорт Navisworks: «Импортировать наборы поисковых запросов» (XML &lt;exchange&gt;&lt;selectionsets&gt;).</summary>
        public const string ImportSets = "NativeExportPluginAdaptor_XmlSelectionSetsImportPlugin_Import.Navisworks";
        /// <summary>Встроенный импорт Clash Detective: «Тест конфликтов в формате XML».</summary>
        public const string ImportTests = "NativeExportPluginAdaptor_LcOdpClashTestsImportPlugin_Import.Navisworks";
        public const string Ok = "ok", Fail = "fail", Skip = "skip";
        /// <summary>Строка итога модуля отчётов: пустые отчёты удалены (все удалены — не ошибка «файлов в папке нет»).</summary>
        public const string EmptyDeleted = "пустые отчёты удалены:";

        /// <summary>
        /// Файлы и папки отчёта одной проверки среди записанных в папку отчёта (вид «все проверки раздельно»: файл — по названию
        /// проверки, недопустимые в имени знаки — «_»; у HTML — и папка «название_files»). Для «Удалять пустые» (11.11.2026).
        /// </summary>
        public static List<string> ReportFilesOf(IEnumerable<string> entries, string test)
        {
            var bad = System.IO.Path.GetInvalidFileNameChars();
            var t = (test ?? "").Trim();
            var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { t, new string(t.Select(c => bad.Contains(c) ? '_' : c).ToArray()) };
            names.Remove("");
            return entries.Where(e =>
            {
                var name = System.IO.Path.GetFileName((e ?? "").TrimEnd('\\', '/'));
                return names.Contains(name) || names.Contains(System.IO.Path.GetFileNameWithoutExtension(name)) ||
                       names.Any(n => name.Equals(n + "_files", StringComparison.OrdinalIgnoreCase));
            }).ToList();
        }

        public static string StepLine(int index, string step) => "@ " + index + " " + OneLine(step);

        public static string DoneLine(int index, string result, double seconds, string note) =>
            "= " + index + " " + result + " " + seconds.ToString("0.0", CultureInfo.InvariantCulture) + " " + OneLine(note);

        private static string OneLine(string s) => (s ?? "").Replace("\r", " ").Replace("\n", " ").Trim();

        /// <summary>Строка программы: '@' — шаг, '=' — итог NWF, ' ' — просто в журнал.</summary>
        public static char Parse(string line, out int index, out string result, out double seconds, out string text)
        {
            index = -1;
            result = null;
            seconds = 0;
            text = line ?? "";
            if (text.Length < 4 || text[1] != ' ' || text[0] != '@' && text[0] != '=') return ' ';
            var parts = text.Split(new[] { ' ' }, text[0] == '@' ? 3 : 5);
            if (parts.Length < 2 || !int.TryParse(parts[1], out index)) return ' ';
            if (text[0] == '@')
            {
                text = parts.Length > 2 ? parts[2] : "";
                return '@';
            }
            if (parts.Length < 4 || !double.TryParse(parts[3], NumberStyles.Float, CultureInfo.InvariantCulture, out seconds))
            {
                index = -1;
                return ' ';
            }
            result = parts[2];
            text = parts.Length > 4 ? parts[4] : "";
            return '=';
        }

        /// <summary>
        /// Какой Navisworks: сначала 2023 (NWC компании — из экспортёра 2023), потом новее; Manage, затем Simulate. Нет — null.
        /// </summary>
        public static string FindNavisworks(string programFiles, Func<string, bool> fileExists)
        {
            foreach (var year in new[] { 2023, 2024, 2025, 2026, 2027 })
                foreach (var edition in new[] { "Manage", "Simulate" })
                {
                    var dir = Path.Combine(programFiles, "Autodesk", "Navisworks " + edition + " " + year);
                    if (fileExists(Path.Combine(dir, "Autodesk.Navisworks.Automation.dll")) && fileExists(Path.Combine(dir, "Roamer.exe"))) return dir;
                }
            return null;
        }

        /// <summary>
        /// Постоянная NWF: что добавить. inside — NWC, которые уже в NWF; wanted — NWC строки (есть на диске). append — нет в NWF;
        /// elsewhere — в NWF NWC с тем же именем из другой папки (прежняя убирается, эта добавляется — 19.11.2026); extra — в NWF есть,
        /// а у строки нет (не убирается: в ней — результаты проверок; руками).
        /// </summary>
        public static void Diff(IEnumerable<string> inside, IEnumerable<string> wanted, out List<string> append, out List<string> elsewhere,
            out List<string> extra)
        {
            var have = inside.Where(p => !string.IsNullOrWhiteSpace(p)).ToList();
            var want = wanted.Where(p => !string.IsNullOrWhiteSpace(p)).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
            append = new List<string>();
            elsewhere = new List<string>();
            foreach (var w in want)
            {
                if (have.Any(h => Same(h, w))) continue;
                if (have.Any(h => string.Equals(Path.GetFileName(h), Path.GetFileName(w), StringComparison.OrdinalIgnoreCase))) elsewhere.Add(w);
                else append.Add(w);
            }
            extra = have.Where(h => !want.Any(w => Same(h, w) || string.Equals(Path.GetFileName(h), Path.GetFileName(w), StringComparison.OrdinalIgnoreCase)))
                .ToList();
        }

        private static bool Same(string a, string b) =>
            string.Equals(Norm(a), Norm(b), StringComparison.OrdinalIgnoreCase);

        private static string Norm(string p) => (p ?? "").Trim().Replace('/', '\\').TrimEnd('\\');

        public static void Write<T>(string path, T value)
        {
            Directory.CreateDirectory(Path.GetDirectoryName(path));
            using (var s = File.Create(path))
                new DataContractJsonSerializer(typeof(T)).WriteObject(s, value);
        }

        public static T Read<T>(string path) where T : class
        {
            using (var s = File.OpenRead(path))
                return (T)new DataContractJsonSerializer(typeof(T)).ReadObject(s);
        }
    }
}
