using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text.RegularExpressions;
using Autodesk.Revit.DB;
using RASv2.BlockMirrorRotation.Logic;
using RASv2.Core;

namespace RASv2.BlockMirrorRotation.Revit
{
    /// <summary>Строка итога: вид, элемент, что не так. Щелчок в окне итога открывает вид и выделяет элемент.</summary>
    internal sealed class ReportRow
    {
        public ElementId ViewId { get; set; }
        public string Sheet { get; set; }
        public string View { get; set; }
        public ElementId ElementId { get; set; }
        public string Element { get; set; }
        public string Problem { get; set; }
    }

    internal sealed class Report
    {
        public int Views, ViewsFailed, Viewports, Datums, Tags, Spots, SpotsOnSheet, SpotsKept, Dimensions, DimensionsMoved, DimensionsOutside, DimensionsMirrored,
                   DimensionsChanged, DimensionsRebuilt, Texts, Others, Renamed;
        // что Revit сделал сам при отражении: удалил, оставил с предупреждением (на видах листов), не на видах листов
        public int RevitDeleted, RevitKept, RevitElsewhere;
        public int TagsMoved, Labels, Sections, SectionMarks, ViewportsInside, DimensionsBoth;
        public List<ReportRow> Rows = new List<ReportRow>();
        public List<string> Notes = new List<string>();
        /// <summary>Разбор по каждому размеру и отметке — отдельным файлом рядом с журналом (13.11.2026: «ничего не изменилось»).</summary>
        public List<string> Debug = new List<string>();
        public const int MaxRows = 3000;
        public int RowsDropped;

        public void Add(View view, ElementId element, string what, string problem)
        {
            if (Rows.Count >= MaxRows)
            {
                RowsDropped++;
                return;
            }
            Rows.Add(new ReportRow { ViewId = view?.Id, View = view?.Name ?? "—", ElementId = element, Element = what ?? "—", Problem = problem });
        }
    }

    /// <summary>
    /// Восстановление оформления после «Отразить проект» (DECISIONS.md, «Описание до реализации» и «Прототип»): каждая
    /// запомненная точка — в ту же точку, отражённую вместе с моделью (map), угол марок и направление текста — прежние,
    /// кружки — с тех же сторон листа, отметки — заново, сломанные размеры — заново. По операции на вид: ошибка вида
    /// откатывает только его.
    /// </summary>
    internal sealed class Restorer
    {
        private const double Eps = 1e-6;
        private readonly Document _doc;
        private readonly PlanTransform _map;
        private readonly Report _report = new Report();

        public Restorer(Document doc, PlanTransform map)
        {
            _doc = doc;
            _map = map;
        }

        public Report Run(Snapshot snapshot, bool renameGrids, Action<int> progress)
        {
            _report.Notes.AddRange(snapshot.Skipped.Take(200));
            foreach (var v in snapshot.Views) OldAnchor(v);
            for (var i = 0; i < snapshot.Views.Count; i++)
            {
                progress?.Invoke(i);
                RestoreView(snapshot.Views[i]);
            }
            Sections(snapshot);
            CheckViewports(snapshot);
            if (renameGrids) RenameGrids();
            return _report;
        }

        /// <summary>
        /// Запомнено прежней сборкой: якорь — середина концов осей (24.11.2026, лист 13 Фм-1 — здание ушло вниз от осей) —
        /// пересчитать в середину сетки осей; где он был на листе — сдвиг по направлениям вида до отражения и масштабу.
        /// </summary>
        private void OldAnchor(ViewState v)
        {
            if (v.AnchorWhat != "середина осей" || v.Anchor == null || v.AnchorOnSheet == null || v.Right == null || v.Up == null) return;
            var anchor = Snapshot.GridMiddle(v.Datums, v.Right, v.Up);
            if (anchor == null) return;
            var d = anchor - v.Anchor;
            double x = d.DotProduct(v.Right) / v.Scale, y = d.DotProduct(v.Up) / v.Scale;
            var rotation = (_doc.GetElement(v.ViewportId) as Viewport)?.Rotation ?? ViewportRotation.None;
            var sheet = rotation == ViewportRotation.Clockwise ? new XYZ(y, -x, 0)
                : rotation == ViewportRotation.Counterclockwise ? new XYZ(-y, x, 0) : new XYZ(x, y, 0);
            _report.Debug.Add($"якорь | {v.Name} | запомнен серединой концов осей — пересчитан в середину сетки: сдвиг {d.GetLength() * 304.8:0} мм " +
                              $"модели, {sheet.GetLength() * 304.8:0.#} мм листа");
            v.Anchor = anchor;
            v.AnchorOnSheet = v.AnchorOnSheet + sheet;
            v.AnchorWhat = Snapshot.GridMiddleWhat;
        }

        private XYZ Map(XYZ p)
        {
            if (p == null) return null;
            _map.Apply(p.X, p.Y, out var x, out var y);
            return new XYZ(x, y, p.Z);
        }

        /// <summary>
        /// Точка оформления «как на листе» (разработчик, 13.11.2026: «везде как на листе» — цифровые оси и цепочки на плане Фм-1
        /// ушли наверх): там же относительно якоря вида, что до отражения, в направлениях вида до и после; глубина — отражённая.
        /// Якорь после отражения встаёт на прежнее место листа — точка тоже. Якоря нет — просто отражённая.
        /// </summary>
        private XYZ Keep(View view, ViewState v, XYZ p)
        {
            if (p == null) return null;
            if (v.Anchor == null || v.Right == null || v.Up == null) return Map(p);
            var a = Map(v.Anchor);
            var d = p - v.Anchor;
            var depth = (Map(p) - a).DotProduct(view.ViewDirection);
            return a + view.RightDirection * d.DotProduct(v.Right) + view.UpDirection * d.DotProduct(v.Up) + view.ViewDirection * depth;
        }

        /// <summary>Точка «как на листе» относительно другой точки (острия выноски): та — отражённая, эта — с прежним сдвигом по листу.</summary>
        private XYZ KeepAround(View view, ViewState v, XYZ origin, XYZ p)
        {
            if (p == null) return null;
            var a = Map(origin);
            var d = p - origin;
            var depth = (Map(p) - a).DotProduct(view.ViewDirection);
            return a + view.RightDirection * d.DotProduct(v.Right) + view.UpDirection * d.DotProduct(v.Up) + view.ViewDirection * depth;
        }

        private XYZ MapVector(XYZ v)
        {
            if (v == null) return null;
            _map.ApplyVector(v.X, v.Y, out var x, out var y);
            return new XYZ(x, y, v.Z);
        }

        // вид повторяется без перебора граней стержней (Search): найденное перебором Revit мог отвергнуть при сохранении и
        // откатить весь вид («Один или несколько опорных элементов размеров сейчас некорректны», прогон 25.11 17:34, лист 19)
        private bool _noSearch;

        // надписи перестроенных размеров вида — как поставлены (размер, сегмент, место надписи, конец выноски): в конце вида
        // сверить ещё раз (прогоны 25.11 15:20, 16:40, 17:34, лист 14: расставленные верно, к концу вида надписи уходили «лесенкой»)
        private readonly List<Tuple<ElementId, int, XYZ, XYZ>> _placed = new List<Tuple<ElementId, int, XYZ, XYZ>>();

        private void RestoreView(ViewState state, bool again = false)
        {
            var view = _doc.GetElement(state.Id) as View;
            if (view == null)
            {
                _report.ViewsFailed++;
                _report.Add(null, null, state.Name, "вид пропал после отражения — оформление не восстановлено");
                return;
            }
            var errors = new List<string>();
            using (var t = new Transaction(_doc, "RAS: оформление вида «" + view.Name + "»"))
            {
                var options = t.GetFailureHandlingOptions();
                options.SetFailuresPreprocessor(new QuietWarnings(errors));
                options.SetClearAfterRollback(true);
                t.SetFailureHandlingOptions(options);
                t.Start();
                try
                {
                    // закреплённое — открепить на время и закрепить снова (24.11.2026, лист 13 Фм-1: закреплённые «Фрагмент …»
                    // не двигались, и Revit откатил весь вид — оси тоже остались как после отражения)
                    _placed.Clear();
                    var pinned = Unpin(state);
                    foreach (var d in state.Datums) One(view, d.Id, d.Name, () => Datum(view, state, d));
                    var heads = TagHeads(view, state);
                    foreach (var tag in state.Tags) One(view, tag.Id, null, () => Tag(tag, heads));
                    foreach (var text in state.Texts) One(view, text.Id, null, () => Text(view, state, text));
                    foreach (var spot in state.Spots) One(view, spot.Id, null, () => Spot(view, state, spot));
                    _kept.Clear();
                    SideVotes(view, state);
                    foreach (var dim in state.Dimensions) One(view, dim.Id, null, () => Dimension(view, state, dim));
                    foreach (var tag in state.Tags) One(view, tag.Id, null, () => Clear(view, state, tag));
                    foreach (var other in state.Others) Other(view, state, other);
                    // вид на листе — последним: кружки и размеры меняют габариты вида, и Revit сдвигает видовой экран
                    // (13.11.2026: план Фм-1 на листе 5 ушёл за рамку — вид ставился первым, потом оси и размеры)
                    _doc.Regenerate();
                    HoldPlaced(view);
                    One(view, state.ViewportId, "видовой экран", () => Viewport(view, state));
                    foreach (var id in pinned)
                        if (_doc.GetElement(id) is Element e && !e.Pinned) e.Pinned = true;
                    if (pinned.Count > 0) _report.Debug.Add($"закреплённые | {view.Name} | откреплено на время и закреплено снова: {pinned.Count}");
                }
                catch (Exception ex)
                {
                    t.RollBack();
                    if (!again)
                    {
                        _report.Debug.Add($"вид | {view.Name} | прерван ({ex.Message.Split('\n')[0]}) — ещё раз без перебора граней");
                        Again(state);
                        return;
                    }
                    _report.ViewsFailed++;
                    _report.Add(view, null, "вид", "восстановление вида прервано — " + ex.Message);
                    return;
                }
                if (t.Commit() != TransactionStatus.Committed)
                {
                    if (!again)
                    {
                        _report.Debug.Add($"вид | {view.Name} | Revit не принял ({string.Join("; ", errors.Distinct().Take(2))}) — ещё раз без перебора граней");
                        Again(state);
                        return;
                    }
                    _report.ViewsFailed++;
                    _report.Add(view, null, "вид", "Revit не принял изменения вида, всё на виде — как после отражения" +
                                                   (errors.Count > 0 ? ": " + string.Join("; ", errors.Distinct().Take(3)) : ""));
                    return;
                }
            }
            // и после сохранения вида — Revit мог сдвинуть надписи уже при сохранении
            if (_placed.Count > 0)
            {
                using (var t2 = new Transaction(_doc, "RAS: надписи размеров «" + view.Name + "»"))
                {
                    var options2 = t2.GetFailureHandlingOptions();
                    options2.SetFailuresPreprocessor(new QuietWarnings(new List<string>()));
                    t2.SetFailureHandlingOptions(options2);
                    t2.Start();
                    try
                    {
                        HoldPlaced(view);
                        t2.Commit();
                    }
                    catch (Exception ex)
                    {
                        if (t2.HasStarted() && !t2.HasEnded()) t2.RollBack();
                        _report.Debug.Add($"надписи в конце вида | {view.Name} | после сохранения не сверены — {ex.Message.Split('\n')[0]}");
                    }
                }
            }
            _report.Views++;
        }

        private void Again(ViewState state)
        {
            _noSearch = true;
            try { RestoreView(state, true); }
            finally { _noSearch = false; }
        }

        /// <summary>Открепить закреплённое оформление вида и видовой экран; вернуть — что было закреплено.</summary>
        private List<ElementId> Unpin(ViewState state)
        {
            var ids = new List<ElementId>();
            ids.AddRange(state.Datums.Select(x => x.Id));
            ids.AddRange(state.Tags.Select(x => x.Id));
            ids.AddRange(state.Texts.Select(x => x.Id));
            ids.AddRange(state.Spots.Select(x => x.Id));
            ids.AddRange(state.Dimensions.Select(x => x.Id));
            ids.AddRange(state.Others.Select(x => x.Id));
            if (state.ViewportId != null) ids.Add(state.ViewportId);
            var pinned = new List<ElementId>();
            foreach (var id in ids.Distinct())
            {
                if (!(_doc.GetElement(id) is Element e) || !e.Pinned) continue;
                try
                {
                    e.Pinned = false;
                    pinned.Add(id);
                }
                catch (Autodesk.Revit.Exceptions.ApplicationException)
                {
                    // не открепляется (например, в группе) — пусть останется, как было
                }
            }
            return pinned;
        }

        /// <summary>Один элемент: ошибка — строка итога, остальные элементы вида идут дальше.</summary>
        private void One(View view, ElementId id, string name, Action body)
        {
            try
            {
                body();
            }
            catch (Autodesk.Revit.Exceptions.ApplicationException ex)
            {
                var e = _doc.GetElement(id);
                _report.Add(view, id, e != null ? Snapshot.Describe(e) : name ?? "элемент " + RevitCompat.Value(id), "не восстановлен — " + ex.Message);
            }
        }

        // ── вид на листе ──

        /// <summary>
        /// Вид — на прежнем месте листа: точка-якорь (середина рамки обрезки, без обрезки — середина осей) после отражения
        /// там же на листе, что до (разработчик, 13.11.2026: «секция зеркалится и центры видовых экранов смещаются»). Чертёж
        /// отражается на месте, а не уезжает.
        /// </summary>
        // ── линии разрезов на планах ──

        /// <summary>
        /// Линия разреза — это сам разрез: после отражения она режет то же место модели, уже с другой стороны плана, и конец,
        /// выступавший за чертёж, выступает теперь с другой стороны (17.11.2026, лист 7 Фм-1: разрез 2-2 выступал вниз за оси,
        /// после отражения ушёл за верх листа). Конец, оказавшийся снаружи чертежа на той стороне, где до отражения выступающих
        /// концов не было, — сразу за оформлением этой стороны (размеры, марки, оси в полосе вдоль линии) плюс 6 мм листа:
        /// меняется только пустое место рамки разреза. Разрез видно на нескольких планах — по первому.
        /// </summary>
        private void Sections(Snapshot snapshot)
        {
            if (snapshot.SectionEnds.Count == 0) return;
            // все разрезы модели по имени — чтобы в разборе было видно, почему значок на плане не поправлен
            var all = new Dictionary<string, ViewSection>();
            foreach (var vs in new FilteredElementCollector(_doc).OfClass(typeof(ViewSection)).Cast<ViewSection>())
                if (!vs.IsTemplate && !all.ContainsKey(vs.Name)) all[vs.Name] = vs;
            // разрез → планы, где виден его значок (19.11.2026: разрез 2-2 на листах 5 и 7 — конец линии по оформлению всех планов)
            var where = new Dictionary<ElementId, List<KeyValuePair<ViewPlan, ViewState>>>();
            var viewerOf = new Dictionary<ElementId, Element>();
            var order = new List<ViewSection>();
            var errors = new List<string>();
            try
            {
                using (var t = new Transaction(_doc, "RAS: линии разрезов"))
                {
                    var options = t.GetFailureHandlingOptions();
                    options.SetFailuresPreprocessor(new QuietWarnings(errors));
                    t.SetFailureHandlingOptions(options);
                    t.Start();
                    foreach (var state in snapshot.Views)
                    {
                        if (state.Model == null || state.Anchor == null) continue;
                        // марки разрезов на разрезах и фасадах — пока только в разбор (25.11.2026, лист 14 Фм-1: марка 1-1 на
                        // разрезе стены после отражения уехала вправо на таблицу)
                        if (_doc.GetElement(state.Id) is View other && !(other is ViewPlan)) MarksOn(other, state, all);
                        if (!(_doc.GetElement(state.Id) is ViewPlan plan)) continue;
                        var viewers = new FilteredElementCollector(_doc, plan.Id).OfCategory(BuiltInCategory.OST_Viewers)
                            .WhereElementIsNotElementType().ToList();
                        foreach (var viewer in viewers)
                        {
                            var name = viewer.get_Parameter(BuiltInParameter.VIEW_NAME)?.AsString() ?? viewer.Name;
                            if (name == null || !all.TryGetValue(name, out var section))
                            {
                                _report.Debug.Add($"значок вида | {name ?? "—"} | на плане «{plan.Name}» | {RevitCompat.Value(viewer.Id)} | вид с таким именем не найден (ссылка на другой вид?) — не тронут");
                                continue;
                            }
                            if (!snapshot.SectionEnds.ContainsKey(section.Id))
                            {
                                _report.Debug.Add($"значок вида | {name} | на плане «{plan.Name}» | тип вида {section.ViewType}, взгляд {P(section.ViewDirection)} — не линия разреза, не тронут");
                                continue;
                            }
                            if (!where.TryGetValue(section.Id, out var list))
                            {
                                where[section.Id] = list = new List<KeyValuePair<ViewPlan, ViewState>>();
                                viewerOf[section.Id] = viewer;
                                order.Add(section);
                            }
                            list.Add(new KeyValuePair<ViewPlan, ViewState>(plan, state));
                        }
                    }
                    foreach (var section in order)
                    {
                        var plans = where[section.Id];
                        var viewer = viewerOf[section.Id];
                        var name = section.Name;
                        One(plans[0].Key, viewer.Id, "значок разреза «" + name + "»", () => Unmirror(plans[0].Key, viewer, section));
                        One(plans[0].Key, viewer.Id, "линия разреза «" + name + "»", () => Section(plans, section, snapshot.SectionEnds[section.Id]));
                    }
                    t.Commit();
                }
            }
            catch (Autodesk.Revit.Exceptions.ApplicationException ex)
            {
                _report.Notes.Add("Линии разрезов не поправлены — " + ex.Message);
            }
        }

        /// <summary>
        /// Марки разрезов на разрезе или фасаде — где нарисована марка и где рамка её разреза, вдоль «вправо» и «вверх» вида,
        /// мм листа (25.11.2026, лист 14 Фм-1: марка 1-1 на разрезе стены уехала вправо — понять, отчего, до правки).
        /// </summary>
        private void MarksOn(View view, ViewState state, Dictionary<string, ViewSection> all)
        {
            try
            {
                var mm = 304.8 / Math.Max(1, view.Scale);
                var r = view.RightDirection;
                var u = view.UpDirection;
                string Range(IEnumerable<XYZ> points)
                {
                    var list = points.ToList();
                    if (list.Count == 0) return "—";
                    return $"x {list.Min(p => p.DotProduct(r)) * mm:0.#}…{list.Max(p => p.DotProduct(r)) * mm:0.#}, " +
                           $"y {list.Min(p => p.DotProduct(u)) * mm:0.#}…{list.Max(p => p.DotProduct(u)) * mm:0.#}";
                }
                IEnumerable<XYZ> Corners(Transform t, XYZ lo, XYZ hi)
                {
                    for (var k = 0; k < 8; k++)
                        yield return t.OfPoint(new XYZ((k & 1) == 0 ? lo.X : hi.X, (k & 2) == 0 ? lo.Y : hi.Y, (k & 4) == 0 ? lo.Z : hi.Z));
                }
                foreach (var viewer in new FilteredElementCollector(_doc, view.Id).OfCategory(BuiltInCategory.OST_Viewers).WhereElementIsNotElementType())
                {
                    var name = viewer.get_Parameter(BuiltInParameter.VIEW_NAME)?.AsString() ?? viewer.Name;
                    var head = $"марка на разрезе | {view.Name} | {RevitCompat.Value(viewer.Id)} | «{name}» | ";
                    var b = viewer.get_BoundingBox(view);
                    var mark = b == null ? "—" : Range(Corners(b.Transform, b.Min, b.Max));
                    if (name == null || !all.TryGetValue(name, out var section))
                    {
                        _report.Debug.Add(head + $"марка {mark}; вид с таким именем не найден");
                        continue;
                    }
                    var c = section.CropBox;
                    _report.Debug.Add(head + $"тип вида {section.ViewType}, взгляд {P(section.ViewDirection)}, вправо {P(section.RightDirection)}, " +
                                      $"обрезка {section.CropBoxActive}; марка {mark}; рамка разреза {Range(Corners(c.Transform, c.Min, c.Max))} мм листа " +
                                      $"(вид: вправо {P(r)}, вверх {P(u)})");
                    // марка — не там, где рамка её разреза (лист 14: рамка отражена вместе с моделью, а марка осталась на прежнем
                    // месте модели) — как на листе
                    double Off()
                    {
                        var bb = viewer.get_BoundingBox(view);
                        var cb = section.CropBox;
                        if (bb == null) return 0;
                        var m = Corners(bb.Transform, bb.Min, bb.Max).ToList();
                        var k = Corners(cb.Transform, cb.Min, cb.Max).ToList();
                        return ((m.Min(p => p.DotProduct(r)) + m.Max(p => p.DotProduct(r))) / 2 -
                                (k.Min(p => p.DotProduct(r)) + k.Max(p => p.DotProduct(r))) / 2) * mm;
                    }
                    var off = Off();
                    if (Math.Abs(off) < 15) continue;
                    KeepMark(view, state, viewer, section, head, off, Off);
                }
                SpotsOffMarks(view);
            }
            catch (Autodesk.Revit.Exceptions.ApplicationException ex)
            {
                _report.Debug.Add($"марка на разрезе | {view.Name} | не разобрана — {ex.Message.Split('\n')[0]}");
            }
        }

        /// <summary>
        /// Высотная отметка, легшая на марку разреза (25.11.2026, лист 16 Фм-1: «-4,300» отражена вместе со стеной к правой
        /// марке 1-1, у которой цифра — снаружи стрелки: «-4,3001»), — вдоль вида от марки внутрь вида, на перекрытие и 2 мм
        /// листа. Отметка показывает высоту — по ширине вида её значение не меняется; поменялось — откат.
        /// </summary>
        private void SpotsOffMarks(View view)
        {
            var mm = 304.8 / Math.Max(1, view.Scale);
            var r = view.RightDirection;
            var u = view.UpDirection;
            double[] Box(Element e)
            {
                var b = e.get_BoundingBox(view);
                if (b == null) return null;
                var xs = new List<double>();
                var ys = new List<double>();
                for (var k = 0; k < 8; k++)
                {
                    var p = b.Transform.OfPoint(new XYZ((k & 1) == 0 ? b.Min.X : b.Max.X, (k & 2) == 0 ? b.Min.Y : b.Max.Y, (k & 4) == 0 ? b.Min.Z : b.Max.Z));
                    xs.Add(p.DotProduct(r));
                    ys.Add(p.DotProduct(u));
                }
                return new[] { xs.Min(), xs.Max(), ys.Min(), ys.Max() };
            }
            // у марки — только концы (стрелка, полка и цифра, 12 мм листа): её линия идёт через весь вид
            var head = 12 / mm;
            var marks = new FilteredElementCollector(_doc, view.Id).OfCategory(BuiltInCategory.OST_Viewers).WhereElementIsNotElementType()
                .Select(Box).Where(b => b != null)
                .SelectMany(b => b[1] - b[0] <= 2 * head ? new[] { b } : new[]
                {
                    new[] { b[0], b[0] + head, b[2], b[3] },
                    new[] { b[1] - head, b[1], b[2], b[3] }
                }).ToList();
            if (marks.Count == 0) return;
            foreach (var spot in new FilteredElementCollector(_doc, view.Id).OfClass(typeof(SpotDimension)).Cast<SpotDimension>())
            {
                // габарита у высотной отметки на виде Revit может не дать (прогон 25.11 14:33, лист 16: «-4,300» на марке, а
                // проверка молчала) — по её точкам: начало, полка, конец выноски, текст (±8 мм листа по ширине, ±2 по высоте)
                var b = Box(spot) ?? SpotBox(spot, r, u, mm);
                if (b == null) continue;
                _report.Debug.Add($"отметка у марки разреза | {view.Name} | {RevitCompat.Value(spot.Id)} | «{ValueOf(spot)}» | " +
                                  $"габарит x {b[0] * mm:0.#}…{b[1] * mm:0.#}, y {b[2] * mm:0.#}…{b[3] * mm:0.#} мм листа; концы марок: " +
                                  string.Join(", ", marks.Select(m => $"x {m[0] * mm:0.#}…{m[1] * mm:0.#}, y {m[2] * mm:0.#}…{m[3] * mm:0.#}")));
                foreach (var m in marks)
                {
                    var overlapY = Math.Min(b[3], m[3]) - Math.Max(b[2], m[2]);
                    if (overlapY <= 0) continue;
                    // зазор до конца марки — 8 мм листа; отметка ближе (лист 16: «-4,300» вплотную к стрелке и цифре «1» марки
                    // 1-1, зазор 5 мм) — вдоль вида от марки, но не больше чем на 20 мм (прогон 15:43: большие сдвиги уводили
                    // отметки внутрь чертежа — те, что лежат на марке целиком, не трогаются)
                    var clear = 8 / mm;
                    var spotLeft = (b[0] + b[1]) / 2 < (m[0] + m[1]) / 2;
                    var need = spotLeft ? b[1] + clear - m[0] : m[1] + clear - b[0];
                    if (need <= 0) continue;
                    if (need * mm > 20)
                    {
                        _report.Debug.Add($"отметка у марки разреза | {view.Name} | {RevitCompat.Value(spot.Id)} | лежит на конце марки — " +
                                          $"сдвиг {need * mm:0.#} мм больше 20 — не сдвинута");
                        break;
                    }
                    var move = r * (spotLeft ? -need : need);
                    var was = ValueOf(spot);
                    using (var st = new SubTransaction(_doc))
                    {
                        try
                        {
                            st.Start();
                            var pinned = spot.Pinned;
                            if (pinned) spot.Pinned = false;
                            ElementTransformUtils.MoveElement(_doc, spot.Id, move);
                            if (pinned) spot.Pinned = true;
                            _doc.Regenerate();
                            if (ValueOf(spot) != was)
                            {
                                st.RollBack();
                                _report.Debug.Add($"отметка у марки разреза | {view.Name} | {RevitCompat.Value(spot.Id)} | сдвиг меняет значение — не сдвинута");
                                break;
                            }
                            st.Commit();
                            _report.Debug.Add($"отметка у марки разреза | {view.Name} | {RevitCompat.Value(spot.Id)} | зазор до марки " +
                                              $"{(8 - need * mm):0.#} мм — отодвинута на {need * mm:0.#} мм");
                        }
                        catch (Autodesk.Revit.Exceptions.ApplicationException ex)
                        {
                            if (st.HasStarted() && !st.HasEnded()) st.RollBack();
                            _report.Debug.Add($"отметка у марки разреза | {view.Name} | {RevitCompat.Value(spot.Id)} | не сдвинута — {ex.Message.Split('\n')[0]}");
                        }
                    }
                    break;
                }
            }
        }

        private static double[] SpotBox(SpotDimension spot, XYZ r, XYZ u, double mm)
        {
            var points = new List<XYZ>();
            foreach (var get in new Func<XYZ>[] { () => spot.Origin, () => spot.LeaderShoulderPosition, () => spot.LeaderEndPosition })
            {
                var p = Try(get);
                if (p != null) points.Add(p);
            }
            var text = Try(() => spot.TextPosition);
            if (text != null)
            {
                points.Add(text + r * (8 / mm) + u * (2 / mm));
                points.Add(text - r * (8 / mm) - u * (2 / mm));
            }
            if (points.Count == 0) return null;
            return new[]
            {
                points.Min(p => p.DotProduct(r)), points.Max(p => p.DotProduct(r)),
                points.Min(p => p.DotProduct(u)), points.Max(p => p.DotProduct(u))
            };
        }

        /// <summary>
        /// Марка разреза на другом разрезе, не над рамкой своего разреза (середины расходятся больше чем на 15 мм листа):
        /// «Отразить проект» отразил рамку разреза, а марку — нет (25.11.2026, лист 14 Фм-1: 1-1 — на 210 мм вправо, на таблицу;
        /// длина её линии — 253 мм, рамки — 191 мм, и до, и после — линия марки с рамкой не связана, перерисовка Revit не
        /// помогала; до отражения середина марки была над серединой рамки, разница 4 мм листа). Марка сдвигается вдоль вида
        /// серединой к середине рамки; Revit сдвинул вместе с ней рамку — рамка возвращается. Проверка: марка встала (до 2 мм
        /// листа), разрез не изменился; нет — откат и строка итога.
        /// </summary>
        private void KeepMark(View view, ViewState state, Element viewer, ViewSection section, string head, double off, Func<double> measure)
        {
            var mm = 304.8 / Math.Max(1, view.Scale);
            XYZ Center()
            {
                var b = viewer.get_BoundingBox(view);
                return b == null ? null : b.Transform.OfPoint((b.Min + b.Max) / 2);
            }
            var c = Center();
            if (c == null) return;
            // серединой — над серединой рамки разреза, только вдоль линии (по высоте — как есть)
            var move = view.RightDirection * (-off / mm);
            var target = c + move;
            var box = section.CropBox;
            var ends = Snapshot.SectionEndsOf(section);
            using (var st = new SubTransaction(_doc))
            {
                try
                {
                    st.Start();
                    var pinned = viewer.Pinned;
                    if (pinned) viewer.Pinned = false;
                    ElementTransformUtils.MoveElement(_doc, viewer.Id, move);
                    _doc.Regenerate();
                    var after = Snapshot.SectionEndsOf(section);
                    var cropMoved = !(after[0].IsAlmostEqualTo(ends[0], 0.01) && after[1].IsAlmostEqualTo(ends[1], 0.01));
                    if (cropMoved)
                    {
                        // вместе с маркой сдвинулось начало координат разреза — прежняя рамка (в своих координатах) переехала бы
                        // с ним (прогон 25.11 11:45: «разрез меняется»); границы рамки — назад на сдвиг, в новых координатах
                        var cur = section.CropBox;
                        var local = cur.Transform.Inverse.OfVector(after[0] - ends[0]);
                        cur.Min = cur.Min - local;
                        cur.Max = cur.Max - local;
                        section.CropBox = cur;
                        _doc.Regenerate();
                    }
                    if (pinned && _doc.GetElement(viewer.Id) is Element again) again.Pinned = true;
                    var now = Center();
                    var miss = now == null ? double.MaxValue : (now - target).DotProduct(view.RightDirection) * mm;
                    var missUp = now == null ? double.MaxValue : (now - target).DotProduct(view.UpDirection) * mm;
                    after = Snapshot.SectionEndsOf(section);
                    var same = after[0].IsAlmostEqualTo(ends[0], 0.01) && after[1].IsAlmostEqualTo(ends[1], 0.01);
                    var dx = move.DotProduct(view.RightDirection) * mm;
                    var dy = move.DotProduct(view.UpDirection) * mm;
                    if (same && Math.Abs(miss) < 2 && Math.Abs(missUp) < 2)
                    {
                        st.Commit();
                        _report.SectionMarks++;
                        _report.Debug.Add(head + $"марка от рамки в {off:0.#} мм листа — как на листе: сдвиг ({dx:0.#}; {dy:0.#}) мм листа" +
                                          (cropMoved ? ", рамка разреза сдвинулась вместе с ней — возвращена" : "") +
                                          $"; теперь от рамки {measure():0.#} мм");
                        return;
                    }
                    st.RollBack();
                    var why = !same ? "разрез меняется" : $"встала мимо на ({miss:0.#}; {missUp:0.#}) мм";
                    _report.Add(view, viewer.Id, "марка разреза «" + section.Name + "»", $"не над своим разрезом ({off:0.#} мм листа) — не поправлена: {why}");
                    _report.Debug.Add(head + $"как на листе (сдвиг ({dx:0.#}; {dy:0.#}) мм) не вышло — {why}" + (cropMoved ? "; рамка двигалась вместе с маркой" : ""));
                }
                catch (Autodesk.Revit.Exceptions.ApplicationException ex)
                {
                    if (st.HasStarted() && !st.HasEnded()) st.RollBack();
                    _report.Add(view, viewer.Id, "марка разреза «" + section.Name + "»", $"не над своим разрезом ({off:0.#} мм листа) — не поправлена: {ex.Message.Split('\n')[0]}");
                }
            }
        }

        /// <summary>
        /// Значок разреза после «Отразить проект» зеркальный: цифра перед стрелкой, а не за ней (17.11.2026, листы 6 и 7), хотя
        /// направления самого разреза прежние (тройка правая). Отразить значок ещё раз — плоскостью поперёк линии через её
        /// середину: линия ложится сама на себя, направление взгляда то же. Своя вложенная операция: изменились направления
        /// разреза или его рамка — откатить (разрез не должен поменяться).
        /// </summary>
        private void Unmirror(ViewPlan plan, Element viewer, ViewSection section)
        {
            var head = $"значок разреза | {section.Name} | ";
            var ends = Snapshot.SectionEndsOf(section);
            var u = ends[1] - ends[0];
            u = new XYZ(u.X, u.Y, 0);
            if (u.GetLength() < Eps) return;
            var ids = new List<ElementId> { viewer.Id };
            if (!ElementTransformUtils.CanMirrorElements(_doc, ids))
            {
                _report.Debug.Add(head + "Revit не даёт отразить значок");
                return;
            }
            var dir = section.ViewDirection;
            var right = section.RightDirection;
            var mid = (ends[0] + ends[1]) / 2;
            // закреплённый значок (19.11.2026, лист 6 Фм-1: 4 из 5 «pinned») — открепить, отразить, закрепить снова
            var pinned = viewer.Pinned;
            using (var st = new SubTransaction(_doc))
            {
                st.Start();
                try
                {
                    if (pinned) viewer.Pinned = false;
                    ElementTransformUtils.MirrorElements(_doc, ids, Plane.CreateByNormalAndOrigin(u.Normalize(), mid), false);
                    if (pinned && _doc.GetElement(viewer.Id) is Element again) again.Pinned = true;
                    _doc.Regenerate();
                    var after = Snapshot.SectionEndsOf(section);
                    var same = section.ViewDirection.IsAlmostEqualTo(dir) && section.RightDirection.IsAlmostEqualTo(right) &&
                               after[0].IsAlmostEqualTo(ends[0], 0.01) && after[1].IsAlmostEqualTo(ends[1], 0.01);
                    if (!same)
                    {
                        st.RollBack();
                        _report.Debug.Add(head + "отражение значка меняет сам разрез — отменено");
                        return;
                    }
                    st.Commit();
                    _report.SectionMarks++;
                    _report.Debug.Add(head + "значок отражён обратно, разрез тот же" + (pinned ? " (был закреплён — закреплён снова)" : ""));
                }
                catch (Autodesk.Revit.Exceptions.ApplicationException ex)
                {
                    if (st.HasStarted() && !st.HasEnded()) st.RollBack();
                    _report.Debug.Add(head + "не отражён — " + ex.Message.Split('\n')[0]);
                }
            }
        }

        private void Section(List<KeyValuePair<ViewPlan, ViewState>> plans, ViewSection section, XYZ[] before)
        {
            var box = section.CropBox;
            var ends = Snapshot.SectionEndsOf(section);
            var right = section.RightDirection.CrossProduct(section.UpDirection).DotProduct(section.ViewDirection) > 0;
            var changed = false;
            for (var i = 0; i < 2; i++)
            {
                var u = ends[i] - ends[1 - i];
                u = new XYZ(u.X, u.Y, 0);
                if (u.GetLength() < Eps) continue;
                u = u.Normalize();
                // по всем планам с этим разрезом — самое дальнее оформление
                double? target = null;
                string why = null;
                foreach (var pair in plans)
                {
                    var t = Target(pair.Key, pair.Value, section.Name, before, ends, i, u, right);
                    if (t != null && (target == null || t.Value > target.Value))
                    {
                        target = t;
                        why = pair.Key.Name;
                    }
                }
                if (target == null) continue;
                var delta = target.Value - ends[i].DotProduct(u);
                var bx = box.Transform.BasisX;
                var horizontal = Math.Sqrt(bx.X * bx.X + bx.Y * bx.Y);
                var mmFt = Math.Max(1, plans[0].Key.Scale) / 304.8;
                if (horizontal < 0.5 || Math.Abs(delta) < 1 * mmFt) continue;
                var d = delta / horizontal;
                if (i == 1) box.Max = new XYZ(box.Max.X + d, box.Max.Y, box.Max.Z);
                else box.Min = new XYZ(box.Min.X - d, box.Min.Y, box.Min.Z);
                changed = true;
                _report.Debug.Add($"разрез | {section.Name} | конец {i}: к краю оформления плана «{why}» (планов с разрезом {plans.Count}), {(delta < 0 ? "короче" : "длиннее")} на {Math.Abs(delta) / mmFt:0.#} мм листа");
            }
            if (!changed || box.Max.X - box.Min.X < Eps) return;
            section.CropBox = box;
            _report.Sections++;
        }

        /// <summary>
        /// Куда поставить конец i линии разреза на этом плане (вдоль u, в координатах модели): null — конец в чертеже или на той
        /// же стороне чертежа, что до отражения (не трогать); иначе — край оформления этой стороны в полосе вдоль линии плюс 6 мм.
        /// </summary>
        private double? Target(ViewPlan plan, ViewState state, string name, XYZ[] before, XYZ[] ends, int i, XYZ u, bool right)
        {
            var head = $"разрез | {name} | на плане «{plan.Name}» | тройка {(right ? "правая" : "ЛЕВАЯ")} | ";
            var old = new HashSet<int>(before.Select(p => SideBefore(state, p)).Where(x => x >= 0));
            var mmFt = Math.Max(1, plan.Scale) / 304.8;
            {
                var side = SideAfter(plan, state, ends[i]);
                if (side < 0 || old.Contains(side))
                {
                    _report.Debug.Add(head + $"конец {i}: {(side < 0 ? "в чертеже" : "на той же стороне, что до отражения")}");
                    return null;
                }
                var across = new XYZ(-u.Y, u.X, 0);
                var c = ends[i].DotProduct(across);
                var band = 30 * mmFt;
                // край чертежа вдоль линии
                var outer = double.MinValue;
                var a = Map(state.Anchor);
                double x0 = state.Model[0] - state.Anchor.DotProduct(state.Right), x1 = state.Model[1] - state.Anchor.DotProduct(state.Right);
                double y0 = state.Model[2] - state.Anchor.DotProduct(state.Up), y1 = state.Model[3] - state.Anchor.DotProduct(state.Up);
                foreach (var x in new[] { x0, x1 })
                    foreach (var y in new[] { y0, y1 })
                        outer = Math.Max(outer, (a + plan.RightDirection * x + plan.UpDirection * y).DotProduct(u));
                // оформление в полосе вдоль линии: размеры, марки, текст, отметки, оси
                foreach (var e in new FilteredElementCollector(_doc, plan.Id).WhereElementIsNotElementType())
                {
                    if (!(e is Dimension || e is IndependentTag || e is TextNote || e is Grid)) continue;
                    var points = Points(plan, e);
                    if (points.Count == 0) continue;
                    double c0 = double.MaxValue, c1 = double.MinValue, s1 = double.MinValue;
                    foreach (var p in points)
                    {
                        c0 = Math.Min(c0, p.DotProduct(across));
                        c1 = Math.Max(c1, p.DotProduct(across));
                        s1 = Math.Max(s1, p.DotProduct(u));
                    }
                    if (c1 < c - band || c0 > c + band) continue;
                    // текст размера и марки — ещё ~4 мм листа за точкой
                    outer = Math.Max(outer, s1 + (e is Grid ? 0 : 4 * mmFt));
                }
                var target = outer + 6 * mmFt;
                _report.Debug.Add(head + $"конец {i}: вышел за чертёж на новую сторону — край оформления в {(target - ends[i].DotProduct(u)) / mmFt:0.#} мм листа от конца");
                return target;
            }
        }

        /// <summary>Точки элемента оформления на плане: размер — концы сегментов и текст, марка — голова, остальное — габарит.</summary>
        private static List<XYZ> Points(View plan, Element e)
        {
            var points = new List<XYZ>();
            try
            {
                if (e is Dimension dim && dim.Curve is Line line)
                {
                    var dir = line.Direction;
                    if (dim.NumberOfSegments == 0)
                    {
                        var half = (dim.Value ?? 0) / 2;
                        points.Add(dim.Origin - dir * half);
                        points.Add(dim.Origin + dir * half);
                        points.Add(dim.TextPosition);
                    }
                    else
                        foreach (DimensionSegment seg in dim.Segments)
                        {
                            var half = (seg.Value ?? 0) / 2;
                            points.Add(seg.Origin - dir * half);
                            points.Add(seg.Origin + dir * half);
                            points.Add(seg.TextPosition);
                        }
                    return points;
                }
                if (e is IndependentTag tag)
                {
                    points.Add(tag.TagHeadPosition);
                    return points;
                }
            }
            catch (Autodesk.Revit.Exceptions.ApplicationException)
            {
                points.Clear();
            }
            var b = e.get_BoundingBox(plan);
            if (b == null) return points;
            for (var k = 0; k < 8; k++)
                points.Add(b.Transform.OfPoint(new XYZ((k & 1) == 0 ? b.Min.X : b.Max.X, (k & 2) == 0 ? b.Min.Y : b.Max.Y, (k & 4) == 0 ? b.Min.Z : b.Max.Z)));
            return points;
        }

        /// <summary>С какой стороны чертежа точка до отражения: 0 — слева, 1 — справа, 2 — снизу, 3 — сверху, −1 — в чертеже.</summary>
        private static int SideBefore(ViewState v, XYZ p)
        {
            var rel = p - v.Anchor;
            return Side(v, rel.DotProduct(v.Right), rel.DotProduct(v.Up));
        }

        private int SideAfter(View view, ViewState v, XYZ p)
        {
            var rel = p - Map(v.Anchor);
            return Side(v, rel.DotProduct(view.RightDirection), rel.DotProduct(view.UpDirection));
        }

        private static int Side(ViewState v, double x, double y)
        {
            double x0 = v.Model[0] - v.Anchor.DotProduct(v.Right), x1 = v.Model[1] - v.Anchor.DotProduct(v.Right);
            double y0 = v.Model[2] - v.Anchor.DotProduct(v.Up), y1 = v.Model[3] - v.Anchor.DotProduct(v.Up);
            if (x < x0) return 0;
            if (x > x1) return 1;
            if (y < y0) return 2;
            if (y > y1) return 3;
            return -1;
        }

        /// <summary>
        /// Вторая проверка видов на листах — после всех видов, отдельной операцией: Revit может сдвинуть видовой экран после
        /// записи вида (габариты оформления); сдвинул — вернуть ещё раз (16.11.2026, лист 6: разрез 4-4 «сдвиг 0 мм», а на листе
        /// — уехал).
        /// </summary>
        private void CheckViewports(Snapshot snapshot)
        {
            try
            {
                using (var t = new Transaction(_doc, "RAS: виды на листах — на место"))
                {
                    t.Start();
                    _doc.Regenerate();
                    foreach (var state in snapshot.Views)
                    {
                        if (state.ViewportId == null || !(_doc.GetElement(state.Id) is View view)) continue;
                        One(view, state.ViewportId, "видовой экран", () => Viewport(view, state, true));
                    }
                    _doc.Regenerate();
                    foreach (var state in snapshot.Views)
                    {
                        if (state.ViewportId == null || state.LabelMin == null || !(_doc.GetElement(state.Id) is View view)) continue;
                        One(view, state.ViewportId, "заголовок вида", () => Label(view, state));
                    }
                    t.Commit();
                }
            }
            catch (Autodesk.Revit.Exceptions.ApplicationException ex)
            {
                _report.Notes.Add("Вторая проверка видов на листах не прошла — " + ex.Message);
            }
        }

        /// <summary>
        /// Заголовок вида — на прежнее место листа (17.11.2026: «заголовки видов уехали»): его место Revit держит от рамки
        /// видового экрана, а рамка после отражения другая (оформление по-другому выступает за чертёж).
        /// </summary>
        private void Label(View view, ViewState s)
        {
            if (!(_doc.GetElement(s.ViewportId) is Viewport vp)) return;
            var now = vp.GetLabelOutline()?.MinimumPoint;
            if (now == null) return;
            var shift = new XYZ(s.LabelMin.X - now.X, s.LabelMin.Y - now.Y, 0);
            _report.Debug.Add($"заголовок вида | {view.Name} | было {P(s.LabelMin)}, стало {P(now)}; сдвиг {shift.GetLength() * 304.8:0.#} мм");
            if (shift.GetLength() < 0.1 / 304.8) return;
            vp.LabelOffset += shift;
            _report.Labels++;
        }

        private void Viewport(View view, ViewState s, bool again = false)
        {
            var head = $"вид на листе{(again ? ", вторая проверка" : "")} | {view.Name} | обрезка {view.CropBoxActive} | {s.AnchorWhat} | ";
            if (s.ViewportId == null || s.Anchor == null || s.AnchorOnSheet == null)
            {
                _report.Debug.Add(head + "место на листе не запомнено");
                return;
            }
            if (!(_doc.GetElement(s.ViewportId) is Viewport vp)) return;
            var now = Snapshot.OnSheet(view, vp, Map(s.Anchor));
            if (now == null)
            {
                _report.Debug.Add(head + "точку на листе не найти (нет преобразований вида)");
                return;
            }
            var shift = new XYZ(s.AnchorOnSheet.X - now.X, s.AnchorOnSheet.Y - now.Y, 0);
            var right = view.RightDirection.CrossProduct(view.UpDirection).DotProduct(view.ViewDirection) > 0;
            _report.Debug.Add(head + $"тройка вида {(right ? "правая" : "ЛЕВАЯ")}; якорь {P(s.Anchor)} → {P(Map(s.Anchor))}; на листе было {P(s.AnchorOnSheet)}, стало {P(now)}; сдвиг {shift.GetLength() * 304.8:0.#} мм");
            // меньше 0,1 мм — на месте
            if (shift.GetLength() >= 0.1 / 304.8)
            {
                vp.SetBoxCenter(vp.GetBoxCenter() + shift);
                if (!again) _report.Viewports++;
            }
            // во второй проверке оформление уже на месте — вид целиком на листе
            if (again) Inside(view, vp, head);
        }

        /// <summary>
        /// Вид с оформлением не выходит за лист (19.11.2026, лист 6 Фм-1: сечения 1-1 и 2-2 стоят по середине модели, а отметка
        /// «-4,300» после отражения — с другой стороны и ушла за край листа): край видового экрана — не ближе 5 мм к краю
        /// основной надписи (рамки листа); вышел — сдвинуть внутрь, сколько нужно. Вид больше листа — не трогать.
        /// </summary>
        private void Inside(View view, Viewport vp, string head)
        {
            // план — на месте (19.11.2026, лист 5: план опалубки уехал на 14 мм из-за метки разреза-узла над ним)
            if (view is ViewPlan) return;
            if (!(_doc.GetElement(vp.SheetId) is ViewSheet sheet)) return;
            var frame = new FilteredElementCollector(_doc, sheet.Id).OfCategory(BuiltInCategory.OST_TitleBlocks)
                .WhereElementIsNotElementType().FirstElement()?.get_BoundingBox(sheet);
            if (frame == null) return;
            var box = vp.GetBoxOutline();
            if (box == null) return;
            var gap = 5 / 304.8;
            double x0 = frame.Min.X + gap, x1 = frame.Max.X - gap, y0 = frame.Min.Y + gap, y1 = frame.Max.Y - gap;
            double dx = 0, dy = 0;
            var lo = box.MinimumPoint;
            var hi = box.MaximumPoint;
            if (hi.X - lo.X > x1 - x0 || hi.Y - lo.Y > y1 - y0) return;
            if (hi.X > x1) dx = x1 - hi.X;
            else if (lo.X < x0) dx = x0 - lo.X;
            if (hi.Y > y1) dy = y1 - hi.Y;
            else if (lo.Y < y0) dy = y0 - lo.Y;
            if (Math.Abs(dx) < 0.1 / 304.8 && Math.Abs(dy) < 0.1 / 304.8) return;
            vp.SetBoxCenter(vp.GetBoxCenter() + new XYZ(dx, dy, 0));
            _report.ViewportsInside++;
            _report.Debug.Add(head + $"выходил за лист — сдвинут внутрь на {dx * 304.8:0.#} / {dy * 304.8:0.#} мм (вправо / вверх)");
        }

        // ── оси и уровни ──

        private void Datum(View view, ViewState state, DatumState d)
        {
            var datum = _doc.GetElement(d.Id) as DatumPlane;
            if (datum == null)
            {
                _report.Add(view, d.Id, "«" + d.Name + "»", "ось (уровень) удалена после отражения");
                return;
            }
            var current = datum.GetCurvesInView(DatumExtentType.ViewSpecific, view).FirstOrDefault();
            if (current == null || !current.IsBound) return;
            var q0 = current.GetEndPoint(0);
            var q1 = current.GetEndPoint(1);
            // концы — как на листе: кружок остаётся с той же стороны листа (разработчик, 13.11.2026: «везде как на листе»)
            var a = Keep(view, state, d.End0);
            var b = Keep(view, state, d.End1);
            // какой новый конец — бывший конец 0: тот, что ближе к его точке на листе
            var swap = a.DistanceTo(q1) + b.DistanceTo(q0) < a.DistanceTo(q0) + b.DistanceTo(q1);
            var t0 = swap ? b : a;
            var t1 = swap ? a : b;
            var type0 = swap ? d.Type1 : d.Type0;
            var type1 = swap ? d.Type0 : d.Type1;
            var u = (q1 - q0).Normalize();
            var p0 = q0 + u * (t0 - q0).DotProduct(u);
            var p1 = q0 + u * (t1 - q0).DotProduct(u);
            if ((p1 - p0).DotProduct(u) <= Eps)
            {
                _report.Add(view, d.Id, "«" + d.Name + "»", "концы не восстановлены: после отражения они поменялись местами");
                return;
            }
            // конец с 3D-границей, который после отражения не на прежнем месте листа (больше 0,5 мм), — 2D на этом виде: 3D-граница
            // общая для всех видов, Revit отражает её вместе с моделью (разработчик, 16.11.2026: «оси должны быть снизу»)
            var mm = 304.8 / Math.Max(1, view.Scale);
            var flat0 = type0 == DatumExtentType.ViewSpecific || p0.DistanceTo(q0) * mm > 0.5;
            var flat1 = type1 == DatumExtentType.ViewSpecific || p1.DistanceTo(q1) * mm > 0.5;
            if (flat0) datum.SetDatumExtentType(DatumEnds.End0, view, DatumExtentType.ViewSpecific);
            if (flat1) datum.SetDatumExtentType(DatumEnds.End1, view, DatumExtentType.ViewSpecific);
            if (flat0 || flat1)
                datum.SetCurveInView(DatumExtentType.ViewSpecific, view, Line.CreateBound(p0, p1));
            if (!flat0 && datum.GetDatumExtentTypeInView(DatumEnds.End0, view) != DatumExtentType.Model)
                datum.SetDatumExtentType(DatumEnds.End0, view, DatumExtentType.Model);
            if (!flat1 && datum.GetDatumExtentTypeInView(DatumEnds.End1, view) != DatumExtentType.Model)
                datum.SetDatumExtentType(DatumEnds.End1, view, DatumExtentType.Model);

            // кружок — на той стороне листа, где был (13.11.2026, после плана Фм-1: «везде как на листе»; до того днём — «кружок
            // на своём конце, ось отражается целиком»)
            Bubble(datum, view, DatumEnds.End0, swap ? d.Bubble1 : d.Bubble0);
            Bubble(datum, view, DatumEnds.End1, swap ? d.Bubble0 : d.Bubble1);
            _report.Datums++;
        }

        private static void Bubble(DatumPlane datum, View view, DatumEnds end, bool show)
        {
            if (datum.IsBubbleVisibleInView(end, view) == show) return;
            if (show) datum.ShowBubbleInView(end, view);
            else datum.HideBubbleInView(end, view);
        }

        // ── марки ──

        /// <summary>
        /// Головы марок, стоявших до отражения в ряд вплотную, — фразой «X1; Ш1», «1; 2» (25.11.2026, лист 15 Фм-1: отражённые
        /// по одной, марки менялись местами — «Ш1 X1», «2 1;», а две «X1», стоявшие одна на другой, расходились — «XX11»). Ряд —
        /// горизонтальные марки на одной высоте листа (до 0,5 мм), соседние головы — до 8 мм листа. Отражается середина ряда, а
        /// марки в ряду — с прежними сдвигами по листу от неё: порядок и промежутки как на листе. Одиночные — просто отражённые.
        /// </summary>
        private Dictionary<ElementId, XYZ> TagHeads(View view, ViewState state)
        {
            var result = new Dictionary<ElementId, XYZ>();
            if (state.Right == null || state.Up == null) return result;
            var mm = 304.8 / Math.Max(1, view.Scale);
            var rows = state.Tags.Where(t => t.Head != null && t.Orientation == TagOrientation.Horizontal)
                .OrderBy(t => t.Head.DotProduct(state.Up)).ThenBy(t => t.Head.DotProduct(state.Right)).ToList();
            var used = new HashSet<ElementId>();
            foreach (var first in rows)
            {
                if (used.Contains(first.Id)) continue;
                // ряд — цепочкой соседей: та же высота, следующая голова не дальше 8 мм по ширине
                var row = new List<TagState> { first };
                used.Add(first.Id);
                bool grown;
                do
                {
                    grown = false;
                    foreach (var t in rows)
                    {
                        if (used.Contains(t.Id)) continue;
                        if (row.Any(m => Math.Abs((t.Head - m.Head).DotProduct(state.Up)) * mm < 0.5 &&
                                         Math.Abs((t.Head - m.Head).DotProduct(state.Right)) * mm < 8))
                        {
                            row.Add(t);
                            used.Add(t.Id);
                            grown = true;
                        }
                    }
                } while (grown);
                if (row.Count < 2) continue;
                var center = new XYZ(row.Average(t => t.Head.X), row.Average(t => t.Head.Y), row.Average(t => t.Head.Z));
                var c2 = Map(center);
                foreach (var t in row)
                {
                    var d = t.Head - center;
                    var depth = (Map(t.Head) - c2).DotProduct(view.ViewDirection);
                    result[t.Id] = c2 + view.RightDirection * d.DotProduct(state.Right) + view.UpDirection * d.DotProduct(state.Up) +
                                   view.ViewDirection * depth;
                }
                _report.Debug.Add($"марки в ряд | {view.Name} | {string.Join(", ", row.Select(t => RevitCompat.Value(t.Id)))} | " +
                                  $"середина ряда отражена, марки — в прежнем порядке и с прежними промежутками");
            }
            return result;
        }

        private void Tag(TagState s, Dictionary<ElementId, XYZ> heads)
        {
            var tag = _doc.GetElement(s.Id) as IndependentTag;
            if (tag == null) return;
            if (tag.TagOrientation != s.Orientation) tag.TagOrientation = s.Orientation;
            if (s.HasAngle && Math.Abs(tag.RotationAngle - s.Angle) > Eps) tag.RotationAngle = s.Angle;
            tag.TagHeadPosition = heads.TryGetValue(s.Id, out var head) ? head : Map(s.Head);
            if (s.HasLeader && tag.HasLeader)
            {
                var refs = tag.GetTaggedReferences();
                if (refs.Count == s.Ends.Count)
                    for (var i = 0; i < refs.Count; i++)
                    {
                        if (s.FreeEnd && s.Ends[i] != null && tag.LeaderEndCondition == LeaderEndCondition.Free)
                            tag.SetLeaderEnd(refs[i], Map(s.Ends[i]));
                        if (s.Elbows[i] != null) tag.SetLeaderElbow(refs[i], Map(s.Elbows[i]));
                    }
            }
            _report.Tags++;
        }

        // ── текст ──

        private void Text(View view, ViewState state, TextState s)
        {
            var text = _doc.GetElement(s.Id) as TextNote;
            if (text == null) return;
            // направление текста — прежнее (текст читается так же): поворот вокруг направления взгляда вида
            var now = text.BaseDirection;
            var axis = view.ViewDirection;
            var angle = Math.Atan2(now.CrossProduct(s.Base).DotProduct(axis), now.DotProduct(s.Base));
            if (Math.Abs(angle) > Eps)
            {
                ElementTransformUtils.RotateElement(_doc, text.Id, Line.CreateBound(text.Coord, text.Coord + axis), angle);
                // без этого Coord — ещё до поворота (24.11.2026, лист 13: текст встал на ширину левее, правым краем к излому)
                _doc.Regenerate();
            }
            // опорная точка (середина по ширине, по высоте — крепление выноски, низ на полке или середина) — в отражённую;
            // запомнено до 24.11.2026 без неё — верхним углом, как прежде
            var mm = 304.8 / Math.Max(1, view.Scale);
            // выравнивание — прежнее: Revit при отражении меняет «влево» на «вправо», и надпись прижимается к другому краю рамки
            // (24.11.2026, лист 13: рамка «Фрагмент …» вдвое шире надписи — текст уехал вправо на полрамки)
            var align = s.Align >= 0 ? (HorizontalTextAlignment)s.Align
                : s.RefB > Eps ? HorizontalTextAlignment.Left : s.RefB < -Eps ? HorizontalTextAlignment.Right : HorizontalTextAlignment.Center;
            // отражение слева направо на листе (не сверху вниз): излом — по другую сторону рамки, надпись — к нему
            var flipX = state.Right != null && MapVector(state.Right).DotProduct(view.RightDirection) < 0;
            var hasLeaders = s.Ends.Count > 0 && s.Ends[0] != null && state.Right != null && state.Up != null;
            if (flipX && hasLeaders)
                align = align == HorizontalTextAlignment.Left ? HorizontalTextAlignment.Right
                    : align == HorizontalTextAlignment.Right ? HorizontalTextAlignment.Left : align;
            var wasAlign = text.HorizontalAlignment;
            if (wasAlign != align)
            {
                text.HorizontalAlignment = align;
                _doc.Regenerate();
            }
            var leaders = text.GetLeaders();
            // с выносками — как на листе от острия первой выноски, острия — на отражённые элементы (24.11.2026, лист 13 Фм-1:
            // «Фрагмент …» отражённой опорой — выноска крепится к низу текста, а стена после отражения сверху вниз оказалась над
            // ним: выноска шла сквозь текст, полки не стало). Текст, полка и излом — той же фигурой, что на листе
            if (leaders.Count > 0 && leaders.Count == s.Ends.Count && hasLeaders)
            {
                // рамка текста — в отражённое место рамки (там до отражения было пусто), полка — снизу, как на листе; излом — с
                // прежним сдвигом от середины рамки (по ширине — зеркально, если отражение слева направо); острия — на
                // отражённые элементы. 24.11.2026, лист 13: текст с прежним сдвигом от острия налезал на стены — стены вокруг
                // острия отразились, а текст нет. По середине верхнего края, не по Coord: Coord — угол по выравниванию
                double height;
                try { height = text.Height * Math.Max(1, view.Scale); }
                catch (Autodesk.Revit.Exceptions.ApplicationException) { height = -s.RefU; }
                var center = s.Coord + s.Base * s.RefB - s.Up * (height / 2);
                var c2 = Map(center);
                var head = c2 + view.UpDirection * (height / 2);
                var move = head - MidTop(view, text);
                if (move.GetLength() > Eps) ElementTransformUtils.MoveElement(_doc, text.Id, move);
                leaders = text.GetLeaders();
                for (var i = 0; i < leaders.Count; i++)
                {
                    if (s.Ends[i] == null) continue;
                    leaders[i].End = Map(s.Ends[i]);
                    if (s.Elbows[i] == null) continue;
                    var e = s.Elbows[i] - center;
                    var ex = e.DotProduct(state.Right) * (flipX ? -1 : 1);
                    var depth = (Map(s.Elbows[i]) - c2).DotProduct(view.ViewDirection);
                    leaders[i].Elbow = c2 + view.RightDirection * ex + view.UpDirection * e.DotProduct(state.Up) + view.ViewDirection * depth;
                }
                _doc.Regenerate();
                var miss = (MidTop(view, text) - head).GetLength() * mm;
                if (miss > 0.5)
                {
                    // Revit поставил не туда (пересчитал рамку текста по выноске) — ещё раз
                    ElementTransformUtils.MoveElement(_doc, text.Id, head - MidTop(view, text));
                    _doc.Regenerate();
                }
                var end = text.GetLeaders()[0].End;
                var was = s.Coord + s.Base * s.RefB - s.Ends[0];
                var got = MidTop(view, text) - end;
                _report.Debug.Add($"текст | {view.Name} | {RevitCompat.Value(s.Id)} | «{Short(text.Text)}» | рамка — в отражённое место, полка снизу" + (flipX ? ", излом зеркально" : "") + ", " +
                                  $"выносок {leaders.Count}; поворот {angle * 180 / Math.PI:0.#}°, выравнивание " +
                                  (wasAlign != align ? $"{wasAlign} → {align}" : $"{align}") + "; " +
                                  $"середина верха от острия: было ({was.DotProduct(state.Right) * mm:0.#}; {was.DotProduct(state.Up) * mm:0.#}), " +
                                  $"стало ({got.DotProduct(view.RightDirection) * mm:0.#}; {got.DotProduct(view.UpDirection) * mm:0.#}) мм листа" +
                                  (miss > 0.5 ? $"; с первого раза не встал — {miss:0.#} мм" : ""));
                _report.Texts++;
                return;
            }
            XYZ target;
            if (s.Ref != null && s.Up != null)
            {
                var b = text.BaseDirection;
                var u = text.UpDirection;
                target = Map(s.Ref) - b * s.RefB - u * s.RefU;
                // где поставил бы прежний способ (верхним углом) — для разбора
                var old = (Map(s.Coord) - target).GetLength() * mm;
                _report.Debug.Add($"текст | {view.Name} | {RevitCompat.Value(s.Id)} | «{Short(text.Text)}» | опора — {s.RefWhat}" +
                                  (old > 0.2 ? $"; верхним углом встал бы в {old:0.#} мм листа отсюда" : ""));
            }
            else target = Map(s.Coord);
            var shift = target - text.Coord;
            if (shift.GetLength() > Eps) ElementTransformUtils.MoveElement(_doc, text.Id, shift);
            leaders = text.GetLeaders();
            if (leaders.Count == s.Ends.Count)
                for (var i = 0; i < leaders.Count; i++)
                {
                    leaders[i].End = Map(s.Ends[i]);
                    if (s.Elbows[i] != null) leaders[i].Elbow = Map(s.Elbows[i]);
                }
            if (s.Shelf && s.Ref == null) Shelf(view, text, s);
            _report.Texts++;
        }

        /// <summary>
        /// Текст на полке — низом туда, куда Revit отразил прежний низ (там теперь полка и её линия; 19.11.2026, лист 7 Фм-1: «1»
        /// уходил от полки на две высоты текста — его ставили по верхнему углу).
        /// </summary>
        private void Shelf(View view, TextNote text, TextState s)
        {
            _doc.Regenerate();
            var box = text.get_BoundingBox(view);
            if (box == null) return;
            var up = text.UpDirection;
            var bottom = (box.Min + box.Max) / 2 - up * s.Half;
            var target = Map(s.Center - s.Up * s.Half);
            var d = (target - bottom).DotProduct(up);
            var mm = 304.8 / Math.Max(1, view.Scale);
            _report.Debug.Add($"текст | {view.Name} | {RevitCompat.Value(s.Id)} | «{(text.Text ?? "").Trim()}» | на полке — низом к полке, сдвиг {d * mm:0.#} мм листа");
            if (Math.Abs(d) * mm < 0.2) return;
            ElementTransformUtils.MoveElement(_doc, text.Id, up * d);
        }

        /// <summary>Середина верхнего края текста — при любом выравнивании (Coord — верхний угол или середина по выравниванию).</summary>
        private static XYZ MidTop(View view, TextNote text)
        {
            double width;
            try
            {
                width = text.Width * Math.Max(1, view.Scale);
            }
            catch (Autodesk.Revit.Exceptions.ApplicationException)
            {
                return text.Coord;
            }
            var b = text.HorizontalAlignment == HorizontalTextAlignment.Left ? width / 2
                : text.HorizontalAlignment == HorizontalTextAlignment.Right ? -width / 2 : 0;
            return text.Coord + text.BaseDirection * b;
        }

        private static string Short(string text)
        {
            var t = (text ?? "").Replace("\r", " ").Replace("\n", " ").Trim();
            return t.Length > 40 ? t.Substring(0, 40) + "…" : t;
        }

        // ── высотные отметки: заново ──

        private void Spot(View view, ViewState state, SpotState s)
        {
            var name = "высотная отметка " + RevitCompat.Value(s.Id);
            // ссылка — у нынешней отметки: Revit отразил её вместе с элементом. Запомненная до отражения может указать уже
            // на другую грань (первый запуск 12.11.2026: +40,100 стала +39,900 — низ плиты вместо верха)
            var old = _doc.GetElement(s.Id) as SpotDimension;
            Reference reference = null;
            if (old != null && old.References != null && old.References.Size > 0) reference = old.References.get_Item(0);
            if (reference == null && s.Reference != null)
            {
                try
                {
                    reference = Reference.ParseFromStableRepresentation(_doc, s.Reference);
                }
                catch (Autodesk.Revit.Exceptions.ApplicationException)
                {
                    // элемента нет — ниже строка итога
                }
            }
            if (reference == null)
            {
                _report.Add(view, s.Id, name, "не к чему привязать заново — оставлена как есть");
                return;
            }
            SpotDimension created = null;
            // как на листе отметки больше не ставятся — везде вместе с элементом (17.11.2026: размеры отражаются вместе с
            // элементами — отметка на разрезе остаётся у тех же размеров)
            if (created == null)
            {
                created = NewSpot(view, s, reference, Map, out var whyMap);
                if (created == null)
                {
                    _report.SpotsKept++;
                    _report.Add(view, s.Id, name, "новая не поставлена (" + whyMap + ") — оставлена прежняя, как её отразил Revit");
                    return;
                }
            }
            if (_doc.GetElement(s.Id) != null)
            {
                // свойства прежней — до удаления: удалённую читать нельзя (16.11.2026: все 7 отметок Фм-1 — «The referenced object
                // is not valid», хотя новые стояли)
                var oldInfo = $"ссылка на {RefInfo(reference)} | закреплена {old?.Pinned} | группа {Id(old?.GroupId)} | вид {Id(old?.OwnerViewId)} ";
                var why = DeleteOld(view, old, s.Id);
                _report.Debug.Add($"отметка | {view.Name} | {RevitCompat.Value(s.Id)} → {RevitCompat.Value(created.Id)} | {s.Value} | " +
                                  oldInfo +
                                  $"(этот {RevitCompat.Value(view.Id)}) | {why ?? "прежняя удалена"} | " +
                                  "вместе с элементом");
                if (why == "скрыта")
                {
                    _report.Add(view, s.Id, name, "прежнюю не удалить — скрыта на виде, поставлена новая");
                }
                else if (why != null)
                {
                    // ни удалить, ни скрыть — новую убрать, чтобы не было двух одинаковых (первый запуск: 1519 дублей)
                    _doc.Delete(created.Id);
                    _report.SpotsKept++;
                    _report.Add(view, s.Id, name, "прежнюю не удалить и не скрыть (" + why + ") — оставлена прежняя");
                    return;
                }
            }
            _report.Spots++;
        }

        /// <summary>
        /// Новая отметка по той же ссылке, точки — через at (как на листе или вместе с элементом); показала не то же значение,
        /// что до отражения, или Revit не поставил — отменяется (своя вложенная операция), null и причина.
        /// </summary>
        private SpotDimension NewSpot(View view, SpotState s, Reference reference, Func<XYZ, XYZ> at, out string why)
        {
            why = null;
            var origin = at(s.Origin);
            XYZ end, bend;
            if (s.HasLeader)
            {
                end = at(s.LeaderEnd);
                bend = s.Shoulder != null ? at(s.Shoulder) : end;
            }
            else
            {
                // без выноски точки излома и конца не видны, но API нужны разные точки — в плоскости вида
                bend = origin + view.UpDirection + view.RightDirection;
                end = bend + view.RightDirection;
            }
            using (var st = new SubTransaction(_doc))
            {
                st.Start();
                try
                {
                    var created = _doc.Create.NewSpotElevation(view, reference, origin, bend, end, origin, s.HasLeader);
                    if (created == null)
                    {
                        st.RollBack();
                        why = "Revit не поставил";
                        return null;
                    }
                    if (created.GetTypeId() != s.TypeId) created.ChangeTypeId(s.TypeId);
                    foreach (var kv in s.Parameters)
                    {
                        var p = created.Parameters.Cast<Parameter>().FirstOrDefault(x => x.Id == kv.Key);
                        if (p == null || p.IsReadOnly) continue;
                        try
                        {
                            switch (kv.Value)
                            {
                                case int i: p.Set(i); break;
                                case double v: p.Set(v); break;
                                case string str: p.Set(str); break;
                                case ElementId id: p.Set(id); break;
                            }
                        }
                        catch (Autodesk.Revit.Exceptions.ApplicationException)
                        {
                            // параметр не принимает прежнее значение у новой отметки (зависит от типа) — остаётся по типу
                        }
                    }
                    var now = ValueOf(created);
                    if (s.Value != null && now != null && now != s.Value)
                    {
                        st.RollBack();
                        why = "показала бы «" + now + "» вместо «" + s.Value + "»";
                        return null;
                    }
                    st.Commit();
                    return created;
                }
                catch (Autodesk.Revit.Exceptions.ApplicationException ex)
                {
                    if (st.HasStarted() && !st.HasEnded()) st.RollBack();
                    why = ex.Message.Split('\n')[0].Trim();
                    return null;
                }
            }
        }

        /// <summary>
        /// Прежнюю отметку — убрать: удалить; закреплена — открепить и удалить; не удаляется — скрыть на виде
        /// (13.11.2026: 1519 отметок «ElementId cannot be deleted», на листах оставались неотражённые).
        /// </summary>
        /// <returns>null — удалена, «скрыта», иначе — почему не вышло.</returns>
        private string DeleteOld(View view, Element old, ElementId id)
        {
            string first;
            try
            {
                _doc.Delete(id);
                return null;
            }
            catch (Autodesk.Revit.Exceptions.ApplicationException ex)
            {
                first = ex.Message.Split('\n')[0].Trim();
            }
            if (old != null && old.Pinned)
            {
                try
                {
                    old.Pinned = false;
                    _doc.Delete(id);
                    return null;
                }
                catch (Autodesk.Revit.Exceptions.ApplicationException)
                {
                    // ниже — скрыть
                }
            }
            try
            {
                var element = _doc.GetElement(id);
                if (element != null && element.CanBeHidden(view))
                {
                    view.HideElements(new List<ElementId> { id });
                    return "скрыта";
                }
            }
            catch (Autodesk.Revit.Exceptions.ApplicationException ex)
            {
                return first + "; скрыть — " + ex.Message.Split('\n')[0].Trim();
            }
            return first + "; скрыть нельзя";
        }

        private string RefInfo(Reference r)
        {
            if (r == null) return "—";
            var e = _doc.GetElement(r.ElementId);
            return $"{RevitCompat.Value(r.ElementId)} {e?.Category?.Name ?? e?.GetType().Name ?? "?"} ({r.ElementReferenceType})";
        }

        private static string Id(ElementId id) => id == null || id == ElementId.InvalidElementId ? "—" : RevitCompat.Value(id).ToString();

        private static string ValueOf(SpotDimension spot)
        {
            try
            {
                return spot.ValueString;
            }
            catch (Autodesk.Revit.Exceptions.ApplicationException)
            {
                return null;
            }
        }

        // ── размеры: сломанные — заново ──

        private void Dimension(View view, ViewState state, DimensionState s)
        {
            var dim = _doc.GetElement(s.Id) as Dimension;
            var name = "размер " + RevitCompat.Value(s.Id);
            string why = null;
            if (dim == null) why = "пропал";
            else if (dim.References.Size < s.References.Count) why = "пропали сегменты";
            else if (Zeros(dim) > Zeros(s.Values)) why = "нулевые сегменты";
            if (why == null)
            {
                dim = RebarFaces(view, state, dim, s);
                Place(view, state, dim, s);
                CheckValues(view, dim, s);
                _report.Dimensions++;
                return;
            }
            if (s.Direction == null)
            {
                _report.Add(view, s.Id, name, why + " — не восстановлен: размер не прямой");
                return;
            }
            var refs = new ReferenceArray();
            var lost = 0;
            foreach (var r in s.References)
            {
                try
                {
                    refs.Append(Reference.ParseFromStableRepresentation(_doc, r));
                }
                catch (Autodesk.Revit.Exceptions.ApplicationException)
                {
                    lost++;
                }
            }
            if (refs.Size < 2)
            {
                _report.Add(view, s.Id, name, why + " — не восстановлен: элементов, к которым он был привязан, почти не осталось");
                return;
            }
            var origin = Datums(refs, out var refsTotal) * 2 > refsTotal ? Keep(view, state, s.LinePoint ?? s.Origin) : Map(s.LinePoint ?? s.Origin);
            var direction = MapVector(s.Direction).Normalize();
            var line = Line.CreateBound(origin - direction, origin + direction);
            var type = _doc.GetElement(s.TypeId) as DimensionType;
            var created = Create(view, line, refs, type);
            if (created != null && Zeros(created) > Zeros(s.Values))
            {
                // нули — убрать ссылки, совпавшие с предыдущей (ссылки нового размера идут по порядку вдоль линии)
                var values = Segments(created);
                var keep = ZeroSegments.Keep(values, Zero);
                var filtered = new ReferenceArray();
                var all = created.References;
                foreach (var i in keep) filtered.Append(all.get_Item(i));
                _doc.Delete(created.Id);
                created = filtered.Size >= 2 ? Create(view, line, filtered, type) : null;
            }
            if (created == null)
            {
                _report.Add(view, s.Id, name, why + " — Revit не построил размер заново, оставлен как есть");
                return;
            }
            if (dim != null && _doc.GetElement(dim.Id) != null)
            {
                // прежний не удалялся («ElementId cannot be deleted») — новый оставался поверх: две цепочки друг на друге, нули и
                // наложенные цифры (17.11.2026, лист 6 Фм-1)
                var how = DeleteOld(view, dim, dim.Id);
                if (how == "скрыта")
                    _report.Add(view, s.Id, name, why + " — прежний не удалить, скрыт на виде; поставлен новый");
                else if (how != null)
                {
                    _doc.Delete(created.Id);
                    _report.Add(view, s.Id, name, why + " — прежний не удалить и не скрыть (" + how + "), оставлен как есть");
                    return;
                }
            }
            CopyTexts(created, s);
            // прежние ссылки на грани стержней после отражения — на другие грани (25.11.2026)
            created = RebarFaces(view, state, created, s);
            _report.DimensionsRebuilt++;
            if (lost > 0)
                _report.Add(view, created.Id, "размер " + RevitCompat.Value(created.Id),
                            "построен заново без " + lost + " ссылок: элементов больше нет");
        }

        /// <summary>
        /// Размерная линия — как на листе: с той же стороны чертежа, что до отражения (разработчик, 13.11.2026: «везде как на
        /// листе» — цепочки плана Фм-1 ушли наверх); сдвиг только поперёк линии.
        /// </summary>
        // решение ряда цепочек с одной стороны чертежа: размер (запомненный Id) → как на листе (true) или отражён (false)
        private readonly Dictionary<ElementId, bool> _sideKeep = new Dictionary<ElementId, bool>();

        /// <summary>
        /// До размеров вида: решение каждого размера снаружи чертежа (как в Place, без движения), ряды — по стороне чертежа и
        /// направлению (параллельные), решение ряда — большинством (поровну — отражён, как Revit); размеры с решением не как у
        /// ряда — в _sideKeep. Размеры по осям (больше половины ссылок — оси и уровни) не голосуют и не меняются.
        /// </summary>
        private void SideVotes(View view, ViewState state)
        {
            _sideKeep.Clear();
            if (state.Model == null || state.Anchor == null || state.Right == null || state.Up == null) return;
            var votes = new List<Tuple<ElementId, int, int, bool>>();
            foreach (var s in state.Dimensions)
            {
                if (!(_doc.GetElement(s.Id) is Dimension dim) || s.Direction == null) continue;
                var keep = Decide(view, state, dim, s, out var datum);
                if (keep == null || datum) continue;
                var side = SideBefore(state, s.LinePoint ?? s.Origin);
                if (side < 0) continue;
                var axis = Math.Abs(s.Direction.DotProduct(state.Up)) > 0.9 ? 1 : Math.Abs(s.Direction.DotProduct(state.Right)) > 0.9 ? 0 : -1;
                if (axis < 0) continue;
                votes.Add(Tuple.Create(s.Id, side, axis, keep.Value));
            }
            foreach (var row in votes.GroupBy(v => v.Item2 * 10 + v.Item3))
            {
                var list = row.ToList();
                var kept = list.Count(v => v.Item4);
                if (kept == 0 || kept == list.Count) continue;
                var rowKeep = kept * 2 > list.Count;
                foreach (var v in list) if (v.Item4 != rowKeep) _sideKeep[v.Item1] = rowKeep;
                _report.Debug.Add($"ряд размеров | {view.Name} | сторона {list[0].Item2}, {(list[0].Item3 == 1 ? "вертикальные" : "горизонтальные")} | " +
                                  $"как на листе {kept} из {list.Count} — ряд {(rowKeep ? "как на листе" : "отражён")}");
            }
        }

        /// <summary>
        /// Надписи размера, отражённого вместе с элементами поперёк своей линии (вертикальный на разрезе при отражении по
        /// ширине листа), — как до отражения у своего сегмента, отражённые с чертежом: середина сегмента + отражённый сдвиг
        /// надписи (пара сегментов — по отражённой середине). Слепое «через линию» (ReflectTexts) ошибалось: у части размеров
        /// Revit сам переносил надпись — она возвращалась назад, и надписи съезжали друг на друга (25.11.2026, лист 14, прогон
        /// 15:28: «1330» на «1020», «100x13» на «50»). Затем — сверка после пересчёта (Hold). Не запомнено — ReflectTexts.
        /// </summary>
        private int MirrorTexts(Dimension dim, Line line, View view, ViewState state, DimensionState s, string head)
        {
            var across = view.ViewDirection.CrossProduct(line.Direction);
            if (across.GetLength() < Eps) return 0;
            across = across.Normalize();
            if (MapVector(across).DotProduct(across) > -0.5) return 0;
            if (s.Texts.Count == 0 || s.Texts.Any(t => t.Origin == null || t.Text == null)) return ReflectTexts(dim, line, view);
            var segments = new List<Tuple<Func<XYZ>, Func<XYZ>, Action<XYZ>>>();
            if (dim.NumberOfSegments == 0)
                segments.Add(Tuple.Create<Func<XYZ>, Func<XYZ>, Action<XYZ>>(() => dim.Origin, () => dim.TextPosition, p => dim.TextPosition = p));
            else
                foreach (DimensionSegment seg in dim.Segments)
                {
                    var g = seg;
                    segments.Add(Tuple.Create<Func<XYZ>, Func<XYZ>, Action<XYZ>>(() => g.Origin, () => g.TextPosition, p => g.TextPosition = p));
                }
            if (segments.Count != s.Texts.Count) return ReflectTexts(dim, line, view);
            var mapped = s.Texts.Select(t => Map(t.Origin)).ToList();
            var moved = 0;
            foreach (var g in segments)
            {
                var o = Try(g.Item1);
                if (o == null) continue;
                var j = Enumerable.Range(0, mapped.Count).OrderBy(k => mapped[k].DistanceTo(o)).First();
                var was = s.Texts[j];
                try
                {
                    var shift = Map(was.Text) - Map(was.Origin);
                    g.Item3(o + shift);
                    moved++;
                    if (state.Right != null && state.Up != null)
                    {
                        var mm = 304.8 / Math.Max(1, view.Scale);
                        var b = was.Text - was.Origin;
                        _report.Debug.Add(head + $"надпись «{(j < s.Values.Count ? Mm(new[] { s.Values[j] }) : "?")}» сегмента {j + 1}: до отражения от сегмента " +
                                          $"({b.DotProduct(state.Right) * mm:0.#}; {b.DotProduct(state.Up) * mm:0.#}) мм листа, теперь " +
                                          $"({shift.DotProduct(view.RightDirection) * mm:0.#}; {shift.DotProduct(view.UpDirection) * mm:0.#})");
                    }
                }
                catch (Autodesk.Revit.Exceptions.ApplicationException)
                {
                    // надпись не двигается — как поставил Revit
                }
            }
            // без сверки с пересчётом (Hold): Regenerate посреди вида перепривязывал вертикальные размеры — «940 / 860 / 1400» стал
            // «940 / 2260 / 6000» (прогон 25.11 16:40, листы 21–22)
            return moved;
        }

        /// <summary>
        /// Размер, отражённый вместе с элементами поперёк своей линии (вертикальный на разрезе при отражении по ширине листа):
        /// Revit оставляет надпись с прежней стороны линии, а чертёж вокруг отражён — надпись ложится туда, где теперь марки
        /// (25.11.2026, лист 14 Фм-1: «5;6» на «2080», «1;2» на «1120»). Надписи (и концы выносок) — зеркально через линию.
        /// Только на разрезах и фасадах. Сколько перенесено.
        /// </summary>
        private int ReflectTexts(Dimension dim, Line line, View view)
        {
            var across = view.ViewDirection.CrossProduct(line.Direction);
            if (across.GetLength() < Eps) return 0;
            across = across.Normalize();
            // отражение меняет сторону поперёк линии — только тогда
            if (MapVector(across).DotProduct(across) > -0.5) return 0;
            var o = line.Origin;
            var moved = 0;
            void One(Func<XYZ> getText, Action<XYZ> setText, Func<XYZ> getLeader, Action<XYZ> setLeader)
            {
                var t = Try(getText);
                if (t == null) return;
                var d = (t - o).DotProduct(across);
                if (Math.Abs(d) < 1e-4) return;
                var leader = Try(getLeader);
                try
                {
                    setText(t - across * (2 * d));
                    moved++;
                    if (leader != null)
                    {
                        var dl = (leader - o).DotProduct(across);
                        try { setLeader(leader - across * (2 * dl)); }
                        catch (Autodesk.Revit.Exceptions.ApplicationException) { }
                    }
                }
                catch (Autodesk.Revit.Exceptions.ApplicationException)
                {
                    // надпись не двигается — как поставил Revit
                }
            }
            if (dim.NumberOfSegments == 0)
                One(() => dim.TextPosition, p => dim.TextPosition = p, () => dim.LeaderEndPosition, p => dim.LeaderEndPosition = p);
            else
                foreach (DimensionSegment seg in dim.Segments)
                {
                    var g = seg;
                    One(() => g.TextPosition, p => g.TextPosition = p, () => g.LeaderEndPosition, p => g.LeaderEndPosition = p);
                }
            return moved;
        }

        /// <summary>Решение размера, как в Place, без движения: как на листе (true), отражён (false), на месте или не понять — null.</summary>
        private bool? Decide(View view, ViewState state, Dimension dim, DimensionState s, out bool datum)
        {
            datum = false;
            if (s.Origin == null || !(dim.Curve is Line line)) return null;
            var origin = Snapshot.Origin(dim);
            var along = line.Direction;
            var normal = view.ViewDirection;
            XYZ Across(XYZ v)
            {
                var r = v - along * v.DotProduct(along);
                return r - normal * r.DotProduct(normal);
            }
            var shift = Across(Keep(view, state, s.LinePoint ?? s.Origin) - (s.LinePoint != null ? line.Origin : origin));
            var mm = 304.8 / Math.Max(1, view.Scale);
            if (shift.GetLength() * mm < 0.2) return null;
            var datums = Datums(dim.References, out var total);
            if (datums * 2 > total)
            {
                datum = true;
                return true;
            }
            var outside = Outside(state, s);
            var across = view.ViewDirection.CrossProduct(along);
            if (across.GetLength() <= Eps) return false;
            across = across.Normalize();
            var reachMirrored = Reach(view, dim, across, line.Origin, out var counted);
            var reachKept = Reach(view, dim, across, line.Origin + shift, out _);
            var both = counted * 2 > total && reachMirrored * mm < 0.5 && reachKept * mm < 0.5;
            var closer = !both && outside && counted * 2 > total && reachKept * mm <= reachMirrored * mm + 0.5;
            return both || closer;
        }

        private void Place(View view, ViewState state, Dimension dim, DimensionState s)
        {
            var head = $"размер | {view.Name} | {RevitCompat.Value(dim.Id)} | {Mm(s.Values)} | ";
            if (s.Origin == null || !(dim.Curve is Line line))
            {
                _report.Debug.Add(head + (s.Origin == null ? "начало не запомнено" : "линия не прямая: " + dim.Curve?.GetType().Name));
                return;
            }
            var origin = Snapshot.Origin(dim);
            var along = line.Direction;
            var normal = view.ViewDirection;
            XYZ Across(XYZ v)
            {
                var r = v - along * v.DotProduct(along);
                return r - normal * r.DotProduct(normal);
            }
            // сторона — по самой размерной линии (LinePoint), не по серединам сегментов
            var lineTarget = Keep(view, state, s.LinePoint ?? s.Origin);
            var shift = Across(lineTarget - (s.LinePoint != null ? line.Origin : origin));
            var target = origin + shift;
            var bySegments = Across(Keep(view, state, s.Origin) - origin);
            var scale = Math.Max(1, view.Scale);
            var mm = 304.8 / scale;
            // меньше 0,2 мм на листе — на месте
            if (shift.GetLength() * mm < 0.2)
            {
                _report.Debug.Add(head + "на месте");
                return;
            }
            // как на листе — только цепочки по осям (больше половины ссылок — оси и уровни): «оси снизу, размеры по осям снизу —
            // снизу» (16.11.2026). Остальные — вместе со своими элементами, как их отразил Revit: «600» и «2700» на листе 6 после
            // отражения должны быть с другой стороны (17.11.2026); правила «по расстоянию до элементов» (16–17.11) давали то одно,
            // то другое — цепочка «16000» уходила наверх, «600» оставался наверху
            var datums = Datums(dim.References, out var total);
            var outside = Outside(state, s);
            var info = $"сдвиг на прежнюю сторону {shift.GetLength() * mm:0.#} мм листа; ссылок на оси и уровни {datums} из {total}" +
                       (outside ? "; снаружи чертежа" : "") +
                       ((bySegments - shift).GetLength() * mm > 1 ? $"; по серединам сегментов было бы {bySegments.GetLength() * mm:0.#} мм — середины не на линии" : "");
            // элементы размера доходят до обеих сторон — от линии и там, и там до них 0: как на листе (19.11.2026, лист 7 Фм-1,
            // «Схема армирования приямка в верхней зоне»: цепочка «100 / 200×9» по стержням во всю высоту — «по исходному
            // чертежу должна быть снизу»). Когда хоть с одной стороны элементы не доходят — как прежде, вместе с элементами
            // («600», «2700», «16000» на листе 6: отражённый 0–10 мм, как на листе 7–170 мм)
            var both = false;
            // снаружи чертежа и «как на листе» до элементов не дальше, чем отражённый, — как на листе (23.11.2026, лист 7 Фм-1,
            // «Схема верхнего армирования приямка»: видимая цепочка «100 / 200×9» — это размер «100 / 1800» по стержням во всю
            // высоту приямка, отражённый 21,8 мм, как на листе 14,5 мм; неделю правилась аннотация нескольких стержней 4703701,
            // которой на листе не видно). «600», «2700», «16000» листа 6 (17.11) под это не попадают: у них как на листе — 7–170 мм
            var closer = false;
            if (datums * 2 <= total)
            {
                var across = view.ViewDirection.CrossProduct(along);
                if (across.GetLength() > Eps)
                {
                    across = across.Normalize();
                    var reachMirrored = Reach(view, dim, across, line.Origin, out var counted);
                    var reachKept = Reach(view, dim, across, line.Origin + shift, out _);
                    info += $"; до элементов: отражённый {reachMirrored * mm:0.#} мм, как на листе {reachKept * mm:0.#} мм (понято ссылок {counted} из {total})";
                    both = counted * 2 > total && reachMirrored * mm < 0.5 && reachKept * mm < 0.5;
                    closer = !both && outside && counted * 2 > total && reachKept * mm <= reachMirrored * mm + 0.5;
                }
            }
            // цепочки с одной стороны чертежа — заодно (25.11.2026, лист 16 Фм-1: из пяти вертикальных цепочек две остались, три
            // отразились — левая «50 / 100x13» пришла на оставшиеся слева «1400»): решение ряда — по большинству (SideVotes)
            var own = !(datums * 2 <= total && !both && !closer);
            if (_sideKeep.TryGetValue(s.Id, out var rowKeep) && rowKeep != own)
            {
                info += rowKeep ? "; ряд с этой стороны чертежа — как на листе (большинство)" : "; ряд с этой стороны чертежа отражён (большинство)";
                own = rowKeep;
                both = closer = false;
            }
            if (!own)
            {
                _report.DimensionsMirrored++;
                // линия — в отражённое место прежней линии: Revit ставил её не туда (лист 21, СЖм-8: цепочки «1460 / 1120 / 1400»,
                // «1330 / 1020 / 1400», «1200 / 960 / 1400» сбились у края чертежа, «940 / 860 / 1400» ушла в чертёж)
                if (s.LinePoint != null)
                {
                    var mirrored = Across(Map(s.LinePoint) - line.Origin);
                    if (mirrored.GetLength() * mm > 1)
                    {
                        var who = MultiOwner(view, dim) ?? (Element)dim;
                        var wasPinned = who.Pinned;
                        if (wasPinned) who.Pinned = false;
                        ElementTransformUtils.MoveElement(_doc, who.Id, mirrored);
                        if (wasPinned) who.Pinned = true;
                        info += $"; линия Revit не в отражённом месте — сдвинута на {mirrored.GetLength() * mm:0.#} мм листа";
                        if (dim.Curve is Line moved) line = moved;
                    }
                }
                var reflected = view is ViewPlan ? 0 : MirrorTexts(dim, line, view, state, s, head);
                _report.Debug.Add(head + info + " — отражён вместе с элементами" +
                                  (reflected > 0 ? $"; надписи — на другую сторону линии: {reflected}" : ""));
                return;
            }
            // размер аннотации нескольких стержней («100 / 200×9», 19.11.2026) принадлежит ей — Revit ставит его обратно;
            // двигать аннотацию (вместе с размером и маркой)
            var owner = MultiOwner(view, dim);
            var moving = owner ?? (Element)dim;
            var pinned = moving.Pinned;
            if (pinned) moving.Pinned = false;
            ElementTransformUtils.MoveElement(_doc, moving.Id, shift);
            if (pinned) moving.Pinned = true;
            _doc.Regenerate();
            // встал ли: не встал — ещё до двух попыток на остаток (журнал 19.11: «сдвиг 36 мм», а цепочка осталась наверху)
            XYZ Rest()
            {
                var now = s.LinePoint != null ? (dim.Curve as Line)?.Origin : Snapshot.Origin(dim);
                if (now == null) return XYZ.Zero;
                return Across((s.LinePoint != null ? lineTarget : target) - now);
            }
            var tries = 0;
            for (var rest = Rest(); rest.GetLength() * mm > 1 && tries < 2; rest = Rest(), tries++)
            {
                if (pinned) moving.Pinned = false;
                ElementTransformUtils.MoveElement(_doc, moving.Id, rest);
                if (pinned) moving.Pinned = true;
                _doc.Regenerate();
            }
            if (tries > 0) info += $"; встал не сразу — ещё попыток {tries}";
            var texts = KeepTexts(view, state, dim, s, along, Across, mm);
            if (texts > 0) info += $"; вынесенных чисел на прежнюю сторону линии {texts}";
            var miss = Rest().GetLength() * mm;
            info += (owner != null ? "; аннотация нескольких стержней " + RevitCompat.Value(owner.Id) + " — двигается она" : "") +
                    (miss > 1 ? $"; НЕ ВСТАЛ: до места {miss:0.#} мм листа" : "");
            _report.DimensionsMoved++;
            if (both || closer) _report.DimensionsBoth++;
            if (outside)
            {
                _report.DimensionsOutside++;
                Remember(view, state, (dim.Curve as Line)?.Origin ?? origin + shift, along);
            }
            _report.Debug.Add(head + info + (both ? " — элементы с обеих сторон, как на листе"
                : closer ? " — снаружи чертежа, как на листе до элементов не дальше — как на листе" : " — как на листе"));
        }

        /// <summary>
        /// Числа сегментов размера, оставленного как на листе: поперёк линии — с той же стороны, что на листе, вдоль — как отразились
        /// с элементами (23.11.2026, лист 7 Фм-1: «100» цепочки «100 / 200×9» вынесена выноской вниз, после отражения ушла наверх —
        /// «этот 100 должен быть всё-таки снизу»). Двигаются только числа, которые стоят не там (обычные — над линией — не трогаются).
        /// Сегмент после отражения — тот, чьё начало ближе к отражённому прежнему началу (порядок цепочки отражение переворачивает).
        /// </summary>
        private int KeepTexts(View view, ViewState state, Dimension dim, DimensionState s, XYZ along, Func<XYZ, XYZ> across, double mm)
        {
            var now = new List<(XYZ Origin, Func<XYZ> Get, Action<XYZ> Set, Func<bool> Adjustable)>();
            if (dim.NumberOfSegments == 0)
                now.Add((dim.Origin, () => dim.TextPosition, p => dim.TextPosition = p, () => dim.IsTextPositionAdjustable()));
            else
                foreach (DimensionSegment seg in dim.Segments)
                {
                    var g = seg;
                    now.Add((g.Origin, () => g.TextPosition, p => g.TextPosition = p, () => g.IsTextPositionAdjustable()));
                }
            // смещение числа от начала сегмента — в мм листа: вправо / вверх по виду
            string Rel(XYZ v) => v == null ? "—" : string.Format(CultureInfo.InvariantCulture, "({0:0.#}; {1:0.#})",
                v.DotProduct(view.RightDirection) * mm, v.DotProduct(view.UpDirection) * mm);
            var head = $"число | {view.Name} | {RevitCompat.Value(dim.Id)} | ";
            var moved = 0;
            var used = new HashSet<int>();
            for (var k = 0; k < s.Texts.Count; k++)
            {
                var t = s.Texts[k];
                var line = head + $"сегмент {k + 1} из {s.Texts.Count} (после отражения сегментов {now.Count}): ";
                if (t.Origin == null || t.Text == null)
                {
                    _report.Debug.Add(line + "до отражения не запомнено (" + (t.Origin == null ? "начало" : "число") + ")");
                    continue;
                }
                var d = t.Text - t.Origin;
                line += "было " + Rel(d);
                var mapped = Map(t.Origin);
                var best = -1;
                var bestDistance = double.MaxValue;
                for (var i = 0; i < now.Count; i++)
                {
                    if (used.Contains(i) || now[i].Origin == null) continue;
                    var dl = Math.Abs((now[i].Origin - mapped).DotProduct(along));
                    if (dl < bestDistance) { bestDistance = dl; best = i; }
                }
                // дальше 1 мм листа вдоль линии — не тот сегмент
                if (best < 0 || bestDistance * mm > 1)
                {
                    _report.Debug.Add(line + (best < 0 ? "; сегмент после отражения не найден" : $"; ближайший сегмент {best + 1} — в {bestDistance * mm:0.#} мм, не он"));
                    continue;
                }
                used.Add(best);
                var n = now[best];
                try
                {
                    var current = n.Get();
                    line += $"; сегмент {best + 1}, сейчас {Rel(current - n.Origin)}";
                    var kept = Keep(view, state, t.Origin + d) - Keep(view, state, t.Origin);
                    var mirrored = MapVector(d);
                    var offset = across(kept) + (mirrored - across(mirrored));
                    var want = n.Origin + offset;
                    want = want + view.ViewDirection * (current - want).DotProduct(view.ViewDirection);
                    line += $", надо {Rel(want - n.Origin)}";
                    if ((want - current).GetLength() * mm < 0.5)
                    {
                        _report.Debug.Add(line + " — на месте");
                        continue;
                    }
                    if (!n.Adjustable())
                    {
                        _report.Debug.Add(line + " — Revit не даёт двигать число (IsTextPositionAdjustable)");
                        continue;
                    }
                    n.Set(want);
                    _doc.Regenerate();
                    var after = n.Get();
                    var miss = (want - after).GetLength() * mm;
                    line += $", стало {Rel(after - n.Origin)}" + (miss > 0.5 ? $" — НЕ ВСТАЛО ({miss:0.#} мм)" : " — переставлено");
                    _report.Debug.Add(line);
                    if (miss <= 0.5) moved++;
                }
                catch (Autodesk.Revit.Exceptions.ApplicationException ex)
                {
                    _report.Debug.Add(line + " — ошибка: " + ex.Message);
                }
            }
            return moved;
        }

        // линии размеров снаружи чертежа, оставленных как на листе, — у текущего вида: вертикальные (x) и горизонтальные (y)
        // относительно якоря после отражения
        private readonly List<KeyValuePair<bool, double>> _kept = new List<KeyValuePair<bool, double>>();

        private void Remember(View view, ViewState state, XYZ point, XYZ along)
        {
            if (state.Anchor == null) return;
            var rel = point - Map(state.Anchor);
            if (Math.Abs(along.DotProduct(view.UpDirection)) > 0.9) _kept.Add(new KeyValuePair<bool, double>(true, rel.DotProduct(view.RightDirection)));
            else if (Math.Abs(along.DotProduct(view.RightDirection)) > 0.9) _kept.Add(new KeyValuePair<bool, double>(false, rel.DotProduct(view.UpDirection)));
        }

        /// <summary>
        /// Марка снаружи чертежа, отражённая вместе с элементом, не должна лечь на размеры, оставленные на той стороне как на
        /// листе (17.11.2026, разрез 4-4 Фм-1: «Кр3 ш.400» справа отразилась влево — на «1320»): голова марки — за крайнюю
        /// линию этих размеров, выноска остаётся у элемента. Только марки с выноской.
        /// </summary>
        private void Clear(View view, ViewState state, TagState s)
        {
            if (_kept.Count == 0 || !s.HasLeader || state.Model == null || state.Anchor == null || state.Right == null) return;
            var tag = _doc.GetElement(s.Id) as IndependentTag;
            if (tag == null || !tag.HasLeader) return;
            var a = state.Anchor;
            // габарит чертежа относительно якоря (до отражения; после — тот же: чертёж отражён вокруг якоря)
            double x0 = state.Model[0] - a.DotProduct(state.Right), x1 = state.Model[1] - a.DotProduct(state.Right);
            double y0 = state.Model[2] - a.DotProduct(state.Up), y1 = state.Model[3] - a.DotProduct(state.Up);
            var rel = tag.TagHeadPosition - Map(a);
            var hx = rel.DotProduct(view.RightDirection);
            var hy = rel.DotProduct(view.UpDirection);
            var scale = Math.Max(1, view.Scale);
            // ширина текста марки — по числу знаков, 2,5 мм шрифт
            var text = tag.TagText ?? "";
            var width = text.Split('\n').Max(l => l.Length) * 0.7 * 2.5;
            double move = 0;
            XYZ dir = null;
            var left = _kept.Where(k => k.Key && k.Value < x0).Select(k => k.Value).ToList();
            var right = _kept.Where(k => k.Key && k.Value > x1).Select(k => k.Value).ToList();
            var below = _kept.Where(k => !k.Key && k.Value < y0).Select(k => k.Value).ToList();
            var above = _kept.Where(k => !k.Key && k.Value > y1).Select(k => k.Value).ToList();
            // 19.11.2026, лист 7 Фм-1: марка «1» снизу плана ушла за цепочку по осям — в кружки осей, выноска через «4900».
            // Теперь: марка не ложится на полосу размеров — не трогать; ложится — сначала между чертежом и размерами, если там
            // хватает места, и только иначе — за размеры. Полоса размеров — их линии плюс текст (4 мм листа к чертежу) и 1 мм
            var mmFt = scale / 304.8;
            var lines = Math.Max(1, text.Split('\n').Length);
            var half = (lines * 3.5 / 2 + 1) * mmFt;
            var tw = (width / 2 + 1) * mmFt;
            string how = null;
            // сторона: координата головы, край чертежа, линии размеров, «наружу» (+1 / −1), половина марки поперёк
            bool Side(double h, double edge, List<double> dims, int outward, double size, XYZ axis)
            {
                if (dims.Count == 0 || (h - edge) * outward <= 0) return false;
                // полоса размеров: от ближней линии минус текст до дальней плюс 1 мм
                var near = outward > 0 ? dims.Min() : dims.Max();
                var far = outward > 0 ? dims.Max() : dims.Min();
                var bandIn = near - outward * (4 + 1) * mmFt;
                var bandOut = far + outward * 1 * mmFt;
                var headIn = h - outward * size;
                var headOut = h + outward * size;
                // не пересекается с полосой — на месте
                if ((headIn - bandOut) * outward > 0 || (bandIn - headOut) * outward > 0) return false;
                var room = (bandIn - edge) * outward;
                if (room >= 2 * size + 2 * mmFt)
                {
                    move = (edge + bandIn) / 2 - h;
                    how = "между чертежом и размерами";
                }
                else
                {
                    move = far + outward * (3 * mmFt + size) - h;
                    how = "за размеры снаружи чертежа";
                }
                dir = axis;
                return true;
            }
            if (!Side(hx, x0, left, -1, tw, view.RightDirection) && !Side(hx, x1, right, 1, tw, view.RightDirection) &&
                !Side(hy, y0, below, -1, half, view.UpDirection)) Side(hy, y1, above, 1, half, view.UpDirection);
            if (dir == null || Math.Abs(move) < 0.2 * mmFt) return;
            tag.TagHeadPosition += dir * move;
            _report.TagsMoved++;
            _report.Debug.Add($"марка | {view.Name} | {RevitCompat.Value(s.Id)} | «{text.Replace("\n", " ")}» | {how} — на {Math.Abs(move) * 304.8 / scale:0.#} мм листа");
        }

        /// <summary>Размерная линия до отражения — за габаритом модели на виде (поперёк линии); габарита нет — нет.</summary>
        private static bool Outside(ViewState v, DimensionState s)
        {
            var o = s.LinePoint ?? s.Origin;
            if (v.Model == null || v.Right == null || v.Up == null || s.Direction == null || o == null) return false;
            // поперёк линии в осях вида
            var ax = -s.Direction.DotProduct(v.Up);
            var ay = s.Direction.DotProduct(v.Right);
            var c = o.DotProduct(v.Right) * ax + o.DotProduct(v.Up) * ay;
            var lo = double.MaxValue;
            var hi = double.MinValue;
            foreach (var x in new[] { v.Model[0], v.Model[1] })
                foreach (var y in new[] { v.Model[2], v.Model[3] })
                {
                    var k = x * ax + y * ay;
                    lo = Math.Min(lo, k);
                    hi = Math.Max(hi, k);
                }
            return c < lo || c > hi;
        }

        /// <summary>
        /// Насколько размерная линия в точке at далека от размеряемых элементов поперёк линии (across): наибольшее из расстояний
        /// от линии до элемента — длина самой длинной выносной линии без отступа. Элемент не найден — не учитывается.
        /// </summary>
        private double Reach(View view, Dimension dim, XYZ across, XYZ at, out int counted)
        {
            var c = at.DotProduct(across);
            var worst = 0.0;
            counted = 0;
            foreach (Reference r in dim.References)
            {
                var span = Span(view, r, across);
                if (span == null) continue;
                counted++;
                var d = c < span[0] ? span[0] - c : c > span[1] ? c - span[1] : 0;
                worst = Math.Max(worst, d);
            }
            return worst;
        }

        /// <summary>Аннотация нескольких стержней, которой принадлежит размер; нет — null.</summary>
        private MultiReferenceAnnotation MultiOwner(View view, Dimension dim)
        {
            try
            {
                return new FilteredElementCollector(_doc, view.Id).OfClass(typeof(MultiReferenceAnnotation)).Cast<MultiReferenceAnnotation>()
                    .FirstOrDefault(m => m.DimensionId == dim.Id);
            }
            catch (Autodesk.Revit.Exceptions.ApplicationException)
            {
                return null;
            }
        }

        /// <summary>Сколько ссылок — на оси и уровни; total — всего ссылок.</summary>
        private int Datums(ReferenceArray references, out int total)
        {
            var n = 0;
            total = 0;
            foreach (Reference r in references)
            {
                total++;
                if (_doc.GetElement(r.ElementId) is DatumPlane) n++;
            }
            return n;
        }

        /// <summary>Сколько ссылок от линии в kept дальше, чем от линии в mirrored, больше чем на tolerance; counted — сколько поняли.</summary>
        private int Worse(View view, Dimension dim, XYZ across, XYZ mirrored, XYZ kept, double tolerance, out int counted)
        {
            var cm = mirrored.DotProduct(across);
            var ck = kept.DotProduct(across);
            var worse = 0;
            counted = 0;
            foreach (Reference r in dim.References)
            {
                var span = Span(view, r, across);
                if (span == null) continue;
                counted++;
                if (Distance(ck, span) > Distance(cm, span) + tolerance) worse++;
            }
            return worse;
        }

        private static double Distance(double c, double[] span) => c < span[0] ? span[0] - c : c > span[1] ? c - span[1] : 0;

        /// <summary>Где элемент ссылки поперёк размерной линии: [от, до]; не понять — null.</summary>
        private double[] Span(View view, Reference r, XYZ across)
        {
            var e = _doc.GetElement(r.ElementId);
            if (e == null) return null;
            var points = new List<XYZ>();
            try
            {
                if (e is DatumPlane datum)
                {
                    var c = datum.GetCurvesInView(DatumExtentType.ViewSpecific, view).FirstOrDefault();
                    if (c != null && c.IsBound) points.AddRange(new[] { c.GetEndPoint(0), c.GetEndPoint(1) });
                }
                else if (e is ReferencePlane plane)
                    points.AddRange(new[] { plane.BubbleEnd, plane.FreeEnd });
                else if (e is CurveElement curve && curve.GeometryCurve != null)
                    points.AddRange(curve.GeometryCurve.Tessellate());
                else
                {
                    Collect(e.GetGeometryObjectFromReference(r), points);
                    // у семейства без своей геометрии точки — в координатах семейства: вне рамки элемента — перевести
                    if (points.Count > 0 && e is Instance instance && e.get_BoundingBox(null) is BoundingBoxXYZ box && !points.All(p => Inside(box, p)))
                    {
                        var transform = instance.GetTotalTransform();
                        points = points.Select(transform.OfPoint).ToList();
                    }
                }
            }
            catch (Autodesk.Revit.Exceptions.ApplicationException)
            {
                points.Clear();
            }
            if (points.Count == 0 && e.get_BoundingBox(view) is BoundingBoxXYZ b)
                for (var i = 0; i < 8; i++)
                    points.Add(b.Transform.OfPoint(new XYZ((i & 1) == 0 ? b.Min.X : b.Max.X, (i & 2) == 0 ? b.Min.Y : b.Max.Y, (i & 4) == 0 ? b.Min.Z : b.Max.Z)));
            if (points.Count == 0) return null;
            var values = points.Select(p => p.DotProduct(across)).ToList();
            return new[] { values.Min(), values.Max() };
        }

        private static void Collect(GeometryObject g, List<XYZ> points)
        {
            switch (g)
            {
                case Face face:
                    foreach (EdgeArray loop in face.EdgeLoops)
                        foreach (Edge edge in loop) points.AddRange(edge.Tessellate());
                    break;
                case Edge edge:
                    points.AddRange(edge.Tessellate());
                    break;
                case Curve curve when curve.IsBound:
                    points.AddRange(curve.Tessellate());
                    break;
                case Point point:
                    points.Add(point.Coord);
                    break;
            }
        }

        private static bool Inside(BoundingBoxXYZ box, XYZ p)
        {
            // 0,1 фута — запас на округление рамки
            const double pad = 0.1;
            var q = box.Transform.Inverse.OfPoint(p);
            return q.X >= box.Min.X - pad && q.X <= box.Max.X + pad && q.Y >= box.Min.Y - pad && q.Y <= box.Max.Y + pad &&
                   q.Z >= box.Min.Z - pad && q.Z <= box.Max.Z + pad;
        }

        private static string P(XYZ p) => p == null ? "—" :
            string.Format(CultureInfo.InvariantCulture, "({0:0.#}; {1:0.#}; {2:0.#})", p.X * 304.8, p.Y * 304.8, p.Z * 304.8);

        private static string D(XYZ v) => v == null ? "—" :
            string.Format(CultureInfo.InvariantCulture, "({0:0.###}; {1:0.###}; {2:0.###})", v.X, v.Y, v.Z);

        /// <summary>Значения размера — те же, что до отражения (порядок цепочки отражение переворачивает); иначе — строка итога.</summary>
        private void CheckValues(View view, Dimension dim, DimensionState s)
        {
            if (s.Values.Count == 0 || SameValues(dim, s)) return;
            _report.DimensionsChanged++;
            _report.Add(view, dim.Id, "размер " + RevitCompat.Value(dim.Id), "значения изменились: было " + Mm(s.Values) + ", стало " + Mm(Values(dim)));
        }

        private static List<double> Values(Dimension dim)
        {
            var now = new List<double>();
            if (dim.NumberOfSegments == 0) { if (dim.Value.HasValue) now.Add(dim.Value.Value); }
            else foreach (DimensionSegment seg in dim.Segments) if (seg.Value.HasValue) now.Add(seg.Value.Value);
            return now;
        }

        private static bool SameValues(Dimension dim, DimensionState s)
        {
            var a = s.Values.OrderBy(v => v).ToList();
            var b = Values(dim).OrderBy(v => v).ToList();
            // полмиллиметра
            const double tolerance = 0.5 / 304.8;
            return a.Count == b.Count && a.Zip(b, (x, y) => Math.Abs(x - y)).All(d => d < tolerance);
        }

        // ссылка на стержень: «…:<стержень>:11NN000» — тройками: ось, грань, другая грань (на разрезе вдоль стержня — 1100000,
        // 1101000, 1102000; на сечении, где стержень — кружок, — 1106000, 1107000, 1108000; лист 14 Фм-1, 25.11.2026)
        private static readonly Regex RebarFace = new Regex(@":11(\d\d)(\d{3})$");

        /// <summary>Другая грань стержня той же тройки; ось или не стержень — null.</summary>
        private static string OtherFace(string stable)
        {
            var m = RebarFace.Match(stable);
            if (!m.Success) return null;
            var n = int.Parse(m.Groups[1].Value, CultureInfo.InvariantCulture);
            var k = n % 3;
            if (k == 0) return null;
            var other = k == 1 ? n + 1 : n - 1;
            // последние три цифры — участок стержня (у хомута — 1101001, 1101002: лист 17, «50 / 1300 / 50» стало «58 / 1300 / 42»)
            return stable.Substring(0, m.Index) + ":11" + other.ToString("00", CultureInfo.InvariantCulture) + m.Groups[2].Value;
        }

        /// <summary>
        /// Размер до грани стержня после отражения — до другой грани (разработчик, 25.11.2026: «привязка слетает к другой грани
        /// стержня»; лист 14 Фм-1: «90 *» стало «112 *», «110» — «88», разница — диаметр). Грани у стержня Revit нумерует по его
        /// собственным направлениям, отражение их меняет местами. Значения не те — ссылки на грани стержней меняются на другие
        /// той же тройки (1101000 ↔ 1102000, 1107000 ↔ 1108000 — OtherFace), размер строится заново на той же линии; значения
        /// сошлись — новый вместо прежнего, с надписями на прежних местах, нет — как был.
        /// </summary>
        private Dimension RebarFaces(View view, ViewState state, Dimension dim, DimensionState s)
        {
            if (s.Values.Count == 0 || SameValues(dim, s) || !(dim.Curve is Line line)) return dim;
            var head = $"грани стержней | {view.Name} | {RevitCompat.Value(dim.Id)} | {Mm(s.Values)} | ";
            var refs = new ReferenceArray();
            var swapped = 0;
            try
            {
                foreach (Reference r in dim.References)
                {
                    var other = OtherFace(r.ConvertToStableRepresentation(_doc));
                    if (other == null)
                    {
                        // как есть: ось, пересобранная из текста, у нового размера пропадала (25.11.2026, лист 14 — без «200» у оси)
                        refs.Append(r);
                        continue;
                    }
                    swapped++;
                    refs.Append(Reference.ParseFromStableRepresentation(_doc, other));
                }
            }
            catch (Autodesk.Revit.Exceptions.ApplicationException ex)
            {
                _report.Debug.Add(head + "ссылки не прочитать — " + ex.Message.Split('\n')[0]);
                return dim;
            }
            // ссылки на стержни, для которых правило пар граней не сработало (коды вроде «1200000») — тоже в перебор
            var rebarRefs = 0;
            foreach (Reference r in refs)
                try { if (Variants(r.ConvertToStableRepresentation(_doc)).Count > 0) rebarRefs++; }
                catch (Autodesk.Revit.Exceptions.ApplicationException) { }
            if (swapped == 0 && rebarRefs == 0)
            {
                _report.Debug.Add(head + $"стало {Mm(Values(dim))}; ссылок на грани стержней нет — не перестроен");
                return dim;
            }
            var was = Mm(Values(dim));
            using (var st = new SubTransaction(_doc))
            {
                try
                {
                    st.Start();
                    var o = line.Origin;
                    var d = line.Direction;
                    var created = Create(view, Line.CreateBound(o - d, o + d), refs, dim.DimensionType);
                    if (created != null && created.References.Size < refs.Size)
                    {
                        // Revit не взял ссылку (25.11.2026, лист 14: 64 → 63, без «200» у оси) — ссылки осей, уровней и опорных
                        // плоскостей, которых нет в новом размере, — заново с самих элементов, и ещё раз
                        var again = Datums(refs, created, out var renewed);
                        if (renewed > 0)
                        {
                            var lostText = Lost(refs, created);
                            _doc.Delete(created.Id);
                            created = Create(view, Line.CreateBound(o - d, o + d), again, dim.DimensionType);
                            _report.Debug.Add(head + $"Revit не взял ссылки{lostText}; осей и уровней заново: {renewed}, " +
                                              $"ссылок теперь {created?.References.Size.ToString() ?? "—"} из {again.Size}");
                            refs = again;
                        }
                    }
                    if (!_noSearch && created != null && !SameValues(created, s) && created.References.Size == refs.Size)
                    {
                        // обычная замена граней не дала прежних значений — перебор соседних кодов граней по одному стержню
                        // (25.11.2026, прогон 14–41: коды «1200102», «1110003» — правило пар граней на них не срабатывает)
                        var found = Search(view, line, dim.DimensionType, refs, s, created, out var tries);
                        _report.Debug.Add(head + $"перебор граней: попыток {tries}, " +
                                          (SameValues(found, s) ? "значения сошлись" : $"лучшее {Mm(Values(found))}"));
                        created = found;
                    }
                    if (created == null || !SameValues(created, s))
                    {
                        var got = created == null ? "не построен" : Mm(Values(created)) + $" (ссылок {refs.Size} → {created.References.Size}" +
                                  Lost(refs, created) + ")";
                        st.RollBack();
                        _report.Debug.Add(head + $"стало {was}; другие грани ({swapped} ссылок) — {got}, не помогло, оставлен");
                        return dim;
                    }
                    CopyTexts(dim, created);
                    // надписи — с размера, отражённого Revit (прогон 12:08 — «всё норм»), а стоявшие до отражения посередине своего
                    // сегмента («200x8», «200x10») — снова посередине (прогон 12:23: все по местам до отражения — вынесенные ушли
                    // под линию; разработчик: «просил двигать только моменты 200х8 и подобные»)
                    // места надписей нового размера, пока Revit их не двигал, — посередине сегментов, без выносок
                    var defaults = new List<XYZ[]>();
                    foreach (DimensionSegment seg in created.Segments) defaults.Add(new[] { Try(() => seg.TextPosition), Try(() => seg.LeaderEndPosition) });
                    var moved = CopyPositions(dim, created, out var changed);
                    var middle = Positions(view, state, created, s, defaults, changed);
                    _report.Debug.Add(head + $"надписи сегментов — на места прежнего размера: {moved}" +
                                      (middle >= 0 ? $", посередине сегмента, как до отражения: {middle} (середины в парах расходятся до {Worst:0.#} мм модели)" : ""));
                    var how = DeleteOld(view, dim, dim.Id);
                    // после удаления прежнего и пересчёта Revit может сдвинуть расставленные надписи (25.11.2026, лист 14: те же
                    // 59 надписей на те же места — в 14:43 встали, в 15:20 ушли вниз на длинных выносках) — сверить и вернуть
                    if (how == null) Hold(view, created, head);
                    if (how != null)
                    {
                        st.RollBack();
                        _report.Debug.Add(head + $"прежний не удалить ({how}) — оставлен");
                        return dim;
                    }
                    st.Commit();
                    _report.DimensionsRebuilt++;
                    _report.Debug.Add(head + $"стало {was}; ссылки на другие грани ({swapped}) — значения как до отражения, новый {RevitCompat.Value(created.Id)}");
                    return created;
                }
                catch (Autodesk.Revit.Exceptions.ApplicationException ex)
                {
                    if (st.HasStarted() && !st.HasEnded()) st.RollBack();
                    _report.Debug.Add(head + "не перестроен — " + ex.Message.Split('\n')[0]);
                    return _doc.GetElement(dim.Id) as Dimension ?? dim;
                }
            }
        }

        /// <summary>
        /// Те же ссылки, но не взятые Revit в новый размер ссылки осей, уровней и опорных плоскостей — заново с самих элементов
        /// (ось — Reference(ось), уровень и опорная плоскость — их плоскость); renewed — сколько заменено.
        /// </summary>
        private ReferenceArray Datums(ReferenceArray refs, Dimension created, out int renewed)
        {
            renewed = 0;
            var kept = new HashSet<string>();
            foreach (Reference r in created.References) kept.Add(r.ConvertToStableRepresentation(_doc));
            var result = new ReferenceArray();
            foreach (Reference r in refs)
            {
                if (!kept.Contains(r.ConvertToStableRepresentation(_doc)))
                {
                    var e = _doc.GetElement(r.ElementId);
                    Reference fresh = null;
                    if (e is Grid grid) fresh = new Reference(grid);
                    else if (e is Level level) fresh = level.GetPlaneReference();
                    else if (e is ReferencePlane plane) fresh = plane.GetReference();
                    if (fresh != null)
                    {
                        result.Append(fresh);
                        renewed++;
                        continue;
                    }
                }
                result.Append(r);
            }
            return result;
        }

        // код ссылки на стержень — последние семь цифр стабильной записи
        private static readonly Regex RebarCode = new Regex(@":(\d{7})$");

        /// <summary>Соседние коды грани стержня: две цифры грани ±1, ±2, последняя цифра ±1, вторая цифра 1 ↔ 2.</summary>
        private static List<string> Variants(string stable)
        {
            var m = RebarCode.Match(stable);
            var result = new List<string>();
            if (!m.Success || !stable.Contains(":20000")) return result;
            var c = m.Groups[1].Value;
            var head = stable.Substring(0, m.Index + 1);
            var nn = int.Parse(c.Substring(2, 2), CultureInfo.InvariantCulture);
            foreach (var dn in new[] { 1, -1, 2, -2 })
                if (nn + dn >= 0 && nn + dn <= 99)
                    result.Add(head + c.Substring(0, 2) + (nn + dn).ToString("00", CultureInfo.InvariantCulture) + c.Substring(4));
            var last = c[6] - '0';
            foreach (var dl in new[] { 1, -1 })
                if (last + dl >= 0 && last + dl <= 9)
                    result.Add(head + c.Substring(0, 6) + (last + dl).ToString(CultureInfo.InvariantCulture));
            if (c[1] == '1' || c[1] == '2') result.Add(head + c[0] + (c[1] == '1' ? '2' : '1') + c.Substring(2));
            return result.Distinct().Where(v => v != stable).ToList();
        }

        private static double Error(List<double> now, List<double> was)
        {
            if (now.Count != was.Count) return double.MaxValue;
            var a = now.OrderBy(v => v).ToList();
            var b = was.OrderBy(v => v).ToList();
            return a.Zip(b, (x, y) => Math.Abs(x - y)).Sum();
        }

        /// <summary>
        /// Перебор: по одной ссылке на стержень — соседние коды (Variants); размер строится заново, лучший по расхождению
        /// значений с прежними оставляется (каждый пробный удаляется). Не больше 80 попыток.
        /// </summary>
        private Dimension Search(View view, Line line, DimensionType type, ReferenceArray refs, DimensionState s, Dimension created, out int tries)
        {
            tries = 0;
            var list = new List<Reference>();
            foreach (Reference r in refs) list.Add(r);
            var best = created;
            var bestError = Error(Values(created), s.Values);
            var o = line.Origin;
            var d = line.Direction;
            for (var i = 0; i < list.Count && bestError > 0.5 / 304.8 && tries < 80; i++)
            {
                string stable;
                try { stable = list[i].ConvertToStableRepresentation(_doc); }
                catch (Autodesk.Revit.Exceptions.ApplicationException) { continue; }
                foreach (var alt in Variants(stable))
                {
                    if (tries >= 80) break;
                    Reference ar;
                    try { ar = Reference.ParseFromStableRepresentation(_doc, alt); }
                    catch (Autodesk.Revit.Exceptions.ApplicationException) { continue; }
                    var trial = new ReferenceArray();
                    for (var j = 0; j < list.Count; j++) trial.Append(j == i ? ar : list[j]);
                    Dimension test = null;
                    tries++;
                    try { test = Create(view, Line.CreateBound(o - d, o + d), trial, type); }
                    catch (Autodesk.Revit.Exceptions.ApplicationException) { test = null; }
                    if (test == null) continue;
                    var e = test.References.Size == list.Count ? Error(Values(test), s.Values) : double.MaxValue;
                    if (e < bestError)
                    {
                        _doc.Delete(best.Id);
                        best = test;
                        bestError = e;
                        list[i] = ar;
                    }
                    else _doc.Delete(test.Id);
                }
            }
            return best;
        }

        /// <summary>Какие ссылки Revit не взял в новый размер — для разбора: стабильная запись, категория и имя элемента.</summary>
        private string Lost(ReferenceArray refs, Dimension created)
        {
            try
            {
                var kept = new HashSet<string>();
                foreach (Reference r in created.References) kept.Add(r.ConvertToStableRepresentation(_doc));
                var lost = new List<string>();
                foreach (Reference r in refs)
                {
                    var stable = r.ConvertToStableRepresentation(_doc);
                    if (kept.Contains(stable)) continue;
                    var e = _doc.GetElement(r.ElementId);
                    lost.Add($"{stable} — {e?.Category?.Name ?? "—"} «{e?.Name}» {RevitCompat.Value(r.ElementId)}");
                }
                return lost.Count == 0 ? "" : "; не взяты: " + string.Join("; ", lost);
            }
            catch (Autodesk.Revit.Exceptions.ApplicationException ex)
            {
                return "; не взятые не прочитать — " + ex.Message.Split('\n')[0];
            }
        }

        /// <summary>
        /// Места надписей и концы их выносок — с прежнего размера на новый (25.11.2026, лист 14: у перестроенного размера все
        /// надписи легли на линию друг на друга, у прежнего «90 *» стояли на выносках). Сегменты — по ближайшей середине: ссылки
        /// те же, грань стержня сменилась — середина сдвинулась на полдиаметра. Сколько поставлено.
        /// </summary>
        private static int CopyPositions(Dimension from, Dimension to, out HashSet<int> changed)
        {
            var moved = 0;
            changed = new HashSet<int>();
            void Copy(Func<XYZ> getText, Action<XYZ> setText, Func<XYZ> getLeader, Action<XYZ> setLeader)
            {
                try
                {
                    var leader = Try(getLeader);
                    setText(getText());
                    moved++;
                    // конец выноски — после надписи: без вынесенной надписи выноски нет
                    if (leader != null)
                        try { setLeader(leader); }
                        catch (Autodesk.Revit.Exceptions.ApplicationException) { }
                }
                catch (Autodesk.Revit.Exceptions.ApplicationException)
                {
                    // надпись не двигается (Revit не даёт) — как поставил Revit
                }
            }
            if (from.NumberOfSegments == 0 || to.NumberOfSegments == 0)
            {
                if (from.NumberOfSegments == 0 && to.NumberOfSegments == 0)
                    Copy(() => from.TextPosition, p => to.TextPosition = p, () => from.LeaderEndPosition, p => to.LeaderEndPosition = p);
                return moved;
            }
            // сегменты — по порядку (ссылки те же, сегментов столько же), с той же стороны цепочки: по ближайшей середине два
            // соседних «110» брали надпись одного прежнего — легли друг на друга (прогон 25.11 11:56, лист 14)
            var old = new List<DimensionSegment>();
            foreach (DimensionSegment seg in from.Segments) old.Add(seg);
            var now = new List<DimensionSegment>();
            foreach (DimensionSegment seg in to.Segments) now.Add(seg);
            if (old.Count != now.Count || old.Count == 0) return moved;
            var n = old.Count;
            // пары — по месту: ближайшие середины, каждый прежний — один раз (по порядку не годится: Revit нумерует сегменты
            // нового размера то так, то наоборот, то вперемешку — прогоны 25.11 15:20 и 16:40, лист 14: надписи «лесенкой» вниз)
            var match = new int[n];
            for (var i = 0; i < n; i++) match[i] = -1;
            var takenOld = new bool[n];
            var pairs = new List<Tuple<double, int, int>>();
            for (var i = 0; i < n; i++)
                for (var j = 0; j < n; j++)
                    pairs.Add(Tuple.Create(now[i].Origin.DistanceTo(old[j].Origin), i, j));
            foreach (var t in pairs.OrderBy(t => t.Item1))
            {
                if (match[t.Item2] >= 0 || takenOld[t.Item3]) continue;
                match[t.Item2] = t.Item3;
                takenOld[t.Item3] = true;
            }
            for (var i = 0; i < n; i++)
            {
                if (match[i] < 0) continue;
                var pair = old[match[i]];
                var target = now[i];
                // значение у прежнего (отражённого Revit) другое — грань стержня сменилась, и Revit сбросил её надпись на линию
                if (Math.Abs((pair.Value ?? 0) - (target.Value ?? 0)) > 0.5 / 304.8) changed.Add(i);
                Copy(() => pair.TextPosition, p => target.TextPosition = p, () => pair.LeaderEndPosition, p => target.LeaderEndPosition = p);
            }
            return moved;
        }

        /// <summary>
        /// Надписи, стоявшие до отражения посередине своего сегмента, без выноски (сдвиг вдоль линии до 5 мм модели, от линии —
        /// до 100 мм), — снова посередине: середина сегмента нового размера + прежний сдвиг, отражённый с чертежом (25.11.2026,
        /// лист 14: с размера, отражённого Revit, «200x10» вставала под выноску «90 *» — Revit двигает надписи, когда меняются
        /// значения). Вынесенные надписи не трогаются: по местам до отражения они уходили под линию (прогон 12:23). Сколько
        /// поставлено; −1 — до отражения не запомнены (файл прежней сборки).
        /// </summary>
        // наибольшее расхождение середин сегментов в паре при последней расстановке надписей, мм модели — для разбора
        private double Worst;

        private int Positions(View view, ViewState state, Dimension created, DimensionState s, List<XYZ[]> defaults, HashSet<int> changed)
        {
            var now = new List<DimensionSegment>();
            foreach (DimensionSegment seg in created.Segments) now.Add(seg);
            var n = now.Count;
            if (n == 0 || s.Texts.Count != n || s.Texts.Any(t => t.Origin == null || t.Text == null)) return -1;
            // пара — по середине: значения нового размера те же, что до отражения, — середина его сегмента и есть отражённая
            // середина прежнего (по порядку не годится: сегменты нового размера Revit нумерует по-своему — прогон 25.11 12:23,
            // лист 14: надписи получили сдвиги чужих сегментов, ушли под линию на длинных выносках)
            var mapped = s.Texts.Select(t => Map(t.Origin)).ToList();
            if (!(created.Curve is Line line)) return -1;
            var direction = line.Direction;
            var moved = 0;
            Worst = 0;
            var pairs = new int[n];
            var middles = new HashSet<int>();
            for (var i = 0; i < n; i++)
            {
                var o = now[i].Origin;
                var j = Enumerable.Range(0, n).OrderBy(k => mapped[k].DistanceTo(o)).First();
                pairs[i] = j;
                Worst = Math.Max(Worst, mapped[j].DistanceTo(o) * 304.8);
                var was = s.Texts[j];
                var shift = Map(was.Text) - Map(was.Origin);
                var along = Math.Abs(shift.DotProduct(direction)) * 304.8;
                var off = (shift - direction * shift.DotProduct(direction)).GetLength() * 304.8;
                if (along > 5 || off > 100) continue;
                middles.Add(i);
                // место, где надпись стояла у нового размера до переноса с прежнего, — посередине, без выноски: и надпись, и конец
                // выноски (прогон 25.11 12:46: надпись ставилась посередине, а конец выноски оставался от прежнего размера)
                var text = i < defaults.Count ? defaults[i][0] : null;
                var leader = i < defaults.Count ? defaults[i][1] : null;
                var was0 = Try(() => now[i].TextPosition);
                try
                {
                    if (leader != null)
                        try { now[i].LeaderEndPosition = leader; }
                        catch (Autodesk.Revit.Exceptions.ApplicationException) { }
                    now[i].TextPosition = text ?? now[i].Origin + shift;
                    moved++;
                    var mm = 304.8 / Math.Max(1, view.Scale);
                    var d = was0 == null ? 0 : was0.DistanceTo(now[i].TextPosition) * mm;
                    _report.Debug.Add($"надпись посередине | {view.Name} | {RevitCompat.Value(created.Id)} | «{Mm(new[] { now[i].Value ?? 0 })}» | " +
                                      $"до отражения — посередине (вдоль {along:0} мм, от линии {off:0} мм модели); с места прежнего размера сдвинута на {d:0.#} мм листа" +
                                      (text == null ? " (место по умолчанию не прочитано — по сдвигу до отражения)" : ""));
                }
                catch (Autodesk.Revit.Exceptions.ApplicationException ex)
                {
                    _report.Debug.Add($"надпись посередине | {view.Name} | {RevitCompat.Value(created.Id)} | не сдвинута — {ex.Message.Split('\n')[0]}");
                }
            }
            moved += Changed(view, state, created, s, now, pairs, middles, defaults, changed);
            return moved;
        }

        /// <summary>
        /// Вынесенные надписи сегментов, которые у размера, отражённого Revit, были с другим значением (грань стержня сменилась —
        /// Revit сбросил их надписи на линию: 25.11.2026, лист 14 — пары «110» встали вплотную или одна на другой, а до отражения
        /// были разведены выносками). Место — как до отражения на листе относительно своего сегмента; как его повернуть на
        /// отражённом листе (зеркально по ширине, по высоте), узнаётся по надписям, которые Revit отразил верно: знак
        /// произведения прежнего и нынешнего сдвигов по каждой оси листа, по всем нетронутым вынесенным надписям размера.
        /// </summary>
        private int Changed(View view, ViewState state, Dimension created, DimensionState s, List<DimensionSegment> now, int[] pairs,
                            HashSet<int> middles, List<XYZ[]> defaults, HashSet<int> changed)
        {
            if (changed.Count == 0 || state.Right == null || state.Up == null) return 0;
            var r = view.RightDirection;
            var u = view.UpDirection;
            var mm = 304.8 / Math.Max(1, view.Scale);
            // сдвиг надписи от сегмента до отражения — по осям листа тогда (мм модели)
            double Bx(int j) => (s.Texts[j].Text - s.Texts[j].Origin).DotProduct(state.Right);
            double By(int j) => (s.Texts[j].Text - s.Texts[j].Origin).DotProduct(state.Up);
            double sumX = 0, sumY = 0;
            var samples = 0;
            for (var i = 0; i < now.Count; i++)
            {
                if (changed.Contains(i) || middles.Contains(i)) continue;
                var t = Try(() => now[i].TextPosition);
                if (t == null) continue;
                double bx = Bx(pairs[i]), by = By(pairs[i]);
                if (Math.Abs(bx) * mm < 1 && Math.Abs(by) * mm < 1) continue;
                var a = t - now[i].Origin;
                sumX += a.DotProduct(r) * bx;
                sumY += a.DotProduct(u) * by;
                samples++;
            }
            var sx = sumX < 0 ? -1 : 1;
            var sy = sumY < 0 ? -1 : 1;
            var moved = 0;
            // надписи, стоявшие до отражения в одной точке (две «110» соседних сегментов — читаются одной), — и теперь в одной:
            // посчитанные порознь, расходились на доли мм — жирная «110» (прогон 25.11 13:14, лист 14)
            var placed = new List<KeyValuePair<XYZ, XYZ>>();
            foreach (var i in changed)
            {
                if (middles.Contains(i) || i >= now.Count) continue;
                var j = pairs[i];
                double bx = Bx(j), by = By(j);
                var target = now[i].Origin + r * (sx * bx) + u * (sy * by);
                var same = placed.FirstOrDefault(p => p.Key.DistanceTo(s.Texts[j].Text) * mm < 0.3);
                if (same.Value != null) target = same.Value;
                else placed.Add(new KeyValuePair<XYZ, XYZ>(s.Texts[j].Text, target));
                try
                {
                    // конец выноски — как у нового размера (у сегмента), надпись — на место
                    var leader = i < defaults.Count ? defaults[i][1] : null;
                    if (leader != null)
                        try { now[i].LeaderEndPosition = leader; }
                        catch (Autodesk.Revit.Exceptions.ApplicationException) { }
                    now[i].TextPosition = target;
                    moved++;
                    _report.Debug.Add($"надпись сброшена Revit | {view.Name} | {RevitCompat.Value(created.Id)} | «{Mm(new[] { now[i].Value ?? 0 })}» | " +
                                      $"до отражения от сегмента ({bx * mm:0.#}; {by * mm:0.#}) мм листа, теперь ({sx * bx * mm:0.#}; {sy * by * mm:0.#}); " +
                                      $"по листу — {(sx < 0 ? "зеркально" : "так же")} по ширине, {(sy < 0 ? "зеркально" : "так же")} по высоте (по {samples} надписям)");
                }
                catch (Autodesk.Revit.Exceptions.ApplicationException ex)
                {
                    _report.Debug.Add($"надпись сброшена Revit | {view.Name} | {RevitCompat.Value(created.Id)} | не сдвинута — {ex.Message.Split('\n')[0]}");
                }
            }
            return moved;
        }

        /// <summary>
        /// Надписи сегментов — там, куда поставлены: запомнить, пересчитать (Regenerate), сдвинутые Revit (больше 0,3 мм листа) —
        /// вернуть, до двух раз; что не вернулось — в разбор.
        /// </summary>
        private void Hold(View view, Dimension dim, string head)
        {
            var mm = 304.8 / Math.Max(1, view.Scale);
            var segments = new List<DimensionSegment>();
            if (dim.NumberOfSegments > 0) foreach (DimensionSegment seg in dim.Segments) segments.Add(seg);
            if (segments.Count == 0) return;
            var want = segments.Select(g => new[] { Try(() => g.TextPosition), Try(() => g.LeaderEndPosition) }).ToList();
            for (var i = 0; i < want.Count; i++)
                if (want[i][0] != null) _placed.Add(Tuple.Create(dim.Id, i, want[i][0], want[i][1]));
            var fixedCount = 0;
            var left = 0;
            for (var pass = 0; pass < 3; pass++)
            {
                _doc.Regenerate();
                var off = new List<int>();
                for (var i = 0; i < segments.Count; i++)
                {
                    var now = Try(() => segments[i].TextPosition);
                    if (want[i][0] != null && now != null && now.DistanceTo(want[i][0]) * mm > 0.3) off.Add(i);
                }
                left = off.Count;
                if (off.Count == 0 || pass == 2) break;
                foreach (var i in off)
                {
                    try
                    {
                        segments[i].TextPosition = want[i][0];
                        if (want[i][1] != null)
                            try { segments[i].LeaderEndPosition = want[i][1]; }
                            catch (Autodesk.Revit.Exceptions.ApplicationException) { }
                        fixedCount++;
                    }
                    catch (Autodesk.Revit.Exceptions.ApplicationException)
                    {
                        // не двигается — останется в «не вернулось»
                    }
                }
            }
            if (fixedCount > 0 || left > 0)
                _report.Debug.Add(head + $"после пересчёта Revit сдвинул надписи — возвращено {fixedCount}" + (left > 0 ? $", не вернулось {left}" : ""));
        }

        /// <summary>В конце вида: надписи перестроенных размеров не там, где поставлены (больше 0,3 мм листа), — вернуть, до двух раз.</summary>
        private void HoldPlaced(View view)
        {
            if (_placed.Count == 0) return;
            var mm = 304.8 / Math.Max(1, view.Scale);
            var back = 0;
            var left = 0;
            for (var pass = 0; pass < 3; pass++)
            {
                var off = new List<Tuple<DimensionSegment, XYZ, XYZ>>();
                foreach (var p in _placed)
                {
                    if (!(_doc.GetElement(p.Item1) is Dimension dim) || p.Item2 >= dim.NumberOfSegments) continue;
                    var seg = dim.Segments.get_Item(p.Item2);
                    var now = Try(() => seg.TextPosition);
                    if (now != null && now.DistanceTo(p.Item3) * mm > 0.3) off.Add(Tuple.Create(seg, p.Item3, p.Item4));
                }
                left = off.Count;
                if (off.Count == 0 || pass == 2) break;
                foreach (var o in off)
                {
                    try
                    {
                        o.Item1.TextPosition = o.Item2;
                        if (o.Item3 != null)
                            try { o.Item1.LeaderEndPosition = o.Item3; }
                            catch (Autodesk.Revit.Exceptions.ApplicationException) { }
                        back++;
                    }
                    catch (Autodesk.Revit.Exceptions.ApplicationException)
                    {
                        // не двигается — останется в «не вернулось»
                    }
                }
                _doc.Regenerate();
            }
            if (back > 0 || left > 0)
                _report.Debug.Add($"надписи в конце вида | {view.Name} | перестроенных размеров сдвинуто к концу вида — возвращено {back}" +
                                  (left > 0 ? $", не вернулось {left}" : ""));
        }

        private static XYZ Try(Func<XYZ> get)
        {
            try
            {
                return get();
            }
            catch (Autodesk.Revit.Exceptions.ApplicationException)
            {
                return null;
            }
        }

        /// <summary>Тексты сегментов (замена значения, префикс, суффикс, над, под) — с размера на размер с теми же ссылками.</summary>
        private static void CopyTexts(Dimension from, Dimension to)
        {
            SegmentText Of(Func<string> o, Func<string> p, Func<string> sf, Func<string> a, Func<string> b) =>
                new SegmentText { Override = o(), Prefix = p(), Suffix = sf(), Above = a(), Below = b() };
            if (from.NumberOfSegments == 0)
            {
                if (to.NumberOfSegments != 0) return;
                Apply(Of(() => from.ValueOverride, () => from.Prefix, () => from.Suffix, () => from.Above, () => from.Below),
                      v => to.ValueOverride = v, v => to.Prefix = v, v => to.Suffix = v, v => to.Above = v, v => to.Below = v);
                return;
            }
            if (from.NumberOfSegments != to.NumberOfSegments) return;
            for (var i = 0; i < from.NumberOfSegments; i++)
            {
                var a = from.Segments.get_Item(i);
                var b = to.Segments.get_Item(i);
                Apply(Of(() => a.ValueOverride, () => a.Prefix, () => a.Suffix, () => a.Above, () => a.Below),
                      v => b.ValueOverride = v, v => b.Prefix = v, v => b.Suffix = v, v => b.Above = v, v => b.Below = v);
            }
        }

        private static string Mm(IEnumerable<double> feet) =>
            string.Join(" / ", feet.Select(v => Math.Round(v * 304.8).ToString(CultureInfo.InvariantCulture)));

        private Dimension Create(View view, Line line, ReferenceArray refs, DimensionType type) =>
            type != null ? _doc.Create.NewDimension(view, line, refs, type) : _doc.Create.NewDimension(view, line, refs);

        private static List<double> Segments(Dimension dim)
        {
            var values = new List<double>();
            if (dim.NumberOfSegments == 0) values.Add(dim.Value ?? 1);
            else foreach (DimensionSegment seg in dim.Segments) values.Add(seg.Value ?? 1);
            return values;
        }

        // нулевой сегмент — меньше 0,5 мм: Revit показывает его как «0» (16.11.2026, цепочки Фм-1: «появляются нулевые размеры»)
        private const double Zero = 0.5 / 304.8;

        private static int Zeros(Dimension dim) => Zeros(Segments(dim));

        private static int Zeros(IEnumerable<double> values) => values.Count(v => v < Zero);

        private static void CopyTexts(Dimension dim, DimensionState s)
        {
            if (dim.NumberOfSegments == 0)
            {
                if (s.Texts.Count == 1) Apply(s.Texts[0], v => dim.ValueOverride = v, v => dim.Prefix = v, v => dim.Suffix = v, v => dim.Above = v, v => dim.Below = v);
                return;
            }
            if (dim.NumberOfSegments != s.Texts.Count) return;
            for (var i = 0; i < s.Texts.Count; i++)
            {
                var seg = dim.Segments.get_Item(i);
                Apply(s.Texts[i], v => seg.ValueOverride = v, v => seg.Prefix = v, v => seg.Suffix = v, v => seg.Above = v, v => seg.Below = v);
            }
        }

        private static void Apply(SegmentText t, params Action<string>[] setters)
        {
            var values = new[] { t.Override, t.Prefix, t.Suffix, t.Above, t.Below };
            for (var i = 0; i < setters.Length; i++)
            {
                if (string.IsNullOrEmpty(values[i])) continue;
                try
                {
                    setters[i](values[i]);
                }
                catch (Autodesk.Revit.Exceptions.ApplicationException)
                {
                    // текст сегмента не принимается (например, переопределение у нового размера другого вида) — без него
                }
            }
        }

        // ── остальное — проверка ──

        /// <summary>
        /// Типовая аннотация — для разбора: отражена ли, направления, точка вставки, параметры экземпляра (длины — мм листа,
        /// углы — градусы) и линии её геометрии на виде (концы — мм листа от точки вставки по осям вида).
        /// </summary>
        private string Describe(View view, FamilyInstance fi)
        {
            var mm = 304.8 / Math.Max(1, view.Scale);
            var r = view.RightDirection;
            var u = view.UpDirection;
            var at = (fi.Location as LocationPoint)?.Point;
            var sb = new System.Text.StringBuilder();
            string Safe(Func<string> get)
            {
                try { return get(); }
                catch (Exception) { return "—"; }
            }
            sb.Append($"аннотация | {view.Name} | {RevitCompat.Value(fi.Id)} | {fi.Symbol?.FamilyName}: {fi.Symbol?.Name} | " +
                      $"отражена {Safe(() => fi.Mirrored.ToString())}; " +
                      $"поворот {Safe(() => ((fi.Location as LocationPoint)?.Rotation * 180 / Math.PI)?.ToString("0.#", CultureInfo.InvariantCulture) ?? "—")}°; " +
                      $"вправо {Safe(() => P(fi.HandOrientation))}, вперёд {Safe(() => P(fi.FacingOrientation))}; " +
                      $"руки {Safe(() => fi.CanFlipHand + "/" + fi.CanFlipFacing)}; параметры: ");
            foreach (Parameter p in fi.Parameters)
            {
                if (p.IsReadOnly && p.StorageType != StorageType.Double) continue;
                string v;
                switch (p.StorageType)
                {
                    case StorageType.Double:
                        var spec = Try2(() => p.Definition.GetDataType());
                        v = spec == SpecTypeId.Angle ? $"{p.AsDouble() * 180 / Math.PI:0.#}°" :
                            spec == SpecTypeId.Length ? $"{p.AsDouble() * 304.8:0.#} мм" : $"{p.AsDouble():0.###}";
                        break;
                    case StorageType.Integer: v = p.AsInteger().ToString(CultureInfo.InvariantCulture); break;
                    case StorageType.String: v = "«" + p.AsString() + "»"; break;
                    default: continue;
                }
                sb.Append($"{p.Definition.Name}={v}{(p.IsReadOnly ? " (только чтение)" : "")}; ");
            }
            if (at != null)
            {
                sb.Append("линии: ");
                var options = new Options { View = view };
                void Walk(GeometryElement g, Transform t)
                {
                    if (g == null) return;
                    foreach (var o in g)
                    {
                        if (o is GeometryInstance gi) Walk(gi.GetSymbolGeometry(), t.Multiply(gi.Transform));
                        else if (o is Curve c && c.IsBound)
                        {
                            var a = t.OfPoint(c.GetEndPoint(0)) - at;
                            var b = t.OfPoint(c.GetEndPoint(1)) - at;
                            sb.Append($"({a.DotProduct(r) * mm:0.#}; {a.DotProduct(u) * mm:0.#})–({b.DotProduct(r) * mm:0.#}; {b.DotProduct(u) * mm:0.#}) ");
                        }
                    }
                }
                try { Walk(fi.get_Geometry(options), Transform.Identity); }
                catch (Autodesk.Revit.Exceptions.ApplicationException ex) { sb.Append("не прочитать — " + ex.Message.Split('\n')[0]); }
            }
            return sb.ToString();
        }

        private static ForgeTypeId Try2(Func<ForgeTypeId> get)
        {
            try { return get(); }
            catch (Exception) { return null; }
        }

        private void Other(View view, ViewState state, OtherState s)
        {
            var e = _doc.GetElement(s.Id);
            if (e == null)
            {
                _report.Add(view, null, s.What, "пропал после отражения");
                return;
            }
            var box = e.get_BoundingBox(view);
            if (box == null) return;
            var center = (box.Min + box.Max) / 2;
            var expected = Map(s.Center);
            // допуск — 1 мм на листе
            var tolerance = 0.001 * state.Scale / 0.3048;
            var off = center.DistanceTo(expected);
            // элементы узлов и типовые аннотации, которые снаружи чертежа (до или после), — в разбор: как устроены метки
            // разрезов, сделанные семействами (19.11.2026, лист 5 — разрезы 1-1 и 2-2 опалубочного чертежа)
            if (e is FamilyInstance fi && state.Model != null && state.Anchor != null && state.Right != null &&
                (fi.Category?.Id.Equals(new ElementId(BuiltInCategory.OST_DetailComponents)) == true ||
                 fi.Category?.Id.Equals(new ElementId(BuiltInCategory.OST_GenericAnnotation)) == true))
            {
                var before = SideBefore(state, s.Center);
                var after = SideAfter(view, state, center);
                // метки разрезов-семейств и подобное плагин не правит (разработчик, 19.11.2026: «пусть такие моменты правят сами
                // специалисты») — перешли на другую сторону чертежа: строкой итога, чтобы было видно, где посмотреть
                if (before >= 0 && after >= 0 && before != after)
                    _report.Add(view, fi.Id, $"{fi.Category?.Name} «{fi.Symbol?.FamilyName}»",
                        "снаружи чертежа, после отражения — с другой стороны; плагин такие не правит — проверьте");
                if (before >= 0 || after >= 0)
                    _report.Debug.Add($"узел | {view.Name} | {RevitCompat.Value(fi.Id)} | {fi.Symbol?.FamilyName}: {fi.Symbol?.Name} | " +
                                      $"{(fi.Location is LocationCurve ? "линия" : fi.Location is LocationPoint ? "точка" : "без места")} | " +
                                      $"отражён {fi.Mirrored} | сторона до {before}, после {after} (0 слева, 1 справа, 2 снизу, 3 сверху, −1 в чертеже)");
                // как устроено семейство с выноской (25.11.2026, лист 16: «Шаг хомутов» — выноска внутри семейства после
                // отражения сломалась; разработчик: «чинить выноску») — параметры и линии, в разбор
                // разбор никогда не роняет вид (прогон 25.11 15:10, листы 13 и 16: «Unable to extract rotation from family
                // instance» из разбора прервал восстановление вида — весь вид откатился)
                if (fi.Category?.Id.Equals(new ElementId(BuiltInCategory.OST_GenericAnnotation)) == true)
                    try { _report.Debug.Add(Describe(view, fi)); }
                    catch (Exception ex) { _report.Debug.Add($"аннотация | {view.Name} | {RevitCompat.Value(fi.Id)} | не разобрана — {ex.Message.Split('\n')[0]}"); }
            }
            if (off > tolerance)
                _report.Add(view, s.Id, s.What, "не на месте: сдвиг " + (off * 0.3048 * 1000 / state.Scale).ToString("0.#", CultureInfo.GetCultureInfo("ru-RU")) +
                                                 " мм на листе — плагин такое пока не чинит");
            else _report.Others++;
        }

        // ── имена осей ──

        private void RenameGrids()
        {
            var grids = new FilteredElementCollector(_doc).OfClass(typeof(Grid)).Cast<Grid>().Where(g => !g.IsCurved).ToList();
            var infos = new List<GridInfo>();
            foreach (var g in grids)
            {
                var c = g.Curve;
                var dir = (c.GetEndPoint(1) - c.GetEndPoint(0)).Normalize();
                var mid = c.Evaluate(0.5, true);
                infos.Add(new GridInfo { Id = RevitCompat.Value(g.Id), Name = g.Name, X = mid.X, Y = mid.Y, Vertical = Math.Abs(dir.Y) > Math.Abs(dir.X) });
            }
            var plan = GridNaming.Make(infos);
            _report.Notes.AddRange(plan.Problems);
            foreach (var p in plan.Problems) _report.Add(null, null, "оси", p);
            if (plan.Renames.Count == 0) return;
            var byId = grids.ToDictionary(g => RevitCompat.Value(g.Id));
            var errors = new List<string>();
            using (var t = new Transaction(_doc, "RAS: имена осей"))
            {
                var options = t.GetFailureHandlingOptions();
                options.SetFailuresPreprocessor(new QuietWarnings(errors));
                t.SetFailureHandlingOptions(options);
                t.Start();
                try
                {
                    // имена осей в модели не повторяются — сначала временные
                    var n = 0;
                    var stamp = Guid.NewGuid().ToString("N").Substring(0, 6);
                    // знак «~» Revit в именах не принимает (первый запуск 12.11.2026 — оси не переименованы)
                    foreach (var id in plan.Renames.Keys) byId[id].Name = "RAS_" + stamp + "_" + n++;
                    foreach (var kv in plan.Renames) byId[kv.Key].Name = kv.Value;
                }
                catch (Autodesk.Revit.Exceptions.ApplicationException ex)
                {
                    t.RollBack();
                    _report.Add(null, null, "оси", "оси не переименованы — " + ex.Message);
                    return;
                }
                if (t.Commit() != TransactionStatus.Committed)
                {
                    _report.Add(null, null, "оси", "оси не переименованы: Revit не принял" + (errors.Count > 0 ? " — " + errors[0] : ""));
                    return;
                }
            }
            _report.Renamed = plan.Renames.Count;
        }
    }

    /// <summary>Предупреждения Revit при восстановлении — скрыть; ошибки — откатить операцию вида, текст — в итог.</summary>
    internal sealed class QuietWarnings : IFailuresPreprocessor
    {
        private readonly List<string> _errors;

        public QuietWarnings(List<string> errors) => _errors = errors;

        public FailureProcessingResult PreprocessFailures(FailuresAccessor accessor)
        {
            var rollback = false;
            foreach (var f in accessor.GetFailureMessages())
            {
                if (f.GetSeverity() == FailureSeverity.Warning) accessor.DeleteWarning(f);
                else
                {
                    _errors.Add(f.GetDescriptionText());
                    rollback = true;
                }
            }
            return rollback ? FailureProcessingResult.ProceedWithRollBack : FailureProcessingResult.Continue;
        }
    }
}
