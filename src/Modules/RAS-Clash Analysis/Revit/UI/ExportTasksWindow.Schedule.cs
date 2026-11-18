using System;
using System.Collections.Generic;
using System.Linq;
using System.Windows;
using System.Windows.Media;
using RASv2.ClashAnalysis.Export;
using RASv2.ClashAnalysis.Logic;

namespace RASv2.ClashAnalysis.UI
{
    /// <summary>
    /// Расписание в окне задач (DECISIONS.md модуля, «Расписание задач», 18.11.2026): столбец ближайшего запуска в списке; запуск по
    /// расписанию — в Revit, открытом планировщиком Windows (без вопросов, по очереди, потом Revit закрывается); «Выполнить сейчас» и
    /// «Повторить ошибки» из окна пропусков.
    /// </summary>
    public partial class ExportTasksWindow
    {
        private static void LogError(string what, Exception ex) => RASv2.Core.Log.Write("ClashAnalysis", what, ex);

        // что уже передано в планировщик Windows — перестановка только когда расписания изменились
        private string _scheduleSig;

        /// <summary>Столбец «🕓» — ближайший запуск строки (своё расписание или от строки выше); пропущен — оранжевым.</summary>
        private void ShowSchedules(List<RowItem> items)
        {
            var owners = ScheduleBook.Owners(_roots);
            var sig = string.Join(";", owners.Select(o => ScheduleBook.KeyOf(o) + "=" + o.Settings.Schedule.Signature));
            if (sig != _scheduleSig)
            {
                _scheduleSig = sig;
                ScheduleTask.Update(_roots, LogError);
            }
            _layout.ShowSchedule(owners.Count > 0);
            if (owners.Count == 0) return;
            var book = ScheduleBook.Load();
            var now = DateTime.Now;
            // оранжевый — заметно и в светлой, и в тёмной теме (своей кисти «внимание» у ядра нет)
            var missedBrush = new SolidColorBrush(Color.FromRgb(0xE0, 0x86, 0x00));
            foreach (var item in items)
            {
                var owner = ExportNodes.OwnerOf(item.Item, s => s.Schedule);
                var s = owner?.Settings.Schedule;
                if (s == null)
                {
                    item.SetSchedule("", null, null);
                    continue;
                }
                var from = owner == item.Item ? "" : $"\nОт «{owner.Name}»";
                if (!s.On)
                {
                    item.SetSchedule("выкл.", "Расписание выключено — по расписанию не выполняется" + from, null);
                    continue;
                }
                var missed = ScheduleBook.MissedOf(book, owner, now);
                var next = ScheduleBook.NextOf(book, owner, now);
                var tip = s.Describe() + "." + (next != null ? "\nБлижайший — " + ExportSchedule.Full(next.Value) : "\nЗапусков больше нет") + from;
                if (missed != null)
                    item.SetSchedule("пропущен", $"Пропущен запуск {ExportSchedule.Full(missed.Value)} — компьютер был выключен или не выполнен вход в Windows. " +
                                                 "Что с ним делать, Revit спросит при запуске.\n" + tip, missedBrush);
                else
                    item.SetSchedule(next != null ? ExportSchedule.Short(next.Value, now) : "—", tip, null);
            }
        }

        // ── запуск по расписанию: этот Revit открыт планировщиком Windows ──

        /// <summary>
        /// Что пора — по очереди, без вопросов (NwcRunner.Unattended); итог — в учёт расписаний (окно при запуске Revit, уведомление).
        /// Пропущенные давно — не здесь: их решает человек. Кончилось — запись в планировщике на следующий раз и exit (закрыть Revit).
        /// </summary>
        public void RunScheduled(Action exit)
        {
            var now = DateTime.Now;
            var book = ScheduleBook.Load();
            ScheduleBook.Sync(book, _roots, now);
            var due = ScheduleBook.Due(book, _roots, now).Where(d => !d.Missed).ToList();
            foreach (var d in due)
            {
                var e = d.Entry;
                e.Handled = d.At;
                e.RunAt = d.At;
                e.DoneAt = null;
                e.Done = e.Errors = 0;
                e.Notes = null;
                e.Journal = null;
                e.Notified = false;
            }
            ScheduleBook.Save(book);
            RASv2.Core.Log.Write("ClashAnalysis", "Расписание: Revit открыт планировщиком Windows — " +
                                                 (due.Count == 0 ? "запускать нечего" : string.Join(", ", due.Select(d => "«" + d.Entry.Name + "» (" + ExportSchedule.Full(d.At) + ")"))));
            RunChain(due.Select(d => (d.Owner, d.Entry.Key)).ToList(), 0, exit);
        }

        private void RunChain(List<(ExportTask Owner, string Key)> list, int i, Action exit)
        {
            if (i >= list.Count)
            {
                ScheduleTask.Update(_roots, LogError);
                exit();
                return;
            }
            var (owner, key) = list[i];
            var parts = ScheduleBook.Parts(owner);
            var unattended = new Unattended();
            if (parts.Count == 0)
            {
                unattended.Refused = "выгружать нечего: все подзадачи — по своему расписанию или сняты галочкой";
                Record(key, null, unattended);
                RunChain(list, i + 1, exit);
                return;
            }
            Start(new RunRequest
            {
                Tasks = parts, Unattended = unattended,
                Done = outcome =>
                {
                    Record(key, outcome, unattended);
                    RunChain(list, i + 1, exit);
                },
            });
        }

        private static bool Failed(NwcProgress p) =>
            p.State == NwcState.Failed || p.Nwc == NwcState.Failed || p.Rvt == NwcState.Failed || p.Resave == NwcState.Failed;

        /// <summary>Итог запуска по расписанию — в учёт: сделано, ошибок, журнал, что сказать человеку.</summary>
        private static void Record(string key, RunOutcome outcome, Unattended unattended)
        {
            try
            {
                var book = ScheduleBook.Load();
                var e = book.Entries.FirstOrDefault(x => x.Key == key);
                if (e == null) return;
                var items = outcome?.Items ?? new List<NwcProgress>();
                e.DoneAt = DateTime.Now;
                e.Journal = outcome?.Journal;
                e.Errors = items.Count(Failed);
                e.Done = items.Count(p => p.State == NwcState.Done);
                e.Notes = unattended.Notes.Concat(unattended.Refused != null ? new[] { "Не выполнена: " + unattended.Refused } : new string[0]).ToList();
                e.Notified = false;
                ScheduleBook.Save(book);
                RASv2.Core.Log.Write("ClashAnalysis", $"Расписание: «{e.Name}» — сделано {e.Done}, ошибок {e.Errors}" +
                                                     (e.Notes.Count > 0 ? "; " + string.Join("; ", e.Notes) : ""));
            }
            catch (Exception ex)
            {
                LogError("Расписание: итог не записан — " + key, ex);
            }
        }

        // ── из окна пропусков ──

        private ExportTask FindOwner(string key) => ScheduleBook.Owners(_roots).FirstOrDefault(o => ScheduleBook.KeyOf(o) == key);

        /// <summary>«Выполнить сейчас» — как ▷ у строки (с вопросами: человек рядом); строки нет — сказать.</summary>
        public void RunOwnerNow(string key)
        {
            var owner = FindOwner(key);
            var parts = owner == null ? new List<ExportTask>() : ScheduleBook.Parts(owner);
            if (parts.Count == 0)
            {
                ShowBanner(owner == null ? "Строки с этим расписанием больше нет." : "Выгружать нечего: все подзадачи — по своему расписанию или сняты галочкой.");
                return;
            }
            Show(owner);
            Start(new RunRequest { Tasks = parts });
        }

        /// <summary>«Повторить ошибки» — у каждой части запуска только её ошибки, по очереди.</summary>
        public void RetryOwner(string key)
        {
            var owner = FindOwner(key);
            if (owner == null)
            {
                ShowBanner("Строки с этим расписанием больше нет.");
                return;
            }
            Show(owner);
            var requests = new List<RunRequest>();
            foreach (var part in ScheduleBook.Parts(owner))
            {
                var path = RunStates.PathOf(part);
                var run = path == null ? null : RunStates.Find(RunStates.Load(path), part);
                var errors = run?.Errors.Select(x => x.Path).ToList();
                if (errors == null || errors.Count == 0) continue;
                requests.Add(new RunRequest { Task = part, Previous = run, Only = new HashSet<string>(errors, StringComparer.OrdinalIgnoreCase) });
            }
            if (requests.Count == 0)
            {
                ShowBanner("Ошибок для повтора нет — их уже исправили или строку запускали после.");
                return;
            }
            for (var i = 0; i < requests.Count - 1; i++)
            {
                var next = requests[i + 1];
                requests[i].Done = _ => Start(next);
            }
            Start(requests[0]);
        }
    }
}
