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

    // Whisper model options: (Display label, model name, size in bytes, description)
    private static (string Display, string Model, long Size, string Desc)[] GetWhisperModelsForLang(string langCode)
    {
        return new[]
        {
            ("tiny (~75MB · 最快但精度低)", "tiny", 75_000_000L, "速度极快，但仅适合非常清晰的慢速英语，日常视频错词多。"),
            ("base (~142MB · 轻量)", "base", 142_000_000L, "CPU 约 1.3~1.6 秒/段，英语一般、多语种偏弱，易受口音和连读影响。"),
            ("small (~466MB · 均衡)", "small", 466_000_000L, "多语种精度明显好于 base，但纯 CPU 推理约 3~5 秒/段，实时性较吃力。"),
            ("large-v3-turbo-q5_0 (~574MB · 推荐量化)", "large-v3-turbo-q5_0", 574_000_000L, "Whisper 家族性价比最高：大参数 Turbo 5-bit 量化版，精度接近 large-v3，速度比 medium 更快。"),
            ("medium (~1.5GB · 较慢)", "medium", 1_500_000_000L, "精度高但纯 CPU 耗时往往超过 5 秒，容易积压延迟，仅推荐离线或高配 CPU。"),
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

        // Populate SenseVoice models
        foreach (var spec in SenseVoiceStreamingService.AvailableModels)
            CmbSenseVoiceModel.Items.Add(new ComboBoxItem { Content = spec.DisplayName, Tag = spec.Key });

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
            UpdateSenseVoiceStatus();
            UpdateDashScopeModelDesc();
            UpdateSttGuide();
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

        RadioSenseVoice.IsChecked = config.SttProvider == SttProviderType.StreamingSenseVoice;
        RadioDashScope.IsChecked = config.SttProvider == SttProviderType.StreamingDashScope;
        RadioCloud.IsChecked = config.SttProvider == SttProviderType.Cloud;
        RadioLocal.IsChecked = config.SttProvider == SttProviderType.Local;
        RadioDeepgram.IsChecked = config.SttProvider == SttProviderType.StreamingDeepgram;
        RadioVosk.IsChecked = config.SttProvider == SttProviderType.StreamingVosk;

        // SenseVoice model selection
        var svKey = string.IsNullOrWhiteSpace(config.SenseVoiceModel) ? "int8" : config.SenseVoiceModel;
        for (int i = 0; i < CmbSenseVoiceModel.Items.Count; i++)
        {
            if (CmbSenseVoiceModel.Items[i] is ComboBoxItem item && item.Tag is string tag &&
                string.Equals(tag, svKey, StringComparison.OrdinalIgnoreCase))
            {
                CmbSenseVoiceModel.SelectedIndex = i;
                break;
            }
        }
        if (CmbSenseVoiceModel.SelectedIndex < 0 && CmbSenseVoiceModel.Items.Count > 0)
            CmbSenseVoiceModel.SelectedIndex = 0;

        ChkEnableSpeakerDiarization.IsChecked = config.EnableSpeakerDiarization;
        ChkEnableSpeakerTurnSplit.IsChecked = config.EnableSpeakerTurnSplit;
        ChkEnableInterimPreview.IsChecked = config.EnableInterimPreview;
        var spkThreshold = Math.Clamp(config.SpeakerSimilarityThreshold, 0.30, 0.80);
        SliderSpeakerThreshold.Value = spkThreshold;
        LblSpeakerThreshold.Text = spkThreshold.ToString("0.00");

        // DashScope fields
        TxtDashScopeApiKey.Password = config.DashScopeApiKey;
        TxtDashScopeEndpoint.Text = string.IsNullOrWhiteSpace(config.DashScopeEndpoint)
            ? DashScopeStreamingService.DefaultEndpoint
            : config.DashScopeEndpoint;
        var dsModel = string.IsNullOrWhiteSpace(config.DashScopeModel) ? "paraformer-realtime-v2" : config.DashScopeModel;
        for (int i = 0; i < CmbDashScopeModel.Items.Count; i++)
        {
            if (CmbDashScopeModel.Items[i] is ComboBoxItem item && item.Tag is string tag &&
                string.Equals(tag, dsModel, StringComparison.OrdinalIgnoreCase))
            {
                CmbDashScopeModel.SelectedIndex = i;
                break;
            }
        }
        if (CmbDashScopeModel.SelectedIndex < 0 && CmbDashScopeModel.Items.Count > 0)
            CmbDashScopeModel.SelectedIndex = 0;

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

    private string GetSelectedSenseVoiceModel()
    {
        if (CmbSenseVoiceModel.SelectedItem is ComboBoxItem item && item.Tag is string tag)
            return tag;
        return "int8";
    }

    private string GetSelectedDashScopeModel()
    {
        if (CmbDashScopeModel.SelectedItem is ComboBoxItem item && item.Tag is string tag)
            return tag;
        return "paraformer-realtime-v2";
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

        if (TxtWhisperModelDesc != null)
        {
            var models = GetWhisperModelsForLang(GetSelectedSourceLangCode());
            var match = models.FirstOrDefault(m => m.Model == modelName);
            TxtWhisperModelDesc.Text = match.Desc ?? string.Empty;
        }
    }

    private void UpdateSenseVoiceStatus()
    {
        if (TxtSenseVoiceStatus == null) return;

        var variant = GetSelectedSenseVoiceModel();
        var spec = SenseVoiceStreamingService.GetModelSpec(variant);
        if (TxtSenseVoiceModelDesc != null)
            TxtSenseVoiceModelDesc.Text = spec.Summary;

        var downloaded = SenseVoiceStreamingService.IsModelDownloaded(variant);
        if (downloaded)
        {
            var actualSize = SenseVoiceStreamingService.GetModelActualSize(variant);
            TxtSenseVoiceStatus.Text = $"模型与 Silero VAD 已就绪 ({actualSize / 1024 / 1024} MB)";
            TxtSenseVoiceStatus.Foreground = System.Windows.Media.Brushes.Green;
            BtnDownloadSenseVoice.Content = "重新下载";
        }
        else
        {
            TxtSenseVoiceStatus.Text = $"未下载完整 (需下载模型 + Silero VAD，约 {spec.ExpectedBytes / 1024 / 1024} MB)";
            TxtSenseVoiceStatus.Foreground = System.Windows.Media.Brushes.Orange;
            BtnDownloadSenseVoice.Content = "一键下载模型 + VAD";
        }

        TxtSenseVoicePath.Text = $"保存路径: {SenseVoiceStreamingService.ModelsDir}（优先走 hf-mirror 国内镜像）";
        SenseVoiceProgressBar.Visibility = Visibility.Collapsed;
        UpdateSpeakerModelStatus();
        UpdateSegModelStatus();
    }

    private void UpdateSegModelStatus()
    {
        if (TxtSegModelStatus == null) return;

        var downloaded = SenseVoiceStreamingService.IsSegmentationModelDownloaded();
        if (downloaded)
        {
            var actualMb = SenseVoiceStreamingService.GetSegmentationModelActualSize() / 1024.0 / 1024.0;
            TxtSegModelStatus.Text = $"pyannote 3.0 分段模型已就绪 ({actualMb:0.0} MB)";
            TxtSegModelStatus.Foreground = System.Windows.Media.Brushes.Green;
            BtnDownloadSegModel.Content = "重新下载";
        }
        else
        {
            var expectedMb = SenseVoiceStreamingService.SegmentationModelExpectedBytes / 1024.0 / 1024.0;
            TxtSegModelStatus.Text = $"分段模型未下载 (约 {expectedMb:0.0} MB)";
            TxtSegModelStatus.Foreground = System.Windows.Media.Brushes.Orange;
            BtnDownloadSegModel.Content = "下载分段模型 (5.7 MB)";
        }

        SegModelProgressBar.Visibility = Visibility.Collapsed;
    }

    private async void DownloadSegModelClick(object sender, RoutedEventArgs e)
    {
        BtnDownloadSegModel.IsEnabled = false;
        BtnDownloadSegModel.Content = "下载中...";
        SegModelProgressBar.Visibility = Visibility.Visible;
        SegModelProgressBar.Value = 0;
        TxtSegModelStatus.Text = "正在下载 pyannote 3.0 分段模型...";
        TxtSegModelStatus.Foreground = System.Windows.Media.Brushes.Orange;

        _downloadCts?.Cancel();
        _downloadCts = new CancellationTokenSource();

        var progress = new Progress<double>(p =>
        {
            SegModelProgressBar.Value = p * 100;
            TxtSegModelStatus.Text = $"正在下载分段模型... {p:P0}";
        });

        try
        {
            await SenseVoiceStreamingService.DownloadSegmentationModelAsync(progress, _downloadCts.Token);
            TxtSegModelStatus.Text = "分段模型下载完成！";
            TxtSegModelStatus.Foreground = System.Windows.Media.Brushes.Green;
            BtnDownloadSegModel.Content = "重新下载";
        }
        catch (OperationCanceledException)
        {
            TxtSegModelStatus.Text = "下载已取消";
            TxtSegModelStatus.Foreground = System.Windows.Media.Brushes.Gray;
            BtnDownloadSegModel.Content = "下载分段模型 (5.7 MB)";
        }
        catch (Exception ex)
        {
            TxtSegModelStatus.Text = $"下载失败: {ex.Message}";
            TxtSegModelStatus.Foreground = System.Windows.Media.Brushes.Red;
            BtnDownloadSegModel.Content = "重试下载";
        }
        finally
        {
            BtnDownloadSegModel.IsEnabled = true;
            SegModelProgressBar.Visibility = Visibility.Collapsed;
        }
    }

    private void UpdateSpeakerModelStatus()
    {
        if (TxtSpeakerModelStatus == null) return;

        var downloaded = SenseVoiceStreamingService.IsSpeakerModelDownloaded();
        if (downloaded)
        {
            var actualSize = SenseVoiceStreamingService.GetSpeakerModelActualSize();
            TxtSpeakerModelStatus.Text = $"CAM++ 声纹模型已就绪 ({actualSize / 1024 / 1024} MB)";
            TxtSpeakerModelStatus.Foreground = System.Windows.Media.Brushes.Green;
            BtnDownloadSpeakerModel.Content = "重新下载";
        }
        else
        {
            TxtSpeakerModelStatus.Text = $"声纹模型未下载 (约 {SenseVoiceStreamingService.SpeakerModelExpectedBytes / 1024 / 1024} MB)";
            TxtSpeakerModelStatus.Foreground = System.Windows.Media.Brushes.Orange;
            BtnDownloadSpeakerModel.Content = "下载声纹模型 (27 MB)";
        }

        SpeakerModelProgressBar.Visibility = Visibility.Collapsed;
    }

    private void SpeakerThresholdSliderChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (LblSpeakerThreshold == null) return;
        LblSpeakerThreshold.Text = e.NewValue.ToString("0.00");
    }

    private async void DownloadSpeakerModelClick(object sender, RoutedEventArgs e)
    {
        BtnDownloadSpeakerModel.IsEnabled = false;
        BtnDownloadSpeakerModel.Content = "下载中...";
        SpeakerModelProgressBar.Visibility = Visibility.Visible;
        SpeakerModelProgressBar.Value = 0;
        TxtSpeakerModelStatus.Text = "正在下载 CAM++ 声纹模型...";
        TxtSpeakerModelStatus.Foreground = System.Windows.Media.Brushes.Orange;

        _downloadCts?.Cancel();
        _downloadCts = new CancellationTokenSource();

        var progress = new Progress<double>(p =>
        {
            SpeakerModelProgressBar.Value = p * 100;
            TxtSpeakerModelStatus.Text = $"正在下载声纹模型... {p:P0}";
        });

        try
        {
            await SenseVoiceStreamingService.DownloadSpeakerModelAsync(progress, _downloadCts.Token);
            TxtSpeakerModelStatus.Text = "声纹模型下载完成！";
            TxtSpeakerModelStatus.Foreground = System.Windows.Media.Brushes.Green;
            BtnDownloadSpeakerModel.Content = "重新下载";
        }
        catch (OperationCanceledException)
        {
            TxtSpeakerModelStatus.Text = "下载已取消";
            TxtSpeakerModelStatus.Foreground = System.Windows.Media.Brushes.Gray;
            BtnDownloadSpeakerModel.Content = "下载声纹模型 (27 MB)";
        }
        catch (Exception ex)
        {
            TxtSpeakerModelStatus.Text = $"下载失败: {ex.Message}";
            TxtSpeakerModelStatus.Foreground = System.Windows.Media.Brushes.Red;
            BtnDownloadSpeakerModel.Content = "重试下载";
        }
        finally
        {
            BtnDownloadSpeakerModel.IsEnabled = true;
            SpeakerModelProgressBar.Visibility = Visibility.Collapsed;
        }
    }

    private void UpdateDashScopeModelDesc()
    {
        if (TxtDashScopeModelDesc == null) return;
        var model = GetSelectedDashScopeModel();
        TxtDashScopeModelDesc.Text = model switch
        {
            "fun-asr-realtime" => "新一代流式大模型 ASR（约 1.19 元/小时），复杂口音与专有名词更稳，华北2新开通通常送 10 小时免费额度。",
            _ => "经典高性价比流式 ASR（约 0.86 元/小时），支持中/英/日/韩及中英混说，自带标点与自然断句，100元学生券可用 100+ 小时。",
        };
    }

    private void UpdateSttGuide()
    {
        if (TxtSttGuideTitle == null || TxtSttGuideBody == null) return;

        if (RadioSenseVoice.IsChecked == true)
        {
            TxtSttGuideTitle.Text = "★ 强烈推荐（免费本地首选）：SenseVoice + Silero VAD";
            TxtSttGuideBody.Text =
                "• 费用：0 元（完全本地免费）  |  速度：极快（CPU 100~300ms）  |  断句：Silero VAD 按自然停顿断句，不腰斩句子。\n" +
                "• 优势：中/英/日/韩/粤语及中英混说精度远高于 Whisper base/small，自带标点，搭配百炼 qwen-mt 翻译 100 元可用 1000+ 小时。\n" +
                "• 局限：暂不支持法/德/俄/阿语（这些语种请选 Whisper 或云端）。";
        }
        else if (RadioDashScope.IsChecked == true)
        {
            TxtSttGuideTitle.Text = "★ 推荐（云端流式全栈）：阿里云百炼 WebSocket 流式识别";
            TxtSttGuideBody.Text =
                "• 费用：约 0.86 ~ 1.19 元/小时（可抵扣百炼学生代金券）  |  速度：真流式边说边出字，国内直连低延迟。\n" +
                "• 优势：不占本机 CPU/内存，自动标点与断句，中英混说极稳；搭配百炼 qwen-mt-flash 就是最丝滑的纯百炼全栈方案。\n" +
                "• 局限：需联网且按音频时长计费，长时间挂机刷剧比本地 SenseVoice 费券。";
        }
        else if (RadioLocal.IsChecked == true)
        {
            TxtSttGuideTitle.Text = "本地 Whisper（多语种全能，但 CPU 偏慢）";
            TxtSttGuideBody.Text =
                "• 费用：0 元  |  速度：CPU 较慢（base ~1.5s，small/medium 3~6s+），且每 5 秒固定切段。\n" +
                "• 优势：覆盖 90+ 语种（含法/德/俄/阿语）；新增 large-v3-turbo-q5_0 量化版精度很高。\n" +
                "• 建议：看中/英/日/韩优先换用左侧「本地 SenseVoice」，速度和准确度体验都会好很多。";
        }
        else if (RadioCloud.IsChecked == true)
        {
            TxtSttGuideTitle.Text = "云端 Whisper API（可接 Groq 极速大参数模型）";
            TxtSttGuideBody.Text =
                "• 费用：接 Groq whisper-large-v3-turbo 仅约 0.29 元/小时（注意 Groq 单次最低按 10 秒计费）。\n" +
                "• 优势：满血大参数 Whisper 精度 + 云端硬件 200~400ms 极速推理，不吃本机性能。\n" +
                "• 局限：海外接口需稳定网络环境，且为按段上传（非逐字流式）。";
        }
        else if (RadioDeepgram.IsChecked == true)
        {
            TxtSttGuideTitle.Text = "Deepgram 流式（海外老牌低延迟流式识别）";
            TxtSttGuideBody.Text =
                "• 费用：约 1.8 ~ 3.0 元/小时（新号通常有免费额度）  |  速度：真流式极低延迟。\n" +
                "• 优势：英语及中英混合（nova-3）体验非常顺滑。\n" +
                "• 局限：海外服务需代理，国内有百炼学生券时性价比不如「百炼流式」。";
        }
        else if (RadioVosk.IsChecked == true)
        {
            TxtSttGuideTitle.Text = "本地 Vosk（轻量流式，仅中/英单语）";
            TxtSttGuideBody.Text =
                "• 费用：0 元  |  速度：极低内存和 CPU 占用，边说边出字。\n" +
                "• 局限：仅支持中文或英文单语（不支持混说），老一代模型识别精度明显低于 SenseVoice 和 Whisper。";
        }
    }

    private void SenseVoiceModelSelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (TxtSenseVoiceStatus != null)
            UpdateSenseVoiceStatus();
    }

    private void DashScopeModelSelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        UpdateDashScopeModelDesc();
    }

    private async void DownloadSenseVoiceClick(object sender, RoutedEventArgs e)
    {
        var variant = GetSelectedSenseVoiceModel();
        var spec = SenseVoiceStreamingService.GetModelSpec(variant);

        BtnDownloadSenseVoice.IsEnabled = false;
        BtnDownloadSenseVoice.Content = "下载中...";
        SenseVoiceProgressBar.Visibility = Visibility.Visible;
        SenseVoiceProgressBar.Value = 0;
        TxtSenseVoiceStatus.Text = $"正在下载 {spec.ModelFileName} + silero_vad.onnx ...";
        TxtSenseVoiceStatus.Foreground = System.Windows.Media.Brushes.Orange;

        _downloadCts?.Cancel();
        _downloadCts = new CancellationTokenSource();

        var progress = new Progress<double>(p =>
        {
            SenseVoiceProgressBar.Value = p * 100;
            TxtSenseVoiceStatus.Text = $"正在下载模型与 VAD... {p:P0}";
        });

        try
        {
            await SenseVoiceStreamingService.DownloadModelAsync(variant, progress, _downloadCts.Token);
            TxtSenseVoiceStatus.Text = "下载完成！已可直接使用";
            TxtSenseVoiceStatus.Foreground = System.Windows.Media.Brushes.Green;
            BtnDownloadSenseVoice.Content = "重新下载";
        }
        catch (OperationCanceledException)
        {
            TxtSenseVoiceStatus.Text = "下载已取消";
            TxtSenseVoiceStatus.Foreground = System.Windows.Media.Brushes.Gray;
            BtnDownloadSenseVoice.Content = "一键下载模型 + VAD";
        }
        catch (Exception ex)
        {
            TxtSenseVoiceStatus.Text = $"下载失败: {ex.Message}";
            TxtSenseVoiceStatus.Foreground = System.Windows.Media.Brushes.Red;
            BtnDownloadSenseVoice.Content = "重试下载";
        }
        finally
        {
            BtnDownloadSenseVoice.IsEnabled = true;
            SenseVoiceProgressBar.Visibility = Visibility.Collapsed;
        }
    }

    private void ApplyGroqSttPresetClick(object sender, RoutedEventArgs e)
    {
        TxtCloudBaseUrl.Text = "https://api.groq.com/openai/v1";
        TxtCloudModel.Text = "whisper-large-v3-turbo";
        TxtStatus.Text = "已填入 Groq Whisper Turbo 配置，请补充 Groq API Key。";
    }

    private void ApplyTranslatorPresetClick(object sender, RoutedEventArgs e)
    {
        if (sender is not System.Windows.Controls.Button btn || btn.Tag is not string preset)
            return;

        var (name, baseUrl, model) = preset switch
        {
            "qwen-mt-flash" => ("百炼 qwen-mt-flash", "https://dashscope.aliyuncs.com/compatible-mode/v1", "qwen-mt-flash"),
            "qwen-mt-lite" => ("百炼 qwen-mt-lite", "https://dashscope.aliyuncs.com/compatible-mode/v1", "qwen-mt-lite"),
            "qwen-mt-plus" => ("百炼 qwen-mt-plus", "https://dashscope.aliyuncs.com/compatible-mode/v1", "qwen-mt-plus"),
            "deepseek-flash" => ("DeepSeek flash", "https://api.deepseek.com", "deepseek-flash"),
            _ => ("LLM", "", "")
        };

        if (CmbTranslatorLlm.SelectedIndex >= 0)
            SyncFormToLlmConfig();

        // Reuse existing config with same name if present; otherwise create a new one and inherit DashScope key if available
        var existingIdx = _llmConfigs.FindIndex(c => string.Equals(c.Name, name, StringComparison.OrdinalIgnoreCase));
        if (existingIdx >= 0)
        {
            _llmConfigs[existingIdx].BaseUrl = baseUrl;
            _llmConfigs[existingIdx].Model = model;
            _suppressLlmSelectionChanged = true;
            CmbTranslatorLlm.SelectedIndex = existingIdx;
            _suppressLlmSelectionChanged = false;
            LoadLlmConfigToForm(_llmConfigs[existingIdx]);
        }
        else
        {
            var inheritedKey = preset.StartsWith("qwen-mt", StringComparison.OrdinalIgnoreCase)
                ? TxtDashScopeApiKey.Password.Trim()
                : string.Empty;

            var cfg = new TranslatorLlmConfig
            {
                Name = name,
                BaseUrl = baseUrl,
                ApiKey = inheritedKey,
                Model = model
            };
            _llmConfigs.Add(cfg);
            CmbTranslatorLlm.Items.Add(cfg.Name);
            _suppressLlmSelectionChanged = true;
            CmbTranslatorLlm.SelectedIndex = _llmConfigs.Count - 1;
            _suppressLlmSelectionChanged = false;
            LoadLlmConfigToForm(cfg);
        }

        TxtStatus.Text = string.IsNullOrWhiteSpace(TxtTranslatorApiKey.Password)
            ? $"已应用模板「{name}」，请填入对应的 API Key 后点击测试连接。"
            : $"已应用模板「{name}」（已自动复用百炼 API Key），可直接点击测试连接。";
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
        if (CloudPanel == null || LocalPanel == null || DeepgramPanel == null || VoskPanel == null
            || SenseVoicePanel == null || DashScopePanel == null)
            return;

        SenseVoicePanel.Visibility = Visibility.Collapsed;
        DashScopePanel.Visibility = Visibility.Collapsed;
        CloudPanel.Visibility = Visibility.Collapsed;
        LocalPanel.Visibility = Visibility.Collapsed;
        DeepgramPanel.Visibility = Visibility.Collapsed;
        VoskPanel.Visibility = Visibility.Collapsed;

        if (RadioSenseVoice.IsChecked == true)
        {
            SenseVoicePanel.Visibility = Visibility.Visible;
            UpdateSenseVoiceStatus();
        }
        else if (RadioDashScope.IsChecked == true)
        {
            DashScopePanel.Visibility = Visibility.Visible;
            UpdateDashScopeModelDesc();
        }
        else if (RadioCloud.IsChecked == true)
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

        UpdateSttGuide();
        UpdateLanguageWarning();
    }

    private static readonly HashSet<string> SenseVoiceSupportedLangs = new() { "zh", "en", "ja", "ko", "auto", TargetLanguageText.MixedSourceCode };

    private void UpdateLanguageWarning()
    {
        if (TxtLangWarning == null) return;

        var langCode = GetSelectedSourceLangCode();
        var isVosk = RadioVosk.IsChecked == true;
        var isSenseVoice = RadioSenseVoice.IsChecked == true;
        var isDashScope = RadioDashScope.IsChecked == true;
        var isMixed = langCode == TargetLanguageText.MixedSourceCode;

        string? warning = null;
        if (isVosk && !VoskSupportedLangs.Contains(langCode))
            warning = $"⚠ Vosk 仅支持中文和英文识别，一次只能用一种。当前选择的语言 ({GetSelectedSourceLangDisplay()}) 可能无法正常工作。建议切换到 English 或中文，或使用其他 STT 提供商。";
        else if (isSenseVoice && !SenseVoiceSupportedLangs.Contains(langCode))
            warning = $"⚠ SenseVoice-Small 主要针对中/英/日/韩/粤语优化，当前语言 ({GetSelectedSourceLangDisplay()}) 建议改用 Whisper 或云端识别。";
        else if (isMixed && isSenseVoice)
            warning = "SenseVoice 原生支持中英混合识别（自动模式），无需额外设置。";
        else if (isMixed && isDashScope)
            warning = "百炼流式识别原生支持中英混合（自动传入 zh/en 语言提示）。";
        else if (isMixed && RadioDeepgram.IsChecked == true)
            warning = "中英混合会自动使用 Deepgram 的 nova-3 多语言模型，不受上面填写的模型影响。";
        else if (isMixed)
            warning = "⚠ Whisper 每段只判断一种语言，同一句里中英混说时效果可能较差。混说场景建议用本地 SenseVoice 或百炼流式。";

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
        foreach (var (display, model, _, _) in whisperModels)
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

        if (RadioSenseVoice.IsChecked == true)
        {
            var svModel = GetSelectedSenseVoiceModel();
            if (!SenseVoiceStreamingService.IsModelDownloaded(svModel))
                errors.Add($"SenseVoice ({svModel}) 模型或 Silero VAD 还没下载，请先点击「一键下载模型 + VAD」。");
        }
        else if (RadioDashScope.IsChecked == true)
        {
            if (string.IsNullOrWhiteSpace(TxtDashScopeApiKey.Password))
                errors.Add("请填写阿里云百炼的 API Key。");
        }
        else if (RadioCloud.IsChecked == true)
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
            if (RadioSenseVoice.IsChecked == true)
            {
                var svc = new SenseVoiceStreamingService(
                    GetSelectedSenseVoiceModel(),
                    GetSelectedSourceLangCode(),
                    ChkEnableSpeakerDiarization.IsChecked == true,
                    SliderSpeakerThreshold.Value,
                    ChkEnableSpeakerTurnSplit.IsChecked == true,
                    ChkEnableInterimPreview.IsChecked == true);
                await svc.StartAsync(cts.Token);
                sttOk = true;
                await svc.StopAsync();
                svc.Dispose();
            }
            else if (RadioDashScope.IsChecked == true)
            {
                var svc = new DashScopeStreamingService(
                    TxtDashScopeApiKey.Password.Trim(),
                    GetSelectedDashScopeModel(),
                    GetSelectedSourceLangCode(),
                    TxtDashScopeEndpoint.Text.Trim());
                await svc.StartAsync(cts.Token);
                sttOk = true;
                await svc.StopAsync();
                svc.Dispose();
            }
            else if (RadioCloud.IsChecked == true)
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
        if (RadioSenseVoice.IsChecked == true) provider = SttProviderType.StreamingSenseVoice;
        else if (RadioDashScope.IsChecked == true) provider = SttProviderType.StreamingDashScope;
        else if (RadioLocal.IsChecked == true) provider = SttProviderType.Local;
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
        result.SenseVoiceModel = GetSelectedSenseVoiceModel();
        result.EnableSpeakerDiarization = ChkEnableSpeakerDiarization.IsChecked == true;
        result.EnableSpeakerTurnSplit = ChkEnableSpeakerTurnSplit.IsChecked == true;
        result.EnableInterimPreview = ChkEnableInterimPreview.IsChecked == true;
        result.SpeakerSimilarityThreshold = Math.Round(SliderSpeakerThreshold.Value, 2);
        result.DashScopeApiKey = TxtDashScopeApiKey.Password.Trim();
        result.DashScopeModel = GetSelectedDashScopeModel();
        result.DashScopeEndpoint = string.IsNullOrWhiteSpace(TxtDashScopeEndpoint.Text)
            ? DashScopeStreamingService.DefaultEndpoint
            : TxtDashScopeEndpoint.Text.Trim();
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
            new TranslationContext { Name = "CS 赛事解说", PromptSnippet = "Counter-Strike 2 esports commentary and stream. Use authentic Chinese CS terminology (e.g., clutch=残局, eco=经济局, peek=拉枪/探点, rotate=转点, entry=首杀/突破, trade=补枪, retake=回防, flash=闪光, smoke=烟雾). Keep player IDs, team names, weapon names (AWP, AK, Deagle), and map callouts natural and concise with hype casting energy." },
            new TranslationContext { Name = "日常直播", PromptSnippet = "Casual livestream and gaming commentary interacting with chat. Translate into lively, colloquial Chinese internet speech. Adapt slang, memes, and reactions naturally (e.g., chat=兄弟们/弹幕, cooked=寄了/完蛋, no way=不会吧/离谱). Keep sentences punchy, informal, and fix minor ASR speech-to-text typos by context." },
            new TranslationContext { Name = "采访 / 脱口秀", PromptSnippet = "Talk show, podcast, stand-up comedy, and celebrity/player interviews. Prioritize natural spoken Chinese, humor, sarcasm, punchlines, and speaker personality over literal translation. Preserve tone, witty banter, and rhetorical timing; adapt cultural idioms smoothly while keeping real names and titles intact." },
            new TranslationContext { Name = "计算机 / 学术课", PromptSnippet = "Computer science lectures, tech talks, and academic papers. Use accurate Chinese CS terminology while keeping code identifiers, APIs, commands, acronyms, and widely used English technical terms (e.g., Transformer, token, cache, thread, kernel) as-is. Keep phrasing clear, concise, and rigorous." },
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
