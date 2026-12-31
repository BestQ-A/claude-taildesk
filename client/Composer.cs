using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;

namespace ClaudeTailDesk;

public partial class MainWindow
{
    readonly HashSet<string> stageUnknown=[];
    string LocalText()=>Draft.Text.Replace("\r\n","\n");

    string Error(string? code)=>code switch{
        "ssh_missing"=>"本机未找到 OpenSSH 客户端（ssh.exe），请先安装或启用 Windows OpenSSH。",
        "timeout"=>$"连接 {HostName} 超时，请确认电脑已开机且网络/Tailscale 通畅后重新连接。",
        "auth"=>$"SSH 身份或主机密钥核验未通过，请确认 {HostName} 的 SSH 用户及公钥。",
        "unreachable"=>$"暂时连不上 {HostName}，请检查两台电脑的网络或 Tailscale 连接后重试。",
        "host_key"=>$"{HostName} 的 SSH 主机密钥核验未通过，请先在可信渠道核对指纹。",
        "python_missing"=>$"{HostName} 无法启动 Python 3，请检查远端安装和 PATH。",
        "host_unpinned"=>$"{HostName} 尚未确认电脑名称，仅可阅读。",
        "invalid_source"=>"会话来源未核实，仅可阅读。",
        "version_unsupported"=>$"{HostName} · Claude Desktop {actualVersion} 未经验证，仅可阅读。",
        "connection"=>"SSH 连接中断，请重新连接。窗口操作不会自动重试。",
        "host"=>$"SSH 目标不是 {HostName}，已停止。",
        "changed" or "cursor"=>"会话或页面已变化，请刷新后重新核对。",
        "source" or "missing"=>"无法读取会话目录或索引，请刷新。",
        "invalid_model"=>"模型不在当前会话源的可用列表中，请刷新后重新选择。",
        "model_unavailable"=>"原窗口的模型选择控件不可用，请重新核对原窗口。",
        "model_not_found"=>"在原窗口菜单中找不到目标模型，请刷新可用模型列表。",
        "model_ambiguous"=>"原窗口菜单中有多个匹配的模型，已停止切换。",
        "model_unverified"=>"无法确认模型切换结果，请刷新列表并核对原窗口。",
        "not_idle"=>"无法确认原窗口和目标均空闲，已暂停操作。请刷新。",
        "occupied"=>"输入框内容已变化，已保留原文。",
        "mismatch"=>"原文或按钮状态不符，未点击发送。请重新核对。",
        "concurrent"=>"另一个窗口正在操作，本次请求已停止。",
        "confirmation" or "expired"=>"确认已失效，请重新核对会话和草稿。",
        "duplicate" or "unresolved"=>"上一笔提交仍需核对，已阻止重复发送。请查看最新记录。",
        "select_unverified"=>"切换结果未确认，请稍后核对原窗口。",
        "draft_unverified" or "clear_unverified"=>"原输入框回读超时，草稿可能仍在。请稍后重新核对。",
        "version"=>"Claude Desktop 版本已变化，暂时仅能阅读。",
        "secret"=>"草稿疑似含凭据，未放入原窗口。请检查后再操作。",
        "text"=>"仅支持普通文本，请检查长度、首尾空白和命令前缀。",
        "ambiguous"=>"没有唯一匹配的会话链接，已停止。",
        "window_count" or "offscreen"=>"未找到唯一可见的 Claude Desktop 窗口（可能已最小化到托盘、未打开或打开了多个窗口）。",
        "desktop_launch" or "desktop_setup" or "desktop_register" or "desktop_ui" or "desktop"=>
            $"无法连接到 {HostName} 的桌面窗口，请确认 {HostName} 已登录桌面且未锁屏。",
        _=>"操作结果未确认，请核对原会话，避免重复提交。"
    };

    static string ValidateText(string text)
    {
        if(text.Length==0)return "";
        if(text.Length>12000)return "正文超过 12,000 个字符，请缩短后再放入。";
        if(text!=text.Trim())return "请先去掉正文首尾的空格或换行。";
        if(text[0] is '/' or '!' or '#'||text.StartsWith("<system-reminder>",StringComparison.Ordinal)||
           text.Any(c=>char.IsControl(c)&&c!='\n'&&c!='\t'))return "仅支持普通文本，不能以命令或系统标记开头。";
        return "";
    }
    void SetLocalDraft(string text)
    {
        loadingDraft=true;
        try{
            // Keep undo history private to the current conversation.
            Draft.IsUndoEnabled=false;Draft.Text=text;Draft.IsUndoEnabled=true;
            Draft.CaretIndex=Draft.Text.Length;
        }finally{loadingDraft=false;}
    }
    void ChangeDraft(string value)
    {
        Draft.Focus();Draft.SelectAll();Draft.SelectedText=value;
        Draft.CaretIndex=Draft.Text.Length;
    }
    void DraftChanged(object sender,TextChangedEventArgs e)
    {
        if(!active||loadingDraft||chosen==null)return;
        retainedDrafts.Remove(chosen.Id);
        var value=LocalText();
        var existed=drafts.ContainsKey(chosen.Id);
        if(value=="")drafts.Remove(chosen.Id);
        else drafts[chosen.Id]=value;
        if(existed!=(value!="")){
            Decorate(chosen);
            if(DraftsOnly.IsChecked==true)Refilter();
            else UpdateDraftTab();
        }
        UpdateComposer();
    }
    void UpdateDraftTab()
    {
        int n=(tree?.Candidates??all).Count(HasDraft);
        DraftsOnly.Content=$"草稿 {n}";
        if(chosen!=null)Decorate(chosen);
    }
    void ClearDraftClick(object sender,RoutedEventArgs e)
    {
        if(chosen!=null&&!locking&&LocalText()!=""){ChangeDraft("");Notify("已清空本机草稿，Ctrl+Z 可撤销。");}
    }
    void TrimDraftClick(object sender,RoutedEventArgs e)
    {
        if(chosen==null||locking)return;
        string original=LocalText(),trimmed=original.Trim();
        if(original==trimmed)return;
        ChangeDraft(trimmed);
        Notify("已去除首尾空白，Ctrl+Z 可撤销");
    }
    void RestoreClick(object sender,RoutedEventArgs e)
    {
        if(busy||chosen==null||!staged.TryGetValue(chosen.Id,out var held))return;
        if(window is {Blank:true}&&window.Current==chosen.Id&&WindowAllowed(chosen)){
            if(!ConfirmAction("detach",chosen,held))return;
            staged.Remove(chosen.Id);stageUnknown.Remove(chosen.Id);window=null;
            UpdateDraftTab();
            if(DraftsOnly.IsChecked==true)Refilter();
            Toggle();Notify("已解除本机关联。再次放入前需重新核对。");
            return;
        }
        ChangeDraft(held);Notify("已恢复放入时的本机原文，Ctrl+Z 可撤销。");
    }
    void ExitClick(object sender,RoutedEventArgs e)
    {
        if(busy)return;
        window=null;ShowAlert("");Toggle();Status.Text="已回到只读，原窗口内容保持不变。";
    }

    string ReadOnlyReason(Session item)
    {
        if(!connected)return "连接中断，暂时只能编辑本机草稿。";
        if(WriteProtection is string protection)return Error(protection);
        if(!Listed)return "已暂停原窗口操作。";
        if(blocked.Contains(item.Id))return "上次提交仍需核对，请先查看最新消息。";
        if(item.Archived)return "已归档，仅可阅读和起草。";
        if(item.BlockedReason=="ambiguous_file"||item.State=="missing")return "不能唯一核实原记录，请刷新列表。";
        if(item.State=="history")return $"历史会话未在线。请先在 {HostName} 打开原会话。";
        if(item.State=="busy")return "原会话正在执行。可开启跟随更新，等待本轮完成。";
        if(item.State=="waiting")return $"原会话正在等待确认，请在 {HostName} 处理。";
        if(item.State!="idle")return "无法核实原进程状态，请刷新列表。";
        if(item.BlockedReason=="recent"&&!item.Ready){
            long left=SecondsLeft(item);
            return left>0?$"上轮刚结束，静默期还需约 {left} 秒，结束后自动刷新。":$"静默期已到，等待 {HostName} 确认就绪。";
        }
        if(item.BlockedReason=="clock")return $"活动时间异常。请在 {HostName} 核对时间，当前只读。";
        if(item.BlockedReason=="duplicate_title")return "存在重复标题或空标题，无法唯一定位原会话。";
        if(item.BlockedReason=="queued")return $"原会话有排队或待处理任务，请先在 {HostName} 核对。";
        if(!item.Ready||!pageOk)return "上一轮或记录归属未核实，请稍后刷新。";
        if(deferred)return "新旧记录未能衔接，请先查看最新。";
        return "";
    }

    // All UI routes re-evaluate the same session, draft and receipt gates before any request.
    bool CanControl(Session item)=>chosen?.Id==item.Id && Listed && ReadOnlyReason(item)=="" &&
        all.Any(s=>s.Id==item.Id&&s.Ready&&s.Online&&s.Title==item.Title&&s.Project==item.Project);
    bool WindowAllowed(Session item)=>CanControl(item)&&window is {Composer:true,Callable:true} w&&VersionAllowed(w.Version)&&
        all.Any(s=>s.Id==w.Current&&s.Ready&&s.Online)&&!blocked.Contains(w.Current);
    bool CanSubmit(Session item,string value)=>WindowAllowed(item)&&window!.Current==item.Id&&
        window.Enabled&&window.Callable&&!window.Blank&&value.Length>0&&ValidateText(value)==""&&
        staged.TryGetValue(item.Id,out var held)&&held==value;

    bool CanSwitchModel=>chosen is Session item&&CanControl(item)&&WindowAllowed(item)&&
        window is {Blank:true,ModelCallable:true}&&window.Current==item.Id&&!staged.ContainsKey(item.Id);

    bool CanPickModelDirect=>chosen is Session item&&CanControl(item)&&!staged.ContainsKey(item.Id)&&
        (window==null||CanSwitchModel);

    string LockedDesktopHint=>$"{HostName} 当前已锁屏或远程桌面已断开，请先解锁 {HostName} 桌面后再操作。";

    string ModelHint(Session item)
    {
        if(window is {Logon:true,Composer:false})return LockedDesktopHint;
        if(CanSwitchModel)return "点击模型后将先请你确认，再通过原窗口切换（不发送消息）";
        if(WriteProtection=="version_unsupported")return $"当前 {HostName} 运行 Claude Desktop {actualVersion}（版本只读）";
        string reason=ReadOnlyReason(item);
        if(reason!="")return reason;
        if(window==null)return staged.ContainsKey(item.Id)?"请先核对之前放入的草稿。":
            "点击模型后将自动核对原窗口并请你确认切换（不发送消息）";
        if(window.Current!=item.Id)return "原窗口正在查看其他会话，请先切换原会话";
        if(!window.Blank||staged.ContainsKey(item.Id))return "原窗口输入框已有内容，请先撤回或发送后再切换模型";
        if(!window.ModelCallable)return "未在原窗口找到唯一的模型选择控件，暂不可切换";
        return "当前窗口状态未通过核对，请重新核对原窗口";
    }

    void ModelPickerClick(object sender,RoutedEventArgs e)
    {
        if(chosen==null||busy||modal)return;
        var menu=BuildModelMenu();
        menu.IsOpen=true;
    }
    ContextMenu BuildModelMenu()
    {
        var menu=new ContextMenu{PlacementTarget=ModelPicker,Placement=PlacementMode.Top};
        if(chosen is not Session item)return menu;
        bool canPick=CanPickModelDirect;
        void AddOption(ItemsControl parent,ModelOption opt){
            bool current=string.Equals(opt.Id,item.Model,StringComparison.Ordinal);
            var row=new MenuItem{Header=opt.Label.Replace("_","__"),ToolTip=opt.Id,Tag=opt,IsChecked=current,
                IsEnabled=canPick&&!current};
            row.Click+=async (_,_)=>{
                if(ReferenceEquals(chosen,item))await SwitchModelAsync(opt);
            };
            parent.Items.Add(row);
        }
        if(item.Model!=""&&!availableModels.Any(m=>m.Id==item.Model))
            AddOption(menu,new(item.Model,item.DisplayModel));
        foreach(var opt in availableModels.Where(m=>m.Section!="overflow"))AddOption(menu,opt);
        if(availableModels.Any(m=>m.Section=="overflow")){
            if(menu.Items.Count>0)menu.Items.Add(new Separator());
            ItemsControl parent=menu;
            if(availableModels.Count>8){
                parent=new MenuItem{Header="更多模型"};
                menu.Items.Add(parent);
            }
            foreach(var opt in availableModels.Where(m=>m.Section=="overflow"))AddOption(parent,opt);
        }
        if(menu.Items.Count==0)menu.Items.Add(new MenuItem{Header="当前会话源暂无模型记录",IsEnabled=false});
        menu.Items.Add(new Separator());
        menu.Items.Add(new MenuItem{Header=ModelHint(item),IsEnabled=false});
        if(WriteProtection is "version_unsupported" or "host_unpinned"){
            if(CanQuickTrustHost){
                var enable=new MenuItem{Header="一键启用此电脑操作…",Tag="quick_trust"};
                enable.Click+=async (_,_)=>{
                    if(ReferenceEquals(chosen,item))await TrustCurrentHostAsync();
                };
                menu.Items.Add(enable);
            }
            var manage=new MenuItem{Header="管理主机与 Tailscale…",IsEnabled=!HostSwitchBlocked};
            manage.Click+=async (_,_)=>await ManageHosts(false);
            menu.Items.Add(manage);
        }else if(window==null&&ReadOnlyReason(item)==""){
            var check=new MenuItem{Header="立即核对原窗口"};
            check.Click+=CheckClick;
            menu.Items.Add(check);
        }
        return menu;
    }

    async Task SwitchModelAsync(ModelOption targetOption)
    {
        if(busy||modal||chosen is not Session target||!CanPickModelDirect||
           targetOption.Id==target.Model||!availableModels.Contains(targetOption))return;
        string id=target.Id;
        if(window==null){
            await CheckSessionAsync(id);
            if(closed||chosen?.Id!=id)return;
            if(chosen.Model==targetOption.Id){Notify($"当前已是 {targetOption.Label}");return;}
            if(!CanSwitchModel){
                if(alert=="")ShowAlert(ModelHint(chosen));
                return;
            }
            target=chosen;
        }
        var snapshot=window;
        bool Allowed()=>!busy&&!modal&&chosen?.Id==id&&chosen.Model==target.Model&&ReferenceEquals(window,snapshot)&&
            CanSwitchModel&&targetOption.Id!=target.Model&&availableModels.Contains(targetOption);
        if(!Allowed())return;
        string currentLabel=target.ModelSummary==""?"未知":target.ModelSummary;
        if(!ConfirmAction("set_model",target,$"当前模型：{currentLabel}\n目标模型：{targetOption.Label}\n目标 ID：{targetOption.Id}")||
           !Allowed())return;
        Follow.IsChecked=false;
        await Run($"正在切换模型为 {targetOption.Label}…",async()=>{
            ShowAlert("");
            Reply result;
            try{result=await Request(new{action="set_model",id,current=id,model=targetOption.Id});}
            finally{window=null;}
            if(result.Error!=null){ReportError(result.Error);return;}
            if(!result.Switched||result.Current!=id||result.Model!=targetOption.Id||
               !await LoadList()||chosen?.Id!=id||chosen.Model!=targetOption.Id||chosen.State=="missing"){
                ReportError("model_unverified");return;
            }
            Status.Text="模型已更新，操作前请重新核对原窗口。";
            Notify($"已切换模型：{targetOption.Label}");
        },remote:true);
    }

    void UpdateComposer()
    {
        bool enableHost=CanQuickTrustHost&&chosen!=null;
        EnableHost.Visibility=ShowIf(enableHost);
        EnableHost.IsEnabled=enableHost&&!busy&&!modal;
        ModelPicker.Visibility=ShowIf(chosen!=null);
        ModelPicker.IsEnabled=chosen!=null&&!busy&&!modal;
        if(chosen is not Session target)return;
        string id=target.Id;
        var text=LocalText();
        bool has=staged.TryGetValue(id,out var held),on=window?.Current==id;
        var validation=ValidateText(text);
        string reason=ReadOnlyReason(target);
        bool can=reason==""&&WindowAllowed(target);
        bool occupied=can&&on&&!window!.Blank;
        bool stage=can&&on&&window!.Blank&&!has;
        bool select=can&&!on&&window!.Blank&&window.Links.Count(x=>x==id)==1;
        bool send=occupied&&has&&CanSubmit(target,text);
        bool restore=occupied&&has&&text!=held;
        bool detach=can&&on&&window!.Blank&&has;
        bool refocus=occupied&&!has&&window!.Logon&&lastDelivery.GetValueOrDefault(id)=="replied";
        bool armed=window!=null;
        DraftCount.Text=text.Length==0?"":$"{text.Length:N0} / 12,000";
        DraftCount.Foreground=Ink(validation!=""?"#AD512A":"#677877");
        DraftHint.Visibility=ShowIf(text=="");
        ClearDraft.Visibility=ShowIf(text!="");
        TrimDraft.IsEnabled=!locking&&text.Length>0&&text!=text.Trim();
        TrimDraft.Visibility=ShowIf(TrimDraft.IsEnabled);
        DraftTitle.Text=has?(stageUnknown.Contains(id)?"远端草稿待核实":text==held?"草稿已放入原窗口":"本机内容已修改"):"本机草稿";
        DraftTitle.Foreground=Ink(has?"#985322":"#304B48");
        ModelCaption.Text=target.DisplayModel==""?"模型":ModelPicker.MaxWidth>=165?target.ModelSummary:target.DisplayModel;
        ModelPicker.ToolTip=$"当前模型：{target.DisplayModel}\nID：{target.Model}\n推理强度：{target.EffortLabel}\n{ModelHint(target)}";
        LocalIcon.Visibility=ShowIf(!armed);
        LocalHint.Visibility=ShowIf(!armed&&showLocalHint);
        LocalHint.Text=has?"远端草稿仍需核对":"仅保存在本机内存";
        LocalIcon.ToolTip=LocalHint.Text;
        ExitMode.Visibility=ShowIf(armed);ExitMode.IsEnabled=!busy;
        Check.Style=(Style)FindResource(enableHost||armed||reason!=""?"Quiet":"Primary");
        Check.Content=enableHost||reason!=""?"刷新状态":armed?"重新核对":"核对原窗口";
        Check.ToolTip=reason!=""?"刷新会话状态与最新记录，不操作原窗口":$"读取 {HostName} 窗口状态，不切换或输入";
        Check.IsEnabled=!busy&&connected&&Listed;
        void Option(Button button,bool show,bool allowed=true){
            button.Visibility=ShowIf(show);button.IsEnabled=show&&allowed&&!busy;
        }
        Option(SelectRemote,select);
        Option(Stage,stage,text!=""&&validation=="");
        Option(Undo,occupied&&has);
        Restore.Content=detach?"解除关联…":"恢复原文";
        Option(Restore,restore||detach);
        Option(SubmitOriginal,send);
        Option(Refocus,refocus);
        string help=reason;
        bool warn=reason!=""&&target.State is not ("history" or "busy");
        if(reason==""){
            if(!armed)help=has?"请先核对之前放入的草稿。":text==""?"":"核对原窗口后，才能放入草稿。";
            else if(!VersionAllowed(window!.Version)){help=Error("version");warn=true;}
            else if(!window.Composer||!window.Callable){help="原窗口没有唯一可用的输入框及发送控件，已暂停。";warn=true;}
            else if(!can){help="原窗口当前会话未确认空闲，暂时不能切换或输入。";warn=true;}
            else if(!on){
                help=select?$"{HostName} 正在查看其他会话。请先切换。":
                    !window.Blank?"原窗口已有内容，保留现场。先处理原草稿。":Error("ambiguous");
                warn=!select;
            }else if(stage)help="已核对原会话，输入框为空。放入草稿不会发送。";
            else if(detach){help="原窗口显示为空。请先复查，确定草稿已不在远端后才能解除关联。";warn=true;}
            else if(restore){help="草稿已修改。恢复放入时的原文，或先撤回远端草稿。";warn=true;}
            else if(send)help="发送前将再次比对原文，并请你确认目标与费用。";
            else if(refocus){help="锁屏下可能显示上次的文字。可复核编辑框，不会清空或重发。";warn=true;}
            else{help="原窗口已有内容或按钮状态不符，已保留原文。";warn=true;}
            if(armed&&window!.Logon&&!warn&&!refocus)help+="  ·  锁屏可能延迟";
        }
        if(validation!=""&&!restore){help=validation;warn=true;}
        if(window is {Logon:true,Composer:false}){help=LockedDesktopHint;warn=true;}
        RemoteInfo.Text=help;
        RemoteInfo.Foreground=Ink(warn?"#96521D":"#566E6A");
        RemoteInfo.Visibility=ShowIf(help!="");
        UpdateDeliveryBar();
    }

    async void CheckClick(object sender,RoutedEventArgs e)
    {
        if(chosen is not Session target || busy || !Listed)return;
        if(ReadOnlyReason(target)!=""){await Run("正在刷新状态…",()=>Refresh());return;}
        await CheckSessionAsync(target.Id);
    }
    Task CheckSessionAsync(string id)=>Run("正在核对原会话和窗口…",async()=>{
        window=null;
        if(!await LoadList()||chosen?.Id!=id||!Listed)return;
        await Page(false,poll:true);
        if(chosen?.Id!=id||!CanControl(chosen))return;
        await CheckWindow();
    },remote:true);
    async Task CheckWindow()
    {
        var r=await Request(new{action="check"});
        window=r.Error==null?r:null;
        if(r.Error!=null){ReportError(r.Error);return;}
        if(chosen!=null&&r.Current==chosen.Id&&r.Composer&&r.Blank&&staged.ContainsKey(chosen.Id)){
            // A slow lock-screen update may still arrive. Keep the staged original until
            // an exact withdrawal or a confirmed send has been observed.
            stageUnknown.Add(chosen.Id);
        }
        Status.Text=$"已核对 Claude Desktop {r.Version}   ·   未发送";
    }
    void ReportError(string? error)
    {
        if(!connected)return;
        ShowAlert(Error(error));Status.Text="操作已暂停，请先核对当前状态。";
    }
    async Task Operate(string action)
    {
        if(busy||modal||chosen is not Session target||!WindowAllowed(target)||window==null)return;
        string id=target.Id;
        string text=action=="clear"?staged.GetValueOrDefault(id,""):action=="draft"?LocalText():"";
        var snapshot=window;
        bool Allowed()=>WindowAllowed(target)&&ReferenceEquals(window,snapshot)&&action switch{
            "select"=>snapshot.Current!=id&&snapshot.Blank&&snapshot.Links.Count(x=>x==id)==1,
            "draft"=>snapshot.Current==id&&snapshot.Blank&&snapshot.Callable&&!staged.ContainsKey(id)&&text.Length>0&&text==LocalText()&&ValidateText(text)=="",
            "clear"=>snapshot.Current==id&&!snapshot.Blank&&text!=""&&staged.GetValueOrDefault(id)==text,
            "refocus"=>snapshot.Current==id&&snapshot.Logon&&!snapshot.Blank&&!staged.ContainsKey(id)&&lastDelivery.GetValueOrDefault(id)=="replied",
            _=>false};
        if(!Allowed()||!ConfirmAction(action,target,text)||!Allowed())return;
        Follow.IsChecked=false;
        await Run(action=="draft"?"正在放入并回读原草稿…":"正在核实原窗口…",async()=>{
            ShowAlert("");
            var r=await Request(new{action,id,current=snapshot.Current,text});
            if(action=="draft"&&(r.Staged||Connection.IsDisconnect(r.Error)||r.Error is "draft_unverified" or "desktop_ui" or "desktop" or "ui_read")){
                staged[id]=text;
                if(r.Staged)stageUnknown.Remove(id);else stageUnknown.Add(id);
                UpdateDraftTab();
            }
            window=null;
            if(!connected)return;
            await CheckWindow();
            if(!connected)return;
            if(r.Error!=null){ReportError(r.Error);return;}
            if(window==null||window.Current!=id||r.Current!=id){ReportError("changed");return;}
            if(action=="clear"&&r.Cleared&&window.Blank){
                staged.Remove(id);stageUnknown.Remove(id);UpdateDraftTab();
                if(DraftsOnly.IsChecked==true)Refilter();
                Status.Text="已撤回远端草稿。本机内容保持不变。";
            }else if(action=="draft"&&r.Staged&&!window.Blank)Status.Text="已放入草稿，尚未发送。";
            else if(action=="select"&&r.Selected)Status.Text="已切换至选中的原会话。";
            else if(action=="refocus")Status.Text=window.Blank?"复核后输入框为空，未写入。":"原输入框仍有内容，未更改。";
            else ReportError(null);
        },true);
    }
    async void SwitchClick(object sender,RoutedEventArgs e)=>await Operate("select");
    async void StageClick(object sender,RoutedEventArgs e)=>await Operate("draft");
    async void UndoClick(object sender,RoutedEventArgs e)=>await Operate("clear");
    async void RefocusClick(object sender,RoutedEventArgs e)=>await Operate("refocus");
}
