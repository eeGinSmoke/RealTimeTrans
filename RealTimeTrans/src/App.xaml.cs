using RealTimeTrans.Audio;
using RealTimeTrans.Models;
using RealTimeTrans.Pipeline;
using RealTimeTrans.Services;
using RealTimeTrans.SoundCaptions;
using RealTimeTrans.SoundCaptions.Core;
using RealTimeTrans.SoundCaptions.Native;
using RealTimeTrans.STT;
using RealTimeTrans.Translation;
using RealTimeTrans.UI;

namespace RealTimeTrans;

/// <summary>
/// Application entry point. Wires up DI, global exception handling,
/// and manages the lifecycle of the active mode (translation or sound captions)
/// and the system tray icon.
/// </summary>
public partial class App : System.Windows.Application
{
    public static AppConfig Config { get; private set; } = new();
    public static ConfigService ConfigService { get; } = new();

    private AudioCapture? _audioCapture;
    private AudioBuffer? _audioBuffer;
    private TranslationPipeline? _pipeline;
    private SubtitleWindow? _subtitleWindow;
    private SoundCaptionController? _soundCaptions;
    private SingleInstance? _singleInstance;
    private HotkeyManager? _hotkeys;
    private readonly SoundEventMonitor _soundEventMonitor = new();
    private SettingsWindow? _settingsWindow;
    private TrayIcon? _trayIcon;
    private bool _isRestarting; // Prevents reentrant RestartTranslation calls
    private bool _isExiting;    // Guards against operations during shutdown
    private bool _subtitleHiddenByUser;

    protected override void OnStartup(System.Windows.StartupEventArgs e)
    {
        base.OnStartup(e);

        _singleInstance = new SingleInstance();
        if (!_singleInstance.IsFirst)
        {
            _singleInstance.ActivateFirstInstance();
            Shutdown();
            return;
        }
        _singleInstance.ListenForOtherInstances(
            () => Dispatcher.BeginInvoke(OnStartedAgain));

        DispatcherUnhandledException += (_, args) =>
        {
            var ex = args.Exception;
            System.Diagnostics.Debug.WriteLine($"UI unhandled exception: {ex}");
            AppLog.Write($"界面未处理异常: {ex}");
            try
            {
                var logPath = System.IO.Path.Combine(AppContext.BaseDirectory, "error.log");
                System.IO.File.AppendAllText(logPath, $"[{DateTime.Now}] {ex}\n\n");
            }
            catch { }
            System.Windows.MessageBox.Show(
                $"Unhandled exception:\n\n{ex.Message}\n\nSee error.log for details.",
                "RealTimeTrans Error",
                System.Windows.MessageBoxButton.OK,
                System.Windows.MessageBoxImage.Error);
            args.Handled = true;
        };

        AppDomain.CurrentDomain.UnhandledException += (_, args) =>
        {
            var ex = args.ExceptionObject as Exception;
            System.Diagnostics.Debug.WriteLine($"Domain unhandled exception: {ex}");
            AppLog.Write($"未处理异常: {ex}");
        };

        TaskScheduler.UnobservedTaskException += (_, args) =>
        {
            System.Diagnostics.Debug.WriteLine($"Unobserved task exception: {args.Exception}");
            AppLog.Write($"后台任务异常: {args.Exception}");
            args.SetObserved();
        };

        NativeLibraries.ConfigureWhisper();

        Config = ConfigService.Load();

        // Migrate old flat translator fields to new LLM config list
        if (Config.TranslatorLlms.Count == 0 && !string.IsNullOrWhiteSpace(Config.TranslatorBaseUrl))
        {
            Config.TranslatorLlms.Add(new TranslatorLlmConfig
            {
                Name = "Default",
                BaseUrl = Config.TranslatorBaseUrl,
                ApiKey = Config.TranslatorApiKey,
                Model = Config.TranslatorModel
            });
            Config.ActiveTranslatorLlm = "Default";
        }

        // Migrate: populate default translation contexts if empty
        if (Config.TranslationContexts.Count == 0)
        {
            Config.TranslationContexts.AddRange(new[]
            {
                new TranslationContext { Name = "General", PromptSnippet = "" },
                new TranslationContext { Name = "CS 赛事解说", PromptSnippet = "Counter-Strike 2 esports commentary and stream. Use authentic Chinese CS terminology (e.g., clutch=残局, eco=经济局, peek=拉枪/探点, rotate=转点, entry=首杀/突破, trade=补枪, retake=回防, flash=闪光, smoke=烟雾). Keep player IDs, team names, weapon names (AWP, AK, Deagle), and map callouts natural and concise with hype casting energy." },
                new TranslationContext { Name = "日常直播", PromptSnippet = "Casual livestream and gaming commentary interacting with chat. Translate into lively, colloquial Chinese internet speech. Adapt slang, memes, and reactions naturally (e.g., chat=兄弟们/弹幕, cooked=寄了/完蛋, no way=不会吧/离谱). Keep sentences punchy, informal, and fix minor ASR speech-to-text typos by context." },
                new TranslationContext { Name = "采访 / 脱口秀", PromptSnippet = "Talk show, podcast, stand-up comedy, and celebrity/player interviews. Prioritize natural spoken Chinese, humor, sarcasm, punchlines, and speaker personality over literal translation. Preserve tone, witty banter, and rhetorical timing; adapt cultural idioms smoothly while keeping real names and titles intact." },
                new TranslationContext { Name = "计算机 / 学术课", PromptSnippet = "Computer science lectures, tech talks, and academic papers. Use accurate Chinese CS terminology while keeping code identifiers, APIs, commands, acronyms, and widely used English technical terms (e.g., Transformer, token, cache, thread, kernel) as-is. Keep phrasing clear, concise, and rigorous." },
            });
        }

        SoundCaptionPresets.Normalize(Config.SoundCaptions);

        var exePath = Environment.ProcessPath;
        AppLog.Write($"启动: exe时间={(exePath == null ? "?" : System.IO.File.GetLastWriteTime(exePath).ToString("yyyy-MM-dd HH:mm:ss"))} 模式={Config.Mode}");

        _soundEventMonitor.ErrorOccurred += msg => _trayIcon?.ShowNotification("RealTimeTrans", msg);

        _trayIcon = new TrayIcon();
        _trayIcon.Initialize();
        _trayIcon.ShowSettings += () => ShowSettings(forceOpen: false);
        _trayIcon.ToggleSubtitle += ToggleSubtitle;
        _trayIcon.TogglePause += TogglePause;
        _trayIcon.ExitApp += ExitApp;
        _trayIcon.SwitchMode += SwitchMode;
        _trayIcon.ToggleCaptionLock += ToggleCaptionLock;
        _trayIcon.SwitchScene += SwitchScene;
        _trayIcon.SetMode(Config.Mode);

        _hotkeys = new HotkeyManager();
        ApplyHotkeys();
        ShowHotkeyHintOnce();

        if (NeedsTranslationSetup(Config.Mode))
        {
            ShowSettings(forceOpen: true);
        }
        else
        {
            StartActiveMode();
        }
    }

    // Sound captions work without any STT or LLM setup.
    private static bool NeedsTranslationSetup(AppMode mode) =>
        mode.UsesTranslation() && !Config.IsConfigured;

    private void ApplyHotkeys()
    {
        var failed = _hotkeys?.Apply(new (string, Action)[]
        {
            (Config.HotkeyToggleOverlay, ToggleSubtitle),
            (Config.HotkeyPause, TogglePause),
            (Config.HotkeySettings, () => ShowSettings(forceOpen: false)),
        });

        if (failed is { Count: > 0 })
            _trayIcon?.ShowNotification("RealTimeTrans", $"快捷键 {string.Join("、", failed)} 被其他程序占用，可以在设置里换一个");
    }

    private void ShowHotkeyHintOnce()
    {
        if (Config.HotkeyHintShown || string.IsNullOrWhiteSpace(Config.HotkeyToggleOverlay))
            return;

        Config.HotkeyHintShown = true;
        ConfigService.Save(Config);
        _trayIcon?.ShowNotification("RealTimeTrans", $"按 {Config.HotkeyToggleOverlay} 显示或隐藏悬浮窗");
    }

    /// <summary>
    /// The exe was started while already running, such as from a taskbar pin: bring back the
    /// overlays if they're hidden, otherwise open settings.
    /// </summary>
    private void OnStartedAgain()
    {
        if (_isExiting || _isRestarting) return;

        if (_settingsWindow?.IsVisible == true)
        {
            _settingsWindow.Activate();
        }
        else if (_subtitleWindow?.IsVisible == false || _soundCaptions?.IsVisible == false)
        {
            SetOverlaysVisible(true);
        }
        else
        {
            ShowSettings(forceOpen: false);
        }
    }

    private void StartActiveMode()
    {
        _trayIcon?.SetMode(Config.Mode);
        _trayIcon?.SetScenes(Config.SoundCaptions.Scenes.Select(s => s.Name), Config.SoundCaptions.ActiveScene);

        if (Config.Mode.UsesSoundCaptions())
            StartSoundCaptions();
        if (Config.Mode.UsesTranslation())
            StartTranslation();
    }

    private void StartSoundCaptions()
    {
        _soundCaptions = new SoundCaptionController(_soundEventMonitor, Config.SoundCaptions);
        _soundCaptions.SettingsRequested += (_, _) => ShowSettings(forceOpen: false);
        _soundCaptions.SwitchModeRequested += (_, _) => SwitchMode(AppMode.Translation);
        _soundCaptions.PositionSaved += (_, _) => ConfigService.Save(Config);
        _soundCaptions.Start();
    }

    /// <summary>
    /// Changes what runs. Translation may still need its first-time setup, in which case the
    /// choice only takes effect if the settings dialog is saved. Sound captions turn on and off
    /// without touching a running translation, which would drop its connection and unfinished rows.
    /// </summary>
    private void SwitchMode(AppMode target)
    {
        if (_isExiting || _isRestarting || Config.Mode == target) return;

        if (NeedsTranslationSetup(target))
        {
            ShowSettings(forceOpen: false, preselectedMode: target);
            return;
        }

        var translationChanges = Config.Mode.UsesTranslation() != target.UsesTranslation();
        Config.Mode = target;
        ConfigService.Save(Config);

        if (translationChanges)
        {
            RestartActiveMode();
        }
        else
        {
            RestartSoundCaptions();
            _trayIcon?.SetMode(target);
        }
    }

    private void RestartSoundCaptions()
    {
        _soundCaptions?.Dispose();
        _soundCaptions = null;

        if (Config.Mode.UsesSoundCaptions())
        {
            StartSoundCaptions();

            // Pausing covers everything that runs, so stay in step with a paused translation.
            if (_pipeline?.IsPaused == true)
                _soundCaptions!.Pause();
        }
    }

    private void SwitchScene(string name)
    {
        if (_isExiting || _isRestarting || Config.SoundCaptions.ActiveScene == name) return;

        Config.SoundCaptions.ActiveScene = name;
        ConfigService.Save(Config);
        _trayIcon?.SetScenes(Config.SoundCaptions.Scenes.Select(s => s.Name), name);
        RestartSoundCaptions();
    }

    private void ToggleCaptionLock()
    {
        if (_isExiting || _isRestarting) return;
        _soundCaptions?.ToggleUnlocked();
    }

    /// <summary>
    /// Creates audio buffer/capture, translation pipeline, and subtitle window,
    /// then starts the pipeline. Called on initial startup and after settings change.
    /// </summary>
    private void StartTranslation()
    {
        _audioBuffer = new AudioBuffer();
        _audioCapture = new AudioCapture(_audioBuffer) { IgnoreSystemVolume = Config.CaptureIgnoresSystemVolume };
        _audioCapture.Notice += msg => _trayIcon?.ShowNotification("RealTimeTrans", msg);

        var isStreaming = Config.SttProvider is SttProviderType.StreamingDeepgram
            or SttProviderType.StreamingVosk
            or SttProviderType.StreamingSenseVoice
            or SttProviderType.StreamingDashScope;

        if (isStreaming)
        {
            _pipeline = new TranslationPipeline(
                _audioCapture,
                _audioBuffer,
                () => CreateStreamingSttService()!,
                () => CreateTranslatorService(),
                streaming: true);
        }
        else
        {
            _pipeline = new TranslationPipeline(
                _audioCapture,
                _audioBuffer,
                () => CreateSttService(),
                () => CreateTranslatorService());
        }

        AppLog.Write($"开始翻译: 识别={Config.SttProvider} 模型={Config.LocalWhisperModel} 源语言={Config.SourceLangCode} 目标语言={Config.TargetLang} 翻译模型={GetActiveTranslatorLlm()?.Model}");

        _pipeline.DiagnosticWritten += AppLog.Write;

        _pipeline.SourceLang = Config.SourceLang;
        _pipeline.TargetLang = Config.TargetLang;
        _pipeline.SourceLangCode = Config.SourceLangCode;
        _pipeline.TargetLangCode = TargetLanguageText.CodeFromName(Config.TargetLang);
        _pipeline.SkipTranslationForTargetLanguage = Config.SkipTranslationForTargetLanguage;
        _pipeline.TranslationContext = Config.TranslationContexts
            .FirstOrDefault(c => c.Name == Config.ActiveContext)?.PromptSnippet;

        // Vosk often hallucinates common words (e.g. "the") from background noise right after starting.
        _pipeline.StreamingWarmup = Config.SttProvider == SttProviderType.StreamingVosk
            ? TimeSpan.FromSeconds(3)
            : TimeSpan.Zero;

        _pipeline.SegmentChanged += segment =>
        {
            _subtitleWindow?.UpdateSegment(segment);
        };

        _pipeline.InterimReady += text =>
        {
            _subtitleWindow?.UpdateInterim(text);
        };

        _pipeline.InterimCleared += () =>
        {
            _subtitleWindow?.ClearInterim();
        };

        _pipeline.ErrorOccurred += msg =>
        {
            _trayIcon?.ShowNotification("RealTimeTrans", msg);
        };

        _pipeline.StatusChanged += status =>
        {
            if (status.State is not (PipelineState.Listening or PipelineState.Recognizing or PipelineState.Translating))
                AppLog.Write($"状态: {status.State} {status.Message}");
            _subtitleWindow?.SetStatus(status);
        };

        // The window survives a settings change, so subtitles and position carry over.
        if (_subtitleWindow == null)
            CreateSubtitleWindow();
        else
            _subtitleWindow.BeginSession();

        var window = _subtitleWindow!;
        window.ApplyConfig(Config);
        window.LevelProvider = () => _audioCapture?.CurrentLevel ?? 0f;
        if (!window.IsVisible && !_subtitleHiddenByUser)
            window.Show();

        // Populate context list in subtitle window
        window.SetContexts(Config.TranslationContexts.Select(c => c.Name));
        window.SetActiveContext(Config.ActiveContext);

        // Show provider info in status bar
        window.ShowProvider(GetSttDisplayName(), GetActiveTranslatorLlm()?.Name ?? "LLM", Config.ActiveContext);

        _ = _pipeline.StartAsync();
    }

    private void CreateSubtitleWindow()
    {
        _subtitleWindow = new SubtitleWindow();
        _subtitleWindow.SettingsRequested += (_, _) => ShowSettings(forceOpen: false);
        _subtitleWindow.PauseToggled += (_, _) => TogglePause();
        _subtitleWindow.ExitRequested += (_, _) => ExitApp();
        _subtitleWindow.HideRequested += (_, _) =>
        {
            SetOverlaysVisible(false);

            var hotkey = Config.HotkeyToggleOverlay;
            _trayIcon?.ShowNotification("RealTimeTrans", string.IsNullOrWhiteSpace(hotkey)
                ? "悬浮窗已隐藏，可以从托盘菜单恢复"
                : $"悬浮窗已隐藏，按 {hotkey} 恢复");
        };
        _subtitleWindow.SwitchModeRequested += (_, _) =>
            SwitchMode(Config.Mode == AppMode.Both ? AppMode.Translation : AppMode.Both);
        _subtitleWindow.ContextChanged += (_, contextName) =>
        {
            if (_isExiting || _isRestarting) return;
            var ctx = Config.TranslationContexts.FirstOrDefault(c => c.Name == contextName);
            if (ctx != null)
            {
                Config.ActiveContext = contextName;
                if (_pipeline != null) _pipeline.TranslationContext = ctx.PromptSnippet;
                _subtitleWindow?.ShowProvider(GetSttDisplayName(), GetActiveTranslatorLlm()?.Name ?? "LLM", contextName);
                ConfigService.Save(Config);
            }
        };
        _subtitleWindow.GeometryChanged += rect =>
        {
            if (_isExiting) return;
            Config.SubtitleLeft = rect.Left;
            Config.SubtitleTop = rect.Top;
            Config.SubtitleWidth = rect.Width;
            Config.SubtitleHeight = rect.Height;
            ConfigService.Save(Config);
        };
    }

    private static string GetSttDisplayName() => Config.SttProvider switch
    {
        SttProviderType.Local => "Whisper",
        SttProviderType.Cloud => "Cloud STT",
        SttProviderType.StreamingDeepgram => "Deepgram",
        SttProviderType.StreamingVosk => "Vosk",
        SttProviderType.StreamingSenseVoice => "SenseVoice",
        SttProviderType.StreamingDashScope => "百炼流式",
        _ => "STT"
    };

    private ISttService CreateSttService()
    {
        if (Config.SttProvider == SttProviderType.Local)
            return new LocalWhisperService(Config.LocalWhisperModel, Config.SourceLangCode);

        return new CloudWhisperService(Config.CloudSttBaseUrl, Config.CloudSttApiKey, Config.CloudSttModel, Config.SourceLangCode);
    }

    private IStreamingSttService CreateStreamingSttService()
    {
        return Config.SttProvider switch
        {
            SttProviderType.StreamingDeepgram => new DeepgramStreamingService(
                Config.DeepgramApiKey, Config.DeepgramModel, Config.SourceLangCode),
            SttProviderType.StreamingVosk => new VoskStreamingService(Config.VoskModelPath),
            SttProviderType.StreamingSenseVoice => new SenseVoiceStreamingService(
                Config.SenseVoiceModel,
                Config.SourceLangCode,
                Config.EnableSpeakerDiarization,
                Config.SpeakerSimilarityThreshold,
                Config.EnableSpeakerTurnSplit,
                Config.EnableInterimPreview),
            SttProviderType.StreamingDashScope => new DashScopeStreamingService(
                Config.DashScopeApiKey, Config.DashScopeModel, Config.SourceLangCode, Config.DashScopeEndpoint),
            _ => throw new InvalidOperationException($"Unsupported streaming STT provider: {Config.SttProvider}")
        };
    }

    private ITranslatorService CreateTranslatorService()
    {
        // Prefer active LLM config from list over flat fields
        var activeLlm = GetActiveTranslatorLlm();
        if (activeLlm != null)
            return new LlmTranslatorService(activeLlm.BaseUrl, activeLlm.ApiKey, activeLlm.Model);

        return new LlmTranslatorService(Config.TranslatorBaseUrl, Config.TranslatorApiKey, Config.TranslatorModel);
    }

    private TranslatorLlmConfig? GetActiveTranslatorLlm()
    {
        if (Config.TranslatorLlms.Count == 0) return null;

        // Try to find by active name
        if (!string.IsNullOrWhiteSpace(Config.ActiveTranslatorLlm))
        {
            var match = Config.TranslatorLlms.FirstOrDefault(
                l => l.Name == Config.ActiveTranslatorLlm);
            if (match != null) return match;
        }

        // Fallback to first config
        return Config.TranslatorLlms[0];
    }

    private void ShowSettings(bool forceOpen, AppMode? preselectedMode = null)
    {
        if (_isExiting || _isRestarting) return;

        if (_settingsWindow?.IsVisible == true)
        {
            _settingsWindow.Activate();
            return;
        }

        // Pause the active mode while settings are open. Locking first saves a dragged
        // overlay position into Config, which the settings dialog copies from.
        var captionsWerePaused = _soundCaptions?.IsPaused == true;
        var pipelineWasPaused = _pipeline?.IsPaused == true;
        var subtitleWasVisible = _subtitleWindow?.IsVisible == true;

        void RestoreActiveMode()
        {
            ApplyHotkeys();
            if (!pipelineWasPaused) _pipeline?.Resume();
            if (!captionsWerePaused) _soundCaptions?.Resume();
            if (subtitleWasVisible) _subtitleWindow?.Show();
        }

        // Hotkeys are off while settings are open, so new ones can be typed into the capture boxes.
        _hotkeys?.Clear();

        _pipeline?.Pause();
        _soundCaptions?.Lock();
        _soundCaptions?.Pause();

        // The always-on-top overlay would otherwise sit over the dialog and catch clicks meant for
        // whatever is behind it. Translation is paused here anyway, so it has nothing to show.
        _subtitleWindow?.Hide();

        try
        {
            _settingsWindow = new SettingsWindow(Config, _soundEventMonitor, preselectedMode);
        }
        catch (Exception ex)
        {
            var msg = $"Failed to create SettingsWindow:\n\n{ex}";
            System.Diagnostics.Debug.WriteLine(msg);
            try
            {
                var logPath = System.IO.Path.Combine(AppContext.BaseDirectory, "error.log");
                System.IO.File.AppendAllText(logPath, $"[{DateTime.Now}] {msg}\n\n");
            }
            catch { }
            System.Windows.MessageBox.Show(ex.ToString(), "Settings Error",
                System.Windows.MessageBoxButton.OK, System.Windows.MessageBoxImage.Error);
            RestoreActiveMode();
            return;
        }

        bool? result;
        try
        {
            result = _settingsWindow.ShowDialog();
        }
        catch (Exception ex)
        {
            var msg = $"ShowDialog failed:\n\n{ex}";
            System.Diagnostics.Debug.WriteLine(msg);
            try
            {
                var logPath = System.IO.Path.Combine(AppContext.BaseDirectory, "error.log");
                System.IO.File.AppendAllText(logPath, $"[{DateTime.Now}] {msg}\n\n");
            }
            catch { }
            System.Windows.MessageBox.Show(ex.ToString(), "Settings Error",
                System.Windows.MessageBoxButton.OK, System.Windows.MessageBoxImage.Error);
            RestoreActiveMode();
            return;
        }

        if (result == true)
        {
            Config = _settingsWindow.Result;
            ConfigService.Save(Config);
            ApplyHotkeys();
            RestartActiveMode();
        }
        else if (NeedsTranslationSetup(Config.Mode) && forceOpen)
        {
            Shutdown();
        }
        else
        {
            // Cancelled — back to how things were before opening settings
            RestoreActiveMode();
        }
    }

    /// <summary>
    /// Tears down whichever mode is running, then starts the configured mode with the
    /// updated config. Uses _isRestarting guard to prevent concurrent restarts
    /// from rapid settings opens.
    /// </summary>
    private async void RestartActiveMode()
    {
        if (_isRestarting || _isExiting) return;
        _isRestarting = true;

        try
        {
            var oldPipeline = _pipeline;
            var oldCaptions = _soundCaptions;

            // Staying in translation keeps the window; leaving translation closes it.
            var oldWindow = Config.Mode.UsesTranslation() ? null : _subtitleWindow;
            if (oldWindow != null)
                _subtitleWindow = null;

            _pipeline = null;
            _soundCaptions = null;

            oldCaptions?.Dispose();

            if (oldPipeline != null)
            {
                try
                {
                    await oldPipeline.StopAsync();
                }
                catch (Exception ex)
                {
                    System.Diagnostics.Debug.WriteLine($"Error stopping pipeline: {ex}");
                }
                oldPipeline.Dispose();
            }

            oldWindow?.Close();

            if (!_isExiting)
                StartActiveMode();
        }
        finally
        {
            _isRestarting = false;
        }
    }

    private void ToggleSubtitle()
    {
        if (_isExiting || _isRestarting) return;

        SetOverlaysVisible(!(_subtitleWindow?.IsVisible ?? _soundCaptions?.IsVisible ?? true));
    }

    /// <summary>Everything running shows or hides together.</summary>
    private void SetOverlaysVisible(bool show)
    {
        if (_isExiting || _isRestarting) return;

        try
        {
            if (_subtitleWindow != null)
            {
                if (show) _subtitleWindow.Show();
                else _subtitleWindow.Hide();
                _subtitleHiddenByUser = !show;
            }

            _soundCaptions?.SetVisible(show);
        }
        catch { }
    }

    private void TogglePause()
    {
        if (_isExiting || _isRestarting) return;

        var pipeline = _pipeline;
        var captions = _soundCaptions;

        try
        {
            // Everything running pauses together. The pipeline publishes its status, and the subtitle
            // window's pause button follows it.
            var pause = !(pipeline?.IsPaused ?? captions?.IsPaused ?? true);

            if (pause)
            {
                pipeline?.Pause();
                captions?.Pause();
            }
            else
            {
                pipeline?.Resume();
                captions?.Resume();
            }

            // The caption overlay is click-through and may be empty, so confirm from the tray.
            if (pipeline == null && captions != null)
                _trayIcon?.ShowNotification("RealTimeTrans", pause ? "音效提示已暂停" : "音效提示已继续");
        }
        catch { }
    }

    /// <summary>
    /// Gracefully shuts down the application. Sets _isExiting first to block
    /// concurrent RestartTranslation/ToggleSubtitle/TogglePause, then nulls
    /// references before disposing to avoid cross-thread races.
    /// </summary>
    private async void ExitApp()
    {
        if (_isExiting) return;
        _isExiting = true;

        try
        {
            var pipeline = _pipeline;
            _pipeline = null;

            if (pipeline != null)
            {
                try { await pipeline.StopAsync(); } catch { }
                pipeline.Dispose();
            }

            _audioCapture?.Dispose();
            _audioCapture = null;
            _subtitleWindow?.Close();
            _subtitleWindow = null;
            _soundCaptions?.Dispose();
            _soundCaptions = null;
            _soundEventMonitor.Dispose();
            _hotkeys?.Dispose();
            _hotkeys = null;
            _trayIcon?.Dispose();
            _trayIcon = null;

            Shutdown();
        }
        catch (Exception ex)
        {
            System.Diagnostics.Debug.WriteLine($"ExitApp error: {ex}");
            Shutdown();
        }
    }

    protected override void OnExit(System.Windows.ExitEventArgs e)
    {
        _pipeline?.Dispose();
        _audioCapture?.Dispose();
        _soundCaptions?.Dispose();
        _soundEventMonitor.Dispose();
        _hotkeys?.Dispose();
        _trayIcon?.Dispose();
        _singleInstance?.Dispose();
        base.OnExit(e);
    }

    private static void ShowErrorDialog(string title, string detail)
    {
        var win = new System.Windows.Window
        {
            Title = title,
            Width = 500,
            Height = 320,
            WindowStartupLocation = System.Windows.WindowStartupLocation.CenterScreen,
            ResizeMode = System.Windows.ResizeMode.CanResizeWithGrip,
            ShowInTaskbar = true,
            Topmost = true
        };

        var grid = new System.Windows.Controls.Grid();
        grid.RowDefinitions.Add(new System.Windows.Controls.RowDefinition { Height = new System.Windows.GridLength(1, System.Windows.GridUnitType.Star) });
        grid.RowDefinitions.Add(new System.Windows.Controls.RowDefinition { Height = System.Windows.GridLength.Auto });

        var textBox = new System.Windows.Controls.TextBox
        {
            Text = detail,
            IsReadOnly = true,
            TextWrapping = System.Windows.TextWrapping.Wrap,
            VerticalScrollBarVisibility = System.Windows.Controls.ScrollBarVisibility.Auto,
            FontFamily = new System.Windows.Media.FontFamily("Consolas"),
            FontSize = 12,
            Margin = new System.Windows.Thickness(12)
        };
        System.Windows.Controls.Grid.SetRow(textBox, 0);

        var copyBtn = new System.Windows.Controls.Button
        {
            Content = "复制 (Copy)",
            Width = 100,
            Height = 30,
            Margin = new System.Windows.Thickness(12)
        };
        copyBtn.Click += (_, _) =>
        {
            try { System.Windows.Clipboard.SetText(textBox.Text); } catch { }
            copyBtn.Content = "已复制 ✓";
        };
        System.Windows.Controls.Grid.SetRow(copyBtn, 1);

        grid.Children.Add(textBox);
        grid.Children.Add(copyBtn);
        win.Content = grid;
        win.Show();
    }
}
