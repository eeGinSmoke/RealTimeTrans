# D:/project/trans

Windows 实时音频翻译项目。

详细文档见 [RealTimeTrans/CLAUDE.md](RealTimeTrans/CLAUDE.md)。

## 快速参考

```bash
# 构建
D:/project/trans/.dotnet/dotnet.exe build D:/project/trans/RealTimeTrans/src/RealTimeTrans.csproj

# 运行
D:/project/trans/RealTimeTrans/run.bat
# 或
D:/project/trans/.dotnet/dotnet.exe run --project D:/project/trans/RealTimeTrans/src/RealTimeTrans.csproj
```

.NET SDK: `D:/project/trans/.dotnet/dotnet.exe`（本地安装）

## 当前状态

流式 STT（Deepgram + Vosk）已实现。系统音频捕获稳定。已加入并发安全防护（重入守卫、双重释放保护）。

语言选择已改为 ComboBox 下拉菜单（8 种源语言 / 7 种目标语言），STT 模型列表按语言动态加载。LLM 翻译 prompt 动态包含源/目标语言。

**下一步**：语境切换功能（详见 [RealTimeTrans/CLAUDE.md](RealTimeTrans/CLAUDE.md) 待实现功能章节）。实现前必须先列计划并向用户提问。
