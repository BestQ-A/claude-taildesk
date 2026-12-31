using System.Globalization;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;

namespace ClaudeTailDesk;

internal sealed record HostDoctorReport(
    string? Error=null, string ComputerName="", bool? ExpectedHostMatch=null,
    string PythonVersion="", string OsPlatform="", IReadOnlyDictionary<string,HostSourceInfo>? Sources=null,
    string SelectedSource="", string[]? DesktopVersions=null, bool AllowedVersionMatch=false,
    bool GitAvailable=false, bool PowershellAvailable=false, string RunningVersion="", string ActualHost="", int ModelCount=0);

public partial class HostManagerDialog : Window
{
    sealed record HostRow(HostProfile Host, string Name, string Detail);

    readonly Func<HostProfile, Task<HostDoctorReport>> doctor;
    readonly Func<Task<TailscaleStatus>> discover;
    TailscaleStatus? status;
    HostProfile? editing;
    HostDoctorReport? lastDoctor;
    int formGeneration;
    bool restoring, populating, closed;

    internal HostManagerDialog(HostProfiles profiles, Func<HostProfile, Task<HostDoctorReport>> doctor,
        Func<Task<TailscaleStatus>>? discover=null, TailscaleStatus? initialStatus=null,
        string? initialId=null, bool runDoctor=false, bool fixedLayout=false)
    {
        InitializeComponent();
        this.doctor = doctor;
        this.discover = discover ?? TailscaleDiscovery.DiscoverAsync;
        status = initialStatus ?? profiles.Status;
        Profiles = profiles with { Status = status };
        if (!fixedLayout)
        {
            var workArea = SystemParameters.WorkArea;
            Width = Math.Clamp(Width, MinWidth, Math.Max(MinWidth, workArea.Width - 24));
            Height = Math.Clamp(Height, MinHeight, Math.Max(MinHeight, workArea.Height - 24));
        }
        SetPeers();
        SetHostList(initialId ?? profiles.DefaultHostId);
        foreach (var field in new[] { ProfileName, Target, User, Port, ExpectedHost, Versions })
            field.TextChanged += (_, _) => InvalidateForm();
        Source.SelectionChanged += (_, _) => InvalidateForm();
        ProfileTransport.SelectionChanged += (_, _) => InvalidateForm();
        SizeChanged += (_, _) => Reflow();
        Closed += (_, _) => { closed = true; formGeneration++; };
        Loaded += async (_, _) =>
        {
            Reflow();
            if (status is null) _ = RefreshAsync();
            if (runDoctor && editing is not null) await DoctorAsync();
        };
    }

    internal HostProfiles Profiles { get; private set; }
    internal HostProfile? SelectedHost { get; private set; }
    internal bool Changed { get; private set; }
    internal FrameworkElement GalleryRoot => Gallery;

    protected override void OnPreviewKeyDown(KeyEventArgs e)
    {
        if (e.Key == Key.Escape && !Source.IsDropDownOpen && !ProfileTransport.IsDropDownOpen)
        {
            e.Handled = true;
            Close();
        }
        base.OnPreviewKeyDown(e);
    }

    void Reflow()
    {
        bool narrow = Frame.ActualWidth < 710;
        HostsColumn.Width = narrow ? new GridLength(0) : new GridLength(255);
        GapColumn.Width = new GridLength(narrow ? 0 : 12);
        Grid.SetColumnSpan(ConfiguredCard, narrow ? 3 : 1);
        Grid.SetRow(DetailColumn, narrow ? 1 : 0);
        Grid.SetColumn(DetailColumn, narrow ? 0 : 2);
        Grid.SetColumnSpan(DetailColumn, narrow ? 3 : 1);
        ConfiguredCard.Margin = new Thickness(0, 0, 0, narrow ? 12 : 0);
        Fields.Columns = Frame.ActualWidth < 470 ? 1 : 2;
        DoctorCards.Columns = Frame.ActualWidth < 470 ? 1 : 3;
    }

    void RebuildHostList(string? id)
    {
        restoring = true;
        var rows = Profiles.Hosts.Select(profile =>
        {
            var peer = PeerFor(profile);
            var detail = profile.TransportLabel;
            if (peer is not null && profile.Transport == "tailscale") detail += " · " + peer.ConnectionLabel;
            if (profile.Id.Equals(Profiles.DefaultHostId, StringComparison.OrdinalIgnoreCase)) detail += " · 默认";
            return new HostRow(profile, profile.DisplayName, detail);
        }).ToArray();
        Configured.ItemsSource = rows;
        Configured.SelectedItem = rows.FirstOrDefault(row => row.Host.Id == id);
        restoring = false;
        HostListHint.Text = rows.Length == 0 ? "添加第一台远端主机，或从 Tailscale 发现节点。" : $"共 {rows.Length} 台主机";
    }

    void SetHostList(string? id)
    {
        RebuildHostList(id);
        Populate((Configured.SelectedItem as HostRow)?.Host);
    }

    TailscalePeer? PeerFor(HostProfile profile) => status?.Peers.FirstOrDefault(
        p => p.Matches(profile.TailscaleDnsName) || p.Matches(profile.TailscaleIp) || p.Matches(profile.SshTarget));

    void SetPeers()
    {
        var current = (Peers.SelectedItem as TailscalePeer)?.HostName;
        var rows = status?.Peers.Where(p => p.Windows).ToArray() ?? [];
        Peers.ItemsSource = rows;
        Peers.SelectedItem = rows.FirstOrDefault(p => p.HostName == current) ?? rows.FirstOrDefault();
        var net = status?.TailnetName;
        TailnetHint.Text = status is null ? "尚未读取本机状态" :
            status.StateLabel + (string.IsNullOrEmpty(net) ? "" : " · " + net) +
            (status.BackendState == "Running" ? $" · {rows.Length} 台 Windows 节点" : "");
        UpdatePeerButton();
    }

    void UpdatePeerButton() => AddPeerButton.IsEnabled = Peers.SelectedItem is TailscalePeer peer &&
        DestinationFor(peer) is not null;

    static string? DestinationFor(TailscalePeer peer) =>
        peer.DnsName ?? peer.Ipv4 ?? (HostProfile.IsName(peer.HostName) ? peer.HostName : null);

    void Populate(HostProfile? profile, bool isNew=false)
    {
        editing = profile;
        formGeneration++;
        ProfileHeading.Text = profile is null || isNew ? "添加主机" : $"连接参数 · {profile.DisplayName}";
        populating = true;
        try
        {
            ProfileName.Text = profile?.DisplayName ?? "";
            Target.Text = profile?.SshTarget ?? "";
            User.Text = profile?.User ?? "";
            Port.Text = profile?.Port?.ToString(CultureInfo.InvariantCulture) ?? "";
            ExpectedHost.Text = profile?.ExpectedComputerName ?? "";
            Versions.Text = string.Join(", ", profile?.AllowedDesktopVersions ?? []);
            Source.SelectedValue = profile?.SessionSource ?? "auto";
            ProfileTransport.SelectedValue = profile?.Transport ?? "ssh";
        }
        finally { populating = false; }
        var selected = Configured.SelectedItem is HostRow;
        DeleteButton.IsEnabled = selected;
        ConnectButton.IsEnabled = selected;
        DefaultButton.IsEnabled = selected && profile?.Id != Profiles.DefaultHostId;
        DoctorButton.IsEnabled = true;
        Feedback.Text = string.IsNullOrEmpty(profile?.ExpectedComputerName) ? "预期计算机名留空时启用只读保护。" : "";
        ClearDoctor();
    }

    void InvalidateForm()
    {
        if (populating || closed) return;
        formGeneration++;
        ClearDoctor();
        DoctorButton.IsEnabled = true;
        Feedback.Text = ExpectedHost.Text.Length == 0 ? "预期计算机名留空时启用只读保护。" : "";
    }

    HostProfile ReadForm()
    {
        int? port = null;
        if (Port.Text.Length > 0)
        {
            if (!int.TryParse(Port.Text, NumberStyles.None, CultureInfo.InvariantCulture, out int parsed))
                throw new ArgumentException("SSH 端口须为 1 至 65535。");
            port = parsed;
        }
        var transport = ProfileTransport.SelectedValue as string ?? "ssh";
        var target = Target.Text;
        bool sameTarget = editing?.SshTarget.Equals(target, StringComparison.OrdinalIgnoreCase) == true;
        var profile = new HostProfile(
            editing?.Id ?? HostProfile.NewId(ProfileName.Text, Profiles.Hosts.Select(h => h.Id)),
            ProfileName.Text, target, Empty(User.Text), port, Empty(ExpectedHost.Text),
            Source.SelectedValue as string ?? "auto", transport,
            transport == "tailscale" && sameTarget ? editing?.TailscaleDnsName : null,
            transport == "tailscale" && sameTarget ? editing?.TailscaleIp : null,
            Versions.Text.Length == 0 ? null : Versions.Text.Split([',', '，'], StringSplitOptions.TrimEntries));
        profile.Validate();
        return profile;
    }

    static string? Empty(string value) => value.Length == 0 ? null : value;

    void SelectHost(object sender, SelectionChangedEventArgs e)
    {
        if (!restoring) Populate((Configured.SelectedItem as HostRow)?.Host);
    }

    void SelectPeer(object sender, SelectionChangedEventArgs e) => UpdatePeerButton();

    void AddHost(object sender, RoutedEventArgs e)
    {
        SetHostList(null);
        ProfileName.Focus();
    }

    void DeleteHost(object sender, RoutedEventArgs e)
    {
        if (Configured.SelectedItem is not HostRow row) return;
        var remaining = Profiles.Hosts.Where(h => h.Id != row.Host.Id).ToArray();
        var defaultId = Profiles.DefaultHostId == row.Host.Id ? null : Profiles.DefaultHostId;
        Profiles = Profiles.With(remaining, defaultId);
        Changed = true;
        SetHostList(Profiles.DefaultHostId);
        Feedback.Text = $"已移除 {row.Host.DisplayName}。";
    }

    void MakeDefault(object sender, RoutedEventArgs e)
    {
        if (Configured.SelectedItem is not HostRow row) return;
        Profiles = Profiles.With(Profiles.Hosts, row.Host.Id);
        Changed = true;
        SetHostList(row.Host.Id);
        Feedback.Text = $"已将 {row.Host.DisplayName} 设为默认主机。";
    }

    void ConnectHost(object sender, RoutedEventArgs e)
    {
        if (Configured.SelectedItem is not HostRow row) return;
        SelectedHost = row.Host;
        Close();
    }

    void CloseManager(object sender, RoutedEventArgs e) => Close();

    void AddPeer(object sender, RoutedEventArgs e)
    {
        if (Peers.SelectedItem is not TailscalePeer peer || DestinationFor(peer) is not { } destination) return;
        var existing = Profiles.Hosts.FirstOrDefault(p => peer.Matches(p.SshTarget) ||
            peer.Matches(p.TailscaleDnsName) || peer.Matches(p.TailscaleIp));
        if (existing is not null)
        {
            SetHostList(existing.Id);
            Feedback.Text = $"{existing.DisplayName} 已在主机列表中。";
            return;
        }
        SetHostList(null);
        var display = peer.HostName.Length <= 48 ? peer.HostName : peer.HostName[..48];
        Populate(new HostProfile(HostProfile.NewId(peer.HostName, Profiles.Hosts.Select(h => h.Id)), display,
            destination, ExpectedComputerName:HostProfile.IsComputerName(peer.HostName) ? peer.HostName : null,
            Transport:"tailscale", TailscaleDnsName:peer.DnsName, TailscaleIp:peer.Ipv4), isNew:true);
        Target.Focus();
        Feedback.Text = "请核对远端计算机名和 SSH 用户，再保存主机。";
    }

    void SaveProfile(object sender, RoutedEventArgs e)
    {
        HostProfile profile;
        try { profile = ReadForm(); }
        catch (ArgumentException error) { Feedback.Text = error.Message; return; }
        var hosts = Profiles.Hosts.ToList();
        int index = hosts.FindIndex(h => h.Id == profile.Id);
        if (index < 0) hosts.Add(profile);
        else hosts[index] = profile;
        Profiles = Profiles.With(hosts, Profiles.DefaultHostId);
        Changed = true;
        SetHostList(profile.Id);
        Feedback.Text = sender == ApplyDoctorButton ? "已自动应用体检结果并保存。" : $"已保存 {profile.DisplayName} 的配置。";
    }

    async void RefreshPeers(object sender, RoutedEventArgs e) => await RefreshAsync();

    internal async Task RefreshAsync()
    {
        if (!RefreshButton.IsEnabled) return;
        RefreshButton.IsEnabled = false;
        TailnetHint.Text = "正在读取本机 Tailscale 状态…";
        try
        {
            TailscaleStatus result;
            try { result = await discover(); }
            catch { result = TailscaleStatus.Unavailable("service_unavailable"); }
            if (closed) return;
            status = result;
            Profiles = Profiles with { Status = result };
            var selectedId = (Configured.SelectedItem as HostRow)?.Host.Id;
            // Refresh badges without discarding edits or in-flight doctor results.
            RebuildHostList(selectedId);
            SetPeers();
        }
        finally { if (!closed) RefreshButton.IsEnabled = true; }
    }

    async void RunDoctor(object sender, RoutedEventArgs e) => await DoctorAsync();

    internal async Task DoctorAsync()
    {
        if (!DoctorButton.IsEnabled) return;
        HostProfile profile;
        try { profile = ReadForm(); }
        catch (ArgumentException error) { Feedback.Text = error.Message; return; }
        int generation = formGeneration;
        DoctorButton.IsEnabled = false;
        ClearDoctor();
        Feedback.Text = $"正在体检 {profile.DisplayName} · {profile.TransportLabel}…";
        try
        {
            HostDoctorReport report;
            try { report = await doctor(profile); }
            catch { report = new(Error:"connection"); }
            if (closed || generation != formGeneration) return;
            SetDoctorResult(profile, report);
        }
        finally { if (!closed && generation == formGeneration) DoctorButton.IsEnabled = true; }
    }

    void ApplyDoctor(object sender, RoutedEventArgs e)
    {
        // Editing either field invalidates the report, so keep this snapshot for both updates.
        if (lastDoctor is not { } report || ApplyDoctorButton.Visibility != Visibility.Visible) return;
        ExpectedHost.Text = report.ComputerName;
        if (HostProfile.IsVersion(report.RunningVersion))
        {
            var versions = string.IsNullOrWhiteSpace(Versions.Text) ? HostProfile.DefaultDesktopVersions :
                Versions.Text.Split([',', '，'], StringSplitOptions.TrimEntries);
            Versions.Text = string.Join(", ", versions.Append(report.RunningVersion).Distinct(StringComparer.Ordinal));
        }
        SaveProfile(sender, e);
    }

    void ClearDoctor()
    {
        lastDoctor = null;
        ApplyDoctorButton.Visibility = Visibility.Collapsed;
        DoctorCards.Children.Clear();
        DoctorCards.Visibility = Visibility.Collapsed;
        Repair.Visibility = Visibility.Collapsed;
        Repair.Text = "";
    }

    internal void SetDoctorResult(HostProfile profile, HostDoctorReport result)
    {
        ClearDoctor();
        if (result.Error == null && HostProfile.IsComputerName(result.ComputerName) &&
            (string.IsNullOrEmpty(profile.ExpectedComputerName) || result.ExpectedHostMatch != true ||
             (!result.AllowedVersionMatch && HostProfile.IsVersion(result.RunningVersion))))
        {
            lastDoctor = result;
            ApplyDoctorButton.Visibility = Visibility.Visible;
        }
        Feedback.Text = $"{profile.DisplayName} · {profile.TransportLabel} · " +
            (result.Error is null ? "只读体检完成" : "只读体检未通过");
        string Count(string id)
        {
            if (result.Sources is null || !result.Sources.TryGetValue(id, out var source)) return "—";
            return source.Exists ? $"{source.Count} 条" : "未找到";
        }
        string[] installed = result.DesktopVersions ?? [];
        string identity = result.Error switch
        {
            "host" => "计算机名不符",
            not null => "未核验",
            _ when string.IsNullOrEmpty(profile.ExpectedComputerName) => "未绑定计算机名",
            _ when result.ExpectedHostMatch == true => "计算机名匹配",
            _ => "计算机名不符"
        };
        AddCard("远端身份", ReportLine(result.Error=="host" ? result.ActualHost : result.ComputerName, identity));
        AddCard("Python / 系统", ReportLine(result.PythonVersion, result.OsPlatform));
        AddCard("会话来源", result.Error != null ? "未核验" :
            $"{HostProfile.SourceName(result.SelectedSource)} · {result.ModelCount} 个模型\n第三方 {Count("claude-3p")} · 官方 {Count("claude-official")}");
        AddCard("桌面版本", result.Error != null ? "未核验" : ReportLine(
            result.RunningVersion.Length > 0 ? $"运行 {result.RunningVersion}" : "运行版本未识别",
            (installed.Length == 0 ? "" : $"已安装 {string.Join("、", installed)} · ") +
            (result.AllowedVersionMatch ? "版本匹配" : "只读保护")));
        AddCard("Git", result.Error != null ? "未核验" : result.GitAvailable ? "可用" : "未检测到");
        AddCard("PowerShell", result.Error != null ? "未核验" : result.PowershellAvailable ? "可用" : "未检测到");
        DoctorCards.Visibility = Visibility.Visible;
        Repair.Text = result.Error switch
        {
            "host_key" => "请从可信渠道核对远端 SSH 主机密钥指纹，再按 OpenSSH 提示手动添加。",
            "auth" => "请检查 SSH 用户、公钥和远端 authorized_keys 权限。",
            "python_missing" => "请在远端安装 Python 3，并让登录用户可在 PATH 中运行 python.exe。",
            "ssh_missing" => "请在本机 Windows 可选功能中安装 OpenSSH 客户端。",
            "host" => "远端计算机名不符。请核对 SSH 目标与预期计算机名。",
            "timeout" or "unreachable" => "请检查远端在线状态、Tailscale、sshd 和防火墙。",
            not null => "请检查远端 SSH 连接、Python 3 和 PowerShell。",
            _ when installed.Length == 0 => "未探测到 Claude Desktop 版本。程序会保持只读。",
            _ when !result.AllowedVersionMatch => "当前版本未获授权。请先验证操作兼容性，再更新该主机的允许版本。",
            _ when result.ExpectedHostMatch != true => "请填写并核对预期计算机名。未绑定的主机保持只读。",
            _ => ""
        };
        Repair.Visibility = Repair.Text.Length == 0 ? Visibility.Collapsed : Visibility.Visible;
    }

    static string ReportLine(string first, string second) =>
        string.Join("\n", new[] { first, second }.Where(s => !string.IsNullOrWhiteSpace(s))).Trim() is { Length: > 0 } result
            ? result : "—";

    void AddCard(string title, string value)
    {
        var panel = new StackPanel();
        panel.Children.Add(new TextBlock { Text=title, FontWeight=FontWeights.SemiBold, TextWrapping=TextWrapping.Wrap });
        panel.Children.Add(new TextBlock
        {
            Text=value, FontSize=11, TextWrapping=TextWrapping.Wrap,
            Foreground=(Brush)FindResource("Muted"), Margin=new Thickness(0, 3, 0, 0)
        });
        DoctorCards.Children.Add(new Border
        {
            Background=(Brush)FindResource("Tint"), CornerRadius=new CornerRadius(8), Child=panel,
            Margin=new Thickness(0, 0, 6, 6), Padding=new Thickness(9, 7, 9, 7)
        });
    }
}
