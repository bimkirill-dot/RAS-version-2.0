using System;
using System.Collections.Generic;

namespace RASv2.BlockMirrorRotation.Logic
{
    /// <summary>Вид на листе для раздвижки: рамка с оформлением до отражения и сейчас (мм листа), можно ли двигать; итог — сдвиг.</summary>
    public sealed class SheetView
    {
        public string Key;
        public SheetBox Before, Now;
        public bool Movable = true;
        public double Dx, Dy;

        public SheetBox Moved => Now.Shift(Dx, Dy);
    }

    /// <summary>
    /// Виды на листе, сблизившиеся после отражения (07.12.2026, лист 49, развёртки СЖм-1: поля видов поменялись местами —
    /// головы уровней и знаки разрезов левого вида легли на номера уровней правого). Пара видов, рамки которых сейчас
    /// налезают, а промежуток между ними (или налезание) стал меньше, чем до отражения, больше чем на worse мм, —
    /// раздвигается до прежнего промежутка: каждый вид отходит на столько, на сколько подошёл к соседу сам. Без Revit API — с
    /// проверками.
    /// </summary>
    public static class ViewsApart
    {
        /// <summary>
        /// Сдвиги видов (Dx, Dy у каждого) и строки разбора. Неподвижный вид (план, вид не из запомненных — у него Before =
        /// Now) отдаёт свою долю соседу; вид не уходит за frame (рамка листа с отступом) и не подходит к третьему виду ближе,
        /// чем стоял к нему до отражения или стоит сейчас (07.12.2026, лист 6: сечение 1-1, отодвинутое от плана, легло на
        /// «Принцип армирования»), — не хватает места у одного, остаток соседу. Нужно больше limit мм — не двигать: так
        /// сильно виды сами не сходятся, что-то другое.
        /// </summary>
        public static List<string> Spread(IList<SheetView> views, SheetBox? frame, double worse = 3, double limit = 20)
        {
            var notes = new List<string>();
            for (var i = 0; i < views.Count; i++)
                for (var j = i + 1; j < views.Count; j++)
                {
                    var a = views[i];
                    var b = views[j];
                    if (!a.Moved.Overlaps(b.Moved)) continue;
                    // ось раздвижки — та, по которой до отражения виды налезали меньше (или стояли с промежутком); по другой
                    // оси они до отражения должны перекрываться — иначе не соседи
                    var ox = Math.Min(a.Before.X1, b.Before.X1) - Math.Max(a.Before.X0, b.Before.X0);
                    var oy = Math.Min(a.Before.Y1, b.Before.Y1) - Math.Max(a.Before.Y0, b.Before.Y0);
                    var alongX = ox < oy;
                    if ((alongX ? oy : ox) <= 0) continue;
                    var aFirst = alongX ? a.Before.CenterX <= b.Before.CenterX : a.Before.CenterY <= b.Before.CenterY;
                    var lo = aFirst ? a : b;
                    var hi = aFirst ? b : a;
                    SheetBox nlo = lo.Moved, nhi = hi.Moved;
                    // на сколько каждый подошёл к соседу своим краем
                    var toLo = alongX ? nlo.X1 - lo.Before.X1 : nlo.Y1 - lo.Before.Y1;
                    var toHi = alongX ? hi.Before.X0 - nhi.X0 : hi.Before.Y0 - nhi.Y0;
                    var need = toLo + toHi;
                    if (need <= worse) continue;
                    var pair = $"{lo.Key} ↔ {hi.Key}";
                    if (need > limit)
                    {
                        notes.Add($"{pair} | сблизились на {need:0.#} мм — больше {limit:0} мм, не раздвинуты");
                        continue;
                    }
                    double sLo = Math.Max(0, toLo), sHi = Math.Max(0, toHi);
                    if (sLo + sHi <= 0) sLo = sHi = need / 2;
                    else
                    {
                        var k = need / (sLo + sHi);
                        sLo *= k;
                        sHi *= k;
                    }
                    // место у каждого: неподвижный — 0; до рамки листа (уже за ней — 0)
                    var roomLo = lo.Movable ? Room(lo, hi, views, frame, alongX, -1) : 0;
                    var roomHi = hi.Movable ? Room(hi, lo, views, frame, alongX, 1) : 0;
                    if (sLo > roomLo) { sHi += sLo - roomLo; sLo = roomLo; }
                    if (sHi > roomHi) { sLo = Math.Min(roomLo, sLo + sHi - roomHi); sHi = roomHi; }
                    if (sLo + sHi < 0.1)
                    {
                        notes.Add($"{pair} | сблизились на {need:0.#} мм — раздвинуть некуда");
                        continue;
                    }
                    if (alongX) { lo.Dx -= sLo; hi.Dx += sHi; }
                    else { lo.Dy -= sLo; hi.Dy += sHi; }
                    notes.Add($"{pair} | {(alongX ? "по ширине" : "по высоте")}: сблизились на {need:0.#} мм — раздвинуты: " +
                              $"{lo.Key} на {sLo:0.#}, {hi.Key} на {sHi:0.#} мм" + (sLo + sHi < need - 0.1 ? " (дальше — рамка листа)" : ""));
                }
            return notes;
        }

        // на сколько вид можно сдвинуть в сторону dir (−1 — влево / вниз, 1 — вправо / вверх): не за рамку и не ближе к
        // третьему виду, чем до отражения или сейчас
        private static double Room(SheetView view, SheetView partner, IList<SheetView> views, SheetBox? frame, bool alongX, int dir)
        {
            var box = view.Moved;
            var room = double.MaxValue;
            if (frame != null)
            {
                var f = frame.Value;
                room = alongX ? (dir < 0 ? box.X0 - f.X0 : f.X1 - box.X1) : (dir < 0 ? box.Y0 - f.Y0 : f.Y1 - box.Y1);
            }
            foreach (var other in views)
            {
                if (other == view || other == partner) continue;
                var o = other.Moved;
                // сосед по пути: перекрывается по другой оси и стоит в сторону сдвига
                var across = alongX ? Math.Min(box.Y1, o.Y1) - Math.Max(box.Y0, o.Y0) : Math.Min(box.X1, o.X1) - Math.Max(box.X0, o.X0);
                if (across <= 0) continue;
                double now = Gap(box, o, alongX, dir), before = Gap(view.Before, other.Before, alongX, dir);
                if (double.IsNaN(now)) continue;
                room = Math.Min(room, now - Math.Min(now, double.IsNaN(before) ? now : before));
            }
            return Math.Max(0, room);
        }

        // промежуток от box до o в сторону dir (налезание — отрицательный); o не в той стороне — NaN
        private static double Gap(SheetBox box, SheetBox o, bool alongX, int dir)
        {
            if (alongX)
            {
                if (dir > 0 ? o.CenterX <= box.CenterX : o.CenterX >= box.CenterX) return double.NaN;
                return dir > 0 ? o.X0 - box.X1 : box.X0 - o.X1;
            }
            if (dir > 0 ? o.CenterY <= box.CenterY : o.CenterY >= box.CenterY) return double.NaN;
            return dir > 0 ? o.Y0 - box.Y1 : box.Y0 - o.Y1;
        }
    }
}
