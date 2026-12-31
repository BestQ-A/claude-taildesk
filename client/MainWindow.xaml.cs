using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;

namespace ClaudeTailDesk;

public partial class MainWindow : Window
{
    static readonly Version ClientVersion=typeof(MainWindow).Assembly.GetName().Version!;
    static string InstanceName=>@"Local\ClaudeTailDesk."+ClientVersion.ToString(2);
    string BaseTitle=>(ActiveHost==null?"Claude TailDesk · 跨机工作台 ":HostName+" · Claude 会话 ")+ClientVersion.ToString(2);

    [STAThread]
    public static int Main(string[] args)
    {
        if(args.Any(a=>a is "--check" or "--sample" or "--self-test"))return Open(args,null);
        // Only signal "show the existing window". Never pass a session, text or command
        // through the activation event. Keep earlier release lines independent.
        // Explicit host launches have their own activation scope. Never forward a CLI
        // selector into another instance that may have a confirmation pending.
        string instanceName=InstanceName;
        if(args.Length!=0)instanceName+="."+Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(
            System.Text.Encoding.UTF8.GetBytes(string.Join('\0',args))));
        using var signal=new EventWaitHandle(false,EventResetMode.AutoReset,instanceName+".Activate");
        using var instance=new Mutex(true,instanceName,out bool first);
        if(!first){signal.Set();return 0;}
        try{return Open(args,signal);}
        finally{instance.ReleaseMutex();}
    }
    static int Open(string[] args,EventWaitHandle? activation)
    {
        var app=new Application{ShutdownMode=ShutdownMode.OnMainWindowClose};
        var main=new MainWindow(args){activation=activation};
        int result=app.Run(main);
        return main.testing && (main.checks.GetValueOrDefault("result") as string)!="ok" ? 1 : result;
    }

    EventWaitHandle? activation;
    Connection api=new(null);
    readonly DispatcherTimer timer=new(){Interval=TimeSpan.FromSeconds(1)};
    readonly DispatcherTimer toastClock=new(){Interval=TimeSpan.FromSeconds(2.4)};
    readonly ViewPreferences prefs;
    readonly bool testing, sample, offline;
    List<Session> all=[];
    List<ModelOption> availableModels=[];
    bool showLocalHint;
    Dictionary<string,HostSourceInfo> observedSources=[];
    SessionTree? tree;
    Session? chosen;
    Reply? window;
    bool busy,filtering,active,locking,connected,pageOk,modal,loadingDraft,closed;
    bool collapsed,compact,syncing;
    string alert="",networkFailure="";
    long lastListTick,nextSync;
    long NowTick=>fakeTick??Environment.TickCount64;
    readonly Dictionary<string,(long snapshot,long fired)> cooldownRefreshes=new();
    bool refreshAfterAppend;
    DateTime lastListTime;
    int invalid;
    bool listingLive;

    internal static SolidColorBrush Ink(string hex)
    {
        var brush=new SolidColorBrush((Color)ColorConverter.ConvertFromString(hex));
        brush.Freeze();
        return brush;
    }
    static Visibility ShowIf(bool visible)=>visible?Visibility.Visible:Visibility.Collapsed;
    static readonly FontFamily IconFont=new("Segoe Fluent Icons, Segoe MDL2 Assets");

    public MainWindow(string[] args)
    {
        sample=args.Contains("--sample");
        offline=args.Contains("--self-test");
        testing=sample||offline||args.Contains("--check");
        if(offline)testPreferences=Path.Combine(Path.GetTempPath(),"Remote-tree-"+Guid.NewGuid().ToString("N")+".json");
        prefs=testing?new(testPreferences):ViewPreferences.Load();
        InitializeComponent();
        InitializeInspector();
        ReplyReminder.IsChecked=prefs.NotifyOnReply;
        Activated+=(_,_)=>ClearReminder();
        collapsed=prefs.Collapsed;
        if(testing){Opacity=0;ShowInTaskbar=false;ShowActivated=false;}
        else {
            var bounds=SystemParameters.WorkArea;
            Width=Math.Max(MinWidth,Math.Min(Width,bounds.Width-36));
            Height=Math.Max(MinHeight,Math.Min(Height,bounds.Height-46));
        }
        Loaded+=async (_,_)=>{
            active=true;
            LayoutWindow();
            if(testing){await Verify(args);return;}
            try{await InitializeHosts(args);}
            catch(Exception ex) when(ex is IOException or UnauthorizedAccessException or ArgumentException or System.Text.Json.JsonException or NotSupportedException){
                if(closed)return;
                HostLoadFailed();
            }
            if(closed)return;
            timer.Start();
            if(ActiveHost!=null)await Run($"正在连接 {HostName}…",()=>Refresh());
            if(prefs.LoadFailed)Notify("本机阅读偏好无法读取，已使用默认设置。");
        };
        SizeChanged+=(_,_)=>{if(active)LayoutWindow();};
        Closing+=(_,e)=>{
            if(testing)return;
            if(locking||modal){e.Cancel=true;Notify("请先完成当前操作。");return;}
            if(HasUnsaved && !ConfirmClose())e.Cancel=true;
        };
        Closed+=(_,_)=>{closed=true;timer.Stop();toastClock.Stop();DisposeInspector();api.Dispose();};
        PreviewKeyDown+=Shortcut;
        if(!testing)timer.Tick+=HandleExplicitLaunch;
        timer.Tick+=async (_,_)=>await SyncTick();
        toastClock.Tick+=(_,_)=>{toastClock.Stop();Toast.Visibility=Visibility.Collapsed;};
    }

    bool HasUnsaved=>LocalDraftCount>0||RemoteDraftCount>0||pendingTexts.Count>0;
    bool Listed=>chosen is {IsContext:false} && Sidebar.SelectedItem is Session {IsContext:false} selected &&
                   selected.Id==chosen.Id && Sidebar.Items.Contains(selected) && all.Any(s=>s.Id==chosen.Id);
    async Task<Reply> Request(object message)
    {
        if(closed)return new(){Error="connection"};
        int generation=Volatile.Read(ref hostGeneration);
        var operation=message.GetType().GetProperty("action")?.GetValue(message) as string;
        bool liveCheck=testing&&!offline&&!sample;
        if(liveCheck||syncing) {
            // Enforce the same allowlist for automatic refreshes and the live acceptance run.
            if(operation is not ("read" or "list")){
                rejectedOperations++;
                throw new InvalidOperationException("read only");
            }
            if(liveCheck){
                inspectionCalls++;
                if(operation=="list")inspectionLists++;
                if(operation=="read")inspectionReads++;
            }
        }
        if(ActiveHost==null)return new(){Error="host_unpinned"};
        if(operation is not ("list" or "read" or "cancel")&&WriteProtection is string reason)
            return new(){Error=reason};
        var reply=offline||sample?await FakeRequest(message):await api.Call(message,selectedSource);
        if(!IsCurrentHost(generation))throw new OperationCanceledException();
        if(reply.Error=="version_unsupported"){
            window=null;
            versionAllowed=false;
            actualVersion=reply.Version;
            UpdateHostHeader();
        }
        // This also covers a disconnect during cancel, whose result SendOnce intentionally ignores.
        if(!closed&&Connection.IsDisconnect(reply.Error))Disconnected(reply.Error);
        if(liveCheck&&reply.Error!=null)throw new InvalidOperationException("read failed");
        return reply;
    }
    void HandleExplicitLaunch(object? s,EventArgs e)
    {
        // Only an explicit second launch requests foreground activation.
        if(!closed&&activation?.WaitOne(0)==true){
            if(WindowState==WindowState.Minimized)WindowState=WindowState.Normal;
            var dialog=OwnedWindows.OfType<Window>().FirstOrDefault(w=>w.IsVisible);
            (dialog??this).Activate();
        }
    }
    long SecondsLeft(Session item)=>Math.Max(0,item.WaitSeconds-(NowTick-lastListTick)/1000);
    async Task SyncTick()
    {
        if(busy||modal||closed||!connected||chosen==null)return;
        if(chosen.WaitSeconds>0)UpdateComposer();
        else if(waitingSince.ContainsKey(chosen.Id))UpdateDeliveryBar();
        long now=NowTick;
        if(chosen is {State:"idle",BlockedReason:"recent",Ready:false} && SecondsLeft(chosen)==0 &&
           (!cooldownRefreshes.TryGetValue(chosen.Id,out var prior)||
            (prior.snapshot!=lastListTick && now-prior.fired>=15000 && chosen.WaitSeconds>0))){
            // Reserve before awaiting. A fresh list with another zero is still the same expiry.
            cooldownRefreshes[chosen.Id]=(lastListTick,now);
            await Run("正在刷新状态…",async()=>{await LoadList();},quiet:true);
            return;
        }
        if(Follow.IsChecked!=true||now<nextSync)return;
        nextSync=now+10000;
        await Run("正在同步…",async()=>{
            int previous=shown;
            await Page(false,poll:true);
            if(!connected||closed||Follow.IsChecked!=true||chosen==null)return;
            refreshAfterAppend|=shown>previous;
            int interval=chosen.State is "busy" or "waiting"||refreshAfterAppend?15000:60000;
            if(NowTick-lastListTick>=interval)await LoadList();
        },quiet:true);
    }
    async Task Run(string label,Func<Task> task,bool remote=false,bool quiet=false)
    {
        if(busy||closed||modal)return;
        int generation=Volatile.Read(ref hostGeneration);
        busy=true;locking=remote;syncing=quiet;
        if(!quiet)Status.Text=label;
        Progress.Visibility=Visibility.Visible;
        Toggle();
        try {await task();}
        catch(Exception) when(!IsCurrentHost(generation)){ }
        catch(Exception ex) {
            window=null;
            if(testing)throw;
            Status.Text=Error(null);
            ShowAlert(remote?"操作结果未确认，请核查原会话。":"读取遇到问题，保留当前内容。请刷新。");
            if(ex is IOException)Disconnected("connection");
        }
        finally {
            if(IsCurrentHost(generation)){
                busy=locking=syncing=false;
                Progress.Visibility=Visibility.Collapsed;
                Toggle();
            }
        }
    }
    void Toggle()
    {
        HostSwitcher.IsEnabled=!HostSwitchBlocked;
        RefreshButton.IsEnabled=ActiveHost!=null&&!busy;
        Sidebar.IsEnabled=!busy;
        GroupProjects.IsEnabled=HideArchived.IsEnabled=!busy;
        // A background read should not take focus from a user mid-query.
        Search.IsEnabled=ClearSearch.IsEnabled=AllTab.IsEnabled=LiveOnly.IsEnabled=
            DraftsOnly.IsEnabled=ResetFilters.IsEnabled=!busy||syncing;
        Shortlist.IsEnabled=Recover.IsEnabled=!busy;
        Pin.IsEnabled=Find.IsEnabled=Older.IsEnabled=Latest.IsEnabled=!busy&&chosen!=null;
        Follow.IsEnabled=!busy&&chosen!=null&&connected;
        Draft.IsReadOnly=locking;
        ClearDraft.IsEnabled=!locking;
        FontUp.IsEnabled=prefs.FontSize<21;
        FontDown.IsEnabled=prefs.FontSize>13;
        FontDefault.Header=$"恢复默认字号  ·  当前 {prefs.FontSize}";
        Pin.Content="\uE718";
        Pin.Background=chosen?.Pinned==true?Ink("#E1F1EB"):Brushes.Transparent;
        Pin.ToolTip=chosen?.Pinned==true?"取消置顶  ·  Ctrl+D":"置顶会话  ·  Ctrl+D";
        Pin.Foreground=Ink(chosen?.Pinned==true?"#147660":"#526269");
        System.Windows.Automation.AutomationProperties.SetName(Pin,chosen?.Pinned==true?"取消置顶":"置顶会话");
        UpdateComposer();
        ShowBanner();
    }
    void Notify(string text)
    {
        toastClock.Stop();
        ToastText.Text=text;Toast.Visibility=Visibility.Visible;
        if(!testing)toastClock.Start();
    }
    void ShowAlert(string text)
    {
        alert=text;ShowBanner();
    }
    void ShowBanner()
    {
        bool hidden=chosen!=null&&!Listed;
        string reason=chosen?.IsContext==true?"当前会话仅作筛选上下文":
            chosen?.Archived==true&&prefs.HideArchived?"当前归档会话已隐藏":
            tree?.Filtering==true?"当前会话不在筛选结果中":"当前会话已收起";
        AlertText.Text=hidden?reason+"，已暂停原窗口操作。":networkFailure!=""?networkFailure:alert;
        Recover.Content=hidden?"显示当前会话":networkFailure!=""?"重新连接":"知道了";
        AlertBar.Visibility=ShowIf(AlertText.Text!="");
    }
    async void RecoverClick(object sender,RoutedEventArgs e)
    {
        if(chosen!=null&&!Listed){
            RevealSession(chosen);
            RevealRail();
            Sidebar.ScrollIntoView(chosen);
            Sidebar.UpdateLayout();
            (Sidebar.ItemContainerGenerator.ContainerFromItem(chosen) as ListBoxItem)?.Focus();
            return;
        }
        if(networkFailure!=""){await Run("正在重新连接…",()=>Refresh());return;}
        ShowAlert("");
    }
    void Disconnected(string? error)
    {
        connected=false;pageOk=false;window=null;Follow.IsChecked=false;
        if(testing&&!sample&&!offline&&Connection.IsDisconnect(error))checks["connection_code"]=error!;
        Network.Text="连接中断"; NetDot.Fill=Ink("#BB5929");
        networkFailure=error switch {
            "host"=>Error(error),
            "ssh_missing" or "timeout" or "auth" or "host_key" or "python_missing" or "unreachable"=>Error(error),
            _=>$"无法同步 {HostName}。已保留本机内容，窗口操作暂停。"
        };
        Status.Text=Error(error);ShowBanner();
    }
    async Task<bool> LoadList()
    {
        if(ActiveHost==null){Home();return false;}
        var response=await Request(new{action="list"});
        if(response.Error!=null){
            if(!Connection.IsDisconnect(response.Error))Disconnected(response.Error);
            if(chosen==null&&all.Count==0)Home();
            return false;
        }
        if(!ApplyListIdentity(response)){
            Disconnected("host");
            return false;
        }
        connected=true;networkFailure=alert="";
        lastListTick=NowTick;lastListTime=DateTime.Now;
        refreshAfterAppend=false;
        availableModels=response.Models??[];
        listingLive=response.Live;invalid=response.Invalid;
        var previous=chosen;
        var missing=all.Where(s=>(drafts.ContainsKey(s.Id)||staged.ContainsKey(s.Id)||pendingTexts.ContainsKey(s.Id)) &&
                                          response.Items.All(n=>n.Id!=s.Id))
                        .Select(s=>s with{Readable=false,Ready=false,State="missing",BlockedReason="missing"});
        all=[..response.Items,..missing];
        foreach(var id in cooldownRefreshes.Keys.ToArray())
            if(!all.Any(s=>s.Id==id&&s.State=="idle"&&s.BlockedReason=="recent"&&!s.Ready))cooldownRefreshes.Remove(id);
        if(previous!=null){
            chosen=all.FirstOrDefault(s=>s.Id==previous.Id);
            if(Follow.IsChecked==true&&previous.State=="busy"&&chosen?.State is "idle" or "waiting")
                Remind(chosen.State=="waiting");
            if(chosen==null||!chosen.Ready||chosen.Stamp!=previous.Stamp||chosen.Title!=previous.Title||
                chosen.Project!=previous.Project||chosen.Model!=previous.Model)window=null;
        }
        Refilter();
        UpdateHostHeader();
        NetDot.Fill=Ink(listingLive?"#1D9477":"#B98A39");
        Summary.Text=$"上次刷新  {lastListTime:HH:mm:ss}"+(invalid>0?$"  ·  {invalid} 条异常":"");
        if(chosen!=null){
            SetHeading();
            if(previous?.Project!=chosen.Project||chosen.State=="missing")ResetInspector();
            else UpdateWorkspaceLinks();
        }
        else if(previous!=null)Home();
        return true;
    }
    async Task Refresh()
    {
        window=null;
        if(!await LoadList())return;
        if(chosen!=null)await Page(false,poll:true);
        else Home();
    }
    void Home()
    {
        ClearReminder();
        chosen=null;window=null;pageOk=false;Follow.IsChecked=false;
        ResetInspector();
        Pin.Visibility=Find.Visibility=BarLine.Visibility=Follow.Visibility=Latest.Visibility=Visibility.Collapsed;
        ResetReading();
        SetLocalDraft("");
        DraftPanel.Visibility=DeliveryBar.Visibility=Visibility.Collapsed;
        Heading.Text="Claude 会话";Heading.ToolTip=null;
        Activity.Text=connected?"本机只读":"离线";StateDot.Fill=NetDot.Fill;
        Sub.Text=ActiveHost==null?"SSH / Tailscale":$"{HostName} / {HostContext}";Sub.ToolTip=Sub.Text;
        Activity.Foreground=Ink(connected?"#12665B":"#995221");
        FooterHint.Text="Ctrl+K  搜索会话";
        Status.Text=ActiveHost==null?"从主机菜单添加远端电脑。":connected?
            $"选择会话只读取记录，不会改变 {HostName} 的当前窗口。":$"请检查 {HostName} 的 SSH 连接。";
        ShowHomeList();
    }
    void ShowHomeList()
    {
        if(chosen!=null)return;
        Shortlist.Children.Clear();
        AddFirstHost.Visibility=ShowIf(ActiveHost==null);
        if(ActiveHost==null){
            EmptyState("添加第一台远端主机","从 Tailscale 发现 Windows 电脑，或手动填写 SSH 目标。");
            return;
        }
        var visible=Sidebar.Items.OfType<Session>().Where(s=>!s.IsContext&&s.Readable).Take(3).ToArray();
        EmptyState(!connected?"暂时无法连接":all.Count==0?"暂无会话":visible.Length==0?"没有匹配的会话":"继续对话",
            !connected?$"请确认 {HostName} 在线，再尝试重新连接。":all.Count==0?"当前没有可读取的 Claude Code 会话。":
            visible.Length==0?"更换搜索词，或返回全部会话。":"选择一条已有会话，查看原项目中的最新消息。");
        if(!connected)return;
        foreach(var item in visible){
            var row=new DockPanel();
            var right=new TextBlock{Text="\uE76C",FontFamily=IconFont,FontSize=13,VerticalAlignment=VerticalAlignment.Center,Foreground=Ink("#7F918E")};
            DockPanel.SetDock(right,Dock.Right);row.Children.Add(right);
            var detail=new StackPanel{Margin=new Thickness(0,0,11,0)};
            detail.Children.Add(new TextBlock{Text=item.Title,FontWeight=FontWeights.SemiBold,FontSize=14,TextTrimming=TextTrimming.CharacterEllipsis});
            detail.Children.Add(new TextBlock{Text=$"{item.Group}   ·   {item.Activity}   ·   {item.Time}",FontSize=12,Margin=new Thickness(0,4,0,0),
                TextTrimming=TextTrimming.CharacterEllipsis,Foreground=Ink("#677976")});
            row.Children.Add(detail);
            var entry=new Button{Content=row,HorizontalContentAlignment=HorizontalAlignment.Stretch,Padding=new Thickness(16,11,16,11),Margin=new Thickness(0,4,0,4)};
            System.Windows.Automation.AutomationProperties.SetName(entry,item.Title);
            entry.Click+=(_,_)=>{if(!busy){Sidebar.SelectedItem=item;Sidebar.ScrollIntoView(item);}};
            Shortlist.Children.Add(entry);
        }
    }
    void EmptyState(string title,string help)
    {
        Empty.Visibility=Visibility.Visible;EmptyTitle.Text=title;EmptyHelp.Text=help;
    }
    void SetHeading()
    {
        if(chosen==null)return;
        Pin.Visibility=Find.Visibility=Follow.Visibility=Latest.Visibility=Visibility.Visible;
        BarLine.Visibility=ShowIf(Workspace.ActualWidth>=690);
        Heading.Text=chosen.Title;Heading.ToolTip=chosen.Title;
        Activity.Text=chosen.Activity;StateDot.Fill=Ink(chosen.Color);
        Activity.Foreground=Ink(chosen.Online?chosen.Color:"#647174");
        string model=chosen.ModelSummary==""?"":$"{chosen.ModelSummary}   /   ";
        Sub.Text=$"{SourceLabel}   /   {chosen.Group}   /   {model}{chosen.Suffix}"+(chosen.Segments>1?$"   /   {chosen.Segments} 段":"");
        Sub.ToolTip=$"{HostName} · {HostContext}\n{chosen.Group}\n{chosen.Id}"+(chosen.Model==""?"":$"\n{chosen.Model}");
        SetFooterHint();
    }
    void SetFooterHint()
    {
        if(chosen!=null)FooterHint.Text=Follow.IsChecked==true?"每 10 秒同步":"回车换行";
        FooterHint.Visibility=ShowIf(Workspace.ActualWidth>620&&Jump.Visibility!=Visibility.Visible);
    }
    void Decorate(Session s)
    {
        string mark=staged.ContainsKey(s.Id)?"已放入":drafts.ContainsKey(s.Id)?"草稿":blocked.Contains(s.Id)?"待核实":"";
        s.SetMark(mark);
    }
    bool HasDraft(Session s)=>drafts.ContainsKey(s.Id)||staged.ContainsKey(s.Id);
    void Refilter()
    {
        filtering=true;
        try {
            var query=Search.Text.Trim();
            foreach(var s in all)Decorate(s);
            tree=new SessionTree(all,prefs,query,LiveOnly.IsChecked==true,DraftsOnly.IsChecked==true,HasDraft);
            var view=new ListCollectionView(tree.Rows);
            if(tree.Grouped)view.GroupDescriptions.Add(new PropertyGroupDescription(nameof(Session.Section)));
            // A group may exceed the viewport. Logical scrolling can leave the
            // last child clipped even after ScrollIntoView on the selected item.
            ScrollViewer.SetCanContentScroll(Sidebar,!tree.Grouped);
            GroupProjects.IsChecked=prefs.GroupByProject;
            HideArchived.IsChecked=prefs.HideArchived;
            Hint.Visibility=SearchKey.Visibility=ShowIf(Search.Text=="");
            ClearSearch.Visibility=ShowIf(Search.Text!="");
            Sidebar.ItemsSource=view;
            Sidebar.SelectedItem=tree.Rows.FirstOrDefault(s=>s.Id==chosen?.Id);
            if(!Listed)window=null;
            Count.Text=(query!=""?"搜索结果":"会话")+"   "+tree.Matches;
            ViewMode.Text=prefs.GroupByProject?"按项目分组":prefs.HideArchived?"已隐藏归档":"";
            AllTab.Content=$"全部 {tree.Candidates.Count}";
            LiveOnly.Content=$"在线 {tree.Candidates.Count(s=>s.Online)}";
            UpdateDraftTab();
            NoResults.Visibility=ShowIf(connected&&tree.Matches==0);
            NoneTitle.Text=query!=""?"未找到匹配会话":DraftsOnly.IsChecked==true?"还没有草稿":LiveOnly.IsChecked==true?"暂无在线会话":"暂无会话";
            if(chosen==null)ShowHomeList();
        } finally {filtering=false;}
        Toggle();
    }
    void FilterChanged(object sender,RoutedEventArgs e){if(active&&!filtering)Refilter();}
    void ClearSearchClick(object sender,RoutedEventArgs e){Search.Clear();Search.Focus();}
    void ResetFiltersNow()
    {
        filtering=true;Search.Clear();AllTab.IsChecked=true;filtering=false;Refilter();
        if(Listed)Sidebar.ScrollIntoView(chosen);
    }
    void RevealSession(Session item)
    {
        if(!prefs.Reveal(tree?.Ancestors(item.Id)??[],item.Archived))Notify("展开状态仅本次有效");
        ResetFiltersNow();
    }
    void ResetClick(object sender,RoutedEventArgs e)
    {
        if(prefs.HideArchived&&!prefs.SetHideArchived(false))Notify("归档显示设置仅本次有效");
        ResetFiltersNow();
    }
    void TreeViewClick(object sender,RoutedEventArgs e)
    {
        if(busy||modal)return;
        bool group=sender==GroupProjects;
        bool saved=group?prefs.SetGroupByProject(GroupProjects.IsChecked):prefs.SetHideArchived(HideArchived.IsChecked);
        Refilter();
        if(Listed)Sidebar.ScrollIntoView(chosen);
        string message=group?(prefs.GroupByProject?"已按项目目录分组":"已取消项目分组"):
            (prefs.HideArchived?"已隐藏归档会话":"已显示归档会话");
        Notify(message+(saved?"":"，仅本次有效"));
    }
    void TreeMouseDown(object sender,MouseButtonEventArgs e)
    {
        // Consume the press before ListBoxItem can select this row. The native
        // button won't see the handled press, so route exactly one Click here.
        e.Handled=true;
        if(sender is Button {IsEnabled:true} button)
            button.RaiseEvent(new RoutedEventArgs(Button.ClickEvent,button));
    }
    void TreeToggleClick(object sender,RoutedEventArgs e)
    {
        e.Handled=true;
        if(busy||modal||sender is not Button {DataContext:Session {HasChildren:true} item})return;
        if(tree?.Filtering==true){Notify("筛选时自动展开匹配路径，清除筛选后可收起。");return;}
        bool saved=prefs.SetNodeCollapsed(item.Id,!item.TreeCollapsed);
        Refilter();
        Sidebar.ScrollIntoView(item);
        if(!saved)Notify("展开状态仅本次有效");
    }
    void PinClick(object sender,RoutedEventArgs e)
    {
        if(busy||chosen==null)return;
        bool saved=prefs.TogglePin(chosen.Id);
        Refilter();
        if(Listed)Sidebar.ScrollIntoView(chosen);
        Notify(!saved?"置顶状态仅在本次运行生效":chosen.Pinned?"会话已置顶":"已取消置顶");
    }
    async void Picked(object sender,SelectionChangedEventArgs e)
    {
        if(!active||filtering||Sidebar.SelectedItem is not Session item)return;
        if(busy){filtering=true;Sidebar.SelectedItem=chosen;filtering=false;return;}
        if(compact){collapsed=true;LayoutWindow();}
        await Run("读取原会话…",()=>Choose(item));
    }
    async Task Choose(Session item)
    {
        ClearReminder();
        hasDeliverySnapshot=refreshAfterAppend=false;
        chosen=item;window=null;pageOk=false;alert="";
        Follow.IsChecked=false;
        ResetReading();
        ResetInspector();
        SetHeading();
        DraftPanel.Visibility=Visibility.Visible;
        DeliveryBar.Visibility=Visibility.Collapsed;
        SetLocalDraft(drafts.GetValueOrDefault(item.Id,""));
        EmptyState("读取会话中…",$"正在读取 {HostName} 的{SourceLabel}记录。");
        Toggle();
        await Page(false);
    }
    async void RefreshClick(object sender,RoutedEventArgs e)=>await Run("正在刷新…",()=>Refresh());
    async void LatestClick(object sender,RoutedEventArgs e)
    {
        ClearReminder();
        await Run("正在读取最新消息…",()=>Page(false,forceLatest:true));
    }
    async void OlderClick(object sender,RoutedEventArgs e)=>await Run("正在加载更早消息…",()=>Page(true));
    void FollowChanged(object sender,RoutedEventArgs e)
    {
        if(!active)return;
        nextSync=NowTick+10000;
        SetFooterHint();
    }
    void LayoutWindow()
    {
        compact=ActualWidth<965;
        if(compact&&chosen!=null&&Workspace.ActualWidth<=0)collapsed=true;
        double room=ArrangeInspector();
        bool small=room<690;
        ModelPicker.MaxWidth=room<540?130:room<690?165:220;
        showLocalHint=room>=640;
        Follow.Content=small?"":"跟随更新";
        BarLine.Visibility=ShowIf(!small&&chosen!=null);
        Latest.Content=small?"最新":"查看最新";
        Latest.Margin=new Thickness(small?4:12,0,0,0);
        Latest.Padding=new Thickness(room<510?6:13,6,room<510?6:13,6);
        foreach(var button in new[]{Check,Undo,SubmitOriginal,Restore,SelectRemote,Stage,Refocus}){
            if(room<465)button.Padding=new Thickness(7,6,7,6);
            else button.ClearValue(PaddingProperty);
        }
        Heading.FontSize=small?15:17.5;
        bool shortWindow=ActualHeight<675;
        Draft.MinHeight=shortWindow?33:48;
        Draft.MaxHeight=shortWindow?65:122;
        var pad=small?14:room>820?34:24;
        Transcript.Margin=new Thickness(pad,shortWindow?6:12,pad,14);
        EditorArea.Margin=new Thickness(pad,4,pad,0);
        Footer.Margin=new Thickness(pad+2,7,pad+2,shortWindow?6:12);
        SetFooterHint();
        if(chosen!=null)UpdateComposer();
    }
    void CollapseClick(object sender,RoutedEventArgs e)
    {
        if(autoCollapsedLeft){RevealRail();return;}
        collapsed=!collapsed;
        if(!compact&&!prefs.SetCollapsed(collapsed))Notify("布局偏好仅本次有效");
        LayoutWindow();
    }
    void OpenSidebar()
    {
        RevealRail();
        Search.Focus();Search.SelectAll();
    }
    void MoreClick(object sender,RoutedEventArgs e)
    {
        More.ContextMenu!.PlacementTarget=More;
        More.ContextMenu.Placement=System.Windows.Controls.Primitives.PlacementMode.Bottom;
        More.ContextMenu.IsOpen=true;
    }
    void FontUpClick(object sender,RoutedEventArgs e)=>ChangeFont(prefs.FontSize+1);
    void FontDownClick(object sender,RoutedEventArgs e)=>ChangeFont(prefs.FontSize-1);
    void FontResetClick(object sender,RoutedEventArgs e)=>ChangeFont(15);
    void HelpClick(object sender,RoutedEventArgs e)=>ShowHelp();
    void Shortcut(object sender,KeyEventArgs e)
    {
        if(modal||e.IsRepeat||e.Key==Key.ImeProcessed)return;
        bool ctrl=Keyboard.Modifiers==ModifierKeys.Control;
        bool shift=Keyboard.Modifiers==ModifierKeys.Shift;
        if(e.Key==Key.Escape){
            if(Inspector.IsVisible&&Inspector.IsKeyboardFocusWithin)SetInspector(false);
            else if(FindBar.IsVisible)CloseFind();
            else if(Search.IsKeyboardFocusWithin&&Search.Text!="")Search.Clear();
            else if(Inspector.IsVisible)SetInspector(false);
            else if(alert!="")ShowAlert("");
            else return;
        }
        else if((e.Key==Key.F3||e.Key==Key.Enter&&Query.IsKeyboardFocusWithin)&&FindBar.IsVisible)MoveHit(shift?-1:1);
        else if(e.Key==Key.F1)ShowHelp();
        else if(WorkspaceShortcut(e.Key,Keyboard.Modifiers)){e.Handled=true;return;}
        else if(busy)return;
        else if(e.Key==Key.F5)RefreshClick(sender,e);
        else if(ctrl&&e.Key==Key.K)OpenSidebar();
        else if(ctrl&&e.Key==Key.B)CollapseClick(sender,e);
        else if(ctrl&&e.Key==Key.F){if(chosen==null)OpenSidebar();else OpenFind();}
        else if(ctrl&&e.Key==Key.D)PinClick(sender,e);
        else if(ctrl&&e.Key==Key.L&&chosen!=null)Draft.Focus();
        else if(ctrl&&e.Key is Key.OemPlus or Key.Add)ChangeFont(prefs.FontSize+1);
        else if(ctrl&&e.Key is Key.OemMinus or Key.Subtract)ChangeFont(prefs.FontSize-1);
        else if(ctrl&&e.Key is Key.D0 or Key.NumPad0)ChangeFont(15);
        else if(e.Key==Key.Enter&&Search.IsKeyboardFocusWithin&&Sidebar.Items.OfType<Session>().FirstOrDefault(s=>!s.IsContext) is Session match){
            Sidebar.SelectedItem=match;Sidebar.ScrollIntoView(match);Sidebar.Focus();
        }
        else if(ctrl&&e.Key==Key.Enter&&Draft.IsKeyboardFocusWithin){
            if(SubmitOriginal.IsEnabled&&SubmitOriginal.IsVisible)SubmitClick(sender,e);
            else Notify("请先核对原窗口并放入草稿。");
        }
        else return;
        e.Handled=true;
    }
}
