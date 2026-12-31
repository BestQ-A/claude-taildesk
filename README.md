# Claude TailDesk

Claude TailDesk 是一个 Windows 跨机工作台，通过 SSH 阅读另一台 Windows 电脑的 Claude Desktop Code 会话、转录与工作区。初次连接保持只读。可使用 Tailscale 找到在线节点，也支持常规 SSH 或局域网。项目仓库为 [BestQ-A/claude-taildesk](https://github.com/BestQ-A/claude-taildesk)。

Claude TailDesk is a Windows companion for reading Claude Desktop Code sessions and workspaces on trusted Windows hosts over OpenSSH, with optional Tailscale discovery. The project repository is [BestQ-A/claude-taildesk](https://github.com/BestQ-A/claude-taildesk).

## 上手 / Quick start

1. 本机准备 Windows、OpenSSH Client 和 .NET 10 Desktop Runtime。WebView2 Runtime 用于嵌入式网页预览。自行编译请安装 .NET 10 SDK，仓库脚本使用 PowerShell 7。
2. 在远端准备 Windows OpenSSH Server、Python 3.10+、Claude Desktop。Git 用于变更视图，PowerShell 7 用于原窗口交互。远端用运行 Claude 的 Windows 账号接受 SSH。
3. 使用 Tailscale 时，将两台电脑加入同一 tailnet，限定其访问策略与 Windows 入站防火墙，并人工核对 SSH 主机密钥。也可直接复用可信的 `~/.ssh/config` 别名。
4. 在「管理主机与 Tailscale」中选择或添加主机，运行「一键只读体检」。核实电脑名和运行版本后，可点「一键应用体检结果并保存」。选择自动会话源，或明确指定第三方版、官方版。

[Windows OpenSSH 和 Tailscale 配置手册](docs/TAILSCALE_SETUP.md)

```powershell
dotnet publish client/ClaudeTailDesk.csproj -c Release -o artifacts/client
Start-Process ./artifacts/client/ClaudeTailDesk.exe
pwsh -File scripts/doctor.ps1 -Target workstation-a -ExpectedHost WORKSTATION-A -Json
```

使用 `--host <id-or-ssh-target>` 可直接定位目标。草稿按主机和会话保存在进程内，置顶和折叠偏好使用作用域哈希键。

### 切换会话源 / Session source

点击主窗口左上角的主机名，可直接选择「自动检测」「第三方 Code」或「官方 Code」。自动检测时菜单显示两源的有效索引条数和当前来源。固定来源后只查询该来源。已配置主机的选择会写入主机配置文件。临时 `--host` 目标的快速切换仅在本次运行中生效。

自动检测优先选择有记录的来源。两个源都有记录时，先看哪个源的 Claude CLI 正在运行，再依次比较最近的未归档会话活动时间、含归档的最近活动时间、索引文件修改时间和记录数。活动时间缺失时使用创建时间。条件相同时优先已有目录，最后优先第三方 Code。

连接后刷新会沿用已选定的来源。从自动模式固定到当前来源会保留连接和草稿。切换到其他来源或从固定来源返回自动检测前，请先处理本机和远端草稿，并核实待确认的操作。返回自动检测会重新选源。

### 启用操作 / Enable controls

已保存的电脑如果尚未确认名称，或更新后的 Claude Desktop 版本未获允许，可在会话下方点「一键启用操作…」，也可以从模型菜单进入。核对远端电脑、运行版本和会话来源，再点「确认启用」。取消会保留原配置。默认允许 `20.3155.2` 和 `20.10192.1`。请只为可信电脑和已核实的版本启用操作。临时连接请先在主机管理中保存。

若提示锁屏或远程桌面断开，请先解锁或重新连接。找不到窗口时，从托盘恢复 Claude Desktop，并只保留一个可见窗口。

### 查看和切换模型 / Session models

打开会话，标题下方和工作区「概览」会显示模型名称与推理强度。悬停草稿栏的模型按钮可查看完整 ID 和只读原因。点击按钮可浏览候选项，勾选项是当前模型。

第三方 Code 优先只读解析当前生效的 `configLibrary`，缺少有效项时读取同源 `model-catalog`。官方 Code 读取自己的 `model-catalog`，无有效目录时按最近活动列出曾用模型。曾用模型可能已下架，实际切换还需在原窗口找到唯一匹配项。客户端不接收网关地址、认证配置或密钥。

1. 选择在线空闲会话，直接点击目标模型。客户端自动核对原窗口，也可手动点「立即核对原窗口」。原窗口须停在同一会话，输入框为空且没有待处理的远端草稿。
2. 核对当前模型、目标名称和 ID，再点「确认切换模型」。客户端通过独立的 UI Automation 菜单操作发起 `set_model`。无需清空本机草稿，不会发送消息。
3. 切换后客户端复查会话索引和原页面，再刷新列表。若结果未确认，请先刷新并核对原窗口。后续放入草稿或发送前需重新核对。

### 数据目录 / Data directory

默认主机配置文件为 `%LOCALAPPDATA%\ClaudeTailDesk\hosts.json`。界面偏好 `view.json` 和浏览器数据目录 `WebView2` 与它同级。

- 设置 `CLAUDE_TAILDESK_DATA_DIR` 可同时更改上述三项的根目录。请使用本地盘上的绝对路径。空值、相对路径、网络路径、含控制字符或经过重解析点的路径会回退到默认目录。
- `--hosts-file=<path>` 优先级最高，仅指定主机配置文件。
- 远端回执保存在远端用户的 `%LOCALAPPDATA%\ClaudeTailDesk` 下。第三方版使用 `receipts`，官方版使用 `receipts-official`。升级时请在各台电脑上手动迁移需保留的数据。

The client stores `hosts.json`, `view.json`, and `WebView2` user data under `%LOCALAPPDATA%\ClaudeTailDesk` by default. To move all three, set `CLAUDE_TAILDESK_DATA_DIR` to an absolute path on a local drive. Empty or relative values, network paths, control characters, and reparse points cause a fallback to the default directory. An explicit `--hosts-file=<path>` takes priority for the host configuration only.

On each remote host, receipts are stored under that user's `%LOCALAPPDATA%\ClaudeTailDesk` in `receipts` for `claude-3p` and `receipts-official` for `claude-official`. When upgrading, migrate any data you want to keep manually on each computer.

### Windows 桌面桥接

最低权限的临时任务在唯一匹配的桌面会话中通过 `RunEx` 启动。无匹配或存在多个会话时沿用默认启动方式。脚本和请求分两条同用户管道传输。高权限服务端使用受保护的 `D:P(A;;GA;;;<SID>)`，并以 `S:(ML;;NW;;;ME)` 将管道设为中完整性级别（Medium IL）。详见[桥接与权限](docs/ARCHITECTURE.md#桌面桥接与权限)。

## 功能 / Features

- 会话树支持筛选、置顶、独立折叠、父子跳转、分页和正文查找。官方及第三方 Code 会话均可读取。
- 助手 Markdown 支持富文本、代码块、表格和安全链接。右侧工作区可浏览受限文件目录、Git 变更、网页预览与会话概览。
- 原窗口交互需要固定远端电脑名、允许的 Desktop 运行版本和明确的用户动作。最终提交需要一次性确认。存在待核实内容时，主机切换与重发保持锁定。

```mermaid
flowchart LR
    T["Tailscale 发现"] --> C["WPF 和主机配置"]
    F["本机 SSH config"] --> C
    C --> S["OpenSSH · 严格主机密钥校验"]
    S --> R["远端 Python 读取器"]
    R --> D["Claude 会话和工作区"]
    R -->|显式核对与确认| U["远端原窗口守卫"]
    C --> W["本机环回代理与 WebView2"]
```

[架构与信任边界](docs/ARCHITECTURE.md)

## 验证 / Verification

```powershell
python -B -m unittest discover -s tests -v
pwsh -File tests/button.ps1 -OutDir checks/local
pwsh -File tests/host-guards.ps1 -OutDir checks/local
pwsh -File tests/model-menu.ps1
pwsh -File scripts/doctor.ps1 -Offline -Json
pwsh -File scripts/export-oss-repo.ps1 -CheckOnly
dotnet build client/ClaudeTailDesk.csproj -c Release
```

应用提供 `--self-test` 离线验收和 `--sample` 合成样本。可用 `--out-dir checks/local` 指定输出，并用 `--check --host workstation-a` 验收只读真机连接。整机验收要求目标具有层级会话和可读工作区。自动源模式在一次体检后检查存在的两个逻辑源，并验证至少一个源的 Git 工作区。显式指定会话源时，仅加载所选源的索引、模型与转录。

维护者可在拥有冻结历史证据的完整工作树运行 `pwsh -File scripts/verify-release.ps1 -Version 2.1.1 -SkipLive` 做离线发布验收。真机验收时，用 `-Host workstation-a` 指定目标并省略 `-SkipLive`。公开源代码导出排除私有历史产物、工作记录及真机证据，公开 CI 执行源代码和离线守卫检查。运行 `pwsh -File scripts/export-oss-repo.ps1` 可在版本化发布子目录生成公开树和附带 SHA-256 清单的 `claude-taildesk-2.1.1-source.zip`。

## 许可 / License

项目使用 [MIT 许可](LICENSE)。Claude、Windows、WebView2 和 Tailscale 由各自的权利人提供，本项目是独立社区工具。
