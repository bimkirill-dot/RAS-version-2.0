using System;
using System.Collections.Generic;
using System.Linq;
using Autodesk.Revit.DB;
using Autodesk.Revit.DB.Structure;
using RASv2.Core;

namespace RASv2.BlockMirrorRotation.Revit
{
    /// <summary>Ось или уровень на виде: концы на виде, тип концов (2D / 3D), кружки, координаты концов вдоль оси вида.</summary>
    internal sealed class DatumState
    {
        public ElementId Id;
        public string Name;
        public XYZ End0, End1;
        public DatumExtentType Type0, Type1;
        public bool Bubble0, Bubble1;
    }

    internal sealed class TagState
    {
        public ElementId Id;
        public XYZ Head;
        public TagOrientation Orientation;
        public double Angle;
        public bool HasAngle;
        public bool HasLeader;
        public bool FreeEnd;
        public List<XYZ> Ends = new List<XYZ>();
        public List<XYZ> Elbows = new List<XYZ>();
        // для проверки листа после восстановления (26.11.2026): текст марки и габарит на виде (углы, модель)
        public string Text;
        public XYZ[] Box;
    }

    internal sealed class SpotState
    {
        public ElementId Id;
        public ElementId TypeId;
        public string Reference;
        public XYZ Origin, LeaderEnd, Shoulder;
        public bool HasLeader;
        // что показывала отметка до отражения — новая должна показать то же
        public string Value;
        public List<KeyValuePair<ElementId, object>> Parameters = new List<KeyValuePair<ElementId, object>>();
        // для проверки листа: место текста отметки и высота текста (мм листа)
        public XYZ Text;
        public double TextSize;
    }

    internal sealed class DimensionState
    {
        public ElementId Id;
        public ElementId TypeId;
        public List<string> References = new List<string>();
        public XYZ Origin, Direction;
        /// <summary>
        /// Точка самой размерной линии (Dimension.Curve): у размера аннотации нескольких стержней середины сегментов лежат не на
        /// видимой линии (19.11.2026, «100 / 200×9» на схеме приямка — трижды вставал не туда); сторона — только по линии.
        /// </summary>
        public XYZ LinePoint;
        public int Segments;
        // значения сегментов до отражения, футы — после должны быть те же (порядок цепочки отражение переворачивает)
        public List<double> Values = new List<double>();
        public List<SegmentText> Texts = new List<SegmentText>();
    }

    internal sealed class SegmentText
    {
        public string Override, Prefix, Suffix, Above, Below;
        /// <summary>
        /// Начало сегмента и место его числа (TextPosition) до отражения: у размера, оставленного как на листе, вынесенное число
        /// возвращается на свою сторону линии (23.11.2026, «100» цепочки «100 / 200×9» на листе 7 Фм-1 ушла выноской наверх).
        /// </summary>
        public XYZ Origin, Text;
    }

    internal sealed class TextState
    {
        public ElementId Id;
        public XYZ Coord, Base;
        /// <summary>
        /// Текст «на полке» (низ касается линии детализации или весь подчёркнут, выносок Revit нет): середина рамки, «вверх»
        /// текста и половина высоты — после отражения его низ ставится туда, куда Revit отразил прежний низ (19.11.2026).
        /// </summary>
        public bool Shelf;
        public XYZ Center, Up;
        public double Half;
        /// <summary>
        /// Опорная точка текста (24.11.2026, лист 13 Фм-1: «Фрагмент …» после отражения повисли под полками выносок — текст
        /// ставился верхним углом, Coord): по ширине — середина текста, по высоте — где к нему крепится выноска (Leader.Anchor),
        /// у текста на полке — низ, у прочих — середина. RefB, RefU — от Coord вдоль «вправо» и «вверх» текста, футы модели.
        /// После отражения в отражённую опорную точку встаёт она же: текст остаётся над полкой и по ту же сторону выноски.
        /// </summary>
        public XYZ Ref;
        public double RefB, RefU;
        public string RefWhat;
        /// <summary>
        /// Выравнивание до отражения (HorizontalTextAlignment); −1 — не запомнено (по знаку RefB). Revit при отражении меняет
        /// «влево» на «вправо» — надпись прижимается к другому краю рамки (24.11.2026, лист 13 Фм-1).
        /// </summary>
        public int Align = -1;
        // рамка текста (футы модели на виде: ширина и высота листа × масштаб) — для проверки листа
        public double Width, Height;
        public List<XYZ> Ends = new List<XYZ>();
        public List<XYZ> Elbows = new List<XYZ>();
    }

    internal sealed class OtherState
    {
        public ElementId Id;
        public string What;
        public XYZ Center;
        public XYZ[] Box;
    }

    internal sealed class ViewState
    {
        public ElementId Id;
        public string Name;
        public int Scale;
        // видовой экран на листе и точка-якорь: где в модели (Anchor) и где на листе (AnchorOnSheet) — чтобы вернуть вид на место
        public ElementId ViewportId;
        public XYZ Anchor, AnchorOnSheet;
        public string AnchorWhat;
        // заголовок вида на листе: левый нижний угол (16.11.2026: «заголовки видов уехали»)
        public XYZ LabelMin;
        // рамка видового экрана с оформлением на листе (07.12.2026, лист 49: виды сблизились — раздвинуть до прежнего; null —
        // запомнено прежней сборкой)
        public XYZ BoxMin, BoxMax;
        // габарит модели на виде до отражения — вдоль Right и Up вида (x0, x1, y0, y1); размер за ним — снаружи чертежа
        public double[] Model;
        // направления вида до отражения: «как на листе» — точка оформления там же относительно якоря (13.11.2026)
        public XYZ Right, Up;
        public List<DatumState> Datums = new List<DatumState>();
        public List<TagState> Tags = new List<TagState>();
        public List<SpotState> Spots = new List<SpotState>();
        public List<DimensionState> Dimensions = new List<DimensionState>();
        public List<TextState> Texts = new List<TextState>();
        public List<OtherState> Others = new List<OtherState>();
        // марки разрезов на разрезах, фасадах и узлах — габарит на виде до отражения (26.11.2026, лист 17: марка 1-1 вытянута
        // в одну сторону — «серединой над рамкой» сдвигало её на 32 мм); после отражения марка — на отражённое прежнее место
        public List<OtherState> Marks = new List<OtherState>();
    }

    /// <summary>
    /// Оформление видов на листах до «Отразить проект» (DECISIONS.md, «Прототип»): всё — в координатах модели, чтобы после
    /// отражения поставить в ту же точку, отражённую вместе с моделью. Плюс точки элементов модели — по ним после команды
    /// находится, какое было отражение.
    /// </summary>
    internal sealed class Snapshot
    {
        public List<ViewState> Views = new List<ViewState>();
        public Dictionary<ElementId, XYZ> ModelPoints = new Dictionary<ElementId, XYZ>();
        public List<string> Skipped = new List<string>();
        // элементы модели на видах листов до отражения: на каких видах, имя, основа арматуры — показать, что Revit удалил
        // или не отразил (16.11.2026: «на каком листе и на каком виде произошли изменения»)
        public Dictionary<ElementId, List<ElementId>> ModelViews = new Dictionary<ElementId, List<ElementId>>();
        public Dictionary<ElementId, string> ModelNames = new Dictionary<ElementId, string>();
        public Dictionary<ElementId, ElementId> Hosts = new Dictionary<ElementId, ElementId>();
        // концы линий разрезов до отражения (по рамке обрезки разреза), в модели — какой конец выступал за чертёж плана
        public Dictionary<ElementId, XYZ[]> SectionEnds = new Dictionary<ElementId, XYZ[]>();

        /// <summary>То же запомненное, но только эти виды (вернуть оформление на отобранных листах).</summary>
        public Snapshot With(List<ViewState> views) => new Snapshot
        {
            Views = views, ModelPoints = ModelPoints, Skipped = Skipped, ModelViews = ModelViews, ModelNames = ModelNames, Hosts = Hosts,
            SectionEnds = SectionEnds,
        };

        private void Seen(Element e, ElementId view)
        {
            if (!ModelViews.TryGetValue(e.Id, out var list))
            {
                ModelViews[e.Id] = list = new List<ElementId>();
                var mark = e.get_Parameter(BuiltInParameter.ALL_MODEL_MARK)?.AsString();
                ModelNames[e.Id] = (e.Category?.Name ?? "элемент") + (string.IsNullOrWhiteSpace(mark) ? "" : ", марка " + mark) + " " + RevitCompat.Value(e.Id);
                if (e is Rebar rebar) Hosts[e.Id] = rebar.GetHostId();
            }
            if (list.Count == 0 || list[list.Count - 1] != view) list.Add(view);
        }

        private static readonly ViewType[] Kinds =
        {
            ViewType.FloorPlan, ViewType.CeilingPlan, ViewType.EngineeringPlan, ViewType.AreaPlan, ViewType.Section,
            ViewType.Elevation, ViewType.Detail,
        };

        /// <summary>Виды на листах, где есть оформление модели (планы, разрезы, фасады, узлы; без 3D, чертёжных и легенд).</summary>
        public static List<View> ViewsOnSheets(Document doc)
        {
            var ids = new HashSet<ElementId>();
            foreach (var sheet in new FilteredElementCollector(doc).OfClass(typeof(ViewSheet)).Cast<ViewSheet>())
            {
                if (sheet.IsTemplate) continue;
                foreach (var id in sheet.GetAllPlacedViews()) ids.Add(id);
            }
            return ids.Select(doc.GetElement).OfType<View>().Where(v => !v.IsTemplate && Kinds.Contains(v.ViewType))
                .OrderBy(v => v.Name, StringComparer.CurrentCultureIgnoreCase).ToList();
        }

        public static Snapshot Capture(Document doc, IList<View> views, Action<int> progress)
        {
            var s = new Snapshot();
            var viewports = new Dictionary<ElementId, Viewport>();
            foreach (var vp in new FilteredElementCollector(doc).OfClass(typeof(Viewport)).Cast<Viewport>()) viewports[vp.ViewId] = vp;
            for (var i = 0; i < views.Count; i++)
            {
                progress?.Invoke(i);
                var v = CaptureView(doc, views[i], s.Skipped);
                if (viewports.TryGetValue(views[i].Id, out var viewport)) Place(views[i], viewport, v, s);
                s.Views.Add(v);
            }
            s.ModelPoints = ModelPointsOf(doc);
            foreach (var section in new FilteredElementCollector(doc).OfClass(typeof(ViewSection)).Cast<ViewSection>())
            {
                if (section.IsTemplate || !IsSectionLine(section)) continue;
                try
                {
                    s.SectionEnds[section.Id] = SectionEndsOf(section);
                }
                catch (Autodesk.Revit.Exceptions.ApplicationException)
                {
                    // рамки нет — линию разреза не трогаем
                }
            }
            return s;
        }

        /// <summary>
        /// Точки элементов модели для поиска отражения: середины осей, точки семейств, середины стен — до 600 штук. Те же
        /// номера после команды дают пары «до → после».
        /// </summary>
        public static Dictionary<ElementId, XYZ> ModelPointsOf(Document doc, ICollection<ElementId> only = null)
        {
            var points = new Dictionary<ElementId, XYZ>();
            if (only != null)
            {
                foreach (var id in only)
                {
                    var p = PointOf(doc.GetElement(id));
                    if (p != null) points[id] = p;
                }
                return points;
            }
            foreach (var grid in new FilteredElementCollector(doc).OfClass(typeof(Grid)).Cast<Grid>())
            {
                var p = PointOf(grid);
                if (p != null) points[grid.Id] = p;
            }
            foreach (var type in new[] { typeof(FamilyInstance), typeof(Wall) })
            {
                var taken = 0;
                foreach (var e in new FilteredElementCollector(doc).OfClass(type).WhereElementIsNotElementType())
                {
                    if (taken >= 300) break;
                    if (e.ViewSpecific) continue;
                    var p = PointOf(e);
                    if (p == null) continue;
                    points[e.Id] = p;
                    taken++;
                }
            }
            return points;
        }

        private static XYZ PointOf(Element e)
        {
            try
            {
                if (e is Grid g) return g.IsCurved ? null : g.Curve.Evaluate(0.5, true);
                if (e?.Location is LocationPoint lp) return lp.Point;
                if (e?.Location is LocationCurve lc && lc.Curve.IsBound) return lc.Curve.Evaluate(0.5, true);
            }
            catch (Autodesk.Revit.Exceptions.ApplicationException)
            {
                // у элемента нет точки (вложенное семейство, разрушенная ось) — для поиска отражения он просто не нужен
            }
            return null;
        }

        private static ViewState CaptureView(Document doc, View view, List<string> skipped)
        {
            var v = new ViewState { Id = view.Id, Name = view.Name, Scale = Math.Max(1, view.Scale), Right = view.RightDirection, Up = view.UpDirection };
            // уровни — только на разрезах, фасадах и узлах: на планах их линий нет
            var withLevels = view.ViewType == ViewType.Section || view.ViewType == ViewType.Elevation || view.ViewType == ViewType.Detail;
            var datums = new FilteredElementCollector(doc, view.Id).OfClass(typeof(Grid)).Cast<DatumPlane>().ToList();
            if (withLevels) datums.AddRange(new FilteredElementCollector(doc, view.Id).OfClass(typeof(Level)).Cast<DatumPlane>());
            foreach (var datum in datums)
            {
                if (datum is Grid g && g.IsCurved) continue;
                try
                {
                    var curve = datum.GetCurvesInView(DatumExtentType.ViewSpecific, view).FirstOrDefault();
                    if (curve == null || !curve.IsBound) continue;
                    var p0 = curve.GetEndPoint(0);
                    var p1 = curve.GetEndPoint(1);
                    v.Datums.Add(new DatumState
                    {
                        Id = datum.Id, Name = datum.Name, End0 = p0, End1 = p1,
                        Type0 = datum.GetDatumExtentTypeInView(DatumEnds.End0, view),
                        Type1 = datum.GetDatumExtentTypeInView(DatumEnds.End1, view),
                        Bubble0 = datum.IsBubbleVisibleInView(DatumEnds.End0, view),
                        Bubble1 = datum.IsBubbleVisibleInView(DatumEnds.End1, view),
                    });
                }
                catch (Autodesk.Revit.Exceptions.ApplicationException ex)
                {
                    skipped.Add($"{view.Name}: «{datum.Name}» не запомнена — {ex.Message}");
                }
            }

            List<Curve> lines = null;
            foreach (var e in new FilteredElementCollector(doc, view.Id).WhereElementIsNotElementType())
            {
                if (e.OwnerViewId != view.Id) continue;
                try
                {
                    switch (e)
                    {
                        case IndependentTag tag:
                            v.Tags.Add(TagOf(tag, view));
                            break;
                        case SpotDimension spot when IsSpotElevation(spot):
                            v.Spots.Add(SpotOf(doc, spot, view));
                            break;
                        case SpotDimension _:
                            v.Others.Add(OtherOf(e, view));
                            break;
                        case Dimension dim when dim.DimensionShape == DimensionShape.Linear:
                            v.Dimensions.Add(DimensionOf(doc, dim));
                            break;
                        case TextNote text:
                            v.Texts.Add(TextOf(text, view, LinesOf(doc, view, ref lines)));
                            break;
                        default:
                            if (e.Category == null || e is Dimension) break;
                            var other = OtherOf(e, view);
                            if (other != null) v.Others.Add(other);
                            break;
                    }
                }
                catch (Autodesk.Revit.Exceptions.ApplicationException ex)
                {
                    skipped.Add($"{view.Name}: {Describe(e)} не запомнен — {ex.Message}");
                }
            }
            v.Others.RemoveAll(o => o == null);
            // значки разрезов — и на планах (02.12.2026, лист 13: Revit сдвигает значок вдоль линии, рамка разреза — на месте)
            {
                foreach (var e in new FilteredElementCollector(doc, view.Id).OfCategory(BuiltInCategory.OST_Viewers).WhereElementIsNotElementType())
                {
                    try
                    {
                        var mark = OtherOf(e, view);
                        if (mark != null) v.Marks.Add(mark);
                    }
                    catch (Autodesk.Revit.Exceptions.ApplicationException ex)
                    {
                        skipped.Add($"{view.Name}: марка разреза {RevitCompat.Value(e.Id)} не запомнена — {ex.Message}");
                    }
                }
            }
            return v;
        }

        /// <summary>
        /// Видовой экран и точка-якорь вида: середина модели на виде (в пределах обрезки); без обрезки и с осями — середина осей;
        /// модели нет — середина рамки обрезки. Середина рамки — не середина чертежа (16.11.2026, лист 5 Фм-1: рамка обрезки
        /// плана выше чертежа — план, отражённый вокруг неё, ушёл за верх листа, разрез 1-1 — вправо).
        /// </summary>
        private static void Place(View view, Viewport viewport, ViewState v, Snapshot snap)
        {
            var skipped = snap.Skipped;
            try
            {
                XYZ anchor = null;
                string what = null;
                if (!view.CropBoxActive && v.Datums.Count > 0)
                {
                    anchor = GridMiddle(v.Datums, v.Right, v.Up);
                    what = GridMiddleWhat;
                }
                var center = ModelCenter(view, out v.Model, e => snap.Seen(e, view.Id));
                if (anchor == null)
                {
                    anchor = center;
                    what = "середина модели на виде";
                }
                if (anchor == null)
                {
                    var box = view.CropBox;
                    if (box == null) return;
                    anchor = box.Transform.OfPoint((box.Min + box.Max) / 2);
                    what = "середина рамки обрезки";
                }
                var onSheet = OnSheet(view, viewport, anchor);
                if (onSheet == null) return;
                v.ViewportId = viewport.Id;
                v.Anchor = anchor;
                v.AnchorOnSheet = onSheet;
                try
                {
                    v.LabelMin = viewport.GetLabelOutline()?.MinimumPoint;
                }
                catch (Autodesk.Revit.Exceptions.ApplicationException)
                {
                    // заголовка нет (тип видового экрана без заголовка) — возвращать нечего
                }
                v.AnchorWhat = what;
                var outline = viewport.GetBoxOutline();
                if (outline != null)
                {
                    v.BoxMin = outline.MinimumPoint;
                    v.BoxMax = outline.MaximumPoint;
                }
            }
            catch (Autodesk.Revit.Exceptions.ApplicationException ex)
            {
                skipped.Add($"{view.Name}: место вида на листе не запомнено — {ex.Message}");
            }
        }

        public const string GridMiddleWhat = "середина сетки осей";

        /// <summary>
        /// Середина сетки осей: поперёк вертикальных осей — между крайними из них, поперёк горизонтальных — так же; по концам
        /// линий нельзя (24.11.2026, лист 13 Фм-1: оси вытянуты вниз под размеры — середина концов ниже середины здания, после
        /// отражения сверху вниз здание ушло на 160 мм листа вниз, а оси и размеры остались на месте). Сетка отражается вместе
        /// со зданием — её середина тоже.
        /// </summary>
        public static XYZ GridMiddle(List<DatumState> datums, XYZ right, XYZ up)
        {
            var ends = datums.SelectMany(d => new[] { d.End0, d.End1 }).Where(p => p != null).ToList();
            if (ends.Count == 0) return null;
            var mid = new XYZ((ends.Min(p => p.X) + ends.Max(p => p.X)) / 2, (ends.Min(p => p.Y) + ends.Max(p => p.Y)) / 2,
                              (ends.Min(p => p.Z) + ends.Max(p => p.Z)) / 2);
            if (right == null || up == null) return mid;
            var across = new List<double>();
            var along = new List<double>();
            foreach (var d in datums)
            {
                if (d.End0 == null || d.End1 == null) continue;
                var dir = d.End1 - d.End0;
                if (dir.GetLength() < 1e-9) continue;
                var c = (d.End0 + d.End1) / 2;
                // ось вдоль «вверх» — её место по «вправо», и наоборот
                if (Math.Abs(dir.DotProduct(up)) > Math.Abs(dir.DotProduct(right))) across.Add(c.DotProduct(right));
                else along.Add(c.DotProduct(up));
            }
            var r = across.Count > 0 ? (across.Min() + across.Max()) / 2 : mid.DotProduct(right);
            var u = along.Count > 0 ? (along.Min() + along.Max()) / 2 : mid.DotProduct(up);
            return mid + right * (r - mid.DotProduct(right)) + up * (u - mid.DotProduct(up));
        }

        /// <summary>
        /// Середина элементов модели на виде — в осях вида (вправо, вверх), в пределах рамки обрезки, если она включена; глубина —
        /// середина рамки. Оформление (размеры, марки, виды) не учитывается: оно отражается по-своему. Модели нет — null.
        /// </summary>
        // не чертёж: связи и импорт (габарит — вся связь), марки видов, области, линии, группы (их элементы и так на виде)
        private static readonly HashSet<long> NotDrawing = new HashSet<long>(new[]
        {
            BuiltInCategory.OST_RvtLinks, BuiltInCategory.OST_Viewers, BuiltInCategory.OST_Elev, BuiltInCategory.OST_Cameras,
            BuiltInCategory.OST_SectionBox, BuiltInCategory.OST_VolumeOfInterest, BuiltInCategory.OST_Levels, BuiltInCategory.OST_Grids,
            BuiltInCategory.OST_CLines, BuiltInCategory.OST_ReferenceLines, BuiltInCategory.OST_Lines, BuiltInCategory.OST_SketchLines,
            BuiltInCategory.OST_IOSModelGroups, BuiltInCategory.OST_Matchline,
        }.Select(c => (long)c));

        private static XYZ ModelCenter(View view, out double[] model, Action<Element> seen)
        {
            model = null;
            var crop = view.CropBox;
            if (crop == null) return null;
            var toView = crop.Transform.Inverse;
            var plan = view is ViewPlan;
            // рамка, в которой считается чертёж: обрезка (если включена), на разрезах и узлах — и глубина вида
            var lo = new XYZ(view.CropBoxActive ? crop.Min.X : double.MinValue, view.CropBoxActive ? crop.Min.Y : double.MinValue,
                             plan ? double.MinValue : crop.Min.Z);
            var hi = new XYZ(view.CropBoxActive ? crop.Max.X : double.MaxValue, view.CropBoxActive ? crop.Max.Y : double.MaxValue,
                             plan ? double.MaxValue : crop.Max.Z);
            var options = new Options { View = view };
            double minX = double.MaxValue, minY = double.MaxValue, maxX = double.MinValue, maxY = double.MinValue;
            foreach (var e in new FilteredElementCollector(view.Document, view.Id).WhereElementIsNotElementType())
            {
                if (e.ViewSpecific || e is DatumPlane || e is ImportInstance || e.Category == null || e.Category.CategoryType != CategoryType.Model ||
                    NotDrawing.Contains(RevitCompat.Value(e.Category.Id))) continue;
                BoundingBoxXYZ b;
                try
                {
                    b = e.get_BoundingBox(view);
                }
                catch (Autodesk.Revit.Exceptions.ApplicationException)
                {
                    continue;
                }
                if (b == null) continue;
                var box = new Extent();
                for (var i = 0; i < 8; i++)
                    box.Add(toView.OfPoint(b.Transform.OfPoint(new XYZ((i & 1) == 0 ? b.Min.X : b.Max.X, (i & 2) == 0 ? b.Min.Y : b.Max.Y,
                                                                       (i & 4) == 0 ? b.Min.Z : b.Max.Z))));
                if (!box.Clamp(lo, hi)) continue;
                // на разрезах габарит сложной плиты шире видимого (16.11.2026, разрез 4-4 Фм-1: Г-образная плита — чертёж уехал на
                // 35 мм листа): по рёбрам геометрии в пределах рамки; арматура — по габариту, он и так точен
                if (!plan && !(e is Rebar) && !(e is RebarInSystem))
                {
                    var edges = new Extent();
                    try
                    {
                        var g = e.get_Geometry(options);
                        if (g != null) Edges(g, toView, lo, hi, edges);
                    }
                    catch (Autodesk.Revit.Exceptions.ApplicationException)
                    {
                        // геометрии нет — по габариту
                    }
                    if (edges.Any) box = edges;
                    else if (e.Category.Id.Equals(new ElementId(BuiltInCategory.OST_StructuralFoundation)) || e is Floor || e is Wall) continue;
                }
                seen(e);
                minX = Math.Min(minX, box.X0); minY = Math.Min(minY, box.Y0); maxX = Math.Max(maxX, box.X1); maxY = Math.Max(maxY, box.Y1);
            }
            if (minX > maxX) return null;
            var center = crop.Transform.OfPoint(new XYZ((minX + maxX) / 2, (minY + maxY) / 2, (crop.Min.Z + crop.Max.Z) / 2));
            // габарит — вдоль Right и Up вида (оси рамки обрезки могут не совпадать с ними по знаку)
            var right = view.RightDirection;
            var up = view.UpDirection;
            double r0 = double.MaxValue, r1 = double.MinValue, u0 = double.MaxValue, u1 = double.MinValue;
            for (var i = 0; i < 4; i++)
            {
                var p = crop.Transform.OfPoint(new XYZ((i & 1) == 0 ? minX : maxX, (i & 2) == 0 ? minY : maxY, crop.Min.Z));
                r0 = Math.Min(r0, p.DotProduct(right)); r1 = Math.Max(r1, p.DotProduct(right));
                u0 = Math.Min(u0, p.DotProduct(up)); u1 = Math.Max(u1, p.DotProduct(up));
            }
            model = new[] { r0, r1, u0, u1 };
            return center;
        }

        /// <summary>Габарит в осях рамки обрезки (X, Y) по точкам; Clamp — обрезать рамкой (с глубиной), пусто — false.</summary>
        private sealed class Extent
        {
            public double X0 = double.MaxValue, Y0 = double.MaxValue, Z0 = double.MaxValue, X1 = double.MinValue, Y1 = double.MinValue, Z1 = double.MinValue;
            public bool Any => X0 <= X1;

            public void Add(XYZ p)
            {
                X0 = Math.Min(X0, p.X); Y0 = Math.Min(Y0, p.Y); Z0 = Math.Min(Z0, p.Z);
                X1 = Math.Max(X1, p.X); Y1 = Math.Max(Y1, p.Y); Z1 = Math.Max(Z1, p.Z);
            }

            public bool Clamp(XYZ lo, XYZ hi)
            {
                X0 = Math.Max(X0, lo.X); Y0 = Math.Max(Y0, lo.Y); Z0 = Math.Max(Z0, lo.Z);
                X1 = Math.Min(X1, hi.X); Y1 = Math.Min(Y1, hi.Y); Z1 = Math.Min(Z1, hi.Z);
                return X0 <= X1 && Y0 <= Y1 && Z0 <= Z1;
            }
        }

        /// <summary>Рёбра тел и линии геометрии — в осях рамки, каждый отрезок обрезан рамкой [lo, hi]; что осталось — в extent.</summary>
        private static void Edges(GeometryElement g, Transform toView, XYZ lo, XYZ hi, Extent extent)
        {
            foreach (var o in g)
            {
                IList<XYZ> points = null;
                switch (o)
                {
                    case Solid solid when solid.Edges.Size > 0:
                        foreach (Edge edge in solid.Edges) Segments(edge.Tessellate(), toView, lo, hi, extent);
                        break;
                    case Curve curve when curve.IsBound:
                        points = curve.Tessellate();
                        break;
                    case GeometryInstance instance:
                        Edges(instance.GetInstanceGeometry(), toView, lo, hi, extent);
                        break;
                }
                if (points != null) Segments(points, toView, lo, hi, extent);
            }
        }

        private static void Segments(IList<XYZ> points, Transform toView, XYZ lo, XYZ hi, Extent extent)
        {
            for (var i = 0; i + 1 < points.Count; i++)
            {
                var a = toView.OfPoint(points[i]);
                var d = toView.OfPoint(points[i + 1]) - a;
                double t0 = 0, t1 = 1;
                if (!Slab(a.X, d.X, lo.X, hi.X, ref t0, ref t1) || !Slab(a.Y, d.Y, lo.Y, hi.Y, ref t0, ref t1) ||
                    !Slab(a.Z, d.Z, lo.Z, hi.Z, ref t0, ref t1)) continue;
                extent.Add(a + d * t0);
                extent.Add(a + d * t1);
            }
        }

        /// <summary>Отрезок p + d·t внутри [lo, hi] по одной оси: сужает [t0, t1]; не пересекает — false.</summary>
        private static bool Slab(double p, double d, double lo, double hi, ref double t0, ref double t1)
        {
            if (Math.Abs(d) < 1e-12) return p >= lo && p <= hi;
            var ta = (lo - p) / d;
            var tb = (hi - p) / d;
            if (ta > tb)
            {
                var t = ta;
                ta = tb;
                tb = t;
            }
            t0 = Math.Max(t0, ta);
            t1 = Math.Min(t1, tb);
            return t0 <= t1;
        }

        /// <summary>
        /// Вид, который на плане — линия разреза: разрез или узел, смотрящий вбок (19.11.2026: разрезы 1-1 и 2-2 опалубочного
        /// чертежа Фм-1 на листах 5 и 7 не поправлялись — вероятно, узлы); узел с плана смотрит вниз — это рамка, не линия.
        /// Обрезка не важна: длину линии задаёт рамка в любом случае.
        /// </summary>
        public static bool IsSectionLine(ViewSection section) =>
            (section.ViewType == ViewType.Section || section.ViewType == ViewType.Detail) && Math.Abs(section.ViewDirection.Z) < 0.5;

        /// <summary>Концы линии разреза на плане: начало и конец рамки обрезки разреза вдоль его «вправо».</summary>
        public static XYZ[] SectionEndsOf(ViewSection section)
        {
            var b = section.CropBox;
            return new[] { b.Transform.OfPoint(new XYZ(b.Min.X, 0, 0)), b.Transform.OfPoint(new XYZ(b.Max.X, 0, 0)) };
        }

        /// <summary>
        /// Начало размера: у одиночного — его, у цепочки — середина начал сегментов (Dimension.Origin у цепочки — исключение;
        /// 16.11.2026: на листах Фм-1 не запомнено 42 цепочки из 74 размеров — их оставлял на месте сам Revit).
        /// </summary>
        public static XYZ Origin(Dimension dim)
        {
            if (dim.NumberOfSegments == 0) return dim.Origin;
            XYZ sum = XYZ.Zero;
            var n = 0;
            foreach (DimensionSegment seg in dim.Segments)
            {
                sum += seg.Origin;
                n++;
            }
            return n == 0 ? null : sum / n;
        }

        /// <summary>Точка модели на листе — через видовой экран; вид с разделённой обрезкой или без преобразований — null.</summary>
        public static XYZ OnSheet(View view, Viewport viewport, XYZ point)
        {
            if (!viewport.HasViewportTransforms()) return null;
            var transforms = view.GetModelToProjectionTransforms();
            if (transforms.Count != 1) return null;
            var projection = transforms[0].GetModelToProjectionTransform().OfPoint(point);
            return viewport.GetProjectionToSheetTransform().OfPoint(projection);
        }

        public static bool IsSpotElevation(SpotDimension spot) =>
            spot.Category != null && RevitCompat.Value(spot.Category.Id) == (long)BuiltInCategory.OST_SpotElevations;

        private static TagState TagOf(IndependentTag tag, View view)
        {
            var t = new TagState
            {
                Id = tag.Id, Head = tag.TagHeadPosition, Orientation = tag.TagOrientation, HasLeader = tag.HasLeader,
                Box = BoxOf(tag, view),
            };
            try
            {
                t.Text = tag.TagText;
            }
            catch (Autodesk.Revit.Exceptions.ApplicationException)
            {
                // текст не читается — для проверки листа по длине нет
            }
            try
            {
                t.Angle = tag.RotationAngle;
                t.HasAngle = true;
            }
            catch (Autodesk.Revit.Exceptions.ApplicationException)
            {
                // угла нет у этой марки (старый вид марки) — ставится только ориентация
            }
            if (!tag.HasLeader) return t;
            t.FreeEnd = tag.LeaderEndCondition == LeaderEndCondition.Free;
            foreach (var r in tag.GetTaggedReferences())
            {
                t.Ends.Add(t.FreeEnd ? Try(() => tag.GetLeaderEnd(r)) : null);
                t.Elbows.Add(Try(() => tag.HasLeaderElbow(r) ? tag.GetLeaderElbow(r) : null));
            }
            return t;
        }

        private static SpotState SpotOf(Document doc, SpotDimension spot, View view)
        {
            var refs = spot.References;
            var s = new SpotState
            {
                Id = spot.Id, TypeId = spot.GetTypeId(), Origin = spot.Origin, Text = Try(() => spot.TextPosition),
                TextSize = TextSizeOf(doc.GetElement(spot.GetTypeId())),
                Reference = refs != null && refs.Size > 0 ? refs.get_Item(0).ConvertToStableRepresentation(doc) : null,
                LeaderEnd = Try(() => spot.LeaderEndPosition),
                Shoulder = Try(() => spot.LeaderHasShoulder ? spot.LeaderShoulderPosition : null),
            };
            s.HasLeader = s.LeaderEnd != null && s.LeaderEnd.DistanceTo(s.Origin) > 1e-6;
            try
            {
                s.Value = spot.ValueString;
            }
            catch (Autodesk.Revit.Exceptions.ApplicationException)
            {
                // значение не читается — новую отметку не с чем сверить
            }
            foreach (Parameter p in spot.Parameters)
            {
                if (p.IsReadOnly || !p.HasValue) continue;
                object value;
                switch (p.StorageType)
                {
                    case StorageType.Integer: value = p.AsInteger(); break;
                    case StorageType.Double: value = p.AsDouble(); break;
                    case StorageType.String: value = p.AsString(); break;
                    case StorageType.ElementId: value = p.AsElementId(); break;
                    default: continue;
                }
                s.Parameters.Add(new KeyValuePair<ElementId, object>(p.Id, value));
            }
            return s;
        }

        private static DimensionState DimensionOf(Document doc, Dimension dim)
        {
            var d = new DimensionState { Id = dim.Id, TypeId = dim.GetTypeId(), Segments = Math.Max(1, dim.NumberOfSegments) };
            foreach (Reference r in dim.References) d.References.Add(r.ConvertToStableRepresentation(doc));
            d.Origin = Origin(dim);
            d.Direction = (dim.Curve as Line)?.Direction;
            d.LinePoint = (dim.Curve as Line)?.Origin;
            if (dim.NumberOfSegments == 0)
            {
                d.Texts.Add(new SegmentText { Override = dim.ValueOverride, Prefix = dim.Prefix, Suffix = dim.Suffix, Above = dim.Above, Below = dim.Below,
                    Origin = Try(() => dim.Origin), Text = Try(() => dim.TextPosition) });
                if (dim.Value.HasValue) d.Values.Add(dim.Value.Value);
            }
            else
                foreach (DimensionSegment seg in dim.Segments)
                {
                    d.Texts.Add(new SegmentText { Override = seg.ValueOverride, Prefix = seg.Prefix, Suffix = seg.Suffix, Above = seg.Above, Below = seg.Below,
                        Origin = Try(() => seg.Origin), Text = Try(() => seg.TextPosition) });
                    if (seg.Value.HasValue) d.Values.Add(seg.Value.Value);
                }
            return d;
        }

        private static TextState TextOf(TextNote text, View view, List<Curve> lines)
        {
            var t = new TextState { Id = text.Id, Coord = text.Coord, Base = text.BaseDirection, Up = text.UpDirection };
            XYZ anchor = null;
            foreach (var leader in text.GetLeaders())
            {
                t.Ends.Add(leader.End);
                t.Elbows.Add(Try(() => leader.Elbow));
                if (anchor == null) anchor = Try(() => leader.Anchor);
            }
            if (t.Ends.Count == 0) Shelf(text, view, lines, t);
            // опорная точка: ширина и высота текста — в мм листа, на виде — умножить на масштаб
            var scale = Math.Max(1, view.Scale);
            double width = 0, height = 0;
            try
            {
                width = text.Width * scale;
                height = text.Height * scale;
            }
            catch (Autodesk.Revit.Exceptions.ApplicationException)
            {
                // размеры не читаются — опора в Coord, как было
            }
            t.Align = (int)text.HorizontalAlignment;
            t.Width = width;
            t.Height = height;
            t.RefB = text.HorizontalAlignment == HorizontalTextAlignment.Left ? width / 2
                : text.HorizontalAlignment == HorizontalTextAlignment.Right ? -width / 2 : 0;
            if (anchor != null)
            {
                t.RefU = (anchor - t.Coord).DotProduct(t.Up);
                t.RefWhat = "выноска";
            }
            else if (t.Shelf)
            {
                t.RefU = -height;
                t.RefWhat = "полка";
            }
            else
            {
                t.RefU = -height / 2;
                t.RefWhat = "середина";
            }
            t.Ref = t.Coord + t.Base * t.RefB + t.Up * t.RefU;
            return t;
        }

        /// <summary>Линии детализации вида — один раз на вид.</summary>
        private static List<Curve> LinesOf(Document doc, View view, ref List<Curve> lines)
        {
            if (lines != null) return lines;
            lines = new List<Curve>();
            foreach (var c in new FilteredElementCollector(doc, view.Id).OfClass(typeof(CurveElement)).OfType<DetailCurve>())
                if (c.OwnerViewId == view.Id && c.GeometryCurve != null && c.GeometryCurve.IsBound) lines.Add(c.GeometryCurve);
            return lines;
        }

        /// <summary>
        /// Текст на полке (лист 7 Фм-1, 19.11.2026: «1» над полкой с наклонной линией к стержню — после отражения текст ушёл от
        /// полки на две высоты): низ рамки касается линии детализации (±1,5 мм листа) или текст весь подчёркнут.
        /// </summary>
        private static void Shelf(TextNote text, View view, List<Curve> lines, TextState t)
        {
            var box = text.get_BoundingBox(view);
            if (box == null) return;
            var up = text.UpDirection;
            var along = text.BaseDirection;
            var c = (box.Min + box.Max) / 2;
            double hh = 0, hw = 0;
            for (var k = 0; k < 8; k++)
            {
                var p = new XYZ((k & 1) == 0 ? box.Min.X : box.Max.X, (k & 2) == 0 ? box.Min.Y : box.Max.Y, (k & 4) == 0 ? box.Min.Z : box.Max.Z);
                hh = Math.Max(hh, Math.Abs((p - c).DotProduct(up)));
                hw = Math.Max(hw, Math.Abs((p - c).DotProduct(along)));
            }
            if (hh <= 0) return;
            var tol = 1.5 * Math.Max(1, view.Scale) / 304.8;
            var shelf = false;
            try
            {
                shelf = text.GetFormattedText().GetUnderlineStatus() == FormatStatus.All;
            }
            catch (Autodesk.Revit.Exceptions.ApplicationException)
            {
                // форматирование не прочитать — только по линиям
            }
            if (!shelf && lines != null)
                foreach (var curve in lines)
                {
                    for (var i = 0; i <= 10 && !shelf; i++)
                    {
                        var p = curve.Evaluate(i / 10.0, true) - c;
                        shelf = Math.Abs(p.DotProduct(up) + hh) < tol && Math.Abs(p.DotProduct(along)) < hw + tol;
                    }
                    if (shelf) break;
                }
            if (!shelf) return;
            t.Shelf = true;
            t.Center = c;
            t.Up = up;
            t.Half = hh;
        }

        private static OtherState OtherOf(Element e, View view)
        {
            var box = e.get_BoundingBox(view);
            if (box == null) return null;
            return new OtherState { Id = e.Id, What = Describe(e), Center = (box.Min + box.Max) / 2, Box = BoxOf(e, view) };
        }

        /// <summary>Габарит элемента на виде — два угла в координатах модели (с учётом Transform габарита); нет — null.</summary>
        public static XYZ[] BoxOf(Element e, View view)
        {
            try
            {
                var b = e.get_BoundingBox(view);
                if (b == null) return null;
                double x0 = double.MaxValue, y0 = double.MaxValue, z0 = double.MaxValue, x1 = double.MinValue, y1 = double.MinValue, z1 = double.MinValue;
                for (var k = 0; k < 8; k++)
                {
                    var p = b.Transform.OfPoint(new XYZ((k & 1) == 0 ? b.Min.X : b.Max.X, (k & 2) == 0 ? b.Min.Y : b.Max.Y, (k & 4) == 0 ? b.Min.Z : b.Max.Z));
                    x0 = Math.Min(x0, p.X); y0 = Math.Min(y0, p.Y); z0 = Math.Min(z0, p.Z);
                    x1 = Math.Max(x1, p.X); y1 = Math.Max(y1, p.Y); z1 = Math.Max(z1, p.Z);
                }
                return new[] { new XYZ(x0, y0, z0), new XYZ(x1, y1, z1) };
            }
            catch (Autodesk.Revit.Exceptions.ApplicationException)
            {
                return null;
            }
        }

        /// <summary>Высота текста типа (размера, отметки) — мм листа; нет — 2,5.</summary>
        public static double TextSizeOf(Element type)
        {
            try
            {
                var p = type?.get_Parameter(BuiltInParameter.TEXT_SIZE);
                if (p != null && p.HasValue && p.AsDouble() > 0) return p.AsDouble() * 304.8;
            }
            catch (Autodesk.Revit.Exceptions.ApplicationException)
            {
                // нет параметра — по умолчанию
            }
            return 2.5;
        }

        public static string Describe(Element e)
        {
            var category = e.Category?.Name ?? "элемент";
            return category + " " + RevitCompat.Value(e.Id);
        }

        private static XYZ Try(Func<XYZ> get)
        {
            try
            {
                return get();
            }
            catch (Autodesk.Revit.Exceptions.ApplicationException)
            {
                // у этой выноски точки нет (прикреплённый конец, нет излома) — восстанавливать нечего
                return null;
            }
        }
    }
}
