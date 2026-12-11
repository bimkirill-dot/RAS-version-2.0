using System;
using System.Collections.Generic;
using System.Linq;
using RASv2.BlockMirrorRotation.Logic;

namespace RASv2.Tests
{
    /// <summary>RAS-Block Mirror Rotation: отражение по точкам, имена осей, кружки, нулевые сегменты размеров.</summary>
    internal static class BlockMirrorTests
    {
        private static KeyValuePair<string, Action> Case(string name, Action body) => new KeyValuePair<string, Action>(name, body);

        private static void Check(bool condition, string what) => Program.Check(condition, what);

        private static bool Near(double a, double b, double eps = 1e-6) => Math.Abs(a - b) < eps;

        private static List<PointPair> Pairs(Func<double, double, (double, double)> f, params (double x, double y)[] points) =>
            points.Select(p =>
            {
                var (tx, ty) = f(p.x, p.y);
                return new PointPair(p.x, p.y, tx, ty);
            }).ToList();

        private static readonly (double, double)[] Block = { (1000, 2000), (1060, 2000), (1060, 2045), (1000, 2045), (1030, 2020) };

        public static IEnumerable<KeyValuePair<string, Action>> All()
        {
            yield return Case("отражение лево ↔ право относительно оси x = 50 находится по точкам", () =>
            {
                var t = PlanTransform.Fit(Pairs((x, y) => (100 - x, y), Block));
                Check(t != null && t.IsMirror() && t.Residual < 1e-6, "не отражение: " + t?.Determinant + ", " + t?.Residual);
                t.Apply(10, 7, out var x2, out var y2);
                Check(Near(x2, 90) && Near(y2, 7), $"10,7 → {x2},{y2}");
            });
            yield return Case("отражение по наклонной оси (северо-восток) — тоже отражение", () =>
            {
                var t = PlanTransform.Fit(Pairs((x, y) => (y + 5, x - 5), Block));
                Check(t != null && t.IsMirror() && t.Residual < 1e-6, "не отражение");
            });
            yield return Case("ничего не поменялось — тождество, не отражение", () =>
            {
                var t = PlanTransform.Fit(Pairs((x, y) => (x, y), Block));
                Check(t != null && t.IsIdentity(1e-3) && !t.IsMirror(), "не тождество");
            });
            yield return Case("поворот на 90° — без искажения, но не отражение", () =>
            {
                var t = PlanTransform.Fit(Pairs((x, y) => (-y, x), Block));
                Check(t != null && t.IsRigid() && !t.IsMirror(), "поворот принят за отражение");
            });
            yield return Case("часть элементов сдвинулась иначе — большое расхождение", () =>
            {
                var pairs = Pairs((x, y) => (100 - x, y), Block);
                pairs[4] = new PointPair(pairs[4].X, pairs[4].Y, pairs[4].ToX + 3, pairs[4].ToY);
                var t = PlanTransform.Fit(pairs);
                Check(t != null && t.Residual > 0.5, "расхождение " + t?.Residual);
            });
            yield return Case("устойчиво: пара элементов из многих сдвинулась иначе — отражение найдено, они — отдельным списком", () =>
            {
                // 50 точек блока; две ушли на 50 мм (0,164 фута) — как в блоке S03 11.12.2026
                var many = Enumerable.Range(0, 50).Select(i => (1000.0 + i % 10 * 6.1, 2000.0 + i / 10 * 9.3)).ToArray();
                var pairs = Pairs((x, y) => (100 - x, y), many);
                pairs[7] = new PointPair(pairs[7].X, pairs[7].Y, pairs[7].ToX + 0.164, pairs[7].ToY);
                pairs[31] = new PointPair(pairs[31].X, pairs[31].Y, pairs[31].ToX, pairs[31].ToY - 0.2);
                const double mm = 0.001 / 0.3048;
                Check(PlanTransform.Fit(pairs).Residual > mm, "обычный поиск — расхождение больше 1 мм");
                var t = PlanTransform.FitRobust(pairs, mm, out var outliers);
                Check(t != null && t.IsMirror(1e-4) && t.Residual <= mm, "устойчивый — отражение: " + t?.Residual);
                Check(outliers.Count == 2 && outliers.Contains(7) && outliers.Contains(31), "отброшены 7 и 31: " + string.Join(",", outliers));
                // сдвинулась иначе пятая часть — не отражение целиком
                for (var i = 0; i < 10; i++) pairs[i] = new PointPair(pairs[i].X, pairs[i].Y, pairs[i].ToX + 1 + i, pairs[i].ToY);
                Check(PlanTransform.FitRobust(pairs, mm, out _) == null, "больше 10 % — не отражение");
                // всё как надо — ничего не отброшено
                var clean = PlanTransform.FitRobust(Pairs((x, y) => (100 - x, y), many), mm, out var none);
                Check(clean != null && none.Count == 0, "чистое — без отброшенных");
            });
            yield return Case("точки на одной прямой — отражение не найти", () =>
            {
                Check(PlanTransform.Fit(Pairs((x, y) => (100 - x, y), (0, 0), (1, 1), (2, 2), (5, 5))) == null, "нашлось по прямой");
                Check(PlanTransform.Fit(Pairs((x, y) => (100 - x, y), (0, 0), (1, 0))) == null, "нашлось по двум точкам");
            });

            yield return Case("оси: виды имён", () =>
            {
                Check(GridNaming.KindOf("12") == GridNameKind.Number && GridNaming.KindOf("Б") == GridNameKind.Letter &&
                      GridNaming.KindOf("АА") == GridNameKind.Letter && GridNaming.KindOf("1/1") == GridNameKind.Other &&
                      GridNaming.KindOf("А'") == GridNameKind.Other && GridNaming.KindOf("2а") == GridNameKind.Other, "виды имён");
            });
            yield return Case("оси после отражения лево ↔ право: цифры снова слева направо, буквы на месте", () =>
            {
                // было 1, 2, 3 слева направо; отразили — 1 справа
                var grids = new[]
                {
                    new GridInfo { Id = 1, Name = "1", X = 30, Vertical = true },
                    new GridInfo { Id = 2, Name = "2", X = 20, Vertical = true },
                    new GridInfo { Id = 3, Name = "3", X = 10, Vertical = true },
                    new GridInfo { Id = 4, Name = "А", Y = 0 },
                    new GridInfo { Id = 5, Name = "Б", Y = 8 },
                };
                var plan = GridNaming.Make(grids);
                Check(plan.Problems.Count == 0, string.Join("; ", plan.Problems));
                Check(plan.Renames.Count == 2 && plan.Renames[1] == "3" && plan.Renames[3] == "1" && !plan.Renames.ContainsKey(2), "цифры: " + Dump(plan));
            });
            yield return Case("оси после отражения верх ↔ низ: буквы снова снизу вверх, по алфавиту (Ж перед И, без З)", () =>
            {
                var grids = new[]
                {
                    new GridInfo { Id = 1, Name = "Е", Y = 30 },
                    new GridInfo { Id = 2, Name = "Ж", Y = 20 },
                    new GridInfo { Id = 3, Name = "И", Y = 10 },
                    new GridInfo { Id = 4, Name = "7", X = 0, Vertical = true },
                    new GridInfo { Id = 5, Name = "10", X = 5, Vertical = true },
                };
                var plan = GridNaming.Make(grids);
                Check(plan.Renames.Count == 2 && plan.Renames[1] == "И" && plan.Renames[3] == "Е", "буквы: " + Dump(plan));
            });
            yield return Case("оси: цифры по значению, не по тексту (2 перед 10)", () =>
            {
                var plan = GridNaming.Make(new[]
                {
                    new GridInfo { Id = 1, Name = "2", X = 10, Vertical = true },
                    new GridInfo { Id = 2, Name = "10", X = 0, Vertical = true },
                });
                Check(plan.Renames[2] == "2" && plan.Renames[1] == "10", Dump(plan));
            });
            yield return Case("оси: дробное имя — не переименовывать ничего, причина", () =>
            {
                var plan = GridNaming.Make(new[]
                {
                    new GridInfo { Id = 1, Name = "1", X = 10, Vertical = true },
                    new GridInfo { Id = 2, Name = "2", X = 0, Vertical = true },
                    new GridInfo { Id = 3, Name = "1/1", X = 5, Vertical = true },
                });
                Check(plan.Renames.Count == 0 && plan.Problems.Count == 1 && plan.Problems[0].Contains("«1/1»"), Dump(plan));
            });
            yield return Case("оси: цифровая горизонтальная — не переименовывать, причина", () =>
            {
                var plan = GridNaming.Make(new[] { new GridInfo { Id = 1, Name = "1", Y = 10 }, new GridInfo { Id = 2, Name = "2", X = 0, Vertical = true } });
                Check(plan.Renames.Count == 0 && plan.Problems.Count == 1, Dump(plan));
            });
            yield return Case("оси: буквы — короче раньше (Я перед АА)", () =>
            {
                Check(GridNaming.CompareLetters("Я", "АА") < 0 && GridNaming.CompareLetters("Б", "А") > 0 && GridNaming.CompareLetters("б", "Б") == 0, "порядок букв");
            });

            yield return Case("размер: нулевые сегменты убираются, остальные ссылки остаются", () =>
            {
                var segments = new[] { 1.5, 0.0, 2.0, 0.0000001, 3.0 };
                Check(ZeroSegments.Any(segments, 1e-6), "нули не найдены");
                var keep = ZeroSegments.Keep(segments, 1e-6);
                Check(keep.SequenceEqual(new[] { 0, 1, 3, 5 }), "оставлены " + string.Join(",", keep));
                Check(!ZeroSegments.Any(new[] { 1.0, 2.0 }, 1e-6), "нули в целом размере");
            });

            yield return Case("лист: налезание, которого не было до отражения, — найдено; бывшее и до — нет", () =>
            {
                var a = new LayoutItem { Key = "a", Now = new SheetBox(0, 0, 10, 3), Before = new SheetBox(50, 0, 60, 3) };
                var b = new LayoutItem { Key = "b", Now = new SheetBox(8, 1, 14, 4), Before = new SheetBox(30, 0, 36, 3) };
                var c = new LayoutItem { Key = "c", Now = new SheetBox(100, 0, 110, 3), Before = new SheetBox(0, 0, 10, 3) };
                var d = new LayoutItem { Key = "d", Now = new SheetBox(105, 1, 112, 4), Before = new SheetBox(5, 1, 12, 4) };
                var clashes = SheetLayout.NewClashes(new[] { a, b, c, d });
                Check(clashes.Count == 1 && clashes[0].A == a && clashes[0].B == b, "налезания: " + string.Join(", ", clashes.Select(x => x.A.Key + x.B.Key)));
                Check(!new SheetBox(0, 0, 10, 3).Overlaps(new SheetBox(10.1, 0, 20, 3)), "касание — не налезание");
            });
            yield return Case("лист: пара стоит как до отражения (зеркально) — не новое налезание, хоть прямоугольники и пересеклись", () =>
            {
                // лист 17: отметка вплотную справа от конца марки; после отражения — вплотную слева, оценка прямоугольников
                // чуть шире — пересеклись
                var spot = new LayoutItem { Key = "отметка", Now = new SheetBox(0, 0, 10, 3), Before = new SheetBox(20.6, 0, 30, 3) };
                var mark = new LayoutItem { Key = "марка", Now = new SheetBox(9.5, 0, 21.5, 3), Before = new SheetBox(8, 0, 20, 3) };
                Check(SheetLayout.NewClashes(new[] { spot, mark }, 0.2, flipX: true).Count == 0, "зеркальная пара посчитана новой");
                Check(SheetLayout.NewClashes(new[] { spot, mark }, 0.2, flipX: false).Count == 1, "без отражения — не найдено");
                var moved = new LayoutItem { Key = "отметка", Now = new SheetBox(5, 0, 15, 3), Before = spot.Before };
                Check(SheetLayout.NewClashes(new[] { moved, mark }, 0.2, flipX: true).Count == 1, "сдвинутая на 5 мм — не найдено");
            });
            yield return Case("лист: сблизившиеся виды раздвигаются до прежнего — каждый на сколько подошёл сам", () =>
            {
                // лист 49 (07.12.2026): развёртки СЖм-1, рамки с оформлением до и после отражения, мм листа
                var left = new SheetView { Key = "лев", Before = new SheetBox(-839.5, 13.2, -486.0, 567.3), Now = new SheetBox(-836.0, 13.2, -482.5, 567.3) };
                var right = new SheetView { Key = "прав", Before = new SheetBox(-523.6, 13.2, -204.9, 566.0), Now = new SheetBox(-533.4, 13.2, -212.6, 566.0) };
                // сечение справа — до отражения налезало на правый вид так же
                var cut = new SheetView { Key = "сеч", Before = new SheetBox(-215.8, 291.7, -105.9, 377.9), Now = new SheetBox(-215.8, 291.7, -105.9, 377.9) };
                var notes = ViewsApart.Spread(new[] { left, right, cut }, null);
                // правому до сечения — 7,7 мм (к нему ближе, чем до отражения, не подходить), остаток 2,1 — левому
                Check(Math.Abs(left.Dx + 5.6) < 0.05 && Math.Abs(right.Dx - 7.7) < 0.05, $"сдвиги {left.Dx:0.##} / {right.Dx:0.##}; " + string.Join("; ", notes));
                Check(left.Dy == 0 && right.Dy == 0 && cut.Dx == 0, "лишний сдвиг");
                // лист 6: сечение подошло к плану сверху, а снизу — чертёжный вид, стоит как до: отойти некуда
                var plan6 = new SheetView { Key = "план", Movable = false, Before = new SheetBox(0, 100, 200, 300), Now = new SheetBox(0, 100, 200, 300) };
                // рамка сечения выросла вверх (к плану), низ — на месте и, как до отражения, заходит на чертёжный вид
                var cut6 = new SheetView { Key = "1-1", Before = new SheetBox(50, 40, 150, 95), Now = new SheetBox(50, 40, 150, 105) };
                var draft = new SheetView { Key = "принцип", Movable = false, Before = new SheetBox(20, 0, 180, 45), Now = new SheetBox(20, 0, 180, 45) };
                ViewsApart.Spread(new[] { plan6, cut6, draft }, null);
                Check(cut6.Dy == 0 && cut6.Dx == 0, $"сечение сдвинуто на чертёжный вид: {cut6.Dy:0.##}");
                // промежуток как до отражения — никого не двигать
                var a = new SheetView { Key = "a", Before = new SheetBox(0, 0, 100, 50), Now = new SheetBox(2, 0, 102, 50) };
                var b = new SheetView { Key = "b", Before = new SheetBox(90, 0, 200, 50), Now = new SheetBox(92, 0, 202, 50) };
                ViewsApart.Spread(new[] { a, b }, null);
                Check(a.Dx == 0 && b.Dx == 0, "сдвинуты стоявшие как до");
                // подошёл только план — он не двигается, отходит сосед; не дальше рамки
                var plan = new SheetView { Key = "план", Movable = false, Before = new SheetBox(0, 0, 100, 50), Now = new SheetBox(0, 0, 108, 50) };
                var c = new SheetView { Key = "c", Before = new SheetBox(105, 0, 195, 50), Now = new SheetBox(105, 0, 195, 50) };
                ViewsApart.Spread(new[] { plan, c }, new SheetBox(-10, -10, 200, 60));
                Check(plan.Dx == 0 && Math.Abs(c.Dx - 5) < 1e-9, $"план {plan.Dx}, сосед {c.Dx} (до рамки 5)");
                // сблизились на 2 мм — не трогать
                var d = new SheetView { Key = "d", Before = new SheetBox(0, 0, 100, 50), Now = new SheetBox(0, 0, 102, 50) };
                var e = new SheetView { Key = "e", Before = new SheetBox(100.5, 0, 200, 50), Now = new SheetBox(100.5, 0, 200, 50) };
                ViewsApart.Spread(new[] { d, e }, null);
                Check(d.Dx == 0 && e.Dx == 0, "сдвинуты на 2 мм");
            });
            yield return Case("лист: надпись на своём отражённом месте — на месте, ушедшая — нет", () =>
            {
                var spot = new LayoutItem { Key = "отметка", Now = new SheetBox(0, 0, 10, 3), Expected = new SheetBox(0.8, 0.2, 10.8, 3.2) };
                Check(SheetLayout.AtPlace(spot), "на месте — посчитана ушедшей");
                spot.Expected = new SheetBox(7, 0, 17, 3);
                Check(!SheetLayout.AtPlace(spot), "ушедшая на 7 мм — посчитана на месте");
                spot.Expected = null;
                Check(!SheetLayout.AtPlace(spot), "без места — посчитана на месте");
            });
            yield return Case("лист: подвижная надпись отходит наименьшим сдвигом и не ложится на третью", () =>
            {
                var dim = new LayoutItem { Key = "размер", Now = new SheetBox(0, 0, 3, 20) };
                var right = new LayoutItem { Key = "марка справа", Now = new SheetBox(6, 8, 14, 11) };
                var tag = new LayoutItem { Key = "марка", Now = new SheetBox(2, 8, 7, 11), Movable = true };
                var move = SheetLayout.Escape(tag, new[] { dim, right, tag }, 20);
                Check(move.HasValue, "сдвига нет");
                var moved = tag.Now.Shift(move.Value.dx, move.Value.dy);
                Check(!moved.Overlaps(dim.Now) && !moved.Overlaps(right.Now), "после сдвига налезает: " + moved);
                // влево за размер — 8 мм; вверх над размером — 13; вправо за правую марку — 13
                Check(Math.Abs(move.Value.dx + 8) < 1e-9 && move.Value.dy == 0, "сдвиг не наименьший: " + move);
                Check(SheetLayout.Escape(tag, new[] { dim, right, tag }, 0.5) == null, "сдвиг больше предела");
            });
            yield return Case("лист: марка ряда не уходит на соседа по ряду, ряд двигается целиком", () =>
            {
                // лист 14: ряд «5; 6» вплотную (и до отражения), марка разреза справа налезает на «5;» — раньше «5;» уходила на «6»
                var five = new LayoutItem { Key = "5;", Now = new SheetBox(0, 0, 4, 3), Before = new SheetBox(10, 0, 14, 3), Movable = true };
                // вплотную с настоящим перекрытием 0,6 мм — и до отражения (иначе правило «налезание не растёт» не проверяется)
                var six = new LayoutItem { Key = "6", Now = new SheetBox(3.4, 0, 7, 3), Before = new SheetBox(13.4, 0, 17, 3), Movable = true };
                var mark = new LayoutItem { Key = "марка разреза", Now = new SheetBox(-3, 1, 1, 6), Before = new SheetBox(-20, 1, -16, 6) };
                var all = new[] { five, six, mark };
                var alone = SheetLayout.Escape(five, all, 10);
                Check(alone == null || five.Now.Shift(alone.Value.dx, alone.Value.dy).Overlap(six.Now) <= five.Now.Overlap(six.Now) + 0.01,
                      "одиночная «5;» налезла на «6» сильнее: " + alone);
                Check(alone == null || alone.Value.dx <= 0, "одиночная «5;» ушла вправо, на «6»: " + alone);
                Check(SheetLayout.Members(mark, all).Count == 1 && SheetLayout.Members(mark, new LayoutItem[0]).Count == 1,
                      "надпись без ряда — не одна в своём ряду");
                five.Group = six.Group = "ряд";
                var row = SheetLayout.Escape(five, all, 10);
                Check(row.HasValue, "ряду сдвига нет");
                Check(SheetLayout.Members(five, all).Count == 2, "в ряду не две марки");
                Check(!five.Now.Shift(row.Value.dx, row.Value.dy).Overlaps(mark.Now) && !six.Now.Shift(row.Value.dx, row.Value.dy).Overlaps(mark.Now),
                      "ряд после сдвига налезает на марку разреза: " + row);
            });
            yield return Case("размер: границы сегментов к нужным — совпавшие, сдвинутые на диаметр, пары по месту", () =>
            {
                // нужные: ось 0, грани 200 и 290 (сегменты 200 / 90 / 110 / 110 / 90); после отражения грани стержней — на 22 дальше
                var targets = new[] { 0.0, 200, 290, 400, 510, 600 };
                var now = new[] { 0.0, 200, 312, 400, 488, 600 };
                var m = SheetLayout.MatchBoundaries(now, targets, 0.5);
                Check(m.SequenceEqual(new[] { -1, -1, 2, -1, 4, -1 }), "пары: " + string.Join(",", m));
            });
        }

        private static string Dump(GridNaming.Plan plan) =>
            string.Join(", ", plan.Renames.Select(kv => kv.Key + "→" + kv.Value)) + " | " + string.Join("; ", plan.Problems);
    }
}
