using System.Collections.ObjectModel;
using System.Windows;
using System.Windows.Controls;
using Controls = System.Windows.Controls;
using System.Windows.Data;
using Input = System.Windows.Input;
using RealTimeTrans.Models;
using RealTimeTrans.Services;
using RealTimeTrans.SoundCaptions.Core;
using RealTimeTrans.SoundCaptions.Native;

namespace RealTimeTrans.UI;

/// <summary>
/// Settings tab for sound captions: rule table, custom key rules, overlay style and the event monitor.
/// </summary>
public partial class SettingsWindow
{
    private const string SoundMonitorOwner = "settings";
    private const int SoundEventLogSize = 50;

    private static readonly (CaptionDirection Value, string Label)[] DirectionOptions =
    {
        (CaptionDirection.None, "无"),
        (CaptionDirection.Left, "左"),
        (CaptionDirection.Right, "右"),
        (CaptionDirection.FollowCursor, "跟随光标"),
    };

    private readonly SoundEventMonitor _soundEventMonitor;
    private readonly ObservableCollection<SoundCaptionRule> _soundRules = new(); // The scene on screen
    private readonly List<SoundCaptionScene> _soundScenes = new();
    private SoundCaptionScene? _currentSoundScene;
    private bool _suppressSoundSceneChanged;
    private TextColorPicker? _captionColorPicker;
    private KeyChord? _pendingChord;
    private SoundCaptionEngine? _monitorEngine;
    private bool _isSoundMonitoring;

    private void PopulateSoundCaptions(SoundCaptionSettings settings)
    {
        ColSoundDirection.ItemsSource = DirectionOptions
            .Select(o => new { o.Value, o.Label })
            .ToList();

        // Edit copies, so Cancel leaves the live rules untouched.
        _soundScenes.AddRange(settings.Scenes.Select(s => s.Clone()));

        CollectionViewSource.GetDefaultView(_soundRules).GroupDescriptions
            .Add(new PropertyGroupDescription(nameof(SoundCaptionRule.CategoryName)));
        GridSoundRules.ItemsSource = _soundRules;

        RefreshSoundSceneList();
        LoadSoundScene(_soundScenes.FirstOrDefault(s => s.Name == settings.ActiveScene) ?? _soundScenes[0]);

        _captionColorPicker = new TextColorPicker(PickerCaptionColor, (Style)FindResource("Swatch"), settings.TextColor);

        SliderCaptionFontSize.Value = settings.FontSize;
        SliderCaptionSeconds.Value = settings.DisplaySeconds;
        SliderCaptionRows.Value = settings.MaxRows;
        SliderCaptionBg.Value = settings.BackgroundOpacity;
    }

    private void RefreshSoundSceneList()
    {
        _suppressSoundSceneChanged = true;
        CmbSoundScene.Items.Clear();
        foreach (var scene in _soundScenes)
            CmbSoundScene.Items.Add(scene.Name);
        if (_currentSoundScene != null)
            CmbSoundScene.SelectedIndex = _soundScenes.IndexOf(_currentSoundScene);
        _suppressSoundSceneChanged = false;
    }

    private void LoadSoundScene(SoundCaptionScene scene)
    {
        _currentSoundScene = scene;

        _soundRules.Clear();
        foreach (var rule in scene.Rules)
            _soundRules.Add(rule.Clone());

        TxtSoundSceneName.Text = scene.Name;

        _suppressSoundSceneChanged = true;
        CmbSoundScene.SelectedIndex = _soundScenes.IndexOf(scene);
        _suppressSoundSceneChanged = false;
    }

    private void StoreCurrentSoundScene()
    {
        if (_currentSoundScene != null)
            _currentSoundScene.Rules = _soundRules.Select(r => r.Clone()).ToList();
    }

    private void SoundSceneSelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_suppressSoundSceneChanged || CmbSoundScene.SelectedIndex < 0)
            return;

        if (!CommitSoundRuleEdits())
        {
            _suppressSoundSceneChanged = true;
            CmbSoundScene.SelectedIndex = _soundScenes.IndexOf(_currentSoundScene!);
            _suppressSoundSceneChanged = false;
            return;
        }

        StopSoundMonitor();
        StoreCurrentSoundScene();
        LoadSoundScene(_soundScenes[CmbSoundScene.SelectedIndex]);
    }

    private void SoundSceneNameLostFocus(object sender, RoutedEventArgs e)
    {
        if (_currentSoundScene == null)
            return;

        var name = TxtSoundSceneName.Text.Trim();
        if (name == _currentSoundScene.Name)
            return;

        if (name.Length == 0 || _soundScenes.Any(s => s.Name == name))
        {
            TxtStatus.Text = name.Length == 0 ? "场景名称不能为空。" : $"已经有叫“{name}”的场景了。";
            TxtSoundSceneName.Text = _currentSoundScene.Name;
            return;
        }

        _currentSoundScene.Name = name;
        RefreshSoundSceneList();
    }

    private void NewSoundSceneClick(object sender, RoutedEventArgs e)
    {
        if (!CommitSoundRuleEdits())
            return;

        StopSoundMonitor();
        StoreCurrentSoundScene();

        var number = _soundScenes.Count + 1;
        while (_soundScenes.Any(s => s.Name == $"场景 {number}"))
            number++;

        var scene = _currentSoundScene!.Clone();
        scene.Name = $"场景 {number}";
        _soundScenes.Add(scene);

        _currentSoundScene = scene;
        RefreshSoundSceneList();
        LoadSoundScene(scene);
    }

    private void DeleteSoundSceneClick(object sender, RoutedEventArgs e)
    {
        if (_soundScenes.Count <= 1)
        {
            TxtStatus.Text = "至少要保留一个场景。";
            return;
        }

        StopSoundMonitor();
        GridSoundRules.CancelEdit();

        var index = _soundScenes.IndexOf(_currentSoundScene!);
        _soundScenes.RemoveAt(index);

        _currentSoundScene = _soundScenes[Math.Min(index, _soundScenes.Count - 1)];
        RefreshSoundSceneList();
        LoadSoundScene(_currentSoundScene);
    }

    private bool CommitSoundRuleEdits()
    {
        // Commit the open cell, then its row. This fails when a cell holds an invalid value.
        var committed = GridSoundRules.CommitEdit(DataGridEditingUnit.Cell, true)
                        && GridSoundRules.CommitEdit(DataGridEditingUnit.Row, true);
        if (!committed)
        {
            SettingsTabs.SelectedItem = SoundCaptionTab;
            TxtStatus.Text = "音效提示表格里有无效内容，冷却时间要填整数。";
        }
        return committed;
    }

    private void ApplySoundCaptionForm(SoundCaptionSettings target)
    {
        StoreCurrentSoundScene();
        target.Scenes = _soundScenes.Select(s => s.Clone()).ToList();
        target.ActiveScene = _currentSoundScene?.Name ?? string.Empty;
        target.Rules = null;
        target.TextColor = _captionColorPicker!.Value;
        target.FontSize = SliderCaptionFontSize.Value;
        target.DisplaySeconds = SliderCaptionSeconds.Value;
        target.MaxRows = (int)SliderCaptionRows.Value;
        target.BackgroundOpacity = Math.Round(SliderCaptionBg.Value, 2);
    }

    private void AppModeChanged(object sender, RoutedEventArgs e)
    {
        // Fires during InitializeComponent, before these controls exist.
        if (TestConnectionBtn != null && SettingsTabs != null)
            UpdateModeUi();
    }

    private void UpdateModeUi()
    {
        var mode = GetSelectedMode();
        var translationPages = mode.UsesTranslation() ? Visibility.Visible : Visibility.Collapsed;

        // Only show what the chosen mode uses. Connection tests only apply to the translation services.
        TabStt.Visibility = translationPages;
        TabTranslator.Visibility = translationPages;
        TabLanguage.Visibility = translationPages;
        TabStyle.Visibility = translationPages;
        TabContext.Visibility = translationPages;
        TestConnectionBtn.Visibility = translationPages;
        SoundCaptionTab.Visibility = mode.UsesSoundCaptions() ? Visibility.Visible : Visibility.Collapsed;

        // Keep the current page if it is still there.
        if (SettingsTabs.SelectedItem is not TabItem { Visibility: Visibility.Visible })
            SettingsTabs.SelectedItem = mode.UsesTranslation() ? TabStt : SoundCaptionTab;
    }

    private void SoundChord_PreviewKeyDown(object sender, Input.KeyEventArgs e)
    {
        e.Handled = true;

        if (ReadChord(e) is not { } chord)
            return;

        _pendingChord = chord;
        TxtSoundChord.Text = chord.ToString();
    }

    /// <summary>
    /// The key combination being pressed. A modifier counts as a key of its own (Shift to sprint);
    /// pressing another key next replaces it with the combination.
    /// </summary>
    private static KeyChord? ReadChord(Input.KeyEventArgs e)
    {
        var key = e.Key == Input.Key.System ? e.SystemKey : e.Key;
        if (key is Input.Key.LWin or Input.Key.RWin or Input.Key.ImeProcessed or Input.Key.None)
            return null;

        var modifiers = KeyModifiers.None;
        var wpfModifiers = Input.Keyboard.Modifiers;
        if (wpfModifiers.HasFlag(Input.ModifierKeys.Control)) modifiers |= KeyModifiers.Ctrl;
        if (wpfModifiers.HasFlag(Input.ModifierKeys.Shift)) modifiers |= KeyModifiers.Shift;
        if (wpfModifiers.HasFlag(Input.ModifierKeys.Alt)) modifiers |= KeyModifiers.Alt;
        if (wpfModifiers.HasFlag(Input.ModifierKeys.Windows)) modifiers |= KeyModifiers.Win;

        var (virtualKey, own) = key switch
        {
            Input.Key.LeftShift or Input.Key.RightShift => (0x10, KeyModifiers.Shift),
            Input.Key.LeftCtrl or Input.Key.RightCtrl => (0x11, KeyModifiers.Ctrl),
            Input.Key.LeftAlt or Input.Key.RightAlt => (0x12, KeyModifiers.Alt),
            _ => (Input.KeyInterop.VirtualKeyFromKey(key), KeyModifiers.None),
        };

        return new KeyChord(modifiers & ~own, virtualKey);
    }

    private void HotkeyBox_PreviewKeyDown(object sender, Input.KeyEventArgs e)
    {
        e.Handled = true;

        if (sender is not Controls.TextBox box || ReadChord(e) is not { } chord)
            return;

        // Still holding only modifiers: wait for the actual key.
        if (chord.VirtualKey is 0x10 or 0x11 or 0x12)
            return;

        if (!HotkeyRules.IsAllowed(chord))
        {
            TxtStatus.Text = $"{chord} 会影响正常打字，全局快捷键要带 Ctrl、Alt 或 Win（功能键除外）。";
            return;
        }

        var text = chord.ToString();
        if (new[] { TxtHotkeyToggle, TxtHotkeyPause, TxtHotkeySettings }.Any(other => other != box && other.Text == text))
        {
            TxtStatus.Text = $"{text} 已经分配给其他操作了。";
            return;
        }

        box.Text = text;
        TxtStatus.Text = string.Empty;
    }

    private void ClearHotkeyClick(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement { Tag: string name } && FindName(name) is Controls.TextBox box)
            box.Clear();
    }

    private void AddSoundRuleClick(object sender, RoutedEventArgs e)
    {
        if (_pendingChord is not { } chord)
        {
            TxtStatus.Text = "请先点按键框，再按下想设置的按键。";
            return;
        }

        var text = TxtSoundChordText.Text.Trim();
        if (text.Length == 0)
        {
            TxtStatus.Text = "请填写要显示的文字。";
            return;
        }

        var chordText = chord.ToString();
        if (_soundRules.Any(r => r.KeyChord == chordText))
        {
            TxtStatus.Text = $"按键 {chordText} 已经有规则了，可以直接在表格里改。";
            return;
        }

        var rule = new SoundCaptionRule { KeyChord = chordText, Text = text, CooldownMs = 30 };
        _soundRules.Add(rule);
        GridSoundRules.ScrollIntoView(rule);
        GridSoundRules.SelectedItem = rule;

        _pendingChord = null;
        TxtSoundChord.Text = string.Empty;
        TxtSoundChordText.Text = string.Empty;
        TxtStatus.Text = string.Empty;
    }

    private void DeleteSoundRuleClick(object sender, RoutedEventArgs e)
    {
        if (GridSoundRules.SelectedItem is not SoundCaptionRule rule)
            return;

        if (rule.Kind != null)
        {
            TxtStatus.Text = "预设事件不能删除，取消勾选“启用”即可关闭。";
            return;
        }

        _soundRules.Remove(rule);
    }

    private void ResetSoundRulesClick(object sender, RoutedEventArgs e)
    {
        if (!CommitSoundRuleEdits())
            return;

        var rules = SoundCaptionPresets.ResetRules(_currentSoundScene?.Name ?? string.Empty, _soundRules.ToList());
        _soundRules.Clear();
        foreach (var rule in rules)
            _soundRules.Add(rule);
    }

    private void SoundMonitorClick(object sender, RoutedEventArgs e)
    {
        if (_isSoundMonitoring)
        {
            StopSoundMonitor();
            return;
        }

        if (!CommitSoundRuleEdits())
            return;

        _monitorEngine = new SoundCaptionEngine(_soundRules);
        LstSoundEvents.Items.Clear();

        _soundEventMonitor.EventRaised += OnMonitorEvent;
        _soundEventMonitor.Acquire(SoundMonitorOwner, SoundCaptionPresets.RequiredKinds(_soundRules));
        _isSoundMonitoring = true;
        BtnSoundMonitor.Content = "停止事件监视";
    }

    private void StopSoundMonitor()
    {
        if (!_isSoundMonitoring)
            return;

        _soundEventMonitor.EventRaised -= OnMonitorEvent;
        _soundEventMonitor.Release(SoundMonitorOwner);
        _isSoundMonitoring = false;
        _monitorEngine = null;
        BtnSoundMonitor.Content = "开始事件监视";
    }

    // Monitor thread. The log shows the event category and caption, never which key was pressed.
    private void OnMonitorEvent(SoundEvent e)
    {
        Dispatcher.BeginInvoke(() =>
        {
            if (_monitorEngine?.Process(e, Environment.TickCount64) is not { } caption)
                return;

            var line = $"{DateTime.Now:HH:mm:ss}  {SoundCaptionPresets.EventName(e.Kind)} → {caption.Text}";
            LstSoundEvents.Items.Insert(0, line);
            while (LstSoundEvents.Items.Count > SoundEventLogSize)
                LstSoundEvents.Items.RemoveAt(LstSoundEvents.Items.Count - 1);
        });
    }
}
