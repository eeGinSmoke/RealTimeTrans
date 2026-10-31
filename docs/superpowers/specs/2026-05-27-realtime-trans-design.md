# RealTimeTrans - Windows 实时音频翻译软件

## 概述

一款轻量级 Windows 桌面应用，实时捕获系统音频，通过语音识别 + 翻译引擎生成双语字幕，以悬浮窗口形式显示在屏幕上。

**核心目标**：兼容大部分 Windows 电脑音频，支持本地和云端两种翻译引擎可切换。

## 需求

- **平台**：Windows 10/11
- **音频来源**：系统全部音频（WASAPI Loopback，无需虚拟声卡）
- **第一版语言**：英译中
- **展示形式**：半透明悬浮字幕窗口，始终置顶
- **翻译引擎**：混合模式（本地 Whisper + 云端 API 可切换）
- **技术栈**：C# / WPF / .NET 8
- **配置要求**：不预设任何默认 base URL 和模型，用户必须手动配置后才能使用

## 架构

```
┌─────────────────────────────────────────────────┐
│                    WPF UI Layer                  │
│  ┌──────────────┐  ┌──────────────────────────┐ │
│  │ SettingsWindow│  │ SubtitleOverlay (悬浮窗) │ │
│  └──────┬───────┘  └──────────▲───────────────┘ │
│         │                     │                  │
│  ┌──────▼─────────────────────┴───────────────┐ │
│  │           TranslationPipeline              │ │
│  │  AudioCapture → STT → Translator → Display │ │
│  └──────┬────────┬────────┬───────────────────┘ │
│         │        │        │                     │
│  ┌──────▼──┐ ┌───▼───┐ ┌─▼──────────────────┐ │
│  │  Audio   │ │  STT  │ │    Translator      │ │
│  │ Capture  │ │Service│ │     Service        │ │
│  │(WASAPI)  │ │       │ │                    │ │
│  └─────────┘ └───────┘ └────────────────────┘ │
│                    │              │              │
│         ┌─────────▼──┐    ┌──────▼──────┐      │
│         │ LocalWhisper│    │ LLM API    │      │
│         │ Whisper.net │    │(DeepSeek等) │      │
│         └────────────┘    └─────────────┘      │
└─────────────────────────────────────────────────┘
```

## 模块设计

### 1. 音频捕获（AudioCapture）

- 使用 NAudio 的 `WasapiLoopbackCapture` 捕获系统默认音频输出
- 重采样为 16kHz 16bit 单声道（Whisper 要求格式）
- 音频写入环形缓冲区

**切片策略**：
- 每 5 秒切一片送入 STT
- 检测静音段（音量低于阈值超过 1 秒）可提前切片
- 切片之间 1 秒重叠，避免句子截断

**异常处理**：
- 监听默认设备切换事件，自动重新绑定
- 静音时不送入 STT，节省资源

### 2. 语音识别（STT）服务

**接口**：

```csharp
public interface ISttService
{
    Task<string> TranscribeAsync(AudioChunk chunk, CancellationToken ct);
}
```

**实现对比**：

| | LocalWhisper | CloudWhisper |
|--|-------------|-------------|
| 库 | Whisper.net (whisper.cpp) | HttpClient → OpenAI API |
| 模型 | small (461MB) / base (148MB) | 按 API 调用 |
| 初始化 | 首次启动下载模型，缓存到本地 | 用户配置 API Key |
| 延迟 | ~2-4秒/5秒音频（CPU） | ~1-2秒（含网络） |
| 费用 | 免费 | $0.006/分钟 |
| 离线 | 支持 | 不支持 |

**模型管理**：
- 本地模型存储在 `%AppData%/RealTimeTrans/Models/`
- 首次使用本地模式时自动下载模型
- 支持切换 tiny/base/small 模型

### 3. 翻译服务

**接口**：

```csharp
public interface ITranslatorService
{
    Task<string> TranslateAsync(string text, string sourceLang, string targetLang, CancellationToken ct);
}
```

**统一 LLM API 调用**：所有大模型 API 兼容 OpenAI Chat Completions 格式，一套 HTTP 客户端切换 base URL 和 API Key。

**配置方式**：
- 不预设任何默认 base URL
- 用户必须手动填写：Base URL、API Key、Model 名称
- 提供测试连接按钮验证配置
- 首次启动强制进入设置页面

**翻译 Prompt**：
```
你是专业翻译。将以下英文翻译成中文，只输出翻译结果，不要解释。
```

- 支持流式返回（SSE），字幕可逐字显示
- 短文本（<100字）直接翻译，长文本分句翻译

**费用控制**：
- DeepSeek：约 ¥0.001/次调用，连续 1 小时约 ¥0.7
- 可设置翻译频率限制

### 4. 处理管线（TranslationPipeline）

```
系统音频 → 环形缓冲区 → 音频切片队列 → STT → 翻译 → UI 更新
```

- 使用 `Channel<T>` 做生产者-消费者队列
- STT 和翻译串行执行，不同切片可并行处理
- 翻译结果缓存：相同文本不重复翻译

### 5. 悬浮字幕窗口（SubtitleWindow）

**视觉效果**：
- 透明背景，圆角半透明卡片
- 始终置顶（TopMost），不抢焦点
- 默认屏幕底部居中，可拖拽
- 自适应文字长度，最大宽度屏幕 80%
- 英文 14px + 中文 16px，白色文字 + 深色半透明背景
- 淡入淡出动画

**交互**：
- 鼠标悬停显示操作按钮（暂停/继续、关闭、设置）
- 右键菜单：设置、退出、关于

### 6. 设置窗口（SettingsWindow）

- STT Provider 选择（本地 Whisper / 云端 Whisper）
- 云端 STT 配置：Base URL、API Key、Model
- 本地 Whisper 模型选择（tiny/base/small）
- 翻译 Provider 配置：Base URL、API Key、Model
- 语言方向设置
- 字幕样式设置（字体大小、透明度、位置）

## 项目结构

```
RealTimeTrans/
├── RealTimeTrans.sln
├── src/
│   ├── App.xaml / App.xaml.cs
│   ├── Audio/
│   │   ├── AudioCapture.cs
│   │   └── AudioBuffer.cs
│   ├── STT/
│   │   ├── ISttService.cs
│   │   ├── LocalWhisperService.cs
│   │   └── CloudWhisperService.cs
│   ├── Translation/
│   │   ├── ITranslatorService.cs
│   │   └── LlmTranslatorService.cs
│   ├── Pipeline/
│   │   └── TranslationPipeline.cs
│   ├── UI/
│   │   ├── SubtitleWindow.xaml
│   │   ├── SettingsWindow.xaml
│   │   └── TrayIcon.cs
│   └── Models/
│       ├── AppConfig.cs
│       └── TranslationResult.cs
├── appsettings.json
└── Models/
```

## 依赖

| 包 | 用途 |
|---|------|
| NAudio | WASAPI 音频捕获 |
| Whisper.net | 本地 Whisper 推理 |
| System.Net.Http | 云端 API 调用 |
| Hardcodet.NotifyIcon.Wpf | 系统托盘图标 |

## 部署

- .NET 8 自包含单文件 exe
- 无需用户安装运行时
- 预计打包体积：~30MB（不含 Whisper 模型）
- 本地 Whisper 模型首次启动时按需下载
