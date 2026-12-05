using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;

namespace RASv2.RebarRecords.Logic
{
    /// <summary>
    /// Запись «вида представления» одного стержня на одном виде — строка файла записей. Режим — имя из Revit
    /// (RebarPresentationMode: All, First, Last, FirstLast, Middle, Select); логика без Revit API.
    /// </summary>
    public sealed class SavedRecord
    {
        public long ViewId, RebarId;
        public string ViewUid, ViewName, RebarUid, Mode;
        /// <summary>Стержень был виден на виде при подсчёте.</summary>
        public bool Visible;
        /// <summary>Для режима «Выбранные» (Select) — номера скрытых стержней набора; иначе null.</summary>
        public List<int> HiddenBars;

        /// <summary>Вид и стержень — по постоянным кодам (UniqueId): номера элементов в другой копии модели другие.</summary>
        public string Key => ViewUid + "|" + RebarUid;
    }

    /// <summary>
    /// Файл записей: все записи до очистки — чтобы их можно было вернуть («Восстановить»). Формат — как у отдельной
    /// dll «Очистка записей арматуры» (D:\Code\Revit — записи вида представления арматуры): файлы, сохранённые ею,
    /// читаются модулем. Строки «#» — заголовок, дальше — по строке на запись, поля через табуляцию.
    /// </summary>
    public static class RecordsFile
    {
        public const string Title = "Очистка записей арматуры";
        private const string ModelLine = "# модель: ";

        public static string Format(string modelPath, DateTime when, string user, IEnumerable<SavedRecord> records, int kept)
        {
            var sb = new StringBuilder();
            sb.AppendLine($"# {Title}: записи «вида представления» до очистки");
            sb.AppendLine(ModelLine + modelPath);
            sb.AppendLine($"# {when.ToString("dd.MM.yyyy HH:mm:ss", CultureInfo.InvariantCulture)}, {user}" +
                          (kept > 0 ? $"; дополнен — прежних записей {kept}" : ""));
            sb.AppendLine("# вид (код)\tвид (UniqueId)\tвид\tстержень (код)\tстержень (UniqueId)\tрежим\tвиден\tскрытые стержни набора");
            foreach (var x in records)
                sb.AppendLine(string.Join("\t", x.ViewId, x.ViewUid, x.ViewName, x.RebarId, x.RebarUid, x.Mode, x.Visible ? 1 : 0,
                    x.HiddenBars == null ? "" : string.Join(",", x.HiddenBars)));
            return sb.ToString();
        }

        /// <summary>Записи из строк файла; строки «#» и непонятные — пропускаются.</summary>
        public static List<SavedRecord> Parse(IEnumerable<string> lines)
        {
            var res = new List<SavedRecord>();
            foreach (var line in lines)
            {
                if (string.IsNullOrEmpty(line) || line.StartsWith("#")) continue;
                var f = line.Split('\t');
                if (f.Length < 8 || !long.TryParse(f[0], out var vid) || !long.TryParse(f[3], out var rid) || f[5].Length == 0) continue;
                List<int> hidden = null;
                if (f[7].Length > 0)
                {
                    hidden = new List<int>();
                    foreach (var part in f[7].Split(','))
                        if (int.TryParse(part, out var i)) hidden.Add(i);
                }
                else if (f[5] == "Select")
                {
                    hidden = new List<int>(); // «Выбранные», и скрытых нет
                }
                res.Add(new SavedRecord
                {
                    ViewId = vid, ViewUid = f[1], ViewName = f[2], RebarId = rid, RebarUid = f[4], Mode = f[5], Visible = f[6] == "1",
                    HiddenBars = hidden
                });
            }
            return res;
        }

        /// <summary>Путь модели из заголовка файла («# модель: …»); нет — null.</summary>
        public static string Model(IEnumerable<string> lines)
        {
            var line = lines.Take(5).FirstOrDefault(l => l.StartsWith(ModelLine));
            return line?.Substring(ModelLine.Length).Trim();
        }

        public static bool SameModel(string fileModel, string modelPath) =>
            fileModel != null && string.Equals(fileModel, (modelPath ?? "").Trim(), StringComparison.OrdinalIgnoreCase);

        /// <summary>
        /// Дополнить файл: записи этого подсчёта заменяют прежние для тех же «вид + стержень», остальные прежние (снятые
        /// прошлыми очистками) остаются — впереди. kept — сколько прежних осталось.
        /// </summary>
        public static List<SavedRecord> Merge(IEnumerable<SavedRecord> old, IList<SavedRecord> fresh, out int kept)
        {
            var keys = new HashSet<string>(fresh.Select(x => x.Key));
            var left = (old ?? Enumerable.Empty<SavedRecord>()).Where(x => !keys.Contains(x.Key)).ToList();
            kept = left.Count;
            return left.Concat(fresh).ToList();
        }

        /// <summary>Имя файла записей по умолчанию — как у файла Revit («RSN://сервер/папка/Модель.rvt» → «Модель.txt»).</summary>
        public static string DefaultFileName(string modelPath, string title)
        {
            var name = "";
            if (!string.IsNullOrWhiteSpace(modelPath))
            {
                var p = modelPath.Replace('/', '\\').TrimEnd('\\');
                var cut = p.LastIndexOf('\\');
                name = cut >= 0 ? p.Substring(cut + 1) : p;
                if (name.EndsWith(".rvt", StringComparison.OrdinalIgnoreCase)) name = name.Substring(0, name.Length - 4);
            }
            if (string.IsNullOrWhiteSpace(name)) name = title ?? "";
            name = string.Concat(name.Split(Path.GetInvalidFileNameChars())).Trim();
            return (name.Length == 0 ? "Записи арматуры" : name) + ".txt";
        }
    }

    /// <summary>Поиск в «Выборе видов»: по части названия, без учёта регистра; несколько слов — все должны встретиться.</summary>
    public static class ViewSearch
    {
        public static bool Matches(string name, string query)
        {
            var words = (query ?? "").Split(new[] { ' ' }, StringSplitOptions.RemoveEmptyEntries);
            return words.All(w => (name ?? "").IndexOf(w, StringComparison.CurrentCultureIgnoreCase) >= 0);
        }
    }

    /// <summary>Сравнение названий с числами по-человечески: «СЖм-2» раньше «СЖм-10».</summary>
    public sealed class NaturalComparer : IComparer<string>
    {
        public static readonly NaturalComparer Instance = new NaturalComparer();

        public int Compare(string a, string b)
        {
            a = a ?? "";
            b = b ?? "";
            int i = 0, j = 0;
            while (i < a.Length && j < b.Length)
            {
                if (char.IsDigit(a[i]) && char.IsDigit(b[j]))
                {
                    int si = i, sj = j;
                    while (i < a.Length && char.IsDigit(a[i])) i++;
                    while (j < b.Length && char.IsDigit(b[j])) j++;
                    var na = a.Substring(si, i - si).TrimStart('0');
                    var nb = b.Substring(sj, j - sj).TrimStart('0');
                    if (na.Length != nb.Length) return na.Length.CompareTo(nb.Length);
                    var c = string.CompareOrdinal(na, nb);
                    if (c != 0) return c;
                }
                else
                {
                    var c = string.Compare(a[i].ToString(), b[j].ToString(), StringComparison.CurrentCultureIgnoreCase);
                    if (c != 0) return c;
                    i++;
                    j++;
                }
            }
            return (a.Length - i).CompareTo(b.Length - j);
        }
    }

    /// <summary>
    /// Длина ползунка полосы прокрутки — не меньше заданной: в списке на 1500 видов WPF делает его в несколько точек
    /// (разработчик 05.12.2026: «обрубыш»). Длина = len · vp / (range + vp); короче min — vp, при котором ровно min.
    /// </summary>
    public static class ThumbMath
    {
        public static double Viewport(double viewport, double maximum, double minimum, double trackLength, double minThumb)
        {
            var range = maximum - minimum;
            if (range <= 0 || trackLength <= minThumb * 2 || double.IsNaN(viewport)) return viewport;
            return trackLength * viewport / (range + viewport) >= minThumb ? viewport : minThumb * range / (trackLength - minThumb);
        }
    }
}
