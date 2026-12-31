using System.Windows;
using System.Windows.Threading;
using System.Windows.Media;

namespace ClaudeTailDesk;

public partial class ActionDialog : Window
{
    readonly long deadline;
    readonly DispatcherTimer countdown=new(){Interval=TimeSpan.FromMilliseconds(250)};
    public ActionDialog(string action,Session? target,string body,long deadline=0,int local=0,int remote=0,int unverified=0,string host="Claude TailDesk",string context="")
    {
        InitializeComponent();
        this.deadline=deadline;
        var (title,explanation,yes,icon)=action switch{
            "send"=>("确认发送到原会话","以下正文将以本人身份提交一次，沿用原会话的工具权限和计费设置，可能产生费用。","确认发送一次","\uE724"),
            "draft"=>("放入原窗口草稿","下方全文将出现在远端输入框，对端可以看到和编辑。此步不会发送。","确认放入","\uE70F"),
            "trust_host"=>("启用此电脑操作","确认后将自动记住这台电脑和当前 Claude Desktop 版本，无需手动配置，即可直接切换模型和发送消息。","确认启用","\uE8D7"),
            "set_model"=>("切换远端会话模型","将通过原窗口模型菜单切换该会话的模型，不会修改本机草稿，也不会发送消息。","确认切换模型","\uE8AB"),
            "select"=>("切换远端当前会话","原窗口将切换到下方会话。只有两边都空闲且当前输入框为空时才会继续。此步不会输入文字。","确认切换","\uE8AB"),
            "clear"=>("撤回原窗口草稿","仅当原窗口仍与下方原文完全一致时才会撤回。本机编辑内容保留。","确认撤回","\uE7A7"),
            "refocus"=>("复核原编辑框","若输入框仍是上次已确认送达的正文，将仅重新聚焦并读取状态。这可能改变远端输入焦点，不会清空或发送。","确认复核","\uE72C"),
            "detach"=>("解除本机草稿关联","确认下方草稿已不在原窗口。解除后本机编辑内容保留，不会操作远端，也无法再用本次关联撤回。","解除关联","\uE7BA"),
            "pending"=>("查看待核实的原文","这是你在本机确认过的正文，尚未从原会话核实送达。请先查看最新消息，不要重复提交。","","\uE8A5"),
            "close"=>("关闭前检查草稿",$"本机有 {local} 份草稿，关闭后无法恢复。另有 {remote} 个会话可能留有远端草稿，关闭不会自动撤回。"+
                (unverified>0?$" 还有 {unverified} 份待核实原文，关闭后本机副本将丢失。":""),"仍然关闭","\uE7BA"),
            "help"=>("使用帮助与快捷键",$"{host}  ·  Claude 会话  {typeof(MainWindow).Assembly.GetName().Version!.ToString(3)}","","\uE897"),
            _=>throw new ArgumentOutOfRangeException(nameof(action))};
        Title=$"{host} · {title}";Prompt.Text=title;Mark.Text=icon;Yes.Content=yes;Description.Text=explanation;
        if(target!=null){
            TargetTitle.Text=target.Title;TargetTitle.ToolTip=target.Title;
            Project.Text=$"{host} · {context}";
            Project.ToolTip=$"{host} / {target.Group}";
            Identifier.Text=target.Id;
        }else Target.Visibility=Visibility.Collapsed;
        if(action=="send"){
            Description.Foreground=new SolidColorBrush(Color.FromRgb(144,72,26));
            No.Content="取消，保留草稿";
        }
        if(action=="close")No.Content="返回编辑";
        if(action is "help" or "pending"){
            Yes.IsEnabled=false;Yes.Visibility=Visibility.Collapsed;
            No.Content="知道了";
            if(action=="help")Height=575;
        }
        if(body!=""){
            Preview.Text=body;
            if(action!="help")MinHeight=410;
        }else{
            PreviewBorder.Visibility=Visibility.Collapsed;
            Height=MinHeight=target==null?(unverified>0?300:260):315;
        }
        if(target!=null){
            // Include the host in the visible confirmation even on narrow displays.
            MinHeight+=54;
            Height=Math.Max(Height,MinHeight);
        }
        Loaded+=(_,_)=>{
            No.Focus();
            if(deadline>0){Tick();if(IsVisible)countdown.Start();}
        };
        Closed+=(_,_)=>countdown.Stop();
        countdown.Tick+=(_,_)=>Tick();
    }
    internal void Tick()
    {
        int left=(int)Math.Ceiling((deadline-Environment.TickCount64)/1000d);
        Countdown.Text=left>0?$"还剩 {left} 秒":"本次确认已过期";
        if(left<=0){
            Yes.IsEnabled=false;
            if(IsVisible&&IsLoaded)DialogResult=false;
        }
    }
    void Approve(object sender,RoutedEventArgs e)
    {
        if(Yes.IsEnabled&&Yes.IsVisible&&(deadline==0||deadline>Environment.TickCount64))DialogResult=true;
        else DialogResult=false;
    }
}

public partial class MainWindow
{
    bool ShowPrompt(ActionDialog prompt)
    {
        if(modal)return false;
        modal=true;
        try{
            prompt.Owner=this;
            prompt.Height=Math.Min(prompt.Height,Math.Max(prompt.MinHeight,SystemParameters.WorkArea.Height-34));
            return prompt.ShowDialog()==true;
        }finally{modal=false;}
    }
    bool ConfirmAction(string action,Session? target,string text,long deadline=0)
    {
        if(testing)return offline&&SimulatedDecision(action,target,text);
        return ShowPrompt(new ActionDialog(action,target,text,deadline,host:HostName,context:target==null?HostContext:HostContext+" / "+target.Group));
    }
    bool ConfirmClose()=>ShowPrompt(new ActionDialog("close",null,"",local:LocalDraftCount,remote:RemoteDraftCount,unverified:pendingTexts.Count,host:HostName));
    void ShowHelp()
    {
        if(testing||modal)return;
        ShowPrompt(new ActionDialog("help",null,
            "继续一条原会话\n选择在线空闲的会话，输入普通文本，点「核对原窗口」。若原窗口在其他会话，先确认切换。放入草稿后，点「预览发送…」并再次核对。只有「确认发送一次」才会提交。\n\n"+
            "会话模型\n标题和工作区概览显示当前模型与推理强度。如果只能阅读，可点「一键启用操作…」，核实电脑和版本后确认启用。选择在线空闲的会话，直接点击草稿栏中的目标模型。系统会自动核对原窗口和空白输入框，等你确认后再切换。此操作保留本机草稿，不发送消息。\n\n"+
            "阅读与查找\nCtrl+K    搜索标题、项目或会话 ID\nCtrl+F    查找已加载的正文，Enter / Shift+Enter 跳转\nCtrl+D    置顶或取消置顶\nCtrl+B    展开或收起会话列表\nCtrl+＋ / − / 0    调整或恢复正文字号\nF5    刷新会话状态与消息\n\n"+
            "会话层级\n点击标题旁的箭头展开或收起子会话，数字表示收起的会话数。置顶会带上整棵子树。右上角「更多」可按项目目录分组或隐藏已归档会话。筛选时自动展开匹配路径，灰色的父会话仅供阅读。点击「显示当前会话」可回到原位置，操作前需重新核对。\n\n"+
            "消息阅读\n助手回复支持标题、加粗、行内代码、列表、引用和表格。宽表格可左右滚动。拖选可复制显示的文字，消息旁的复制按钮保留原始格式。长代码块可折叠，查找命中时自动展开。\n\n"+
            "点击会话链接可在本机只读跳转，自动展开被隐藏的目标。后台收到新回复时可在任务栏提醒（右上角菜单开关）。\n\n"+
            "工作区与网页\nCtrl+E    展开或收起右侧工作区，Esc 关闭\n在「文件」阅读当前项目的远端文件，在「变更」查看 Git 状态与差异。「概览」汇总已加载消息里的文件、网页和关联会话。\n点击文件链接可定位行号，HTML 通过本机只读服务在内置浏览器预览。网页可运行脚本，请只打开可信页面。Shift+单击或右键可复制。越界、缺失或敏感路径会回退复制。工作区不会修改远端文件或操作原窗口。\n\n"+
            "草稿与发送\nCtrl+L    定位本机草稿，回车只换行\nCtrl+Enter    仅在已放入且正文一致时打开预览\nEsc    关闭查找或取消确认\n\n"+
            "本机草稿按主机和会话隔离，关闭后清除。原窗口的草稿需单独撤回。提交后自动跟随回复，结果不明时切勿重发。仅在上一轮结束并静默 120 秒后，才能操作空闲原窗口。",host:HostName));
    }
}
