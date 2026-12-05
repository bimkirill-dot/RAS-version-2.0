using System.Collections.Generic;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Documents;
using RASv2.RebarRecords.Logic;

namespace RASv2.RebarRecords.UI
{
    /// <summary>Небольшие окна в стиле «Выбора видов»: «Справка», «Виды заняты», сообщение.</summary>
    public static class Dialogs
    {
        /// <summary>Текст «Справки» — для обычного человека, коротко. «# » — заголовок.</summary>
        public const string HelpText =
            "# Инструкция\n" +
            "1. Откройте все рабочие наборы;\n" +
            "2. Отметьте нужные виды;\n" +
            "3. Запустите команду;\n" +
            "4. После завершения синхронизируйтесь с освобождением всех занятых элементов и рабочих наборов.\n\n" +
            "# Важно\n" +
            "1. Стержни, которые видны на виде, не обрабатываются;\n" +
            "2. Если вид занят коллегой, инструмент скажет кем — попросите его синхронизироваться с освобождением.";

        public static void Help(Window owner)
        {
            var w = Make(owner, "Справка", 560);
            var text = new TextBlock { TextWrapping = TextWrapping.Wrap, LineHeight = 19 };
            foreach (var part in HelpText.Split('\n'))
            {
                // «# …» — заголовок, полужирным
                var head = part.StartsWith("# ");
                if (text.Inlines.Count > 0) text.Inlines.Add(new LineBreak());
                text.Inlines.Add(head ? (Inline)new Bold(new Run(part.Substring(2))) : new Run(part));
            }
            var ok = Primary("Закрыть");
            ok.IsCancel = true;
            ok.Click += (s, e) => w.Close();
            w.Content = Layout(null, text, ok);
            Show(w);
        }

        /// <summary>«Виды заняты»: вид — кто занял. true — снять с них галочки, false — «Назад».</summary>
        public static bool Busy(Window owner, IList<BusyView> busy)
        {
            var w = Make(owner, "Виды заняты", 560);
            w.ResizeMode = ResizeMode.CanResizeWithGrip;
            w.MinWidth = 420;
            w.MaxHeight = SystemParameters.WorkArea.Height - 80;

            var table = new Grid();
            table.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            table.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            AddRow(table, "Вид", "Кто занял", true);
            foreach (var b in busy.OrderBy(x => x.Owner).ThenBy(x => x.Row.Name, NaturalComparer.Instance))
                AddRow(table, b.Row.Name, b.Owner, false);
            var list = new Border
            {
                BorderThickness = new Thickness(1),
                CornerRadius = new CornerRadius(4),
                Padding = new Thickness(0, 2, 0, 2),
                Margin = new Thickness(0, 10, 0, 0),
                Child = new ScrollViewer { VerticalScrollBarVisibility = ScrollBarVisibility.Auto, Content = table }
            };
            list.SetResourceReference(Border.BorderBrushProperty, "Line");

            var people = busy.Select(b => b.Owner).Distinct().Count();
            var intro = new TextBlock
            {
                TextWrapping = TextWrapping.Wrap,
                Text = (busy.Count == 1 ? "Этот вид сейчас занят" : $"Эти виды сейчас заняты ({busy.Count})") +
                       ", очистка на них не пройдёт. " +
                       (people == 1 ? "Попросите этого человека" : "Попросите этих людей") +
                       " синхронизироваться с освобождением — или снимите с этих видов галочки и запустите без них."
            };
            var body = new DockPanel();
            DockPanel.SetDock(intro, Dock.Top);
            body.Children.Add(intro);
            body.Children.Add(list);

            var uncheck = false;
            var off = Primary("Снять галочки");
            off.ToolTip = "Снять галочки с занятых видов и вернуться к выбору";
            off.Click += (s, e) =>
            {
                uncheck = true;
                w.Close();
            };
            var back = new Button { Content = "Назад", Margin = new Thickness(8, 0, 0, 0), IsCancel = true };
            back.Click += (s, e) => w.Close();
            w.Content = Layout("Виды заняты другими людьми", body, off, back);
            Show(w);
            return uncheck;
        }

        public static void Message(Window owner, string header, string text)
        {
            var w = Make(owner, Cleaner.Title, 520);
            var ok = Primary("Закрыть");
            ok.IsCancel = true;
            ok.Click += (s, e) => w.Close();
            w.Content = Layout(header, new TextBlock { Text = text, TextWrapping = TextWrapping.Wrap }, ok);
            Show(w);
        }

        // ------------------------------------------------------------

        private static Window Make(Window owner, string title, double width)
        {
            var w = new Window();
            RecordsTheme.ApplyCode(w);
            w.Title = title;
            w.Width = width;
            w.SizeToContent = SizeToContent.Height;
            w.ResizeMode = ResizeMode.NoResize;
            if (owner != null && owner.IsLoaded)
            {
                w.Owner = owner;
                w.WindowStartupLocation = WindowStartupLocation.CenterOwner;
            }
            else
            {
                w.WindowStartupLocation = WindowStartupLocation.CenterScreen;
            }
            return w;
        }

        /// <summary>Заголовок, содержимое, кнопки справа внизу — как в «Выборе видов».</summary>
        private static FrameworkElement Layout(string header, FrameworkElement body, params Button[] buttons)
        {
            var root = new DockPanel { Margin = new Thickness(20, 14, 20, 16) };
            if (header != null)
            {
                var h = new TextBlock { Text = header, FontSize = 16, FontWeight = FontWeights.SemiBold, Margin = new Thickness(0, 0, 0, 10) };
                DockPanel.SetDock(h, Dock.Top);
                root.Children.Add(h);
            }
            var bar = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right, Margin = new Thickness(0, 16, 0, 0) };
            foreach (var b in buttons) bar.Children.Add(b);
            DockPanel.SetDock(bar, Dock.Bottom);
            root.Children.Add(bar);
            root.Children.Add(body);
            return root;
        }

        private static Button Primary(string text)
        {
            var b = new Button { Content = text };
            b.SetResourceReference(FrameworkElement.StyleProperty, "PrimaryButton");
            return b;
        }

        private static void AddRow(Grid table, string view, string owner, bool head)
        {
            var row = table.RowDefinitions.Count;
            table.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            var a = Cell(view, head, new Thickness(10, 4, 12, 4));
            var b = Cell(owner, head, new Thickness(0, 4, 10, 4));
            Grid.SetRow(a, row);
            Grid.SetRow(b, row);
            Grid.SetColumn(b, 1);
            table.Children.Add(a);
            table.Children.Add(b);
        }

        private static TextBlock Cell(string text, bool head, Thickness margin)
        {
            var t = new TextBlock { Text = text, Margin = margin, TextTrimming = TextTrimming.CharacterEllipsis, ToolTip = head ? null : text };
            if (head)
            {
                t.FontWeight = FontWeights.SemiBold;
                t.SetResourceReference(TextBlock.ForegroundProperty, "Muted");
            }
            return t;
        }

        private static void Show(Window w)
        {
            w.ShowDialog();
        }
    }
}
