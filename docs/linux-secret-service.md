# Linux 系统凭据与验证

AI 工作台的密钥操作由用户主动触发。Linux 实现通过系统 `libsecret-1.so.0` 和 Secret Service D-Bus 接口访问桌面凭据库，需要可用的用户会话和兼容服务（例如 GNOME Keyring 或 KWallet）；缺少库时不能保存，服务未启动或未解锁时会报告错误。应用不把密钥写入配置文件或命令行参数。

新密钥按服务来源和应用身份隔离。读取 3.x 凭据需要用户选择旧版身份，并按旧版 GPUI 的 `url` 属性及 `zed-github-account` 标签匹配；读取不会修改旧条目。旧版若使用了没有暴露为 Secret Service 的文件后端，当前实现不能读取该后端。读取 4.0 开发版凭据使用独立的当前格式。Linux 操作在后台线程执行，可请求取消，30 秒后会请求取消并报告超时；取消时服务端操作可能已经提交，用户应重新读取状态确认。

实现位置：`src/OpenCap.AI/SystemAiCredentialStore.Linux.cs`；旧版契约可在迁移参照源码的 `gpui-pre-linux` 凭据实现中核对。原生读取的密码使用 libsecret 的释放接口，托管字节缓冲在使用后清零；界面上的托管字符串由运行时管理。

测试只使用单独的 D-Bus 会话、临时 XDG 目录和合成密钥。Linux 测试环境需要 `dbus-run-session`、`gdbus`、`gnome-keyring-daemon`、`secret-tool` 及 libsecret：

```sh
# 先按项目构建流程完成 restore 与 Release build。
scripts/with-isolated-secret-service.sh dotnet test OpenCap.slnx -c Release --no-build

dotnet publish prototypes/OpenCap.SecretServiceProbe -c Release -r linux-x64 -p:PublishAot=true -o artifacts/secret-probe/
scripts/with-isolated-secret-service.sh artifacts/secret-probe/OpenCap.SecretServiceProbe
```

ARM64 环境将 RID 改为 `linux-arm64`。以上是可复现的验证入口；是否通过以实际执行日志为准，隔离服务的合成测试不能代替真实用户桌面授权、锁定和 KWallet 环境验收。
