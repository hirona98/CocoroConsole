using CocoroConsole.Services;
using CocoroConsole.Utilities;
using CocoroConsole.Windows;
using System;
using System.Diagnostics;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Threading;
using Application = System.Windows.Application;
using MessageBox = System.Windows.MessageBox;
using NotifyIcon = System.Windows.Forms.NotifyIcon;

namespace CocoroConsole
{
    /// <summary>
    /// App.xaml の相互作用ロジック
    /// </summary>
    public partial class App : Application
    {
        private NotifyIcon? _notifyIcon;
        private SimpleProgressDialog? _startupProgressDialog;
        private ConnectionSettingsWindow? _connectionSettingsWindow;
        private bool _startupConnectionPending;
        private bool _showMainWindowRequested;

        internal OtomeKairoProcessManager OtomeKairoProcessManager { get; } = new();

        protected override async void OnStartup(StartupEventArgs e)
        {
            ShutdownMode = ShutdownMode.OnExplicitShutdown;
            _startupConnectionPending = true;

            // 未処理の例外ハンドラと OS シャットダウン時の後始末を登録
            AppDomain.CurrentDomain.UnhandledException += CurrentDomain_UnhandledException;
            Application.Current.DispatcherUnhandledException += Application_DispatcherUnhandledException;
            TaskScheduler.UnobservedTaskException += TaskScheduler_UnobservedTaskException;
            SessionEnding += Application_SessionEnding;

            var appSettings = AppSettings.Instance;
            var bootstrapper = new OtomeKairoConnectionBootstrapper();
            OtomeKairoConnectionResult? connectionResult = null;
            string? connectionError = null;

            if (e.Args.Contains("--connection-settings") ||
                System.Windows.Input.Keyboard.Modifiers.HasFlag(System.Windows.Input.ModifierKeys.Shift))
            {
                connectionError = appSettings.ConnectionConfigError;
            }
            else if (!appSettings.HasValidConnectionConfig)
            {
                connectionError = appSettings.ConnectionConfigError
                    ?? "接続設定（Connection.json）の読み込みに失敗しました。";
            }
            else if (appSettings.ConnectionMode == OtomeKairoConnectionMode.Local)
            {
                using var startupCts = new CancellationTokenSource();
                _startupProgressDialog = new SimpleProgressDialog("OtomeKairo を起動しています...");
                _startupProgressDialog.CancellationRequested += (_, _) => startupCts.Cancel();
                _startupProgressDialog.Show();

                try
                {
                    var localPort = OtomeKairoConnectionBootstrapper.ExtractLocalPort(appSettings.ServerUrl);
                    var localUrl = OtomeKairoProcessManager.BuildLocalServerUrl(localPort);
                    await OtomeKairoProcessManager.StartAsync(localPort, startupCts.Token);
                    _startupProgressDialog.UpdateMessage("OtomeKairo へ接続しています...");
                    connectionResult = await bootstrapper.ConnectAsync(
                        OtomeKairoConnectionMode.Local,
                        localUrl,
                        appSettings.ServerUrl,
                        appSettings.OtomeKairoBearerToken,
                        startupCts.Token);
                }
                catch (OperationCanceledException)
                {
                    await OtomeKairoProcessManager.StopAsync();
                    connectionError = "OtomeKairo の起動をキャンセルしました。";
                }
                catch (Exception ex)
                {
                    await OtomeKairoProcessManager.StopAsync();
                    connectionError = $"ローカルの OtomeKairo を起動または接続できません。{Environment.NewLine}{ex.Message}";
                }
                finally
                {
                    _startupProgressDialog?.CloseSilently();
                    _startupProgressDialog = null;
                }
            }
            else
            {
                try
                {
                    connectionResult = await bootstrapper.ConnectAsync(
                        OtomeKairoConnectionMode.Remote,
                        appSettings.ServerUrl,
                        appSettings.ServerUrl,
                        appSettings.OtomeKairoBearerToken);
                }
                catch (Exception ex)
                {
                    connectionError = $"保存済みの接続先へ接続できません。{Environment.NewLine}{ex.Message}";
                }
            }

            if (connectionResult == null)
            {
                _connectionSettingsWindow = new ConnectionSettingsWindow(
                    appSettings.ConnectionMode,
                    appSettings.ServerUrl,
                    appSettings.OtomeKairoBearerToken,
                    OtomeKairoProcessManager,
                    connectionError,
                    exitsApplicationOnClose: true);
                var dialogResult = _connectionSettingsWindow.ShowDialog();
                if (_connectionSettingsWindow.PreviewUnityEditor is bool useEditor)
                {
                    _connectionSettingsWindow = null;
                    appSettings.PreviewMode = true;
                    appSettings.UnityEditorMode = useEditor;
                    var preview = new CocoroConsole.Windows.EditorControlWindow(appSettings);
                    Current.MainWindow = preview;
                    _startupConnectionPending = false;
                    preview.Show();
                    await preview.StartAsync();
                    return;
                }
                connectionResult = _connectionSettingsWindow.ConnectionResult;
                _connectionSettingsWindow = null;

                if (dialogResult != true || connectionResult == null)
                {
                    await OtomeKairoProcessManager.StopAsync();
                    Shutdown();
                    return;
                }

                _showMainWindowRequested = true;
            }

            try
            {
                appSettings.IsLocalAudioSupported = connectionResult.LocalAudioSupported;
                appSettings.SaveVerifiedConnection(
                    connectionResult.ConnectionMode,
                    connectionResult.ServerUrl,
                    connectionResult.ConsoleAccessToken);
            }
            catch (Exception ex)
            {
                await OtomeKairoProcessManager.StopAsync();
                MessageBox.Show(
                    $"接続情報の保存に失敗しました: {ex.Message}",
                    "エラー",
                    MessageBoxButton.OK,
                    MessageBoxImage.Error);
                Shutdown();
                return;
            }

            // 接続確認後に通常機能を公開する。
            InitializeNotifyIcon();

            // メインウィンドウを作成するが、表示はしない
            MainWindow mainWindow = new MainWindow();
            Current.MainWindow = mainWindow; // MainWindowプロパティに明示的に設定
            _startupConnectionPending = false;

            // コマンドライン引数をチェックして、表示フラグがある場合のみ表示する
            bool showWindow = e.Args.Any(arg => arg.ToLower() == "/show" || arg.ToLower() == "-show");
            showWindow = showWindow || _showMainWindowRequested;

            // デバッグモードの場合は常に表示
#if DEBUG
            showWindow = true;
#endif

            if (showWindow)
            {
                mainWindow.Show();
                mainWindow.WindowState = WindowState.Normal;
                mainWindow.Activate();
            }
        }

        private void Application_SessionEnding(object sender, SessionEndingCancelEventArgs e)
        {
            OtomeKairoProcessManager.StopBlockingOnExit();
        }

        protected override void OnExit(ExitEventArgs e)
        {
            SessionEnding -= Application_SessionEnding;

            // システムトレイアイコンの解放
            _notifyIcon?.Dispose();

            // 所有するローカル OtomeKairo が未終了なら確実に停止する
            OtomeKairoProcessManager.StopBlockingOnExit();
            OtomeKairoProcessManager.Dispose();

            // アプリケーション終了時の処理
            try
            {
                // 設定を保存
                if (!AppSettings.Instance.PreviewMode) AppSettings.Instance.SaveSettings();
            }
            catch (Exception ex)
            {
                Console.WriteLine($"設定保存エラー: {ex.Message}");
            }

            base.OnExit(e);
        }

        /// <summary>
        /// システムトレイアイコンの初期化
        /// </summary>
        private void InitializeNotifyIcon()
        {
            try
            {
                _notifyIcon = new NotifyIcon
                {
                    Icon = System.Drawing.Icon.ExtractAssociatedIcon(Environment.ProcessPath!),
                    Visible = true,
                    Text = "CocoroAI"
                };

                // コンテキストメニューの作成
                var contextMenu = new System.Windows.Forms.ContextMenuStrip();

                // 表示メニュー項目
                var showMenuItem = new System.Windows.Forms.ToolStripMenuItem
                {
                    Text = "表示"
                };
                showMenuItem.Click += (s, e) => ShowMainWindow();
                contextMenu.Items.Add(showMenuItem);

                var openWebUiMenuItem = new System.Windows.Forms.ToolStripMenuItem
                {
                    Text = "OtomeKairo WebUI を開く"
                };
                openWebUiMenuItem.Click += (s, e) =>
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
                };
                contextMenu.Items.Add(openWebUiMenuItem);

                var connectionSettingsMenuItem = new System.Windows.Forms.ToolStripMenuItem
                {
                    Text = "接続先設定"
                };
                connectionSettingsMenuItem.Click += (s, e) =>
                {
                    Dispatcher.InvokeAsync(async () =>
                    {
                        if (Current.MainWindow is MainWindow mainWindow)
                        {
                            await mainWindow.OpenConnectionSettingsAsync();
                        }
                    });
                };
                contextMenu.Items.Add(connectionSettingsMenuItem);

                var factTraceMenuItem = new System.Windows.Forms.ToolStripMenuItem
                {
                    Text = "判断トレース表示"
                };
                factTraceMenuItem.Click += (s, e) =>
                {
                    ShowMainWindow();
                    if (Current.MainWindow is MainWindow mainWindow)
                    {
                        mainWindow.OpenJudgmentTraceViewer();
                    }
                };
                contextMenu.Items.Add(factTraceMenuItem);

                // 終了メニュー項目
                var exitMenuItem = new System.Windows.Forms.ToolStripMenuItem
                {
                    Text = "終了"
                };
                exitMenuItem.Click += async (s, e) => await PerformGracefulShutdownAsync();
                contextMenu.Items.Add(exitMenuItem);

                _notifyIcon.ContextMenuStrip = contextMenu;

                // アイコンをダブルクリックした時のイベント
                _notifyIcon.DoubleClick += (s, e) => ShowMainWindow();
            }
            catch (Exception ex)
            {
                Console.WriteLine($"システムトレイアイコンの初期化エラー: {ex.Message}");
            }
        }

        /// <summary>
        /// メインウィンドウを表示する
        /// </summary>
        internal void ShowMainWindow()
        {
            if (Current.MainWindow is CocoroConsole.Windows.EditorControlWindow editor)
            {
                editor.WindowState = WindowState.Normal;
                editor.Activate();
                return;
            }
            try
            {
                if (_startupConnectionPending)
                {
                    _showMainWindowRequested = true;
                    if (_startupProgressDialog != null)
                    {
                        _startupProgressDialog.WindowState = WindowState.Normal;
                        _startupProgressDialog.Activate();
                    }
                    else if (_connectionSettingsWindow != null)
                    {
                        _connectionSettingsWindow.WindowState = WindowState.Normal;
                        _connectionSettingsWindow.Activate();
                    }
                    return;
                }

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

                // メインウィンドウを取得（Applicationのウィンドウコレクションから探す）
                Window? mainWindow = null;

                foreach (Window window in Application.Current.Windows)
                {
                    if (window is MainWindow)
                    {
                        mainWindow = window;
                        break;
                    }
                }

                if (mainWindow != null)
                {
                    // ウィンドウを表示
                    mainWindow.Show();
                    mainWindow.WindowState = WindowState.Normal;
                    mainWindow.Activate();
                    mainWindow.Topmost = true;
                    mainWindow.Topmost = false;
                    mainWindow.Focus();
                }
                else
                {
                    // メインウィンドウが見つからない場合は新しく作成して表示
                    mainWindow = new MainWindow();
                    mainWindow.Show();
                }
            }
            catch (Exception ex)
            {
                Console.WriteLine($"ウィンドウ表示エラー: {ex.Message}");
            }
        }

        /// <summary>
        /// 通常スレッドでの未処理例外ハンドラ
        /// </summary>
        private void CurrentDomain_UnhandledException(object sender, UnhandledExceptionEventArgs e)
        {
            ShowFatalError(e.ExceptionObject as Exception, "未処理の例外が発生しました");
        }

        /// <summary>
        /// UIスレッドでの未処理例外ハンドラ
        /// </summary>
        private void Application_DispatcherUnhandledException(object sender, DispatcherUnhandledExceptionEventArgs e)
        {
            // エラーをユーザーに表示
            MessageBox.Show($"エラーが発生しました: {e.Exception.Message}",
                "エラー", MessageBoxButton.OK, MessageBoxImage.Error);

            // 例外を処理済みとしてマーク（アプリケーションを継続）
            e.Handled = true;
        }

        /// <summary>
        /// 未監視のタスク例外ハンドラ
        /// </summary>
        private void TaskScheduler_UnobservedTaskException(object? sender, UnobservedTaskExceptionEventArgs e)
        {
            e.SetObserved(); // 例外を監視済みとしてマーク
        }

        /// <summary>
        /// 致命的エラーを表示し、アプリケーションを終了
        /// </summary>
        private void ShowFatalError(Exception? ex, string message)
        {
            try
            {
                string errorMessage = ex != null ? ex.Message : "不明なエラー";
                MessageBox.Show($"致命的なエラー: {errorMessage}\n\nアプリケーションを終了します。",
                    "エラー", MessageBoxButton.OK, MessageBoxImage.Error);
            }
            finally
            {
                Environment.Exit(1);
            }
        }

        /// <summary>
        /// グレースフルシャットダウンを実行
        /// </summary>
        private async Task PerformGracefulShutdownAsync()
        {
            try
            {
                // --- UIスレッドで MainWindow を取得 ---
                // Dispatcher.InvokeAsync(async ...) の戻り値（Task）を await し忘れると、
                // 「Shutdown が途中で返ってしまい、ウィンドウが残る」状態になりやすい。
                var mainWindow = await Dispatcher.InvokeAsync(() =>
                {
                    foreach (Window window in Application.Current.Windows)
                    {
                        if (window is MainWindow mw)
                        {
                            return mw;
                        }
                    }
                    return null;
                });

                if (mainWindow != null)
                {
                    // --- UIスレッドで MainWindow の終了処理を実行し、最後まで await する ---
                    await (await Dispatcher.InvokeAsync(() => mainWindow.PerformGracefulShutdownAsync()));
                    return;
                }

                // --- メインウィンドウが見つからない場合は通常のシャットダウン ---
                Debug.WriteLine("MainWindowが見つかりません。通常のシャットダウンを実行します。");
                await Dispatcher.InvokeAsync(() => Shutdown());
            }
            catch (Exception ex)
            {
                Debug.WriteLine($"グレースフルシャットダウン中にエラーが発生しました: {ex.Message}");

                // エラーが発生した場合は通常のシャットダウン
                Shutdown();
            }
        }
    }
}
