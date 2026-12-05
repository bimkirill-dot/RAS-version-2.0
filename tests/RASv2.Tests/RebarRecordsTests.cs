using System;
using System.Collections.Generic;
using System.Linq;
using RASv2.RebarRecords.Logic;

namespace RASv2.Tests
{
    /// <summary>RAS-Rebar Records: файл записей (формат отдельной dll), дополнение, имя файла, поиск и порядок видов, ползунок.</summary>
    internal static class RebarRecordsTests
    {
        private static KeyValuePair<string, Action> Case(string name, Action body) => new KeyValuePair<string, Action>(name, body);

        private static void Check(bool condition, string what) => Program.Check(condition, what);

        private static SavedRecord Rec(string view, string bar, string mode = "All", bool visible = false, List<int> hidden = null) =>
            new SavedRecord
            {
                ViewId = 100, ViewUid = view, ViewName = "Вид " + view, RebarId = 200, RebarUid = bar, Mode = mode, Visible = visible,
                HiddenBars = hidden
            };

        public static IEnumerable<KeyValuePair<string, Action>> All()
        {
            yield return Case("файл отдельной dll читается", () =>
            {
                var lines = new[]
                {
                    "# Очистка записей арматуры: записи «вида представления» до очистки",
                    "# модель: RSN://srv/Проект/Тест_Зеркало_5.rvt",
                    "# 05.12.2026 18:00:00, ivanov",
                    "# вид (код)\tвид (UniqueId)\tвид\tстержень (код)\tстержень (UniqueId)\tрежим\tвиден\tскрытые стержни набора",
                    "123\tv-1\tПлан 1\t456\tr-1\tSelect\t0\t1,3",
                    "124\tv-2\tПлан 2\t457\tr-2\tSelect\t1\t",
                    "125\tv-3\tПлан 3\t458\tr-3\tFirstLast\t0\t",
                    "мусор",
                    "x\tv\tв\t1\tr\tAll\t0\t"
                };
                var r = RecordsFile.Parse(lines);
                Check(r.Count == 3, "записей 3: " + r.Count);
                Check(r[0].ViewId == 123 && r[0].RebarId == 456 && r[0].Mode == "Select" && !r[0].Visible &&
                      r[0].HiddenBars.SequenceEqual(new[] { 1, 3 }), "первая — «Выбранные», скрыты 1 и 3");
                Check(r[1].Visible && r[1].HiddenBars != null && r[1].HiddenBars.Count == 0, "«Выбранные» без скрытых — пустой список");
                Check(r[2].HiddenBars == null && r[2].Key == "v-3|r-3", "не «Выбранные» — без списка; ключ по UniqueId");
                Check(RecordsFile.Model(lines) == "RSN://srv/Проект/Тест_Зеркало_5.rvt", "модель из заголовка");
            });

            yield return Case("записать и прочитать — то же", () =>
            {
                var src = new List<SavedRecord> { Rec("v", "a", "Select", true, new List<int> { 2 }), Rec("v", "b", "Middle") };
                var text = RecordsFile.Format(@"C:\М\Модель.rvt", new DateTime(2026, 12, 5, 18, 1, 2), "user", src, 4);
                var lines = text.Split(new[] { "\r\n", "\n" }, StringSplitOptions.None);
                Check(lines[2] == "# 05.12.2026 18:01:02, user; дополнен — прежних записей 4", "строка даты: " + lines[2]);
                var back = RecordsFile.Parse(lines);
                Check(back.Count == 2 && back[0].Mode == "Select" && back[0].Visible && back[0].HiddenBars.SequenceEqual(new[] { 2 }) &&
                      back[1].Mode == "Middle" && back[1].HiddenBars == null, "записи те же");
                Check(RecordsFile.SameModel(RecordsFile.Model(lines), @"c:\м\модель.rvt "), "та же модель — без учёта регистра");
                Check(!RecordsFile.SameModel(null, @"C:\М\Модель.rvt"), "без строки «модель:» — не та");
            });

            yield return Case("дополнение: новые заменяют прежние того же «вид + стержень»", () =>
            {
                var old = new List<SavedRecord> { Rec("v1", "a", "All"), Rec("v1", "b", "First"), Rec("v2", "a", "Last") };
                var fresh = new List<SavedRecord> { Rec("v1", "a", "Middle") };
                var all = RecordsFile.Merge(old, fresh, out var kept);
                Check(kept == 2 && all.Count == 3, "прежних осталось 2: " + kept);
                Check(all.Single(x => x.Key == "v1|a").Mode == "Middle", "запись v1|a — новая");
                Check(all.Last().Key == "v1|a", "прежние впереди");
                RecordsFile.Merge(null, fresh, out kept);
                Check(kept == 0, "файла не было — прежних 0");
            });

            yield return Case("имя файла записей — как у файла Revit", () =>
            {
                Check(RecordsFile.DefaultFileName("RSN://srv/Проект/Тест_Зеркало_5.rvt", "x") == "Тест_Зеркало_5.txt", "RSN");
                Check(RecordsFile.DefaultFileName(@"D:\Модели\Корпус 1.RVT", "x") == "Корпус 1.txt", "диск");
                Check(RecordsFile.DefaultFileName("", "Проект1") == "Проект1.txt", "не сохранена — по заголовку");
                Check(RecordsFile.DefaultFileName(null, null) == "Записи арматуры.txt", "ничего нет");
            });

            yield return Case("поиск видов и порядок с числами", () =>
            {
                Check(ViewSearch.Matches("План СЖм-10 на отм. +4.100", "сжм 4.1"), "все слова, без регистра");
                Check(!ViewSearch.Matches("План СЖм-10", "сжм разрез"), "нет одного слова — не подходит");
                Check(ViewSearch.Matches("План", "  "), "пустой поиск — все");
                var names = new[] { "СЖм-10", "СЖм-2", "сжм-1", "СЖм-02а" }.OrderBy(x => x, NaturalComparer.Instance).ToList();
                Check(string.Join(" ", names) == "сжм-1 СЖм-2 СЖм-02а СЖм-10", "порядок: " + string.Join(" ", names));
            });

            yield return Case("ползунок не короче наименьшего", () =>
            {
                // 1500 видов, видно 30, дорожка 600: обычный ползунок — 11.8 точки
                var vp = ThumbMath.Viewport(30, 1470, 0, 600, 32);
                Check(Math.Abs(600 * vp / (1470 + vp) - 32) < 1e-9, "длина ровно 32");
                Check(ThumbMath.Viewport(300, 600, 0, 600, 32) == 300, "длинный — как есть");
                Check(ThumbMath.Viewport(30, 0, 0, 600, 32) == 30, "прокручивать нечего — как есть");
                Check(ThumbMath.Viewport(30, 1470, 0, 50, 32) == 30, "дорожка короткая — как есть");
            });
        }
    }
}
