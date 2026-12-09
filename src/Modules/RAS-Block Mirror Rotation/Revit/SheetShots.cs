using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Autodesk.Revit.DB;

namespace RASv2.BlockMirrorRotation.Revit
{
    /// <summary>
    /// Снимки листов до отражения и после восстановления — для разбора с разработчиком (12.11.2026: «показывать, что было и что
    /// получилось, чтобы сразу видно, что и куда подправить»). Каждый лист — PNG с именем «номер имя.png» в папке «до» или «после»:
    /// имена листов отражение не меняет, пары совпадают по имени файла; кадр — лист целиком, одна ширина.
    /// </summary>
    internal static class SheetShots
    {
        private const int Width = 3000;

        /// <summary>Листы файла; filter — часть номера или имени (пусто — все).</summary>
        public static List<ViewSheet> Sheets(Document doc, string filter)
        {
            var f = (filter ?? "").Trim();
            return new FilteredElementCollector(doc).OfClass(typeof(ViewSheet)).Cast<ViewSheet>()
                .Where(s => !s.IsTemplate && !s.IsPlaceholder)
                .Where(s => f.Length == 0 || Contains(s.SheetNumber, f) || Contains(s.Name, f))
                .OrderBy(s => s.SheetNumber, StringComparer.CurrentCultureIgnoreCase).ToList();
        }

        private static bool Contains(string s, string part) => (s ?? "").IndexOf(part, StringComparison.CurrentCultureIgnoreCase) >= 0;

        /// <summary>Выгрузить листы в folder; не вышло — строки в errors, остальные идут дальше. Сколько выгружено.</summary>
        public static int Export(Document doc, IList<ElementId> sheets, string folder, Action<int, string> step, List<string> errors)
        {
            Directory.CreateDirectory(folder);
            // Revit сам дописывает к имени файла тип и имя вида — выгружаем во временную подпапку и переименовываем
            var temp = Path.Combine(folder, "~выгрузка");
            var done = 0;
            for (var i = 0; i < sheets.Count; i++)
            {
                var sheet = doc.GetElement(sheets[i]) as ViewSheet;
                if (sheet == null) continue;
                var name = FileName(sheet);
                step?.Invoke(i, sheet.SheetNumber + " " + sheet.Name);
                try
                {
                    if (Directory.Exists(temp)) Directory.Delete(temp, true);
                    Directory.CreateDirectory(temp);
                    var options = new ImageExportOptions
                    {
                        ExportRange = ExportRange.SetOfViews, FilePath = Path.Combine(temp, "лист"), ZoomType = ZoomFitType.FitToPage,
                        PixelSize = Width, FitDirection = FitDirectionType.Horizontal, ImageResolution = ImageResolution.DPI_150,
                        HLRandWFViewsFileType = ImageFileType.PNG, ShadowViewsFileType = ImageFileType.PNG,
                    };
                    options.SetViewsAndSheets(new List<ElementId> { sheet.Id });
                    doc.ExportImage(options);
                    var file = Directory.GetFiles(temp, "*.png").FirstOrDefault();
                    if (file == null)
                    {
                        errors.Add(sheet.SheetNumber + " " + sheet.Name + ": Revit не выгрузил картинку");
                        continue;
                    }
                    var target = Path.Combine(folder, name + ".png");
                    if (File.Exists(target)) File.Delete(target);
                    File.Move(file, target);
                    done++;
                }
                catch (Exception ex) when (ex is Autodesk.Revit.Exceptions.ApplicationException || ex is IOException || ex is UnauthorizedAccessException)
                {
                    errors.Add(sheet.SheetNumber + " " + sheet.Name + ": " + ex.Message);
                }
            }
            try
            {
                if (Directory.Exists(temp)) Directory.Delete(temp, true);
            }
            catch (IOException)
            {
                // временная подпапка занята — останется, не мешает
            }
            return done;
        }

        /// <summary>«КЖ-12 План 1 этажа» без знаков, недопустимых в имени файла.</summary>
        private static string FileName(ViewSheet sheet)
        {
            var raw = (sheet.SheetNumber + " " + sheet.Name).Trim();
            var bad = Path.GetInvalidFileNameChars();
            var s = new string(raw.Select(c => bad.Contains(c) ? '_' : c).ToArray());
            return s.Length > 120 ? s.Substring(0, 120) : s;
        }
    }
}
