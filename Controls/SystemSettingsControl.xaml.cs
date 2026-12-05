using CocoroConsole.Models.OtomeKairoApi;
using CocoroConsole.Services;
using NAudio.CoreAudioApi;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Windows;
using System.Windows.Controls;

namespace CocoroConsole.Controls
{
    /// <summary>
    /// マイク入力元と CocoroConsole 側デバイス、音声出力先の設定 UI。
    /// OtomeKairo 側の入出力デバイスは OtomeKairo WebUI で編集する。
    /// </summary>
    public partial class SystemSettingsControl : UserControl
    {
        public event EventHandler? SettingsChanged;

        private bool _isInitialized;
        private bool _eventsAttached;
        private List<OtomeKairoConsoleMicrophoneInputDevice> _consoleInputDevices = new List<OtomeKairoConsoleMicrophoneInputDevice>();

        public SystemSettingsControl()
        {
            InitializeComponent();
        }

        public void Initialize()
        {
            SetupEventHandlers();
            _isInitialized = false;
            try
            {
                LoadConsoleAudioInputDevices();
                ApplyAppSettingsToControls(AppSettings.Instance);
                _isInitialized = true;
            }
            catch (Exception ex)
            {
                MessageBox.Show($"マイク設定の初期化エラー: {ex.Message}", "エラー",
                    MessageBoxButton.OK, MessageBoxImage.Error);
            }
        }

        public void ReloadFromAppSettings()
        {
            SetupEventHandlers();
            _isInitialized = false;
            ApplyAppSettingsToControls(AppSettings.Instance);
            _isInitialized = true;
        }

        private void ApplyAppSettingsToControls(AppSettings appSettings)
        {
            PopulateMicrophoneInputSources(appSettings.IsLocalAudioSupported);
            PopulateAudioOutputDestinations(appSettings.IsLocalAudioSupported);

            var microphoneSettings = appSettings.AvatarSpeech.MicrophoneSettings;
            SelectMicrophoneInputSource(microphoneSettings.InputSource);
            if (microphoneSettings.Console != null &&
                !string.Equals(microphoneSettings.Console.ClientId, appSettings.ClientId, StringComparison.Ordinal))
            {
                SelectConfiguredConsoleAudioInputDevice(null);
                ConsoleInputDeviceStatusText.Text =
                    $"別のCocoroConsole（{microphoneSettings.Console.ClientId}）が設定されています。";
            }
            else
            {
                SelectConfiguredConsoleAudioInputDevice(microphoneSettings.Console?.InputDevice);
            }
            var audioOutput = appSettings.AvatarSpeech.AudioOutputSettings;
            AudioOutputDestinationComboBox.SelectedItem = AudioOutputDestinationComboBox.Items
                .OfType<ComboBoxItem>()
                .Single(item => string.Equals(item.Tag as string, audioOutput.Destination, StringComparison.Ordinal));
        }

        private void PopulateMicrophoneInputSources(bool localAudioSupported)
        {
            MicrophoneInputSourceComboBox.Items.Clear();
            if (localAudioSupported)
            {
                MicrophoneInputSourceComboBox.Items.Add(new ComboBoxItem
                {
                    Content = "OtomeKairo側のマイク",
                    Tag = "local_microphone",
                });
            }
            MicrophoneInputSourceComboBox.Items.Add(new ComboBoxItem
            {
                Content = "CocoroConsole側のマイク",
                Tag = "console_microphone",
            });
            MicrophoneInputSourceComboBox.Items.Add(new ComboBoxItem
            {
                Content = "ブラウザのマイク",
                Tag = "web_microphone",
            });
        }

        private void PopulateAudioOutputDestinations(bool localAudioSupported)
        {
            AudioOutputDestinationComboBox.Items.Clear();
            if (localAudioSupported)
            {
                AudioOutputDestinationComboBox.Items.Add(new ComboBoxItem
                {
                    Content = "OtomeKairo",
                    Tag = "otomekairo",
                });
            }
            AudioOutputDestinationComboBox.Items.Add(new ComboBoxItem
            {
                Content = "CocoroConsole",
                Tag = "cocoro_console",
            });
            AudioOutputDestinationComboBox.Items.Add(new ComboBoxItem
            {
                Content = "ブラウザ",
                Tag = "browser",
            });
        }

        private void LoadConsoleAudioInputDevices()
        {
            using var enumerator = new MMDeviceEnumerator();
            var endpoints = enumerator.EnumerateAudioEndPoints(DataFlow.Capture, DeviceState.Active);
            _consoleInputDevices = new List<OtomeKairoConsoleMicrophoneInputDevice>();
            foreach (var endpoint in endpoints)
            {
                using (endpoint)
                {
                    _consoleInputDevices.Add(new OtomeKairoConsoleMicrophoneInputDevice
                    {
                        DeviceId = endpoint.ID,
                        Name = endpoint.FriendlyName,
                    });
                }
            }
            ConsoleInputDeviceComboBox.ItemsSource = _consoleInputDevices;
            ConsoleInputDeviceStatusText.Text = $"WASAPI / {_consoleInputDevices.Count}件";
        }

        private void SelectMicrophoneInputSource(string inputSource)
        {
            var selected = MicrophoneInputSourceComboBox.Items
                .OfType<ComboBoxItem>()
                .Single(item => string.Equals(item.Tag as string, inputSource, StringComparison.Ordinal));
            MicrophoneInputSourceComboBox.SelectedItem = selected;
        }

        private void SelectConfiguredConsoleAudioInputDevice(OtomeKairoConsoleMicrophoneInputDevice? configuredDevice)
        {
            if (configuredDevice == null)
            {
                ConsoleInputDeviceComboBox.SelectedItem = null;
                return;
            }

            var selectedDevice = _consoleInputDevices.FirstOrDefault(device =>
                string.Equals(device.DeviceId, configuredDevice.DeviceId, StringComparison.Ordinal));
            if (selectedDevice == null)
            {
                selectedDevice = new OtomeKairoConsoleMicrophoneInputDevice
                {
                    DeviceId = configuredDevice.DeviceId,
                    Name = configuredDevice.Name,
                };
                _consoleInputDevices = new[] { selectedDevice }
                    .Concat(_consoleInputDevices)
                    .ToList();
                ConsoleInputDeviceComboBox.ItemsSource = _consoleInputDevices;
                ConsoleInputDeviceStatusText.Text = "保存済みデバイスは現在利用できません。";
            }

            ConsoleInputDeviceComboBox.SelectedItem = selectedDevice;
        }

        private void SetupEventHandlers()
        {
            if (_eventsAttached)
            {
                return;
            }

            MicrophoneInputSourceComboBox.SelectionChanged += OnSettingsChanged;
            ConsoleInputDeviceComboBox.SelectionChanged += OnSettingsChanged;
            AudioOutputDestinationComboBox.SelectionChanged += OnSettingsChanged;
            _eventsAttached = true;
        }

        private void OnSettingsChanged(object sender, RoutedEventArgs e)
        {
            if (!_isInitialized)
            {
                return;
            }

            SettingsChanged?.Invoke(this, EventArgs.Empty);
        }

        /// <summary>
        /// UI で編集する入力元と Console デバイスだけを反映し、
        /// OtomeKairo 側デバイス・VAD・話者しきい値は既存値を保持する。
        /// </summary>
        public void ApplyToAppSettings()
        {
            var speech = AppSettings.Instance.AvatarSpeech;
            var current = speech.MicrophoneSettings;
            var sourceItem = MicrophoneInputSourceComboBox.SelectedItem as ComboBoxItem
                ?? throw new InvalidOperationException("通常のマイク入力元を選択してください。");
            var inputSource = sourceItem.Tag as string
                ?? throw new InvalidOperationException("通常のマイク入力元が不正です。");
            var selectedConsoleDevice = ConsoleInputDeviceComboBox.SelectedItem as OtomeKairoConsoleMicrophoneInputDevice;

            current.InputSource = inputSource;
            current.Console = selectedConsoleDevice == null
                ? current.Console ?? new OtomeKairoConsoleMicrophoneSettings
                {
                    ClientId = AppSettings.Instance.ClientId,
                    InputDevice = null,
                }
                : new OtomeKairoConsoleMicrophoneSettings
                {
                    ClientId = AppSettings.Instance.ClientId,
                    InputDevice = new OtomeKairoConsoleMicrophoneInputDevice
                    {
                        DeviceId = selectedConsoleDevice.DeviceId,
                        Name = selectedConsoleDevice.Name,
                    },
                };

            var destinationItem = AudioOutputDestinationComboBox.SelectedItem as ComboBoxItem
                ?? throw new InvalidOperationException("音声出力先を選択してください。");
            var destination = destinationItem.Tag as string
                ?? throw new InvalidOperationException("音声出力先が不正です。");
            speech.AudioOutputSettings.Destination = destination;
        }
    }
}
