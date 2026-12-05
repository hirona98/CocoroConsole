using CocoroConsole.Models.OtomeKairoApi;
using CocoroConsole.Services;
using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Linq;
using System.Windows;
using System.Windows.Controls;

namespace CocoroConsole.Controls
{
    /// <summary>
    /// 移動先座標設定用のViewModelクラス
    /// </summary>
    public class EscapePositionViewModel : INotifyPropertyChanged
    {
        private float _x;
        private float _y;
        private bool _enabled;

        public float X
        {
            get => _x;
            set
            {
                if (_x.Equals(value))
                {
                    return;
                }
                _x = value;
                OnPropertyChanged(nameof(X));
            }
        }

        public float Y
        {
            get => _y;
            set
            {
                if (_y.Equals(value))
                {
                    return;
                }
                _y = value;
                OnPropertyChanged(nameof(Y));
            }
        }

        public bool Enabled
        {
            get => _enabled;
            set
            {
                if (_enabled == value)
                {
                    return;
                }
                _enabled = value;
                OnPropertyChanged(nameof(Enabled));
            }
        }

        public event PropertyChangedEventHandler? PropertyChanged;

        protected virtual void OnPropertyChanged(string propertyName)
        {
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(propertyName));
        }

        public OtomeKairoConsoleEscapePosition ToEscapePosition()
        {
            return new OtomeKairoConsoleEscapePosition { X = X, Y = Y, Enabled = Enabled };
        }

        public static EscapePositionViewModel FromEscapePosition(OtomeKairoConsoleEscapePosition position)
        {
            return new EscapePositionViewModel { X = position.X, Y = position.Y, Enabled = position.Enabled };
        }
    }

    /// <summary>
    /// EscapePositionControl.xaml の相互作用ロジック
    /// </summary>
    public partial class EscapePositionControl : UserControl
    {
        /// <summary>
        /// 移動先座標設定用コレクション
        /// </summary>
        public ObservableCollection<EscapePositionViewModel> EscapePositionsCollection { get; set; } = new ObservableCollection<EscapePositionViewModel>();

        /// <summary>
        /// 通信サービス
        /// </summary>
        private ICommunicationService? _communicationService;
        private bool _isUpdatingUi;

        /// <summary>
        /// 設定が変更されたときに発生するイベント
        /// </summary>
        public event EventHandler? SettingsChanged;

        public EscapePositionControl()
        {
            InitializeComponent();
            EscapePositionsItemsControl.ItemsSource = EscapePositionsCollection;
        }

        public EscapePositionControl(ICommunicationService communicationService)
        {
            InitializeComponent();
            EscapePositionsItemsControl.ItemsSource = EscapePositionsCollection;
            _communicationService = communicationService;
            InitializeEscapePositions();
        }

        public void SetCommunicationService(ICommunicationService communicationService)
        {
            _communicationService = communicationService;
            InitializeEscapePositions();
        }

        /// <summary>
        /// 移動先座標設定の初期化
        /// </summary>
        private void InitializeEscapePositions()
        {
            // ItemsControlのItemsSourceを設定
            EscapePositionsItemsControl.ItemsSource = EscapePositionsCollection;

            // 設定から移動先座標を読み込み
            LoadEscapePositionsFromSettings();
        }

        private void AddTrackedPosition(EscapePositionViewModel position)
        {
            position.PropertyChanged += EscapePosition_PropertyChanged;
            EscapePositionsCollection.Add(position);
        }

        private void RemoveTrackedPosition(EscapePositionViewModel position)
        {
            position.PropertyChanged -= EscapePosition_PropertyChanged;
            EscapePositionsCollection.Remove(position);
        }

        private void ClearTrackedPositions()
        {
            foreach (var position in EscapePositionsCollection)
            {
                position.PropertyChanged -= EscapePosition_PropertyChanged;
            }
            EscapePositionsCollection.Clear();
        }

        private void EscapePosition_PropertyChanged(object? sender, PropertyChangedEventArgs e)
        {
            if (_isUpdatingUi)
            {
                return;
            }

            SettingsChanged?.Invoke(this, EventArgs.Empty);
        }

        /// <summary>
        /// 設定から移動先座標を読み込み
        /// </summary>
        public void LoadEscapePositionsFromSettings()
        {
            _isUpdatingUi = true;
            try
            {
                ClearTrackedPositions();

                var appSettings = AppSettings.Instance;
                foreach (var position in appSettings.ConsoleClient.Display.EscapePositions)
                {
                    AddTrackedPosition(EscapePositionViewModel.FromEscapePosition(position));
                }
            }
            finally
            {
                _isUpdatingUi = false;
            }
        }

        /// <summary>
        /// 現在の移動先座標を取得
        /// </summary>
        public List<OtomeKairoConsoleEscapePosition> GetEscapePositions()
        {
            var escapePositions = new List<OtomeKairoConsoleEscapePosition>();
            foreach (var position in EscapePositionsCollection)
            {
                if (position.Enabled || position.X != 0 || position.Y != 0)
                {
                    escapePositions.Add(position.ToEscapePosition());
                }
            }
            return escapePositions;
        }

        /// <summary>
        /// 移動先座標を設定
        /// </summary>
        public void SetEscapePositions(List<OtomeKairoConsoleEscapePosition> positions)
        {
            _isUpdatingUi = true;
            try
            {
                ClearTrackedPositions();
                foreach (var position in positions)
                {
                    AddTrackedPosition(EscapePositionViewModel.FromEscapePosition(position));
                }
            }
            finally
            {
                _isUpdatingUi = false;
            }
        }

        /// <summary>
        /// 現在位置を追加ボタンクリック
        /// </summary>
        private async void AddEscapePositionButton_Click(object sender, RoutedEventArgs e)
        {
            try
            {
                // 最大10箇所まで追加可能
                if (EscapePositionsCollection.Count < 10)
                {
                    float x = 100, y = 100; // デフォルト値

                    try
                    {
                        // CocoroShellから現在位置を取得
                        if (_communicationService == null) return;
                        var response = await _communicationService.GetShellPositionAsync();
                        if (response?.position != null)
                        {
                            x = response.position.x;
                            y = response.position.y;
                        }
                    }
                    catch (Exception ex)
                    {
                        Console.WriteLine($"位置取得エラー: {ex.Message}");
                        // エラーの場合はデフォルト値を使用
                    }

                    var newPosition = new EscapePositionViewModel
                    {
                        X = x,
                        Y = y,
                        Enabled = true
                    };
                    AddTrackedPosition(newPosition);

                    // 設定変更イベントを発生
                    SettingsChanged?.Invoke(this, EventArgs.Empty);
                }
                else
                {
                    MessageBox.Show("移動先座標は最大10箇所まで設定できます。", "上限到達",
                        MessageBoxButton.OK, MessageBoxImage.Information);
                }
            }
            catch (Exception ex)
            {
                MessageBox.Show($"座標追加エラー: {ex.Message}", "エラー",
                    MessageBoxButton.OK, MessageBoxImage.Error);
            }
        }

        /// <summary>
        /// 個別削除ボタンクリック
        /// </summary>
        private void RemoveEscapePosition_Click(object sender, RoutedEventArgs e)
        {
            try
            {
                if (sender is Button button && button.Tag is EscapePositionViewModel position)
                {
                    RemoveTrackedPosition(position);

                    // 設定変更イベントを発生
                    SettingsChanged?.Invoke(this, EventArgs.Empty);
                }
            }
            catch (Exception ex)
            {
                MessageBox.Show($"座標削除エラー: {ex.Message}", "エラー",
                    MessageBoxButton.OK, MessageBoxImage.Error);
            }
        }

        /// <summary>
        /// 全削除ボタンクリック
        /// </summary>
        private void ClearEscapePositionsButton_Click(object sender, RoutedEventArgs e)
        {
            try
            {
                if (EscapePositionsCollection.Count == 0)
                {
                    return;
                }

                // 確認ダイアログなしで直接削除
                ClearTrackedPositions();

                // 設定変更イベントを発生
                SettingsChanged?.Invoke(this, EventArgs.Empty);
            }
            catch (Exception ex)
            {
                MessageBox.Show($"全削除エラー: {ex.Message}", "エラー",
                    MessageBoxButton.OK, MessageBoxImage.Error);
            }
        }
    }
}