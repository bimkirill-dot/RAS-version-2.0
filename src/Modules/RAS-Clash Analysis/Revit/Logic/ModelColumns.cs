using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;

namespace RASv2.ClashAnalysis.Logic
{
    /// <summary>
    /// Ширины столбцов таблицы моделей «Менеджера задач» — меняются мышью за границу в шапке (разработчик, 18.11.2026). Свои у
    /// компьютера (%LocalAppData%), одни на все задачи. «Модель», «Имя NWC» и «Путь» делят остаток ширины (доля к «Модели» — у неё 1):
    /// так таблица и на узкой панели, и на широкой; «Блок», «Подзадача», «Изменена» — в точках.
    /// </summary>
    public sealed class ModelColumns
    {
        /// <summary>Уже нельзя — столбец не должен пропасть совсем.</summary>
        public const double Min = 40;

        public const string Name = "Name", Nwc = "Nwc", Path = "Path", Block = "Block", Sub = "Sub", Date = "Date";

        /// <summary>Делят остаток ширины.</summary>
        public static readonly string[] Stars = { Name, Nwc, Path };

        private static readonly Dictionary<string, double> Defaults = new Dictionary<string, double>
        {
            [Name] = 1, [Nwc] = 2.0 / 3, [Path] = 2.0 / 3, [Block] = 46, [Sub] = 84, [Date] = 112,
        };

        private readonly Dictionary<string, double> _w = new Dictionary<string, double>(Defaults);

        public static bool IsStar(string key) => Stars.Contains(key);

        /// <summary>Доля (у «Модели», «Имени NWC», «Пути») или точки.</summary>
        public double this[string key] => _w[key];

        public ModelColumns Clone()
        {
            var c = new ModelColumns();
            foreach (var p in _w) c._w[p.Key] = p.Value;
            return c;
        }

        /// <summary>Двойной щелчок по границе — столбец как было.</summary>
        public void Reset(string key)
        {
            if (Defaults.ContainsKey(key) && key != Name) _w[key] = Defaults[key];
        }

        /// <summary>
        /// Протянуть правую границу столбца на <paramref name="d"/> точек. <paramref name="px"/> — нынешние ширины видимых столбцов на
        /// экране (скрытых в нём нет). Шире становится сам столбец; место берётся у резиновых («Модель», «Имя NWC», «Путь»), у резинового
        /// — у остальных резиновых поровну их ширине; никто не уже <see cref="Min"/>.
        /// </summary>
        public void Drag(string key, double d, IDictionary<string, double> px)
        {
            if (!px.ContainsKey(key) || !Defaults.ContainsKey(key)) return;
            var stars = Stars.Where(px.ContainsKey).ToList();
            var space = stars.Sum(k => px[k]);
            if (!IsStar(key))
            {
                var spare = Math.Max(0, space - Min * stars.Count);
                _w[key] = Clamp(px[key] + d, Min, px[key] + spare);
                return;
            }
            var others = stars.Where(k => k != key).ToList();
            if (others.Count == 0) return; // единственный резиновый — ему и так всё, что осталось
            var now = Clamp(px[key] + d, Min, Math.Max(Min, space - Min * others.Count));
            var rest = space - now;
            var othersNow = others.Sum(k => px[k]);
            var widths = new Dictionary<string, double> { [key] = now };
            foreach (var k in others) widths[k] = othersNow > 0 ? px[k] / othersNow * rest : rest / others.Count;
            // доли — к «Модели»; у скрытого «Пути» доля прежняя
            var name = widths[Name];
            if (name <= 0) return;
            foreach (var k in stars) _w[k] = k == Name ? 1 : widths[k] / name;
        }

        private static double Clamp(double v, double min, double max) => v < min ? min : v > max ? max : v;

        /// <summary>«Name=1;Nwc=0.67;…» — непонятное и не больше нуля пропускается (остаётся как было).</summary>
        public static ModelColumns Parse(string text)
        {
            var c = new ModelColumns();
            foreach (var part in (text ?? "").Split(new[] { ';', '\n', '\r' }, StringSplitOptions.RemoveEmptyEntries))
            {
                var eq = part.IndexOf('=');
                if (eq <= 0) continue;
                var key = part.Substring(0, eq).Trim();
                if (key == Name || !Defaults.ContainsKey(key)) continue;
                if (double.TryParse(part.Substring(eq + 1).Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out var v)
                    && v > 0 && v < 100000 && !double.IsNaN(v))
                    c._w[key] = IsStar(key) ? Math.Min(v, 50) : Math.Max(Min, v);
            }
            return c;
        }

        public string Format() => string.Join(";", _w.Where(p => p.Key != Name)
            .Select(p => p.Key + "=" + Math.Round(p.Value, 3).ToString(CultureInfo.InvariantCulture)));

        /// <summary>Файл этого компьютера.</summary>
        public static string SettingPath => System.IO.Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "RAS_v_2.0", "RAS-Clash Analysis", "Столбцы моделей.txt");

        /// <summary>Нет файла или не читается — как по умолчанию.</summary>
        public static ModelColumns Load(string path = null)
        {
            try
            {
                var file = path ?? SettingPath;
                return File.Exists(file) ? Parse(File.ReadAllText(file)) : new ModelColumns();
            }
            catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException)
            {
                return new ModelColumns();
            }
        }

        /// <summary>Не записалось — не беда: ширины останутся до закрытия окна.</summary>
        public void Save(string path = null)
        {
            try
            {
                var file = path ?? SettingPath;
                Directory.CreateDirectory(System.IO.Path.GetDirectoryName(file));
                File.WriteAllText(file, Format());
            }
            catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException)
            {
            }
        }
    }
}
