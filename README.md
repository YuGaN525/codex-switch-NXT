# codex-switch-NXT

Windows 上的 Codex 多账号管理工具。可按账号查看各工作区的剩余额度，手动切换登录，或设置最低剩余额度，自动切换到轮换池中高于最低值的下一个账号。

**Windows 10 / 11** · **中文 / English / Русский** · [MIT 许可证](LICENSE) · [问题反馈](https://github.com/YuGaN525/codex-switch-NXT/issues)

**[下载 Windows x64 安装包 · v4.1.7](https://github.com/YuGaN525/codex-switch-NXT/releases/download/v4.1.7/codex-switch-NXT-4.1.7-x64-Setup.exe)** · [校验文件](https://github.com/YuGaN525/codex-switch-NXT/releases/download/v4.1.7/SHA256SUMS.txt) · [版本记录](https://github.com/YuGaN525/codex-switch-NXT/releases)

## 安装

1. 如果你正在使用 Svichka，请先从系统托盘退出。两个客户端共用本地账号配置和 Codex Home，一次只运行一个。
2. 下载上面的安装程序和校验文件。此版本未使用 Windows Authenticode 签名。可以在下载目录运行以下命令，对照 `SHA256SUMS.txt` 检查文件完整性。

   ```powershell
   Get-FileHash .\codex-switch-NXT-4.1.7-x64-Setup.exe -Algorithm SHA256
   ```

3. 运行安装程序，保留默认的独立安装目录。安装完成后从开始菜单打开 **codex-switch-NXT**。已包含运行环境，无需单独安装 .NET 或 Node.js。

NXT 拥有独立的安装目录、卸载标识和开机启动设置。内置更新和在线目录轮询已暂停，后续版本请从本仓库的 Releases 获取。

> NXT 基于 [korsun009/app-svichka](https://github.com/korsun009/app-svichka) 的 Svichka 4.1.0，保留原作者 Korsun 的版权声明与提交历史。上游安装包不含 NXT 改动。项目由社区维护，与 OpenAI 无隶属关系。

## 查看同一账号下的工作区额度

1. 打开 **Codex 限额**，在目标账号卡片上点击 **查看全部工作区**。
2. 在弹窗内查看该登录可见的个人和团队工作区。该账号当前选择的工作区排在首位。每张卡片显示名称、套餐、服务返回的 5 小时、每周或每月剩余额度、重置时间和可用的重置次数。
3. 点击弹窗内的 **刷新** 重新查询这个账号。如果某个工作区已停用、需要单独登录、遇到限流或无法确认返回的额度归属，卡片会提示原因，其他工作区仍可查看。

打开和刷新均为只读操作，不会切换工作区。查询不会重启 Codex、写入常规额度缓存或触发轮换。弹窗关闭后不保留本次额度结果。

某些登录只能读取当前工作区。遇到这种情况，可以将同一用户在其他工作区的登录另存为 NXT 配置，再刷新弹窗。NXT 会同时核对用户和工作区，避免把其他成员的额度或当前工作区的读数填到别的卡片。

如果卡片提供 **临时切换查询**，也可点击并确认，只查询这一项。此操作会临时更改服务端选中的工作区，完成后尝试切回原工作区，不会改写本地登录文件。期间请勿退出 NXT、刷新登录或切换工作区。若网络中断或无法确认切回成功，请在 Codex 中检查并手动切回。该功能只对服务明确允许本次会话访问的工作区开放，不适用于已停用或要求独立登录的工作区。

## 开启或关闭轮换

轮换默认关闭。使用自己的账号或已获得授权的账号，遵守适用的[服务条款](https://openai.com/policies/terms-of-use/)和组织权限。各账号的额度与访问范围保持独立。请勿使用此功能规避限制。

1. 在应用中添加已获授权的账号。进入 **设置 → 聊天 → 账号轮换**，点击 **刷新订阅与额度** 确认各账号的订阅。
2. 按期望顺序勾选有订阅的账号，包含希望自动切出的当前账号。可先保存一个账号，加入第二个不同的订阅账号后即可轮换。序号代表轮换顺序。
3. 填写 **最低剩余额度**，范围为 0–99 的整数，新配置预填 10%。设为 0% 时仅在额度耗尽后触发。
4. 点击 **保存并启用轮换**，让 NXT 保持运行。修改最低值或顺序后也要保存。要关闭此功能，点击 **停用轮换**。

**加入轮换池只看订阅。** NXT 通过服务返回的主套餐识别订阅，例如 Go、Plus、Pro 和组织订阅。已确认订阅的账号即使额度为零、额度暂时不可读或登录需要更新，也能加入。刷新失败时仅沿用与同一份登录凭据绑定的套餐记录。免费版和订阅未确认的账号不能新加入。更换登录后请刷新订阅。

**同一工作区的多个成员可以一起保存。** 从 v4.1.4 开始，轮换池按本地配置保存顺序，允许多个账号共享同一个工作区标识。如果 v4.1.3 曾提示“请选择不同的订阅账号”，升级后重新勾选并保存即可，无需删除账号或重新导入。即使保存了同一登录的多个副本，轮换也会跳过副本。

**实际切换会重新检查。** 当前账号和候选账号都需要可用登录、有效订阅和本次刷新得到的额度。工作区相同时，只有能确认身份不同的成员才会互相切换。账号降级后，即使还在旧名单里，也不会参与切换。可取消勾选或刷新订阅后重新保存。

> 从 v4.1.1 升级时，已启用的名单仍按原来的退出后切换规则运行。请检查最低值并重新保存，允许 NXT 在 Codex 空闲时重启它。v4.1.2 的阈值和顺序会保留。

### 触发规则

每个账号取本次返回的 5 小时、每周、每月额度中**最低的剩余百分比**，按原始数值比较。当前账号的剩余额度 **≤ 最低值** 时，从它的下一位开始按顺序检查，到列表末尾后从头继续。目标账号的各项剩余额度都必须 **> 最低值**。

例如，最低值为 **15%**，轮换顺序为 A → B → C。A 的 5 小时额度剩余 40%，周额度剩余 15%，达到切换条件。B 也只剩 15%，因此跳过。如果 C 各项都剩余 16% 或更多，就切换到 C。

| 情况 | 行为 |
| --- | --- |
| Codex 已关闭 | 更新登录并保持关闭，下次启动使用新账号 |
| Codex 正在运行且可确认空闲 | 请求正常关闭窗口。窗口消失后若原实例仍驻留后台，核对进程身份并结束该实例的残留进程。确认退出后再备份、切换并重新打开 Codex |
| 有任务在运行 | 默认等待。开启“轮换后自动继续中断的对话”后，可在确认任务可续接时切换 |
| 等待审批、需要用户输入、状态不明或窗口拒绝关闭 | 暂缓切换，不强制结束原进程 |
| 当前账号不在池内、账号身份变更或正在添加账号 | 保留原登录，检查登录身份和名单 |
| 候选账号不可用 | 跳过身份不符、登录异常、额度不足或读数不完整的账号。没有符合条件的账号时保持原登录 |
| 网络错误、HTTP 429、读数超过 90 秒或重置时间已过 | 不使用旧缓存作出切换决定 |
| 已尝试切换但未成功 | 最低值模式下，两次尝试至少间隔 60 秒。下一次检查会重新核对额度、登录和对话状态 |

启用最低值规则后，轮换池约每分钟检查一次，所有账号约每 5 分钟刷新一次。保存设置或手动刷新额度也会触发检查。切换取决于最近一次有效读数，可能有延迟。自动轮换不会主动搬移草稿和侧边栏。

从 v4.1.7 起，自动轮换会先等 Codex 正常退出。若关闭窗口后应用仍驻留后台，NXT 会核对进程路径、启动时间和父子关系，只清理本次关闭的 Codex 实例。窗口仍可见、重新打开或进程身份无法确认时，NXT 会停止本次切换。可在 **备份和日志 → 活动日志** 区分后台清理、窗口变化、退出超时和等待重试。

## 轮换后自动继续中断的对话

在 **设置 → 聊天 → 账号轮换** 中打开 **轮换后自动继续中断的对话**，点击 **保存并启用轮换**。此项默认关闭，独立于手动切换时的聊天恢复选项。旧版轮换池升级后也需要主动开启。

- 开启后，达到最低值时可以在任务运行中重启 Codex。新账号可能接触原对话上下文，请仅在所有入池账号都有权访问这些内容时使用。
- 关闭窗口前两次检查本地活动对话。如果任务变化、等待审批或用户输入、状态无法确认，就暂缓切换。已关闭的 Codex 保持关闭。
- 新账号启动后先等待 Codex 自行恢复。只对本次切换前仍在运行、切换后确认同一轮已中断的对话发送一次继续指令。跳过旧暂停、已完成、失败、已有新消息或已自行恢复的任务。发送结果不确定时不会重复发送，请手动核对。
- 在 **备份和日志 → 活动日志** 查看轮换额度检查、无可用候选、暂缓、切换及续接结果。检查成功表示当前账号读数可用于判断。轮换和续接分别记录，续接失败不会回滚已切换的账号。日志不记录对话正文。

## 数据和隐私

- 已保存的凭据和备份由 Windows DPAPI 绑定到当前系统用户。自动切换会更新所选 Codex Home 的当前登录文件并验证备份。
- 轮换名单按 Codex Home 单独保存。除了工作区指纹，能识别成员时还会保存成员与工作区组合的哈希值。名单不包含令牌原文。只有本机设置界面可以配置名单，远程 API 没有新增轮换权限。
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

- [工作区发现与额度读取](codex-account-switcher/Core/WorkspaceUsage.cs) · [工作区详情界面](desktop/src/renderer/src/WorkspaceLimits.tsx)

- [额度判断和轮换顺序](codex-account-switcher/Core/QuotaRotation.cs)
- [后台刷新](codex-account-switcher/Core/UsageRefreshWorker.cs)
- [切换、备份与回滚](codex-account-switcher/Core/AccountSwitcherService.cs)
- [设置界面](desktop/src/renderer/src/SettingsPage.tsx)
- [隔离测试](codex-account-switcher/CodexAccountSwitcher.Tests/QuotaRotationTests.cs)
- [贡献指南](CONTRIBUTING.md) · [上游 README 快照](README.upstream.md) · [上游中文说明](docs/zh/README.md)

## English

In **Codex limits**, choose **View all workspaces** on a profile card to compare the available personal and team quotas, plans and reset times. The dialog refreshes only that profile, leaves the current workspace and rotation settings unchanged and identifies workspaces that require a separate sign-in.

Download the [Windows x64 installer and SHA-256 checksum](https://github.com/YuGaN525/codex-switch-NXT/releases/latest). This build is unsigned. Exit Svichka from the tray before starting NXT. They use separate install folders but share account data.

codex-switch-NXT is an MIT-licensed Windows fork of Svichka. Under **Settings → Chats → Profile rotation**, refresh subscriptions, select subscribed accounts in order, set a minimum (0–99%) and save. Rotation is off by default. You can save one subscribed account even with zero or unavailable quota. Switching requires two distinct subscribed accounts with valid sign-ins and fresh usage data.

You can save several profiles in one workspace. Within that workspace, rotation requires distinguishable members and skips copies of the current login. When any current quota reaches or falls below the minimum, NXT selects the next account with every reported quota strictly above it. Save existing v4.1.1 settings again to enable this behavior.

By default, rotation waits for an idle desktop and leaves a closed app closed. **Resume interrupted chats after rotation** allows a restart during active work. Enable it only for accounts authorized to access the original chat context. NXT waits for Codex to recover, then requests continuation once for each verified interruption. Pending approvals, user input or unknown activity defer rotation. Review rotation and recovery results in the activity log.
