using System.IO;
using System.Net;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using Microsoft.Web.WebView2.Core;
using Microsoft.Web.WebView2.Wpf;

namespace ClaudeTailDesk;

internal interface IWebPreviewHost : IDisposable
{
    FrameworkElement View {get;}
    string? CurrentUrl {get;}
    bool IsAvailable {get;}
    bool CanGoBack {get;}
    bool CanGoForward {get;}
    event Action? Changed;
    event Action<string>? Blocked;
    Task<bool> NavigateAsync(string url);
    void GoBack();
    void GoForward();
    void Reload();
    void Reset();
}

internal static class WebPreviewPolicy
{
    static bool TryHttp(string url,out Uri uri)
    {
        if(!string.IsNullOrEmpty(url)&&!url.Any(c=>char.IsWhiteSpace(c)||char.IsControl(c)||c=='\\')&&
            (url.StartsWith("https://",StringComparison.OrdinalIgnoreCase)||url.StartsWith("http://",StringComparison.OrdinalIgnoreCase))&&
            Uri.TryCreate(url,UriKind.Absolute,out var parsed)&&parsed.Host.Length>0&&parsed.UserInfo.Length==0) {
            uri=parsed;
            return true;
        }
        uri=null!;
        return false;
    }

    static bool IsLoopback(Uri uri)
    {
        string host=uri.IdnHost.Trim('[',']').TrimEnd('.');
        return uri.IsLoopback||host.EndsWith(".localhost",StringComparison.OrdinalIgnoreCase)||
            host.Equals("localhost",StringComparison.OrdinalIgnoreCase)||
            IPAddress.TryParse(host,out var address)&&
                IPAddress.IsLoopback(address.IsIPv4MappedToIPv6?address.MapToIPv4():address);
    }

    static bool HasPrefix(Uri url,Uri prefix) => url.Scheme==prefix.Scheme&&url.Host==prefix.Host&&url.Port==prefix.Port&&
        url.AbsolutePath.StartsWith(prefix.AbsolutePath,StringComparison.Ordinal);

    public static bool IsAllowedNavigationUrl(string url,Uri? loopPrefix)
    {
        if(!TryHttp(url,out var uri))return false;
        if(IsLoopback(uri))return loopPrefix!=null&&HasPrefix(uri,loopPrefix);
        // Do not pass the active capability as part of an external URL.
        string? token=loopPrefix?.Segments.LastOrDefault()?.Trim('/');
        return token==null||!Uri.UnescapeDataString(url).Contains(token,StringComparison.OrdinalIgnoreCase);
    }

    public static bool IsExternalHttpUrl(string url,Uri? loopPrefix) =>
        TryHttp(url,out var uri)&&!IsLoopback(uri)&&IsAllowedNavigationUrl(url,loopPrefix);

    public static string? NormalizeExternalAddress(string? input,Uri? loopPrefix)
    {
        string trimmed=input?.Trim()??"";
        if(IsExternalHttpUrl(trimmed,loopPrefix))return trimmed;
        if(trimmed.Any(c=>c is ':' or '\\' or '@'||char.IsWhiteSpace(c)||char.IsControl(c)))return null;
        int end=trimmed.IndexOfAny(['/','?','#']);
        if(!trimmed.AsSpan(0,end<0?trimmed.Length:end).Contains('.'))return null;
        string candidate="https://"+trimmed;
        return IsExternalHttpUrl(candidate,loopPrefix)?candidate:null;
    }

    public static bool IsAllowedPageNavigation(string url,Uri? loopPrefix,string? source,bool userInitiated) =>
        IsAllowedNavigationUrl(url,loopPrefix)&&
        (userInitiated||loopPrefix==null||source==null||!TryHttp(source,out var origin)||
            !HasPrefix(origin,loopPrefix)||!IsExternalHttpUrl(url,loopPrefix));

    public static bool IsAllowedFrameNavigation(string url,Uri? loopPrefix,string? source,bool userInitiated) =>
        url is "about:blank" or "about:srcdoc"
            ? source!=null&&IsAllowedNavigationUrl(source,loopPrefix)
            : IsAllowedPageNavigation(url,loopPrefix,source,userInitiated);

    public static bool ShouldNotifyBlocked(bool topLevel,bool userInitiated)=>topLevel||userInitiated;

    public static string DisplayAddress(string? url,Uri? loopPrefix,string hostName)
    {
        if(url==null||!TryHttp(url,out var uri))return "";
        if(!IsLoopback(uri))return IsExternalHttpUrl(url,loopPrefix)?url:"";
        if(loopPrefix==null||!HasPrefix(uri,loopPrefix))return "";
        string[] parts=uri.AbsolutePath[loopPrefix.AbsolutePath.Length..].Split('/',2);
        if(parts.Length!=2)return hostName;
        string display=Uri.UnescapeDataString(parts[1])+Uri.UnescapeDataString(uri.Fragment);
        string token=loopPrefix.Segments.Last().Trim('/');
        return hostName+" / "+display.Replace(token,"[已隐藏]",StringComparison.OrdinalIgnoreCase);
    }
}

internal class SyntheticWebPreviewHost : IWebPreviewHost
{
    readonly Func<Uri?> loopPrefix;
    readonly string hostName;
    readonly List<string> history=[];
    readonly TextBlock address=new(){TextWrapping=TextWrapping.Wrap,FontSize=14,
        Foreground=new SolidColorBrush(Color.FromRgb(34,99,91))};
    readonly TextBlock title=new(){TextWrapping=TextWrapping.Wrap,FontSize=20,FontWeight=FontWeights.SemiBold,
        Margin=new Thickness(0,9,0,6)};
    readonly TextBlock description=new(){TextWrapping=TextWrapping.Wrap,FontSize=13};
    int index=-1;
    public SyntheticWebPreviewHost(Func<Uri?> loopPrefix,bool available=true,string hostName="远端")
    {
        this.loopPrefix=loopPrefix;
        this.hostName=hostName;
        IsAvailable=available;
        var content=new StackPanel();
        content.Children.Add(new TextBlock{Text=available?"只读网页 · 离线演示":"运行时不可用",FontWeight=FontWeights.SemiBold,
            Foreground=new SolidColorBrush(Color.FromRgb(27,107,93))});
        content.Children.Add(title);
        content.Children.Add(address);
        content.Children.Add(description);
        View=new Border{
            Background=new SolidColorBrush(Color.FromRgb(239,248,245)),
            BorderBrush=new SolidColorBrush(Color.FromRgb(210,231,223)),
            BorderThickness=new Thickness(1),CornerRadius=new CornerRadius(8),Margin=new Thickness(12),
            Padding=new Thickness(15),VerticalAlignment=VerticalAlignment.Top,Child=content
        };
        Update();
    }

    public FrameworkElement View {get;}
    public string? CurrentUrl=>index>=0?history[index]:null;
    public bool IsAvailable {get;}
    public bool CanGoBack=>IsAvailable&&index>0&&CanVisit(history[index-1]);
    public bool CanGoForward=>IsAvailable&&index+1<history.Count&&CanVisit(history[index+1]);
    public int ReloadCount {get;private set;}
    public event Action? Changed;
    public event Action<string>? Blocked;

    bool CanVisit(string url)=>WebPreviewPolicy.IsAllowedNavigationUrl(url,loopPrefix());

    public Task<bool> NavigateAsync(string url)=>Navigate(url,true);

    Task<bool> Navigate(string url,bool userInitiated)
    {
        if(!WebPreviewPolicy.IsAllowedPageNavigation(url,loopPrefix(),CurrentUrl,userInitiated)) {
            Blocked?.Invoke("已拦截不安全的网页地址。");
            return Task.FromResult(false);
        }
        if(index+1<history.Count)history.RemoveRange(index+1,history.Count-index-1);
        history.Add(url);
        index++;
        Update();
        return Task.FromResult(IsAvailable);
    }

    // Exercise the same popup-to-current-view path in the offline checks.
    internal Task<bool> NavigateNewWindow(string url,bool userInitiated=true)=>Navigate(url,userInitiated);
    public void GoBack(){if(CanGoBack){index--;Update();}}
    public void GoForward(){if(CanGoForward){index++;Update();}}
    public void Reload(){if(CurrentUrl is { } url&&CanVisit(url)){ReloadCount++;Update();}}
    public void Reset(){history.Clear();index=-1;Update();}
    public void Dispose()=>Reset();

    void Update()
    {
        string display=WebPreviewPolicy.DisplayAddress(CurrentUrl,loopPrefix(),hostName);
        address.Text=display;
        bool remote=display.StartsWith(hostName+" / ",StringComparison.Ordinal);
        title.Text=!IsAvailable?"无法启动内置网页":remote?"工作区 HTML":display==""?"网页预览":"网页地址";
        description.Text=!IsAvailable?"此电脑的 Microsoft Edge WebView2 Runtime 不可用。可查看 HTML 源码或打开外部网页。":
            remote?"当前会话中的 HTML 页面。可查看源代码，也可用导航按钮返回上一页。":
            display==""?"选择一份 HTML 或输入网页地址。":"当前网页已加入导航历史。示例模式不会访问网络。";
        Changed?.Invoke();
    }
}

internal sealed class WebView2PreviewHost(Func<Uri?> loopPrefix) : IWebPreviewHost
{
    readonly Grid container=new();
    WebView2? browser;
    Task<CoreWebView2Environment>? environment;
    Task<CoreWebView2?>? initializing;
    CoreWebView2? core;
    bool available=true, disposed;
    int request;
    Uri? requestedPage;
    bool historyStep;
    public FrameworkElement View=>container;
    public string? CurrentUrl {get;private set;}
    public bool IsAvailable=>available;
    public bool CanGoBack=>BrowserState(target=>target.CanGoBack);
    public bool CanGoForward=>BrowserState(target=>target.CanGoForward);
    public event Action? Changed;
    public event Action<string>? Blocked;

    public async Task<bool> NavigateAsync(string url)
    {
        if(disposed)return false;
        if(!WebPreviewPolicy.IsAllowedNavigationUrl(url,loopPrefix())) {
            Blocked?.Invoke("已拦截不安全的网页地址。");
            return false;
        }
        CurrentUrl=url;
        int current=++request;
        if(!available){Changed?.Invoke();return false;}
        try {
            var target=core??await (initializing??=Initialize());
            if(target==null||disposed||current!=request||!WebPreviewPolicy.IsAllowedNavigationUrl(url,loopPrefix()))return false;
            // A toolbar or chat click arrives in NavigationStarting with IsUserInitiated=false.
            // Permit exactly the requested top-level destination, never a frame or a redirect.
            requestedPage=new Uri(url);
            target.Navigate(url);
            Changed?.Invoke();
            return true;
        }catch(Exception ex) when(RuntimeFailure(ex)) {
            if(current==request&&!disposed)Unavailable();
            return false;
        }
    }

    async Task<CoreWebView2?> Initialize()
    {
        _=CoreWebView2Environment.GetAvailableBrowserVersionString();
        var next=new WebView2();
        browser=next;
        container.Children.Add(next);
        environment??=CoreWebView2Environment.CreateAsync(userDataFolder:ClientDataPaths.BrowserFolder);
        var options=await environment;
        if(disposed||browser!=next)return null;
        var controllerOptions=options.CreateCoreWebView2ControllerOptions();
        controllerOptions.IsInPrivateModeEnabled=true;
        await next.EnsureCoreWebView2Async(options,controllerOptions);
        if(disposed||browser!=next)return null;
        var target=next.CoreWebView2;
        if(target==null)throw new InvalidOperationException("WebView2 controller unavailable");
        target.Settings.AreHostObjectsAllowed=false;
        target.Settings.IsWebMessageEnabled=false;
        target.Settings.AreDevToolsEnabled=false;
        target.Settings.IsStatusBarEnabled=false;
        target.Settings.AreDefaultScriptDialogsEnabled=true;
        target.Settings.AreDefaultContextMenusEnabled=false;
        target.Settings.AreBrowserAcceleratorKeysEnabled=false;
        target.Settings.IsGeneralAutofillEnabled=false;
        target.Settings.IsPasswordAutosaveEnabled=false;
        target.NavigationStarting+=(_,e)=>CheckNavigation(target,e,true);
        target.FrameNavigationStarting+=(_,e)=>CheckNavigation(target,e,false);
        target.NewWindowRequested+=(_,e)=>{
            e.Handled=true;
            if(core!=target)return;
            string url=e.Uri;
            if(!WebPreviewPolicy.IsAllowedPageNavigation(url,loopPrefix(),target.Source,e.IsUserInitiated)) {
                Blocked?.Invoke("已拦截不安全的网页弹窗。");
                return;
            }
            // Navigate after the popup callback completes.
            container.Dispatcher.BeginInvoke(()=>{if(core==target)_=NavigateAsync(url);});
        };
        target.LaunchingExternalUriScheme+=(_,e)=>e.Cancel=true;
        target.PermissionRequested+=(_,e)=>{e.State=CoreWebView2PermissionState.Deny;e.SavesInProfile=false;};
        target.DownloadStarting+=(_,e)=>{e.Cancel=true;e.Handled=true;};
        target.BasicAuthenticationRequested+=(_,e)=>e.Cancel=true;
        target.ClientCertificateRequested+=(_,e)=>{e.Handled=true;};
        target.HistoryChanged+=(_,_)=>UpdateSource(target);
        target.SourceChanged+=(_,_)=>UpdateSource(target);
        target.NavigationCompleted+=(_,e)=>{
            UpdateSource(target);
            if(core==target&&!e.IsSuccess&&e.WebErrorStatus!=CoreWebView2WebErrorStatus.OperationCanceled)
                Blocked?.Invoke("网页未能载入。");
        };
        target.ProcessFailed+=(_,e)=>{
            if(core==target&&e.ProcessFailedKind is CoreWebView2ProcessFailedKind.BrowserProcessExited or CoreWebView2ProcessFailedKind.RenderProcessExited)
                container.Dispatcher.BeginInvoke(()=>{if(core==target&&!disposed)Unavailable();});
        };
        core=target;
        return target;
    }

    void CheckNavigation(CoreWebView2 target,CoreWebView2NavigationStartingEventArgs e,bool topLevel)
    {
        if(core!=target){e.Cancel=true;return;}
        bool explicitPage=topLevel&&!e.IsRedirected&&(historyStep||
            requestedPage!=null&&Uri.TryCreate(e.Uri,UriKind.Absolute,out var actual)&&actual.AbsoluteUri==requestedPage.AbsoluteUri);
        if(topLevel){requestedPage=null;historyStep=false;}
        bool allowed=topLevel
            ? WebPreviewPolicy.IsAllowedPageNavigation(e.Uri,loopPrefix(),target.Source,e.IsUserInitiated||explicitPage)
            : WebPreviewPolicy.IsAllowedFrameNavigation(e.Uri,loopPrefix(),target.Source,e.IsUserInitiated);
        if(allowed)return;
        e.Cancel=true;
        if(WebPreviewPolicy.ShouldNotifyBlocked(topLevel,e.IsUserInitiated))Blocked?.Invoke("已拦截不安全的网页地址。");
    }

    void UpdateSource(CoreWebView2 target)
    {
        if(core!=target||disposed)return;
        try {
            var source=target.Source;
            if(WebPreviewPolicy.IsAllowedNavigationUrl(source,loopPrefix()))CurrentUrl=source;
        }catch(Exception ex) when(RuntimeFailure(ex)){}
        Changed?.Invoke();
    }

    static bool RuntimeFailure(Exception error)=>error is WebView2RuntimeNotFoundException or
        COMException or InvalidOperationException or IOException or UnauthorizedAccessException or
        BadImageFormatException or DllNotFoundException or TypeInitializationException;

    void RemoveBrowser()
    {
        var previous=browser;
        requestedPage=null;
        historyStep=false;
        browser=null;
        core=null;
        initializing=null;
        container.Children.Clear();
        if(previous!=null) {
            try{previous.Dispose();}catch(Exception ex) when(RuntimeFailure(ex)){}
        }
    }

    void Unavailable()
    {
        available=false;
        RemoveBrowser();
        ShowFallback();
        Changed?.Invoke();
    }

    void ShowFallback()
    {
        container.Children.Add(new TextBlock{
            Text="内置网页不可用。请检查 Microsoft Edge WebView2 Runtime。\n\n可以查看 HTML 源码，或在浏览器打开外部链接。",
            TextWrapping=TextWrapping.Wrap,Margin=new Thickness(16)
        });
    }

    bool BrowserState(Func<CoreWebView2,bool> read)
    {
        if(core==null)return false;
        try{return read(core);}catch(Exception ex) when(RuntimeFailure(ex)){return false;}
    }

    void BrowserAction(Action<CoreWebView2> action)
    {
        if(core==null)return;
        try{action(core);}catch(Exception ex) when(RuntimeFailure(ex)){Unavailable();}
    }

    public void GoBack()=>BrowserAction(target=>{if(target.CanGoBack){historyStep=true;target.GoBack();}});
    public void GoForward()=>BrowserAction(target=>{if(target.CanGoForward){historyStep=true;target.GoForward();}});
    public void Reload()=>BrowserAction(target=>target.Reload());
    public void Reset()
    {
        request++;
        CurrentUrl=null;
        RemoveBrowser();
        if(!disposed&&!available)ShowFallback();
        Changed?.Invoke();
    }

    public void Dispose()
    {
        if(disposed)return;
        disposed=true;
        Reset();
    }
}
