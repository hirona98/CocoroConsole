using CocoroConsole.Communication;
using CocoroConsole.Controls;
using CocoroConsole.Models.OtomeKairoApi;
using CocoroConsole.Services;
using CocoroConsole.Utilities;
using System;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Threading;

namespace CocoroConsole.Windows
{
    // OtomeKairo に接続せず、Unity の表示とモーションだけを操作する。
    internal sealed class EditorControlWindow : Window
    {
        private readonly AppSettings _settings;
        private readonly CancellationTokenSource _lifetime = new();
        private readonly CocoroShellProcessManager _shell;
        private readonly CocoroConsoleApiServer _server;
        private readonly CocoroShellClient _client;
        private readonly DisplaySettingsControl _display;
        private readonly DispatcherTimer _timer = new() { Interval = TimeSpan.FromSeconds(1) };
        private readonly TextBlock _status = new() { VerticalAlignment = VerticalAlignment.Center };
        private readonly Button _play = new() { Content = "再生", IsEnabled = false };
        private readonly ComboBox _motions = new() { Width = 360, DisplayMemberPath = "DisplayName" };
        private readonly TextBox _model = new() { Width = 430, IsReadOnly = true };
        private readonly SemaphoreSlim _gate = new(1);
        private bool _closing;


        public EditorControlWindow(AppSettings settings)
        {
            Title = "表示・モーション確認（保存なし）  |  " + (settings.UnityEditorMode ? "Unity Editor" : "CocoroShell.exe");
            Width = 860;
            Height = 800;
            MinWidth = 780;
            MinHeight = 500;
            WindowStartupLocation = WindowStartupLocation.CenterScreen;
            _settings = settings;
            settings.ConsoleClient.Display = new()
                {
                    OutputTarget = "elf_mn1", AvatarWindowSize = 800,
                    MessageWindow = new() { MaxMessageCount = 3, MaxTotalCharacters = 300,
                        MinWindowSize = 200, MaxWindowSize = 600, FontSize = 14 }
                };
            settings.ClientId = "unity-editor";
            settings.CocoroConsolePort = 55600;
            settings.CocoroShellPort = 55605;
            settings.AvatarSpeech.SelectedAvatarId = "avatar:editor";
            settings.AvatarSpeech.Avatars.Add(new() { AvatarId = "avatar:editor", DisplayName = "Unity" });
            settings.ConsoleClient.AvatarPresentations.Add(new() { AvatarId = "avatar:editor", Model = "default" });
            using var file = typeof(EditorControlWindow).Assembly.GetManifestResourceStream("DefaultAnimationSettings.json")!;
            var source = JsonSerializer.Deserialize<ShellMotionSettings>(file)!.animationSettings.First();
            var set = new OtomeKairoConsoleAnimationSet
            {
                AnimationSetId = "editor", DisplayName = source.animeSetName,
                PostureChangeLoopCountStanding = source.postureChangeLoopCountStanding,
                PostureChangeLoopCountSittingFloor = source.postureChangeLoopCountSittingFloor,
                Animations = source.animations.Select(a => new OtomeKairoConsoleAnimation
                {
                    DisplayName = a.displayName, AnimationName = a.animationName,
                    AnimationType = a.animationType, Enabled = a.isEnabled
                }).ToList()
            };
            settings.ConsoleClient.Motion.AnimationSets.Add(set);
            settings.ConsoleClient.Motion.SelectedAnimationSetId = set.AnimationSetId;
            _shell = new(settings);
            _server = new(settings.CocoroConsolePort, settings, _ => Task.CompletedTask);
            _client = new(settings.CocoroShellPort, () => settings.ShellSessionToken);
            _display = new() { PreviewViewAsync = PreviewAsync };
            _model.Text = "default";
            _motions.ItemsSource = set.Animations;
            _motions.SelectedIndex = 0;
            void UpdateState()
            {
                _status.Text = settings.UnityEditorMode ? _shell.EditorStatus :
                    _shell.IsBusy ? _shell.Operation : _shell.Error ?? (_shell.IsRunning ? "起動中" : "停止中");
                _play.IsEnabled = _shell.IsRunning && !_shell.IsBusy;
            }
            UpdateState();
            _shell.StateChanged += (_, _) => UpdateState();
            _server.ControlCommandReceived += (_, command) =>
            {
                if (command.action is "shutdown" or "stop_shell") Dispatcher.InvokeAsync(Close);
            };
            var browse = new Button { Content = "VRMを選択" };
            browse.Click += (_, _) =>
            {
                var dialog = new Microsoft.Win32.OpenFileDialog { Filter = "VRM|*.vrm" };
                if (dialog.ShowDialog(this) == true) _model.Text = dialog.FileName;
            };
            var reset = new Button { Content = "同梱モデル" };
            reset.Click += (_, _) => _model.Text = "default";
            _play.Click += async (_, _) =>
            {
                if (_motions.SelectedItem is not OtomeKairoConsoleAnimation animation) return;
                try { await _client.SendAnimationCommandAsync(new() { animationName = animation.AnimationName }); }
                catch (Exception ex) { MessageBox.Show(this, ex.Message, "モーション再生エラー"); }
            };
            var apply = new Button { Content = "適用" };
            apply.Click += async (_, _) => await ApplyAsync();
            var cancel = new Button { Content = "変更を取り消す" };
            cancel.Click += async (_, _) =>
            {
                try
                {
                    await _display.FinishPreviewAsync(true);
                    _display.InitializeFromAppSettings();
                    _model.Text = settings.GetCurrentAvatarPresentation()!.Model;
                }
                catch (Exception ex) { MessageBox.Show(this, ex.Message); }
            };
            var panel = new DockPanel();
            void Row(Dock dock, params Control[] controls)
            {
                var row = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(14, 4, 14, 4) };
                foreach (var control in controls)
                {
                    control.Margin = new Thickness(5, 2, 5, 2);
                    control.Padding = new Thickness(10, 5, 10, 5);
                    row.Children.Add(control);
                }
                DockPanel.SetDock(row, dock);
                panel.Children.Add(row);
            }
            Row(Dock.Top, new Label { Content = "モデル" }, _model, browse, reset);
            Row(Dock.Top, new Label { Content = "動作" }, _motions, _play);
            Row(Dock.Bottom, apply, cancel, new ContentControl { Content = _status });
            panel.Children.Add(_display);
            Content = panel;
            _timer.Tick += async (_, _) =>
            {
                if (!settings.UnityEditorMode)
                {
                    _shell.RefreshState();
                    return;
                }
                await _shell.CheckEditorAsync();
                if (!_closing && _shell.NeedsEditorView)
                {
                    try { await PreviewAsync(settings.ConsoleClient.Display.ElfMn1); }
                    catch (Exception ex) { _status.Text = ex.Message; }
                }
            };
            Closing += async (_, e) =>
            {
                e.Cancel = true;
                if (_closing) return;
                _closing = true;
                _timer.Stop();
                IsEnabled = false;
                _lifetime.Cancel();
                try { await _display.FinishPreviewAsync(true); }
                catch (Exception ex) { System.Diagnostics.Debug.WriteLine(ex); }
                await _gate.WaitAsync();
                try
                {
                    await _shell.StopAsync(CancellationToken.None);
                    await _server.StopAsync();
                }
                catch (Exception ex) { MessageBox.Show(this, ex.Message, "終了エラー"); }
                finally
                {
                    _client.Dispose();
                    _server.Dispose();
                    _shell.Dispose();
                    _ = Application.Current.Dispatcher.InvokeAsync(() => Application.Current.Shutdown());
                }
            };
        }

        public async Task StartAsync()
        {
            CocoroShellProcessManager.PrepareSessionToken(_settings, true);
            await _gate.WaitAsync();
            try
            {
                await _server.StartAsync();
                _timer.Start();
                await _shell.ApplyAsync(true, _lifetime.Token);
            }
            catch (OperationCanceledException) when (_closing) { }
            catch (Exception ex)
            {
                MessageBox.Show(this, ex.Message, "表示の起動エラー");
                if (!_server.IsRunning) Close();
            }
            finally { _gate.Release(); }
        }

        private async Task<bool> PreviewAsync(ElfMn1View view)
        {
            await _gate.WaitAsync();
            try { return await _shell.PreviewElfMn1Async(view, CancellationToken.None); }
            finally { _gate.Release(); }
        }

        private async Task ApplyAsync()
        {
            try
            {
                await _display.FinishPreviewAsync(false);
                _display.SaveToSnapshot();
                var display = AppSettings.CloneDocument(_settings.ConsoleClient.Display);
                _display.ApplySnapshot(_display.GetSnapshot(), display);
                _settings.ConsoleClient.Display = display;
                _settings.GetCurrentAvatarPresentation()!.Model = _model.Text;
                _display.CommitView(display.ElfMn1);
                await _gate.WaitAsync();
                try { await _shell.ApplyAsync(true, _lifetime.Token); }
                finally { _gate.Release(); }
            }
            catch (OperationCanceledException) when (_closing) { }
            catch (Exception ex) { MessageBox.Show(this, ex.Message, "設定反映エラー"); }
        }
    }
}
