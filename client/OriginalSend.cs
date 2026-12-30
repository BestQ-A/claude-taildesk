using System.Windows;
using System.Windows.Controls;

namespace ClaudeTailDesk;

internal sealed class SendOnce
{
    int running;
    public async Task<Reply> RunAsync(string id,string text,Func<object,Task<Reply>> call,
        Func<bool> matches,Func<long,bool> confirm,Action<string> onCommit)
    {
        if(Interlocked.Exchange(ref running,1)!=0)return new Reply{Error="concurrent"};
        try
        {
            if(!matches())return new Reply{Error="changed"};
            // Start the local limit before prepare. The remote ticket has its own hard expiry.
            long deadline=Environment.TickCount64+90000;
            var ready=await call(new{action="prepare",id,current=id,text});
            if(ready.Error!=null)return ready;
            if(!ready.Eligible||ready.Current!=id||string.IsNullOrEmpty(ready.Ticket)||
                ready.Attempt.Length!=32||!ready.Attempt.All(Uri.IsHexDigit))return new Reply{Error="mismatch"};
            if(Environment.TickCount64>=deadline||!matches()||!confirm(deadline)||!matches()||Environment.TickCount64>=deadline){
                await call(new{action="cancel",id});
                return new Reply{Error=Environment.TickCount64>=deadline?"expired":"cancelled"};
            }
            onCommit(ready.Attempt);
            return await call(new{action="commit",current=id,id,text,ticket=ready.Ticket,decision="confirm-original-send-v1"});
        }
        finally {Interlocked.Exchange(ref running,0);}
    }
}

public partial class MainWindow
{
    readonly SendOnce sendOnce=new();
    readonly HashSet<string> blocked=[];
    readonly Dictionary<string,string> attempts=new(),lastDelivery=new();
    readonly Dictionary<string,long> waitingSince=new();
    readonly HashSet<string> thisRunReplies=[];
    // Kept in memory only until the human input itself is observed in this attempt.
    // No action from this read-only view can resend or restage an uncertain request.
    readonly Dictionary<string,string> pendingTexts=new();
    // A transport loss retains the editable draft too. Any later edit breaks this
    // association, even if the user eventually types the identical text again.
    readonly HashSet<string> retainedDrafts=[];
    void ReviewPendingClick(object sender,RoutedEventArgs e)
    {
        if(testing||modal||locking||chosen is not Session item||!pendingTexts.TryGetValue(item.Id,out var text))return;
        ShowPrompt(new ActionDialog("pending",item,text,host:HostName,context:HostContext+" / "+item.Group));
    }

    void ShowDelivery(string id,string state,string attempt="")
    {
        // A previous success on the same session cannot acknowledge a new timeout.
        if(attempts.TryGetValue(id,out var expected)){
            if(expected!=attempt)state=state=="conflict"?"conflict":"pending";
            else if(state is "received" or "responding" or "replied" or "refused"){
                if(retainedDrafts.Remove(id)&&state!="refused"&&drafts.TryGetValue(id,out var draft)&&
                    draft==pendingTexts.GetValueOrDefault(id)){
                    drafts.Remove(id);
                    if(chosen?.Id==id)SetLocalDraft("");
                    UpdateDraftTab();
                    if(DraftsOnly.IsChecked==true)AllTab.IsChecked=true;
                }
                if(state!="refused")pendingTexts.Remove(id);
                if(state is "replied" or "refused")attempts.Remove(id);
                if(state=="replied")thisRunReplies.Add(id);
            }
        }
        if(state is "pending" or "conflict" or "received" or "responding")blocked.Add(id);
        else blocked.Remove(id);
        if(state=="pending")waitingSince.TryAdd(id,Environment.TickCount64);
        else waitingSince.Remove(id);
        if(chosen?.Id==id){
            if(hasDeliverySnapshot && state=="replied" && lastDelivery.TryGetValue(id,out var before) && before!="replied")
                Remind();
            hasDeliverySnapshot=true;
        }
        lastDelivery[id]=state;
        if(chosen?.Id==id){Decorate(chosen);UpdateDeliveryBar();}
    }
    void UpdateDeliveryBar()
    {
        if(chosen==null){DeliveryBar.Visibility=Visibility.Collapsed;return;}
        string id=chosen.Id;
        string state=lastDelivery.GetValueOrDefault(id,"none");
        bool late=waitingSince.TryGetValue(id,out var began)&&Environment.TickCount64-began>=45000;
        bool warning=state is "conflict" or "refused"||late;
        string message=state switch{
            "pending"=>late?"送达尚未确认。请查看最新记录，程序不会重发。":"正在核对本次消息是否已写入原会话，请勿重复发送。",
            "received"=>"原会话已记录本人消息，正在等待对应回复。",
            "responding"=>"已确认本人消息，Claude 正在回复。",
            "replied" when thisRunReplies.Contains(id)&&!drafts.ContainsKey(id)=>"已核实本次消息和关联回复。",
            "replied" when !drafts.ContainsKey(id)&&!staged.ContainsKey(id)&&window==null=>"上次提交已核实，本人消息和回复均已记录。",
            "conflict"=>$"原转录变化或回复归属不明。已阻止再次提交，请核对 {HostName}。",
            "refused"=>"上次提交在点击前被拦截，请重新核对目标与原文。",
            _=>""
        };
        ReviewPending.Visibility=ShowIf(pendingTexts.ContainsKey(id));
        ReviewPending.IsEnabled=!locking;
        DeliveryInfo.Text=message;
        DeliveryBar.Visibility=ShowIf(message!="");
        DeliveryBar.Background=Ink(warning?"#FFF3E3":"#ECF6F2");
        DeliveryInfo.Foreground=DeliveryIcon.Foreground=Ink(warning?"#8A481D":"#236456");
        DeliveryIcon.Text=warning?"\uE7BA":state=="replied"?"\uE73E":"\uE895";
    }
    async void SubmitClick(object sender,RoutedEventArgs args)=>await Submit();
    async Task Submit()
    {
        if(busy||modal||testing&&!offline||chosen is not Session target||!SubmitOriginal.IsEnabled||
           SubmitOriginal.Visibility!=Visibility.Visible)return;
        string id=target.Id,text=LocalText();
        var snapshot=window;
        bool Matches()=>ReferenceEquals(window,snapshot)&&CanSubmit(target,text)&&LocalText()==text;
        if(!Matches())return;
        bool wasFollowing=Follow.IsChecked==true;
        Follow.IsChecked=false;
        await Run("正在比对原编辑框、目标与完整正文…",async()=>{
            bool attempted=false;
            ShowAlert("");
            var result=await sendOnce.RunAsync(id,text,Request,Matches,deadline=>ConfirmAction("send",target,text,deadline),
                attempt=>{
                    attempted=true;attempts[id]=attempt;thisRunReplies.Remove(id);window=null;
                    ShowDelivery(id,"pending",attempt);
                    Status.Text="已确认，正在提交一次。此操作不会自动重试。";
                });
            if(!attempted){
                if(!connected)return;
                Follow.IsChecked=wasFollowing;
                if(result.Error=="cancelled"){Status.Text="已取消发送，原窗口草稿保留。";return;}
                window=null;
                if(result.Delivery!="none")ShowDelivery(id,result.Delivery,result.Attempt);
                ReportError(result.Error);return;
            }
            if(result.Error is "changed" or "not_idle" or "concurrent" or "mismatch" or "version"
                or "window_count" or "offscreen" or "text" or "secret" or "expired" or "confirmation"
                or "unresolved" or "duplicate" or "version_unsupported" or "host_unpinned" or "invalid_source"){
                attempts.Remove(id);
                ShowDelivery(id,result.Delivery,result.Attempt);
                ReportError(result.Error);return;
            }
            // Once commit may have reached the other machine, this session stays blocked
            // until the matching receipt is observed. Never infer delivery from a click.
            pendingTexts[id]=text;
            staged.Remove(id);stageUnknown.Remove(id);
            ShowDelivery(id,"pending",attempts[id]);
            if(Connection.IsDisconnect(result.Error)){
                retainedDrafts.Add(id);
                UpdateDraftTab();return;
            }
            drafts.Remove(id);
            SetLocalDraft("");UpdateDraftTab();
            if(DraftsOnly.IsChecked==true)AllTab.IsChecked=true;
            Follow.IsChecked=true;
            if(result.Error!=null)Status.Text="提交结果暂时不明，正在只读核对。不会重发。";
            await Page(false,forceLatest:true);
        },true);
    }
}
