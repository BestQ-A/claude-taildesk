using System.IO;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;

namespace ClaudeTailDesk;

public partial class MainWindow
{
    readonly Dictionary<string,object> checks=new();
    int inspectionCalls,inspectionLists,inspectionReads,rejectedOperations;
    int inspectionWorkspaceLists,inspectionWorkspaceGit,inspectionDoctors;
    string outputDirectory="";
    readonly string? testPreferences;
    string phase="start";
    string? sampleCopy;
    void Expect(string name,bool passed)
    {
        phase=name;
        if(!passed)throw new InvalidOperationException(name);
        checks[name]=true;
    }

    static string OutputDirectory(string[] args)
    {
        string? path=null;
        for(int i=0;i<args.Length;i++){
            if(args[i]=="--out-dir"){
                if(path!=null||++i==args.Length||args[i].StartsWith("--",StringComparison.Ordinal))throw new ArgumentException();
                path=args[i];
            }else if(args[i].StartsWith("--out-dir=",StringComparison.Ordinal)){
                if(path!=null)throw new ArgumentException();
                path=args[i]["--out-dir=".Length..];
            }
        }
        return Directory.CreateDirectory(path??Environment.CurrentDirectory).FullName;
    }
    async Task Verify(string[] args)
    {
        string output=sample?"sample-check.json":offline?"self-test.json":"client-check.json";
        try{
            outputDirectory=OutputDirectory(args);
            checks["version"]=ClientVersion.ToString(3);
            phase="host_selection";
            await InitializeHosts(args);
            if(sample)await Gallery();
            else if(offline)await SimulateChecks();
            else await VerifyReadOnly();
            if(offline||sample)Expect("host_no_external_process",Connection.ProcessStarts==0&&TailscaleDiscovery.ProcessStarts==0);
            checks["result"]="ok";
        }catch(Exception e){
            checks["result"]="failed";checks["phase"]=phase;checks["exception"]=e.GetType().Name;
            // Only local source coordinates. Do not log session values or exception text.
            checks["line"]=new System.Diagnostics.StackTrace(e,true).GetFrame(0)?.GetFileLineNumber()??0;
        }
        if(!sample&&!offline){
            checks["ssh_reads"]=inspectionCalls;
            checks["list_calls"]=inspectionLists;
            checks["doctor_calls"]=inspectionDoctors;
            checks["read_calls"]=inspectionReads;
            checks["workspace_fs_calls"]=inspectionWorkspaceLists;
            checks["workspace_git_calls"]=inspectionWorkspaceGit;
        }
        checks["ssh_processes"]=Connection.ProcessStarts;
        checks["tailscale_calls"]=TailscaleDiscovery.ProcessStarts;
        checks["real_window_operations"]=inspectionCalls-inspectionLists-inspectionReads-inspectionDoctors-
            inspectionWorkspaceLists-inspectionWorkspaceGit;
        checks["rejected_operations"]=rejectedOperations;
        checks["verifiedAt"]=DateTimeOffset.Now;
        try{
            if(outputDirectory!="")File.WriteAllText(Path.Combine(outputDirectory,output),
                JsonSerializer.Serialize(checks,new JsonSerializerOptions{WriteIndented=true}));
        }catch(Exception ex) when(ex is IOException or UnauthorizedAccessException or InvalidOperationException or JsonException or NotSupportedException){
            checks["result"]="failed";
        }finally{
            if(testPreferences!=null)File.Delete(testPreferences);
            Close();
        }
    }
    // Check the received pointers, before relying on the client's cycle repair.
    static bool ValidHierarchy(List<Session> items)
    {
        if(!items.Any(s=>s.ParentId!="")||items.DistinctBy(s=>s.Id).Count()!=items.Count)return false;
        var byId=items.ToDictionary(s=>s.Id);
        foreach(var item in items){
            var path=new HashSet<string>();
            var current=item;
            while(current.ParentId!=""){
                if(current.SpawnKind is not ("side" or "handoff" or "fork" or "child")||
                    !path.Add(current.Id)||!byId.TryGetValue(current.ParentId,out current))return false;
            }
            if(current.SpawnKind!="")return false;
        }
        return true;
    }
    async Task VerifyReadOnly()
    {
        phase="doctor";
        if(ActiveHost==null)throw new InvalidOperationException();
        inspectionCalls++;inspectionDoctors++;
        var report=await api.Doctor();
        if(report.Error!=null)checks["connection_code"]=report.Error;
        Expect("doctor_live_ok",report.Error==null&&report.ComputerName.Length>0&&
            report.ExpectedHostMatch==!string.IsNullOrEmpty(ActiveHost.ExpectedComputerName)&&
            (report.ExpectedHostMatch!=true||string.Equals(ActiveHost.ExpectedComputerName,report.ComputerName,StringComparison.OrdinalIgnoreCase))&&
            report.PythonVersion.StartsWith("3.",StringComparison.Ordinal)&&report.OsPlatform=="win32"&&
            report.Sources is {} sources&&report.ModelCount is >=0 and <=64&&
            (ActiveHost.SessionSource=="auto"?sources.Count==2&&sources.ContainsKey("claude-3p")&&sources.ContainsKey("claude-official"):
             sources.Count==1&&report.SelectedSource==ActiveHost.SessionSource)&&
            sources.TryGetValue(report.SelectedSource,out var source)&&source.Exists&&source.Count>0&&
            report.DesktopVersions!=null&&report.AllowedVersionMatch==VersionAllowed(report.RunningVersion));
        checks["session_source"]=report.SelectedSource;
        checks["source_sessions"]=report.Sources![report.SelectedSource].Count;
        checks["desktop_versions"]=report.DesktopVersions!.Length;
        checks["version_policy"]=report.AllowedVersionMatch?"supported":"read_only";
        checks["host_pin"]=report.ExpectedHostMatch==true?"matched":"unset";
        // Auto may find the best reading index on one edition and the only live Git
        // checkout on the other. Inspect both independently, preserving the user's
        // selection and the original positive Git + directory requirement.
        var profile=ActiveHost;
        var sourcesToCheck=new List<string>{report.SelectedSource};
        if(profile.SessionSource=="auto")
            sourcesToCheck.AddRange(report.Sources.Where(s=>s.Key!=report.SelectedSource&&
                s.Value.Exists&&s.Value.Count>0).Select(s=>s.Key));
        var coverage=new List<object>();
        bool gitVerified=false;
        foreach(var expected in sourcesToCheck){
            if(expected!=report.SelectedSource){
                if(!BindHost(profile with{SessionSource=expected}))throw new InvalidOperationException();
            }
            phase="list";
            await Run("检查列表",()=>Refresh());
            Expect("connected",connected&&all.Count>0&&all.All(x=>!x.Ready||x.Online));
            bool primary=expected==report.SelectedSource;
            Expect("doctor_list_consistent",string.Equals(report.ComputerName,bucket.ObservedHost,StringComparison.OrdinalIgnoreCase)&&
                expected==selectedSource&&(!primary||availableModels.Count==report.ModelCount));
            if(primary)checks["model_count"]=availableModels.Count;
            // The primary must pass every historical interaction check. Also exercise
            // the other edition's history when it has a selectable transcript.
            if(primary||all.Any(s=>s.Readable&&!s.Archived))await VerifySourceReading(primary);
            int before=inspectionWorkspaceGit;
            bool git=await VerifyWorkspace();
            gitVerified|=git;
            coverage.Add(new{source=selectedSource,sessions=all.Count,readable=all.Count(s=>s.Readable),
                online=all.Count(s=>s.Online),children=all.Count(s=>s.ParentId!=""),archived=all.Count(s=>s.Archived),
                models=availableModels.Count,session_models=all.Count(s=>s.Model!=""),
                git_calls=inspectionWorkspaceGit-before,workspace=git?"verified":"no_git_fixture"});
        }
        checks["sources_verified"]=coverage;
        Expect("workspace_live_git",gitVerified&&inspectionWorkspaceGit>0);
        Expect("workspace_live_fs",gitVerified&&inspectionWorkspaceLists>0);
    }

    async Task VerifySourceReading(bool primary)
    {
        if(primary){
            checks["sessions"]=all.Count;checks["live"]=all.Count(s=>s.Online);checks["eligible"]=all.Count(s=>s.Ready);
            Expect("hierarchy_detected",ValidHierarchy(all));
            checks["children"]=all.Count(s=>s.ParentId!="");
            checks["max_depth"]=all.Max(s=>s.Depth);
        }else if(all.Any(s=>s.ParentId!=""))Expect("secondary_hierarchy",ValidHierarchy(all));
        LiveOnly.IsChecked=true;
        Expect("online_filter",Sidebar.Items.Cast<Session>().Count(s=>!s.IsContext)==all.Count(s=>s.Online));
        AllTab.IsChecked=true;
        var one=all.First(x=>x.Readable&&!x.Archived);
        Search.Text=one.Suffix;
        Expect("id_filter",Sidebar.Items.Cast<Session>().Any(s=>!s.IsContext&&s.Id==one.Id));
        Search.Clear();
        await InspectSession(one);
        if(primary)checks["first_page"]=shown;
        Expect("initial_rows",shown>0&&turns.All(x=>x.Key.Length==24));
        Draft.Text="LOCAL SELF-CHECK ONLY";
        if(next!=null){
            await Page(true);
            if(primary)checks["after_older"]=shown;
            int loaded=shown;
            await Page(false,poll:true);
            Expect("retained_older_page",shown>=loaded);
        }
        var two=all.FirstOrDefault(x=>x.Id!=one.Id&&x.Readable&&!x.Archived);
        if(two!=null){
            await InspectSession(two);
            Expect("draft_not_shared",Draft.Text=="");
            await InspectSession(one);
            Expect("draft_restored",Draft.Text=="LOCAL SELF-CHECK ONLY");
        }
        if(primary)checks["archived"]=all.Count(s=>s.Archived);
        if(all.Where(x=>x.Archived).OrderByDescending(x=>x.ParentId!="").FirstOrDefault() is Session a){
            if(!Sidebar.Items.Contains(a)){
                Expect("archive_hidden_by_collapse",tree!.Ancestors(a.Id).Any(id=>all.Any(s=>s.Id==id&&s.TreeCollapsed)));
                RevealSession(a);
            }
            await InspectSession(a);
            checks["archived_rows"]=shown;checks["excluded_id_mismatch"]=foreign;
            Expect("archive_read_only",Listed&&!CanControl(a)&&window==null&&!SelectRemote.IsEnabled&&
                !Stage.IsEnabled&&!Undo.IsEnabled&&!Refocus.IsEnabled&&!SubmitOriginal.IsEnabled);
        }
        Expect("default_readonly",connected&&Follow.IsChecked==false&&window==null&&!SubmitOriginal.IsEnabled&&!Undo.IsEnabled&&rejectedOperations==0);
    }

    static bool WorkspaceCollection(JsonElement reply,string member,int limit)
    {
        if(!reply.TryGetProperty(member,out var rows)||rows.ValueKind!=JsonValueKind.Array||
            !reply.TryGetProperty("total",out var count)||count.ValueKind!=JsonValueKind.Number||
            !count.TryGetInt32(out int total)||total<0||
            !reply.TryGetProperty("truncated",out var truncated)||truncated.ValueKind is not (JsonValueKind.True or JsonValueKind.False))
            return false;
        return rows.GetArrayLength()==Math.Min(total,limit)&&truncated.GetBoolean()==(total>limit);
    }

    async Task<JsonElement> InspectWorkspace(string action,string id)
    {
        if(!testing||offline||sample||action is not ("fs_list" or "git_status")){
            rejectedOperations++;
            throw new InvalidOperationException("read only");
        }
        inspectionCalls++;
        if(action=="fs_list")inspectionWorkspaceLists++;
        else inspectionWorkspaceGit++;
        var response=await api.Workspace(action,id,selectedSource);
        if(response.TryGetProperty("error",out var error)&&error.ValueKind==JsonValueKind.String&&
            Connection.IsDisconnect(error.GetString()))throw new InvalidOperationException("workspace connection failed");
        return response;
    }

    async Task<bool> VerifyWorkspace()
    {
        phase="workspace_live_git";
        // Select a live fixture by capabilities so project names and workspace paths never enter the report.
        foreach(var candidate in all.Where(s=>s.Readable&&!s.Archived)){
            var git=await InspectWorkspace("git_status",candidate.Id);
            if(git.TryGetProperty("error",out _)||
                !git.TryGetProperty("isGit",out var isGit)||isGit.ValueKind!=JsonValueKind.True)
                continue;
            Expect("workspace_live_git",git.TryGetProperty("branch",out var branch)&&branch.ValueKind==JsonValueKind.String&&
                !string.IsNullOrEmpty(branch.GetString())&&WorkspaceCollection(git,"changes",250));
            phase="workspace_live_fs";
            var files=await InspectWorkspace("fs_list",candidate.Id);
            Expect("workspace_live_fs",!files.TryGetProperty("error",out _)&&
                files.TryGetProperty("rootMissing",out var missing)&&missing.ValueKind==JsonValueKind.False&&
                WorkspaceCollection(files,"entries",200));
            return true;
        }
        return false;
    }
    async Task InspectSession(Session item)
    {
        filtering=true;Sidebar.SelectedItem=item;filtering=false;
        await Run("选择会话",()=>Choose(item));
        UpdateLayout();
        if(!Listed||chosen?.Id!=item.Id)checks["selection_failure"]=new{
            count=Sidebar.Items.Count,selected=Sidebar.SelectedIndex,
            wanted=Sidebar.Items.IndexOf(item),current=chosen?.Id==item.Id,filtering,busy,
            visible=Sidebar.SelectedItem is Session selected&&selected.Id==item.Id
        };
        Expect("correct_selection",Listed&&chosen?.Id==item.Id);
    }
    void Capture(FrameworkElement content,string name)
    {
        if(!sample||inspectionCalls!=0)throw new InvalidOperationException();
        content.UpdateLayout();
        int width=(int)Math.Ceiling(content.ActualWidth),height=(int)Math.Ceiling(content.ActualHeight);
        var bmp=new RenderTargetBitmap(width,height,96,96,PixelFormats.Pbgra32);
        bmp.Render(content);
        using var file=File.Create(Path.Combine(outputDirectory,name));
        var png=new PngBitmapEncoder();png.Frames.Add(BitmapFrame.Create(bmp));png.Save(file);
    }
    async Task CaptureSample(string name)
    {
        await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
        UpdateLayout();
        // Use complete synthetic turns at each viewport. A screenshot must not
        // end halfway through a bubble, table, or the last visible sidebar row.
        if(Scroll.ScrollableHeight>0||!FitsWithin(Workspace,Heading,Pin,Find,Follow,Latest,More,Scroll,Draft,Check,Status)||
            Rail.IsVisible&&Descendants<ListBoxItem>(Sidebar).Where(r=>r.IsVisible).Any(r=>{
                double y=r.TranslatePoint(new Point(),Sidebar).Y;
                return y< -1||y+r.ActualHeight>Sidebar.ActualHeight+1;
            })){
            checks["sample_overflow"]=new{name,Scroll.ScrollableHeight};
            throw new InvalidOperationException();
        }
        Capture((FrameworkElement)Content,name+".png");
        checks[name]=new[]{(int)ActualWidth,(int)ActualHeight};
    }
    async Task Gallery()
    {
        phase="sample";
        fakeList=Examples().Take(7).ToList();
        await Run("读取演示",()=>Refresh());
        prefs.TogglePin(all[0].Id);prefs.TogglePin(all[1].Id);
        drafts[all[2].Id]="单独保留的本机草稿";
        Refilter();
        Network.Text="演示数据  ·  4 条在线";
        await CaptureSample("home");
        Height=1030;
        await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
        await InspectSession(all[0]);
        Draft.Text=Example;
        await CaptureSample("sample");
        Expect("sample_model_badge",ModelPicker.IsVisible&&ModelCaption.Text.Contains(chosen!.DisplayModel)&&
            Sub.Text.Contains(chosen.ModelSummary)&&availableModels.Count==2);
        window=SimulatedWindow();
        fakeDraft=staged[chosen!.Id]=Example;UpdateDraftTab();
        window=SimulatedWindow();Toggle();
        await CaptureSample("staged");
        var prompt=new ActionDialog("send",chosen,Example,Environment.TickCount64+88000,host:HostName,context:HostContext+" / "+chosen!.Group)
            {Owner=this,Opacity=0,ShowActivated=false,ShowInTaskbar=false};
        prompt.Identifier.Text="演示编号  ·  •••• 0001";
        prompt.Show();
        await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
        Capture((FrameworkElement)prompt.Content,"preview.png");prompt.Close();
        OpenFind();Query.Text="回归";
        await CaptureSample("find");
        CloseFind();
        LiveOnly.IsChecked=true;
        ShowPage(new Reply{Rows=ExampleRows().Take(2).ToList()},false);
        Width=940;Height=630;
        await CaptureSample("narrow");
        Width=740;Height=530;
        collapsed=true;
        ShowPage(new Reply{Rows=[ExampleTurn(6,"assistant","**回归结果已核对。**\n两项检查均已通过，请确认预览中的原文。")]},false);
        LayoutWindow();
        await CaptureSample("compact");
        Width=1220;Height=980;collapsed=false;
        AllTab.IsChecked=true;
        await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
        LayoutWindow();
        stageUnknown.Clear();staged.Clear();fakeDraft="";
        await InspectSession(all[1]);
        ShowPage(new Reply{Rows=[ExampleTurn(6,"assistant",
            "# 发布前检查\n> 以下均为演示数据，检查过程只读取本机示例。\n---\n"+
            "逐项核对结果。长代码默认显示前 12 行，展开后可以查看完整内容。\n~~~powershell\n"+
            string.Join("\n",Enumerable.Range(1,25).Select(n=>$"Write-Output \"检查第 {n:00} 项\""))+"\n~~~")]},false);
        Scroll.ScrollToTop();
        await CaptureSample("markdown");
        Expect("markdown_preview",bodyBoxes.Last().Folded&&inspectionCalls==0);
        phase="tree";
        Home();
        drafts.Clear();
        fakeList=TreeExamples();
        prefs.TogglePin(fakeList[0].Id);
        await Run("读取演示",()=>Refresh());
        Network.Text=$"演示数据  ·  {all.Count(s=>s.Online)} 条在线";
        fakeRows=[
            ExampleTurn(1,"user","第一次打开工作区时，为什么要等一会儿才能看到内容？"),
            ExampleTurn(2,"assistant","我把启动过程分成了窗口创建、首帧绘制和会话加载三个阶段。\n\n"+
                "窗口很快就创建好了。主要延迟出现在绘制首帧之前，程序在等整个项目的索引读完。"),
            ExampleTurn(3,"user","先把窗口显示出来，再加载索引。怎么验证这次调整？"),
            ExampleTurn(5,"assistant","## 首帧回归方案\n在同一台机器上，用相同的示例项目依次启动两个版本。\n\n"+
                "1. 记录从打开应用到左侧列表可见的时间。\n2. 切换会话，确认正文和草稿始终跟随选中项。\n3. 对照启动时的内存峰值，检查后台加载的影响。")
        ];
        await InspectSession(all[2]);
        LayoutWindow();
        await CaptureSample("tree");
        var rows=Sidebar.Items.Cast<Session>().ToList();
        Expect("tree_preview",inspectionCalls==0&&simulatedCalls.All(op=>op is "list" or "read")&&
            rows[0].Pinned&&rows[0].SectionName=="已置顶"&&rows.Take(4).Select(s=>s.Depth).SequenceEqual([0,1,2,3])&&
            rows.Any(s=>s.Depth>0&&s.State=="busy")&&rows.Any(s=>s.TreeCollapsed&&s.DescendantCount==2)&&
            rows.Last(s=>s.SectionName=="已置顶").Archived&&Descendants<Border>(Sidebar).Any(b=>b.Name=="TreeBadge"&&b.IsVisible));
        phase="rich";
        Height=1000;
        await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
        fakeRows=[ExampleTurn(7,"assistant","**核心模块 V1 已完成首版交付并通过独立复核。**\n"+
            "[打开第二卷·结构说明](docs/spec/overview.md:43) ｜ [打开实验台 v1.1](tools/sandbox/index.html) ｜ [渲染性能回归](#local_00000000-0000-4000-8000-000000000102)\n"+
            "#### 1. 模块检查与指标对比\n"+
            "| 检查项 | 测试输入 | 结果 | 耗时 |\n| :--- | :--- | :---: | ---: |\n"+
            "| 首帧绘制 | `scene.load()` | **通过** | 82 ms |\n"+
            "| 分隔符处理 | `a | b` | **通过** | 3 ms |\n"+
            "| 会话恢复 | `restore()` | 待复测 | 125 ms |\n"+
            "#### 2. 复测步骤\n"+
            "1. 用相同的示例项目启动两个版本，分别记录首帧时间。\n"+
            "2. 按以下条件复测会话恢复。\n"+
            "  - **冷启动：** 清空测试缓存，再打开工作区。\n"+
            "    - 使用 `demo.json` 对照两次的加载顺序。\n"+
            "- [x] 记录首帧基准，附上[测试说明](https://example.invalid/guide)。\n"+
            "- [ ] 补充低功耗模式下的恢复时间。\n"+
            "> **验收条件：** 同一环境连续运行 `5` 次，以中位数为准。\n"+
            "HTML 示例保留原文：<a href=\"https://example.invalid\">原样文本</a>")];
        await InspectSession(all[0]);
        Scroll.ScrollToTop();
        await CaptureSample("rich");
        var boxes=bodyBoxes.OfType<RichReadingBox>().ToArray();
        Expect("rich_preview",inspectionCalls==0&&simulatedCalls.All(op=>op is "list" or "read")&&
            boxes.Any(b=>b.Table!=null&&b.SearchText=="a | b")&&boxes.SelectMany(InlineElements<System.Windows.Documents.Hyperlink>)
                .Count(l=>l.NavigateUri==null)==4&&boxes.Last().SearchText.EndsWith("<a href=\"https://example.invalid\">原样文本</a>")&&
            Scroll.ScrollableHeight<1&&boxes.All(b=>b.Table==null||b.Table.ScrollableWidth<1&&b.ActualHeight<30));
        phase="workspace";
        await PrepareWorkspaceGallery();
        await CaptureSample("workspace");
        Expect("workspace_preview",inspectionCalls==0&&Rail.IsVisible&&Workspace.IsVisible&&Inspector.IsVisible&&
            FitsWithin((FrameworkElement)Content,Rail,Workspace,Inspector));
        phase="hosts";
        var dialog=HostModelChecks.SampleDialog();
        dialog.Owner=this;dialog.Opacity=0;dialog.ShowActivated=false;dialog.ShowInTaskbar=false;
        dialog.Show();
        try{
            await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
            dialog.UpdateLayout();
            Expect("hosts_preview",dialog.DoctorCards.Children.Count==6&&dialog.Configured.Items.Count==2&&
                dialog.Peers.Items.Count>=2&&dialog.GalleryRoot.ActualWidth>600&&dialog.GalleryRoot.ActualHeight>500);
            Capture(dialog.GalleryRoot,"hosts.png");
            checks["hosts"]=new[]{(int)dialog.GalleryRoot.ActualWidth,(int)dialog.GalleryRoot.ActualHeight};
        }finally{dialog.Close();}
        checks["ssh_reads"]=inspectionCalls;
    }
}
