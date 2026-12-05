using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text;
using Autodesk.Revit.DB;
using Autodesk.Revit.DB.Structure;
using RASv2.RebarRecords.Logic;

namespace RASv2.RebarRecords
{
    /// <summary>Запись «вида представления» одного стержня на одном виде.</summary>
    public sealed class Entry
    {
        public ElementId RebarId;
        public string RebarUid;
        public RebarPresentationMode Mode;
        /// <summary>Стержень виден на виде (сборщик элементов вида его отдаёт).</summary>
        public bool Visible;
        /// <summary>Для режима «Выбранные» — номера скрытых стержней набора.</summary>
        public List<int> HiddenBars;
    }

    /// <summary>Вид и его записи.</summary>
    public sealed class ViewInfo
    {
        public View View;
        public string Name;
        /// <summary>Служебный элемент вида, где Revit хранит записи (номер вида + 1), или null.</summary>
        public ElementId ExtentId;
        public readonly List<Entry> Entries = new List<Entry>();
        /// <summary>Причина, по которой вид не чистится (null — чистится, если есть что).</summary>
        public string Skip;
        public string Owner;
        public int Cleared, Restored, Left;
        /// <summary>Записи одиночных стержней: Revit их не меняет и при копировании не трогает — не чистим.</summary>
        public int Singles;

        public int Invisible => Entries.Count(e => !e.Visible);
        public int VisibleCount => Entries.Count(e => e.Visible);
        public bool ToClean => Skip == null && Invisible > 0;
    }

    /// <summary>
    /// Revit без окон: подсчёт записей, проверка совместной работы, файл записей, очистка, сверка, отчёт. Почему и как —
    /// MODULE.md и DECISIONS.md модуля. Перенесено из отдельной dll «Очистка записей арматуры» (05.12.2026).
    /// </summary>
    public sealed class Cleaner
    {
        public const string Title = "Очистка записей арматуры";

        private static readonly ViewType[] Kinds =
        {
            ViewType.FloorPlan, ViewType.CeilingPlan, ViewType.EngineeringPlan, ViewType.AreaPlan, ViewType.Section,
            ViewType.Elevation, ViewType.Detail, ViewType.ThreeD
        };

        private readonly Document _doc;
        public readonly List<ViewInfo> Views = new List<ViewInfo>();
        public readonly List<string> Errors = new List<string>();
        public string Scope = "";
        public TimeSpan ScanTime, CleanTime;
        public string BackupPath, ReportPath;
        public bool Done;

        public Cleaner(Document doc)
        {
            _doc = doc;
        }

        public IEnumerable<ViewInfo> Cleanable => Views.Where(v => v.ToClean);

        // ---------------------------------------------------------------- виды

        private static bool Fits(View v) => v != null && !v.IsTemplate && Kinds.Contains(v.ViewType);

        /// <summary>
        /// Вид вида полностью, как в Revit (разработчик 05.12.2026: «План несущих конструкций», не сокращать): имя семейства
        /// типа вида из самого Revit; нет — своё полное.
        /// </summary>
        public static string KindName(View v)
        {
            try
            {
                if (v.Document.GetElement(v.GetTypeId()) is ViewFamilyType t && !string.IsNullOrWhiteSpace(t.FamilyName))
                    return t.FamilyName;
            }
            catch (Exception)
            {
                // нет типа (3D по умолчанию и т. п.) — ниже
            }
            switch (v.ViewType)
            {
                case ViewType.FloorPlan: return "План этажа";
                case ViewType.CeilingPlan: return "План потолка";
                case ViewType.EngineeringPlan: return "План несущих конструкций";
                case ViewType.AreaPlan: return "План зон";
                case ViewType.Section: return "Разрез";
                case ViewType.Elevation: return "Фасад";
                case ViewType.Detail: return "Узел";
                case ViewType.ThreeD: return "3D вид";
                default: return v.ViewType.ToString();
            }
        }

        public static int KindOrder(View v) => Array.IndexOf(Kinds, v.ViewType);

        /// <summary>
        /// Виды, служебный элемент которых (ExtentElem) занят другим человеком: вид — у кого. Модель не совместная или
        /// отсоединённая — пусто. Состояние — каким его последний раз видел Revit (как подсказка «Занят» в Revit).
        /// </summary>
        public static List<KeyValuePair<View, string>> Busy(Document doc, IEnumerable<View> views)
        {
            var res = new List<KeyValuePair<View, string>>();
            if (!doc.IsWorkshared || doc.IsDetached) return res;
            foreach (var v in views)
            {
                var ext = FindExtent(doc, v);
                if (ext == null) continue;
                if (WorksharingUtils.GetCheckoutStatus(doc, ext, out var owner) == CheckoutStatus.OwnedByOtherUser)
                    res.Add(new KeyValuePair<View, string>(v, owner));
            }
            return res;
        }

        public static List<View> AllViews(Document doc) =>
            new FilteredElementCollector(doc).OfClass(typeof(View)).Cast<View>().Where(Fits)
                .OrderBy(v => v.Id.Value).ToList();

        /// <summary>Выделенные в диспетчере виды; выделенный лист — все виды на нём.</summary>
        public static List<View> SelectedViews(Document doc, ICollection<ElementId> selection)
        {
            var res = new Dictionary<long, View>();
            foreach (var id in selection)
            {
                var e = doc.GetElement(id);
                if (e is ViewSheet sheet)
                {
                    foreach (var vid in sheet.GetAllPlacedViews())
                        if (doc.GetElement(vid) is View pv && Fits(pv)) res[pv.Id.Value] = pv;
                }
                else if (e is View v && Fits(v))
                {
                    res[v.Id.Value] = v;
                }
            }
            return res.Values.OrderBy(v => v.Id.Value).ToList();
        }

        // ---------------------------------------------------------------- защита

        /// <summary>
        /// Закрытые пользовательские рабочие наборы. Стержни в закрытом наборе на видах не видны — инструмент счёл бы
        /// их невидимыми и снял бы записи, которые на самом деле нужны (04.12.2026, копия OMAR со всеми закрытыми
        /// наборами: «видимых» оказалось 0 из 47 258).
        /// </summary>
        public List<string> ClosedWorksets()
        {
            if (!_doc.IsWorkshared) return new List<string>();
            return new FilteredWorksetCollector(_doc).OfKind(WorksetKind.UserWorkset).Where(w => !w.IsOpen)
                .Select(w => w.Name).OrderBy(n => n).ToList();
        }

        /// <summary>
        /// Подозрительно: записи есть, а видимых стержней с записями нет ни одного — Revit, похоже, не показывает
        /// стержни на видах. Тогда не чистим.
        /// </summary>
        public bool NothingVisible => Views.Sum(v => v.Entries.Count) > 0 && Views.Sum(v => v.VisibleCount) == 0;

        // ---------------------------------------------------------------- подсчёт

        /// <summary>
        /// Записи на видах. progress(текст, сделано, всего) → false — отмена. Возвращает false, если отменили.
        /// Модель не меняет.
        /// </summary>
        public bool Scan(IList<View> views, Func<string, int, int, bool> progress)
        {
            var sw = Stopwatch.StartNew();
            var rebars = new FilteredElementCollector(_doc).OfClass(typeof(Rebar)).Cast<Rebar>().ToList();
            for (var i = 0; i < views.Count; i++)
            {
                var v = views[i];
                if (progress != null && !progress($"Подсчёт: {v.Name}", i, views.Count)) return false;
                var vi = new ViewInfo { View = v, Name = $"{KindName(v)}: {v.Name}" };
                Views.Add(vi);
                try
                {
                    if (v.IsTemporaryHideIsolateActive()) vi.Skip = "включено временное скрытие или изоляция";
                }
                catch (Exception)
                {
                    // у вида нет временного скрытия — не мешает
                }

                HashSet<long> visible = null;
                foreach (var r in rebars)
                {
                    bool has;
                    try
                    {
                        has = r.HasPresentationOverrides(v);
                    }
                    catch (Exception ex)
                    {
                        // Revit не даёт читать записи на этом виде — у всех стержней так же
                        vi.Skip = "Revit не даёт прочитать записи на этом виде: " + ex.Message;
                        vi.Entries.Clear();
                        break;
                    }
                    if (!has) continue;
                    if (r.LayoutRule == RebarLayoutRule.Single)
                    {
                        vi.Singles++;
                        continue;
                    }
                    if (visible == null)
                    {
                        try
                        {
                            visible = new HashSet<long>(new FilteredElementCollector(_doc, v.Id).OfClass(typeof(Rebar))
                                .ToElementIds().Select(x => x.Value));
                        }
                        catch (Exception ex)
                        {
                            vi.Skip = "не удалось узнать, что видно на виде: " + ex.Message;
                            vi.Entries.Clear();
                            break;
                        }
                    }
                    var e = new Entry
                    {
                        RebarId = r.Id,
                        RebarUid = r.UniqueId,
                        Mode = r.GetPresentationMode(v),
                        Visible = visible.Contains(r.Id.Value)
                    };
                    if (e.Mode == RebarPresentationMode.Select) e.HiddenBars = HiddenBars(r, v);
                    vi.Entries.Add(e);
                }
                if (vi.Entries.Count > 0) vi.ExtentId = FindExtent(v);
                if (vi.ToClean && vi.ExtentId == null) vi.Skip = "не найден служебный элемент вида (ExtentElem)";
            }
            progress?.Invoke("Подсчёт закончен", views.Count, views.Count);
            ScanTime = sw.Elapsed;
            return true;
        }

        internal static List<int> HiddenBars(Rebar r, View v)
        {
            var res = new List<int>();
            for (var i = 0; i < r.NumberOfBarPositions; i++)
                if (r.IsBarHidden(v, i)) res.Add(i);
            return res;
        }

        /// <summary>Служебный элемент вида с записями: номер вида + 1, принадлежит виду, имя «ExtentElem».</summary>
        private ElementId FindExtent(View v) => FindExtent(_doc, v);

        internal static ElementId FindExtent(Document doc, View v)
        {
            var id = new ElementId(v.Id.Value + 1);
            var e = doc.GetElement(id);
            if (e == null || e.OwnerViewId != v.Id) return null;
            return e.Name == "ExtentElem" ? id : null;
        }

        // ---------------------------------------------------------------- совместная работа

        public bool Workshared => _doc.IsWorkshared && !_doc.IsDetached;

        /// <summary>Что мешает начать: служебные элементы видов, занятые другими или изменённые в центральной модели.</summary>
        public List<string> Obstacles()
        {
            var res = new List<string>();
            if (!Workshared) return res;
            foreach (var vi in Cleanable)
            {
                var status = WorksharingUtils.GetCheckoutStatus(_doc, vi.ExtentId, out var owner);
                if (status == CheckoutStatus.OwnedByOtherUser)
                {
                    vi.Owner = owner;
                    res.Add($"«{vi.Name}» — занят у {owner}");
                    continue;
                }
                var upd = WorksharingUtils.GetModelUpdatesStatus(_doc, vi.ExtentId);
                if (upd == ModelUpdatesStatus.UpdatedInCentral || upd == ModelUpdatesStatus.DeletedInCentral)
                    res.Add($"«{vi.Name}» — изменён в центральной модели: обновите модель до последней версии");
            }
            return res;
        }

        /// <summary>Занять служебные элементы видов без запросов. Возвращает, что занять не удалось.</summary>
        public List<string> Checkout()
        {
            var res = new List<string>();
            if (!Workshared) return res;
            var ids = Cleanable.Select(v => v.ExtentId).ToList();
            ICollection<ElementId> got;
            try
            {
                got = WorksharingUtils.CheckoutElements(_doc, ids);
            }
            catch (Exception ex)
            {
                res.Add("не удалось связаться с центральной моделью: " + ex.Message);
                return res;
            }
            var ok = new HashSet<long>(got.Select(x => x.Value));
            foreach (var vi in Cleanable.Where(v => !ok.Contains(v.ExtentId.Value)))
            {
                WorksharingUtils.GetCheckoutStatus(_doc, vi.ExtentId, out var owner);
                res.Add($"«{vi.Name}» — не удалось занять" + (string.IsNullOrEmpty(owner) ? "" : $" (занят у {owner})"));
            }
            return res;
        }

        // ---------------------------------------------------------------- файл записей

        /// <summary>Папка отчётов и запомненной папки файла записей — данные модуля на компьютере (задаёт модуль при запуске).</summary>
        public static string DataDir;

        internal static string Folder()
        {
            var dir = DataDir ?? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "RAS_v_2.0",
                "RAS-Rebar Records");
            Directory.CreateDirectory(dir);
            return dir;
        }

        private string Stamp() =>
            $"{string.Concat(_doc.Title.Split(Path.GetInvalidFileNameChars()))}_{DateTime.Now:yyyy-MM-dd_HH-mm-ss}";

        /// <summary>Текстовый файл рядом с записями и отчётами: «&lt;модель&gt;_&lt;время&gt;_&lt;suffix&gt;.txt».</summary>
        public string WriteText(string suffix, string text)
        {
            var path = Path.Combine(Folder(), Stamp() + "_" + suffix + ".txt");
            File.WriteAllText(path, text, new UTF8Encoding(true));
            return path;
        }

        /// <summary>
        /// Все записи (и видимых, и невидимых стержней) — в файл до очистки (путь выбирает BIM-специалист). Файл уже есть и он
        /// от этой модели — дополняется (RecordsFile.Merge). Возвращает, сколько прежних записей сохранено.
        /// </summary>
        public int WriteBackup(string path)
        {
            BackupPath = path;
            var fresh = new List<SavedRecord>();
            foreach (var vi in Views)
                foreach (var e in vi.Entries)
                    fresh.Add(new SavedRecord
                    {
                        ViewId = vi.View.Id.Value, ViewUid = vi.View.UniqueId, ViewName = vi.Name, RebarId = e.RebarId.Value,
                        RebarUid = e.RebarUid, Mode = e.Mode.ToString(), Visible = e.Visible, HiddenBars = e.HiddenBars
                    });
            var old = File.Exists(path) && SameModel(path) ? ReadRecords(path) : null;
            var all = RecordsFile.Merge(old, fresh, out var kept);
            var tmp = path + ".tmp";
            File.WriteAllText(tmp, RecordsFile.Format(_doc.PathName, DateTime.Now, _doc.Application.Username, all, kept),
                new UTF8Encoding(true));
            File.Copy(tmp, path, true);
            File.Delete(tmp);
            SetLastFolder(Path.GetDirectoryName(path));
            return kept;
        }

        /// <summary>Файл записей — от этой модели (строка «# модель:»).</summary>
        public bool SameModel(string path) => RecordsFile.SameModel(RecordsFile.Model(File.ReadLines(path)), _doc.PathName);

        public static List<SavedRecord> ReadRecords(string path) => RecordsFile.Parse(File.ReadLines(path));

        /// <summary>Имя файла записей по умолчанию — как у файла Revit.</summary>
        public string DefaultFileName() => RecordsFile.DefaultFileName(_doc.PathName, _doc.Title);

        private static string LastFolderFile => Path.Combine(Folder(), "папка файла записей.txt");

        /// <summary>Папка, куда сохраняли файл записей в прошлый раз (на этом компьютере), или «Документы».</summary>
        public static string LastFolder()
        {
            try
            {
                var dir = File.Exists(LastFolderFile) ? File.ReadAllText(LastFolderFile).Trim() : "";
                if (dir.Length > 0 && Directory.Exists(dir)) return dir;
            }
            catch (Exception)
            {
                // не прочиталось — «Документы»: это только удобство
            }
            return Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments);
        }

        public static void SetLastFolder(string dir)
        {
            try
            {
                File.WriteAllText(LastFolderFile, dir ?? "");
            }
            catch (Exception)
            {
                // не запомнили — в следующий раз «Документы»: это только удобство
            }
        }

        // ---------------------------------------------------------------- очистка и сверка

        private sealed class Quiet : IFailuresPreprocessor
        {
            public FailureProcessingResult PreprocessFailures(FailuresAccessor a)
            {
                foreach (var f in a.GetFailureMessages())
                    if (f.GetSeverity() == FailureSeverity.Warning) a.DeleteWarning(f);
                return FailureProcessingResult.Continue;
            }
        }

        private Transaction Start(string name) => Start(_doc, name);

        /// <summary>Транзакция, в которой предупреждения Revit не всплывают окнами.</summary>
        internal static Transaction Start(Document doc, string name)
        {
            var t = new Transaction(doc, name);
            var o = t.GetFailureHandlingOptions();
            o.SetFailuresPreprocessor(new Quiet());
            o.SetClearAfterRollback(true);
            t.SetFailureHandlingOptions(o);
            t.Start();
            return t;
        }

        /// <summary>
        /// Очистить записи невидимых стержней на видах, которые можно чистить, и сверить записи видимых.
        /// Всё — одна группа (один Ctrl+Z). Отмена или сбой — откат всего, возвращает false.
        /// </summary>
        public bool Clean(Func<string, int, int, bool> progress)
        {
            var sw = Stopwatch.StartNew();
            var views = Cleanable.ToList();
            var total = views.Sum(v => v.Invisible);
            using (var g = new TransactionGroup(_doc, "RAS: очистка записей арматуры"))
            {
                g.Start();
                using (var t = Start("RAS: очистка записей арматуры"))
                {
                    var done = 0;
                    foreach (var vi in views)
                    {
                        if (progress != null && !progress($"Очистка: {vi.View.Name}", done, total))
                        {
                            t.RollBack();
                            g.RollBack();
                            return false;
                        }
                        foreach (var e in vi.Entries.Where(x => !x.Visible))
                        {
                            done++;
                            try
                            {
                                ((Rebar)_doc.GetElement(e.RebarId)).ClearPresentationMode(vi.View);
                                vi.Cleared++;
                            }
                            catch (Exception ex)
                            {
                                Errors.Add($"«{vi.Name}», стержень {e.RebarId.Value}: {ex.Message}");
                            }
                        }
                    }
                    if (t.Commit() != TransactionStatus.Committed)
                    {
                        Errors.Add("Revit не принял очистку — ничего не изменено");
                        g.RollBack();
                        return false;
                    }
                }

                // сверка: записи видимых — как в файле, у невидимых записей не осталось
                using (var t = Start("RAS: сверка записей арматуры"))
                {
                    foreach (var vi in views)
                    {
                        foreach (var e in vi.Entries)
                        {
                            var r = (Rebar)_doc.GetElement(e.RebarId);
                            if (!e.Visible)
                            {
                                if (r.HasPresentationOverrides(vi.View)) vi.Left++;
                                continue;
                            }
                            if (Same(r, vi.View, e)) continue;
                            try
                            {
                                Restore(r, vi.View, e);
                                vi.Restored++;
                            }
                            catch (Exception ex)
                            {
                                Errors.Add($"«{vi.Name}», стержень {e.RebarId.Value}: запись не восстановлена — {ex.Message}");
                            }
                        }
                    }
                    if (t.Commit() != TransactionStatus.Committed)
                    {
                        Errors.Add("Revit не принял сверку — очистка отменена");
                        g.RollBack();
                        return false;
                    }
                }
                g.Assimilate();
            }
            CleanTime = sw.Elapsed;
            Done = true;
            return true;
        }

        private static bool Same(Rebar r, View v, Entry e)
        {
            if (!r.HasPresentationOverrides(v) || r.GetPresentationMode(v) != e.Mode) return false;
            return e.Mode != RebarPresentationMode.Select || HiddenBars(r, v).SequenceEqual(e.HiddenBars);
        }

        internal static void Restore(Rebar r, View v, Entry e)
        {
            r.SetPresentationMode(v, e.Mode);
            if (e.Mode != RebarPresentationMode.Select) return;
            var hidden = new HashSet<int>(e.HiddenBars);
            for (var i = 0; i < r.NumberOfBarPositions; i++) r.SetBarHiddenStatus(v, i, hidden.Contains(i));
        }

        // ---------------------------------------------------------------- отчёт

        public string WriteReport(IEnumerable<string> obstacles = null)
        {
            ReportPath = Path.Combine(Folder(), Stamp() + "_отчёт.txt");
            var sb = new StringBuilder();
            sb.AppendLine(Title);
            sb.AppendLine($"Модель: {_doc.PathName}");
            sb.AppendLine($"{DateTime.Now:dd.MM.yyyy HH:mm:ss}, {_doc.Application.Username}; охват: {Scope}");
            sb.AppendLine($"Подсчёт: {ScanTime.TotalSeconds:0} с" + (Done ? $"; очистка и сверка: {CleanTime.TotalSeconds:0} с" : ""));
            if (BackupPath != null) sb.AppendLine($"Файл записей до очистки: {BackupPath}");
            sb.AppendLine();
            var withEntries = Views.Where(v => v.Entries.Count > 0).ToList();
            sb.AppendLine($"Видов просмотрено: {Views.Count}; с записями: {withEntries.Count}; " +
                          $"с записями невидимых стержней: {Views.Count(v => v.Invisible > 0)}");
            sb.AppendLine($"Записей всего: {Views.Sum(v => v.Entries.Count)}; у невидимых стержней: {Views.Sum(v => v.Invisible)}; " +
                          $"у видимых: {Views.Sum(v => v.VisibleCount)}");
            var singles = Views.Sum(v => v.Singles);
            if (singles > 0)
                sb.AppendLine($"Записей одиночных стержней (не чистим: Revit их не меняет и при копировании не трогает): {singles}");
            if (Done)
                sb.AppendLine($"Очищено: {Views.Sum(v => v.Cleared)}; восстановлено при сверке: {Views.Sum(v => v.Restored)}; " +
                              $"осталось у невидимых: {Views.Sum(v => v.Left)}");
            else
                sb.AppendLine("Модель не изменена.");

            var obst = obstacles?.ToList();
            if (obst != null && obst.Count > 0)
            {
                sb.AppendLine();
                sb.AppendLine("ПОЧЕМУ НЕ НАЧАТО:");
                foreach (var o in obst) sb.AppendLine("  " + o);
            }
            if (Errors.Count > 0)
            {
                sb.AppendLine();
                sb.AppendLine("ОШИБКИ:");
                foreach (var e in Errors) sb.AppendLine("  " + e);
            }
            var skipped = Views.Where(v => v.Skip != null).ToList();
            if (skipped.Count > 0)
            {
                sb.AppendLine();
                sb.AppendLine("ПРОПУЩЕННЫЕ ВИДЫ:");
                foreach (var v in skipped)
                    sb.AppendLine($"  {v.View.Id.Value}\t{v.Name}\t{v.Skip}; записей у невидимых: {v.Invisible}");
            }
            sb.AppendLine();
            sb.AppendLine("ПО ВИДАМ (код, вид, записей, у невидимых, у видимых, очищено, восстановлено, осталось):");
            foreach (var v in withEntries.OrderByDescending(x => x.Invisible))
                sb.AppendLine(string.Join("\t", v.View.Id.Value, v.Name, v.Entries.Count, v.Invisible, v.VisibleCount,
                    v.Cleared, v.Restored, v.Left) + (v.Skip != null ? "\tпропущен: " + v.Skip : ""));
            File.WriteAllText(ReportPath, sb.ToString(), new UTF8Encoding(true));
            return ReportPath;
        }
    }
}
