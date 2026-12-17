using CocoroConsole.Models.OtomeKairoApi;
using CocoroConsole.Services;
using CocoroConsole.Utilities;
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;

namespace CocoroConsole.Controls
{
    /// <summary>
    /// 端末固有設定とアバター・マイク設定を編集する設定ウィンドウ。
    /// 人格・モデル・記憶・定期思考・カメラ・Watcher・MCP は OtomeKairo WebUI で編集する。
    /// </summary>
    public partial class SettingWindow : Window
    {
        private Dictionary<string, object> _originalDisplaySettings = new Dictionary<string, object>();
        private OtomeKairoAvatarSpeechEditorState _originalAvatarSpeech = new OtomeKairoAvatarSpeechEditorState();
        private List<OtomeKairoConsoleAvatarPresentation> _originalAvatarPresentations = new List<OtomeKairoConsoleAvatarPresentation>();
        private OtomeKairoConsoleMotionSettings _originalMotion = new OtomeKairoConsoleMotionSettings();

        private ICommunicationService? _communicationService;
        private OtomeKairoApiClient? _apiClient;

        private OtomeKairoConsoleClientEditorState? _loadedConsoleClientEditorState;
        private OtomeKairoAvatarSpeechEditorState? _loadedAvatarSpeechEditorState;

        public bool IsClosed { get; private set; } = false;
        private bool _saving;
        private bool _accepted;

        public SettingWindow() : this(null)
        {
        }

        public SettingWindow(ICommunicationService? communicationService, Func<ElfMn1View, Task<bool>>? previewViewAsync = null)
        {
            InitializeComponent();
            ShowSettingsPage("display");

            _communicationService = communicationService;

            InitializeApiClient();
            UpdateWebUiPage();

            DisplaySettingsControl.SettingsChanged += (sender, args) => MarkSettingsChanged();
            DisplaySettingsControl.SetCommunicationService(_communicationService);
            DisplaySettingsControl.PreviewViewAsync = previewViewAsync;
            DisplaySettingsControl.InitializeFromAppSettings();

            InitializeAvatarSettings();
            SystemSettingsControl.SettingsChanged += (sender, args) => MarkSettingsChanged();
            SystemSettingsControl.Initialize();
            BackupSettings();
            _ = InitializeRemoteSettingsAsync();
        }

        protected override void OnSourceInitialized(System.EventArgs e)
        {
            base.OnSourceInitialized(e);
            InitializeMainServices();
        }

        private void InitializeMainServices()
        {
            if (Owner is MainWindow mainWindow &&
                typeof(MainWindow).GetField("_communicationService", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance)?.GetValue(mainWindow) is CommunicationService service)
            {
                _communicationService = service;
            }
            LoadLicenseText();
        }

        private void InitializeApiClient()
        {
            try
            {
                _apiClient?.Dispose();
                _apiClient = null;

                var appSettings = AppSettings.Instance;
                var baseUrl = appSettings.GetOtomeKairoBaseUrl();
                var token = appSettings.OtomeKairoBearerToken;

                if (!string.IsNullOrEmpty(token))
                {
                    _apiClient = new OtomeKairoApiClient(baseUrl, token);
                }
            }
            catch (Exception ex)
            {
                Debug.WriteLine($"APIクライアント初期化エラー: {ex.Message}");
            }
        }

        /// <summary>
        /// 端末設定とアバター音声設定を取得し、表示・アバター・マイク UI に反映する。
        /// </summary>
        private async Task InitializeRemoteSettingsAsync()
        {
            SettingsContentHost.IsEnabled = false;
            OkButton.IsEnabled = false;
            ApplyButton.IsEnabled = false;

            if (_apiClient == null)
            {
                return;
            }

            try
            {
                var status = await _apiClient.GetOtomeKairoStatusAsync();
                var consoleClientEditorState = await _apiClient.ConnectConsoleClientAsync(
                    AppSettings.Instance.ClientId);
                var avatarSpeechEditorState = await _apiClient.GetAvatarSpeechEditorStateAsync();
                var currentSettings = (await _apiClient.GetOtomeKairoConfigAsync()).SettingsSnapshot;
                var persons = await _apiClient.GetPersonsAsync();
                if (IsClosed)
                {
                    return;
                }

                AppSettings.Instance.IsLocalAudioSupported = status.GetLocalAudioSupported();
                AppSettings.Instance.ApplyRemoteSettings(
                    consoleClientEditorState.Settings,
                    currentSettings,
                    persons.Persons,
                    avatarSpeechEditorState);
                _loadedConsoleClientEditorState = consoleClientEditorState;
                _loadedAvatarSpeechEditorState = avatarSpeechEditorState;

                DisplaySettingsControl.InitializeFromAppSettings();
                AvatarManagementControl.RefreshAvatarList();
                AnimationSettingsControl.Initialize();
                SystemSettingsControl.ReloadFromAppSettings();
                BackupSettings();
                SettingsContentHost.IsEnabled = true;
                OkButton.IsEnabled = true;
                ApplyButton.IsEnabled = false;
            }
            catch (Exception ex)
            {
                Debug.WriteLine($"端末設定初期化エラー: {ex.Message}");
                if (!IsClosed)
                {
                    MessageBox.Show($"設定の読み込みに失敗しました: {ex.Message}", "エラー",
                        MessageBoxButton.OK, MessageBoxImage.Error);
                }
            }
        }

        private void InitializeAvatarSettings()
        {
            AvatarManagementControl.Initialize();
            AvatarManagementControl.SettingsChanged += (sender, args) => MarkSettingsChanged();

            if (_communicationService != null)
            {
                AnimationSettingsControl.SetCommunicationService(_communicationService);
            }
            AnimationSettingsControl.Initialize();
            AnimationSettingsControl.SettingsChanged += (sender, args) => MarkSettingsChanged();
        }

        private void BackupSettings()
        {
            DisplaySettingsControl.SaveToSnapshot();
            _originalDisplaySettings = DisplaySettingsControl.GetSnapshot();

            var appSettings = AppSettings.Instance;
            _originalAvatarSpeech = AppSettings.CloneDocument(appSettings.AvatarSpeech);
            _originalAvatarPresentations = appSettings.ConsoleClient.AvatarPresentations
                .Select(AppSettings.CloneDocument)
                .ToList();
            _originalMotion = AppSettings.CloneDocument(appSettings.ConsoleClient.Motion);
        }

        private void MarkSettingsChanged()
        {
            if (ApplyButton != null && SettingsContentHost.IsEnabled && !ApplyButton.IsEnabled)
            {
                ApplyButton.IsEnabled = true;
            }
        }

        private void NavigationButton_Checked(object sender, RoutedEventArgs e)
        {
            if (SettingsContentHost == null
                || sender is not RadioButton { Tag: string pageId })
            {
                return;
            }

            ShowSettingsPage(pageId);
        }

        private void ShowSettingsPage(string pageId)
        {
            DisplaySettingsControl.Visibility = Visibility.Collapsed;
            AvatarManagementControl.Visibility = Visibility.Collapsed;
            AnimationSettingsControl.Visibility = Visibility.Collapsed;
            SystemSettingsControl.Visibility = Visibility.Collapsed;
            WebUiPage.Visibility = Visibility.Collapsed;
            LicensePage.Visibility = Visibility.Collapsed;

            switch (pageId)
            {
                case "avatar":
                    ShowPage(AvatarManagementControl);
                    break;
                case "motion":
                    ShowPage(AnimationSettingsControl);
                    break;
                case "microphone":
                    ShowPage(SystemSettingsControl);
                    break;
                case "webui":
                    UpdateWebUiPage();
                    ShowPage(WebUiPage);
                    break;
                case "license":
                    ShowPage(LicensePage);
                    break;
                default:
                    ShowPage(DisplaySettingsControl);
                    break;
            }
        }

        private void ShowPage(FrameworkElement page)
        {
            page.Visibility = Visibility.Visible;
        }

        private async void OkButton_Click(object sender, RoutedEventArgs e)
        {
            try
            {
                await ApplySettingsChangesAsync();
                _accepted = true;
                Close();
            }
            catch (Exception ex)
            {
                MessageBox.Show($"設定の保存中にエラーが発生しました: {ex.Message}", "エラー", MessageBoxButton.OK, MessageBoxImage.Error);
            }
        }

        private void CancelButton_Click(object sender, RoutedEventArgs e)
        {
            Close();
        }

        private async void ApplyButton_Click(object sender, RoutedEventArgs e)
        {
            try
            {
                await ApplySettingsChangesAsync();
                BackupSettings();
            }
            catch (Exception ex)
            {
                MessageBox.Show($"設定の保存中にエラーが発生しました: {ex.Message}", "エラー", MessageBoxButton.OK, MessageBoxImage.Error);
            }
        }

        private async Task ApplySettingsChangesAsync()
        {
            if (!AreRemoteSettingsLoaded())
            {
                throw new InvalidOperationException(
                    "OtomeKairoの通常設定を取得していません。トレイの「接続先設定」で接続し直してください。");
            }

            SettingsContentHost.IsEnabled = false;
            OkButton.IsEnabled = false;
            ApplyButton.IsEnabled = false;
            CancelButton.IsEnabled = false;
            _saving = true;
            try
            {
                await DisplaySettingsControl.FinishPreviewAsync(restore: false);
                await SaveAllSettingsAsync();
            }
            catch (Exception saveError)
            {
                ApplyButton.IsEnabled = true;
                try
                {
                    await DisplaySettingsControl.FinishPreviewAsync(restore: true);
                }
                catch (Exception restoreError)
                {
                    throw new InvalidOperationException($"{saveError.Message}\n実機の表示を戻せませんでした。{restoreError.Message}", saveError);
                }
                throw;
            }
            finally
            {
                _saving = false;
                SettingsContentHost.IsEnabled = true;
                OkButton.IsEnabled = true;
                CancelButton.IsEnabled = true;
            }
        }

        private bool AreRemoteSettingsLoaded()
        {
            return _loadedConsoleClientEditorState != null &&
                _loadedAvatarSpeechEditorState != null;
        }

        private async Task SaveAllSettingsAsync()
        {
            try
            {
                DisplaySettingsControl.SaveToSnapshot();
                var displaySnapshot = DisplaySettingsControl.GetSnapshot();
                var display = AppSettings.CloneDocument(AppSettings.Instance.ConsoleClient.Display);
                DisplaySettingsControl.ApplySnapshot(displaySnapshot, display);

                SystemSettingsControl.ApplyToAppSettings();
                UpdateAvatarAndAnimationAppSettings();

                await SaveAllSettingsToApiAsync(display);
                DisplaySettingsControl.CommitView(display.ElfMn1);
                _originalDisplaySettings = displaySnapshot;

                if (_communicationService != null)
                {
                    await _communicationService.RefreshOtomeKairoCurrentSettingsAsync();
                }
                else
                {
                    AppSettings.Instance.SaveAppSettings();
                }

                AvatarManagementControl.RefreshAvatarList();
            }
            catch (System.Exception ex)
            {
                Debug.WriteLine($"[SettingWindow] 設定の保存に失敗しました: {ex.Message}");
                throw;
            }
        }

        /// <summary>
        /// 端末設定とアバター音声設定だけを API へ保存する。
        /// </summary>
        private async Task SaveAllSettingsToApiAsync(OtomeKairoConsoleDisplaySettings display)
        {
            if (_apiClient == null)
            {
                throw new InvalidOperationException("OtomeKairo APIクライアントを初期化できません。");
            }

            try
            {
                AppSettings.Instance.PrepareAvatarSpeechForSave();
                AppSettings.Instance.PrepareConsoleClientForSave();
                _loadedAvatarSpeechEditorState = await _apiClient.ReplaceAvatarSpeechEditorStateAsync(
                    AppSettings.Instance.AvatarSpeech);
                var client = AppSettings.CloneDocument(AppSettings.Instance.ConsoleClient);
                client.Display = display;
                _loadedConsoleClientEditorState = await _apiClient.ReplaceConsoleClientEditorStateAsync(
                    AppSettings.Instance.ClientId, client);
                AppSettings.Instance.ConsoleClient.Display = _loadedConsoleClientEditorState.Settings.Display;
                Debug.WriteLine("[SettingWindow] 端末設定とアバター音声設定を OtomeKairo API に保存しました");
            }
            catch (Exception ex)
            {
                Debug.WriteLine($"[SettingWindow] 設定の保存に失敗しました: {ex.Message}");
                throw;
            }
        }

        private void RestoreOriginalSettings()
        {
            DisplaySettingsControl.ApplySnapshot(_originalDisplaySettings, AppSettings.Instance.ConsoleClient.Display);
            DisplaySettingsControl.InitializeFromAppSettings();

            var appSettings = AppSettings.Instance;
            appSettings.AvatarSpeech = AppSettings.CloneDocument(_originalAvatarSpeech);
            appSettings.ConsoleClient.AvatarPresentations = _originalAvatarPresentations
                .Select(AppSettings.CloneDocument)
                .ToList();
            appSettings.ConsoleClient.Motion = AppSettings.CloneDocument(_originalMotion);

            AvatarManagementControl.RefreshAvatarList();
            AnimationSettingsControl.Initialize();
            SystemSettingsControl.ReloadFromAppSettings();
        }

        private void UpdateAvatarAndAnimationAppSettings()
        {
            var motion = AppSettings.Instance.ConsoleClient.Motion;
            AvatarManagementControl.SyncCurrentAvatarFromUi();
            var animationSets = AnimationSettingsControl.GetAnimationSettings();
            motion.AnimationSets = animationSets;
            var index = AnimationSettingsControl.GetCurrentAnimationSettingIndex();
            if (index >= 0 && index < animationSets.Count)
            {
                motion.SelectedAnimationSetId = animationSets[index].AnimationSetId;
            }
        }

        protected override void OnClosing(System.ComponentModel.CancelEventArgs e)
        {
            base.OnClosing(e);
            if (_saving && !Dispatcher.HasShutdownStarted) e.Cancel = true;
        }

        protected override async void OnClosed(EventArgs e)
        {
            IsClosed = true;
            bool restore = !_accepted && AreRemoteSettingsLoaded();
            if (restore) RestoreOriginalSettings();
            _apiClient?.Dispose();
            _apiClient = null;
            _communicationService = null;
            base.OnClosed(e);
            if (!restore) return;
            try
            {
                await DisplaySettingsControl.FinishPreviewAsync(restore: true);
            }
            catch (OperationCanceledException) when (Dispatcher.HasShutdownStarted) { }
            catch (Exception ex)
            {
                MessageBox.Show($"実機の表示を戻せませんでした。{ex.Message}", "エラー", MessageBoxButton.OK, MessageBoxImage.Error);
            }
        }

        private void LoadLicenseText()
        {
            try
            {
                var assembly = System.Reflection.Assembly.GetExecutingAssembly();
                var resourceName = "CocoroConsole.Resource.License.txt";

                using (var stream = assembly.GetManifestResourceStream(resourceName))
                {
                    if (stream != null)
                    {
                        using (var reader = new System.IO.StreamReader(stream))
                        {
                            LicenseTextBox.Text = reader.ReadToEnd();
                        }
                    }
                    else
                    {
                        LicenseTextBox.Text = "ライセンスリソースが見つかりませんでした。";
                    }
                }
            }
            catch (Exception ex)
            {
                LicenseTextBox.Text = $"ライセンスリソースの読み込み中にエラーが発生しました: {ex.Message}";
            }
        }

        private void LogViewerButton_Click(object sender, RoutedEventArgs e)
        {
            try
            {
                _communicationService?.OpenLogViewer();
            }
            catch (Exception ex)
            {
                MessageBox.Show($"ログビューアーの起動に失敗しました: {ex.Message}",
                               "エラー",
                               MessageBoxButton.OK,
                               MessageBoxImage.Error);
            }
        }

        private void UpdateWebUiPage()
        {
            try
            {
                var webUiUrl = AppSettings.Instance.GetOtomeKairoWebUiUrl();
                WebUiUrlTextBox.Text = webUiUrl;
                OpenWebUiButton.ToolTip = webUiUrl;
            }
            catch
            {
                WebUiUrlTextBox.Text = string.Empty;
                OpenWebUiButton.ToolTip = "OtomeKairo WebUI を既定のブラウザで開きます";
            }
        }

        private void CopyWebUiUrlButton_Click(object sender, RoutedEventArgs e)
        {
            if (string.IsNullOrWhiteSpace(WebUiUrlTextBox.Text))
            {
                return;
            }

            try
            {
                Clipboard.SetText(WebUiUrlTextBox.Text);
            }
            catch (Exception ex)
            {
                MessageBox.Show(
                    $"URL のコピーに失敗しました: {ex.Message}",
                    "エラー",
                    MessageBoxButton.OK,
                    MessageBoxImage.Error);
            }
        }

        private void OpenWebUiButton_Click(object sender, RoutedEventArgs e)
        {
            try
            {
                var webUiUrl = AppSettings.Instance.GetOtomeKairoWebUiUrl();
                UIHelper.OpenUrlInBrowser(webUiUrl);
            }
            catch (Exception ex)
            {
                MessageBox.Show(
                    $"OtomeKairo WebUI を開けませんでした: {ex.Message}",
                    "エラー",
                    MessageBoxButton.OK,
                    MessageBoxImage.Error);
            }
        }
    }
}
