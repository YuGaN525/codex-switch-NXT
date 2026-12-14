# codex-switch-NXT

Windows 上的 Codex 多账号管理工具。可以查看各账号的剩余额度，手动切换登录，也可以在退出 Codex 后为下一项独立工作准备另一个已授权账号。

**Windows 10 / 11** · **中文 / English / Русский** · [MIT 许可证](LICENSE) · [问题反馈](https://github.com/YuGaN525/codex-switch-NXT/issues)

**[下载 Windows x64 安装包 · v4.1.1](https://github.com/YuGaN525/codex-switch-NXT/releases/download/v4.1.1/codex-switch-NXT-4.1.1-x64-Setup.exe)** · [校验文件](https://github.com/YuGaN525/codex-switch-NXT/releases/download/v4.1.1/SHA256SUMS.txt) · [版本记录](https://github.com/YuGaN525/codex-switch-NXT/releases)

## 安装

1. 如果你正在使用 Svichka，请先从系统托盘退出。两个客户端共用本地账号配置和 Codex Home，一次只运行一个。
2. 下载上面的安装程序和校验文件。此版本未使用 Windows Authenticode 签名。可以在下载目录运行以下命令，对照 `SHA256SUMS.txt` 检查文件完整性。

   ```powershell
   Get-FileHash .\codex-switch-NXT-4.1.1-x64-Setup.exe -Algorithm SHA256
   ```

3. 运行安装程序，保留默认的独立安装目录。安装完成后从开始菜单打开 **codex-switch-NXT**。已包含运行环境，无需单独安装 .NET 或 Node.js。

NXT 拥有独立的安装目录、卸载标识和开机启动设置。内置更新和在线目录轮询已暂停，后续版本请从本仓库的 Releases 获取。

> NXT 基于 [korsun009/app-svichka](https://github.com/korsun009/app-svichka) 的 Svichka 4.1.0，保留原作者 Korsun 的版权声明与提交历史。上游安装包不含 NXT 改动。项目由社区维护，与 OpenAI 无隶属关系。

## 开启或关闭轮换

轮换默认关闭。使用自己的账号或已获得授权的账号，遵守适用的[服务条款](https://openai.com/policies/terms-of-use/)和组织权限。各账号的额度与访问范围保持独立。请勿使用此功能规避限制。

1. 在应用中添加账号，完成登录并刷新各账号的额度。
2. 进入 **设置 → 聊天 → 账号轮换**。按期望的顺序勾选至少两个不同的账号，序号代表轮换顺序。
3. 点击 **保存并启用轮换**。保留 NXT 后台进程，允许它在 Codex 运行时读取额度。
4. 完成本次工作，正常退出 Codex。后台确认满足条件后会准备下一次登录。下次打开 Codex 前请核对当前账号及工作区。
5. 随时可在同一页面点击 **停用轮换**。变更账号、登录身份或 Codex Home 后，请重新检查所选列表。

### 触发规则

| 情况 | 行为 |
| --- | --- |
| Codex 正在运行 | 记录已耗尽的有效额度读数，保留当前账号和窗口 |
| 检测到 Codex 已退出 | 在 8 分钟内再次确认同一账号的 5 小时、周或月额度中至少一项为零，才按序检查候选账号 |
| 候选账号不可用 | 跳过未授权、身份不符、登录异常、额度用尽或读数不完整的账号，到达列表末尾后从头检查 |
| 网络错误、HTTP 429、读数超过 90 秒或重置时间已过 | 不使用旧缓存作出切换决定 |
| 全部候选都不可用，或正在添加账号 | 保留原登录 |
| 已尝试切换 | 进入 10 分钟冷却。后台持续关闭期间不重复切换 |

常规后台刷新间隔约为 5 分钟。启动 NXT 时 Codex 已关闭、退出前未采到耗尽状态、或退出后立刻重新打开 Codex，都可能让本次轮换跳过。轮换不会强制退出或启动 Codex，不会发送续接消息，也不会主动搬移草稿或侧边栏。手动切换仍使用上游的独立流程。

## 数据和隐私

- 已保存的凭据和备份由 Windows DPAPI 绑定到当前系统用户。自动切换会更新所选 Codex Home 的当前登录文件并验证备份。
- 轮换名单按 Codex Home 单独保存，用账号指纹核对身份。只有本机设置界面可以配置名单，远程 API 没有新增轮换权限。
- 多个账号共用本机 Codex Home。需要严格隔离项目和聊天数据时，请分开使用系统用户或工作目录。
- 请勿在 Issue、提交、截图中包含登录文件、配置归档、令牌或本地数据库。详见 [SECURITY.md](SECURITY.md)。

## 从源码验证

需要 Windows、PowerShell 7.4+、.NET 8 SDK、Node.js 22.12+、Python 3.11+，以及 [desktop/package.json](desktop/package.json) 指定的 pnpm。建议使用较短的工作目录。

```powershell
git clone https://github.com/YuGaN525/codex-switch-NXT.git
Set-Location codex-switch-NXT
$env:TEMP = node -p "require('fs').realpathSync.native(require('os').tmpdir())"
$env:TMP = $env:TEMP
pnpm --dir desktop install --frozen-lockfile
dotnet test .\codex-account-switcher\CodexAccountSwitcher.Tests\CodexAccountSwitcher.Tests.csproj -c Release
pnpm --dir desktop typecheck
pnpm --dir desktop test
pnpm --dir desktop exec electron-vite build
```

在干净的源码目录执行 `pwsh -NoProfile -File .\scripts\build-nxt.ps1 -AllowUnsigned`，可以运行单元测试并生成本地 Windows x64 安装包和 SHA-256 校验文件，输出位于 `desktop/release/`。安装向导和 Electron 端到端测试需要另外验证。原有 `build-release.ps1` 服务于上游多架构签名流程，不用于发布 NXT。

## 代码导览

- [额度判断和轮换顺序](codex-account-switcher/Core/QuotaRotation.cs)
- [后台刷新](codex-account-switcher/Core/UsageRefreshWorker.cs)
- [切换、备份与回滚](codex-account-switcher/Core/AccountSwitcherService.cs)
- [设置界面](desktop/src/renderer/src/SettingsPage.tsx)
- [隔离测试](codex-account-switcher/CodexAccountSwitcher.Tests/QuotaRotationTests.cs)
- [贡献指南](CONTRIBUTING.md) · [上游 README 快照](README.upstream.md) · [上游中文说明](docs/zh/README.md)

## English

Download the [Windows x64 installer and SHA-256 checksum](https://github.com/YuGaN525/codex-switch-NXT/releases/latest). This build is unsigned. Exit Svichka from the tray before starting NXT. They use separate install folders but share account data.

codex-switch-NXT is an MIT-licensed Windows fork of Svichka. Under **Settings → Chats → Profile rotation**, select authorized profiles in order and save. Rotation is off by default. The worker needs a fresh exhausted reading both before and after a natural Codex exit. It prepares a sign-in for independent work without stopping or launching Codex or replaying a turn.
