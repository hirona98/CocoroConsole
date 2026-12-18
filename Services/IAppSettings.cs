using CocoroConsole.Communication;
using CocoroConsole.Models.OtomeKairoApi;
using System.Collections.Generic;

namespace CocoroConsole.Services
{
    /// <summary>
    /// OtomeKairo への接続方式。
    /// </summary>
    public enum OtomeKairoConnectionMode
    {
        Local,
        Remote,
    }

    /// <summary>
    /// アプリケーション設定のインターフェース。
    /// 実行時の通常設定は OtomeKairo の文書をそのまま持つ。
    /// </summary>
    public interface IAppSettings
    {
        OtomeKairoConnectionMode ConnectionMode { get; set; }

        bool HasValidConnectionConfig { get; }

        string? ConnectionConfigError { get; }

        string ServerUrl { get; set; }

        List<string> ServerUrlHistory { get; }

        int CocoroConsolePort { get; set; }

        int CocoroShellPort { get; set; }

        string ClientId { get; set; }

        List<OtomeKairoPersonDefinition> Persons { get; set; }

        string OtomeKairoBearerToken { get; set; }

        bool UnityEditorMode { get; }
        string? EditorConfigId { get; set; }
        bool EditorReady { get; set; }

        string ShellSessionToken { get; set; }

        OtomeKairoConsoleClientSettings ConsoleClient { get; set; }

        OtomeKairoCurrentSettings CurrentSettings { get; set; }

        OtomeKairoAvatarSpeechEditorState AvatarSpeech { get; set; }

        bool IsLoaded { get; set; }

        bool HasRemoteSettings { get; }

        bool IsLocalAudioSupported { get; set; }

        void SaveVerifiedConnection(
            OtomeKairoConnectionMode connectionMode,
            string serverUrl,
            string consoleAccessToken);

        ShellRuntimeConfig BuildShellRuntimeConfig();

        void ApplyRemoteSettings(
            OtomeKairoConsoleClientSettings consoleSettings,
            OtomeKairoCurrentSettings currentSettings,
            IReadOnlyList<OtomeKairoPersonDefinition> persons,
            OtomeKairoAvatarSpeechEditorState avatarSpeech);

        void UpdatePersons(
            IReadOnlyList<OtomeKairoPersonDefinition> persons,
            string? preferredPersonRef = null);

        void PrepareConsoleClientForSave();

        void PrepareAvatarSpeechForSave();

        void LoadSettings();

        void LoadAppSettings();

        void SaveAppSettings();

        void SaveSettings();

        string UserDataDirectory { get; }

        string GetOtomeKairoBaseUrl();

        string GetOtomeKairoWebSocketBaseUrl();

        OtomeKairoAvatarSpeechDefinition? GetCurrentAvatar();

        OtomeKairoConsoleAvatarPresentation? GetCurrentAvatarPresentation();

        OtomeKairoAvatarSpeechDefinition CreateAvatarFromDefaults(string displayName);

        OtomeKairoConsoleWindowPlacement? GetWindowPlacement(string windowKey);

        void SetWindowPlacement(string windowKey, double left, double top);
    }
}
