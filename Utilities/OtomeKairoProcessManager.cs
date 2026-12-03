using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Net.NetworkInformation;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace CocoroConsole.Utilities
{
    public sealed class OtomeKairoProcessExitedEventArgs : EventArgs
    {
        public OtomeKairoProcessExitedEventArgs(int exitCode, int port, string? recentErrorOutput)
        {
            ExitCode = exitCode;
            Port = port;
            RecentErrorOutput = recentErrorOutput;
        }

        public int ExitCode { get; }
        public int Port { get; }
        public string? RecentErrorOutput { get; }
    }

    /// <summary>
    /// ローカル起動モードで Console が起動した OtomeKairo.exe のプロセスと稼働状態を管理する。
    /// 終了制御は stdin パイプのクローズ (EOF) により行い、Console の正常終了・異常終了の
    /// どちらでも OtomeKairo がグレースフルに終了する構造とする。
    /// </summary>
    public sealed class OtomeKairoProcessManager : IDisposable
    {
        public const int DefaultLocalPort = 55601;
        private const int MaxRecentErrorLines = 20;
        private static readonly TimeSpan StartupTimeout = TimeSpan.FromSeconds(60);
        private static readonly TimeSpan ProbeRequestTimeout = TimeSpan.FromSeconds(2);
        private static readonly TimeSpan ProbePollInterval = TimeSpan.FromMilliseconds(300);
        private static readonly TimeSpan GracefulStopTimeout = TimeSpan.FromSeconds(15);

        private readonly SemaphoreSlim _lifecycleSemaphore = new(1, 1);
        private readonly object _errorBufferLock = new();
        private readonly Queue<string> _recentErrorLines = new();

        private Process? _process;
        private int? _runningPort;
        private volatile bool _isStarting;
        private volatile bool _isStopping;
        private volatile bool _disposed;

        public event EventHandler<OtomeKairoProcessExitedEventArgs>? UnexpectedExit;

        public static string ExecutablePath =>
            Path.Combine(AppContext.BaseDirectory, "OtomeKairo", "OtomeKairo.exe");

        public static bool IsBundledExecutableAvailable() => File.Exists(ExecutablePath);

        public static string BuildLocalServerUrl(int port)
        {
            ValidatePort(port);
            return $"https://127.0.0.1:{port}";
        }

        public static void ValidatePort(int port)
        {
            if (port < 1 || port > 65535)
            {
                throw new InvalidOperationException("ポート番号には 1 ～ 65535 の整数を指定してください。");
            }
        }

        public static void EnsurePortAvailable(int port)
        {
            ValidatePort(port);
            if (IPGlobalProperties.GetIPGlobalProperties().GetActiveTcpListeners()
                .Any(endpoint => endpoint.Port == port))
            {
                throw new InvalidOperationException(
                    $"OtomeKairo のポート {port} は既に使用中です。別の OtomeKairo や他アプリを停止するか、別ポートを指定してください。");
            }
        }

        public bool IsRunning
        {
            get
            {
                var process = _process;
                if (process == null)
                {
                    return false;
                }

                try
                {
                    return !process.HasExited;
                }
                catch (InvalidOperationException)
                {
                    return false;
                }
            }
        }

        public int? RunningPort => IsRunning ? _runningPort : null;

        public string? RunningServerUrl =>
            RunningPort is int port ? BuildLocalServerUrl(port) : null;

        public async Task StartAsync(int port, CancellationToken cancellationToken = default)
        {
            ThrowIfDisposed();
            ValidatePort(port);

            await _lifecycleSemaphore.WaitAsync(cancellationToken).ConfigureAwait(false);
            try
            {
                CleanupIfExited();
                if (IsRunning)
                {
                    if (_runningPort == port)
                    {
                        return;
                    }

                    throw new InvalidOperationException(
                        $"ローカルの OtomeKairo は既にポート {_runningPort} で起動中です。");
                }

                var executable = ExecutablePath;
                if (!File.Exists(executable))
                {
                    throw new FileNotFoundException(
                        $"OtomeKairo.exe が見つかりません: {executable}",
                        executable);
                }

                EnsurePortAvailable(port);

                ClearRecentErrorLines();
                _isStopping = false;
                _isStarting = true;

                var startInfo = new ProcessStartInfo(executable)
                {
                    UseShellExecute = false,
                    CreateNoWindow = true,
                    WorkingDirectory = Path.GetDirectoryName(executable)!,
                    RedirectStandardInput = true,
                    RedirectStandardOutput = true,
                    RedirectStandardError = true,
                    StandardOutputEncoding = Encoding.UTF8,
                    StandardErrorEncoding = Encoding.UTF8,
                };
                startInfo.Environment["OTOMEKAIRO_HOST"] = "0.0.0.0";
                startInfo.Environment["OTOMEKAIRO_PORT"] = port.ToString(CultureInfo.InvariantCulture);
                startInfo.Environment["OTOMEKAIRO_SHUTDOWN_ON_STDIN_EOF"] = "1";

                var process = new Process
                {
                    StartInfo = startInfo,
                    EnableRaisingEvents = true,
                };
                process.OutputDataReceived += OnOutputDataReceived;
                process.ErrorDataReceived += OnErrorDataReceived;
                process.Exited += OnProcessExited;

                cancellationToken.ThrowIfCancellationRequested();
                if (!process.Start())
                {
                    process.Dispose();
                    throw new InvalidOperationException("OtomeKairo のプロセスを起動できませんでした。");
                }

                process.BeginOutputReadLine();
                process.BeginErrorReadLine();
                _process = process;
                _runningPort = port;

                try
                {
                    await WaitUntilReadyAsync(process, port, cancellationToken).ConfigureAwait(false);
                }
                catch
                {
                    await StopOwnedProcessCoreAsync(TimeSpan.FromSeconds(10), CancellationToken.None)
                        .ConfigureAwait(false);
                    throw;
                }
            }
            finally
            {
                _isStarting = false;
                _lifecycleSemaphore.Release();
            }
        }

        public async Task StopAsync(CancellationToken cancellationToken = default)
        {
            if (_disposed)
            {
                return;
            }

            await _lifecycleSemaphore.WaitAsync(cancellationToken).ConfigureAwait(false);
            try
            {
                await StopOwnedProcessCoreAsync(GracefulStopTimeout, cancellationToken)
                    .ConfigureAwait(false);
            }
            finally
            {
                _lifecycleSemaphore.Release();
            }
        }

        /// <summary>
        /// App.OnExit / SessionEnding など非同期待機できない終了経路向けの最終安全網。
        /// </summary>
        public void StopBlockingOnExit()
        {
            var lockTaken = false;
            try
            {
                lockTaken = _lifecycleSemaphore.Wait(TimeSpan.FromSeconds(2));
            }
            catch (ObjectDisposedException)
            {
                return;
            }

            try
            {
                var process = _process;
                if (process == null)
                {
                    return;
                }

                _isStopping = true;
                try
                {
                    if (!SafeHasExited(process))
                    {
                        TryCloseStandardInput(process);
                        if (!process.WaitForExit(5000))
                        {
                            Debug.WriteLine("[OtomeKairoProcessManager] 終了時タイムアウトのため OtomeKairo.exe を強制終了します。");
                            TryKillProcess(process);
                            process.WaitForExit(3000);
                        }
                    }
                }
                finally
                {
                    ReleaseProcess();
                    _isStopping = false;
                }
            }
            finally
            {
                if (lockTaken && !_disposed)
                {
                    _lifecycleSemaphore.Release();
                }
            }
        }

        private async Task WaitUntilReadyAsync(
            Process process,
            int port,
            CancellationToken cancellationToken)
        {
            using var handler = new HttpClientHandler
            {
                ServerCertificateCustomValidationCallback = (_, _, _, _) => true,
            };
            using var httpClient = new HttpClient(handler)
            {
                Timeout = ProbeRequestTimeout,
            };
            var probeUrl = $"{BuildLocalServerUrl(port)}/api/bootstrap/probe";

            using var startupTimeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            startupTimeout.CancelAfter(StartupTimeout);

            try
            {
                while (true)
                {
                    startupTimeout.Token.ThrowIfCancellationRequested();

                    if (SafeHasExited(process))
                    {
                        process.WaitForExit(1000);
                        var exitCode = SafeGetExitCode(process);
                        var errorSummary = GetRecentErrorSummary();
                        if (exitCode == 2)
                        {
                            throw new InvalidOperationException(
                                string.IsNullOrWhiteSpace(errorSummary)
                                    ? $"OtomeKairo のポート {port} が既に使用中のため起動できませんでした。"
                                    : $"OtomeKairo のポート {port} が既に使用中のため起動できませんでした。{Environment.NewLine}{errorSummary}");
                        }

                        throw new InvalidOperationException(
                            string.IsNullOrWhiteSpace(errorSummary)
                                ? $"OtomeKairo が起動中に終了しました（終了コード: {exitCode}）。"
                                : $"OtomeKairo が起動中に終了しました（終了コード: {exitCode}）。{Environment.NewLine}{errorSummary}");
                    }

                    try
                    {
                        using var response = await httpClient
                            .GetAsync(probeUrl, startupTimeout.Token)
                            .ConfigureAwait(false);
                        if (response.IsSuccessStatusCode)
                        {
                            using var stream = await response.Content
                                .ReadAsStreamAsync(startupTimeout.Token)
                                .ConfigureAwait(false);
                            using var doc = await JsonDocument
                                .ParseAsync(stream, cancellationToken: startupTimeout.Token)
                                .ConfigureAwait(false);
                            if (doc.RootElement.TryGetProperty("ok", out var okProp) &&
                                okProp.ValueKind == JsonValueKind.True &&
                                doc.RootElement.TryGetProperty("data", out var dataProp) &&
                                dataProp.TryGetProperty("bootstrap_available", out var availProp) &&
                                availProp.ValueKind == JsonValueKind.True)
                            {
                                return;
                            }
                        }
                    }
                    catch (HttpRequestException)
                    {
                        // 待受開始までは接続拒否等を想定して待機する。
                    }
                    catch (TaskCanceledException) when (!startupTimeout.IsCancellationRequested)
                    {
                        // 個別プローブのタイムアウトは起動完了待ちとして再試行する。
                    }
                    catch (JsonException)
                    {
                        // 起動過渡期の不正応答は再試行する。
                    }

                    await Task.Delay(ProbePollInterval, startupTimeout.Token).ConfigureAwait(false);
                }
            }
            catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
            {
                var errorSummary = GetRecentErrorSummary();
                throw new TimeoutException(
                    string.IsNullOrWhiteSpace(errorSummary)
                        ? "OtomeKairo の起動確認がタイムアウトしました。"
                        : $"OtomeKairo の起動確認がタイムアウトしました。{Environment.NewLine}{errorSummary}");
            }
        }

        private async Task StopOwnedProcessCoreAsync(
            TimeSpan gracefulTimeout,
            CancellationToken cancellationToken)
        {
            var process = _process;
            if (process == null)
            {
                return;
            }

            _isStopping = true;
            try
            {
                if (!SafeHasExited(process))
                {
                    TryCloseStandardInput(process);
                    using var waitTimeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                    waitTimeout.CancelAfter(gracefulTimeout);
                    try
                    {
                        await process.WaitForExitAsync(waitTimeout.Token).ConfigureAwait(false);
                    }
                    catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
                    {
                        Debug.WriteLine("[OtomeKairoProcessManager] グレースフル終了がタイムアウトしたため OtomeKairo.exe を強制終了します。");
                        TryKillProcess(process);
                        try
                        {
                            process.WaitForExit(5000);
                        }
                        catch (Exception ex)
                        {
                            Debug.WriteLine($"[OtomeKairoProcessManager] 強制終了後の待機に失敗: {ex.Message}");
                        }
                    }
                }
            }
            finally
            {
                ReleaseProcess();
                _isStopping = false;
            }
        }

        private void OnOutputDataReceived(object sender, DataReceivedEventArgs e)
        {
            if (e.Data != null)
            {
                Debug.WriteLine($"[OtomeKairo] {e.Data}");
            }
        }

        private void OnErrorDataReceived(object sender, DataReceivedEventArgs e)
        {
            if (e.Data == null)
            {
                return;
            }

            Debug.WriteLine($"[OtomeKairo][stderr] {e.Data}");
            lock (_errorBufferLock)
            {
                if (_recentErrorLines.Count >= MaxRecentErrorLines)
                {
                    _recentErrorLines.Dequeue();
                }
                _recentErrorLines.Enqueue(e.Data);
            }
        }

        private void OnProcessExited(object? sender, EventArgs e)
        {
            if (_disposed || _isStopping || _isStarting)
            {
                return;
            }

            if (sender is not Process exitedProcess || !ReferenceEquals(exitedProcess, _process))
            {
                return;
            }

            var exitCode = SafeGetExitCode(exitedProcess);
            var port = _runningPort ?? DefaultLocalPort;
            var errorSummary = GetRecentErrorSummary();
            Debug.WriteLine($"[OtomeKairoProcessManager] ローカル OtomeKairo.exe が予期せず終了しました (exitCode={exitCode}, port={port})");
            UnexpectedExit?.Invoke(this, new OtomeKairoProcessExitedEventArgs(exitCode, port, errorSummary));
        }

        private void CleanupIfExited()
        {
            if (_process != null && SafeHasExited(_process))
            {
                ReleaseProcess();
            }
        }

        private void ReleaseProcess()
        {
            var process = _process;
            _process = null;
            _runningPort = null;
            if (process != null)
            {
                process.OutputDataReceived -= OnOutputDataReceived;
                process.ErrorDataReceived -= OnErrorDataReceived;
                process.Exited -= OnProcessExited;
                process.Dispose();
            }
        }

        private void ClearRecentErrorLines()
        {
            lock (_errorBufferLock)
            {
                _recentErrorLines.Clear();
            }
        }

        private string? GetRecentErrorSummary()
        {
            lock (_errorBufferLock)
            {
                if (_recentErrorLines.Count == 0)
                {
                    return null;
                }

                return string.Join(Environment.NewLine, _recentErrorLines);
            }
        }

        private static bool SafeHasExited(Process process)
        {
            try
            {
                return process.HasExited;
            }
            catch (InvalidOperationException)
            {
                return true;
            }
        }

        private static int SafeGetExitCode(Process process)
        {
            try
            {
                return process.ExitCode;
            }
            catch (InvalidOperationException)
            {
                return -1;
            }
        }

        private static void TryCloseStandardInput(Process process)
        {
            try
            {
                process.StandardInput.Close();
            }
            catch (Exception ex)
            {
                Debug.WriteLine($"[OtomeKairoProcessManager] StandardInput クローズ失敗: {ex.Message}");
            }
        }

        private static void TryKillProcess(Process process)
        {
            try
            {
                if (!SafeHasExited(process))
                {
                    process.Kill(entireProcessTree: true);
                }
            }
            catch (Exception ex)
            {
                Debug.WriteLine($"[OtomeKairoProcessManager] プロセス強制終了失敗: {ex.Message}");
            }
        }

        private void ThrowIfDisposed()
        {
            if (_disposed)
            {
                throw new ObjectDisposedException(nameof(OtomeKairoProcessManager));
            }
        }

        public void Dispose()
        {
            if (_disposed)
            {
                return;
            }

            StopBlockingOnExit();
            _disposed = true;
            _lifecycleSemaphore.Dispose();
        }
    }
}
