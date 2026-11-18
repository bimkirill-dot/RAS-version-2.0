using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.Serialization;
using System.Runtime.Serialization.Json;
using System.Text;
using System.Xml.Linq;

namespace RASv2.ClashAnalysis.Logic
{
    /// <summary>Расписание одной строки на этом компьютере: что уже обработано, чем кончился последний запуск по расписанию.</summary>
    [DataContract]
    public sealed class ScheduleEntry
    {
        /// <summary>Строка: задача (место в хранилище) и путь названий до строки.</summary>
        [DataMember(Order = 1)] public string Key { get; set; }
        /// <summary>Расписание, по которому считалось (ExportSchedule.Signature): другое — пропуски заново не ищутся.</summary>
        [DataMember(Order = 2)] public string Signature { get; set; }
        /// <summary>Запуски до этого времени включительно обработаны: выполнены, «Не выполнять» или ещё не наступили, когда задали.</summary>
        [DataMember(Order = 3)] public DateTime Handled { get; set; }
        /// <summary>Название для окон («Арман Кала › S01_ВК»).</summary>
        [DataMember(Order = 4, EmitDefaultValue = false)] public string Name { get; set; }
        // последний запуск по расписанию
        [DataMember(Order = 5, EmitDefaultValue = false)] public DateTime? RunAt { get; set; }
        [DataMember(Order = 6, EmitDefaultValue = false)] public DateTime? DoneAt { get; set; }
        [DataMember(Order = 7)] public int Done { get; set; }
        [DataMember(Order = 8)] public int Errors { get; set; }
        [DataMember(Order = 9, EmitDefaultValue = false)] public string Journal { get; set; }
        /// <summary>Что сказать человеку: «нечего выгружать: …», «проверки не заменены: …».</summary>
        [DataMember(Order = 10, EmitDefaultValue = false)] public List<string> Notes { get; set; }
        /// <summary>Итог показан (уведомлением или окном при запуске Revit).</summary>
        [DataMember(Order = 11)] public bool Notified { get; set; }
    }

    [DataContract]
    public sealed class ScheduleFile
    {
        [DataMember(Order = 1)] public List<ScheduleEntry> Entries { get; set; } = new List<ScheduleEntry>();
    }

    /// <summary>Строка с расписанием, у которой пора запускать: «запустить» (время пришло) или «пропущена» (время давно прошло).</summary>
    public sealed class ScheduleDue
    {
        public ExportTask Owner;
        public ScheduleEntry Entry;
        public DateTime At;
        public bool Missed;
    }

    /// <summary>
    /// Учёт расписаний на этом компьютере (задачи у каждого свои, 08.11.2026): %LocalAppData%\RAS_v_2.0\RAS-Clash Analysis\Расписание.json.
    /// Строки с расписанием — те, у кого оно своё (у подзадачи без своего — от задачи: она входит в запуск задачи). Пропущенный запуск
    /// сам не выполняется — окно при запуске Revit: «Выполнить сейчас» / «Не выполнять» (разработчик, 18.11.2026). Без Revit API.
    /// </summary>
    public static class ScheduleBook
    {
        /// <summary>Сколько после назначенного времени запуск ещё «вовремя»: Revit по расписанию открывается минуту-две.</summary>
        public static readonly TimeSpan Grace = TimeSpan.FromMinutes(60);

        /// <summary>Переменная окружения Revit, запущенного планировщиком Windows.</summary>
        public const string EnvVar = "RAS_SCHEDULE";

        public static string FilePath => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "RAS_v_2.0", "RAS-Clash Analysis", "Расписание.json");

        public static string KeyOf(ExportTask task)
        {
            var root = ExportNodes.Root(task);
            var names = new List<string>();
            for (var t = task; t != null; t = t.Parent) names.Insert(0, t.Name);
            return (root.StoreId ?? "") + "/" + string.Join("/", names);
        }

        public static string NameOf(ExportTask task)
        {
            var names = new List<string>();
            for (var t = task; t != null; t = t.Parent) names.Insert(0, t.Name);
            return string.Join(" › ", names);
        }

        /// <summary>Строки со своим расписанием — по порядку дерева.</summary>
        public static List<ExportTask> Owners(IEnumerable<ExportTask> roots) =>
            roots.SelectMany(r => r.Self()).Where(t => t.Settings.Schedule != null).ToList();

        /// <summary>
        /// Что запускает расписание строки: сама строка, кроме подзадач со своим расписанием (они — по своему) и снятых галочкой. Нет
        /// таких подзадач — одна строка (как ▷); есть — её части «вместе».
        /// </summary>
        public static List<ExportTask> Parts(ExportTask owner)
        {
            if (!owner.Active().Any(t => t != owner && t.Settings.Schedule != null)) return new List<ExportTask> { owner };
            var parts = new List<ExportTask>();
            foreach (var c in owner.Children.Where(c => !c.Settings.Skipped && c.Settings.Schedule == null))
                parts.AddRange(Parts(c));
            return parts;
        }

        /// <summary>Записи — по строкам с расписанием: новая или расписание изменилось — считать с этого момента (без «пропущенных» в прошлом).</summary>
        public static void Sync(ScheduleFile file, IEnumerable<ExportTask> roots, DateTime now)
        {
            var owners = Owners(roots);
            // строку удалили, переименовали, сняли расписание — запись больше не нужна (непоказанный итог — дождётся показа)
            var keys = new HashSet<string>(owners.Select(KeyOf));
            file.Entries.RemoveAll(e => !keys.Contains(e.Key) && e.Notified);
            foreach (var owner in owners)
            {
                var key = KeyOf(owner);
                var s = owner.Settings.Schedule;
                var e = file.Entries.FirstOrDefault(x => x.Key == key);
                if (e == null) file.Entries.Add(e = new ScheduleEntry { Key = key, Notified = true });
                e.Name = NameOf(owner);
                if (e.Signature == s.Signature) continue;
                e.Signature = s.Signature;
                e.Handled = now;
            }
        }

        public static ScheduleEntry EntryOf(ScheduleFile file, ExportTask owner) => file.Entries.FirstOrDefault(x => x.Key == KeyOf(owner));

        /// <summary>
        /// Что пора: у каждой включённой строки — последний необработанный запуск до now; не позже Grace — запустить, раньше — пропущен.
        /// Записи — после Sync.
        /// </summary>
        public static List<ScheduleDue> Due(ScheduleFile file, IEnumerable<ExportTask> roots, DateTime now)
        {
            var due = new List<ScheduleDue>();
            foreach (var owner in Owners(roots))
            {
                var s = owner.Settings.Schedule;
                var e = EntryOf(file, owner);
                if (!s.On || e == null) continue;
                var at = s.LastBetween(e.Handled, now);
                if (at == null) continue;
                due.Add(new ScheduleDue { Owner = owner, Entry = e, At = at.Value, Missed = now - at.Value > Grace });
            }
            return due;
        }

        /// <summary>Ближайший запуск строки (после обработанного); выключено или запусков больше нет — null.</summary>
        public static DateTime? NextOf(ScheduleFile file, ExportTask owner, DateTime now)
        {
            var s = owner.Settings.Schedule;
            if (s == null || !s.On) return null;
            var e = EntryOf(file, owner);
            var from = e != null && e.Handled > now ? e.Handled : now;
            return s.NextAfter(from);
        }

        /// <summary>Когда разбудить Windows: ближайший запуск всех строк; нечего — null (запись в планировщике убирается).</summary>
        public static DateTime? Wake(ScheduleFile file, IEnumerable<ExportTask> roots, DateTime now) =>
            Owners(roots).Select(o => NextOf(file, o, now)).Where(t => t != null).Min();

        /// <summary>Пропущен (время давно прошло, не обработан) — для списка задач.</summary>
        public static DateTime? MissedOf(ScheduleFile file, ExportTask owner, DateTime now)
        {
            var s = owner.Settings.Schedule;
            var e = EntryOf(file, owner);
            if (s == null || !s.On || e == null || e.Signature != s.Signature) return null;
            var at = s.LastBetween(e.Handled, now);
            return at != null && now - at.Value > Grace ? at : null;
        }

        // ── файл ──

        public static ScheduleFile Load(string path = null)
        {
            try
            {
                var file = path ?? FilePath;
                if (!File.Exists(file)) return new ScheduleFile();
                using (var stream = File.OpenRead(file))
                    return (ScheduleFile)new DataContractJsonSerializer(typeof(ScheduleFile)).ReadObject(stream) ?? new ScheduleFile();
            }
            catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException || ex is SerializationException)
            {
                return new ScheduleFile();
            }
        }

        /// <summary>Через временный файл: два Revit (свой и запущенный по расписанию) не оставят половину.</summary>
        public static void Save(ScheduleFile file, string path = null)
        {
            var target = path ?? FilePath;
            Directory.CreateDirectory(Path.GetDirectoryName(target));
            var tmp = target + "." + Guid.NewGuid().ToString("N").Substring(0, 6) + ".tmp";
            using (var stream = File.Create(tmp))
                new DataContractJsonSerializer(typeof(ScheduleFile)).WriteObject(stream, file);
            if (File.Exists(target)) File.Replace(tmp, target, null);
            else File.Move(tmp, target);
        }

        // ── планировщик Windows ──

        /// <summary>Имя записи в планировщике Windows.</summary>
        public const string TaskName = "RAS_v_2.0 Менеджер задач";

        /// <summary>
        /// Задание планировщику (XML, schtasks /XML): один раз в when — Revit свёрнутым, с переменной RAS_SCHEDULE; только когда
        /// человек вошёл в Windows (без пароля и прав администратора); пропущенное время само не запускается (StartWhenAvailable — нет).
        /// </summary>
        public static string TaskXml(DateTime when, string revitExe, string user)
        {
            XNamespace ns = "http://schemas.microsoft.com/windows/2004/02/mit/task";
            var doc = new XDocument(new XDeclaration("1.0", "UTF-16", null),
                new XElement(ns + "Task", new XAttribute("version", "1.2"),
                    new XElement(ns + "RegistrationInfo",
                        new XElement(ns + "Description", "RAS v. 2.0 — «Менеджер задач»: выгрузка по расписанию. Меняется плагином сам — руками не править.")),
                    new XElement(ns + "Triggers",
                        new XElement(ns + "TimeTrigger",
                            new XElement(ns + "StartBoundary", when.ToString("yyyy-MM-ddTHH:mm:ss", System.Globalization.CultureInfo.InvariantCulture)),
                            new XElement(ns + "Enabled", "true"))),
                    new XElement(ns + "Principals",
                        new XElement(ns + "Principal", new XAttribute("id", "Author"),
                            new XElement(ns + "UserId", user),
                            new XElement(ns + "LogonType", "InteractiveToken"),
                            new XElement(ns + "RunLevel", "LeastPrivilege"))),
                    new XElement(ns + "Settings",
                        new XElement(ns + "MultipleInstancesPolicy", "IgnoreNew"),
                        new XElement(ns + "DisallowStartIfOnBatteries", "false"),
                        new XElement(ns + "StopIfGoingOnBatteries", "false"),
                        new XElement(ns + "StartWhenAvailable", "false"),
                        new XElement(ns + "ExecutionTimeLimit", "PT0S"),
                        new XElement(ns + "Enabled", "true")),
                    new XElement(ns + "Actions", new XAttribute("Context", "Author"),
                        new XElement(ns + "Exec",
                            new XElement(ns + "Command", "cmd.exe"),
                            new XElement(ns + "Arguments", $"/c set {EnvVar}=1&& start \"\" /min \"{revitExe}\" /nosplash")))));
            var sb = new StringBuilder();
            using (var w = new Utf16Writer(sb)) doc.Save(w);
            return sb.ToString();
        }

        private sealed class Utf16Writer : StringWriter
        {
            public Utf16Writer(StringBuilder sb) : base(sb) { }
            public override Encoding Encoding => Encoding.Unicode;
        }
    }
}
