using CocoroConsole.Models.OtomeKairoApi;
using System;
using System.Collections.Generic;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Threading;
using System.Threading.Tasks;

namespace CocoroConsole.Services
{
    /// <summary>
    /// otomekairo の HTTP API クライアント。
    /// </summary>
    public class OtomeKairoApiClient : IDisposable
    {
        private static readonly TimeSpan DefaultRequestTimeout = TimeSpan.FromMinutes(3);
        private readonly HttpClient _httpClient;
        private readonly string _baseUrl;
        private readonly JsonSerializerOptions _serializerOptions;
        private bool _disposed;

        public OtomeKairoApiClient(string baseUrl, string bearerToken, HttpMessageHandler? handler = null)
        {
            if (string.IsNullOrWhiteSpace(baseUrl))
            {
                throw new ArgumentException("baseUrlを指定してください", nameof(baseUrl));
            }

            _baseUrl = baseUrl.TrimEnd('/');
            if (handler == null)
            {
                handler = new HttpClientHandler
                {
                    ServerCertificateCustomValidationCallback = (_, _, _, _) => true,
                };
            }

            _httpClient = new HttpClient(handler)
            {
                Timeout = Timeout.InfiniteTimeSpan,
            };
            if (!string.IsNullOrWhiteSpace(bearerToken))
            {
                _httpClient.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", bearerToken);
            }
            _httpClient.DefaultRequestHeaders.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));

            _serializerOptions = new JsonSerializerOptions
            {
                PropertyNameCaseInsensitive = true,
                DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
            };
        }

        public void SetBearerToken(string bearerToken)
        {
            ThrowIfDisposed();

            _httpClient.DefaultRequestHeaders.Authorization = string.IsNullOrWhiteSpace(bearerToken)
                ? null
                : new AuthenticationHeaderValue("Bearer", bearerToken.Trim());
        }

        public Task<OtomeKairoServerIdentityResponse> GetServerIdentityAsync(
            CancellationToken cancellationToken = default)
        {
            ThrowIfDisposed();
            return SendOtomeKairoAsync<OtomeKairoServerIdentityResponse>(
                HttpMethod.Get,
                "/api/bootstrap/server-identity",
                null,
                cancellationToken);
        }

        public Task<OtomeKairoAcquireConsoleAccessTokenResponse> AcquireConsoleAccessTokenAsync(
            CancellationToken cancellationToken = default)
        {
            ThrowIfDisposed();
            return SendOtomeKairoAsync<OtomeKairoAcquireConsoleAccessTokenResponse>(
                HttpMethod.Post,
                "/api/bootstrap/acquire-console-access-token",
                new { },
                cancellationToken);
        }

        public Task<OtomeKairoStatusResponse> GetOtomeKairoStatusAsync(CancellationToken cancellationToken = default)
        {
            ThrowIfDisposed();
            return SendOtomeKairoAsync<OtomeKairoStatusResponse>(HttpMethod.Get, "/api/status", null, cancellationToken);
        }

        public Task<OtomeKairoConversationResponse> SendConversationAsync(OtomeKairoConversationRequest request, CancellationToken cancellationToken = default)
        {
            ThrowIfDisposed();
            return SendOtomeKairoAsync<OtomeKairoConversationResponse>(HttpMethod.Post, "/api/conversation", request, cancellationToken);
        }

        public Task<OtomeKairoConfigResponse> GetOtomeKairoConfigAsync(CancellationToken cancellationToken = default)
        {
            ThrowIfDisposed();
            return SendOtomeKairoAsync<OtomeKairoConfigResponse>(HttpMethod.Get, "/api/config", null, cancellationToken);
        }

        public Task<OtomeKairoAvatarSpeechEditorState> GetAvatarSpeechEditorStateAsync(
            CancellationToken cancellationToken = default)
        {
            ThrowIfDisposed();
            return SendOtomeKairoAsync<OtomeKairoAvatarSpeechEditorState>(
                HttpMethod.Get,
                "/api/config/avatar-speech/editor-state",
                null,
                cancellationToken);
        }

        public Task<OtomeKairoAvatarSpeechEditorState> ReplaceAvatarSpeechEditorStateAsync(
            OtomeKairoAvatarSpeechEditorState request,
            CancellationToken cancellationToken = default)
        {
            ThrowIfDisposed();
            return SendOtomeKairoAsync<OtomeKairoAvatarSpeechEditorState>(
                HttpMethod.Put,
                "/api/config/avatar-speech/editor-state",
                request,
                cancellationToken);
        }

        public Task<OtomeKairoSttEnabledState> GetSttEnabledAsync(
            CancellationToken cancellationToken = default)
        {
            ThrowIfDisposed();
            return SendOtomeKairoAsync<OtomeKairoSttEnabledState>(
                HttpMethod.Get,
                "/api/audio/stt-enabled",
                null,
                cancellationToken);
        }

        public Task<OtomeKairoSttEnabledState> ReplaceSttEnabledAsync(
            bool enabled,
            CancellationToken cancellationToken = default)
        {
            ThrowIfDisposed();
            return SendOtomeKairoAsync<OtomeKairoSttEnabledState>(
                HttpMethod.Put,
                "/api/audio/stt-enabled",
                new OtomeKairoSttEnabledRequest { Enabled = enabled },
                cancellationToken);
        }

        public Task<OtomeKairoTtsEnabledState> GetTtsEnabledAsync(
            CancellationToken cancellationToken = default)
        {
            ThrowIfDisposed();
            return SendOtomeKairoAsync<OtomeKairoTtsEnabledState>(
                HttpMethod.Get,
                "/api/audio/tts-enabled",
                null,
                cancellationToken);
        }

        public Task<OtomeKairoTtsEnabledState> ReplaceTtsEnabledAsync(
            bool enabled,
            CancellationToken cancellationToken = default)
        {
            ThrowIfDisposed();
            return SendOtomeKairoAsync<OtomeKairoTtsEnabledState>(
                HttpMethod.Put,
                "/api/audio/tts-enabled",
                new OtomeKairoTtsEnabledRequest { Enabled = enabled },
                cancellationToken);
        }

        public Task<OtomeKairoConsoleClientEditorState> ConnectConsoleClientAsync(
            string clientId,
            CancellationToken cancellationToken = default)
        {
            ThrowIfDisposed();
            var path = BuildConfigResourcePath("/api/config/console-clients", clientId) + "/connect";
            return SendOtomeKairoAsync<OtomeKairoConsoleClientEditorState>(
                HttpMethod.Post,
                path,
                new { },
                cancellationToken);
        }

        public Task<OtomeKairoConsoleClientEditorState> GetConsoleClientEditorStateAsync(
            string clientId,
            CancellationToken cancellationToken = default)
        {
            ThrowIfDisposed();
            var path = BuildConfigResourcePath("/api/config/console-clients", clientId) + "/editor-state";
            return SendOtomeKairoAsync<OtomeKairoConsoleClientEditorState>(
                HttpMethod.Get,
                path,
                null,
                cancellationToken);
        }

        public Task<OtomeKairoConsoleClientEditorState> ReplaceConsoleClientEditorStateAsync(
            string clientId,
            OtomeKairoConsoleClientSettings request,
            CancellationToken cancellationToken = default)
        {
            ThrowIfDisposed();
            var path = BuildConfigResourcePath("/api/config/console-clients", clientId) + "/editor-state";
            return SendOtomeKairoAsync<OtomeKairoConsoleClientEditorState>(
                HttpMethod.Put,
                path,
                request,
                cancellationToken);
        }

        public Task<OtomeKairoConsoleClientEditorState> PatchConsoleClientProcessSettingsAsync(
            string clientId,
            OtomeKairoConsoleProcessSettings process,
            CancellationToken cancellationToken = default)
        {
            ThrowIfDisposed();
            var path = BuildConfigResourcePath("/api/config/console-clients", clientId);
            return SendOtomeKairoAsync<OtomeKairoConsoleClientEditorState>(
                HttpMethod.Patch, path, new { process }, cancellationToken);
        }

        public Task<OtomeKairoAudioInputDevicesResponse> GetAudioInputDevicesAsync(
            CancellationToken cancellationToken = default)
        {
            ThrowIfDisposed();
            return SendOtomeKairoAsync<OtomeKairoAudioInputDevicesResponse>(
                HttpMethod.Get,
                "/api/audio/input-devices",
                null,
                cancellationToken);
        }

        public Task<OtomeKairoAudioInputState> GetAudioInputStateAsync(
            CancellationToken cancellationToken = default)
        {
            ThrowIfDisposed();
            return SendOtomeKairoAsync<OtomeKairoAudioInputState>(
                HttpMethod.Get,
                "/api/audio/input-state",
                null,
                cancellationToken);
        }

        public Task<OtomeKairoAudioOutputDevicesResponse> GetAudioOutputDevicesAsync(
            CancellationToken cancellationToken = default)
        {
            ThrowIfDisposed();
            return SendOtomeKairoAsync<OtomeKairoAudioOutputDevicesResponse>(
                HttpMethod.Get,
                "/api/audio/output-devices",
                null,
                cancellationToken);
        }

        public Task<OtomeKairoPersonsResponse> GetPersonsAsync(
            CancellationToken cancellationToken = default)
        {
            ThrowIfDisposed();
            return SendOtomeKairoAsync<OtomeKairoPersonsResponse>(
                HttpMethod.Get,
                "/api/persons",
                null,
                cancellationToken);
        }

        public Task<OtomeKairoPersonDefinition> CreatePersonAsync(
            string displayName,
            CancellationToken cancellationToken = default)
        {
            ThrowIfDisposed();
            if (string.IsNullOrWhiteSpace(displayName))
            {
                throw new ArgumentException("対話人物の名前を指定してください", nameof(displayName));
            }

            return SendOtomeKairoAsync<OtomeKairoPersonDefinition>(
                HttpMethod.Post,
                "/api/persons",
                new OtomeKairoPersonDisplayNameRequest
                {
                    DisplayName = displayName.Trim(),
                },
                cancellationToken);
        }

        public Task<OtomeKairoPersonDefinition> UpdatePersonAsync(
            string personRef,
            string displayName,
            CancellationToken cancellationToken = default)
        {
            ThrowIfDisposed();
            if (string.IsNullOrWhiteSpace(displayName))
            {
                throw new ArgumentException("対話人物の名前を指定してください", nameof(displayName));
            }

            var path = BuildPersonResourcePath(personRef);
            return SendOtomeKairoAsync<OtomeKairoPersonDefinition>(
                HttpMethod.Put,
                path,
                new OtomeKairoPersonDisplayNameRequest
                {
                    DisplayName = displayName.Trim(),
                },
                cancellationToken);
        }

        public Task<OtomeKairoPersonDefinition> DeletePersonAsync(
            string personRef,
            CancellationToken cancellationToken = default)
        {
            ThrowIfDisposed();
            var path = BuildPersonResourcePath(personRef);
            return SendOtomeKairoAsync<OtomeKairoPersonDefinition>(
                HttpMethod.Delete,
                path,
                null,
                cancellationToken);
        }

        public Task<OtomeKairoPersonDefinition> UnregisterPersonVoiceAsync(
            string personRef,
            CancellationToken cancellationToken = default)
        {
            ThrowIfDisposed();
            var path = BuildPersonResourcePath(personRef) + "/voice-registration";
            return SendOtomeKairoAsync<OtomeKairoPersonDefinition>(
                HttpMethod.Delete,
                path,
                null,
                cancellationToken);
        }

        public Task<OtomeKairoMergePersonsResponse> MergePersonsAsync(
            OtomeKairoMergePersonsRequest request,
            CancellationToken cancellationToken = default)
        {
            ThrowIfDisposed();
            return SendOtomeKairoAsync<OtomeKairoMergePersonsResponse>(
                HttpMethod.Post,
                "/api/persons/merge",
                request,
                cancellationToken);
        }

        public Task<OtomeKairoSpeakerEnrollment> StartSpeakerEnrollmentAsync(
            OtomeKairoSpeakerEnrollmentRequest request,
            CancellationToken cancellationToken = default)
        {
            ThrowIfDisposed();
            return SendOtomeKairoAsync<OtomeKairoSpeakerEnrollment>(
                HttpMethod.Post,
                "/api/audio/speaker-enrollments",
                request,
                cancellationToken);
        }

        public Task<OtomeKairoSpeakerEnrollment> CancelSpeakerEnrollmentAsync(
            string enrollmentId,
            CancellationToken cancellationToken = default)
        {
            ThrowIfDisposed();
            var path = BuildAudioResourcePath("/api/audio/speaker-enrollments", enrollmentId);
            return SendOtomeKairoAsync<OtomeKairoSpeakerEnrollment>(
                HttpMethod.Delete,
                path,
                null,
                cancellationToken);
        }

        public Task<OtomeKairoConfigResponse> PatchCurrentConfigAsync(OtomeKairoCurrentSettingsPatch request, CancellationToken cancellationToken = default)
        {
            ThrowIfDisposed();
            return SendOtomeKairoAsync<OtomeKairoConfigResponse>(new HttpMethod("PATCH"), "/api/config/current", request, cancellationToken);
        }

        public Task PatchVisionCaptureStateAsync(
            string visionSourceId,
            bool paused,
            CancellationToken cancellationToken = default)
        {
            ThrowIfDisposed();
            if (string.IsNullOrWhiteSpace(visionSourceId))
            {
                throw new ArgumentException("visionSourceIdを指定してください", nameof(visionSourceId));
            }

            return SendOkAsync(
                new HttpMethod("PATCH"),
                "/api/capabilities/vision.capture/state",
                new { paused, vision_source_id = visionSourceId.Trim() },
                cancellationToken);
        }

        public Task SendCapabilityResultAsync(OtomeKairoCapabilityResultRequest request, CancellationToken cancellationToken = default)
        {
            ThrowIfDisposed();
            return SendOkAsync(HttpMethod.Post, "/api/capability/result", request, cancellationToken);
        }

        public Task<OtomeKairoCycleSummariesResponse> GetCycleSummariesAsync(int limit = 50, CancellationToken cancellationToken = default)
        {
            ThrowIfDisposed();
            var normalizedLimit = limit > 0 ? limit : 50;
            return SendOtomeKairoAsync<OtomeKairoCycleSummariesResponse>(
                HttpMethod.Get,
                $"/api/inspection/cycle-summaries?limit={normalizedLimit}",
                null,
                cancellationToken);
        }

        public Task<OtomeKairoCurrentStateSnapshot> GetCurrentStateInspectionAsync(CancellationToken cancellationToken = default)
        {
            ThrowIfDisposed();
            return SendOtomeKairoAsync<OtomeKairoCurrentStateSnapshot>(
                HttpMethod.Get,
                "/api/inspection/current-state",
                null,
                cancellationToken);
        }

        public Task<OtomeKairoAutonomousRunsResponse> GetAutonomousRunsAsync(CancellationToken cancellationToken = default)
        {
            ThrowIfDisposed();
            return SendOtomeKairoAsync<OtomeKairoAutonomousRunsResponse>(
                HttpMethod.Get,
                "/api/autonomous-runs",
                null,
                cancellationToken);
        }

        public Task<OtomeKairoCycleTrace> GetCycleTraceAsync(string cycleId, CancellationToken cancellationToken = default)
        {
            ThrowIfDisposed();
            if (string.IsNullOrWhiteSpace(cycleId))
            {
                throw new ArgumentException("cycleIdを指定してください", nameof(cycleId));
            }

            return SendOtomeKairoAsync<OtomeKairoCycleTrace>(
                HttpMethod.Get,
                $"/api/inspection/cycles/{cycleId.Trim()}",
                null,
                cancellationToken);
        }

        public Task<OtomeKairoCycleCognitiveContext> GetCycleCognitiveContextAsync(string cycleId, CancellationToken cancellationToken = default)
        {
            ThrowIfDisposed();
            if (string.IsNullOrWhiteSpace(cycleId))
            {
                throw new ArgumentException("cycleIdを指定してください", nameof(cycleId));
            }

            return SendOtomeKairoAsync<OtomeKairoCycleCognitiveContext>(
                HttpMethod.Get,
                $"/api/inspection/cycles/{cycleId.Trim()}/cognitive-context",
                null,
                cancellationToken);
        }

        private async Task<T> SendOtomeKairoAsync<T>(
            HttpMethod method,
            string path,
            object? payload,
            CancellationToken cancellationToken,
            TimeSpan? requestTimeout = null)
        {
            var url = BuildUrl(path);
            using var request = new HttpRequestMessage(method, url);
            if (payload != null)
            {
                request.Content = CreateJsonContent(payload);
            }
            using var timeoutCts = new CancellationTokenSource(requestTimeout ?? DefaultRequestTimeout);
            using var linkedCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, timeoutCts.Token);

            try
            {
                using var response = await _httpClient.SendAsync(request, linkedCts.Token).ConfigureAwait(false);
                var responseBody = await response.Content.ReadAsStringAsync(linkedCts.Token).ConfigureAwait(false);

                if (!response.IsSuccessStatusCode)
                {
                    var errorEnvelope = JsonSerializer.Deserialize<OtomeKairoErrorEnvelope>(responseBody, _serializerOptions);
                    var errorCode = errorEnvelope?.Error?.Code;
                    var errorMessage = errorEnvelope?.Error?.Message
                        ?? $"OtomeKairo APIエラー: {(int)response.StatusCode} {response.ReasonPhrase}";
                    throw new OtomeKairoApiException((int)response.StatusCode, errorCode, errorMessage);
                }

                var successEnvelope = JsonSerializer.Deserialize<OtomeKairoSuccessEnvelope<T>>(responseBody, _serializerOptions);
                if (successEnvelope == null || !successEnvelope.Ok || successEnvelope.Data == null)
                {
                    throw new InvalidOperationException("OtomeKairo APIレスポンスの解析に失敗しました");
                }

                return successEnvelope.Data;
            }
            catch (TaskCanceledException ex)
            {
                if (cancellationToken.IsCancellationRequested)
                {
                    throw new OperationCanceledException("OtomeKairo APIリクエストがキャンセルされました", ex, cancellationToken);
                }
                throw new TimeoutException("OtomeKairo APIリクエストがタイムアウトしました", ex);
            }
            catch (OtomeKairoApiException)
            {
                throw;
            }
            catch (HttpRequestException ex)
            {
                throw new InvalidOperationException($"OtomeKairo API通信に失敗しました: {ex.Message}", ex);
            }
            catch (Exception ex)
            {
                throw new InvalidOperationException($"OtomeKairo API通信に失敗しました: {ex.Message}", ex);
            }
        }

        private async Task SendOkAsync(HttpMethod method, string path, object? payload, CancellationToken cancellationToken)
        {
            var url = BuildUrl(path);
            using var request = new HttpRequestMessage(method, url);
            if (payload != null)
            {
                request.Content = CreateJsonContent(payload);
            }
            using var timeoutCts = new CancellationTokenSource(DefaultRequestTimeout);
            using var linkedCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, timeoutCts.Token);

            try
            {
                using var response = await _httpClient.SendAsync(request, linkedCts.Token).ConfigureAwait(false);
                var responseBody = await response.Content.ReadAsStringAsync(linkedCts.Token).ConfigureAwait(false);

                if (!response.IsSuccessStatusCode)
                {
                    var errorEnvelope = JsonSerializer.Deserialize<OtomeKairoErrorEnvelope>(responseBody, _serializerOptions);
                    var errorCode = errorEnvelope?.Error?.Code;
                    var errorMessage = errorEnvelope?.Error?.Message
                        ?? $"OtomeKairo APIエラー: {(int)response.StatusCode} {response.ReasonPhrase}";
                    throw new OtomeKairoApiException((int)response.StatusCode, errorCode, errorMessage);
                }

                var successEnvelope = JsonSerializer.Deserialize<OtomeKairoSuccessEnvelope<JsonElement>>(responseBody, _serializerOptions);
                if (successEnvelope == null || !successEnvelope.Ok)
                {
                    throw new InvalidOperationException("OtomeKairo APIレスポンスの解析に失敗しました");
                }
            }
            catch (TaskCanceledException ex)
            {
                if (cancellationToken.IsCancellationRequested)
                {
                    throw new OperationCanceledException("OtomeKairo APIリクエストがキャンセルされました", ex, cancellationToken);
                }
                throw new TimeoutException("OtomeKairo APIリクエストがタイムアウトしました", ex);
            }
            catch (OtomeKairoApiException)
            {
                throw;
            }
            catch (HttpRequestException ex)
            {
                throw new InvalidOperationException($"OtomeKairo API通信に失敗しました: {ex.Message}", ex);
            }
            catch (Exception ex)
            {
                throw new InvalidOperationException($"OtomeKairo API通信に失敗しました: {ex.Message}", ex);
            }
        }

        private StringContent CreateJsonContent(object payload)
        {
            var json = JsonSerializer.Serialize(payload, _serializerOptions);
            return new StringContent(json, Encoding.UTF8, "application/json");
        }

        private string BuildUrl(string path)
        {
            return $"{_baseUrl}/{path.TrimStart('/')}";
        }

        private static string BuildConfigResourcePath(string collectionPath, string resourceId)
        {
            // OtomeKairo の設定 ID は `memory_set:default` のように `:` を含み、
            // サーバーは最終 path segment をそのまま比較するためここでは URL エンコードしない。
            return $"{collectionPath}/{resourceId}";
        }

        private static string BuildAudioResourcePath(string collectionPath, string resourceId)
        {
            if (string.IsNullOrWhiteSpace(resourceId))
            {
                throw new ArgumentException("音声資源IDを指定してください", nameof(resourceId));
            }

            return $"{collectionPath}/{Uri.EscapeDataString(resourceId.Trim())}";
        }

        private static string BuildPersonResourcePath(string personRef)
        {
            if (string.IsNullOrWhiteSpace(personRef))
            {
                throw new ArgumentException("人物参照IDを指定してください", nameof(personRef));
            }

            return $"/api/persons/{Uri.EscapeDataString(personRef.Trim())}";
        }

        public void Dispose()
        {
            if (_disposed)
            {
                return;
            }

            _disposed = true;
            _httpClient.Dispose();
        }

        private void ThrowIfDisposed()
        {
            if (_disposed)
            {
                throw new ObjectDisposedException(nameof(OtomeKairoApiClient));
            }
        }
    }

    public class OtomeKairoApiException : Exception
    {
        public int StatusCode { get; }
        public string? ErrorCode { get; }

        public OtomeKairoApiException(int statusCode, string? errorCode, string message)
            : base(message)
        {
            StatusCode = statusCode;
            ErrorCode = errorCode;
        }
    }

    internal class OtomeKairoSuccessEnvelope<T>
    {
        [JsonPropertyName("ok")]
        public bool Ok { get; set; }

        [JsonPropertyName("data")]
        public T? Data { get; set; }
    }

    internal class OtomeKairoErrorEnvelope
    {
        [JsonPropertyName("ok")]
        public bool Ok { get; set; }

        [JsonPropertyName("error")]
        public OtomeKairoErrorBody? Error { get; set; }
    }

    internal class OtomeKairoErrorBody
    {
        [JsonPropertyName("code")]
        public string? Code { get; set; }

        [JsonPropertyName("message")]
        public string? Message { get; set; }
    }

    public class OtomeKairoServerIdentityResponse
    {
        [JsonPropertyName("server_id")]
        public string ServerId { get; set; } = string.Empty;

        [JsonPropertyName("server_display_name")]
        public string ServerDisplayName { get; set; } = string.Empty;

        [JsonPropertyName("api_version")]
        public string ApiVersion { get; set; } = string.Empty;
    }

    public class OtomeKairoAcquireConsoleAccessTokenResponse
    {
        [JsonPropertyName("console_access_token")]
        public string ConsoleAccessToken { get; set; } = string.Empty;
    }

    public class OtomeKairoStatusResponse
    {
        [JsonPropertyName("settings_snapshot")]
        public Dictionary<string, object?> SettingsSnapshot { get; set; } = new Dictionary<string, object?>();

        [JsonPropertyName("runtime_summary")]
        public Dictionary<string, object?> RuntimeSummary { get; set; } = new Dictionary<string, object?>();

        public bool GetLocalAudioSupported()
        {
            if (RuntimeSummary != null &&
                RuntimeSummary.TryGetValue("local_audio_supported", out var raw))
            {
                if (raw is bool boolValue)
                {
                    return boolValue;
                }
                if (raw is JsonElement element &&
                    (element.ValueKind == JsonValueKind.True || element.ValueKind == JsonValueKind.False))
                {
                    return element.GetBoolean();
                }
            }

            throw new InvalidOperationException(
                "OtomeKairo の status 応答に runtime_summary.local_audio_supported が含まれていません。");
        }
    }

    public class OtomeKairoConfigResponse
    {
        [JsonPropertyName("settings_snapshot")]
        public OtomeKairoCurrentSettings SettingsSnapshot { get; set; } = new OtomeKairoCurrentSettings();

        [JsonPropertyName("selected_persona")]
        public OtomeKairoPersonaDefinition SelectedPersona { get; set; } = new OtomeKairoPersonaDefinition();

        [JsonPropertyName("selected_memory_set")]
        public OtomeKairoMemorySetDefinition SelectedMemorySet { get; set; } = new OtomeKairoMemorySetDefinition();

        [JsonPropertyName("selected_model_preset")]
        public OtomeKairoModelPresetDefinition SelectedModelPreset { get; set; } = new OtomeKairoModelPresetDefinition();
    }

    public class OtomeKairoCurrentSettingsPatch
    {
        [JsonPropertyName("selected_persona_id")]
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public string? SelectedPersonaId { get; set; }

        [JsonPropertyName("selected_memory_set_id")]
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public string? SelectedMemorySetId { get; set; }

        [JsonPropertyName("selected_model_preset_id")]
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public string? SelectedModelPresetId { get; set; }

        [JsonPropertyName("thinking_speech_level")]
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public int? ThinkingSpeechLevel { get; set; }

        [JsonPropertyName("wake_policy")]
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public Dictionary<string, object?>? WakePolicy { get; set; }
    }

    public class OtomeKairoConversationRequest
    {
        [JsonPropertyName("message_id")]
        public string MessageId { get; set; } = string.Empty;

        [JsonPropertyName("text")]
        public string Text { get; set; } = string.Empty;

        [JsonPropertyName("images")]
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public List<string>? Images { get; set; }

        [JsonPropertyName("autonomous_run_action")]
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public OtomeKairoAutonomousRunAction? AutonomousRunAction { get; set; }

        [JsonPropertyName("interaction_context")]
        public OtomeKairoInteractionContext InteractionContext { get; set; } = new OtomeKairoInteractionContext();

        [JsonPropertyName("client_context")]
        public Dictionary<string, object?>? ClientContext { get; set; }
    }

    public class OtomeKairoAutonomousRunAction
    {
        [JsonPropertyName("kind")]
        public string Kind { get; set; } = string.Empty;
    }

    public class OtomeKairoInteractionContext
    {
        [JsonPropertyName("interaction_ref")]
        public string InteractionRef { get; set; } = string.Empty;

        [JsonPropertyName("speaker_ref")]
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public string? SpeakerRef { get; set; }

        [JsonPropertyName("participants")]
        public List<OtomeKairoInteractionParticipant> Participants { get; set; } = new List<OtomeKairoInteractionParticipant>();
    }

    public class OtomeKairoInteractionParticipant
    {
        [JsonPropertyName("person_ref")]
        public string PersonRef { get; set; } = string.Empty;

        [JsonPropertyName("display_name")]
        public string DisplayName { get; set; } = string.Empty;
    }

    public class OtomeKairoConversationResponse
    {
        [JsonPropertyName("cycle_id")]
        public string CycleId { get; set; } = string.Empty;

        [JsonPropertyName("interaction_ref")]
        public string InteractionRef { get; set; } = string.Empty;

        [JsonPropertyName("recipient_person_refs")]
        public List<string> RecipientPersonRefs { get; set; } = new List<string>();

        [JsonPropertyName("result_kind")]
        public string ResultKind { get; set; } = string.Empty;

        [JsonPropertyName("speech")]
        public OtomeKairoConversationSpeech? Speech { get; set; }

        [JsonPropertyName("capability_request")]
        public OtomeKairoCapabilityRequestSummary? CapabilityRequest { get; set; }
    }

    public class OtomeKairoConversationSpeech
    {
        [JsonPropertyName("text")]
        public string Text { get; set; } = string.Empty;

        [JsonPropertyName("persona_id")]
        public string PersonaId { get; set; } = string.Empty;

        [JsonPropertyName("persona_display_name")]
        public string PersonaDisplayName { get; set; } = string.Empty;
    }

    public class OtomeKairoCapabilityRequestSummary
    {
        [JsonPropertyName("request_id")]
        public string RequestId { get; set; } = string.Empty;

        [JsonPropertyName("capability_id")]
        public string CapabilityId { get; set; } = string.Empty;

        [JsonPropertyName("status")]
        public string Status { get; set; } = string.Empty;

        [JsonPropertyName("timeout_ms")]
        public int TimeoutMs { get; set; }
    }

    public class VisionClientContext
    {
        [JsonPropertyName("vision_source_id")]
        public string? VisionSourceId { get; set; }

        [JsonPropertyName("source_kind")]
        public string? SourceKind { get; set; }

        [JsonPropertyName("source_label")]
        public string? SourceLabel { get; set; }

        [JsonPropertyName("active_app")]
        public string? ActiveApp { get; set; }

        [JsonPropertyName("window_title")]
        public string? WindowTitle { get; set; }

        [JsonPropertyName("locale")]
        public string? Locale { get; set; }
    }

    public class VisionCaptureCapabilityResult
    {
        [JsonPropertyName("captured_at")]
        [JsonIgnore(Condition = JsonIgnoreCondition.Never)]
        public string? CapturedAt { get; set; }

        [JsonPropertyName("images")]
        public List<string> Images { get; set; } = new List<string>();

        [JsonPropertyName("client_context")]
        public VisionClientContext ClientContext { get; set; } = new VisionClientContext();

        [JsonPropertyName("error")]
        public string? Error { get; set; }
    }

    public class OtomeKairoCapabilityResultRequest
    {
        [JsonPropertyName("request_id")]
        public string RequestId { get; set; } = string.Empty;

        [JsonPropertyName("client_id")]
        public string ClientId { get; set; } = string.Empty;

        [JsonPropertyName("capability_id")]
        public string CapabilityId { get; set; } = string.Empty;

        [JsonPropertyName("result")]
        public VisionCaptureCapabilityResult Result { get; set; } = new VisionCaptureCapabilityResult();
    }
}
