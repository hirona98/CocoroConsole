using System;
using System.Globalization;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Media;

namespace CocoroConsole.Controls
{
    public partial class ElfMn1Slider : UserControl
    {
        private bool _syncing;

        public ElfMn1Slider() => InitializeComponent();

        public string Label
        {
            get => Caption.Text;
            set
            {
                Caption.Text = value;
                AutomationProperties.SetName(Bar, value);
                AutomationProperties.SetName(Number, value + "の値");
            }
        }

        public double Minimum { get => Bar.Minimum; set => Bar.Minimum = value; }
        public double Maximum { get => Bar.Maximum; set => Bar.Maximum = value; }
        public bool IsValid { get; private set; } = true;
        public event EventHandler? Changed;

        public double Value
        {
            get => Bar.Value;
            set
            {
                _syncing = true;
                Bar.Value = value;
                Number.Text = value.ToString("0.###");
                _syncing = false;
                ValidateNumber(out _);
            }
        }

        private bool ValidateNumber(out double value)
        {
            IsValid = double.TryParse(Number.Text, NumberStyles.Float, CultureInfo.CurrentCulture, out value)
                && value >= Minimum && value <= Maximum;
            if (IsValid) Number.ClearValue(BorderBrushProperty);
            else Number.BorderBrush = Brushes.Firebrick;
            Number.ToolTip = $"{Minimum} ～ {Maximum}";
            return IsValid;
        }

        private void Bar_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
        {
            if (_syncing) return;
            Value = e.NewValue;
            Changed?.Invoke(this, EventArgs.Empty);
        }

        private void Number_TextChanged(object sender, TextChangedEventArgs e)
        {
            if (_syncing) return;
            if (ValidateNumber(out double value))
            {
                _syncing = true;
                Bar.Value = value;
                _syncing = false;
            }
            Changed?.Invoke(this, EventArgs.Empty);
        }
    }
}
