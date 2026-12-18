using CocoroAI.Services;
using CocoroConsole.Communication;
using CocoroConsole.Controls;
using CocoroConsole.Models.OtomeKairoApi;
using CocoroConsole.Services;
using CocoroConsole.Utilities;
using CocoroConsole.Windows;
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using Forms = System.Windows.Forms;
using System.Windows.Interop;

namespace CocoroConsole
{

    /// <summary>
    /// MainWindow.xaml の相互作用ロジック
    /// </summary>
    public partial class MainWindow : Window
    {
        private ICommunicationService? _communicationService;
        private readonly IAppSettings _appSettings;
        private bool _isDesktopWatchEnabled;
        private SettingWindow? _settingWindow;
        private LogViewerWindow? _logViewerWindow;
        private JudgmentTraceViewerWindow? _judgmentTraceViewerWindow;
        private CurrentStateViewerWindow? _currentStateViewerWindow;
        private AutonomousRunViewerWindow? _autonomousRunViewerWindow;
        private ConnectionSettingsWindow? _connectionSettingsWindow;
        private DebugTraceListener? _debugTraceListener;
        private readonly Dictionary<string, List<BitmapSource>> _pendingConversationImages =
            new Dictionary<string, List<BitmapSource>>();
        private bool _isLogStreamHandlersAttached;
        private const string MainWindowPlacementKey = "MainWindow";
        private const string SettingWindowPlacementKey = "SettingWindow";
        private const string LogViewerWindowPlacementKey = "LogViewerWindow";
        private const string JudgmentTraceViewerWindowPlacementKey = "JudgmentTraceViewerWindow";
        private const string CurrentStateViewerWindowPlacementKey = "CurrentStateViewerWindow";
        private const string AutonomousRunViewerWindowPlacementKey = "AutonomousRunViewerWindow";

        // --- OtomeKairo の最新ステータス（ステータスバー復帰先） ---
        // ログ表示で一時的に上書きしても、指定時間後「その時点の最新状態」に戻すために保持する。
        private OtomeKairoStatus _latestOtomeKairoStatus = OtomeKairoStatus.WaitingForStartup;

        // --- ステータスバーの一時上書き（ログ表示用） ---
        // 直近ログで上書きし、指定間上書きが無ければ null に戻して通常表示へ復帰する。
        private string? _statusBarOverrideText;
        private DispatcherTimer? _statusBarOverrideTimer;
        private static readonly TimeSpan StatusBarOverrideTimeout = TimeSpan.FromSeconds(3);

        private static readonly HashSet<string> VoiceRelatedComponents = new(StringComparer.OrdinalIgnoreCase)
        {
            "SileroVAD",
            "VoiceRecognition",
            "SpeakerRecognition",
            "VoiceService"
        };

        // --- 明示的な終了処理が進行中か（0/1） ---
        // WPF の Shutdown 中に Closing をキャンセルすると、Dispatcher が Shutdown 開始状態のまま残って
        // UI が固まることがあるため、明示的終了時はキャンセルしない判定に使う。
        private int _isShutdownInProgress;
        private readonly SemaphoreSlim _connectionSwitchSemaphore = new(1, 1);
        private readonly SemaphoreSlim _shellSettingsApplySemaphore = new(1, 1);
        private readonly CocoroShellProcessManager _shellProcessManager;
        private readonly OtomeKairoProcessManager? _otomeKairoProcessManager;
        private readonly DispatcherTimer _shellMonitorTimer;
        private CancellationTokenSource _shellLifetimeCancellation = new();
        private bool _hasAppliedInitialShellState;
        private bool _isShellOperationInProgress;
        private bool _isShellConnectionChanging;
        private string? _shellOperationError;

        public MainWindow()
        {
            InitializeComponent();

            // ウィンドウのロード時にメッセージテキストボックスにフォーカスを設定するイベントを追加
            this.Loaded += MainWindow_Loaded;

            // 設定サービスの取得
            _appSettings = AppSettings.Instance;
            _otomeKairoProcessManager = (Application.Current as App)?.OtomeKairoProcessManager;
            if (_otomeKairoProcessManager != null)
            {
                _otomeKairoProcessManager.UnexpectedExit += OnLocalOtomeKairoUnexpectedExit;
            }
            _shellProcessManager = new CocoroShellProcessManager(_appSettings);
            _shellProcessManager.StateChanged += OnShellStateChanged;
            _shellMonitorTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(1) };
            _shellMonitorTimer.Tick += OnShellMonitorTick;
            _shellMonitorTimer.Start();

            // メインウィンドウ位置を復元し、以降の移動を記録する
            WindowPlacementManager.AttachAndRestore(this, MainWindowPlacementKey, _appSettings);

            // 初期化と接続
            InitializeApp();
        }

        private void LogViewerMenuItem_Click(object sender, RoutedEventArgs e)
        {
            OpenLogViewer();
        }

        private void JudgmentTraceViewerMenuItem_Click(object sender, RoutedEventArgs e)
        {
            OpenJudgmentTraceViewer();
        }

        private void CurrentStateViewerMenuItem_Click(object sender, RoutedEventArgs e)
        {
            OpenCurrentStateViewer();
        }

        private void AutonomousRunViewerMenuItem_Click(object sender, RoutedEventArgs e)
        {
            OpenAutonomousRunViewer();
        }


        /// <summary>
        /// チャット履歴をクリア
        /// </summary>
        public void ClearChatHistory()
        {
            ChatControlInstance.ClearChat();
        }

        private void PositionWindowNearMain(Window child)
        {
            if (!IsLoaded)
            {
                Loaded += (_, __) => PositionWindowNearMain(child);
                return;
            }

            var handle = new WindowInteropHelper(this).Handle;
            var screen = Forms.Screen.FromHandle(handle);
            var workArea = screen.WorkingArea;

            child.WindowStartupLocation = WindowStartupLocation.Manual;

            void ApplyPosition()
            {
                var targetLeft = Left + 40;
                var targetTop = Top + 40;
                var childWidth = Math.Max(child.ActualWidth, child.Width);
                var childHeight = Math.Max(child.ActualHeight, child.Height);

                if (double.IsNaN(childWidth) || childWidth <= 0)
                {
                    childWidth = child.Width;
                }

                if (double.IsNaN(childHeight) || childHeight <= 0)
                {
                    childHeight = child.Height;
                }

                var left = Math.Min(Math.Max(targetLeft, workArea.Left), workArea.Right - childWidth);
                var top = Math.Min(Math.Max(targetTop, workArea.Top), workArea.Bottom - childHeight);

                child.Left = left;
                child.Top = top;
            }

            child.Loaded += (_, __) => ApplyPosition();
            ApplyPosition();
        }

        /// <summary>
        /// ウィンドウのロード完了時のイベントハンドラ
        /// </summary>
        private void MainWindow_Loaded(object sender, RoutedEventArgs e)
        {
            // ChatControlのMessageTextBoxにフォーカス設定
            ChatControlInstance.FocusMessageTextBox();
        }

        /// <summary>
        /// アプリケーション初期化
        /// </summary>
        private void InitializeApp()
        {
            try
            {
                RegisterEventHandlers();

                // 通信サービスを初期化
                // CommunicationServiceが初回Normal時にotomekairo設定を取得・反映する
                InitializeCommunicationService();

                // CocoroConsole側ログを捕捉（ステータス表示用）
                AttachDebugTraceListener();

                // ボタンの初期状態を設定
                InitializeButtonStates();

                // 初期ステータス表示
                if (_communicationService != null)
                {
                    // 通信サービスが持つ最新状態を初期表示として反映
                    UpdateOtomeKairoStatusDisplay(_communicationService.CurrentStatus);
                }

                // APIサーバーの起動を開始
                _ = StartApiServerAsync();
            }
            catch (Exception ex)
            {
                UIHelper.ShowError("初期化エラー", ex.Message);
            }
        }

        /// <summary>
        /// ボタンの初期状態を設定
        /// </summary>
        private void InitializeButtonStates()
        {
            UpdateShellButtonState();
            _isDesktopWatchEnabled = _appSettings.ConsoleClient.DesktopCapture.Enabled;
            UpdateDesktopWatchButtonState();

            // 現在のキャラクターの設定を反映
            var currentAvatar = GetStoredAvatarSetting();
            if (currentAvatar != null)
            {
                UpdateMicrophoneButtonState(currentAvatar.Stt.Enabled);
                UpdateTtsButtonState(currentAvatar.Tts.Enabled);
            }
        }

        private void UpdateDesktopWatchButtonState()
        {
            var isPaused = !_isDesktopWatchEnabled;
            if (ScreenshotButtonImage != null)
            {
                ScreenshotButtonImage.Source = new Uri(isPaused
                    ? "pack://application:,,,/Resource/icon/ScreenShotOFF.svg"
                    : "pack://application:,,,/Resource/icon/ScreenShotON.svg",
                    UriKind.Absolute);
            }
            if (PauseScreenshotButton != null)
            {
                PauseScreenshotButton.ToolTip = isPaused ? "デスクトップウォッチを有効にする" : "デスクトップウォッチを無効にする";
                PauseScreenshotButton.Opacity = isPaused ? 0.6 : 1.0;
            }
        }

        private void OnShellStateChanged(object? sender, EventArgs e)
        {
            UpdateShellButtonState();
        }

        private void OnShellMonitorTick(object? sender, EventArgs e)
        {
            if (_shellProcessManager.RefreshState() && _shellProcessManager.Error is string message)
                ChatControlInstance.AddSystemErrorMessage(message);
        }

        private void OnLocalOtomeKairoUnexpectedExit(object? sender, OtomeKairoProcessExitedEventArgs e)
        {
            UIHelper.RunOnUIThread(() =>
            {
                if (_isShutdownInProgress != 0)
                {
                    return;
                }

                var detail = string.IsNullOrWhiteSpace(e.RecentErrorOutput)
                    ? string.Empty
                    : $"{Environment.NewLine}{e.RecentErrorOutput}";
                ChatControlInstance.AddSystemErrorMessage(
                    $"ローカルの OtomeKairo が予期せず終了しました（終了コード: {e.ExitCode}）。トレイの「接続先設定」から再起動してください。{detail}");
            });
        }

        private void UpdateShellButtonState()
        {
            var running = _shellProcessManager.IsRunning;
            var busy = _isShellOperationInProgress || _shellProcessManager.IsBusy;
            var presentation = _appSettings.GetCurrentAvatarPresentation();
            var hasAvatar = presentation != null && !string.IsNullOrWhiteSpace(presentation.Model);
            ShellButtonImage.Source = new Uri(running
                ? "pack://application:,,,/Resource/icon/AvatarON.svg"
                : "pack://application:,,,/Resource/icon/AvatarOFF.svg", UriKind.Absolute);
            ShellButton.Opacity = running ? 1.0 : 0.6;
            var action = running ? "CocoroShellを終了" : "CocoroShellを起動";
            var error = _shellOperationError ?? _shellProcessManager.Error;
            var description = busy
                ? $"CocoroShell: {(_shellProcessManager.IsBusy ? _shellProcessManager.Operation : "設定を保存中")}..."
                : !running && !hasAvatar ? "表示するアバターが設定されていません" : action;
            ShellButton.ToolTip = !busy && error != null ? $"{action}（前回の操作に失敗: {error}）" : description;
            System.Windows.Automation.AutomationProperties.SetName(ShellButton, (string)ShellButton.ToolTip);
            ShellButton.IsEnabled = !busy && !_isShellConnectionChanging &&
                _isShutdownInProgress == 0 && IsOtomeKairoOperational() && (running || hasAvatar);
        }

        private async Task RunShellOperationAsync(Func<CancellationToken, Task> operation, CancellationToken cancellationToken)
        {
            await _shellSettingsApplySemaphore.WaitAsync(cancellationToken);
            try
            {
                cancellationToken.ThrowIfCancellationRequested();
                _isShellOperationInProgress = true;
                _shellOperationError = null;
                UpdateShellButtonState();
                await operation(cancellationToken);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                _shellOperationError = ex.Message;
                throw;
            }
            finally
            {
                _isShellOperationInProgress = false;
                UpdateShellButtonState();
                _shellSettingsApplySemaphore.Release();
            }
        }

        private async void ShellButton_Click(object sender, RoutedEventArgs e)
        {
            await SetShellEnabledAsync(!_shellProcessManager.IsRunning);
        }

        private async Task SetShellEnabledAsync(bool enabled)
        {
            var service = _communicationService;
            if (service == null || !ShellButton.IsEnabled)
            {
                return;
            }

            var cancellationToken = _shellLifetimeCancellation.Token;
            try
            {
                await RunShellOperationAsync(async token =>
                {
                    using var saveTimeout = CancellationTokenSource.CreateLinkedTokenSource(token);
                    saveTimeout.CancelAfter(TimeSpan.FromSeconds(10));
                    await service.SetCocoroShellEnabledAsync(enabled, saveTimeout.Token);
                    token.ThrowIfCancellationRequested();
                    if (enabled)
                    {
                        await service.PrepareShellRuntimeAsync(token);
                        token.ThrowIfCancellationRequested();
                        await _shellProcessManager.StartAsync(token);
                    }
                    else
                    {
                        await _shellProcessManager.StopAsync(token);
                    }
                }, cancellationToken);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                // 接続先変更・Console終了時は後続の停止処理へ引き継ぐ。
            }
            catch (Exception ex)
            {
                _shellOperationError = ex is OperationCanceledException ? "端末設定の保存がタイムアウトしました。" : ex.Message;
                UpdateShellButtonState();
                ChatControlInstance.AddSystemErrorMessage($"CocoroShellの切り替えに失敗しました: {_shellOperationError}");
            }
        }

        /// <summary>
        /// 通信サービスを初期化
        /// </summary>
        private void InitializeCommunicationService()
        {
            // 通信サービスを初期化 (REST APIサーバーを使用)
            _communicationService = new CommunicationService(_appSettings);
            AttachCommunicationServiceHandlers(_communicationService);
        }

        /// <summary>
        /// 通信サービスからMainWindowへ必要なイベントだけを接続する。
        /// </summary>
        private void AttachCommunicationServiceHandlers(ICommunicationService communicationService)
        {
            // 通信サービスのイベントハンドラを設定
            communicationService.UiMessageReceived += OnUiMessageReceived;
            communicationService.ConversationOutputReceived += OnConversationOutputReceived;
            communicationService.VoiceConversationInputReceived += OnVoiceConversationInputReceived;
            communicationService.ConversationInputBusyChanged += OnConversationInputBusyChanged;
            communicationService.ControlCommandReceived += OnControlCommandReceived;
            communicationService.ErrorOccurred += OnErrorOccurred;
            communicationService.StatusChanged += OnOtomeKairoStatusChanged;
            communicationService.SettingsLoadErrorChanged += OnSettingsLoadErrorChanged;
            communicationService.AudioRuntimeStateChanged += OnAudioRuntimeStateChanged;
            communicationService.EventsStreamConnectionChanged += OnEventsStreamConnectionChanged;
        }

        /// <summary>
        /// 破棄する通信サービスからMainWindowのイベントを切り離す。
        /// </summary>
        private void DetachCommunicationServiceHandlers(ICommunicationService communicationService)
        {
            communicationService.UiMessageReceived -= OnUiMessageReceived;
            communicationService.ConversationOutputReceived -= OnConversationOutputReceived;
            communicationService.VoiceConversationInputReceived -= OnVoiceConversationInputReceived;
            communicationService.ConversationInputBusyChanged -= OnConversationInputBusyChanged;
            communicationService.ControlCommandReceived -= OnControlCommandReceived;
            communicationService.ErrorOccurred -= OnErrorOccurred;
            communicationService.StatusChanged -= OnOtomeKairoStatusChanged;
            communicationService.SettingsLoadErrorChanged -= OnSettingsLoadErrorChanged;
            communicationService.AudioRuntimeStateChanged -= OnAudioRuntimeStateChanged;
            communicationService.EventsStreamConnectionChanged -= OnEventsStreamConnectionChanged;
        }

        /// <summary>
        /// APIサーバーを起動（非同期タスク）
        /// </summary>
        private async Task StartApiServerAsync()
        {
            try
            {
                if (_communicationService != null && !_communicationService.IsServerRunning)
                {
                    // APIサーバーを起動
                    await _communicationService.StartServerAsync();
                }
            }
            catch (Exception ex)
            {
                Debug.WriteLine($"APIサーバー起動エラー: {ex.Message}");
            }
        }

        /// <summary>
        /// UIコントロールのイベントハンドラを登録
        /// </summary>
        private void RegisterEventHandlers()
        {
            // チャットコントロールのイベント登録
            ChatControlInstance.MessageSent += OnChatMessageSent;

            // 設定保存イベントの登録
            AppSettings.SettingsSaved += OnSettingsSaved;
            AppSettings.RemoteSettingsApplied += OnRemoteSettingsApplied;
            AppSettings.PersonsUpdated += OnPersonsUpdated;
        }

        private void OnRemoteSettingsApplied(object? sender, EventArgs e)
        {
            UIHelper.RunOnUIThread(() =>
            {
                if (_isShutdownInProgress == 0 && _appSettings.HasRemoteSettings)
                {
                    ChatControlInstance.UpdateConversationPersonChoices(_appSettings.Persons);
                }
            });
        }

        private void OnPersonsUpdated(object? sender, PersonsUpdatedEventArgs e)
        {
            UIHelper.RunOnUIThread(() =>
            {
                if (_isShutdownInProgress == 0 && _appSettings.HasRemoteSettings)
                {
                    ChatControlInstance.UpdateConversationPersonChoices(
                        _appSettings.Persons,
                        e.PreferredPersonRef);
                }
            });
        }

        /// <summary>
        /// OtomeKairoステータスに基づいて表示を更新
        /// </summary>
        /// <param name="status">OtomeKairoのステータス</param>
        private void UpdateOtomeKairoStatusDisplay(OtomeKairoStatus status)
        {
            // --- 最新状態を保持（ログ表示の復帰先になる） ---
            _latestOtomeKairoStatus = status;

            // --- 送信ボタンの有効/無効を状態に応じて更新 ---
            bool isConversationInputBusy = _communicationService?.IsConversationInputBusy ?? false;

            // --- OtomeKairo起動待ちは最優先表示（ログ上書きより優先） ---
            if (status == OtomeKairoStatus.WaitingForStartup)
            {
                _statusBarOverrideTimer?.Stop();
                _statusBarOverrideText = null;
            }

            // --- ステータスバー表示は「通常表示 or ログ上書き」を統一して描画する ---
            RenderStatusBarText(BuildOtomeKairoStatusBarText(status));

            // 送信ボタンの有効/無効を制御
            // NOTE:
            // - 送信中（SSEストリーム中）は UI 表示が 1 本前提なので、二重送信を抑止する。
            // - ステータスが Normal のときだけ送信可能にする。
            bool isSendEnabled = _appSettings.HasRemoteSettings &&
                status == OtomeKairoStatus.Normal &&
                !isConversationInputBusy;
            ChatControlInstance.UpdateSendButtonEnabled(isSendEnabled);

            // OtomeKairo未接続中は接続先設定以外の操作を開始させない。
            var isOperational = _appSettings.HasRemoteSettings &&
                status != OtomeKairoStatus.WaitingForStartup;
            MicButton.IsEnabled = isOperational;
            MuteButton.IsEnabled = isOperational;
            PauseScreenshotButton.IsEnabled = isOperational;
            AdminButton.IsEnabled = isOperational;
            UpdateShellButtonState();
            if (CocoroAiTitleText.ContextMenu != null)
            {
                CocoroAiTitleText.ContextMenu.IsEnabled = isOperational;
            }
        }

        #region チャットコントロールイベントハンドラ

        /// <summary>
        /// チャットメッセージ送信時のハンドラ
        /// </summary>
        private void OnChatMessageSent(object? sender, ChatMessageSubmission submission)
        {
            // APIサーバーが起動している場合のみ送信
            var service = _communicationService;
            if (service == null || !service.IsServerRunning)
            {
                ChatControlInstance.AddSystemErrorMessage("サーバーが起動していません");
                return;
            }

            // --- 送信中は二重送信を抑止（Enter送信などの抜け道もあるため） ---
            if (service.IsConversationInputBusy)
            {
                ChatControlInstance.AddSystemErrorMessage("前の対話入力が処理中です。発話を待ってください。");
                return;
            }

            // UIスレッドで画像データを取得・処理（スレッドセーフな形式に変換）
            var imageSources = ChatControlInstance.GetAttachedImageSources();
            var imageDataUrls = ChatControlInstance.GetAndClearAttachedImages();
            var messageId = $"chat_message:{Guid.NewGuid():N}";

            // 表示は conversation_input event を正本にし、画像だけ送信元で保持する。
            _pendingConversationImages[messageId] = imageSources;

            // --- 送信開始と同時に送信ボタンを無効化（連打を防ぐ） ---
            ChatControlInstance.UpdateSendButtonEnabled(false);

            // 非同期でOtomeKairoにメッセージを送信（UIをブロックしない）
            _ = Task.Run(async () =>
            {
                try
                {
                    // OtomeKairoにメッセージを送信（API使用、画像付きの場合は画像データも送信）
                    await service.SendConversationInputToOtomeKairoAsync(
                        messageId,
                        submission.Message,
                        submission.PersonRef,
                        submission.DisplayName,
                        imageDataUrls);
                }
                catch (TimeoutException)
                {
                    // UIスレッドでエラーメッセージを表示
                    UIHelper.RunOnUIThread(() =>
                    {
                        ChatControlInstance.AddSystemErrorMessage("AI発話がタイムアウトしました。もう一度お試しください。");
                    });
                }
                catch (HttpRequestException ex)
                {
                    // UIスレッドでエラーメッセージを表示
                    UIHelper.RunOnUIThread(() =>
                    {
                        ChatControlInstance.AddSystemErrorMessage("AI発話サーバーに接続できません。");
                    });
                    Debug.WriteLine($"HttpRequestException: {ex.Message}");
                }
                catch (Exception ex)
                {
                    // UIスレッドでエラーメッセージを表示
                    UIHelper.RunOnUIThread(() =>
                    {
                        ChatControlInstance.AddSystemErrorMessage($"エラーが発生しました: {ex.Message}");
                    });
                    Debug.WriteLine($"Exception: {ex}");
                }
            });
        }

        /// <summary>
        /// 設定保存時のイベントハンドラ
        /// </summary>
        private async void OnSettingsSaved(object? sender, EventArgs e)
        {
            if (!Dispatcher.CheckAccess())
            {
                await Dispatcher.InvokeAsync(() => OnSettingsSaved(sender, e));
                return;
            }
            if (_isShutdownInProgress != 0 || _isShellConnectionChanging)
            {
                return;
            }

            var service = _communicationService;
            var cancellationToken = _shellLifetimeCancellation.Token;
            try
            {
                if (IsOtomeKairoOperational() && service != null)
                {
                    await RunShellOperationAsync(async token =>
                    {
                        if (!ReferenceEquals(_communicationService, service) || !IsOtomeKairoOperational())
                        {
                            return;
                        }
                        var initialConnection = !_hasAppliedInitialShellState;
                        _hasAppliedInitialShellState = true;
                        await service.PrepareShellRuntimeAsync(token);
                        token.ThrowIfCancellationRequested();
                        await _shellProcessManager.ApplyAsync(initialConnection, token);
                    }, cancellationToken);
                    WindowPlacementManager.RestorePosition(this, MainWindowPlacementKey, _appSettings);
                }
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                return;
            }
            catch (Exception ex)
            {
                Debug.WriteLine($"CocoroShellへの設定反映に失敗しました: {ex.Message}");
                ChatControlInstance.AddSystemErrorMessage($"CocoroShellへの設定反映に失敗しました: {ex.Message}");
            }

            InitializeButtonStates();
            UpdateOtomeKairoStatusDisplay(_communicationService?.CurrentStatus ?? OtomeKairoStatus.WaitingForStartup);
        }

        #endregion

        #region 通信サービスイベントハンドラ

        /// <summary>
        /// チャットメッセージ受信時のハンドラ（CocoroConsole APIから）
        /// </summary>
        private void OnUiMessageReceived(object? sender, UiMessageRequest request)
        {
            UIHelper.RunOnUIThread(() =>
            {
                if (request.role == "user")
                {
                    if (TryGetConversationDisplayName(out var displayName))
                    {
                        ChatControlInstance.AddUserMessage(displayName, request.content);
                    }
                }
                else if (request.role == "assistant")
                {
                    // サーバー側処理済みメッセージをそのまま新規追加
                    ChatControlInstance.AddAiMessage(
                        request.personaDisplayName,
                        request.content,
                        request.forceNewBubble);
                }
            });
        }

        private void OnVoiceConversationInputReceived(
            object? sender,
            VoiceConversationInputEventArgs input)
        {
            UIHelper.RunOnUIThread(() =>
            {
                _pendingConversationImages.TryGetValue(input.MessageId, out var imageSources);
                _pendingConversationImages.Remove(input.MessageId);
                ChatControlInstance.AddUserMessage(input.DisplayName, input.Message, imageSources);
            });
        }

        private void OnConversationOutputReceived(object? sender, ConversationOutputEventArgs e)
        {
            UIHelper.RunOnUIThread(() =>
            {
                if (e.IsError)
                {
                    _pendingConversationImages.Clear();
                    ChatControlInstance.AddSystemErrorMessage(
                        $"[error] {e.ErrorMessage ?? "チャット中断"}");
                }
            });
        }

        private void OnConversationInputBusyChanged(object? sender, bool isBusy)
        {
            UIHelper.RunOnUIThread(() =>
            {
                // --- 送信ボタン状態を即時反映する（ステータスポーリングの待ちを作らない） ---
                var status = _communicationService?.CurrentStatus ?? OtomeKairoStatus.WaitingForStartup;
                UpdateOtomeKairoStatusDisplay(status);
            });
        }

        /// <summary>
        /// 制御コマンド受信時のハンドラ（CocoroConsole APIから）
        /// </summary>
        private void OnControlCommandReceived(object? sender, ControlRequest request)
        {
            UIHelper.RunOnUIThread(async () =>
            {
                // パラメータ情報をログ出力
                var paramsInfo = request.@params?.Count > 0 ? $" パラメータ: {request.@params.Count}個" : "";
                Debug.WriteLine($"制御コマンド受信: {request.action}, 理由: {request.reason}{paramsInfo}");

                switch (request.action)
                {
                    case "show_window":
                        (Application.Current as App)?.ShowMainWindow();
                        break;

                    case "open_settings":
                        OpenSettingsWindow();
                        break;

                    case "stop_shell":
                        if (_shellProcessManager.IsRunning)
                            await SetShellEnabledAsync(false);
                        break;

                    case "shutdown":
                        // 非同期でシャットダウン処理を実行
                        await PerformGracefulShutdownAsync();
                        break;

                    case "restart":
                        Debug.WriteLine("restart コマンドは現在未実装です");
                        break;

                    default:
                        Debug.WriteLine($"未知の制御コマンド: {request.action}");
                        break;
                }
            });
        }        /// <summary>
                 /// エラー発生時のハンドラ
                 /// </summary>
        private void OnErrorOccurred(object? sender, string error)
        {
            UIHelper.ShowError("エラー", error);
        }

        /// <summary>
        /// OtomeKairoステータス変更時のハンドラ
        /// </summary>
        private void OnSettingsLoadErrorChanged(object? sender, string? message)
        {
            UIHelper.RunOnUIThread(() =>
            {
                RenderStatusBarText(BuildOtomeKairoStatusBarText(_latestOtomeKairoStatus));
            });
        }

        private void OnOtomeKairoStatusChanged(object? sender, OtomeKairoStatus status)
        {
            UIHelper.RunOnUIThread(() =>
            {
                UpdateOtomeKairoStatusDisplay(status);
            });
        }

        /// <summary>
        /// OtomeKairoが通知した実効入力状態を音量表示とマイクボタンへ反映します。
        /// </summary>
        private void OnAudioRuntimeStateChanged(object? sender, OtomeKairoAudioRuntimeState state)
        {
            var active = state.Available &&
                !string.IsNullOrWhiteSpace(state.ActiveSource) &&
                state.PausedReason == null;
            UIHelper.RunOnUIThread(() =>
            {
                // 他接点からの STT / TTS トグルも同一正本で表示する。
                var currentAvatar = GetStoredAvatarSetting();
                if (currentAvatar != null)
                {
                    currentAvatar.Stt.Enabled = state.SttEnabled;
                    currentAvatar.Tts.Enabled = state.TtsEnabled;
                }
                UpdateMicrophoneButtonState(state.SttEnabled);
                UpdateTtsButtonState(state.TtsEnabled);
                ChatControlInstance.UpdateMicrophoneLevel(
                    state.Vad.Dbfs,
                    state.Vad.Speaking,
                    active);
            });
        }

        /// <summary>
        /// イベントストリーム切断時に古い音量表示を残しません。
        /// </summary>
        private void OnEventsStreamConnectionChanged(object? sender, bool isConnected)
        {
            if (isConnected)
            {
                return;
            }

            UIHelper.RunOnUIThread(() =>
            {
                ChatControlInstance.UpdateMicrophoneLevel(null, false, false);
            });
        }

        #endregion

        /// <summary>
        /// ログビューアーを開く
        /// </summary>
        public void OpenLogViewer()
        {
            if (!IsOtomeKairoOperational())
            {
                return;
            }

            // 既にログビューアーが開いている場合はアクティブにする
            if (_logViewerWindow != null && !_logViewerWindow.IsClosed)
            {
                _logViewerWindow.Activate();
                _logViewerWindow.WindowState = WindowState.Normal;
                return;
            }

            // ログビューアーを新規作成
            _logViewerWindow = new LogViewerWindow();
            var isLogViewerPositionRestored = WindowPlacementManager.AttachAndRestore(
                _logViewerWindow,
                LogViewerWindowPlacementKey,
                _appSettings);
            if (!isLogViewerPositionRestored)
            {
                PositionWindowNearMain(_logViewerWindow);
            }
            AttachLogStreamHandlers();
            AttachDebugTraceListener();

            // ウィンドウが閉じられた時の処理
            _logViewerWindow.Closed += async (sender, args) =>
            {
                DetachDebugTraceListener();
                DetachLogStreamHandlers();
                if (_communicationService != null)
                {
                    await _communicationService.StopLogStreamAsync();
                }
                _logViewerWindow = null;
            };

            // ログストリーム接続開始（失敗してもUIスレッドはブロックしない）
            if (_communicationService != null)
            {
                _ = _communicationService.StartLogStreamAsync();
                _logViewerWindow.UpdateStatusMessage("ログストリーム接続中...");
            }

            _logViewerWindow.Show();
        }

        public void OpenJudgmentTraceViewer()
        {
            if (!IsOtomeKairoOperational())
            {
                return;
            }

            if (_judgmentTraceViewerWindow != null && !_judgmentTraceViewerWindow.IsClosed)
            {
                _judgmentTraceViewerWindow.Activate();
                _judgmentTraceViewerWindow.WindowState = WindowState.Normal;
                return;
            }

            _judgmentTraceViewerWindow = new JudgmentTraceViewerWindow();
            var isPositionRestored = WindowPlacementManager.AttachAndRestore(
                _judgmentTraceViewerWindow,
                JudgmentTraceViewerWindowPlacementKey,
                _appSettings);
            if (!isPositionRestored)
            {
                PositionWindowNearMain(_judgmentTraceViewerWindow);
            }

            _judgmentTraceViewerWindow.Closed += (sender, args) =>
            {
                _judgmentTraceViewerWindow = null;
            };

            _judgmentTraceViewerWindow.Show();
        }

        public void OpenCurrentStateViewer()
        {
            if (!IsOtomeKairoOperational())
            {
                return;
            }

            if (_currentStateViewerWindow != null && !_currentStateViewerWindow.IsClosed)
            {
                _currentStateViewerWindow.Activate();
                _currentStateViewerWindow.WindowState = WindowState.Normal;
                return;
            }

            _currentStateViewerWindow = new CurrentStateViewerWindow();
            var isPositionRestored = WindowPlacementManager.AttachAndRestore(
                _currentStateViewerWindow,
                CurrentStateViewerWindowPlacementKey,
                _appSettings);
            if (!isPositionRestored)
            {
                PositionWindowNearMain(_currentStateViewerWindow);
            }

            _currentStateViewerWindow.Closed += (sender, args) =>
            {
                _currentStateViewerWindow = null;
            };

            _currentStateViewerWindow.Show();
        }

        public void OpenAutonomousRunViewer()
        {
            if (!IsOtomeKairoOperational())
            {
                return;
            }

            if (_autonomousRunViewerWindow != null && !_autonomousRunViewerWindow.IsClosed)
            {
                _autonomousRunViewerWindow.Activate();
                _autonomousRunViewerWindow.WindowState = WindowState.Normal;
                return;
            }

            _autonomousRunViewerWindow = new AutonomousRunViewerWindow();
            var isPositionRestored = WindowPlacementManager.AttachAndRestore(
                _autonomousRunViewerWindow,
                AutonomousRunViewerWindowPlacementKey,
                _appSettings);
            if (!isPositionRestored)
            {
                PositionWindowNearMain(_autonomousRunViewerWindow);
            }

            _autonomousRunViewerWindow.Closed += (sender, args) =>
            {
                _autonomousRunViewerWindow = null;
            };

            _autonomousRunViewerWindow.Show();
        }

        /// <summary>
        /// トレイメニューからローカルの接続先設定画面を開く。
        /// </summary>
        public async Task OpenConnectionSettingsAsync()
        {
            if (_connectionSettingsWindow != null)
            {
                if (!_connectionSettingsWindow.IsVisible)
                {
                    _connectionSettingsWindow.Show();
                }
                _connectionSettingsWindow.WindowState = WindowState.Normal;
                _connectionSettingsWindow.Activate();
                return;
            }

            var otomeKairoProcessManager = _otomeKairoProcessManager
                ?? throw new InvalidOperationException("OtomeKairo プロセス管理が初期化されていません。");

            _connectionSettingsWindow = new ConnectionSettingsWindow(
                _appSettings.ConnectionMode,
                _appSettings.ServerUrl,
                _appSettings.OtomeKairoBearerToken,
                otomeKairoProcessManager);
            if (IsVisible)
            {
                _connectionSettingsWindow.Owner = this;
                _connectionSettingsWindow.WindowStartupLocation = WindowStartupLocation.CenterOwner;
            }

            try
            {
                var dialogResult = _connectionSettingsWindow.ShowDialog();
                var connectionResult = _connectionSettingsWindow.ConnectionResult;
                if (dialogResult != true || connectionResult == null)
                {
                    return;
                }

                var modeChanged = _appSettings.ConnectionMode != connectionResult.ConnectionMode;
                var endpointChanged = !string.Equals(
                    _appSettings.GetOtomeKairoBaseUrl(),
                    connectionResult.ServerUrl,
                    StringComparison.OrdinalIgnoreCase);
                if (!modeChanged && !endpointChanged && !connectionResult.RequiresLocalRestart)
                {
                    _appSettings.IsLocalAudioSupported = connectionResult.LocalAudioSupported;
                    var accessTokenChanged = !string.Equals(
                        _appSettings.OtomeKairoBearerToken,
                        connectionResult.ConsoleAccessToken,
                        StringComparison.Ordinal);
                    if (accessTokenChanged)
                    {
                        _appSettings.SaveVerifiedConnection(
                            connectionResult.ConnectionMode,
                            connectionResult.ServerUrl,
                            connectionResult.ConsoleAccessToken);
                    }

                    if ((accessTokenChanged ||
                         !IsOtomeKairoOperational() ||
                         connectionResult.ConnectionMode == OtomeKairoConnectionMode.Local) &&
                        _communicationService != null)
                    {
                        await _communicationService.RefreshOtomeKairoCurrentSettingsAsync();
                    }
                    return;
                }

                await SwitchOtomeKairoConnectionAsync(connectionResult);
            }
            catch (Exception ex)
            {
                UIHelper.ShowError("接続先変更エラー", ex.Message);
            }
            finally
            {
                _connectionSettingsWindow = null;
            }
        }

        /// <summary>
        /// 旧接続先に属する実行状態を破棄して、新しいOtomeKairo接続として初期化する。
        /// </summary>
        private async Task SwitchOtomeKairoConnectionAsync(
            OtomeKairoConnectionResult connectionResult)
        {
            await _connectionSwitchSemaphore.WaitAsync();
            try
            {
                if (_isShutdownInProgress != 0)
                {
                    return;
                }
                _isShellConnectionChanging = true;
                UpdateShellButtonState();
                await StopCocoroShellForConnectionSwitchAsync();
                _hasAppliedInitialShellState = false;

                var previousCommunicationService = _communicationService;
                _communicationService = null;
                CloseConnectionScopedWindows();
                if (previousCommunicationService != null)
                {
                    DetachCommunicationServiceHandlers(previousCommunicationService);
                    await previousCommunicationService.StopServerAsync();
                    previousCommunicationService.Dispose();
                }

                // 外部サーバーへ切り替える場合またはローカルのポートを変更する場合は、旧ローカル OtomeKairo を停止する。
                if (_otomeKairoProcessManager != null &&
                    (connectionResult.ConnectionMode == OtomeKairoConnectionMode.Remote ||
                     connectionResult.RequiresLocalRestart))
                {
                    await _otomeKairoProcessManager.StopAsync();
                }

                if (connectionResult.RequiresLocalRestart)
                {
                    connectionResult = await RestartLocalOtomeKairoForPortSwitchAsync(connectionResult.ServerUrl);
                }

                _appSettings.IsLocalAudioSupported = connectionResult.LocalAudioSupported;
                _appSettings.SaveVerifiedConnection(
                    connectionResult.ConnectionMode,
                    connectionResult.ServerUrl,
                    connectionResult.ConsoleAccessToken);

                ChatControlInstance.ClearChat();
                ChatControlInstance.GetAndClearAttachedImages();
                ChatControlInstance.ResetConversationPersonChoices();
                ChatControlInstance.UpdateMicrophoneLevel(null, false, false);

                InitializeCommunicationService();
                UpdateOtomeKairoStatusDisplay(
                    _communicationService?.CurrentStatus ?? OtomeKairoStatus.WaitingForStartup);
                _ = StartApiServerAsync();
            }
            catch
            {
                // 外部接続のまま切替が途中失敗した場合は、検証用に起動したローカル OtomeKairo を残さない。
                if (_appSettings.ConnectionMode == OtomeKairoConnectionMode.Remote &&
                    _otomeKairoProcessManager != null &&
                    _otomeKairoProcessManager.IsRunning)
                {
                    try
                    {
                        await _otomeKairoProcessManager.StopAsync();
                    }
                    catch (Exception stopEx)
                    {
                        Debug.WriteLine($"切替失敗後の OtomeKairo 停止に失敗しました: {stopEx.Message}");
                    }
                }

                // 保存失敗を含む途中終了後も、現在のAppSettingsから通信境界を再構築する。
                if (_communicationService == null)
                {
                    InitializeCommunicationService();
                    UpdateOtomeKairoStatusDisplay(
                        _communicationService?.CurrentStatus ?? OtomeKairoStatus.WaitingForStartup);
                    _ = StartApiServerAsync();
                }
                throw;
            }
            finally
            {
                if (_shellLifetimeCancellation.IsCancellationRequested && _isShutdownInProgress == 0)
                {
                    _shellLifetimeCancellation.Dispose();
                    _shellLifetimeCancellation = new CancellationTokenSource();
                }
                _isShellConnectionChanging = false;
                UpdateShellButtonState();
                _connectionSwitchSemaphore.Release();
            }
        }

        private async Task<OtomeKairoConnectionResult> RestartLocalOtomeKairoForPortSwitchAsync(
            string targetLocalUrl)
        {
            var processManager = _otomeKairoProcessManager
                ?? throw new InvalidOperationException("OtomeKairo プロセス管理が初期化されていません。");
            var newPort = OtomeKairoConnectionBootstrapper.ExtractLocalPort(targetLocalUrl);

            using var restartCts = new CancellationTokenSource();
            var progressDialog = new SimpleProgressDialog("OtomeKairo を再起動しています...");
            if (IsVisible)
            {
                progressDialog.Owner = this;
                progressDialog.WindowStartupLocation = WindowStartupLocation.CenterOwner;
            }
            progressDialog.CancellationRequested += (_, _) => restartCts.Cancel();
            progressDialog.Show();

            try
            {
                await processManager.StartAsync(newPort, restartCts.Token);
                progressDialog.UpdateMessage("OtomeKairo へ接続しています...");
                var bootstrapper = new OtomeKairoConnectionBootstrapper();
                return await bootstrapper.ConnectAsync(
                    OtomeKairoConnectionMode.Local,
                    targetLocalUrl,
                    _appSettings.ServerUrl,
                    _appSettings.OtomeKairoBearerToken,
                    restartCts.Token);
            }
            catch
            {
                await processManager.StopAsync();
                throw;
            }
            finally
            {
                progressDialog.CloseSilently();
            }
        }

        private void CloseConnectionScopedWindows()
        {
            _settingWindow?.Close();
            _logViewerWindow?.Close();
            _judgmentTraceViewerWindow?.Close();
            _currentStateViewerWindow?.Close();
            _autonomousRunViewerWindow?.Close();
            foreach (var imagePreviewWindow in Application.Current.Windows
                .OfType<ImagePreviewWindow>()
                .ToList())
            {
                imagePreviewWindow.Close();
            }
        }

        private async Task StopCocoroShellForConnectionSwitchAsync()
        {
            _shellLifetimeCancellation.Cancel();
            await _shellSettingsApplySemaphore.WaitAsync();
            try
            {
                await _shellProcessManager.StopAsync(CancellationToken.None);
            }
            finally
            {
                _shellSettingsApplySemaphore.Release();
            }
        }

        private bool IsOtomeKairoOperational()
        {
            return _communicationService != null &&
                _appSettings.HasRemoteSettings &&
                _communicationService.CurrentStatus != OtomeKairoStatus.WaitingForStartup;
        }


        private void AttachLogStreamHandlers()
        {
            if (_communicationService == null || _isLogStreamHandlersAttached) return;

            _communicationService.LogMessagesReceived += OnLogStreamMessagesReceived;
            _communicationService.LogStreamConnectionChanged += OnLogStreamConnectionChanged;
            _communicationService.LogStreamError += OnLogStreamError;
            _isLogStreamHandlersAttached = true;
        }

        private void DetachLogStreamHandlers()
        {
            if (_communicationService == null || !_isLogStreamHandlersAttached) return;

            _communicationService.LogMessagesReceived -= OnLogStreamMessagesReceived;
            _communicationService.LogStreamConnectionChanged -= OnLogStreamConnectionChanged;
            _communicationService.LogStreamError -= OnLogStreamError;
            _isLogStreamHandlersAttached = false;
        }

        private void AttachDebugTraceListener()
        {
            if (_debugTraceListener != null) return;

            _debugTraceListener = DebugTraceListener.Register();
            _debugTraceListener.LogMessageReceived += OnDebugLogMessageReceived;
        }

        private void DetachDebugTraceListener()
        {
            if (_debugTraceListener == null) return;

            _debugTraceListener.LogMessageReceived -= OnDebugLogMessageReceived;
            _debugTraceListener.Unregister();
            _debugTraceListener = null;
        }

        private void OnDebugLogMessageReceived(object? sender, LogMessage logMessage)
        {
            if (IsVoiceRelatedLog(logMessage) && !IsRoutineVoiceLifecycleLog(logMessage))
            {
                UpdateStatusFromLog(logMessage);
            }

            if (_logViewerWindow == null || _logViewerWindow.IsClosed) return;

            UIHelper.RunOnUIThread(() =>
            {
                _logViewerWindow?.AddLogMessage(logMessage);
            });
        }

        private void OnLogStreamMessagesReceived(object? sender, IReadOnlyList<LogMessage> logs)
        {
            if (_logViewerWindow == null || _logViewerWindow.IsClosed) return;

            UIHelper.RunOnUIThread(() =>
            {
                _logViewerWindow?.AddLogMessages(logs);
            });
        }

        private void OnLogStreamConnectionChanged(object? sender, bool isConnected)
        {
            if (_logViewerWindow == null || _logViewerWindow.IsClosed) return;

            var status = isConnected ? "ログストリーム接続中" : "ログストリーム切断";
            UIHelper.RunOnUIThread(() => _logViewerWindow?.UpdateStatusMessage(status));
        }

        private void OnLogStreamError(object? sender, string error)
        {
            if (_logViewerWindow == null || _logViewerWindow.IsClosed) return;

            UIHelper.RunOnUIThread(() => _logViewerWindow?.UpdateStatusMessage($"ログストリームエラー: {error}"));
        }

        private static bool IsVoiceRelatedLog(LogMessage logMessage)
        {
            var component = logMessage.component ?? string.Empty;
            var message = logMessage.message ?? string.Empty;

            if (VoiceRelatedComponents.Contains(component)) return true;

            if (component.Contains("voice", StringComparison.OrdinalIgnoreCase)
                || component.Contains("vad", StringComparison.OrdinalIgnoreCase)
                || component.Contains("speaker", StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }

            if (message.Contains("音声", StringComparison.OrdinalIgnoreCase)
                || message.Contains("話者", StringComparison.OrdinalIgnoreCase)
                || message.Contains("ウェイク", StringComparison.OrdinalIgnoreCase)
                || message.Contains("認識", StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }

            return false;
        }

        private static bool IsRoutineVoiceLifecycleLog(LogMessage logMessage)
        {
            var message = logMessage.message ?? string.Empty;

            return message.Contains("音声認識サービスを開始しました", StringComparison.OrdinalIgnoreCase)
                || message.Contains("音声認識サービスを停止しました", StringComparison.OrdinalIgnoreCase)
                || message.Contains("音声認識機能が無効、またはAPIキーが未設定", StringComparison.OrdinalIgnoreCase)
                || message.Contains("Initialized with STT:", StringComparison.OrdinalIgnoreCase)
                || message.Contains("Started listening", StringComparison.OrdinalIgnoreCase)
                || message.Contains("Stopped listening", StringComparison.OrdinalIgnoreCase)
                || message.Contains("Started in ACTIVE state", StringComparison.OrdinalIgnoreCase)
                || message.Contains("Started in SLEEPING state", StringComparison.OrdinalIgnoreCase);
        }

        private void UpdateStatusFromLog(LogMessage logMessage)
        {
            UIHelper.RunOnUIThread(() =>
            {
                var componentText = string.IsNullOrWhiteSpace(logMessage.component) ? string.Empty : $"{logMessage.component} ";
                var messageText = logMessage.message ?? string.Empty;

                var statusText = $"状態: {componentText}{messageText}".Trim();

                // --- ログでステータスバーを一時上書き（デバウンス） ---
                // 直近ログで上書きし続け、指定時間ログ上書きが無ければ「その時点の最新ステータス表示」に戻す。
                SetStatusBarOverride(statusText);
            });
        }

        /// <summary>
        /// ステータスバーにログ由来の一時表示を設定し、一定時間後に通常表示へ復帰する（デバウンス）
        /// </summary>
        /// <param name="overrideText">ステータスバーに表示するテキスト（例: "状態: VoiceRecognition 〜"）</param>
        private void SetStatusBarOverride(string overrideText)
        {
            // --- 接続初期化の失敗と起動待ちは最優先表示（上書きしない） ---
            if (_communicationService?.SettingsLoadError != null
                || _latestOtomeKairoStatus == OtomeKairoStatus.WaitingForStartup)
            {
                return;
            }

            // --- 上書きテキストを更新 ---
            _statusBarOverrideText = overrideText;

            // --- 既存タイマーが無ければ作成（UIスレッド上） ---
            if (_statusBarOverrideTimer == null)
            {
                _statusBarOverrideTimer = new DispatcherTimer
                {
                    Interval = StatusBarOverrideTimeout
                };
                _statusBarOverrideTimer.Tick += OnStatusBarOverrideTimerTick;
            }

            // --- 表示を即時反映 ---
            RenderStatusBarText(_statusBarOverrideText);

            // --- デバウンス：タイマーをリセットして復帰を予約 ---
            _statusBarOverrideTimer.Stop();
            _statusBarOverrideTimer.Interval = StatusBarOverrideTimeout;
            _statusBarOverrideTimer.Start();
        }

        /// <summary>
        /// ステータスバー上書きのタイムアウト（上書きが無ければ通常表示へ復帰）
        /// </summary>
        private void OnStatusBarOverrideTimerTick(object? sender, EventArgs e)
        {
            // --- タイムアウト：上書きを解除して通常表示へ復帰 ---
            _statusBarOverrideTimer?.Stop();
            _statusBarOverrideText = null;
            RenderStatusBarText(BuildOtomeKairoStatusBarText(_latestOtomeKairoStatus));
        }

        /// <summary>
        /// 現在の状態（または一時上書き）に基づき、ステータスバーの表示を更新する
        /// </summary>
        /// <param name="normalStatusText">通常表示テキスト（例: "状態: OtomeKairo 正常動作中"）</param>
        private void RenderStatusBarText(string normalStatusText)
        {
            // --- OtomeKairo起動待ちは最優先表示 ---
            // 起動待ち中にログが流れても、ユーザーが状況を誤認しないよう「起動待ち」を固定で出す。
            var settingsLoadError = _communicationService?.SettingsLoadError;
            var textToShow = settingsLoadError != null
                ? $"状態: {settingsLoadError}"
                : _latestOtomeKairoStatus == OtomeKairoStatus.WaitingForStartup
                    ? BuildOtomeKairoStatusBarText(OtomeKairoStatus.WaitingForStartup)
                    : (_statusBarOverrideText ?? normalStatusText);

            // --- UI要素が未生成の場合は何もしない（初期化順による） ---
            if (ConnectionStatusText == null) return;

            ConnectionStatusText.Text = textToShow;
            ConnectionStatusText.ToolTip = textToShow;
        }

        /// <summary>
        /// OtomeKairoの状態から、ステータスバーの通常表示文字列を組み立てる
        /// </summary>
        /// <param name="status">OtomeKairoの状態</param>
        private string BuildOtomeKairoStatusBarText(OtomeKairoStatus status)
        {
            // --- 表示文言は UpdateOtomeKairoStatusDisplay と同じルールで統一 ---
            var statusText = status switch
            {
                OtomeKairoStatus.WaitingForStartup => "OtomeKairo接続待ち",
                OtomeKairoStatus.Normal => "正常動作中",
                OtomeKairoStatus.ProcessingConversationInput => "対話入力処理中",
                OtomeKairoStatus.ProcessingImage => "LLM画像処理中",
                _ => "不明な状態"
            };

            return $"状態: {statusText}";
        }

        /// <summary>
        /// アプリケーション終了時の処理
        /// </summary>
        protected override void OnClosed(EventArgs e)
        {
            try
            {
                // イベントハンドラの購読解除
                AppSettings.SettingsSaved -= OnSettingsSaved;
                AppSettings.RemoteSettingsApplied -= OnRemoteSettingsApplied;
                AppSettings.PersonsUpdated -= OnPersonsUpdated;
                if (_otomeKairoProcessManager != null)
                {
                    _otomeKairoProcessManager.UnexpectedExit -= OnLocalOtomeKairoUnexpectedExit;
                }
                _shellLifetimeCancellation.Cancel();
                _shellMonitorTimer.Stop();
                _shellMonitorTimer.Tick -= OnShellMonitorTick;
                _shellProcessManager.StateChanged -= OnShellStateChanged;
                _shellProcessManager.Dispose();

                // ステータスバー上書きタイマーの停止（閉じた後にTickで触らないようにする）
                _statusBarOverrideTimer?.Stop();
                if (_statusBarOverrideTimer != null)
                {
                    // --- Tick ハンドラを外して参照を切る（GCしやすくする） ---
                    _statusBarOverrideTimer.Tick -= OnStatusBarOverrideTimerTick;
                }
                _statusBarOverrideTimer = null;
                _statusBarOverrideText = null;

                // DebugTraceListenerの解除
                DetachDebugTraceListener();

                // 接続中ならリソース解放
                if (_communicationService != null)
                {
                    _communicationService.Dispose();
                    _communicationService = null;
                }
            }
            catch (Exception)
            {
                // 切断中のエラーは無視
            }

            base.OnClosed(e);
        }

        /// <summary>
        /// 設定ボタンクリック時のイベントハンドラ
        /// </summary>
        private void AdminButton_Click(object sender, RoutedEventArgs e)
        {
            OpenSettingsWindow();
        }

        /// <summary>
        /// 設定ウィンドウを開く。未接続時はメインウィンドウを表示する。
        /// </summary>
        public void OpenSettingsWindow()
        {
            if (!IsOtomeKairoOperational())
            {
                (Application.Current as App)?.ShowMainWindow();
                return;
            }

            try
            {
                // 既に設定画面が開いている場合はアクティブにする
                if (_settingWindow != null && !_settingWindow.IsClosed)
                {
                    _settingWindow.WindowState = WindowState.Normal;
                    _settingWindow.Activate();
                    _settingWindow.Topmost = true;
                    _settingWindow.Topmost = false;
                    return;
                }

                // 設定画面を新規作成
                _settingWindow = new SettingWindow(_communicationService, PreviewElfMn1Async);
                var isSettingPositionRestored = WindowPlacementManager.AttachAndRestore(
                    _settingWindow,
                    SettingWindowPlacementKey,
                    _appSettings);
                if (!isSettingPositionRestored)
                {
                    if (IsVisible && WindowState != WindowState.Minimized)
                    {
                        PositionWindowNearMain(_settingWindow);
                    }
                    else
                    {
                        _settingWindow.WindowStartupLocation = WindowStartupLocation.CenterScreen;
                    }
                }

                // ウィンドウが閉じられた時にボタンの状態を更新
                _settingWindow.Closed += SettingWindow_Closed;

                _settingWindow.Show(); // モードレスダイアログとして表示
                _settingWindow.Activate();
                _settingWindow.Topmost = true;
                _settingWindow.Topmost = false;
            }
            catch (Exception ex)
            {
                UIHelper.ShowError("設定取得エラー", ex.Message);
            }
        }

        /// <summary>
        /// 実機のプレビューと Shell の設定反映・再起動を直列に処理する。
        /// </summary>
        private async Task<bool> PreviewElfMn1Async(ElfMn1View view)
        {
            if (_isShellConnectionChanging || _isShutdownInProgress != 0) return false;
            var token = _shellLifetimeCancellation.Token;
            await _shellSettingsApplySemaphore.WaitAsync(token);
            try
            {
                return await _shellProcessManager.PreviewElfMn1Async(view, token);
            }
            finally
            {
                _shellSettingsApplySemaphore.Release();
            }
        }

        /// <summary>
        /// 設定画面が閉じられた時のイベントハンドラ
        /// </summary>
        private void SettingWindow_Closed(object? sender, EventArgs e)
        {
            // ボタンの状態を最新の設定に更新
            InitializeButtonStates();

            // SettingWindowの参照をクリア
            _settingWindow = null;
        }

        /// <summary>
        /// 保存済みの現在のキャラクター設定を取得（AppSettingsから直接読み取り）
        /// </summary>
        private OtomeKairoAvatarSpeechDefinition? GetStoredAvatarSetting()
        {
            return _appSettings.GetCurrentAvatar();
        }

        /// <summary>
        /// 選択中アバターの STT 運用状態をマイクボタンへ反映します。
        /// </summary>
        private void UpdateMicrophoneButtonState(bool isEnabled)
        {
            MicButtonImage.Source = new Uri(
                isEnabled
                    ? "pack://application:,,,/Resource/icon/MicON.svg"
                    : "pack://application:,,,/Resource/icon/MicOFF.svg",
                UriKind.Absolute);
            MicButton.ToolTip = isEnabled
                ? "マイク（音声認識）をOFF"
                : "マイク（音声認識）をON";
            MicButton.Opacity = isEnabled ? 1.0 : 0.6;
        }

        /// <summary>
        /// 選択中アバターの STT 運用トグルを切り替えます。
        /// </summary>
        private async void MicButton_Click(object sender, RoutedEventArgs e)
        {
            if (_communicationService == null)
            {
                return;
            }

            var currentAvatar = GetStoredAvatarSetting();
            if (currentAvatar == null)
            {
                return;
            }

            var previousEnabled = currentAvatar.Stt.Enabled;
            MicButton.IsEnabled = false;
            try
            {
                await _communicationService.SetSttEnabledAsync(!previousEnabled);
                UpdateMicrophoneButtonState(currentAvatar.Stt.Enabled);
            }
            catch (Exception ex)
            {
                currentAvatar.Stt.Enabled = previousEnabled;
                UpdateMicrophoneButtonState(previousEnabled);
                UIHelper.ShowError("マイク設定エラー", ex.Message);
            }
            finally
            {
                MicButton.IsEnabled = true;
            }
        }

        /// <summary>
        /// デスクトップウォッチボタンクリック時のイベントハンドラ
        /// </summary>
        private async void PauseScreenshotButton_Click(object sender, RoutedEventArgs e)
        {
            if (_communicationService == null)
            {
                return;
            }

            await _communicationService.SetDesktopWatchEnabledAsync(!_isDesktopWatchEnabled);
            _isDesktopWatchEnabled = _appSettings.ConsoleClient.DesktopCapture.Enabled;
            UpdateDesktopWatchButtonState();
        }

        /// <summary>
        /// 選択中アバターの TTS 運用状態を Speaker ボタンへ反映します。
        /// </summary>
        private void UpdateTtsButtonState(bool isEnabled)
        {
            if (MuteButtonImage != null)
            {
                MuteButtonImage.Source = new Uri(
                    isEnabled
                        ? "pack://application:,,,/Resource/icon/SpeakerON.svg"
                        : "pack://application:,,,/Resource/icon/SpeakerOFF.svg",
                    UriKind.Absolute);
            }

            if (MuteButton != null)
            {
                MuteButton.ToolTip = isEnabled
                    ? "音声合成をOFF"
                    : "音声合成をON";
                MuteButton.Opacity = isEnabled ? 1.0 : 0.6;
            }
        }

        /// <summary>
        /// 選択中アバターの TTS 運用トグルを切り替えます。
        /// </summary>
        private async void TTSButton_Click(object sender, RoutedEventArgs e)
        {
            if (_communicationService == null)
            {
                return;
            }

            var currentAvatar = GetStoredAvatarSetting();
            if (currentAvatar == null)
            {
                return;
            }

            var previousEnabled = currentAvatar.Tts.Enabled;
            MuteButton.IsEnabled = false;
            try
            {
                await _communicationService.SetTtsEnabledAsync(!previousEnabled);
                UpdateTtsButtonState(currentAvatar.Tts.Enabled);
            }
            catch (Exception ex)
            {
                currentAvatar.Tts.Enabled = previousEnabled;
                UpdateTtsButtonState(previousEnabled);
                UIHelper.ShowError("音声合成設定エラー", ex.Message);
            }
            finally
            {
                MuteButton.IsEnabled = true;
            }
        }


        /// <summary>
        /// CocoroConsole APIから受信したユーザーメッセージの表示名を取得する。
        /// </summary>
        private bool TryGetConversationDisplayName(out string displayName)
        {
            if (ChatControlInstance.TryGetSelectedConversationDisplayName(out displayName))
            {
                return true;
            }

            displayName = _appSettings.Persons.FirstOrDefault()?.DisplayName?.Trim() ?? string.Empty;
            if (!string.IsNullOrWhiteSpace(displayName))
            {
                return true;
            }

            ChatControlInstance.AddSystemErrorMessage(
                "対話人物が取得できていません。OtomeKairo との接続状態を確認してください。");
            return false;
        }

        /// <summary>
        /// ウィンドウのクローズイベントをキャンセルし、代わりに最小化する
        /// </summary>
        protected override void OnClosing(System.ComponentModel.CancelEventArgs e)
        {
            // --- 「ユーザーの閉じる」と「アプリ終了」を区別する ---
            // WPF の Shutdown 中（Dispatcher 側で Shutdown が開始済み）や、明示的な終了要求中は Close を通す。
            // それ以外（ALT+F4 / タイトルバーX）はトレイ常駐として Hide にする。
            var dispatcher = System.Windows.Application.Current?.Dispatcher;
            var isAppShuttingDown =
                Interlocked.CompareExchange(ref _isShutdownInProgress, 0, 0) == 1 ||
                (dispatcher?.HasShutdownStarted ?? false) ||
                (dispatcher?.HasShutdownFinished ?? false);

            if (!isAppShuttingDown)
            {
                // --- 終了ではなく最小化して非表示にする ---
                e.Cancel = true;
                WindowState = WindowState.Minimized;
                Hide();
                return;
            }

            base.OnClosing(e);
        }

        /// <summary>
        /// 正常なシャットダウン処理を実行
        /// </summary>
        public async Task PerformGracefulShutdownAsync()
        {
            try
            {
                // --- 二重実行防止 ---
                // Shell 側からの shutdown とトレイメニュー「終了」が競合しても 1 回だけ実行する。
                if (Interlocked.Exchange(ref _isShutdownInProgress, 1) == 1)
                {
                    Debug.WriteLine("[CocoroConsole] シャットダウンは既に進行中です。");
                    return;
                }

                _shellLifetimeCancellation.Cancel();
                UpdateShellButtonState();

                // ウィンドウを最前面に表示
                this.Show();
                if (WindowState == WindowState.Minimized)
                {
                    WindowState = WindowState.Normal;
                }
                this.Topmost = true;
                this.Activate();

                // --- 補助ウィンドウは先に閉じる（Shutdown をキャンセルさせないため） ---
                // LogViewer/Setting が残っている状態で MainWindow の Closing をキャンセルすると、
                // 「メインだけ消えて他が固まる」状態になりやすい。
                try
                {
                    CloseConnectionScopedWindows();
                }
                catch (Exception ex)
                {
                    Debug.WriteLine($"[CocoroConsole] 補助ウィンドウのクローズ中にエラー: {ex.Message}");
                }

                // シャットダウンオーバーレイを表示
                ShutdownOverlay.Visibility = Visibility.Visible;

                // 接続先変更・切り替え操作の完了後に、Shell 停止 → 端末設定保存 → 通信切断 → ローカル OtomeKairo 停止を順に行う。
                await _connectionSwitchSemaphore.WaitAsync();
                try
                {
                    await StopCocoroShellForConnectionSwitchAsync();

                    // 保存の接続確認を含めて期限を設け、UIスレッドを待機で止めない。
                    // OtomeKairo が稼働している間に端末設定を保存する。
                    var service = _communicationService;
                    if (service != null)
                    {
                        try
                        {
                            using var saveTimeout = new CancellationTokenSource(TimeSpan.FromSeconds(3));
                            await service.SaveConsoleClientSettingsAsync(saveTimeout.Token);
                        }
                        catch (Exception ex)
                        {
                            Debug.WriteLine($"終了時の端末設定保存に失敗しました: {ex.Message}");
                        }

                        _communicationService = null;
                        DetachCommunicationServiceHandlers(service);
                        await service.StopServerAsync();
                        service.Dispose();
                    }

                    // ローカル起動した OtomeKairo をグレースフル終了する。
                    if (_otomeKairoProcessManager != null && _otomeKairoProcessManager.IsRunning)
                    {
                        try
                        {
                            await _otomeKairoProcessManager.StopAsync();
                        }
                        catch (Exception ex)
                        {
                            Debug.WriteLine($"OtomeKairoの終了中にエラーが発生しました: {ex.Message}");
                        }
                    }
                }
                finally
                {
                    _connectionSwitchSemaphore.Release();
                }

                // オーバーレイを非表示
                ShutdownOverlay.Visibility = Visibility.Collapsed;

                // アプリケーションを終了
                Application.Current.Shutdown();
            }
            catch (Exception ex)
            {
                Debug.WriteLine($"シャットダウン処理中にエラーが発生しました: {ex.Message}");

                // エラーが発生してもオーバーレイを非表示
                ShutdownOverlay.Visibility = Visibility.Collapsed;

                Application.Current.Shutdown();
            }
        }
    }
}
