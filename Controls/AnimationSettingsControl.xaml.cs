using CocoroConsole.Models.OtomeKairoApi;
using CocoroConsole.Services;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Threading;

namespace CocoroConsole.Controls
{
    /// <summary>
    /// AnimationSettingsControl.xaml の相互作用ロジック
    /// </summary>
    public partial class AnimationSettingsControl : UserControl
    {
        /// <summary>
        /// 設定が変更されたときに発生するイベント
        /// </summary>
        public event EventHandler? SettingsChanged;

        /// <summary>
        /// アニメーション設定を保存するためのリスト
        /// </summary>
        private List<OtomeKairoConsoleAnimationSet> _animationSettings = new List<OtomeKairoConsoleAnimationSet>();

        /// <summary>
        /// 読み込み完了フラグ
        /// </summary>
        private bool _isInitialized = false;
        private bool _isUpdatingUi = false;

        /// <summary>
        /// 通信サービス
        /// </summary>
        private ICommunicationService? _communicationService;

        /// <summary>
        /// 名前変更のデバウンス用タイマー
        /// </summary>
        private DispatcherTimer? _nameChangeTimer;

        /// <summary>
        /// デバウンス遅延時間（ミリ秒）
        /// </summary>
        private const int DEBOUNCE_DELAY_MS = 200; // 300ms → 200ms に短縮

        public AnimationSettingsControl()
        {
            InitializeComponent();

            // 名前変更用のデバウンスタイマーを初期化
            _nameChangeTimer = new DispatcherTimer
            {
                Interval = TimeSpan.FromMilliseconds(DEBOUNCE_DELAY_MS)
            };
            _nameChangeTimer.Tick += NameChangeTimer_Tick;
        }

        /// <summary>
        /// 通信サービスを設定
        /// </summary>
        public void SetCommunicationService(ICommunicationService communicationService)
        {
            _communicationService = communicationService;
        }

        /// <summary>
        /// 初期化処理
        /// </summary>
        public void Initialize()
        {
            _nameChangeTimer?.Stop();
            _isInitialized = false;
            _isUpdatingUi = true;
            try
            {
                var motion = AppSettings.Instance.ConsoleClient.Motion;
                _animationSettings = motion.AnimationSets
                    .Select(AppSettings.CloneDocument)
                    .ToList();

                UpdateAnimationUI();

                _isInitialized = true;
            }
            catch (Exception ex)
            {
                MessageBox.Show($"アニメーション設定の初期化エラー: {ex.Message}", "エラー",
                    MessageBoxButton.OK, MessageBoxImage.Error);
            }
            finally
            {
                _isUpdatingUi = false;
            }
        }

        private void ApplyAnimationSetToInputs(OtomeKairoConsoleAnimationSet animationSet)
        {
            AnimationSetNameTextBox.Text = animationSet.DisplayName;
            PostureChangeLoopCountStandingTextBox.Text = animationSet.PostureChangeLoopCountStanding.ToString();
            PostureChangeLoopCountSittingFloorTextBox.Text = animationSet.PostureChangeLoopCountSittingFloor.ToString();
        }

        private void RefreshAnimationSetComboBoxItems(int selectedIndex)
        {
            _isUpdatingUi = true;
            AnimationSetComboBox.SelectionChanged -= AnimationSetComboBox_SelectionChanged;
            try
            {
                AnimationSetComboBox.ItemsSource = null;
                AnimationSetComboBox.ItemsSource = _animationSettings;
                AnimationSetComboBox.SelectedIndex = selectedIndex;
            }
            finally
            {
                AnimationSetComboBox.SelectionChanged += AnimationSetComboBox_SelectionChanged;
                _isUpdatingUi = false;
            }
        }

        /// <summary>
        /// アニメーションUIを更新
        /// </summary>
        private void UpdateAnimationUI()
        {
            // ComboBoxの更新
            AnimationSetComboBox.ItemsSource = _animationSettings;

            if (_animationSettings.Count > 0)
            {
                var selectedId = AppSettings.Instance.ConsoleClient.Motion.SelectedAnimationSetId;
                var animationIndex = _animationSettings.FindIndex(animationSet =>
                    animationSet.AnimationSetId == selectedId);

                if (animationIndex >= 0 && animationIndex < _animationSettings.Count)
                {
                    AnimationSetComboBox.SelectedIndex = animationIndex;
                    var animSetting = _animationSettings[animationIndex];
                    if (animSetting != null)
                    {
                        UpdateAnimationListPanel(animSetting.Animations);
                    }
                }
                else
                {
                    // インデックスが無効な場合は最初の項目を選択
                    AnimationSetComboBox.SelectedIndex = 0;
                    UpdateAnimationListPanel(_animationSettings[0].Animations);
                }
            }

            // イベントハンドラーの設定
            AnimationSetComboBox.SelectionChanged -= AnimationSetComboBox_SelectionChanged;
            AnimationSetComboBox.SelectionChanged += AnimationSetComboBox_SelectionChanged;

            // 姿勢変更ループ回数と名前の設定
            if (_animationSettings.Count > 0 && AnimationSetComboBox.SelectedIndex >= 0)
            {
                var currentSetting = _animationSettings[AnimationSetComboBox.SelectedIndex];
                ApplyAnimationSetToInputs(currentSetting);
            }
        }

        /// <summary>
        /// アニメーションリストパネルを更新
        /// </summary>
        private void UpdateAnimationListPanel(List<OtomeKairoConsoleAnimation> Animations)
        {
            AnimationListPanel.Children.Clear();

            // AnimationTypeでグループ化
            var groupedAnimations = Animations.GroupBy(a => a.AnimationType).OrderBy(g => g.Key);

            foreach (var group in groupedAnimations)
            {
                // 折りたたみ可能なExpander（枠線付き）を作成
                var expander = new Expander
                {
                    Header = GetAnimationTypeDisplayName(group.Key),
                    Margin = new Thickness(0, 0, 0, 10),
                    IsExpanded = group.Key != 0 && group.Key != 1
                };

                expander.Style = (Style)FindResource("GroupBoxLikeExpanderStyle");

                // グループボックス内のスタックパネル
                var stackPanel = new StackPanel();

                foreach (var animation in group)
                {
                    var grid = new Grid();
                    grid.Margin = new Thickness(0, 5, 0, 5);
                    grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
                    grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });

                    // 枠を下げた分だけ文字を上げ、右隣の文字位置に揃える。
                    const double playButtonOffset = 2;
                    var playButton = new Button
                    {
                        Content = "Play",
                        Margin = new Thickness(0, 0, 10, 0),
                        Padding = new Thickness(10, 4 - playButtonOffset, 10, 4 + playButtonOffset),
                        RenderTransform = new TranslateTransform(0, playButtonOffset),
                        Tag = animation,
                        VerticalAlignment = VerticalAlignment.Center
                    };
                    playButton.Click += PlayAnimationButton_Click;
                    Grid.SetColumn(playButton, 0);

                    // チェックボックス
                    var checkBox = new CheckBox
                    {
                        Content = animation.DisplayName,
                        IsChecked = animation.Enabled,
                        Tag = animation,
                        VerticalAlignment = VerticalAlignment.Center
                    };
                    checkBox.Checked += AnimationCheckBox_Checked;
                    checkBox.Unchecked += AnimationCheckBox_Unchecked;
                    Grid.SetColumn(checkBox, 1);

                    grid.Children.Add(playButton);
                    grid.Children.Add(checkBox);

                    stackPanel.Children.Add(grid);
                }

                expander.Content = stackPanel;
                AnimationListPanel.Children.Add(expander);
            }
        }

        /// <summary>
        /// アニメーションタイプの表示名を取得
        /// </summary>
        private string GetAnimationTypeDisplayName(int AnimationType)
        {
            switch (AnimationType)
            {
                case 0:
                    return "立ち姿勢モーション ON/OFF";
                case 1:
                    return "座り姿勢モーション ON/OFF";
                case 2:
                    return "寝そべりモーション ON/OFF";
                default:
                    return "Unknown";
            }
        }

        /// <summary>
        /// アニメーションチェックボックスのチェック時の処理
        /// </summary>
        private void AnimationCheckBox_Checked(object sender, RoutedEventArgs e)
        {
            if (!_isInitialized || _isUpdatingUi)
                return;

            if (sender is CheckBox checkBox && checkBox.Tag is OtomeKairoConsoleAnimation animation)
            {
                animation.Enabled = true;
                SettingsChanged?.Invoke(this, EventArgs.Empty);
            }
        }

        /// <summary>
        /// アニメーションチェックボックスのアンチェック時の処理
        /// </summary>
        private void AnimationCheckBox_Unchecked(object sender, RoutedEventArgs e)
        {
            if (!_isInitialized || _isUpdatingUi)
                return;

            if (sender is CheckBox checkBox && checkBox.Tag is OtomeKairoConsoleAnimation animation)
            {
                animation.Enabled = false;
                SettingsChanged?.Invoke(this, EventArgs.Empty);
            }
        }

        /// <summary>
        /// アニメーション再生ボタンクリック時の処理
        /// </summary>
        private async void PlayAnimationButton_Click(object sender, RoutedEventArgs e)
        {
            if (sender is Button button && button.Tag is OtomeKairoConsoleAnimation animation)
            {
                if (_communicationService != null)
                {
                    try
                    {
                        // CocoroShellにアニメーション再生指示を送信
                        await _communicationService.SendAnimationToShellAsync(animation.AnimationName);
                    }
                    catch (Exception ex)
                    {
                        System.Diagnostics.Debug.WriteLine($"アニメーション再生エラー: {ex.Message}");
                        // エラー表示は省略（UIHelperが存在しない可能性があるため）
                        MessageBox.Show($"アニメーション再生エラー: {ex.Message}", "エラー",
                            MessageBoxButton.OK, MessageBoxImage.Error);
                    }
                }
                else
                {
                    MessageBox.Show("通信サービスが利用できません。", "通信エラー",
                        MessageBoxButton.OK, MessageBoxImage.Error);
                }
            }
        }

        /// <summary>
        /// アニメーションセット選択変更イベント
        /// </summary>
        private void AnimationSetComboBox_SelectionChanged(object sender, SelectionChangedEventArgs e)
        {
            if (!_isInitialized || _isUpdatingUi || AnimationSetComboBox.SelectedIndex < 0)
                return;

            var animSetting = _animationSettings[AnimationSetComboBox.SelectedIndex];
            if (animSetting != null)
            {
                _nameChangeTimer?.Stop();
                _isUpdatingUi = true;
                try
                {
                    // 名前とループ回数を更新
                    ApplyAnimationSetToInputs(animSetting);
                    UpdateAnimationListPanel(animSetting.Animations);
                }
                finally
                {
                    _isUpdatingUi = false;
                }

                SettingsChanged?.Invoke(this, EventArgs.Empty);
            }
        }

        /// <summary>
        /// アニメーションセット名のテキスト変更イベント（リアルタイム更新）
        /// </summary>
        private void AnimationSetNameTextBox_TextChanged(object sender, TextChangedEventArgs e)
        {
            if (!_isInitialized || _isUpdatingUi || AnimationSetComboBox.SelectedIndex < 0)
                return;

            var selectedIndex = AnimationSetComboBox.SelectedIndex;
            if (selectedIndex < 0 || selectedIndex >= _animationSettings.Count)
                return;

            var newName = AnimationSetNameTextBox.Text;
            if (string.IsNullOrWhiteSpace(newName) ||
                string.Equals(_animationSettings[selectedIndex].DisplayName, newName, StringComparison.Ordinal))
            {
                return;
            }

            _animationSettings[selectedIndex].DisplayName = newName;
            SettingsChanged?.Invoke(this, EventArgs.Empty);

            // ComboBox の表示名再描画だけをデバウンスする
            if (_nameChangeTimer != null)
            {
                _nameChangeTimer.Stop();
                _nameChangeTimer.Start();
            }
        }

        /// <summary>
        /// 名前変更タイマーのTickイベント（デバウンス処理）
        /// </summary>
        private void NameChangeTimer_Tick(object? sender, EventArgs e)
        {
            if (_nameChangeTimer != null)
            {
                _nameChangeTimer.Stop();
            }

            if (!_isInitialized || AnimationSetComboBox.SelectedIndex < 0)
                return;

            var selectedIndex = AnimationSetComboBox.SelectedIndex;
            if (selectedIndex >= 0 && selectedIndex < _animationSettings.Count)
            {
                RefreshAnimationSetComboBoxItems(selectedIndex);
            }
        }

        /// <summary>
        /// アニメーションセット名変更イベント
        /// </summary>
        private void AnimationSetNameTextBox_LostFocus(object sender, RoutedEventArgs e)
        {
            if (!_isInitialized || _isUpdatingUi || AnimationSetComboBox.SelectedIndex < 0)
                return;

            if (_nameChangeTimer != null && _nameChangeTimer.IsEnabled)
            {
                _nameChangeTimer.Stop();
                var selectedIndex = AnimationSetComboBox.SelectedIndex;
                if (selectedIndex >= 0 && selectedIndex < _animationSettings.Count)
                {
                    RefreshAnimationSetComboBoxItems(selectedIndex);
                }
            }
        }

        /// <summary>
        /// アニメーションセット追加ボタンクリック
        /// </summary>
        private void AddAnimationSetButton_Click(object sender, RoutedEventArgs e)
        {
            try
            {
                // 現在選択されているアニメーションセットをベースに新しいセットを作成
                OtomeKairoConsoleAnimationSet? sourceSet = null;
                if (AnimationSetComboBox.SelectedIndex >= 0 && AnimationSetComboBox.SelectedIndex < _animationSettings.Count)
                {
                    sourceSet = _animationSettings[AnimationSetComboBox.SelectedIndex];
                }
                else if (_animationSettings.Count > 0)
                {
                    sourceSet = _animationSettings[0];
                }

                var newAnimationSet = new OtomeKairoConsoleAnimationSet
                {
                    AnimationSetId = $"animation_set:{Guid.NewGuid():N}",
                    DisplayName = $"New Animation Set {_animationSettings.Count + 1}",
                    Animations = new List<OtomeKairoConsoleAnimation>()
                };

                // 既存のアニメーションセットからアニメーションをコピーして（全て有効にする）
                if (sourceSet != null)
                {
                    foreach (var animation in sourceSet.Animations)
                    {
                        newAnimationSet.Animations.Add(new OtomeKairoConsoleAnimation
                        {
                            DisplayName = animation.DisplayName,
                            AnimationType = animation.AnimationType,
                            AnimationName = animation.AnimationName,
                            Enabled = true  // デフォルトでは全て有効
                        });
                    }

                    // 姿勢変更ループ回数はデフォルト値30を設定
                    newAnimationSet.PostureChangeLoopCountStanding = 30;
                    newAnimationSet.PostureChangeLoopCountSittingFloor = 30;
                }

                _animationSettings.Add(newAnimationSet);

                _nameChangeTimer?.Stop();
                RefreshAnimationSetComboBoxItems(_animationSettings.Count - 1);
                _isUpdatingUi = true;
                try
                {
                    UpdateAnimationListPanel(newAnimationSet.Animations);
                    ApplyAnimationSetToInputs(newAnimationSet);
                }
                finally
                {
                    _isUpdatingUi = false;
                }

                SettingsChanged?.Invoke(this, EventArgs.Empty);
            }
            catch (Exception ex)
            {
                MessageBox.Show($"アニメーションセット追加エラー: {ex.Message}", "エラー",
                    MessageBoxButton.OK, MessageBoxImage.Error);
            }
        }

        /// <summary>
        /// アニメーションセット複製ボタンクリック
        /// </summary>
        private void DuplicateAnimationSetButton_Click(object sender, RoutedEventArgs e)
        {
            try
            {
                if (AnimationSetComboBox.SelectedIndex < 0 || AnimationSetComboBox.SelectedIndex >= _animationSettings.Count)
                    return;

                var sourceSet = _animationSettings[AnimationSetComboBox.SelectedIndex];

                // 複製するアニメーションセットの名前を生成
                var newName = sourceSet.DisplayName + "_copy";

                // 同名のアニメーションセットが既に存在する場合は番号を付ける
                int copyNumber = 1;
                while (_animationSettings.Any(s => s.DisplayName == newName))
                {
                    newName = $"{sourceSet.DisplayName}_copy{copyNumber}";
                    copyNumber++;
                }

                var newAnimationSet = new OtomeKairoConsoleAnimationSet
                {
                    AnimationSetId = $"animation_set:{Guid.NewGuid():N}",
                    DisplayName = newName,
                    Animations = new List<OtomeKairoConsoleAnimation>(),
                    PostureChangeLoopCountStanding = sourceSet.PostureChangeLoopCountStanding,
                    PostureChangeLoopCountSittingFloor = sourceSet.PostureChangeLoopCountSittingFloor
                };

                // アニメーションをコピー
                foreach (var animation in sourceSet.Animations)
                {
                    newAnimationSet.Animations.Add(new OtomeKairoConsoleAnimation
                    {
                        DisplayName = animation.DisplayName,
                        AnimationType = animation.AnimationType,
                        AnimationName = animation.AnimationName,
                        Enabled = animation.Enabled
                    });
                }

                _animationSettings.Add(newAnimationSet);

                _nameChangeTimer?.Stop();
                RefreshAnimationSetComboBoxItems(_animationSettings.Count - 1);
                _isUpdatingUi = true;
                try
                {
                    UpdateAnimationListPanel(newAnimationSet.Animations);
                    ApplyAnimationSetToInputs(newAnimationSet);
                }
                finally
                {
                    _isUpdatingUi = false;
                }

                SettingsChanged?.Invoke(this, EventArgs.Empty);
            }
            catch (Exception ex)
            {
                MessageBox.Show($"アニメーションセット複製エラー: {ex.Message}", "エラー",
                    MessageBoxButton.OK, MessageBoxImage.Error);
            }
        }

        /// <summary>
        /// アニメーションセット削除ボタンクリック
        /// </summary>
        private void DeleteAnimationSetButton_Click(object sender, RoutedEventArgs e)
        {
            try
            {
                if (AnimationSetComboBox.SelectedIndex < 0 || _animationSettings.Count <= 1)
                {
                    return;
                }

                var selectedIndex = AnimationSetComboBox.SelectedIndex;

                _animationSettings.RemoveAt(selectedIndex);

                _nameChangeTimer?.Stop();
                if (_animationSettings.Count > 0)
                {
                    var newIndex = Math.Min(selectedIndex, _animationSettings.Count - 1);
                    RefreshAnimationSetComboBoxItems(newIndex);
                    _isUpdatingUi = true;
                    try
                    {
                        ApplyAnimationSetToInputs(_animationSettings[newIndex]);
                        UpdateAnimationListPanel(_animationSettings[newIndex].Animations);
                    }
                    finally
                    {
                        _isUpdatingUi = false;
                    }
                }
                else
                {
                    RefreshAnimationSetComboBoxItems(-1);
                    AnimationListPanel.Children.Clear();
                }

                SettingsChanged?.Invoke(this, EventArgs.Empty);
            }
            catch (Exception ex)
            {
                MessageBox.Show($"アニメーションセット削除エラー: {ex.Message}", "エラー",
                    MessageBoxButton.OK, MessageBoxImage.Error);
            }
        }

        /// <summary>
        /// 立ち姿勢ループ回数変更イベント
        /// </summary>
        private void PostureChangeLoopCountStandingTextBox_TextChanged(object sender, TextChangedEventArgs e)
        {
            if (!_isInitialized || _isUpdatingUi || AnimationSetComboBox.SelectedIndex < 0)
                return;

            if (int.TryParse(PostureChangeLoopCountStandingTextBox.Text, out int value) &&
                _animationSettings[AnimationSetComboBox.SelectedIndex].PostureChangeLoopCountStanding != value)
            {
                _animationSettings[AnimationSetComboBox.SelectedIndex].PostureChangeLoopCountStanding = value;
                SettingsChanged?.Invoke(this, EventArgs.Empty);
            }
        }

        /// <summary>
        /// 座り姿勢ループ回数変更イベント
        /// </summary>
        private void PostureChangeLoopCountSittingFloorTextBox_TextChanged(object sender, TextChangedEventArgs e)
        {
            if (!_isInitialized || _isUpdatingUi || AnimationSetComboBox.SelectedIndex < 0)
                return;

            if (int.TryParse(PostureChangeLoopCountSittingFloorTextBox.Text, out int value) &&
                _animationSettings[AnimationSetComboBox.SelectedIndex].PostureChangeLoopCountSittingFloor != value)
            {
                _animationSettings[AnimationSetComboBox.SelectedIndex].PostureChangeLoopCountSittingFloor = value;
                SettingsChanged?.Invoke(this, EventArgs.Empty);
            }
        }

        /// <summary>
        /// 現在のアニメーション設定を取得
        /// </summary>
        public List<OtomeKairoConsoleAnimationSet> GetAnimationSettings()
        {
            return new List<OtomeKairoConsoleAnimationSet>(_animationSettings);
        }

        /// <summary>
        /// 現在選択中のアニメーションセットインデックスを取得
        /// </summary>
        public int GetCurrentAnimationSettingIndex()
        {
            return AnimationSetComboBox.SelectedIndex;
        }
    }
}
