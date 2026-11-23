using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.Serialization;

namespace RASv2.ClashAnalysis.Logic
{
    /// <summary>Какие NWC в NWF после её последней сборки (по путям) — заметить замену модели до запуска.</summary>
    [DataContract]
    public sealed class NwfModels
    {
        [DataMember(Order = 1)] public string Nwf { get; set; }
        [DataMember(Order = 2)] public List<string> Models { get; set; } = new List<string>();
        [DataMember(Order = 3)] public DateTime At { get; set; } = DateTime.Now;
    }

    /// <summary>Одна замена: что, было, станет; Left — останется в NWF (плагин не убирает).</summary>
    public sealed class NwcReplacement
    {
        public string Where { get; set; }
        public string Name { get; set; }
        public string Was { get; set; }
        public string Becomes { get; set; }
        public string Why { get; set; }
        public bool Left { get; set; }

        public override string ToString() =>
            Left
                ? $"• {Where}: останется модель «{Name}» — у строки её больше нет; плагин её не убирает — уберите в Navisworks руками, иначе она попадёт в проверки\n    {Was}"
                : $"• {Where}: «{Name}» — {Why}\n    было:   {Was}\n    станет: {Becomes}";
    }

    /// <summary>
    /// Предупреждение перед запуском о замене NWC (разработчик, 23.11.2026: «добавляем стороннюю NWC — пусть плагин пишет, что
    /// сделает, пути и так далее»): готовая NWC заменит в папке задачи другую NWC (выгруженную из прежней модели, положенную
    /// руками, из другого файла подрядчика); в NWF модель с тем же именем будет взята из другой папки; в NWF останется модель,
    /// которой у строки больше нет. Что в NWF — по записи после её последней сборки (NwfModels): из самого файла NWF без
    /// Navisworks не прочитать. Без Revit — проверяется тестами.
    /// </summary>
    public static class NwcReplace
    {
        /// <summary>Готовые NWC, которые заменят в папке задачи NWC другого происхождения (обычное обновление файла подрядчика — не замена).</summary>
        public static List<NwcReplacement> Folder(IEnumerable<NwcJob> jobs, IList<ReadyCopy> known, Func<string, bool> exists, Func<string, string> stamp)
        {
            var list = new List<NwcReplacement>();
            foreach (var j in jobs.Where(j => j.Ready != null && j.Skip == null && !j.Off))
            {
                var last = known.LastOrDefault(k => string.Equals(k.Target, j.NwcPath, StringComparison.OrdinalIgnoreCase));
                if (ReadyNwc.Decide(j.Ready, j.NwcPath, last, exists, stamp, out _) != ReadyAction.Copy || !exists(j.NwcPath)) continue;
                var otherSource = last != null && !string.Equals(last.Source, j.Ready, StringComparison.OrdinalIgnoreCase);
                if (last != null && !otherSource) continue;
                list.Add(new NwcReplacement
                {
                    Where = "папка NWC", Name = ExportNodes.FileName(j.NwcPath), Was = j.NwcPath, Becomes = "копия " + j.Ready,
                    Why = otherSource
                        ? "в папке — копия другого файла подрядчика (" + last.Source + "); будет заменена копией выбранного"
                        : "в папке — NWC не из выбранного файла (выгружена из прежней модели или положена руками); будет заменена копией готовой",
                });
            }
            return list;
        }

        /// <summary>NWF строки: модели, которые будут взяты из другой папки, и модели, которые останутся в ней лишними.</summary>
        public static List<NwcReplacement> Nwf(NwfPlan plan, NwfModels last, Func<string, bool> exists)
        {
            var list = new List<NwcReplacement>();
            if (plan.Skip != null || plan.ReportsOnly || last == null || !exists(plan.NwfPath)) return list;
            var nwf = "NWF «" + ExportNodes.FileName(plan.NwfPath) + "»";
            NwfTool.Diff(last.Models, plan.Nwcs.Where(exists), out _, out var elsewhere, out var extra);
            foreach (var n in elsewhere)
            {
                var old = last.Models.First(m => string.Equals(Path.GetFileName(m), Path.GetFileName(n), StringComparison.OrdinalIgnoreCase));
                list.Add(new NwcReplacement
                {
                    Where = nwf, Name = Path.GetFileName(n), Was = old, Becomes = n,
                    Why = "модель с тем же именем — из другой папки; прежняя будет убрана, добавлена эта",
                });
            }
            foreach (var h in extra)
                list.Add(new NwcReplacement { Where = nwf, Name = Path.GetFileName(h), Was = h, Left = true });
            return list;
        }

        /// <summary>
        /// Что записать после сборки NWF: NWC строки, которые есть на диске, и прежние модели с другими именами — они в NWF остались
        /// (плагин лишние не убирает).
        /// </summary>
        public static NwfModels After(NwfPlan plan, NwfModels last, Func<string, bool> exists)
        {
            var now = plan.Nwcs.Where(exists).ToList();
            var names = new HashSet<string>(now.Select(Path.GetFileName), StringComparer.OrdinalIgnoreCase);
            var left = (last?.Models ?? new List<string>()).Where(m => !names.Contains(Path.GetFileName(m) ?? "")).ToList();
            return new NwfModels { Nwf = plan.NwfPath, Models = now.Concat(left).ToList() };
        }
    }
}
