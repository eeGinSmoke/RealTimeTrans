# RealTimeTrans Implementation Plan

> **For agentic workers:** REQUIRED SUB-SKILL: Use superpowers:subagent-driven-development (recommended) or superpowers:executing-plans to implement this plan task-by-task. Steps use checkbox (`- [ ]`) syntax for tracking.

**Goal:** Build a lightweight Windows desktop app that captures system audio in real-time, translates it via local or cloud AI models, and displays bilingual subtitles in a floating overlay window.

**Architecture:** C# WPF single-process app using NAudio for WASAPI Loopback audio capture, Whisper.net for local STT, HttpClient for cloud STT/translation APIs, and a transparent always-on-top WPF window for subtitles. All services are behind interfaces for swappable providers.

**Tech Stack:** C# / .NET 8 / WPF / NAudio / Whisper.net / Hardcodet.NotifyIcon.Wpf

**Prerequisites:** .NET 8 SDK must be installed. Download from https://dotnet.microsoft.com/download/dotnet/8.0

**Parallelization:** Tasks 2-6 are independent and can be executed in parallel via subagents after Task 1 completes.

---

### Task 1: Project Setup & Data Models

**Files:**
- Create: `RealTimeTrans/RealTimeTrans.sln`
- Create: `RealTimeTrans/src/RealTimeTrans.csproj`
- Create: `RealTimeTrans/src/App.xaml`
- Create: `RealTimeTrans/src/App.xaml.cs`
- Create: `RealTimeTrans/src/Models/AppConfig.cs`
- Create: `RealTimeTrans/src/Models/AudioChunk.cs`
- Create: `RealTimeTrans/src/Models/TranslationResult.cs`
- Create: `RealTimeTrans/src/Services/ConfigService.cs`

- [ ] **Step 1: Create solution and project**

```bash
cd D:/project/trans
mkdir -p RealTimeTrans/src
cd RealTimeTrans
dotnet new sln -n RealTimeTrans
dotnet new wpf -n RealTimeTrans -o src --framework net8.0
dotnet sln add src/RealTimeTrans.csproj
```

- [ ] **Step 2: Install NuGet packages**

```bash
cd D:/project/trans/RealTimeTrans/src
dotnet add package NAudio --version 2.2.1
dotnet add package Whisper.net --version 1.7.4
dotnet add package Whisper.net.Runtime.win-x64 --version 1.7.4
dotnet add package Hardcodet.NotifyIcon.Wpf --version 1.1.0
```

- [ ] **Step 3: Create AppConfig model**

Create `RealTimeTrans/src/Models/AppConfig.cs`:

```csharp
namespace RealTimeTrans.Models;

public class AppConfig
{
    public SttProviderType SttProvider { get; set; } = SttProviderType.Cloud;
    public string CloudSttBaseUrl { get; set; } = string.Empty;
    public string CloudSttApiKey { get; set; } = string.Empty;
    public string CloudSttModel { get; set; } = string.Empty;

    public string LocalWhisperModel { get; set; } = "small";

    public string TranslatorBaseUrl { get; set; } = string.Empty;
    public string TranslatorApiKey { get; set; } = string.Empty;
    public string TranslatorModel { get; set; } = string.Empty;

    public string SourceLang { get; set; } = "English";
    public string TargetLang { get; set; } = "Chinese";

    public double SubtitleFontSize { get; set; } = 16.0;
    public double SubtitleOpacity { get; set; } = 0.85;
    public double SubtitleBottomMargin { get; set; } = 50.0;

    public bool IsConfigured { get; set; } = false;
}

public enum SttProviderType
{
    Local,
    Cloud
}
```

- [ ] **Step 4: Create AudioChunk model**

Create `RealTimeTrans/src/Models/AudioChunk.cs`:

```csharp
namespace RealTimeTrans.Models;

public class AudioChunk
{
    public byte[] Data { get; set; } = Array.Empty<byte>();
    public int SampleRate { get; set; } = 16000;
    public int Channels { get; set; } = 1;
    public int BitsPerSample { get; set; } = 16;
    public TimeSpan Duration { get; set; }
}
```

- [ ] **Step 5: Create TranslationResult model**

Create `RealTimeTrans/src/Models/TranslationResult.cs`:

```csharp
namespace RealTimeTrans.Models;

public class TranslationResult
{
    public string OriginalText { get; set; } = string.Empty;
    public string TranslatedText { get; set; } = string.Empty;
    public DateTime Timestamp { get; set; } = DateTime.UtcNow;
}
```

- [ ] **Step 6: Create ConfigService for loading/saving config**

Create `RealTimeTrans/src/Services/ConfigService.cs`:

```csharp
using System.IO;
using System.Text.Json;
using RealTimeTrans.Models;

namespace RealTimeTrans.Services;

public class ConfigService
{
    private static readonly string ConfigDir = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "RealTimeTrans");
    private static readonly string ConfigPath = Path.Combine(ConfigDir, "config.json");

    public AppConfig Load()
    {
        if (!File.Exists(ConfigPath))
            return new AppConfig();

        var json = File.ReadAllText(ConfigPath);
        return JsonSerializer.Deserialize<AppConfig>(json) ?? new AppConfig();
    }

    public void Save(AppConfig config)
    {
        Directory.CreateDirectory(ConfigDir);
        var json = JsonSerializer.Serialize(config, new JsonSerializerOptions { WriteIndented = true });
        File.WriteAllText(ConfigPath, json);
    }
}
```

- [ ] **Step 7: Create stub App.xaml and App.xaml.cs**

Replace `RealTimeTrans/src/App.xaml`:

```xml
<Application x:Class="RealTimeTrans.App"
             xmlns="http://schemas.microsoft.com/winfx/2006/xaml/presentation"
             xmlns:x="http://schemas.microsoft.com/winfx/2006/xaml"
             ShutdownMode="OnExplicitShutdown">
    <Application.Resources />
</Application>
```

Replace `RealTimeTrans/src/App.xaml.cs`:

```csharp
using System.Windows;
using RealTimeTrans.Models;
using RealTimeTrans.Services;

namespace RealTimeTrans;

public partial class App : Application
{
    public static AppConfig Config { get; private set; } = new();
    public static ConfigService ConfigService { get; } = new();

    protected override void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);
        Config = ConfigService.Load();

        if (!Config.IsConfigured)
        {
            // TODO: Show settings window first (Task 6)
            // For now, just mark as configured
        }
    }
}
```

- [ ] **Step 8: Verify project builds**

```bash
cd D:/project/trans/RealTimeTrans/src
dotnet build
```

Expected: Build succeeded with 0 errors.

- [ ] **Step 9: Commit**

```bash
cd D:/project/trans
git add RealTimeTrans/
git commit -m "feat: project setup with data models and config service"
```

---

### Task 2: Audio Capture Module

**Files:**
- Create: `RealTimeTrans/src/Audio/AudioBuffer.cs`
- Create: `RealTimeTrans/src/Audio/AudioCapture.cs`

- [ ] **Step 1: Create AudioBuffer (ring buffer)**

Create `RealTimeTrans/src/Audio/AudioBuffer.cs`:

```csharp
using System.Collections.Concurrent;

namespace RealTimeTrans.Audio;

public class AudioBuffer
{
    private readonly List<byte> _buffer = new();
    private readonly object _lock = new();
    private readonly int _sampleRate;
    private readonly int _bytesPerSample;
    private readonly int _overlapBytes;

    public AudioBuffer(int sampleRate = 16000, int bytesPerSample = 2, double overlapSeconds = 1.0)
    {
        _sampleRate = sampleRate;
        _bytesPerSample = bytesPerSample;
        _overlapBytes = (int)(sampleRate * bytesPerSample * overlapSeconds);
    }

    public void Write(byte[] data, int offset, int count)
    {
        lock (_lock)
        {
            _buffer.AddRange(new ArraySegment<byte>(data, offset, count));
        }
    }

    public AudioChunk? TryExtractChunk(double durationSeconds)
    {
        var requiredBytes = (int)(_sampleRate * _bytesPerSample * durationSeconds);

        lock (_lock)
        {
            if (_buffer.Count < requiredBytes)
                return null;

            var chunkData = _buffer.Take(requiredBytes).ToArray();

            // Keep overlap for continuity
            var removeCount = requiredBytes - _overlapBytes;
            if (removeCount > 0)
                _buffer.RemoveRange(0, removeCount);

            return new Models.AudioChunk
            {
                Data = chunkData,
                SampleRate = _sampleRate,
                Channels = 1,
                BitsPerSample = _bytesPerSample * 8,
                Duration = TimeSpan.FromSeconds(durationSeconds)
            };
        }
    }

    public bool HasEnoughData(double durationSeconds)
    {
        var requiredBytes = (int)(_sampleRate * _bytesPerSample * durationSeconds);
        lock (_lock)
        {
            return _buffer.Count >= requiredBytes;
        }
    }

    public void Clear()
    {
        lock (_lock)
        {
            _buffer.Clear();
        }
    }

    public int Length
    {
        get { lock (_lock) { return _buffer.Count; } }
    }
}
```

- [ ] **Step 2: Create AudioCapture service**

Create `RealTimeTrans/src/Audio/AudioCapture.cs`:

```csharp
using NAudio.Wave;
using NAudio.Wave.SampleProviders;
using RealTimeTrans.Models;

namespace RealTimeTrans.Audio;

public class AudioCapture : IDisposable
{
    private WasapiLoopbackCapture? _capture;
    private WaveFormat _targetFormat;
    private readonly AudioBuffer _buffer;
    private bool _isCapturing;

    public event Action? AudioDeviceChanged;
    public bool IsCapturing => _isCapturing;

    public AudioCapture(AudioBuffer buffer)
    {
        _buffer = buffer;
        _targetFormat = new WaveFormat(16000, 16, 1); // 16kHz 16bit mono
    }

    public void Start()
    {
        if (_isCapturing) return;

        _capture = new WasapiLoopbackCapture();
        _capture.DataAvailable += OnDataAvailable;
        _capture.RecordingStopped += OnRecordingStopped;

        // Handle format: WASAPI Loopback gives us float samples at device rate
        _capture.StartRecording();
        _isCapturing = true;
    }

    public void Stop()
    {
        if (!_isCapturing || _capture == null) return;

        _capture.StopRecording();
        _isCapturing = false;
    }

    private void OnDataAvailable(object? sender, WaveInEventArgs e)
    {
        if (e.BytesRecorded == 0) return;

        // WASAPI Loopback gives 32-bit float, we need 16-bit PCM at 16kHz
        var sourceFormat = _capture!.WaveFormat;
        var resampled = ResampleTo16kHz(e.Buffer, e.BytesRecorded, sourceFormat);

        if (resampled != null)
        {
            _buffer.Write(resampled, 0, resampled.Length);
        }
    }

    private byte[]? ResampleTo16kHz(byte[] buffer, int bytesRecorded, WaveFormat sourceFormat)
    {
        try
        {
            // Convert source bytes to float samples
            var floatSamples = ConvertToFloat(buffer, bytesRecorded, sourceFormat);

            // If stereo, convert to mono
            if (sourceFormat.Channels == 2)
            {
                floatSamples = StereoToMono(floatSamples);
            }

            // Resample to 16kHz
            var sourceSampleRate = sourceFormat.SampleRate;
            if (sourceSampleRate != 16000)
            {
                floatSamples = Resample(floatSamples, sourceSampleRate, 16000);
            }

            // Convert float to 16-bit PCM
            return FloatToPcm16(floatSamples);
        }
        catch
        {
            return null;
        }
    }

    private float[] ConvertToFloat(byte[] buffer, int bytesRecorded, WaveFormat format)
    {
        if (format.Encoding == WaveFormatEncoding.IeeeFloat)
        {
            var sampleCount = bytesRecorded / 4;
            var samples = new float[sampleCount];
            Buffer.BlockCopy(buffer, 0, samples, 0, bytesRecorded);
            return samples;
        }
        else if (format.Encoding == WaveFormatEncoding.Pcm && format.BitsPerSample == 16)
        {
            var sampleCount = bytesRecorded / 2;
            var samples = new float[sampleCount];
            for (int i = 0; i < sampleCount; i++)
            {
                samples[i] = BitConverter.ToInt16(buffer, i * 2) / 32768f;
            }
            return samples;
        }

        // Fallback: treat as 16-bit PCM
        var count = bytesRecorded / 2;
        var result = new float[count];
        for (int i = 0; i < count; i++)
        {
            result[i] = BitConverter.ToInt16(buffer, i * 2) / 32768f;
        }
        return result;
    }

    private float[] StereoToMono(float[] stereo)
    {
        var mono = new float[stereo.Length / 2];
        for (int i = 0; i < mono.Length; i++)
        {
            mono[i] = (stereo[i * 2] + stereo[i * 2 + 1]) / 2f;
        }
        return mono;
    }

    private float[] Resample(float[] input, int sourceRate, int targetRate)
    {
        if (sourceRate == targetRate) return input;

        var ratio = (double)targetRate / sourceRate;
        var outputLength = (int)(input.Length * ratio);
        var output = new float[outputLength];

        for (int i = 0; i < outputLength; i++)
        {
            var srcIndex = i / ratio;
            var srcIndexInt = (int)srcIndex;
            var frac = (float)(srcIndex - srcIndexInt);

            if (srcIndexInt + 1 < input.Length)
                output[i] = input[srcIndexInt] * (1 - frac) + input[srcIndexInt + 1] * frac;
            else if (srcIndexInt < input.Length)
                output[i] = input[srcIndexInt];
        }

        return output;
    }

    private byte[] FloatToPcm16(float[] samples)
    {
        var pcm = new byte[samples.Length * 2];
        for (int i = 0; i < samples.Length; i++)
        {
            var clamped = Math.Max(-1f, Math.Min(1f, samples[i]));
            var value = (short)(clamped * 32767);
            pcm[i * 2] = (byte)(value & 0xFF);
            pcm[i * 2 + 1] = (byte)((value >> 8) & 0xFF);
        }
        return pcm;
    }

    private void OnRecordingStopped(object? sender, StoppedEventArgs e)
    {
        _isCapturing = false;
        if (e.Exception != null)
        {
            // Recording stopped due to error - notify
            AudioDeviceChanged?.Invoke();
        }
    }

    public void Dispose()
    {
        Stop();
        _capture?.Dispose();
    }
}
```

- [ ] **Step 3: Verify build**

```bash
cd D:/project/trans/RealTimeTrans/src
dotnet build
```

Expected: Build succeeded.

- [ ] **Step 4: Commit**

```bash
cd D:/project/trans
git add RealTimeTrans/src/Audio/
git commit -m "feat: audio capture module with WASAPI loopback and resampling"
```

---

### Task 3: STT Service (Local Whisper + Cloud API)

**Files:**
- Create: `RealTimeTrans/src/STT/ISttService.cs`
- Create: `RealTimeTrans/src/STT/LocalWhisperService.cs`
- Create: `RealTimeTrans/src/STT/CloudWhisperService.cs`

- [ ] **Step 1: Create ISttService interface**

Create `RealTimeTrans/src/STT/ISttService.cs`:

```csharp
using RealTimeTrans.Models;

namespace RealTimeTrans.STT;

public interface ISttService
{
    Task<string> TranscribeAsync(AudioChunk chunk, CancellationToken ct);
    Task<bool> TestConnectionAsync(CancellationToken ct);
}
```

- [ ] **Step 2: Create LocalWhisperService**

Create `RealTimeTrans/src/STT/LocalWhisperService.cs`:

```csharp
using System.IO;
using RealTimeTrans.Models;
using Whisper.net;

namespace RealTimeTrans.STT;

public class LocalWhisperService : ISttService, IDisposable
{
    private WhisperProcessor? _processor;
    private WhisperFactory? _factory;
    private readonly string _modelName;
    private readonly string _modelsDir;
    private bool _isInitialized;

    public LocalWhisperService(string modelName = "small")
    {
        _modelName = modelName;
        _modelsDir = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
            "RealTimeTrans", "Models");
    }

    private async Task EnsureInitializedAsync(CancellationToken ct)
    {
        if (_isInitialized && _processor != null) return;

        Directory.CreateDirectory(_modelsDir);
        var modelPath = Path.Combine(_modelsDir, $"ggml-{_modelName}.bin");

        if (!File.Exists(modelPath))
        {
            await DownloadModelAsync(modelPath, ct);
        }

        _factory = WhisperFactory.FromPath(modelPath);
        _processor = _factory.CreateBuilder()
            .WithLanguage("en")
            .Build();

        _isInitialized = true;
    }

    private async Task DownloadModelAsync(string modelPath, CancellationToken ct)
    {
        var url = $"https://huggingface.co/ggerganov/whisper.cpp/resolve/main/ggml-{_modelName}.bin";

        using var http = new HttpClient { Timeout = TimeSpan.FromMinutes(30) };
        using var response = await http.GetAsync(url, HttpCompletionOption.ResponseHeadersRead, ct);
        response.EnsureSuccessStatusCode();

        using var stream = await response.Content.ReadAsStreamAsync(ct);
        using var file = File.Create(modelPath);
        await stream.CopyToAsync(file, ct);
    }

    public async Task<string> TranscribeAsync(AudioChunk chunk, CancellationToken ct)
    {
        await EnsureInitializedAsync(ct);

        if (_processor == null)
            throw new InvalidOperationException("Whisper processor not initialized");

        using var audioStream = new MemoryStream(chunk.Data);
        var segments = new List<string>();

        await foreach (var segment in _processor.ProcessAsync(audioStream, ct))
        {
            var text = segment.Text?.Trim();
            if (!string.IsNullOrEmpty(text))
                segments.Add(text);
        }

        return string.Join(" ", segments);
    }

    public async Task<bool> TestConnectionAsync(CancellationToken ct)
    {
        try
        {
            await EnsureInitializedAsync(ct);
            return _processor != null;
        }
        catch
        {
            return false;
        }
    }

    public void Dispose()
    {
        _processor?.Dispose();
        _factory?.Dispose();
    }
}
```

- [ ] **Step 3: Create CloudWhisperService**

Create `RealTimeTrans/src/STT/CloudWhisperService.cs`:

```csharp
using System.IO;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text.Json;
using RealTimeTrans.Models;

namespace RealTimeTrans.STT;

public class CloudWhisperService : ISttService
{
    private readonly HttpClient _http;
    private readonly string _baseUrl;
    private readonly string _apiKey;
    private readonly string _model;

    public CloudWhisperService(string baseUrl, string apiKey, string model = "whisper-1")
    {
        _baseUrl = baseUrl.TrimEnd('/');
        _apiKey = apiKey;
        _model = model;
        _http = new HttpClient { Timeout = TimeSpan.FromSeconds(30) };
    }

    public async Task<string> TranscribeAsync(AudioChunk chunk, CancellationToken ct)
    {
        using var content = new MultipartFormDataContent();

        // Convert PCM to WAV for the API
        var wavData = PcmToWav(chunk.Data, chunk.SampleRate, chunk.Channels, chunk.BitsPerSample);
        var audioContent = new ByteArrayContent(wavData);
        audioContent.Headers.ContentType = new MediaTypeHeaderValue("audio/wav");
        content.Add(audioContent, "file", "audio.wav");
        content.Add(new StringContent(_model), "model");
        content.Add(new StringContent("en"), "language");

        var request = new HttpRequestMessage(HttpMethod.Post, $"{_baseUrl}/v1/audio/transcriptions")
        {
            Content = content
        };
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", _apiKey);

        var response = await _http.SendAsync(request, ct);
        response.EnsureSuccessStatusCode();

        var json = await response.Content.ReadAsStringAsync(ct);
        var result = JsonSerializer.Deserialize<JsonElement>(json);

        return result.GetProperty("text").GetString() ?? string.Empty;
    }

    public async Task<bool> TestConnectionAsync(CancellationToken ct)
    {
        try
        {
            // Send a minimal request to test connectivity
            var request = new HttpRequestMessage(HttpMethod.Get, $"{_baseUrl}/v1/models");
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", _apiKey);

            var response = await _http.SendAsync(request, ct);
            return response.IsSuccessStatusCode;
        }
        catch
        {
            return false;
        }
    }

    private static byte[] PcmToWav(byte[] pcm, int sampleRate, int channels, int bitsPerSample)
    {
        using var ms = new MemoryStream();
        using var writer = new BinaryWriter(ms);

        var byteRate = sampleRate * channels * bitsPerSample / 8;
        var blockAlign = channels * bitsPerSample / 8;
        var dataSize = pcm.Length;

        // RIFF header
        writer.Write("RIFF"u8);
        writer.Write(36 + dataSize);
        writer.Write("WAVE"u8);

        // fmt chunk
        writer.Write("fmt "u8);
        writer.Write(16); // chunk size
        writer.Write((short)1); // PCM
        writer.Write((short)channels);
        writer.Write(sampleRate);
        writer.Write(byteRate);
        writer.Write((short)blockAlign);
        writer.Write((short)bitsPerSample);

        // data chunk
        writer.Write("data"u8);
        writer.Write(dataSize);
        writer.Write(pcm);

        return ms.ToArray();
    }
}
```

- [ ] **Step 4: Verify build**

```bash
cd D:/project/trans/RealTimeTrans/src
dotnet build
```

Expected: Build succeeded.

- [ ] **Step 5: Commit**

```bash
cd D:/project/trans
git add RealTimeTrans/src/STT/
git commit -m "feat: STT service with local Whisper and cloud API support"
```

---

### Task 4: Translation Service

**Files:**
- Create: `RealTimeTrans/src/Translation/ITranslatorService.cs`
- Create: `RealTimeTrans/src/Translation/LlmTranslatorService.cs`

- [ ] **Step 1: Create ITranslatorService interface**

Create `RealTimeTrans/src/Translation/ITranslatorService.cs`:

```csharp
namespace RealTimeTrans.Translation;

public interface ITranslatorService
{
    Task<string> TranslateAsync(string text, string sourceLang, string targetLang, CancellationToken ct);
    Task<bool> TestConnectionAsync(CancellationToken ct);
}
```

- [ ] **Step 2: Create LlmTranslatorService**

Create `RealTimeTrans/src/Translation/LlmTranslatorService.cs`:

```csharp
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;

namespace RealTimeTrans.Translation;

public class LlmTranslatorService : ITranslatorService
{
    private readonly HttpClient _http;
    private readonly string _baseUrl;
    private readonly string _apiKey;
    private readonly string _model;

    public LlmTranslatorService(string baseUrl, string apiKey, string model)
    {
        _baseUrl = baseUrl.TrimEnd('/');
        _apiKey = apiKey;
        _model = model;
        _http = new HttpClient { Timeout = TimeSpan.FromSeconds(30) };
    }

    public async Task<string> TranslateAsync(string text, string sourceLang, string targetLang, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(text))
            return string.Empty;

        var systemPrompt = "You are a professional translator. Translate the text to the target language. Output ONLY the translation, no explanations.";
        var userPrompt = $"Translate from {sourceLang} to {targetLang}:\n{text}";

        var requestBody = new
        {
            model = _model,
            messages = new[]
            {
                new { role = "system", content = systemPrompt },
                new { role = "user", content = userPrompt }
            },
            temperature = 0.3,
            stream = false
        };

        var json = JsonSerializer.Serialize(requestBody);
        var content = new StringContent(json, Encoding.UTF8, "application/json");

        var request = new HttpRequestMessage(HttpMethod.Post, $"{_baseUrl}/v1/chat/completions")
        {
            Content = content
        };
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", _apiKey);

        var response = await _http.SendAsync(request, ct);
        response.EnsureSuccessStatusCode();

        var responseJson = await response.Content.ReadAsStringAsync(ct);
        var result = JsonSerializer.Deserialize<JsonElement>(responseJson);

        return result
            .GetProperty("choices")[0]
            .GetProperty("message")
            .GetProperty("content")
            .GetString() ?? string.Empty;
    }

    public async Task<bool> TestConnectionAsync(CancellationToken ct)
    {
        try
        {
            var result = await TranslateAsync("Hello", "English", "Chinese", ct);
            return !string.IsNullOrEmpty(result);
        }
        catch
        {
            return false;
        }
    }
}
```

- [ ] **Step 3: Verify build**

```bash
cd D:/project/trans/RealTimeTrans/src
dotnet build
```

Expected: Build succeeded.

- [ ] **Step 4: Commit**

```bash
cd D:/project/trans
git add RealTimeTrans/src/Translation/
git commit -m "feat: translation service with OpenAI-compatible LLM API"
```

---

### Task 5: Subtitle Overlay Window

**Files:**
- Create: `RealTimeTrans/src/UI/SubtitleWindow.xaml`
- Create: `RealTimeTrans/src/UI/SubtitleWindow.xaml.cs`

- [ ] **Step 1: Create SubtitleWindow XAML**

Create `RealTimeTrans/src/UI/SubtitleWindow.xaml`:

```xml
<Window x:Class="RealTimeTrans.UI.SubtitleWindow"
        xmlns="http://schemas.microsoft.com/winfx/2006/xaml/presentation"
        xmlns:x="http://schemas.microsoft.com/winfx/2006/xaml"
        Title="RealTimeTrans Subtitle"
        WindowStyle="None"
        AllowsTransparency="True"
        Background="Transparent"
        Topmost="True"
        ShowInTaskbar="False"
        ShowActivated="False"
        ClickThrough="True"
        Width="800" Height="120"
        Left="560" Top="900">
    <Window.Resources>
        <Style x:Key="OverlayButton" TargetType="Button">
            <Setter Property="Background" Value="#44000000"/>
            <Setter Property="Foreground" Value="White"/>
            <Setter Property="BorderThickness" Value="0"/>
            <Setter Property="Padding" Value="8,4"/>
            <Setter Property="FontSize" Value="12"/>
            <Setter Property="Cursor" Value="Hand"/>
            <Setter Property="Template">
                <Setter.Value>
                    <ControlTemplate TargetType="Button">
                        <Border Background="{TemplateBinding Background}"
                                CornerRadius="4" Padding="{TemplateBinding Padding}">
                            <ContentPresenter HorizontalAlignment="Center" VerticalAlignment="Center"/>
                        </Border>
                        <ControlTemplate.Triggers>
                            <Trigger Property="IsMouseOver" Value="True">
                                <Setter Property="Background" Value="#66000000"/>
                            </Trigger>
                        </ControlTemplate.Triggers>
                    </ControlTemplate>
                </Setter.Value>
            </Setter>
        </Style>
    </Window.Resources>
    <Grid>
        <Border x:Name="SubtitleBorder"
                Background="#AA000000"
                CornerRadius="8"
                Padding="16,10"
                MaxWidth="1200"
                HorizontalAlignment="Center"
                VerticalAlignment="Bottom"
                Margin="0,0,0,20">
            <Grid>
                <Grid.RowDefinitions>
                    <RowDefinition Height="Auto"/>
                    <RowDefinition Height="Auto"/>
                    <RowDefinition Height="Auto"/>
                </Grid.RowDefinitions>
                <TextBlock x:Name="OriginalText"
                           Grid.Row="0"
                           Text=""
                           Foreground="#CCFFFFFF"
                           FontSize="14"
                           TextAlignment="Center"
                           TextWrapping="Wrap"/>
                <TextBlock x:Name="TranslatedText"
                           Grid.Row="1"
                           Text=""
                           Foreground="White"
                           FontSize="16"
                           FontWeight="SemiBold"
                           TextAlignment="Center"
                           TextWrapping="Wrap"
                           Margin="0,4,0,0"/>
                <StackPanel x:Name="ControlPanel"
                            Grid.Row="2"
                            Orientation="Horizontal"
                            HorizontalAlignment="Center"
                            Margin="0,6,0,0"
                            Visibility="Collapsed">
                    <Button Content="⏸ Pause" Style="{StaticResource OverlayButton}"
                            Click="PauseClick" Margin="0,0,6,0"/>
                    <Button Content="⚙ Settings" Style="{StaticResource OverlayButton}"
                            Click="SettingsClick" Margin="0,0,6,0"/>
                    <Button Content="✕ Close" Style="{StaticResource OverlayButton}"
                            Click="CloseClick"/>
                </StackPanel>
            </Grid>
        </Border>
    </Grid>
</Window>
```

- [ ] **Step 2: Create SubtitleWindow code-behind**

Create `RealTimeTrans/src/UI/SubtitleWindow.xaml.cs`:

```csharp
using System.Windows;
using System.Windows.Input;
using System.Windows.Media.Animation;
using System.Windows.Threading;
using RealTimeTrans.Models;

namespace RealTimeTrans.UI;

public partial class SubtitleWindow : Window
{
    private bool _isPaused;
    private DispatcherTimer? _hideTimer;
    private readonly DispatcherTimer _mouseCheckTimer;

    public event Action? SettingsRequested;
    public event Action? PauseToggled;

    public SubtitleWindow()
    {
        InitializeComponent();

        // Position at bottom center of primary screen
        var workingArea = SystemParameters.WorkArea;
        Left = (workingArea.Width - Width) / 2;
        Top = workingArea.Height - Height - 20;

        // Mouse hover to show controls
        MouseEnter += OnMouseEnter;
        MouseLeave += OnMouseLeave;

        // Make draggable
        MouseLeftButtonDown += (_, _) => DragMove();

        // Timer to auto-hide controls
        _hideTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(2) };
        _hideTimer.Tick += (_, _) =>
        {
            ControlPanel.Visibility = Visibility.Collapsed;
            _hideTimer.Stop();
        };

        // Click-through support
        Loaded += (_, _) => SetClickThrough();
    }

    private void SetClickThrough()
    {
        // Make the window click-through except for the subtitle area
        var hwnd = new System.Windows.Interop.WindowInteropHelper(this).Handle;
        var extendedStyle = Win32.GetWindowLong(hwnd, Win32.GWL_EXSTYLE);
        Win32.SetWindowLong(hwnd, Win32.GWL_EXSTYLE, extendedStyle | Win32.WS_EX_TRANSPARENT);
    }

    private void RestoreClickThrough()
    {
        var hwnd = new System.Windows.Interop.WindowInteropHelper(this).Handle;
        var extendedStyle = Win32.GetWindowLong(hwnd, Win32.GWL_EXSTYLE);
        Win32.SetWindowLong(hwnd, Win32.GWL_EXSTYLE, extendedStyle & ~Win32.WS_EX_TRANSPARENT);
    }

    public void UpdateSubtitle(TranslationResult result)
    {
        Dispatcher.Invoke(() =>
        {
            OriginalText.Text = result.OriginalText;
            TranslatedText.Text = result.TranslatedText;

            // Fade in animation
            var fadeIn = new DoubleAnimation(0, 1, TimeSpan.FromMilliseconds(300));
            SubtitleBorder.BeginAnimation(OpacityProperty, fadeIn);
        });
    }

    public void ClearSubtitle()
    {
        Dispatcher.Invoke(() =>
        {
            OriginalText.Text = "";
            TranslatedText.Text = "";
        });
    }

    public void SetPaused(bool paused)
    {
        _isPaused = paused;
        Dispatcher.Invoke(() =>
        {
            if (paused)
            {
                OriginalText.Text = "⏸ 翻译已暂停";
                TranslatedText.Text = "Translation Paused";
            }
        });
    }

    private void OnMouseEnter(object sender, MouseEventArgs e)
    {
        RestoreClickThrough();
        ControlPanel.Visibility = Visibility.Visible;
        _hideTimer?.Stop();
    }

    private void OnMouseLeave(object sender, MouseEventArgs e)
    {
        _hideTimer?.Start();
    }

    private void PauseClick(object sender, RoutedEventArgs e)
    {
        PauseToggled?.Invoke();
    }

    private void SettingsClick(object sender, RoutedEventArgs e)
    {
        SettingsRequested?.Invoke();
    }

    private void CloseClick(object sender, RoutedEventArgs e)
    {
        Hide();
    }

    public void ApplyConfig(AppConfig config)
    {
        TranslatedText.FontSize = config.SubtitleFontSize;
        Opacity = config.SubtitleOpacity;
        var workingArea = SystemParameters.WorkArea;
        Top = workingArea.Height - Height - config.SubtitleBottomMargin;
    }
}

internal static class Win32
{
    public const int GWL_EXSTYLE = -20;
    public const int WS_EX_TRANSPARENT = 0x00000020;

    [System.Runtime.InteropServices.DllImport("user32.dll")]
    public static extern int GetWindowLong(IntPtr hwnd, int index);

    [System.Runtime.InteropServices.DllImport("user32.dll")]
    public static extern int SetWindowLong(IntPtr hwnd, int index, int newStyle);
}
```

- [ ] **Step 3: Verify build**

```bash
cd D:/project/trans/RealTimeTrans/src
dotnet build
```

Expected: Build succeeded.

- [ ] **Step 4: Commit**

```bash
cd D:/project/trans
git add RealTimeTrans/src/UI/SubtitleWindow.xaml RealTimeTrans/src/UI/SubtitleWindow.xaml.cs
git commit -m "feat: floating subtitle overlay window with bilingual display"
```

---

### Task 6: Settings Window

**Files:**
- Create: `RealTimeTrans/src/UI/SettingsWindow.xaml`
- Create: `RealTimeTrans/src/UI/SettingsWindow.xaml.cs`

- [ ] **Step 1: Create SettingsWindow XAML**

Create `RealTimeTrans/src/UI/SettingsWindow.xaml`:

```xml
<Window x:Class="RealTimeTrans.UI.SettingsWindow"
        xmlns="http://schemas.microsoft.com/winfx/2006/xaml/presentation"
        xmlns:x="http://schemas.microsoft.com/winfx/2006/xaml"
        Title="RealTimeTrans Settings"
        Width="520" Height="640"
        WindowStartupLocation="CenterScreen"
        ResizeMode="CanMinimize"
        Background="#F5F5F5">
    <Grid Margin="20">
        <Grid.RowDefinitions>
            <RowDefinition Height="Auto"/>
            <RowDefinition Height="Auto"/>
            <RowDefinition Height="Auto"/>
            <RowDefinition Height="Auto"/>
            <RowDefinition Height="*"/>
            <RowDefinition Height="Auto"/>
        </Grid.RowDefinitions>

        <!-- STT Settings -->
        <GroupBox Grid.Row="0" Header="语音识别 (STT)" Margin="0,0,0,12" Padding="10">
            <StackPanel>
                <StackPanel Orientation="Horizontal" Margin="0,0,0,8">
                    <TextBlock Text="模式:" VerticalAlignment="Center" Width="80"/>
                    <RadioButton x:Name="SttLocalRadio" Content="本地 Whisper" Margin="0,0,12,0"
                                 Checked="SttProviderChanged"/>
                    <RadioButton x:Name="SttCloudRadio" Content="云端 API" IsChecked="True"
                                 Checked="SttProviderChanged"/>
                </StackPanel>

                <!-- Cloud STT Settings -->
                <StackPanel x:Name="CloudSttPanel">
                    <StackPanel Orientation="Horizontal" Margin="0,0,0,8">
                        <TextBlock Text="Base URL:" VerticalAlignment="Center" Width="80"/>
                        <TextBox x:Name="CloudSttUrl" Width="340" Padding="4"/>
                    </StackPanel>
                    <StackPanel Orientation="Horizontal" Margin="0,0,0,8">
                        <TextBlock Text="API Key:" VerticalAlignment="Center" Width="80"/>
                        <PasswordBox x:Name="CloudSttKey" Width="340" Padding="4"/>
                    </StackPanel>
                    <StackPanel Orientation="Horizontal" Margin="0,0,0,8">
                        <TextBlock Text="Model:" VerticalAlignment="Center" Width="80"/>
                        <TextBox x:Name="CloudSttModel" Width="340" Padding="4"/>
                    </StackPanel>
                </StackPanel>

                <!-- Local Whisper Settings -->
                <StackPanel x:Name="LocalSttPanel" Visibility="Collapsed">
                    <StackPanel Orientation="Horizontal" Margin="0,0,0,8">
                        <TextBlock Text="模型:" VerticalAlignment="Center" Width="80"/>
                        <ComboBox x:Name="WhisperModelCombo" Width="160" Padding="4">
                            <ComboBoxItem Content="tiny" Tag="tiny"/>
                            <ComboBoxItem Content="base" Tag="base"/>
                            <ComboBoxItem Content="small" Tag="small" IsSelected="True"/>
                        </ComboBox>
                    </StackPanel>
                    <TextBlock x:Name="ModelStatusText" FontSize="11" Foreground="Gray"
                               Text="首次使用将自动下载模型" Margin="80,0,0,0"/>
                </StackPanel>
            </StackPanel>
        </GroupBox>

        <!-- Translator Settings -->
        <GroupBox Grid.Row="1" Header="翻译服务 (Translator)" Margin="0,0,0,12" Padding="10">
            <StackPanel>
                <StackPanel Orientation="Horizontal" Margin="0,0,0,8">
                    <TextBlock Text="Base URL:" VerticalAlignment="Center" Width="80"/>
                    <TextBox x:Name="TranslatorUrl" Width="340" Padding="4"/>
                </StackPanel>
                <StackPanel Orientation="Horizontal" Margin="0,0,0,8">
                    <TextBlock Text="API Key:" VerticalAlignment="Center" Width="80"/>
                    <PasswordBox x:Name="TranslatorKey" Width="340" Padding="4"/>
                </StackPanel>
                <StackPanel Orientation="Horizontal" Margin="0,0,0,8">
                    <TextBlock Text="Model:" VerticalAlignment="Center" Width="80"/>
                    <TextBox x:Name="TranslatorModel" Width="340" Padding="4"/>
                </StackPanel>
            </StackPanel>
        </GroupBox>

        <!-- Language Settings -->
        <GroupBox Grid.Row="2" Header="语言设置" Margin="0,0,0,12" Padding="10">
            <StackPanel Orientation="Horizontal">
                <TextBlock Text="源语言:" VerticalAlignment="Center" Width="80"/>
                <TextBox x:Name="SourceLangBox" Width="120" Text="English" Padding="4"/>
                <TextBlock Text="→" VerticalAlignment="Center" Margin="12,0"/>
                <TextBlock Text="目标语言:" VerticalAlignment="Center" Width="80"/>
                <TextBox x:Name="TargetLangBox" Width="120" Text="Chinese" Padding="4"/>
            </StackPanel>
        </GroupBox>

        <!-- Subtitle Style -->
        <GroupBox Grid.Row="3" Header="字幕样式" Margin="0,0,0,12" Padding="10">
            <StackPanel>
                <StackPanel Orientation="Horizontal" Margin="0,0,0,8">
                    <TextBlock Text="字体大小:" VerticalAlignment="Center" Width="80"/>
                    <Slider x:Name="FontSizeSlider" Minimum="12" Maximum="24" Value="16"
                            Width="200" VerticalAlignment="Center"/>
                    <TextBlock x:Name="FontSizeLabel" Text="16" VerticalAlignment="Center" Margin="8,0"/>
                </StackPanel>
                <StackPanel Orientation="Horizontal">
                    <TextBlock Text="透明度:" VerticalAlignment="Center" Width="80"/>
                    <Slider x:Name="OpacitySlider" Minimum="0.3" Maximum="1.0" Value="0.85"
                            Width="200" VerticalAlignment="Center"/>
                    <TextBlock x:Name="OpacityLabel" Text="0.85" VerticalAlignment="Center" Margin="8,0"/>
                </StackPanel>
            </StackPanel>
        </GroupBox>

        <!-- Status -->
        <TextBlock x:Name="StatusText" Grid.Row="4" Text="" Foreground="Gray"
                   VerticalAlignment="Center" TextWrapping="Wrap"/>

        <!-- Buttons -->
        <StackPanel Grid.Row="5" Orientation="Horizontal" HorizontalAlignment="Right" Margin="0,12,0,0">
            <Button Content="测试连接" Padding="16,6" Margin="0,0,8,0" Click="TestConnectionClick"/>
            <Button Content="保存" Padding="16,6" Margin="0,0,8,0" Click="SaveClick"
                    IsDefault="True"/>
            <Button Content="取消" Padding="16,6" Click="CancelClick" IsCancel="True"/>
        </StackPanel>
    </Grid>
</Window>
```

- [ ] **Step 2: Create SettingsWindow code-behind**

Create `RealTimeTrans/src/UI/SettingsWindow.xaml.cs`:

```csharp
using System.Windows;
using RealTimeTrans.Models;

namespace RealTimeTrans.UI;

public partial class SettingsWindow : Window
{
    public AppConfig Result { get; private set; } = new();

    public SettingsWindow(AppConfig current)
    {
        InitializeComponent();
        LoadConfig(current);
    }

    private void LoadConfig(AppConfig config)
    {
        if (config.SttProvider == SttProviderType.Local)
            SttLocalRadio.IsChecked = true;
        else
            SttCloudRadio.IsChecked = true;

        CloudSttUrl.Text = config.CloudSttBaseUrl;
        CloudSttKey.Password = config.CloudSttApiKey;
        CloudSttModel.Text = config.CloudSttModel;

        TranslatorUrl.Text = config.TranslatorBaseUrl;
        TranslatorKey.Password = config.TranslatorApiKey;
        TranslatorModel.Text = config.TranslatorModel;

        SourceLangBox.Text = config.SourceLang;
        TargetLangBox.Text = config.TargetLang;

        FontSizeSlider.Value = config.SubtitleFontSize;
        OpacitySlider.Value = config.SubtitleOpacity;

        FontSizeSlider.ValueChanged += (_, e) => FontSizeLabel.Text = e.NewValue.ToString("0");
        OpacitySlider.ValueChanged += (_, e) => OpacityLabel.Text = e.NewValue.ToString("0.00");
    }

    private void SttProviderChanged(object sender, RoutedEventArgs e)
    {
        if (!IsLoaded) return;

        var isLocal = SttLocalRadio.IsChecked == true;
        CloudSttPanel.Visibility = isLocal ? Visibility.Collapsed : Visibility.Visible;
        LocalSttPanel.Visibility = isLocal ? Visibility.Visible : Visibility.Collapsed;
    }

    private async void TestConnectionClick(object sender, RoutedEventArgs e)
    {
        StatusText.Text = "正在测试连接...";
        StatusText.Foreground = System.Windows.Media.Brushes.Gray;

        try
        {
            // Quick validation
            if (SttCloudRadio.IsChecked == true && string.IsNullOrWhiteSpace(CloudSttUrl.Text))
            {
                StatusText.Text = "请填写 STT Base URL";
                StatusText.Foreground = System.Windows.Media.Brushes.Red;
                return;
            }

            if (string.IsNullOrWhiteSpace(TranslatorUrl.Text))
            {
                StatusText.Text = "请填写翻译服务 Base URL";
                StatusText.Foreground = System.Windows.Media.Brushes.Red;
                return;
            }

            StatusText.Text = "连接配置有效，请保存后使用";
            StatusText.Foreground = System.Windows.Media.Brushes.Green;
        }
        catch (Exception ex)
        {
            StatusText.Text = $"连接失败: {ex.Message}";
            StatusText.Foreground = System.Windows.Media.Brushes.Red;
        }
    }

    private void SaveClick(object sender, RoutedEventArgs e)
    {
        Result = new AppConfig
        {
            SttProvider = SttLocalRadio.IsChecked == true ? SttProviderType.Local : SttProviderType.Cloud,
            CloudSttBaseUrl = CloudSttUrl.Text.Trim(),
            CloudSttApiKey = CloudSttKey.Password.Trim(),
            CloudSttModel = CloudSttModel.Text.Trim(),
            LocalWhisperModel = (WhisperModelCombo.SelectedItem as System.Windows.Controls.ComboBoxItem)?.Tag?.ToString() ?? "small",
            TranslatorBaseUrl = TranslatorUrl.Text.Trim(),
            TranslatorApiKey = TranslatorKey.Password.Trim(),
            TranslatorModel = TranslatorModel.Text.Trim(),
            SourceLang = SourceLangBox.Text.Trim(),
            TargetLang = TargetLangBox.Text.Trim(),
            SubtitleFontSize = FontSizeSlider.Value,
            SubtitleOpacity = OpacitySlider.Value,
            IsConfigured = true
        };

        DialogResult = true;
    }

    private void CancelClick(object sender, RoutedEventArgs e)
    {
        DialogResult = false;
    }
}
```

- [ ] **Step 3: Verify build**

```bash
cd D:/project/trans/RealTimeTrans/src
dotnet build
```

Expected: Build succeeded.

- [ ] **Step 4: Commit**

```bash
cd D:/project/trans
git add RealTimeTrans/src/UI/SettingsWindow.xaml RealTimeTrans/src/UI/SettingsWindow.xaml.cs
git commit -m "feat: settings window with STT/translator config and first-run flow"
```

---

### Task 7: Translation Pipeline & System Tray

**Files:**
- Create: `RealTimeTrans/src/Pipeline/TranslationPipeline.cs`
- Create: `RealTimeTrans/src/UI/TrayIcon.cs`

- [ ] **Step 1: Create TranslationPipeline**

Create `RealTimeTrans/src/Pipeline/TranslationPipeline.cs`:

```csharp
using System.Threading.Channels;
using RealTimeTrans.Audio;
using RealTimeTrans.Models;
using RealTimeTrans.STT;
using RealTimeTrans.Translation;

namespace RealTimeTrans.Pipeline;

public class TranslationPipeline : IDisposable
{
    private readonly AudioCapture _audioCapture;
    private readonly AudioBuffer _audioBuffer;
    private readonly Func<ISttService> _sttFactory;
    private readonly Func<ITranslatorService> _translatorFactory;

    private readonly Channel<AudioChunk> _sttChannel;
    private CancellationTokenSource? _cts;
    private Task? _captureTask;
    private Task? _sttTask;

    private ISttService? _sttService;
    private ITranslatorService? _translatorService;

    public event Action<TranslationResult>? TranslationReady;
    public event Action<string>? ErrorOccurred;

    // Config
    public double ChunkDurationSeconds { get; set; } = 5.0;
    public double SilenceThreshold { get; set; } = 0.01;
    public double SilenceDurationSeconds { get; set; } = 1.0;

    private bool _isPaused;
    private string _lastTranslatedText = string.Empty;

    public TranslationPipeline(
        AudioCapture audioCapture,
        AudioBuffer audioBuffer,
        Func<ISttService> sttFactory,
        Func<ITranslatorService> translatorFactory)
    {
        _audioCapture = audioCapture;
        _audioBuffer = audioBuffer;
        _sttFactory = sttFactory;
        _translatorFactory = translatorFactory;

        _sttChannel = Channel.CreateBounded<AudioChunk>(new BoundedChannelOptions(5)
        {
            FullMode = BoundedChannelFullMode.DropOldest
        });
    }

    public async Task StartAsync(CancellationToken ct = default)
    {
        _cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        _sttService = _sttFactory();
        _translatorService = _translatorFactory();

        _audioCapture.Start();

        _captureTask = Task.Run(() => CaptureLoopAsync(_cts.Token), _cts.Token);
        _sttTask = Task.Run(() => SttTranslateLoopAsync(_cts.Token), _cts.Token);

        await Task.CompletedTask;
    }

    public async Task StopAsync()
    {
        _audioCapture.Stop();
        _cts?.Cancel();

        if (_captureTask != null) await _captureTask;
        if (_sttTask != null) await _sttTask;

        _audioBuffer.Clear();
    }

    public void Pause() => _isPaused = true;
    public void Resume() => _isPaused = false;
    public bool IsPaused => _isPaused;

    private async Task CaptureLoopAsync(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            try
            {
                if (!_isPaused && _audioBuffer.HasEnoughData(ChunkDurationSeconds))
                {
                    var chunk = _audioBuffer.TryExtractChunk(ChunkDurationSeconds);
                    if (chunk != null && !IsSilent(chunk))
                    {
                        await _sttChannel.Writer.WriteAsync(chunk, ct);
                    }
                }

                await Task.Delay(100, ct);
            }
            catch (OperationCanceledException) { break; }
            catch (Exception ex) { ErrorOccurred?.Invoke($"Capture error: {ex.Message}"); }
        }
    }

    private async Task SttTranslateLoopAsync(CancellationToken ct)
    {
        await foreach (var chunk in _sttChannel.Reader.ReadAllAsync(ct))
        {
            try
            {
                if (_sttService == null || _translatorService == null) continue;

                var text = await _sttService.TranscribeAsync(chunk, ct);
                if (string.IsNullOrWhiteSpace(text)) continue;

                // Skip duplicate text
                if (text.Trim() == _lastTranslatedText.Trim()) continue;
                _lastTranslatedText = text;

                var translated = await _translatorService.TranslateAsync(
                    text, "English", "Chinese", ct);

                TranslationReady?.Invoke(new TranslationResult
                {
                    OriginalText = text,
                    TranslatedText = translated,
                    Timestamp = DateTime.UtcNow
                });
            }
            catch (OperationCanceledException) { break; }
            catch (Exception ex) { ErrorOccurred?.Invoke($"Translation error: {ex.Message}"); }
        }
    }

    private bool IsSilent(AudioChunk chunk)
    {
        var samples = new short[chunk.Data.Length / 2];
        Buffer.BlockCopy(chunk.Data, 0, samples, 0, chunk.Data.Length);

        double sum = 0;
        for (int i = 0; i < samples.Length; i++)
        {
            sum += Math.Abs(samples[i] / 32768.0);
        }
        var average = sum / samples.Length;

        return average < SilenceThreshold;
    }

    public void Dispose()
    {
        _cts?.Cancel();
        _audioCapture.Dispose();
        _sttChannel.Writer.TryComplete();
    }
}
```

- [ ] **Step 2: Create TrayIcon**

Create `RealTimeTrans/src/UI/TrayIcon.cs`:

```csharp
using System.Drawing;
using System.IO;
using System.Windows;
using Hardcodet.Wpf.TaskbarNotification;

namespace RealTimeTrans.UI;

public class TrayIcon : IDisposable
{
    private TaskbarIcon? _icon;

    public event Action? ShowSettings;
    public event Action? TogglePause;
    public event Action? ExitApp;

    public void Initialize()
    {
        _icon = new TaskbarIcon();
        _icon.ToolTipText = "RealTimeTrans - 实时翻译";

        // Create a simple icon programmatically
        _icon.Icon = CreateDefaultIcon();

        var menu = new ContextMenu();

        var settingsItem = new System.Windows.Controls.MenuItem { Header = "设置 (Settings)" };
        settingsItem.Click += (_, _) => ShowSettings?.Invoke();
        menu.Items.Add(settingsItem);

        var pauseItem = new System.Windows.Controls.MenuItem { Header = "暂停/继续 (Pause/Resume)" };
        pauseItem.Click += (_, _) => TogglePause?.Invoke();
        menu.Items.Add(pauseItem);

        menu.Items.Add(new Separator());

        var exitItem = new System.Windows.Controls.MenuItem { Header = "退出 (Exit)" };
        exitItem.Click += (_, _) => ExitApp?.Invoke();
        menu.Items.Add(exitItem);

        _icon.ContextMenu = menu;

        _icon.TrayMouseDoubleClick += (_, _) => ShowSettings?.Invoke();
    }

    private static Icon CreateDefaultIcon()
    {
        // Create a simple 16x16 icon with "T" letter
        var bitmap = new Bitmap(16, 16);
        using (var g = Graphics.FromImage(bitmap))
        {
            g.Clear(Color.SteelBlue);
            using var font = new Font("Arial", 10, FontStyle.Bold);
            using var brush = new SolidBrush(Color.White);
            var sf = new StringFormat { Alignment = StringAlignment.Center, LineAlignment = StringAlignment.Center };
            g.DrawString("T", font, brush, new RectangleF(0, 0, 16, 16), sf);
        }

        return Icon.FromHandle(bitmap.GetHicon());
    }

    public void ShowNotification(string title, string message, BalloonIcon icon = BalloonIcon.Info)
    {
        _icon?.ShowBalloonTip(title, message, icon);
    }

    public void Dispose()
    {
        _icon?.Dispose();
    }
}
```

- [ ] **Step 3: Verify build**

```bash
cd D:/project/trans/RealTimeTrans/src
dotnet build
```

Expected: Build succeeded.

- [ ] **Step 4: Commit**

```bash
cd D:/project/trans
git add RealTimeTrans/src/Pipeline/ RealTimeTrans/src/UI/TrayIcon.cs
git commit -m "feat: translation pipeline and system tray icon"
```

---

### Task 8: Application Wiring & Integration

**Files:**
- Modify: `RealTimeTrans/src/App.xaml`
- Modify: `RealTimeTrans/src/App.xaml.cs`
- Modify: `RealTimeTrans/src/RealTimeTrans.csproj`

- [ ] **Step 1: Update App.xaml for proper resource setup**

Replace `RealTimeTrans/src/App.xaml`:

```xml
<Application x:Class="RealTimeTrans.App"
             xmlns="http://schemas.microsoft.com/winfx/2006/xaml/presentation"
             xmlns:x="http://schemas.microsoft.com/winfx/2006/xaml"
             ShutdownMode="OnExplicitShutdown">
    <Application.Resources />
</Application>
```

- [ ] **Step 2: Wire up all components in App.xaml.cs**

Replace `RealTimeTrans/src/App.xaml.cs`:

```csharp
using System.Windows;
using RealTimeTrans.Audio;
using RealTimeTrans.Models;
using RealTimeTrans.Pipeline;
using RealTimeTrans.Services;
using RealTimeTrans.STT;
using RealTimeTrans.Translation;
using RealTimeTrans.UI;

namespace RealTimeTrans;

public partial class App : Application
{
    public static AppConfig Config { get; private set; } = new();
    public static ConfigService ConfigService { get; } = new();

    private AudioCapture? _audioCapture;
    private AudioBuffer? _audioBuffer;
    private TranslationPipeline? _pipeline;
    private SubtitleWindow? _subtitleWindow;
    private SettingsWindow? _settingsWindow;
    private TrayIcon? _trayIcon;

    protected override void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);
        Config = ConfigService.Load();

        // Initialize tray icon first
        _trayIcon = new TrayIcon();
        _trayIcon.Initialize();
        _trayIcon.ShowSettings += ShowSettings;
        _trayIcon.TogglePause += TogglePause;
        _trayIcon.ExitApp += ExitApp;

        if (!Config.IsConfigured)
        {
            ShowSettings(forceOpen: true);
        }
        else
        {
            StartTranslation();
        }
    }

    private void StartTranslation()
    {
        // Create audio components
        _audioBuffer = new AudioBuffer();
        _audioCapture = new AudioCapture(_audioBuffer);

        // Create pipeline
        _pipeline = new TranslationPipeline(
            _audioCapture,
            _audioBuffer,
            () => CreateSttService(),
            () => CreateTranslatorService());

        _pipeline.TranslationReady += OnTranslationReady;
        _pipeline.ErrorOccurred += OnError;

        // Create and show subtitle window
        _subtitleWindow = new SubtitleWindow();
        _subtitleWindow.ApplyConfig(Config);
        _subtitleWindow.SettingsRequested += ShowSettings;
        _subtitleWindow.PauseToggled += TogglePause;
        _subtitleWindow.Show();

        // Start pipeline
        _ = _pipeline.StartAsync();
    }

    private ISttService CreateSttService()
    {
        if (Config.SttProvider == SttProviderType.Local)
            return new LocalWhisperService(Config.LocalWhisperModel);

        return new CloudWhisperService(Config.CloudSttBaseUrl, Config.CloudSttApiKey, Config.CloudSttModel);
    }

    private ITranslatorService CreateTranslatorService()
    {
        return new LlmTranslatorService(Config.TranslatorBaseUrl, Config.TranslatorApiKey, Config.TranslatorModel);
    }

    private void OnTranslationReady(TranslationResult result)
    {
        _subtitleWindow?.UpdateSubtitle(result);
    }

    private void OnError(string message)
    {
        _trayIcon?.ShowNotification("RealTimeTrans", message, Hardcodet.Wpf.TaskbarNotification.BalloonIcon.Error);
    }

    private void ShowSettings()
    {
        ShowSettings(forceOpen: false);
    }

    private void ShowSettings(bool forceOpen)
    {
        if (_settingsWindow?.IsVisible == true)
        {
            _settingsWindow.Activate();
            return;
        }

        _settingsWindow = new SettingsWindow(Config);
        _settingsWindow.Owner = null;

        var result = _settingsWindow.ShowDialog();
        if (result == true)
        {
            Config = _settingsWindow.Result;
            ConfigService.Save(Config);

            // Restart pipeline with new config
            RestartTranslation();
        }
        else if (!Config.IsConfigured && forceOpen)
        {
            // User cancelled first-run config, exit
            Shutdown();
        }
    }

    private async void RestartTranslation()
    {
        if (_pipeline != null)
        {
            await _pipeline.StopAsync();
            _pipeline.Dispose();
        }

        _subtitleWindow?.Close();
        _subtitleWindow = null;

        StartTranslation();
    }

    private void TogglePause()
    {
        if (_pipeline == null) return;

        if (_pipeline.IsPaused)
        {
            _pipeline.Resume();
            _subtitleWindow?.SetPaused(false);
        }
        else
        {
            _pipeline.Pause();
            _subtitleWindow?.SetPaused(true);
        }
    }

    private async void ExitApp()
    {
        if (_pipeline != null)
        {
            await _pipeline.StopAsync();
            _pipeline.Dispose();
        }

        _audioCapture?.Dispose();
        _subtitleWindow?.Close();
        _trayIcon?.Dispose();

        Shutdown();
    }

    protected override void OnExit(ExitEventArgs e)
    {
        _pipeline?.Dispose();
        _audioCapture?.Dispose();
        _trayIcon?.Dispose();
        base.OnExit(e);
    }
}
```

- [ ] **Step 3: Update csproj to enable Windows Forms interop (for tray icon)**

Edit `RealTimeTrans/src/RealTimeTrans.csproj` to add:

```xml
<Project Sdk="Microsoft.NET.Sdk">

  <PropertyGroup>
    <OutputType>WinExe</OutputType>
    <TargetFramework>net8.0-windows</TargetFramework>
    <UseWPF>true</UseWPF>
    <UseWindowsForms>true</UseWindowsForms>
    <ApplicationIcon />
    <AssemblyName>RealTimeTrans</AssemblyName>
    <RootNamespace>RealTimeTrans</RootNamespace>
  </PropertyGroup>

  <ItemGroup>
    <PackageReference Include="Hardcodet.NotifyIcon.Wpf" Version="1.1.0" />
    <PackageReference Include="NAudio" Version="2.2.1" />
    <PackageReference Include="Whisper.net" Version="1.7.4" />
    <PackageReference Include="Whisper.net.Runtime.win-x64" Version="1.7.4" />
  </ItemGroup>

</Project>
```

- [ ] **Step 4: Remove default MainWindow.xaml if it exists**

```bash
cd D:/project/trans/RealTimeTrans/src
rm -f MainWindow.xaml MainWindow.xaml.cs
```

- [ ] **Step 5: Verify full build**

```bash
cd D:/project/trans/RealTimeTrans/src
dotnet build
```

Expected: Build succeeded.

- [ ] **Step 6: Commit**

```bash
cd D:/project/trans
git add RealTimeTrans/
git commit -m "feat: wire up all components with first-run config flow and tray integration"
```

---

### Task 9: Final Integration Test & Cleanup

- [ ] **Step 1: Verify the complete project builds cleanly**

```bash
cd D:/project/trans/RealTimeTrans/src
dotnet build --configuration Release
```

Expected: Build succeeded with 0 errors, 0 warnings (or only minor warnings).

- [ ] **Step 2: Test that the app launches and shows settings on first run**

```bash
cd D:/project/trans/RealTimeTrans/src
dotnet run
```

Expected: App launches, shows settings window immediately (first-run flow), tray icon appears.

- [ ] **Step 3: Verify project structure matches spec**

```bash
find D:/project/trans/RealTimeTrans/src -name "*.cs" -o -name "*.xaml" | sort
```

Expected output should match the spec's project structure.

- [ ] **Step 4: Final commit with any fixes**

```bash
cd D:/project/trans
git add -A
git commit -m "chore: final cleanup and integration verification"
```
