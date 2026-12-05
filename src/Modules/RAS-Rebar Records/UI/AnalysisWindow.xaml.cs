using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Windows;
using System.Windows.Controls;

namespace RASv2.RebarRecords.UI
{
    /// <summary>Стержень с лишней записью на виде: где он на самом деле виден (и записан).</summary>
    public sealed class AnalysisBar
    {
        public string Bar { get; set; }
        /// <summary>Коротко: первые виды и «ещё N».</summary>
        public string VisibleOn { get; set; }
        /// <summary>Все виды — в подсказке.</summary>
        public string VisibleOnAll { get; set; }
    }

    /// <summary>Вид с лишними записями.</summary>
    public sealed class AnalysisView
    {
        public ViewRow Row { get; set; }
        public string Name => Row.Name;
        public string Kind => Row.Kind;
        public int Extra { get; set; }
        public int Keep { get; set; }
        /// <summary>Почему вид не будет очищен (временное скрытие и т. п.).</summary>
        public string Note { get; set; }
        public string ExtraText => Extra.ToString("N0");
        public List<AnalysisBar> Bars { get; set; } = new List<AnalysisBar>();
    }

    /// <summary>Итог «Анализа». Refusal — анализ не получился (причина для человека).</summary>
    public sealed class Analysis
    {
        public int Checked;
        public List<AnalysisView> Views = new List<AnalysisView>();
        public string ReportPath;
        public string Refusal;
        public TimeSpan Time;
    }

    /// <summary>
    /// «Анализ»: виды, где у стержней есть записи «вида представления», а самих стержней на виде не видно, — сверху, по
    /// убыванию; снизу — стержни выбранного вида и виды, где они видны. Модель не меняет.
    /// </summary>
    public partial class AnalysisWindow : Window
    {
        /// <summary>«Отметить только эти виды».</summary>
        public bool MarkViews { get; private set; }

        public AnalysisWindow(Window owner, Analysis a)
        {
            RecordsTheme.Apply(this);
            InitializeComponent();
            var area = SystemParameters.WorkArea;
            Width = Math.Min(Width, area.Width - 40);
            Height = Math.Min(Height, area.Height - 40);
            if (owner != null && owner.IsLoaded)
            {
                Owner = owner;
                WindowStartupLocation = WindowStartupLocation.CenterOwner;
            }
            else
            {
                WindowStartupLocation = WindowStartupLocation.CenterScreen;
            }

            Footer.Text = "Время: " + (a.Time.TotalSeconds < 60 ? $"{a.Time.TotalSeconds:0} с" : $"{a.Time.TotalMinutes:0.0} мин");

            var views = ViewList;
            var bars = BarList;
            var title = BarsTitle;
            views.ItemsSource = a.Views;
            views.SelectionChanged += (s, e) =>
            {
                var v = views.SelectedItem as AnalysisView;
                bars.ItemsSource = v?.Bars;
                title.Text = v == null ? "" :
                    $"Стержни на виде «{v.Name}»: не видны {v.Extra:N0}" + (v.Keep > 0 ? $", видны и остаются {v.Keep:N0}" : "");
            };
            if (a.Views.Count > 0) views.SelectedIndex = 0;

            Mark.Click += (s, e) =>
            {
                MarkViews = true;
                Close();
            };
            var report = Report;
            report.IsEnabled = !string.IsNullOrEmpty(a.ReportPath);
            report.Click += (s, e) =>
            {
                try
                {
                    Process.Start(new ProcessStartInfo(a.ReportPath) { UseShellExecute = true });
                }
                catch (Exception ex)
                {
                    Dialogs.Message(this, "Не удалось открыть отчёт", a.ReportPath + "\n\n" + ex.Message);
                }
            };
            CloseButton.Click += (s, e) => Close();
        }
    }
}
