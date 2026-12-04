using CocoroConsole.Utilities;
using System;
using System.Globalization;
using System.Threading;
using System.Threading.Tasks;

namespace CocoroConsole.Services
{
    /// <summary>
    /// 通常機能を開始する前に確定したOtomeKairo接続情報。
    /// </summary>
    internal sealed class OtomeKairoConnectionResult
    {
        public OtomeKairoConnectionResult(
            OtomeKairoConnectionMode connectionMode,
            string serverUrl,
            string consoleAccessToken,
            bool localAudioSupported = false,
            bool requiresLocalRestart = false)
        {
            ConnectionMode = connectionMode;
            ServerUrl = serverUrl;
            ConsoleAccessToken = consoleAccessToken;
            LocalAudioSupported = localAudioSupported;
            RequiresLocalRestart = requiresLocalRestart;
        }

        public OtomeKairoConnectionMode ConnectionMode { get; }
        public string ServerUrl { get; }
        public string ConsoleAccessToken { get; }
        public bool LocalAudioSupported { get; }
        public bool RequiresLocalRestart { get; }
    }

    /// <summary>
    /// OtomeKairoのbootstrap面を使い、接続先と認証状態を通常機能の開始前に検証する。
    /// </summary>
    internal sealed class OtomeKairoConnectionBootstrapper
    {
        public const string RequiredApiVersion = "0.11.0";
        private static readonly TimeSpan ConnectionTimeout = TimeSpan.FromSeconds(5);

        public async Task<OtomeKairoConnectionResult> ConnectAsync(
            OtomeKairoConnectionMode connectionMode,
            string serverUrl,
            string? currentServerUrl,
            string? currentAccessToken,
            CancellationToken cancellationToken = default)
        {
            var normalizedServerUrl = NormalizeServerUrl(serverUrl);
            if (connectionMode == OtomeKairoConnectionMode.Local)
            {
                ExtractLocalPort(normalizedServerUrl);
            }
            var normalizedCurrentServerUrl = TryNormalizeServerUrl(currentServerUrl);
            var isCurrentServer = string.Equals(
                normalizedServerUrl,
                normalizedCurrentServerUrl,
                StringComparison.OrdinalIgnoreCase);
            var accessToken = isCurrentServer
                ? (currentAccessToken ?? string.Empty).Trim()
                : string.Empty;

            using var timeoutCts = new CancellationTokenSource(ConnectionTimeout);
            using var linkedCts = CancellationTokenSource.CreateLinkedTokenSource(
                cancellationToken,
                timeoutCts.Token);
            using var apiClient = new OtomeKairoApiClient(normalizedServerUrl, accessToken);

            try
            {
                var identity = await apiClient
                    .GetServerIdentityAsync(linkedCts.Token)
                    .ConfigureAwait(false);
                if (!string.Equals(
                        identity.ApiVersion,
                        RequiredApiVersion,
                        StringComparison.Ordinal))
                {
                    throw new InvalidOperationException(
                        $"接続先 OtomeKairo API は {identity.ApiVersion} です。本ソフトは {RequiredApiVersion} しか対応していません。");
                }

                if (!string.IsNullOrWhiteSpace(accessToken))
                {
                    try
                    {
                        var status = await apiClient
                            .GetOtomeKairoStatusAsync(linkedCts.Token)
                            .ConfigureAwait(false);
                        return new OtomeKairoConnectionResult(
                            connectionMode,
                            normalizedServerUrl,
                            accessToken,
                            status.GetLocalAudioSupported());
                    }
                    catch (OtomeKairoApiException ex) when (
                        ex.ErrorCode == "invalid_token" ||
                        ex.ErrorCode == "bootstrap_required")
                    {
                        // 保存済み資格が接続先で無効な場合はbootstrap面から取得し直す。
                    }
                }

                var acquired = await apiClient
                    .AcquireConsoleAccessTokenAsync(linkedCts.Token)
                    .ConfigureAwait(false);
                accessToken = acquired.ConsoleAccessToken.Trim();
                if (string.IsNullOrWhiteSpace(accessToken))
                {
                    throw new InvalidOperationException(
                        "OtomeKairoからconsole_access_tokenを取得できませんでした。");
                }

                apiClient.SetBearerToken(accessToken);
                var verifiedStatus = await apiClient
                    .GetOtomeKairoStatusAsync(linkedCts.Token)
                    .ConfigureAwait(false);
                return new OtomeKairoConnectionResult(
                    connectionMode,
                    normalizedServerUrl,
                    accessToken,
                    verifiedStatus.GetLocalAudioSupported());
            }
            catch (OperationCanceledException ex) when (
                timeoutCts.IsCancellationRequested && !cancellationToken.IsCancellationRequested)
            {
                throw new TimeoutException(
                    $"OtomeKairoへの接続が5秒以内に完了しませんでした。({normalizedServerUrl})",
                    ex);
            }
        }

        public static int ExtractLocalPort(string serverUrl)
        {
            var normalized = NormalizeServerUrl(serverUrl);
            var uri = new Uri(normalized, UriKind.Absolute);
            if (!string.Equals(uri.Host, "127.0.0.1", StringComparison.OrdinalIgnoreCase))
            {
                throw new InvalidOperationException(
                    "ローカル起動モードのサーバーURLは https://127.0.0.1:<port> である必要があります。");
            }

            OtomeKairoProcessManager.ValidatePort(uri.Port);
            return uri.Port;
        }

        public static int ParseLocalPort(string? portText)
        {
            var trimmed = (portText ?? string.Empty).Trim();
            if (!int.TryParse(trimmed, NumberStyles.None, CultureInfo.InvariantCulture, out var port))
            {
                throw new InvalidOperationException("ポート番号には 1 ～ 65535 の整数を指定してください。");
            }

            OtomeKairoProcessManager.ValidatePort(port);
            return port;
        }

        public static string NormalizeServerUrl(string? serverUrl)
        {
            var normalized = (serverUrl ?? string.Empty).Trim().TrimEnd('/');
            if (!Uri.TryCreate(normalized, UriKind.Absolute, out var uri)
                || uri.Scheme != Uri.UriSchemeHttps
                || string.IsNullOrWhiteSpace(uri.Host)
                || !string.IsNullOrEmpty(uri.UserInfo)
                || (uri.AbsolutePath != "/" && !string.IsNullOrEmpty(uri.AbsolutePath))
                || !string.IsNullOrEmpty(uri.Query)
                || !string.IsNullOrEmpty(uri.Fragment))
            {
                throw new InvalidOperationException(
                    "OtomeKairoのサーバーURLには https://<host>:<port> の形式を指定してください。");
            }

            // localhost は IPv6 (::1) を先に解決することが多く、
            // OtomeKairo が 127.0.0.1 のみ待ち受けていると接続がハングしてタイムアウトする。
            if (string.Equals(uri.Host, "localhost", StringComparison.OrdinalIgnoreCase))
            {
                var portPart = uri.IsDefaultPort ? string.Empty : $":{uri.Port}";
                return $"https://127.0.0.1{portPart}";
            }

            return uri.GetLeftPart(UriPartial.Authority);
        }

        private static string? TryNormalizeServerUrl(string? serverUrl)
        {
            try
            {
                return NormalizeServerUrl(serverUrl);
            }
            catch (InvalidOperationException)
            {
                return null;
            }
        }
    }
}
