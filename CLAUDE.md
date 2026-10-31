# D:/trans

Windows 实时音频翻译项目。

详细文档见 [RealTimeTrans/CLAUDE.md](RealTimeTrans/CLAUDE.md)。

## 快速参考

```bash
# 构建
D:/trans/.dotnet/dotnet.exe build D:/trans/RealTimeTrans/src/RealTimeTrans.csproj

# 运行
D:/trans/RealTimeTrans/run.bat
# 或
D:/trans/.dotnet/dotnet.exe run --project D:/trans/RealTimeTrans/src/RealTimeTrans.csproj
```

.NET SDK: `D:/trans/.dotnet/dotnet.exe`（本地安装）

## 约定

git 提交信息用中文，不加 Co-Authored-By 等署名行。

## 当前状态

有两种互斥的工作模式：实时翻译（STT + LLM 双语字幕）和音效提示（键鼠与系统事件触发的仿 Minecraft 提示，不分析音频）。

单元测试：`dotnet test RealTimeTrans/tests/RealTimeTrans.Tests`（只覆盖不依赖 Windows 的逻辑）。
