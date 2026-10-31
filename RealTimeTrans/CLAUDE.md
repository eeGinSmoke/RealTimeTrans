# RealTimeTrans - Windows 实时音频翻译软件

## 项目概述

实时捕获 Windows 系统音频，通过语音识别 (STT) + LLM 翻译生成双语字幕，以悬浮窗口显示。

## 技术栈

- C# / .NET 8 / WPF (UseWPF + UseWindowsForms + AllowUnsafeBlocks)
- NAudio 2.2.1 (WASAPI Loopback 音频捕获)
- Whisper.net 1.9.0 (本地 STT，批处理模式)
- Vosk 0.3.38 (本地流式 STT)
- HttpClient (云端 STT / LLM 翻译 API / Deepgram WebSocket)
- Hardcodet.NotifyIcon.Wpf 1.1.0 (系统托盘)

## 构建与运行

```bash
DOTNET="D:/project/trans/.dotnet/dotnet.exe"

# 构建
$DOTNET build D:/project/trans/RealTimeTrans/src/RealTimeTrans.csproj

# 运行
$DOTNET run --project D:/project/trans/RealTimeTrans/src/RealTimeTrans.csproj

# 发布单文件 exe
$DOTNET publish D:/project/trans/RealTimeTrans/src/RealTimeTrans.csproj -r win-x64 --self-contained -c Release -p:PublishSingleFile=true -o D:/project/trans/RealTimeTrans/publish

# 快捷启动
D:/project/trans/RealTimeTrans/run.bat
```

## 项目结构

```
RealTimeTrans/src/
├── App.xaml.cs                 # 入口，DI 接线，全局异常处理，生命周期管理
├── RealTimeTrans.csproj        # 项目文件，NuGet 依赖，AllowUnsafeBlocks=true
├── app.ico                     # 应用图标（蓝色 T 字）
├── Audio/
│   ├── AudioBuffer.cs          # 线程安全环形缓冲区，支持重叠切片 + TryReadAvailable (流式)
│   ├── AudioCapture.cs         # WASAPI Loopback 捕获，32bit float→16kHz PCM16 转换，实现 IAudioSource
│   └── IAudioSource.cs         # 音频源抽象接口 (Start/Stop/IsCapturing/Dispose)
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
│   └── TranslationPipeline.cs  # 核心管线，支持批处理和流式两种模式
├── Models/
│   ├── AppConfig.cs            # 配置模型 (JSON 序列化)，含 SourceLangCode/SourceLang/TargetLang
│   ├── AudioChunk.cs           # 音频切片数据
│   └── TranslationResult.cs    # 翻译结果
├── Services/
│   └── ConfigService.cs        # config.json 读写
└── UI/
    ├── SubtitleWindow.xaml/cs  # 连续字幕窗口，含缩放手柄、点击复制
    ├── SettingsWindow.xaml/cs  # 设置页面（TabControl 多标签），含真实 Test Connection
    └── TrayIcon.cs             # 系统托盘图标和菜单
```

## 数据流

### 批处理模式 (Local Whisper / Cloud Whisper)

```
AudioCapture (WASAPI Loopback 系统音频)
  → AudioBuffer (环形缓冲，5秒切片，0.5秒重叠)
  → TranslationPipeline.CaptureLoop (静音检测，阈值 0.005)
  → Channel<AudioChunk>
  → ISttService.TranscribeAsync (本地 Whisper 或云端 API，每次发完整 WAV)
  → ITranslatorService.TranslateAsync (LLM Chat Completions API, SSE 流式)
  → SubtitleWindow.UpdateSubtitle (追加式双语字幕，最多保留5条)
```

### 流式模式 (Deepgram / Vosk)

```
AudioCapture (WASAPI Loopback 系统音频)
  → AudioBuffer (环形缓冲)
  → StreamingCaptureLoop (每100ms读取200ms数据 = 6400 bytes)
  → IStreamingSttService.SendAudioAsync (持续推流)
  → ResultReceived 事件
     ├─ IsFinal=false → InterimReady → SubtitleWindow.UpdateInterim (斜体半透明)
     └─ IsFinal=true  → ITranslatorService.TranslateAsync (SSE 流式) → TranslationReady → SubtitleWindow.UpdateSubtitle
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
    Task StopAsync();
}

public record SttResult(string Text, bool IsFinal);
```

## 翻译服务

`LlmTranslatorService`：OpenAI Chat Completions 兼容 API，使用 SSE 流式输出（`stream: true`），逐 token 解析 `data:` 行中的 `delta.content`。

System prompt 动态生成：`"Translate from {sourceLang} to {targetLang}. Output ONLY the translation, no explanations. Keep proper nouns, numbers, and technical terms as-is."`

支持多 LLM 配置（`TranslatorLlmConfig`），用户可在设置中新建/切换/删除不同的 LLM 配置。

## UI 架构

### SubtitleWindow（字幕悬浮窗）

- 连续字幕（追加式，最多5条），双字体大小（原文/译文独立字号）
- 流式 interim：斜体半透明样式，final 到达后清除
- 拖拽移动：`AnimatedBorder.MouseLeftButtonDown` → `DragMove()`
- 缩放：右下角 Border 热区拖拽 + 缩放手柄图标（三条半透明白色斜线），0.6x 灵敏度
- 最小化模式：Close 按钮 → 缩小为蓝色圆形悬浮块（40x40），双击恢复，右键彻底隐藏
- 控制面板：鼠标悬停时显示 Settings/Close/Clear/Exit 按钮（2秒后自动隐藏）
- **点击复制**：点击字幕条目复制原文+译文到剪贴板，蓝色闪烁反馈（400ms）
- 暂停按钮：左上角常驻，切换暂停/继续
- 状态角标：顶部居中显示 STT 提供商 · LLM 模型名
- 背景颜色：可配置颜色（5种预设）和透明度
- 按钮：Settings（打开设置）、Close（最小化）、Clear（清空字幕）、Exit（退出软件）

### SettingsWindow（设置页面）

TabControl 四个标签页：
1. **STT**：Cloud API / Local Whisper / Deepgram / Vosk 四种模式切换
2. **Translator**：多 LLM 配置管理
3. **Language**：源语言 / 目标语言（ComboBox 下拉选择，非自由输入）
4. **Style**：字幕样式（字号、透明度、背景颜色、预览）

- **Test Connection**：真实调用 API 测试连通性（不是只检查字段）
  - Cloud: GET `/v1/models`
  - Local: `EnsureInitializedAsync()`
  - Deepgram: WebSocket `StartAsync` + `StopAsync`
  - Vosk: 检查模型是否已下载
  - Translator: `TranslateAsync("Hello")` 实际调用
  - 15秒超时，测试中按钮禁用显示 "Testing..."

### TrayIcon（系统托盘）

- 右键菜单：显示/隐藏字幕、暂停、设置、退出
- `ShowNotification` 已做跨线程调度（`Dispatcher.BeginInvoke`），有 `_disposed` 防护

## 流式 STT 启动预热

Pipeline 开始流式捕获后有 3 秒预热期（`WarmupPeriod`），忽略所有 STT 结果。原因：Vosk 启动时常从底噪中幻觉出 "the" 等常见单词。

## 并发安全

- `RestartTranslation`：`_isRestarting` 防重入，避免快速操作导致多个 async void 并发争抢 pipeline
- `ExitApp`：`_isExiting` 守卫，先 null 化引用再 stop/dispose，防止与 RestartTranslation 交叉
- `ShowSettings`/`ToggleSubtitle`/`TogglePause`：检查 `_isExiting`/`_isRestarting`，避免退出/重启过程中操作已释放对象
- `TranslationPipeline.StopAsync`：`_stopped` 防双重调用
- `TranslationPipeline.Dispose`：`_disposed` 防双重释放，所有 dispose 包裹 try-catch
- `OnStreamingResult`：fire-and-forget Task 内检查 `_stopped`，避免 pipeline 停止后仍触发事件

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

## 待实现功能

### 语境切换 (Context/Theme)

**需求**：为翻译增加"语境"切换功能，不同语境对应不同的 LLM 翻译提示词。

**具体要求**：
- 字幕悬浮窗增加 Theme/语境 选择控件（如下拉菜单或按钮）
- 预置语境：General（通用）、Dialogue（对话）、Technical（技术）、Academic（学术）等
- 每个语境对应一段 LLM system prompt 片段，插入到翻译提示词中
- 默认使用 General 语境
- 用户可自定义语境（名称 + 提示词片段），保存到配置
- 语境切换实时生效，不需要重启 pipeline

**实现思路**：
- `AppConfig` 新增 `TranslationContexts` 列表和 `ActiveContext` 字段
- `LlmTranslatorService.TranslateAsync` 的 system prompt 中插入语境变量
- `SubtitleWindow` 增加语境选择 UI
- `SettingsWindow` 增加语境管理（新增/编辑/删除自定义语境）

**⚠️ 重要：实现前必须先列计划并向用户提问确认细节。**

## 注意事项

- UseWPF 和 UseWindowsForms 同时启用，需注意 `Color`/`Brushes` 类型歧义（用 `System.Windows.Media.Color` 或 `Media = System.Windows.Media` 别名）
- `Input = System.Windows.Input` 别名用于解决 WPF/WinForms 的 MouseEventArgs 歧义
- `Controls = System.Windows.Controls` 别名用于解决 Button/TextBlock 等类型歧义
- Whisper.net 和 Whisper.net.Runtime 版本必须一致（当前 1.9.0）
- Pipeline 事件从后台线程触发，UI 更新必须用 `Dispatcher.BeginInvoke`
