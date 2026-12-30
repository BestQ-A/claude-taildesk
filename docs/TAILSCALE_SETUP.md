# Tailscale 与 Windows OpenSSH 配置

Tailscale 提供设备发现和传输网络，Windows OpenSSH Server 提供 SSH 服务。远端 Windows 账号、用户公钥和经过核验的服务器主机密钥分别承担身份校验。

## 1. 远端准备

在远端登录 Claude Desktop 的 Windows 用户。让两台电脑加入同一 tailnet，检查访问策略是否授权操作者访问目标设备的 TCP 22。SSH 登录所用的 Windows 账号应能运行 `python.exe`；查看 Git 工作区和执行原窗口交互分别需要 Git 与 `pwsh.exe`。

```powershell
pwsh -File scripts/setup-remote-host.ps1 -DryRun
```

## 2. 配置 OpenSSH 与防火墙

在远端本地管理员 PowerShell 操作，避免调整规则时切断现有远程连接。下例适用于独立 Tailscale IPv4 管理入口。变更既有 SSH 服务前，先审查其他使用者和管理入口。

```powershell
Add-WindowsCapability -Online -Name OpenSSH.Server~~~~0.0.1.0
Get-NetFirewallRule -Name OpenSSH-Server-In-TCP -ErrorAction SilentlyContinue |
    Disable-NetFirewallRule
New-NetFirewallRule -Name ClaudeTailDesk-Tailnet-SSH -DisplayName 'SSH from Tailnet IPv4' `
    -Enabled True -Direction Inbound -Protocol TCP -LocalPort 22 -Action Allow `
    -RemoteAddress '100.64.0.0/10' -Profile Any
Set-Service -Name sshd -StartupType Automatic
Start-Service -Name sshd
```

规则已存在时先核对作用域再更新。核查有效策略中其他端口或程序允许规则，确认本机和域策略均未另外放开 sshd。多网卡环境可用 `-InterfaceAlias` 绑定已核实的 Tailscale 接口。上述入口只批准所列 IPv4 网段。

[Microsoft OpenSSH 安装指南](https://learn.microsoft.com/en-us/windows-server/administration/openssh/openssh_install_firstuse) · [Tailscale Windows 安装文档](https://tailscale.com/docs/install/windows)

## 3. 安装用户公钥并核对主机密钥

普通 Windows 用户的远端公钥文件为 `~/.ssh/authorized_keys`。管理员默认可能使用共享的 `$env:ProgramData/ssh/administrators_authorized_keys`。按远端实际 `sshd_config` 确认路径，管理员公钥文件应只授权系统与本机管理员组访问。

```powershell
$adminKeys = Join-Path $env:ProgramData 'ssh/administrators_authorized_keys'
icacls.exe $adminKeys /inheritance:r /grant '*S-1-5-32-544:F' '*S-1-5-18:F'
```

检查并移除其他显式访问条目。SID 不受系统语言影响，私钥留在本机。首次连接前在远端可信控制台获取启用的 SSH 主机公钥指纹，本机交互连接时确认指纹匹配后才建立信任。遇到主机密钥变更，应先独立核对原因和新指纹。

[Microsoft OpenSSH 公钥与 ACL 指南](https://learn.microsoft.com/en-us/windows-server/administration/openssh/openssh_keymanagement)

## 4. 添加并体检

用实际 MagicDNS 名或本机 SSH 别名添加主机。把远端系统实际的 `COMPUTERNAME` 填入预期主机名。以下为示意配置。

```text
Host workstation-a
    HostName workstation-a.example.invalid
    User operator
    Port 22
```

```powershell
pwsh -File scripts/doctor.ps1 -Target workstation-a -ExpectedHost WORKSTATION-A -Json
```

| 现象 | 检查与处理 |
| --- | --- |
| 节点未出现 | 检查两个客户端是否登录同一 tailnet，策略是否授权设备可见。可使用已有 SSH 别名。 |
| SSH 超时或拒绝连接 | 核对远端电源、sshd 状态、端口、Windows 防火墙及 tailnet 访问策略。 |
| 主机密钥未信任或变化 | 通过可信渠道核对指纹，确认变更原因后再建立信任。 |
| 公钥认证失败 | 核对 Windows 登录账号、公钥所在文件、ACL 和本机 agent。 |
| Python 缺失 | 用相同账号确认 `python.exe -I -X utf8 -V` 可运行，检查该账号 PATH。 |
| 远端会话数为零 | 核对 SSH 与 Claude 的 Windows 账号，检查体检中两个逻辑源及条目数。 |
| 主机身份不符或 Desktop 只读 | 对照远端 `COMPUTERNAME` 与运行版本，核实配置。版本应经适配后再显式加入允许列表。 |
