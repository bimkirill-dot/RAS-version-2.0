using System.Collections.Generic;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using RASv2.ClashAnalysis.Logic;

namespace RASv2.ClashAnalysis.UI
{
    /// <summary>
    /// Галочки «удалять перед сохранением RVT» (Logic.RvtRemove.Items) — в шестерёнке и в «Настройках RVT» строки (разработчик,
    /// 18.11.2026): поставлена — удалять; в настройках хранится «оставить».
    /// </summary>
    internal sealed class RvtRemoveChecks
    {
        private readonly List<(RvtRemove.Item Item, CheckBox Box)> _boxes = new List<(RvtRemove.Item, CheckBox)>();

        public RvtRemoveChecks(Panel host, RoutedEventHandler changed)
        {
            foreach (var item in RvtRemove.Items)
            {
                var box = new CheckBox
                {
                    Content = item.Title, ToolTip = item.Tip + ": стоит — удалять перед сохранением RVT", Margin = new Thickness(0, 3, 16, 3),
                    VerticalAlignment = VerticalAlignment.Center,
                };
                if (changed != null)
                {
                    box.Checked += changed;
                    box.Unchecked += changed;
                }
                host.Children.Add(box);
                _boxes.Add((item, box));
            }
        }

        public void Fill(RvtOptions o)
        {
            foreach (var (item, box) in _boxes) box.IsChecked = !item.Keep(o);
        }

        public void Read(RvtOptions o)
        {
            foreach (var (item, box) in _boxes) item.SetKeep(o, box.IsChecked != true);
        }

        /// <summary>Для «Отмена с правками спрашивает».</summary>
        public string State => string.Concat(_boxes.Select(x => x.Box.IsChecked == true ? "1" : "0"));
    }
}
