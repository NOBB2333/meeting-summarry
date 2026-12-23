# OpenCap 3 → 4 性能基线与验证状态

2026-12-02 续做的源码和新基准入口在文档编写时尚未完成最后一轮集中检查。下列既有结果均为先前运行的证据，不能自动转用于本次修改后的源码，也不代表正式验收通过。

## 固定来源与隔离

- 原仓库 `../meeting_summary`：`main`，HEAD `8f230646fc2dec881bf0ab281efd661470e11d9e`。原工作区存在 `mise.toml` 修改及未跟踪 `ui-redesign-prototype.html`，均未修改。`reference/OpenCap-3` 是此提交的独立参照副本；该目录仅为迁移期参照，未加入新产品。
- 参考 Octopus：`reference/Octopus`，固定提交 `b0acd1d6acc57160834783cd889c2fa933cab9ac`。
- 参考 TKCode.Arc：`reference/TKCode.Arc`，检出与 1.3.2 NuGet 包一致的提交 `50853714461599a5bfab07c381c5d312911cf37c`；源码仅作为迁移参考。
- 原版 Release：在参照副本使用 `CARGO_PROFILE_RELEASE_STRIP=none cargo build --workspace --release --locked` 构建，日志和二进制 SHA-256 位于本机忽略目录 `benchmarks/results/`。Rust 1.97.1，Apple Silicon；完整硬件/系统记录及现有模型散列见该目录。此构建使用本机 FFmpeg 8.0.1（libavformat 62），`ffmpeg-next` 包版本为 9.0.0；不要把它称为 FFmpeg 9 原生 ABI 测试。
- 新工程只以显式路径读取用户选择的旧数据；验证使用合成 fixture 或副本，绝不直接写生产会议和凭据。

## 指标及尚缺证据

最终比较固定同一台机器、模型散列、显示器、分辨率、FPS、编码器、音源和电源模式；预热后各至少三次，保存原始数据、中位数及 P95。正式阈值以任务书第 10 节为准，不因新版本数据而放宽。下面不能作为最终基线：

| 工作负载 | 状态 | 说明 |
|---|---|---|
| 1080p、10 FPS、静态 PPT 合成编码 | 进行中 | 预热后 3 次，`libx264`、CRF 30、veryfast、10 秒、快速离线编码，各 100 帧；耗时 0.5184 / 0.5651 / 0.5339 秒，中位数 0.5339 秒，报告的峰值内存中位数 114,065,408 字节。仅为合成编码初步数据，不代表真实采集或桌面交互，也未冻结低负载噪声容差；原始结果与 ffprobe 见 `benchmarks/b0-macos-arm64/`。 |
| 15/30 FPS、动态桌面、4K、多屏及真实音视频录制 | 未开始 | 需要相同参数、真实设备、帧/音频缺口、CPU/GPU 与画质数据。 |
| 仅录音、实时/文件 ASR、二遍复核、首字/定稿 P95 和质量 | 未开始 | 已记录本机已安装模型文件散列；需要固定可公开样本及同线程比较。 |
| 播放首帧、快速 seek、长稿交互、1000 场会议 | 进行中 | 已对新版检索进行 1000 场合成库功能冒烟；还没有播放、真实长稿交互及旧版同条件对照。 |
| 1h / 2h 长会、故障恢复、内存、CPU/GPU 与 AOT 对比 | 未开始 | 无实测结果；不能从短测试推断通过。 |
| Windows、Linux、Intel Mac | 未开始 | 当前机器不能替代对应系统和设备实测。 |

构建警告：旧依赖 `block 0.1.6` 存在 future-incompat 提示。新产品正式发布仍须完成 NativeAOT、FFmpeg 9 原生库一致性、模型和安装包验证。

## 本轮实际结果与边界

- 旧版 `cargo test --workspace --release --locked`：246 通过、11 忽略；忽略项包含真实媒体、模型、音频设备或外部服务，完整输出见 `benchmarks/b0-macos-arm64/old-release-tests.log`。
- SenseVoice 模型 `model.int8.onnx` SHA-256 `c71f0ce00bec95b07744e116345e33d8cbbe08cef896382cf907bf4b51a2cd51`，tokens SHA-256 `f449eb28dc567533d7fa59be34e2abca8784f771850c78a47fb731a31429a1dc`；macOS `say` 合成的 4.272 秒 16 kHz PCM16 英语音频 SHA-256 `780d5436a8c843ca84d48c0ca49000db85cb1ebda5586781a3af9a6bdaa0b8eb`。JIT 和 osx-arm64 NativeAOT 均识别出预期句子；此样本不评价中文 CER 或模型性能。
- C# FFmpeg 9.0.2 JIT 和 NativeAOT 对旧版生成的固定 MP4 实际解出 100 帧；新代码 JIT 和 macOS ARM64 NativeAOT 均将 15 个合成帧编码为 H.264 并完整解码，验证不覆盖同名文件。它们不包含真实屏幕采集、MP4 封装或播放。
- 新版桌面应用 AOT 发布生成成功，独立桌面可执行文件启动后持续运行三秒，随后由测试停止；这只证明进程启动。macOS 绑定探针在 NativeAOT 进程中启动实际 Avalonia 窗口，检查了 `IsVisible` 和非零原生句柄。尚未通过独立观察确认屏幕实际显示、键鼠交互或安装包启动；此前显示器休眠时曾返回 RenderTimer -6661。Headless 冒烟测试不代替这些检查。

复跑合成编码可执行 `scripts/old-synthetic-baseline.sh reference/OpenCap-3/target/release/opencap-bench <不存在的输出目录>`；脚本先预热，再生成三次原始报告与 ffprobe 信息，拒绝覆盖现有目录。另需记录机器负载、电源和完整媒体设置才能用作最终对照。

- ScreenCaptureKit：使用 .NET SDK / workload set `10.0.404`、Xcode 27.2、`net10.0-macos27.2`，引用同一 Avalonia 应用库的探针在 JIT 和 NativeAOT 下枚举到显示器并收到带像素缓冲的视频帧；NativeAOT 独立采集版本连续三次各收到 2 帧。另以 `--window-capture` 在 JIT 和 NativeAOT 下分别验证窗口保持打开时的同进程采集，各收到 2 帧；停止后移除输出并排空回调队列。每次两秒，只计数，不保存像素或音频。显示器是否静态、回调速率、持续视频编码、人工窗口交互、授权可迁移性及长录制均未验收。早先 SDK 10.0.403 的 Xcode 26 限制已由官方稳定 workload 10.0.404 解决；.NET 11 SDK 已安装作备选，项目仍以 .NET 10 为目标。
- 真实采集帧的内存往返：`--window-roundtrip` 在同一 Avalonia 窗口进程中获取 320×180 BGRA 画面，JIT 和 NativeAOT 分别采集 2 帧、产生 2 个 H.264 包并解码 2 帧；只输出计数，未写出画面或媒体。首次 NativeAOT 运行发现 macOS 包的 dylib 位于 `Contents/MonoBundle`，而默认按 `Contents/MacOS` 查找；已针对该应用包布局修正并复测。构建包已包含 FFmpeg 第三方许可说明。此探针不验证 MP4 封装、音频、连续编码、帧率、画质或性能。
- 旧版基线链接 FFmpeg 8，新 POC 使用 FFmpeg 9；跨版本结果不能直接用于最终性能判定。后续需在统一 ABI 和条件下补测旧版。
- SQLite 搜索：macOS ARM64 NativeAOT CLI 对 1000 场、10000 句合成数据完成首次及未变化增量索引、两字中文和 trigram 搜索，返回 10000 条总数，源文件散列前后一致。该次运行分别耗时 0.638、0.089、0.031、0.032 秒；原始摘要见 `benchmarks/b0-macos-arm64/aot-search-1000-report.json`。这是本机冒烟数据，没有三次同版重复、负载控制或旧版同条件对照，不能用作性能验收。
- 媒体路径诊断：macOS ARM64 NativeAOT CLI 对合成清单按 `asset_id` 找到受管理媒体；另对媒体文件和逐字稿文件分别使用 FIFO，在五秒超时内均拒绝而未阻塞。超过 64 MiB 的合成会议文档会被拒绝，文件长度保持不变。Linux `statx` 和 Windows 句柄路径已有实现，但尚无对应系统原生运行证据。路径解析不证明内容哈希或音轨与逐字稿一致。
- 媒体指纹核验：macOS ARM64 NativeAOT CLI 对合成媒体分别验证匹配、同长度内容变化和缺少历史指纹；单元测试还覆盖核验期间路径被替换和取消。核验仅证明读取时的字节与运行记录匹配，不证明后续文件未变或音轨选择正确；Linux / Windows 的文件身份获取尚未实机验证。
- 音轨检查：macOS ARM64 NativeAOT CLI 与界面冒烟均对合成 MP4 正确发现容器流 1、2，并报告历史记录的流 2 当前存在；样本 SHA-256 `c4f700a2f9900a476a2b09beffcaebf7a1155a2fc249e0a21cbdaaadc2945574`，生成命令见 `scripts/create-multi-audio-fixture.sh`。JIT 测试覆盖无音轨、错误、取消、路径被替换及拒绝 concat 引用。只检查受限单文件格式，不证明媒体字节匹配或播放器选轨；Linux / Windows 尚未原生验证。
- 文件转写预览：macOS ARM64 NativeAOT 选择合成媒体的静音轨得到零个区间，选择语音轨识别出合成英语；带 1 秒时间断点的同一语音被分为 generation 0 与 1。VAD 区间不代表逐词对齐，结果未写入会议。双轨和断点可用 `scripts/file-asr-smoke.py` 及本机模型复跑；长会议、真实媒体、用户界面和其他平台尚未验收。合成断点音频 SHA-256 `62a1d91b445a7d284562e24e59e521bfbf311061ac828486d79aeb3169a73a19`。
- Arc 视频候选：macOS ARM64 NativeAOT 使用 AVFoundation 播放 10 秒静音合成 MP4，显示路径为 `GpuInterop`，2 倍速阶段约 0.8 秒内位置前进 1.25 秒，并报告位置跳至 7.00 秒。另用 160×90、20 帧、2 秒红蓝合成视频完成六组各三次快速 seek，以 30 毫秒间隔检查目标帧颜色和 PTS，未观察到旧帧。红蓝文件 SHA-256 为 `ff9f9d6bafbb76da43e71364bf0bd95cecac9b7b67050f9b91f1ccb7957d0424`。这不是全帧观察、保音调、音频输出或跨平台验收，探针未集成到应用。

- NativeAOT 界面冒烟：`tests/OpenCap.AotSmoke` 在 macOS ARM64 原生发布后，通过视图模型命令读取旧版合成 fixture、更新 SQLite 索引、搜索并选中 2.8 秒句段，核对未记录媒体的提示；另对合成媒体通过界面命令完成 SHA-256 验证和双音轨检查，并检查切换会议时取消及丢弃旧结果，最后用 Headless/Skia 检查渲染出的会议名和逐字稿文本。该证据覆盖已实现的只读页面及编译绑定，不证明物理桌面交互、播放器或录制工作台可用。

## 本次续做的性能边界

播放时间轴对一个很长的重叠句段与大量已结束句段使用区间最大结束时间索引，避免在每次位置更新时回扫整个长稿；`PlaybackTimelineTests` 包含无序、重叠、相同起点及大量短句的对照用例。这是算法与功能回归入口，尚未提供旧版/新版同条件的响应时间、分配量或 P95 对照，不能据此认定播放性能验收通过。

### 参考视频诊断

新增 `OpenCap.Cli benchmark-video` 及 `scripts/paired-video-benchmark.py`：同一输入文件分别由旧版和新版解码、转换、按固定帧率选择并编码；默认 `libx264`、CRF 30、10 FPS、1600 kbps、GOP 5 秒、无音频，预热后交替顺序至少执行三次。脚本要求目标目录不存在，保存输入和二进制散列、每次输出、原始报告、ffprobe 信息、进程墙钟时间及可用的 POSIX `wait4` CPU/峰值 RSS。新版另报告解码/编码帧、估计时间戳、编码器上下文、进程 CPU、托管分配和 GC；验证输出包数、解码帧及文件指纹。输入变化或两版帧数、格式、请求参数不一致时中止并保留证据。

示例（`<NativeAOT CLI>` 和输出目录需替换为本机实际路径）：

```sh
python3 scripts/paired-video-benchmark.py \
  --old-bench reference/OpenCap-3/target/release/opencap-bench \
  --new-cli <NativeAOT CLI> \
  --input tests/OpenCap.Media.Tests/Fixtures/synthetic-ppt-10s.mp4 \
  --out <尚不存在的诊断目录>
```

这只是离线视频诊断：旧版当前使用 FFmpeg 8.0.1，新版使用 FFmpeg 9.0.2；旧版内部计时包含部分恢复/输出检查，新版内部计时不包含初始化、文件散列、输出核验或发布。进程墙钟虽有统一外层口径，仍包含不同程序的启动和检查开销；`wait4` RSS 也不是进程树同时峰值。脚本不测屏幕采集、音频、ASR、播放器、GPU、画质、输入响应、P95 或 1–2 小时负载。它不能计算或宣称正式性能通过；需先统一依赖和负载并按任务书补齐真实场景及噪声基线。

### 本机集中检查与缺失环境

`bash scripts/run-local-checks.sh <不存在的结果目录>` 会在校验身份和散列的源码快照上运行一轮本机检查并留存退出码、日志及快照清单。该脚本及新增测试本次尚未执行。macOS 真实设备权限、历史用户会议副本、Windows、Ubuntu NUC、Intel 设备、安装升级和长会数据不由这一脚本自动提供；Windows 与 Linux 的结果不能由当前 Mac 推断。没有执行项或没有实测数据的指标保持待验收。
