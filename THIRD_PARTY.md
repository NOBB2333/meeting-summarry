# 第三方依赖与发布注意事项

工程声明的集中版本包括 Avalonia / Avalonia.Themes.Fluent 12.2.0、TKCode.Arc 1.3.2、TKCode.Arc.Markdown / TKCode.Arc.StreamMark 1.3.2、TKCode.Arc.Video / TKCode.Arc.Video.Native 1.3.2、CommunityToolkit.Mvvm 8.4.2、Microsoft.Extensions.DependencyInjection 10.0.0、Microsoft.Data.Sqlite 10.0.14、Sherpa-ONNX 1.13.8、FFmpeg.AutoGen.Bindings.DynamicallyLoaded 9.0.1.1 和 DevEnvy FFmpeg GPLv3 原生库 9.0.2.1800。SQLite 随 Microsoft.Data.Sqlite 使用 SQLitePCLRaw 2.1.13 原生包。完整依赖与版本见 `Directory.Packages.props` 及实际 NuGet 还原结果；Markdown / StreamMark 为本次新加入依赖，尚需在集中检查中确认还原、AOT 与对应许可证。

FFmpeg 原生库声明来自 DevEnvy 的 GPLv3 9.0.2 构建，包中含 `FFmpeg-THIRD-PARTY-NOTICES.txt`；与 AutoGen 的 9.x ABI 匹配必须在每个目标平台实测。Sherpa 的模型与运行时各有独立许可，模型不纳入本仓库。正式发布前仍需审核各 RID 的实际原生库来源、所有传递依赖及其许可证和源码/构建说明、安装包内容与 GPL 分发义务；当前不是完整发布清单。
