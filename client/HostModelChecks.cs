using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Threading;

namespace ClaudeTailDesk;

internal static class HostModelChecks
{
    internal static HostProfiles Profiles => new([
        new("workstation-a", "Workstation-A", "workstation-a.example.invalid",
            ExpectedComputerName:"WORKSTATION-A", SessionSource:"claude-3p", Transport:"tailscale",
            TailscaleDnsName:"workstation-a.example.invalid"),
        new("gpu-node-b", "GPU-Node-B", "gpu-node-b.example.invalid",
            ExpectedComputerName:"GPU-NODE-B", SessionSource:"claude-official", Transport:"tailscale",
            TailscaleDnsName:"gpu-node-b.example.invalid")
    ]) { Status=Status };

    const string Fixture = """
        {
          "BackendState":"Running",
          "CurrentTailnet":{"Name":"Example Tailnet","MagicDNSSuffix":"example.invalid."},
          "Self":{"ID":"self","HostName":"observer","DNSName":"observer.example.invalid."},
          "Peer":{
            "a":{"HostName":"Workstation-A","DNSName":"workstation-a.example.invalid.","OS":"windows","Online":true,
                 "CurAddr":"endpoint.example.invalid:41641","Relay":"demo","Active":true,
                 "LastSeen":"2026-01-01T00:00:00Z","TailscaleIPs":["2001:db8::10","192.0.2.12","100.0.2.10"]},
            "b":{"HostName":"GPU-Node-B","DNSName":"gpu-node-b.example.invalid.","OS":"windows","Online":true,
                 "Relay":"demo","TailscaleIPs":["192.0.2.20"]},
            "c":{"HostName":"Spare-Node","DNSName":"spare-node.example.invalid.","OS":"windows","Online":false},
            "linux":{"HostName":"Build-Node","OS":"linux","Online":true},
            "tablet":{"HostName":"Test-Tablet","OS":"android","Online":false},
            "self":{"ID":"self","HostName":"observer","OS":"windows"},
            "shared":{"HostName":"Shared-Node","OS":"windows","ShareeNode":true},
            "funnel":{"HostName":"funnel-ingress-node","OS":"linux"},
            "tagged":{"HostName":"Ingress-Worker","OS":"linux","Tags":["tag:ingress"]},
            "missing-os":{"HostName":"Unknown-Node"}
          }
        }
        """;

    internal static TailscaleStatus Status => TailscaleDiscovery.ParseStatusJson(Fixture);

    internal static Task<HostDoctorReport> Doctor(HostProfile host) => Task.FromResult(SampleReport(host));

    static HostDoctorReport SampleReport(HostProfile host) => new(
        ComputerName:host.ExpectedComputerName ?? "", ExpectedHostMatch:!string.IsNullOrEmpty(host.ExpectedComputerName),
        PythonVersion:"3.13.2", OsPlatform:"Windows", Sources:new Dictionary<string,HostSourceInfo>
        {
            ["claude-3p"]=new(true, 8), ["claude-official"]=new(true, 3)
        }, SelectedSource:host.SessionSource, DesktopVersions:[HostProfile.DefaultDesktopVersion],
        AllowedVersionMatch:true, GitAvailable:true, PowershellAvailable:true,
        RunningVersion:HostProfile.DefaultDesktopVersion, ModelCount:2);

    internal static HostManagerDialog SampleDialog()
    {
        var profiles = Profiles;
        var dialog = new HostManagerDialog(profiles, Doctor, () => Task.FromResult(Status), Status, fixedLayout:true);
        var profile = profiles.Resolve(null)!;
        dialog.SetDoctorResult(profile, SampleReport(profile));
        return dialog;
    }

    internal static async Task RunAsync(Action<string,bool> check)
    {
        var profiles = Profiles;
        var host = profiles.Hosts[0];
        bool Reject(HostProfile profile)
        {
            try { _ = HostProfiles.BuildSshArguments(profile, "fixed-command"); return false; }
            catch (ArgumentException) { return true; }
        }

        check("host_reject_proxy_option", Reject(host with { SshTarget="-oProxyCommand=invalid" }));
        check("host_reject_help_option", Reject(host with { SshTarget="--help" }));
        check("host_reject_whitespace", Reject(host with { SshTarget="demo host" }));
        check("host_reject_semicolon", Reject(host with { SshTarget="demo;host" }));
        check("host_reject_newline", Reject(host with { SshTarget="demo\nhost" }));
        check("host_reject_empty_target", Reject(host with { SshTarget="" }));
        check("host_reject_invalid_user", Reject(host with { User="-o" }));
        check("host_reject_inline_user_options", Reject(host with { SshTarget="--help@demo.example.invalid" }));
        check("host_reject_user_override", Reject(host with { User="other", SshTarget="user@demo.example.invalid" }));
        check("host_reject_invalid_port", Reject(host with { Port=0 }) && Reject(host with { Port=65536 }));
        check("host_reject_invalid_expected_name", Reject(host with { ExpectedComputerName="remote\n" }));
        check("host_reject_invalid_source", Reject(host with { SessionSource="../local" }));
        check("host_reject_invalid_versions", Reject(host with { AllowedDesktopVersions=["20.3155.2\n"] }));
        check("host_empty_pin_readonly_profile", !Reject(host with { ExpectedComputerName=null }));
        var args = HostProfiles.BuildSshArguments(host with { User="developer", Port=2222 }, "fixed-command");
        check("host_ssh_end_of_options", args.TakeLast(3).SequenceEqual(["--", "developer@" + host.SshTarget, "fixed-command"]));
        check("host_ssh_security_options", new[] { "StrictHostKeyChecking=yes", "ClearAllForwardings=yes",
            "ForwardAgent=no", "ForwardX11=no", "BatchMode=yes", "ConnectTimeout=10",
            "ServerAliveInterval=10", "ServerAliveCountMax=2" }.All(args.Contains));
        check("host_ssh_explicit_port", args.Skip(args.Count-5).Take(2).SequenceEqual(["-p","2222"]));

        var status = Status;
        check("ts_tailnet_and_self", status.TailnetName == "Example Tailnet" && status.SelfHostName == "observer" &&
            status.MagicDnsSuffix == "example.invalid");
        check("ts_peer_filter_and_order", status.Peers.Select(peer => peer.HostName).SequenceEqual(
            ["Workstation-A","GPU-Node-B","Spare-Node","Build-Node","Test-Tablet"]));
        check("ts_direct_ipv4_dns", status.Peers[0] is { IsDirect:true, Online:true, Active:true, Ipv4:"100.0.2.10",
            DnsName:"workstation-a.example.invalid", LastSeen:not null });
        check("ts_derp_relay", status.Peers[1] is { IsDirect:false, Online:true, ConnectionLabel:"中继 demo" });
        check("ts_stopped_no_stale_peers", TailscaleDiscovery.ParseStatusJson(Fixture.Replace("Running", "Stopped")).Peers.Count == 0);
        check("ts_needs_login", TailscaleDiscovery.ParseStatusJson("""{"BackendState":"NeedsLogin","Peer":null}""").StateLabel == "请登录 Tailscale");
        check("ts_malformed_json", TailscaleDiscovery.ParseStatusJson("{").Error == "invalid_json");
        check("ts_missing_executable_state", TailscaleStatus.Unavailable("not_installed").StateLabel == "未安装 Tailscale");
        check("ts_timeout_state", TailscaleStatus.Unavailable("timeout").StateLabel.Contains("超时"));

        const string config = """
            User globaluser
            Host Dev-Box secondary
               HostName = workstation-a.example.invalid
               User developer
               Port=2222  # lab port
            Host relay*
               User wildcard
            Host !excluded also-ignored
               Port=44
            Host a?b
               Port=33
            Match all
               User ignored
            Host node-only
            """;
        var aliases = SshConfigParser.Parse(config);
        check("host_ssh_config_literals", aliases.Select(h => h.Alias).SequenceEqual(["Dev-Box", "secondary", "node-only"]));
        check("host_ssh_config_user_and_port", aliases[0] is { User:"developer", Port:2222 });
        check("host_ssh_config_match_ignored", aliases[2] is { User:null, Port:null });
        var correlated = SshConfigParser.ToProfiles(aliases, status);
        check("host_ssh_config_tailscale_correlation", correlated[0] is { Id:"dev-box", SshTarget:"Dev-Box",
            Transport:"tailscale", ExpectedComputerName:null });
        check("host_selector_default_and_target", profiles.Resolve(null) == host &&
            profiles.Resolve(host.SshTarget) == host && profiles.Resolve("unknown") is null);
        var sameTarget = profiles.With([host, host with { Id="second-profile", User="another-user" }], host.Id);
        bool ambiguous = false;
        try { sameTarget.Resolve(host.SshTarget); }
        catch (ArgumentException) { ambiguous = true; }
        check("host_selector_ambiguous_target", ambiguous && sameTarget.Resolve("second-profile")?.User == "another-user");
        var folder = Path.Combine(Path.GetTempPath(), "claude-host-check-" + Guid.NewGuid().ToString("N"));
        try
        {
            var path = Path.Combine(folder,"hosts.json");
            profiles.With(profiles.Hosts, "gpu-node-b").Save(path);
            var loaded = await HostProfiles.LoadAsync(path);
            check("host_profiles_roundtrip", loaded.Hosts.Count == 2 &&
                loaded.Resolve(null)?.Id == "gpu-node-b" && loaded.Resolve(host.SshTarget)?.DisplayName == host.DisplayName);
            loaded.With([], null).Save();
            check("host_profiles_atomic_empty_roundtrip", (await HostProfiles.LoadAsync(path)).Resolve(null) is null &&
                Directory.EnumerateFiles(folder).Count() == 1);
        }
        finally { if (Directory.Exists(folder)) Directory.Delete(folder, recursive:true); }

        int starts = TailscaleDiscovery.ProcessStarts;
        var empty = new HostManagerDialog(new HostProfiles(), Doctor, () => Task.FromResult(status), status);
        empty.Show();
        await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
        check("host_dialog_empty_guidance", empty.HostListHint.Text.Contains("第一台") && empty.Configured.Items.Count == 0);
        empty.Close();

        var dialog = SampleDialog();
        dialog.Show();
        await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
        check("host_dialog_layout", dialog.Fields.Columns == 2 && dialog.Configured.Items.Count == 2 &&
            dialog.Peers.Items.Count == 3 && dialog.DoctorCards.Children.Count == 6 && FitsViewport(dialog.DetailCard, dialog.ManagerScroll));
        void DropDownKey(Key key)
        {
            var view = PresentationSource.FromVisual(dialog)!;
            dialog.Source.RaiseEvent(new KeyEventArgs(Keyboard.PrimaryDevice, view, Environment.TickCount, key)
                { RoutedEvent = Keyboard.KeyDownEvent });
        }
        dialog.Source.Focus();
        DropDownKey(Key.F4);
        bool opened = dialog.Source.IsDropDownOpen;
        DropDownKey(Key.Escape);
        check("host_dialog_keyboard_dropdown", opened && !dialog.Source.IsDropDownOpen && dialog.IsVisible);
        dialog.Width = 420;
        await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
        check("host_dialog_narrow_layout", Grid.GetRow(dialog.DetailColumn) == 1 && dialog.Fields.Columns == 1 &&
            dialog.ManagerScroll.ScrollableHeight > 0 && dialog.ManagerScroll.ScrollableWidth == 0);
        await dialog.DoctorAsync();
        check("host_dialog_readonly_doctor", dialog.Feedback.Text.Contains("只读体检完成") && dialog.DoctorCards.Children.Count == 6);
        string CardValue(int index) => ((TextBlock)((StackPanel)((Border)dialog.DoctorCards.Children[index]).Child).Children[1]).Text;
        var unpinned = host with { ExpectedComputerName=null };
        dialog.SetDoctorResult(unpinned, SampleReport(unpinned) with { ComputerName="WORKSTATION-A" });
        check("host_dialog_unpinned_distinct_from_mismatch", CardValue(0).Contains("未绑定计算机名") && dialog.Repair.Text.Contains("只读"));
        dialog.SetDoctorResult(host, new(Error:"host", ActualHost:"GPU-NODE-B"));
        check("host_dialog_wrong_host_not_unavailable", CardValue(0).Contains("GPU-NODE-B") &&
            CardValue(0).Contains("计算机名不符") && CardValue(4)=="未核验" && CardValue(5)=="未核验");
        dialog.SetDoctorResult(host, SampleReport(host) with { DesktopVersions=["1.0.1"], AllowedVersionMatch=false });
        check("host_dialog_version_protection", dialog.Repair.Text.Contains("当前版本未获授权"));
        dialog.SetDoctorResult(host, new(Error:"host_key"));
        check("host_dialog_host_key_repair", dialog.Repair.Text.Contains("指纹"));
        await dialog.RefreshAsync();
        check("ts_dialog_refresh_isolated", TailscaleDiscovery.ProcessStarts == starts && dialog.Peers.Items.Count == 3 &&
            dialog.Profiles.Status?.TailnetName == "Example Tailnet");
        static void Click(Button button) => button.RaiseEvent(new RoutedEventArgs(Button.ClickEvent, button));
        dialog.Peers.SelectedIndex = 2;
        Click(dialog.AddPeerButton);
        check("ts_dialog_prefills_peer", dialog.ProfileName.Text == "Spare-Node" &&
            dialog.Target.Text == "spare-node.example.invalid" && dialog.ExpectedHost.Text == "Spare-Node" &&
            dialog.ProfileTransport.SelectedValue as string == "tailscale");
        dialog.Target.Text = "-oProxyCommand=invalid";
        Click(dialog.SaveButton);
        check("host_dialog_refuses_invalid_save", dialog.Profiles.Hosts.Count == 2 && !dialog.Changed);
        dialog.Target.Text = "spare-node.example.invalid";
        Click(dialog.SaveButton);
        check("host_dialog_save", dialog.Profiles.Hosts.Count == 3 && dialog.Changed);
        Click(dialog.DefaultButton);
        check("host_dialog_default_selection", dialog.Profiles.Resolve(null)?.Id == "spare-node");
        Click(dialog.DeleteButton);
        check("host_dialog_delete_reconciles_default", dialog.Profiles.Hosts.Count == 2 &&
            dialog.Profiles.DefaultHostId == host.Id);
        dialog.Configured.SelectedIndex = 1;
        Click(dialog.ConnectButton);
        check("host_dialog_connect_selection", dialog.SelectedHost?.Id == "gpu-node-b" && !dialog.IsVisible);
        var delayed = new TaskCompletionSource<HostDoctorReport>(TaskCreationOptions.RunContinuationsAsynchronously);
        var guarded = new HostManagerDialog(profiles, _ => delayed.Task, () => Task.FromResult(status), status);
        var waiting = guarded.DoctorAsync();
        guarded.Configured.SelectedIndex = 1;
        delayed.SetResult(SampleReport(host));
        await waiting;
        check("host_dialog_drops_stale_doctor", guarded.DoctorCards.Children.Count == 0 &&
            guarded.ProfileName.Text == "GPU-Node-B" && guarded.DoctorButton.IsEnabled);
        guarded.Close();

        var apply = new HostManagerDialog(new HostProfiles([unpinned]), Doctor, () => Task.FromResult(status), status);
        var report = SampleReport(unpinned) with { ComputerName="WORKSTATION-A", RunningVersion="20.9999.0", AllowedVersionMatch=false };
        apply.SetDoctorResult(unpinned, report);
        bool offered = apply.ApplyDoctorButton.Visibility == Visibility.Visible;
        apply.Target.Text = "changed.example.invalid";
        Click(apply.ApplyDoctorButton);
        bool invalidated = apply.ApplyDoctorButton.Visibility == Visibility.Collapsed && !apply.Changed;
        apply.Target.Text = unpinned.SshTarget;
        apply.SetDoctorResult(unpinned, report);
        Click(apply.ApplyDoctorButton);
        string[] expected = ["20.3155.2","20.10192.1","20.9999.0"];
        check("host_dialog_apply_doctor", offered && invalidated && apply.Changed &&
            apply.ExpectedHost.Text == report.ComputerName && apply.Versions.Text == string.Join(", ", expected) &&
            apply.Profiles.Resolve(host.Id) is { } updated && updated.ExpectedComputerName == report.ComputerName &&
            updated.EffectiveVersions.SequenceEqual(expected) && apply.ApplyDoctorButton.Visibility == Visibility.Collapsed &&
            apply.Feedback.Text == "已自动应用体检结果并保存。");
        apply.Close();
    }

    static bool FitsViewport(FrameworkElement element, ScrollViewer viewport)
    {
        Point origin = element.TranslatePoint(new Point(0, 0), viewport);
        return origin.X >= 0 && origin.Y >= 0 && origin.X + element.ActualWidth <= viewport.ActualWidth + 1 &&
            origin.Y + element.ActualHeight <= viewport.ActualHeight + 1;
    }
}
