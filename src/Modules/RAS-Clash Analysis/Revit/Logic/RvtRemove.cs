using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;

namespace RASv2.ClashAnalysis.Logic
{
    /// <summary>
    /// Что удалять из модели перед сохранением RVT для заказчика (разработчик, 18.11.2026: «вынесем отдельными пунктами: удалять
    /// связи, IFC, картинки, DWG — все или кроме тех, что на листах»): связи Revit, IFC, изображения и PDF, DWG (список), DXF, DGN,
    /// SKP, SAT, прочие CAD, облака точек. Без Revit — проверяется тестами; удаляет NwcExporter.
    /// </summary>
    public static class RvtRemove
    {
        /// <summary>DWG: удалять все (по умолчанию, как было до 18.11.2026).</summary>
        public const int DwgAll = 0;
        /// <summary>DWG: все, кроме вставленных на листы и на виды, размещённые на листах.</summary>
        public const int DwgExceptSheets = 1;
        /// <summary>DWG: не удалять.</summary>
        public const int DwgKeep = 2;

        /// <summary>Подписи списка «DWG» — по номеру варианта.</summary>
        public static readonly string[] DwgTitles = { "Удалять все", "Все, кроме тех, что на листах", "Не удалять" };

        /// <summary>Пункт «удалять» — подпись, подсказка, как прочитать и записать «оставить» в настройках.</summary>
        public sealed class Item
        {
            public string Key { get; set; }
            public string Title { get; set; }
            public string Tip { get; set; }
            public Func<RvtOptions, bool> Keep { get; set; }
            public Action<RvtOptions, bool> SetKeep { get; set; }
        }

        /// <summary>Галочки «удалять» по порядку (DWG — отдельно, списком).</summary>
        public static readonly Item[] Items =
        {
            new Item { Key = "revit", Title = "Связи Revit", Tip = "Связанные модели Revit", Keep = o => o.KeepRevitLinks, SetKeep = (o, v) => o.KeepRevitLinks = v },
            new Item { Key = "ifc", Title = "IFC", Tip = "Связанные IFC", Keep = o => o.KeepIfc, SetKeep = (o, v) => o.KeepIfc = v },
            new Item { Key = "image", Title = "Изображения и PDF", Tip = "Растровые изображения и PDF-подложки — со всех видов и листов", Keep = o => o.KeepImages, SetKeep = (o, v) => o.KeepImages = v },
            new Item { Key = "dxf", Title = "DXF", Tip = "Связанные и импортированные DXF", Keep = o => o.KeepDxf, SetKeep = (o, v) => o.KeepDxf = v },
            new Item { Key = "dgn", Title = "DGN", Tip = "Связанные и импортированные DGN", Keep = o => o.KeepDgn, SetKeep = (o, v) => o.KeepDgn = v },
            new Item { Key = "skp", Title = "SKP", Tip = "Связанные и импортированные SketchUp", Keep = o => o.KeepSkp, SetKeep = (o, v) => o.KeepSkp = v },
            new Item { Key = "sat", Title = "SAT", Tip = "Связанные и импортированные SAT (ACIS)", Keep = o => o.KeepSat, SetKeep = (o, v) => o.KeepSat = v },
            new Item { Key = "cad", Title = "Прочие CAD", Tip = "Другие связанные и импортированные форматы: 3DM, OBJ, STL, AXM…", Keep = o => o.KeepOtherCad, SetKeep = (o, v) => o.KeepOtherCad = v },
            new Item { Key = "cloud", Title = "Облака точек", Tip = "Облака точек (RCP, RCS)", Keep = o => o.KeepPointClouds, SetKeep = (o, v) => o.KeepPointClouds = v },
        };

        /// <summary>Формат CAD по имени файла связи или вставки: dwg, dxf, dgn, skp, sat; другое и без расширения — cad.</summary>
        public static string CadKind(string name)
        {
            string ext;
            try
            {
                ext = Path.GetExtension((name ?? "").Trim()).TrimStart('.').ToLowerInvariant();
            }
            catch (ArgumentException)
            {
                ext = "";
            }
            return ext == "dwg" || ext == "dxf" || ext == "dgn" || ext == "skp" || ext == "sat" ? ext : "cad";
        }

        /// <summary>Удалять ли CAD этого формата (dwg — по списку: «не удалять» — нет, иначе — да; «кроме листов» решает вставка).</summary>
        public static bool RemovesCad(RvtOptions o, string kind)
        {
            switch (kind)
            {
                case "dwg": return o.Dwg != DwgKeep;
                case "dxf": return !o.KeepDxf;
                case "dgn": return !o.KeepDgn;
                case "skp": return !o.KeepSkp;
                case "sat": return !o.KeepSat;
                default: return !o.KeepOtherCad;
            }
        }

        /// <summary>
        /// Вставку DWG оставить: «кроме тех, что на листах» и вставка — на листе или на виде, размещённом на листе (разработчик,
        /// 18.11.2026: «и на видах, размещённых на листах»); вставка не в виде (в модели) — удаляется.
        /// </summary>
        public static bool KeepsDwgInstance(RvtOptions o, bool onSheetOrPlacedView) => o.Dwg == DwgExceptSheets && onSheetOrPlacedView;

        /// <summary>Для журнала: «удалять: связи Revit, IFC…; DWG — все, кроме тех, что на листах; оставить: SKP».</summary>
        public static string Describe(RvtOptions o)
        {
            var removed = Items.Where(i => !i.Keep(o)).Select(i => i.Title).ToList();
            var kept = Items.Where(i => i.Keep(o)).Select(i => i.Title).ToList();
            var dwg = o.Dwg >= 0 && o.Dwg < DwgTitles.Length ? DwgTitles[o.Dwg] : DwgTitles[0];
            return "удалять: " + (removed.Count > 0 ? string.Join(", ", removed) : "—") + "; DWG — " + char.ToLower(dwg[0]) + dwg.Substring(1)
                   + (kept.Count > 0 ? "; оставить: " + string.Join(", ", kept) : "");
        }
    }
}
