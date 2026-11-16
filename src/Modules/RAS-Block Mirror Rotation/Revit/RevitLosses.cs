using System.Collections.Generic;
using System.Linq;
using Autodesk.Revit.DB;

namespace RASv2.BlockMirrorRotation.Revit
{
    /// <summary>Сообщение Revit во время «Отразить проект»: текст, ошибка ли, о каких элементах.</summary>
    internal sealed class RevitFailure
    {
        public string Text;
        public bool Error;
        public List<ElementId> Ids;
    }

    /// <summary>
    /// Что Revit удалил или не смог отразить сам (разработчик, 16.11.2026: «хотя бы отображать, где, на каком листе и на каком
    /// виде произошли изменения, чтобы специалист мог зайти и подправить»): на прогоне Фм-1 — 390 стержней удалены
    /// («Невозможно определить форму арматурного стержня»), 402 элемента не отражены. Элемент на видах листов — строка итога
    /// с видом; щелчок — вид, элемент (удалён — его основа).
    /// </summary>
    internal static class RevitLosses
    {
        // больше элементов в сообщении — это итог всей команды («успешно обработаны элементы 122930»), а не сбой
        public const int MaxIds = 5000;

        public static RevitFailure Of(FailureMessageAccessor m)
        {
            var text = (m.GetDescriptionText() ?? "").Replace("\r", " ").Replace("\n", " ").Trim();
            return new RevitFailure { Text = text, Error = m.GetSeverity() != FailureSeverity.Warning, Ids = m.GetFailingElementIds().ToList() };
        }

        /// <summary>Строки итога; elsewhere — элементов не на видах листов (только в журнале числом).</summary>
        public static void AddRows(Document doc, Snapshot snap, IEnumerable<RevitFailure> failures, Report report)
        {
            var texts = new Dictionary<ElementId, List<string>>();
            foreach (var f in failures)
            {
                if (f.Ids.Count > MaxIds) continue;
                foreach (var id in f.Ids)
                {
                    if (!texts.TryGetValue(id, out var list)) texts[id] = list = new List<string>();
                    if (!list.Contains(f.Text)) list.Add(f.Text);
                }
            }
            foreach (var kv in texts)
            {
                if (!snap.ModelViews.TryGetValue(kv.Key, out var views) || views.Count == 0)
                {
                    report.RevitElsewhere++;
                    continue;
                }
                var alive = doc.GetElement(kv.Key) != null;
                if (alive) report.RevitKept++;
                else report.RevitDeleted++;
                var problem = "Revit при отражении: " + string.Join("; ", kv.Value) +
                              (alive ? " — проверьте элемент" : " — Revit удалил элемент, восстановите вручную");
                if (views.Count > 1)
                    problem += "; виден ещё на видах: " + string.Join(", ", views.Skip(1).Take(3).Select(v => "«" + (doc.GetElement(v) as View)?.Name + "»")) +
                               (views.Count > 4 ? " и ещё " + (views.Count - 4) : "");
                ElementId show = null;
                if (alive) show = kv.Key;
                else if (snap.Hosts.TryGetValue(kv.Key, out var host) && doc.GetElement(host) != null) show = host;
                report.Add(doc.GetElement(views[0]) as View, show, snap.ModelNames[kv.Key] + (alive ? "" : " (удалён)"), problem);
            }
        }
    }
}
