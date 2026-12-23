# NativeAOT 本地候选包

候选包用于开发和验收，不能作为正式发布、签名、公证、升级或真实性能验收的证明。默认不上传、不创建 GitHub Release、不安装，也不进行 Apple 公证。手动候选工作流只有显式勾选 `upload_artifacts` 才会将候选及日志上传为 GitHub Actions artifacts；常规 CI 开发包上传也需要明确设置仓库变量 `OPENCAP_UPLOAD_DEV_ARTIFACT=1`。

2026-12-02 续做加入了 `bash scripts/run-local-checks.sh <尚不存在的结果目录>`，用于一次性在独立快照中运行本机检查并保留日志。它调用 `create-source-snapshot.py --include-checks`，额外包含测试源码、合成素材和检查脚本；这一检查快照与下述候选包使用的生产源码快照分别标识，不可当作已发布包。该入口及当前改动在文档编写时尚未执行；不同系统和真实设备仍须在对应环境验证。

本地需要 PowerShell 7、Python 3、Git、`global.json` 指定的 .NET 10 SDK 与目标系统的 NativeAOT 工具链。Linux 还需要 `clang`、`zlib` 开发包及 `readelf`；macOS 原生桌面需要相匹配的 macOS workload 和 Xcode 27.2；Windows 需要对应架构的 Visual Studio C++ 工具链。应用及 CLI 使用原生目标系统构建。当前只允许 Apple Silicon 到 Intel macOS 的显式交叉构建，并不代表 Intel Mac 已运行验证。

工作区尚无提交或者有未提交修改时，可明确选择本地快照模式，例如：

```powershell
pwsh -File scripts/build-nativeaot-candidate.ps1 -Rid osx-arm64 -Flavor Development -Version 4.0.0-dev.1 -BuildNumber 1 -LocalSnapshot
```

此模式只复制列明的工程源码、构建输入、必要脚本和合成测试素材，排除 Git 忽略项并拒绝符号链接或重解析点；复制时及完成后检查源文件身份和字节。快照清单及其 SHA-256 写入候选包，`commit` 为空，来源标为 `local-uncommitted`，包名带 `-local`。它不声称对应任何提交，也不会为了打包提交或改变工作区。源码清单不包含用户模型、会议、凭据、`bin`、`obj`、`artifacts` 或 `dist`。

需要可追溯至提交的候选时，省略 `-LocalSnapshot` 并提供 `-Commit <完整 40 位 HEAD>`；此模式要求干净工作区，从提交的独立 Git 快照构建，不覆盖当前工程的编译产物或已有 app。两个模式都会拒绝重用 `artifacts/candidate-work/<RID>` 和已有同名包；检查旧目录和备份后再自行清理或更换工作区。可选的本地签名参数为 `-MacOSSigningIdentity`、`-WindowsSigningThumbprint` 和 `-WindowsTimestampUrl`；证书、时间戳服务、系统信任和公证均需另外准备与验证。

包内记录可执行程序和原生库架构、NuGet 还原包 SHA-512、依赖声明、包内许可证及第三方通知、原生库来源与差异、模型来源清单及 payload SHA-256。Linux 包还包含静态读取的 glibc 版本需求、ELF 动态依赖和搜索路径；GStreamer 插件、libsecret 等按需加载项及目标系统的实际可用性仍需在目标机验证。仅携带通知和依赖清单不等于已完成许可证、源码提供或 GPL 等分发义务审核。

开发版和正式版分别使用独立的设置、凭据、默认模型和暂存目录。正式版可列出 4.0 开发版模型并标明只读来源，但不会自动选择；用户可以手动选择共享读取，使用前仍进行模型指纹校验。共享模型不会自动复制或删除。开发版设置和实时纪要暂存的继承需由用户主动选择。
