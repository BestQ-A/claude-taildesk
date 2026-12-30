using System.IO;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;

namespace ClaudeTailDesk;

public partial class MainWindow
{
    HostProfiles profiles=new();
    HostProfile? ActiveHost { get; set; }
    int hostGeneration;
    bool loadingHosts=true,invalidHostFile;
    string selectedSource="auto", actualVersion="";
    bool versionAllowed;
    string HostName=>ActiveHost?.DisplayName??"Claude TailDesk";
    string SourceLabel=>HostProfile.SourceName(selectedSource);
    string HostContext=>TransportLabel(ActiveHost)+" · "+SourceLabel;

    // Reusing an ID for a new endpoint must not transplant a previous draft.
    sealed record Route(string Id,string Destination,int? Port,string Source);
    sealed class DraftBucket
    {
        public readonly Dictionary<string,string> Local=new(),Staged=new();
        public string? ObservedHost,Source;
    }
    readonly Dictionary<Route,DraftBucket> hostDrafts=new();
    DraftBucket bucket=new();
    Dictionary<string,string> drafts=>bucket.Local;
    Dictionary<string,string> staged=>bucket.Staged;
    int LocalDraftCount=>hostDrafts.Values.Sum(d=>d.Local.Count);
    int RemoteDraftCount=>hostDrafts.Values.Sum(d=>d.Staged.Count);
    static Route Endpoint(HostProfile host)=>new(host.Id,host.Destination,host.Port,host.SessionSource);
    bool IsCurrentHost(int generation)=>!closed&&generation==Volatile.Read(ref hostGeneration);
    bool HostSwitchBlocked=>invalidHostFile||loadingHosts||closed||locking||modal||pendingTexts.Count!=0||
        attempts.Count!=0||waitingSince.Count!=0||stageUnknown.Count!=0||
        // A historical conflict blocks that session. Current conflicts still own an attempt or pending text.
        lastDelivery.ContainsValue("pending")||
        (window is {Logon:true,Blank:false}&&staged.Count>0);
    bool VersionAllowed(string version)=>ActiveHost?.EffectiveVersions.Contains(version,StringComparer.Ordinal)==true;
    string? WriteProtection=>string.IsNullOrEmpty(ActiveHost?.ExpectedComputerName)?"host_unpinned":
        selectedSource is not ("claude-3p" or "claude-official")?"invalid_source":
        !versionAllowed?"version_unsupported":null;

    static (string? Path,string? Selector) HostOptions(string[] args)
    {
        string? path=null,selector=null;
        for(int i=0;i<args.Length;i++){
            string arg=args[i];
            var pair=arg.Split('=',2);
            if(pair[0] is not ("--host" or "--hosts-file"))continue;
            string value=pair.Length==2?pair[1]:++i<args.Length?args[i]:"";
            if(string.IsNullOrWhiteSpace(value)||value.StartsWith('-'))throw new ArgumentException();
            if(pair[0]=="--host"&&selector==null&&HostProfile.IsTarget(value))selector=value;
            else if(pair[0]=="--hosts-file"&&path==null)path=Path.GetFullPath(value);
            else throw new ArgumentException();
        }
        return (path,selector);
    }

    async Task InitializeHosts(string[] args)
    {
        HostSwitcher.IsEnabled=RefreshButton.IsEnabled=false;
        var (path,selector)=HostOptions(args);
        profiles=offline||sample?HostModelChecks.Profiles:await HostProfiles.LoadAsync(path);
        if(closed)return;
        var host=profiles.Resolve(selector);
        if(selector!=null&&host==null){
            // Raw targets are read only. Never borrow the default host's identity or version policy.
            var id=HostProfile.NewId(selector,profiles.Hosts.Select(h=>h.Id));
            host=new HostProfile(id,selector[..Math.Min(48,selector.Length)],selector);
            profiles=profiles.With([..profiles.Hosts,host],profiles.DefaultHostId);
        }
        loadingHosts=false;
        BindHost(host);
        if(!testing&&profiles.Status==null&&profiles.Hosts.Any(h=>h.Transport=="tailscale"))
            _=RefreshTransport(hostGeneration);
    }

    async Task RefreshTransport(int generation)
    {
        var status=await TailscaleDiscovery.DiscoverAsync();
        if(!IsCurrentHost(generation)||modal)return;
        profiles=profiles with {Status=status};
        UpdateHostHeader();
    }

    void HostLoadFailed()
    {
        loadingHosts=false;
        BindHost(null);
        invalidHostFile=true;
        EmptyState("无法加载主机配置","请检查启动参数与 hosts.json 的格式、访问权限和默认主机。原文件已保留。");
        AddFirstHost.Visibility=Visibility.Collapsed;
        Status.Text="为防止连接错误，本次启动未选择主机。";
        HostSwitcher.IsEnabled=false;
    }

    string TransportLabel(HostProfile? host)
    {
        if(host==null)return "SSH · Tailscale";
        if(host.Transport!="tailscale")return host.TransportLabel;
        var peer=profiles.Status?.Peers.FirstOrDefault(p=>p.Matches(host.TailscaleDnsName)||
            p.Matches(host.TailscaleIp)||p.Matches(host.SshTarget.Split('@')[^1]));
        return peer==null?host.TransportLabel:"Tailscale · "+peer.ConnectionLabel;
    }

    void UpdateHostHeader()
    {
        HostNameLabel.Text=ActiveHost?.DisplayName??"添加远端主机";
        TransportBadge.Text=TransportLabel(ActiveHost);
        HostSwitcher.ToolTip=HostSwitchBlocked?"请先完成当前操作或核实远端结果。":$"{HostName} · {HostContext}\n切换主机、管理与只读体检";
        AutomationProperties.SetName(HostSwitcher,$"{HostName} · {HostContext} · 切换或管理主机");
        AutomationProperties.SetName(Sidebar,HostName+" 会话列表");
        if(ActiveHost==null)Network.Text="尚未配置主机";
        else if(connected){
            Network.Text=SourceLabel+" · "+(listingLive?$"{all.Count(s=>s.Online)} 条在线":"状态未知")+
                (!versionAllowed?" · 版本只读":WriteProtection!=null?" · 只读":"");
            Network.ToolTip=WriteProtection is string code?Error(code):HostContext;
        }else Network.Text=networkFailure!=""?"连接中断":"等待连接";
    }

    bool ApplyListIdentity(Reply reply)
    {
        // Bind auto exactly once. Later requests (including the independent workspace pipe)
        // must use that concrete source, even if another index gains more sessions.
        if(ActiveHost==null||string.IsNullOrWhiteSpace(reply.Host)||
           reply.Source is not ("claude-3p" or "claude-official")||reply.SourcePath!=reply.Source||
           selectedSource!="auto"&&reply.Source!=selectedSource||
           !string.IsNullOrEmpty(ActiveHost.ExpectedComputerName)&&
               !string.Equals(ActiveHost.ExpectedComputerName,reply.Host,StringComparison.OrdinalIgnoreCase)||
           bucket.ObservedHost!=null&&!string.Equals(bucket.ObservedHost,reply.Host,StringComparison.OrdinalIgnoreCase))
            return false;
        bucket.ObservedHost=reply.Host;
        selectedSource=bucket.Source=reply.Source;
        actualVersion=string.IsNullOrEmpty(reply.RunningVersion)?"（未检测到运行版本）":reply.RunningVersion;
        versionAllowed=reply.AllowedVersionMatch&&VersionAllowed(actualVersion);
        if(!versionAllowed||window!=null&&window.Version!=actualVersion)window=null;
        return true;
    }

    bool BindHost(HostProfile? host)
    {
        if(HostSwitchBlocked)return false;
        host?.Validate();
        Interlocked.Increment(ref hostGeneration);
        // Invalidate the old UI and loopback capability before any new network I/O.
        connected=busy=syncing=pageOk=listingLive=versionAllowed=false;
        window=null;chosen=null;tree=null;all=[];
        ActiveHost=host;
        bucket=new();
        if(host!=null){
            var route=Endpoint(host);
            if(!hostDrafts.TryGetValue(route,out var saved))hostDrafts.Add(route,saved=new());
            bucket=saved;
        }
        selectedSource=bucket.Source??host?.SessionSource??"auto";
        prefs.BindHost(host?.Id??"");
        lastListTick=nextSync=0;
        invalid=0;
        hasDeliverySnapshot=refreshAfterAppend=false;
        actualVersion=networkFailure=alert="";
        lastDelivery.Clear();blocked.Clear();retainedDrafts.Clear();thisRunReplies.Clear();
        cooldownRefreshes.Clear();
        ReviewPending.Visibility=Progress.Visibility=Toast.Visibility=Visibility.Collapsed;
        DeliveryInfo.Text=RemoteInfo.Text=ToastText.Text="";
        Status.ToolTip=Network.ToolTip=null;
        Summary.Text="Claude Desktop";
        NetDot.Fill=Ink("#94A09F");
        filtering=true;
        try{
            Sidebar.ItemsSource=null;
            AllTab.IsChecked=true;
            foreach(var input in new[]{Search,Query,FileFilter}){
                input.IsUndoEnabled=false;input.Clear();input.IsUndoEnabled=true;
            }
        }finally{filtering=false;}
        api.Dispose();
        api=new(host);
        RebindInspector(host);
        Home();
        ResetFiltersNow();
        UpdateHostHeader();
        return true;
    }

    async Task SwitchHost(HostProfile? host)
    {
        if(!BindHost(host)){Notify("请先核实当前主机的操作结果。");return;}
        if(host!=null)await Run($"正在连接 {HostName}…",()=>Refresh());
    }

    ContextMenu BuildHostMenu()
    {
        var menu=new ContextMenu{FontFamily=FontFamily,FontSize=13};
        foreach(var host in profiles.Hosts){
            var entry=new MenuItem{
                Header=new TextBlock{Text=$"{host.DisplayName}  ·  {TransportLabel(host)}",MaxWidth=370,TextWrapping=TextWrapping.Wrap},
                IsChecked=ActiveHost?.Id==host.Id,IsEnabled=!HostSwitchBlocked
            };
            entry.Click+=async (_,_)=>await SwitchHost(host);
            menu.Items.Add(entry);
        }
        if(profiles.Hosts.Count>0)menu.Items.Add(new Separator());
        var manage=new MenuItem{Header="管理主机与 Tailscale…",IsEnabled=!HostSwitchBlocked};
        manage.Click+=ManageClick;
        var doctor=new MenuItem{Header="一键体检当前主机",IsEnabled=ActiveHost!=null&&!HostSwitchBlocked};
        doctor.Click+=async (_,_)=>await ManageHosts(true);
        menu.Items.Add(manage);
        menu.Items.Add(doctor);
        return menu;
    }

    void HostMenuClick(object sender,RoutedEventArgs e)
    {
        if(HostSwitchBlocked)return;
        var menu=BuildHostMenu();
        menu.PlacementTarget=HostSwitcher;
        menu.Placement=PlacementMode.Bottom;
        menu.IsOpen=true;
    }

    async Task<HostDoctorReport> DiagnoseHost(HostProfile host)
    {
        if(offline||sample)return await HostModelChecks.Doctor(host);
        if(testing)throw new InvalidOperationException();
        using var probe=new Connection(host);
        return await probe.Doctor();
    }

    async void ManageClick(object sender,RoutedEventArgs e)=>await ManageHosts(false);
    async Task ManageHosts(bool doctor)
    {
        if(HostSwitchBlocked||invalidHostFile)return;
        var dialog=new HostManagerDialog(profiles,DiagnoseHost,
            offline||sample?()=>Task.FromResult(HostModelChecks.Status):null,profiles.Status,ActiveHost?.Id,doctor)
            {Owner=this};
        modal=true;
        try{dialog.ShowDialog();}
        finally{modal=false;}
        if(HostSwitchBlocked||closed)return;
        var next=dialog.Profiles;
        if(dialog.Changed){
            if(hostDrafts.Any(pair=>(pair.Value.Local.Count>0||pair.Value.Staged.Count>0)&&
                !next.Hosts.Any(h=>Endpoint(h)==pair.Key))){
                ShowAlert("该主机仍有草稿。请先保留或清空本机草稿、核实远端草稿，再删除主机或更改目标。配置未保存。");
                return;
            }
            try{if(!testing)next.Save();}
            catch(Exception ex) when(ex is IOException or UnauthorizedAccessException or ArgumentException){
                ShowAlert("主机配置未保存。请检查配置文件和目录的写入权限。");
                return;
            }
        }
        profiles=next;
        var host=dialog.SelectedHost??profiles.Hosts.FirstOrDefault(h=>h.Id==ActiveHost?.Id)??profiles.Resolve(null);
        if(dialog.SelectedHost!=null||host!=ActiveHost)await SwitchHost(host);
        else UpdateHostHeader();
    }
}
