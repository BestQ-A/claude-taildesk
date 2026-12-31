using System.Text.Json;
using System.Text;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Threading;

namespace ClaudeTailDesk;

// A closed in-process transport for --sample / --self-test. No SSH, file reads, UIA or clipboard.
public partial class MainWindow
{
    const string Example="保留这两个用例，把验证结果补进发布说明。";
    const string MockAttempt="aa11bb22cc33dd44aa11bb22cc33dd44";
    const string OtherAttempt="dd11ee22ff33aa44bb11cc22dd33ee44";
    const string SampleId="local_00000000-0000-4000-8000-000000000001";
    readonly List<string> simulatedCalls=[];
    readonly List<(string Action,string Id,string Path)> workspaceCalls=[];
    Func<string,string,Task<JsonElement>?>? delayedWorkspace;
    bool fakeNonGit;
    const string DemoHtml="reports/coordinates.html",DemoFile="docs/spec/overview.md";
    const string DemoWeb="https://example.invalid/guide";
    static readonly string DemoCode=string.Join("\n",Enumerable.Range(1,80).Select(i=>$"const step{i:00} = {i};"));
    const string DemoMarkdown="## 首帧回归报告\n\n**结论**  先绘制窗口，再加载索引。\n\n"+
        "| 验证项 | 调整前 | 调整后 |\n| --- | ---: | ---: |\n| 窗口可见 | 380 ms | 82 ms |\n| 索引就绪 | 420 ms | 414 ms |\n\n"+
        "### 验收范围\n- [x] 历史消息可读\n- [x] 切换项目后草稿独立\n- [ ] 低功耗模式复测";
    Task<JsonElement> FakeWorkspaceRead(string action,string id,string path)
    {
        if(!offline&&!sample)throw new InvalidOperationException();
        workspaceCalls.Add((action,id,path));
        if(delayedWorkspace?.Invoke(action,path) is {} delay)return delay;
        static Task<JsonElement> Result(object data)=>Task.FromResult(JsonSerializer.SerializeToElement(data,WorkspaceFormat));
        if(fakeOffline)return Result(new{error="connection"});
        if(path==".env")return Result(new{error="blocked_secret"});
        if(action=="fs_list"){
            string[] names=path switch{
                ""=>["docs/","reports/","src/",".env","README.md","logo.png"],
                "docs"=>["spec/","first-frame.md"],
                "docs/spec"=>["overview.md"],
                "reports"=>["coordinates.html","index.html"],
                "src"=>["app.ts","scene.ts"],
                _=>[]
            };
            var entries=names.Select(name=>{
                bool dir=name.EndsWith('/');
                string item=name.TrimEnd('/');
                int size=dir?0:item switch{
                    "README.md" or "first-frame.md"=>Encoding.UTF8.GetByteCount(DemoMarkdown),
                    "logo.png"=>68,".env"=>72,_=>2048};
                return new FileEntry(item,(path==""?"":path+"/")+item,dir?"dir":"file",size,item==".env",Path.GetExtension(item));
            }).ToArray();
            return Result(new DirectoryPage(entries,entries.Length,false,PathHash("E:/projects/"+chosen!.Project)));
        }
        if(action=="fs_read"){
            if(path=="logo.png")return Result(new{kind="image",size=68,
                base64="iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAQAAAC1HAwCAAAAC0lEQVR42mNk+A8AAQUBAScY42YAAAAASUVORK5CYII="});
            if(path=="data.bin")return Result(new{kind="binary",size=300});
            if(path=="large.jpg")return Result(new{kind="too_large",size=3000000});
            string? content=path switch{
                DemoFile=>DemoMarkdown+"\n\n"+DemoCode,
                "README.md" or "docs/first-frame.md"=>DemoMarkdown,
                "src/app.ts" or "src/scene.ts"=>DemoCode,
                DemoHtml or "reports/index.html"=>"<html><h1>示例报告</h1></html>",
                _=>null
            };
            return content==null?Result(new{error="missing"}):Result(new{kind="text",content,size=Encoding.UTF8.GetByteCount(content)});
        }
        if(action=="fs_raw"&&path is DemoHtml or "reports/index.html"){
            byte[] html=Encoding.UTF8.GetBytes("<html><h1>示例报告</h1></html>");
            return Result(new{mime="text/html",size=html.Length,base64=Convert.ToBase64String(html)});
        }
        if(action=="git_status"){
            if(fakeNonGit)return Result(new{isGit=false,reason="not_git"});
            return Result(new GitPage(true,[
                new("src/app.ts"," M",false,true,false),new("docs/first-frame.md","A ",true,false,false),
                new(".env","??",false,true,true),new("large.txt","??",false,true,false)
            ],"feature/first-frame",2,1,4,false,null));
        }
        if(action=="git_diff"){
            const string patch="--- a/src/app.ts\n+++ b/src/app.ts\n@@ -1,3 +1,3 @@\n-  await loadIndex();\n   drawWindow();\n+  await loadIndex();";
            bool large=path=="large.txt";
            return Result(new{diff=large?string.Concat(Enumerable.Repeat("+sample line\n",20000)):patch,truncated=large});
        }
        return Result(new{error="missing"});
    }
    readonly Queue<string> decisions=new();
    string fakeDraft="",fakeTarget=SampleId,fakeDelivery="none",fakeReceipt="";
    bool fakeOffline,fakeTimeout,fakeCancelDisconnect;
    bool fakeForeground=true;
    int fakeFlashStarts;
    uint fakeFlashFlags;
    long? fakeTick;
    List<Session>? fakeList;
    List<Turn>? fakeRows;
    string? fakeError;
    readonly DateTimeOffset fakeNow=DateTimeOffset.Now;
    List<Session> Examples()
    {
        var items=new (string title,string project,string state,int minutes)[]{
            ("检查桌面端发布流程","desktop-client","idle",3),
            ("优化启动速度和首屏加载","desktop-client","busy",10),
            ("整理渲染模块的测试用例","render-kit","idle",42),
            ("校对接口文档与示例","sdk-docs","waiting",78),
            ("排查安装包签名问题","desktop-client","history",254),
            ("新增键盘快捷键","editor","history",1610),
            ("同步构建依赖版本","build-tools","history",1771),
            ("梳理日志目录结构","tools","history",2789),
            ("对比两次构建产物","desktop-client","history",3850),
            ("归档开发环境记录","tools","history",4900)
        };
        return items.Select((e,i)=>new Session(SampleId[..^3]+(i+1).ToString("000"),e.title,e.project,i==9,
            fakeNow.AddMinutes(-e.minutes).ToUnixTimeMilliseconds(),true,e.state=="idle",1,e.state)).ToList();
    }
    List<Session> TreeExamples()
    {
        static string Id(int n)=>SampleId[..^3]+n.ToString("000");
        Session Row(int n,int parent,string title,string project,string state,int minutes,string kind="child")
            =>new(Id(n),title,project,state=="archive",fakeNow.AddMinutes(-minutes).ToUnixTimeMilliseconds(),
                true,state=="idle",1,state=="archive"?"history":state){
                    ParentId=parent==0?"":Id(parent),SpawnKind=parent==0?"":kind};
        return [
            Row(101,0,"桌面端研发计划","desktop-client","history",180),
            Row(102,101,"渲染性能回归","render-kit","busy",5,"handoff"),
            Row(103,102,"排查首帧耗时","render-kit","idle",10),
            Row(104,103,"对比启动耗时与内存峰值","profiling","history",12,"fork"),
            Row(105,101,"兼容性验证","desktop-client","history",80),
            Row(106,105,"旧版窗口对照","desktop-client","archive",220,"side"),
            Row(107,106,"测试日志","tools","archive",225),
            Row(108,101,"侧边讨论 · 旧版交互","design","archive",1,"side"),
            Row(109,0,"整理接口使用示例","sdk-docs","idle",2),
            Row(110,0,"发布清单与测试记录","desktop-client","history",60),
            Row(111,0,"工具链升级","build-tools","history",100)
        ];
    }
    Turn ExampleTurn(int key,string role,string value)=>
        new(role,value,false,fakeNow.AddMinutes(key-10).ToString("O"),$"synthetic-{key}");
    List<Turn> ExampleRows()=>[
        ExampleTurn(1,"user","帮我检查一下桌面端的发布准备情况，还有哪些需要确认？"),
        ExampleTurn(2,"assistant","构建和离线测试都已通过。发布前建议再做两项回归验证。\n\n"+
            "1. 切换不同项目，确认草稿始终跟随对应的会话。\n2. 向上阅读历史时收到新消息，检查阅读位置是否保持不变。"),
        ExampleTurn(4,"user","把本地回归的命令也给我。"),
        ExampleTurn(5,"assistant","在项目根目录运行这两条命令，即可检查消息读取和发送保护。\n\n"+
            "\u0060\u0060\u0060powershell\npython -B -m unittest discover -s tests -v\n& .\\tests\\button.ps1\n\u0060\u0060\u0060\n\n这些检查使用模拟数据，不会向原会话发送消息。")
    ];
    static List<ModelOption> DemoModels(string source)=>source=="claude-3p"?
        [new("claude-opus-5-6","Opus 5.6","opus","main","effort","config"),
         new("custom-model-alpha","Alpha Model","sonnet","main","effort","config")]:
        [new("claude-sonnet-5","Sonnet 5","sonnet","main","effort","catalog"),
         new("claude-haiku-5","Haiku 5","haiku","overflow","none","catalog")];
    readonly Dictionary<(string Host,string Source,string Id),ModelOption> demoSelections=[];
    Reply SimulatedWindow()=>new(){Current=fakeTarget,Composer=true,Version=HostProfile.DefaultDesktopVersion,
        ModelCallable=true,ModelButton="Model: "+all.FirstOrDefault(s=>s.Id==fakeTarget)?.DisplayModel,
        Callable=true,Enabled=fakeDraft!="",Blank=fakeDraft=="",Links=[..all.Where(s=>s.Online).Select(s=>s.Id)]};
    bool SimulatedDecision(string action,Session? target,string value)
    {
        if(!offline||decisions.Count==0)return false;
        if(action=="trust_host")return target==null&&decisions.Dequeue()==action;
        if(target==null||target.Id!=chosen?.Id)return false;
        var decision=decisions.Dequeue();
        if(decision=="edit"){Draft.Text=value+"x";return true;}
        return decision==action;
    }
    TaskCompletionSource<Reply>? delayedList;
    Task<Reply> FakeRequest(object message)
    {
        if(!sample&&!offline)throw new InvalidOperationException();
        using var doc=JsonDocument.Parse(JsonSerializer.Serialize(message));
        var data=doc.RootElement;
        string Field(string name)=>data.TryGetProperty(name,out var p)?p.GetString()??"":"";
        var op=Field("action");var id=Field("id");
        simulatedCalls.Add(op);
        if(op=="list"&&delayedList!=null)return delayedList.Task;
        Reply Process(){
            if(fakeOffline)return new(){Error="connection"};
            if(fakeError!=null)return new(){Error=fakeError};
            if(op=="list"){
                string source=selectedSource=="auto"?"claude-3p":selectedSource;
                var thirdParty=fakeList??Examples();
                var items=source=="claude-3p"?thirdParty:thirdParty.Take(3).ToList();
                var options=DemoModels(source);
                for(int i=0;i<items.Count;i++){
                    var session=items[i];
                    var model=demoSelections.GetValueOrDefault((ActiveHost!.Id,source,session.Id),options[i%options.Count]);
                    // Retain fixture object identity across unchanged list refreshes.
                    if(session.Model!=model.Id)
                        items[i]=session with{Model=model.Id,ModelLabel=model.Label,Effort=model.Effort=="none"?"":i%2==0?"high":"max"};
                }
                return new(){Live=true,Items=items,Models=options,Source=source,SourcePath=source,
                    Sources=selectedSource=="auto"?new(){["claude-3p"]=new(true,thirdParty.Count),["claude-official"]=new(true,Math.Min(3,thirdParty.Count))}:
                        new(){[source]=new(true,items.Count)},
                    Host=ActiveHost!.ExpectedComputerName??ActiveHost.DisplayName,RunningVersion=HostProfile.DefaultDesktopVersion,
                    DesktopVersions=[HostProfile.DefaultDesktopVersion],AllowedVersionMatch=VersionAllowed(HostProfile.DefaultDesktopVersion)};
            }
            if(op=="read")return new(){Rows=fakeRows??ExampleRows(),Delivery=fakeDelivery,Attempt=fakeReceipt};
            if(op is "check" or "observe")return SimulatedWindow();
            if(op=="cancel")return new(){Error=fakeCancelDisconnect?"auth":null};
            if(Field("current")!=fakeTarget)return new(){Error="changed"};
            if(op=="select"){fakeTarget=id;return new(){Current=id,Selected=true};}
            if(id!=fakeTarget)return new(){Error="changed"};
            if(op=="set_model"){
                if(fakeDraft!="")return new(){Error="occupied"};
                var option=DemoModels(selectedSource).SingleOrDefault(m=>m.Id==Field("model"));
                if(option==null)return new(){Error="invalid_model"};
                demoSelections[(ActiveHost!.Id,selectedSource,id)]=option;
                return new(){Current=id,Switched=true,Unchanged=chosen?.Model==option.Id,Model=option.Id,ModelButton="Model: "+option.Label};
            }
            if(op=="draft"&&fakeDraft==""){fakeDraft=Field("text");return new(){Current=id,Staged=true};}
            if(Field("text")!=fakeDraft)return new(){Error="mismatch"};
            if(op=="clear"){fakeDraft="";return new(){Current=id,Cleared=true};}
            if(op=="prepare")return new(){Current=id,Eligible=true,Ticket="fixture",Attempt=MockAttempt};
            if(op=="commit"&&Field("ticket")=="fixture"&&Field("decision")=="confirm-original-send-v1"){
                if(fakeTimeout)return new(){Error="connection"};
                fakeDelivery="pending";fakeReceipt=MockAttempt;fakeDraft="";
                return new(){Delivery="pending",Pressed=true};
            }
            throw new InvalidOperationException();
        }
        return Task.FromResult(Process());
    }
}
