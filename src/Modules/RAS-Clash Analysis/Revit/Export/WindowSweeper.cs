using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Interop;

namespace RASv2.ClashAnalysis.Export
{
    /// <summary>
    /// Окна в Revit без человека (фоновый выгрузчик, Revit по расписанию): другие плагины при запуске Revit или открытии модели
    /// показывают свои окна, и выгрузка стоит, пока их не закроют руками (разработчик, 08.12.2026: «сделай так, чтобы все окна
    /// закрывались, и модель выгружалась; если Revit спрашивает, загружать ли плагин, — „Всегда загружать“»). Раз в секунду —
    /// видимые окна процесса с заголовком, кроме главного окна Revit и окон RAS: окно «неподписанная надстройка» — «Всегда
    /// загружать», остальные — закрыть (WM_CLOSE; не закрылось — кнопкой «Закрыть», «ОК», «Отмена», «Нет»). Окна Revit во время
    /// выгрузки сюда не доходят — их отвечает NwcExporter (DialogBoxShowing).
    /// </summary>
    internal sealed class WindowSweeper : IDisposable
    {
        private readonly int _processId;
        private readonly Func<IntPtr> _main;
        private readonly Action<string> _log;
        private readonly Timer _timer;
        private readonly Dictionary<IntPtr, int> _tries = new Dictionary<IntPtr, int>();
        private int _busy;

        // окна этого модуля в этом процессе — их не трогать: «Менеджер задач» в Revit по расписанию (окна ядра — «Что нового» —
        // закрываются, как чужие: человека нет)
        private static readonly ConcurrentDictionary<IntPtr, byte> Own = new ConcurrentDictionary<IntPtr, byte>();
        private static int _ownHooked;

        private static readonly string[] AlwaysLoad = { "Всегда загружать", "Always Load" };
        private static readonly string[] CloseButtons = { "Закрыть", "Close", "ОК", "OK", "Отмена", "Cancel", "Нет", "No" };

        /// <param name="processId">чей процесс: свой — Revit без человека; фоновый Revit — из Revit, который его запустил</param>
        /// <param name="main">главное окно Revit (не трогать); IntPtr.Zero — ещё не известно, тогда — окно процесса</param>
        public WindowSweeper(int processId, Func<IntPtr> main, Action<string> log)
        {
            _processId = processId;
            _main = main;
            _log = log;
            _timer = new Timer(_ => Sweep(), null, TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(1));
        }

        /// <summary>Окна WPF этого модуля запоминаются при открытии — из потока Revit, один раз за процесс.</summary>
        public static void HookOwnWindows()
        {
            if (Interlocked.Exchange(ref _ownHooked, 1) == 1) return;
            EventManager.RegisterClassHandler(typeof(Window), FrameworkElement.LoadedEvent, new RoutedEventHandler((s, e) =>
            {
                if (!(s is Window w) || !(w.GetType().Assembly.GetName().Name ?? "").Equals(typeof(WindowSweeper).Assembly.GetName().Name, StringComparison.Ordinal)) return;
                var h = new WindowInteropHelper(w).Handle;
                if (h != IntPtr.Zero) Own[h] = 0;
            }));
        }

        private void Sweep()
        {
            if (Interlocked.Exchange(ref _busy, 1) == 1) return;
            try
            {
                IntPtr main;
                try { main = _main(); }
                catch (Exception) { main = IntPtr.Zero; }
                var windows = new List<IntPtr>();
                EnumWindows((h, _) =>
                {
                    GetWindowThreadProcessId(h, out var pid);
                    if (pid == _processId && h != main && IsWindowVisible(h) && !Own.ContainsKey(h)
                        && (GetWindowLong(h, GwlStyle) & WsCaption) == WsCaption) windows.Add(h);
                    return true;
                }, IntPtr.Zero);
                // главное окно ещё не известно (Revit открывается) — окно Revit не трогать по заголовку
                foreach (var h in windows)
                {
                    var title = Title(h);
                    if (main == IntPtr.Zero && title.StartsWith("Autodesk Revit", StringComparison.OrdinalIgnoreCase)) continue;
                    // окно, заблокированное другим (под модальным), — сначала верхнее
                    if (!IsWindowEnabled(h)) continue;
                    Handle(h, title);
                }
                foreach (var gone in _tries.Keys.Where(h => !windows.Contains(h)).ToList()) _tries.Remove(gone);
            }
            catch (Exception ex)
            {
                Say($"окна: не разобраны — {ex.Message}");
            }
            finally
            {
                Interlocked.Exchange(ref _busy, 0);
            }
        }

        private void Handle(IntPtr h, string title)
        {
            _tries.TryGetValue(h, out var tries);
            _tries[h] = tries + 1;
            // впервые увидено — подождать секунду: своё окно запоминается при загрузке, видно оно чуть раньше
            if (tries == 0) return;
            if (tries > 12) return; // не закрывается — не дёргать каждую секунду (в журнале уже есть)
            if (title.IndexOf("неподписан", StringComparison.OrdinalIgnoreCase) >= 0 || title.IndexOf("Unsigned", StringComparison.OrdinalIgnoreCase) >= 0)
            {
                var clicked = Click(h, AlwaysLoad);
                if (clicked != null) Say($"окно «{title}»: {Text(h)} → «{clicked}»");
                else if (tries == 1) Say($"окно «{title}»: кнопки «Всегда загружать» нет — {Text(h)}");
                return;
            }
            if (tries == 1)
            {
                Say($"окно другой программы «{title}» мешает выгрузке — закрыто{(Text(h) is var t && t.Length > 0 ? ": " + t : "")}");
                PostMessage(h, WmClose, IntPtr.Zero, IntPtr.Zero);
                return;
            }
            // WM_CLOSE не помог (окно без «Отмены») — кнопкой
            var button = Click(h, CloseButtons);
            if (button != null) Say($"окно «{title}» не закрылось — нажато «{button}»");
            else if (tries == 4) Say($"окно «{title}» не закрывается — ответьте в нём руками (значок Revit на панели задач)");
        }

        /// <summary>Нажать первую найденную кнопку из names (по порядку); имя нажатой или null.</summary>
        private static string Click(IntPtr h, string[] names)
        {
            try
            {
                var root = AutomationElement.FromHandle(h);
                var buttons = root.FindAll(TreeScope.Descendants, new PropertyCondition(AutomationElement.ControlTypeProperty, ControlType.Button))
                    .Cast<AutomationElement>().ToList();
                foreach (var name in names)
                    foreach (var b in buttons)
                    {
                        var n = (b.Current.Name ?? "").Replace("&", "").Trim();
                        if (!n.StartsWith(name, StringComparison.OrdinalIgnoreCase) || !b.Current.IsEnabled) continue;
                        if (!b.TryGetCurrentPattern(InvokePattern.Pattern, out var p)) continue;
                        ((InvokePattern)p).Invoke();
                        return name;
                    }
            }
            catch (Exception)
            {
                // окно закрылось, пока искали
            }
            return null;
        }

        /// <summary>Текст окна (что спрашивает) — одной строкой, для журнала.</summary>
        private static string Text(IntPtr h)
        {
            try
            {
                var texts = AutomationElement.FromHandle(h)
                    .FindAll(TreeScope.Descendants, new PropertyCondition(AutomationElement.ControlTypeProperty, ControlType.Text))
                    .Cast<AutomationElement>().Select(e => (e.Current.Name ?? "").Trim()).Where(s => s.Length > 0).Take(4);
                var line = string.Join(" | ", texts).Replace('\r', ' ').Replace('\n', ' ');
                return line.Length > 300 ? line.Substring(0, 300) + "…" : line;
            }
            catch (Exception)
            {
                return "";
            }
        }

        private static string Title(IntPtr h)
        {
            var sb = new StringBuilder(512);
            GetWindowText(h, sb, sb.Capacity);
            return sb.ToString();
        }

        // журнал мог закрыться (выгрузка кончилась) — ошибка в потоке таймера уронила бы Revit
        private void Say(string text)
        {
            try { _log(text); }
            catch (Exception) { /* без записи */ }
        }

        public void Dispose() => _timer.Dispose();

        private const int GwlStyle = -16;
        private const int WsCaption = 0x00C00000;
        private const uint WmClose = 0x0010;
        private delegate bool EnumProc(IntPtr h, IntPtr lParam);
        [DllImport("user32.dll")] private static extern bool EnumWindows(EnumProc proc, IntPtr lParam);
        [DllImport("user32.dll")] private static extern uint GetWindowThreadProcessId(IntPtr h, out int processId);
        [DllImport("user32.dll")] private static extern bool IsWindowVisible(IntPtr h);
        [DllImport("user32.dll")] private static extern bool IsWindowEnabled(IntPtr h);
        [DllImport("user32.dll")] private static extern int GetWindowLong(IntPtr h, int index);
        [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern int GetWindowText(IntPtr h, StringBuilder text, int max);
        [DllImport("user32.dll")] private static extern bool PostMessage(IntPtr h, uint msg, IntPtr wParam, IntPtr lParam);
    }
}
