using CocoroConsole.Services;
using CocoroConsole.Utilities;
using System;
using System.ComponentModel;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;

namespace CocoroConsole.Windows
{
    /// <summary>
    /// OtomeKairoへ接続する前段だけを扱うローカル設定画面。
    /// </summary>
    public partial class ConnectionSettingsWindow : Window
    {
        private readonly OtomeKairoConnectionBootstrapper _bootstrapper = new();
        private readonly OtomeKairoProcessManager _otomeKairoProcessManager;
        private readonly string _currentServerUrl;
        private readonly string _currentAccessToken;
        private readonly string _defaultCancelButtonText;
        private readonly bool _isBundledExecutableAvailable;

        private CancellationTokenSource? _operationCts;
        private bool _isBusy;

        public ConnectionSettingsWindow(
            OtomeKairoConnectionMode currentConnectionMode,
            string currentServerUrl,
            string currentAccessToken,
            OtomeKairoProcessManager otomeKairoProcessManager,
            string? initialErrorMessage = null,
            bool exitsApplicationOnClose = false)
        {
            InitializeComponent();
            _otomeKairoProcessManager = otomeKairoProcessManager ?? throw new ArgumentNullException(nameof(otomeKairoProcessManager));
            _currentServerUrl = currentServerUrl;
            _currentAccessToken = currentAccessToken;
            _defaultCancelButtonText = exitsApplicationOnClose ? "終了" : "キャンセル";
            _isBundledExecutableAvailable = OtomeKairoProcessManager.IsBundledExecutableAvailable();

            if (exitsApplicationOnClose)
            {
                PreviewPanel.Visibility = Visibility.Visible;
                PlayerPreview.IsEnabled = File.Exists(Path.Combine(AppContext.BaseDirectory, "CocoroShell", "CocoroShell.exe"));
                if (!PlayerPreview.IsEnabled)
                {
                    ToolTipService.SetShowOnDisabled(PlayerPreview, true);
                    PlayerPreview.ToolTip = @"CocoroShell\CocoroShell.exe がありません。";
                }
            }
            InitializeModeInputs(currentConnectionMode, currentServerUrl);
            StatusText.Text = initialErrorMessage ?? string.Empty;
            CancelButton.Content = _defaultCancelButtonText;
            Loaded += (_, _) =>
            {
                if (SelectedMode == OtomeKairoConnectionMode.Local)
                {
                    LocalPortTextBox.Focus();
                    LocalPortTextBox.SelectAll();
                }
                else
                {
                    ServerUrlComboBox.Focus();
                }
            };
        }

        internal bool? PreviewUnityEditor { get; private set; }

        private void EditorPreview_Click(object sender, RoutedEventArgs e)
        {
            PreviewUnityEditor = true;
            DialogResult = true;
        }

        private void PlayerPreview_Click(object sender, RoutedEventArgs e)
        {
            PreviewUnityEditor = false;
            DialogResult = true;
        }

        internal OtomeKairoConnectionResult? ConnectionResult { get; private set; }

        private OtomeKairoConnectionMode SelectedMode =>
            LocalModeRadioButton.IsChecked == true
                ? OtomeKairoConnectionMode.Local
                : OtomeKairoConnectionMode.Remote;

        private void InitializeModeInputs(
            OtomeKairoConnectionMode currentConnectionMode,
            string currentServerUrl)
        {
            var initialPort = OtomeKairoProcessManager.DefaultLocalPort;
            if (currentConnectionMode == OtomeKairoConnectionMode.Local)
            {
                try
                {
                    initialPort = OtomeKairoConnectionBootstrapper.ExtractLocalPort(currentServerUrl);
                }
                catch (InvalidOperationException)
                {
                    initialPort = OtomeKairoProcessManager.DefaultLocalPort;
                }
            }
            LocalPortTextBox.Text = initialPort.ToString(CultureInfo.InvariantCulture);

            PopulateServerUrlHistory(currentConnectionMode, currentServerUrl);

            if (currentConnectionMode == OtomeKairoConnectionMode.Local)
            {
                LocalModeRadioButton.IsChecked = true;
            }
            else
            {
                RemoteModeRadioButton.IsChecked = true;
            }

            UpdateModeControlStates();
        }

        private void PopulateServerUrlHistory(
            OtomeKairoConnectionMode currentConnectionMode,
            string currentServerUrl)
        {
            var history = AppSettings.Instance.ServerUrlHistory
                .Where(url => !string.IsNullOrWhiteSpace(url))
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToList();

            if (currentConnectionMode == OtomeKairoConnectionMode.Remote &&
                !string.IsNullOrWhiteSpace(currentServerUrl) &&
                !history.Any(url => string.Equals(
                    url,
                    currentServerUrl.Trim(),
                    StringComparison.OrdinalIgnoreCase)))
            {
                history.Insert(0, currentServerUrl.Trim());
            }

            ServerUrlComboBox.ItemsSource = history;
            if (currentConnectionMode == OtomeKairoConnectionMode.Remote)
            {
                ServerUrlComboBox.Text = currentServerUrl ?? string.Empty;
            }
            else
            {
                ServerUrlComboBox.Text = history.FirstOrDefault() ?? string.Empty;
            }
        }

        private void ConnectionModeRadioButton_Checked(object sender, RoutedEventArgs e)
        {
            if (!IsInitialized)
            {
                return;
            }

            UpdateModeControlStates();
        }

        private void LocalPortTextBox_TextChanged(object sender, TextChangedEventArgs e)
        {
            if (!IsInitialized)
            {
                return;
            }

            UpdateLocalPreviewAndHint();
        }

        private void UpdateModeControlStates()
        {
            var isLocal = SelectedMode == OtomeKairoConnectionMode.Local;
            LocalSettingsPanel.IsEnabled = !_isBusy && isLocal;
            RemoteSettingsPanel.IsEnabled = !_isBusy && !isLocal;
            ConnectButton.Content = isLocal ? "起動して接続" : "接続";
            UpdateLocalPreviewAndHint();
        }

        private void UpdateLocalPreviewAndHint()
        {
            if (int.TryParse(
                    LocalPortTextBox.Text.Trim(),
                    NumberStyles.None,
                    CultureInfo.InvariantCulture,
                    out var port) &&
                port >= 1 && port <= 65535)
            {
                LocalUrlPreviewText.Text = $"({OtomeKairoProcessManager.BuildLocalServerUrl(port)})";
            }
            else
            {
                LocalUrlPreviewText.Text = string.Empty;
            }

            if (_isBundledExecutableAvailable)
            {
                LocalModeHintText.Foreground = new SolidColorBrush(Color.FromRgb(0x66, 0x66, 0x66));
                LocalModeHintText.Text = "同梱の OtomeKairo.exe を起動し、終了時に自動停止します（0.0.0.0 で待受）。";
            }
            else
            {
                LocalModeHintText.Foreground = Brushes.Firebrick;
                LocalModeHintText.Text = $"同梱の OtomeKairo.exe が見つかりません（{OtomeKairoProcessManager.ExecutablePath}）。";
            }
        }

        private async void ConnectButton_Click(object sender, RoutedEventArgs e)
        {
            if (_isBusy)
            {
                return;
            }

            var selectedMode = SelectedMode;
            using var operationCts = new CancellationTokenSource();
            _operationCts = operationCts;
            SetBusy(true);

            OtomeKairoConnectionResult result;
            try
            {
                result = selectedMode == OtomeKairoConnectionMode.Local
                    ? await ConnectLocalAsync(operationCts.Token)
                    : await ConnectToServerAsync(selectedMode, ServerUrlComboBox.Text, operationCts.Token);
            }
            catch (OperationCanceledException)
            {
                StatusText.Foreground = Brushes.Firebrick;
                StatusText.Text = selectedMode == OtomeKairoConnectionMode.Local
                    ? "OtomeKairo の起動・接続を中止しました。"
                    : "OtomeKairo への接続を中止しました。";
                return;
            }
            catch (Exception ex)
            {
                StatusText.Foreground = Brushes.Firebrick;
                StatusText.Text = ex.Message;
                return;
            }
            finally
            {
                _operationCts = null;
                SetBusy(false);
            }

            ConnectionResult = result;
            DialogResult = true;
        }

        private async Task<OtomeKairoConnectionResult> ConnectLocalAsync(CancellationToken cancellationToken)
        {
            var port = OtomeKairoConnectionBootstrapper.ParseLocalPort(LocalPortTextBox.Text);
            var localUrl = OtomeKairoProcessManager.BuildLocalServerUrl(port);
            if (!OtomeKairoProcessManager.IsBundledExecutableAvailable())
            {
                throw new FileNotFoundException(
                    $"OtomeKairo.exe が見つかりません: {OtomeKairoProcessManager.ExecutablePath}",
                    OtomeKairoProcessManager.ExecutablePath);
            }

            if (_otomeKairoProcessManager.IsRunning)
            {
                if (_otomeKairoProcessManager.RunningPort == port)
                {
                    return await ConnectToServerAsync(OtomeKairoConnectionMode.Local, localUrl, cancellationToken);
                }

                // 同一データディレクトリへの二重アクセスを防ぐため、
                // メイン側の切替処理で旧プロセスを停止してから新しいポートで起動する。
                OtomeKairoProcessManager.EnsurePortAvailable(port);
                return new OtomeKairoConnectionResult(
                    OtomeKairoConnectionMode.Local,
                    localUrl,
                    string.Empty,
                    requiresLocalRestart: true);
            }

            StatusText.Foreground = Brushes.DimGray;
            StatusText.Text = "OtomeKairo を起動しています...";
            await _otomeKairoProcessManager.StartAsync(port, cancellationToken);

            try
            {
                return await ConnectToServerAsync(OtomeKairoConnectionMode.Local, localUrl, cancellationToken);
            }
            catch
            {
                await _otomeKairoProcessManager.StopAsync();
                throw;
            }
        }

        private async Task<OtomeKairoConnectionResult> ConnectToServerAsync(
            OtomeKairoConnectionMode mode,
            string serverUrl,
            CancellationToken cancellationToken)
        {
            StatusText.Foreground = Brushes.DimGray;
            StatusText.Text = "OtomeKairo へ接続しています...";
            var result = await _bootstrapper.ConnectAsync(
                mode,
                serverUrl,
                _currentServerUrl,
                _currentAccessToken,
                cancellationToken);
            cancellationToken.ThrowIfCancellationRequested();
            return result;
        }

        private void CancelButton_Click(object sender, RoutedEventArgs e)
        {
            if (_isBusy)
            {
                CancelButton.IsEnabled = false;
                StatusText.Foreground = Brushes.DimGray;
                StatusText.Text = "中断しています...";
                _operationCts?.Cancel();
                return;
            }

            DialogResult = false;
        }

        protected override void OnClosing(CancelEventArgs e)
        {
            if (_isBusy)
            {
                e.Cancel = true;
                CancelButton.IsEnabled = false;
                StatusText.Foreground = Brushes.DimGray;
                StatusText.Text = "中断しています...";
                _operationCts?.Cancel();
                return;
            }

            base.OnClosing(e);
        }

        private void SetBusy(bool isBusy)
        {
            _isBusy = isBusy;
            PreviewPanel.IsEnabled = !isBusy;
            LocalModeRadioButton.IsEnabled = !isBusy;
            RemoteModeRadioButton.IsEnabled = !isBusy;
            ConnectButton.IsEnabled = !isBusy;
            CancelButton.IsEnabled = true;
            CancelButton.Content = isBusy ? "中止" : _defaultCancelButtonText;
            UpdateModeControlStates();
        }
    }
}
