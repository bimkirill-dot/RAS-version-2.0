using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using Autodesk.Revit.DB;
using Autodesk.Revit.DB.Structure;
using RASv2.RebarRecords.Logic;

namespace RASv2.RebarRecords
{
    /// <summary>
    /// «Восстановить»: вернуть записи «вида представления» из файла записей на выбранных видах. Только стержням, которые на
    /// виде сейчас видны (невидимому запись вернула бы ту же беду с занятыми видами), и только если у стержня на виде нет
    /// своей записи (её поставил человек после очистки — не затираем). Один Ctrl+Z.
    /// </summary>
    public sealed class Restorer
    {
        public const string Title = "Восстановление записей арматуры";

        /// <summary>Что вернуть на одном виде.</summary>
        public sealed class Plan
        {
            public View View;
            public ElementId ExtentId;
            public readonly List<KeyValuePair<Rebar, SavedRecord>> Items = new List<KeyValuePair<Rebar, SavedRecord>>();
            public int Restored;
        }

        private readonly Document _doc;
        public readonly List<Plan> Plans = new List<Plan>();
        /// <summary>Пропущено: причина — сколько.</summary>
        public readonly Dictionary<string, int> Skipped = new Dictionary<string, int>();
        public readonly List<string> Errors = new List<string>();
        public readonly List<string> Lines = new List<string>();
        public int InFile, ForViews;

        public Restorer(Document doc)
        {
            _doc = doc;
        }

        private void Skip(string why, string line)
        {
            Skipped[why] = Skipped.TryGetValue(why, out var n) ? n + 1 : 1;
            Lines.Add($"    пропущен — {why}: {line}");
        }

        /// <summary>Что из файла можно вернуть на этих видах. Модель не меняет.</summary>
        public void Prepare(IList<View> views, List<SavedRecord> records, Func<string, int, int, bool> progress)
        {
            InFile = records.Count;
            var byUid = records.GroupBy(r => r.ViewUid).ToDictionary(g => g.Key, g => g.ToList());
            for (var i = 0; i < views.Count; i++)
            {
                var v = views[i];
                if (progress != null && !progress($"Подготовка: {v.Name}", i, views.Count)) throw new OperationCanceledException();
                if (!byUid.TryGetValue(v.UniqueId, out var list)) continue;
                ForViews += list.Count;
                Lines.Add($"{Cleaner.KindName(v)}: {v.Name} (Id {v.Id.Value}) — записей в файле {list.Count}");
                var visible = new HashSet<long>(new FilteredElementCollector(_doc, v.Id).OfClass(typeof(Rebar)).ToElementIds()
                    .Select(x => x.Value));
                var plan = new Plan { View = v, ExtentId = Cleaner.FindExtent(_doc, v) };
                foreach (var s in list)
                {
                    var line = $"{s.RebarId} ({s.Mode})";
                    if (!(_doc.GetElement(s.RebarUid) is Rebar r))
                    {
                        Skip("стержня больше нет в модели", line);
                        continue;
                    }
                    if (ModeOf(s) == null)
                    {
                        Skip("непонятный режим в файле", line);
                        continue;
                    }
                    if (!visible.Contains(r.Id.Value))
                    {
                        Skip("стержень на виде не виден", line);
                        continue;
                    }
                    if (r.LayoutRule == RebarLayoutRule.Single)
                    {
                        Skip("одиночный стержень", line);
                        continue;
                    }
                    if (r.HasPresentationOverrides(v))
                    {
                        Skip(Same(r, v, s) ? "запись уже как в файле" : "у стержня уже своя запись", line);
                        continue;
                    }
                    plan.Items.Add(new KeyValuePair<Rebar, SavedRecord>(r, s));
                    Lines.Add($"    вернуть: {line}");
                }
                if (plan.Items.Count > 0) Plans.Add(plan);
            }
            progress?.Invoke("Подготовка закончена", views.Count, views.Count);
        }

        public int Count => Plans.Sum(p => p.Items.Count);

        /// <summary>Режим из файла («All», «Select»…); непонятный — null.</summary>
        private static RebarPresentationMode? ModeOf(SavedRecord s) =>
            Enum.TryParse(s.Mode, out RebarPresentationMode m) && Enum.IsDefined(typeof(RebarPresentationMode), m) ? m : (RebarPresentationMode?)null;

        private static bool Same(Rebar r, View v, SavedRecord s)
        {
            var mode = ModeOf(s).Value;
            if (r.GetPresentationMode(v) != mode) return false;
            return mode != RebarPresentationMode.Select ||
                   Cleaner.HiddenBars(r, v).SequenceEqual(s.HiddenBars ?? new List<int>());
        }

        public bool Workshared => _doc.IsWorkshared && !_doc.IsDetached;

        /// <summary>Виды, служебный элемент которых занят другим человеком: вид — у кого.</summary>
        public List<KeyValuePair<View, string>> Busy() => Cleaner.Busy(_doc, Plans.Select(p => p.View));

        /// <summary>Занять служебные элементы видов. Возвращает, что занять не удалось.</summary>
        public List<string> Checkout()
        {
            var res = new List<string>();
            if (!Workshared) return res;
            var ids = Plans.Where(p => p.ExtentId != null).Select(p => p.ExtentId).ToList();
            try
            {
                var got = new HashSet<long>(WorksharingUtils.CheckoutElements(_doc, ids).Select(x => x.Value));
                foreach (var p in Plans.Where(p => p.ExtentId != null && !got.Contains(p.ExtentId.Value)))
                {
                    WorksharingUtils.GetCheckoutStatus(_doc, p.ExtentId, out var owner);
                    res.Add($"«{p.View.Name}» — не удалось занять" + (string.IsNullOrEmpty(owner) ? "" : $" (занят у {owner})"));
                }
            }
            catch (Exception ex)
            {
                res.Add("не удалось связаться с центральной моделью: " + ex.Message);
            }
            return res;
        }

        /// <summary>Вернуть записи. false — отменили или Revit не принял (модель как до запуска).</summary>
        public bool Run(Func<string, int, int, bool> progress)
        {
            var total = Count;
            var done = 0;
            using (var g = new TransactionGroup(_doc, "RAS: восстановление записей арматуры"))
            {
                g.Start();
                using (var t = Cleaner.Start(_doc, "RAS: восстановление записей арматуры"))
                {
                    foreach (var p in Plans)
                    {
                        if (progress != null && !progress($"Восстановление: {p.View.Name}", done, total))
                        {
                            t.RollBack();
                            g.RollBack();
                            return false;
                        }
                        foreach (var it in p.Items)
                        {
                            done++;
                            var s = it.Value;
                            try
                            {
                                var mode = ModeOf(s).Value;
                                var e = new Entry { RebarId = it.Key.Id, RebarUid = s.RebarUid, Mode = mode, Visible = true, HiddenBars = s.HiddenBars };
                                if (mode == RebarPresentationMode.Select && s.HiddenBars != null &&
                                    s.HiddenBars.Any(i => i >= it.Key.NumberOfBarPositions))
                                {
                                    // в наборе стало меньше стержней — выбор по номерам не точен, вернуть, что совпадает
                                    e.HiddenBars = s.HiddenBars.Where(i => i < it.Key.NumberOfBarPositions).ToList();
                                    Errors.Add($"«{p.View.Name}», стержень {it.Key.Id.Value}: в наборе стало {it.Key.NumberOfBarPositions} " +
                                               "стержней — выбор «Выбранные» восстановлен частично, проверьте");
                                }
                                Cleaner.Restore(it.Key, p.View, e);
                                p.Restored++;
                            }
                            catch (Exception ex)
                            {
                                Errors.Add($"«{p.View.Name}», стержень {it.Key.Id.Value}: {ex.Message}");
                            }
                        }
                    }
                    if (t.Commit() != TransactionStatus.Committed)
                    {
                        Errors.Add("Revit не принял восстановление — ничего не изменено");
                        g.RollBack();
                        return false;
                    }
                }
                g.Assimilate();
            }
            return true;
        }

        public string Report(Cleaner files, string source)
        {
            var sb = new StringBuilder();
            sb.AppendLine($"{Title} — {_doc.Title}, {DateTime.Now:dd.MM.yyyy HH:mm}");
            sb.AppendLine($"Файл записей: {source}");
            sb.AppendLine($"Записей в файле: {InFile}, для выбранных видов: {ForViews}, вернуть: {Count}, возвращено: {Plans.Sum(p => p.Restored)}");
            foreach (var kv in Skipped) sb.AppendLine($"Пропущено — {kv.Key}: {kv.Value}");
            if (Errors.Count > 0)
            {
                sb.AppendLine();
                sb.AppendLine("Замечания:");
                foreach (var e in Errors) sb.AppendLine("    " + e);
            }
            sb.AppendLine();
            foreach (var l in Lines) sb.AppendLine(l);
            return files.WriteText("восстановление", sb.ToString());
        }
    }
}
