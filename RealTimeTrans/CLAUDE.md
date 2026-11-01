# RealTimeTrans - Windows 实时音频翻译软件

## 项目概述

两个功能，可以单独运行，也可以同时开启（`AppConfig.Mode`：`Translation`、`SoundCaption`、`Both`）：

- **实时翻译**：捕获 Windows 系统音频，通过语音识别 (STT) + LLM 翻译生成双语字幕，以悬浮窗口显示。
- **音效提示**：根据键鼠输入和系统事件显示仿 Minecraft 的提示（如 `左键 click-_^`）。这是纯视觉效果，不捕获、不分析音频，也不需要 STT/LLM。

## 技术栈

- C# / .NET 8 / WPF (UseWPF + UseWindowsForms + AllowUnsafeBlocks)
- NAudio 2.2.1 (WASAPI Loopback 音频捕获)
- Whisper.net 1.9.0 (本地 STT，批处理模式)
- Vosk 0.3.38 (本地流式 STT)
- HttpClient (云端 STT / LLM 翻译 API / Deepgram WebSocket)
- Hardcodet.NotifyIcon.Wpf 1.1.0 (系统托盘)

## 构建与运行

```bash
DOTNET="D:/trans/.dotnet/dotnet.exe"

# 构建
$DOTNET build D:/trans/RealTimeTrans/src/RealTimeTrans.csproj

# 运行
$DOTNET run --project D:/trans/RealTimeTrans/src/RealTimeTrans.csproj

# 发布单文件 exe（输出到 publish，配置、模型放在 exe 旁边）
D:/trans/RealTimeTrans/publish.bat

# 快捷启动
D:/trans/RealTimeTrans/run.bat
```

## 项目结构

```
RealTimeTrans/src/
├── App.xaml.cs                 # 入口，DI 接线，全局异常处理，生命周期管理
├── RealTimeTrans.csproj        # 项目文件，NuGet 依赖，AllowUnsafeBlocks=true
├── app.ico                     # 应用图标，由 assets/build_icon.py 生成，不要手改
├── Audio/
│   ├── AudioBuffer.cs          # 线程安全环形缓冲区，支持重叠切片 + TryReadAvailable (流式)
│   ├── AudioCapture.cs         # WASAPI Loopback 捕获，32bit float→16kHz PCM16 转换，跟随默认设备自动恢复
│   ├── DefaultRenderDeviceWatcher.cs # 默认输出设备切换通知
│   └── IAudioSource.cs         # 音频源抽象接口 (Start/Stop/IsCapturing/CurrentLevel/Notice)
├── STT/
│   ├── ISttService.cs          # 批处理 STT 接口
│   ├── IStreamingSttService.cs # 流式 STT 接口 + SttResult record
│   ├── LocalWhisperService.cs  # 本地 Whisper.net 1.9.0，模型自动下载，支持语言参数
│   ├── CloudWhisperService.cs  # 云端 OpenAI 兼容 Whisper API，支持语言参数
│   ├── DeepgramStreamingService.cs  # Deepgram WebSocket 流式 STT
│   └── VoskStreamingService.cs     # Vosk 本地流式 STT，模型自动下载，ModelsByLanguage 语言映射
├── Translation/
│   ├── ITranslatorService.cs   # 翻译接口
│   └── LlmTranslatorService.cs # OpenAI Chat Completions 兼容 API，SSE 流式输出，动态语言 prompt
├── Pipeline/
│   ├── TranslationPipeline.cs  # 核心管线，支持批处理和流式两种模式
│   ├── InterimText.cs          # 计算实时文字里已稳定的前缀
│   └── TargetLanguageText.cs   # 判断句子是否已经是目标语言
├── Models/
│   ├── AppConfig.cs            # 配置模型 (JSON 序列化)，含 SourceLangCode/SourceLang/TargetLang
│   ├── AudioChunk.cs           # 音频切片数据
│   ├── TextColor.cs            # 字体颜色解析和对比度计算
│   └── SubtitleSegment.cs      # 一句字幕的状态，以及管线状态
├── Services/
│   ├── ConfigService.cs        # config.json 读写
│   ├── HotkeyManager.cs        # 全局快捷键注册
│   ├── HotkeyRules.cs          # 哪些组合可以做全局快捷键
│   ├── SingleInstance.cs       # 单实例，再次启动时唤醒已运行的程序
│   └── NativeLibraries.cs      # 单文件发布时告诉 Whisper.net 原生库在哪
├── SoundCaptions/
│   ├── SoundCaptionController.cs   # 音效提示模式：连接事件监视器、规则引擎和提示栏
│   ├── Core/                   # 不依赖 Windows，可在 Linux 上跑单元测试
│   │   ├── SoundEvent.cs       # 事件类型、方向、Caption
│   │   ├── KeyChord.cs         # 组合键与文本互转
│   │   ├── SoundCaptionSettings.cs # 配置与规则模型
│   │   ├── SoundCaptionPresets.cs  # 预设文字（带颜文字）、游戏场景、配置迁移
│   │   ├── SoundCaptionEngine.cs   # 选规则、冷却、解析方向
│   │   ├── CaptionBoard.cs     # 提示行的合并、淘汰、淡出
│   │   └── InputStateTrackers.cs   # 长按过滤、电源状态边沿
│   └── Native/
│       ├── NativeMethods.cs    # Win32 声明
│       ├── SoundEventMonitor.cs    # 独立消息线程上的事件来源，按需注册
│       └── AudioEndpointWatcher.cs # 音量/静音/默认设备通知（不打开音频流）
└── UI/
    ├── SubtitleWindow.xaml/cs  # 字幕窗口，歌词式拖动和缩放、点击复制
    ├── ResizeGeometry.cs       # 边缘缩放的尺寸计算
    ├── SettingsWindow.xaml/cs  # 设置页面（TabControl 多标签），含真实 Test Connection
    ├── SettingsWindow.SoundCaptions.cs # 设置页的音效提示标签
    ├── TextColorPicker.cs      # 字体颜色选择（色板 + 自定义色值）
    ├── SoundCaptionWindow.xaml/cs  # 音效提示栏，点击穿透、不抢焦点
    └── TrayIcon.cs             # 系统托盘图标和菜单
```

## 打包

`publish.bat` 生成自包含单文件 exe，所有原生库都打进 exe，运行时解压到临时目录。

- Whisper.net 默认只在 exe 旁边找原生库，所以 `NativeLibraries.ConfigureWhisper` 要在启动时设置 `RuntimeOptions.LibraryPath`。它取路径的上级目录再找 `runtimes/<rid>/`，所以要传目录下的文件名，不能传库的真实路径。
- Vosk 走普通 P/Invoke，运行时能在解压目录找到，不用额外处理。
- 图标：`assets/build_icon.py` 里有四种设计（wave、bubble、pixel、wink），当前用 wink，`ACTIVE_DESIGN` 决定 `src/app.ico` 用哪个。运行它会更新所有 `assets/icon-*.svg` 和 `app.ico`。24px 及以下用简化版。
- Linux 上也能交叉编译：加 `-p:EnableWindowsTargeting=true`，exe 的图标和 GUI 子系统都正常。

## 音效提示模式

```
Raw Input（键鼠） / WinEvent（系统提示音、对话框、菜单、最小化、通知）
Shell Hook（窗口开关、任务栏闪烁） / 窗口消息（USB、电源、解锁）
Core Audio 通知（音量、静音、默认设备）
  → SoundEventMonitor（独立 STA 线程，只注册规则需要的来源）
  → SoundCaptionController（切到 UI 线程）
  → SoundCaptionEngine（当前场景的规则：自定义按键优先 → 预设；冷却；方向）
  → SoundCaptionWindow / CaptionBoard（同事件刷新原行，保持一半时长后淡出）
```

**和翻译同时运行：** 两者互不依赖。`SwitchMode` 只在翻译要启停时才重启管线，开关音效提示不会打断翻译的连接。暂停和显示/隐藏对正在运行的功能同时生效。

**场景：** `SoundCaptionSettings.Scenes` 里每个场景有自己的规则，默认有“桌面”和“游戏”，托盘菜单可以切换。`SoundCaptionPresets.Normalize` 在启动时把旧版的单一 `Rules` 迁入“桌面”，并补上新增的预设。

**隐私约束（改动时必须保持）：**

- 普通按键只显示类别，不显示具体字母；只有用户单独设置的按键才有专属文字。
- 虚拟键码只在内存中传递，不写日志、不落盘、不上传。设置页的事件监视也只显示类别和提示文字。

**其他约束：**

- 键鼠用 Raw Input 而不是全局钩子：不增加输入延迟，也不注入其他进程。
- 监听窗口是隐藏的顶层窗口，消息窗口 (`HWND_MESSAGE`) 收不到电源等广播。
- `AudioEndpointWatcher.OnVolumeNotification` 不能拿锁：释放设备时要等回调返回，持锁会死锁。
- 提示栏淡出用 50ms 定时器而不是 WPF 动画，避免分层窗口在游戏上方每帧重绘。
- 通知检测靠窗口类名和标题匹配，属于尽力而为，Windows 版本或语言不同可能失效。

## 排查“不出字”

运行日志在 exe 旁边的 `Logs/trans.log`（超过 2MB 轮换成 `.old`），只记状态、音量和错误，不记识别文字、译文、Key 和按键。每行 `音频:` 显示峰值、送识别、静音跳过、无语音结果和出字的累计数，先看数字卡在哪一步。

- 系统音量会影响 Loopback 捕获的电平，所以 `AudioLevels` 只把接近数字静音的片段当静音，不能用响度判断有没有人说话。
- 听不到声音时，`AudioCapture.DiagnoseSilence` 读各输出设备的音量表，判断声音是否在别的设备上、或被独占模式挡住，结果显示在字幕窗口上。
- 设备环回受系统音量和静音影响（具体行为因声卡而异，开发机的 Realtek 扬声器上出现过捕获电平为 0、设备音量表仍有读数的情况）。“电脑静音时也识别”开关（`CaptureIgnoresSystemVolume`）改用 `ProcessLoopbackCapture`，抓除本程序外所有程序的声音，启动失败时退回设备环回。
- 识别错误和音频问题一定要显示在窗口上：Windows 在全屏视频时会压住通知，只发托盘通知等于没提示。

## 数据流

### 批处理模式 (Local Whisper / Cloud Whisper)

```
AudioCapture (WASAPI Loopback 系统音频)
  → AudioBuffer (环形缓冲，5秒切片，0.5秒重叠)
  → TranslationPipeline.CaptureLoop (峰值低于 0.0005 才算静音，其余音频归一化后送识别)
  → Channel<AudioChunk>
  → ISttService.TranscribeAsync (本地 Whisper 或云端 API，每次发完整 WAV)
  → StartSegment (识别完马上占位) → TranslateSegmentAsync (SSE 流式，逐步更新同一行)
  → SubtitleWindow.UpdateSegment
```

### 流式模式 (Deepgram / Vosk)

```
AudioCapture (WASAPI Loopback 系统音频)
  → AudioBuffer (环形缓冲)
  → StreamingCaptureLoop (每100ms读取200ms数据 = 6400 bytes)
  → IStreamingSttService.SendAudioAsync (持续推流)
  → ResultReceived 事件
     ├─ IsFinal=false → InterimReady → SubtitleWindow.UpdateInterim (已稳定的词较亮，还在变的词斜体半透明)
     └─ IsFinal=true  → StartSegment (立刻占位) → TranslateSegmentAsync (最多 2 句并发) → SegmentChanged → SubtitleWindow.UpdateSegment
```

每句字幕是一个 `SubtitleSegment`，从 STT 定稿起就有固定 Id，状态从 `Translating` 到 `Done` 或 `Failed`。界面按 Id 更新自己那一行，所以翻译并发、乱序完成都不会打乱字幕顺序。翻译失败只标记那一行，不弹托盘通知。

```
管线状态 PipelineStatus (优先级从高到低)：Error > Paused > Starting > Reconnecting > Translating > Recognizing > Listening
```

## STT 接口

```csharp
// 批处理接口 — 每次发一段完整音频，返回完整文本
public interface ISttService
{
    Task<string> TranscribeAsync(AudioChunk chunk, CancellationToken ct);
    Task<bool> TestConnectionAsync(CancellationToken ct);
}

// 流式接口 — 保持长连接，持续推流，实时收结果
public interface IStreamingSttService : IDisposable
{
    Task StartAsync(CancellationToken ct);
    Task SendAudioAsync(byte[] pcmData, CancellationToken ct);
    event Action<SttResult> ResultReceived;
    event Action<SttConnectionStatus> ConnectionChanged; // 断线/恢复，Vosk 不会触发
    Task StopAsync();
}

public record SttResult(string Text, bool IsFinal);
public record SttConnectionStatus(bool IsConnected, string? Detail = null);
```

## 翻译服务

`LlmTranslatorService`：OpenAI Chat Completions 兼容 API，使用 SSE 流式输出（`stream: true`），逐 token 解析 `data:` 行中的 `delta.content`，并通过 `onPartial` 回调报告已收到的全文。Pipeline 把这些更新限制在每 50ms 最多一次。

System prompt 动态生成：`"Translate from {sourceLang} to {targetLang}. Output ONLY the translation, no explanations. Keep proper nouns, numbers, and technical terms as-is."`

支持多 LLM 配置（`TranslatorLlmConfig`），用户可在设置中新建/切换/删除不同的 LLM 配置。

## UI 架构

### SubtitleWindow（字幕悬浮窗）

- 每句一行，定稿后立刻出现，译文逐字填入；失败时该行显示原因，不影响其他行
- 条数可配置（`SubtitleMaxEntries`，默认 5），旧行略微变淡（最低 0.8）；用户往上翻时暂不裁剪，显示“回到最新”按钮
- 双字体大小（原文/译文独立字号）
- 类似桌面歌词：窗口任意位置按住拖动（Preview 事件里判断，因为 ScrollViewer 会吞掉左键按下），没拖动就算点击
- 缩放：四边四角的 `ResizeZone` 热区，用 `SetWindowPos` 一次设好位置和大小，避免拖左边、上边时对边抖动
- 工具栏只在鼠标悬停时浮现；`SubtitleTransparentWhenIdle` 开启时窗口背景也一起隐藏，每行字幕保留紧贴文字的深色底框
- 底框不能换成描边或阴影：白字在白色页面上对比度是 1.0。底框深度至少 `MinRowBackingOpacity`（0.85），白底上译文对比度约 7.3、原文约 6.0
- 打开设置时隐藏字幕窗口，否则置顶窗口会盖住设置页并挡住点击；关闭设置后恢复
- 背景不能完全透明（`IdleBackgroundAlpha`、`ResizeZone` 都留了一点点 alpha）：Windows 会让点击穿过 alpha 为 0 的像素，鼠标就找不到窗口了
- 鼠标移开后留下四角角标（`IdleHint`，深色外沿加白色内芯，什么页面都能看见）和右上角状态点（`IdleStatus`）；重连、错误、暂停时状态点旁边还有文字
- 位置和大小自动保存（`SubtitleLeft/Top/Width/Height`），保存设置时窗口和字幕都保留
- 隐藏按钮直接隐藏窗口，没有常驻的悬浮球；靠全局快捷键或再次启动 exe 恢复
- **点击复制**：点击字幕条目复制原文+译文到剪贴板，蓝色闪烁反馈（400ms）
- 工具栏：暂停按钮、状态灯（绿=监听，蓝=识别或翻译，黄=重连或听不到声音，红=错误，灰=暂停或启动中）、STT · LLM 名称、状态文字、音量条
- 窗口变窄时工具栏按 `_toolbarSlots` 的顺序让位：先隐藏名称和状态文字，再把语境和按钮收进“更多”菜单，暂停和状态灯始终保留（宽度计算在 `ToolbarLayout`）
- 背景颜色：可配置颜色（5种预设）和透明度
- 字体颜色：译文和原文分开设置，预设色和自定义 #RRGGBB（`TextColorPicker`）；`TextColor.WorstContrast` 算出太接近背景时，设置页显示提醒

### SettingsWindow（设置页面）

顶部选择工作模式（实时翻译、音效提示、同时开启），左侧导航（TabControl 改了模板）只显示当前模式用到的页面，底部是状态文字和按钮。样式都定义在 `SettingsWindow.xaml` 的 `Window.Resources` 里，`StaticResource` 必须先定义后引用。

1. **STT**：Cloud API / Local Whisper / Deepgram / Vosk 四种模式切换
2. **Translator**：多 LLM 配置管理
3. **Language**：源语言 / 目标语言（ComboBox 下拉选择，非自由输入）
4. **Style**：字幕样式（字号、透明度、条数、背景颜色、预览）
5. **Context**：翻译语境
6. **快捷键**：全局快捷键，任何模式都显示
7. **音效提示**：规则表格、自定义按键、提示栏样式、事件监视

- **Test Connection**：真实调用 API 测试连通性（不是只检查字段）
  - Cloud: GET `/v1/models`
  - Local: `EnsureInitializedAsync()`
  - Deepgram: WebSocket `StartAsync` + `StopAsync`
  - Vosk: 检查模型是否已下载
  - Translator: `TranslateAsync("Hello")` 实际调用
  - 15秒超时，测试中按钮禁用显示 "Testing..."

### 全局快捷键和单实例

- `HotkeyManager` 用 `RegisterHotKey` 注册，默认 `Ctrl+Alt+T` 显示/隐藏、`Ctrl+Alt+P` 暂停、`Ctrl+Alt+O` 设置，可在设置页修改。必须带 Ctrl、Alt 或 Win（功能键除外），否则会吞掉正常打字。设置打开期间暂时注销，方便录入新组合。
- `SingleInstance` 保证只运行一份。再次启动 exe 会唤醒已运行的那份：悬浮窗隐藏就显示，已显示就打开设置，所以固定到任务栏后可以当入口用。
- 升级 exe 前要先退出旧版，否则新版启动时只会唤醒旧版。

### TrayIcon（系统托盘）

- 右键菜单：显示/隐藏悬浮窗、工作模式、解锁提示栏位置和音效场景（音效提示运行时）、设置、暂停、退出
- `ShowNotification` 已做跨线程调度（`Dispatcher.BeginInvoke`），有 `_disposed` 防护

## 中英混合

- 源语言选“中英混合”（代码 `multi`）时，Deepgram 自动改用 `nova-3` + `language=multi` + `language_hint=zh/en` + `endpointing=100`，这是官方的混说方案（中文从 2026-10-23 起支持，见 `BuildEndpoint`）。Whisper 退回每段自动判断一种语言，Vosk 不支持混说。
- `TargetLanguageText.NeedsTranslation` 按文字种类判断句子是否已经是目标语言，是就直接显示，不调用 LLM（`SkipTranslationForTargetLanguage`，默认开）。目标语言单位数不到外语单位数 2 倍时才翻译，所以中文句子夹几个英文词也直接显示。
- 法语、德语目标靠文字分不清，总是翻译；英语目标只有源语言是 `multi` 时才跳过。

## 流式 STT 稳定性

- **启动预热**：只有 Vosk 有 3 秒预热（`StreamingWarmup`），因为它启动时常从底噪中幻觉出 "the" 等常见单词。Deepgram 不预热，避免吞掉开头。
- **Deepgram 保活**：Deepgram 约 10 秒收不到数据就断开，而系统静音时 WASAPI Loopback 不产生数据，所以空闲超过 4 秒发送 KeepAlive。
- **Deepgram 重连**：断线后按 1 秒起、最长 30 秒的退避自动重连，状态灯变黄。首次连接失败直接报错，不重试（多半是 Key 错了）。
- **暂停**：捕获循环持续清空缓冲区，恢复后不会补播暂停期间的音频。
- **音频设备**：默认输出设备切换或消失时，`AudioCapture` 自动重开捕获，失败每 2 秒重试。

## 并发安全

- `RestartActiveMode`：`_isRestarting` 防重入，避免快速操作导致多个 async void 并发争抢 pipeline
- `ExitApp`：`_isExiting` 守卫，先 null 化引用再 stop/dispose，防止与 RestartTranslation 交叉
- `ShowSettings`/`ToggleSubtitle`/`TogglePause`：检查 `_isExiting`/`_isRestarting`，避免退出/重启过程中操作已释放对象
- `TranslationPipeline.StopAsync`：`_stopped` 防双重调用
- `TranslationPipeline.Dispose`：`_disposed` 防双重释放，所有 dispose 包裹 try-catch
- `TranslateSegmentAsync`：检查 `_stopped`，避免 pipeline 停止后仍触发事件；管线重启时窗口的 `BeginSession` 把未完成的行标为“已中断”

## 关键设计决策

1. **双模式 Pipeline**：批处理和流式共用同一个 Pipeline 类
2. **接口抽象**：STT、翻译、音频源都是接口，支持切换
3. **IAudioSource 抽象**：AudioCapture 实现此接口，Pipeline 不关心具体实现
4. **WASAPI Loopback**：无需虚拟声卡，捕获所有系统音频
5. **全局异常处理**：App 级别捕获异常，写入 error.log
6. **SSE 流式翻译**：LLM 翻译使用 `stream: true`，逐 token 解析

## 已修复问题历史

| 问题 | 原因 | 修复 |
|------|------|------|
| Invalid wave file RIFF header | LocalWhisperService 传原始 PCM 给 Whisper.net | 添加 ConvertPcmToWav 包装 |
| AccessViolationException 闪退 | Whisper Processor 复用导致 native 状态污染 | 每次新建 Processor + 升级 1.9.0 |
| TrayIcon.ShowNotification 崩溃 | ShowBalloonTip 要求 UI 线程 | 加 Dispatcher.BeginInvoke + `_disposed` 防护 |
| 翻译停止不继续 | SttTranslateLoopAsync 异常后循环终止 | catch 不 break + 30秒超时保护 |
| 404 错误 | URL 末尾 /v1 重复拼接 | 自动去重归一化 |
| 字幕窗口点击穿透后无法恢复 | WS_EX_TRANSPARENT 导致 MouseEnter 不触发 | 移除 Win32 interop，依赖 WPF AllowsTransparency |
| SSE 解析数组越界 | 部分 SSE chunk 的 choices 为空数组或缺少 delta | TryGetProperty + GetArrayLength 检查 |
| TranslatorLlmConfig URL 为空 | CreateTranslatorService 读旧 flat 字段 | GetActiveTranslatorLlm() 从列表读取 |
| Vosk 模型下载文件锁定 | .downloading 文件被占用 | 下载到临时文件 + using 块 + 重试循环 |
| Vosk large 模型文件夹名不匹配 | zip 解压后文件夹有 -lgraph 后缀 | ModelFolderNames 字典映射 |
| ResizeGrip 在透明窗口不生效 | AllowsTransparency=True 下 ResizeGrip 不可用 | 改用自定义 Border 热区 + 手动拖拽逻辑 |
| Vosk 启动噪声伪识别 "the" | Vosk 语言模型从底噪幻觉出常见单词 | 流式 STT 3秒启动预热期 |
| IAudioSessionManager2 vtable 多余方法 | GetSimpleAudioVolumeLegacy 不在实际 vtable 中 | 移除多余方法 |
| IAudioSessionControl2 vtable 顺序错 | GetSessionIdentifier 和 GetSessionInstanceIdentifier 位置反了 | 按 SDK 正确排序 |
| Popup 点击导致新窗口 | StaysOpen="False" 事件冒泡到 DragMove | 改 StaysOpen="True" + 事件拦截 |
| Test Connection 只检查字段 | 没有真正调用 API | 创建服务实例调用 TestConnectionAsync |
| RestartTranslation 重入闪退 | 快速连开设置导致多个 async void 并发 | `_isRestarting` 防重入 |
| ExitApp 与 Restart 竞争 | 两个 async void 争抢 pipeline 资源 | `_isExiting` 守卫 + null 化引用后再 dispose |
| Pipeline StopAsync 后事件仍触发 | streaming 的 fire-and-forget Task 完成后访问已 null 对象 | `_stopped` 检查 + null-conditional |
| Pipeline Dispose/Stop 双重调用 | Dispose 和 Restart 各调一次 | `_disposed`/`_stopped` 防护 |

## 语言选择与模型映射

- 源语言/目标语言通过 ComboBox 选择（`SettingsWindow.xaml.cs` 中定义 `SourceLanguages`/`TargetLanguages` 数组）
- `AppConfig.SourceLang` 存显示名（如 "English"），`AppConfig.SourceLangCode` 存 ISO 639-1 代码（如 "en"）
- STT 服务使用 `SourceLangCode`，LLM prompt 使用 `SourceLang`/`TargetLang`
- Local Whisper 模型按语言动态加载：en → base/medium，其他 → small/medium
- Vosk 模型按语言过滤：`VoskStreamingService.ModelsByLanguage` 映射 langCode → (small, large)
- Vosk 仅支持 en/zh，选择其他语言时 STT tab 和 Language tab 显示警告
- Deepgram 的 `DeepgramLanguage` 字段已弃用，统一使用 `SourceLangCode`

## 注意事项

- git 提交信息用中文，不加 Co-Authored-By 等署名行
- UseWPF 和 UseWindowsForms 同时启用，需注意 `Color`/`Brushes` 类型歧义（用 `System.Windows.Media.Color` 或 `Media = System.Windows.Media` 别名）
- `Input = System.Windows.Input` 别名用于解决 WPF/WinForms 的 MouseEventArgs 歧义
- `Controls = System.Windows.Controls` 别名用于解决 Button/TextBlock 等类型歧义
- Whisper.net 和 Whisper.net.Runtime 版本必须一致（当前 1.9.0）
- Pipeline 事件从后台线程触发，UI 更新必须用 `Dispatcher.BeginInvoke`
- `SettingsWindow.SaveClick` 从 `AppConfig.Clone()` 开始改字段，设置页没管的字段会保留
- Vosk 包按构建机器的系统选原生库，`UseWindowsVoskLibraries` 目标保证在 Linux 上交叉编译时也打包 Windows 版
- `D:` 盘挂载到 WSL 时不允许 chmod：git 可以提交但不能 `git init` 或 `git config`，`sed -i` 会报权限错误
