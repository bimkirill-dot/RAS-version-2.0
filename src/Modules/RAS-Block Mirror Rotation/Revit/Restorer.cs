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
        public int TagsMoved, Labels, Sections, SectionMarks, ViewportsInside, ViewportsApart, DimensionsBoth;
        // виды, развёрнутые обратно (смотрели с другой стороны), и «прочее» на них, отражённое обратно (01.12.2026)
        public int ViewsTurned, OthersTurned;
        // размеры, которым возвращены тексты, стёртые Revit при отражении (01.12.2026)
        public int DimensionTexts;
        // проверка листа (26.11.2026): налезаний, которых не было до отражения, — отодвинуто и осталось
        public int ClashesMoved, ClashesLeft, AnnotationFamilies;
        public List<ReportRow> Rows = new List<ReportRow>();
        public List<string> Notes = new List<string>();
        /// <summary>Разбор по каждому размеру и отметке — отдельным файлом рядом с журналом (13.11.2026: «ничего не изменилось»).</summary>
        public List<string> Debug = new List<string>();
        // все строки — в список и в журнал (проверка 30.11.2026: при 3000 на всём блоке терялись строки «Revit удалил при
        // отражении — восстановите вручную», они добавляются последними); предел — только от бесконечного роста
        public const int MaxRows = 100000;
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
            foreach (var v in snapshot.Views) Guard("якорь вида «" + v.Name + "»", () => OldAnchor(v));
            // виды, которые Revit развернул (смотрят с другой стороны), — обратно, до оформления
            Guard("виды, смотрящие с другой стороны", () => TurnViews(snapshot));
            // значки, нарисованные Revit зеркально, — до любых сдвигов значков (по их габариту считаются сдвиги)
            Guard("значки разрезов", () =>
            {
                var all = new Dictionary<string, ViewSection>();
                foreach (var vs in new FilteredElementCollector(_doc).OfClass(typeof(ViewSection)).Cast<ViewSection>())
                    if (!vs.IsTemplate && !all.ContainsKey(vs.Name)) all[vs.Name] = vs;
                HeadsBack(snapshot, all);
            });
            if (_turned.Count > 0) Guard("марки развёрнутых разрезов", () => TurnedMarks(snapshot));
            var onSheets = new HashSet<ElementId>(snapshot.Views.Select(v => v.Id));
            for (var i = 0; i < snapshot.Views.Count; i++)
            {
                var state = snapshot.Views[i];
                // сбой одного вида — только этот вид (проверка 30.11.2026: исключение вне операции вида уходило из Run, и группа
                // операций откатывала все уже восстановленные виды — 16.11 на всём блоке так и было, InvalidObjectException)
                try
                {
                    progress?.Invoke(i);
                    _turn = TurnOf(state.Id);
                    _shift = _turn?.Shift;
                    _sheet = _turn != null && _turn.Flat && state.Anchor != null && state.Right != null && state.Up != null;
                    if (_sheet) Guard("середина сечения «" + state.Name + "»", () => SheetAnchor(state));
                    Dependent(state, onSheets);
                    RestoreView(state);
                }
                catch (Exception ex)
                {
                    _report.ViewsFailed++;
                    _report.Add(null, null, state.Name, "восстановление вида прервано — " + Line1(ex));
                    _report.Debug.Add($"вид | {state.Name} | прерван вне операции вида — {ex.GetType().Name}: {Line1(ex)}");
                }
                finally
                {
                    _turn = null;
                    _shift = null;
                    _sheet = false;
                }
            }
            Guard("линии разрезов на планах", () => Sections(snapshot));
            Guard("виды на листах — на место", () => CheckViewports(snapshot));
            if (renameGrids) Guard("переименование осей", RenameGrids);
            if (_repin.Count > 0) Guard("закрепить оси снова", Repin);
            if (_newDims.Count > 0 && !Off("endtexts")) Guard("тексты перестроенных размеров", NewDimTexts);
            return _report;
        }

        /// <summary>Шаг после видов: сбой — строка итога, сделанное на видах остаётся (проверка 30.11.2026).</summary>
        private void Guard(string what, Action action)
        {
            try
            {
                action();
            }
            catch (Exception ex)
            {
                _report.Add(null, null, what, "не выполнено — " + Line1(ex));
                _report.Debug.Add($"{what} | не выполнено — {ex.GetType().Name}: {Line1(ex)}");
            }
        }

        private static string Line1(Exception ex) => (ex.Message ?? "").Split('\n')[0].Trim();

        /// <summary>
        /// Зависимый вид, основного которого нет на листах: его марки, размеры, отметки и тексты принадлежат основному виду
        /// (OwnerViewId) и не запоминаются — строка в итог, а не молча (проверка 30.11.2026). Основной на листе — его оформление
        /// восстанавливается с ним.
        /// </summary>
        private void Dependent(ViewState state, HashSet<ElementId> onSheets)
        {
            if (!(_doc.GetElement(state.Id) is View view)) return;
            var primary = view.GetPrimaryViewId();
            if (primary == null || primary == ElementId.InvalidElementId || onSheets.Contains(primary)) return;
            _report.Add(view, null, "вид", "зависимый вид — марки, размеры, отметки и тексты на нём принадлежат основному виду (его нет на листах) " +
                                          "и не восстановлены, проверьте");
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

        /// <summary>
        /// Отражённая точка оформления. На развёрнутом обратно разрезе (TurnViews) плоскость вида переехала на глубину вида —
        /// точка оформления сдвигается за ней вдоль взгляда (на листе — там же).
        /// </summary>
        private XYZ Map(XYZ p)
        {
            var m = MapModel(p);
            return m == null || _shift == null ? m : m + _shift;
        }

        /// <summary>Отражённая точка модели (без сдвига плоскости вида): отметки ставятся на грань элемента.</summary>
        private XYZ MapModel(XYZ p)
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
        private bool _safe;

        // опыты мостом (tools\RevitDev): переменная процесса RAS_MIRROR_EXP — какие шаги выключить (через запятую): line, lost,
        // unread, remeasure — перестройка размеров; endtexts — тексты перестроенных в конце прогона; markdims — сверка размеров
        // разреза при сдвиге его марки; spottext — текст новой высотной отметки
        private static bool Off(string step) =>
            (Environment.GetEnvironmentVariable("RAS_MIRROR_EXP") ?? "").Split(',').Contains(step);

        // надписи размеров вида, которые плагин ставит или держит (перестроенные и отражённые Revit): в конце вида и после
        // сохранения вида сверить ещё раз — Revit при сохранении уводит надписи «лесенкой» (25.11.2026, лист 14; 27.11.2026, лист
        // 14, прогоны 15:58 и 16:09: «100x6», «100x8», «200x3», «100x10» на длинных выносках)
        private sealed class PlacedText
        {
            public ElementId Dim;
            public int Index;
            // место надписи; у не сдвинутой человеком — где её поставил Revit (запомнено при расстановке)
            public XYZ Target;
            // середина сегмента — по ней сегмент ищется в конце вида (не по номеру)
            public XYZ Origin;
            // не сдвинутая человеком: ушла — на обычное место (ResetTextPosition)
            public bool Default;
            // только что сброшена на обычное место — запомнить, куда её поставил Revit
            public bool JustReset;
        }

        private readonly List<PlacedText> _placed = new List<PlacedText>();
        // не сдвинутые человеком числа размеров с развернувшимся «верхом» текста: место «вместе с чертежом» (ключ — DimKey)
        private readonly Dictionary<string, XYZ> _mirrorTo = new Dictionary<string, XYZ>();
        // переведённые проверкой листа вместе с чертежом — на весь прогон (тексты перестроенных размеров в конце прогона)
        private readonly HashSet<string> _mirroredDefaults = new HashSet<string>();
        // значки разрезов на нескольких разрезах и фасадах: сколько каждому виду надо сдвинуть (мм листа) и уже сдвинутые
        private readonly Dictionary<string, List<double>> _markWants = new Dictionary<string, List<double>>();
        private readonly HashSet<string> _markDone = new HashSet<string>();

        /// <summary>
        /// Значок и направление его линии в модели: один сдвиг — только между видами, где линия значка идёт одинаково. На виде
        /// поперёк (сечение видно торцом) «вдоль линии» — другое направление модели, и сдвиги не сравнить (08.12.2026, лист 25:
        /// «СЖм-24_Выпуски сечения» — на виде СЖм-24 вдоль X, на «СЖм-12. Выпуски» вдоль Y, −61 и +59 мм считались одним рядом).
        /// </summary>
        private static string MarkKey(ElementId id, XYZ line)
        {
            var c = Canon(line.Normalize());
            var axis = Math.Abs(c.X) >= Math.Abs(c.Y) && Math.Abs(c.X) >= Math.Abs(c.Z) ? "x" : Math.Abs(c.Y) >= Math.Abs(c.Z) ? "y" : "z";
            return RevitCompat.Value(id) + "|" + axis;
        }
        private static string DimKey(ElementId dim, int index) => "р" + RevitCompat.Value(dim) + "." + index;

        // куда плагин поставил голову марки (TagHeads / отражённое место) — для проверки листа: марка на этом месте не двигается
        private readonly Dictionary<ElementId, XYZ> _tagHead = new Dictionary<ElementId, XYZ>();

        // новые отметки и размеры взамен прежних — чьё у них «до отражения» (проверка листа)
        private readonly Dictionary<ElementId, SpotState> _newSpots = new Dictionary<ElementId, SpotState>();
        private readonly Dictionary<ElementId, DimensionState> _newDims = new Dictionary<ElementId, DimensionState>();
        // тексты новых высотных отметок — ставятся в конце вида, после размеров: место текста Revit принимает только после
        // перерисовки, а перерисовка сразу после отметки меняла решения о размерах вида (лист 22: «910» без сегмента)
        private readonly List<Tuple<ElementId, XYZ>> _spotTexts = new List<Tuple<ElementId, XYZ>>();
        // вид перестроенного размера — для надписей в конце прогона (NewDimTexts)
        private readonly Dictionary<ElementId, ViewState> _newDimViews = new Dictionary<ElementId, ViewState>();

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
                    _step = null;
                    _placed.Clear();
                    _mirrorTo.Clear();
                    _tagHead.Clear();
                    _rowsCleared.Clear();
                    var pinned = Unpin(state);
                    // развёрнутый обратно вид: линии, области, узлы, стоящие зеркально, — обратно
                    if (_turn != null) One(view, view.Id, "прочее развёрнутого вида", () => UnturnAll(view, state));
                    foreach (var d in state.Datums) One(view, d.Id, d.Name, () => Datum(view, state, d));
                    _step = "отражённые марки";
                    Unmirror(view, state);
                    _step = null;
                    var heads = TagHeads(view, state);
                    foreach (var tag in state.Tags) One(view, tag.Id, null, () => Tag(view, state, tag, heads));
                    foreach (var text in state.Texts) One(view, text.Id, null, () => Text(view, state, text));
                    foreach (var spot in state.Spots) One(view, spot.Id, null, () => Spot(view, state, spot));
                    _kept.Clear();
                    _step = "стороны размеров";
                    SideVotes(view, state);
                    foreach (var dim in state.Dimensions) One(view, dim.Id, null, () => Dimension(view, state, dim));
                    foreach (var dim in state.Dimensions) One(view, dim.Id, null, () => LostTexts(view, dim));
                    One(view, view.Id, "ряды размеров", () => DimRows(view, state));
                    _mirroredDims.Clear();
                    // как на листе марки и размеры стоят, как до отражения, — отодвигать нечего
                    if (!_sheet)
                        foreach (var tag in state.Tags) One(view, tag.Id, null, () => Clear(view, state, tag));
                    foreach (var other in state.Others) Other(view, state, other);
                    // вид на листе — последним: кружки и размеры меняют габариты вида, и Revit сдвигает видовой экран
                    // (13.11.2026: план Фм-1 на листе 5 ушёл за рамку — вид ставился первым, потом оси и размеры)
                    _step = "перерисовка вида";
                    _doc.Regenerate();
                    _step = "надписи в конце вида";
                    HoldPlaced(view, "в конце вида");
                    _step = "тексты отметок";
                    SpotTexts();
                    _step = "марки скрытых стержней";
                    if (_turn != null) RetagHiddenBars(view, state);
                    _step = "проверка листа";
                    try { Layout(view, state); }
                    catch (Exception ex) { _report.Debug.Add($"проверка листа | {view.Name} | не выполнена — {ex.Message.Split('\n')[0]}"); }
                    One(view, state.ViewportId, "видовой экран", () => Viewport(view, state));
                    foreach (var id in pinned)
                        if (_doc.GetElement(id) is Element e && !e.Pinned) e.Pinned = true;
                    if (pinned.Count > 0) _report.Debug.Add($"закреплённые | {view.Name} | откреплено на время и закреплено снова: {pinned.Count}");
                }
                catch (Exception ex)
                {
                    t.RollBack();
                    // сбой внутри Revit (External component…) — не повторять: на тех же видах он повторяется (12–13.11.2026)
                    if (!again && !(ex is System.Runtime.InteropServices.SEHException))
                    {
                        _report.Debug.Add($"вид | {view.Name} | прерван ({ex.Message.Split('\n')[0]}) — ещё раз без перестройки размеров по граням стержней");
                        Again(state);
                        return;
                    }
                    _report.ViewsFailed++;
                    _report.Add(view, null, "вид", "восстановление вида прервано — " + ex.Message + (_step != null ? " (шаг: " + _step + ")" : ""));
                    return;
                }
                if (t.Commit() != TransactionStatus.Committed)
                {
                    if (!again)
                    {
                        _report.Debug.Add($"вид | {view.Name} | Revit не принял ({string.Join("; ", errors.Distinct().Take(2))}) — ещё раз без перестройки размеров по граням стержней");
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
            {
                using (var t2 = new Transaction(_doc, "RAS: надписи размеров «" + view.Name + "»"))
                {
                    var options2 = t2.GetFailureHandlingOptions();
                    options2.SetFailuresPreprocessor(new QuietWarnings(new List<string>()));
                    options2.SetClearAfterRollback(true);
                    t2.SetFailureHandlingOptions(options2);
                    t2.Start();
                    try
                    {
                        HoldPlaced(view, "после сохранения вида");
                        // проверка листа — ещё раз по тому, что оставил Revit при сохранении (03.12.2026, листы 42–46: «650» у
                        // лестниц в конце вида на линии, после сохранения Revit ставил её на выноску к «200» — «200650»)
                        _doc.Regenerate();
                        try { Layout(view, state, true); }
                        catch (Exception ex) { _report.Debug.Add($"проверка листа | {view.Name} | после сохранения не выполнена — {ex.Message.Split('\n')[0]}"); }
                        if (t2.Commit() == TransactionStatus.Committed) CheckPlaced(view);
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
            _safe = true;
            try { RestoreView(state, true); }
            finally { _safe = false; }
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
        // шаг вида, на котором идёт работа, — в строку «прервано» при сбое внутри Revit (External component…)
        private string _step;

        private void One(View view, ElementId id, string name, Action body)
        {
            _step = name ?? "элемент " + RevitCompat.Value(id);
            try
            {
                body();
            }
            catch (Autodesk.Revit.Exceptions.ApplicationException ex)
            {
                var e = _doc.GetElement(id);
                _report.Add(view, id, e != null ? Snapshot.Describe(e) : name ?? "элемент " + RevitCompat.Value(id), "не восстановлен — " + ex.Message);
            }
            // ошибка в правиле одного элемента не откатывает весь вид (08.12.2026, лист 268: NullReference в «аннотации-линии»
            // откатил всё оформление нижнего плана — оси и цепочки легли на соседний вид); в итог и журнал — как есть
            catch (Exception ex) when (ex is NullReferenceException || ex is InvalidOperationException || ex is ArgumentException ||
                                       ex is IndexOutOfRangeException)
            {
                _report.Debug.Add($"ошибка плагина | {view.Name} | шаг «{_step}» | {ex.GetType().Name}: {ex.Message} | " +
                                  (ex.StackTrace ?? "").Split('\n').FirstOrDefault()?.Trim());
                _report.Add(view, id, name ?? "элемент " + RevitCompat.Value(id), "не восстановлен — ошибка плагина: " + ex.Message);
            }
        }

        // ── вид, который Revit развернул ──

        /// <summary>Вид, развёрнутый обратно: середина рамки (ось разворота), сдвиг плоскости вида вдоль взгляда, как развёрнут.</summary>
        private sealed class TurnInfo
        {
            public XYZ Center, Shift;
            // начало вида до поворота: на сечении сверху вниз «прочее» Revit сдвигает вместе с началом вида (UnturnAll)
            public XYZ Origin0;
            // значок отражён (разрез вдоль оси отражения), а не повёрнут: «отразить значок обратно» на планах не нужно
            public bool Mirrored;
            // сечение сверху вниз (взгляд вертикальный) — поворот в своей плоскости; иначе — разрез смотрит с прежней стороны
            public bool Flat;
        }

        private readonly Dictionary<ElementId, TurnInfo> _turned = new Dictionary<ElementId, TurnInfo>();
        // виды, которые развернуть не вышло (смотрят с другой стороны): их значок, нарисованный зеркально, — по виду
        private readonly HashSet<ElementId> _notTurned = new HashSet<ElementId>();

        // оси и уровни, откреплённые перед разворотом вида, — закрепить снова в конце (Run)
        private readonly HashSet<ElementId> _repin = new HashSet<ElementId>();

        // вид, оформление которого восстанавливается сейчас: развёрнут ли он и на сколько переехала его плоскость (Map)
        private TurnInfo _turn;
        private XYZ _shift;

        // развёрнутое обратно сечение сверху вниз: оформление — как на листе до отражения (Put)
        private bool _sheet;

        /// <summary>
        /// Точка оформления (голова марки, текст, излом выноски, линия перестроенного размера): на развёрнутом обратно сечении
        /// сверху вниз — как на листе до отражения (разработчик, 01.12.2026, лист 29, сечение 1-1: «как на снимке до» — по
        /// правилу плана марки ушли вниз, размеры наверх, на заголовок «1 – 1»); иначе — отражённая. Острия выносок — на
        /// элементы (Map).
        /// </summary>
        private XYZ Put(View view, ViewState state, XYZ p) => _sheet ? Keep(view, state, p) : Map(p);

        private TurnInfo TurnOf(ElementId id)
        {
            if (id == null) return null;
            if (_turned.TryGetValue(id, out var t)) return t;
            if (_doc.GetElement(id) is View v)
            {
                var primary = v.GetPrimaryViewId();
                if (primary != null && primary != ElementId.InvalidElementId && _turned.TryGetValue(primary, out t)) return t;
            }
            return null;
        }

        /// <summary>
        /// Разрезы и сечения, которые после «Отразить проект» смотрят с другой стороны (разработчик, 01.12.2026, лист 29
        /// «Фрагмент 16»: стена вдоль оси отражения — на разрезе вдоль неё и на сечении 1-1 оси пошли 8…1 вместо 1…8). Зеркальных
        /// видов Revit не делает и разворачивает вид: «вправо» вида после отражения — против прежнего. Такой вид — обратно, на
        /// 180° вокруг вертикали через середину его рамки: разрез смотрит с прежней стороны на тот же кусок модели (рамка на
        /// месте, линия разреза — по другую сторону рамки, ничего не пропадает), сечение сверху вниз поворачивается в своей
        /// плоскости (смотрит вниз, как было). Кнопка Revit «развернуть разрез» не годится (разработчик проверил): разрез
        /// смотрит на другой кусок модели, сечение — вверх, элементы пропадают, марка смотрит не туда. Каждый вид — своей
        /// операцией, до оформления; основные — раньше зависимых. Планы и разрезы поперёк оси отражения не меняются.
        /// </summary>
        private void TurnViews(Snapshot snapshot)
        {
            var states = snapshot.Views.Where(s => s.Right != null && s.Up != null)
                .OrderBy(s => _doc.GetElement(s.Id) is View v && v.GetPrimaryViewId() != ElementId.InvalidElementId ? 1 : 0).ToList();
            Dictionary<string, List<Element>> viewers = null;
            foreach (var state in states)
            {
                if (!(_doc.GetElement(state.Id) is ViewSection view) || TurnOf(view.Id) != null) continue;
                if (view.RightDirection.DotProduct(state.Right) > -0.5) continue;
                if (viewers == null) viewers = Viewers();
                Guard("развернуть вид «" + view.Name + "»", () => TurnOne(view, state, viewers));
            }
        }

        /// <summary>
        /// Якорь развёрнутого сечения сверху вниз, где оформление — как на листе (Put): середина по высоте вида — середина
        /// элементов, у которых марки (стержни в стене), а не середина всей модели на виде. Чертёж отражён сверху вниз вокруг
        /// якоря: при якоре мимо стены стена уезжала от своих марок и размеров (01.12.2026, прогон 15:27, сечение 1-1 листа 29:
        /// стена поднялась, марки «6;7» легли на неё). Место якоря на листе — сдвиг на ту же разницу (как в OldAnchor).
        /// </summary>
        private void SheetAnchor(ViewState state)
        {
            if (!(_doc.GetElement(state.Id) is View view)) return;
            var up = view.UpDirection;
            double lo = double.MaxValue, hi = double.MinValue;
            // основа стержней с марками (стена): середина — по ней. Середина самих стержней — не середина стены (разный защитный
            // слой): линии детализации внутри стены вставали на 7 мм в сторону (проверено мостом 01.12.2026, лист 30: размер
            // «40 / 220 / 40» до стен и линий стал «47 / 220 / 33»)
            var hosts = new Dictionary<ElementId, int>();
            foreach (var t in state.Tags)
            {
                if (!(_doc.GetElement(t.Id) is IndependentTag tag)) continue;
                ICollection<ElementId> ids;
                try { ids = tag.GetTaggedLocalElementIds(); }
                catch (Autodesk.Revit.Exceptions.ApplicationException) { continue; }
                foreach (var id in ids)
                {
                    var e = _doc.GetElement(id);
                    var box = e == null ? null : Snapshot.BoxOf(e, view);
                    if (box == null) continue;
                    lo = Math.Min(lo, Math.Min(box[0].DotProduct(up), box[1].DotProduct(up)));
                    hi = Math.Max(hi, Math.Max(box[0].DotProduct(up), box[1].DotProduct(up)));
                    if (e is Autodesk.Revit.DB.Structure.Rebar rebar)
                    {
                        var h = rebar.GetHostId();
                        hosts[h] = hosts.TryGetValue(h, out var c) ? c + 1 : 1;
                    }
                }
            }
            if (lo > hi) return;
            var by = "середине элементов с марками";
            if (hosts.Count > 0)
            {
                // основа — самая узкая поперёк (вдоль «вверх» вида), что охватывает стержни: стена, а не плита, в которой
                // заанкерены выпуски (лист 30: у 6 стержней основа — фундаментная плита 19,6 м, у 4 — стена 300 мм)
                Element best = null;
                double bestSpan = double.MaxValue, bestLo = 0, bestHi = 0;
                foreach (var id in hosts.Keys)
                {
                    var host = _doc.GetElement(id);
                    var hb = host == null ? null : Snapshot.BoxOf(host, view);
                    if (hb == null) continue;
                    double a = Math.Min(hb[0].DotProduct(up), hb[1].DotProduct(up)), b = Math.Max(hb[0].DotProduct(up), hb[1].DotProduct(up));
                    if (a > lo + 1 / 304.8 || b < hi - 1 / 304.8) continue;
                    if (b - a < bestSpan)
                    {
                        best = host;
                        bestSpan = b - a;
                        bestLo = a;
                        bestHi = b;
                    }
                }
                if (best != null && bestSpan < (hi - lo) * 3 + 1)
                {
                    lo = bestLo;
                    hi = bestHi;
                    by = "середине основы стержней с марками (" + best.Category?.Name + ")";
                }
            }
            // по высоте вида: середина марок сейчас (отражённая) от отражённого якоря; до отражения — с другим знаком
            var delta = (lo + hi) / 2 - MapModel(state.Anchor).DotProduct(up);
            var d = state.Up * -delta;
            double x = d.DotProduct(state.Right) / state.Scale, y = d.DotProduct(state.Up) / state.Scale;
            var rotation = (_doc.GetElement(state.ViewportId) as Viewport)?.Rotation ?? ViewportRotation.None;
            var sheet = rotation == ViewportRotation.Clockwise ? new XYZ(y, -x, 0)
                : rotation == ViewportRotation.Counterclockwise ? new XYZ(-y, x, 0) : new XYZ(x, y, 0);
            state.Anchor = state.Anchor + d;
            if (state.AnchorOnSheet != null) state.AnchorOnSheet = state.AnchorOnSheet + sheet;
            state.AnchorWhat = "середина элементов с марками";
            _report.Debug.Add($"якорь | {state.Name} | сечение как на листе — по {by}: сдвиг {Math.Abs(delta) * 304.8:0} мм модели, " +
                              $"{sheet.GetLength() * 304.8:0.#} мм листа");
        }

        /// <summary>
        /// Марки развёрнутых разрезов на других видах — на место сразу после поворотов, до оформления (01.12.2026, мостом в
        /// Revit, лист 29: марка сечения 1-1 на разрезе «Фрагмент 16» после поворота — в 78,7 мм от места; плагин ставил её в
        /// конце, а марка двигается только с самим сечением — уже расставленное оформление сечения уезжало вместе с началом
        /// вида, вид на листе — на 157 мм туда и обратно, сечение — на 5 мм внутрь листа). Теперь сдвиг начала вида попадает в
        /// Origin0 → UnturnAll.
        /// </summary>
        private void TurnedMarks(Snapshot snapshot)
        {
            var all = new Dictionary<string, ViewSection>();
            foreach (var vs in new FilteredElementCollector(_doc).OfClass(typeof(ViewSection)).Cast<ViewSection>())
                if (!vs.IsTemplate && !all.ContainsKey(vs.Name)) all[vs.Name] = vs;
            MarkWants(snapshot, all);
            var errors = new List<string>();
            using (var t = new Transaction(_doc, "RAS: марки развёрнутых разрезов"))
            {
                var options = t.GetFailureHandlingOptions();
                options.SetFailuresPreprocessor(new QuietWarnings(errors));
                options.SetClearAfterRollback(true);
                t.SetFailureHandlingOptions(options);
                t.Start();
                foreach (var state in snapshot.Views)
                {
                    if (state.Model == null || state.Anchor == null) continue;
                    if (_doc.GetElement(state.Id) is View other && !(other is ViewPlan))
                        MarksOn(other, state, all, section => _turned.ContainsKey(section.Id));
                }
                t.Commit();
            }
        }

        /// <summary>
        /// Значки разрезов, которые Revit после отражения рисует зеркально: подпись головы — по другую сторону черты (08.12.2026,
        /// листы 158–199, фасады стен: номера горизонтальных сечений под чертой, у соседней стрелки; по габариту такого значка
        /// плагин ещё и сдвигал его — на листе 192 стрелки ушли на цепочки размеров). Смена типа, сдвиг туда и обратно не лечат;
        /// отражение самого значка плоскостью через середину рамки разреза поперёк «вправо» — лечит: рамка, взгляд, «вправо» и
        /// «вверх» те же, габарит значка — как до отражения (мостом, лист 158, СЖм-16 1-1 и 15-15: 21 мм листа → 11, до — 11).
        /// Отражается, только если на всех видах со значком его размеры (ширина и высота на листе) стали ближе к запомненным
        /// до отражения, а рамка разреза не сдвинулась; иначе — откат.
        /// </summary>
        private void HeadsBack(Snapshot snapshot, Dictionary<string, ViewSection> all)
        {
            if (Off("heads")) return;
            // значок → виды, где он был до отражения, с прежними размерами на листе
            var seen = new Dictionary<ElementId, List<(View View, double W, double H)>>();
            var names = new Dictionary<ElementId, string>();
            // значки, видные на планах, отражает обратно своё правило (Unmirror, после разрезов) — второе отражение здесь
            // возвращало их зеркальными (08.12.2026, прогон 1–49: листы 6, 7, 43–46 — «2-2», «11» на планах)
            var onPlans = new HashSet<ElementId>();
            foreach (var state in snapshot.Views)
            {
                if (state.Right == null || state.Up == null || !(_doc.GetElement(state.Id) is View other)) continue;
                if (other is ViewPlan)
                {
                    foreach (var m in state.Marks) onPlans.Add(m.Id);
                    continue;
                }
                var mm = 304.8 / Math.Max(1, other.Scale);
                try
                {
                    foreach (var viewer in new FilteredElementCollector(_doc, other.Id).OfCategory(BuiltInCategory.OST_Viewers).WhereElementIsNotElementType())
                    {
                        var was = state.Marks.FirstOrDefault(m => m.Id == viewer.Id);
                        if (was?.Box == null) continue;
                        var d = was.Box[1] - was.Box[0];
                        if (!seen.TryGetValue(viewer.Id, out var list)) seen[viewer.Id] = list = new List<(View, double, double)>();
                        list.Add((other, Math.Abs(d.DotProduct(state.Right)) * mm, Math.Abs(d.DotProduct(state.Up)) * mm));
                        names[viewer.Id] = viewer.get_Parameter(BuiltInParameter.VIEW_NAME)?.AsString() ?? viewer.Name;
                    }
                }
                catch (Autodesk.Revit.Exceptions.ApplicationException) { }
            }
            double Miss(Element viewer, List<(View View, double W, double H)> list)
            {
                var sum = 0.0;
                foreach (var (v, w, h) in list)
                {
                    var bb = viewer.get_BoundingBox(v);
                    if (bb == null) return double.MaxValue;
                    var d = bb.Transform.OfVector(bb.Max - bb.Min);
                    var mm = 304.8 / Math.Max(1, v.Scale);
                    sum += Math.Abs(Math.Abs(d.DotProduct(v.RightDirection)) * mm - w) + Math.Abs(Math.Abs(d.DotProduct(v.UpDirection)) * mm - h);
                }
                return sum;
            }
            List<XYZ> Crop(ViewSection s)
            {
                var cb = s.CropBox;
                return new List<XYZ> { cb.Transform.OfPoint(cb.Min), cb.Transform.OfPoint(cb.Max), s.ViewDirection, s.RightDirection };
            }
            var errors = new List<string>();
            var done = 0;
            using (var t = new Transaction(_doc, "RAS: значки разрезов"))
            {
                var options = t.GetFailureHandlingOptions();
                options.SetFailuresPreprocessor(new QuietWarnings(errors));
                options.SetClearAfterRollback(true);
                t.SetFailureHandlingOptions(options);
                t.Start();
                foreach (var kv in seen)
                {
                    if (onPlans.Contains(kv.Key)) continue;
                    if (!(_doc.GetElement(kv.Key) is Element viewer) || !names.TryGetValue(kv.Key, out var name) ||
                        !all.TryGetValue(name, out var section)) continue;
                    // развёрнутое обратно сечение — значок уже поставлен разворотом (TurnInfo); отражённый ещё раз, он сбивал
                    // надписи размеров самого сечения (08.12.2026, лист 29, «СЖм-16 Выпуск сечение»: «40*», «135» — к маркам)
                    if (_turned.ContainsKey(section.Id)) continue;
                    // неразвёрнутый вид смотрит с другой стороны — значок зеркальный по нему; отражённый ещё раз, он уходил
                    // с места, а сдвиг обратно не шёл (08.12.2026, лист 231, «СЖм-25_Разрез 2-2_Опалубка»: «2» — внутрь фасада)
                    if (_notTurned.Contains(section.Id)) continue;
                    double before;
                    try { before = Miss(viewer, kv.Value); }
                    catch (Autodesk.Revit.Exceptions.ApplicationException) { continue; }
                    // размеры как до отражения (до 2 мм листа на всех видах) — не трогать
                    if (before <= 2) continue;
                    var crop = Crop(section);
                    var mid = (crop[0] + crop[1]) / 2;
                    using (var st = new SubTransaction(_doc))
                    {
                        try
                        {
                            st.Start();
                            // закреплённый — на время отражения откреплён (листы 188–199: значки сечений СЖм-19, СЖм-20)
                            var pinned = viewer.Pinned;
                            if (pinned) viewer.Pinned = false;
                            ElementTransformUtils.MirrorElements(_doc, new List<ElementId> { viewer.Id },
                                Plane.CreateByNormalAndOrigin(section.RightDirection, mid), false);
                            if (pinned) viewer.Pinned = true;
                            _doc.Regenerate();
                            var after = Miss(viewer, kv.Value);
                            var now = Crop(section);
                            var same = crop.Zip(now, (a, b) => a.DistanceTo(b)).All(x => x < 1 / 304.8);
                            var line = $"значок разреза | «{name}» | {RevitCompat.Value(viewer.Id)} | размеры на листе от прежних: {before:0.#} мм, " +
                                       $"отражённого заново — {after:0.#} мм на видах: {kv.Value.Count}";
                            if (same && after + 1 < before)
                            {
                                st.Commit();
                                done++;
                                _report.Debug.Add(line + " — отражён заново");
                            }
                            else
                            {
                                st.RollBack();
                                _report.Debug.Add(line + (same ? " — не лучше, оставлен" : " — рамка разреза сдвинулась бы, оставлен"));
                            }
                        }
                        catch (Autodesk.Revit.Exceptions.ApplicationException ex)
                        {
                            if (st.HasStarted() && !st.HasEnded()) st.RollBack();
                            _report.Debug.Add($"значок разреза | «{name}» | {RevitCompat.Value(viewer.Id)} | не отразить — {Line1(ex)}");
                        }
                    }
                }
                t.Commit();
            }
            if (done > 0) _report.Debug.Add($"значки разрезов | отражено заново (подпись — как до отражения): {done}");
        }

        /// <summary>
        /// Сколько каждому разрезу и фасаду надо сдвинуть общий значок (MarksOn: один сдвиг на все виды). Считать до любого
        /// сдвига: развёрнутые разрезы двигались ещё в TurnedMarks — каждый фасад под себя, по очереди (08.12.2026, лист 73:
        /// а-а, б-б на трёх фасадах СЖм-4 — 345, 457 и 3 мм подряд, значки ушли на этажи).
        /// </summary>
        private void MarkWants(Snapshot snapshot, Dictionary<string, ViewSection> all)
        {
            _markWants.Clear();
            _markDone.Clear();
            foreach (var state in snapshot.Views)
            {
                if (state.Model == null || state.Anchor == null || !(_doc.GetElement(state.Id) is View other) || other is ViewPlan) continue;
                try
                {
                    foreach (var viewer in new FilteredElementCollector(_doc, other.Id).OfCategory(BuiltInCategory.OST_Viewers).WhereElementIsNotElementType())
                    {
                        var name = viewer.get_Parameter(BuiltInParameter.VIEW_NAME)?.AsString() ?? viewer.Name;
                        var was = state.Marks.FirstOrDefault(m => m.Id == viewer.Id);
                        var bb = viewer.get_BoundingBox(other);
                        if (name == null || !all.TryGetValue(name, out var section) || section.Id.Equals(other.Id) || was?.Box == null || bb == null) continue;
                        var line = section.ViewDirection.CrossProduct(other.ViewDirection);
                        if (line.GetLength() < 0.5) continue;
                        // в футах модели: значок один, виды разного масштаба
                        var along = (bb.Transform.OfPoint((bb.Min + bb.Max) / 2) - Map((was.Box[0] + was.Box[1]) / 2)).DotProduct(Canon(line.Normalize()));
                        var key = MarkKey(viewer.Id, line);
                        if (!_markWants.TryGetValue(key, out var list)) _markWants[key] = list = new List<double>();
                        list.Add(along);
                    }
                }
                catch (Autodesk.Revit.Exceptions.ApplicationException)
                {
                    // не разобрать — этот вид поправит значок сам
                }
            }
        }

        /// <summary>
        /// Направление линии значка — одним знаком на всех видах (большая составляющая — положительная): взгляд × взгляд
        /// у видов, смотрящих навстречу, даёт противоположные направления, и сдвиги «вдоль линии» не сравнить.
        /// </summary>
        private static XYZ Canon(XYZ line)
        {
            var big = Math.Abs(line.X) >= Math.Abs(line.Y) && Math.Abs(line.X) >= Math.Abs(line.Z) ? line.X
                    : Math.Abs(line.Y) >= Math.Abs(line.Z) ? line.Y : line.Z;
            return big < 0 ? -line : line;
        }

        /// <summary>Элементы модели, видимые на виде (номера).</summary>
        private HashSet<long> Visible(View view)
        {
            var ids = new HashSet<long>();
            foreach (var e in new FilteredElementCollector(_doc, view.Id).WhereElementIsNotElementType())
                if (!e.ViewSpecific && e.Category != null && e.Category.CategoryType == CategoryType.Model) ids.Add(RevitCompat.Value(e.Id));
            return ids;
        }

        /// <summary>Значки видов (разрезы, сечения, выноски) по имени вида.</summary>
        private Dictionary<string, List<Element>> Viewers()
        {
            var all = new Dictionary<string, List<Element>>();
            foreach (var e in new FilteredElementCollector(_doc).OfCategory(BuiltInCategory.OST_Viewers).WhereElementIsNotElementType())
            {
                var name = e.get_Parameter(BuiltInParameter.VIEW_NAME)?.AsString() ?? e.Name;
                if (string.IsNullOrEmpty(name)) continue;
                if (!all.TryGetValue(name, out var list)) all[name] = list = new List<Element>();
                list.Add(e);
            }
            return all;
        }

        private void TurnOne(ViewSection view, ViewState state, Dictionary<string, List<Element>> viewers)
        {
            var head = $"разворот вида | {view.Name} | ";
            var before = $"вправо {P(view.RightDirection)}, вверх {P(view.UpDirection)}, взгляд {P(view.ViewDirection)}";
            if (view.ViewType == ViewType.Elevation)
            {
                // значок фасада держит несколько видов — повернуть один нельзя
                _report.Add(view, null, "вид", "фасад после отражения смотрит с другой стороны (чертёж слева направо наоборот) — " +
                                              "плагин фасады не разворачивает, проверьте");
                _report.Debug.Add(head + before + " | фасад — не трогаю");
                return;
            }
            var box = view.CropBox;
            var center = box.Transform.OfPoint((box.Min + box.Max) / 2);
            var size = box.Max - box.Min;
            var flat = Math.Abs(view.ViewDirection.Z) > 0.5;
            var origin = view.Origin;
            var far = view.get_Parameter(BuiltInParameter.VIEWER_BOUND_ACTIVE_FAR)?.AsInteger();
            var datumsBefore = DatumsWithLine(view).Count;
            // значок вида: настоящий — обычно с номером на единицу меньше вида; иначе первый с тем же именем
            Element viewer = null;
            if (viewers.TryGetValue(view.Name, out var list))
                viewer = list.FirstOrDefault(e => RevitCompat.Value(e.Id) == RevitCompat.Value(view.Id) - 1) ?? list.FirstOrDefault();
            string how = null;
            var mirrored = false;
            var why = new List<string>();
            var errors = new List<string>();
            using (var t = new Transaction(_doc, "RAS: развернуть вид «" + view.Name + "»"))
            {
                var options = t.GetFailureHandlingOptions();
                options.SetFailuresPreprocessor(new QuietWarnings(errors));
                options.SetClearAfterRollback(true);
                t.SetFailureHandlingOptions(options);
                t.Start();
                // оси и уровни вида — открепить до поворота: закреплённые Revit мог не перестроить на виде (разработчик, 01.12.2026,
                // лист 31: оси сечения 1-1 после поворота без своих концов на виде); закрепляются снова в конце
                var pinnedDatums = 0;
                foreach (var dp in new FilteredElementCollector(_doc, view.Id).OfClass(typeof(Grid)).Cast<Element>()
                             .Concat(new FilteredElementCollector(_doc, view.Id).OfClass(typeof(Level)).Cast<Element>()))
                {
                    if (!dp.Pinned) continue;
                    try
                    {
                        dp.Pinned = false;
                        _repin.Add(dp.Id);
                        pinnedDatums++;
                    }
                    catch (Autodesk.Revit.Exceptions.ApplicationException)
                    {
                        // не открепляется — как есть
                    }
                }
                if (pinnedDatums > 0) why.Add($"откреплено осей и уровней {pinnedDatums}");
                // 0) разрез вдоль оси отражения — значок отразить плоскостью, в которой лежит линия разреза (проверено мостом в
                // Revit 01.12.2026, лист 23): взгляд и «вправо» — как до отражения, а концы линии на других видах — на своих
                // местах. Поворот на 180° менял концы местами — линия разреза б-б вытянута за рамку на 4,7 м с одной стороны и на
                // 0,6 м с другой, значки а–д на плане уходили к стене. Через саму линию — если в разрез попадают те же элементы
                // модели (не меньше 95 %); иначе — через середину рамки (тот же кусок модели, линия — по другую сторону рамки)
                if (!flat && viewer != null)
                {
                    var nn = view.ViewDirection;
                    var onLine = center + nn * (origin - center).DotProduct(nn);
                    var seen = Visible(view);
                    var ids = new List<ElementId> { viewer.Id };
                    void Flip(XYZ at)
                    {
                        var pinned = viewer.Pinned;
                        if (pinned) viewer.Pinned = false;
                        ElementTransformUtils.MirrorElements(_doc, ids, Plane.CreateByNormalAndOrigin(nn, at), false);
                        if (pinned && _doc.GetElement(viewer.Id) is Element again) again.Pinned = true;
                    }
                    how = TryTurn(view, state, center, size, why, "значок отражён через линию разреза", () => Flip(onLine), false, () =>
                    {
                        var now = Visible(view);
                        var kept = seen.Count(now.Contains);
                        if (seen.Count > 0 && kept >= seen.Count * 0.95) return true;
                        why.Add($"через линию — в разрезе осталось элементов {kept} из {seen.Count}");
                        return false;
                    });
                    if (how == null)
                        how = TryTurn(view, state, center, size, why, "значок отражён через середину рамки", () => Flip(center));
                    if (how != null) mirrored = true;
                }
                // 1) значок вида — на 180° вокруг вертикали через середину рамки
                if (how == null && viewer != null)
                    how = TryTurn(view, state, center, size, why, "значок повёрнут", () =>
                    {
                        var pinned = viewer.Pinned;
                        if (pinned) viewer.Pinned = false;
                        ElementTransformUtils.RotateElement(_doc, viewer.Id, Line.CreateBound(center, center + XYZ.BasisZ), Math.PI);
                        if (pinned && _doc.GetElement(viewer.Id) is Element again) again.Pinned = true;
                    });
                else why.Add("значок вида не найден");
                // 2) рамка вида — повёрнутым положением
                if (how == null)
                    how = TryTurn(view, state, center, size, why, "рамка повёрнута", () =>
                    {
                        var b = view.CropBox;
                        b.Transform = Transform.CreateRotationAtPoint(XYZ.BasisZ, Math.PI, center).Multiply(b.Transform);
                        view.CropBox = b;
                    });
                if (how == null)
                {
                    t.RollBack();
                    NotTurned(view, head + before, why);
                    return;
                }
                if (t.Commit() != TransactionStatus.Committed)
                {
                    why.Add("Revit не принял: " + string.Join("; ", errors.Distinct().Take(2)));
                    NotTurned(view, head + before, why);
                    return;
                }
            }
            var n = view.ViewDirection;
            var shift = flat ? XYZ.Zero : n * (view.Origin - origin).DotProduct(n);
            _turned[view.Id] = new TurnInfo { Center = center, Shift = shift, Flat = flat, Origin0 = origin, Mirrored = mirrored };
            _report.ViewsTurned++;
            _report.Debug.Add(head + before + (why.Count > 0 ? " | " + string.Join("; ", why) : "") + $" → вправо {P(view.RightDirection)}, вверх {P(view.UpDirection)}, взгляд {P(view.ViewDirection)} | {how}; " +
                              (flat ? "сечение — в своей плоскости" : $"плоскость вида переехала на {shift.GetLength() * 304.8:0} мм (глубина рамки " +
                                                                       $"{Math.Abs(size.Z) * 304.8:0} мм, дальняя подрезка {(far == 0 ? "выключена" : "включена")})"));
            KeepDatums(view, state, viewer, center, size, how, datumsBefore);
        }

        /// <summary>
        /// Оси вида после поворота (01.12.2026, лист 31, сечение 1-1: после поворота значка у всех 6 осей не стало своей линии на
        /// виде — Revit рисует их длиной оси в модели, кружки за листом, концы не ставятся ни линией, ни «Распространить
        /// границы»; на листе 29 такого не было). Линии пропали — 1) нарисовать вид (выгрузка картинки: Revit строит вид, руками
        /// после этого концы двигаются); 2) не помогло, а вид повёрнут значком — повернуть значок обратно и развернуть рамкой вида.
        /// В разбор — сколько осей с линией до поворота, после и после каждой попытки.
        /// </summary>
        private void KeepDatums(ViewSection view, ViewState state, Element viewer, XYZ center, XYZ size, string how, int before)
        {
            var head = $"оси после разворота | {view.Name} | ";
            if (before == 0)
            {
                _report.Debug.Add(head + "осей с линией вида не было и до разворота");
                return;
            }
            var after = DatumsWithLine(view).Count;
            var steps = new List<string> { $"до разворота {before}, после {after}" };
            if (after < before)
            {
                Draw(view, steps);
                after = DatumsWithLine(view).Count;
                steps.Add($"после рисования вида {after}");
            }
            if (after < before && viewer != null && how == "значок повёрнут")
            {
                var errors = new List<string>();
                var why = new List<string>();
                string other = null;
                using (var t = new Transaction(_doc, "RAS: развернуть вид «" + view.Name + "» рамкой"))
                {
                    var options = t.GetFailureHandlingOptions();
                    options.SetFailuresPreprocessor(new QuietWarnings(errors));
                    options.SetClearAfterRollback(true);
                    t.SetFailureHandlingOptions(options);
                    t.Start();
                    try
                    {
                        var pinned = viewer.Pinned;
                        if (pinned) viewer.Pinned = false;
                        ElementTransformUtils.RotateElement(_doc, viewer.Id, Line.CreateBound(center, center + XYZ.BasisZ), Math.PI);
                        if (pinned && _doc.GetElement(viewer.Id) is Element again) again.Pinned = true;
                        _doc.Regenerate();
                        other = TryTurn(view, state, center, size, why, "рамка повёрнута", () =>
                        {
                            var b = view.CropBox;
                            b.Transform = Transform.CreateRotationAtPoint(XYZ.BasisZ, Math.PI, center).Multiply(b.Transform);
                            view.CropBox = b;
                        });
                        if (other == null)
                        {
                            t.RollBack();
                            steps.Add("рамкой не развернуть: " + string.Join("; ", why));
                        }
                        else if (t.Commit() != TransactionStatus.Committed)
                            steps.Add("рамкой — Revit не принял: " + string.Join("; ", errors.Distinct().Take(2)));
                        else
                        {
                            after = DatumsWithLine(view).Count;
                            steps.Add($"развёрнут рамкой вместо значка — осей с линией {after}");
                            if (after < before)
                            {
                                Draw(view, steps);
                                after = DatumsWithLine(view).Count;
                                steps.Add($"после рисования вида {after}");
                            }
                        }
                    }
                    catch (Autodesk.Revit.Exceptions.ApplicationException ex)
                    {
                        if (t.HasStarted() && !t.HasEnded()) t.RollBack();
                        steps.Add("рамкой — " + Line1(ex));
                    }
                }
            }
            _report.Debug.Add(head + string.Join("; ", steps));
        }

        /// <summary>Оси на виде, у которых есть своя линия вида.</summary>
        private List<ElementId> DatumsWithLine(View view)
        {
            var ids = new List<ElementId>();
            foreach (var g in new FilteredElementCollector(_doc, view.Id).OfClass(typeof(Grid)).Cast<DatumPlane>())
            {
                try
                {
                    var c = g.GetCurvesInView(DatumExtentType.ViewSpecific, view).FirstOrDefault();
                    if (c != null && c.IsBound) ids.Add(g.Id);
                }
                catch (Autodesk.Revit.Exceptions.ApplicationException)
                {
                    // ось на виде не читается — без линии
                }
            }
            return ids;
        }

        /// <summary>Нарисовать вид — выгрузить его маленькой картинкой во временную папку (Revit строит графику вида).</summary>
        private void Draw(View view, List<string> steps)
        {
            var temp = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "RAS_v_2.0 разворот " + RevitCompat.Value(view.Id));
            try
            {
                System.IO.Directory.CreateDirectory(temp);
                var options = new ImageExportOptions
                {
                    ExportRange = ExportRange.SetOfViews, FilePath = System.IO.Path.Combine(temp, "вид"), ZoomType = ZoomFitType.FitToPage,
                    PixelSize = 256, ImageResolution = ImageResolution.DPI_72, HLRandWFViewsFileType = ImageFileType.PNG,
                    ShadowViewsFileType = ImageFileType.PNG,
                };
                options.SetViewsAndSheets(new List<ElementId> { view.Id });
                _doc.ExportImage(options);
            }
            catch (Exception ex)
            {
                steps.Add("нарисовать не вышло — " + Line1(ex));
            }
            finally
            {
                try { if (System.IO.Directory.Exists(temp)) System.IO.Directory.Delete(temp, true); }
                catch (Exception) { /* временная папка занята — не мешает */ }
            }
        }

        private void Repin()
        {
            using (var t = new Transaction(_doc, "RAS: закрепить оси снова"))
            {
                // предупреждения Revit — без окон (02.12.2026, разработчик: «опорные элементы некорректны», «зависимости не
                // выполняются» — окном при сохранении шагов без своего обработчика)
                var options = t.GetFailureHandlingOptions();
                options.SetFailuresPreprocessor(new QuietWarnings(new List<string>()));
                options.SetClearAfterRollback(true);
                t.SetFailureHandlingOptions(options);
                t.Start();
                var n = 0;
                foreach (var id in _repin)
                    if (_doc.GetElement(id) is Element e && !e.Pinned)
                    {
                        try { e.Pinned = true; n++; }
                        catch (Autodesk.Revit.Exceptions.ApplicationException) { /* не закрепляется — как есть */ }
                    }
                t.Commit();
                _report.Debug.Add($"оси после разворота | закреплено снова осей и уровней {n}");
            }
        }

        private void NotTurned(View view, string head, List<string> why)
        {
            _notTurned.Add(view.Id);
            _report.Add(view, null, "вид", "после отражения смотрит с другой стороны (оси и чертёж слева направо наоборот) — развернуть не вышло, " +
                                          "оформление поставлено по развёрнутому, проверьте");
            _report.Debug.Add(head + " | не развёрнут: " + string.Join("; ", why));
        }

        /// <summary>
        /// Один способ разворота — своей вложенной операцией: «вправо» и «вверх» — как до отражения, середина и размер рамки — те же.
        /// Нет — откат, причина в why.
        /// </summary>
        private string TryTurn(ViewSection view, ViewState state, XYZ center, XYZ size, List<string> why, string what, Action turn,
                               bool sameCenter = true, Func<bool> extra = null)
        {
            using (var st = new SubTransaction(_doc))
            {
                st.Start();
                try
                {
                    turn();
                    _doc.Regenerate();
                    var b = view.CropBox;
                    var c = b.Transform.OfPoint((b.Min + b.Max) / 2);
                    var s = b.Max - b.Min;
                    var ok = view.RightDirection.DotProduct(state.Right) > 0.99 && view.UpDirection.DotProduct(state.Up) > 0.99 &&
                             (!sameCenter || c.DistanceTo(center) < 0.01) && Math.Abs(Math.Abs(s.X) - Math.Abs(size.X)) < 0.01 &&
                             Math.Abs(Math.Abs(s.Y) - Math.Abs(size.Y)) < 0.01;
                    if (ok && extra != null && !extra()) ok = false;
                    if (ok)
                    {
                        st.Commit();
                        return what;
                    }
                    why.Add($"{what} — не то: вправо {P(view.RightDirection)}, вверх {P(view.UpDirection)}, середина рамки сдвинулась на " +
                            $"{c.DistanceTo(center) * 304.8:0} мм");
                    st.RollBack();
                }
                catch (Autodesk.Revit.Exceptions.ApplicationException ex)
                {
                    if (st.HasStarted() && !st.HasEnded()) st.RollBack();
                    why.Add(what + " — " + Line1(ex));
                }
            }
            return null;
        }

        /// <summary>
        /// «Прочее» (линии, области, узлы, типовые аннотации, линии обрыва) на развёрнутом обратно виде — на место (разрез — как
        /// отражённое, сечение сверху вниз — как на листе до отражения). Revit двигает его при отражении и при повороте вида
        /// по-своему, способ угадывать нельзя (01.12.2026: на разрезе «Фрагмент 16» всё встало отражением поперёк ширины; на
        /// сечении 1-1 листа 29 линии обрыва — сдвигом в 434 мм, на сечении листа 31 линии — отражением поперёк высоты и сдвигом
        /// 132 мм; по одному элементу соединённые линии рвались — «Не удалось сохранить элементы присоединенными», и Revit
        /// откатывал весь вид). Поэтому способ — один на вид, по данным: из «как есть», отражений поперёк ширины или высоты и
        /// поворота на 180° — тот, после которого с одним общим сдвигом на место (до 2 мм листа) встаёт больше всего элементов,
        /// не меньше половины; поровну — раньше по списку (отражение). Применяется ко всем не стоящим на месте сразу, одной
        /// операцией — соединения линий сохраняются. Не нашёлся — не трогать (Other покажет в итоге).
        /// </summary>
        private void UnturnAll(View view, ViewState state)
        {
            var r = view.RightDirection;
            var u = view.UpDirection;
            var mm = 304.8 / Math.Max(1, view.Scale);
            double Len(XYZ d) => Math.Sqrt(Math.Pow(d.DotProduct(r), 2) + Math.Pow(d.DotProduct(u), 2)) * mm;
            // сечение сверху вниз, как на листе: Revit отразил «прочее» вместе с моделью и при повороте вида сдвинул на сдвиг
            // начала вида (проверено мостом в Revit 01.12.2026, лист 31: 34 линии из 34 — ровно 131,9 мм = сдвиг начала; по
            // габаритам угадывать нельзя — у линий обрыва листа 29 габарит в 425 мм от места). Обратно: сдвиг назад и
            // отражение поперёк высоты через якорь — все сразу, одной операцией
            if (_turn.Flat && _sheet && _turn.Origin0 != null)
            {
                // Revit сдвигает вместе с началом вида не всё: линии и линии обрыва — да, типовые аннотации — нет (01.12.2026,
                // прогон 14–41, лист 36: две аннотации ушли на 228 мм за лист, и сечение подняло «внутрь листа» на верхний вид).
                // По элементу: после отражения поперёк высоты — со сдвигом начала назад или без, что ближе к месту по габариту
                var back = _turn.Origin0 - view.Origin;
                var plane = Plane.CreateByNormalAndOrigin(u, Map(state.Anchor));
                var flip = Transform.CreateReflection(plane);
                var moved = new List<ElementId>();
                var kept = new List<ElementId>();
                var fit = 0;
                foreach (var o in state.Others)
                {
                    var e = _doc.GetElement(o.Id);
                    if (e == null) continue;
                    var box = Snapshot.BoxOf(e, view);
                    var was = o.Box != null ? (o.Box[0] + o.Box[1]) / 2 : o.Center;
                    if (box == null || was == null || back.GetLength() <= Eps)
                    {
                        moved.Add(o.Id);
                        continue;
                    }
                    var c = (box[0] + box[1]) / 2;
                    var target = Keep(view, state, was);
                    var withShift = Len(target - flip.OfPoint(c + back));
                    var without = Len(target - flip.OfPoint(c));
                    if (without + 0.5 < withShift) kept.Add(o.Id);
                    else moved.Add(o.Id);
                    if (Math.Min(withShift, without) <= 2) fit++;
                }
                if (moved.Count + kept.Count == 0) return;
                if (moved.Count > 0)
                {
                    if (back.GetLength() > Eps) ElementTransformUtils.MoveElements(_doc, moved, back);
                    ElementTransformUtils.MirrorElements(_doc, moved, plane, false);
                }
                if (kept.Count > 0) ElementTransformUtils.MirrorElements(_doc, kept, plane, false);
                _report.OthersTurned += moved.Count + kept.Count;
                _report.Debug.Add($"развёрнутый вид | {view.Name} | прочее {moved.Count + kept.Count}: со сдвигом начала вида назад ({Len(back):0.#} мм листа) " +
                                  $"{moved.Count}, без него {kept.Count}, всё — отражение поперёк высоты; по габаритам на месте {fit}");
                return;
            }
            var ids = new List<ElementId>();
            var now = new List<XYZ>();
            var want = new List<XYZ>();
            foreach (var s in state.Others)
            {
                var e = _doc.GetElement(s.Id);
                var box = e == null ? null : Snapshot.BoxOf(e, view);
                var was = s.Box != null ? (s.Box[0] + s.Box[1]) / 2 : s.Center;
                if (box == null || was == null) continue;
                var c = (box[0] + box[1]) / 2;
                var w = _sheet ? Keep(view, state, was) : Map(was);
                if (Len(w - c) < 1) continue;
                ids.Add(s.Id);
                now.Add(c);
                want.Add(w);
            }
            var head = $"развёрнутый вид | {view.Name} | ";
            if (ids.Count == 0)
            {
                _report.Debug.Add(head + "прочее на месте");
                return;
            }
            var axis = Line.CreateBound(_turn.Center, _turn.Center + XYZ.BasisZ);
            var turn = Transform.CreateRotationAtPoint(XYZ.BasisZ, Math.PI, _turn.Center);
            var ways = new List<Tuple<string, Transform, Action>>();
            void Mirror(XYZ normal, XYZ origin, string name)
            {
                var plane = Plane.CreateByNormalAndOrigin(normal, origin);
                ways.Add(Tuple.Create(name, Transform.CreateReflection(plane), (Action)(() => ElementTransformUtils.MirrorElements(_doc, ids, plane, false))));
            }
            var anchor = state.Anchor != null ? Map(state.Anchor) : _turn.Center;
            Mirror(r, _turn.Center, "отражение поперёк ширины");
            Mirror(u, anchor, "отражение поперёк высоты");
            ways.Add(Tuple.Create("поворот на 180°", turn, (Action)(() => ElementTransformUtils.RotateElements(_doc, ids, axis, Math.PI))));
            ways.Add(Tuple.Create("как есть", Transform.Identity, (Action)(() => { })));
            Tuple<string, Transform, Action> best = null;
            XYZ bestShift = null;
            var bestScore = -1;
            var tried = new List<string>();
            foreach (var way in ways)
            {
                var dr = new List<double>();
                var du = new List<double>();
                for (var i = 0; i < ids.Count; i++)
                {
                    var d = want[i] - way.Item2.OfPoint(now[i]);
                    dr.Add(d.DotProduct(r));
                    du.Add(d.DotProduct(u));
                }
                double Median(List<double> v) => v.OrderBy(x => x).ElementAt(v.Count / 2);
                var shift = r * Median(dr) + u * Median(du);
                var score = 0;
                for (var i = 0; i < ids.Count; i++)
                    if (Len(want[i] - way.Item2.OfPoint(now[i]) - shift) <= 2) score++;
                tried.Add($"{way.Item1} — {score} из {ids.Count}, сдвиг {Len(shift):0.#} мм");
                if (score > bestScore)
                {
                    best = way;
                    bestShift = shift;
                    bestScore = score;
                }
            }
            if (bestScore * 2 < ids.Count)
            {
                _report.Debug.Add(head + $"не на месте {ids.Count}; способ не найден ({string.Join("; ", tried)}) — не трогаю");
                return;
            }
            best.Item3();
            if (Len(bestShift) > 0.05) ElementTransformUtils.MoveElements(_doc, ids, bestShift);
            _report.OthersTurned += ids.Count;
            _report.Debug.Add(head + $"не на месте {ids.Count} — {best.Item1}" + (Len(bestShift) > 0.05 ? $" и сдвиг {Len(bestShift):0.#} мм листа" : "") +
                              $", встало {bestScore} ({string.Join("; ", tried)})");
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
            // каждый вид и каждый разрез — своей операцией: ошибка Revit при сохранении (QuietWarnings → откат) откатывала все
            // марки и линии разрезов прогона, и молча (03.12.2026, мостом: листы 16 и 17 вместе — марка разреза на листе 16
            // оставалась на месте, по одному листу 16 — вставала)
            bool Step(string what, Action act, bool retry = false)
            {
                var errors = new List<string>();
                try
                {
                    using (var t = new Transaction(_doc, "RAS: " + what))
                    {
                        var options = t.GetFailureHandlingOptions();
                        options.SetFailuresPreprocessor(new QuietWarnings(errors));
                        options.SetClearAfterRollback(true);
                        t.SetFailureHandlingOptions(options);
                        t.Start();
                        act();
                        if (t.Commit() == TransactionStatus.Committed && errors.Count == 0) return true;
                    }
                }
                catch (Autodesk.Revit.Exceptions.ApplicationException ex)
                {
                    errors.Add(ex.Message.Split('\n')[0]);
                }
                // будет вторая попытка по частям — в итог не писать
                if (!retry) _report.Notes.Add($"{what} — не поправлено: Revit не принял ({string.Join("; ", errors.Take(3))})");
                _report.Debug.Add($"разрез | {what} | Revit не принял{(retry ? " — по одной" : "")}: {string.Join("; ", errors)}");
                return false;
            }
            MarkWants(snapshot, all);
            foreach (var state in snapshot.Views)
            {
                if (state.Model == null || state.Anchor == null) continue;
                // марки разрезов на разрезах и фасадах (25.11.2026, лист 14 Фм-1: марка 1-1 на разрезе стены после отражения уехала
                // вправо на таблицу)
                if (_doc.GetElement(state.Id) is View other && !(other is ViewPlan))
                {
                    // не принял Revit весь вид — марки по одной: отвергнутая не откатывает соседние (лист 17: возврат узлов
                    // разреза 1-1 — «не удалось сохранить элементы присоединёнными»)
                    if (Step($"марки разрезов на «{other.Name}»", () => MarksOn(other, state, all), true)) continue;
                    var names = new FilteredElementCollector(_doc, other.Id).OfCategory(BuiltInCategory.OST_Viewers)
                        .WhereElementIsNotElementType().Select(v => v.get_Parameter(BuiltInParameter.VIEW_NAME)?.AsString() ?? v.Name)
                        .Where(n => n != null && all.ContainsKey(n)).Distinct().ToList();
                    foreach (var n in names)
                        Step($"марка разреза «{n}» на «{other.Name}»", () => MarksOn(other, state, all, s => s.Name == n));
                    continue;
                }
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
                Step($"разрез «{name}» на планах", () =>
                {
                    // значок, отражённый при развороте (TurnInfo.Mirrored), уже не зеркальный — второе отражение поменяло бы концы
                    // линии местами (лист 23)
                    if (_turned.TryGetValue(section.Id, out var turnedInfo) && turnedInfo.Mirrored)
                    {
                        // значок не трогать, а конец, вышедший за чертёж на новую сторону, — к краю оформления, как у прочих
                        // (02.12.2026, лист 5: разрез 2-2 выступал вниз за кружки осей, после отражения — вверх, на заголовок листа)
                        _report.Debug.Add($"разрез | {name} | значок отражён при развороте — не трогаю, концы — по оформлению");
                        MarkAlong(plans, viewer, section, all);
                        One(plans[0].Key, viewer.Id, "линия разреза «" + name + "»", () => Section(plans, section, snapshot.SectionEnds[section.Id]));
                        return;
                    }
                    One(plans[0].Key, viewer.Id, "значок разреза «" + name + "»", () => Unmirror(plans[0].Key, viewer, section));
                    MarkAlong(plans, viewer, section, all);
                    // развёрнутый обратно разрез смотрит на тот же кусок модели, длина линии — прежняя (TurnViews)
                    if (_turned.ContainsKey(section.Id))
                    {
                        _report.Debug.Add($"разрез | {name} | развёрнут обратно — длина линии не подгоняется");
                        return;
                    }
                    One(plans[0].Key, viewer.Id, "линия разреза «" + name + "»", () => Section(plans, section, snapshot.SectionEnds[section.Id]));
                });
            }
        }

        /// <summary>
        /// Значок разреза на плане — вдоль линии на отражённое место «до» (место «до» — из запомненного планом). После Unmirror:
        /// он отражает значок через середину рамки, и значок, нарисованный со сдвигом от рамки, перескакивал на другую сторону
        /// (02.12.2026, лист 13: разрез «11» — на 7,2 м вдоль линии, к таблице; рамка — на месте).
        /// </summary>
        private void MarkAlong(List<KeyValuePair<ViewPlan, ViewState>> plans, Element viewer, ViewSection section, Dictionary<string, ViewSection> all)
        {
            // значок один на все планы, где виден, — по первому, как Unmirror (лист 6 и 7: разрез 2-2 — 4 мм по одному плану и
            // 24,3 мм по другому, второй сдвиг уводил значок за рамку листа)
            var pair = plans.FirstOrDefault(x => x.Value.Marks.Any(m => m.Id == viewer.Id));
            if (pair.Key == null) return;
            One(pair.Key, viewer.Id, "значок разреза «" + section.Name + "» на плане", () => MarksOn(pair.Key, pair.Value, all, s => s.Id == section.Id));
            // у каждого плана своё положение значка (своя длина), Revit при отражении сдвигает их по-разному, а двигается значок
            // сразу на всех: другой план, где значок после сдвига не на месте (3 мм листа и больше), — специалисту (03.12.2026,
            // лист 43: разрез 1-1 −5.700 — по «01 Этаж» на 29,3 мм, на «+4.100 +7.100» значок ушёл на размеры «100 / 200»;
            // не двигать — на «01 Этаж» он на рамке листа, на листах 6 и 7 хуже обоим планам)
            var offs = new List<string>();
            foreach (var p in plans.Where(x => !x.Key.Id.Equals(pair.Key.Id) && x.Value.Marks.Any(m => m.Id == viewer.Id)))
            {
                var a = PlanMarkAlong(p.Key, p.Value, viewer, section);
                if (a == null) continue;
                offs.Add($"«{p.Key.Name}» {a.Value:0.#}");
                if (Math.Abs(a.Value) >= 3)
                    _report.Add(p.Key, viewer.Id, "марка разреза «" + section.Name + "»",
                                $"вдоль линии в {a.Value:0.#} мм листа от места до отражения: на других планах этот значок Revit сдвинул иначе, " +
                                "а двигается он сразу на всех — проверьте");
            }
            if (offs.Count > 0)
                _report.Debug.Add($"разрез | {section.Name} | значок по плану «{pair.Key.Name}»; на других планах от места «до» после сдвига: {string.Join(", ", offs)} мм листа");
        }

        /// <summary>
        /// Насколько значок разреза на плане вдоль своей линии от отражённого места «до» (мм листа), как в MarksOn; места «до» нет —
        /// null.
        /// </summary>
        private double? PlanMarkAlong(ViewPlan plan, ViewState state, Element viewer, ViewSection section)
        {
            var was = state.Marks.FirstOrDefault(m => m.Id == viewer.Id);
            var bb = viewer.get_BoundingBox(plan);
            if (was?.Box == null || bb == null) return null;
            var line = section.ViewDirection.CrossProduct(plan.ViewDirection);
            if (line.GetLength() < 0.5) return null;
            line = line.Normalize();
            var mm = 304.8 / Math.Max(1, plan.Scale);
            var expected = AcrossDrawing(plan, state, was.Box, line, Map((was.Box[0] + was.Box[1]) / 2), "", mm, false);
            return (bb.Transform.OfPoint((bb.Min + bb.Max) / 2) - expected).DotProduct(line) * mm;
        }

        /// <summary>
        /// Марки разрезов на разрезе или фасаде — где нарисована марка и где рамка её разреза, вдоль «вправо» и «вверх» вида,
        /// мм листа (25.11.2026, лист 14 Фм-1: марка 1-1 на разрезе стены уехала вправо — понять, отчего, до правки).
        /// </summary>
        private void MarksOn(View view, ViewState state, Dictionary<string, ViewSection> all, Func<ViewSection, bool> only = null)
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
                    if (only != null && !only(section)) continue;
                    var c = section.CropBox;
                    _report.Debug.Add(head + $"тип вида {section.ViewType}, взгляд {P(section.ViewDirection)}, вправо {P(section.RightDirection)}, " +
                                      $"обрезка {section.CropBoxActive}; марка {mark}; рамка разреза {Range(Corners(c.Transform, c.Min, c.Max))} мм листа " +
                                      $"(вид: вправо {P(r)}, вверх {P(u)})");
                    // марка — на прежнем месте, отражённом вместе с моделью (как картинка): «Отразить проект» отражает рамку
                    // разреза, а марку — не всегда (лист 14 Фм-1: осталась на прежнем месте модели, 210 мм на таблицу). Не
                    // «серединой над рамкой»: линию марки вытягивают в одну сторону (лист 17 СЖм-4 — сдвиг на 32 мм, отметка
                    // ушла на стрелку)
                    var was = state.Marks.FirstOrDefault(m => m.Id == viewer.Id);
                    if (was?.Box == null)
                    {
                        // файл прежней сборки — места марки нет: не трогать, в итог, если далеко от рамки
                        var cb0 = section.CropBox;
                        var k0 = Corners(cb0.Transform, cb0.Min, cb0.Max).ToList();
                        var m0 = b == null ? null : Corners(b.Transform, b.Min, b.Max).ToList();
                        var far = m0 == null ? 0 : ((m0.Min(p => p.DotProduct(r)) + m0.Max(p => p.DotProduct(r))) / 2 -
                                                    (k0.Min(p => p.DotProduct(r)) + k0.Max(p => p.DotProduct(r))) / 2) * mm;
                        _report.Debug.Add(head + $"места до отражения нет (запомнено прежней сборкой) — не тронута; от рамки {far:0.#} мм листа");
                        if (Math.Abs(far) >= 15)
                            _report.Add(view, viewer.Id, "марка разреза «" + section.Name + "»",
                                        $"от середины своего разреза {far:0.#} мм листа — проверьте (места до отражения нет: запомните отражение заново)");
                        continue;
                    }
                    var expected = Map((was.Box[0] + was.Box[1]) / 2);
                    double Off()
                    {
                        var bb = viewer.get_BoundingBox(view);
                        if (bb == null) return 0;
                        return (bb.Transform.OfPoint((bb.Min + bb.Max) / 2) - expected).DotProduct(r) * mm;
                    }
                    // марка двигается только вдоль своей линии (линия разреза — «вправо» разреза): поперёк — это сам разрез
                    // (01.12.2026, мостом: лист 23 — Revit при отражении сдвигает концы линии вдоль неё на 2,8 м модели, значки а–д
                    // на плане уходили на стену; лист 29 — марка 1-1 вдоль линии на 78,7 мм; поперёк двигать нельзя — разрез меняется)
                    // линия разреза на виде — пересечение плоскости разреза с плоскостью вида: взгляд разреза × взгляд вида. Не «вправо»
                    // разреза: у горизонтального сечения на виде вдоль его «вправо» оно смотрит поперёк вида, и марку пропускали
                    // (03.12.2026, лист 25: сечение 1-1 на «Фрагменте 12» — на 120 мм вдоль линии от места «до»; так пропускались 5 марок на листах 14–41)
                    var line = section.ViewDirection.CrossProduct(view.ViewDirection);
                    if (section.Id.Equals(view.Id) || line.GetLength() < 0.5)
                    {
                        _report.Debug.Add(head + "разрез смотрит так же, как вид, — не трогаю");
                        continue;
                    }
                    line = Canon(line.Normalize());
                    expected = AcrossDrawing(view, state, was.Box, line, expected, head, mm);
                    double Along()
                    {
                        var bb = viewer.get_BoundingBox(view);
                        if (bb == null) return 0;
                        return (bb.Transform.OfPoint((bb.Min + bb.Max) / 2) - expected).DotProduct(line) * mm;
                    }
                    var along = Along();
                    // значок виден на нескольких разрезах и фасадах (виды стены: опалубка, вертикальное и горизонтальное армирование):
                    // у каждого своё положение, Revit при отражении сдвигает их по-разному, а двигается значок сразу на всех — каждый
                    // вид поправлял его под себя, и последний уводил его с других (07.12.2026, лист 61: «л», «м» — за рамку листа,
                    // сдвиги −23,7, +32,3, −32,3 мм). Один сдвиг на все — на середину между крайними; где после него дальше 3 мм —
                    // «проверьте»
                    var markKey = MarkKey(viewer.Id, line);
                    var wantsHere = _markWants.TryGetValue(markKey, out var feet) && feet.Count > 1 ? feet.Select(w => w * mm).ToList() : null;
                    if (!(view is ViewPlan) && wantsHere != null)
                    {
                        var wants = wantsHere;
                        var list = string.Join(", ", wants.Select(w => w.ToString("0.#")));
                        // один сдвиг на все виды — тот, при котором больше всего видов встаёт на место (до 5 мм листа); поровну —
                        // меньший наибольший промах. Не середина между крайними: один вид часто выпадает (конец линии значка у каждого
                        // вида свой), и середина портила все (08.12.2026: листы 72–73, а-а — 345 мм против 804 и 806; лист 158,
                        // СЖм-16 3-3 — −58, 16, −21, −15, −18 мм: середина −21 мм ставила на место один вид из пяти, этот выбор — три).
                        // Ни два вида не сходятся, а разброс больше 100 мм — замер ненадёжен, не двигать
                        var candidates = wants.Concat(new[] { (wants.Max() + wants.Min()) / 2 }).ToList();
                        var mid = candidates.OrderByDescending(c => wants.Count(w => Math.Abs(w - c) <= 5))
                                            .ThenBy(c => wants.Max(w => Math.Abs(w - c))).First();
                        var apart = wants.Count(w => Math.Abs(w - mid) <= 5) < 2 && wants.Max() - wants.Min() > 100;
                        // все виды далеко (больше 20 мм) — значок ушёл со всех: меньший сдвиг, остальные — «проверьте» (08.12.2026,
                        // листы 197–198, а-а и б-б СЖм-21: Revit сбросил свою длину линии значка на каждом фасаде и опустил её на
                        // 14 м — −141 и −420 мм листа; не трогать — значок под фасадом у рамки листа)
                        var least = wants.OrderBy(Math.Abs).First();
                        // только если ушёл в одну сторону на всех видах: в разные (−61 и +59 мм) — значок нарисован зеркально, а не
                        // сдвинут; сдвиг ставил его на 120 мм от места на другом виде, вид раздувался и уезжал на таблицу (08.12.2026,
                        // лист 25, «СЖм-24_Выпуски сечения» на виде «СЖм-12. Выпуски» — на 148 мм)
                        var oneWay = wants.All(w => w < 0) || wants.All(w => w > 0);
                        if (apart && oneWay && Math.Abs(least) > 20 && !Restorer.Off("marks-least"))
                        {
                            mid = least;
                            if (!_markDone.Contains(markKey))
                                _report.Add(view, viewer.Id, "марка разреза «" + section.Name + "»",
                                            "на разных видах Revit сдвинул этот значок по-разному — возвращён на место на одном, на остальных проверьте");
                        }
                        else if (apart)
                        {
                            _report.Debug.Add(head + $"значок на {wants.Count} видах, от мест до отражения: {list} мм листа — расходятся больше 100 мм, не трогаю");
                            if (!_markDone.Contains(markKey))
                                _report.Add(view, viewer.Id, "марка разреза «" + section.Name + "»",
                                            "на разных видах Revit сдвинул этот значок по-разному, а двигается он сразу на всех — проверьте");
                            _markDone.Add(markKey);
                            continue;
                        }
                        if (_markDone.Contains(markKey))
                        {
                            _report.Debug.Add(head + $"значок уже сдвинут по всем видам, где он есть; здесь от места до отражения {along:0.#} мм листа");
                            if (Math.Abs(along) >= 3)
                                _report.Add(view, viewer.Id, "марка разреза «" + section.Name + "»",
                                            $"вдоль линии в {along:0.#} мм листа от места до отражения: на других видах этот значок Revit сдвинул иначе, " +
                                            "а двигается он сразу на всех — проверьте");
                            continue;
                        }
                        _markDone.Add(markKey);
                        _report.Debug.Add(head + $"значок на {wants.Count} видах, от мест до отражения: {list} мм листа — один сдвиг на все, {-mid:0.#} мм");
                        if (Math.Abs(mid) < 1) continue;
                        KeepMark(view, state, viewer, section, head, mid * line.DotProduct(r), Along, mid * line.DotProduct(u));
                        continue;
                    }
                    if (Math.Abs(along) < 3)
                    {
                        _report.Debug.Add(head + $"на отражённом прежнем месте вдоль линии (разница {along:0.#} мм листа, поперёк {Off():0.#}) — не тронута");
                        continue;
                    }
                    KeepMark(view, state, viewer, section, head, along * line.DotProduct(r), Along, along * line.DotProduct(u));
                }
            }
            catch (Autodesk.Revit.Exceptions.ApplicationException ex)
            {
                _report.Debug.Add($"марка на разрезе | {view.Name} | не разобрана — {ex.Message.Split('\n')[0]}");
            }
        }

        /// <summary>
        /// Линия разреза через весь чертёж (до отражения оба конца значка снаружи чертежа вдоль линии), а отражение
        /// переворачивает её: значок — как на листе, концы на тех же сторонах и на том же расстоянии от края чертежа, что до
        /// отражения. Отражённое место меняет эти расстояния местами: у несимметричной линии один конец уходил за край вида, другой
        /// — на размеры (03.12.2026, мостом: лист 42, разрез 2-2 — подпись «2» на нижних цепочках, верхней нет). Линия, конец
        /// которой в чертеже (режет свою стену), и линия вдоль оси отражения — на отражённом месте, как было.
        /// </summary>
        private XYZ AcrossDrawing(View view, ViewState state, XYZ[] box, XYZ line, XYZ expected, string head, double mm, bool log = true)
        {
            // только на планах: там ряды размеров по осям и кружки осей остаются на своих сторонах листа; на разрезах и фасадах
            // отражённое место верное (03.12.2026, прогон 14–41: марки 1-1 на разрезах листов 14–28, 41 съезжали на отметки)
            if (!(view is ViewPlan)) return expected;
            if (state.Model == null || state.Right == null || state.Up == null || box == null) return expected;
            // отражение переворачивает линию: образ её направления — против неё
            var o = MapModel(XYZ.Zero);
            var l = MapModel(line);
            if (o == null || l == null || (l - o).DotProduct(line) > -0.9) return expected;
            // чертёж (габарит модели на виде до отражения) и значок «до» — отражённые, вдоль линии
            var drawing = new List<double>();
            foreach (var x in new[] { state.Model[0], state.Model[1] })
                foreach (var y in new[] { state.Model[2], state.Model[3] })
                {
                    var c = MapModel(state.Right * x + state.Up * y);
                    if (c != null) drawing.Add(c.DotProduct(line));
                }
            var mark = new List<double>();
            for (var k = 0; k < 8; k++)
            {
                var c = MapModel(new XYZ((k & 1) == 0 ? box[0].X : box[1].X, (k & 2) == 0 ? box[0].Y : box[1].Y, (k & 4) == 0 ? box[0].Z : box[1].Z));
                if (c != null) mark.Add(c.DotProduct(line));
            }
            if (drawing.Count < 4 || mark.Count < 8) return expected;
            double d0 = drawing.Min(), d1 = drawing.Max(), a = mark.Min(), b = mark.Max();
            var mmFt = 1 / mm;
            if (a > d0 - mmFt || b < d1 + mmFt) return expected;
            // середина значка — зеркально внутри чертежа: d0 + d1 − середина
            var shift = d0 + d1 - (a + b);
            if (log) _report.Debug.Add(head + $"линия через весь чертёж, отражение её перевернуло — как на листе: от отражённого места {shift * mm:0.#} мм листа вдоль линии " +
                              $"(концы снаружи чертежа на {(d0 - a) * mm:0.#} и {(b - d1) * mm:0.#} мм — станут {(b - d1) * mm:0.#} и {(d0 - a) * mm:0.#})");
            return expected + line * shift;
        }

        /// <summary>
        /// Марка разреза на другом разрезе, не над рамкой своего разреза (середины расходятся больше чем на 15 мм листа):
        /// «Отразить проект» отразил рамку разреза, а марку — нет (25.11.2026, лист 14 Фм-1: 1-1 — на 210 мм вправо, на таблицу;
        /// длина её линии — 253 мм, рамки — 191 мм, и до, и после — линия марки с рамкой не связана, перерисовка Revit не
        /// помогала; до отражения середина марки была над серединой рамки, разница 4 мм листа). Марка сдвигается вдоль вида
        /// серединой к середине рамки; Revit сдвинул вместе с ней рамку — рамка возвращается. Проверка: марка встала (до 2 мм
        /// листа), разрез не изменился; нет — откат и строка итога.
        /// </summary>
        private void KeepMark(View view, ViewState state, Element viewer, ViewSection section, string head, double off, Func<double> measure,
                              double offUp = 0)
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
            var move = view.RightDirection * (-off / mm) + view.UpDirection * (-offUp / mm);
            var target = c + move;
            var box = section.CropBox;
            using (var st = new SubTransaction(_doc))
            {
                try
                {
                    st.Start();
                    // значения размеров на самом разрезе — до сдвига марки
                    var dimsBefore = Off("markdims") ? new Dictionary<ElementId, List<double>>() : DimValuesOn(section);
                    var drawn = DrawnOn(section);
                    var texts = DimTexts(section);
                    var pinned = viewer.Pinned;
                    if (pinned) viewer.Pinned = false;
                    // рамка разреза едет вместе с маркой. Ушла рамка с вида — Revit сбрасывает концы линии марки на нём, и после
                    // возврата рамки марка оставалась, где была (03.12.2026, мостом: лист 16, «Фрагмент 3» — сдвиг 55,8 мм: марка
                    // пропадала, габарит же показывал «встала»; шагами по 10 мм или с запасом рамки — как до). Поэтому рамка сначала
                    // с запасом назад на сдвиг (после сдвига покрывает и прежнее место), после — точно прежняя
                    var corners = new[] { box.Transform.OfPoint(box.Min), box.Transform.OfPoint(box.Max) };
                    CropTo(section, new[] { corners[0], corners[1], corners[0] - move, corners[1] - move });
                    _doc.Regenerate();
                    ElementTransformUtils.MoveElement(_doc, viewer.Id, move);
                    _doc.Regenerate();
                    var lost = Center() == null;
                    CropTo(section, corners);
                    _doc.Regenerate();
                    if (pinned && _doc.GetElement(viewer.Id) is Element again) again.Pinned = true;
                    var now = Center();
                    var miss = now == null ? double.MaxValue : (now - target).DotProduct(view.RightDirection) * mm;
                    var missUp = now == null ? double.MaxValue : (now - target).DotProduct(view.UpDirection) * mm;
                    // разрез тот же — рамка теми же углами в модели. Не концы по средней линии рамки: марку горизонтального
                    // сечения, линия которого на виде — «вверх» сечения, двигают поперёк этой средней линии, и концы на ней
                    // уходят при той же рамке (03.12.2026, лист 25: «разрез меняется» при рамке на месте)
                    var now2 = section.CropBox;
                    var same = now2.Transform.OfPoint(now2.Min).IsAlmostEqualTo(corners[0], 0.01) &&
                               now2.Transform.OfPoint(now2.Max).IsAlmostEqualTo(corners[1], 0.01);
                    // вместе с разрезом Revit уносит узлы на нём (линии обрыва), и размеры по ним меняются (02.12.2026, лист 16:
                    // «1950 / 150 / 150» → «300 / 3328 / 2100»; вернуть узлы назад нельзя — на листах 14, 15, 21, 32 сдвиг
                    // марки как раз ставит их на место) — тогда марку не двигать
                    var dimsSame = Off("markdims") || SameDimValues(dimsBefore, DimValuesOn(section));
                    // размеры сломались — их держат узлы на разрезе, уехавшие с ним (линии обрыва): узлы назад; встали размеры
                    // как были — марка на месте, надписи размеров — назад (02.12.2026, разработчик: лист 16 «Фрагмент 3» —
                    // марку возвращать; только здесь: на листах 14, 15, 21, 32 сдвиг марки размеры не меняет и узлы не трогаются)
                    var drawnBack = 0;
                    if (!dimsSame)
                    {
                        drawnBack = DrawnBack(drawn, section);
                        if (drawnBack > 0 && SameDimValues(dimsBefore, DimValuesOn(section)))
                        {
                            dimsSame = true;
                            DimTextsBack(texts);
                        }
                    }
                    var dx = move.DotProduct(view.RightDirection) * mm;
                    var dy = move.DotProduct(view.UpDirection) * mm;
                    if (!lost && same && dimsSame && Math.Abs(miss) < 2 && Math.Abs(missUp) < 2)
                    {
                        st.Commit();
                        _report.SectionMarks++;
                        _report.Debug.Add(head + $"марка от отражённого прежнего места в {off:0.#} мм листа — сдвиг ({dx:0.#}; {dy:0.#}) мм листа" +
                                          ", рамка разреза — на прежнем месте" +
                                          (drawnBack > 0 ? $"; узлов разреза, уехавших с ним, возвращено {drawnBack}" : "") +
                                          $"; теперь {measure():0.#} мм");
                        return;
                    }
                    st.RollBack();
                    var why = lost ? "марка пропадает с вида" : !same ? "разрез меняется" : !dimsSame ? "меняются размеры на разрезе" : $"встала мимо на ({miss:0.#}; {missUp:0.#}) мм";
                    _report.Add(view, viewer.Id, "марка разреза «" + section.Name + "»", $"не на отражённом прежнем месте ({off:0.#} мм листа) — не поправлена: {why}");
                    _report.Debug.Add(head + $"на отражённое прежнее место (сдвиг ({dx:0.#}; {dy:0.#}) мм) не вышло — {why}");
                }
                catch (Autodesk.Revit.Exceptions.ApplicationException ex)
                {
                    if (st.HasStarted() && !st.HasEnded()) st.RollBack();
                    _report.Add(view, viewer.Id, "марка разреза «" + section.Name + "»", $"не на отражённом прежнем месте ({off:0.#} мм листа) — не поправлена: {ex.Message.Split('\n')[0]}");
                }
            }
        }

        /// <summary>
        /// Рамка разреза — по точкам модели (охватывает их) вдоль «вправо» и «вверх» разреза, в его текущих координатах; глубина
        /// — как есть.
        /// </summary>
        private static void CropTo(ViewSection section, IEnumerable<XYZ> points)
        {
            var box = section.CropBox;
            var inv = box.Transform.Inverse;
            var local = points.Select(p => inv.OfPoint(p)).ToList();
            box.Min = new XYZ(local.Min(p => p.X), local.Min(p => p.Y), box.Min.Z);
            box.Max = new XYZ(local.Max(p => p.X), local.Max(p => p.Y), box.Max.Z);
            section.CropBox = box;
        }

        /// <summary>
        /// Элементы, нарисованные на виде (свой вид), кроме размеров, отметок, марок (держатся за модель), значков других видов
        /// (держат их рамки) и осей, — с их местом.
        /// </summary>
        private List<Tuple<Element, XYZ>> DrawnOn(View view)
        {
            var result = new List<Tuple<Element, XYZ>>();
            foreach (var e in new FilteredElementCollector(_doc, view.Id).WhereElementIsNotElementType())
            {
                if (!e.OwnerViewId.Equals(view.Id) || e is Dimension || e is IndependentTag || e is SpatialElementTag || e is DatumPlane) continue;
                var cat = e.Category?.Id;
                if (cat == null || e is ElevationMarker || cat.Equals(new ElementId(BuiltInCategory.OST_Viewers)) ||
                    cat.Equals(new ElementId(BuiltInCategory.OST_Sections)) || cat.Equals(new ElementId(BuiltInCategory.OST_Elev)) ||
                    cat.Equals(new ElementId(BuiltInCategory.OST_Callouts))) continue;
                var p = DrawnAt(e, view);
                if (p != null) result.Add(Tuple.Create(e, p));
            }
            return result;
        }

        private static XYZ DrawnAt(Element e, View view)
        {
            try
            {
                if (e is TextNote t) return t.Coord;
                // круг — кривая без концов: его центр (лист 17: круг, соединённый с линией обрыва, не возвращался с ней)
                if (e.Location is LocationCurve lc) return lc.Curve.IsBound ? lc.Curve.GetEndPoint(0) : (lc.Curve as Arc)?.Center;
                if (e.Location is LocationPoint lp) return lp.Point;
                var b = e.get_BoundingBox(view);
                return b == null ? null : (b.Min + b.Max) / 2;
            }
            catch (Autodesk.Revit.Exceptions.ApplicationException) { return null; }
        }

        /// <summary>
        /// Уехавшие (больше 0,5 мм модели) — назад на свой сдвиг; сколько вернулось. С одинаковым сдвигом — одним движением:
        /// по одному рвались соединённые концами линии детализации, и Revit не принимал весь вид (03.12.2026, лист 17, разрез 1-1:
        /// «не удалось сохранить элементы присоединёнными» — дуга и линия обрыва).
        /// </summary>
        private int DrawnBack(List<Tuple<Element, XYZ>> drawn, View view)
        {
            var groups = new List<KeyValuePair<XYZ, List<Element>>>();
            foreach (var x in drawn)
            {
                if (!x.Item1.IsValidObject) continue;
                var now = DrawnAt(x.Item1, view);
                if (now == null) continue;
                var shift = x.Item2 - now;
                if (shift.GetLength() * 304.8 <= 0.5) continue;
                var g = groups.FirstOrDefault(k => k.Key.IsAlmostEqualTo(shift, 0.5 / 304.8));
                if (g.Key == null) groups.Add(g = new KeyValuePair<XYZ, List<Element>>(shift, new List<Element>()));
                g.Value.Add(x.Item1);
            }
            var back = 0;
            foreach (var g in groups)
            {
                var pinned = g.Value.Where(e => e.Pinned).ToList();
                try
                {
                    foreach (var e in pinned) e.Pinned = false;
                    ElementTransformUtils.MoveElements(_doc, g.Value.Select(e => e.Id).ToList(), g.Key);
                    back += g.Value.Count;
                }
                catch (Autodesk.Revit.Exceptions.ApplicationException) { }
                finally
                {
                    foreach (var e in pinned)
                        if (e.IsValidObject) e.Pinned = true;
                }
            }
            if (back > 0) _doc.Regenerate();
            return back;
        }

        /// <summary>Надписи размеров вида (у цепочки — каждого сегмента): размер, номер сегмента (−1 — сам размер), место.</summary>
        private List<Tuple<ElementId, int, XYZ>> DimTexts(View view)
        {
            var result = new List<Tuple<ElementId, int, XYZ>>();
            foreach (var d in new FilteredElementCollector(_doc, view.Id).OfClass(typeof(Dimension)).Cast<Dimension>())
            {
                if (!d.OwnerViewId.Equals(view.Id)) continue;
                if (d.NumberOfSegments == 0)
                {
                    var p = Try(() => d.TextPosition);
                    if (p != null) result.Add(Tuple.Create(d.Id, -1, p));
                    continue;
                }
                var i = 0;
                foreach (DimensionSegment g in d.Segments)
                {
                    var p = Try(() => g.TextPosition);
                    if (p != null) result.Add(Tuple.Create(d.Id, i, p));
                    i++;
                }
            }
            return result;
        }

        /// <summary>Надписи, которые сдвинулись (больше 0,1 мм модели), — на запомненное место.</summary>
        private void DimTextsBack(List<Tuple<ElementId, int, XYZ>> texts)
        {
            foreach (var x in texts)
            {
                if (!(_doc.GetElement(x.Item1) is Dimension d)) continue;
                try
                {
                    if (x.Item2 < 0)
                    {
                        if (d.NumberOfSegments == 0 && d.TextPosition.DistanceTo(x.Item3) * 304.8 > 0.1) d.TextPosition = x.Item3;
                        continue;
                    }
                    if (x.Item2 >= d.NumberOfSegments) continue;
                    var g = d.Segments.get_Item(x.Item2);
                    if (g.TextPosition.DistanceTo(x.Item3) * 304.8 > 0.1) g.TextPosition = x.Item3;
                }
                catch (Autodesk.Revit.Exceptions.ApplicationException) { }
            }
            _doc.Regenerate();
        }

        /// <summary>Значения сегментов размеров вида (свой вид): размер → значения.</summary>
        private Dictionary<ElementId, List<double>> DimValuesOn(View view)
        {
            var result = new Dictionary<ElementId, List<double>>();
            foreach (var d in new FilteredElementCollector(_doc, view.Id).OfClass(typeof(Dimension)).Cast<Dimension>())
            {
                if (!d.OwnerViewId.Equals(view.Id)) continue;
                var values = new List<double>();
                if (d.NumberOfSegments == 0) values.Add(d.Value ?? 0);
                else
                    foreach (DimensionSegment g in d.Segments) values.Add(g.Value ?? 0);
                result[d.Id] = values;
            }
            return result;
        }

        /// <summary>Те же размеры с теми же значениями (до 0,5 мм).</summary>
        private static bool SameDimValues(Dictionary<ElementId, List<double>> a, Dictionary<ElementId, List<double>> b)
        {
            foreach (var kv in a)
            {
                if (!b.TryGetValue(kv.Key, out var now) || now.Count != kv.Value.Count) return false;
                for (var i = 0; i < now.Count; i++)
                    if (Math.Abs(now[i] - kv.Value[i]) * 304.8 > 0.5) return false;
            }
            return true;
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
            // Revit при отражении сдвигает линию разреза вдоль неё самой (длина та же): лист 13 — линия «11» уехала вправо к
            // таблице, а левый конец, бывший за краем листа, встал на план (02.12.2026; лист 23 — на 2,8 м). Рамка — на
            // отражённое место «до» вдоль линии, потом — концы по оформлению
            AlongBack(plans[0].Key, section, before);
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
        /// Линия разреза сдвинута вдоль себя относительно отражённой «до» (оба конца — на одно и то же, больше 1 мм листа) —
        /// рамка разреза обратно на этот сдвиг; длина и сам разрез (поперёк линии) не меняются.
        /// </summary>
        private void AlongBack(ViewPlan plan, ViewSection section, XYZ[] before)
        {
            if (before == null || before.Length < 2 || before[0] == null || before[1] == null) return;
            var ends = Snapshot.SectionEndsOf(section);
            var m0 = Map(before[0]);
            var m1 = Map(before[1]);
            if (ends[0].DistanceTo(m0) + ends[1].DistanceTo(m1) > ends[0].DistanceTo(m1) + ends[1].DistanceTo(m0))
            {
                var x = m0;
                m0 = m1;
                m1 = x;
            }
            var dir = ends[1] - ends[0];
            dir = new XYZ(dir.X, dir.Y, 0);
            if (dir.GetLength() < Eps) return;
            dir = dir.Normalize();
            var s0 = (m0 - ends[0]).DotProduct(dir);
            var s1 = (m1 - ends[1]).DotProduct(dir);
            var mmFt = Math.Max(1, plan.Scale) / 304.8;
            var across = Math.Max(Math.Abs((m0 - ends[0]).DotProduct(new XYZ(-dir.Y, dir.X, 0))), Math.Abs((m1 - ends[1]).DotProduct(new XYZ(-dir.Y, dir.X, 0))));
            _report.Debug.Add($"разрез | {section.Name} | вдоль линии от отражённого «до»: конец 0 {s0 / mmFt:0.#}, конец 1 {s1 / mmFt:0.#}, поперёк до {across / mmFt:0.#} мм листа");
            // концы сдвинуты по-разному (другая длина) — не этот случай
            if (Math.Abs(s0 - s1) > 1 * mmFt) return;
            var shift = (s0 + s1) / 2;
            if (Math.Abs(shift) < 1 * mmFt) return;
            var box = section.CropBox;
            var local = box.Transform.Inverse.OfVector(dir * shift);
            box.Min = new XYZ(box.Min.X + local.X, box.Min.Y, box.Min.Z);
            box.Max = new XYZ(box.Max.X + local.X, box.Max.Y, box.Max.Z);
            section.CropBox = box;
            _doc.Regenerate();
            var now = Snapshot.SectionEndsOf(section);
            _report.Sections++;
            _report.Debug.Add($"разрез | {section.Name} | линия сдвинута вдоль себя на {Math.Abs(shift) / mmFt:0.#} мм листа — на отражённое место «до»; " +
                              $"концы теперь в {Math.Min(now[0].DistanceTo(m0) + now[1].DistanceTo(m1), now[0].DistanceTo(m1) + now[1].DistanceTo(m0)) / mmFt:0.#} мм листа от него");
        }

        /// <summary>
        /// Типовая аннотация-«линия» на плане: длинная вдоль своего «вправо» (больше 20 мм листа), длина — параметром-длиной
        /// экземпляра. Конец, вышедший за чертёж на новую сторону (<see cref="Target"/>), — к краю оформления этой стороны:
        /// параметр, которым двигается этот конец, находится пробой (+1 мм листа); двигается другой конец — экземпляр сдвигается,
        /// а длина меняется обратно. Своей вложенной операцией: конец не встал (больше 1 мм листа) — откат.
        /// </summary>
        private void FitAnnotationLine(ViewPlan plan, ViewState state, FamilyInstance fi, OtherState s)
        {
            var head = $"аннотация-линия | {plan.Name} | {RevitCompat.Value(fi.Id)} | ";
            var mmFt = Math.Max(1, plan.Scale) / 304.8;
            var h = fi.HandOrientation;
            h = new XYZ(h.X, h.Y, 0);
            if (h.GetLength() < Eps) return;
            h = h.Normalize();
            XYZ[] Ends()
            {
                var b = fi.get_BoundingBox(plan);
                if (b == null) return null;
                var lo = double.MaxValue;
                var hi = double.MinValue;
                XYZ pl = null, ph = null;
                for (var k = 0; k < 8; k++)
                {
                    var c = new XYZ((k & 1) == 0 ? b.Min.X : b.Max.X, (k & 2) == 0 ? b.Min.Y : b.Max.Y, (k & 4) == 0 ? b.Min.Z : b.Max.Z);
                    var v = c.DotProduct(h);
                    if (v < lo) { lo = v; pl = c; }
                    if (v > hi) { hi = v; ph = c; }
                }
                var mid = (b.Min + b.Max) / 2;
                // концы — на средней линии вдоль h
                return new[] { mid + h * (lo - mid.DotProduct(h)), mid + h * (hi - mid.DotProduct(h)) };
            }
            var ends = Ends();
            if (ends == null || (ends[1] - ends[0]).GetLength() < 20 * mmFt) return;
            var before = new[] { s.Box[0], s.Box[1] };
            // только те, что и до отражения выходили концом за чертёж (условный разрез); целиком в чертеже — не линия разреза
            // (лист 13: обводки фрагментов вытягивались на 36 мм за план)
            // и заметно — больше 5 мм листа (углы обводок выступают за стены на миллиметры)
            double Out(XYZ p)
            {
                var rel = p - state.Anchor;
                double x = rel.DotProduct(state.Right), y = rel.DotProduct(state.Up);
                double x0 = state.Model[0] - state.Anchor.DotProduct(state.Right), x1 = state.Model[1] - state.Anchor.DotProduct(state.Right);
                double y0 = state.Model[2] - state.Anchor.DotProduct(state.Up), y1 = state.Model[3] - state.Anchor.DotProduct(state.Up);
                return Math.Max(Math.Max(x0 - x, x - x1), Math.Max(Math.Max(y0 - y, y - y1), 0));
            }
            if (state.Model == null || state.Anchor == null || state.Right == null || state.Up == null) return;
            if (!before.Any(p => Out(p) > 5 * mmFt)) return;
            for (var i = 0; i < 2; i++)
            {
                var u = (ends[i] - ends[1 - i]).Normalize();
                var target = Target(plan, state, fi.Symbol?.FamilyName ?? "аннотация", before, ends, i, u, true);
                if (target == null) continue;
                var delta = target.Value - ends[i].DotProduct(u);
                if (Math.Abs(delta) < 1 * mmFt) continue;
                // параметр-длина, которым двигается конец i (или другой конец)
                var lengths = fi.Parameters.Cast<Parameter>().Where(p => p.StorageType == StorageType.Double && !p.IsReadOnly &&
                                                                      Try2(() => p.Definition.GetDataType()) == SpecTypeId.Length).ToList();
                Parameter found = null;
                var moveI = 0.0;
                var moveOther = 0.0;
                const double probe = 1 / 304.8;
                foreach (var p in lengths)
                {
                    using (var st = new SubTransaction(_doc))
                    {
                        st.Start();
                        try
                        {
                            p.Set(p.AsDouble() + probe);
                            _doc.Regenerate();
                            var e2 = Ends();
                            if (e2 != null)
                            {
                                var mi = (e2[i] - ends[i]).DotProduct(u);
                                var mo = (e2[1 - i] - ends[1 - i]).DotProduct(u);
                                if (Math.Abs(mi) > 0.5 * probe * plan.Scale || Math.Abs(mo) > 0.5 * probe * plan.Scale)
                                {
                                    found = p;
                                    moveI = mi;
                                    moveOther = mo;
                                }
                            }
                        }
                        catch (Autodesk.Revit.Exceptions.ApplicationException) { }
                        st.RollBack();
                    }
                    if (found != null) break;
                }
                if (found == null)
                {
                    _report.Debug.Add(head + $"конец {i} за чертежом на новой стороне, параметра длины, который его двигает, нет — не тронута");
                    continue;
                }
                using (var st = new SubTransaction(_doc))
                {
                    st.Start();
                    try
                    {
                        var pinned = fi.Pinned;
                        if (pinned) fi.Pinned = false;
                        if (Math.Abs(moveI) > Math.Abs(moveOther))
                            found.Set(found.AsDouble() + probe * delta / moveI);
                        else
                        {
                            // двигается другой конец: экземпляр — на delta, длина — обратно (другой конец на месте)
                            ElementTransformUtils.MoveElement(_doc, fi.Id, u * delta);
                            found.Set(found.AsDouble() - probe * delta / moveOther);
                        }
                        if (pinned) fi.Pinned = true;
                        _doc.Regenerate();
                        var now = Ends();
                        var miss = now == null ? double.MaxValue : Math.Abs(now[i].DotProduct(u) - target.Value) / mmFt;
                        var other = now == null ? double.MaxValue : (now[1 - i] - ends[1 - i]).GetLength() / mmFt;
                        if (miss > 1 || other > 1)
                        {
                            st.RollBack();
                            _report.Debug.Add(head + $"конец {i}: к краю оформления не встал (мимо {miss:0.#} мм, другой конец ушёл на {other:0.#} мм листа) — не тронута");
                            continue;
                        }
                        st.Commit();
                        ends = now;
                        _report.Others++;
                        _report.Debug.Add(head + $"конец {i}: вышел за чертёж на новую сторону — к краю оформления, {(delta < 0 ? "короче" : "длиннее")} на {Math.Abs(delta) / mmFt:0.#} мм листа (параметр «{found.Definition.Name}»)");
                    }
                    catch (Autodesk.Revit.Exceptions.ApplicationException ex)
                    {
                        if (st.HasStarted() && !st.HasEnded()) st.RollBack();
                        _report.Debug.Add(head + $"конец {i}: не вышло — {ex.Message.Split('\n')[0]}");
                    }
                }
            }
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
                    var options = t.GetFailureHandlingOptions();
                    options.SetFailuresPreprocessor(new QuietWarnings(new List<string>()));
                    options.SetClearAfterRollback(true);
                    t.SetFailureHandlingOptions(options);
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
                    // раздвинуть — после заголовков: заголовок идёт вместе с видом
                    _doc.Regenerate();
                    Apart(snapshot);
                    _doc.Regenerate();
                    foreach (var state in snapshot.Views)
                    {
                        if (state.ViewportId == null || state.LabelMin == null || state.BoxMin == null || !(_doc.GetElement(state.Id) is View view)) continue;
                        One(view, state.ViewportId, "заголовок вида", () => LabelClear(view, state));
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
        /// Виды на листе, сблизившиеся после отражения, — раздвинуть до прежнего промежутка (ViewsApart; 07.12.2026, лист 49,
        /// развёртки СЖм-1: поля видов поменялись местами, знаки разрезов левого вида — на номерах уровней правого). Планы не
        /// двигаются (как в Inside). Запомнено прежней сборкой (нет рамок до отражения) — не трогать.
        /// </summary>
        private void Apart(Snapshot snapshot)
        {
            var bySheet = new Dictionary<ElementId, List<(ViewState state, Viewport vp, View view)>>();
            foreach (var state in snapshot.Views)
            {
                if (state.ViewportId == null || state.BoxMin == null || state.BoxMax == null) continue;
                if (!(_doc.GetElement(state.ViewportId) is Viewport vp) || !(_doc.GetElement(state.Id) is View view)) continue;
                if (!bySheet.TryGetValue(vp.SheetId, out var list)) bySheet[vp.SheetId] = list = new List<(ViewState, Viewport, View)>();
                list.Add((state, vp, view));
            }
            foreach (var group in bySheet)
            {
                if (group.Value.Count < 2) continue;
                var sheet = _doc.GetElement(group.Key) as ViewSheet;
                try
                {
                    var views = new List<SheetView>();
                    var ports = new List<Viewport>();
                    foreach (var x in group.Value)
                    {
                        var box = x.vp.GetBoxOutline();
                        if (box == null) continue;
                        views.Add(new SheetView
                        {
                            Key = x.view.Name,
                            Before = SheetMm(x.state.BoxMin, x.state.BoxMax),
                            Now = SheetMm(box.MinimumPoint, box.MaximumPoint),
                            Movable = !(x.view is ViewPlan)
                        });
                        ports.Add(x.vp);
                    }
                    // остальные виды листа (чертёжные, легенды, не запомненные) — неподвижные соседи, как стоят
                    if (sheet != null)
                        foreach (var id in sheet.GetAllViewports())
                        {
                            if (ports.Any(p => p.Id == id) || !(_doc.GetElement(id) is Viewport other)) continue;
                            var box = other.GetBoxOutline();
                            if (box == null) continue;
                            var now = SheetMm(box.MinimumPoint, box.MaximumPoint);
                            views.Add(new SheetView { Key = (_doc.GetElement(other.ViewId) as View)?.Name, Before = now, Now = now, Movable = false });
                            ports.Add(other);
                        }
                    var tb = sheet == null ? null : new FilteredElementCollector(_doc, sheet.Id).OfCategory(BuiltInCategory.OST_TitleBlocks)
                        .WhereElementIsNotElementType().FirstElement()?.get_BoundingBox(sheet);
                    // рамка листа с отступом 5 мм, как в Inside
                    SheetBox? frame = null;
                    if (tb != null)
                    {
                        var f = SheetMm(tb.Min, tb.Max);
                        frame = new SheetBox(f.X0 + 5, f.Y0 + 5, f.X1 - 5, f.Y1 - 5);
                    }
                    var notes = ViewsApart.Spread(views, frame);
                    for (var i = 0; i < views.Count; i++)
                    {
                        if (Math.Abs(views[i].Dx) < 0.05 && Math.Abs(views[i].Dy) < 0.05) continue;
                        ports[i].SetBoxCenter(ports[i].GetBoxCenter() + new XYZ(views[i].Dx / 304.8, views[i].Dy / 304.8, 0));
                        _report.ViewportsApart++;
                    }
                    foreach (var n in notes)
                        _report.Debug.Add($"виды раздвинуты | лист {sheet?.SheetNumber} | {n}");
                }
                catch (Autodesk.Revit.Exceptions.ApplicationException ex)
                {
                    _report.Notes.Add($"Лист {sheet?.SheetNumber}: виды не раздвинуты — {ex.Message}");
                }
            }
        }

        private static SheetBox SheetMm(XYZ min, XYZ max) => new SheetBox(min.X * 304.8, min.Y * 304.8, max.X * 304.8, max.Y * 304.8);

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

        /// <summary>
        /// Заголовок на прежнем месте листа, а отражённое оформление вида (цепочка у края плиты, выступ у лестницы) легло на
        /// него: до отражения заголовок был над (под) рамкой вида с промежутком, теперь рамка заходит на него (08.12.2026, листы
        /// 258, 263, 268, 273, 284, 290, 297, 303 — «200x59=11800» на названии плана). Заголовок — от рамки на прежний
        /// промежуток (не меньше 2 мм), по высоте листа; не дальше 30 мм, не на другой вид, не за рамку листа — иначе оставить.
        /// </summary>
        private void LabelClear(View view, ViewState s)
        {
            if (Off("label-clear") || !(_doc.GetElement(s.ViewportId) is Viewport vp)) return;
            var lab = vp.GetLabelOutline();
            var box = vp.GetBoxOutline();
            if (lab == null || box == null) return;
            double l0 = lab.MinimumPoint.Y, l1 = lab.MaximumPoint.Y, h = l1 - l0;
            double lx0 = lab.MinimumPoint.X, lx1 = lab.MaximumPoint.X;
            // по ширине заголовок и рамка вида пересекаются
            if (lx1 <= box.MinimumPoint.X || lx0 >= box.MaximumPoint.X) return;
            const double eps = 0.5 / 304.8;
            double was0 = s.LabelMin.Y, was1 = s.LabelMin.Y + h;
            double dy;
            var above = was0 >= s.BoxMax.Y - eps;
            if (view.CropBoxActive)
            {
                // только планы: у разрезов и сечений габариты аннотаций шире нарисованного — «1-1» сечений выпусков (листы
                // 14–41) отъезжали на 5–14 мм, хотя на них ничего не лежало (прогон 08.12 23:00); на планах — по делу (лист 7:
                // заголовок из-под значка «2», планы Пм)
                if (!(view is ViewPlan)) return;
                // сторона — по нынешнему месту: над серединой вида или под ней (рамка видового экрана в запомненном у планов Пм
                // не та — по ней заголовок над планом считался под ним и уходил вниз сквозь план, прогон 08.12 21:58)
                above = (l0 + l1) / 2 > (box.MinimumPoint.Y + box.MaximumPoint.Y) / 2;
                // обрезанный вид: рамка видового экрана — граница обрезки аннотаций, а не само оформление (по ней заголовки
                // отъезжали без причины — прогон 14–41: «1-1» сечений выпусков, «Фрагмент14»; у планов Пм налезание по ней
                // 65–85 мм) — по самим аннотациям вида на листе: двигать, только если на заголовок легла аннотация
                // (08.12.2026, планы Пм 258, 263, 268…: «200x59=11800», «130 / 250» на названии плана)
                var ink = InkOnSheet(view, vp);
                if (ink == null) return;
                const double tol = 0.3 / 304.8;
                bool Hit(SheetBox b, double y0, double y1) => b.X1 > lx0 + tol && b.X0 < lx1 - tol && b.Y1 > y0 + tol && b.Y0 < y1 - tol;
                if (!ink.Any(b => Hit(b, l0, l1))) return;
                // от легших на заголовок — дальше, пока заголовок ни на что не ложится (не больше 5 шагов)
                var gapInk = 2 / 304.8;
                double m0 = l0, m1 = l1;
                for (var i = 0; i < 5; i++)
                {
                    var on = ink.Where(b => Hit(b, m0, m1)).ToList();
                    if (on.Count == 0) break;
                    var y = above ? on.Max(b => b.Y1) + gapInk - m0 : on.Min(b => b.Y0) - gapInk - m1;
                    m0 += y;
                    m1 += y;
                }
                if (ink.Any(b => Hit(b, m0, m1)))
                {
                    _report.Debug.Add($"заголовок вида | {view.Name} | на него легли аннотации вида — места рядом не нашлось, оставлен");
                    return;
                }
                dy = m0 - l0;
                _report.Debug.Add($"заголовок вида | {view.Name} | на него легли аннотации вида — {(above ? "вверх" : "вниз")} на {Math.Abs(dy) * 304.8:0.#} мм");
            }
            else if (!above && !(was1 <= s.BoxMin.Y + eps)) return;
            else if (above)
            {
                // заголовок был над видом; вид без обрезки — рамка видового экрана и есть оформление
                var gap = Math.Max(was0 - s.BoxMax.Y, 2 / 304.8);
                if (l0 >= box.MaximumPoint.Y - eps) return;
                dy = box.MaximumPoint.Y + gap - l0;
            }
            else
            {
                var gap = Math.Max(s.BoxMin.Y - was1, 2 / 304.8);
                if (l1 <= box.MinimumPoint.Y + eps) return;
                dy = box.MinimumPoint.Y - gap - l1;
            }
            var head = $"заголовок вида | {view.Name} | на него легло оформление вида ({dy * 304.8:0.#} мм) — ";
            if (Math.Abs(dy) * 304.8 > 30)
            {
                _report.Debug.Add(head + "дальше 30 мм, оставлен");
                return;
            }
            double n0 = l0 + dy, n1 = l1 + dy;
            // не на другой вид листа и не за рамку листа
            var sheet = _doc.GetElement(vp.SheetId) as ViewSheet;
            if (sheet != null)
            {
                foreach (var id in sheet.GetAllViewports())
                {
                    if (id.Equals(vp.Id) || !(_doc.GetElement(id) is Viewport other)) continue;
                    var ob = other.GetBoxOutline();
                    if (ob == null) continue;
                    if (lx1 > ob.MinimumPoint.X && lx0 < ob.MaximumPoint.X && n1 > ob.MinimumPoint.Y && n0 < ob.MaximumPoint.Y)
                    {
                        _report.Debug.Add(head + $"лёг бы на вид «{(_doc.GetElement(other.ViewId) as View)?.Name}», оставлен");
                        return;
                    }
                }
                var tb = new FilteredElementCollector(_doc, sheet.Id).OfCategory(BuiltInCategory.OST_TitleBlocks)
                    .WhereElementIsNotElementType().FirstElement()?.get_BoundingBox(sheet);
                if (tb != null && (n1 > tb.Max.Y - 5 / 304.8 || n0 < tb.Min.Y + 5 / 304.8))
                {
                    _report.Debug.Add(head + "вышел бы за рамку листа, оставлен");
                    return;
                }
            }
            vp.LabelOffset += new XYZ(0, dy, 0);
            _report.Labels++;
            _report.Debug.Add(head + "отодвинут на прежний промежуток");
        }

        /// <summary>Аннотации вида (размеры, марки, тексты, отметки — принадлежащие виду) — прямоугольниками на листе, футы.</summary>
        private List<SheetBox> InkOnSheet(View view, Viewport vp)
        {
            if (!vp.HasViewportTransforms()) return null;
            var list = new List<SheetBox>();
            foreach (var e in new FilteredElementCollector(_doc, view.Id).WhereElementIsNotElementType())
            {
                if (e.OwnerViewId != view.Id || e.Category == null || e.Category.CategoryType != CategoryType.Annotation) continue;
                if (e is Viewport) continue;
                BoundingBoxXYZ bb;
                try { bb = e.get_BoundingBox(view); }
                catch (Autodesk.Revit.Exceptions.ApplicationException) { continue; }
                if (bb == null) continue;
                double x0 = double.MaxValue, y0 = double.MaxValue, x1 = double.MinValue, y1 = double.MinValue;
                var ok = true;
                foreach (var cx in new[] { bb.Min.X, bb.Max.X })
                    foreach (var cy in new[] { bb.Min.Y, bb.Max.Y })
                        foreach (var cz in new[] { bb.Min.Z, bb.Max.Z })
                        {
                            var p = Snapshot.OnSheet(view, vp, bb.Transform.OfPoint(new XYZ(cx, cy, cz)));
                            if (p == null) { ok = false; continue; }
                            x0 = Math.Min(x0, p.X); y0 = Math.Min(y0, p.Y); x1 = Math.Max(x1, p.X); y1 = Math.Max(y1, p.Y);
                        }
                if (ok) list.Add(new SheetBox(x0, y0, x1, y1));
            }
            return list;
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
            // развёрнутый обратно вид — как до отражения, его край у рамки — как был (01.12.2026, лист 37: значок разреза над
            // «Фрагментом 24» и до отражения выступал за рамку — вид уезжал вниз на 20 мм)
            if (_turned.ContainsKey(view.Id)) return;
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
            // двигать — только вид, вылезший за саму рамку больше чем на 2 мм (тогда — внутрь, на 5 мм от рамки); у рамки, как
            // стоял до отражения, — на месте (01.12.2026, мостом в Revit, лист 29: сечение 1-1 за рамкой на 0,3 мм, как и до
            // отражения, уезжало на 5,3 мм влево)
            var out_ = 2 / 304.8;
            if (hi.X > frame.Max.X + out_) dx = x1 - hi.X;
            else if (lo.X < frame.Min.X - out_) dx = x0 - lo.X;
            if (hi.Y > frame.Max.Y + out_) dy = y1 - hi.Y;
            else if (lo.Y < frame.Min.Y - out_) dy = y0 - lo.Y;
            if (Math.Abs(dx) < 0.1 / 304.8 && Math.Abs(dy) < 0.1 / 304.8) return;
            vp.SetBoxCenter(vp.GetBoxCenter() + new XYZ(dx, dy, 0));
            _report.ViewportsInside++;
            _report.Debug.Add(head + $"выходил за лист — сдвинут внутрь на {dx * 304.8:0.#} / {dy * 304.8:0.#} мм (вправо / вверх)");
            // заметный сдвиг — строка итога: чертёж мог наехать на соседние виды, заголовок остаётся на прежнем месте (проверка
            // 30.11.2026: СЖм-10 — на 55 мм, молча)
            if (Math.Sqrt(dx * dx + dy * dy) * 304.8 > 5 && _insideRows.Add(view.Id))
                _report.Add(view, vp.Id, "видовой экран", $"после отражения выходил за лист — сдвинут внутрь на {Math.Sqrt(dx * dx + dy * dy) * 304.8:0} мм, " +
                                                         "заголовок вида остался на прежнем месте — проверьте лист");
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
            // концы — как на листе: кружок остаётся с той же стороны листа (разработчик, 13.11.2026: «везде как на листе»)
            var a = Keep(view, state, d.End0);
            var b = Keep(view, state, d.End1);
            if (DatumStub(view, state, d, out var stub))
            {
                a = Map(d.End0);
                b = Map(d.End1);
                _report.Debug.Add($"ось | {view.Name} | «{d.Name}» | не через весь чертёж ({stub}) — концы вместе с чертежом");
            }
            var current = datum.GetCurvesInView(DatumExtentType.ViewSpecific, view).FirstOrDefault();
            if (current != null && current.IsBound)
            {
                if (!PlaceDatum(view, d, datum, current, a, b))
                    _report.Add(view, d.Id, "«" + d.Name + "»", "концы не восстановлены: после отражения они поменялись местами");
                return;
            }
            // линии вида Revit не отдаёт (01.12.2026, сечение 1-1 листа 31 после поворота вида: оси ушли за верх листа без
            // кружков, руками ставятся): какую линию он примет за линию оси, заранее не знать («The curve is unbound or not
            // coincident with the original one of the datum plane» — и на линии модели на виде, и на ней же в плоскости вида) —
            // пробовать по очереди, каждую своей вложенной операцией; в разбор — что вышло
            var n = view.ViewDirection;
            Curve Flat(Curve c) => c is Line l && l.IsBound
                ? Line.CreateBound(l.GetEndPoint(0) - n * (l.GetEndPoint(0) - a).DotProduct(n), l.GetEndPoint(1) - n * (l.GetEndPoint(1) - a).DotProduct(n))
                : null;
            var ways = new List<Tuple<string, Func<Curve>>>
            {
                // поворот значка сечения уносит сохранённые 2D-концы вместе с видом — они уже не на оси, и Revit их не отдаёт,
                // хотя концы числятся 2D; переключить концы на 3D и обратно на 2D — Revit строит их заново по оси (проверено
                // мостом в Revit 01.12.2026, сечение 1-1 листа 31: 6 из 6 осей)
                Tuple.Create("концы 3D и снова 2D", (Func<Curve>)(() =>
                {
                    datum.SetDatumExtentType(DatumEnds.End0, view, DatumExtentType.Model);
                    datum.SetDatumExtentType(DatumEnds.End1, view, DatumExtentType.Model);
                    _doc.Regenerate();
                    datum.SetDatumExtentType(DatumEnds.End0, view, DatumExtentType.ViewSpecific);
                    datum.SetDatumExtentType(DatumEnds.End1, view, DatumExtentType.ViewSpecific);
                    _doc.Regenerate();
                    return datum.GetCurvesInView(DatumExtentType.ViewSpecific, view).FirstOrDefault();
                })),
                // своих концов на виде у оси нет — завести их, как «Распространить границы» Revit: с параллельного вида, где у
                // оси они есть (прогон 16:35, лист 31: ни одну линию Revit не принял — «original one» на виде нет)
                Tuple.Create("границы с параллельного вида", (Func<Curve>)(() => Propagated(view, datum))),
                Tuple.Create("концы 2D, линия вида", (Func<Curve>)(() =>
                {
                    datum.SetDatumExtentType(DatumEnds.End0, view, DatumExtentType.ViewSpecific);
                    datum.SetDatumExtentType(DatumEnds.End1, view, DatumExtentType.ViewSpecific);
                    _doc.Regenerate();
                    return datum.GetCurvesInView(DatumExtentType.ViewSpecific, view).FirstOrDefault();
                })),
                Tuple.Create("линия оси в модели", (Func<Curve>)(() => (datum as Grid)?.Curve)),
                Tuple.Create("линия модели на виде", (Func<Curve>)(() => datum.GetCurvesInView(DatumExtentType.Model, view).FirstOrDefault())),
                Tuple.Create("линия оси в модели в плоскости вида", (Func<Curve>)(() => Flat((datum as Grid)?.Curve))),
                Tuple.Create("линия модели на виде в плоскости вида", (Func<Curve>)(() => Flat(datum.GetCurvesInView(DatumExtentType.Model, view).FirstOrDefault()))),
            };
            var tried = new List<string>();
            foreach (var way in ways)
            {
                using (var st = new SubTransaction(_doc))
                {
                    st.Start();
                    try
                    {
                        var curve = way.Item2();
                        if (curve == null || !curve.IsBound)
                        {
                            st.RollBack();
                            tried.Add(way.Item1 + " — нет");
                            continue;
                        }
                        if (!PlaceDatum(view, d, datum, curve, a, b))
                        {
                            st.RollBack();
                            tried.Add(way.Item1 + " — концы поменялись местами");
                            continue;
                        }
                        st.Commit();
                        _report.Debug.Add($"ось | {view.Name} | «{d.Name}» | линии вида нет — встала по способу «{way.Item1}»" +
                                          (tried.Count > 0 ? " (до того: " + string.Join("; ", tried) + ")" : ""));
                        return;
                    }
                    catch (Autodesk.Revit.Exceptions.ApplicationException ex)
                    {
                        if (st.HasStarted() && !st.HasEnded()) st.RollBack();
                        tried.Add(way.Item1 + " — " + Line1(ex));
                    }
                }
            }
            _report.Add(view, d.Id, "«" + d.Name + "»", "ось (уровень) не восстановлена: Revit не принял её линию на виде — поправьте вручную");
            _report.Debug.Add($"ось | {view.Name} | «{d.Name}» | линии вида нет, не встала: " + string.Join("; ", tried) +
                              $" | ось в модели {P((datum as Grid)?.Curve?.GetEndPoint(0))}…{P((datum as Grid)?.Curve?.GetEndPoint(1))}, " +
                              $"концы на листе {P(a)}…{P(b)}, начало вида {P(view.Origin)}, взгляд {P(view.ViewDirection)}, " +
                              $"область видимости оси {Id(datum.get_Parameter(BuiltInParameter.DATUM_VOLUME_OF_INTEREST)?.AsElementId())}, " +
                              $"вида {Id(view.get_Parameter(BuiltInParameter.VIEWER_VOLUME_OF_INTEREST_CROP)?.AsElementId())}");
        }

        /// <summary>
        /// Ось (уровень), которая до отражения не проходила через весь чертёж (оба конца — внутри габарита модели на виде вдоль
        /// линии, глубже 3 мм листа), — обрубок у своего элемента: «как на листе» её кружок ложится в чертёж, а сама она уходит
        /// от оси, до которой доходила (07.12.2026, лист 73, сечение 1-1 СЖм-4: ось «3» до оси «Д» — кружок лёг внутрь
        /// сечения на марки «X1», «X6», а значок «4» со стрелкой ушёл с чертежом вправо). Такая — вместе с чертежом. Развёрнутые
        /// обратно виды — как были (картинка как до).
        /// </summary>
        private bool DatumStub(View view, ViewState state, DatumState d, out string info)
        {
            info = null;
            if (_turned.ContainsKey(view.Id) || state.Model == null || state.Right == null || state.Up == null || d.End0 == null || d.End1 == null)
                return false;
            var t = d.End1 - d.End0;
            double tr = t.DotProduct(state.Right), tu = t.DotProduct(state.Up);
            var len = Math.Sqrt(tr * tr + tu * tu);
            if (len < 1e-6) return false;
            XYZ dir;
            double d0, d1;
            if (Math.Abs(tr) > 0.99 * len) { dir = state.Right; d0 = state.Model[0]; d1 = state.Model[1]; }
            else if (Math.Abs(tu) > 0.99 * len) { dir = state.Up; d0 = state.Model[2]; d1 = state.Model[3]; }
            else return false;
            // отражение не переворачивает эту сторону (вертикальная ось на разрезе) — «как на листе» и так вместе с чертежом
            var o = MapModel(XYZ.Zero);
            var m = MapModel(dir);
            if (o == null || m == null || (m - o).DotProduct(dir) > -0.9) return false;
            var mm = 304.8 / Math.Max(1, view.Scale);
            double e0 = d.End0.DotProduct(dir), e1 = d.End1.DotProduct(dir);
            double lo = Math.Min(e0, e1), hi = Math.Max(e0, e1), margin = 3 / mm;
            // оба конца — внутри чертежа; конец за краем (кружок снаружи) — «как на листе», как было принято (08.12.2026,
            // лист 48, сечение 1-1: ось «1» от −16 до 161 мм из 186 — кружок уходил вправо)
            if (lo < d0 + margin || hi > d1 - margin) return false;
            info = $"концы {(lo - d0) * mm:0.#} и {(hi - d0) * mm:0.#} мм от края чертежа, чертёж {(d1 - d0) * mm:0.#} мм";
            return true;
        }

        // вид, с которого уже удалось перенести границы осей на этот вид (вид → источник)
        private readonly Dictionary<ElementId, ElementId> _propagateFrom = new Dictionary<ElementId, ElementId>();

        /// <summary>
        /// Границы оси на виде, где у неё своих нет, — с параллельного вида, где у оси есть линия вида (DatumPlane.PropagateToViews,
        /// как «Распространить границы»): после этого у оси на виде есть своя линия, концы ставятся по ней. Источник — сначала
        /// тот, что подошёл прошлой оси этого вида, потом планы и сечения модели по порядку. Не нашлось — null.
        /// </summary>
        private Curve Propagated(View view, DatumPlane datum)
        {
            var sources = new List<ElementId>();
            if (_propagateFrom.TryGetValue(view.Id, out var known)) sources.Add(known);
            // планы — первыми (параллельны сечению сверху вниз), потом разрезы
            foreach (var v in new FilteredElementCollector(_doc).OfClass(typeof(View)).Cast<View>()
                         .Where(v => !v.IsTemplate && v.Id != view.Id && (v is ViewPlan || v is ViewSection)).OrderBy(v => v is ViewPlan ? 0 : 1))
                if (!sources.Contains(v.Id)) sources.Add(v.Id);
            // не дольше: до 40 видов, где у оси есть своя линия
            var checkedViews = 0;
            foreach (var id in sources)
            {
                if (!(_doc.GetElement(id) is View source)) continue;
                if (checkedViews >= 40) break;
                try
                {
                    var own = datum.GetCurvesInView(DatumExtentType.ViewSpecific, source).FirstOrDefault();
                    if (own == null || !own.IsBound) continue;
                    checkedViews++;
                    var targets = datum.GetPropagationViews(source);
                    if (targets == null || !targets.Contains(view.Id)) continue;
                    datum.PropagateToViews(source, new HashSet<ElementId> { view.Id });
                    _doc.Regenerate();
                    var got = datum.GetCurvesInView(DatumExtentType.ViewSpecific, view).FirstOrDefault();
                    if (got == null || !got.IsBound) continue;
                    _propagateFrom[view.Id] = id;
                    _report.Debug.Add($"ось | {view.Name} | «{datum.Name}» | границы перенесены с вида «{source.Name}»");
                    return got;
                }
                catch (Autodesk.Revit.Exceptions.ApplicationException)
                {
                    // с этого вида не переносится — следующий
                }
            }
            return null;
        }

        /// <summary>
        /// Концы оси на виде — по линии оси current (в ту же точку листа, что до отражения: a, b), тип концов и кружки; концы
        /// поменялись местами — false.
        /// </summary>
        private bool PlaceDatum(View view, DatumState d, DatumPlane datum, Curve current, XYZ a, XYZ b)
        {
            var q0 = current.GetEndPoint(0);
            var q1 = current.GetEndPoint(1);
            // какой новый конец — бывший конец 0: тот, что ближе к его точке на листе
            var swap = a.DistanceTo(q1) + b.DistanceTo(q0) < a.DistanceTo(q0) + b.DistanceTo(q1);
            var u = (q1 - q0).Normalize();
            // концы вдоль линии оси — в обратном порядке (выбор по расстоянию ошибся: прогон 14–41, листы 17 и 41, оси «3» и «5»
            // не ставились — «концы поменялись местами») — поменять выбор
            if (((swap ? a : b) - (swap ? b : a)).DotProduct(u) <= Eps) swap = !swap;
            var t0 = swap ? b : a;
            var t1 = swap ? a : b;
            var type0 = swap ? d.Type1 : d.Type0;
            var type1 = swap ? d.Type0 : d.Type1;
            var p0 = q0 + u * (t0 - q0).DotProduct(u);
            var p1 = q0 + u * (t1 - q0).DotProduct(u);
            if ((p1 - p0).DotProduct(u) <= Eps) return false;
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
            return true;
        }

        private static void Bubble(DatumPlane datum, View view, DatumEnds end, bool show)
        {
            if (datum.IsBubbleVisibleInView(end, view) == show) return;
            if (show) datum.ShowBubbleInView(end, view);
            else datum.HideBubbleInView(end, view);
        }

        // ── марки ──

        // ряды марок вплотную (TagHeads) — для проверки листа: ряд двигается целиком
        private readonly Dictionary<ElementId, string> _rowOf = new Dictionary<ElementId, string>();

        // ряды, уже отодвинутые от размеров (Clear) на этом виде
        private readonly HashSet<string> _rowsCleared = new HashSet<string>();

        // виды, о сдвиге которых внутрь листа уже есть строка итога
        private readonly HashSet<ElementId> _insideRows = new HashSet<ElementId>();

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
            // и марки «в любом направлении модели» с горизонтальным текстом (угол 0): «14;» и «19» на сечениях СЖм-11 стали
            // «1914;» (08.12.2026, листы 121–123, 141)
            var rows = state.Tags.Where(t => t.Head != null && (t.Orientation == TagOrientation.Horizontal ||
                                                                 t.Orientation == TagOrientation.AnyModelDirection && (!t.HasAngle || Math.Abs(t.Angle) < 0.01)))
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
                foreach (var t in row) _rowOf[t.Id] = "ряд " + RevitCompat.Value(first.Id);
                var center = new XYZ(row.Average(t => t.Head.X), row.Average(t => t.Head.Y), row.Average(t => t.Head.Z));
                var c2 = Put(view, state, center);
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

        /// <summary>
        /// Сдвинуть размер или аннотацию нескольких стержней. Аннотация двигается вместе со своей маркой, а марка уже поставлена
        /// (Tag — раньше размеров): марка — обратно на своё место (07.12.2026, лист 180, фасад СЖм-18 развёрнут обратно: размер
        /// «200×13» аннотации уходил «на прежнюю сторону» на 132 мм листа и уводил марку «Ск21» за чертёж, через поле листа
        /// тянулись выноски). Только на развёрнутом обратно виде: там марка стоит, как до отражения; на остальных марка идёт за
        /// своим размером, как прежде (прогон листов 1–49 07.12.2026: на листах 7 и 48 марка, оставленная на месте, уходила
        /// от размера на выноске).
        /// </summary>
        private void MoveOwned(Element who, XYZ by)
        {
            IndependentTag tag = null;
            XYZ head = null;
            if (_turn != null && who is MultiReferenceAnnotation mra && _doc.GetElement(mra.TagId) is IndependentTag t && _tagHead.TryGetValue(t.Id, out var h))
            {
                tag = t;
                head = h;
            }
            ElementTransformUtils.MoveElement(_doc, who.Id, by);
            if (tag == null || !tag.IsValidObject || tag.TagHeadPosition.DistanceTo(head) < Eps) return;
            try { tag.TagHeadPosition = head; }
            catch (Autodesk.Revit.Exceptions.ApplicationException ex)
            {
                _report.Debug.Add($"марка аннотации | {RevitCompat.Value(tag.Id)} | на своё место не встала — {Line1(ex)}");
            }
        }

        /// <summary>
        /// Марка, отражённая Revit, рисует текст зеркально относительно головы: с выноской — по другую сторону от неё, на
        /// 12–18 мм листа (08.12.2026, мостом: лист 50, сечения д-д и и-и — «Х9», «Х4», «Ск61», «Ш4»; новая такая же марка на
        /// той же голове — как до отражения). Составные марки рядом («14;19») от этого менялись местами и слипались — «1914;»
        /// (листы 114, 121–123). Смена ориентации туда и обратно рисует марку заново, как новую (проверено мостом: разница с
        /// новой 0 мм у всех 8; выноска выкл/вкл — не лечит). Всем маркам вида разом — два обновления на вид; голову и концы
        /// выносок дальше ставит Tag.
        /// </summary>
        private void Unmirror(View view, ViewState state)
        {
            if (Off("unmirror") || Off("unmirror-turned") && _turned.ContainsKey(view.Id)) return;
            var tags = new List<IndependentTag>();
            foreach (var s in state.Tags)
                if (_doc.GetElement(s.Id) is IndependentTag tag) tags.Add(tag);
            if (tags.Count == 0) return;
            var was = new Dictionary<ElementId, TagOrientation>();
            // «в любом направлении модели» — через горизонтальную, угол — прежний (листы 121–123: «14;», «19» — такие)
            var angles = new Dictionary<ElementId, double>();
            foreach (var tag in tags)
            {
                try
                {
                    was[tag.Id] = tag.TagOrientation;
                    if (tag.TagOrientation == TagOrientation.AnyModelDirection) angles[tag.Id] = tag.RotationAngle;
                    tag.TagOrientation = tag.TagOrientation == TagOrientation.Horizontal ? TagOrientation.Vertical : TagOrientation.Horizontal;
                }
                catch (Autodesk.Revit.Exceptions.ApplicationException)
                {
                    was.Remove(tag.Id);
                }
            }
            if (was.Count == 0) return;
            _doc.Regenerate();
            foreach (var tag in tags)
            {
                if (!was.TryGetValue(tag.Id, out var o)) continue;
                // не вернулась — Tag ставит ориентацию «до» сам
                try
                {
                    tag.TagOrientation = o;
                    if (angles.TryGetValue(tag.Id, out var angle)) tag.RotationAngle = angle;
                }
                catch (Autodesk.Revit.Exceptions.ApplicationException) { }
            }
            _doc.Regenerate();
            _report.Debug.Add($"марки | {view.Name} | нарисованы заново (ориентация туда и обратно): {was.Count}");
        }

        private void Tag(View view, ViewState state, TagState s, Dictionary<ElementId, XYZ> heads)
        {
            var tag = _doc.GetElement(s.Id) as IndependentTag;
            if (tag == null) return;
            if (tag.TagOrientation != s.Orientation) tag.TagOrientation = s.Orientation;
            if (s.HasAngle && Math.Abs(tag.RotationAngle - s.Angle) > Eps) tag.RotationAngle = s.Angle;
            tag.TagHeadPosition = heads.TryGetValue(s.Id, out var head) ? head : Put(view, state, s.Head);
            _tagHead[s.Id] = tag.TagHeadPosition;
            if (s.HasLeader && tag.HasLeader)
            {
                var refs = tag.GetTaggedReferences();
                if (refs.Count == s.Ends.Count)
                    for (var i = 0; i < refs.Count; i++)
                    {
                        if (s.FreeEnd && s.Ends[i] != null && tag.LeaderEndCondition == LeaderEndCondition.Free)
                            tag.SetLeaderEnd(refs[i], Map(s.Ends[i]));
                        if (s.Elbows[i] != null) tag.SetLeaderElbow(refs[i], Put(view, state, s.Elbows[i]));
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
                var c2 = Put(view, state, center);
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
            var byTag = BesideTag(view, state, s, mm);
            if (byTag.HasValue && s.Ref != null && s.Up != null)
            {
                // текст вплотную к марке — с прежним сдвигом по листу от её новой головы
                var (tagId, was, at) = byTag.Value;
                var d = s.Ref - was;
                var depth = (Map(s.Ref) - at).DotProduct(view.ViewDirection);
                target = at + view.RightDirection * d.DotProduct(state.Right) + view.UpDirection * d.DotProduct(state.Up) +
                         view.ViewDirection * depth - text.BaseDirection * s.RefB - text.UpDirection * s.RefU;
                _report.Debug.Add($"текст | {view.Name} | {RevitCompat.Value(s.Id)} | «{Short(text.Text)}» | вплотную к марке " +
                                  $"{RevitCompat.Value(tagId)} — с прежним сдвигом от её головы");
            }
            else if (s.Ref != null && s.Up != null)
            {
                var b = text.BaseDirection;
                var u = text.UpDirection;
                target = Put(view, state, s.Ref) - b * s.RefB - u * s.RefU;
                // где поставил бы прежний способ (верхним углом) — для разбора
                var old = (Map(s.Coord) - target).GetLength() * mm;
                _report.Debug.Add($"текст | {view.Name} | {RevitCompat.Value(s.Id)} | «{Short(text.Text)}» | опора — {s.RefWhat}" +
                                  (old > 0.2 ? $"; верхним углом встал бы в {old:0.#} мм листа отсюда" : ""));
            }
            else target = Put(view, state, s.Coord);
            var shift = target - text.Coord;
            if (shift.GetLength() > Eps) ElementTransformUtils.MoveElement(_doc, text.Id, shift);
            leaders = text.GetLeaders();
            if (leaders.Count == s.Ends.Count)
                for (var i = 0; i < leaders.Count; i++)
                {
                    leaders[i].End = Map(s.Ends[i]);
                    if (s.Elbows[i] != null) leaders[i].Elbow = Put(view, state, s.Elbows[i]);
                }
            if (s.Shelf && s.Ref == null) Shelf(view, text, s);
            _report.Texts++;
        }

        /// <summary>
        /// Марка, рядом с которой до отражения стоял текст без выносок, — фразой «94;» + «98», «64» + «60;» (08.12.2026, лист 142,
        /// сечение 9а-9а СЖм-14: часть составной марки — текст; отражённые по отдельности, они менялись местами — «9894;»,
        /// «64 60;»). Вплотную — горизонтальный текст и горизонтальная марка, середина текста по высоте — до 3 мм листа от
        /// головы, ближний край текста по ширине — до 8 мм листа. Марка уже поставлена (Tag — раньше текстов). Нет — null.
        /// </summary>
        private (ElementId Tag, XYZ Was, XYZ Now)? BesideTag(View view, ViewState state, TextState s, double mm)
        {
            if (Off("text-tag") || state.Right == null || state.Up == null || s.Base == null || s.Up == null || s.Width <= 0) return null;
            if (Math.Abs(s.Base.DotProduct(state.Right)) < 0.99) return null;
            // середина рамки текста: Coord — угол или середина верха по выравниванию
            var half = s.Base * (s.Width / 2);
            var mid = s.Coord - s.Up * (s.Height / 2) + (s.Align == (int)HorizontalTextAlignment.Left ? half
                : s.Align == (int)HorizontalTextAlignment.Right ? -half : XYZ.Zero);
            if (s.Align < 0) return null;
            (ElementId, XYZ, XYZ)? best = null;
            var bestGap = double.MaxValue;
            foreach (var t in state.Tags)
            {
                if (t.Head == null || !_tagHead.TryGetValue(t.Id, out var now)) continue;
                if (!(t.Orientation == TagOrientation.Horizontal ||
                      t.Orientation == TagOrientation.AnyModelDirection && (!t.HasAngle || Math.Abs(t.Angle) < 0.01))) continue;
                var d = mid - t.Head;
                if (Math.Abs(d.DotProduct(state.Up)) * mm > 3) continue;
                var gap = (Math.Abs(d.DotProduct(state.Right)) - s.Width / 2) * mm;
                if (gap > 8 || gap >= bestGap) continue;
                bestGap = gap;
                best = (t.Id, t.Head, now);
            }
            return best;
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
                created = NewSpot(view, s, reference, MapModel, out var whyMap);
                if (created == null)
                {
                    // ссылка после отражения — на другой грани элемента (низ плиты вместо верха: «+39,900» вместо «+40,100»,
                    // «Error occurred when creating Spot Dimension», прежняя оставалась у рамки листа — 07.12.2026, листы 61,
                    // 67–79, 94–109, фасады стен): грань или ребро того же элемента на прежней высоте у отражённой точки
                    var tried = 0;
                    // отметка с текстом над уровнем, у которой знак ушёл под уровень, — перевёрнута: Revit рисует её так на части
                    // граней (08.12.2026, мостом: лист 128, «+10,100» и «+4,100» — и по грани, смотрящей вверх): следующая ссылка;
                    // перевёрнуты все — первая, «проверьте»
                    var up = view.UpDirection;
                    var mmSheet = 304.8 / Math.Max(1, view.Scale);
                    // перевёрнута — выноска (излом, конец) ушла по другую сторону уровня, чем до отражения: габарит этого не видит
                    // (лист 128, мостом 08.12.2026: «+10,100» — знак «^», полка под уровнем, а габарит −0,5…9,8 мм листа над точкой)
                    double Side(XYZ p, XYZ o) => p == null || o == null ? 0 : (p - o).DotProduct(up) * mmSheet;
                    var wantSide = s.HasLeader ? Side(MapModel(s.Shoulder ?? s.LeaderEnd), MapModel(s.Origin)) : 0;
                    bool Flipped(SpotDimension sp)
                    {
                        _doc.Regenerate();
                        double got = 0;
                        try { got = Side(sp.LeaderShoulderPosition ?? sp.LeaderEndPosition, sp.Origin); }
                        catch (Autodesk.Revit.Exceptions.ApplicationException) { }
                        var flipped = Math.Abs(wantSide) > 1 && Math.Abs(got) > 1 && Math.Sign(got) != Math.Sign(wantSide);
                        _report.Debug.Add($"отметка | {view.Name} | {RevitCompat.Value(s.Id)} | проверка знака: выноска до отражения " +
                                          $"{wantSide:0.#}, у новой {got:0.#} мм листа от уровня" + (flipped ? " — перевёрнута" : ""));
                        return flipped;
                    }
                    // перевёрнутую — выноской на прежние места (излом, конец); не помогло — следующая ссылка
                    bool Unflip(SpotDimension sp)
                    {
                        if (!s.HasLeader || Off("unflip")) return false;
                        try
                        {
                            sp.LeaderEndPosition = MapModel(s.LeaderEnd);
                            if (s.Shoulder != null) sp.LeaderShoulderPosition = MapModel(s.Shoulder);
                        }
                        catch (Autodesk.Revit.Exceptions.ApplicationException) { return false; }
                        catch (ArgumentException) { return false; }
                        var ok = !Flipped(sp);
                        _report.Debug.Add($"отметка | {view.Name} | {RevitCompat.Value(s.Id)} | выноска на прежние места — {(ok ? "встала" : "всё равно перевёрнута")}");
                        return ok;
                    }
                    Reference flippedRef = null;
                    foreach (var alt in RefsAtHeight(view, reference, MapModel(s.Origin)))
                    {
                        tried++;
                        created = NewSpot(view, s, alt, MapModel, out _);
                        if (created == null) continue;
                        if (Flipped(created) && !Unflip(created))
                        {
                            if (flippedRef == null) flippedRef = alt;
                            _doc.Delete(created.Id);
                            created = null;
                            continue;
                        }
                        _report.Debug.Add($"отметка | {view.Name} | {RevitCompat.Value(s.Id)} | по прежней ссылке — «{whyMap}»; встала по грани на прежней высоте " +
                                          $"({alt.ConvertToStableRepresentation(_doc).Split(':').Last()}, попытка {tried})");
                        break;
                    }
                    if (created == null && flippedRef != null)
                    {
                        created = NewSpot(view, s, flippedRef, MapModel, out _);
                        if (created != null)
                        {
                            _report.Add(view, s.Id, name, "поставлена по грани на прежней высоте, но знак перевёрнут — проверьте");
                            _report.Debug.Add($"отметка | {view.Name} | {RevitCompat.Value(s.Id)} | по прежней ссылке — «{whyMap}»; по всем граням на прежней высоте знак перевёрнут — первая, проверьте");
                        }
                    }
                }
                if (created == null)
                {
                    _report.SpotsKept++;
                    _report.Add(view, s.Id, name, "новая не поставлена (" + whyMap + ") — оставлена прежняя, как её отразил Revit");
                    return;
                }
                _newSpots[created.Id] = s;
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

        private static readonly Regex BarSub = new Regex(@"^(.*:)(2\d{6})(:.*)$");

        /// <summary>
        /// Развёрнутый вид: марка стержня набора, которую Revit перестал рисовать (нет габарита на виде), — на другой стержень того
        /// же набора, с которым она видна; голова — на прежнем месте (02.12.2026, лист 23, сечение а-а: «1;» и «2» на втором
        /// стержне набора — после разворота сечения через середину рамки Revit их не рисовал; на первом — рисует, проверено мостом).
        /// </summary>
        private void RetagHiddenBars(View view, ViewState state)
        {
            var fixedTags = 0;
            foreach (var ts in state.Tags)
            {
                if (!(_doc.GetElement(ts.Id) is IndependentTag tag) || tag.get_BoundingBox(view) != null) continue;
                List<Reference> refs;
                try { refs = tag.GetTaggedReferences().ToList(); }
                catch (Autodesk.Revit.Exceptions.ApplicationException) { continue; }
                if (refs.Count != 1) continue;
                var stable = refs[0].ConvertToStableRepresentation(_doc);
                var m = BarSub.Match(stable);
                if (!m.Success || !(_doc.GetElement(refs[0].ElementId) is Autodesk.Revit.DB.Structure.Rebar set)) continue;
                var current = int.Parse(m.Groups[2].Value, CultureInfo.InvariantCulture) - 2000000;
                var head = tag.TagHeadPosition;
                for (var b = 0; b < Math.Min(set.NumberOfBarPositions, 60); b++)
                {
                    if (b == current) continue;
                    Reference other;
                    try { other = Reference.ParseFromStableRepresentation(_doc, m.Groups[1].Value + (2000000 + b).ToString(CultureInfo.InvariantCulture) + m.Groups[3].Value); }
                    catch (Autodesk.Revit.Exceptions.ApplicationException) { continue; }
                    using (var st = new SubTransaction(_doc))
                    {
                        st.Start();
                        try
                        {
                            var pinned = tag.Pinned;
                            if (pinned) tag.Pinned = false;
                            tag.AddReferences(new List<Reference> { other });
                            tag.RemoveReferences(new List<Reference> { refs[0] });
                            tag.TagHeadPosition = head;
                            if (pinned) tag.Pinned = true;
                            _doc.Regenerate();
                            if (tag.get_BoundingBox(view) != null)
                            {
                                st.Commit();
                                fixedTags++;
                                _report.Debug.Add($"марка стержня | {view.Name} | {RevitCompat.Value(tag.Id)} «{tag.TagText}» | после разворота не рисовалась — на стержень {b + 1} набора (был {current + 1})");
                                break;
                            }
                        }
                        catch (Autodesk.Revit.Exceptions.ApplicationException) { }
                        if (st.HasStarted() && !st.HasEnded()) st.RollBack();
                    }
                }
            }
            if (fixedTags > 0) _report.TagsMoved += fixedTags;
        }

        /// <summary>
        /// Ссылки того же элемента на высоте точки at (до 1 мм): горизонтальные рёбра рядом с точкой (ближние первыми), потом
        /// горизонтальные плоские грани — для отметки, чья ссылка после отражения ушла на другую грань. Не больше 12.
        /// </summary>
        private List<Reference> RefsAtHeight(View view, Reference reference, XYZ at)
        {
            var result = new List<Reference>();
            if (at == null || !(_doc.GetElement(reference.ElementId) is Element e)) return result;
            GeometryElement geo;
            try { geo = e.get_Geometry(new Options { ComputeReferences = true, View = view }); }
            catch (Autodesk.Revit.Exceptions.ApplicationException) { return result; }
            if (geo == null) return result;
            var tol = 1 / 304.8;
            var edges = new List<Tuple<double, Reference>>();
            var faces = new List<Tuple<double, Reference>>();
            void Solid(Solid solid)
            {
                foreach (Edge edge in solid.Edges)
                {
                    if (edge.Reference == null || !(edge.AsCurve() is Line l)) continue;
                    XYZ p0 = l.GetEndPoint(0), p1 = l.GetEndPoint(1);
                    if (Math.Abs(p0.Z - at.Z) > tol || Math.Abs(p1.Z - at.Z) > tol) continue;
                    var pr = l.Project(at);
                    if (pr == null) continue;
                    edges.Add(Tuple.Create(pr.XYZPoint.DistanceTo(at), edge.Reference));
                }
                foreach (Face face in solid.Faces)
                {
                    if (face.Reference == null || !(face is PlanarFace pf) || Math.Abs(pf.FaceNormal.Z) < 0.99 || Math.Abs(pf.Origin.Z - at.Z) > tol) continue;
                    // грань, смотрящая вниз (низ проёма, низ стены над перекрытием), — не брать: на ней Revit рисует отметку
                    // перевёрнутой (08.12.2026, листы 128–136: «+4,100» и «+10,100» на фасадах стен — знак под уровнем, текст
                    // оторван); направление прежней ссылки не подсказка — отражение как раз уводит её на низ плиты
                    if (pf.FaceNormal.Z < 0) continue;
                    var pr = face.Project(at);
                    faces.Add(Tuple.Create(pr != null ? pr.Distance : 1e6, face.Reference));
                }
            }
            void Walk(GeometryElement g)
            {
                foreach (var o in g)
                {
                    if (o is Solid solid && solid.Faces.Size > 0) Solid(solid);
                    else if (o is GeometryInstance gi && gi.GetInstanceGeometry() is GeometryElement inner) Walk(inner);
                }
            }
            Walk(geo);
            // ребро дальше 5 мм модели от точки — не то ребро (отметка на ребре стоит на нём самом)
            result.AddRange(edges.Where(x => x.Item1 < 5 / 304.8).OrderBy(x => x.Item1).Select(x => x.Item2));
            result.AddRange(faces.OrderBy(x => x.Item1).Select(x => x.Item2));
            return result.Take(12).ToList();
        }

        /// <summary>Тексты новых высотных отметок вида — на отражённое место текста до отражения.</summary>
        private void SpotTexts()
        {
            if (_spotTexts.Count == 0) return;
            _doc.Regenerate();
            foreach (var x in _spotTexts)
            {
                if (!(_doc.GetElement(x.Item1) is SpotDimension spot)) continue;
                try { spot.TextPosition = x.Item2; }
                catch (Autodesk.Revit.Exceptions.ApplicationException) { }
            }
            _spotTexts.Clear();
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
                    // текст — на отражённое место, в конце вида (SpotTexts): Revit ставит его левее конца выноски, и у выноски
                    // вправо текст ложился внутрь, на размеры (лист 28: «-4,300» на «1120»; проверено мостом 02.12.2026)
                    if (s.Text != null && !Off("spottext")) _spotTexts.Add(Tuple.Create(created.Id, at(s.Text)));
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
                    if (!string.IsNullOrEmpty(s.Value) && now != null && now != s.Value)
                    {
                        st.RollBack();
                        why = "показала бы «" + now + "» вместо «" + s.Value + "»";
                        return null;
                    }
                    // значение у многих отметок Revit не отдаёт (ValueString пустой — 07.12.2026, фасады СЖм-7: новая встала на низ
                    // плиты, «+27,900» вместо «+28,100», и проверка выше её пропустила): высота точки отметки — прежняя
                    _doc.Regenerate();
                    XYZ placed = null;
                    try { placed = created.Origin; }
                    catch (Autodesk.Revit.Exceptions.ApplicationException) { }
                    if (placed != null && Math.Abs(placed.Z - origin.Z) * 304.8 > 2)
                    {
                        st.RollBack();
                        why = $"встала бы на другой высоте ({(placed.Z - origin.Z) * 304.8:+0;-0} мм)";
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
                // сбой внутри Revit на одной отметке откатывал весь вид (07.12.2026, листы 72–73: отметка на стене с прямой
                // выноской — «External component has thrown an exception», фасады СЖм-4 оставались как после отражения целиком):
                // только эта отметка — своя вложенная операция назад, прежняя остаётся
                catch (System.Runtime.InteropServices.SEHException ex)
                {
                    if (st.HasStarted() && !st.HasEnded()) st.RollBack();
                    why = "сбой Revit — " + ex.Message.Split('\n')[0].Trim();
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
            var unread = new List<string>();
            foreach (var r in s.References)
            {
                try
                {
                    refs.Append(Reference.ParseFromStableRepresentation(_doc, r));
                }
                catch (Autodesk.Revit.Exceptions.ApplicationException)
                {
                    lost++;
                    unread.Add(r);
                }
            }
            if (refs.Size < 2)
            {
                _report.Add(view, s.Id, name, why + " — не восстановлен: элементов, к которым он был привязан, почти не осталось");
                return;
            }
            var origin = Datums(refs, out var refsTotal) * 2 > refsTotal ? Keep(view, state, s.LinePoint ?? s.Origin) : Put(view, state, s.LinePoint ?? s.Origin);
            var direction = MapVector(s.Direction).Normalize();
            var line = Line.CreateBound(origin - direction, origin + direction);
            var type = _doc.GetElement(s.TypeId) as DimensionType;
            var built = "";
            var created = Build(view, line, ref refs, type, ref built, s.Values);
            // ссылки, которых после отражения нет (лист 23: грань стержня набора с другим номером), — соседние варианты,
            // если встают на место из «до»
            foreach (var u in unread)
            {
                if (created == null || _safe || Off("unread")) break;
                var tried = 0;
                var lostBefore = lost;
                var colon = u.IndexOf(':');
                Element owner = null;
                try { owner = colon > 0 ? _doc.GetElement(u.Substring(0, colon)) : null; }
                catch (Autodesk.Revit.Exceptions.ApplicationException) { }
                foreach (var cr in Checked(view, owner, StringCandidates(u), false, false).Take(120))
                {
                    tried++;
                    var trial = new ReferenceArray();
                    foreach (Reference r in refs) trial.Append(r);
                    trial.Append(cr);
                    Dimension next = null;
                    using (var st = new SubTransaction(_doc))
                    {
                        st.Start();
                        try { next = Create(view, line, trial, type); }
                        catch (Autodesk.Revit.Exceptions.ApplicationException) { next = null; }
                        if (next != null && next.References.Size > created.References.Size &&
                            Score(Values(next), s.Values) > Score(Values(created), s.Values) && Zeros(next) <= Zeros(s.Values))
                            st.Commit();
                        else
                        {
                            st.RollBack();
                            next = null;
                        }
                    }
                    if (next == null) continue;
                    _doc.Delete(created.Id);
                    created = next;
                    refs = trial;
                    lost--;
                    built += "; не найденная ссылка заменена соседней";
                    break;
                }
                if (lost == lostBefore)
                    _report.Debug.Add($"размер | {view.Name} | {RevitCompat.Value(s.Id)} | ссылка не прочитана: {u}; вариантов прочитано {tried}");
            }
            if (created != null && lost == 0 && !_safe && !Off("remeasure") && !SameValues(created, s))
            {
                var fixedRefs = Remeasure(view, line, created, s, out var measured);
                _report.Debug.Add($"размер | {view.Name} | {RevitCompat.Value(s.Id)} | перестроен{built}: {measured}" +
                                  $" (ссылок {refs.Size} → {created.References.Size}{Lost(refs, created)})");
                if (fixedRefs != null)
                {
                    _doc.Delete(created.Id);
                    created = Build(view, line, ref fixedRefs, type, ref built, s.Values);
                    refs = fixedRefs;
                }
            }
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
            PairTexts(created, s);
            _newDims[created.Id] = s;
            _newDimViews[created.Id] = state;
            // прежние ссылки на грани стержней после отражения — на другие грани (25.11.2026)
            var rebuilt = created;
            created = RebarFaces(view, state, created, s);
            // надписи — по оригиналу и у перестроенного здесь (у перестроенного по граням стержней — в RebarFaces): лист 37,
            // 02.12.2026 — «300» и «500» цепочки 7480439 Revit ставил на выноски поверх «3500», до отражения — на линии
            if (created.Id == rebuilt.Id)
            {
                var placed = SnapshotTexts(view, state, created, s);
                _report.Debug.Add($"размер | {view.Name} | {RevitCompat.Value(s.Id)} | перестроен{built}, новый {RevitCompat.Value(created.Id)}; " +
                                  (placed >= 0 ? $"надписи по оригиналу: {placed}" : "надписи — как поставил Revit (сегменты не сошлись с оригиналом)"));
            }
            _report.DimensionsRebuilt++;
            if (lost > 0)
                _report.Add(view, created.Id, "размер " + RevitCompat.Value(created.Id),
                            "построен заново без " + lost + " ссылок: элементов больше нет");
            // и перестроенный — сверка значений (проверка 30.11.2026: перестроенный с другими значениями молчал)
            else CheckValues(view, created, s, false);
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
            _sideSwap.Clear();
            if (state.Model == null || state.Anchor == null || state.Right == null || state.Up == null) return;
            var votes = new List<Tuple<ElementId, int, int, bool>>();
            // все снаружи чертежа, и по осям тоже, — для обмена сторонами (SideSwap)
            var all = new List<Tuple<ElementId, int, int, bool>>();
            foreach (var s in state.Dimensions)
            {
                if (!(_doc.GetElement(s.Id) is Dimension dim) || s.Direction == null) continue;
                var keep = Decide(view, state, dim, s, out var datum);
                if (keep == null) continue;
                var side = SideBefore(state, s.LinePoint ?? s.Origin);
                if (side < 0) continue;
                var axis = Math.Abs(s.Direction.DotProduct(state.Up)) > 0.9 ? 1 : Math.Abs(s.Direction.DotProduct(state.Right)) > 0.9 ? 0 : -1;
                if (axis < 0) continue;
                all.Add(Tuple.Create(s.Id, side, axis, keep.Value));
                if (!datum) votes.Add(Tuple.Create(s.Id, side, axis, keep.Value));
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
            SideSwap(view, all);
        }

        // размеры, оставленные бы как на листе, которые уходят на отражённую сторону: на их сторону пришли отражённые с другой
        private readonly HashSet<ElementId> _sideSwap = new HashSet<ElementId>();

        /// <summary>
        /// Обмен сторонами на разрезе, который не разворачивался (чертёж отражён слева направо): на сторону, где цепочки
        /// остаются как на листе, приходят отражённые с другой стороны — тогда и оставленные уходят на отражённую сторону, вместе
        /// с элементами (07.12.2026, лист 49, развёртки СЖм-1: шаги арматуры справа отразились влево, а цепочки «3000 / 2800 /
        /// 200…» по перекрытиям и уровням возвращались влево «как на листе» — на них; отметки «+43,540» уже были справа).
        /// Сторону, куда никто не пришёл, не трогать (листы 5, 6, 41: цепочка «1500 / 1400 / 100» — как на листе, справа знак
        /// уровня).
        /// </summary>
        private void SideSwap(View view, List<Tuple<ElementId, int, int, bool>> all)
        {
            if (!DatumsFollow(view)) return;
            bool Keep(Tuple<ElementId, int, int, bool> x) => _sideKeep.TryGetValue(x.Item1, out var k) ? k : x.Item4;
            int Opposite(int side) => side ^ 1;
            foreach (var group in all.GroupBy(x => x.Item3))
                foreach (var side in group.Select(x => x.Item2).Distinct().ToList())
                {
                    var kept = group.Where(x => x.Item2 == side && Keep(x)).ToList();
                    var incoming = group.Count(x => x.Item2 == Opposite(side) && !Keep(x));
                    if (kept.Count == 0 || incoming == 0) continue;
                    foreach (var x in kept) _sideSwap.Add(x.Item1);
                    _report.Debug.Add($"обмен сторонами | {view.Name} | сторона {side}, {(group.Key == 1 ? "вертикальные" : "горизонтальные")} | " +
                                      $"как на листе {kept.Count}, с другой стороны пришло отражённых {incoming} — оставленные тоже отражены");
                }
        }

        /// <summary>
        /// Разрез, который не разворачивался обратно: чертёж на нём отражён слева направо вместе с моделью (SideSwap). Планы,
        /// фасады, развёрнутые виды и сечения сверху вниз — нет.
        /// </summary>
        private bool DatumsFollow(View view) =>
            _turn == null && view is ViewSection && view.ViewType != ViewType.Elevation && Math.Abs(view.ViewDirection.Z) < 0.5;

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
            var reachMirrored = Reach(view, dim, across, MirroredLine(s, line, Across), out var counted);
            var reachKept = Reach(view, dim, across, line.Origin + shift, out _);
            var both = counted * 2 > total && reachMirrored * mm < 0.5 && reachKept * mm < 0.5;
            var closer = !both && outside && counted * 2 > total && reachKept * mm <= reachMirrored * mm + 0.5;
            return both || closer;
        }

        /// <summary>
        /// Надписи размера, который отразил Revit (не перестроен), — по общему правилу SnapshotTexts (27.11.2026: вынесенные числа
        /// вертикальных размеров уходили на другую сторону линии — на стержни, линии модели и обрыва). Перестроенный размер (его
        /// надписи уже записаны) — не трогать.
        /// </summary>
        private string RevitTexts(View view, ViewState state, Dimension dim, DimensionState s)
        {
            if (_placed.Any(p => p.Dim.Equals(dim.Id))) return "";
            try
            {
                var n = SnapshotTexts(view, state, dim, s, true);
                return n > 0 ? $"; надписей по оригиналу {n}" : "";
            }
            catch (Exception ex)
            {
                // разбор и надписи никогда не роняют вид (25.11.2026)
                return "; надписи не разобраны — " + ex.Message.Split('\n')[0];
            }
        }

        /// <summary>
        /// Одиночный размер по стержню, отражённый вместе с элементами: Revit пишет число всегда с одной стороны линии («над»),
        /// а стержень после отражения оказался с той же стороны — число легло на стержень (08.12.2026, планы Пм 264–306, лист 270:
        /// «940», «1190», «1110» — линия в 2 мм от стержня, до отражения число было с другой стороны от него). Линия — на меньший
        /// из двух сдвигов: за стержень (число — снаружи) или от стержня (число — между линией и стержнем); больше 10 мм — не трогать.
        /// Только новое налезание: до отражения (то же с другой стороны линии) число стержень не задевало.
        /// </summary>
        private string TextOffBar(View view, Dimension dim, double mm)
        {
            if (Off("text-off-bar")) return "";
            try
            {
                if (dim.NumberOfSegments > 1 || !(dim.Curve is Line line)) return "";
                _doc.Regenerate();
                line = dim.Curve as Line;
                // число по формуле «РВ», ординатный размер — места надписи нет (Revit бросает исключение)
                XYZ tp;
                try { tp = dim.TextPosition; }
                catch (Autodesk.Revit.Exceptions.ApplicationException) { return ""; }
                if (line == null || tp == null) return "";
                var across = view.ViewDirection.CrossProduct(line.Direction);
                if (across.GetLength() <= Eps) return "";
                across = across.Normalize();
                // сторона числа — по месту надписи; на линии (вынесено вдоль) — не понять
                var side = (tp - line.Origin).DotProduct(across) * mm;
                if (Math.Abs(side) < 0.05) return "";
                var sign = Math.Sign(side);
                var type = _doc.GetElement(dim.GetTypeId());
                var size = Snapshot.TextSizeOf(type);
                var gap = 0.5;
                try
                {
                    var p = type?.get_Parameter(BuiltInParameter.TEXT_DIST_TO_LINE);
                    if (p != null && p.HasValue) gap = p.AsDouble() * 304.8;
                }
                catch (Autodesk.Revit.Exceptions.ApplicationException) { /* нет параметра — 0,5 мм */ }
                // полоса числа от линии (в сторону числа, мм листа)
                double lo = gap, hi = gap + size;
                // видимые стержни размера — поперёк линии, от линии, в сторону числа
                var bars = new List<double>();
                foreach (Reference r in dim.References)
                {
                    if (!(_doc.GetElement(r.ElementId) is Autodesk.Revit.DB.Structure.Rebar rebar)) continue;
                    // видимые стержни набора — телами (лист 270: по телу на стержень); стержень вдоль линии размера — тело
                    // длинное вдоль и тонкое поперёк (меньше 1 мм листа), его место — середина поперёк
                    List<GeometryObject> parts;
                    try { parts = ((System.Collections.IEnumerable)rebar.GetFullGeometryForView(view)).OfType<GeometryObject>().ToList(); }
                    catch (Autodesk.Revit.Exceptions.ApplicationException) { continue; }
                    foreach (var solid in parts.OfType<Solid>())
                    {
                        double a0 = double.MaxValue, a1 = double.MinValue, c0 = double.MaxValue, c1 = double.MinValue;
                        foreach (Edge edge in solid.Edges)
                            foreach (var pt in edge.Tessellate())
                            {
                                var v = pt - line.Origin;
                                var a = v.DotProduct(line.Direction) * mm;
                                var c = v.DotProduct(across) * mm;
                                a0 = Math.Min(a0, a); a1 = Math.Max(a1, a);
                                c0 = Math.Min(c0, c); c1 = Math.Max(c1, c);
                            }
                        if (a1 - a0 < 3 || c1 - c0 > 1) continue;
                        bars.Add((c0 + c1) / 2 * sign);
                    }
                }
                if (bars.Count == 0) return "";
                const double tol = 0.2;
                bool Hits(double from, double to) => bars.Any(b => b > from - tol && b < to + tol);
                // налезает сейчас, а до отражения (то же с другой стороны линии) — нет
                if (!Hits(lo, hi) || bars.Any(b => -b > lo - tol && -b < hi + tol)) return "";
                // за стержни: линия выше всех стержней в полосе числа на прежний промежуток (не меньше 1 мм)
                var hit = bars.Where(b => b > lo - tol && b < hi + tol).ToList();
                var near = bars.Where(b => b > -tol).DefaultIfEmpty(0).Min();
                var space = Math.Max(1.0, Math.Abs(near));
                var beyond = bars.Where(b => b > -tol).Max() + space;
                // от стержней: верх числа ниже ближнего стержня на 0,5 мм
                var away = near - hi - 0.5;
                var move = Math.Abs(beyond) <= Math.Abs(away) ? beyond : away;
                // проверка: на новом месте число стержни не задевает
                var shifted = bars.Select(b => b - move).ToList();
                if (shifted.Any(b => b > lo - tol && b < hi + tol))
                    return $"; число легло на стержень (стержней в полосе числа {hit.Count}) — места рядом нет, не тронуто";
                if (Math.Abs(move) > 10)
                    return $"; число легло на стержень — сдвиг {Math.Abs(move):0.#} мм листа велик, не тронуто";
                var who = MultiOwner(view, dim) ?? (Element)dim;
                var wasPinned = who.Pinned;
                if (wasPinned) who.Pinned = false;
                MoveOwned(who, across * (sign * move / mm));
                if (wasPinned) who.Pinned = true;
                return $"; число легло на стержень — линия сдвинута на {move:0.#} мм листа ({(move > 0 ? "за стержень" : "от стержня")})";
            }
            catch (Exception ex)
            {
                // разбор и сдвиг никогда не роняют вид
                return "; число у стержня не проверено — " + ex.Message.Split('\n')[0];
            }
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
                _report.Debug.Add(head + "на месте" + RevitTexts(view, state, dim, s));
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
                    var reachMirrored = Reach(view, dim, across, MirroredLine(s, line, Across), out var counted);
                    var reachKept = Reach(view, dim, across, line.Origin + shift, out _);
                    info += $"; до элементов: отражённый {reachMirrored * mm:0.#} мм, как на листе {reachKept * mm:0.#} мм (понято ссылок {counted} из {total})";
                    both = counted * 2 > total && reachMirrored * mm < 0.5 && reachKept * mm < 0.5;
                    closer = !both && outside && counted * 2 > total && reachKept * mm <= reachMirrored * mm + 0.5;
                }
            }
            // цепочки с одной стороны чертежа — заодно (25.11.2026, лист 16 Фм-1: из пяти вертикальных цепочек две остались, три
            // отразились — левая «50 / 100x13» пришла на оставшиеся слева «1400»): решение ряда — по большинству (SideVotes)
            var own = !(datums * 2 <= total && !both && !closer);
            if (_sheet)
            {
                // развёрнутое обратно сечение — всё как на листе до отражения (01.12.2026, сечение 1-1 листа 29)
                if (!own) info += "; сечение развёрнуто обратно — как на листе";
                own = true;
                both = closer = false;
            }
            if (!_sheet && _sideKeep.TryGetValue(s.Id, out var rowKeep) && rowKeep != own)
            {
                info += rowKeep ? "; ряд с этой стороны чертежа — как на листе (большинство)" : "; ряд с этой стороны чертежа отражён (большинство)";
                own = rowKeep;
                both = closer = false;
            }
            // на эту сторону пришли отражённые цепочки с другой (SideSwap, 07.12.2026, лист 49) — вместе с элементами
            if (own && _sideSwap.Contains(s.Id))
            {
                info += "; на эту сторону пришли отражённые с другой — вместе с элементами";
                own = false;
                both = closer = false;
            }
            if (!own)
            {
                _report.DimensionsMirrored++;
                _mirroredDims.Add(dim.Id);
                // надписи — по общему правилу, до сдвига линии (сдвиг перенесёт и их, записи догонит Match)
                info += RevitTexts(view, state, dim, s);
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
                        MoveOwned(who, mirrored);
                        if (wasPinned) who.Pinned = true;
                        info += $"; линия Revit не в отражённом месте — сдвинута на {mirrored.GetLength() * mm:0.#} мм листа";
                        if (dim.Curve is Line moved) line = moved;
                    }
                }
                info += TextOffBar(view, dim, mm);
                _report.Debug.Add(head + info + " — отражён вместе с элементами");
                return;
            }
            // размер аннотации нескольких стержней («100 / 200×9», 19.11.2026) принадлежит ей — Revit ставит его обратно;
            // двигать аннотацию (вместе с размером и маркой)
            var owner = MultiOwner(view, dim);
            var moving = owner ?? (Element)dim;
            var pinned = moving.Pinned;
            if (pinned) moving.Pinned = false;
            MoveOwned(moving, shift);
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
                MoveOwned(moving, rest);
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
            // записи этого размера дальше ведёт KeepTexts (перестроенный «как на листе» записан и SnapshotTexts)
            _placed.RemoveAll(p => p.Dim.Equals(dim.Id));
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
                    // для сверки в конце вида и после сохранения (проверка 27.11.2026: надписи размеров «как на листе» никто не держал);
                    // не двигавшаяся человеком до отражения (точка у линии, до 0,6 мм листа) — на обычное место, если уйдёт
                    var record = dim.NumberOfSegments > 0
                        ? new PlacedText { Dim = dim.Id, Index = best, Target = current, Origin = n.Origin, Default = d.GetLength() * mm < 0.6 }
                        : null;
                    if (record != null) _placed.Add(record);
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
                    if (record != null)
                    {
                        record.Target = want;
                        record.Default = false;
                    }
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
            // ряд марок вплотную («1; 2») — одним сдвигом на весь ряд, по габариту ряда (проверка 30.11.2026, лист 31: марки ряда
            // отодвигались от размеров по одной в одну точку — «1;2» стало «12»); марка ряда без выноски — ряд не трогать
            var members = new List<IndependentTag> { tag };
            if (_rowOf.TryGetValue(s.Id, out var rowKey))
            {
                if (!_rowsCleared.Add(rowKey)) return;
                members = _rowOf.Where(kv => kv.Value == rowKey).Select(kv => _doc.GetElement(kv.Key) as IndependentTag).ToList();
                if (members.Any(m => m == null || !m.HasLeader || m.OwnerViewId != view.Id)) return;
            }
            var a = state.Anchor;
            // габарит чертежа относительно якоря (до отражения; после — тот же: чертёж отражён вокруг якоря)
            double x0 = state.Model[0] - a.DotProduct(state.Right), x1 = state.Model[1] - a.DotProduct(state.Right);
            double y0 = state.Model[2] - a.DotProduct(state.Up), y1 = state.Model[3] - a.DotProduct(state.Up);
            var scale = Math.Max(1, view.Scale);
            var mmFt = scale / 304.8;
            // голова и половины марки (по ширине и по высоте) — у каждой марки ряда; ряд — по общему габариту
            double xLo = double.MaxValue, xHi = double.MinValue, yLo = double.MaxValue, yHi = double.MinValue;
            var texts = new List<string>();
            foreach (var m in members)
            {
                var relM = m.TagHeadPosition - Map(a);
                var mx = relM.DotProduct(view.RightDirection);
                var my = relM.DotProduct(view.UpDirection);
                // ширина текста марки — по числу знаков, 2,5 мм шрифт
                var mText = m.TagText ?? "";
                var mWidth = mText.Split('\n').Max(l => l.Length) * 0.7 * 2.5;
                var mHalf = (Math.Max(1, mText.Split('\n').Length) * 3.5 / 2 + 1) * mmFt;
                var mTw = (mWidth / 2 + 1) * mmFt;
                xLo = Math.Min(xLo, mx - mTw);
                xHi = Math.Max(xHi, mx + mTw);
                yLo = Math.Min(yLo, my - mHalf);
                yHi = Math.Max(yHi, my + mHalf);
                texts.Add(mText.Replace("\n", " "));
            }
            var hx = (xLo + xHi) / 2;
            var hy = (yLo + yHi) / 2;
            var text = string.Join(" ", texts);
            double move = 0;
            XYZ dir = null;
            var left = _kept.Where(k => k.Key && k.Value < x0).Select(k => k.Value).ToList();
            var right = _kept.Where(k => k.Key && k.Value > x1).Select(k => k.Value).ToList();
            var below = _kept.Where(k => !k.Key && k.Value < y0).Select(k => k.Value).ToList();
            var above = _kept.Where(k => !k.Key && k.Value > y1).Select(k => k.Value).ToList();
            // 19.11.2026, лист 7 Фм-1: марка «1» снизу плана ушла за цепочку по осям — в кружки осей, выноска через «4900».
            // Теперь: марка не ложится на полосу размеров — не трогать; ложится — сначала между чертежом и размерами, если там
            // хватает места, и только иначе — за размеры. Полоса размеров — их линии плюс текст (4 мм листа к чертежу) и 1 мм
            var half = (yHi - yLo) / 2;
            var tw = (xHi - xLo) / 2;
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
            // за размеры — далеко от элемента, к кружкам осей соседнего вида (07.12.2026, листы 86–88, 95–97: «Ск10», «Х16» у торца
            // стены на сечениях — на 25–30 мм вправо за цепочку «200 / 300»). Сначала — прежнее место на листе: размеры там же,
            // как на листе, и до отражения марка на них не ложилась; на нём не ложится ни на одну полосу размеров — туда
            if (how == "за размеры снаружи чертежа" && s.Head != null)
            {
                var back = Keep(view, state, s.Head) - tag.TagHeadPosition;
                double bx = hx + back.DotProduct(view.RightDirection), by = hy + back.DotProduct(view.UpDirection);
                bool Clash(double h, List<double> dims, double size)
                {
                    if (dims.Count == 0) return false;
                    var lo = dims.Min() - 5 * mmFt;
                    var hi = dims.Max() + 5 * mmFt;
                    return h + size > lo && h - size < hi;
                }
                // элемент уехал с отражением на другой конец (горизонтальные сечения стен: стержень — у другого торца), а марка
                // встала бы на прежнее место листа — выноска через всё сечение, марки стопкой (08.12.2026, листы 130, 131, 136,
                // 137: «Ск7», «Ск9», «Х8» — назад на 75–135 мм). Прежнее место — только если выноска не длиннее, чем до
                // отражения, больше чем на 10 мм листа; конец выноски не запомнен — только ближе 30 мм листа
                bool nearElement;
                if (s.Ends.Count > 0 && s.Ends[0] != null)
                {
                    var flat = view.ViewDirection;
                    double Len(XYZ p, XYZ q) { var v = q - p; return (v - flat * v.DotProduct(flat)).GetLength(); }
                    var before = Len(s.Head, s.Ends[0]);
                    var after = Len(Keep(view, state, s.Head), Map(s.Ends[0]));
                    nearElement = after <= before + 10 * mmFt;
                }
                else nearElement = back.GetLength() <= 30 * mmFt;
                if (nearElement && back.GetLength() > 0.2 * mmFt && !Clash(bx, left, tw) && !Clash(bx, right, tw) && !Clash(by, below, half) && !Clash(by, above, half))
                {
                    foreach (var m in members) m.TagHeadPosition += back;
                    _report.TagsMoved += members.Count;
                    _report.Debug.Add($"марка | {view.Name} | {RevitCompat.Value(s.Id)}" + (members.Count > 1 ? $" (ряд из {members.Count})" : "") +
                                      $" | «{text}» | легла бы на размеры, за ними — {Math.Abs(move) * 304.8 / scale:0.#} мм; на прежнем месте листа не ложится — туда " +
                                      $"({back.GetLength() * 304.8 / scale:0.#} мм)");
                    return;
                }
            }
            foreach (var m in members) m.TagHeadPosition += dir * move;
            _report.TagsMoved += members.Count;
            _report.Debug.Add($"марка | {view.Name} | {RevitCompat.Value(s.Id)}" + (members.Count > 1 ? $" (ряд из {members.Count})" : "") +
                              $" | «{text}» | {how} — на {Math.Abs(move) * 304.8 / scale:0.#} мм листа");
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

        /// <summary>
        /// Точка отражённой размерной линии: отражённое место прежней линии (туда её и ставит Place), а не место, где её оставил
        /// Revit. 03.12.2026, лист 42: цепочка «3275 / 3250 / 3175…» по стенам СЖм-8, 9, 11, 13 — Revit оставил линию внизу в
        /// 9 мм от прежней, «отражённый до элементов» мерился оттуда (178 мм против 169) — цепочка осталась внизу, а её стены
        /// ушли наверх (разработчик: «размеры за стенами идут»).
        /// </summary>
        private XYZ MirroredLine(DimensionState s, Line line, Func<XYZ, XYZ> across)
        {
            if (s.LinePoint == null) return line.Origin;
            return line.Origin + across(Map(s.LinePoint) - line.Origin);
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
                else if (e is Autodesk.Revit.DB.Structure.Rebar rebar)
                {
                    // грань стержня: по ссылке Revit геометрию не отдаёт (прогон 26.11 11:23 — понято 1 размер из 47) — та же
                    // ссылка в геометрии стержня на этом виде
                    Collect(RebarObject(rebar, view, r), points);
                }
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

        /// <summary>Грань или ребро стержня с той же ссылкой — в геометрии стержня на виде; нет — по ссылке; null.</summary>
        private GeometryObject RebarObject(Autodesk.Revit.DB.Structure.Rebar rebar, View view, Reference r)
        {
            string key;
            try { key = r.ConvertToStableRepresentation(_doc); }
            catch (Autodesk.Revit.Exceptions.ApplicationException) { return null; }
            GeometryObject found = null;
            void Walk(GeometryElement ge)
            {
                if (ge == null) return;
                foreach (var g in ge)
                {
                    if (found != null) return;
                    switch (g)
                    {
                        case Solid solid:
                            foreach (Face f in solid.Faces)
                                if (Same(f.Reference)) { found = f; return; }
                            foreach (Edge edge in solid.Edges)
                                if (Same(edge.Reference)) { found = edge; return; }
                            break;
                        case Curve c when Same(c.Reference):
                            found = c;
                            return;
                        case GeometryInstance gi:
                            Walk(gi.GetInstanceGeometry());
                            break;
                    }
                }
            }
            bool Same(Reference x)
            {
                if (x == null) return false;
                try { return x.ConvertToStableRepresentation(_doc) == key; }
                catch (Autodesk.Revit.Exceptions.ApplicationException) { return false; }
            }
            try
            {
                Walk(rebar.get_Geometry(new Options { View = view, ComputeReferences = true, IncludeNonVisibleObjects = true }));
            }
            catch (Autodesk.Revit.Exceptions.ApplicationException)
            {
                // геометрии на виде нет — по ссылке
            }
            if (found != null) return found;
            try { return rebar.GetGeometryObjectFromReference(r); }
            catch (Autodesk.Revit.Exceptions.ApplicationException) { return null; }
        }

        /// <summary>Для разбора: что прочитано по ссылке — вид геометрии и размах вдоль линии размера, мм.</summary>
        private string Explain(View view, Reference r, XYZ d)
        {
            try
            {
                var e = _doc.GetElement(r.ElementId);
                var code = r.ConvertToStableRepresentation(_doc);
                code = code.Substring(Math.Max(0, code.IndexOf(':')));
                var g = e is Autodesk.Revit.DB.Structure.Rebar rb ? RebarObject(rb, view, r) : e?.GetGeometryObjectFromReference(r);
                var span = Span(view, r, d);
                return $"{e?.Category?.Name ?? "—"} {RevitCompat.Value(r.ElementId)}{code}: {g?.GetType().Name ?? "геометрии нет"}" +
                       (span == null ? "" : $", размах {(span[1] - span[0]) * 304.8:0.#} мм");
            }
            catch (Autodesk.Revit.Exceptions.ApplicationException ex)
            {
                return "ссылка не прочитана — " + ex.Message.Split('\n')[0];
            }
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
        private void CheckValues(View view, Dimension dim, DimensionState s, bool order = true)
        {
            if (s.Values.Count == 0) return;
            if (!SameValues(dim, s))
            {
                _report.DimensionsChanged++;
                _report.Add(view, dim.Id, "размер " + RevitCompat.Value(dim.Id), "значения изменились: было " + Mm(s.Values) + ", стало " + Mm(Values(dim)));
                return;
            }
            // те же значения, но в другом порядке (и не в обратном) — после отражения размер взял другую грань стержня:
            // «40 / 60 / 60 / 40» → «60 / 40 / 40 / 60» (проверка 30.11.2026: сверка по сортированным значениям этого не видела);
            // только строка итога. У перестроенного размера Revit нумерует сегменты по-своему — там порядок не сверяется
            var now = Values(dim);
            if (!order || now.Count < 3 || InOrder(s.Values, now) || InOrder(s.Values, Enumerable.Reverse(now).ToList())) return;
            _report.DimensionsChanged++;
            _report.Add(view, dim.Id, "размер " + RevitCompat.Value(dim.Id), "значения переставлены: было " + Mm(s.Values) + ", стало " + Mm(now) +
                                                                            " — вероятно, ссылка ушла на другую грань стержня, проверьте");
        }

        private static bool InOrder(List<double> a, List<double> b)
        {
            const double tolerance = 0.5 / 304.8;
            return a.Count == b.Count && a.Zip(b, (x, y) => Math.Abs(x - y)).All(d => d < tolerance);
        }

        private static List<double> Values(Dimension dim)
        {
            var now = new List<double>();
            if (dim.NumberOfSegments == 0) { if (dim.Value.HasValue) now.Add(dim.Value.Value); }
            else foreach (DimensionSegment seg in dim.Segments) if (seg.Value.HasValue) now.Add(seg.Value.Value);
            return now;
        }

        // полмиллиметра
        private static bool SameValues(Dimension dim, DimensionState s, double mm = 0.5)
        {
            var a = s.Values.OrderBy(v => v).ToList();
            var b = Values(dim).OrderBy(v => v).ToList();
            var tolerance = mm / 304.8;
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
        /// стержня»; лист 14 Фм-1: «90 *» стало «112 *»): грани стержня Revit нумерует по собственным направлениям стержня, и
        /// отражение меняет их местами. Общее правило (26.11.2026, вместо угадывания кодов): границы сегментов должны встать
        /// туда, куда отразились границы до отражения (Targets); где каждая ссылка сейчас — по её геометрии (Position); ссылка
        /// на стержень не на своём месте — на ту грань того же стержня (OtherFace, Variants), что стоит на нужном месте. Если
        /// геометрия граней не читается — прежний способ: другая грань пары (OtherFace). Размер — заново на той же линии,
        /// значения сошлись — вместо прежнего; тексты и надписи сегментов — по оригиналу, сегменты в парах по месту.
        /// </summary>
        private Dimension RebarFaces(View view, ViewState state, Dimension dim, DimensionState s)
        {
            if (_safe || s.Values.Count == 0 || SameValues(dim, s) || !(dim.Curve is Line line)) return dim;
            var head = $"грани стержней | {view.Name} | {RevitCompat.Value(dim.Id)} | {Mm(s.Values)} | ";
            var was = Mm(Values(dim));
            var d = line.Direction;
            var list = new List<Reference>();
            foreach (Reference r in dim.References) list.Add(r);
            var refs = new ReferenceArray();
            var replaced = 0;
            var how = "";
            try
            {
                var targets = Targets(s, d);
                var positions = list.Select(r => Position(view, r, d)).ToList();
                // геометрия ссылок понята, если каждая ссылка — на одной из нынешних границ сегментов
                var bounds = Bounds(dim, d);
                var understood = targets != null && positions.All(p => p.HasValue) &&
                                 positions.All(p => bounds.Any(b => Math.Abs(b - p.Value) < Tol));
                if (understood)
                {
                    var match = SheetLayout.MatchBoundaries(positions.Select(p => p.Value).ToList(), targets, Tol);
                    for (var i = 0; i < list.Count; i++)
                    {
                        if (match[i] < 0)
                        {
                            refs.Append(list[i]);
                            continue;
                        }
                        var stable = list[i].ConvertToStableRepresentation(_doc);
                        Reference chosen = null;
                        foreach (var c in new[] { OtherFace(stable) }.Concat(Variants(stable)).Where(c => c != null).Distinct())
                        {
                            Reference cr;
                            try { cr = Reference.ParseFromStableRepresentation(_doc, c); }
                            catch (Autodesk.Revit.Exceptions.ApplicationException) { continue; }
                            var cp = Position(view, cr, d);
                            if (cp.HasValue && Math.Abs(cp.Value - targets[match[i]]) < Tol)
                            {
                                chosen = cr;
                                break;
                            }
                        }
                        refs.Append(chosen ?? list[i]);
                        if (chosen != null) replaced++;
                    }
                    how = $"по геометрии: граней не на месте {match.Count(m => m >= 0)}, найдено нужных {replaced}";
                }
                if (replaced == 0)
                {
                    // геометрия не понята или нужных граней не нашлось — другая грань пары (как до 26.11)
                    refs = new ReferenceArray();
                    foreach (var r in list)
                    {
                        var other = OtherFace(r.ConvertToStableRepresentation(_doc));
                        if (other == null) { refs.Append(r); continue; }
                        refs.Append(Reference.ParseFromStableRepresentation(_doc, other));
                        replaced++;
                    }
                    how = (how.Length > 0 ? how + "; " : understood ? "" : "геометрия граней не понята; ") + $"другая грань пары: {replaced}";
                    if (!understood)
                        _report.Debug.Add(head + "ссылки: " + string.Join(" | ", list.Select(x => Explain(view, x, d))));
                }
            }
            catch (Autodesk.Revit.Exceptions.ApplicationException ex)
            {
                _report.Debug.Add(head + "ссылки не прочитать — " + ex.Message.Split('\n')[0]);
                return dim;
            }
            if (replaced == 0)
            {
                _report.Debug.Add(head + $"стало {was}; {how} — не перестроен");
                return dim;
            }
            using (var st = new SubTransaction(_doc))
            {
                try
                {
                    st.Start();
                    var o = line.Origin;
                    // Revit не взял ссылку (25.11.2026, лист 14: 64 → 63, без «200» у оси) — Build берёт её заново
                    var created = Build(view, Line.CreateBound(o - d, o + d), ref refs, dim.DimensionType, ref how, s.Values);
                    if (created != null && !SameValues(created, s))
                    {
                        var fixedRefs = Remeasure(view, Line.CreateBound(o - d, o + d), created, s, out var measured);
                        how += "; " + measured;
                        if (fixedRefs != null)
                        {
                            _doc.Delete(created.Id);
                            created = Build(view, Line.CreateBound(o - d, o + d), ref fixedRefs, dim.DimensionType, ref how, s.Values);
                            refs = fixedRefs;
                        }
                    }
                    // до 1,5 мм — если ссылки исправлены замером (лист 188, СЖм-19 8-8: линия детализации после отражения на 1 мм
                    // ближе к грани — «40 / 170 / 40» вместо «40 / 169 / 41»; оставленный был «209 / 1 / 40»)
                    var near = created != null && how.Contains("замером исправлено") && SameValues(created, s, 1.5);
                    if (near) how += "; значения до 1,5 мм от прежних";
                    if (created == null || !SameValues(created, s) && !near)
                    {
                        var got = created == null ? "не построен" : Mm(Values(created)) + $" (ссылок {refs.Size} → {created.References.Size}" +
                                  Lost(refs, created) + ")";
                        st.RollBack();
                        _report.Debug.Add(head + $"стало {was}; {how} — {got}, значения не сошлись, оставлен");
                        return dim;
                    }
                    PairTexts(created, s);
                    var placed = SnapshotTexts(view, state, created, s);
                    var deleted = DeleteOld(view, dim, dim.Id);
                    if (deleted != null)
                    {
                        st.RollBack();
                        // откат убрал и новый размер — его надписи не держать (номер Revit может отдать другому)
                        _placed.RemoveAll(p => _doc.GetElement(p.Dim) == null);
                        _report.Debug.Add(head + $"прежний не удалить ({deleted}) — оставлен");
                        return dim;
                    }
                    st.Commit();
                    _newDims[created.Id] = s;
                    _newDimViews[created.Id] = state;
                    _report.DimensionsRebuilt++;
                    _report.Debug.Add(head + $"стало {was}; {how} — значения как до отражения, новый {RevitCompat.Value(created.Id)}; " +
                                      (placed >= 0 ? $"надписи по оригиналу: {placed}" : "надписи — как поставил Revit (оригинал не запомнен)"));
                    return created;
                }
                catch (Autodesk.Revit.Exceptions.ApplicationException ex)
                {
                    if (st.HasStarted() && !st.HasEnded()) st.RollBack();
                    _placed.RemoveAll(p => _doc.GetElement(p.Dim) == null);
                    _report.Debug.Add(head + "не перестроен — " + ex.Message.Split('\n')[0]);
                    return _doc.GetElement(dim.Id) as Dimension ?? dim;
                }
            }
        }

        // совпадение мест вдоль размера — 1 мм модели
        private const double Tol = 1 / 304.8;

        /// <summary>Границы сегментов до отражения, отражённые, — вдоль нынешней линии (d); не запомнены — null.</summary>
        private List<double> Targets(DimensionState s, XYZ d)
        {
            if (s.Direction == null || s.Texts.Count == 0 || s.Texts.Count != s.Values.Count || s.Texts.Any(t => t.Origin == null)) return null;
            var all = new List<double>();
            for (var i = 0; i < s.Texts.Count; i++)
            {
                var half = s.Direction * (s.Values[i] / 2);
                all.Add(Map(s.Texts[i].Origin - half).DotProduct(d));
                all.Add(Map(s.Texts[i].Origin + half).DotProduct(d));
            }
            var result = new List<double>();
            foreach (var v in all.OrderBy(v => v))
                if (result.Count == 0 || Math.Abs(v - result[result.Count - 1]) > Tol) result.Add(v);
            return result;
        }

        /// <summary>Нынешние границы сегментов размера вдоль d.</summary>
        private static List<double> Bounds(Dimension dim, XYZ d)
        {
            var result = new List<double>();
            if (dim.NumberOfSegments == 0)
            {
                var half = (dim.Value ?? 0) / 2;
                result.Add(dim.Origin.DotProduct(d) - half);
                result.Add(dim.Origin.DotProduct(d) + half);
                return result;
            }
            foreach (DimensionSegment seg in dim.Segments)
            {
                var half = (seg.Value ?? 0) / 2;
                result.Add(seg.Origin.DotProduct(d) - half);
                result.Add(seg.Origin.DotProduct(d) + half);
            }
            return result;
        }

        /// <summary>Где ссылка вдоль d — по её геометрии на виде (середина); не прочитать или не поперёк d — null.</summary>
        private double? Position(View view, Reference r, XYZ d)
        {
            var span = Span(view, r, d);
            if (span == null || span[1] - span[0] > Tol) return null;
            return (span[0] + span[1]) / 2;
        }

        /// <summary>
        /// Надписи сегментов размера — по оригиналу (одно правило для всех размеров: перестроенных и отражённых Revit, 27.11.2026):
        /// середина сегмента + сдвиг надписи от середины сегмента до отражения, вдоль линии — отражённый, поперёк линии — тот же
        /// относительно «верха» текста (текст отражением не переворачивается: вынесенные «50» листа 17 — по-прежнему с другой
        /// стороны линии от «1300»; у вертикальных размеров, отражённых Revit, вынесенные числа «2080», «1020», «1120» листа 14 и
        /// «1070», «910», «1400» листа 17 уходили на стержни и линии). Надпись, которую человек не двигал, — где её ставит Revit.
        /// Пары сегментов — по отражённой середине (порядок сегментов Revit выбирает сам — лист 14, «лесенка»), дальше 1 мм листа
        /// вдоль линии — не пара. Всё записывается для сверки в конце вида и после сохранения. −1 — не запомнено.
        /// revit — размер отражён Revit (не перестроен): надпись двигается, только если она не там (больше 0,3 мм листа).
        /// </summary>
        private int SnapshotTexts(View view, ViewState state, Dimension created, DimensionState s, bool revit = false)
        {
            var segs = new List<DimensionSegment>();
            foreach (DimensionSegment seg in created.Segments) segs.Add(seg);
            if (segs.Count == 0 || segs.Count != s.Texts.Count || s.Texts.Any(t => t.Origin == null || t.Text == null)) return -1;
            if (!(created.Curve is Line line)) return -1;
            // по ряду значений — только у перестроенных; у отражённых Revit — по месту, как было (лист 22: «910» пропадала)
            var byValues = false;
            var pairs = revit
                ? Pairs(segs.Select(g => g.Origin).ToList(), s.Texts.Select(t => Map(t.Origin)).ToList())
                : SegmentPairs(segs, s, out byValues);
            var d = line.Direction.Normalize();
            var upNow = TextUp(d, view.RightDirection, view.UpDirection);
            // осей вида до отражения нет (файл прежней сборки) — «верх» не сравнить: по отражённому сдвигу, как до 27.11
            var axes = state.Right != null && state.Up != null;
            var upWas = axes ? MapVector(TextUp(MapVector(d), state.Right, state.Up)) : upNow;
            var turned = upWas.DotProduct(upNow) < 0;
            var mm = 304.8 / Math.Max(1, view.Scale);
            var vd = view.ViewDirection;
            XYZ Flat(XYZ v) => v - vd * v.DotProduct(vd);
            var moved = 0;
            var kept = 0;
            var defaults = 0;
            var unpaired = 0;
            var withDrawing = 0;
            // допуск «надпись на своём обычном месте» — 0,5 мм листа
            var tol = 0.5 / mm;
            // высота текста и отступ от линии («Смещение текста» типа), мм листа — для вынесенных чисел
            var type = _doc.GetElement(created.GetTypeId());
            var size = Snapshot.TextSizeOf(type);
            var gap = 1.0;
            try
            {
                var p = type?.get_Parameter(BuiltInParameter.TEXT_DIST_TO_LINE);
                if (p != null && p.HasValue) gap = p.AsDouble() * 304.8;
            }
            catch (Autodesk.Revit.Exceptions.ApplicationException)
            {
                // нет параметра — 1 мм
            }
            for (var i = 0; i < segs.Count; i++)
            {
                if (pairs[i] < 0) { unpaired++; continue; }
                var was = s.Texts[pairs[i]];
                if (!byValues && Math.Abs((segs[i].Origin - Map(was.Origin)).DotProduct(d)) * mm > 1) { unpaired++; continue; }
                var off = Map(was.Text) - Map(was.Origin);
                var now = Try(() => segs[i].TextPosition);
                if (now == null) continue;
                // надпись до отражения стояла там, где её ставит Revit (её не двигали), — оставить, где поставил Revit: сдвинутую
                // Revit рисует с выноской (27.11.2026, лист 17: «100x13=1300» с выноской поперёк текста). У перестроенного — как у
                // нового сегмента, у отражённого Revit — точка надписи у линии (до 0,6 мм листа), вдоль — у середины
                var atDefault = revit
                    ? Math.Abs(off.DotProduct(d)) < tol && Math.Abs(off.DotProduct(upWas)) * mm < 0.6
                    : axes && AtDefault(view, state, d, segs[i], off, tol);
                // проверка листа уже перевела её вместе с чертежом (SameDimMirrored) — и при расстановке заново в конце прогона
                if (atDefault && turned && _mirroredDefaults.Contains(DimKey(created.Id, i)))
                {
                    var to = segs[i].Origin + off + upWas * ((2 * gap + size) / mm);
                    try
                    {
                        segs[i].TextPosition = to;
                        _placed.Add(new PlacedText { Dim = created.Id, Index = i, Target = to, Origin = segs[i].Origin });
                        withDrawing++;
                        continue;
                    }
                    catch (Autodesk.Revit.Exceptions.ApplicationException)
                    {
                        // не двигается — как поставил Revit
                    }
                }
                if (atDefault)
                {
                    _placed.Add(new PlacedText { Dim = created.Id, Index = i, Target = now, Origin = segs[i].Origin, Default = true });
                    // при развернувшемся «верхе» — куда встала бы вместе с чертежом: на неё может лечь вынесенное число этого же
                    // размера, отражённое с чертежом (проверка листа, SameDimMirrored)
                    if (turned) _mirrorTo[DimKey(created.Id, i)] = segs[i].Origin + off + upWas * ((2 * gap + size) / mm);
                    defaults++;
                    continue;
                }
                // «верх» текста после отражения развернулся (вертикальные при отражении по ширине, горизонтальные — по высоте) —
                // часть сдвига поперёк линии (в плоскости вида) на другую сторону; иначе — весь отражённый сдвиг как есть
                // Вынесенное число (поперёк линии дальше полутора высот текста или вдоль — дальше высоты, как в DimTextsMirrored) —
                // отражается вместе с чертежом целиком: выноска смотрит к элементам или от них так же, как до отражения
                // (разработчик 07.12.2026: «если были направлены к элементу — к нему же, если от него — от него»; лист 17: «50»
                // стояли справа от цепочки, от стены, а после отражения — справа, к стене). Точка надписи — на линии, текст — с
                // отступом в сторону «верха»: при развернувшемся «верхе» точка сдвигается на высоту текста и два отступа.
                var far = Math.Abs(off.DotProduct(d)) * mm > size || Math.Abs(off.DotProduct(upWas)) * mm > 1.5 * size;
                XYZ target;
                // развёрнутый обратно вид читается как до — вынесенные числа как на листе, по-прежнему (08.12.2026, листы 204–206,
                // 29: «200», «220», «40*» первой цепочки сечений ушли над линию, выносками к стене, на марки)
                if (!turned) target = segs[i].Origin + off;
                else if (far && !_turned.ContainsKey(view.Id))
                {
                    target = segs[i].Origin + off + upWas * ((2 * gap + size) / mm);
                    withDrawing++;
                }
                else target = segs[i].Origin + off - upNow * (2 * off.DotProduct(upNow));
                if (revit && Flat(now - target).GetLength() * mm <= 0.3)
                {
                    _placed.Add(new PlacedText { Dim = created.Id, Index = i, Target = now, Origin = segs[i].Origin });
                    kept++;
                    continue;
                }
                try
                {
                    segs[i].TextPosition = target;
                    _placed.Add(new PlacedText { Dim = created.Id, Index = i, Target = target, Origin = segs[i].Origin });
                    moved++;
                }
                catch (Autodesk.Revit.Exceptions.ApplicationException)
                {
                    // надпись не двигается — как поставил Revit
                }
            }
            _report.Debug.Add($"надписи размера | {view.Name} | {RevitCompat.Value(created.Id)} | {(revit ? "отражён Revit" : "перестроен")}; " +
                              $"верх текста {(turned ? "развернулся" : "тот же")}; по оригиналу {moved}, уже на месте {kept}, " +
                              $"не двигались человеком {defaults}" + (unpaired > 0 ? $", без пары {unpaired}" : "") +
                              (withDrawing > 0 ? $", вынесенных — вместе с чертежом {withDrawing}" : ""));
            return moved;
        }

        /// <summary>
        /// Надпись сегмента до отражения стояла на обычном месте Revit: её сдвиг от середины сегмента (wasOff, уже отражённый) —
        /// такой же, как у нового сегмента, который Revit только что поставил сам (вдоль линии — ноль, поперёк — то же расстояние
        /// в сторону своего «верха»), до tol.
        /// </summary>
        private bool AtDefault(View view, ViewState state, XYZ dir, DimensionSegment seg, XYZ wasOff, double tol)
        {
            XYZ now;
            try { now = seg.TextPosition - seg.Origin; }
            catch (Autodesk.Revit.Exceptions.ApplicationException) { return false; }
            var d = dir.Normalize();
            var upNow = TextUp(d, view.RightDirection, view.UpDirection);
            var upWas = MapVector(TextUp(MapVector(d), state.Right, state.Up));
            return Math.Abs(now.DotProduct(d)) < tol && Math.Abs(wasOff.DotProduct(d)) < tol &&
                   Math.Abs(wasOff.DotProduct(upWas) - now.DotProduct(upNow)) < tol;
        }

        /// <summary>
        /// «Верх» текста размера с линией вдоль d: Revit пишет слева направо или снизу вверх — верх у горизонтального размера —
        /// «вверх» вида, у вертикального — «влево».
        /// </summary>
        private static XYZ TextUp(XYZ d, XYZ right, XYZ up)
        {
            var x = d.DotProduct(right);
            var y = d.DotProduct(up);
            if (x < -1e-6 || Math.Abs(x) <= 1e-6 && y < 0) { x = -x; y = -y; }
            // поворот направления чтения на 90° против часовой в осях вида
            return right * -y + up * x;
        }

        /// <summary>
        /// Тексты сегментов размера, которые Revit стёр при отражении (01.12.2026, лист 29: «40 *» стали «40», «200х2» — «400»;
        /// Revit: «Удален сегмент размера, содержащий переопределения»): замена значения, префикс, суффикс, над, под — из
        /// оригинала, сегмент в паре по месту вдоль линии (до 1 мм листа) и с тем же значением; только пустые — заполненное не
        /// трогается. Перестроенные размеры получают тексты при постройке (PairTexts).
        /// </summary>
        private void LostTexts(View view, DimensionState s)
        {
            if (!(_doc.GetElement(s.Id) is Dimension dim) || s.Texts.Count == 0) return;
            bool Has(SegmentText t) => !string.IsNullOrEmpty(t.Override) || !string.IsNullOrEmpty(t.Prefix) || !string.IsNullOrEmpty(t.Suffix) ||
                                       !string.IsNullOrEmpty(t.Above) || !string.IsNullOrEmpty(t.Below);
            if (!s.Texts.Any(Has)) return;
            var mm = 304.8 / Math.Max(1, view.Scale);
            var restored = new List<string>();
            void Fill(SegmentText t, Func<string> o, Action<string> setO, Func<string> pr, Action<string> setPr, Func<string> su, Action<string> setSu,
                      Func<string> ab, Action<string> setAb, Func<string> be, Action<string> setBe)
            {
                var got = new List<string>();
                void Set1(string want, Func<string> now, Action<string> set, string what)
                {
                    if (string.IsNullOrEmpty(want) || !string.IsNullOrEmpty(now())) return;
                    try
                    {
                        set(want);
                        got.Add(what + " «" + want + "»");
                    }
                    catch (Autodesk.Revit.Exceptions.ApplicationException)
                    {
                        // Revit не принимает (например, замена значения у сегмента с другим типом) — без него
                    }
                }
                Set1(t.Override, o, setO, "значение");
                Set1(t.Prefix, pr, setPr, "префикс");
                Set1(t.Suffix, su, setSu, "суффикс");
                Set1(t.Above, ab, setAb, "над");
                Set1(t.Below, be, setBe, "под");
                if (got.Count > 0) restored.Add(string.Join(", ", got));
            }
            if (dim.NumberOfSegments == 0)
            {
                if (s.Texts.Count != 1 || !Has(s.Texts[0])) return;
                if (s.Values.Count == 1 && dim.Value.HasValue && Math.Abs(dim.Value.Value - s.Values[0]) * 304.8 > 0.5) return;
                var t = s.Texts[0];
                Fill(t, () => dim.ValueOverride, v => dim.ValueOverride = v, () => dim.Prefix, v => dim.Prefix = v, () => dim.Suffix, v => dim.Suffix = v,
                     () => dim.Above, v => dim.Above = v, () => dim.Below, v => dim.Below = v);
            }
            else
            {
                if (!(dim.Curve is Line line) || s.Texts.Any(t => t.Origin == null)) return;
                var along = line.Direction;
                var segs = new List<DimensionSegment>();
                foreach (DimensionSegment seg in dim.Segments) segs.Add(seg);
                // ряд значений тот же (прямо или обратно) — пары по нему: размер, оставленный как на листе, стоит не на отражённом
                // месте, и пары по месту не находились (08.12.2026, мостом: листы 130, 131, 136 — «40 *» → «40» у 6822333 и
                // ещё 20 размеров сечений)
                var pairs = SegmentPairs(segs, s, out var byValues);
                for (var i = 0; i < segs.Count; i++)
                {
                    var j = pairs[i];
                    if (j < 0 || !Has(s.Texts[j])) continue;
                    var seg = segs[i];
                    if (!byValues && Math.Abs((seg.Origin - Map(s.Texts[j].Origin)).DotProduct(along)) * mm > 1) continue;
                    if (s.Values.Count == s.Texts.Count && seg.Value.HasValue && Math.Abs(seg.Value.Value - s.Values[j]) * 304.8 > 0.5) continue;
                    Fill(s.Texts[j], () => seg.ValueOverride, v => seg.ValueOverride = v, () => seg.Prefix, v => seg.Prefix = v, () => seg.Suffix, v => seg.Suffix = v,
                         () => seg.Above, v => seg.Above = v, () => seg.Below, v => seg.Below = v);
                }
            }
            if (restored.Count == 0) return;
            _report.DimensionTexts++;
            _report.Debug.Add($"тексты размера | {view.Name} | {RevitCompat.Value(s.Id)} | {Mm(s.Values)} | Revit стёр при отражении — возвращены: " +
                              string.Join("; ", restored));
        }

        /// <summary>
        /// В конце прогона (после всех видов и переименования осей): у перестроенных размеров, чей ряд значений — как до (прямо
        /// или обратно), тексты сегментов (замена, префикс, суффикс, над, под) — на свои сегменты. Сегменты нового размера Revit
        /// отдаёт по порядку и с настоящими значениями не сразу: 02.12.2026, лист 30 — и в операции вида, и после её
        /// сохранения «100 / 250 / 400 / … / 4900», в конце прогона — «100 / 200 / 50 / 400 / 3800 / …»; замены «100x4»,
        /// «200x19», поставленные по номеру сегмента, оказывались на «200» и «50».
        /// </summary>
        private void NewDimTexts()
        {
            using (var t = new Transaction(_doc, "RAS: тексты перестроенных размеров"))
            {
                var options = t.GetFailureHandlingOptions();
                options.SetFailuresPreprocessor(new QuietWarnings(new List<string>()));
                options.SetClearAfterRollback(true);
                t.SetFailureHandlingOptions(options);
                t.Start();
                foreach (var kv in _newDims)
                {
                    if (_doc.GetElement(kv.Key) is Dimension dim && dim.NumberOfSegments >= 2) NewDimTexts(dim, kv.Value);
                }
                t.Commit();
            }
        }

        private void NewDimTexts(Dimension dim, DimensionState s)
        {
            var view = _doc.GetElement(dim.OwnerViewId) as View;
            {
                var segs = new List<DimensionSegment>();
                foreach (DimensionSegment seg in dim.Segments) segs.Add(seg);
                var pairs = SegmentPairs(segs, s, out var byValues);
                if (!byValues) return;
                // значения — как до: строка «значения изменились», записанная внутри операции вида по прежним сегментам, ложная
                // (лист 30: «стало 100 / 250 / … / 4900» — так Revit отдавал сегменты до конца прогона)
                var wrong = _report.Rows.RemoveAll(r => r.ElementId != null && r.ElementId.Equals(dim.Id) &&
                                                        (r.Problem ?? "").StartsWith("значения", StringComparison.Ordinal));
                _report.DimensionsChanged = Math.Max(0, _report.DimensionsChanged - wrong);
                var fixedCount = 0;
                for (var i = 0; i < segs.Count; i++)
                {
                    var want = s.Texts[pairs[i]];
                    var seg = segs[i];
                    if ((seg.ValueOverride ?? "") == (want.Override ?? "") && (seg.Prefix ?? "") == (want.Prefix ?? "") &&
                        (seg.Suffix ?? "") == (want.Suffix ?? "") && (seg.Above ?? "") == (want.Above ?? "") && (seg.Below ?? "") == (want.Below ?? ""))
                        continue;
                    // все пять — и пустые: чужая замена с сегмента снимается
                    void Set(Action<string> set, string v)
                    {
                        try { set(v ?? ""); }
                        catch (Autodesk.Revit.Exceptions.ApplicationException) { }
                    }
                    Set(v => seg.ValueOverride = v, want.Override);
                    Set(v => seg.Prefix = v, want.Prefix);
                    Set(v => seg.Suffix = v, want.Suffix);
                    Set(v => seg.Above = v, want.Above);
                    Set(v => seg.Below = v, want.Below);
                    fixedCount++;
                }
                // и надписи — по оригиналу заново: внутри операции вида они ставились по прежним сегментам («200x19» — на
                // выноске, «50» на «300»)
                var placed = -1;
                if (view != null && _newDimViews.TryGetValue(dim.Id, out var state))
                {
                    // сначала — на обычное место Revit: не двигавшиеся человеком SnapshotTexts оставляет, где стоят
                    foreach (var g in segs)
                    {
                        try { g.ResetTextPosition(); }
                        catch (Autodesk.Revit.Exceptions.ApplicationException) { }
                    }
                    _doc.Regenerate();
                    placed = SnapshotTexts(view, state, dim, s);
                }
                if (fixedCount > 0 || placed > 0)
                    _report.Debug.Add($"тексты размера | {view?.Name} | {RevitCompat.Value(dim.Id)} | в конце прогона — на свои сегменты: {fixedCount}, " +
                                      $"надписей по оригиналу {placed}");
            }
        }

        /// <summary>Тексты сегментов (замена значения, префикс, суффикс, над, под) — из оригинала, сегменты в парах по месту.</summary>
        private void PairTexts(Dimension created, DimensionState s)
        {
            if (created.NumberOfSegments == 0)
            {
                CopyTexts(created, s);
                return;
            }
            var segs = new List<DimensionSegment>();
            foreach (DimensionSegment seg in created.Segments) segs.Add(seg);
            if (segs.Count != s.Texts.Count || s.Texts.Any(t => t.Origin == null))
            {
                CopyTexts(created, s);
                return;
            }
            var pairs = SegmentPairs(segs, s, out _);
            for (var i = 0; i < segs.Count; i++)
            {
                if (pairs[i] < 0) continue;
                var seg = segs[i];
                Apply(s.Texts[pairs[i]], v => seg.ValueOverride = v, v => seg.Prefix = v, v => seg.Suffix = v, v => seg.Above = v, v => seg.Below = v);
            }
        }

        /// <summary>
        /// Пары сегментов нового размера и запомненных: ряд значений тот же (прямо или в обратном порядке) — по порядку
        /// (byValues); иначе — по месту (<see cref="Pairs"/>). 02.12.2026, лист 30: у перестроенного «100 / 200 / 50 / 400 /
        /// 3800 / …» пары по отражённому месту сбились на два сегмента — «100x4» и «200x19» достались «200» и «50».
        /// </summary>
        private int[] SegmentPairs(List<DimensionSegment> segs, DimensionState s, out bool byValues)
        {
            byValues = false;
            var byPlace = Pairs(segs.Select(g => g.Origin).ToList(), s.Texts.Select(t => Map(t.Origin)).ToList());
            var n = segs.Count;
            if (n < 2 || s.Values.Count != n || s.Texts.Count != n || segs.Any(g => !g.Value.HasValue)) return byPlace;
            bool Same(Func<int, int> j)
            {
                for (var i = 0; i < n; i++)
                    if (Math.Abs(segs[i].Value.Value - s.Values[j(i)]) > Tol) return false;
                return true;
            }
            var forward = Same(i => i);
            var back = Same(i => n - 1 - i);
            if (!forward && !back) return byPlace;
            // ряд одинаков в обе стороны — та сторона, что больше совпадает с парами по месту
            if (forward && back)
            {
                var f = Enumerable.Range(0, n).Count(i => byPlace[i] == i);
                var b = Enumerable.Range(0, n).Count(i => byPlace[i] == n - 1 - i);
                if (f == b) return byPlace;
                forward = f > b;
            }
            byValues = true;
            return Enumerable.Range(0, n).Select(i => forward ? i : n - 1 - i).ToArray();
        }

        /// <summary>Пары по месту: каждой точке now — ближайшая из was, каждая was — один раз; нет пары — −1.</summary>
        private static int[] Pairs(List<XYZ> now, List<XYZ> was)
        {
            var result = Enumerable.Repeat(-1, now.Count).ToArray();
            var taken = new bool[was.Count];
            var all = new List<Tuple<double, int, int>>();
            for (var i = 0; i < now.Count; i++)
                for (var j = 0; j < was.Count; j++)
                    all.Add(Tuple.Create(now[i].DistanceTo(was[j]), i, j));
            foreach (var t in all.OrderBy(t => t.Item1))
            {
                if (result[t.Item2] >= 0 || taken[t.Item3]) continue;
                result[t.Item2] = t.Item3;
                taken[t.Item3] = true;
            }
            return result;
        }

        /// <summary>
        /// Новый размер по ссылкам; Revit не взял часть ссылок или не построил вовсе («Invalid number of references» — ось с
        /// гранью стержня, лист 27) — ссылки осей и уровней заново (с элемента, затем линией на виде; проверено мостом
        /// 01.12.2026: на одних видах берётся одна, на других — другая), затем у прочих потерянных — соседние варианты
        /// (<see cref="CandidateRefs"/>). Вариант оставляется, только если взято больше ссылок. refs — ссылки построенного.
        /// </summary>
        private Dimension Build(View view, Line line, ref ReferenceArray refs, DimensionType type, ref string how,
                                IList<double> before = null)
        {
            Dimension TryCreate(ReferenceArray r)
            {
                try { return Create(view, line, r, type); }
                catch (Autodesk.Revit.Exceptions.ApplicationException) { return null; }
            }
            // проба — в своей подтранзакции: неудачная постройка оставляет сообщение Revit, и при фиксации откатывался весь вид
            // («опорные элементы размеров некорректны», лист 37 — проверено мостом 01.12.2026: без проб вид принимается)
            Dimension Trial(ReferenceArray r, Func<Dimension, bool> accept)
            {
                using (var st = new SubTransaction(_doc))
                {
                    st.Start();
                    var d = TryCreate(r);
                    if (d != null && accept(d))
                    {
                        st.Commit();
                        return d;
                    }
                    st.RollBack();
                    return null;
                }
            }
            int Missing(Dimension c, ReferenceArray r) => c == null ? int.MaxValue : r.Size - c.References.Size;
            var created = TryCreate(refs);
            foreach (var useLine in new[] { false, true })
            {
                if (Missing(created, refs) <= 0) break;
                var again = Datums(view, refs, created, out var renewed, useLine);
                if (renewed == 0) continue;
                var was = created;
                var wasRefs = refs;
                var next = Trial(again, x => Missing(x, again) < Missing(was, wasRefs));
                if (next == null) continue;
                if (created != null) _doc.Delete(created.Id);
                created = next;
                refs = again;
                if (useLine) how += "; оси — линиями на виде";
            }
            if (created == null || Missing(created, refs) <= 0 || _safe || Off("lost")) return created;
            // прочие потерянные ссылки — соседние варианты (не больше 60 на ссылку)
            var kept = new HashSet<string>();
            foreach (Reference r in created.References) kept.Add(r.ConvertToStableRepresentation(_doc));
            var list = new List<Reference>();
            foreach (Reference r in refs) list.Add(r);
            var swapped = 0;
            for (var i = 0; i < list.Count && Missing(created, refs) > 0; i++)
            {
                if (kept.Contains(list[i].ConvertToStableRepresentation(_doc))) continue;
                if (_doc.GetElement(list[i].ElementId) is DatumPlane) continue;
                // только геометрия модели: ссылка из геометрии вида (край сечения) бралась в размер, а при пересчёте Revit
                // отвергал весь вид — «опорные элементы размеров некорректны» (лист 37, проверено мостом 01.12.2026)
                // затем — грани соединённых с ним элементов: торец стены после отражения уходит в примыкающую стену
                // (лист 37: «300» до торца стены 6683716 — грань стены 6663584 на том же месте; проверено мостом 02.12.2026)
                foreach (var c in CandidateRefs(view, list[i], false).Take(60).Concat(JoinedRefs(view, list[i]).Take(60)))
                {
                    var trial = new ReferenceArray();
                    for (var j = 0; j < list.Count; j++) trial.Append(j == i ? c : list[j]);
                    var was = created;
                    var wasRefs = refs;
                    var next = Trial(trial, x => Missing(x, trial) < Missing(was, wasRefs) &&
                                                 (before == null || Score(Values(x), before) > Score(Values(was), before) &&
                                                  Zeros(x) <= Zeros(before)));
                    if (next == null) continue;
                    _doc.Delete(created.Id);
                    created = next;
                    refs = trial;
                    list[i] = c;
                    swapped++;
                    break;
                }
            }
            if (swapped > 0) how += $"; не взятые Revit ссылки заменены соседними: {swapped}";
            return created;
        }

        /// <summary>
        /// Те же ссылки, но не взятые Revit в новый размер ссылки осей, уровней и опорных плоскостей — заново с самих элементов
        /// (ось — Reference(ось), уровень и опорная плоскость — их плоскость); renewed — сколько заменено.
        /// </summary>
        private ReferenceArray Datums(View view, ReferenceArray refs, Dimension created, out int renewed, bool line = false)
        {
            renewed = 0;
            var kept = new HashSet<string>();
            if (created != null)
                foreach (Reference r in created.References) kept.Add(r.ConvertToStableRepresentation(_doc));
            var result = new ReferenceArray();
            foreach (Reference r in refs)
            {
                if (!kept.Contains(r.ConvertToStableRepresentation(_doc)))
                {
                    var e = _doc.GetElement(r.ElementId);
                    Reference fresh = null;
                    // ось и уровень — линией на этом виде: Revit берёт в новый размер только её (проверено мостом 01.12.2026,
                    // лист 20: ссылки размера на оси, Reference(ось) и линия оси в модели — «Invalid number of references», три оси
                    // терялись, и размер «42 / 108» не перестраивался)
                    if (line && !Off("line") && (e is Grid || e is Level)) fresh = DatumLine(view, e);
                    if (fresh == null && e is Grid grid) fresh = new Reference(grid);
                    else if (fresh == null && e is Level level) fresh = level.GetPlaneReference();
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

        /// <summary>
        /// Ссылки нового размера, чья граница встала не туда (значения не как до отражения), — соседний вариант той же ссылки
        /// (грань стержня, грань или край стены), который встаёт на нужное место; место — замером временным размером от верной
        /// ссылки (проверено мостом 01.12.2026: лист 20 — у размера «42 / 108 … 39» после перестройки последняя граница на краю
        /// стены «CUT_EDGE/3» стояла на 14,9 м, листы 27, 19, 25 — грани стержней). Границы сравниваются со всеми сдвигами и в
        /// обоих порядках цепочки; неверных — не больше половины. Не нашлось — null, how — почему.
        /// </summary>
        private ReferenceArray Remeasure(View view, Line line, Dimension created, DimensionState s, out string how)
        {
            var refs = new List<Reference>();
            foreach (Reference r in created.References) refs.Add(r);
            var vals = Values(created);
            if (refs.Count != vals.Count + 1 || s.Values.Count != vals.Count)
            {
                how = $"замером — нет: сегментов {vals.Count}, было {s.Values.Count}";
                return null;
            }
            List<double> Cum(IList<double> v)
            {
                var c = new List<double> { 0 };
                foreach (var x in v) c.Add(c[c.Count - 1] + x);
                return c;
            }
            var p = Cum(vals);
            // выравнивания цепочки «до» с нынешней: порядок, сдвиг; неверных границ — не больше половины, от лучшего
            var ways = new List<(int Bad, List<double> W, List<int> Good)>();
            foreach (var order in new[] { s.Values.ToList(), Enumerable.Reverse(s.Values).ToList() })
            {
                var w = Cum(order);
                for (var k = 0; k < p.Count; k++)
                {
                    var shift = p[k] - w[k];
                    var good = Enumerable.Range(0, p.Count).Where(i => Math.Abs(p[i] - w[i] - shift) <= Tol).ToList();
                    var bad = p.Count - good.Count;
                    if (bad == 0)
                    {
                        how = "замером — не нужно: значения как до";
                        return null;
                    }
                    if (bad * 2 <= p.Count && !ways.Any(x => x.Good.SequenceEqual(good) && x.W.SequenceEqual(w)))
                        ways.Add((bad, w, good));
                }
            }
            if (p.Count == 2)
            {
                // один сегмент (лист 25: «220» от линии детализации до грани стержня) — верна ссылка не на стержень
                ways.Clear();
                var good = Enumerable.Range(0, 2).Where(i => !(_doc.GetElement(refs[i].ElementId) is Autodesk.Revit.DB.Structure.Rebar)).ToList();
                if (good.Count == 1) ways.Add((1, new List<double> { 0, s.Values[0] }, good));
            }
            if (ways.Count == 0)
            {
                how = $"замером — нет: неверных границ больше половины из {p.Count}";
                return null;
            }
            var why = "";
            foreach (var way in ways.OrderBy(x => x.Bad).Take(6))
            {
                // опора замера — верная ссылка не на ось и не на уровень (их Revit в размер из двух ссылок не берёт)
                var anchor = way.Good.Where(i => !(_doc.GetElement(refs[i].ElementId) is DatumPlane)).DefaultIfEmpty(way.Good[0]).First();
                var result = new ReferenceArray();
                var fixedN = 0;
                for (var i = 0; i < refs.Count && result != null; i++)
                {
                    if (way.Good.Contains(i))
                    {
                        result.Append(refs[i]);
                        continue;
                    }
                    var want = Math.Abs(way.W[i] - way.W[anchor]);
                    var now = Math.Abs(p[i] - p[anchor]);
                    Reference chosen = null;
                    foreach (var cr in CandidateRefs(view, refs[i]).Take(200)
                                 .Concat(HostBarRefs(refs[i], refs, line.Direction, new[] { want - now, want + now })))
                    {
                        var dist = Distance(view, line, refs[anchor], cr);
                        if (dist.HasValue && Math.Abs(dist.Value - want) <= Tol)
                        {
                            chosen = cr;
                            break;
                        }
                    }
                    if (chosen == null)
                    {
                        why = $"для границы {i + 1} из {refs.Count} подходящей ссылки не нашлось";
                        result = null;
                        break;
                    }
                    result.Append(chosen);
                    fixedN++;
                }
                if (result == null) continue;
                how = $"замером исправлено ссылок {fixedN}";
                return result;
            }
            how = "замером — нет: " + why;
            return null;
        }

        /// <summary>
        /// Сколько границ размера совпадает с границами «до» (при лучшем порядке и сдвиге) — чтобы принять замену ссылки,
        /// только если она встала на место из «до».
        /// </summary>
        private static int Score(IList<double> vals, IList<double> before)
        {
            List<double> Cum(IEnumerable<double> v)
            {
                var c = new List<double> { 0 };
                foreach (var x in v) c.Add(c[c.Count - 1] + x);
                return c;
            }
            var p = Cum(vals);
            var best = 0;
            foreach (var w in new[] { Cum(before), Cum(before.Reverse()) })
                foreach (var a in p)
                    foreach (var b in w)
                    {
                        // каждая граница «до» — не больше одного раза (замена на уже занятое место — нулевой сегмент, лист 37)
                        var shift = a - b;
                        var n = w.Count(y => p.Any(x => Math.Abs(x - y - shift) <= Tol));
                        if (n > best) best = n;
                    }
            return best;
        }

        /// <summary>Расстояние вдоль линии между двумя ссылками — временным размером (откатывается); не построился — null.</summary>
        private double? Distance(View view, Line line, Reference a, Reference b)
        {
            using (var st = new SubTransaction(_doc))
            {
                try
                {
                    st.Start();
                    var ra = new ReferenceArray();
                    ra.Append(a);
                    ra.Append(b);
                    var t = _doc.Create.NewDimension(view, line, ra);
                    var v = t?.Value;
                    st.RollBack();
                    return v;
                }
                catch (Autodesk.Revit.Exceptions.ApplicationException)
                {
                    if (st.HasStarted() && !st.HasEnded()) st.RollBack();
                    return null;
                }
            }
        }

        /// <summary>
        /// Варианты ссылки для замера: по её записи (<see cref="Candidates"/>), затем все грани и рёбра её элемента из
        /// геометрии на виде и модели (лист 20: край сечения стены «10:CUT_EDGE/3» — на 14,9 м, грань «10:SURFACE» — на месте).
        /// </summary>
        private IEnumerable<Reference> CandidateRefs(View view, Reference r, bool viewGeometry = true) =>
            Checked(view, _doc.GetElement(r.ElementId), StringCandidates(r.ConvertToStableRepresentation(_doc)), true, viewGeometry);

        /// <summary>
        /// Варианты по записи, которые есть на самом деле: у стержня — все прочитанные (граней стержня нет в геометрии), у прочих —
        /// только те, что есть в геометрии элемента на виде или в модели (лист 37, 01.12.2026: ребро стены «10:LINEAR» по номеру
        /// читалось и бралось в размер, а при пересчёте Revit отвергал весь вид — «опорные элементы размеров некорректны»);
        /// с geometry — затем и все грани и рёбра элемента.
        /// </summary>
        private IEnumerable<Reference> Checked(View view, Element e, IEnumerable<string> candidates, bool geometry,
                                               bool viewGeometry = true)
        {
            var seen = new HashSet<string>();
            var real = new List<KeyValuePair<string, Reference>>();
            if (e != null && !(e is Autodesk.Revit.DB.Structure.Rebar) && !(e is DatumPlane))
                foreach (var withView in viewGeometry ? new[] { true, false } : new[] { false })
                {
                    var found = new List<Reference>();
                    try
                    {
                        var opt = new Options { ComputeReferences = true, IncludeNonVisibleObjects = true };
                        if (withView) opt.View = view;
                        GeometryRefs(e.get_Geometry(opt), found);
                    }
                    catch (Autodesk.Revit.Exceptions.ApplicationException) { }
                    foreach (var g in found)
                    {
                        try { real.Add(new KeyValuePair<string, Reference>(g.ConvertToStableRepresentation(_doc), g)); }
                        catch (Autodesk.Revit.Exceptions.ApplicationException) { }
                    }
                }
            var realSet = new HashSet<string>(real.Select(x => x.Key));
            var rebar = e is Autodesk.Revit.DB.Structure.Rebar;
            foreach (var c in candidates)
            {
                if (!rebar && !realSet.Contains(c)) continue;
                Reference cr = null;
                try { cr = Reference.ParseFromStableRepresentation(_doc, c); }
                catch (Autodesk.Revit.Exceptions.ApplicationException) { }
                catch (ArgumentException) { }
                if (cr != null && seen.Add(c)) yield return cr;
            }
            if (!geometry) yield break;
            foreach (var g in real)
                if (seen.Add(g.Key)) yield return g.Value;
        }

        /// <summary>
        /// Грани и рёбра (геометрия модели) элементов, соединённых с элементом ссылки: присоединение геометрии и стыки стен.
        /// </summary>
        private IEnumerable<Reference> JoinedRefs(View view, Reference r)
        {
            var e = _doc.GetElement(r.ElementId);
            if (e == null || e is DatumPlane || e is Autodesk.Revit.DB.Structure.Rebar) yield break;
            var ids = new List<ElementId>();
            try { ids.AddRange(JoinGeometryUtils.GetJoinedElements(_doc, e)); }
            catch (Autodesk.Revit.Exceptions.ApplicationException) { }
            if (e is Wall && e.Location is LocationCurve lc)
                foreach (var end in new[] { 0, 1 })
                {
                    try
                    {
                        foreach (Element x in lc.get_ElementsAtJoin(end))
                            if (x != null && x.Id != e.Id) ids.Add(x.Id);
                    }
                    catch (Autodesk.Revit.Exceptions.ApplicationException) { }
                }
            foreach (var id in ids.Distinct())
                foreach (var c in Checked(view, _doc.GetElement(id), Enumerable.Empty<string>(), true, false))
                    yield return c;
        }

        private static readonly Regex BarRef = new Regex(@"^(.*:)(2\d{6})(:\d{7})$");

        /// <summary>
        /// Та же грань стержней других наборов той же основы, чей стержень стоит там, куда должна встать граница размера: после
        /// отражения стержень набора из ссылки оказывается у другой грани стены, а на прежнем месте — стержень соседнего набора
        /// (лист 188, сечения СЖм-19: «40* / 169 / 41*» стал «209 / 1 / 40»). Место — по оси стержня вдоль линии размера:
        /// от стержня ссылки на ± (нужное − нынешнее) или ± (нужное + нынешнее); точно проверяет замер.
        /// </summary>
        private IEnumerable<Reference> HostBarRefs(Reference r, IList<Reference> chain, XYZ dir, double[] offsets)
        {
            // ссылка не на стержень (линия детализации: на развёрнутом обратно сечении она стоит как на листе, а стена отражена —
            // лист 200, СЖм-21 9-9…13-13: «40* / 120 / 40*» стал «32 / 8 / 160») — по стержню той же цепочки: его основа и грань
            var bad = _doc.GetElement(r.ElementId) as Autodesk.Revit.DB.Structure.Rebar;
            var template = bad != null ? r : chain.FirstOrDefault(x => _doc.GetElement(x.ElementId) is Autodesk.Revit.DB.Structure.Rebar);
            if (template == null) yield break;
            if (bad == null && !(_doc.GetElement(r.ElementId) is CurveElement)) yield break;
            string stable;
            try { stable = template.ConvertToStableRepresentation(_doc); }
            catch (Autodesk.Revit.Exceptions.ApplicationException) { yield break; }
            var m = BarRef.Match(stable);
            if (!m.Success) yield break;
            var owner = bad ?? (Autodesk.Revit.DB.Structure.Rebar)_doc.GetElement(template.ElementId);
            double? Pos(Autodesk.Revit.DB.Structure.Rebar rb, int b)
            {
                try
                {
                    var curves = rb.GetTransformedCenterlineCurves(false, true, true,
                        Autodesk.Revit.DB.Structure.MultiplanarOption.IncludeOnlyPlanarCurves, b);
                    // ось — самый длинный участок; вдоль линии размера — не подходит (место по нему не понять)
                    var c = curves.OrderByDescending(x => x.Length).FirstOrDefault();
                    if (c == null || c.Length < 1e-6) return null;
                    var along = (c.GetEndPoint(1) - c.GetEndPoint(0)).Normalize().DotProduct(dir);
                    if (Math.Abs(along) > 0.5) return null;
                    return ((c.GetEndPoint(0) + c.GetEndPoint(1)) / 2).DotProduct(dir);
                }
                catch (Autodesk.Revit.Exceptions.ApplicationException) { return null; }
                catch (ArgumentException) { return null; }
            }
            double? here;
            if (bad != null) here = Pos(bad, int.Parse(m.Groups[2].Value, CultureInfo.InvariantCulture) - 2000000);
            else
            {
                var curve = (_doc.GetElement(r.ElementId) as CurveElement)?.GeometryCurve;
                here = curve == null ? (double?)null : curve.Evaluate(0.5, true).DotProduct(dir);
            }
            if (!here.HasValue) yield break;
            var targets = offsets.SelectMany(o => new[] { here.Value + o, here.Value - o }).ToList();
            IList<ElementId> ids;
            try
            {
                var host = _doc.GetElement(owner.GetHostId());
                var data = host == null ? null : Autodesk.Revit.DB.Structure.RebarHostData.GetRebarHostData(host);
                ids = data == null ? new List<ElementId>() : data.GetRebarsInHost().Select(x => x.Id).ToList();
            }
            catch (Autodesk.Revit.Exceptions.ApplicationException) { yield break; }
            var face = m.Groups[3].Value;
            var faces = new[] { face, OtherFace("x" + face)?.Substring(1) }.Where(f => f != null).Distinct().ToList();
            var seen = new HashSet<string> { stable };
            foreach (var id in ids.Take(40))
            {
                if (!(_doc.GetElement(id) is Autodesk.Revit.DB.Structure.Rebar other)) continue;
                var n = Math.Min(other.NumberOfBarPositions, 200);
                for (var b = 0; b < n; b++)
                {
                    var pos = Pos(other, b);
                    // у стержня — в пределах 5 мм модели от нужного места (грань смещена от оси одинаково у стержней одного
                    // диаметра); от линии — до 15 мм (линия — по грани стержня, а место — по оси); точно проверяет замер
                    var tol = (bad != null ? 5 : 15) / 304.8;
                    if (!pos.HasValue || !targets.Any(t => Math.Abs(pos.Value - t) <= tol)) continue;
                    foreach (var f in faces)
                    {
                        var c = other.UniqueId + ":" + (2000000 + b).ToString(CultureInfo.InvariantCulture) + f;
                        if (!seen.Add(c)) continue;
                        Reference cr = null;
                        try { cr = Reference.ParseFromStableRepresentation(_doc, c); }
                        catch (Autodesk.Revit.Exceptions.ApplicationException) { }
                        catch (ArgumentException) { }
                        if (cr != null) yield return cr;
                    }
                }
            }
        }

        /// <summary>Варианты ссылки по её записи (<see cref="Candidates"/>) и те же грани других стержней набора.</summary>
        private IEnumerable<string> StringCandidates(string stable)
        {
            var seen = new HashSet<string>();
            foreach (var c in Candidates(stable))
                if (seen.Add(c)) yield return c;
            var bar = BarRef.Match(stable);
            if (!bar.Success) yield break;
            var colon = stable.IndexOf(':');
            Element e = null;
            try { e = colon > 0 ? _doc.GetElement(stable.Substring(0, colon)) : null; }
            catch (Autodesk.Revit.Exceptions.ApplicationException) { }
            var n = e is Autodesk.Revit.DB.Structure.Rebar set ? set.NumberOfBarPositions : 0;
            var face = bar.Groups[3].Value;
            var faces = new[] { face, OtherFace("x" + face)?.Substring(1) }.Where(f => f != null).Distinct().ToList();
            for (var b = 0; b < Math.Min(n, 60); b++)
                foreach (var f in faces)
                {
                    var c = bar.Groups[1].Value + (2000000 + b).ToString(CultureInfo.InvariantCulture) + f;
                    if (seen.Add(c)) yield return c;
                }
        }

        private static void GeometryRefs(GeometryElement geo, List<Reference> found)
        {
            if (geo == null) return;
            foreach (var o in geo)
            {
                if (o is GeometryInstance gi) GeometryRefs(gi.GetInstanceGeometry(), found);
                else if (o is Solid so)
                {
                    foreach (Face f in so.Faces)
                        if (f.Reference != null) found.Add(f.Reference);
                    foreach (Edge ed in so.Edges)
                        if (ed.Reference != null) found.Add(ed.Reference);
                }
                else if (o is Curve c && c.Reference != null) found.Add(c.Reference);
            }
        }

        private static readonly Regex CutEdgeFace = new Regex(@"^(.*:)(\d+)(:CUT_EDGE/\d+.*)$");
        private static readonly Regex SurfaceRef = new Regex(@"^(.*:)(\d+)(:SURFACE)$");
        private static readonly Regex LinearRef = new Regex(@"^(.*:)(\d+)(:LINEAR)$");
        private static readonly Regex CutEdgeRef = new Regex(@"^(.*:\d+:CUT_EDGE/)(\d+)(.*)$");

        /// <summary>Соседние варианты ссылки: грани стержня (все коды и участки), грани, рёбра и края элемента по номеру.</summary>
        private static IEnumerable<string> Candidates(string stable)
        {
            var seen = new HashSet<string> { stable };
            IEnumerable<string> All()
            {
                var other = OtherFace(stable);
                if (other != null) yield return other;
                // край сечения грани — сама грань (листы 20, 27, 29: «k:CUT_EDGE/n» вставал на другое ребро)
                var ce = CutEdgeFace.Match(stable);
                if (ce.Success) yield return ce.Groups[1].Value + ce.Groups[2].Value + ":SURFACE";
                foreach (var v in Variants(stable)) yield return v;
                var m = RebarFace.Match(stable);
                if (m.Success)
                    for (var code = 0; code <= 12; code++)
                        foreach (var tail in new[] { m.Groups[2].Value, "000", "001", "002", "003" })
                            yield return stable.Substring(0, m.Index) + ":11" + code.ToString("00", CultureInfo.InvariantCulture) + tail;
                foreach (var rx in new[] { CutEdgeRef, SurfaceRef, LinearRef })
                {
                    var mm = rx.Match(stable);
                    if (!mm.Success) continue;
                    for (var n = 0; n <= 40; n++)
                        yield return mm.Groups[1].Value + n.ToString(CultureInfo.InvariantCulture) + mm.Groups[3].Value;
                }
            }
            foreach (var c in All())
                if (seen.Add(c)) yield return c;
        }

        /// <summary>Ссылка на ось или уровень — их линией на виде (геометрия на виде с ссылками); нет — null.</summary>
        private static Reference DatumLine(View view, Element e)
        {
            try
            {
                var options = new Options { View = view, ComputeReferences = true, IncludeNonVisibleObjects = true };
                var g = e.get_Geometry(options);
                if (g == null) return null;
                foreach (var o in g)
                    if (o is Line l && l.Reference != null) return l.Reference;
            }
            catch (Autodesk.Revit.Exceptions.ApplicationException)
            {
                // геометрии на виде нет — как прежде
            }
            return null;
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
        /// Записи надписей размера — к его сегментам: по месту вдоль линии (до 0,5 мм листа), не по номеру, каждый сегмент — одной
        /// записи. Размер мог быть потом сдвинут целиком поперёк линии (на прежнюю сторону, в отражённое место) — запись едет за
        /// ним: середина и место надписи — на фактический сдвиг сегмента (проверка 27.11.2026: сдвиг «по заданному вектору»
        /// расходился с фактическим, и надписи такого размера никто не держал). lost — записи без сегмента.
        /// </summary>
        private List<Tuple<PlacedText, DimensionSegment>> Match(Dimension dim, IEnumerable<PlacedText> group, double mm, out int lost)
        {
            lost = 0;
            var result = new List<Tuple<PlacedText, DimensionSegment>>();
            var segs = new List<DimensionSegment>();
            foreach (DimensionSegment g in dim.Segments) segs.Add(g);
            var origins = segs.Select(g => Try(() => g.Origin)).ToList();
            var dir = (dim.Curve as Line)?.Direction;
            var vd = (_doc.GetElement(dim.OwnerViewId) as View)?.ViewDirection;
            XYZ Flat(XYZ v) => vd == null ? v : v - vd * v.DotProduct(vd);
            var taken = new HashSet<int>();
            foreach (var p in group)
            {
                if (p.Origin == null) { lost++; continue; }
                var best = -1;
                var bestDistance = double.MaxValue;
                for (var i = 0; i < segs.Count; i++)
                {
                    if (taken.Contains(i) || origins[i] == null) continue;
                    var dist = dir != null ? Math.Abs((origins[i] - p.Origin).DotProduct(dir)) : Flat(origins[i] - p.Origin).GetLength();
                    if (dist < bestDistance) { bestDistance = dist; best = i; }
                }
                if (best < 0 || bestDistance * mm > 0.5) { lost++; continue; }
                taken.Add(best);
                var moved = Flat(origins[best] - p.Origin);
                if (moved.GetLength() > 1e-9)
                {
                    if (p.Target != null) p.Target += moved;
                    p.Origin = origins[best];
                }
                result.Add(Tuple.Create(p, segs[best]));
            }
            return result;
        }

        /// <summary>
        /// В конце вида (и ещё раз после сохранения вида): надписи размеров — где поставлены. Ушедшие (больше 0,3 мм листа в
        /// плоскости вида) — назад, до двух раз: сдвинутые человеком — на поставленное место, не сдвинутые — на обычное место
        /// Revit (ResetTextPosition; после сброса дальше 1 мм от запомненного обычного места — на запомненное). 27.11.2026, лист
        /// 14, прогоны 15:58 и 16:09: при сохранении вида Revit увёл надписи цепочки, вернулись только записанные, а «100x6»,
        /// «100x8», «200x3», «100x10» (не двигались человеком, не записывались) остались на длинных выносках.
        /// </summary>
        private void HoldPlaced(View view, string when)
        {
            if (_placed.Count == 0) return;
            var mm = 304.8 / Math.Max(1, view.Scale);
            var vd = view.ViewDirection;
            XYZ Flat(XYZ v) => v - vd * v.DotProduct(vd);
            var back = 0;
            var reset = 0;
            var left = 0;
            var lost = 0;
            var far = 0.0;
            for (var pass = 0; pass < 3; pass++)
            {
                var off = new List<Tuple<DimensionSegment, PlacedText>>();
                lost = 0;
                foreach (var group in _placed.GroupBy(p => p.Dim))
                {
                    if (!(_doc.GetElement(group.Key) is Dimension dim) || dim.NumberOfSegments == 0) { lost += group.Count(); continue; }
                    var matched = Match(dim, group, mm, out var miss);
                    foreach (var m in matched)
                    {
                        var p = m.Item1;
                        var seg = m.Item2;
                        var now = Try(() => seg.TextPosition);
                        if (now == null || p.Target == null) continue;
                        var gone = Flat(now - p.Target).GetLength() * mm;
                        if (p.JustReset)
                        {
                            p.JustReset = false;
                            // сброшена на обычное место: рядом с запомненным — держать там, где её поставил Revit
                            if (gone <= 1) { p.Target = now; continue; }
                            // Revit не вернул её — на запомненное обычное место
                            p.Default = false;
                        }
                        if (gone > 0.3)
                        {
                            off.Add(Tuple.Create(seg, p));
                            if (pass == 0) far = Math.Max(far, gone);
                        }
                    }
                    lost += miss;
                }
                left = off.Count;
                if (off.Count == 0 || pass == 2) break;
                foreach (var o in off)
                {
                    try
                    {
                        if (o.Item2.Default)
                        {
                            try
                            {
                                o.Item1.ResetTextPosition();
                                o.Item2.JustReset = true;
                                reset++;
                                continue;
                            }
                            catch (Autodesk.Revit.Exceptions.ApplicationException)
                            {
                                // не сбрасывается — на запомненное место
                            }
                        }
                        o.Item1.TextPosition = o.Item2.Target;
                        back++;
                    }
                    catch (Autodesk.Revit.Exceptions.ApplicationException)
                    {
                        // не двигается — останется в «не вернулось»
                    }
                }
                _doc.Regenerate();
            }
            foreach (var p in _placed) p.JustReset = false;
            if (back > 0 || reset > 0 || left > 0 || lost > 0)
                _report.Debug.Add($"надписи в конце вида | {view.Name} | {when}: ушли (до {far:0.#} мм листа) — возвращено {back}, " +
                                  $"на обычное место {reset}" + (left > 0 ? $", не вернулось {left}" : "") +
                                  (lost > 0 ? $", сегмент не найден {lost}" : ""));
        }

        /// <summary>После второго сохранения — только посмотреть: удержались ли надписи (строка в разбор, если нет).</summary>
        private void CheckPlaced(View view)
        {
            var mm = 304.8 / Math.Max(1, view.Scale);
            var vd = view.ViewDirection;
            var gone = 0;
            foreach (var group in _placed.GroupBy(p => p.Dim))
            {
                if (!(_doc.GetElement(group.Key) is Dimension dim) || dim.NumberOfSegments == 0) continue;
                foreach (var m in Match(dim, group, mm, out _))
                {
                    var now = Try(() => m.Item2.TextPosition);
                    if (now == null || m.Item1.Target == null) continue;
                    var v = now - m.Item1.Target;
                    if ((v - vd * v.DotProduct(vd)).GetLength() * mm > 0.3) gone++;
                }
            }
            if (gone > 0) _report.Debug.Add($"надписи в конце вида | {view.Name} | после второго сохранения ушли снова: {gone}");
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
            // развёрнутый обратно вид: середина — по габариту с его поворотом (у повёрнутых узлов Min/Max — в своих осях), место
            // на листовом сечении — как на листе
            if (_turn != null && Snapshot.BoxOf(e, view) is XYZ[] turned && (s.Box != null || s.Center != null))
            {
                center = (turned[0] + turned[1]) / 2;
                var was = s.Box != null ? (s.Box[0] + s.Box[1]) / 2 : s.Center;
                expected = _sheet ? Keep(view, state, was) : Map(was);
            }
            // допуск — 1 мм на листе
            var tolerance = 0.001 * state.Scale / 0.3048;
            var off = center.DistanceTo(expected);
            // развёрнутый обратно разрез: глубина не в счёт (плоскость вида переехала), только место на листе
            if (_turn != null)
            {
                var dd = center - expected;
                off = Math.Sqrt(Math.Pow(dd.DotProduct(view.RightDirection), 2) + Math.Pow(dd.DotProduct(view.UpDirection), 2));
            }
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
                var mirroredAnnotation = fi.Category?.Id.Equals(new ElementId(BuiltInCategory.OST_GenericAnnotation)) == true && Safe(() => fi.Mirrored);
                if (mirroredAnnotation)
                {
                    var back = UnmirrorAnnotation(view, state, fi, s);
                    // в счётчике и итоге — только те, что стоит посмотреть (строки по листам ищут «семейство отражено»)
                    if (back != 2) _report.AnnotationFamilies++;
                    if (back != 2)
                        _report.Add(view, fi.Id, $"{fi.Category?.Name} «{fi.Symbol?.FamilyName}»", back == 1
                            ? "семейство отражено Revit (текст был вверх ногами) — отражено обратно на своём месте; проверьте выноску"
                            : "семейство отражено Revit — текст может быть перевёрнут, выноска косой; вернуть не вышло — проверьте");
                }
                else if (before >= 0 && after >= 0 && before != after)
                    _report.Add(view, fi.Id, $"{fi.Category?.Name} «{fi.Symbol?.FamilyName}»",
                        "снаружи чертежа, после отражения — с другой стороны; плагин такие не правит — проверьте");
                // аннотация-«линия» на плане (условный разрез семейством: значки на концах, длина — параметром): конец, вышедший
                // за чертёж на новую сторону, — к краю оформления, как у линии разреза (02.12.2026, лист 5: разрез 2-2 выступал
                // вниз за кружки осей, после отражения — вверх, на заголовок листа; разработчик: «на 5 6 7 13 добивай всё»)
                if (view is ViewPlan plan && fi is AnnotationSymbol && s.Box != null)
                    One(view, fi.Id, $"{fi.Category?.Name} «{fi.Symbol?.FamilyName}»", () => FitAnnotationLine(plan, state, fi, s));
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


        /// <summary>
        /// Типовая аннотация, отражённая Revit вместе с моделью, — отразить ещё раз плоскостью через её отражённое прежнее место
        /// (середину) поперёк той оси вида, по которой отражена картинка: стоит там же, текст читается, как до отражения
        /// (27.11.2026, лист 17: «шаг хомутов» вверх ногами; разработчик: «перевёрнутый»). Revit не даёт или картинка не
        /// отражена по одной оси — 0; отражена обратно — 1; текст поперёк оси отражения (Revit отразил правильно) — 2.
        /// </summary>
        private int UnmirrorAnnotation(View view, ViewState state, FamilyInstance fi, OtherState s)
        {
            var head = $"аннотация | {view.Name} | {RevitCompat.Value(fi.Id)} | ";
            try
            {
                if (s.Center == null || state.Right == null || state.Up == null) return 0;
                var r = view.RightDirection;
                var u = view.UpDirection;
                var flipX = MapVector(state.Right).DotProduct(r) < 0;
                var flipY = MapVector(state.Up).DotProduct(u) < 0;
                if (flipX == flipY)
                {
                    _report.Debug.Add(head + "картинка вида не отражена по одной оси — не трогаю");
                    return 0;
                }
                // текст поперёк оси отражения (горизонтальный при отражении по ширине) Revit отражает сам правильно: читается,
                // полка и выноска — картинкой (27.11.2026, лист 14: «Шаг хомутов» после обратного отражения — «не в ту
                // сторону»); вверх ногами — только текст вдоль оси (лист 17, вертикальный)
                var n = flipX ? r : u;
                var hand = fi.HandOrientation;
                if (hand != null && hand.GetLength() > Eps && Math.Abs(hand.Normalize().DotProduct(n)) > 0.5)
                {
                    _report.Debug.Add(head + "текст поперёк оси отражения — Revit отразил правильно, не трогаю");
                    return 2;
                }
                var ids = new List<ElementId> { fi.Id };
                if (!ElementTransformUtils.CanMirrorElements(_doc, ids))
                {
                    _report.Debug.Add(head + "Revit не даёт отразить");
                    return 0;
                }
                var pinned = fi.Pinned;
                using (var st = new SubTransaction(_doc))
                {
                    st.Start();
                    try
                    {
                        if (pinned) fi.Pinned = false;
                        ElementTransformUtils.MirrorElements(_doc, ids, Plane.CreateByNormalAndOrigin(n, Map(s.Center)), false);
                        if (pinned && _doc.GetElement(fi.Id) is Element again) again.Pinned = true;
                        st.Commit();
                    }
                    catch (Autodesk.Revit.Exceptions.ApplicationException ex)
                    {
                        st.RollBack();
                        _report.Debug.Add(head + "отразить обратно не вышло — " + ex.Message.Split('\n')[0]);
                        return 0;
                    }
                }
                _report.Debug.Add(head + "отражена обратно " + (flipX ? "поперёк ширины" : "поперёк высоты") + " вида" +
                                  (pinned ? " (была закреплена — закреплена снова)" : ""));
                return 1;
            }
            catch (Exception ex)
            {
                _report.Debug.Add(head + "не вышло — " + ex.Message.Split('\n')[0]);
                return 0;
            }
        }

        private static bool Safe(Func<bool> get)
        {
            try { return get(); }
            catch (Exception) { return false; }
        }

        // ── проверка листа ──

        /// <summary>
        /// Проверка вида после восстановления (разработчик, 26.11.2026: «нужно что-то универсальное»): надписи (тексты, марки,
        /// отметки, числа размеров) — прямоугольниками на листе сейчас и до отражения; налезание, которого до отражения не
        /// было, — подвижную (марку, текст без выноски) отодвинуть наименьшим сдвигом до 10 мм листа (SheetLayout.Escape),
        /// не вышло — строка итога «налезает». Числа размеров и отметки не двигаются.
        /// </summary>
        // размеры вида, отражённые вместе с элементами (Dimension → !own) — для рядов размеров (DimRows)
        private readonly HashSet<ElementId> _mirroredDims = new HashSet<ElementId>();

        /// <summary>
        /// Ряды размеров: размер, отражённый вместе с элементами (идёт за стеной), встал вплотную (ближе 4 мм листа) к
        /// параллельному ряду, который перекрывает его по длине, а до отражения их линии так близко не стояли: он остаётся на
        /// отражённом месте, ряды этой стороны от него и дальше — наружу на шаг рядов (нет — 8 мм листа), оси, пересекающие его,
        /// — длиннее на столько же (03.12.2026, лист 42: цепочка стены «4550 / 1550 / 2100…», бывшая сверху, после отражения
        /// легла внизу на цепочки по осям).
        /// </summary>
        private void DimRows(View view, ViewState state)
        {
            if (_mirroredDims.Count == 0 || state.Model == null) return;
            var mm = 304.8 / Math.Max(1, view.Scale);
            var vd = view.ViewDirection;
            var befores = state.Dimensions.ToDictionary(d => d.Id, d => d);
            var all = new FilteredElementCollector(_doc, view.Id).OfClass(typeof(Dimension)).Cast<Dimension>()
                .Where(d => d.OwnerViewId.Equals(view.Id) && d.DimensionShape == DimensionShape.Linear && d.Curve is Line).ToList();
            // середина чертежа после отражения
            var center = XYZ.Zero;
            var n0 = 0;
            foreach (var x in new[] { state.Model[0], state.Model[1] })
                foreach (var y in new[] { state.Model[2], state.Model[3] })
                {
                    var c = MapModel(state.Right * x + state.Up * y);
                    if (c == null) continue;
                    center += c;
                    n0++;
                }
            if (n0 == 0) return;
            center /= n0;
            // вдоль линии размера — от и до (по сегментам)
            double[] Span(Dimension d, XYZ dir)
            {
                var pts = new List<double>();
                if (d.NumberOfSegments == 0)
                {
                    if (d.Value is double v0) { pts.Add(d.Origin.DotProduct(dir) - v0 / 2); pts.Add(d.Origin.DotProduct(dir) + v0 / 2); }
                }
                else
                    foreach (DimensionSegment g in d.Segments)
                        if (g.Value is double v) { pts.Add(g.Origin.DotProduct(dir) - v / 2); pts.Add(g.Origin.DotProduct(dir) + v / 2); }
                return pts.Count == 0 ? null : new[] { pts.Min(), pts.Max() };
            }
            foreach (var id in _mirroredDims.ToList())
            {
                if (!(_doc.GetElement(id) is Dimension a) || !(a.Curve is Line la)) continue;
                var dir = la.Direction;
                var n = vd.CrossProduct(dir);
                if (n.GetLength() < 0.5) continue;
                n = n.Normalize();
                var spanA = Span(a, dir);
                if (spanA == null) continue;
                var posA = la.Origin.DotProduct(n);
                var s = Math.Sign(posA - center.DotProduct(n));
                if (s == 0) continue;
                befores.TryGetValue(a.Id, out var ba);
                // ряды той же стороны, перекрывающие по длине
                var rows = new List<Tuple<Dimension, double>>();
                Dimension tight = null;
                foreach (var b in all)
                {
                    if (b.Id.Equals(a.Id) || !(b.Curve is Line lb) || Math.Abs(lb.Direction.DotProduct(dir)) < 0.99) continue;
                    var spanB = Span(b, dir);
                    if (spanB == null) continue;
                    var overlap = Math.Min(spanA[1], spanB[1]) - Math.Max(spanA[0], spanB[0]);
                    if (overlap < 0.2 * Math.Min(spanA[1] - spanA[0], spanB[1] - spanB[0])) continue;
                    var posB = lb.Origin.DotProduct(n);
                    if (Math.Sign(posB - center.DotProduct(n)) != s) continue;
                    rows.Add(Tuple.Create(b, posB));
                    if (Math.Abs(posB - posA) * mm >= 4) continue;
                    // до отражения стояли так же близко — пара, не трогать
                    if (ba?.LinePoint != null && ba.Direction != null && befores.TryGetValue(b.Id, out var bb) && bb.LinePoint != null)
                    {
                        var nb = state.Right.CrossProduct(state.Up).CrossProduct(ba.Direction);
                        if (nb.GetLength() > 0.5 && Math.Abs((ba.LinePoint - bb.LinePoint).DotProduct(nb.Normalize())) * mm < 4) continue;
                    }
                    tight = b;
                }
                if (tight == null) continue;
                // шаг рядов этой стороны: наименьший промежуток не меньше 4 мм листа
                var order = rows.Select(x => s * x.Item2).OrderBy(x => x).ToList();
                var step = 8 / mm;
                for (var k = 1; k < order.Count; k++)
                {
                    var gap = order[k] - order[k - 1];
                    if (gap * mm >= 4 && gap < step) step = gap;
                }
                // отражённый размер — на своём отражённом месте у стены (как до отражения); ряды этой стороны от него и дальше —
                // наружу на шаг рядов, оси — длиннее на столько же, кружки уходят за ряды (разработчик, 03.12.2026: «удлинять оси
                // и ставить там, где было как до, только с учётом отражения»; лист 42 — цепочка стены легла на цепочки по осям)
                var thr = 0.75 * step;
                var outerRows = rows.Where(x => s * x.Item2 >= s * posA - thr).ToList();
                if (outerRows.Count == 0) continue;
                var shift = s * posA + step - outerRows.Min(x => s * x.Item2);
                if (shift <= 0) continue;
                var v = n * (s * shift);
                var moved = new HashSet<ElementId>();
                foreach (var row in outerRows)
                {
                    var who = MultiOwner(view, row.Item1) ?? (Element)row.Item1;
                    if (!moved.Add(who.Id)) continue;
                    var pinned = who.Pinned;
                    try
                    {
                        if (pinned) who.Pinned = false;
                        MoveOwned(who, v);
                    }
                    catch (Autodesk.Revit.Exceptions.ApplicationException) { }
                    finally
                    {
                        if (pinned && who.IsValidObject) who.Pinned = true;
                    }
                }
                var longer = 0;
                // оси — под сдвинутыми рядами по всей их длине: кружки остаются в линию
                var lo = spanA[0];
                var hi = spanA[1];
                foreach (var row in outerRows)
                {
                    var sp = Span(row.Item1, dir);
                    if (sp == null) continue;
                    lo = Math.Min(lo, sp[0]);
                    hi = Math.Max(hi, sp[1]);
                }
                foreach (var g in new FilteredElementCollector(_doc, view.Id).OfClass(typeof(Grid)).Cast<Grid>())
                {
                    IList<Curve> cs;
                    try { cs = g.GetCurvesInView(DatumExtentType.ViewSpecific, view); }
                    catch (Autodesk.Revit.Exceptions.ApplicationException) { continue; }
                    if (cs.Count != 1 || !(cs[0] is Line gl) || Math.Abs(gl.Direction.DotProduct(n)) < 0.99) continue;
                    var at = gl.Origin.DotProduct(dir);
                    if (at < lo - 10 / mm || at > hi + 10 / mm) continue;
                    var p0 = gl.GetEndPoint(0);
                    var p1 = gl.GetEndPoint(1);
                    var e = s * p0.DotProduct(n) > s * p1.DotProduct(n) ? 0 : 1;
                    var pe = e == 0 ? p0 : p1;
                    if (s * pe.DotProduct(n) < s * posA - thr) continue;
                    var end = e == 0 ? DatumEnds.End0 : DatumEnds.End1;
                    var pinned = g.Pinned;
                    try
                    {
                        if (pinned) g.Pinned = false;
                        if (g.GetDatumExtentTypeInView(end, view) != DatumExtentType.ViewSpecific)
                            g.SetDatumExtentType(end, view, DatumExtentType.ViewSpecific);
                        g.SetCurveInView(DatumExtentType.ViewSpecific, view, e == 0 ? Line.CreateBound(p0 + v, p1) : Line.CreateBound(p0, p1 + v));
                        longer++;
                    }
                    catch (Autodesk.Revit.Exceptions.ApplicationException) { }
                    finally
                    {
                        if (pinned && g.IsValidObject) g.Pinned = true;
                    }
                }
                _doc.Regenerate();
                _report.DimensionsMoved += moved.Count;
                _report.Debug.Add($"ряд размеров | {view.Name} | {RevitCompat.Value(a.Id)} | отражён вплотную к ряду {RevitCompat.Value(tight.Id)} — остаётся на отражённом месте; " +
                                  $"рядов наружу {moved.Count} на {shift * mm:0.#} мм листа (шаг рядов {step * mm:0.#} мм), осей удлинено {longer}");
            }
        }

        private void Layout(View view, ViewState state, bool report = false)
        {
            if (state.Right == null || state.Up == null) return;
            var mm = 304.8 / Math.Max(1, view.Scale);
            var r = view.RightDirection;
            var u = view.UpDirection;
            SheetBox Now(IEnumerable<XYZ> pts) => Box(pts, r, u, mm);
            SheetBox Before(IEnumerable<XYZ> pts) => Box(pts, state.Right, state.Up, mm);
            var items = new List<LayoutItem>();
            var elements = new Dictionary<string, Element>();
            // надписи размеров: размер, номер сегмента, сдвиг надписи от начала сегмента до отражения (вправо, вверх листа),
            // подпись, высота текста, вертикальный ли
            var dimTexts = new Dictionary<string, Tuple<Dimension, int, double, double, string, double, bool>>();
            var texts = state.Texts.ToDictionary(t => t.Id, t => t);
            var tags = state.Tags.ToDictionary(t => t.Id, t => t);
            var dims = state.Dimensions.ToDictionary(t => t.Id, t => t);
            var spots = state.Spots.ToDictionary(t => t.Id, t => t);
            foreach (var e in new FilteredElementCollector(_doc, view.Id).WhereElementIsNotElementType())
            {
                if (e.OwnerViewId != view.Id) continue;
                try
                {
                    switch (e)
                    {
                        case TextNote text:
                        {
                            var corners = TextCorners(text.Coord, text.BaseDirection, text.UpDirection, text.Width * Math.Max(1, view.Scale),
                                                      text.Height * Math.Max(1, view.Scale), text.HorizontalAlignment);
                            SheetBox? before = null;
                            SheetBox? expected = null;
                            if (texts.TryGetValue(text.Id, out var ts) && ts.Width > 0 && ts.Up != null)
                            {
                                var was = TextCorners(ts.Coord, ts.Base, ts.Up, ts.Width, ts.Height,
                                                      ts.Align >= 0 ? (HorizontalTextAlignment)ts.Align : text.HorizontalAlignment).ToList();
                                before = Before(was);
                                expected = Now(was.Select(Map));
                            }
                            var key = "т" + RevitCompat.Value(text.Id);
                            items.Add(new LayoutItem { Key = key, What = "текст «" + Short(text.Text) + "»", Now = Now(corners), Before = before,
                                                       Expected = expected, Movable = text.GetLeaders().Count == 0 });
                            elements[key] = text;
                            break;
                        }
                        case IndependentTag tag:
                        {
                            tags.TryGetValue(tag.Id, out var tst);
                            var now = TagBox(tag.TagHeadPosition, Safe2(() => tag.TagText), tag.HasLeader ? null : Snapshot.BoxOf(tag, view), r, u, mm);
                            SheetBox? before = null;
                            if (tst != null && (tst.Text != null || tst.Box != null))
                                before = TagBox(tst.Head, tst.Text, tst.HasLeader ? null : tst.Box, state.Right, state.Up, mm);
                            var key = "м" + RevitCompat.Value(tag.Id);
                            _rowOf.TryGetValue(tag.Id, out var row);
                            // марка там, куда её поставил плагин (отражённое место, ряд), — на месте: не двигать, налезание — в итог
                            // (27.11.2026, лист 14: ряды марок опускались на 2 мм прямо на свою полку с засечками)
                            SheetBox? expected = null;
                            if (_tagHead.TryGetValue(tag.Id, out var want))
                            {
                                var dv = want - tag.TagHeadPosition;
                                expected = now.Shift(dv.DotProduct(r) * mm, dv.DotProduct(u) * mm);
                            }
                            items.Add(new LayoutItem { Key = key, What = "марка «" + Safe2(() => tag.TagText) + "»", Now = now, Before = before, Movable = true,
                                                       Group = row, Expected = expected });
                            elements[key] = tag;
                            break;
                        }
                        case SpotDimension spot:
                        {
                            var tp = Try(() => spot.TextPosition);
                            if (tp == null) break;
                            var size = Snapshot.TextSizeOf(_doc.GetElement(spot.GetTypeId()));
                            var value = ValueOf(spot);
                            SheetBox? before = null;
                            SheetBox? expected = null;
                            var ss = _newSpots.TryGetValue(spot.Id, out var ns) ? ns : spots.TryGetValue(spot.Id, out var os) ? os : null;
                            if (ss?.Text != null)
                            {
                                before = Before(TextAround(ss.Text, state.Right, state.Up, ss.Value ?? value, size / mm, false));
                                expected = Now(TextAround(Map(ss.Text), r, u, ss.Value ?? value, size / mm, false));
                            }
                            var skey = "о" + RevitCompat.Value(spot.Id);
                            items.Add(new LayoutItem { Key = skey, What = "отметка «" + value + "»",
                                                       Now = Now(TextAround(tp, r, u, value, size / mm, false)), Before = before, Expected = expected,
                                                       Movable = true, AllowY = view is ViewPlan });
                            elements[skey] = spot;
                            break;
                        }
                        case Dimension dim when dim.DimensionShape == DimensionShape.Linear && dim.Curve is Line line:
                        {
                            var size = Snapshot.TextSizeOf(_doc.GetElement(dim.GetTypeId())) / mm;
                            var vertical = Math.Abs(line.Direction.DotProduct(u)) > 0.7;
                            var ds = _newDims.TryGetValue(dim.Id, out var nd) ? nd : dims.TryGetValue(dim.Id, out var od) ? od : null;
                            var segs = new List<Tuple<XYZ, XYZ, string>>();
                            if (dim.NumberOfSegments == 0)
                                segs.Add(Tuple.Create(dim.Origin, Try(() => dim.TextPosition), Label(dim.ValueOverride, dim.ValueString, dim.Prefix, dim.Suffix)));
                            else
                                foreach (DimensionSegment g in dim.Segments)
                                    segs.Add(Tuple.Create(g.Origin, Try(() => g.TextPosition), Label(g.ValueOverride, g.ValueString, g.Prefix, g.Suffix)));
                            int[] pairs = null;
                            if (ds != null && ds.Texts.Count == segs.Count && ds.Texts.All(t => t.Origin != null && t.Text != null))
                                pairs = Pairs(segs.Select(x => x.Item1).ToList(), ds.Texts.Select(t => Map(t.Origin)).ToList());
                            var beforeVertical = ds?.Direction != null && Math.Abs(ds.Direction.DotProduct(state.Up)) > 0.7;
                            for (var i = 0; i < segs.Count; i++)
                            {
                                if (segs[i].Item2 == null) continue;
                                SheetBox? before = null;
                                var dkey = "р" + RevitCompat.Value(dim.Id) + "." + i;
                                if (pairs != null && pairs[i] >= 0)
                                {
                                    var bt = ds.Texts[pairs[i]];
                                    before = Before(TextAround(bt.Text, state.Right, state.Up, segs[i].Item3, size, beforeVertical));
                                    if (vertical == beforeVertical)
                                    {
                                        var off = bt.Text - bt.Origin;
                                        dimTexts[dkey] = Tuple.Create(dim, i, off.DotProduct(state.Right), off.DotProduct(state.Up), segs[i].Item3, size, vertical);
                                    }
                                }
                                items.Add(new LayoutItem { Key = dkey, What = "размер «" + segs[i].Item3 + "»",
                                                           Now = Now(TextAround(segs[i].Item2, r, u, segs[i].Item3, size, vertical)), Before = before });
                            }
                            break;
                        }
                    }
                }
                catch (Autodesk.Revit.Exceptions.ApplicationException)
                {
                    // надпись не прочитать — без неё
                }
            }
            // концы марок разрезов (стрелка, полка, цифра — 12 мм листа): линия марки идёт через весь вид
            foreach (var viewer in new FilteredElementCollector(_doc, view.Id).OfCategory(BuiltInCategory.OST_Viewers).WhereElementIsNotElementType())
            {
                var vb = Snapshot.BoxOf(viewer, view);
                if (vb == null) continue;
                var whole = Now(Corners8(vb));
                var ends = MarkEnds(whole);
                var vname = viewer.get_Parameter(BuiltInParameter.VIEW_NAME)?.AsString() ?? viewer.Name;
                // до отражения — концы прежней марки (картинка отражена: левый конец теперь — бывший правый); не запомнено (на
                // планах места значков не запоминаются) — налезание на неё не считается новым, как у всего без места до отражения
                // (проверка 30.11.2026: на планах каждая линия разреза и фрагмент давали ложные «налезает», своя рамка — тоже)
                SheetBox[] was = null;
                var wm = state.Marks.FirstOrDefault(m => m.Id == viewer.Id);
                if (wm?.Box != null)
                {
                    var wb = Before(Corners8(wm.Box));
                    was = MarkEnds(wb);
                    // картинка отражена вдоль линии — бывший первый конец теперь второй
                    var alongX = wb.Width >= wb.Height;
                    if (was.Length == 2 && (alongX ? MapVector(state.Right).DotProduct(r) < 0 : MapVector(state.Up).DotProduct(u) < 0))
                        was = new[] { was[1], was[0] };
                    if (was.Length != ends.Length) was = null;
                }
                for (var i = 0; i < ends.Length; i++)
                    items.Add(new LayoutItem { Key = "в" + RevitCompat.Value(viewer.Id) + "." + i, What = "марка разреза «" + vname + "»", Now = ends[i],
                                               Before = was != null ? was[i] : (SheetBox?)null });
            }
            // картинка вида отражена — по ширине и (или) по высоте листа
            var flipX = MapVector(state.Right).DotProduct(r) < 0;
            var flipY = MapVector(state.Up).DotProduct(u) < 0;
            var clashes = SheetLayout.NewClashes(items, 0.5, flipX, flipY);
            var left = new List<LayoutClash>();
            foreach (var c in clashes)
            {
                if (!c.A.Now.Overlaps(c.B.Now, 0.5)) continue;
                // двигается подвижная, которая сама не на своём отражённом месте; обе на месте — не двигать, в итог
                var moving = c.A.Movable && !SheetLayout.AtPlace(c.A) ? c.A : c.B.Movable && !SheetLayout.AtPlace(c.B) ? c.B : null;
                // налезают марки одного ряда — сдвиг ряда этого не исправит: в итог
                if (moving != null && SheetLayout.Members(moving, items).Contains(moving == c.A ? c.B : c.A)) moving = null;
                var move = moving == null ? null : SheetLayout.Escape(moving, items, 10, 1, 0.5);
                if (move == null || !elements.TryGetValue(moving.Key, out var el))
                {
                    if (moving == null && DimTextAsBefore(view, c, items, dimTexts, r, u, mm, flipX, flipY)) continue;
                    left.Add(c);
                    continue;
                }
                var v = r * (move.Value.dx / mm) + u * (move.Value.dy / mm);
                try
                {
                    if (el is IndependentTag)
                    {
                        // ряд марок вплотную — целиком (лист 14: «5;» уезжала на «6»)
                        foreach (var m in SheetLayout.Members(moving, items))
                        {
                            if (!(elements.TryGetValue(m.Key, out var me) && me is IndependentTag tg)) continue;
                            if (tg.Pinned) tg.Pinned = false;
                            tg.TagHeadPosition = tg.TagHeadPosition + v;
                            if (!ReferenceEquals(m, moving)) m.Now = m.Now.Shift(move.Value.dx, move.Value.dy);
                        }
                    }
                    else if (el is SpotDimension sp)
                    {
                        var valueBefore = ValueOf(sp);
                        if (sp.Pinned) sp.Pinned = false;
                        ElementTransformUtils.MoveElement(_doc, sp.Id, v);
                        _doc.Regenerate();
                        if (ValueOf(sp) != valueBefore)
                        {
                            ElementTransformUtils.MoveElement(_doc, sp.Id, -v);
                            left.Add(c);
                            continue;
                        }
                    }
                    else
                    {
                        if (el.Pinned) el.Pinned = false;
                        ElementTransformUtils.MoveElement(_doc, el.Id, v);
                    }
                    moving.Now = moving.Now.Shift(move.Value.dx, move.Value.dy);
                    _report.ClashesMoved++;
                    _report.Debug.Add($"проверка листа | {view.Name} | {moving.What} налезала на {(moving == c.A ? c.B : c.A).What} — отодвинута на " +
                                      $"({move.Value.dx:0.#}; {move.Value.dy:0.#}) мм листа");
                }
                catch (Autodesk.Revit.Exceptions.ApplicationException)
                {
                    left.Add(c);
                }
            }
            // надписи размеров вплотную (меньше 1 мм между ними на одной строке) читаются одним числом, а до отражения так не стояли
            // (03.12.2026, листы 42–46: «200650» у лестниц — «650» Revit поставил на выноску к «200»); габариты не пересекаются —
            // проверка выше их не видит
            var dimItems = items.Where(x => x.Key.StartsWith("р") && x.Before.HasValue).ToList();
            for (var i = 0; i < dimItems.Count; i++)
                for (var j = i + 1; j < dimItems.Count; j++)
                {
                    var a = dimItems[i];
                    var b = dimItems[j];
                    if (!Near(a.Now, b.Now) || Near(a.Before.Value, b.Before.Value) || SheetLayout.Kept(a, b, flipX, flipY, 1.5)) continue;
                    if (clashes.Any(c => (ReferenceEquals(c.A, a) && ReferenceEquals(c.B, b)) || (ReferenceEquals(c.A, b) && ReferenceEquals(c.B, a)))) continue;
                    var pair = new LayoutClash { A = a, B = b };
                    if (!DimTextAsBefore(view, pair, items, dimTexts, r, u, mm, flipX, flipY, true)) left.Add(pair);
                }
            // в итог — только последняя проверка (после сохранения вида), иначе строки дважды
            if (report)
                foreach (var c in left)
                {
                    _report.ClashesLeft++;
                    _report.Add(view, null, c.A.What, "налезает на " + c.B.What + " (до отражения не налезали) — проверьте");
                }
            _report.Debug.Add($"проверка листа{(report ? " после сохранения" : "")} | {view.Name} | надписей {items.Count}, новых налезаний {clashes.Count}, отодвинуто {clashes.Count - left.Count}, осталось {left.Count}");
        }

        /// <summary>
        /// Налезание надписей, где подвижной нет (числа размеров): надпись размера — относительно начала своего сегмента так же, как
        /// стояла на листе до отражения (03.12.2026, лист 42: «200» и «650» у лестницы — до отражения «200» на выноске над «650»,
        /// после — в строку, «200650»; человек их не двигал, Revit поставил по-другому). Первой — та, что дальше от своего места
        /// до отражения; налезание не ушло или появилось новое — назад.
        /// </summary>
        private bool DimTextAsBefore(View view, LayoutClash c, List<LayoutItem> items,
                                     Dictionary<string, Tuple<Dimension, int, double, double, string, double, bool>> dimTexts, XYZ r, XYZ u, double mm,
                                     bool flipX, bool flipY, bool near = false)
        {
            bool Hits(SheetBox x, SheetBox y) => near ? Near(x, y) : x.Overlaps(y, 0.5);
            // сдвиг надписи от начала сегмента сейчас против того, что был на листе до отражения (мм листа)
            double Moved(LayoutItem x)
            {
                var d = dimTexts[x.Key];
                if (!d.Item1.IsValidObject) return 0;
                var g = d.Item1.NumberOfSegments == 0 ? null : d.Item1.Segments.get_Item(d.Item2);
                var o = g != null ? g.Origin : d.Item1.Origin;
                var tp = g != null ? Try(() => g.TextPosition) : Try(() => d.Item1.TextPosition);
                if (o == null || tp == null) return 0;
                return Math.Abs((tp - o).DotProduct(r) * mm - d.Item3 * mm) + Math.Abs((tp - o).DotProduct(u) * mm - d.Item4 * mm);
            }
            // числа одного размера: вынесенное отражено вместе с чертежом, а не сдвинутое человеком Revit оставил на своей обычной
            // стороне — переходит на другую сторону и оно (лист 17: «50» от стены, «100х13=1300» к стене, как до отражения)
            foreach (var item in new[] { c.A, c.B })
            {
                var other = ReferenceEquals(item, c.A) ? c.B : c.A;
                if (!dimTexts.TryGetValue(item.Key, out var d) || !dimTexts.TryGetValue(other.Key, out var o) || !d.Item1.Id.Equals(o.Item1.Id) ||
                    !_mirrorTo.TryGetValue(item.Key, out var to) || !d.Item1.IsValidObject || d.Item1.NumberOfSegments == 0)
                    continue;
                var seg = d.Item1.Segments.get_Item(d.Item2);
                var was = Try(() => seg.TextPosition);
                if (was == null) continue;
                var want = to + view.ViewDirection * (was - to).DotProduct(view.ViewDirection);
                var box = Box(TextAround(want, r, u, d.Item5, d.Item6, d.Item7), r, u, mm);
                if (Hits(box, other.Now) || items.Any(x => !ReferenceEquals(x, item) && box.Overlaps(x.Now, 0.5) && !item.Now.Overlaps(x.Now, 0.5)))
                    continue;
                try { seg.TextPosition = want; }
                catch (Autodesk.Revit.Exceptions.ApplicationException) { continue; }
                foreach (var p in _placed.Where(p => p.Dim.Equals(d.Item1.Id) && p.Index == d.Item2))
                {
                    p.Target = want;
                    p.Default = false;
                }
                _mirrorTo.Remove(item.Key);
                _mirroredDefaults.Add(item.Key);
                item.Now = box;
                _report.ClashesMoved++;
                _report.Debug.Add($"проверка листа | {view.Name} | {item.What} налезал на {other.What} того же размера — вместе с чертежом, на другую " +
                                  $"сторону линии (сдвиг ({(want - was).DotProduct(r) * mm:0.#}; {(want - was).DotProduct(u) * mm:0.#}) мм листа)");
                return true;
            }
            var order = new[] { c.A, c.B }.Where(x => dimTexts.ContainsKey(x.Key)).OrderByDescending(Moved).ToList();
            foreach (var item in order)
            {
                var d = dimTexts[item.Key];
                var dim = d.Item1;
                if (!dim.IsValidObject) continue;
                var seg = dim.NumberOfSegments == 0 ? null : dim.Segments.get_Item(d.Item2);
                var origin = seg != null ? seg.Origin : dim.Origin;
                var was = seg != null ? Try(() => seg.TextPosition) : Try(() => dim.TextPosition);
                if (origin == null || was == null) continue;
                var want = origin + r * d.Item3 + u * d.Item4;
                // глубина вида — как у надписи сейчас
                want = want + view.ViewDirection * (was - want).DotProduct(view.ViewDirection);
                var box = Box(TextAround(want, r, u, d.Item5, d.Item6, d.Item7), r, u, mm);
                var other = ReferenceEquals(item, c.A) ? c.B : c.A;
                if (Hits(box, other.Now) || items.Any(x => !ReferenceEquals(x, item) && box.Overlaps(x.Now, 0.5) && !item.Now.Overlaps(x.Now, 0.5)))
                    continue;
                try
                {
                    if (seg != null) seg.TextPosition = want;
                    else dim.TextPosition = want;
                }
                catch (Autodesk.Revit.Exceptions.ApplicationException)
                {
                    continue;
                }
                item.Now = box;
                _report.ClashesMoved++;
                _report.Debug.Add($"проверка листа | {view.Name} | {item.What} налезал на {other.What} — надпись как на листе до отражения " +
                                  $"(сдвиг ({(want - was).DotProduct(r) * mm:0.#}; {(want - was).DotProduct(u) * mm:0.#}) мм листа)");
                return true;
            }
            foreach (var item in order)
                if (DimTextsMirrored(view, item, ReferenceEquals(item, c.A) ? c.B : c.A, items, dimTexts, r, u, mm, flipX, flipY, Hits))
                    return true;
            return false;
        }

        /// <summary>
        /// Вынесенные числа размера (сдвинуты от линии больше чем на высоту текста) налезли, и «как на листе» не помогло — все
        /// вынесенные числа этого размера отражённо, вместе с чертежом: сдвиг от начала сегмента, как до отражения, отражённый по
        /// листу (03.12.2026, лист 42, узел СЖм-4 / СЖм-22: «лесенка» «400 / 100 / 200» и «300» горизонтальной цепочки остались
        /// под линией, как на листе, а чертёж перевернулся — легли на «150», «1400», «2300»). Налезание должно уйти, новых — нет;
        /// иначе — ничего не двигается.
        /// </summary>
        private bool DimTextsMirrored(View view, LayoutItem item, LayoutItem other, List<LayoutItem> items,
                                      Dictionary<string, Tuple<Dimension, int, double, double, string, double, bool>> dimTexts, XYZ r, XYZ u, double mm,
                                      bool flipX, bool flipY, Func<SheetBox, SheetBox, bool> hits)
        {
            if (!flipX && !flipY) return false;
            var dim = dimTexts[item.Key].Item1;
            if (!dim.IsValidObject || !(dim.Curve is Line line)) return false;
            var along = line.Direction;
            var acrossR = Math.Abs(along.DotProduct(r)) < 0.7;
            var prefix = "р" + RevitCompat.Value(dim.Id) + ".";
            var plan = new List<Tuple<LayoutItem, DimensionSegment, XYZ, SheetBox>>();
            foreach (var x in items.Where(x => x.Key.StartsWith(prefix) && dimTexts.ContainsKey(x.Key)))
            {
                var d = dimTexts[x.Key];
                // вынесенное: поперёк линии дальше полутора высот текста или вдоль — дальше высоты (на выноске: «300» у
                // СЖм-4 — над линией, как обычно, но в стороне); иначе — на своём обычном месте, не трогать
                var across = acrossR ? d.Item3 : d.Item4;
                var alongOff = acrossR ? d.Item4 : d.Item3;
                if (Math.Abs(across) <= d.Item6 * 1.5 && Math.Abs(alongOff) <= d.Item6) continue;
                var seg = dim.NumberOfSegments == 0 ? null : dim.Segments.get_Item(d.Item2);
                var origin = seg != null ? seg.Origin : dim.Origin;
                var now = seg != null ? Try(() => seg.TextPosition) : Try(() => dim.TextPosition);
                if (origin == null || now == null) continue;
                var want = origin + r * (flipX ? -d.Item3 : d.Item3) + u * (flipY ? -d.Item4 : d.Item4);
                want = want + view.ViewDirection * (now - want).DotProduct(view.ViewDirection);
                plan.Add(Tuple.Create(x, seg, want, Box(TextAround(want, r, u, d.Item5, d.Item6, d.Item7), r, u, mm)));
            }
            var mine = plan.FirstOrDefault(p => ReferenceEquals(p.Item1, item));
            if (mine == null || hits(mine.Item4, other.Now)) return false;
            var moved = new HashSet<LayoutItem>(plan.Select(p => p.Item1));
            foreach (var p in plan)
            {
                var bad = items.FirstOrDefault(x => !moved.Contains(x) && p.Item4.Overlaps(x.Now, 0.5) && !p.Item1.Now.Overlaps(x.Now, 0.5));
                if (bad != null || plan.Any(q => !ReferenceEquals(p, q) && p.Item4.Overlaps(q.Item4, 0.5))) return false;
            }
            var done = new List<Tuple<DimensionSegment, XYZ>>();
            try
            {
                foreach (var p in plan)
                {
                    var was = p.Item2 != null ? p.Item2.TextPosition : dim.TextPosition;
                    if (p.Item2 != null) p.Item2.TextPosition = p.Item3;
                    else dim.TextPosition = p.Item3;
                    done.Add(Tuple.Create(p.Item2, was));
                }
            }
            catch (Autodesk.Revit.Exceptions.ApplicationException)
            {
                // не принял — всё назад
                foreach (var b in done)
                    try
                    {
                        if (b.Item1 != null) b.Item1.TextPosition = b.Item2;
                        else dim.TextPosition = b.Item2;
                    }
                    catch (Autodesk.Revit.Exceptions.ApplicationException) { }
                return false;
            }
            foreach (var p in plan) p.Item1.Now = p.Item4;
            _report.ClashesMoved++;
            _report.Debug.Add($"проверка листа | {view.Name} | {item.What} налезал на {other.What} — вынесенные числа размера " +
                              $"{RevitCompat.Value(dim.Id)} ({string.Join(", ", plan.Select(p => p.Item1.What))}) отражённо, вместе с чертежом");
            return true;
        }

        /// <summary>Надписи вплотную: на одной строке (перекрытие поперёк больше 0,5 мм) и между ними меньше 1 мм листа.</summary>
        private static bool Near(SheetBox a, SheetBox b)
        {
            var x = Math.Min(a.X1, b.X1) - Math.Max(a.X0, b.X0);
            var y = Math.Min(a.Y1, b.Y1) - Math.Max(a.Y0, b.Y0);
            return (x > -1 && y > 0.5) || (y > -1 && x > 0.5);
        }

        /// <summary>
        /// Концы марки разреза (стрелка, полка, цифра — 12 мм листа) вдоль её длинной стороны: линия марки идёт через весь вид, и
        /// по габариту целиком на неё «налезало» всё, что её пересекает. Вертикальная линия — концы снизу и сверху (03.12.2026,
        /// листы 42–46: разрез 2-2 через весь план — 96 ложных «налезает», раньше концы брались только по ширине).
        /// </summary>
        private static SheetBox[] MarkEnds(SheetBox b)
        {
            if (Math.Max(b.Width, b.Height) <= 24) return new[] { b };
            return b.Width >= b.Height
                ? new[] { new SheetBox(b.X0, b.Y0, b.X0 + 12, b.Y1), new SheetBox(b.X1 - 12, b.Y0, b.X1, b.Y1) }
                : new[] { new SheetBox(b.X0, b.Y0, b.X1, b.Y0 + 12), new SheetBox(b.X0, b.Y1 - 12, b.X1, b.Y1) };
        }

        private static string Safe2(Func<string> get)
        {
            try { return get() ?? ""; }
            catch (Exception) { return ""; }
        }

        private static string Label(string over, string value, string prefix, string suffix) =>
            (prefix ?? "") + (string.IsNullOrEmpty(over) ? value ?? "" : over) + (suffix ?? "");

        private static SheetBox Box(IEnumerable<XYZ> pts, XYZ r, XYZ u, double mm)
        {
            var list = pts.ToList();
            return new SheetBox(list.Min(p => p.DotProduct(r)) * mm, list.Min(p => p.DotProduct(u)) * mm,
                                list.Max(p => p.DotProduct(r)) * mm, list.Max(p => p.DotProduct(u)) * mm);
        }

        /// <summary>Все восемь углов габарита по двум (наименьший и наибольший): на повёрнутом виде двух мало.</summary>
        private static IEnumerable<XYZ> Corners8(XYZ[] box)
        {
            for (var k = 0; k < 8; k++)
                yield return new XYZ((k & 1) == 0 ? box[0].X : box[1].X, (k & 2) == 0 ? box[0].Y : box[1].Y, (k & 4) == 0 ? box[0].Z : box[1].Z);
        }

        /// <summary>Углы рамки текста: Coord — верхний край у угла по выравниванию.</summary>
        private static IEnumerable<XYZ> TextCorners(XYZ coord, XYZ baseDir, XYZ upDir, double width, double height, HorizontalTextAlignment align)
        {
            var left = align == HorizontalTextAlignment.Left ? 0 : align == HorizontalTextAlignment.Right ? -width : -width / 2;
            var a = coord + baseDir * left;
            yield return a;
            yield return a + baseDir * width;
            yield return a - upDir * height;
            yield return a + baseDir * width - upDir * height;
        }

        /// <summary>
        /// Прямоугольник надписи вокруг её точки (число размера, отметка): ширина — 0,7 высоты на знак, по ширине — середина у
        /// точки, по высоте — над точкой; у вертикального размера — левее точки, вдоль вертикали.
        /// </summary>
        private static IEnumerable<XYZ> TextAround(XYZ p, XYZ r, XYZ u, string text, double size, bool vertical)
        {
            var w = Math.Max(1, (text ?? "").Length) * 0.7 * size;
            if (vertical)
            {
                yield return p - r * size - u * (w / 2);
                yield return p + u * (w / 2);
            }
            else
            {
                yield return p - r * (w / 2);
                yield return p + r * (w / 2) + u * size;
            }
        }

        /// <summary>Марка: без выноски — её габарит; с выноской — текст вокруг головы (2,5 мм высоты, 0,7 на знак).</summary>
        private static SheetBox TagBox(XYZ head, string text, XYZ[] box, XYZ r, XYZ u, double mm)
        {
            if (box != null) return Box(Corners8(box), r, u, mm);
            var size = 2.5 / mm;
            var w = Math.Max(1, (text ?? "").Length) * 0.7 * size;
            return Box(new[] { head - r * (w / 2) - u * (size / 2), head + r * (w / 2) + u * (size / 2) }, r, u, mm);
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
                options.SetClearAfterRollback(true);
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
                    var ids = f.GetFailingElementIds().Select(RevitCompat.Value).Take(5).ToList();
                    _errors.Add(f.GetDescriptionText() + (ids.Count > 0 ? " [" + string.Join(", ", ids) + "]" : ""));
                    rollback = true;
                }
            }
            return rollback ? FailureProcessingResult.ProceedWithRollBack : FailureProcessingResult.Continue;
        }
    }
}
