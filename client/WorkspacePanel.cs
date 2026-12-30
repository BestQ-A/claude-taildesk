using System.Diagnostics;
using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;

namespace ClaudeTailDesk;

public partial class MainWindow
{
    // Keep large static resources off the pipe that owns the send confirmation ticket.
    Connection workspaceApi=new(null);
    WorkspaceWebServer webServer=null!;
    IWebPreviewHost webHost=null!;
    bool autoCollapsedLeft;
    int workspaceGeneration,navigationId;
    Task workspaceNavigation=Task.CompletedTask;
    const double MinCenter=420;
    void InitializeInspector()
    {
        WebAddress.TextChanged+=(_,_)=>WebHint.Visibility=ShowIf(WebAddress.Text.Length==0);
        RebindInspector(null);
    }

    void RebindInspector(HostProfile? host)
    {
        int generation=Volatile.Read(ref hostGeneration);
        webServer?.Dispose();
        workspaceApi.Dispose();
        workspaceApi=new(host);
        // A callback may already be waiting in the Dispatcher when a different
        // host opens a session with the same ID. Check the binding on the UI thread.
        var proxy=new WorkspaceWebServer((id,path)=>Dispatcher.InvokeAsync(()=>
            IsCurrentHost(generation)?WorkspaceRead("fs_raw",id,path):
            Task.FromResult(WorkspaceError("connection"))).Task.Unwrap());
        webServer=proxy;
        AttachBrowser(testing?new SyntheticWebPreviewHost(()=>proxy.LoopPrefix,hostName:HostName):
                        new WebView2PreviewHost(()=>proxy.LoopPrefix));
    }
    void AttachBrowser(IWebPreviewHost host)
    {
        if(webHost!=null){
            webHost.Blocked-=Notify;
            webHost.Changed-=UpdateBrowser;
            webHost.Dispose();
        }
        webHost=host;
        webHost.Blocked+=Notify;
        webHost.Changed+=UpdateBrowser;
        WebSurface.Child=webHost.View;
        UpdateBrowser();
    }
    void DisposeInspector()
    {
        workspaceGeneration++;
        navigationId++;
        webServer.Dispose();
        webHost.Changed-=UpdateBrowser;
        webHost.Dispose();
        workspaceApi.Dispose();
    }

    double ArrangeInspector()
    {
        // Use the actual client area. Non-client chrome and DPI rounding are not usable space.
        double slot=LayoutInformation.GetLayoutSlot(FrameGrid).Width;
        double width=slot>0?Math.Min(ActualWidth,slot):Math.Max(0,ActualWidth-16);
        double nav=collapsed?0:ActualWidth<1090?265:308;
        double desired=Math.Clamp(prefs.InspectorWidth,320,760);
        bool visible=prefs.InspectorOpen&&width>=MinCenter+300+5&&ActualWidth>740;
        autoCollapsedLeft=visible&&nav>0&&width-nav-desired-5<MinCenter;
        if(autoCollapsedLeft)nav=0;
        NavColumn.Width=new(nav);
        Rail.Visibility=ShowIf(nav>0);
        double max=visible?Math.Min(760,width-nav-5-MinCenter):0;
        RightColumn.MinWidth=Math.Min(320,max);
        RightColumn.MaxWidth=max;
        RightColumn.Width=new(Math.Min(desired,max));
        RightSplitterColumn.Width=new(visible?5:0);
        RightSplitter.Visibility=Inspector.Visibility=ShowIf(visible);
        ToggleInspector.Background=visible?Ink("#D9F2E7"):Brushes.Transparent;
        ToggleInspector.Foreground=Ink(visible?"#116550":"#526269");
        WideInspector.Content=desired>=580?"标准":"加宽";
        return width-nav-RightColumn.Width.Value-RightSplitterColumn.Width.Value;
    }
    void RevealRail()
    {
        collapsed=false;
        LayoutWindow();
        if(autoCollapsedLeft)SetInspector(false);
    }
    void SetInspector(bool open,int? width=null)
    {
        bool changed=open!=prefs.InspectorOpen;
        if((changed||width!=null)&&!prefs.SetInspector(open,width??prefs.InspectorWidth))Notify("工作区偏好仅本次有效");
        LayoutWindow();
        if(!open){
            navigationId++;
            // Closing the inspector must also stop scripts, outstanding requests and local access.
            webHost.Reset();
            webServer.SetSession(null);
            if(chosen is {State:not "missing"})webServer.SetSession(chosen.Id);
        }
        else if(Inspector.Visibility!=Visibility.Visible)Notify("请拉宽窗口以显示工作区");
        else if(changed)ShowWorkspaceTab();
    }
    bool WorkspaceShortcut(Key key,ModifierKeys modifiers)
    {
        if(key!=Key.E||modifiers!=ModifierKeys.Control)return false;
        SetInspector(!prefs.InspectorOpen);
        return true;
    }
    void InspectorClick(object sender,RoutedEventArgs e)=>SetInspector(sender!=CloseInspector&&!prefs.InspectorOpen);
    void WideClick(object sender,RoutedEventArgs e)=>SetInspector(true,prefs.InspectorWidth>=580?420:580);
    void SplitterReleased(object sender,DragCompletedEventArgs e)
    {
        if(!e.Canceled)SetInspector(true,(int)Math.Round(RightColumn.Width.Value));
    }
    void SplitterKeyUp(object sender,KeyEventArgs e)
    {
        if(e.Key is Key.Left or Key.Right)SetInspector(true,(int)Math.Round(RightColumn.Width.Value));
    }

    // Per-selection generation protects slow reads. The navigation serial also orders clicks
    // within one session, so a delayed response cannot replace a more recent preview.
    void ResetInspector()
    {
        workspaceGeneration++;
        navigationId++;
        webServer.SetSession(null);
        webHost.Reset();
        ClearFiles();
        ClearChanges();
        WebLinks.Children.Clear();
        OverviewRows.Children.Clear();
        if(chosen is {State:not "missing"})webServer.SetSession(chosen.Id);
        FilesTab.IsChecked=true;
        InspectorTitle.Text=chosen==null?"工作区":"工作区 · "+chosen.Group;
        InspectorTitle.ToolTip=$"{HostName} · {HostContext} / {InspectorTitle.Text}";
        ShowWorkspaceTab();
    }
    void InspectorTabClick(object sender,RoutedEventArgs e)
    {
        navigationId++;
        ShowWorkspaceTab();
    }
    void ShowWorkspaceTab()
    {
        bool valid=chosen is {State:not "missing"};
        WorkspaceHint.Text=chosen==null?$"在 {HostName} 选择会话，查看项目文件和变更。":"会话记录已不可用。";
        bool web=WebTab.IsChecked==true;
        WorkspaceHint.Visibility=ShowIf(!valid&&!web);
        FilesPane.Visibility=ShowIf(valid&&FilesTab.IsChecked==true);
        GitPane.Visibility=ShowIf(valid&&GitTab.IsChecked==true);
        OverviewPane.Visibility=ShowIf(valid&&OverviewTab.IsChecked==true);
        WebPane.Visibility=ShowIf(web);
        if(!prefs.InspectorOpen)return;
        if(valid&&FilesTab.IsChecked==true&&!directories.ContainsKey(""))_ = LoadDirectory("");
        if(valid&&GitTab.IsChecked==true&&!gitLoaded)_ = LoadChanges();
        UpdateWorkspaceLinks();
    }
    void ReloadClick(object sender,RoutedEventArgs e)
    {
        if(WebTab.IsChecked==true){RefreshBrowser();return;}
        if(chosen==null)return;
        navigationId++;
        if(FilesTab.IsChecked==true){
            var (path,start,end)=(filePath,fileStart,fileEnd);
            ClearFiles();
            ShowWorkspaceTab();
            if(path!="")workspaceNavigation=ShowFile(path,start,end);
        }else if(GitTab.IsChecked==true){
            ClearChanges();ShowWorkspaceTab();
        }else UpdateWorkspaceLinks();
    }
    static JsonElement WorkspaceError(string error)=>JsonSerializer.SerializeToElement(new{error});
    async Task<JsonElement> WorkspaceRead(string action,string id,string path="")
    {
        if(action is not ("fs_list" or "fs_read" or "fs_raw" or "git_status" or "git_diff"))
            throw new ArgumentOutOfRangeException(nameof(action));
        int hostEpoch=Volatile.Read(ref hostGeneration),generation=workspaceGeneration;
        bool Current()=>IsCurrentHost(hostEpoch)&&chosen?.Id==id&&generation==workspaceGeneration&&connected;
        if(!Current())return WorkspaceError("connection");
        if(testing&&!offline&&!sample)throw new InvalidOperationException("Use the live inspection allowlist");
        var value=offline||sample?await FakeWorkspaceRead(action,id,path):
            await workspaceApi.Workspace(action,id,selectedSource,path);
        return Current()?value:WorkspaceError("connection");
    }

    string WorkspaceMessage(string? error)=>error switch{
        "blocked_secret"=>"敏感文件已锁定，禁止读取",
        "missing" or "not_found"=>"找不到文件，可能已移动或删除",
        "root_missing"=>"项目目录不存在或无法访问",
        "invalid_path" or "outside_workspace"=>"路径无效或超出当前工作区",
        "not_file"=>"只能预览普通文件",
        "too_large"=>"文件过大，无法预览",
        "unsupported_type"=>"不支持此资源格式",
        "binary"=>"二进制文件，无法显示文本",
        "not_git"=>"此目录未使用 Git",
        "git_error"=>"无法读取 Git 信息，请刷新重试",
        _ when Connection.IsDisconnect(error)=>$"{HostName} 连接不可用",
        _=>"读取失败，请刷新后重试"
    };
    void CopyWorkspace(string value,bool web=false,string? reason=null) =>
        CopyWorkspaceText(value,(reason==null?"":reason+"，")+(web?"已复制网页链接":"已复制远端路径"));

    void CopyWorkspaceText(string value,string message)
    {
        try{
            if(testing)sampleCopy=value;
            else Clipboard.SetText(value);
            Notify(message);
        }catch(System.Runtime.InteropServices.ExternalException){Notify("剪贴板正忙，请稍后再复制。");}
    }
    static string PathHash(string path)=>Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(
        path.Replace('\\','/').TrimEnd('/').ToUpperInvariant())));
    static (string Path,int Start,int End,string Anchor) ParseLocation(string target)
    {
        string[] parts=target.Replace('\\','/').Split('#',2);
        var match=Regex.Match(parts[0],@":([0-9]+)(?:-([0-9]+)|:[0-9]+)?\z",RegexOptions.CultureInvariant);
        int.TryParse(match.Groups[1].Value,out int start);
        int.TryParse(match.Groups[2].Value,out int end);
        return (match.Success?parts[0][..match.Index]:parts[0],start,Math.Max(start,end),parts.Length>1?parts[1]:"");
    }
    static bool IsHtml(string path)=>Path.GetExtension(path).ToLowerInvariant() is ".html" or ".htm";
    async Task<string?> RelativeTarget(string path,string id,string project,string folder)
    {
        if(path.Length>4096||path.StartsWith('/')||path.Any(char.IsControl)||path.Split('/').Contains(".."))return null;
        if(path.Length>2&&char.IsAsciiLetter(path[0])&&path[1..3]==":/"){
            // Compare complete prefixes. The leaf directory name alone is ambiguous.
            if(rootHash=="")await LoadDirectory("");
            if(chosen?.Id!=id||rootHash=="")return null;
            int slash=path.LastIndexOf('/');
            while(slash>=2){
                if(PathHash(path[..slash])==rootHash){path=path[(slash+1)..];break;}
                slash=path.LastIndexOf('/',slash-1);
            }
        }else if(folder!="")path=folder+"/"+path;
        else if(project!=""&&path.StartsWith(project+"/",StringComparison.OrdinalIgnoreCase))path=path[(project.Length+1)..];
        while(path.StartsWith("./",StringComparison.Ordinal))path=path[2..];
        if(path.Contains(':')||path.Split('/').Any(p=>p is "" or "." or ".."))return null;
        return path;
    }
    async Task OpenWorkspaceLink(MdLink link,string folder="")
    {
        if(chosen==null||closed)return;
        if(link.Kind==MdLinkKind.Web){await NavigateWeb(link.Target);return;}
        if(!connected||chosen.State=="missing"){CopyWorkspace(link.Target,reason:WorkspaceMessage("connection"));return;}
        int intent=++navigationId;
        var (path,start,end,anchor)=ParseLocation(link.Target);
        var relative=await RelativeTarget(path,chosen.Id,chosen.Project,folder);
        if(intent!=navigationId)return;
        if(relative==null){CopyWorkspace(link.Target,reason:WorkspaceMessage("outside_workspace"));return;}
        if(IsHtml(relative))await OpenHtml(relative,anchor,link.Target);
        else await ShowFile(relative,start,end,link.Target);
    }
    void FollowPreviewLink(MdLink link,bool copy)
    {
        if(copy||link.Kind!=MdLinkKind.RemoteFile){FollowLink(link,copy);return;}
        int i=filePath.LastIndexOf('/');
        var folder=i>0?filePath[..i]:"";
        workspaceNavigation=OpenWorkspaceLink(link,folder);
    }
    async Task OpenHtml(string path,string anchor="",string? fallback=null)
    {
        if(chosen==null)return;
        int intent=++navigationId;
        try{
            string url=webServer.BuildUrl(chosen.Id,path,anchor);
            string? error=connected?await webServer.PreflightAsync(url):"connection";
            if(intent!=navigationId)return;
            if(error==null){await NavigateWeb(url);return;}
            if(fallback!=null)CopyWorkspace(fallback,reason:WorkspaceMessage(error));
            else Notify(WorkspaceMessage(error));
        }catch(Exception ex) when(ex is ArgumentException or InvalidOperationException or System.Net.Sockets.SocketException){
            if(intent!=navigationId)return;
            if(fallback!=null)CopyWorkspace(fallback,reason:"网页预览不可用");
            else Notify("网页预览不可用，可查看源码");
        }
    }
    async Task NavigateWeb(string url)
    {
        if(!WebPreviewPolicy.IsAllowedNavigationUrl(url,webServer.LoopPrefix)){Notify("已拦截不安全的网页地址。");return;}
        navigationId++;
        WebTab.IsChecked=true;
        SetInspector(true);
        ShowWorkspaceTab();
        WebSurface.Visibility=Visibility.Visible;
        WebEmpty.Visibility=Visibility.Collapsed;
        await webHost.NavigateAsync(url);
    }
    void UpdateBrowser()
    {
        string? url=webHost.CurrentUrl;
        WebAddress.Text=WebPreviewPolicy.DisplayAddress(url,webServer.LoopPrefix,HostName);
        WebAddress.ToolTip=WebAddress.Text;
        WebAddress.CaretIndex=0;
        WebSurface.Visibility=ShowIf(url!=null);
        WebEmpty.Visibility=ShowIf(url==null);
        WebBack.IsEnabled=webHost.CanGoBack;
        WebNext.IsEnabled=webHost.CanGoForward;
        WebReload.IsEnabled=webHost.IsAvailable&&url!=null;
        WebCopy.IsEnabled=url!=null;
        WebExternal.IsEnabled=url!=null&&WebPreviewPolicy.IsExternalHttpUrl(url,webServer.LoopPrefix);
        WebSource.Visibility=ShowIf(url!=null&&webServer.TryGetRelativePath(url,out _,out _));
    }
    void AddressKey(object sender,KeyEventArgs e)
    {
        if(e.Key!=Key.Enter||Keyboard.Modifiers!=ModifierKeys.None)return;
        e.Handled=true;
        string? url=WebPreviewPolicy.NormalizeExternalAddress(WebAddress.Text,webServer.LoopPrefix);
        if(url==null){
            UpdateBrowser();Notify("请输入有效的 http 或 https 网页地址");return;
        }
        workspaceNavigation=NavigateWeb(url);
    }
    void RefreshBrowser()
    {
        webServer.Invalidate();
        if(webHost.CurrentUrl!=null)webHost.Reload();
        else UpdateWorkspaceLinks();
    }
    void BrowserClick(object sender,RoutedEventArgs e)
    {
        navigationId++;
        if(sender==WebBack)webHost.GoBack();
        else if(sender==WebNext)webHost.GoForward();
        else if(sender==WebReload)RefreshBrowser();
        else if(webHost.CurrentUrl is {} url){
            if(webServer.TryGetRelativePath(url,out string path,out string fragment)){
                if(sender==WebSource)workspaceNavigation=ShowFile(path);
                else if(sender==WebCopy)CopyWorkspace(path+(fragment.Length>0?"#"+fragment:""));
            }else if(sender==WebCopy&&WebPreviewPolicy.IsExternalHttpUrl(url,webServer.LoopPrefix))CopyWorkspace(url,true);
        }
    }
    void ExternalClick(object sender,RoutedEventArgs e)
    {
        if(testing||sender!=WebExternal||webHost.CurrentUrl is not {} url||
           !WebPreviewPolicy.IsExternalHttpUrl(url,webServer.LoopPrefix))return;
        try{Process.Start(new ProcessStartInfo(url){UseShellExecute=true});}
        catch(Exception ex) when(ex is InvalidOperationException or System.ComponentModel.Win32Exception){
            Notify("无法启动系统浏览器。");
        }
    }
}
