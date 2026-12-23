# OpenCap 5 · 本地离线会议录制、快剪与 AI 纪要工作台 `#AwAUI24H`

> 基于 **AwAUI 0.3.8 + AwA.Arc 0.3.3 + .NET 11** 纯 C# 自绘 UI 引擎打造的本地优先桌面会议工作台：**无 WebView、零遥测、音视频不出本机**，支持 3–4 小时超长会议离线录制、实时转写、实时声纹分人、文字快剪、多段拼接与 AI 结构化纪要。
>
> **项目来源说明**：本仓库是作者本人开源项目 [`NOBB2333/meeting_summary`](https://github.com/NOBB2333/meeting_summary) 的 **AwAUI 彻底重写版本（OpenCap 5）**——UI 层与存储层完全基于 AwAUI 0.3.8 + AwA.Arc 0.3.3 重新设计与编写，精简移除了原跨平台冗余模块，并非第三方项目换皮或 Fork。

![录制工作台（浅色）](docs/screenshots/record-workbench-light.png)

---

## 核心亮点

1. **双屏录制工作台**
   - **第一屏**：左侧实时预览（待机无边框 GDI 8 fps / 录中 WGC 10 fps + `IsBorderRequired=false`）+ 4 模式切换（整屏 / 应用窗口 / 指定区域 / 仅录音）；**大视野 3 列窗口/屏幕缩略图弹窗** + **鼠标拖拽区域框选**。右侧 WASAPI 系统声与麦克风双路实时电平表、画质预设、当前生效模型透明展示与单主按钮。
   - **第二屏（向下滚动）**：独立隔离子组件 `LiveTranscriptPanel`（120ms 节流合并刷新，字幕滚动不重绘第一屏预览画面），支持 **自动滚动到底部**、响应式防挤压表头、会中笔记与实时 AI 纪要。
2. **多阶段本地离线语音识别 + 实时声纹分人（全程不联网）**
   - 默认 **`SenseVoice INT8 + Silero VAD`**（自带标点、静音零 CPU、有效抑制幻觉刷屏），同时支持 **`流式 + 二遍精校`（Zipformer + 离线模型）**、**`极速流式`**、**`仅录后精转`** 5 档组合，录制中可热切无缝衔接不丢稿。
   - 复用本地已安装的 **`CAM++ (28 MB)`** 声纹模型实现**实时发言人聚类**（系统声与麦克风双路独立打标，支持同一路声音中区分不同发言人，无需额外下载 NeMo/Sortformer）。
   - 支持 **`FFmpeg anlmdn` 低 CPU 降噪预处理**（非破坏性，不改动原录屏文件）及 **全文上下文 AI 校对**。
3. **极简文字快剪 & 多段拼接（FFmpeg 9 CLI 驱动）**
   - 参考 Capwise（灵录）文字剪辑体验：取消勾选某句即标记剪掉，支持内联改错字，一键调用 FFmpeg 拼接导出成品（原文件零改动）。
   - 内置 **多段拼接工作台**：添加任意视频/音频 → 上下排序 → 一键规范化分辨率与采样率无缝合并。
   - 支持导出 `TXT` / `MD` / `SRT` / `JSON`（UTF-8 直出中文）/ `DOCX`。
4. **录中热切 & 系统级视觉状态**
   - 录制中支持**随时切换窗口、视频↔纯音频互切、独立开关系统声/麦克风**，停止后自动多段合并。
   - **任务栏图标与系统托盘图标同步变红**（待机蓝 / 录制红，裁边 94% 高分屏多尺寸 ICO），支持右键菜单与全局快捷键（`Ctrl+Alt+F9` / `Ctrl+Alt+F10`）。
   - 支持 **`WDA_EXCLUDEFROMCAPTURE` 录制时自动隐藏本应用窗口**（防套娃入镜）。
5. **统一模型中心 & 多 AI 服务配置**
   - 一页管理全部实时 / 离线 / 声纹 / 标点模型，**行内实时下载进度条 + 速率 + 一键取消**。
   - 支持保存多个命名 AI 配置（DeepSeek / OpenAI / Anthropic 兼容网关 / 本地 Ollama），支持 **一键拉取远端 `/models` 下拉选模型**。

---

## 界面截图

### 录制工作台（深色模式）
![录制工作台（深色）](docs/screenshots/record-workbench-dark.png)

### 会议与剪辑 · 逐字稿与文字快剪
![文字快剪](docs/screenshots/library-text-trim.png)

### 会议与剪辑 · AI 纪要（AwA.Arc.Markdown）
![AI 纪要](docs/screenshots/library-ai-summary.png)

### 会议与剪辑 · 多段音视频拼接
![多段拼接](docs/screenshots/library-splice.png)

### 文件转写（Paraformer INT8 + FFmpeg anlmdn 离线降噪）
![文件转写](docs/screenshots/file-transcribe.png)

### 设置与模型中心 · 本地模型一键管理
![模型中心](docs/screenshots/settings-models.png)

### 设置与模型中心 · 多 AI 配置与远端模型下拉
![AI 服务](docs/screenshots/settings-ai.png)

---

## AwAUI 特性运用与架构瘦身

- **纯 C# 自绘 UI 栈**：`AwAUI.Desktop` + `AwAUI.Desktop.Windows` + `AwAUI.UI` + `AwAUI.Arc` + `AwAUI.Arc.Themes.Corners` + `AwAUI.Arc.Markdown` + `AwAUI.Icons.Lucide`。
- **OKLCH 语义令牌**：浅色 / 深色主题无缝切换，零硬编码 WebView。
- **精细化响应式与性能控制**：无 `Reactive.Effect` 自环；`LiveTranscriptPanel` 独立组件隔离高频字幕更新与画面预览；复用 `640×360×4` 帧缓冲做 Stride 安全像素转换。
- **精简 NativeAOT 兼容存储**：一会议一目录（`meeting.json` / `recording.mp4|.m4a` / `transcript.json` / `summary.md` / `notes.txt`）+ SQLite 中文检索索引。
- **重构瘦身成果（对比原 Avalonia 12 版本）**：

| 维度 | 重构前（OpenCap 4 / Avalonia 12） | 重构后（OpenCap 5 / AwAUI 0.3.8） | 变化 |
| --- | ---: | ---: | ---: |
| 项目数（含测试） | 17 | 8 | **−52.9%** |
| 源码文件数 | 531 | 156 | **−70.6%** |
| 总行数 | 89,150 | 21,611 | **−75.8%** |
| UI 层 `OpenCap.App` | 117 文件 / 21,678 行 | 14 文件 / 2,761 行 | **−87.3%** |

---

## 项目结构

```text
OpenCap.slnx
├── src/
│   ├── OpenCap.App/              # AwAUI 0.3.8 + AwA.Arc 0.3.3 桌面单宿主应用（WinExe）
│   │   ├── Pages/                # RecordPage / LibraryPage / TranscribePage / SettingsPage
│   │   ├── Themes/               # OpenCapStyles / DesktopTrayIcon / RegionPickerOverlay / WindowThumbnailCapture
│   │   ├── RecordingEngine.cs    # 双路预览、电平监控、多阶段识别、热切换、AI 校对
│   │   ├── StudioShell.cs        # 侧栏导航、顶栏状态胶囊、主题切换
│   │   └── AppState.cs           # 应用状态中心与文件弹窗封装
│   ├── OpenCap.Core/Simple/      # NativeAOT 兼容会议存储、SQLite 检索、导出与设置
│   ├── OpenCap.Media/            # FFmpeg 9 CLI 封装（探测 / 混音 / 合流 / 快剪 / 拼接 / 降噪）
│   ├── OpenCap.Platform*/        # Windows WGC / GDI 录屏与 WASAPI 音频采集
│   ├── OpenCap.Speech/           # Sherpa-ONNX 识别、VAD、标点、CAM++ 实时/离线声纹
│   └── OpenCap.AI/               # Anthropic / OpenAI Responses 兼容流式客户端
└── tests/OpenCap.Tests/          # 存储、检索、导出、多 AI 配置与 FFmpeg 剪辑/拼接集成测试
```

---

## 运行环境与启动步骤

- **环境要求**：Windows 10/11、**.NET 11 SDK**（可选预置 `ffmpeg` / `ffprobe`，随包亦附带运行库 `runtimes/win-x64/native/ffmpeg.exe`）。
- **编译与启动**：
  ```powershell
  git clone https://github.com/NOBB2333/meeting-summarry.git
  cd meeting-summarry
  dotnet run -c Release --project src/OpenCap.App/OpenCap.App.csproj
  ```
- **运行全部测试（含 FFmpeg 9 实测裁剪与多段拼接）**：
  ```powershell
  dotnet test tests/OpenCap.Tests/OpenCap.Tests.csproj -c Release
  ```
- **首次使用模型**：可在「设置与模型 → 模型中心」一键下载实时 / 离线 / 声纹 / 标点模型（支持行内进度条与随时取消），或将已有模型放在 `release/OpenCap/models` 目录自动识别。

---

## 实测对比说明（本地离线模型 vs 降噪预处理）

在同一段 30 秒低频发闷会议录音样本上的实测结论：
- **默认实时模式**：`SenseVoice INT8 + Silero VAD`（30s 仅需 **~2.2–2.4s**，自带标点，静音低 CPU，无流式小模型 `"OAH"` 幻觉）。
- **离线精转首选**：`Paraformer INT8 + FFmpeg anlmdn`（30s 仅需 **~2.6s**，完整听出闷糊语音段，零日文幻觉）。
- **降噪预处理**：`FFmpeg anlmdn`（240ms/30s，波形相关系数 `1.0000`，不改动原始录屏文件）。

---

## AI 工具与第三方依赖声明

- **AI 工具说明**：本次 AwAUI 架构重构、界面设计与文档编写使用了 **Antigravity** AI 编程助手辅助完成。
- **第三方依赖**：
  - [AwAUI](https://github.com/AwAUI/AwAUI)（`0.3.8`）与 `AwA.Arc`（`0.3.3`）
  - [org.k2fsa.sherpa.onnx](https://github.com/k2-fsa/sherpa-onnx)（`1.13.8`）— 本地语音识别、Silero VAD、标点与声纹
  - FFmpeg 9 / `DevEnvy.FFmpeg.Binaries.GPLv3.Runtime.win-x64` — 音视频封装、裁剪、拼接与 `anlmdn` 降噪
  - `Microsoft.Data.Sqlite`（`10.0.14`）— 本地会议检索索引
  - 本项目源码采用 **MIT License**，详见 [LICENSE](LICENSE)；第三方组件（如 FFmpeg GPLv3 二进制运行时）各自遵循其原始许可，详见 [THIRD_PARTY.md](THIRD_PARTY.md)。
