using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Runtime.Serialization;

namespace RASv2.ClashAnalysis.Logic
{
    /// <summary>
    /// Расписание строки «Менеджера задач» (DECISIONS.md модуля, «Расписание задач — описание до реализации», 18.11.2026): начало;
    /// повтор — не повторять (единичный запуск) или каждые N часов / дней / недель / месяцев (недели — по дням Пн–Вс, месяцы — то же
    /// число, что у начала); окончание — никогда, до даты, после N запусков. Наследуется вниз, как остальные настройки (null — от
    /// строки выше). Без Revit API.
    /// </summary>
    [DataContract]
    public sealed class ExportSchedule
    {
        public const string Hour = "час", Day = "день", Week = "неделя", Month = "месяц";
        public static readonly string[] Units = { Hour, Day, Week, Month };

        /// <summary>«Расписание включено»; снята — запуски на паузе, настройки остаются (у подзадачи — «не выполнять по расписанию»).</summary>
        [DataMember(Order = 1)] public bool On { get; set; } = true;
        /// <summary>Первый запуск — дата и время (местное).</summary>
        [DataMember(Order = 2)] public DateTime Start { get; set; }
        /// <summary>Каждые N единиц; 0 — не повторять.</summary>
        [DataMember(Order = 3)] public int Every { get; set; }
        [DataMember(Order = 4)] public string Unit { get; set; } = Week;
        /// <summary>Дни недели у «недели»: 1 — пн … 7 — вс; пусто — день недели начала.</summary>
        [DataMember(Order = 5, EmitDefaultValue = false)] public List<int> Days { get; set; }
        /// <summary>Окончание «до» — включительно, по дню.</summary>
        [DataMember(Order = 6, EmitDefaultValue = false)] public DateTime? Until { get; set; }
        /// <summary>Окончание «после N запусков»; 0 — без.</summary>
        [DataMember(Order = 7, EmitDefaultValue = false)] public int Count { get; set; }

        /// <summary>Новое: сегодня в 22:00 (прошло — завтра), каждую неделю в этот день.</summary>
        public static ExportSchedule New(DateTime now)
        {
            var start = now.Date.AddHours(22);
            if (start <= now) start = start.AddDays(1);
            return new ExportSchedule { On = true, Start = start, Every = 1, Unit = Week, Days = new List<int> { DayOf(start) } };
        }

        public ExportSchedule Clone()
        {
            var c = (ExportSchedule)MemberwiseClone();
            c.Days = Days?.ToList();
            return c;
        }

        /// <summary>Одно и то же расписание (оба null — тоже).</summary>
        public static bool Same(ExportSchedule a, ExportSchedule b) =>
            a == null || b == null ? a == null && b == null : a.Signature == b.Signature;

        /// <summary>Всё, что влияет на запуски, одной строкой: изменилось — прежние пропуски не считаются.</summary>
        public string Signature => string.Join("|", On ? "1" : "0", Start.ToString("yyyy-MM-ddTHH:mm", CultureInfo.InvariantCulture), Every,
            Unit, string.Join(",", WeekDays), Until?.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture) ?? "", Count);

        /// <summary>1 — пн … 7 — вс.</summary>
        public static int DayOf(DateTime d) => ((int)d.DayOfWeek + 6) % 7 + 1;

        /// <summary>Дни недели по порядку; не заданы — день начала.</summary>
        public List<int> WeekDays
        {
            get
            {
                var days = (Days ?? new List<int>()).Where(d => d >= 1 && d <= 7).Distinct().OrderBy(d => d).ToList();
                return days.Count > 0 ? days : new List<int> { DayOf(Start) };
            }
        }

        private static readonly DateTime Far = new DateTime(2200, 1, 1);

        /// <summary>Все запуски по порядку (с ограничением «до» и «после N»); без окончания — до 2200 года.</summary>
        public IEnumerable<DateTime> Times()
        {
            if (Start == default) yield break;
            var n = 0;
            foreach (var t in Raw())
            {
                if (t >= Far) yield break;
                if (Until != null && t.Date > Until.Value.Date) yield break;
                if (Count > 0 && n >= Count) yield break;
                n++;
                yield return t;
            }
        }

        private IEnumerable<DateTime> Raw()
        {
            if (Every <= 0)
            {
                yield return Start;
                yield break;
            }
            switch (Unit)
            {
                case Hour:
                case Day:
                    var step = Unit == Hour ? TimeSpan.FromHours(Every) : TimeSpan.FromDays(Every);
                    for (var t = Start; ; t += step) yield return t;
                case Month:
                    // от начала каждый раз: 31-е — в коротком месяце последнее число, следующий — снова 31-е
                    for (var k = 0; ; k++) yield return Start.AddMonths(k * Every);
                default:
                    var monday = Start.Date.AddDays(1 - DayOf(Start));
                    var days = WeekDays;
                    for (var w = 0; ; w++)
                    {
                        var week = monday.AddDays(7.0 * Every * w);
                        if (week >= Far) yield break;
                        foreach (var d in days)
                        {
                            var t = week.AddDays(d - 1) + Start.TimeOfDay;
                            if (t >= Start) yield return t;
                        }
                    }
            }
        }

        /// <summary>Первый запуск позже t; нет — null.</summary>
        public DateTime? NextAfter(DateTime t)
        {
            foreach (var x in Times())
                if (x > t) return x;
            return null;
        }

        /// <summary>Ближайшие n запусков позже t.</summary>
        public List<DateTime> Upcoming(DateTime t, int n) => Times().Where(x => x > t).Take(n).ToList();

        /// <summary>Последний запуск в промежутке (after, upTo]; нет — null.</summary>
        public DateTime? LastBetween(DateTime after, DateTime upTo)
        {
            DateTime? last = null;
            foreach (var x in Times())
            {
                if (x > upTo) break;
                if (x > after) last = x;
            }
            return last;
        }

        /// <summary>Что не так — для «Сохранить»; всё хорошо — null.</summary>
        public string Problem()
        {
            if (Start == default) return "Расписание: задайте дату и время начала.";
            if (Every < 0 || Every > 999) return "Расписание: «каждые» — число от 1 до 999.";
            if (Every > 0 && !Units.Contains(Unit)) return "Расписание: выберите, каждые сколько — часов, дней, недель или месяцев.";
            if (Every > 0 && Until != null && Until.Value.Date < Start.Date) return "Расписание: «до» раньше начала.";
            if (Count < 0 || Count > 99999) return "Расписание: «после … запусков» — число от 1.";
            return null;
        }

        private static readonly string[] DayNames = { "пн", "вт", "ср", "чт", "пт", "сб", "вс" };

        /// <summary>Словами: «Каждую неделю по пт в 22:00, с 21.11.2026, без окончания».</summary>
        public string Describe()
        {
            var time = Start.ToString("HH:mm", CultureInfo.InvariantCulture);
            var date = Start.ToString("dd.MM.yyyy", CultureInfo.InvariantCulture);
            if (Every <= 0) return $"Один раз — {date} в {time}";
            string head;
            switch (Unit)
            {
                case Hour:
                    head = (Every == 1 ? "Каждый час" : $"Каждые {Every} {ExportTask.Word(Every, "час", "часа", "часов")}") + $", с {date} {time}";
                    break;
                case Day:
                    head = (Every == 1 ? "Каждый день" : $"Каждые {Every} {ExportTask.Word(Every, "день", "дня", "дней")}") + $" в {time}, с {date}";
                    break;
                case Month:
                    head = (Every == 1 ? "Каждый месяц" : $"Каждые {Every} {ExportTask.Word(Every, "месяц", "месяца", "месяцев")}") +
                           $" {Start.Day}-го числа в {time}, с {date}";
                    break;
                default:
                    head = (Every == 1 ? "Каждую неделю" : $"Каждые {Every} {ExportTask.Word(Every, "неделю", "недели", "недель")}") +
                           " по " + string.Join(", ", WeekDays.Select(d => DayNames[d - 1])) + $" в {time}, с {date}";
                    break;
            }
            var end = Until != null ? ", до " + Until.Value.ToString("dd.MM.yyyy", CultureInfo.InvariantCulture)
                : Count > 0 ? $", {Count} {ExportTask.Word(Count, "запуск", "запуска", "запусков")}" : ", без окончания";
            return head + end;
        }

        /// <summary>Коротко для списка задач: в ближайшие 6 дней — «пт 22:00», сегодня — «сегодня 22:00», дальше — «05.12».</summary>
        public static string Short(DateTime when, DateTime now)
        {
            var days = (when.Date - now.Date).TotalDays;
            var time = when.ToString("HH:mm", CultureInfo.InvariantCulture);
            if (days <= 0) return "сегодня " + time;
            if (days <= 6) return DayNames[DayOf(when) - 1] + " " + time;
            return when.ToString(when.Year == now.Year ? "dd.MM" : "dd.MM.yy", CultureInfo.InvariantCulture);
        }

        /// <summary>«пт 21.11 22:00» — для «Ближайшие» и подсказок.</summary>
        public static string Full(DateTime when) =>
            DayNames[DayOf(when) - 1] + " " + when.ToString("dd.MM HH:mm", CultureInfo.InvariantCulture);
    }
}
