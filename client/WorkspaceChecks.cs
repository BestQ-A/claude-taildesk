using System.IO;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Documents;
using System.Windows.Input;
using System.Windows.Media.Imaging;
using System.Windows.Threading;

namespace ClaudeTailDesk;

public partial class MainWindow
{
    static void ChooseTab(RadioButton tab)
    {
        tab.IsChecked=true;
        tab.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent,tab));
    }
    Button TreeEntry(string path)=>FileRows.Children.OfType<Button>().Single(b=>b.Tag is FileEntry entry&&entry.Path==path);
    Button ChangeEntry(string path)=>GitRows.Children.OfType<Button>().Single(b=>b.Tag is GitChange entry&&entry.Path==path);
    static bool HasMessage(DependencyObject parent,string part)=>Descendants<TextBlock>(parent).Any(t=>t.Text.Contains(part));
    async Task PrepareWorkspaceGallery()
    {
        Width=1480;Height=980;collapsed=false;
        await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
        LayoutWindow();
        fakeRows=[
            ExampleTurn(1,"user","首帧优化做完了吗？把结果和对应的代码发给我。"),
            ExampleTurn(2,"assistant","## 首帧从 380 ms 降到 82 ms\n\n"+
                "现在先绘制窗口，再加载项目索引。索引就绪前，你就能看到会话列表。\n\n"+
                "#### 交付物\n"+
                "- [首帧回归报告](docs/first-frame.md)  ·  测试结果与验收范围\n"+
                "- [交互式时间线](reports/coordinates.html)  ·  对比两个版本的加载过程\n"+
                "- [启动逻辑](src/app.ts:12-28)  ·  查看调整后的调用顺序\n\n"+
                "> 低功耗模式还没复测，暂时只记录标准模式的结果。"),
            ExampleTurn(3,"user","先打开回归报告，我想看看具体的验收范围。")
        ];
        await InspectSession(all[2]);
        SetInspector(true);
        Press(TreeEntry("docs"));Press(TreeEntry("docs/first-frame.md"));
        await workspaceNavigation;
        await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
        UpdateLayout();
        var report=(ScrollViewer)FilePreview.Child;
        Expect("workspace_content",filePath=="docs/first-frame.md"&&report.ScrollableHeight==0&&TreeScroll.ScrollableHeight==0&&
            Descendants<RichReadingBox>(FilePreview).Any(b=>b.Table!=null&&b.SearchText=="82 ms")&&
            Descendants<RichReadingBox>(FilePreview).All(b=>b.Table==null||b.Table.ScrollableWidth<1)&&
            Descendants<RichReadingBox>(FilePreview).Any(b=>b.SearchText=="首帧回归报告")&&
            FitsWithin(Inspector,InspectorTitle,ReloadInspector,WideInspector,CloseInspector,FilesTab,GitTab,WebTab,OverviewTab,
                TreeScroll,FileFilter,FileHeader,FilePreview)&&
            FitsWithin(Workspace,Heading,Pin,Find,Follow,Latest,ToggleInspector,More,Scroll,Draft,Check,Status)&&
            simulatedCalls.All(x=>x is "list" or "read")&&workspaceCalls.All(x=>x.Action is "fs_list" or "fs_read")&&
            webHost is SyntheticWebPreviewHost);
    }

    async Task CheckWorkspace()
    {
        phase="workspace";
        Home();fakeRows=null;fakeList=TreeExamples();ResetFiltersNow();await LoadList();
        Width=1220;Height=830;collapsed=false;
        await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
        await InspectSession(all[2]);
        workspaceCalls.Clear();
        int before=simulatedCalls.Count;
        await CheckWorkspaceLayout();
        await CheckWorkspaceFiles();
        await CheckWorkspaceGit();
        await CheckWorkspaceLinks();
        await CheckWorkspaceWeb();
        AttachBrowser(new SyntheticWebPreviewHost(()=>webServer.LoopPrefix,false));
        await OpenHtml(DemoHtml);UpdateLayout();
        bool fallback=WebSurface.IsVisible&&HasMessage(WebSurface,"Runtime")&&WebSource.IsVisible&&!WebExternal.IsEnabled;
        Press(WebSource);await workspaceNavigation;
        Expect("ws_fallback_opens_source",fallback&&FilesPane.IsVisible&&filePath==DemoHtml&&previewFile?.Content?.Contains("<html>")==true);
        AttachBrowser(new SyntheticWebPreviewHost(()=>webServer.LoopPrefix));
        Expect("ws_all_operations_strictly_readonly",before==simulatedCalls.Count&&inspectionCalls==0&&rejectedOperations==0&&
            workspaceCalls.Select(c=>c.Action).ToHashSet().SetEquals(["fs_list","fs_read","fs_raw","git_status","git_diff"])&&
            workspaceCalls.All(c=>c.Id==chosen!.Id&&!c.Path.StartsWith('/')&&!c.Path.Contains(':')&&!c.Path.Contains(".."))&&
            webHost is SyntheticWebPreviewHost);
        await CheckWorkspaceOverview();
        await CheckWorkspaceSelection();
        await CheckWorkspaceComposer();
    }
    async Task CheckWorkspaceLayout()
    {
        phase="workspace_layout";
        var temp=Path.Combine(Path.GetTempPath(),Guid.NewGuid()+".json");
        try{
            File.WriteAllText(temp,"{\"Schema\":1,\"FontSize\":17,\"Collapsed\":false,\"Pins\":[],\"ExpandedNodes\":[]}");
            var legacy=new ViewPreferences(temp);
            bool compatible=!legacy.LoadFailed&&!legacy.InspectorOpen&&legacy.InspectorWidth==420&&legacy.FontSize==17;
            Press(ToggleInspector);UpdateLayout();
            bool button=Inspector.IsVisible&&ToggleInspector.Background.ToString()=="#FFD9F2E7";
            bool shortcut=WorkspaceShortcut(Key.E,ModifierKeys.Control)&&!prefs.InspectorOpen&&
                !WorkspaceShortcut(Key.E,ModifierKeys.None)&&WorkspaceShortcut(Key.E,ModifierKeys.Control);
            Press(WideInspector);UpdateLayout();
            var reopened=new ViewPreferences(testPreferences);
            string json=File.ReadAllText(testPreferences!);
            Expect("ws_toggle_shortcut_and_prefs_compat",compatible&&button&&shortcut&&reopened.InspectorOpen&&
                reopened.InspectorWidth==580&&json.Contains("\"Schema\":1")&&!json.Contains("https")&&
                !json.Contains("feature/")&&!json.Contains("docs/")&&all.All(s=>!json.Contains(s.Id)&&!json.Contains(s.Project)));
            Press(WideInspector);
        }finally{File.Delete(temp);}
        int tested=0;
        foreach(var (w,h) in new[]{(1220,830),(940,630),(740,530)}){
            Width=w;Height=h;
            await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
            UpdateLayout();
            bool layout=Inspector.IsVisible==(w>740)&&autoCollapsedLeft==(w==940)&&Rail.IsVisible==(w!=940)&&
                Workspace.ActualWidth>=420&&FitsWithin(FrameGrid,Rail,Workspace,RightSplitter,Inspector)&&
                FitsWithin(Workspace,Heading,Pin,Find,Follow,Latest,ToggleInspector,More,Scroll,Draft,Check,Status)&&
                FitsWithin(Inspector,InspectorTitle,ReloadInspector,WideInspector,CloseInspector,FilesTab,GitTab,WebTab,OverviewTab,TreeScroll,FileFilter);
            if(!layout)checks["ws_viewport_error"]=new{w,Workspace.ActualWidth,autoCollapsedLeft,left=Rail.IsVisible,right=Inspector.IsVisible};
            Expect("ws_concession_chain_three_viewports",layout);
            tested++;
        }
        checks["ws_viewports"]=tested;
        Width=1220;Height=830;
        await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
        bool normal=Inspector.IsVisible&&Rail.IsVisible&&RightColumn.ActualWidth==420;
        RightColumn.Width=new(295);
        RightSplitter.RaiseEvent(new DragCompletedEventArgs(125,0,false){RoutedEvent=Thumb.DragCompletedEvent});
        UpdateLayout();
        bool bounded=RightColumn.ActualWidth==320&&prefs.InspectorWidth==320;
        SetInspector(true,900);UpdateLayout();
        bool max=RightColumn.ActualWidth==760&&prefs.InspectorWidth==760&&Workspace.ActualWidth>=420;
        Press(WideInspector);Press(WideInspector);UpdateLayout();
        bool wide=RightColumn.ActualWidth==580;
        Press(WideInspector);UpdateLayout();
        Expect("ws_splitter_resize_bounds",normal&&bounded&&max&&wide&&prefs.InspectorWidth==420&&RightColumn.ActualWidth==420);
    }
    // Raised WPF key events do not change the physical keyboard's modifier state.
    ModifierKeys? sampleLineModifiers;
    bool CheckLineCopy(ListBox list,int index)
    {
        bool PressKey(Key key,ModifierKeys modifiers)
        {
            var e=new KeyEventArgs(Keyboard.PrimaryDevice,PresentationSource.FromVisual(this)!,Environment.TickCount,key)
                {RoutedEvent=Keyboard.PreviewKeyDownEvent};
            sampleLineModifiers=modifiers;
            try{list.RaiseEvent(e);return e.Handled;}
            finally{sampleLineModifiers=null;}
        }
        sampleCopy=null;
        list.SelectedIndex=-1;
        if(PressKey(Key.C,ModifierKeys.Control)||sampleCopy!=null)return false;
        list.SelectedIndex=index;
        var row=(PreviewLine)list.Items[index];
        return !PressKey(Key.C,ModifierKeys.None)&&!PressKey(Key.C,ModifierKeys.Control|ModifierKeys.Shift)&&
            !PressKey(Key.X,ModifierKeys.Control)&&sampleCopy==null&&
            PressKey(Key.C,ModifierKeys.Control)&&sampleCopy==row.Text&&ToastText.Text=="已复制当前行";
    }
    async Task CheckWorkspaceFiles()
    {
        phase="workspace_files";
        bool lazy=workspaceCalls.Count==1&&workspaceCalls.Single().Action=="fs_list"&&workspaceCalls.Single().Path=="";
        Press(TreeEntry("src"));UpdateLayout();
        bool expanded=workspaceCalls.Count==2&&workspaceCalls.Last().Path=="src"&&TreeEntry("src/app.ts").IsVisible&&
            !TreeEntry(".env").IsEnabled&&HasMessage(TreeEntry(".env"),"已锁定");
        FileFilter.Text="APP";
        bool filtered=FileRows.Children.OfType<Button>().Single()==TreeEntry("src/app.ts");
        FileFilter.Clear();Press(TreeEntry("src"));Press(TreeEntry("src"));
        Expect("ws_file_tree_lazy_load_and_filter",lazy&&expanded&&filtered&&workspaceCalls.Count==2);
        var units=bodyBoxes.ToArray();
        Press(TreeEntry("README.md"));await workspaceNavigation;UpdateLayout();
        bool rich=Descendants<RichReadingBox>(FilePreview).Any(b=>b.Table!=null)&&bodyBoxes.SequenceEqual(units);
        Press(ViewSource);UpdateLayout();
        bool source=FilePreview.Child is ListBox list&&((PreviewLine)list.Items[0]).Text.StartsWith("##");
        Press(ViewSource);UpdateLayout();
        rich&=Descendants<RichReadingBox>(FilePreview).Any();
        await ShowFile("src/app.ts",12,28);
        await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
        var code=(ListBox)FilePreview.Child;
        var highlighted=code.Items.Cast<PreviewLine>().Where(l=>l.Background==FocusedLine).ToList();
        Expect("ws_file_preview_markdown_and_code_line",rich&&source&&highlighted.Select(l=>l.Index).SequenceEqual(Enumerable.Range(12,17))&&
            highlighted[0].Text.Contains("step12")&&code.ItemContainerGenerator.ContainerFromIndex(11) is ListBoxItem {IsVisible:true}&&
            CheckLineCopy(code,11));
        await ShowFile("logo.png");
        bool image=FilePreview.Child is Image {Source:BitmapImage {IsFrozen:true,UriSource:null}};
        await ShowFile("data.bin");
        bool binary=HasMessage(FilePreview,"二进制");
        await ShowFile("large.jpg");
        bool large=HasMessage(FilePreview,"过大");
        await ShowFile(".env");
        Expect("ws_file_preview_image_binary_and_secret_blocked",image&&binary&&large&&HasMessage(FilePreview,"敏感")&&previewFile?.Content==null);
        Press(CloseFile);Press(ReloadInspector);
        Expect("ws_refresh_drops_folder_cache",directories.Count==1&&workspaceCalls.Last().Action=="fs_list"&&filePath=="");
    }
    async Task CheckWorkspaceGit()
    {
        phase="workspace_git";
        ChooseTab(GitTab);UpdateLayout();
        bool status=GitPane.IsVisible&&GitBranch.Text=="feature/first-frame   ↑ 2   ↓ 1"&&GitRows.Children.Count==4;
        Press(ChangeEntry("src/app.ts"));await workspaceNavigation;UpdateLayout();
        var diff=(ListBox)DiffPreview.Child;
        var lines=diff.Items.Cast<PreviewLine>().ToArray();
        bool colors=lines[2].Background.ToString()=="#FFEEF4F5"&&lines[3].Background.ToString()=="#FFFCEEEF"&&
            lines[5].Background.ToString()=="#FFEBF7F0";
        bool copied=CheckLineCopy(diff,5)&&CheckLineCopy(diff,4);
        Press(ViewChange);await workspaceNavigation;
        bool file=FilesPane.IsVisible&&filePath=="src/app.ts";
        ChooseTab(GitTab);
        int requests=workspaceCalls.Count;
        Press(ChangeEntry(".env"));await workspaceNavigation;
        bool blockedDiff=HasMessage(DiffPreview,"敏感")&&!ViewChange.IsEnabled&&workspaceCalls.Count==requests;
        Press(ChangeEntry("large.txt"));await workspaceNavigation;
        UpdateLayout();
        Expect("ws_git_diff_blocks_secret_and_truncates",blockedDiff&&DiffName.Text.Contains("已截断")&&
            DiffPreview.Child is ListBox large&&large.Items.Count==20001&&Descendants<ListBoxItem>(large).Count()<200);
        fakeNonGit=true;Press(ReloadInspector);
        Expect("ws_git_status_and_diff_viewer",status&&colors&&copied&&file&&HasMessage(GitRows,"未使用 Git")&&DiffPreview.Child==null);
        fakeNonGit=false;Press(ReloadInspector);
    }
    async Task CheckWorkspaceLinks()
    {
        phase="workspace_links";
        string body=$"[文档]({DemoFile}:43) [时间线]({DemoHtml}#summary) [参考]({DemoWeb})";
        var links=InlineElements<Hyperlink>(RichSample(body).Single()).ToArray();
        sampleCopy=null;
        ClickLink(links[0]);await workspaceNavigation;
        await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
        bool file=FilesPane.IsVisible&&filePath==DemoFile&&FilePreview.Child is ListBox code&&
            code.Items.Cast<PreviewLine>().Single(l=>l.Background==FocusedLine).Number=="43"&&
            code.ItemContainerGenerator.ContainerFromIndex(42) is ListBoxItem {IsVisible:true};
        ClickLink(links[1]);await workspaceNavigation;UpdateLayout();
        bool html=WebPane.IsVisible&&WebSurface.IsVisible&&WebAddress.Text==HostName+" / "+DemoHtml+"#summary"&&
            WebSource.IsVisible&&!WebExternal.IsEnabled&&webHost is SyntheticWebPreviewHost;
        Press(WebSource);await workspaceNavigation;UpdateLayout();
        bool source=ViewHtml.IsVisible&&filePath==DemoHtml&&previewFile!.Content!.Contains("<html>");
        Press(ViewHtml);await workspaceNavigation;
        Expect("ws_html_preview_and_source_toggle",html&&source&&WebPane.IsVisible&&WebAddress.Text==HostName+" / "+DemoHtml);
        ClickLink(links[2]);await workspaceNavigation;UpdateLayout();
        Expect("ws_chat_link_opens_file_html_and_web",file&&html&&WebPane.IsVisible&&webHost.CurrentUrl==DemoWeb&&
            WebExternal.IsEnabled&&sampleCopy==null&&links.All(l=>l.NavigateUri==null&&l.Command==null));
        Press(WebBack);bool back=WebSource.IsVisible&&!WebExternal.IsEnabled;
        Press(WebNext);Press(WebReload);
        async Task<bool> EnterAddress(string input,string expected)
        {
            WebAddress.Text=input;
            var enter=new KeyEventArgs(Keyboard.PrimaryDevice,PresentationSource.FromVisual(this)!,Environment.TickCount,Key.Enter)
                {RoutedEvent=Keyboard.KeyDownEvent};
            WebAddress.RaiseEvent(enter);await workspaceNavigation;
            return enter.Handled&&webHost.CurrentUrl==expected&&WebAddress.Text==expected;
        }
        Expect("ws_browser_toolbar_navigation",back&&
            await EnterAddress("https://example.invalid/two","https://example.invalid/two")&&
            await EnterAddress("example.invalid/three","https://example.invalid/three")&&
            await EnterAddress("test.localhost","https://example.invalid/three")&&
            ToastText.Text=="请输入有效的 http 或 https 网页地址"&&
            webHost is SyntheticWebPreviewHost {ReloadCount:>0});
        var original=webHost.CurrentUrl;
        bool fallback=true;
        foreach(var path in new[]{"../file.md","missing.md",".env","missing.html","E:/elsewhere/render-kit/README.md"}){
            sampleCopy=null;
            var link=InlineElements<Hyperlink>(RichSample($"[示例]({path})").Single()).Single();
            ClickLink(link);await workspaceNavigation;
            fallback&=sampleCopy==path&&ToastText.Text.Contains("已复制")&&webHost.CurrentUrl==original;
        }
        fakeOffline=true;
        await OpenWorkspaceLink(new MdLink(MdLinkKind.RemoteFile,"src/app.ts",[]));
        fakeOffline=false;
        var box=RichSample(body).Single();
        var linkCopy=InlineElements<Hyperlink>(box).ToArray();
        var menu=(MenuItem)linkCopy[2].ContextMenu.Items[0];
        bool copy=sampleCopy=="src/app.ts"&&ToastText.Text.Contains("连接");
        menu.RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent));
        copy&=sampleCopy==DemoWeb;
        var r=box.GetRectFromCharacterIndex(1);
        var p=new Point(r.Left+r.Width/2,r.Top+r.Height/2);
        bool shift=box.BeginLink(p,1,ModifierKeys.Shift);
        box.EndLink(p);
        Expect("ws_chat_link_copy_fallback_and_shift_copy",fallback&&copy&&shift&&sampleCopy==DemoFile+":43"&&webHost.CurrentUrl==original);
        await OpenWorkspaceLink(new MdLink(MdLinkKind.RemoteFile,"e:/projects/render-kit/src/app.ts:43:10",[]));
        Expect("ws_absolute_path_requires_root_match",filePath=="src/app.ts"&&fileStart==43&&workspaceCalls.Last().Path=="src/app.ts");
    }
    async Task CheckWorkspaceOverview()
    {
        phase="workspace_overview";
        var parent=all[1];var child=all[3];
        RichSample($"[页面]({DemoHtml}) [文档]({DemoFile})\n- [参考]({DemoWeb})\n- [子会话](#{child.Id})\n"+
            $"> [重复]({DemoFile}) [页面]({DemoHtml})\n~~~\n[排除](fake.md)\n~~~");
        ChooseTab(OverviewTab);
        var buttons=OverviewRows.Children.OfType<Button>().ToArray();
        var links=buttons.Where(b=>b.Tag is MdLink).ToArray();
        bool groups=links.Length==4&&buttons.Any(b=>Equals(b.Tag,parent))&&buttons.Any(b=>Equals(b.Tag,child))&&
            links[0].Tag is MdLink{Target:DemoHtml};
        Press(links[0]);await workspaceNavigation;
        bool opened=WebAddress.Text==HostName+" / "+DemoHtml;
        ChooseTab(OverviewTab);Press(links[1]);await workspaceNavigation;
        opened&=filePath==DemoFile;
        ChooseTab(OverviewTab);Press(links[2]);await workspaceNavigation;
        opened&=webHost.CurrentUrl==DemoWeb;
        ChooseTab(OverviewTab);Press(links[3]);
        opened&=chosen==child;
        ChooseTab(OverviewTab);
        var toParent=OverviewRows.Children.OfType<Button>().Single(b=>Equals(b.Tag,all[2]));
        Press(toParent);
        Expect("ws_overview_deliverables_extraction",groups&&opened&&chosen==all[2]&&webHost.CurrentUrl==null&&filePath=="");
    }
    async Task CheckWorkspaceSelection()
    {
        phase="workspace_selection";
        var slowFile=new TaskCompletionSource<JsonElement>(TaskCreationOptions.RunContinuationsAsynchronously);
        var slowGit=new TaskCompletionSource<JsonElement>(TaskCreationOptions.RunContinuationsAsynchronously);
        await OpenHtml(DemoHtml);
        string? oldUrl=webHost.CurrentUrl;
        delayedWorkspace=(action,_)=>action switch{"fs_read"=>slowFile.Task,"git_status"=>slowGit.Task,_=>null};
        var reading=ShowFile("old.md");
        var changes=LoadChanges();
        bool delayed=!reading.IsCompleted&&!changes.IsCompleted&&oldUrl!=null;
        await InspectSession(all[1]);
        delayedWorkspace=null;
        slowFile.SetResult(JsonSerializer.SerializeToElement(new{kind="text",content="stale"}));
        slowGit.SetResult(JsonSerializer.SerializeToElement(new{isGit=true,branch="stale",changes=Array.Empty<string>()}));
        await Task.WhenAll(reading,changes);
        Expect("ws_session_switch_cancels_stale_workspace_loads",delayed&&filePath==""&&FilePreview.Child==null&&
            GitBranch.Text==""&&webHost.CurrentUrl==null&&WebAddress.Text==""&&WebSurface.Visibility==Visibility.Collapsed&&
            webServer.LoopPrefix==null&&FilesPane.IsVisible&&workspaceCalls.Last().Id==chosen!.Id);
    }
    async Task CheckWorkspaceComposer()
    {
        phase="workspace_composer";
        var item=all[2];
        await InspectSession(item);
        fakeTarget=item.Id;fakeDraft="";fakeDelivery="none";
        int before=TestCommits;
        ChangeDraft(Example);Press(Check);
        bool armed=Stage.IsEnabled&&CanControl(item)&&Inspector.IsVisible;
        decisions.Enqueue("draft");Press(Stage);
        Press(Find);Query.Text="回归";UpdateLayout();
        bool ready=SubmitOriginal.IsEnabled&&Undo.IsEnabled&&hits.Count>0&&
            FitsWithin(Workspace,ExitMode,Check,Undo,SubmitOriginal,Draft,Scroll,FindBar,Status)&&Rail.IsVisible;
        Press(CloseFindButton);
        decisions.Enqueue("cancel");await Submit();
        bool canceled=simulatedCalls.Last()=="cancel"&&TestCommits==before;
        Press(TreeButtonFor(all[0]));
        bool blocked=Paused()&&!SubmitOriginal.IsEnabled;
        Press(Recover);
        Expect("ws_existing_send_gate_unimpacted",armed&&ready&&canceled&&blocked&&Listed&&window==null&&LocalText()==Example);
    }
}
