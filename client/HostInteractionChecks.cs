using System.IO;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Threading;

namespace ClaudeTailDesk;

public partial class MainWindow
{
    async Task CheckClientDataPaths()
    {
        phase="client_data_paths";
        const string variable="CLAUDE_TAILDESK_DATA_DIR";
        string? saved=Environment.GetEnvironmentVariable(variable);
        string fallback=Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),"ClaudeTailDesk");
        var temp=Directory.CreateTempSubdirectory("taildesk-");
        string root=Path.Combine(temp.FullName,"client data");
        bool Uses(string directory)=>HostProfiles.DefaultPath==Path.Combine(directory,"hosts.json")&&
            ViewPreferences.DefaultPath==Path.Combine(directory,"view.json")&&
            ClientDataPaths.BrowserFolder==Path.Combine(directory,"WebView2");
        try
        {
            Environment.SetEnvironmentVariable(variable,null);
            Expect("host_data_default",Uses(fallback));
            foreach(var bad in new[]{"","  ","relative",@".\data",root[..2]+"relative",root+"\n",root+"\u007f",root+"*"})
            {
                Environment.SetEnvironmentVariable(variable,bad);
                Expect("host_data_invalid_override",Uses(fallback));
            }
            Environment.SetEnvironmentVariable(variable,root);
            Expect("host_data_override",Uses(root)&&!Directory.Exists(root));
            var defaults=new HostProfiles(profiles.Hosts);
            defaults.Save();
            Expect("host_data_roundtrip",File.Exists(Path.Combine(root,"hosts.json"))&&
                ViewPreferences.Load().SetFont(19)&&File.Exists(Path.Combine(root,"view.json"))&&
                ViewPreferences.Load().FontSize==19&&Uses(root));

            string other=Path.Combine(temp.FullName,"explicit.json");
            profiles.With([],null).Save(other);
            var (path,_)=HostOptions(["--hosts-file",other]);
            Expect("host_data_explicit_file",path==other&&HostOptions(["--hosts-file="+other]).Path==other&&
                (await HostProfiles.LoadAsync(path)).Hosts.Count==0&&(await HostProfiles.LoadAsync()).Hosts.Count==defaults.Hosts.Count&&
                Uses(root));

            // Exercise both an ancestor and the final entries without requiring symlink privileges.
            foreach(string link in new[]{temp.FullName,root,HostProfiles.DefaultPath,ViewPreferences.DefaultPath,ClientDataPaths.BrowserFolder})
            {
                FileAttributes Probe(string entry)
                {
                    if(entry.StartsWith(link+Path.DirectorySeparatorChar,StringComparison.OrdinalIgnoreCase))
                        throw new InvalidOperationException("Probed through a reparse point");
                    if(entry==link)return FileAttributes.ReparsePoint|
                        (entry.EndsWith(".json")?FileAttributes.Normal:FileAttributes.Directory);
                    return File.GetAttributes(entry);
                }
                Expect("host_data_reparse_guard",ClientDataPaths.Resolve(root,Probe)==fallback);
            }
        }
        finally
        {
            Environment.SetEnvironmentVariable(variable,saved);
            temp.Delete(recursive:true);
        }
    }

    MenuItem[] SourceEntries()=>BuildHostMenu().Items.OfType<MenuItem>().Where(i=>i.Tag is string).ToArray();

    async Task CheckSourceSwitch()
    {
        phase="host_source_switch";
        var saved=profiles;
        fakeList=null;
        await InitializeHosts(["--host","temporary.example.invalid"]);
        var host=ActiveHost!;
        Expect("host_source_ephemeral",ephemeralHostIds.Contains(host.Id)&&observedSources.Count==0&&
            SavedHosts(profiles).Hosts.SequenceEqual(saved.Hosts)&&profiles.DefaultHostId==saved.DefaultHostId);
        await Run("auto",()=>Refresh());
        var entries=SourceEntries();
        var wire=JsonSerializer.Deserialize<Reply>(
            """{"sources":{"claude-3p":{"exists":true,"count":19},"claude-official":{"exists":false,"count":0}}}""",
            new JsonSerializerOptions(JsonSerializerDefaults.Web))!;
        Expect("host_source_summary_json",wire.Sources["claude-3p"]==new HostSourceInfo(true,19)&&
            wire.Sources["claude-official"]==new HostSourceInfo(false,0));
        Expect("host_source_quick_menu",entries.Length==3&&entries.All(i=>i.IsEnabled)&&
            entries[0] is {Tag:"auto",IsChecked:true,Header:"自动检测（当前：第三方 Code）"}&&
            entries[1] is {Tag:"claude-3p",IsChecked:false,Header:"第三方 Code（10 条）"}&&
            entries[2] is {Tag:"claude-official",IsChecked:false,Header:"官方 Code（3 条）"}&&
            new[]{Network.ToolTip,HostSwitcher.ToolTip}.All(t=>t is string hint&&
                hint.Contains("第三方 Code：10 条")&&hint.Contains("官方 Code：3 条")&&hint.Contains("一键切换")));
        await InspectSession(all[0]);
        await OpenHtml(DemoHtml);
        var proxy=webServer;
        var url=webHost.CurrentUrl;
        var original=bucket;
        var item=chosen!;
        var epoch=hostGeneration;
        int calls=simulatedCalls.Count;
        ChangeDraft(Example);
        bool Guarded()=>alert.Contains("草稿")&&ActiveHost==host&&selectedSource=="claude-3p"&&
            hostGeneration==epoch&&chosen==item&&profiles.Resolve(host.Id)==host&&bucket==original;
        await SwitchSessionSource("claude-official");
        bool local=Guarded()&&LocalText()==Example&&drafts[item.Id]==Example&&staged.Count==0;
        ShowAlert("");
        ChangeDraft("");
        staged[item.Id]=Example;
        await SwitchSessionSource("claude-official");
        Expect("host_source_switch_draft_guard",local&&Guarded()&&drafts.Count==0&&staged[item.Id]==Example);
        ShowAlert("");
        ChangeDraft(Example);
        var snapshot=window=SimulatedWindow();
        entries[1].RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent));
        var pinned=host with{SessionSource="claude-3p"};
        Expect("host_source_auto_lock_preserves_draft",ActiveHost==pinned&&profiles.Resolve(host.Id)==pinned&&
            !hostDrafts.ContainsKey(Endpoint(host))&&hostDrafts[Endpoint(pinned)]==original&&bucket==original&&
            LocalText()==Example&&drafts[item.Id]==Example&&staged[item.Id]==Example&&hostGeneration==epoch&&
            selectedSource=="claude-3p"&&connected&&window==snapshot&&chosen==item&&turns.Count>0&&
            url!=null&&webHost.CurrentUrl==url&&webServer==proxy&&simulatedCalls.Count==calls);
        ChangeDraft("");staged.Clear();
        await SwitchSessionSource("invalid");
        await SwitchSessionSource("claude-3p");
        Expect("host_source_noop",ActiveHost==pinned&&hostGeneration==epoch&&simulatedCalls.Count==calls);
        await SwitchSessionSource("claude-official");
        var official=host with{SessionSource="claude-official"};
        bool switched=ActiveHost==official&&profiles.Resolve(host.Id)==official&&selectedSource=="claude-official"&&
            hostGeneration==epoch+1&&!hostDrafts.ContainsKey(Endpoint(pinned))&&connected&&all.Count==3&&
            window==null&&chosen==null&&turns.Count==0&&webServer!=proxy&&proxy.LoopPrefix==null&&
            webHost.CurrentUrl==null&&WebAddress.Text==""&&filePath==""&&FilePreview.Child==null&&rootHash==""&&
            Network.Text.StartsWith("官方 Code")&&HostSwitcher.ToolTip.ToString()!.Contains("官方 Code")&&
            SourceEntries()[2].IsChecked;
        Expect("model_source_official",availableModels.SequenceEqual(DemoModels("claude-official"))&&
            all.All(s=>availableModels.Any(m=>m.Id==s.Model)));
        // An old, empty auto route must not pin the next list to the previous edition.
        hostDrafts[Endpoint(host)]=new(){Source="claude-official"};
        await SwitchSessionSource("auto");
        Expect("model_source_auto",availableModels.SequenceEqual(DemoModels("claude-3p")));
        Expect("host_source_quick_switch",switched&&ActiveHost==host&&profiles.Resolve(host.Id)==host&&
            profiles.DefaultHostId==saved.DefaultHostId&&profiles.Hosts.Take(saved.Hosts.Count).SequenceEqual(saved.Hosts)&&
            !hostDrafts.ContainsKey(Endpoint(official))&&hostGeneration==epoch+2&&selectedSource=="claude-3p"&&
            connected&&all.Count==10&&Network.Text.StartsWith("第三方 Code")&&HostNameLabel.Text==host.DisplayName&&
            HostSwitcher.ToolTip.ToString()!.Contains("第三方 Code")&&SourceEntries()[0].IsChecked&&
            simulatedCalls.Skip(calls).SequenceEqual(["list","list"]));
        profiles=saved;
        ephemeralHostIds.Remove(host.Id);
        hostDrafts.Remove(Endpoint(host));
    }

    async Task CheckHostIsolation()
    {
        await CheckClientDataPaths();
        phase="host_switch";
        var first=profiles.Hosts[0];
        var second=profiles.Hosts[1];
        var item=chosen!;
        var id=item.Id;
        int epoch=hostGeneration;
        var menu=BuildHostMenu();
        Expect("host_quick_menu",menu.Items.Count==9&&menu.Items[0] is MenuItem {IsChecked:true,IsEnabled:true}&&
            menu.Items[1] is MenuItem {IsChecked:false,IsEnabled:true}&&menu.Items[2] is Separator&&
            menu.Items[4] is MenuItem {Tag:"claude-3p",IsChecked:true}&&menu.Items[6] is Separator&&
            menu.Items[7] is MenuItem {Header:"管理主机与 Tailscale…",IsEnabled:true}&&
            menu.Items[8] is MenuItem {Header:"一键体检当前主机",IsEnabled:true});
        Expect("host_header_identity",HostNameLabel.Text==first.DisplayName&&TransportBadge.Text.Contains("直连")&&
            Network.Text.Contains("第三方 Code")&&Title==first.DisplayName+" · Claude 会话 2.1");
        Expect("host_switch_initial_draft",LocalText()==Example&&drafts[id]==Example&&staged[id]==Example);
        bool Refused()=>!BindHost(second)&&ActiveHost==first&&hostGeneration==epoch&&chosen==item&&LocalText()==Example;
        locking=true;Toggle();
        Expect("host_switch_send_blocked",!HostSwitcher.IsEnabled&&Refused());
        await SwitchSessionSource("claude-official");
        Expect("host_source_switch_blocked_during_send",SourceEntries().Count(i=>!i.IsEnabled)==3&&
            ToastText.Text=="请先核实当前主机的操作结果。"&&Refused()&&selectedSource=="claude-3p");
        locking=false;
        pendingTexts[id]=Example;
        Expect("host_switch_pending_blocked",Refused());
        pendingTexts.Clear();
        attempts[id]=MockAttempt;
        Expect("host_switch_attempt_blocked",Refused());
        ShowDelivery(id,"conflict");
        Expect("host_switch_active_conflict_blocked",blocked.Contains(id)&&Refused());
        attempts.Clear();
        Expect("host_historical_conflict_session_only",blocked.Contains(id)&&!HostSwitchBlocked);
        ShowDelivery(id,"none");
        window=SimulatedWindow();window.Logon=true;
        Expect("host_switch_lock_screen_blocked",Refused());
        window.Logon=false;
        stageUnknown.Add(id);
        Expect("host_switch_unknown_draft_blocked",Refused());
        stageUnknown.Clear();
        Toggle();
        var slow=new TaskCompletionSource<JsonElement>(TaskCreationOptions.RunContinuationsAsynchronously);
        await OpenHtml(DemoHtml);
        var oldUrl=webHost.CurrentUrl!;
        var proxy=webServer;
        delayedWorkspace=(op,_)=>op=="fs_read"?slow.Task:null;
        var oldFile=ShowFile("first-only.md");
        delayedList=new(TaskCreationOptions.RunContinuationsAsynchronously);
        var oldList=Run("A",()=>Refresh());
        Expect("host_delayed_reads_started",!oldFile.IsCompleted&&!oldList.IsCompleted&&busy&&oldUrl!=null);
        var response=delayedList;
        delayedList=null;delayedWorkspace=null;
        window=SimulatedWindow();
        var snapshot=window;
        Expect("host_switch_atomic_generation",BindHost(second)&&hostGeneration==epoch+1&&!IsCurrentHost(epoch)&&
            !busy&&!connected&&window==null&&chosen==null&&all.Count==0&&Sidebar.Items.Count==0&&turns.Count==0);
        Expect("model_host_reset",availableModels.Count==0&&!ModelPicker.IsVisible);
        Expect("host_switch_workspace_reset",!ReferenceEquals(webServer,proxy)&&proxy.LoopPrefix==null&&
            webServer.LoopPrefix==null&&WebAddress.Text==""&&webHost.CurrentUrl==null&&filePath==""&&
            FilePreview.Child==null&&directories.Count==0&&GitBranch.Text==""&&rootHash=="");
        Expect("host_draft_bucket_empty",drafts.Count==0&&staged.Count==0&&LocalText()==""&&!Draft.CanUndo&&HasUnsaved);
        await Run("B",()=>Refresh());
        await InspectSession(all.Single(s=>s.Id==id));
        Expect("model_host_reload",availableModels.SequenceEqual(DemoModels("claude-official"))&&
            !availableModels.Any(m=>m.Id=="custom-model-alpha"));
        Expect("host_same_session_isolated",Listed&&Draft.Text==""&&!Draft.CanUndo&&
            !staged.ContainsKey(id)&&!SubmitOriginal.IsEnabled&&window==null&&HostName==second.DisplayName&&
            SourceLabel=="官方 Code"&&TransportBadge.Text.Contains("中继")&&!Title.Contains(first.DisplayName));
        ChangeDraft("draft B");
        await OpenHtml(DemoHtml);
        var url=webHost.CurrentUrl;
        Expect("host_proxy_capability_rotated",url!=null&&url!=oldUrl&&WebAddress.Text==HostName+" / "+DemoHtml&&
            !WebPreviewPolicy.IsAllowedNavigationUrl(oldUrl!,webServer.LoopPrefix)&&
            await webServer.PreflightAsync(oldUrl!)=="invalid_path");
        slow.SetResult(JsonSerializer.SerializeToElement(new{kind="text",content="old"}));
        response.SetResult(new Reply{Error="host"});
        await Task.WhenAll(oldList,oldFile);
        Expect("host_stale_callbacks_discarded",connected&&Listed&&all.Count>0&&chosen?.Id==id&&LocalText()=="draft B"&&
            !ReferenceEquals(snapshot,window)&&filePath==""&&FilePreview.Child==null&&webHost.CurrentUrl==url&&networkFailure=="");
        await SwitchHost(first);
        await InspectSession(all.Single(s=>s.Id==id));
        Expect("host_draft_bucket_restores_only_owner",LocalText()==Example&&!Draft.CanUndo&&staged[id]==Example&&
            window==null&&!SubmitOriginal.IsEnabled);
        var unpinned=second with{ExpectedComputerName=null};
        await SwitchHost(unpinned);
        await InspectSession(all.Single(s=>s.Id==id));
        int start=simulatedCalls.Count;
        Press(Check);
        var actions=BuildModelMenu().Items.OfType<MenuItem>().ToArray();
        Expect("model_unpinned_guidance",actions[^1] is {IsEnabled:true,Header:"管理主机与 Tailscale…"}&&
            actions[^2] is {IsEnabled:true,Tag:"quick_trust",Header:"一键启用此电脑操作…"}&&
            actions.Where(i=>i.Tag is ModelOption).All(i=>!i.IsEnabled));
        Expect("host_unpinned_read_only",connected&&pageOk&&LocalText()=="draft B"&&WriteProtection=="host_unpinned"&&
            !CanControl(chosen!)&&window==null&&simulatedCalls.Skip(start).SequenceEqual(["list","read"])&&
            (await Request(new{action="check"})).Error=="host_unpinned");
        var originalProfiles=profiles;
        start=simulatedCalls.Count;
        decisions.Enqueue("cancel");
        actions[^2].RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent));
        Expect("host_quick_trust_cancel",decisions.Count==0&&ReferenceEquals(profiles,originalProfiles)&&
            ActiveHost==unpinned&&CanQuickTrustHost&&EnableHost.IsVisible&&EnableHost.IsEnabled&&
            simulatedCalls.Count==start&&LocalText()=="draft B"&&WriteProtection=="host_unpinned");
        await SwitchHost(unpinned with{AllowedDesktopVersions=["1.2.3"]});
        await InspectSession(all.Single(s=>s.Id==id));
        var observed=bucket.ObservedHost;
        var previousApi=api;
        start=simulatedCalls.Count;
        decisions.Enqueue("trust_host");
        Press(EnableHost);
        Expect("host_quick_trust_confirm",decisions.Count==0&&simulatedCalls.Skip(start).SequenceEqual(["list"])&&
            ActiveHost!.ExpectedComputerName==observed&&ActiveHost.AllowedDesktopVersions!.SequenceEqual(["1.2.3",actualVersion])&&
            profiles.Resolve(second.Id)==ActiveHost&&!ReferenceEquals(previousApi,api)&&WriteProtection==null&&
            !CanQuickTrustHost&&EnableHost.Visibility==Visibility.Collapsed&&LocalText()=="draft B"&&
            !BuildModelMenu().Items.OfType<MenuItem>().Any(m=>Equals(m.Tag,"quick_trust")));
        profiles=originalProfiles;
        await SwitchHost(second with{AllowedDesktopVersions=["1.2.3"]});
        await InspectSession(all.Single(s=>s.Id==id));
        var modelRows=BuildModelMenu().Items.OfType<MenuItem>().ToArray();
        Expect("model_version_guidance",CanQuickTrustHost&&EnableHost.IsVisible&&
            modelRows[^1] is {IsEnabled:true,Header:"管理主机与 Tailscale…"}&&modelRows[^2] is {IsEnabled:true,Tag:"quick_trust"}&&
            modelRows.Any(i=>!i.IsEnabled&&i.Header.ToString()!.Contains("版本只读"))&&
            modelRows.Where(i=>i.Tag is ModelOption).All(i=>!i.IsEnabled));
        Expect("host_version_read_only",WriteProtection=="version_unsupported"&&Network.Text.Contains("版本只读")&&
            RemoteInfo.Text.Contains(HostProfile.DefaultDesktopVersion)&&!CanControl(chosen!)&&
            (await Request(new{action="draft"})).Error=="version_unsupported");
        Expect("host_identity_disagreement",!ApplyListIdentity(new(){Host="different",Source=selectedSource,SourcePath=selectedSource}));
        var auto=second with{SessionSource="auto",AllowedDesktopVersions=["32.1"]};
        Expect("host_auto_concrete_source",BindHost(auto)&&ApplyListIdentity(new(){
            Host=auto.ExpectedComputerName!,Source="claude-official",SourcePath="claude-official",
            RunningVersion="32.1",AllowedVersionMatch=true})&&selectedSource=="claude-official"&&WriteProtection==null&&
            !ApplyListIdentity(new(){Host=auto.ExpectedComputerName!,Source="claude-3p",SourcePath="claude-3p"}));
        using var doc=JsonDocument.Parse(Connection.Encode(auto,selectedSource,new{action="prepare",expectedHost="other",sessionSource="../",allowedVersions=new[]{"0.0"}}));
        var envelope=doc.RootElement;
        Expect("host_profile_overrides_request",envelope.GetProperty("expectedHost").GetString()==auto.ExpectedComputerName&&
            envelope.GetProperty("sessionSource").GetString()==selectedSource&&envelope.GetProperty("allowedVersions")[0].GetString()=="32.1");
        var p=new ViewPreferences(hostId:first.Id);
        p.TogglePin(id);p.SetNodeCollapsed(id,true);
        p.BindHost(second.Id);
        bool privateKeys=!p.IsPinned(id)&&p.NodeCollapsed(id)==null;
        p.SetNodeCollapsed(id,false);
        p.BindHost(first.Id);
        Expect("host_preferences_scoped",privateKeys&&p.IsPinned(id)&&p.NodeCollapsed(id)==true);
        Expect("host_cli_options",HostOptions(["--host",second.Id,"--hosts-file=example.json"]).Selector==second.Id&&
            HostOptions(["--host="+first.SshTarget]).Selector==first.SshTarget);
        foreach(string[] bad in new string[][]{["--host"],["--host","--help"],["--host=-p1"],["--host","x","--host","y"]}){
            bool rejected=false;
            try{HostOptions(bad);}catch(ArgumentException){rejected=true;}
            Expect("host_cli_invalid_never_falls_back",rejected);
        }
        var confirm=new ActionDialog("send",item,Example,host:HostName,context:HostContext);
        Expect("host_confirmation_identifies_active_source",confirm.Project.Text.Contains(second.DisplayName)&&
            confirm.Project.Text.Contains("官方 Code")&&confirm.Project.Text.Contains("Tailscale")&&confirm.No.IsDefault);
        confirm.Close();
        await CheckSourceSwitch();
        await SwitchHost(null);
        Expect("host_first_run_guidance",Title=="Claude TailDesk · 跨机工作台 2.1"&&HostName=="Claude TailDesk"&&AddFirstHost.IsVisible&&
            EmptyTitle.Text.Contains("第一台")&&!RefreshButton.IsEnabled&&HostSwitcher.IsEnabled);
        SetInspector(false);collapsed=false;
        await SwitchHost(first with{DisplayName=new string('测',48)});
        Width=740;Height=530;
        await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
        LayoutWindow();UpdateLayout();
        Expect("host_narrow_header_no_overlap",Rail.IsVisible&&HostNameLabel.Text.Length==48&&
            FitsWithin(Rail,HostSwitcher,RefreshButton,Search,Network,Sidebar,Help)&&
            FitsWithin(HostSwitcher,HostNameLabel,TransportBadge,NetDot));
    }
}
