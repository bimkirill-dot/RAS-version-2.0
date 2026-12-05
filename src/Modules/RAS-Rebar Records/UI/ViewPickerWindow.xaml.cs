using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using RASv2.RebarRecords.Logic;

namespace RASv2.RebarRecords.UI
{
    /// <summary>Строка списка видов. Без типов Revit — окно проверяется вне Revit.</summary>
    public sealed class ViewRow : INotifyPropertyChanged
    {
        private bool _checked;
        private string _busy;

        public long Id { get; set; }
        public string Name { get; set; }
        /// <summary>Вид вида: «План», «Разрез»…</summary>
        public string Kind { get; set; }
        /// <summary>Порядок вида вида в списке (планы, разрезы, фасады, узлы, 3D).</summary>
        public int KindOrder { get; set; }

        public bool Checked
        {
            get => _checked;
            set
            {
                if (_checked == value) return;
                _checked = value;
                Changed();
            }
        }

        /// <summary>«занят: …» — после «Очистить», если вид занят другим человеком.</summary>
        public string Busy
        {
            get => _busy;
            set
            {
                if (_busy == value) return;
                _busy = value;
                Changed();
            }
        }

        public event PropertyChangedEventHandler PropertyChanged;
        private void Changed([CallerMemberName] string name = null) => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
    }

    public enum PickAction
    {
        Clean,
        Restore
    }

    /// <summary>Занятый вид: строка списка и кто занял.</summary>
    public sealed class BusyView
    {
        public ViewRow Row;
        public string Owner;
    }

    /// <summary>
    /// «Выбор видов» (рисунок разработчика 04.12.2026). Галочка — на виде будет очистка. Щелчок по галочке; Shift + щелчок —
    /// все виды от прошлой галочки до этой; выделить строки (Shift, Ctrl, Ctrl+A) и щёлкнуть галочку одной из них или нажать
    /// пробел — сразу у всех выделенных; двойной щелчок по строке — галочка. Поиск — по части названия, без учёта регистра,
    /// несколько слов — все должны встретиться. «Очистить» — проверка занятых видов (CheckBusy); занятые — окно «кто занял».
    /// «Восстановить» — Action = Restore (отмеченные виды; ничего не отмечено — все), дальше — команда.
    /// </summary>
    public partial class ViewPickerWindow : Window
    {
        private readonly List<ViewRow> _rows;
        private readonly ListCollectionView _shown;
        private readonly TextBox _search;
        private readonly TextBlock _hint, _count, _empty;
        private readonly ListBox _list;
        private readonly CheckBox _hide;
        private readonly Button _run;
        private ViewRow _anchor;

        /// <summary>Что нажали: «Очистить» или «Восстановить».</summary>
        public PickAction Action { get; private set; }

        /// <summary>Какие из отмеченных видов заняты другими людьми. Вызывается по «Очистить».</summary>
        public Func<IList<ViewRow>, List<BusyView>> CheckBusy;

        /// <summary>«Анализ» видов (модель не меняет). null — отменили.</summary>
        public Func<IList<ViewRow>, Analysis> RunAnalysis;

        public ViewPickerWindow(IEnumerable<ViewRow> rows, IntPtr owner)
        {
            RecordsTheme.Apply(this);
            InitializeComponent();
            var area = SystemParameters.WorkArea;
            Width = Math.Min(Width, area.Width - 40);
            Height = Math.Min(Height, area.Height - 40);
            if (owner != IntPtr.Zero)
            {
                new WindowInteropHelper(this).Owner = owner;
                WindowStartupLocation = WindowStartupLocation.CenterOwner;
            }
            else
            {
                WindowStartupLocation = WindowStartupLocation.CenterScreen;
            }
            _search = Search;
            _hint = SearchHint;
            _count = Count;
            _empty = Empty;
            _list = Views;
            _hide = HideUnchecked;
            _run = Run;

            _rows = rows.OrderBy(r => r.KindOrder).ThenBy(r => r.Name, NaturalComparer.Instance).ToList();
            _shown = new ListCollectionView(_rows) { Filter = o => Show((ViewRow)o) };
            _list.ItemsSource = _shown;

            _search.TextChanged += (s, e) => Refresh();
            _search.GotKeyboardFocus += (s, e) => Hint();
            _search.LostKeyboardFocus += (s, e) => Hint();
            _search.PreviewKeyDown += Search_Key;
            _list.PreviewMouseLeftButtonDown += List_Mouse;
            _list.MouseDoubleClick += List_Double;
            _list.PreviewKeyDown += List_Key;
            _hide.Checked += (s, e) => Refresh();
            _hide.Unchecked += (s, e) => Refresh();
            All.Click += (s, e) => MarkShown(true);
            None.Click += (s, e) => MarkShown(false);
            Help.Click += (s, e) => Dialogs.Help(this);
            Analyze.Click += Analyze_Click;
            _run.Click += Run_Click;
            Restore.Click += (s, e) =>
            {
                Action = PickAction.Restore;
                if (CheckedRows.Count == 0) foreach (var r in _rows) r.Checked = true; // ничего не отмечено — все виды
                DialogResult = true;
            };

            Counts();
            Loaded += (s, e) =>
            {
                // открыть на первом отмеченном виде, иначе — курсор в поиске
                var first = _rows.FirstOrDefault(r => r.Checked);
                if (first != null)
                {
                    _list.ScrollIntoView(first);
                    _anchor = first;
                }
                _search.Focus();
            };
        }

        public List<ViewRow> CheckedRows => _rows.Where(r => r.Checked).ToList();
        public int Total => _rows.Count;

        // ------------------------------------------------------------ поиск и «Скрыть невыбранные»

        private bool Show(ViewRow r)
        {
            if (_hide.IsChecked == true && !r.Checked) return false;
            return ViewSearch.Matches(r.Name, _search.Text);
        }

        private void Refresh()
        {
            _shown.Refresh();
            Hint();
            _empty.Visibility = _shown.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        }

        private void Hint() =>
            _hint.Visibility = string.IsNullOrEmpty(_search.Text) && !_search.IsKeyboardFocused ? Visibility.Visible : Visibility.Collapsed;

        /// <summary>Из поиска стрелкой вниз — в список.</summary>
        private void Search_Key(object sender, KeyEventArgs e)
        {
            if (e.Key != Key.Down || _shown.Count == 0) return;
            _list.SelectedIndex = 0;
            (_list.ItemContainerGenerator.ContainerFromIndex(0) as ListBoxItem)?.Focus();
            e.Handled = true;
        }

        private void Counts()
        {
            var n = _rows.Count(r => r.Checked);
            _count.Text = $"Отмечено: {n} из {_rows.Count}";
            _run.IsEnabled = n > 0;
        }

        // ------------------------------------------------------------ галочки

        private List<ViewRow> ShownRows() => _shown.Cast<ViewRow>().ToList();

        private void MarkShown(bool value)
        {
            foreach (var r in ShownRows()) r.Checked = value;
            if (_hide.IsChecked == true) Refresh();
            Counts();
        }

        /// <summary>
        /// Щелчок по галочке. Shift — диапазон от прошлой галочки до этой (как у прошлой); строка среди нескольких
        /// выделенных — у всех выделенных; иначе — только эта.
        /// </summary>
        private void List_Mouse(object sender, MouseButtonEventArgs e)
        {
            var box = Up<CheckBox>(e.OriginalSource as DependencyObject);
            if (!(box?.DataContext is ViewRow row)) return;
            e.Handled = true; // галочку ставим сами
            var shown = ShownRows();
            if ((Keyboard.Modifiers & ModifierKeys.Shift) != 0 && _anchor != null && shown.Contains(_anchor) && _anchor != row)
            {
                int a = shown.IndexOf(_anchor), b = shown.IndexOf(row);
                var value = _anchor.Checked;
                _list.SelectedItems.Clear();
                for (var i = Math.Min(a, b); i <= Math.Max(a, b); i++)
                {
                    shown[i].Checked = value;
                    _list.SelectedItems.Add(shown[i]);
                }
            }
            else if (_list.SelectedItems.Count > 1 && _list.SelectedItems.Contains(row))
            {
                var value = !row.Checked;
                foreach (ViewRow r in _list.SelectedItems) r.Checked = value;
            }
            else
            {
                row.Checked = !row.Checked;
                _list.SelectedItem = row;
            }
            _anchor = row;
            Focus(row);
            Counts();
        }

        private void List_Double(object sender, MouseButtonEventArgs e)
        {
            if (Up<CheckBox>(e.OriginalSource as DependencyObject) != null) return;
            if (!(Up<ListBoxItem>(e.OriginalSource as DependencyObject)?.DataContext is ViewRow row)) return;
            row.Checked = !row.Checked;
            _anchor = row;
            Counts();
        }

        /// <summary>Пробел — галочка у всех выделенных строк (как у той, где курсор, наоборот).</summary>
        private void List_Key(object sender, KeyEventArgs e)
        {
            if (e.Key != Key.Space || _list.SelectedItems.Count == 0) return;
            var current = (Keyboard.FocusedElement as ListBoxItem)?.DataContext as ViewRow;
            var lead = current != null && _list.SelectedItems.Contains(current) ? current : (ViewRow)_list.SelectedItems[0];
            var value = !lead.Checked;
            foreach (ViewRow r in _list.SelectedItems) r.Checked = value;
            _anchor = lead;
            Counts();
            e.Handled = true;
        }

        private void Focus(ViewRow row) => (_list.ItemContainerGenerator.ContainerFromItem(row) as ListBoxItem)?.Focus();

        private static T Up<T>(DependencyObject d) where T : DependencyObject
        {
            while (d != null && !(d is T))
                d = d is Visual || d is System.Windows.Media.Media3D.Visual3D ? VisualTreeHelper.GetParent(d) : LogicalTreeHelper.GetParent(d);
            return d as T;
        }

        // ------------------------------------------------------------ «Анализ»

        /// <summary>Отмеченные виды (ничего не отмечено — все): где лишние записи. «Отметить только эти виды» — галочки по итогу.</summary>
        private void Analyze_Click(object sender, RoutedEventArgs e)
        {
            if (RunAnalysis == null) return;
            var chosen = CheckedRows;
            if (chosen.Count == 0) chosen = _rows.ToList();
            Analysis a;
            IsEnabled = false; // пока идёт подсчёт, окно не трогать
            try
            {
                a = RunAnalysis(chosen);
            }
            catch (Exception ex)
            {
                IsEnabled = true;
                Dialogs.Message(this, "Анализ остановился с ошибкой", ex.Message);
                return;
            }
            finally
            {
                IsEnabled = true;
            }
            Activate();
            if (a == null) return; // отменили
            if (a.Refusal != null)
            {
                Dialogs.Message(this, "Анализ не получился", a.Refusal);
                return;
            }
            if (a.Views.Count == 0)
            {
                Dialogs.Message(this, "Лишних записей нет",
                    $"Проверено видов: {a.Checked:N0}. На них записи есть только у видимых стержней — чистить нечего.");
                return;
            }
            var w = new AnalysisWindow(this, a);
            w.ShowDialog();
            if (!w.MarkViews) return;
            var keep = new HashSet<ViewRow>(a.Views.Select(v => v.Row));
            foreach (var r in _rows) r.Checked = keep.Contains(r);
            if (_hide.IsChecked == true) Refresh();
            Counts();
            _list.ScrollIntoView(a.Views[0].Row);
        }

        // ------------------------------------------------------------ «Очистить»

        private void Run_Click(object sender, RoutedEventArgs e)
        {
            var chosen = CheckedRows;
            if (chosen.Count == 0) return;
            foreach (var r in _rows) r.Busy = null;
            List<BusyView> busy;
            try
            {
                Mouse.OverrideCursor = Cursors.Wait;
                busy = CheckBusy?.Invoke(chosen) ?? new List<BusyView>();
            }
            catch (Exception ex)
            {
                Mouse.OverrideCursor = null;
                Dialogs.Message(this, "Не удалось проверить, заняты ли виды", ex.Message);
                return;
            }
            finally
            {
                Mouse.OverrideCursor = null;
            }
            if (busy.Count == 0)
            {
                Action = PickAction.Clean;
                DialogResult = true;
                return;
            }
            foreach (var b in busy) b.Row.Busy = "занят: " + b.Owner;
            if (Dialogs.Busy(this, busy))
            {
                foreach (var b in busy) b.Row.Checked = false;
                if (_hide.IsChecked == true) Refresh();
                Counts();
            }
        }
    }

}
