using CocoroConsole.Services;
using CocoroConsole.Communication;
using CocoroConsole.Models.OtomeKairoApi;
using System;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Net.NetworkInformation;
using System.Security.Cryptography;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace CocoroConsole.Utilities
{
    /// <summary>
    /// Consoleが起動したShellのプロセスと稼働状態を管理する。
    /// 操作はMainWindowのセマフォで直列化し、UIスレッドから呼び出す。
    /// </summary>
    public sealed class CocoroShellProcessManager : IDisposable
    {
        private readonly IAppSettings _appSettings;
        private Process? _process;
        private HttpClient? _client;
        private string? _restartSettings;
        private ElfMn1View? _savedView;
        private ElfMn1View? _shownView;
        private bool _elfMn1Started;

        public event EventHandler? StateChanged;
        public bool IsRunning => _appSettings.UnityEditorMode ? _appSettings.EditorReady : _process != null && !_process.HasExited;
        public bool IsBusy { get; private set; }
        public string? Error { get; private set; }
        public string Operation { get; private set; } = string.Empty;

        public CocoroShellProcessManager(IAppSettings appSettings)
        {
            _appSettings = appSettings;
        }

        public static void PrepareSessionToken(IAppSettings appSettings, bool rotate)
        {
            if (rotate || string.IsNullOrEmpty(appSettings.ShellSessionToken))
            {
                appSettings.ShellSessionToken = Convert.ToHexString(RandomNumberGenerator.GetBytes(32));
            }
        }

        /// <summary>
        /// 初回接続では保存済みON/OFFを復元し、以降は稼働中の設定変更だけを反映する。
        /// </summary>
        public async Task ApplyAsync(bool initialConnection, CancellationToken cancellationToken)
        {
            if (_appSettings.UnityEditorMode)
            {
                if (!HasDisplayableAvatar())
                {
                    ReleaseProcess();
                    SetEditorState("表示するアバターが設定されていません");
                    return;
                }
                var runtime = _appSettings.BuildShellRuntimeConfig();
                var settings = RestartSettings(runtime);
                if (_restartSettings != settings)
                {
                    _client?.Dispose();
                    _client = new HttpClient
                    {
                        BaseAddress = new Uri($"http://127.0.0.1:{runtime.shellApiPort}"),
                        Timeout = TimeSpan.FromSeconds(3)
                    };
                    _client.DefaultRequestHeaders.Authorization =
                        new AuthenticationHeaderValue("Bearer", _appSettings.ShellSessionToken);
                    _restartSettings = settings;
                    _editorTarget = runtime.display.outputTarget;
                    _appSettings.EditorConfigId = Guid.NewGuid().ToString("N");
                    SetEditorState("Unity再生待ち");
                }
                _savedView = runtime.display.elfMn1;
                await PreviewElfMn1Async(_savedView, cancellationToken);
                return;
            }
            if (!_appSettings.ConsoleClient.Process.CocoroShellEnabled || !HasDisplayableAvatar())
            {
                await StopAsync(cancellationToken);
                return;
            }

            var config = _appSettings.BuildShellRuntimeConfig();
            if (IsRunning && RestartSettings(config) != _restartSettings)
            {
                await StopAsync(cancellationToken);
                await StartAsync(cancellationToken);
            }
            else if (IsRunning && _elfMn1Started && _savedView != config.display.elfMn1)
            {
                await PreviewElfMn1Async(config.display.elfMn1, cancellationToken);
                _savedView = config.display.elfMn1;
            }
            else if (initialConnection && !IsRunning)
            {
                await StartAsync(cancellationToken);
            }
        }

        public bool NeedsEditorView => _elfMn1Started && _shownView == null;
        public string EditorStatus { get; private set; } = "Unity再生待ち";
        private bool _checkingEditor;
        private string? _editorTarget;

        private void SetEditorState(string status, bool ready = false)
        {
            _appSettings.EditorReady = ready;
            _elfMn1Started = ready && _editorTarget == "elf_mn1";
            if (!ready) _shownView = null;
            if (EditorStatus == status) return;
            EditorStatus = status;
            StateChanged?.Invoke(this, EventArgs.Empty);
        }

        public async Task CheckEditorAsync()
        {
            var id = _appSettings.EditorConfigId;
            if (_checkingEditor || id == null || _client == null) return;
            _checkingEditor = true;
            try
            {
                using var status = await _client.GetFromJsonAsync<JsonDocument>("/api/status");
                if (id != _appSettings.EditorConfigId) return;
                var root = status!.RootElement;
                if (!root.TryGetProperty("editorConfigId", out var current) ||
                    current.GetString() != id || root.GetProperty("outputTarget").GetString() != _editorTarget)
                {
                    SetEditorState("Unity初期化待ち（接続先を確認中）");
                    return;
                }
                var display = root.GetProperty("displayState").GetString();
                var avatar = root.GetProperty("avatarState").GetString();
                if (display == "error" || avatar == "error")
                    SetEditorState("Unity接続エラー " + root.GetProperty(display == "error" ? "displayError" : "avatarLoadError").GetString());
                else if (display == "ready" && avatar is "ready" or "fallback")
                {
                    SetEditorState("Unity接続中 " + _editorTarget, true);
                }
                else SetEditorState("Unity初期化中");
            }
            catch (HttpRequestException ex) when (ex.StatusCode == null)
            {
                if (id == _appSettings.EditorConfigId) SetEditorState("Unity再生待ち");
            }
            catch (Exception ex)
            {
                if (id == _appSettings.EditorConfigId) SetEditorState("Unity接続エラー " + ex.Message);
            }
            finally { _checkingEditor = false; }
        }

        private static string RestartSettings(ShellRuntimeConfig config)
        {
            // 構図・背景だけは表示中に変更できる。表示先を含む他の設定は起動時に反映する。
            var document = JsonSerializer.SerializeToNode(config)!;
            document["display"]!.AsObject().Remove(nameof(ShellDisplaySettings.elfMn1));
            return document.ToJsonString();
        }

        public async Task<bool> PreviewElfMn1Async(ElfMn1View view, CancellationToken cancellationToken)
        {
            if (!_elfMn1Started || !IsRunning) return false;
            if (_shownView == view) return true;

            // 応答を失った場合にも、取消時に必ず保存値を再送する。
            _shownView = null;
            using var response = await _client!.PutAsJsonAsync("/api/display/elf-mn1", view, cancellationToken);
            response.EnsureSuccessStatusCode();
            _shownView = view;
            return true;
        }

        private static void SetElfMn1RuntimeEnvironment(ProcessStartInfo startInfo)
        {
            // ランタイム導入前から動いている起動元にも対応する。変更先は実機用の子プロセスだけ。
            foreach (var key in new[] { "GENICAM_GENTL64_PATH", "STAPI_GENICAM_GENTL64_PATH_V1_5", "STAPI_BIN_PATH_V1_1" })
            {
                var value = Environment.GetEnvironmentVariable(key, EnvironmentVariableTarget.Machine);
                if (!string.IsNullOrEmpty(value)) startInfo.Environment[key] = value;
            }

            var paths = Environment.GetEnvironmentVariable("Path", EnvironmentVariableTarget.Machine);
            if (string.IsNullOrEmpty(paths)) return;
            var runtime = paths.Split(';', StringSplitOptions.RemoveEmptyEntries)
                .Where(path => path.Contains(@"\OMRON_SENTECH\", StringComparison.OrdinalIgnoreCase) ||
                               path.Contains(@"\Sony\SpatialRealityDisplay\", StringComparison.OrdinalIgnoreCase));
            var inherited = startInfo.Environment["Path"]!.Split(';', StringSplitOptions.RemoveEmptyEntries);
            startInfo.Environment["Path"] = string.Join(';', runtime.Union(inherited, StringComparer.OrdinalIgnoreCase));
        }

        public async Task StartAsync(CancellationToken cancellationToken)
        {
            RefreshState();
            if (IsRunning)
            {
                return;
            }

            BeginOperation("起動中");
            try
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (!HasDisplayableAvatar())
                {
                    throw new InvalidOperationException("表示するアバターが設定されていません。");
                }

                var executable = Path.Combine(AppContext.BaseDirectory, "CocoroShell", "CocoroShell.exe");
                if (!File.Exists(executable))
                {
                    throw new FileNotFoundException("CocoroShell.exeが見つかりません。", executable);
                }
                if (IPGlobalProperties.GetIPGlobalProperties().GetActiveTcpListeners()
                    .Any(endpoint => endpoint.Port == _appSettings.CocoroShellPort))
                {
                    throw new InvalidOperationException($"CocoroShellのポート {_appSettings.CocoroShellPort} は使用中です。Unity Editorなどの使用元を停止してください。");
                }

                PrepareSessionToken(_appSettings, true);
                _client?.Dispose();
                _client = new HttpClient
                {
                    BaseAddress = new Uri($"http://127.0.0.1:{_appSettings.CocoroShellPort}"),
                    Timeout = TimeSpan.FromSeconds(5)
                };
                _client.DefaultRequestHeaders.Authorization =
                    new AuthenticationHeaderValue("Bearer", _appSettings.ShellSessionToken);

                var startInfo = new ProcessStartInfo(executable)
                {
                    UseShellExecute = false,
                    WorkingDirectory = Path.GetDirectoryName(executable),
                };
                startInfo.Environment["COCORO_CONSOLE_API_URL"] = $"http://127.0.0.1:{_appSettings.CocoroConsolePort}";
                startInfo.Environment["COCORO_SHELL_SESSION_TOKEN"] = _appSettings.ShellSessionToken;
                cancellationToken.ThrowIfCancellationRequested();
                var config = _appSettings.BuildShellRuntimeConfig();
                if (config.display.outputTarget == "elf_mn1")
                    SetElfMn1RuntimeEnvironment(startInfo);
                _process = Process.Start(startInfo)
                    ?? throw new InvalidOperationException("CocoroShellのプロセスを起動できませんでした。");
                _restartSettings = RestartSettings(config);
                StateChanged?.Invoke(this, EventArgs.Empty);

                using var startupTimeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                startupTimeout.CancelAfter(TimeSpan.FromSeconds(60));
                try
                {
                    while (true)
                    {
                        startupTimeout.Token.ThrowIfCancellationRequested();
                        if (!IsRunning)
                        {
                            throw new InvalidOperationException(config.display.outputTarget == "elf_mn1"
                                ? "CocoroShellが起動中に終了しました。ELF-MN1の接続とSpatial Reality Display Settingsを確認してください。"
                                : "CocoroShellが起動中に終了しました。");
                        }
                        try
                        {
                            using var response = await _client.GetAsync("/api/status", startupTimeout.Token);
                            response.EnsureSuccessStatusCode();
                            using var stream = await response.Content.ReadAsStreamAsync(startupTimeout.Token);
                            using var status = await JsonDocument.ParseAsync(stream, cancellationToken: startupTimeout.Token);
                            var root = status.RootElement;
                            var displayState = root.GetProperty("displayState").GetString();
                            if (root.GetProperty("outputTarget").GetString() != config.display.outputTarget)
                            {
                                throw new InvalidOperationException("CocoroShellの表示先が設定と一致しません。");
                            }
                            if (displayState == "error")
                            {
                                throw new InvalidOperationException($"表示の初期化に失敗しました: {root.GetProperty("displayError").GetString()}");
                            }
                            var avatarState = root.GetProperty("avatarState").GetString();
                            if (avatarState == "error")
                            {
                                throw new InvalidOperationException($"アバターの読み込みに失敗しました: {root.GetProperty("avatarLoadError").GetString()}");
                            }
                            if (displayState == "ready" && avatarState is "ready" or "fallback")
                            {
                                _elfMn1Started = config.display.outputTarget == "elf_mn1";
                                _shownView = _savedView = config.display.elfMn1;
                                return;
                            }
                        }
                        catch (HttpRequestException ex) when (ex.StatusCode == null && !startupTimeout.IsCancellationRequested)
                        {
                            // プロセス起動からAPI待受開始まで待機する。
                        }
                        await Task.Delay(500, startupTimeout.Token);
                    }
                }
                catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
                {
                    throw new TimeoutException("CocoroShellの起動確認がタイムアウトしました。");
                }
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                // 初期化に失敗した表示プロセスが残ると、次の起動や音声配送を妨げる。
                if (IsRunning)
                {
                    try
                    {
                        await ShutdownAsync(CancellationToken.None);
                    }
                    catch (Exception shutdownError)
                    {
                        Debug.WriteLine($"CocoroShellの起動失敗後の終了処理に失敗しました: {shutdownError.Message}");
                    }
                }
                Error = ex.Message;
                throw;
            }
            finally
            {
                EndOperation();
            }
        }

        public async Task StopAsync(CancellationToken cancellationToken)
        {
            if (_appSettings.UnityEditorMode)
            {
                ReleaseProcess();
                SetEditorState("Unity再生待ち");
                return;
            }
            RefreshState();
            if (!IsRunning)
            {
                return;
            }

            BeginOperation("終了中");
            try
            {
                _elfMn1Started = false;
                await ShutdownAsync(cancellationToken);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                Error = ex.Message;
                throw;
            }
            finally
            {
                EndOperation();
            }
        }

        private async Task ShutdownAsync(CancellationToken cancellationToken)
        {
            var process = _process!;
            // 起動確認の取り消し直後でも、APIが終了要求を受け付けるまで待つ。
            using var shutdownTimeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            shutdownTimeout.CancelAfter(TimeSpan.FromSeconds(10));
            try
            {
                while (!process.HasExited)
                {
                    try
                    {
                        using var response = await _client!.PostAsJsonAsync(
                            "/api/control", new { action = "shutdown" }, shutdownTimeout.Token);
                        response.EnsureSuccessStatusCode();
                        break;
                    }
                    catch (HttpRequestException ex) when (ex.StatusCode == null && !shutdownTimeout.IsCancellationRequested)
                    {
                        await Task.Delay(200, shutdownTimeout.Token);
                    }
                }
            }
            catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
            {
                throw new TimeoutException("CocoroShellの終了要求がタイムアウトしました。");
            }
            await process.WaitForExitAsync(cancellationToken).WaitAsync(TimeSpan.FromSeconds(10), cancellationToken);
            ReleaseProcess();
        }

        public bool RefreshState()
        {
            if (!IsBusy && _process != null && _process.HasExited)
            {
                bool interrupted = _elfMn1Started;
                if (interrupted)
                    Error = "ELF-MN1の表示が終了しました。接続を確認し、CocoroShellを起動し直してください。";
                ReleaseProcess();
                StateChanged?.Invoke(this, EventArgs.Empty);
                return interrupted;
            }
            return false;
        }

        private bool HasDisplayableAvatar()
        {
            var presentation = _appSettings.GetCurrentAvatarPresentation();
            return presentation != null && !string.IsNullOrWhiteSpace(presentation.Model);
        }

        private void BeginOperation(string operation)
        {
            IsBusy = true;
            Error = null;
            Operation = operation;
            StateChanged?.Invoke(this, EventArgs.Empty);
        }

        private void EndOperation()
        {
            IsBusy = false;
            Operation = string.Empty;
            RefreshState();
            StateChanged?.Invoke(this, EventArgs.Empty);
        }

        private void ReleaseProcess()
        {
            _elfMn1Started = false;
            _appSettings.EditorConfigId = null;
            _appSettings.EditorReady = false;
            _appSettings.ShellSessionToken = string.Empty;
            _process?.Dispose();
            _process = null;
            _client?.Dispose();
            _client = null;
            _restartSettings = null;
            _shownView = _savedView = null;
        }

        public void Dispose()
        {
            ReleaseProcess();
        }
    }
}
