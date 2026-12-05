using Autodesk.Revit.Attributes;
using Autodesk.Revit.DB;
using Autodesk.Revit.UI;

namespace RASv2.RebarRecords
{
    /// <summary>«Записи арматуры» (RecordsApp).</summary>
    [Transaction(TransactionMode.Manual)]
    public sealed class CleanCommand : IExternalCommand
    {
        public Result Execute(ExternalCommandData commandData, ref string message, ElementSet elements)
        {
            RecordsApp.Instance?.Run(commandData.Application);
            return Result.Succeeded;
        }
    }
}
