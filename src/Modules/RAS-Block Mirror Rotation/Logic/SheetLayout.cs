using System;
using System.Collections.Generic;
using System.Linq;

namespace RASv2.BlockMirrorRotation.Logic
{
    /// <summary>Прямоугольник на листе (мм листа, оси вида: x — вправо, y — вверх).</summary>
    public struct SheetBox
    {
        public double X0, Y0, X1, Y1;

        public SheetBox(double x0, double y0, double x1, double y1)
        {
            X0 = Math.Min(x0, x1); X1 = Math.Max(x0, x1);
            Y0 = Math.Min(y0, y1); Y1 = Math.Max(y0, y1);
        }

        public double Width => X1 - X0;
        public double Height => Y1 - Y0;
        public double CenterX => (X0 + X1) / 2;
        public double CenterY => (Y0 + Y1) / 2;

        /// <summary>Перекрытие по обеим осям больше gap (мм): касание и щель в доли миллиметра — не налезание.</summary>
        public bool Overlaps(SheetBox o, double gap = 0.2) =>
            Math.Min(X1, o.X1) - Math.Max(X0, o.X0) > gap && Math.Min(Y1, o.Y1) - Math.Max(Y0, o.Y0) > gap;

        public SheetBox Shift(double dx, double dy) => new SheetBox(X0 + dx, Y0 + dy, X1 + dx, Y1 + dy);

        /// <summary>Площадь перекрытия (мм²); нет перекрытия — 0.</summary>
        public double Overlap(SheetBox o) =>
            Math.Max(0, Math.Min(X1, o.X1) - Math.Max(X0, o.X0)) * Math.Max(0, Math.Min(Y1, o.Y1) - Math.Max(Y0, o.Y0));

        public SheetBox Union(SheetBox o) => new SheetBox(Math.Min(X0, o.X0), Math.Min(Y0, o.Y0), Math.Max(X1, o.X1), Math.Max(Y1, o.Y1));

        public override string ToString() => $"x {X0:0.#}…{X1:0.#}, y {Y0:0.#}…{Y1:0.#}";
    }

    /// <summary>Надпись на листе для проверки наложений: что это, где сейчас, где была до отражения, можно ли двигать.</summary>
    public sealed class LayoutItem
    {
        public string Key;
        public string What;
        public SheetBox Now;
        // до отражения — те же надписи и размеры (null — не запомнено, файл прежней сборки)
        public SheetBox? Before;
        // где надпись была бы, если отразить её вместе с чертежом, как картинку (сейчас, оси листа); null — не известно
        public SheetBox? Expected;
        public bool Movable;
        // ряд марок вплотную («5; 6») — двигается целиком; null — одна
        public string Group;
        // куда можно двигать: по ширине, по высоте листа (отметка на разрезе — только по ширине: высота — её значение)
        public bool AllowX = true, AllowY = true;
    }

    public sealed class LayoutClash
    {
        public LayoutItem A, B;
    }

    /// <summary>
    /// Проверка листа после восстановления (разработчик, 26.11.2026: «нужно что-то универсальное»): какие надписи налезают
    /// друг на друга, хотя до отражения не налезали, и куда отодвинуть подвижную, чтобы налезания не стало. Без Revit API —
    /// с проверками.
    /// </summary>
    public static class SheetLayout
    {
        /// <summary>
        /// Налезания, которых не было до отражения: пара налезает сейчас, а до отражения у обеих есть место и они не налезали.
        /// Нет места до отражения хотя бы у одной (файл прежней сборки) — не понять, было ли: пара пропускается.
        /// Пара стоит друг относительно друга как до отражения (с учётом отражения: flipX, flipY — картинка вида отражена по
        /// ширине, по высоте; расхождение меньше same мм) — налезание не новое, даже если прямоугольники до отражения не
        /// пересекались: прямоугольники надписей — оценка, вплотную стоявшие надписи иначе «налезают» (26.11.2026, лист 17:
        /// отметка «-4,300» у конца марки 1-1 — отодвинута на её стрелку).
        /// </summary>
        public static List<LayoutClash> NewClashes(IList<LayoutItem> items, double gap = 0.2, bool flipX = false, bool flipY = false,
                                                   double same = 1.5)
        {
            var result = new List<LayoutClash>();
            for (var i = 0; i < items.Count; i++)
                for (var j = i + 1; j < items.Count; j++)
                {
                    var a = items[i];
                    var b = items[j];
                    if (!a.Now.Overlaps(b.Now, gap)) continue;
                    if (!a.Before.HasValue || !b.Before.HasValue || a.Before.Value.Overlaps(b.Before.Value, gap)) continue;
                    if (Kept(a, b, flipX, flipY, same)) continue;
                    result.Add(new LayoutClash { A = a, B = b });
                }
            return result;
        }

        /// <summary>
        /// Надпись стоит на своём отражённом месте (середина — до tolerance мм): её не двигать — налезание тогда не от неё
        /// (26.11.2026, лист 17: отметка «-4,300» на своём месте отодвигалась на стрелку марки разреза).
        /// </summary>
        public static bool AtPlace(LayoutItem item, double tolerance = 1.5) =>
            item.Expected.HasValue && Math.Abs(item.Now.CenterX - item.Expected.Value.CenterX) < tolerance &&
            Math.Abs(item.Now.CenterY - item.Expected.Value.CenterY) < tolerance;

        /// <summary>Пара стоит друг относительно друга как до отражения (середины, с учётом отражения картинки), до same мм.</summary>
        public static bool Kept(LayoutItem a, LayoutItem b, bool flipX, bool flipY, double same)
        {
            if (!a.Before.HasValue || !b.Before.HasValue) return false;
            var wasX = (a.Before.Value.CenterX - b.Before.Value.CenterX) * (flipX ? -1 : 1);
            var wasY = (a.Before.Value.CenterY - b.Before.Value.CenterY) * (flipY ? -1 : 1);
            var nowX = a.Now.CenterX - b.Now.CenterX;
            var nowY = a.Now.CenterY - b.Now.CenterY;
            return Math.Abs(nowX - wasX) < same && Math.Abs(nowY - wasY) < same;
        }

        /// <summary>Надпись и её ряд (марки вплотную, один Group) — двигаются вместе.</summary>
        public static List<LayoutItem> Members(LayoutItem item, IList<LayoutItem> items) =>
            new[] { item }.Concat(item.Group == null ? Enumerable.Empty<LayoutItem>()
                : items.Where(i => !ReferenceEquals(i, item) && i.Group == item.Group)).ToList();

        /// <summary>
        /// Наименьший сдвиг подвижной надписи вместе с её рядом (по x или по y, не больше limit мм), после которого она ни с чем
        /// не налезает сильнее, чем до отражения; нет такого — null. Пробуются сдвиги ровно до края каждой помехи с запасом
        /// clear. С соседом, с которым налезали и до отражения (стояли вплотную), налезание не должно вырасти (27.11.2026,
        /// лист 14: марка «5;» ряда «5; 6» отодвигалась от марки разреза прямо на «6»).
        /// </summary>
        public static (double dx, double dy)? Escape(LayoutItem moving, IList<LayoutItem> others, double limit, double clear = 1, double gap = 0.2)
        {
            var members = Members(moving, others);
            bool Mine(LayoutItem o) => members.Any(m => ReferenceEquals(m, o));
            var box0 = members.Select(m => m.Now).Aggregate((a, b) => a.Union(b));
            bool Free(double dx, double dy) => others.All(o =>
            {
                if (Mine(o)) return true;
                foreach (var m in members)
                {
                    var box = m.Now.Shift(dx, dy);
                    if (!box.Overlaps(o.Now, gap)) continue;
                    if (!(m.Before.HasValue && o.Before.HasValue && m.Before.Value.Overlaps(o.Before.Value, gap))) return false;
                    if (box.Overlap(o.Now) > m.Now.Overlap(o.Now) + 0.01) return false;
                }
                return true;
            });
            var candidates = new List<(double dx, double dy)>();
            foreach (var o in others)
            {
                if (Mine(o) || !box0.Overlaps(o.Now, gap)) continue;
                candidates.Add((o.Now.X1 + clear - box0.X0, 0));
                candidates.Add((o.Now.X0 - clear - box0.X1, 0));
                candidates.Add((0, o.Now.Y1 + clear - box0.Y0));
                candidates.Add((0, o.Now.Y0 - clear - box0.Y1));
            }
            // сдвиг до края одной помехи может упереться в другую — ещё раз от каждой следующей
            var extra = new List<(double dx, double dy)>();
            foreach (var c in candidates)
            {
                var shifted = box0.Shift(c.dx, c.dy);
                foreach (var o in others)
                {
                    if (Mine(o) || !shifted.Overlaps(o.Now, gap)) continue;
                    if (c.dx > 0) extra.Add((o.Now.X1 + clear - box0.X0, 0));
                    if (c.dx < 0) extra.Add((o.Now.X0 - clear - box0.X1, 0));
                    if (c.dy > 0) extra.Add((0, o.Now.Y1 + clear - box0.Y0));
                    if (c.dy < 0) extra.Add((0, o.Now.Y0 - clear - box0.Y1));
                }
            }
            return candidates.Concat(extra)
                .Where(c => (moving.AllowX || c.dx == 0) && (moving.AllowY || c.dy == 0))
                .Where(c => (members.All(m => m.AllowX) || c.dx == 0) && (members.All(m => m.AllowY) || c.dy == 0))
                .Where(c => Math.Abs(c.dx) + Math.Abs(c.dy) <= limit && Free(c.dx, c.dy))
                .OrderBy(c => Math.Abs(c.dx) + Math.Abs(c.dy))
                .Select(c => ((double, double)?)c)
                .FirstOrDefault();
        }

        /// <summary>
        /// Границы сегментов размера после отражения — к нужным: каждой нынешней границе (positions) — ближайшая из нужных
        /// (targets), каждая нужная — одной границе; совпала (до tolerance) — −1, иначе — индекс нужной, к которой её подвинуть.
        /// </summary>
        public static int[] MatchBoundaries(IList<double> positions, IList<double> targets, double tolerance)
        {
            var result = new int[positions.Count];
            var taken = new bool[targets.Count];
            var pairs = new List<(double d, int i, int k)>();
            for (var i = 0; i < positions.Count; i++)
                for (var k = 0; k < targets.Count; k++)
                    pairs.Add((Math.Abs(positions[i] - targets[k]), i, k));
            var assigned = new int[positions.Count];
            for (var i = 0; i < assigned.Length; i++) assigned[i] = -2;
            foreach (var p in pairs.OrderBy(p => p.d))
            {
                if (assigned[p.i] != -2 || taken[p.k]) continue;
                assigned[p.i] = p.k;
                taken[p.k] = true;
            }
            for (var i = 0; i < positions.Count; i++)
            {
                var k = assigned[i];
                result[i] = k < 0 ? -2 : Math.Abs(positions[i] - targets[k]) <= tolerance ? -1 : k;
            }
            return result;
        }
    }
}
