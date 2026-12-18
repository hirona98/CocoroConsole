using CocoroConsole.Models.OtomeKairoApi;
using CocoroConsole.Services;
using CocoroConsole.Communication;
using CocoroConsole.Utilities;
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Threading;

namespace CocoroConsole.Controls
{
    public partial class DisplaySettingsControl : UserControl
    {
        public event EventHandler? SettingsChanged;

        // 設定のスナップショット
        private Dictionary<string, object> _displaySettings = new();
        private bool _isUpdatingUi;
        private readonly DispatcherTimer _previewTimer = new() { Interval = TimeSpan.FromMilliseconds(50) };
        private Task _previewInFlight = Task.CompletedTask;
        private ElfMn1View _savedView = new();
        private bool _viewEdited;
        public Func<ElfMn1View, Task<bool>>? PreviewViewAsync { get; set; }

        // キーボードフック用（Win/Alt検出とキャプチャ）
        private HwndSource? _source;
        private bool _isCapturingKey = false;
        private string _captureKeyOriginalText = string.Empty;
        private bool _isWinKeyPressed = false; // Windowsキーの状態
        private bool _isAltKeyPressed = false; // Altキーの状態
        private const int WM_KEYDOWN = 0x0100;
        private const int WM_KEYUP = 0x0101;
        private const int WM_SYSKEYDOWN = 0x0104;
        private const int WM_SYSKEYUP = 0x0105;
        private const int VK_LWIN = 0x5B;  // 左Windowsキー
        private const int VK_RWIN = 0x5C;  // 右Windowsキー
        private const int VK_LALT = 0xA4;  // 左Altキー
        private const int VK_RALT = 0xA5;  // 右Altキー

        // グローバルキーボードフック用
        private const int WH_KEYBOARD_LL = 13;
        private LowLevelKeyboardProc _proc;
        private IntPtr _hookID = IntPtr.Zero;

        private delegate IntPtr LowLevelKeyboardProc(int nCode, IntPtr wParam, IntPtr lParam);

        [DllImport("user32.dll", CharSet = CharSet.Auto, SetLastError = true)]
        private static extern IntPtr SetWindowsHookEx(int idHook, LowLevelKeyboardProc lpfn, IntPtr hMod, uint dwThreadId);

        [DllImport("user32.dll", CharSet = CharSet.Auto, SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool UnhookWindowsHookEx(IntPtr hhk);

        [DllImport("user32.dll", CharSet = CharSet.Auto, SetLastError = true)]
        private static extern IntPtr CallNextHookEx(IntPtr hhk, int nCode, IntPtr wParam, IntPtr lParam);

        [DllImport("kernel32.dll", CharSet = CharSet.Auto, SetLastError = true)]
        private static extern IntPtr GetModuleHandle(string lpModuleName);

        public DisplaySettingsControl()
        {
            InitializeComponent();
            _proc = HookCallback;
            _hookID = SetHook(_proc);

            // 初期表示へ反映
            InitializeFromAppSettings();
            SetupChangeTracking();
            if (AppSettings.Instance.PreviewMode)
            {
                OutputHint.Text = "表示先とモデルの変更は「適用」で反映します。終了すると設定はリセットされます。";
                SpeakerHint.Visibility = Visibility.Collapsed;
                ViewStatus.Text = "実機表示中は構図と背景をすぐに確認できます。「変更を取り消す」で直前に適用した状態に戻ります。";
            }

            // Loaded/UnloadedでWndProcフックを管理
            Loaded += (s, e) =>
            {
                _source = PresentationSource.FromVisual(this) as HwndSource;
                _source?.AddHook(WndProc);
            };
            Unloaded += (s, e) =>
            {
                if (_source != null)
                {
                    _source.RemoveHook(WndProc);
                    _source = null;
                }
                if (_hookID != IntPtr.Zero)
                {
                    UnhookWindowsHookEx(_hookID);
                    _hookID = IntPtr.Zero;
                }
            };
        }

        public void SetCommunicationService(ICommunicationService? service)
        {
            if (service != null)
            {
                EscapePositionControl.SetCommunicationService(service);
            }
        }

        public void InitializeFromAppSettings()
        {
            _isUpdatingUi = true;
            try
            {
                var display = AppSettings.Instance.ConsoleClient.Display;
                var messageWindow = display.MessageWindow;
                OutputTargetComboBox.SelectedValue = display.OutputTarget;
                _savedView = display.ElfMn1;
                SceneBox.SelectedValue = _savedView.Background;
                (AvatarX.Value, AvatarY.Value, AvatarZ.Value) = _savedView.Avatar;
                (CameraX.Value, CameraY.Value, CameraZ.Value) = _savedView.Camera;
                Zoom.Value = _savedView.Zoom;
                RestoreWindowPositionCheckBox.IsChecked = display.RestoreWindowPosition;
                TopMostCheckBox.IsChecked = display.Topmost;
                EscapeCursorCheckBox.IsChecked = display.EscapeCursor;
                EscapePositionControl.LoadEscapePositionsFromSettings();
                InputVirtualKeyCheckBox.IsChecked = display.TouchVirtualKeyEnabled;
                VirtualKeyStringTextBox.Text = display.VirtualKey;
                ShowMessageWindowCheckBox.IsChecked = display.ShowMessageWindow;

                MaxMessageCountTextBox.Text = messageWindow.MaxMessageCount.ToString();
                MaxTotalAvatarsTextBox.Text = messageWindow.MaxTotalCharacters.ToString();
                MinWindowSizeTextBox.Text = messageWindow.MinWindowSize.ToString();
                MaxWindowSizeTextBox.Text = messageWindow.MaxWindowSize.ToString();
                FontSizeTextBox.Text = messageWindow.FontSize.ToString();
                HorizontalOffsetTextBox.Text = messageWindow.HorizontalOffset.ToString();
                VerticalOffsetTextBox.Text = messageWindow.VerticalOffset.ToString();
                AmbientOcclusionCheckBox.IsChecked = display.AmbientOcclusionEnabled;

                foreach (ComboBoxItem item in MSAAComboBox.Items)
                {
                    if (item.Tag != null &&
                        int.TryParse(item.Tag.ToString(), out int value) &&
                        value == display.MsaaLevel)
                    {
                        MSAAComboBox.SelectedItem = item;
                        break;
                    }
                }
                foreach (ComboBoxItem item in AvatarShadowComboBox.Items)
                {
                    if (item.Tag != null &&
                        int.TryParse(item.Tag.ToString(), out int value) &&
                        value == display.AvatarShadowMode)
                    {
                        AvatarShadowComboBox.SelectedItem = item;
                        break;
                    }
                }
                foreach (ComboBoxItem item in AvatarShadowResolutionComboBox.Items)
                {
                    if (item.Tag != null &&
                        int.TryParse(item.Tag.ToString(), out int value) &&
                        value == display.AvatarShadowResolution)
                    {
                        AvatarShadowResolutionComboBox.SelectedItem = item;
                        break;
                    }
                }
                foreach (ComboBoxItem item in BackgroundShadowComboBox.Items)
                {
                    if (item.Tag != null &&
                        int.TryParse(item.Tag.ToString(), out int value) &&
                        value == display.BackgroundShadowMode)
                    {
                        BackgroundShadowComboBox.SelectedItem = item;
                        break;
                    }
                }
                foreach (ComboBoxItem item in BackgroundShadowResolutionComboBox.Items)
                {
                    if (item.Tag != null &&
                        int.TryParse(item.Tag.ToString(), out int value) &&
                        value == display.BackgroundShadowResolution)
                    {
                        BackgroundShadowResolutionComboBox.SelectedItem = item;
                        break;
                    }
                }
                WindowSizeSlider.Value = display.AvatarWindowSize;
            }
            finally
            {
                _isUpdatingUi = false;
            }
        }

        private void SetupChangeTracking()
        {
            OutputTargetComboBox.SelectionChanged += ViewChanged;
            SceneBox.SelectionChanged += ViewChanged;
            foreach (var slider in new[] { AvatarX, AvatarY, AvatarZ, CameraX, CameraY, CameraZ, Zoom })
                slider.Changed += ViewChanged;
            _previewTimer.Tick += PreviewTick;
            RestoreWindowPositionCheckBox.Checked += OnSettingValueChanged;
            RestoreWindowPositionCheckBox.Unchecked += OnSettingValueChanged;
            TopMostCheckBox.Checked += OnSettingValueChanged;
            TopMostCheckBox.Unchecked += OnSettingValueChanged;
            EscapeCursorCheckBox.Checked += OnSettingValueChanged;
            EscapeCursorCheckBox.Unchecked += OnSettingValueChanged;
            InputVirtualKeyCheckBox.Checked += OnSettingValueChanged;
            InputVirtualKeyCheckBox.Unchecked += OnSettingValueChanged;
            AmbientOcclusionCheckBox.Checked += OnSettingValueChanged;
            AmbientOcclusionCheckBox.Unchecked += OnSettingValueChanged;
            ShowMessageWindowCheckBox.Checked += OnSettingValueChanged;
            ShowMessageWindowCheckBox.Unchecked += OnSettingValueChanged;

            WindowSizeSlider.ValueChanged += OnSliderSettingValueChanged;

            MSAAComboBox.SelectionChanged += OnSettingValueChanged;
            AvatarShadowComboBox.SelectionChanged += OnSettingValueChanged;
            AvatarShadowResolutionComboBox.SelectionChanged += OnSettingValueChanged;
            BackgroundShadowComboBox.SelectionChanged += OnSettingValueChanged;
            BackgroundShadowResolutionComboBox.SelectionChanged += OnSettingValueChanged;

            MaxMessageCountTextBox.TextChanged += OnSettingValueChanged;
            MaxTotalAvatarsTextBox.TextChanged += OnSettingValueChanged;
            MinWindowSizeTextBox.TextChanged += OnSettingValueChanged;
            MaxWindowSizeTextBox.TextChanged += OnSettingValueChanged;
            FontSizeTextBox.TextChanged += OnSettingValueChanged;
            HorizontalOffsetTextBox.TextChanged += OnSettingValueChanged;
            VerticalOffsetTextBox.TextChanged += OnSettingValueChanged;

            EscapePositionControl.SettingsChanged += (s, e) => NotifySettingsChanged();
        }

        private void ResetAvatar_Click(object sender, RoutedEventArgs e)
        {
            AvatarX.Value = AvatarY.Value = AvatarZ.Value = 0;
            ViewChanged(sender, e);
        }

        private void ResetCamera_Click(object sender, RoutedEventArgs e)
        {
            CameraX.Value = CameraY.Value = CameraZ.Value = 0;
            ViewChanged(sender, e);
        }

        private void ResetZoom_Click(object sender, RoutedEventArgs e)
        {
            Zoom.Value = 100;
            ViewChanged(sender, e);
        }

        private void ResetView_Click(object sender, RoutedEventArgs e)
        {
            ResetAvatar_Click(sender, e);
            ResetCamera_Click(sender, e);
            ResetZoom_Click(sender, e);
        }

        private ElfMn1View ReadView()
        {
            if (!AvatarX.IsValid || !AvatarY.IsValid || !AvatarZ.IsValid ||
                !CameraX.IsValid || !CameraY.IsValid || !CameraZ.IsValid || !Zoom.IsValid)
                throw new InvalidOperationException("Sony ELF-MN1 の設定で、左右・上下は ±30、前後は ±15、ズームは 75～200 で入力してください。");
            return new ElfMn1View
            {
                Background = (string)SceneBox.SelectedValue,
                Avatar = new(AvatarX.Value, AvatarY.Value, AvatarZ.Value),
                Camera = new(CameraX.Value, CameraY.Value, CameraZ.Value),
                Zoom = Zoom.Value
            };
        }

        private void ViewChanged(object? sender, EventArgs e)
        {
            if (_isUpdatingUi) return;
            NotifySettingsChanged();
            _viewEdited = true;
            _previewTimer.Start();
        }

        // 通信中の変更はキューに積まず、次の周期に最新の表示値をまとめて送る。
        private void PreviewTick(object? sender, EventArgs e)
        {
            if (!_previewInFlight.IsCompleted) return;
            _previewTimer.Stop();
            _previewInFlight = ShowPreviewAsync();
        }

        private async Task ShowPreviewAsync()
        {
            try
            {
                if (PreviewViewAsync == null) return;
                bool shown = await PreviewViewAsync(ElfMn1Output.IsSelected ? ReadView() : _savedView);
                ViewStatus.Text = shown
                    ? AppSettings.Instance.PreviewMode ? "プレビュー中です。適用すると今回の起動中だけ反映します。" : "実機にプレビュー中です。適用または OK で保存します。"
                    : AppSettings.Instance.PreviewMode ? "適用後、実機表示の開始時に反映します。" : "実機表示の開始時に、保存した設定を反映します。";
            }
            catch (Exception ex)
            {
                ViewStatus.Text = $"プレビューできません。{ex.Message}";
            }
        }

        public async Task FinishPreviewAsync(bool restore)
        {
            _previewTimer.Stop();
            await _previewInFlight;
            if (!_viewEdited || PreviewViewAsync == null) return;
            await PreviewViewAsync(restore || !ElfMn1Output.IsSelected ? _savedView : ReadView());
            if (restore) _viewEdited = false;
        }

        public void CommitView(ElfMn1View view)
        {
            _savedView = view;
            _viewEdited = false;
            ViewStatus.Text = AppSettings.Instance.PreviewMode ? "今回の起動中だけ設定を適用しました。" : "設定を保存しました。実機表示中は変更をプレビューします。";
        }

        private void OnSettingValueChanged(object sender, RoutedEventArgs e)
        {
            NotifySettingsChanged();
        }

        private void OnSliderSettingValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
        {
            NotifySettingsChanged();
        }

        private void NotifySettingsChanged()
        {
            if (_isUpdatingUi)
            {
                return;
            }

            SettingsChanged?.Invoke(this, EventArgs.Empty);
        }

        public void SaveToSnapshot()
        {
            _displaySettings["OutputTarget"] = (string)OutputTargetComboBox.SelectedValue;
            _displaySettings["ElfMn1"] = ReadView();
            _displaySettings["RestoreWindowPosition"] = RestoreWindowPositionCheckBox.IsChecked ?? false;
            _displaySettings["TopMost"] = TopMostCheckBox.IsChecked ?? false;
            _displaySettings["EscapeCursor"] = EscapeCursorCheckBox.IsChecked ?? false;

            // 移動先座標
            _displaySettings["EscapePositions"] = EscapePositionControl.GetEscapePositions();

            _displaySettings["InputVirtualKey"] = InputVirtualKeyCheckBox.IsChecked ?? false;
            _displaySettings["VirtualKeyString"] = VirtualKeyStringTextBox.Text;
            _displaySettings["ShowMessageWindow"] = ShowMessageWindowCheckBox.IsChecked ?? false;

            // メッセージウィンドウ設定のスナップショット保存
            var messageWindowSettings = new Dictionary<string, object>
            {
                ["maxMessageCount"] = int.TryParse(MaxMessageCountTextBox.Text, out int maxCount) ? maxCount : 3,
                ["maxTotalAvatars"] = int.TryParse(MaxTotalAvatarsTextBox.Text, out int maxChars) ? maxChars : 300,
                ["minWindowSize"] = float.TryParse(MinWindowSizeTextBox.Text, out float minSize) ? minSize : 200f,
                ["maxWindowSize"] = float.TryParse(MaxWindowSizeTextBox.Text, out float maxSize) ? maxSize : 600f,
                ["fontSize"] = float.TryParse(FontSizeTextBox.Text, out float fontSize) ? fontSize : 14f,
                ["horizontalOffset"] = float.TryParse(HorizontalOffsetTextBox.Text, out float hOffset) ? hOffset : -0.2f,
                ["verticalOffset"] = float.TryParse(VerticalOffsetTextBox.Text, out float vOffset) ? vOffset : 0f
            };
            _displaySettings["MessageWindowSettings"] = messageWindowSettings;
            _displaySettings["IsEnableAmbientOcclusion"] = AmbientOcclusionCheckBox.IsChecked ?? false;

            int msaaLevel = 0;
            if (MSAAComboBox.SelectedItem is ComboBoxItem msaaItem && msaaItem.Tag != null)
                int.TryParse(msaaItem.Tag.ToString(), out msaaLevel);
            _displaySettings["MsaaLevel"] = msaaLevel;

            int charaShadow = 0;
            if (AvatarShadowComboBox.SelectedItem is ComboBoxItem charaShadowItem && charaShadowItem.Tag != null)
                int.TryParse(charaShadowItem.Tag.ToString(), out charaShadow);
            _displaySettings["AvatarShadow"] = charaShadow;

            int shadowRes = 0;
            if (AvatarShadowResolutionComboBox.SelectedItem is ComboBoxItem shadowResItem && shadowResItem.Tag != null)
                int.TryParse(shadowResItem.Tag.ToString(), out shadowRes);
            _displaySettings["AvatarShadowResolution"] = shadowRes;

            int backShadow = 0;
            if (BackgroundShadowComboBox.SelectedItem is ComboBoxItem backShadowItem && backShadowItem.Tag != null)
                int.TryParse(backShadowItem.Tag.ToString(), out backShadow);
            _displaySettings["BackgroundShadow"] = backShadow;

            int backShadowRes = 0;
            if (BackgroundShadowResolutionComboBox.SelectedItem is ComboBoxItem backShadowResItem && backShadowResItem.Tag != null)
                int.TryParse(backShadowResItem.Tag.ToString(), out backShadowRes);
            _displaySettings["BackgroundShadowResolution"] = backShadowRes;

            _displaySettings["WindowSize"] = WindowSizeSlider.Value;
        }

        public Dictionary<string, object> GetSnapshot()
        {
            return new Dictionary<string, object>(_displaySettings);
        }

        public void ApplySnapshot(Dictionary<string, object> snapshot, OtomeKairoConsoleDisplaySettings display)
        {
            display.OutputTarget = (string)snapshot["OutputTarget"];
            display.ElfMn1 = (ElfMn1View)snapshot["ElfMn1"];
            display.RestoreWindowPosition = (bool)snapshot["RestoreWindowPosition"];
            display.Topmost = (bool)snapshot["TopMost"];
            display.EscapeCursor = (bool)snapshot["EscapeCursor"];
            if (snapshot.ContainsKey("EscapePositions"))
            {
                display.EscapePositions = (System.Collections.Generic.List<OtomeKairoConsoleEscapePosition>)snapshot["EscapePositions"];
                EscapePositionControl.SetEscapePositions(display.EscapePositions);
            }
            display.TouchVirtualKeyEnabled = (bool)snapshot["InputVirtualKey"];
            display.VirtualKey = (string)snapshot["VirtualKeyString"];
            display.ShowMessageWindow = (bool)snapshot["ShowMessageWindow"];

            if (snapshot.ContainsKey("MessageWindowSettings") && snapshot["MessageWindowSettings"] is Dictionary<string, object> msgSettings)
            {
                var messageWindow = display.MessageWindow;
                if (msgSettings.ContainsKey("maxMessageCount"))
                    messageWindow.MaxMessageCount = Convert.ToInt32(msgSettings["maxMessageCount"]);
                if (msgSettings.ContainsKey("maxTotalAvatars"))
                    messageWindow.MaxTotalCharacters = Convert.ToInt32(msgSettings["maxTotalAvatars"]);
                if (msgSettings.ContainsKey("minWindowSize"))
                    messageWindow.MinWindowSize = Convert.ToSingle(msgSettings["minWindowSize"]);
                if (msgSettings.ContainsKey("maxWindowSize"))
                    messageWindow.MaxWindowSize = Convert.ToSingle(msgSettings["maxWindowSize"]);
                if (msgSettings.ContainsKey("fontSize"))
                    messageWindow.FontSize = Convert.ToSingle(msgSettings["fontSize"]);
                if (msgSettings.ContainsKey("horizontalOffset"))
                    messageWindow.HorizontalOffset = Convert.ToSingle(msgSettings["horizontalOffset"]);
                if (msgSettings.ContainsKey("verticalOffset"))
                    messageWindow.VerticalOffset = Convert.ToSingle(msgSettings["verticalOffset"]);
            }
            display.AmbientOcclusionEnabled = (bool)snapshot["IsEnableAmbientOcclusion"];
            display.MsaaLevel = (int)snapshot["MsaaLevel"];
            display.AvatarShadowMode = (int)snapshot["AvatarShadow"];
            display.AvatarShadowResolution = (int)snapshot["AvatarShadowResolution"];
            display.BackgroundShadowMode = (int)snapshot["BackgroundShadow"];
            display.BackgroundShadowResolution = (int)snapshot["BackgroundShadowResolution"];
            display.AvatarWindowSize = (double)snapshot["WindowSize"] > 0 ? (int)(double)snapshot["WindowSize"] : 650;
        }

        private void CaptureKeyButton_Click(object sender, RoutedEventArgs e)
        {
            if (!_isCapturingKey)
            {
                _captureKeyOriginalText = VirtualKeyStringTextBox.Text;
            }
            VirtualKeyStringTextBox.Text = "Press the key";
            VirtualKeyStringTextBox.Focus();

            _isCapturingKey = true;
            _isWinKeyPressed = false;
            _isAltKeyPressed = false;

            this.PreviewKeyDown -= CaptureKey_PreviewKeyDown;
            this.PreviewKeyDown += CaptureKey_PreviewKeyDown;
        }

        private void CaptureKey_PreviewKeyDown(object sender, KeyEventArgs e)
        {
            e.Handled = true;
            string keyName = e.Key.ToString();

            bool isAltPressed = _isAltKeyPressed;
            bool isCtrlPressed = (Keyboard.Modifiers & ModifierKeys.Control) == ModifierKeys.Control;
            bool isShiftPressed = (Keyboard.Modifiers & ModifierKeys.Shift) == ModifierKeys.Shift;
            bool isWinPressed = _isWinKeyPressed;

            if (keyName == "LeftAlt" || keyName == "RightAlt" ||
                keyName == "LeftCtrl" || keyName == "RightCtrl" ||
                keyName == "LeftShift" || keyName == "RightShift" ||
                keyName == "LWin" || keyName == "RWin")
            {
                return;
            }

            string result = "";
            if (isCtrlPressed) result += "Ctrl+";
            if (isAltPressed) result += "Alt+";
            if (isShiftPressed) result += "Shift+";
            if (isWinPressed) result += "Win+";
            result += keyName;

            VirtualKeyStringTextBox.Text = result;

            _isCapturingKey = false;
            _isWinKeyPressed = false;
            _isAltKeyPressed = false;
            this.PreviewKeyDown -= CaptureKey_PreviewKeyDown;

            if (!string.Equals(_captureKeyOriginalText, result, StringComparison.Ordinal))
            {
                NotifySettingsChanged();
            }
        }

        private IntPtr WndProc(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled)
        {
            if (_isCapturingKey)
            {
                switch (msg)
                {
                    case WM_KEYDOWN:
                    case WM_SYSKEYDOWN:
                        int vkCode = wParam.ToInt32();
                        if (vkCode == VK_LWIN || vkCode == VK_RWIN ||
                            vkCode == VK_LALT || vkCode == VK_RALT)
                        {
                            handled = true;
                        }
                        break;
                }
            }
            return IntPtr.Zero;
        }

        private IntPtr SetHook(LowLevelKeyboardProc proc)
        {
            using (var curProcess = Process.GetCurrentProcess())
            using (var curModule = curProcess.MainModule)
            {
                return SetWindowsHookEx(WH_KEYBOARD_LL, proc,
                    GetModuleHandle(curModule?.ModuleName ?? string.Empty), 0);
            }
        }

        private IntPtr HookCallback(int nCode, IntPtr wParam, IntPtr lParam)
        {
            if (nCode >= 0 && _isCapturingKey)
            {
                int vkCode = Marshal.ReadInt32(lParam);
                if (vkCode == VK_LWIN || vkCode == VK_RWIN)
                {
                    if ((int)wParam == WM_KEYDOWN || (int)wParam == WM_SYSKEYDOWN)
                    {
                        _isWinKeyPressed = true;
                        return (IntPtr)1;
                    }
                    else if ((int)wParam == WM_KEYUP || (int)wParam == WM_SYSKEYUP)
                    {
                        _isWinKeyPressed = false;
                    }
                }
                else if (vkCode == VK_LALT || vkCode == VK_RALT)
                {
                    if ((int)wParam == WM_KEYDOWN || (int)wParam == WM_SYSKEYDOWN)
                    {
                        _isAltKeyPressed = true;
                        return (IntPtr)1;
                    }
                    else if ((int)wParam == WM_KEYUP || (int)wParam == WM_SYSKEYUP)
                    {
                        _isAltKeyPressed = false;
                    }
                }
            }
            return CallNextHookEx(_hookID, nCode, wParam, lParam);
        }

        private void ResetAvatarPositionButton_Click(object sender, RoutedEventArgs e)
        {
            try
            {
                var display = AppSettings.Instance.ConsoleClient.Display;
                display.AvatarPositionX = float.MinValue;
                display.AvatarPositionY = float.MinValue;
                display.RestoreWindowPosition = false;
                RestoreWindowPositionCheckBox.IsChecked = false;
                NotifySettingsChanged();
            }
            catch (Exception ex)
            {
                MessageBox.Show($"アバター位置のリセット中にエラーが発生しました: {ex.Message}",
                    "エラー", MessageBoxButton.OK, MessageBoxImage.Error);
            }
        }
    }
}
