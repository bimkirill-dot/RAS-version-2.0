using System;
using System.Globalization;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Data;
using System.Windows.Media;
using RASv2.Core;
using RASv2.RebarRecords.Logic;

namespace RASv2.RebarRecords.UI
{
    /// <summary>
    /// Тема окон модуля: общие кисти и образцы ядра (WindowTheme) плюс своё — строка списка видов (RebarRecords.PickRow,
    /// выбранная — кисть RebarRecords.Picked) и полоса прокрутки с ползунком не короче ThumbMin (RecordsStyles.xaml).
    /// Вызывать до InitializeComponent.
    /// </summary>
    public static class RecordsTheme
    {
        /// <summary>Для проверки окна вне Revit: задать тему вручную (иначе — как у Revit).</summary>
        public static bool? ForceDark;

        /// <summary>Наименьшая длина ползунка полосы прокрутки, точек.</summary>
        public const double ThumbMin = 32;

        public static void Apply(Window w)
        {
            WindowTheme.Apply(w);
            if (ForceDark.HasValue) Recolor(w, ForceDark.Value);
            var dark = ForceDark ?? RevitCompat.IsDarkTheme;
            // выбранная строка списка — акцент вполсилы
            w.Resources["RebarRecords.Picked"] = WindowTheme.Brush(dark ? "#33507A" : "#DCE7FC");
            w.Resources.MergedDictionaries.Add(new RecordsStyles());
            w.UseLayoutRounding = true;
            TextOptions.SetTextFormattingMode(w, TextFormattingMode.Display);
            w.Loaded += (s, e) => w.Dispatcher.BeginInvoke(new Action(() => Thumbs(w)), System.Windows.Threading.DispatcherPriority.Loaded);
        }

        /// <summary>Окно, собранное в коде (без XAML): фон, текст, шрифт — как у окон из XAML.</summary>
        public static void ApplyCode(Window w)
        {
            Apply(w);
            w.SetResourceReference(Control.BackgroundProperty, "Bg");
            w.SetResourceReference(Control.ForegroundProperty, "Fg");
            w.FontFamily = new FontFamily("Segoe UI");
            w.FontSize = 13;
            w.ShowInTaskbar = false;
        }

        // проверка вне Revit: кисти ядра — по заданной теме (те же значения, что в WindowTheme)
        private static void Recolor(Window w, bool dark)
        {
            var r = w.Resources;
            r["Bg"] = WindowTheme.Brush(dark ? "#2B2F36" : "#FFFFFF");
            r["Fg"] = WindowTheme.Brush(dark ? "#E6E9EE" : "#1F2328");
            r["Muted"] = WindowTheme.Brush(dark ? "#9AA3AF" : "#6B7280");
            r["Field"] = WindowTheme.Brush(dark ? "#1F2329" : "#FFFFFF");
            r["Line"] = WindowTheme.Brush(dark ? "#4A525E" : "#C9CED6");
            r["Row"] = WindowTheme.Brush(dark ? "#353A42" : "#F3F5F8");
            r["Hover"] = WindowTheme.Brush(dark ? "#3A4049" : "#EEF1F5");
            r["Pressed"] = WindowTheme.Brush(dark ? "#454C57" : "#E2E6EC");
            r["Accent"] = WindowTheme.Brush(dark ? "#5B8DEF" : "#2F6FED");
            r["Error"] = WindowTheme.Brush(dark ? "#FF6B6F" : "#E5484D");
        }

        /// <summary>
        /// Ползунок не короче ThumbMin: Track считает его длину как «видно / всего», и в списке на 1500 видов он выходит в
        /// несколько точек (разработчик 05.12.2026: «обрубыш»). Подменяем Track.ViewportSize (ThumbMath).
        /// </summary>
        private static void Thumbs(DependencyObject root)
        {
            for (var i = 0; i < VisualTreeHelper.GetChildrenCount(root); i++)
            {
                var c = VisualTreeHelper.GetChild(root, i);
                if (c is ScrollBar sb)
                {
                    sb.ApplyTemplate();
                    var track = sb.Track;
                    if (track != null && !(BindingOperations.GetBindingBase(track, Track.ViewportSizeProperty) is MultiBinding))
                    {
                        var vertical = sb.Orientation == Orientation.Vertical;
                        var mb = new MultiBinding { Converter = ThumbLength.Instance };
                        mb.Bindings.Add(new Binding(nameof(ScrollBar.ViewportSize)) { Source = sb });
                        mb.Bindings.Add(new Binding(nameof(ScrollBar.Maximum)) { Source = sb });
                        mb.Bindings.Add(new Binding(nameof(ScrollBar.Minimum)) { Source = sb });
                        mb.Bindings.Add(new Binding(vertical ? nameof(FrameworkElement.ActualHeight) : nameof(FrameworkElement.ActualWidth)) { Source = track });
                        BindingOperations.SetBinding(track, Track.ViewportSizeProperty, mb);
                    }
                }
                Thumbs(c);
            }
        }

        private sealed class ThumbLength : IMultiValueConverter
        {
            public static readonly ThumbLength Instance = new ThumbLength();

            public object Convert(object[] v, Type t, object p, CultureInfo c)
            {
                if (v.Length < 4 || !(v[0] is double vp) || !(v[1] is double max) || !(v[2] is double min) || !(v[3] is double len))
                    return double.NaN;
                return ThumbMath.Viewport(vp, max, min, len, ThumbMin);
            }

            public object[] ConvertBack(object v, Type[] t, object p, CultureInfo c) => throw new NotSupportedException();
        }
    }
}
