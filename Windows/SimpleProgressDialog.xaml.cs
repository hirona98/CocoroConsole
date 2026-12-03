using System;
using System.ComponentModel;
using System.Windows;

namespace CocoroConsole.Windows
{
    public partial class SimpleProgressDialog : Window
    {
        private bool _allowCloseWithoutCancel;
        private bool _cancelSignaled;

        public event EventHandler? CancellationRequested;

        public SimpleProgressDialog(string initialMessage = "処理中です...", bool showCancelButton = true)
        {
            InitializeComponent();
            MessageText.Text = initialMessage;
            CancelButton.Visibility = showCancelButton ? Visibility.Visible : Visibility.Collapsed;
        }

        public void UpdateMessage(string message)
        {
            MessageText.Text = message;
        }

        public void CloseSilently()
        {
            _allowCloseWithoutCancel = true;
            if (IsLoaded || IsVisible)
            {
                Close();
            }
        }

        private void CancelButton_Click(object sender, RoutedEventArgs e)
        {
            RequestCancellation();
        }

        protected override void OnClosing(CancelEventArgs e)
        {
            if (!_allowCloseWithoutCancel)
            {
                e.Cancel = true;
                RequestCancellation();
                return;
            }

            base.OnClosing(e);
        }

        private void RequestCancellation()
        {
            if (_cancelSignaled)
            {
                return;
            }

            _cancelSignaled = true;
            CancelButton.IsEnabled = false;
            SubMessageText.Text = "中断しています...";
            CancellationRequested?.Invoke(this, EventArgs.Empty);
        }
    }
}
