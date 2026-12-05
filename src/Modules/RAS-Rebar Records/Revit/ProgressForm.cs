using System;
using System.Drawing;
using System.Windows.Forms;

namespace RASv2.RebarRecords
{
    /// <summary>Небольшое окно хода с «Отмена» поверх Revit — как в отдельной dll (DECISIONS.md модуля, 05.12.2026).</summary>
    internal sealed class ProgressForm : Form
    {
        private readonly Label _text;
        private readonly ProgressBar _bar;
        private readonly Button _cancel;
        private DateTime _last = DateTime.MinValue;

        public bool Cancelled { get; private set; }

        public ProgressForm()
        {
            Text = Cleaner.Title;
            FormBorderStyle = FormBorderStyle.FixedDialog;
            ControlBox = false;
            ShowInTaskbar = false;
            StartPosition = FormStartPosition.CenterScreen;
            TopMost = true;
            ClientSize = new Size(480, 108);
            Font = new Font("Segoe UI", 9f);
            _text = new Label { Left = 12, Top = 12, Width = 456, Height = 20, AutoEllipsis = true };
            _bar = new ProgressBar { Left = 12, Top = 38, Width = 456, Height = 18 };
            _cancel = new Button { Text = "Отмена", Left = 380, Top = 68, Width = 88, Height = 28 };
            _cancel.Click += (s, e) =>
            {
                Cancelled = true;
                _cancel.Enabled = false;
                _text.Text = "Отмена…";
            };
            Controls.AddRange(new Control[] { _text, _bar, _cancel });
        }

        /// <summary>Показать ход (не чаще 10 раз в секунду). Возвращает false, если нажали «Отмена».</summary>
        public bool Step(string text, int done, int total)
        {
            if (!Cancelled && (DateTime.Now - _last).TotalMilliseconds >= 100 || done >= total)
            {
                _last = DateTime.Now;
                if (!Cancelled) _text.Text = text;
                _bar.Maximum = Math.Max(1, total);
                _bar.Value = Math.Max(0, Math.Min(done, _bar.Maximum));
                Application.DoEvents();
            }
            return !Cancelled;
        }
    }

    /// <summary>Окно Revit как владелец окна хода.</summary>
    internal sealed class RevitWindow : IWin32Window
    {
        public RevitWindow(IntPtr handle)
        {
            Handle = handle;
        }

        public IntPtr Handle { get; }
    }
}
