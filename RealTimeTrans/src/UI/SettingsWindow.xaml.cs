using System.Windows;
using System.Windows.Controls;
using RealTimeTrans.Models;
using RealTimeTrans.Pipeline;
using RealTimeTrans.SoundCaptions.Native;
using RealTimeTrans.STT;
using RealTimeTrans.Translation;

namespace RealTimeTrans.UI;

/// <summary>
/// Settings dialog with an app mode switch and sidebar pages. Translation mode shows STT, Translator,
/// Language, Style and Context; sound caption mode shows its own page (SettingsWindow.SoundCaptions.cs).
/// Supports real connection testing, model download with progress,
/// and multi-LLM config management. Returns DialogResult=true on save.
/// </summary>
public partial class SettingsWindow : Window
{
    private readonly AppConfig _original;
    private TextColorPicker? _translatedColorPicker;
    private TextColorPicker? _originalColorPicker;
    private static readonly string[] VoskModelKeys = VoskStreamingService.ModelDescriptions.Keys.ToArray();

    // Language list: (DisplayName, ISO 639-1 Code)
    // Vosk only supports en and zh
    private static readonly (string Display, string Code)[] SourceLanguages = new[]
    {
        ("English", "en"),
        ("中文 (Chinese)", "zh"),
        ("中英混合 (Chinese + English)", TargetLanguageText.MixedSourceCode),
        ("日本語 (Japanese)", "ja"),
        ("한국어 (Korean)", "ko"),
        ("Français (French)", "fr"),
        ("Deutsch (German)", "de"),
        ("Русский (Russian)", "ru"),
        ("العربية (Arabic)", "ar"),
        ("Auto Detect", "auto"),
    };

    private static readonly (string Display, string Code)[] TargetLanguages = new[]
    {
        ("中文 (Chinese)", "zh"),
        ("English", "en"),
        ("日本語 (Japanese)", "ja"),
        ("한국어 (Korean)", "ko"),
        ("Français (French)", "fr"),
        ("Deutsch (German)", "de"),
        ("Русский (Russian)", "ru"),
        ("العربية (Arabic)", "ar"),
    };

    private static readonly HashSet<string> VoskSupportedLangs = new() { "en", "zh" };

    // Whisper model options per language: (Display label, model name, size in bytes)
    // en uses "base" as small (better for English), others use "small" (better multilingual)
    private static (string Display, string Model, long Size)[] GetWhisperModelsForLang(string langCode)
    {
        return langCode switch
        {
            "en" => new[]
            {
                ("Small — base (~142MB)", "base", 142_000_000L),
                ("Large — medium (~1.5GB)", "medium", 1_500_000_000L),
            },
            _ => new[]
            {
                ("Small — small (~466MB)", "small", 466_000_000L),
                ("Large — medium (~1.5GB)", "medium", 1_500_000_000L),
            },
        };
    }

    public AppConfig Result { get; private set; }
    private CancellationTokenSource? _downloadCts; // For cancelling model downloads
    private List<TranslatorLlmConfig> _llmConfigs = new();
    private bool _suppressLlmSelectionChanged; // Prevents recursive SelectionChanged during programmatic updates
    private List<TranslationContext> _contextConfigs = new();
    private bool _suppressContextSelectionChanged;

    public SettingsWindow(AppConfig current, SoundEventMonitor soundEventMonitor, AppMode? preselectedMode = null)
    {
        try
        {
            InitializeComponent();
        }
        catch (Exception ex)
        {
            System.Diagnostics.Debug.WriteLine($"InitializeComponent failed: {ex}");
            throw;
        }

        Result = current ?? new AppConfig();
        _original = Result;
        _soundEventMonitor = soundEventMonitor;
        Closed += (_, _) => StopSoundMonitor();

        // Populate language ComboBoxes
        foreach (var (display, code) in SourceLanguages)
            CmbSourceLang.Items.Add(new ComboBoxItem { Content = display, Tag = code });
        foreach (var (display, code) in TargetLanguages)
            CmbTargetLang.Items.Add(new ComboBoxItem { Content = display, Tag = code });

        try
        {
            PopulateFields(Result);
            PopulateSoundCaptions(Result.SoundCaptions);
            var modeRadio = (preselectedMode ?? Result.Mode) switch
            {
                AppMode.SoundCaption => RadioModeSoundCaption,
                AppMode.Both => RadioModeBoth,
                _ => RadioModeTranslation,
            };
            modeRadio.IsChecked = true;
            UpdateModeUi();
        }
        catch (Exception ex)
        {
            System.Diagnostics.Debug.WriteLine($"PopulateFields failed: {ex}");
        }

        try
        {
            UpdateModelStatus();
            UpdateVoskModelStatus();
        }
        catch (Exception ex)
        {
            System.Diagnostics.Debug.WriteLine($"Model status update failed: {ex}");
        }
    }

    private void PopulateFields(AppConfig config)
    {
        var swatchStyle = (Style)FindResource("Swatch");
        _translatedColorPicker = new TextColorPicker(PickerTranslatedColor, swatchStyle, config.SubtitleTranslatedColor);
        _originalColorPicker = new TextColorPicker(PickerOriginalColor, swatchStyle, config.SubtitleOriginalColor);
        _translatedColorPicker.Changed += UpdatePreview;
        _originalColorPicker.Changed += UpdatePreview;

        RadioCloud.IsChecked = config.SttProvider == SttProviderType.Cloud;
        RadioLocal.IsChecked = config.SttProvider == SttProviderType.Local;
        RadioDeepgram.IsChecked = config.SttProvider == SttProviderType.StreamingDeepgram;
        RadioVosk.IsChecked = config.SttProvider == SttProviderType.StreamingVosk;

        TxtCloudBaseUrl.Text = config.CloudSttBaseUrl;
        TxtCloudApiKey.Password = config.CloudSttApiKey;
        TxtCloudModel.Text = config.CloudSttModel;

        TxtDeepgramApiKey.Password = config.DeepgramApiKey;
        TxtDeepgramModel.Text = config.DeepgramModel;

        // Set language selection first, then populate model lists based on language
        var srcCode = string.IsNullOrWhiteSpace(config.SourceLangCode) ? "en" : config.SourceLangCode;
        var srcIdx = Array.FindIndex(SourceLanguages, l => l.Code == srcCode);
        CmbSourceLang.SelectedIndex = srcIdx >= 0 ? srcIdx : 0;

        var tgtIdx = Array.FindIndex(TargetLanguages, l => l.Display == config.TargetLang || l.Code == GetLangCode(config.TargetLang));
        if (tgtIdx < 0) tgtIdx = 0;
        CmbTargetLang.SelectedIndex = tgtIdx;

        // Populate model lists based on selected source language
        UpdateModelListsForLanguage(tryPreserveModel: false);

        // Set Whisper model from config
        var whisperModels = GetWhisperModelsForLang(GetSelectedSourceLangCode());
        var whisperIdx = Array.FindIndex(whisperModels, m => m.Model == config.LocalWhisperModel);
        if (whisperIdx >= 0) CmbLocalModel.SelectedIndex = whisperIdx;

        // Set Vosk model from config
        for (int i = 0; i < CmbVoskModel.Items.Count; i++)
        {
            if (CmbVoskModel.Items[i] is ComboBoxItem item && item.Tag is string tag && tag == config.VoskModelPath)
            {
                CmbVoskModel.SelectedIndex = i;
                break;
            }
        }

        // Load translator LLM configs
        _llmConfigs = config.TranslatorLlms?.ToList() ?? new List<TranslatorLlmConfig>();
        CmbTranslatorLlm.Items.Clear();
        foreach (var llm in _llmConfigs)
            CmbTranslatorLlm.Items.Add(llm.Name);

        if (_llmConfigs.Count == 0)
        {
            // Create default from flat fields
            var defaultConfig = new TranslatorLlmConfig
            {
                Name = "Default",
                BaseUrl = config.TranslatorBaseUrl,
                ApiKey = config.TranslatorApiKey,
                Model = config.TranslatorModel
            };
            _llmConfigs.Add(defaultConfig);
            CmbTranslatorLlm.Items.Add(defaultConfig.Name);
        }

        var activeIdx = _llmConfigs.FindIndex(c => c.Name == config.ActiveTranslatorLlm);
        if (activeIdx < 0) activeIdx = 0;
        _suppressLlmSelectionChanged = true;
        CmbTranslatorLlm.SelectedIndex = activeIdx;
        _suppressLlmSelectionChanged = false;
        LoadLlmConfigToForm(_llmConfigs[activeIdx]);

        SliderOriginalFontSize.Value = config.OriginalFontSize;
        LblOriginalFontSize.Text = config.OriginalFontSize.ToString("0");
        SliderTranslatedFontSize.Value = config.TranslatedFontSize;
        LblTranslatedFontSize.Text = config.TranslatedFontSize.ToString("0");
        SliderOpacity.Value = config.SubtitleOpacity;
        LblOpacity.Text = config.SubtitleOpacity.ToString("0.00");
        SliderMaxEntries.Value = config.SubtitleMaxEntries;
        ChkTransparentIdle.IsChecked = config.SubtitleTransparentWhenIdle;
        TxtHotkeyToggle.Text = config.HotkeyToggleOverlay;
        TxtHotkeyPause.Text = config.HotkeyPause;
        TxtHotkeySettings.Text = config.HotkeySettings;
        ChkSkipTargetLanguage.IsChecked = config.SkipTranslationForTargetLanguage;
        ChkIgnoreSystemVolume.IsChecked = config.CaptureIgnoresSystemVolume;

        // Background color
        BgBlack.IsChecked = config.SubtitleBgColor == "#000000";
        BgDarkGray.IsChecked = config.SubtitleBgColor == "#333333";
        BgDarkBlue.IsChecked = config.SubtitleBgColor == "#1A237E";
        BgDarkGreen.IsChecked = config.SubtitleBgColor == "#1B5E20";
        BgDarkRed.IsChecked = config.SubtitleBgColor == "#B71C1C";
        if (!new[] { BgBlack, BgDarkGray, BgDarkBlue, BgDarkGreen, BgDarkRed }
                .Any(r => r.IsChecked == true))
            BgBlack.IsChecked = true;

        SliderBgOpacity.Value = config.SubtitleBgOpacity;
        LblBgOpacity.Text = config.SubtitleBgOpacity.ToString("0.00");

        // Load context configs
        _contextConfigs = config.TranslationContexts?.ToList() ?? new List<TranslationContext>();
        if (_contextConfigs.Count == 0)
        {
            _contextConfigs.AddRange(GetDefaultContexts());
        }
        CmbContext.Items.Clear();
        foreach (var ctx in _contextConfigs)
            CmbContext.Items.Add(ctx.Name);

        var activeCtxIdx = _contextConfigs.FindIndex(c => c.Name == config.ActiveContext);
        if (activeCtxIdx < 0) activeCtxIdx = 0;
        _suppressContextSelectionChanged = true;
        CmbContext.SelectedIndex = activeCtxIdx;
        _suppressContextSelectionChanged = false;
        LoadContextToForm(_contextConfigs[activeCtxIdx]);

        UpdatePreview();
    }

    private string GetSelectedModelName()
    {
        if (CmbLocalModel.SelectedItem is ComboBoxItem item && item.Tag is string tag)
            return tag;
        return "small";
    }

    private string GetSelectedVoskModelName()
    {
        if (CmbVoskModel.SelectedItem is ComboBoxItem item && item.Tag is string tag)
            return tag;
        return VoskModelKeys.Length > 2 ? VoskModelKeys[2] : VoskModelKeys[0];
    }

    private static string GetLangCode(string displayName)
    {
        var match = SourceLanguages.FirstOrDefault(l => l.Display == displayName);
        return match.Code ?? "en";
    }

    private string GetSelectedSourceLangCode()
    {
        if (CmbSourceLang.SelectedItem is ComboBoxItem item && item.Tag is string code)
            return code;
        return "en";
    }

    private string GetSelectedSourceLangDisplay()
    {
        if (CmbSourceLang.SelectedItem is ComboBoxItem item)
            return item.Content.ToString() ?? "English";
        return "English";
    }

    private string GetSelectedTargetLangDisplay()
    {
        if (CmbTargetLang.SelectedItem is ComboBoxItem item)
            return item.Content.ToString() ?? "Chinese";
        return "Chinese";
    }

    private void UpdateModelStatus()
    {
        var modelName = GetSelectedModelName();
        var downloaded = LocalWhisperService.IsModelDownloaded(modelName);

        if (downloaded)
        {
            var actualSize = LocalWhisperService.GetModelActualSize(modelName);
            TxtModelStatus.Text = $"模型已下载 ({actualSize / 1024 / 1024} MB)";
            TxtModelStatus.Foreground = System.Windows.Media.Brushes.Green;
            BtnDownloadModel.Content = "重新下载";
            BtnDownloadModel.IsEnabled = true;
        }
        else
        {
            var expectedSize = LocalWhisperService.GetModelExpectedSize(modelName);
            TxtModelStatus.Text = expectedSize > 0
                ? $"模型未下载 (约 {expectedSize / 1024 / 1024} MB)"
                : "模型未下载";
            TxtModelStatus.Foreground = System.Windows.Media.Brushes.Red;
            BtnDownloadModel.Content = "下载模型";
            BtnDownloadModel.IsEnabled = true;
        }

        TxtLocalModelPath.Text = $"保存路径: {LocalWhisperService.ModelsDir}";
        ModelProgressBar.Visibility = Visibility.Collapsed;
    }

    private void UpdateVoskModelStatus()
    {
        var modelName = GetSelectedVoskModelName();
        var downloaded = VoskStreamingService.IsModelDownloaded(modelName);

        if (downloaded)
        {
            TxtVoskModelStatus.Text = "模型已下载";
            TxtVoskModelStatus.Foreground = System.Windows.Media.Brushes.Green;
            BtnDownloadVoskModel.Content = "重新下载";
        }
        else
        {
            TxtVoskModelStatus.Text = "模型未下载";
            TxtVoskModelStatus.Foreground = System.Windows.Media.Brushes.Orange;
            BtnDownloadVoskModel.Content = "下载模型";
        }

        TxtVoskSavePath.Text = $"保存路径: {VoskStreamingService.ModelsDir}";
        VoskModelProgressBar.Visibility = Visibility.Collapsed;
    }

    private void LocalModelSelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (TxtModelStatus != null)
            UpdateModelStatus();
    }

    private void VoskModelSelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (TxtVoskModelStatus != null)
            UpdateVoskModelStatus();
    }

    private void LanguageSelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        UpdateModelListsForLanguage(tryPreserveModel: true);
        UpdateLanguageWarning();
    }

    private async void DownloadModelClick(object sender, RoutedEventArgs e)
    {
        var modelName = GetSelectedModelName();

        BtnDownloadModel.IsEnabled = false;
        BtnDownloadModel.Content = "下载中...";
        ModelProgressBar.Visibility = Visibility.Visible;
        ModelProgressBar.Value = 0;
        TxtModelStatus.Text = $"正在下载 ggml-{modelName}.bin ...";
        TxtModelStatus.Foreground = System.Windows.Media.Brushes.Orange;

        _downloadCts?.Cancel();
        _downloadCts = new CancellationTokenSource();

        var progress = new Progress<double>(p =>
        {
            ModelProgressBar.Value = p * 100;
            TxtModelStatus.Text = $"正在下载... {p:P0}";
        });

        try
        {
            await LocalWhisperService.DownloadModelAsync(modelName, progress, _downloadCts.Token);
            TxtModelStatus.Text = "下载完成!";
            TxtModelStatus.Foreground = System.Windows.Media.Brushes.Green;
            BtnDownloadModel.Content = "重新下载";
        }
        catch (OperationCanceledException)
        {
            TxtModelStatus.Text = "下载已取消";
            TxtModelStatus.Foreground = System.Windows.Media.Brushes.Gray;
            BtnDownloadModel.Content = "下载模型";
        }
        catch (Exception ex)
        {
            TxtModelStatus.Text = $"下载失败: {ex.Message}";
            TxtModelStatus.Foreground = System.Windows.Media.Brushes.Red;
            BtnDownloadModel.Content = "重试下载";
        }
        finally
        {
            BtnDownloadModel.IsEnabled = true;
            ModelProgressBar.Visibility = Visibility.Collapsed;
        }
    }

    private async void DownloadVoskModelClick(object sender, RoutedEventArgs e)
    {
        var modelName = GetSelectedVoskModelName();

        BtnDownloadVoskModel.IsEnabled = false;
        BtnDownloadVoskModel.Content = "下载中...";
        VoskModelProgressBar.Visibility = Visibility.Visible;
        VoskModelProgressBar.Value = 0;
        TxtVoskModelStatus.Text = $"正在下载 {modelName} ...";
        TxtVoskModelStatus.Foreground = System.Windows.Media.Brushes.Orange;

        _downloadCts?.Cancel();
        _downloadCts = new CancellationTokenSource();

        var progress = new Progress<double>(p =>
        {
            VoskModelProgressBar.Value = p * 100;
            TxtVoskModelStatus.Text = $"正在下载... {p:P0}";
        });

        try
        {
            await VoskStreamingService.DownloadModelAsync(modelName, progress, _downloadCts.Token);
            TxtVoskModelStatus.Text = "下载完成!";
            TxtVoskModelStatus.Foreground = System.Windows.Media.Brushes.Green;
            BtnDownloadVoskModel.Content = "重新下载";
        }
        catch (OperationCanceledException)
        {
            TxtVoskModelStatus.Text = "下载已取消";
            TxtVoskModelStatus.Foreground = System.Windows.Media.Brushes.Gray;
            BtnDownloadVoskModel.Content = "下载模型";
        }
        catch (Exception ex)
        {
            TxtVoskModelStatus.Text = $"下载失败: {ex.Message}";
            TxtVoskModelStatus.Foreground = System.Windows.Media.Brushes.Red;
            BtnDownloadVoskModel.Content = "重试下载";
        }
        finally
        {
            BtnDownloadVoskModel.IsEnabled = true;
            VoskModelProgressBar.Visibility = Visibility.Collapsed;
        }
    }

    private void SttProviderChanged(object sender, RoutedEventArgs e)
    {
        if (CloudPanel == null || LocalPanel == null || DeepgramPanel == null || VoskPanel == null)
            return;

        CloudPanel.Visibility = Visibility.Collapsed;
        LocalPanel.Visibility = Visibility.Collapsed;
        DeepgramPanel.Visibility = Visibility.Collapsed;
        VoskPanel.Visibility = Visibility.Collapsed;

        if (RadioCloud.IsChecked == true)
            CloudPanel.Visibility = Visibility.Visible;
        else if (RadioLocal.IsChecked == true)
        {
            LocalPanel.Visibility = Visibility.Visible;
            UpdateModelStatus();
        }
        else if (RadioDeepgram.IsChecked == true)
            DeepgramPanel.Visibility = Visibility.Visible;
        else if (RadioVosk.IsChecked == true)
        {
            VoskPanel.Visibility = Visibility.Visible;
            UpdateVoskModelStatus();
        }

        UpdateLanguageWarning();
    }

    private void UpdateLanguageWarning()
    {
        if (TxtLangWarning == null) return;

        var langCode = GetSelectedSourceLangCode();
        var isVosk = RadioVosk.IsChecked == true;
        var isMixed = langCode == TargetLanguageText.MixedSourceCode;

        string? warning = null;
        if (isVosk && !VoskSupportedLangs.Contains(langCode))
            warning = $"⚠ Vosk 仅支持中文和英文识别，一次只能用一种。当前选择的语言 ({GetSelectedSourceLangDisplay()}) 可能无法正常工作。建议切换到 English 或中文，或使用其他 STT 提供商。";
        else if (isMixed && RadioDeepgram.IsChecked == true)
            warning = "中英混合会自动使用 Deepgram 的 nova-3 多语言模型，不受上面填写的模型影响。";
        else if (isMixed)
            warning = "⚠ Whisper 每段只判断一种语言，同一句里中英混说时效果可能较差。混说场景建议用 Deepgram。";

        TxtLangWarning.Text = warning ?? string.Empty;
        TxtLangWarning.Visibility = warning != null ? Visibility.Visible : Visibility.Collapsed;

        // Vosk panel language hint
        if (TxtVoskLangHint != null)
            TxtVoskLangHint.Visibility = !VoskSupportedLangs.Contains(langCode) ? Visibility.Visible : Visibility.Collapsed;
    }

    /// <summary>
    /// Repopulates Whisper and Vosk model ComboBoxes based on the selected source language.
    /// </summary>
    /// <param name="tryPreserveModel">If true, tries to keep the previously selected model.</param>
    private void UpdateModelListsForLanguage(bool tryPreserveModel)
    {
        var langCode = GetSelectedSourceLangCode();

        // --- Whisper models ---
        var prevWhisperModel = tryPreserveModel && CmbLocalModel.SelectedItem is ComboBoxItem wi && wi.Tag is string wt ? wt : null;
        CmbLocalModel.Items.Clear();
        var whisperModels = GetWhisperModelsForLang(langCode);
        foreach (var (display, model, _) in whisperModels)
            CmbLocalModel.Items.Add(new ComboBoxItem { Content = display, Tag = model });

        if (tryPreserveModel && prevWhisperModel != null)
        {
            var idx = Array.FindIndex(whisperModels, m => m.Model == prevWhisperModel);
            CmbLocalModel.SelectedIndex = idx >= 0 ? idx : 0;
        }
        else if (CmbLocalModel.Items.Count > 0)
        {
            CmbLocalModel.SelectedIndex = 0;
        }

        // --- Vosk models ---
        var prevVoskModel = tryPreserveModel && CmbVoskModel.SelectedItem is ComboBoxItem vi && vi.Tag is string vt ? vt : null;
        CmbVoskModel.Items.Clear();
        var voskModels = VoskStreamingService.GetModelsForLanguage(langCode);
        if (voskModels.HasValue)
        {
            var (small, large) = voskModels.Value;
            if (VoskStreamingService.ModelDescriptions.TryGetValue(small, out var smallDesc))
                CmbVoskModel.Items.Add(new ComboBoxItem { Content = $"小 — {smallDesc}", Tag = small });
            if (VoskStreamingService.ModelDescriptions.TryGetValue(large, out var largeDesc))
                CmbVoskModel.Items.Add(new ComboBoxItem { Content = $"大 — {largeDesc}", Tag = large });
        }

        if (tryPreserveModel && prevVoskModel != null)
        {
            for (int i = 0; i < CmbVoskModel.Items.Count; i++)
            {
                if (CmbVoskModel.Items[i] is ComboBoxItem item && item.Tag is string tag && tag == prevVoskModel)
                {
                    CmbVoskModel.SelectedIndex = i;
                    break;
                }
            }
            if (CmbVoskModel.SelectedIndex < 0 && CmbVoskModel.Items.Count > 0)
                CmbVoskModel.SelectedIndex = 0;
        }
        else if (CmbVoskModel.Items.Count > 0)
        {
            CmbVoskModel.SelectedIndex = 0;
        }

        // Update status displays
        if (TxtModelStatus != null) UpdateModelStatus();
        if (TxtVoskModelStatus != null) UpdateVoskModelStatus();
    }

    private async void TestConnectionClick(object sender, RoutedEventArgs e)
    {
        TxtStatus.Text = string.Empty;
        var errors = new List<string>();

        if (RadioCloud.IsChecked == true)
        {
            if (string.IsNullOrWhiteSpace(TxtCloudBaseUrl.Text))
                errors.Add("请填写云端识别的 Base URL。");
            if (string.IsNullOrWhiteSpace(TxtCloudApiKey.Password))
                errors.Add("请填写云端识别的 API Key。");
            if (string.IsNullOrWhiteSpace(TxtCloudModel.Text))
                errors.Add("请填写云端识别的模型。");
        }
        else if (RadioLocal.IsChecked == true)
        {
            var modelName = GetSelectedModelName();
            if (!LocalWhisperService.IsModelDownloaded(modelName))
                errors.Add($"Whisper 模型 {modelName} 还没下载，请先下载。");
        }
        else if (RadioDeepgram.IsChecked == true)
        {
            if (string.IsNullOrWhiteSpace(TxtDeepgramApiKey.Password))
                errors.Add("请填写 Deepgram 的 API Key。");
        }
        else if (RadioVosk.IsChecked == true)
        {
            var voskModel = GetSelectedVoskModelName();
            if (!VoskStreamingService.IsModelDownloaded(voskModel))
                errors.Add($"Vosk 模型 {voskModel} 还没下载，请先下载。");
        }

        if (string.IsNullOrWhiteSpace(TxtTranslatorBaseUrl.Text))
            errors.Add("请填写翻译模型的 Base URL。");
        if (string.IsNullOrWhiteSpace(TxtTranslatorApiKey.Password))
            errors.Add("请填写翻译模型的 API Key。");
        if (string.IsNullOrWhiteSpace(TxtTranslatorModel.Text))
            errors.Add("请填写翻译模型的名称。");

        if (errors.Count > 0)
        {
            TxtStatus.Text = string.Join("\n", errors);
            return;
        }

        // Actually test connections
        TestConnectionBtn.IsEnabled = false;
        TestConnectionBtn.Content = "测试中...";
        TxtStatus.Text = "正在测试语音识别...";
        string? sttFailure = null;

        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(15));

        // Test STT
        var sttOk = false;
        try
        {
            if (RadioCloud.IsChecked == true)
            {
                var svc = new CloudWhisperService(
                    TxtCloudBaseUrl.Text.Trim(),
                    TxtCloudApiKey.Password.Trim(),
                    TxtCloudModel.Text.Trim());
                sttOk = await svc.TestConnectionAsync(cts.Token);
            }
            else if (RadioLocal.IsChecked == true)
            {
                var svc = new LocalWhisperService(GetSelectedModelName());
                sttOk = await svc.TestConnectionAsync(cts.Token);
                svc.Dispose();
            }
            else if (RadioDeepgram.IsChecked == true)
            {
                var svc = new DeepgramStreamingService(
                    TxtDeepgramApiKey.Password.Trim(),
                    TxtDeepgramModel.Text.Trim(),
                    GetSelectedSourceLangCode());
                await svc.StartAsync(cts.Token);
                sttOk = true;
                await svc.StopAsync();
            }
            else if (RadioVosk.IsChecked == true)
            {
                sttOk = VoskStreamingService.IsModelDownloaded(GetSelectedVoskModelName());
            }
        }
        catch (Exception ex)
        {
            sttFailure = $"语音识别连接失败: {ex.Message}";
        }

        if (!sttOk)
        {
            if (sttFailure != null)
                TxtStatus.Text = sttFailure;
            else
                TxtStatus.Text = "语音识别连接失败。";
            TestConnectionBtn.Content = "测试连接";
            TestConnectionBtn.IsEnabled = true;
            return;
        }

        TxtStatus.Text = "语音识别正常，正在测试翻译模型...";

        // Test Translator
        var translatorOk = false;
        try
        {
            var translator = new LlmTranslatorService(
                TxtTranslatorBaseUrl.Text.Trim(),
                TxtTranslatorApiKey.Password.Trim(),
                TxtTranslatorModel.Text.Trim());
            translatorOk = await translator.TestConnectionAsync(cts.Token);
        }
        catch (Exception ex)
        {
            TxtStatus.Text = $"翻译模型连接失败: {ex.Message}";
        }

        if (sttOk && translatorOk)
            TxtStatus.Text = "全部连接正常。";
        else if (!translatorOk && string.IsNullOrWhiteSpace(TxtStatus.Text))
            TxtStatus.Text = "翻译模型连接失败。";

        TestConnectionBtn.Content = "测试连接";
        TestConnectionBtn.IsEnabled = true;
    }

    private void SaveClick(object sender, RoutedEventArgs e)
    {
        var provider = SttProviderType.Cloud;
        if (RadioLocal.IsChecked == true) provider = SttProviderType.Local;
        else if (RadioDeepgram.IsChecked == true) provider = SttProviderType.StreamingDeepgram;
        else if (RadioVosk.IsChecked == true) provider = SttProviderType.StreamingVosk;

        // Sync current form to selected LLM config
        SyncFormToLlmConfig();

        // Sync current form to selected context
        SyncFormToContext();

        // Get active LLM config for flat fields
        var activeIdx = GetSelectedLlmIndex();
        var activeLlm = activeIdx >= 0 ? _llmConfigs[activeIdx] : new TranslatorLlmConfig();

        if (!CommitSoundRuleEdits())
            return;

        var mode = GetSelectedMode();

        // Start from a copy so fields this dialog doesn't edit survive saving.
        var result = _original.Clone();
        result.Mode = mode;
        result.SttProvider = provider;
        result.CloudSttBaseUrl = TxtCloudBaseUrl.Text.Trim();
        result.CloudSttApiKey = TxtCloudApiKey.Password.Trim();
        result.CloudSttModel = TxtCloudModel.Text.Trim();
        result.LocalWhisperModel = GetSelectedModelName();
        result.DeepgramApiKey = TxtDeepgramApiKey.Password.Trim();
        result.DeepgramModel = TxtDeepgramModel.Text.Trim();
        result.DeepgramLanguage = GetSelectedSourceLangCode();
        result.VoskModelPath = GetSelectedVoskModelName();
        result.TranslatorBaseUrl = activeLlm.BaseUrl;
        result.TranslatorApiKey = activeLlm.ApiKey;
        result.TranslatorModel = activeLlm.Model;
        result.TranslatorLlms = _llmConfigs.ToList();
        result.ActiveTranslatorLlm = activeLlm.Name;
        result.TranslationContexts = _contextConfigs.ToList();
        result.ActiveContext = GetSelectedContextIndex() >= 0 ? _contextConfigs[GetSelectedContextIndex()].Name : "General";
        result.SourceLang = GetSelectedSourceLangDisplay();
        result.SourceLangCode = GetSelectedSourceLangCode();
        result.TargetLang = GetSelectedTargetLangDisplay();
        result.OriginalFontSize = SliderOriginalFontSize.Value;
        result.TranslatedFontSize = SliderTranslatedFontSize.Value;
        result.SubtitleOpacity = Math.Round(SliderOpacity.Value, 2);
        result.SubtitleBgColor = GetSelectedBgColorHex();
        result.SubtitleBgOpacity = Math.Round(SliderBgOpacity.Value, 2);
        result.SubtitleMaxEntries = (int)SliderMaxEntries.Value;
        result.SubtitleTransparentWhenIdle = ChkTransparentIdle.IsChecked == true;
        result.HotkeyToggleOverlay = TxtHotkeyToggle.Text;
        result.HotkeyPause = TxtHotkeyPause.Text;
        result.HotkeySettings = TxtHotkeySettings.Text;
        result.SubtitleTranslatedColor = _translatedColorPicker!.Value;
        result.SubtitleOriginalColor = _originalColorPicker!.Value;
        result.SkipTranslationForTargetLanguage = ChkSkipTargetLanguage.IsChecked == true;
        result.CaptureIgnoresSystemVolume = ChkIgnoreSystemVolume.IsChecked == true;

        // Saving in sound caption mode says nothing about whether translation has been set up.
        result.IsConfigured = _original.IsConfigured || mode.UsesTranslation();

        ApplySoundCaptionForm(result.SoundCaptions);

        Result = result;
        DialogResult = true;
    }

    private void CancelClick(object sender, RoutedEventArgs e)
    {
        _downloadCts?.Cancel();
        DialogResult = false;
    }

    // --- Translator LLM config management ---

    private void LoadLlmConfigToForm(TranslatorLlmConfig config)
    {
        TxtLlmConfigName.Text = config.Name;
        TxtTranslatorBaseUrl.Text = config.BaseUrl;
        TxtTranslatorApiKey.Password = config.ApiKey;
        TxtTranslatorModel.Text = config.Model;
    }

    private void SyncFormToLlmConfig()
    {
        if (CmbTranslatorLlm.SelectedIndex < 0 || CmbTranslatorLlm.SelectedIndex >= _llmConfigs.Count)
            return;
        var config = _llmConfigs[CmbTranslatorLlm.SelectedIndex];
        config.Name = TxtLlmConfigName.Text.Trim();
        config.BaseUrl = TxtTranslatorBaseUrl.Text.Trim();
        config.ApiKey = TxtTranslatorApiKey.Password.Trim();
        config.Model = TxtTranslatorModel.Text.Trim();
        // Update ComboBox display
        _suppressLlmSelectionChanged = true;
        CmbTranslatorLlm.Items[CmbTranslatorLlm.SelectedIndex] = config.Name;
        _suppressLlmSelectionChanged = false;
    }

    private int GetSelectedLlmIndex()
    {
        var idx = CmbTranslatorLlm.SelectedIndex;
        return (idx >= 0 && idx < _llmConfigs.Count) ? idx : -1;
    }

    private void TranslatorLlmSelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_suppressLlmSelectionChanged || TxtLlmConfigName == null) return;
        var idx = GetSelectedLlmIndex();
        if (idx < 0) return;
        LoadLlmConfigToForm(_llmConfigs[idx]);
    }

    private void NewLlmClick(object sender, RoutedEventArgs e)
    {
        // Sync current form before creating new
        if (CmbTranslatorLlm.SelectedIndex >= 0)
            SyncFormToLlmConfig();

        var newConfig = new TranslatorLlmConfig { Name = $"LLM {_llmConfigs.Count + 1}" };
        _llmConfigs.Add(newConfig);
        CmbTranslatorLlm.Items.Add(newConfig.Name);
        _suppressLlmSelectionChanged = true;
        CmbTranslatorLlm.SelectedIndex = _llmConfigs.Count - 1;
        _suppressLlmSelectionChanged = false;
        LoadLlmConfigToForm(newConfig);
        TxtLlmConfigName.Focus();
        TxtLlmConfigName.SelectAll();
    }

    private void DeleteLlmClick(object sender, RoutedEventArgs e)
    {
        var idx = GetSelectedLlmIndex();
        if (idx < 0) return;
        if (_llmConfigs.Count <= 1)
        {
            TxtStatus.Text = "至少保留一个 LLM 配置。";
            return;
        }
        _llmConfigs.RemoveAt(idx);
        CmbTranslatorLlm.Items.RemoveAt(idx);
        var newIdx = Math.Min(idx, _llmConfigs.Count - 1);
        _suppressLlmSelectionChanged = true;
        CmbTranslatorLlm.SelectedIndex = newIdx;
        _suppressLlmSelectionChanged = false;
        LoadLlmConfigToForm(_llmConfigs[newIdx]);
    }

    private void LlmConfigNameLostFocus(object sender, RoutedEventArgs e)
    {
        SyncFormToLlmConfig();
    }

    private void TranslatorFieldLostFocus(object sender, RoutedEventArgs e)
    {
        SyncFormToLlmConfig();
    }

    // --- Font size / opacity ---

    private void FontSizeSliderChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (LblOriginalFontSize == null || LblTranslatedFontSize == null) return;

        LblOriginalFontSize.Text = SliderOriginalFontSize.Value.ToString("0");
        LblTranslatedFontSize.Text = SliderTranslatedFontSize.Value.ToString("0");
        UpdatePreview();
    }

    private void UpdatePreview()
    {
        if (PreviewOriginal == null || PreviewTranslated == null || PreviewPanel == null) return;

        PreviewOriginal.FontSize = SliderOriginalFontSize.Value;
        PreviewTranslated.FontSize = SliderTranslatedFontSize.Value;
        PreviewPanel.Opacity = SliderOpacity.Value;

        // Update preview background
        var color = GetSelectedBgColor();
        var alpha = (byte)(SliderBgOpacity.Value * 255);
        var parent = PreviewPanel.Parent as Border;
        if (parent != null)
            parent.Background = new System.Windows.Media.SolidColorBrush(
                System.Windows.Media.Color.FromArgb(alpha, color.R, color.G, color.B));

        if (_translatedColorPicker != null && _originalColorPicker != null)
        {
            PreviewTranslated.Foreground = TextColorBrush(_translatedColorPicker.Value, 0xFF);
            PreviewOriginal.Foreground = TextColorBrush(_originalColorPicker.Value, SubtitleWindow.OriginalTextAlpha);
            UpdateColorWarning();
        }
    }

    private static System.Windows.Media.Brush TextColorBrush(string hex, byte alpha)
    {
        var (r, g, b) = TextColor.ToRgb(hex);
        return new System.Windows.Media.SolidColorBrush(System.Windows.Media.Color.FromArgb(alpha, r, g, b));
    }

    private void UpdateColorWarning()
    {
        var background = GetSelectedBgColorHex();
        var backgroundAlpha = ChkTransparentIdle.IsChecked == true
            ? Math.Max(SliderBgOpacity.Value, SubtitleWindow.MinRowBackingOpacity)
            : SliderBgOpacity.Value;

        var lowest = Math.Min(
            TextColor.WorstContrast(_translatedColorPicker!.Value, 1.0, background, backgroundAlpha, SliderOpacity.Value),
            TextColor.WorstContrast(_originalColorPicker!.Value, SubtitleWindow.OriginalTextAlpha / 255.0, background, backgroundAlpha, SliderOpacity.Value));

        TxtColorWarning.Visibility = lowest < TextColor.MinReadableContrast ? Visibility.Visible : Visibility.Collapsed;
    }

    private void ColorOptionChanged(object sender, RoutedEventArgs e) => UpdatePreview();

    private AppMode GetSelectedMode()
    {
        if (RadioModeSoundCaption.IsChecked == true) return AppMode.SoundCaption;
        return RadioModeBoth.IsChecked == true ? AppMode.Both : AppMode.Translation;
    }

    private System.Windows.Media.Color GetSelectedBgColor()
    {
        if (BgDarkGray.IsChecked == true) return System.Windows.Media.Color.FromRgb(0x33, 0x33, 0x33);
        if (BgDarkBlue.IsChecked == true) return System.Windows.Media.Color.FromRgb(0x1A, 0x23, 0x7E);
        if (BgDarkGreen.IsChecked == true) return System.Windows.Media.Color.FromRgb(0x1B, 0x5E, 0x20);
        if (BgDarkRed.IsChecked == true) return System.Windows.Media.Color.FromRgb(0xB7, 0x1C, 0x1C);
        return System.Windows.Media.Color.FromRgb(0x00, 0x00, 0x00);
    }

    private string GetSelectedBgColorHex()
    {
        if (BgDarkGray.IsChecked == true) return "#333333";
        if (BgDarkBlue.IsChecked == true) return "#1A237E";
        if (BgDarkGreen.IsChecked == true) return "#1B5E20";
        if (BgDarkRed.IsChecked == true) return "#B71C1C";
        return "#000000";
    }

    private void BgColorChanged(object sender, RoutedEventArgs e)
    {
        if (PreviewPanel == null) return;
        UpdatePreview();
    }

    private void BgOpacitySliderChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (LblBgOpacity == null) return;
        LblBgOpacity.Text = e.NewValue.ToString("0.00");
        UpdatePreview();
    }

    private void OpacitySliderChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (LblOpacity == null) return;
        LblOpacity.Text = e.NewValue.ToString("0.00");
        UpdatePreview();
    }

    // --- Context management ---

    private static TranslationContext[] GetDefaultContexts()
    {
        return new[]
        {
            new TranslationContext { Name = "General", PromptSnippet = "" },
            new TranslationContext { Name = "Dialogue", PromptSnippet = "Use conversational, natural tone. Preserve casual expressions and slang." },
            new TranslationContext { Name = "Technical", PromptSnippet = "Use precise technical terminology. Keep technical terms, code, and abbreviations as-is." },
            new TranslationContext { Name = "Academic", PromptSnippet = "Use formal academic register. Preserve citations, technical terms, and scholarly conventions." },
        };
    }

    private void LoadContextToForm(TranslationContext ctx)
    {
        TxtContextName.Text = ctx.Name;
        TxtContextPrompt.Text = ctx.PromptSnippet;
    }

    private void SyncFormToContext()
    {
        if (CmbContext.SelectedIndex < 0 || CmbContext.SelectedIndex >= _contextConfigs.Count)
            return;
        var ctx = _contextConfigs[CmbContext.SelectedIndex];
        ctx.Name = TxtContextName.Text.Trim();
        ctx.PromptSnippet = TxtContextPrompt.Text.Trim();
        _suppressContextSelectionChanged = true;
        CmbContext.Items[CmbContext.SelectedIndex] = ctx.Name;
        _suppressContextSelectionChanged = false;
    }

    private int GetSelectedContextIndex()
    {
        var idx = CmbContext.SelectedIndex;
        return (idx >= 0 && idx < _contextConfigs.Count) ? idx : -1;
    }

    private void ContextSelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_suppressContextSelectionChanged || TxtContextName == null) return;
        var idx = GetSelectedContextIndex();
        if (idx < 0) return;
        LoadContextToForm(_contextConfigs[idx]);
    }

    private void NewContextClick(object sender, RoutedEventArgs e)
    {
        if (CmbContext.SelectedIndex >= 0)
            SyncFormToContext();

        var newCtx = new TranslationContext { Name = $"Context {_contextConfigs.Count + 1}" };
        _contextConfigs.Add(newCtx);
        CmbContext.Items.Add(newCtx.Name);
        _suppressContextSelectionChanged = true;
        CmbContext.SelectedIndex = _contextConfigs.Count - 1;
        _suppressContextSelectionChanged = false;
        LoadContextToForm(newCtx);
        TxtContextName.Focus();
        TxtContextName.SelectAll();
    }

    private void DeleteContextClick(object sender, RoutedEventArgs e)
    {
        var idx = GetSelectedContextIndex();
        if (idx < 0) return;
        if (_contextConfigs[idx].Name == "General")
        {
            TxtStatus.Text = "General 语境不可删除。";
            return;
        }
        _contextConfigs.RemoveAt(idx);
        CmbContext.Items.RemoveAt(idx);
        var newIdx = Math.Min(idx, _contextConfigs.Count - 1);
        _suppressContextSelectionChanged = true;
        CmbContext.SelectedIndex = newIdx;
        _suppressContextSelectionChanged = false;
        LoadContextToForm(_contextConfigs[newIdx]);
    }

    private void ContextNameLostFocus(object sender, RoutedEventArgs e)
    {
        SyncFormToContext();
    }

    private void ContextPromptLostFocus(object sender, RoutedEventArgs e)
    {
        SyncFormToContext();
    }
}
