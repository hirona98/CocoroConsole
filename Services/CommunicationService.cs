using CocoroConsole.Communication;
using CocoroConsole.Models.OtomeKairoApi;
using CocoroAI.Services;
using CocoroConsole.Utilities;
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using System.Threading.Channels;
using System.Threading.Tasks;
using System.Windows.Media.Imaging;

namespace CocoroConsole.Services
{
    /// <summary>
    /// CocoroAI（CocoroConsole / OtomeKairo / CocoroShell）間の通信を集約するサービス。
    /// 
    /// 主な責務:
    /// - CocoroConsole API サーバーの起動/停止（外部からの chat/control/status 更新を受ける）
    /// - CocoroShell への送信（発話/表示の連携）
    /// - OtomeKairo の状態ポーリングと、状態変化イベントの転送
    /// - otomekairo HTTP API（Bearer 認証）を用いた現在設定取得と会話入力送信
    /// - ログ/イベントのストリーミング接続の管理
    /// </summary>
    public class CommunicationService : ICommunicationService
    {
        private const string RequiredOtomeKairoApiVersion =
            OtomeKairoConnectionBootstrapper.RequiredApiVersion;
        // CocoroConsole 側の HTTP API サーバー（外部クライアントからの受信）
        private CocoroConsoleApiServer _apiServer;
        private int _apiServerPort;

        // CocoroShell（Unity 側）へ送るクライアント
        private CocoroShellClient _shellClient;

        // CocoroShellが起動していない場合のWAV再生サービス
        private readonly DirectAudioPlaybackService _directAudioPlaybackService;

        private readonly IAppSettings _appSettings;

        // otomekairo の状態を定期取得して UI に通知する
        private StatusPollingService _statusPollingService;

        // otomekairo HTTP API（Bearer トークン必須）。トークン未設定時は null。
        private OtomeKairoApiClient? _otomeKairoApiClient;

        // otomekairo のログ/イベントを購読するストリームクライアント（必要時に開始/停止）
        private LogStreamClient? _logStreamClient;
        private EventsStreamClient? _eventsStreamClient;
        private ConsoleMicrophoneStreamClient? _consoleMicrophoneStreamClient;


        // 受信した音声チャンクを受信順のまま配送・再生するための FIFO キュー
        private readonly Channel<OtomeKairoAssistantAudioReceivedEventArgs> _assistantAudioChannel =
            Channel.CreateUnbounded<OtomeKairoAssistantAudioReceivedEventArgs>(
                new UnboundedChannelOptions { SingleReader = true, SingleWriter = false });
        private readonly CancellationTokenSource _assistantAudioLoopCts = new CancellationTokenSource();
        private readonly SemaphoreSlim _forwardShellMessageSemaphore = new SemaphoreSlim(1, 1);

        // 対話入力送信順序を保証するためのセマフォ（同時送信を直列化）
        // NOTE:
        // - 現在の OtomeKairo API は 1 リクエスト 1 応答のため、二重送信だけを防げばよい。
        // - 入力経路（UI/音声など）を跨いでも「1回の送信=1応答」に揃える。
        private readonly SemaphoreSlim _conversationInputSendSemaphore = new SemaphoreSlim(1, 1);

        // OtomeKairo の bootstrap と認証確認を直列化するためのセマフォ
        private readonly SemaphoreSlim _otomeKairoBootstrapSemaphore = new SemaphoreSlim(1, 1);
        private readonly SemaphoreSlim _apiServerLifecycleSemaphore = new SemaphoreSlim(1, 1);
        private bool _remoteSettingsApplied;
        private bool _apiServerStartRequested;

        // 対話入力送信中フラグ（0/1）
        // UI 側の送信ボタン無効化・二重送信抑止に使う。
        private int _conversationInputBusy = 0;

        // 人物一覧の再取得多重実行を抑止するフラグ（0/1）
        private int _personsRefreshInProgress = 0;

        // 設定キャッシュ（SettingsSaved で更新し、差分に応じてランタイム反映）
        private string _observedServerUrl = string.Empty;
        private string _observedBearerToken = string.Empty;
        private int _observedShellPort;

        // memory_id キャッシュ（発話を UI へ戻す際に付与）
        private string _cachedMemoryId = "memory";

        // OtomeKairo が Normal になった後、現在設定と event stream を初期化済みかを表す。
        private bool _initialSettingsFetched = false;

        private bool ShouldForwardToShell()
        {
            var presentation = _appSettings.GetCurrentAvatarPresentation();
            return _appSettings.ConsoleClient.Process.CocoroShellEnabled &&
                presentation != null && !string.IsNullOrWhiteSpace(presentation.Model);
        }

        private static bool IsCocoroShellProcessRunning()
        {
            var processes = Process.GetProcessesByName("CocoroShell");
            try
            {
                return processes.Length > 0;
            }
            finally
            {
                foreach (var process in processes)
                {
                    process.Dispose();
                }
            }
        }

        public event EventHandler<UiMessageRequest>? UiMessageReceived;
        public event EventHandler<ConversationOutputEventArgs>? ConversationOutputReceived;
        public event EventHandler<bool>? ConversationInputBusyChanged;
        public event EventHandler<ControlRequest>? ControlCommandReceived;
        public event EventHandler<string>? ErrorOccurred;
        public event EventHandler<StatusUpdateEventArgs>? StatusUpdateRequested;
        public event EventHandler<OtomeKairoStatus>? StatusChanged;
        public event EventHandler<string?>? SettingsLoadErrorChanged;
        public event EventHandler<IReadOnlyList<LogMessage>>? LogMessagesReceived;
        public event EventHandler<bool>? LogStreamConnectionChanged;
        public event EventHandler<string>? LogStreamError;
        public event EventHandler<VoiceConversationInputEventArgs>? VoiceConversationInputReceived;
        public event EventHandler<OtomeKairoAudioRuntimeState>? AudioRuntimeStateChanged;
        public event EventHandler<bool>? EventsStreamConnectionChanged;

        public bool IsServerRunning => _apiServer.IsRunning;

        /// <summary>
        /// 現在のOtomeKairoステータス
        /// </summary>
        public OtomeKairoStatus CurrentStatus => _statusPollingService.CurrentStatus;

        /// <summary>
        /// 対話入力送信中かどうか
        /// </summary>
        public bool IsConversationInputBusy => Volatile.Read(ref _conversationInputBusy) == 1;
        public string? SettingsLoadError { get; private set; }

        /// <summary>
        /// コンストラクタ
        /// </summary>
        /// <param name="appSettings">アプリケーション設定</param>
        public CommunicationService(IAppSettings appSettings)
        {
            _appSettings = appSettings;

            // --- ClientId は OtomeKairo の event stream の hello で必須になるため、起動時に確実に用意する ---
            EnsureClientIdInitialized();

            // APIサーバーの初期化
            _apiServer = CreateApiServer(_appSettings.CocoroConsolePort);
            _apiServerPort = _appSettings.CocoroConsolePort;

            // CocoroShellクライアントの初期化
            _shellClient = new CocoroShellClient(_appSettings.CocoroShellPort, () => _appSettings.ShellSessionToken);
            _directAudioPlaybackService = new DirectAudioPlaybackService();

            // OtomeKairo APIクライアントを初期化する
            var bearerToken = _appSettings.OtomeKairoBearerToken;
            var baseUrl = _appSettings.GetOtomeKairoBaseUrl();
            _otomeKairoApiClient = new OtomeKairoApiClient(baseUrl, bearerToken);

            CaptureObservedConnection();

            // ステータスポーリングサービスの初期化
            _statusPollingService = new StatusPollingService(_appSettings.GetOtomeKairoBaseUrl());
            _statusPollingService.StatusChanged += OnStatusPollingServiceStatusChanged;

            // AppSettingsの変更イベントを購読
            AppSettings.SettingsSaved += OnSettingsSaved;

            // すべての購読完了後に起動確認と自動認証を開始する。
            _statusPollingService.Start();
            _ = ProcessAssistantAudioLoopAsync(_assistantAudioLoopCts.Token);
        }

        /// <summary>
        /// ClientId が未設定の場合に生成して永続化する。
        /// 
        /// - /api/events/stream の hello で client_id を送るために必要
        /// - vision source id を安定化するためにも使う
        /// </summary>
        private void EnsureClientIdInitialized()
        {
            if (!string.IsNullOrWhiteSpace(_appSettings.ClientId))
            {
                return;
            }

            _appSettings.ClientId = $"console-{Guid.NewGuid()}";
            _appSettings.SaveAppSettings();
        }

        private async Task EnsureOtomeKairoReadyAsync(CancellationToken cancellationToken = default)
        {
            if (_otomeKairoApiClient == null)
            {
                return;
            }

            await _otomeKairoBootstrapSemaphore.WaitAsync(cancellationToken).ConfigureAwait(false);
            try
            {
                var serverIdentity = await _otomeKairoApiClient
                    .GetServerIdentityAsync(cancellationToken)
                    .ConfigureAwait(false);
                if (!string.Equals(
                        serverIdentity.ApiVersion,
                        RequiredOtomeKairoApiVersion,
                        StringComparison.Ordinal))
                {
                    throw new InvalidOperationException(
                        $"OtomeKairo API {RequiredOtomeKairoApiVersion} が必要です。接続先は {serverIdentity.ApiVersion} です。");
                }

                // 保存済みトークンが有効なら、そのまま通常APIへ接続する。
                var bearerToken = (_appSettings.OtomeKairoBearerToken ?? string.Empty).Trim();
                if (!string.IsNullOrWhiteSpace(bearerToken))
                {
                    try
                    {
                        var status = await _otomeKairoApiClient.GetOtomeKairoStatusAsync(cancellationToken).ConfigureAwait(false);
                        _appSettings.IsLocalAudioSupported = status.GetLocalAudioSupported();
                        return;
                    }
                    catch (OtomeKairoApiException ex) when (
                        ex.ErrorCode == "invalid_token" ||
                        ex.ErrorCode == "bootstrap_required")
                    {
                        // 未設定または不正な保存値は、未認証bootstrapから取得し直す。
                    }
                }

                var acquired = await _otomeKairoApiClient
                    .AcquireConsoleAccessTokenAsync(cancellationToken)
                    .ConfigureAwait(false);
                StoreOtomeKairoBearerToken(acquired.ConsoleAccessToken);
                var verifiedStatus = await _otomeKairoApiClient.GetOtomeKairoStatusAsync(cancellationToken).ConfigureAwait(false);
                _appSettings.IsLocalAudioSupported = verifiedStatus.GetLocalAudioSupported();
            }
            finally
            {
                _otomeKairoBootstrapSemaphore.Release();
            }
        }

        private void StoreOtomeKairoBearerToken(string bearerToken)
        {
            _appSettings.OtomeKairoBearerToken = bearerToken;
            _appSettings.SaveAppSettings();
            // --- 保存イベントでAPIクライアントが再生成された場合も新トークンを反映する ---
            _otomeKairoApiClient?.SetBearerToken(bearerToken);
        }

        private void SetConversationInputBusy(bool isBusy)
        {
            // --- 状態の更新は 0/1 で統一し、変化があるときだけイベントを発火する ---
            int next = isBusy ? 1 : 0;
            int prev = Interlocked.Exchange(ref _conversationInputBusy, next);
            if (prev == next)
            {
                return;
            }

            // --- イベントは呼び出しスレッドで発火（UI側で Dispatcher に載せ替える） ---
            try
            {
                ConversationInputBusyChanged?.Invoke(this, isBusy);
            }
            catch (Exception ex)
            {
                // NOTE: UI 側の例外で通信層が停止しないようにする
                Debug.WriteLine($"[CommunicationService] ConversationInputBusyChanged handler error: {ex.Message}");
            }
        }


        /// <summary>
        /// APIサーバーを開始
        /// </summary>
        public async Task StartServerAsync()
        {
            _apiServerStartRequested = true;
            if (!_remoteSettingsApplied)
            {
                return;
            }

            await EnsureLocalApiServerReadyAsync().ConfigureAwait(false);
        }

        /// <summary>
        /// CocoroShell を起動する前に、最新設定のポートでローカルAPIを待受状態にする。
        /// </summary>
        public async Task PrepareShellRuntimeAsync(CancellationToken cancellationToken = default)
        {
            if (!_remoteSettingsApplied)
            {
                throw new InvalidOperationException("OtomeKairoの端末設定を取得していません。");
            }

            // Unity Editorも同じ認証境界を使えるよう、API待受前に一時トークンを用意する。
            CocoroShellProcessManager.PrepareSessionToken(_appSettings, false);
            await EnsureLocalApiServerReadyAsync(cancellationToken).ConfigureAwait(false);
        }

        private async Task EnsureLocalApiServerReadyAsync(CancellationToken cancellationToken = default)
        {
            await _apiServerLifecycleSemaphore.WaitAsync(cancellationToken).ConfigureAwait(false);
            try
            {
                if (_apiServerPort != _appSettings.CocoroConsolePort)
                {
                    if (_apiServer.IsRunning)
                    {
                        await _apiServer.StopAsync().ConfigureAwait(false);
                    }
                    _apiServer.Dispose();
                    _apiServer = CreateApiServer(_appSettings.CocoroConsolePort);
                    _apiServerPort = _appSettings.CocoroConsolePort;
                }

                if (!_apiServer.IsRunning)
                {
                    await _apiServer.StartAsync().ConfigureAwait(false);
                }
            }
            catch (Exception ex)
            {
                Debug.WriteLine($"CommunicationService: サーバー起動エラー: {ex.Message}");
                ErrorOccurred?.Invoke(this, $"サーバー起動に失敗しました: {ex.Message}");
                throw;
            }
            finally
            {
                _apiServerLifecycleSemaphore.Release();
            }
        }

        /// <summary>
        /// APIサーバーおよび OtomeKairo との各種ストリーム接続を停止
        /// </summary>
        public async Task StopServerAsync()
        {
            _apiServerStartRequested = false;

            try
            {
                _statusPollingService.StatusChanged -= OnStatusPollingServiceStatusChanged;
                _statusPollingService.Dispose();
            }
            catch (Exception ex)
            {
                Debug.WriteLine($"CommunicationService: ステータスポーリング停止エラー: {ex.Message}");
            }

            await StopClientSafeAsync("ConsoleMicrophoneStream", () => _consoleMicrophoneStreamClient?.StopAsync()).ConfigureAwait(false);
            await StopClientSafeAsync("EventsStream", () => _eventsStreamClient?.StopAsync()).ConfigureAwait(false);
            await StopClientSafeAsync("LogStream", () => _logStreamClient?.StopAsync()).ConfigureAwait(false);

            try
            {
                // CocoroConsole APIサーバーを停止
                await _apiServer.StopAsync().ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                Debug.WriteLine($"CommunicationService: サーバー停止エラー: {ex.Message}");
            }
        }

        private static async Task StopClientSafeAsync(string name, Func<Task?> stopAction)
        {
            try
            {
                var task = stopAction();
                if (task != null)
                {
                    await task.WaitAsync(TimeSpan.FromSeconds(3)).ConfigureAwait(false);
                }
            }
            catch (Exception ex)
            {
                Debug.WriteLine($"CommunicationService: {name} 停止エラー: {ex.Message}");
            }
        }

        /// <summary>
        /// 現在の設定を取得
        /// </summary>
        /// <summary>
        /// AppSettings保存イベントハンドラー
        /// </summary>
        private void OnSettingsSaved(object? sender, EventArgs e)
        {
            ApplyRuntimeSettingsChanges();
        }

        private void CaptureObservedConnection()
        {
            _observedServerUrl = _appSettings.ServerUrl ?? string.Empty;
            _observedBearerToken = _appSettings.OtomeKairoBearerToken ?? string.Empty;
            _observedShellPort = _appSettings.CocoroShellPort;
        }

        private CocoroConsoleApiServer CreateApiServer(int port)
        {
            var server = new CocoroConsoleApiServer(
                port,
                _appSettings,
                SaveConsoleClientSettingsAsync);
            server.UiMessageReceived += (sender, request) => UiMessageReceived?.Invoke(this, request);
            server.ControlCommandReceived += (sender, request) => ControlCommandReceived?.Invoke(this, request);
            server.StatusUpdateReceived += (sender, request) =>
            {
                // ステータス更新イベントを発火
                StatusUpdateRequested?.Invoke(this, new StatusUpdateEventArgs(true, request.message));
            };
            return server;
        }

        private void ApplyRuntimeSettingsChanges()
        {
            var serverUrl = _appSettings.ServerUrl ?? string.Empty;
            var bearerToken = _appSettings.OtomeKairoBearerToken ?? string.Empty;
            var shellPort = _appSettings.CocoroShellPort;
            var shellPortChanged = _observedShellPort != shellPort;
            var endpointChanged = !string.Equals(
                _observedServerUrl,
                serverUrl,
                StringComparison.OrdinalIgnoreCase);
            var bearerTokenChanged = !string.Equals(
                _observedBearerToken,
                bearerToken,
                StringComparison.Ordinal);

            if (shellPortChanged)
            {
                _shellClient?.Dispose();
                _shellClient = new CocoroShellClient(shellPort, () => _appSettings.ShellSessionToken);
            }

            if (endpointChanged)
            {
                _remoteSettingsApplied = false;
                ResetStatusPollingService();
            }

            if (endpointChanged || bearerTokenChanged)
            {
                _ = StopConsoleMicrophoneStreamAsync();
                UpdateOtomeKairoApiClient();
                _initialSettingsFetched = false;

                _ = StopEventsStreamAsync();
                _ = StopLogStreamAsync();
            }

            CaptureObservedConnection();
        }

        private void ResetStatusPollingService()
        {
            _statusPollingService.StatusChanged -= OnStatusPollingServiceStatusChanged;
            _statusPollingService.Dispose();

            _statusPollingService = new StatusPollingService(_appSettings.GetOtomeKairoBaseUrl());
            _statusPollingService.StatusChanged += OnStatusPollingServiceStatusChanged;
            _statusPollingService.Start();
        }

        private void UpdateOtomeKairoApiClient()
        {
            _otomeKairoApiClient?.Dispose();
            _otomeKairoApiClient = null;

            var bearerToken = _appSettings.OtomeKairoBearerToken ?? string.Empty;
            var baseUrl = _appSettings.GetOtomeKairoBaseUrl();
            _otomeKairoApiClient = new OtomeKairoApiClient(baseUrl, bearerToken);
        }


        /// <summary>
        /// StatusPollingServiceのステータス変更ハンドラ
        /// </summary>
        private void OnStatusPollingServiceStatusChanged(object? sender, OtomeKairoStatus status)
        {
            // 外部イベントに転送
            StatusChanged?.Invoke(this, status);

            // Normal 復帰時は、初回または event stream 未接続なら source 登録まで再初期化する。
            if (status == OtomeKairoStatus.Normal && (!_initialSettingsFetched || !IsEventsStreamConnected()))
            {
                _initialSettingsFetched = true;
                _ = FetchAndApplyCurrentSettingsFromOtomeKairoAsync();
            }

            if (status == OtomeKairoStatus.WaitingForStartup)
            {
                // 起動待ちに戻った場合は旧イベントストリームを止め、Normal 復帰時に再登録する。
                _initialSettingsFetched = false;
                _ = StopEventsStreamAsync();
                _ = StopConsoleMicrophoneStreamAsync();
            }
        }

        private bool IsEventsStreamConnected()
        {
            return _eventsStreamClient?.IsConnected == true;
        }

        /// <summary>
        /// otomekairo から現在設定を取得してイベントに反映する。
        /// </summary>
        private async Task FetchAndApplyCurrentSettingsFromOtomeKairoAsync()
        {
            if (_otomeKairoApiClient == null)
            {
                FailConnectionInitialization("OtomeKairo APIクライアントが初期化されていません。");
                return;
            }

            try
            {
                Debug.WriteLine("[CommunicationService] OtomeKairo への接続初期化を開始します");
                await EnsureOtomeKairoReadyAsync().ConfigureAwait(false);
                Debug.WriteLine("[CommunicationService] OtomeKairo への接続初期化を完了しました");

                var config = await _otomeKairoApiClient
                    .GetOtomeKairoConfigAsync()
                    .ConfigureAwait(false);
                var persons = await _otomeKairoApiClient
                    .GetPersonsAsync()
                    .ConfigureAwait(false);
                var consoleClient = await _otomeKairoApiClient
                    .ConnectConsoleClientAsync(_appSettings.ClientId)
                    .ConfigureAwait(false);
                var avatarSpeech = await _otomeKairoApiClient
                    .GetAvatarSpeechEditorStateAsync()
                    .ConfigureAwait(false);
                _appSettings.ApplyRemoteSettings(
                    consoleClient.Settings,
                    config.SettingsSnapshot,
                    persons.Persons,
                    avatarSpeech);
                _remoteSettingsApplied = true;
                // 現行の端末設定を保存してから、Shellの起動状態を復元する。
                await SaveConsoleClientSettingsAsync().ConfigureAwait(false);
                if (_apiServerStartRequested)
                {
                    await PrepareShellRuntimeAsync().ConfigureAwait(false);
                }
                _appSettings.SaveAppSettings();
                await StartEventsStreamAsync().ConfigureAwait(false);
                await StartConsoleMicrophoneStreamAsync().ConfigureAwait(false);
                await SyncDesktopWatchCapabilityStateAsync().ConfigureAwait(false);
                SetSettingsLoadError(null);
            }
            catch (Exception ex)
            {
                FailConnectionInitialization(ex.Message);
            }
        }

        private void FailConnectionInitialization(string message)
        {
            _initialSettingsFetched = false;
            _remoteSettingsApplied = false;
            var displayMessage = $"接続初期化に失敗しました。{message}";
            Debug.WriteLine($"[CommunicationService] {displayMessage}");
            SetSettingsLoadError(displayMessage);
            _statusPollingService.SetWaitingForStartup();
        }

        private void SetSettingsLoadError(string? message)
        {
            if (string.Equals(SettingsLoadError, message, StringComparison.Ordinal))
            {
                return;
            }

            SettingsLoadError = message;
            try
            {
                SettingsLoadErrorChanged?.Invoke(this, message);
            }
            catch (Exception ex)
            {
                Debug.WriteLine($"[CommunicationService] SettingsLoadErrorChanged handler error: {ex.Message}");
            }
        }

        public Task RefreshOtomeKairoCurrentSettingsAsync()
        {
            return FetchAndApplyCurrentSettingsFromOtomeKairoAsync();
        }

        /// <summary>
        /// OtomeKairoに対話入力を送信する。
        /// </summary>
        /// <param name="messageId">チャットイベントと対応づける一意なID</param>
        /// <param name="message">送信メッセージ</param>
        /// <param name="personRef">送信する人物の参照ID（自由入力時は null）</param>
        /// <param name="displayName">送信時の話者名</param>
        /// <param name="imageDataUrls">画像データURLリスト（オプション）</param>
        public async Task SendConversationInputToOtomeKairoAsync(
            string messageId,
            string message,
            string? personRef,
            string displayName,
            List<string>? imageDataUrls = null)
        {
            if (_otomeKairoApiClient == null)
            {
                StatusUpdateRequested?.Invoke(this, new StatusUpdateEventArgs(false, "OtomeKairo APIクライアントを初期化できませんでした"));
                return;
            }

            await SendConversationInputViaHttpAsync(
                messageId,
                message,
                personRef,
                displayName,
                imageDataUrls);
        }

        private async Task SendConversationInputViaHttpAsync(
            string messageId,
            string message,
            string? personRef,
            string displayName,
            List<string>? imageDataUrls)
        {
            // --- 同時送信を直列化する ---
            await _conversationInputSendSemaphore.WaitAsync().ConfigureAwait(false);

            try
            {
                // --- 送信中状態をセットする ---
                SetConversationInputBusy(true);

                // --- client_id は bootstrap 済みトークンと合わせて管理する ---
                EnsureClientIdInitialized();

                // --- 空入力は送らない ---
                if (string.IsNullOrWhiteSpace(message))
                {
                    var errorMessage = "メッセージを入力してください";
                    ConversationOutputReceived?.Invoke(this, new ConversationOutputEventArgs
                    {
                        Content = string.Empty,
                        IsFinished = true,
                        IsError = true,
                        ErrorMessage = errorMessage
                    });
                    StatusUpdateRequested?.Invoke(this, new StatusUpdateEventArgs(false, errorMessage));
                    return;
                }

                // --- 送信前に bootstrap と認証状態を整える ---
                await EnsureOtomeKairoReadyAsync().ConfigureAwait(false);
                if (_otomeKairoApiClient == null || string.IsNullOrWhiteSpace(_appSettings.OtomeKairoBearerToken))
                {
                    var errorMessage = "OtomeKairo の console_access_token を取得できませんでした";
                    ConversationOutputReceived?.Invoke(this, new ConversationOutputEventArgs
                    {
                        Content = string.Empty,
                        IsFinished = true,
                        IsError = true,
                        ErrorMessage = errorMessage
                    });
                    StatusUpdateRequested?.Invoke(this, new StatusUpdateEventArgs(false, errorMessage));
                    return;
                }

                // --- 能力実行要求を配送できるよう、会話送信前に event stream を接続する ---
                await StartEventsStreamAsync().ConfigureAwait(false);

                // --- 送信中ステータスを反映する ---
                _statusPollingService.SetProcessingStatus(OtomeKairoStatus.ProcessingConversationInput);
                StatusUpdateRequested?.Invoke(this, new StatusUpdateEventArgs(true, "対話入力送信開始"));

                var normalizedImages = imageDataUrls?
                    .Where(url => !string.IsNullOrWhiteSpace(url))
                    .Select(url => url.Trim())
                    .Take(1)
                    .ToList();
                if (normalizedImages != null && normalizedImages.Count == 0)
                {
                    normalizedImages = null;
                }

                // --- 自由入力時は新規人物を登録し、正本の person_ref / direct_interaction_ref を使う ---
                var interactionContext = await ResolveConversationInteractionContextAsync(
                    personRef,
                    displayName).ConfigureAwait(false);

                // --- OtomeKairo の会話入力 API を呼ぶ ---
                var request = new OtomeKairoConversationRequest
                {
                    MessageId = messageId,
                    Text = message,
                    Images = normalizedImages,
                    InteractionContext = interactionContext,
                    ClientContext = BuildOtomeKairoClientContext()
                };
                var response = await _otomeKairoApiClient
                    .SendConversationAsync(request)
                    .ConfigureAwait(false);
                ValidateConversationResponseRouting(response, interactionContext);

                // 発話バブルは event stream を唯一の表示経路とする。
                if (string.Equals(response.ResultKind, "speech", StringComparison.Ordinal))
                {
                    _statusPollingService.SetNormalStatus();
                    StatusUpdateRequested?.Invoke(this, new StatusUpdateEventArgs(true, "対話入力完了"));
                    return;
                }

                if (string.Equals(response.ResultKind, "noop", StringComparison.Ordinal))
                {
                    _statusPollingService.SetNormalStatus();
                    StatusUpdateRequested?.Invoke(this, new StatusUpdateEventArgs(true, "今回は発話しませんでした"));
                    return;
                }

                if (string.Equals(response.ResultKind, "capability_request", StringComparison.Ordinal))
                {
                    _statusPollingService.SetNormalStatus();
                    var capabilityId = response.CapabilityRequest?.CapabilityId ?? "能力";
                    StatusUpdateRequested?.Invoke(this, new StatusUpdateEventArgs(true, $"{capabilityId} の実行要求を受信しました"));
                    return;
                }

                var internalFailureMessage = "OtomeKairo 内部処理に失敗しました";
                ConversationOutputReceived?.Invoke(this, new ConversationOutputEventArgs
                {
                    Content = string.Empty,
                    IsFinished = true,
                    IsError = true,
                    ErrorMessage = internalFailureMessage
                });
                _statusPollingService.SetNormalStatus();
                StatusUpdateRequested?.Invoke(this, new StatusUpdateEventArgs(false, internalFailureMessage));
            }
            catch (OtomeKairoApiException ex)
            {
                var errorMessage = ex.ErrorCode switch
                {
                    "invalid_token" => "OtomeKairo の認証に失敗しました。接続設定を確認してください。",
                    "bootstrap_required" => "OtomeKairo の初回登録がまだ完了していません。",
                    "invalid_images" => "添付画像は Data URI 1枚まで送信できます。",
                    "invalid_person_display_name" => "対話人物の名前が不正です。入力内容を確認してください。",
                    _ => ex.Message,
                };
                Debug.WriteLine($"OtomeKairo APIエラー: {errorMessage}");
                ConversationOutputReceived?.Invoke(this, new ConversationOutputEventArgs
                {
                    Content = string.Empty,
                    IsFinished = true,
                    IsError = true,
                    ErrorMessage = errorMessage
                });
                _statusPollingService.SetNormalStatus();
                StatusUpdateRequested?.Invoke(this, new StatusUpdateEventArgs(false, $"対話入力送信エラー: {errorMessage}"));
            }
            catch (TimeoutException ex)
            {
                Debug.WriteLine($"対話入力送信タイムアウト: {ex.Message}");
                ConversationOutputReceived?.Invoke(this, new ConversationOutputEventArgs
                {
                    Content = string.Empty,
                    IsFinished = true,
                    IsError = true,
                    ErrorMessage = $"対話入力送信タイムアウト: {ex.Message}"
                });
                _statusPollingService.SetNormalStatus();
                StatusUpdateRequested?.Invoke(this, new StatusUpdateEventArgs(false, $"対話入力送信タイムアウト: {ex.Message}"));
            }
            catch (HttpRequestException ex)
            {
                Debug.WriteLine($"対話入力送信HTTPエラー: {ex.Message}");
                ConversationOutputReceived?.Invoke(this, new ConversationOutputEventArgs
                {
                    Content = string.Empty,
                    IsFinished = true,
                    IsError = true,
                    ErrorMessage = $"対話入力送信HTTPエラー: {ex.Message}"
                });
                _statusPollingService.SetNormalStatus();
                StatusUpdateRequested?.Invoke(this, new StatusUpdateEventArgs(false, $"対話入力送信HTTPエラー: {ex.Message}"));
            }
            catch (Exception ex)
            {
                Debug.WriteLine($"対話入力送信エラー: {ex.Message}");
                ConversationOutputReceived?.Invoke(this, new ConversationOutputEventArgs
                {
                    Content = string.Empty,
                    IsFinished = true,
                    IsError = true,
                    ErrorMessage = $"対話入力送信エラー: {ex.Message}"
                });
                _statusPollingService.SetNormalStatus();
                StatusUpdateRequested?.Invoke(this, new StatusUpdateEventArgs(false, $"対話入力送信エラー: {ex.Message}"));
            }
            finally
            {
                // --- 送信状態を解除して次の送信を許可する ---
                try
                {
                    SetConversationInputBusy(false);
                }
                finally
                {
                    _conversationInputSendSemaphore.Release();
                }
            }
        }

        private async Task<OtomeKairoInteractionContext> ResolveConversationInteractionContextAsync(
            string? personRef,
            string displayName)
        {
            if (string.IsNullOrWhiteSpace(displayName))
            {
                throw new ArgumentException("対話人物の名前を入力してください。", nameof(displayName));
            }

            if (string.IsNullOrWhiteSpace(personRef))
            {
                if (_otomeKairoApiClient == null)
                {
                    throw new InvalidOperationException("OtomeKairo APIクライアントを初期化できませんでした。");
                }

                var createdPerson = await _otomeKairoApiClient
                    .CreatePersonAsync(displayName.Trim())
                    .ConfigureAwait(false);
                var personsResponse = await _otomeKairoApiClient
                    .GetPersonsAsync()
                    .ConfigureAwait(false);
                _appSettings.UpdatePersons(personsResponse.Persons, createdPerson.PersonRef);
                return BuildConversationInteractionContext(
                    createdPerson.PersonRef,
                    createdPerson.DisplayName,
                    createdPerson.DirectInteractionRef);
            }

            var normalizedPersonRef = personRef.Trim();
            var existingPerson = _appSettings.Persons.FirstOrDefault(person =>
                string.Equals(person.PersonRef, normalizedPersonRef, StringComparison.Ordinal));
            return BuildConversationInteractionContext(
                normalizedPersonRef,
                existingPerson?.DisplayName ?? displayName.Trim(),
                existingPerson?.DirectInteractionRef);
        }

        private static OtomeKairoInteractionContext BuildConversationInteractionContext(
            string personRef,
            string displayName,
            string? directInteractionRef = null)
        {
            var normalizedPersonRef = personRef.Trim();
            if (!normalizedPersonRef.StartsWith("person:", StringComparison.Ordinal) ||
                normalizedPersonRef.Length <= "person:".Length)
            {
                throw new ArgumentException("対話人物の person_ref が不正です。", nameof(personRef));
            }

            if (string.IsNullOrWhiteSpace(displayName))
            {
                throw new ArgumentException("対話人物の名前を入力してください。", nameof(displayName));
            }

            var interactionRef = !string.IsNullOrWhiteSpace(directInteractionRef)
                ? directInteractionRef.Trim()
                : $"interaction:direct:{normalizedPersonRef}";
            var normalizedParticipant = new OtomeKairoInteractionParticipant
            {
                PersonRef = normalizedPersonRef,
                DisplayName = displayName.Trim(),
            };
            return new OtomeKairoInteractionContext
            {
                InteractionRef = interactionRef,
                SpeakerRef = normalizedPersonRef,
                Participants = new List<OtomeKairoInteractionParticipant> { normalizedParticipant },
            };
        }

        private bool ShouldRefreshPersonsForSpeaker(string speakerRef, string displayName)
        {
            var persons = _appSettings.Persons;
            var matched = persons.FirstOrDefault(person =>
                string.Equals(person.PersonRef, speakerRef, StringComparison.Ordinal));
            return matched == null ||
                !string.Equals(matched.DisplayName, displayName, StringComparison.Ordinal);
        }

        private async Task RefreshPersonsFromOtomeKairoAsync()
        {
            var apiClient = _otomeKairoApiClient;
            if (apiClient == null)
            {
                return;
            }

            if (Interlocked.Exchange(ref _personsRefreshInProgress, 1) != 0)
            {
                return;
            }

            try
            {
                var personsResponse = await apiClient
                    .GetPersonsAsync()
                    .ConfigureAwait(false);
                _appSettings.UpdatePersons(personsResponse.Persons);
            }
            catch (ObjectDisposedException)
            {
                // 接続終了に伴う破棄時は無視する。
            }
            catch (Exception ex)
            {
                Debug.WriteLine($"[CommunicationService] 人物一覧の再取得に失敗しました: {ex.Message}");
            }
            finally
            {
                Interlocked.Exchange(ref _personsRefreshInProgress, 0);
            }
        }

        private static void ValidateConversationResponseRouting(
            OtomeKairoConversationResponse response,
            OtomeKairoInteractionContext requestContext)
        {
            if (!string.Equals(
                    response.InteractionRef,
                    requestContext.InteractionRef,
                    StringComparison.Ordinal))
            {
                throw new InvalidOperationException("会話応答の interaction_ref がリクエストと一致しません。");
            }

            var expectedRecipients = requestContext.Participants
                .Select(participant => participant.PersonRef)
                .ToList();
            if (response.RecipientPersonRefs.Count != expectedRecipients.Count ||
                !response.RecipientPersonRefs.SequenceEqual(expectedRecipients, StringComparer.Ordinal))
            {
                throw new InvalidOperationException("会話応答の recipient_person_refs がリクエストと一致しません。");
            }
        }

        private Dictionary<string, object?> BuildOtomeKairoClientContext()
        {
            // --- 送信元と表示コンテキストだけを OtomeKairo 側へ渡す ---
            var snapshot = GetClientContextSnapshot();
            return new Dictionary<string, object?>
            {
                ["source"] = "CocoroConsole",
                ["source_kind"] = "user_message",
                ["client_id"] = _appSettings.ClientId,
                ["active_app"] = snapshot.ActiveApp,
                ["window_title"] = snapshot.WindowTitle,
                ["locale"] = snapshot.Locale,
            };
        }

        public async Task SetDesktopWatchEnabledAsync(bool enabled)
        {
            if (_otomeKairoApiClient == null)
            {
                StatusUpdateRequested?.Invoke(this, new StatusUpdateEventArgs(false, "OtomeKairo APIクライアントを初期化できませんでした"));
                return;
            }

            var previousEnabled = _appSettings.ConsoleClient.DesktopCapture.Enabled;
            try
            {
                _appSettings.ConsoleClient.DesktopCapture.Enabled = enabled;
                await EnsureOtomeKairoReadyAsync().ConfigureAwait(false);
                await StartEventsStreamAsync().ConfigureAwait(false);
                var configResponse = await _otomeKairoApiClient
                    .GetOtomeKairoConfigAsync()
                    .ConfigureAwait(false);
                var currentWakePolicy = configResponse.SettingsSnapshot.WakePolicy ?? new Dictionary<string, object?>();
                var wakePolicy = DesktopWakePolicyHelper.BuildWakePolicyRequestFromCurrent(
                    currentWakePolicy,
                    _appSettings.ClientId,
                    enabled);
                await _otomeKairoApiClient
                    .PatchCurrentConfigAsync(new OtomeKairoCurrentSettingsPatch
                    {
                        WakePolicy = wakePolicy,
                    })
                    .ConfigureAwait(false);
                await _otomeKairoApiClient
                    .PatchVisionCaptureStateAsync(
                        DesktopWakePolicyHelper.BuildDesktopVisionSourceId(_appSettings.ClientId),
                        paused: !enabled)
                    .ConfigureAwait(false);
                _appSettings.PrepareConsoleClientForSave();
                await _otomeKairoApiClient
                    .ReplaceConsoleClientEditorStateAsync(
                        _appSettings.ClientId,
                        _appSettings.ConsoleClient)
                    .ConfigureAwait(false);

                _appSettings.SaveAppSettings();
                StatusUpdateRequested?.Invoke(this, new StatusUpdateEventArgs(true, enabled ? "デスクトップウォッチを有効にしました" : "デスクトップウォッチを無効にしました"));
            }
            catch (Exception ex)
            {
                _appSettings.ConsoleClient.DesktopCapture.Enabled = previousEnabled;
                Debug.WriteLine($"[DesktopWatch] 切り替え失敗: {ex.Message}");
                StatusUpdateRequested?.Invoke(this, new StatusUpdateEventArgs(false, $"デスクトップウォッチ設定変更に失敗しました: {ex.Message}"));
            }
        }

        public async Task SaveAvatarSpeechSettingsAsync()
        {
            if (_otomeKairoApiClient == null)
            {
                throw new InvalidOperationException("OtomeKairo APIクライアントが初期化されていません。");
            }

            await EnsureOtomeKairoReadyAsync().ConfigureAwait(false);
            _appSettings.PrepareAvatarSpeechForSave();
            await _otomeKairoApiClient
                .ReplaceAvatarSpeechEditorStateAsync(_appSettings.AvatarSpeech)
                .ConfigureAwait(false);
            _appSettings.SaveAppSettings();
        }

        public async Task SetSttEnabledAsync(bool enabled)
        {
            if (_otomeKairoApiClient == null)
            {
                throw new InvalidOperationException("OtomeKairo APIクライアントが初期化されていません。");
            }

            await EnsureOtomeKairoReadyAsync().ConfigureAwait(false);
            var result = await _otomeKairoApiClient
                .ReplaceSttEnabledAsync(enabled)
                .ConfigureAwait(false);
            var currentAvatar = _appSettings.GetCurrentAvatar();
            if (currentAvatar != null)
            {
                currentAvatar.Stt.Enabled = result.Enabled;
            }
            _appSettings.SaveAppSettings();
        }

        public async Task SetTtsEnabledAsync(bool enabled)
        {
            if (_otomeKairoApiClient == null)
            {
                throw new InvalidOperationException("OtomeKairo APIクライアントが初期化されていません。");
            }

            await EnsureOtomeKairoReadyAsync().ConfigureAwait(false);
            var result = await _otomeKairoApiClient
                .ReplaceTtsEnabledAsync(enabled)
                .ConfigureAwait(false);
            var currentAvatar = _appSettings.GetCurrentAvatar();
            if (currentAvatar != null)
            {
                currentAvatar.Tts.Enabled = result.Enabled;
            }
            _appSettings.SaveAppSettings();
        }

        public async Task SetCocoroShellEnabledAsync(bool enabled, CancellationToken cancellationToken = default)
        {
            if (_otomeKairoApiClient == null)
            {
                throw new InvalidOperationException("OtomeKairo APIクライアントが初期化されていません。");
            }

            await EnsureOtomeKairoReadyAsync(cancellationToken).ConfigureAwait(false);
            var process = AppSettings.CloneDocument(_appSettings.ConsoleClient.Process);
            process.CocoroShellEnabled = enabled;
            var result = await _otomeKairoApiClient.PatchConsoleClientProcessSettingsAsync(
                _appSettings.ClientId, process, cancellationToken).ConfigureAwait(false);
            _appSettings.ConsoleClient.Process = result.Settings.Process;
        }

        public async Task SaveConsoleClientSettingsAsync(CancellationToken cancellationToken = default)
        {
            if (_otomeKairoApiClient == null)
            {
                throw new InvalidOperationException("OtomeKairo APIクライアントが初期化されていません。");
            }

            await EnsureOtomeKairoReadyAsync(cancellationToken).ConfigureAwait(false);
            _appSettings.PrepareConsoleClientForSave();
            await _otomeKairoApiClient
                .ReplaceConsoleClientEditorStateAsync(
                    _appSettings.ClientId,
                    _appSettings.ConsoleClient,
                    cancellationToken)
                .ConfigureAwait(false);
        }


        /// <summary>
        /// CocoroShellにアニメーションコマンドを送信
        /// </summary>
        /// <param name="animationName">アニメーション名</param>
        public async Task SendAnimationToShellAsync(string animationName)
        {
            try
            {
                if (!ShouldForwardToShell())
                {
                    Debug.WriteLine($"[Shell Forward] VRM表示OFFのためアニメーション転送をスキップ: {animationName}");
                    return;
                }

                var request = new AnimationRequest
                {
                    animationName = animationName
                };

                await _shellClient.SendAnimationCommandAsync(request);

                // 成功時のステータス更新
                StatusUpdateRequested?.Invoke(this, new StatusUpdateEventArgs(true, $"アニメーション '{animationName}' 実行"));
            }
            catch (Exception ex)
            {
                Debug.WriteLine($"アニメーションコマンド送信エラー: {ex.Message}");
                StatusUpdateRequested?.Invoke(this, new StatusUpdateEventArgs(false, $"アニメーション制御エラー: {ex.Message}"));
            }
        }

        /// <summary>
        /// ログビューアーウィンドウを開く
        /// </summary>
        public void OpenLogViewer()
        {
            // MainWindowのOpenLogViewerメソッドに委譲
            if (System.Windows.Application.Current.MainWindow is MainWindow mainWindow)
            {
                mainWindow.OpenLogViewer();
            }
        }

        /// <summary>
        /// ログストリーム接続を開始
        /// </summary>
        public async Task StartLogStreamAsync()
        {
            if (_logStreamClient != null)
            {
                return;
            }

            var bearerToken = _appSettings.OtomeKairoBearerToken;
            if (string.IsNullOrWhiteSpace(bearerToken))
            {
                return;
            }

            var logStreamUri = new Uri($"{_appSettings.GetOtomeKairoWebSocketBaseUrl()}/api/logs/stream");
            _logStreamClient = new LogStreamClient(logStreamUri, bearerToken);
            _logStreamClient.LogsReceived += OnLogStreamLogsReceived;
            _logStreamClient.ConnectionStateChanged += OnLogStreamConnectionStateChanged;
            _logStreamClient.ErrorOccurred += OnLogStreamErrorOccurred;

            try
            {
                await _logStreamClient.StartAsync();
            }
            catch (Exception ex)
            {
                Debug.WriteLine($"ログストリーム接続に失敗しました: {ex.Message}");
                await StopLogStreamAsync();
            }
        }

        /// <summary>
        /// ログストリーム接続を停止
        /// </summary>
        public async Task StopLogStreamAsync()
        {
            if (_logStreamClient == null)
            {
                return;
            }

            try
            {
                await _logStreamClient.StopAsync();
            }
            finally
            {
                _logStreamClient.LogsReceived -= OnLogStreamLogsReceived;
                _logStreamClient.ConnectionStateChanged -= OnLogStreamConnectionStateChanged;
                _logStreamClient.ErrorOccurred -= OnLogStreamErrorOccurred;
                _logStreamClient.Dispose();
                _logStreamClient = null;
            }
        }

        private void OnLogStreamLogsReceived(object? sender, IReadOnlyList<LogMessage> logs)
        {
            LogMessagesReceived?.Invoke(this, logs);
        }

        private void OnLogStreamConnectionStateChanged(object? sender, bool isConnected)
        {
            LogStreamConnectionChanged?.Invoke(this, isConnected);
        }

        private void OnLogStreamErrorOccurred(object? sender, string errorMessage)
        {
            LogStreamError?.Invoke(this, errorMessage);
        }

        private async Task StartEventsStreamAsync()
        {
            if (_eventsStreamClient != null)
            {
                await WaitForEventsStreamConnectionAsync(_eventsStreamClient).ConfigureAwait(false);
                return;
            }

            var bearerToken = _appSettings.OtomeKairoBearerToken;
            if (string.IsNullOrWhiteSpace(bearerToken))
            {
                return;
            }

            // event stream の hello を確実に送るため、ClientId を用意しておく
            EnsureClientIdInitialized();

            var eventsStreamUri = new Uri($"{_appSettings.GetOtomeKairoWebSocketBaseUrl()}/api/events/stream");
            _eventsStreamClient = new EventsStreamClient(
                eventsStreamUri,
                bearerToken,
                _appSettings.ClientId,
                new[] { new OtomeKairoCapabilityOffer("vision.capture", "1") },
                BuildVisionSources()
            );
            _eventsStreamClient.EventReceived += OnEventsStreamEventReceived;
            _eventsStreamClient.AssistantAudioReceived += OnAssistantAudioReceived;
            _eventsStreamClient.ConnectionStateChanged += OnEventsStreamConnectionStateChanged;
            _eventsStreamClient.ErrorOccurred += OnEventsStreamErrorOccurred;

            try
            {
                await _eventsStreamClient.StartAsync();
                await WaitForEventsStreamConnectionAsync(_eventsStreamClient).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                Debug.WriteLine($"イベントストリーム接続に失敗しました: {ex.Message}");
                await StopEventsStreamAsync();
            }
        }

        private static async Task WaitForEventsStreamConnectionAsync(EventsStreamClient client)
        {
            var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(2);
            while (!client.IsConnected && DateTime.UtcNow < deadline)
            {
                await Task.Delay(50).ConfigureAwait(false);
            }
        }

        private async Task StopEventsStreamAsync()
        {
            if (_eventsStreamClient == null)
            {
                return;
            }

            try
            {
                await _eventsStreamClient.StopAsync();
            }
            finally
            {
                _eventsStreamClient.EventReceived -= OnEventsStreamEventReceived;
                _eventsStreamClient.AssistantAudioReceived -= OnAssistantAudioReceived;
                _eventsStreamClient.ConnectionStateChanged -= OnEventsStreamConnectionStateChanged;
                _eventsStreamClient.ErrorOccurred -= OnEventsStreamErrorOccurred;
                _eventsStreamClient.Dispose();
                _eventsStreamClient = null;
            }
        }

        private async Task StartConsoleMicrophoneStreamAsync()
        {
            if (_consoleMicrophoneStreamClient != null)
            {
                return;
            }

            var bearerToken = _appSettings.OtomeKairoBearerToken;
            if (string.IsNullOrWhiteSpace(bearerToken))
            {
                return;
            }

            // event stream接続後に開始し、音声入力の応答先を必ず登録済みにします。
            _consoleMicrophoneStreamClient = new ConsoleMicrophoneStreamClient(
                _appSettings.GetOtomeKairoBaseUrl(),
                _appSettings.GetOtomeKairoWebSocketBaseUrl(),
                bearerToken,
                _appSettings.ClientId);
            await _consoleMicrophoneStreamClient.StartAsync().ConfigureAwait(false);
        }

        private async Task StopConsoleMicrophoneStreamAsync()
        {
            var client = _consoleMicrophoneStreamClient;
            _consoleMicrophoneStreamClient = null;
            if (client == null)
            {
                return;
            }

            try
            {
                await client.StopAsync().ConfigureAwait(false);
            }
            finally
            {
                client.Dispose();
            }
        }

        private void OnEventsStreamConnectionStateChanged(object? sender, bool isConnected)
        {
            EventsStreamConnectionChanged?.Invoke(this, isConnected);
            var message = isConnected
                ? "イベントストリームに接続しました"
                : "イベントストリームが切断されました";
            StatusUpdateRequested?.Invoke(this, new StatusUpdateEventArgs(isConnected, message));
        }

        private void OnEventsStreamEventReceived(object? sender, OtomeKairoEvent ev)
        {
            try
            {
                if (string.Equals(ev.Type, "assistant_message", StringComparison.OrdinalIgnoreCase))
                {
                    if (string.IsNullOrWhiteSpace(ev.Data.PersonaId) ||
                        string.IsNullOrWhiteSpace(ev.Data.PersonaDisplayName) ||
                        !HasValidAssistantMessageDelivery(ev.Data))
                    {
                        throw new InvalidOperationException(
                            "assistant_message に人格設定または配送先の必須フィールドがありません。");
                    }

                    var assistantSpeech = ev.Data.Message;
                    if (!string.IsNullOrWhiteSpace(assistantSpeech))
                    {
                        HandleAssistantSpeechFromEvent(ev, assistantSpeech);
                    }
                    return;
                }

                if (string.Equals(ev.Type, "assistant_audio", StringComparison.Ordinal))
                {
                    if (string.Equals(ev.Data.Status, "failed", StringComparison.Ordinal))
                    {
                        var errorCode = ev.Data.ErrorCode ?? "tts_request_failed";
                        StatusUpdateRequested?.Invoke(
                            this,
                            new StatusUpdateEventArgs(false, $"音声合成エラー: {errorCode}"));
                    }
                    return;
                }

                if (string.Equals(ev.Type, "conversation_input", StringComparison.Ordinal))
                {
                    if (string.IsNullOrWhiteSpace(ev.Data.MessageId) ||
                        string.IsNullOrWhiteSpace(ev.Data.SourceKind) ||
                        string.IsNullOrWhiteSpace(ev.Data.Message) ||
                        string.IsNullOrWhiteSpace(ev.Data.InteractionRef) ||
                        string.IsNullOrWhiteSpace(ev.Data.SpeakerRef) ||
                        ev.Data.ParticipantRefs == null ||
                        ev.Data.ParticipantRefs.Count == 0 ||
                        string.IsNullOrWhiteSpace(ev.Data.DisplayName))
                    {
                        throw new InvalidOperationException(
                            "conversation_input に必須フィールドがありません。");
                    }

                    if (ShouldRefreshPersonsForSpeaker(ev.Data.SpeakerRef, ev.Data.DisplayName))
                    {
                        _ = Task.Run(() => RefreshPersonsFromOtomeKairoAsync());
                    }

                    VoiceConversationInputReceived?.Invoke(
                        this,
                        new VoiceConversationInputEventArgs
                        {
                            UtteranceSeq = ev.Data.UtteranceSeq,
                            MessageId = ev.Data.MessageId,
                            SourceClientId = ev.Data.SourceClientId ?? string.Empty,
                            SourceKind = ev.Data.SourceKind,
                            Message = ev.Data.Message,
                            InteractionRef = ev.Data.InteractionRef,
                            SpeakerRef = ev.Data.SpeakerRef,
                            ParticipantRefs = ev.Data.ParticipantRefs,
                            DisplayName = ev.Data.DisplayName,
                        });
                    return;
                }

                if (string.Equals(ev.Type, "audio_runtime_state", StringComparison.Ordinal))
                {
                    if (ev.Data.AudioRuntimeState == null)
                    {
                        throw new InvalidOperationException(
                            "audio_runtime_state の snapshot がありません。");
                    }

                    AudioRuntimeStateChanged?.Invoke(this, ev.Data.AudioRuntimeState);
                    return;
                }

                if (string.Equals(ev.Type, "vision.capture_request", StringComparison.OrdinalIgnoreCase))
                {
                    _ = Task.Run(() => HandleVisionCaptureRequestAsync(ev));
                    return;
                }
            }
            catch (Exception ex)
            {
                Debug.WriteLine($"イベント処理エラー: {ex.Message}");
            }
        }

        private static bool HasValidAssistantMessageDelivery(OtomeKairoEventData data)
        {
            var hasDirectedDelivery =
                !string.IsNullOrWhiteSpace(data.InteractionRef) &&
                data.RecipientPersonRefs != null &&
                data.RecipientPersonRefs.Count > 0;
            if (hasDirectedDelivery)
            {
                return true;
            }

            var hasAmbientSource =
                string.Equals(data.SourceKind, "wake", StringComparison.Ordinal) ||
                string.Equals(data.SourceKind, "background_thinking", StringComparison.Ordinal);
            return
                hasAmbientSource &&
                data.InteractionRef == null &&
                data.RecipientPersonRefs != null &&
                data.RecipientPersonRefs.Count == 0;
        }

        private void HandleAssistantSpeechFromEvent(OtomeKairoEvent ev, string assistantSpeech)
        {
            var sourceKind = ev.Data.SourceKind ?? string.Empty;
            var uiMessage = new UiMessageRequest
            {
                memoryId = string.Empty,
                sessionId = ev.Data.InteractionRef ?? string.Empty,
                message = assistantSpeech,
                role = "assistant",
                content = assistantSpeech,
                sourceKind = sourceKind,
                personaId = ev.Data.PersonaId!,
                personaDisplayName = ev.Data.PersonaDisplayName!,
                // 一つの assistant_message event を一つのバブルとして表示する。
                forceNewBubble = true
            };

            UiMessageReceived?.Invoke(this, uiMessage);
            _ = ForwardAssistantMessageToShellAsync(assistantSpeech);
        }

        private async Task ForwardAssistantMessageToShellAsync(string assistantSpeech)
        {
            if (string.IsNullOrWhiteSpace(assistantSpeech) || !ShouldForwardToShell())
            {
                return;
            }

            await _forwardShellMessageSemaphore.WaitAsync().ConfigureAwait(false);
            try
            {
                if (!ShouldForwardToShell())
                {
                    return;
                }

                var shellClient = _shellClient;
                // 通常版はprocess存在を正とし、Unity Editor実行時はloopback APIで判定する。
                var shellProcessRunning = IsCocoroShellProcessRunning();
                if (!shellProcessRunning && !await shellClient.IsRunningAsync().ConfigureAwait(false))
                {
                    return;
                }

                await shellClient
                    .SendMessageAsync(new ShellMessageRequest { content = assistantSpeech })
                    .ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                Debug.WriteLine($"発話メッセージ配送エラー: {ex.Message}");
                StatusUpdateRequested?.Invoke(
                    this,
                    new StatusUpdateEventArgs(false, "吹き出しメッセージ送信に失敗しました"));
            }
            finally
            {
                _forwardShellMessageSemaphore.Release();
            }
        }

        private void OnAssistantAudioReceived(
            object? sender,
            OtomeKairoAssistantAudioReceivedEventArgs args)
        {
            _assistantAudioChannel.Writer.TryWrite(args);
        }

        private async Task ProcessAssistantAudioLoopAsync(CancellationToken cancellationToken)
        {
            try
            {
                await foreach (var args in _assistantAudioChannel.Reader
                    .ReadAllAsync(cancellationToken)
                    .ConfigureAwait(false))
                {
                    await HandleAssistantAudioAsync(args, cancellationToken).ConfigureAwait(false);
                }
            }
            catch (OperationCanceledException)
            {
                // Dispose による終了は通常の挙動。
            }
        }

        private async Task HandleAssistantAudioAsync(
            OtomeKairoAssistantAudioReceivedEventArgs args,
            CancellationToken cancellationToken)
        {
            try
            {
                var shellClient = _shellClient;
                // 通常版はprocess存在を正とし、Unity Editor実行時はloopback APIで判定する。
                var shellProcessRunning = IsCocoroShellProcessRunning();
                if (!_appSettings.ConsoleClient.Process.CocoroShellEnabled ||
                    (!shellProcessRunning && !await shellClient.IsRunningAsync().ConfigureAwait(false)))
                {
                    await _directAudioPlaybackService
                        .PlayAsync(args.AudioBytes, _appSettings.ConsoleClient.Display.OutputTarget)
                        .ConfigureAwait(false);
                    return;
                }

                // 起動確認後の配送失敗は再生先を切り替えず、接続異常として公開する。
                await shellClient
                    .SendAudioAsync(args.AudioBytes, _appSettings.ShellSessionToken, cancellationToken)
                    .ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                // 終了要求による中断はエラー通知しない。
            }
            catch (Exception ex)
            {
                Debug.WriteLine($"音声配送エラー: {ex.Message}");
                ErrorOccurred?.Invoke(this, $"音声配送エラー: {ex.Message}");
                StatusUpdateRequested?.Invoke(
                    this,
                    new StatusUpdateEventArgs(false, "音声配送に失敗しました"));
            }
        }

        private async Task HandleVisionCaptureRequestAsync(OtomeKairoEvent ev)
        {
            if (_otomeKairoApiClient == null)
            {
                return;
            }

            var requestId = ev.Data.RequestId;
            if (string.IsNullOrWhiteSpace(requestId))
            {
                return;
            }

            var timeoutMs = ev.Data.TimeoutMs ?? 5000;
            if (timeoutMs <= 0)
            {
                timeoutMs = 5000;
            }

            using var cts = new CancellationTokenSource(TimeSpan.FromMilliseconds(timeoutMs));

            var expectedSource = BuildPrimaryVisionSource();
            var response = new OtomeKairoCapabilityResultRequest
            {
                RequestId = requestId!,
                ClientId = _appSettings.ClientId,
                CapabilityId = string.IsNullOrWhiteSpace(ev.Data.CapabilityId) ? "vision.capture" : ev.Data.CapabilityId.Trim(),
                Result = new VisionCaptureCapabilityResult
                {
                    ClientContext = BuildVisionCaptureClientContext(ev.Data, expectedSource),
                    Images = new List<string>(),
                    Error = null,
                },
            };

            try
            {
                if (!string.Equals(response.CapabilityId, "vision.capture", StringComparison.Ordinal))
                {
                    response.Result.Error = $"unsupported capability: {response.CapabilityId}";
                }
                else if (!string.Equals(ev.Data.Mode, "still", StringComparison.OrdinalIgnoreCase))
                {
                    response.Result.Error = $"unsupported mode: {ev.Data.Mode}";
                }
                else if (!string.Equals(ev.Data.SourceKind, expectedSource.Kind, StringComparison.OrdinalIgnoreCase))
                {
                    response.Result.Error = $"unsupported source_kind: {ev.Data.SourceKind}";
                }
                else if (!string.Equals(ev.Data.VisionSourceId, expectedSource.VisionSourceId, StringComparison.Ordinal))
                {
                    response.Result.Error = $"unsupported vision_source_id: {ev.Data.VisionSourceId}";
                }
                else if (ev.Data.DesktopCaptureError != null || ev.Data.DesktopCapture == null)
                {
                    response.Result.Error = ev.Data.DesktopCaptureError ?? "desktop_capture settings are required";
                }
                else
                {
                    _statusPollingService.SetProcessingStatus(OtomeKairoStatus.ProcessingImage);
                    var (dataUri, windowTitle, captureError) = await CaptureDesktopStillAsync(ev.Data.DesktopCapture, cts.Token);

                    if (!string.IsNullOrWhiteSpace(windowTitle))
                    {
                        response.Result.ClientContext.WindowTitle = windowTitle;
                    }

                    if (!string.IsNullOrWhiteSpace(dataUri))
                    {
                        response.Result.CapturedAt = DateTimeOffset.Now.ToString("o");
                        response.Result.Images.Add(dataUri);
                    }
                    else
                    {
                        response.Result.Error = captureError ?? "capture skipped";
                    }
                }
            }
            catch (Exception ex)
            {
                response.Result.Error = ex.Message;
            }
            finally
            {
                _statusPollingService.SetNormalStatus();
            }

            try
            {
                await _otomeKairoApiClient.SendCapabilityResultAsync(response, cts.Token);
            }
            catch (Exception ex)
            {
                Debug.WriteLine($"[Vision] capability-result送信失敗: {ex.Message}");
            }
        }

        private async Task<(string? DataUri, string? WindowTitle, string? Error)> CaptureDesktopStillAsync(
            OtomeKairoDesktopCaptureSettings settings,
            CancellationToken cancellationToken)
        {
            var service = new ScreenshotService();
            ScreenshotData? screenshot = await service.CaptureAsync(settings, cancellationToken);
            if (screenshot == null)
            {
                return service.LastSkipReason switch
                {
                    ScreenshotSkipReason.Idle => (null, null, "capture skipped (idle)"),
                    ScreenshotSkipReason.ExcludedWindowTitle => (null, null, "capture skipped (excluded window title)"),
                    ScreenshotSkipReason.InvalidWindowBounds => (null, null, "capture skipped (invalid window bounds)"),
                    _ => (null, null, "capture skipped")
                };
            }

            var dataUri = $"data:image/png;base64,{screenshot.ImageBase64}";
            return (dataUri, screenshot.WindowTitle, null);
        }

        private VisionClientContext GetClientContextSnapshot()
        {
            var (windowTitle, activeApp) = TryGetActiveWindowContext();
            return new VisionClientContext
            {
                ActiveApp = activeApp,
                WindowTitle = windowTitle,
                Locale = CultureInfo.CurrentUICulture.Name
            };
        }

        private async Task SyncDesktopWatchCapabilityStateAsync()
        {
            if (_otomeKairoApiClient == null)
            {
                return;
            }

            try
            {
                await _otomeKairoApiClient
                    .PatchVisionCaptureStateAsync(
                        DesktopWakePolicyHelper.BuildDesktopVisionSourceId(_appSettings.ClientId),
                        paused: !_appSettings.ConsoleClient.DesktopCapture.Enabled)
                    .ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                Debug.WriteLine($"[DesktopWatch] 初期同期失敗: {ex.Message}");
            }
        }

        private VisionClientContext BuildVisionCaptureClientContext(
            OtomeKairoEventData eventData,
            OtomeKairoVisionSourceOffer sourceOffer)
        {
            var snapshot = GetClientContextSnapshot();
            snapshot.VisionSourceId = string.IsNullOrWhiteSpace(eventData.VisionSourceId)
                ? sourceOffer.VisionSourceId
                : eventData.VisionSourceId.Trim();
            snapshot.SourceKind = string.IsNullOrWhiteSpace(eventData.SourceKind)
                ? sourceOffer.Kind
                : eventData.SourceKind.Trim();
            snapshot.SourceLabel = string.IsNullOrWhiteSpace(eventData.SourceLabel)
                ? sourceOffer.Label
                : eventData.SourceLabel.Trim();
            return snapshot;
        }

        private IReadOnlyList<OtomeKairoVisionSourceOffer> BuildVisionSources()
        {
            return new[]
            {
                new OtomeKairoVisionSourceOffer(
                    DesktopWakePolicyHelper.BuildDesktopVisionSourceId(_appSettings.ClientId),
                    "vision.capture",
                    "desktop",
                    "デスクトップ",
                    new[] { "画面", "デスクトップ" },
                    new[] { "visual", "desktop" },
                    new[] { "observe_desktop" })
            };
        }

        private OtomeKairoVisionSourceOffer BuildPrimaryVisionSource()
        {
            return BuildVisionSources().First();
        }

        [DllImport("user32.dll")]
        private static extern IntPtr GetForegroundWindow();

        [DllImport("user32.dll")]
        private static extern int GetWindowText(IntPtr hWnd, StringBuilder lpString, int nMaxCount);

        [DllImport("user32.dll")]
        private static extern int GetWindowTextLength(IntPtr hWnd);

        [DllImport("user32.dll")]
        private static extern uint GetWindowThreadProcessId(IntPtr hWnd, out uint lpdwProcessId);

        private static (string? WindowTitle, string? ActiveApp) TryGetActiveWindowContext()
        {
            try
            {
                var hwnd = GetForegroundWindow();
                if (hwnd == IntPtr.Zero)
                {
                    return (null, null);
                }

                var titleLength = GetWindowTextLength(hwnd);
                var titleBuilder = new StringBuilder(Math.Max(0, titleLength) + 1);
                GetWindowText(hwnd, titleBuilder, titleBuilder.Capacity);
                var title = titleBuilder.ToString();

                string? activeApp = null;
                if (GetWindowThreadProcessId(hwnd, out var pid) != 0 && pid != 0)
                {
                    try
                    {
                        activeApp = Process.GetProcessById((int)pid).ProcessName;
                    }
                    catch
                    {
                        activeApp = null;
                    }
                }

                return (string.IsNullOrWhiteSpace(title) ? null : title, activeApp);
            }
            catch
            {
                return (null, null);
            }
        }


        private void OnEventsStreamErrorOccurred(object? sender, string errorMessage)
        {
            Debug.WriteLine($"イベントストリームエラー: {errorMessage}");
            StatusUpdateRequested?.Invoke(this, new StatusUpdateEventArgs(false, $"イベントストリームエラー: {errorMessage}"));
        }


        /// <summary>
        /// CocoroShellから現在のアバター位置を取得
        /// </summary>
        public async Task<PositionResponse> GetShellPositionAsync()
        {
            try
            {
                if (_appSettings.ConsoleClient.Display.OutputTarget == "elf_mn1")
                {
                    return new PositionResponse
                    {
                        status = "disabled",
                        message = "ELF-MN1にはデスクトップ上の表示位置がありません。",
                        timestamp = DateTimeOffset.Now.ToString("o", CultureInfo.InvariantCulture)
                    };
                }
                if (!ShouldForwardToShell())
                {
                    Debug.WriteLine("[Shell Forward] VRM表示OFFのため位置取得をスキップ");
                    return new PositionResponse
                    {
                        status = "disabled",
                        message = "VRM表示がOFFのためCocoroShellへの位置取得をスキップしました",
                        timestamp = DateTimeOffset.Now.ToString("o", CultureInfo.InvariantCulture)
                    };
                }

                return await _shellClient.GetPositionAsync();
            }
            catch (Exception ex)
            {
                Debug.WriteLine($"位置取得エラー: {ex.Message}");

                // エラー時のステータス更新
                StatusUpdateRequested?.Invoke(this, new StatusUpdateEventArgs(false, $"位置取得に失敗しました: {ex.Message}"));

                throw;
            }
        }

        /// <summary>
        /// リソースの解放
        /// </summary>
        public void Dispose()
        {
            // イベント購読解除
            AppSettings.SettingsSaved -= OnSettingsSaved;

            // 音声配信キューとセマフォの解放
            _assistantAudioChannel.Writer.TryComplete();
            _assistantAudioLoopCts.Cancel();
            _assistantAudioLoopCts.Dispose();
            _forwardShellMessageSemaphore?.Dispose();

            if (_statusPollingService != null)
            {
                _statusPollingService.StatusChanged -= OnStatusPollingServiceStatusChanged;
                _statusPollingService.Dispose();
            }
            _apiServer?.Dispose();
            _shellClient?.Dispose();
            _directAudioPlaybackService?.Dispose();
            _otomeKairoApiClient?.Dispose();
            _logStreamClient?.Dispose();
            _eventsStreamClient?.Dispose();
            _consoleMicrophoneStreamClient?.Dispose();
            _otomeKairoBootstrapSemaphore?.Dispose();
            _apiServerLifecycleSemaphore.Dispose();
            _conversationInputSendSemaphore?.Dispose();
        }
    }
}
