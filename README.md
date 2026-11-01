<p align="center">
  <img src="RealTimeTrans/assets/icon-wink.svg" width="112" alt="RealTimeTrans 眨眼图标" />
</p>

<h1 align="center">RealTimeTrans · 给电脑配个随身字幕组 ✨</h1>

<p align="center">你负责听个热闹，它负责努力听懂。顺手，还能让桌面冒出一点 Minecraft 风的小动静。</p>

RealTimeTrans 是一个 Windows 桌面实时音频翻译工具：捕获电脑正在播放的声音，经过语音识别和 LLM 翻译，把原文与译文放进可拖动的悬浮字幕窗。看视频、听直播、啃外语课程，都可以叫它来搭把手。

它还藏了一个小彩蛋：**仿 Minecraft 的音效提示栏**。鼠标一点、键盘一敲、系统有点动静，屏幕上就蹦出一条俏皮提示。翻译和提示可以各玩各的，也能一起上班。

## 都带了些什么？ 🎒

- **双语字幕，边译边长。** 原文定稿后先出现，译文流式补上；点一下字幕，就能复制原文和译文。
- **桌面歌词式悬浮窗。** 随手拖位置、拉边框改大小；原文和译文的字号、颜色、背景透明度都能调，鼠标移开后工具栏收起来。
- **四种语音识别方式。** 本地 Whisper、本地流式 Vosk、兼容 Whisper 的云端 API，以及 Deepgram 流式识别，按自己的设备和服务选择。
- **翻译模型可切换。** 支持配置多个兼容 OpenAI Chat Completions 的 LLM 接口，也可以补充游戏、课程等翻译语境。
- **语言自由搭配。** 提供中、英、日、韩、法、德、俄、阿拉伯语等选项；实际识别范围取决于所选引擎和模型。
- **小提示，也有小表情。** 音效提示支持桌面 / 游戏场景、自定义按键文字、冷却和淡出，像 `左键 click-_^` 这样给日常操作加点戏。
- **托盘和快捷键随叫随到。** 显示、隐藏、暂停、改设置，不必满桌面找窗口。

## 先把它跑起来 🚀

需要 **64 位 Windows** 和 **.NET 8 SDK**。WPF 桌面程序只在 Windows 上运行。

在 PowerShell 中执行：

```powershell
git clone https://github.com/eeGinSmoke/RealTimeTrans.git
cd RealTimeTrans
dotnet restore .\RealTimeTrans\RealTimeTrans.sln
dotnet run --project .\RealTimeTrans\src\RealTimeTrans.csproj -c Release
```

首次使用会打开设置。挑好工作模式，完成下面几步，就可以让字幕组开工了：

1. **选识别引擎（STT）。** 云端方式填写服务地址、API Key 和模型；本地方式先在设置里下载对应语言的模型。
2. **配翻译服务（Translator）。** 新建一个 LLM 配置，填写兼容接口的 Base URL、API Key 和模型名。
3. **选语言（Language）。** 指定源语言和目标语言，再按需调整字幕样式、翻译语境。
4. **测试连接并保存。** 播放一段带人声的音频，看字幕慢慢冒出来。测试翻译连接会实际调用服务，可能产生用量费用。

只想看键鼠和系统事件的小提示？工作模式选 **音效提示** 就好，这个模式不需要识别模型或翻译 API。

### 识别引擎怎么选？

| 方式 | 音频处理位置 | 使用前准备 | 工作方式 |
| --- | --- | --- | --- |
| Local Whisper | 本机 | 下载 Whisper 模型 | 分段识别，速度取决于硬件和模型大小 |
| Vosk | 本机 | 下载对应语言模型 | 流式识别；当前集成支持中文、英文 |
| Cloud API | 你配置的服务端 | 兼容 Whisper 的地址、Key、模型 | 分段上传音频识别 |
| Deepgram | Deepgram 服务端 | Deepgram API Key | 流式识别，支持断线重连 |

语音识别与翻译是两步：**选本地识别后，译文仍由你配置的 LLM 接口生成**。服务地址、模型可用性和费用以所选服务为准。

Base URL 填服务根地址，或以 `/v1` 结尾的地址即可，程序会处理这个后缀。云端识别使用 `/v1/audio/transcriptions`，翻译使用 `/v1/chat/completions`，无需填写完整接口路径。

## 几个顺手的小招 🪄

| 默认快捷键 | 做什么 |
| --- | --- |
| `Ctrl + Alt + T` | 显示 / 隐藏悬浮窗 |
| `Ctrl + Alt + P` | 暂停 / 恢复 |
| `Ctrl + Alt + O` | 打开设置 |

快捷键可以在设置里修改。程序隐藏后，也能通过托盘图标或再次启动程序把它叫回来。

- **中英夹着说：** 源语言可选“中英混合”；Deepgram 使用混合识别配置，Whisper 按片段自动判断语言，Vosk 不支持混说。
- **已经是目标语言：** 默认尝试直接显示，少跑一次翻译；这是基于文字的判断，偶尔也会看走眼。
- **电脑静音也想出字：** 可以试试“电脑静音时也识别”开关。它依赖 Windows 进程环回能力，不支持时会退回普通设备环回。
- **给桌面加点戏：** 在托盘切换音效提示场景，在设置里编辑规则和提示文字。

## 打包成一个 exe 📦

在仓库根目录执行：

```powershell
dotnet publish .\RealTimeTrans\src\RealTimeTrans.csproj `
  -c Release -r win-x64 --self-contained true `
  -p:PublishSingleFile=true `
  -p:IncludeNativeLibrariesForSelfExtract=true `
  -p:EnableCompressionInSingleFile=true `
  -p:DebugType=none `
  -o .\RealTimeTrans\publish
```

生成的 `RealTimeTrans.exe` 自带 .NET 运行时，使用者无需另装 .NET。识别模型和用户配置单独保存，首次使用仍需完成设置；本地识别模型需要另外下载。

仓库中的 `run.bat` 和 `publish.bat` 使用仓库根目录下的 `.dotnet\dotnet.exe`。如果你安装的是系统 SDK，直接使用上面的 `dotnet` 命令就行。

## 数据放哪儿？ 🔑

以下目录都相对于程序所在目录：

| 路径 | 内容 |
| --- | --- |
| `Config/config.json` | 服务地址、API Key、字幕样式、快捷键等个人设置 |
| `Models/` | 本地 Whisper / Vosk 识别模型 |
| `Logs/trans.log` | 运行状态和错误日志，排查问题时使用 |

配置文件以 **JSON 明文** 保存 API Key，请妥善保管。仓库已忽略个人配置、模型和日志，分享文件或反馈问题前也请检查附件。

选择云端识别会把音频发送到所选服务；调用翻译接口会发送识别文本和配置的翻译语境。音效提示模式只根据键鼠与系统事件生成视觉提示，不分析音频；普通按键显示类别，自定义按键按用户设置显示提示文字。

## 字幕今天摸鱼了？ 🔧

- **完全不出字：** 先确认音频正在默认输出设备播放，看看字幕窗的音量条和状态提示，再检查 STT 和翻译服务的连接测试。
- **系统静音后不识别：** 普通设备环回可能受音量或静音影响，尝试上面的静音识别开关；效果取决于系统和音频设备。
- **出字有点慢：** 本地 Whisper 按片段处理，较大的模型也更吃硬件；流式识别可以更早显示中间结果，最终速度仍取决于识别和翻译服务。
- **窗口不见了：** 按 `Ctrl + Alt + T`，或在系统托盘中恢复显示。
- **有些系统提示没捕捉到：** 部分事件检测依赖 Windows 的窗口和通知行为，属于尽力而为。

仍有问题时，可以查看 `Logs/trans.log`，提交 Issue 时附上复现步骤和脱敏后的错误信息。

## 想来翻翻引擎盖？ 🛠️

技术栈是 **C# / .NET 8 / WPF**，音频捕获使用 NAudio，识别接入 Whisper.net、Vosk 和云端接口。

```text
RealTimeTrans/
├── src/
│   ├── Audio/          # 系统音频捕获
│   ├── STT/            # 四种语音识别后端
│   ├── Translation/    # LLM 流式翻译
│   ├── Pipeline/       # 音频 → 原文 → 译文
│   ├── SoundCaptions/  # 事件监视与音效提示
│   ├── UI/             # 字幕窗、设置、托盘
│   └── Services/       # 配置、日志、快捷键等
├── tests/              # 不依赖 Windows 的逻辑测试
└── assets/             # 图标及生成脚本
```

运行测试：

```powershell
dotnet test .\RealTimeTrans\tests\RealTimeTrans.Tests\RealTimeTrans.Tests.csproj -c Release
```

测试覆盖管线、字幕和提示规则等逻辑；真实音频设备、桌面交互和外部服务仍需在 Windows 上实测。

欢迎带着想法、Bug 和一点点脑洞来提 Issue。愿下一句外语，不再只听懂一个 hello。👋
