using System.Collections.Generic;
using RASv2.Core;

namespace RASv2.RebarRecords
{
    /// <summary>
    /// Модуль «RAS-Rebar Records» — записи «вида представления» арматуры на видах: анализ, очистка лишних, восстановление
    /// из файла (MODULE.md, DECISIONS.md). Ядро находит его в RASv2.RebarRecords.dll и запускает.
    /// </summary>
    public sealed class RebarRecordsModule : IModule
    {
        public string Id => "RebarRecords";
        public string Title => "RAS-Rebar Records";

        // только Revit 2026 (разработчик 05.12.2026); под 2023 собирается одно это описание — «О плагине» скажет «не работает»
        public IReadOnlyList<int> RevitYears => new[] { 2026 };

#if REVIT2026
        private RecordsApp _app;

        public void Start(IModuleContext context)
        {
            _app = new RecordsApp();
            _app.Start(context);
        }
#else
        public void Start(IModuleContext context) { }
#endif

        public void Stop() { }
    }
}
