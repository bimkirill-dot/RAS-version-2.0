using System.Windows;

namespace RASv2.BlockMirrorRotation.UI
{
    /// <summary>Что сделать: отразить и вернуть / только отразить и запомнить / только вернуть по запомненному (24.11.2026).</summary>
    public enum MirrorMode
    {
        Full,
        MirrorOnly,
        RestoreOnly,
    }

    /// <summary>
    /// «Отразить блок»: что сделать, «Переименовать оси», снимки, листы, «Выполнить» / «Отмена». Кнопки, кисти — общие образцы
    /// ядра. «Только вернуть» доступно, когда есть запомненное отражение (saved — его описание).
    /// </summary>
    public partial class MirrorWindow : Window
    {
        private readonly int _views;

        public MirrorWindow(int views, string saved, bool own)
        {
            RASv2.Core.WindowTheme.Apply(this);
            InitializeComponent();
            _views = views;
            if (saved == null)
            {
                ModeRestore.IsEnabled = false;
                ModeRestoreText.Text = "Только вернуть оформление — запомненного отражения нет";
                ModeFull.IsChecked = true;
            }
            else
            {
                ModeRestoreText.Text = "Только вернуть оформление — по запомненному: " + saved + (own ? "" : " (другая модель)");
                if (own) ModeRestore.IsChecked = true;
                else ModeFull.IsChecked = true;
            }
        }

        public MirrorMode Mode => ModeRestore.IsChecked == true ? MirrorMode.RestoreOnly
            : ModeMirror.IsChecked == true ? MirrorMode.MirrorOnly : MirrorMode.Full;

        public bool RenameGrids => Rename.IsEnabled && Rename.IsChecked == true;

        public bool ShotsBeforeOn => ShotsBefore.IsEnabled && ShotsBefore.IsChecked == true;
        public bool ShotsAfterOn => ShotsAfter.IsEnabled && ShotsAfter.IsChecked == true;

        /// <summary>Какие листы (снимки, быстрая проверка, «только вернуть»): null — не нужно, пусто — все, иначе — часть номера или имени.</summary>
        public string ShotsFilterText => ShotsFilterRow.IsEnabled ? ShotsFilter.Text.Trim() : null;

        /// <summary>Оформление — только на отобранных листах (быстрая проверка); фильтр пуст — все.</summary>
        public bool OnlyFilteredOn => OnlyFiltered.IsEnabled && OnlyFiltered.IsChecked == true && !string.IsNullOrEmpty(ShotsFilterText);

        private void Mode_Changed(object sender, RoutedEventArgs e) => Update();

        private void Shots_Changed(object sender, RoutedEventArgs e) => Update();

        private void Update()
        {
            if (Info == null || Go == null) return;
            var mode = Mode;
            Rename.IsEnabled = mode != MirrorMode.MirrorOnly;
            ShotsBefore.IsEnabled = mode != MirrorMode.RestoreOnly;
            ShotsAfter.IsEnabled = mode != MirrorMode.MirrorOnly;
            var shots = ShotsBeforeOn || ShotsAfterOn;
            ShotsFilterRow.IsEnabled = shots || mode == MirrorMode.RestoreOnly;
            OnlyFiltered.IsEnabled = mode == MirrorMode.RestoreOnly || (mode == MirrorMode.Full && shots);
            if (mode == MirrorMode.RestoreOnly && OnlyFiltered.IsChecked != true) OnlyFiltered.IsChecked = true;
            Go.IsEnabled = _views > 0 || mode == MirrorMode.RestoreOnly;
            switch (mode)
            {
                case MirrorMode.MirrorOnly:
                    Info.Text = "Плагин запомнит оформление на всех видах на листах (" + _views + ") в файл, Revit отразит модель. " +
                                "Оформление не возвращается — сохраните модель, потом «Только вернуть оформление» на нужных листах.";
                    Hint.Text = "Ось отражения выберите в окне Revit «Отразить проект» — оно откроется после «Выполнить».";
                    break;
                case MirrorMode.RestoreOnly:
                    Info.Text = "Модель уже отражена. Плагин вернёт оформление по запомненному при отражении — на листах, " +
                                "отобранных ниже (пусто — на всех). Не понравилось — Ctrl+Z и снова, запомненное остаётся.";
                    Hint.Text = "Между отражением и этим шагом модель не правьте: запомненное — про те же элементы.";
                    break;
                default:
                    Info.Text = _views == 0
                        ? "В файле нет видов на листах — восстанавливать нечего. Откройте файл блока с оформленными листами."
                        : "Revit отразит модель целиком. Оформление на видах на листах (" + _views +
                          ") плагин запомнит до отражения и вернёт после: оси, уровни, марки, высотные отметки, размеры, текст. " +
                          "Что не получится — покажет списком.";
                    Hint.Text = "Ось отражения выберите в окне Revit «Отразить проект» — оно откроется после «Выполнить». Отменить всё — Ctrl+Z дважды.";
                    break;
            }
        }

        protected override void OnContentRendered(System.EventArgs e)
        {
            base.OnContentRendered(e);
            Update();
        }

        private void Go_Click(object sender, RoutedEventArgs e) => DialogResult = true;
    }
}
