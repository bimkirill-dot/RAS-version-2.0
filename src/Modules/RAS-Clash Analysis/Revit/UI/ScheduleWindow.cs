using System;
using System.Collections.Generic;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Threading;
using RASv2.ClashAnalysis.Logic;

namespace RASv2.ClashAnalysis.UI
{
    /// <summary>Что показать в окне при запуске Revit: пропущенный запуск или итог запуска с ошибками и замечаниями.</summary>
    internal sealed class ScheduleNotice
    {
        public string Key;
        public string Name;
        /// <summary>Пропущен — время запуска; итог — null.</summary>
        public DateTime? MissedAt;
        public ScheduleEntry Result;
    }

    /// <summary>
    /// Окно при запуске Revit (разработчик, 18.11.2026): пропущенные запуски — «Выполнить сейчас» / «Не выполнять» (ждать следующего
    /// по расписанию); выполненные с ошибками — «Журнал» / «Повторить ошибки». Одно окно списком. Окно — кодом, на кистях ядра.
    /// </summary>
    internal sealed class ScheduleWindow : Window
    {
        public ScheduleWindow(List<ScheduleNotice> notices, Action<ScheduleNotice> runNow, Func<ScheduleNotice, string> skip,
            Action<string> journal, Action<ScheduleNotice> retry)
        {
            RASv2.Core.WindowTheme.Apply(this);
            Title = "Расписание «Менеджера задач»";
            Width = 620;
            SizeToContent = SizeToContent.Height;
            MaxHeight = SystemParameters.WorkArea.Height * 0.85;
            ResizeMode = ResizeMode.CanResizeWithGrip;
            WindowStartupLocation = WindowStartupLocation.CenterScreen;
            SetResourceReference(BackgroundProperty, "Bg");
            SetResourceReference(ForegroundProperty, "Fg");
            FontFamily = new FontFamily("Segoe UI");
            FontSize = 13;

            var list = new StackPanel { Margin = new Thickness(20, 16, 20, 8) };
            list.Children.Add(new TextBlock
            {
                Text = notices.Any(n => n.MissedAt != null) ? "Пока Revit был закрыт, по расписанию выполнилось не всё:" : "Выгрузка по расписанию:",
                FontSize = 14, FontWeight = FontWeights.SemiBold, Margin = new Thickness(0, 0, 0, 10), TextWrapping = TextWrapping.Wrap,
            });
            foreach (var n in notices) list.Children.Add(Card(n, runNow, skip, journal, retry));

            var close = new Button { Content = "Закрыть", MinWidth = 100, HorizontalAlignment = HorizontalAlignment.Right };
            close.Click += (s, e) => Close();
            var bottom = new Border { Padding = new Thickness(20, 10, 20, 14), BorderThickness = new Thickness(0, 1, 0, 0), Child = close };
            bottom.SetResourceReference(Border.BorderBrushProperty, "Line");
            var dock = new DockPanel();
            DockPanel.SetDock(bottom, Dock.Bottom);
            dock.Children.Add(bottom);
            dock.Children.Add(new ScrollViewer { Content = list, VerticalScrollBarVisibility = ScrollBarVisibility.Auto });
            Content = dock;
        }

        private UIElement Card(ScheduleNotice n, Action<ScheduleNotice> runNow, Func<ScheduleNotice, string> skip, Action<string> journal,
            Action<ScheduleNotice> retry)
        {
            var box = new StackPanel();
            box.Children.Add(new TextBlock { Text = n.Name, FontWeight = FontWeights.SemiBold, TextWrapping = TextWrapping.Wrap });
            var text = new TextBlock { TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 4, 0, 0) };
            text.SetResourceReference(TextBlock.ForegroundProperty, "Muted");
            box.Children.Add(text);
            var buttons = new WrapPanel { Margin = new Thickness(0, 8, 0, 0) };
            box.Children.Add(buttons);
            var done = new TextBlock { TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 8, 0, 0), Visibility = Visibility.Collapsed };
            box.Children.Add(done);

            void Finish(string what)
            {
                buttons.Visibility = Visibility.Collapsed;
                done.Text = what;
                done.Visibility = Visibility.Visible;
            }

            Button Add(string caption, bool primary, Action click)
            {
                var b = new Button { Content = caption, MinWidth = 140, Margin = new Thickness(0, 0, 8, 0) };
                if (primary) b.SetResourceReference(StyleProperty, "PrimaryButton");
                b.Click += (s, e) => click();
                buttons.Children.Add(b);
                return b;
            }

            if (n.MissedAt != null)
            {
                text.Text = $"Не выполнена по расписанию {ExportSchedule.Full(n.MissedAt.Value)}: Revit по расписанию не запускался — компьютер был " +
                            "выключен или не выполнен вход в Windows.";
                Add("Выполнить сейчас", true, () =>
                {
                    runNow(n);
                    Finish("Запущено — ход в окне «Менеджера задач».");
                });
                Add("Не выполнять", false, () => Finish(skip(n)));
            }
            else
            {
                var r = n.Result;
                var at = r.RunAt != null ? " " + ExportSchedule.Full(r.RunAt.Value) : "";
                var lines = new List<string>
                {
                    r.Errors > 0 ? $"Выполнена по расписанию{at} с ошибками: {r.Errors}." : $"Выполнена по расписанию{at}, есть замечания:",
                };
                lines.AddRange((r.Notes ?? new List<string>()).Select(x => "• " + x));
                text.Text = string.Join("\n", lines);
                if (!string.IsNullOrEmpty(r.Journal)) Add("Журнал", false, () => journal(r.Journal));
                if (r.Errors > 0) Add("Повторить ошибки", true, () =>
                {
                    retry(n);
                    Finish("Повтор ошибок запущен — ход в окне «Менеджера задач».");
                });
            }

            var card = new Border { Padding = new Thickness(12, 10, 12, 12), Margin = new Thickness(0, 0, 0, 8), CornerRadius = new CornerRadius(4), BorderThickness = new Thickness(1), Child = box };
            card.SetResourceReference(Border.BackgroundProperty, "Row");
            card.SetResourceReference(Border.BorderBrushProperty, "Line");
            return card;
        }
    }

    /// <summary>
    /// Уведомление внизу справа (разработчик, 18.11.2026: «человек в Revit — по окончании короткое уведомление»): «„Арман Кала“ выгружена
    /// по расписанию: 24 NWC, ошибок нет» / «ошибок: 2 — Журнал». Не забирает фокус, закрывается сам через 20 с.
    /// </summary>
    internal sealed class ScheduleToast : Window
    {
        public ScheduleToast(ScheduleEntry e, Action<string> journal)
        {
            RASv2.Core.WindowTheme.Apply(this);
            WindowStyle = WindowStyle.None;
            ResizeMode = ResizeMode.NoResize;
            ShowInTaskbar = false;
            ShowActivated = false;
            Topmost = true;
            Width = 380;
            SizeToContent = SizeToContent.Height;
            SetResourceReference(BackgroundProperty, "Bg");
            SetResourceReference(ForegroundProperty, "Fg");
            FontFamily = new FontFamily("Segoe UI");
            FontSize = 13;

            var box = new StackPanel { Margin = new Thickness(16, 12, 12, 14) };
            var head = new DockPanel();
            var close = new Button { Content = "\uE711", FontFamily = new FontFamily("Segoe MDL2 Assets"), FontSize = 10, Width = 24, Height = 22 };
            close.SetResourceReference(StyleProperty, "IconButton");
            close.Click += (s, a) => Close();
            DockPanel.SetDock(close, Dock.Right);
            head.Children.Add(close);
            head.Children.Add(new TextBlock { Text = "Выгрузка по расписанию", FontWeight = FontWeights.SemiBold, VerticalAlignment = VerticalAlignment.Center });
            box.Children.Add(head);
            var text = e.Notes != null && e.Notes.Any(x => x.StartsWith("Не выполнена", StringComparison.Ordinal))
                ? $"«{e.Name}»: " + e.Notes.First(x => x.StartsWith("Не выполнена", StringComparison.Ordinal))
                : $"«{e.Name}» выгружена: сделано {e.Done}, " + (e.Errors > 0 ? $"ошибок: {e.Errors}" : "ошибок нет") +
                  (e.Notes != null && e.Notes.Count > 0 ? "; " + string.Join("; ", e.Notes) : "");
            box.Children.Add(new TextBlock { Text = text, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 6, 0, 0) });
            if (!string.IsNullOrEmpty(e.Journal))
            {
                var link = new Button { Content = "Журнал", HorizontalAlignment = HorizontalAlignment.Left, Margin = new Thickness(0, 6, 0, 0) };
                link.SetResourceReference(StyleProperty, "LinkButton");
                link.Click += (s, a) => journal(e.Journal);
                box.Children.Add(link);
            }
            var frame = new Border { BorderThickness = new Thickness(1), Child = box };
            frame.SetResourceReference(Border.BorderBrushProperty, e.Errors > 0 ? "Error" : "Line");
            Content = frame;

            Loaded += (s, a) =>
            {
                var area = SystemParameters.WorkArea;
                Left = area.Right - ActualWidth - 16;
                Top = area.Bottom - ActualHeight - 16;
            };
            var timer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(20) };
            timer.Tick += (s, a) =>
            {
                timer.Stop();
                if (!IsMouseOver) Close();
                else timer.Start();
            };
            timer.Start();
        }
    }
}
