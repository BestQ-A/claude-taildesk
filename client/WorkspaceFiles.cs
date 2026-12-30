using System.IO;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace ClaudeTailDesk;

public partial class MainWindow
{
    sealed record FileEntry(string Name,string Path,string Kind,long Size,bool Sensitive,string Ext);
    sealed record DirectoryPage(FileEntry[] Entries,int Total,bool Truncated,string RootHash,string? Error=null);
    sealed record FileData(string? Kind,long Size,string? Content,bool Truncated,string? Base64,string? Error);
    sealed record GitChange(string Path,string Code,bool Staged,bool Unstaged,bool Sensitive);
    sealed record GitPage(bool IsGit,GitChange[] Changes,string Branch,int Ahead,int Behind,int Total,bool Truncated,string? Error);
    sealed record DiffData(string? Diff,bool Binary,bool Empty,bool Truncated,string? Error);
    static readonly JsonSerializerOptions WorkspaceFormat=new(JsonSerializerDefaults.Web);
    readonly Dictionary<string,DirectoryPage> directories=new();
    readonly Dictionary<string,Task> loadingDirs=new();
    readonly HashSet<string> expandedFolders=[];
    string rootHash="",filePath="",diffPath="";
    int fileStart,fileEnd,fileGeneration,gitGeneration;
    FileData? previewFile;
    bool sourceMode,gitLoaded;
    static readonly GridLength HalfPane=new(1,GridUnitType.Star),LargePane=new(1.65,GridUnitType.Star);
    static readonly Brush AddedLine=Ink("#EBF7F0"),RemovedLine=Ink("#FCEEEF"),HunkLine=Ink("#EEF4F5"),FocusedLine=Ink("#FFF0C8");
    static string FileSize(long n)=>n<1024?n+" B":n<1048576?$"{n/1024d:0.#} KB":$"{n/1048576d:0.#} MB";
    static TextBlock WsLabel(string text,bool strong=false)=>new(){
        Text=text,TextWrapping=TextWrapping.Wrap,FontSize=strong?13:12,
        FontWeight=strong?FontWeights.SemiBold:FontWeights.Normal,Foreground=Ink(strong?"#294D48":"#617571"),
        Margin=new Thickness(8,strong?14:7,8,7)
    };
    static Border WsMessage(string text)=>new(){
        CornerRadius=new CornerRadius(8),Background=Ink("#EEF4F3"),Padding=new Thickness(9),
        Margin=new Thickness(5,9,5,5),VerticalAlignment=VerticalAlignment.Top,Child=WsLabel(text)
    };
    Button WorkspaceRow(string title,string icon,string tip,Action open,string detail="",bool selected=false,int indent=0)
    {
        var panel=new DockPanel();
        panel.Children.Add(new TextBlock{Text=icon,FontFamily=IconFont,FontSize=14,Width=24,
            Foreground=Ink("#277C6D"),VerticalAlignment=VerticalAlignment.Center});
        if(detail.Length>0){
            var hint=new TextBlock{Text=detail,Foreground=Ink("#607A78"),FontSize=11,Margin=new Thickness(6,0,0,0),
                VerticalAlignment=VerticalAlignment.Center};
            DockPanel.SetDock(hint,Dock.Right);panel.Children.Add(hint);
        }
        panel.Children.Add(new TextBlock{Text=title,TextTrimming=TextTrimming.CharacterEllipsis,
            VerticalAlignment=VerticalAlignment.Center,FontWeight=selected?FontWeights.SemiBold:FontWeights.Normal});
        var button=new Button{Style=(Style)FindResource("WorkspaceRow"),Content=panel,ToolTip=tip,
            Background=selected?Ink("#DBF0E9"):Brushes.Transparent,Margin=new Thickness(Math.Min(7,indent)*14,1,0,1)};
        System.Windows.Automation.AutomationProperties.SetName(button,title);
        button.Click+=(_,_)=>open();
        return button;
    }

    void ClearFiles()
    {
        fileGeneration++;
        directories.Clear();loadingDirs.Clear();expandedFolders.Clear();
        rootHash="";
        FileFilter.Clear();FileRows.Children.Clear();TreeScroll.ScrollToTop();
        ResetFilePreview();
    }
    void ResetFilePreview()
    {
        filePath="";previewFile=null;
        FileHeader.Visibility=Visibility.Collapsed;
        FilePreview.Child=null;Breadcrumb.Children.Clear();
        FileMeta.Text="";
        TreeHeight.Height=HalfPane;PreviewHeight.Height=new(0);
    }
    void CloseFileClick(object sender,RoutedEventArgs e){navigationId++;ResetFilePreview();DrawTree();}
    Task LoadDirectory(string path)
    {
        if(chosen==null||directories.ContainsKey(path))return Task.CompletedTask;
        if(loadingDirs.TryGetValue(path,out var task))return task;
        int generation=fileGeneration;
        loadingDirs[path]=Task.CompletedTask;
        DrawTree();
        async Task Fetch(string id)
        {
            var value=await WorkspaceRead("fs_list",id,path);
            if(generation!=fileGeneration)return;
            loadingDirs.Remove(path);
            var page=value.Deserialize<DirectoryPage>(WorkspaceFormat)!;
            directories[path]=page;
            if(path=="")rootHash=page.RootHash??"";
            DrawTree();
        }
        task=Fetch(chosen.Id);
        if(!task.IsCompleted)loadingDirs[path]=task;
        return task;
    }
    void FileFilterChanged(object sender,TextChangedEventArgs e)
    {
        if(!active)return;
        FilterHint.Visibility=ShowIf(FileFilter.Text=="");
        DrawTree();
    }
    void DrawTree()
    {
        FileRows.Children.Clear();
        string filter=FileFilter.Text.Trim();
        void AddDirectory(string folder,int depth)
        {
            if(!directories.TryGetValue(folder,out var page)){
                if(loadingDirs.ContainsKey(folder))FileRows.Children.Add(WsLabel("正在读取目录…"));
                return;
            }
            if(page.Error!=null){FileRows.Children.Add(WsMessage(WorkspaceMessage(page.Error)));return;}
            if(page.Truncated)FileRows.Children.Add(WsLabel($"仅列出前 {page.Entries.Length} / {page.Total} 项"));
            if(page.Total==0)FileRows.Children.Add(WsLabel("空目录"));
            foreach(var entry in page.Entries){
                bool dir=entry.Kind=="dir",expanded=expandedFolders.Contains(entry.Path);
                if(entry.Name.Contains(filter,StringComparison.OrdinalIgnoreCase)){
                    string icon=entry.Sensitive?"\uE72E":dir?expanded?"\uE70D":"\uE76C":IsHtml(entry.Path)?"\uE774":"\uE8A5";
                    var row=WorkspaceRow(entry.Name,icon,entry.Sensitive?"已锁定 · "+entry.Path:entry.Path,()=>{
                        if(dir){
                            if(!expandedFolders.Remove(entry.Path)){
                                expandedFolders.Add(entry.Path);
                                _=LoadDirectory(entry.Path);
                            }
                            DrawTree();
                        }else workspaceNavigation=ShowFile(entry.Path);
                    },entry.Sensitive?"已锁定":dir?"目录":FileSize(entry.Size),entry.Path==filePath,depth);
                    row.Tag=entry;row.IsEnabled=!entry.Sensitive;
                    FileRows.Children.Add(row);
                }
                if(dir&&(expanded||filter!=""&&directories.ContainsKey(entry.Path)))AddDirectory(entry.Path,depth+1);
            }
        }
        AddDirectory("",0);
        if(filter!=""&&FileRows.Children.Count==0)FileRows.Children.Add(WsLabel("已加载的目录中无匹配项"));
    }
    void ShowPath(string path)
    {
        Breadcrumb.Children.Clear();
        string folder="";
        foreach(var name in path.Split('/')){
            if(folder!="")Breadcrumb.Children.Add(new TextBlock{Text="/",Foreground=Ink("#94A6A4"),VerticalAlignment=VerticalAlignment.Center});
            folder=folder==""?name:folder+"/"+name;
            if(folder==path){
                Breadcrumb.Children.Add(new TextBlock{Text=name,Margin=new Thickness(5,0,2,0),FontWeight=FontWeights.SemiBold,
                    ToolTip=path,VerticalAlignment=VerticalAlignment.Center});
            }else{
                string ancestor=folder;
                var button=new Button{Content=name,Style=(Style)FindResource("WorkspaceAction"),ToolTip="展开目录"};
                button.Click+=async (_,_)=>{
                    int epoch=fileGeneration;
                    FileFilter.Clear();
                    string next="";
                    foreach(string part in ancestor.Split('/')){
                        if(epoch!=fileGeneration)return;
                        next=next==""?part:next+"/"+part;
                        expandedFolders.Add(next);
                        await LoadDirectory(next);
                    }
                    if(epoch!=fileGeneration)return;
                    DrawTree();
                    FileRows.Children.OfType<Button>().FirstOrDefault(b=>b.Tag is FileEntry entry&&entry.Path==ancestor)?.BringIntoView();
                };
                Breadcrumb.Children.Add(button);
            }
        }
        PathScroll.ScrollToRightEnd();
    }
    async Task ShowFile(string path,int start=0,int end=0,string? fallback=null)
    {
        if(chosen==null)return;
        int intent=++navigationId;
        var value=await WorkspaceRead("fs_read",chosen.Id,path);
        if(navigationId!=intent)return;
        var file=value.Deserialize<FileData>(WorkspaceFormat)!;
        if(file.Error!=null&&fallback!=null){CopyWorkspace(fallback,reason:WorkspaceMessage(file.Error));return;}
        FilesTab.IsChecked=true;
        SetInspector(true);ShowWorkspaceTab();
        filePath=path;fileStart=start;fileEnd=Math.Max(start,end);
        previewFile=file;sourceMode=start>0;
        TreeHeight.Height=HalfPane;PreviewHeight.Height=LargePane;
        FileHeader.Visibility=Visibility.Visible;
        ShowPath(path);DrawTree();RenderPreview();
    }
    void CopyFileClick(object sender,RoutedEventArgs e)=>CopyWorkspace(sender==CopyChange?diffPath:filePath);
    void ViewHtmlClick(object sender,RoutedEventArgs e)=>workspaceNavigation=OpenHtml(filePath);
    void ViewSourceClick(object sender,RoutedEventArgs e){sourceMode=!sourceMode;RenderPreview();}
    void PreviewFileWheel(object sender,MouseWheelEventArgs e)
    {
        if(FilePreview.Child is ScrollViewer area){
            area.ScrollToVerticalOffset(area.VerticalOffset-e.Delta*.76);
            e.Handled=true;
        }
    }
    TextBox PreviewCode(MdCodeBlock code)
    {
        var box=new TextBox{IsReadOnly=true,IsUndoEnabled=false,TextWrapping=TextWrapping.Wrap,Text=code.Code,
            FontFamily=RichReadingBox.Mono,Background=Ink("#F0F6F4"),Padding=new Thickness(8),Margin=new Thickness(0,6,0,6)};
        box.PreviewMouseWheel+=PreviewFileWheel;
        return box;
    }
    void RenderPreview()
    {
        if(previewFile is not {} file)return;
        string ext=Path.GetExtension(filePath).ToLowerInvariant();
        bool text=file.Error==null&&file.Kind=="text",markdown=text&&ext is ".md" or ".markdown";
        ViewSource.Visibility=ShowIf(markdown);
        ViewHtml.Visibility=ShowIf(text&&IsHtml(filePath));
        ViewSource.Content=sourceMode?"排版阅读":"查看源码";
        string language=markdown?"Markdown":ext.Length>1?ext[1..].ToUpperInvariant():"文本";
        FileMeta.Text=file.Error!=null?"只读预览":$"{language}  ·  {FileSize(file.Size)}"+(file.Truncated?"  ·  已截断":"");
        if(file.Error!=null||file.Kind is "binary" or "too_large"){
            FilePreview.Child=WsMessage(WorkspaceMessage(file.Error??file.Kind));return;
        }
        if(file.Kind=="image"){
            try{
                using var stream=new MemoryStream(Convert.FromBase64String(file.Base64!));
                var bitmap=new BitmapImage();
                bitmap.BeginInit();bitmap.CacheOption=BitmapCacheOption.OnLoad;
                bitmap.StreamSource=stream;bitmap.DecodePixelWidth=1200;bitmap.EndInit();bitmap.Freeze();
                FilePreview.Child=new Image{Source=bitmap,Stretch=Stretch.Uniform,StretchDirection=StretchDirection.DownOnly};
            }catch(Exception ex) when(ex is FormatException or ArgumentException or IOException or InvalidOperationException or NotSupportedException
                or System.Runtime.InteropServices.COMException){
                FilePreview.Child=WsMessage("此图片无法解码，可复制路径查看。");
            }
            return;
        }
        string content=file.Content??"";
        if(markdown&&!sourceMode){
            var blocks=MarkdownParser.Parse(content);
            // Bound the number of rich WPF elements on generated reports.
            if(blocks.Sum(MarkdownUnits)<=400&&content.Length<=128*1024){
                var panel=new StackPanel{Margin=new Thickness(10,4,10,12)};
                RenderBlocks(panel,blocks,true);
                FilePreview.Child=new ScrollViewer{Content=panel,VerticalScrollBarVisibility=ScrollBarVisibility.Auto};
                return;
            }
            FileMeta.Text+=" · 复杂文档显示源码";
        }
        FilePreview.Child=WorkspaceLines(content,false,fileStart,fileEnd);
    }
    static int MarkdownUnits(MdBlock block)=>block switch{
        MdTable table=>table.Rows.Length*table.Columns.Length,
        MdList list=>list.Items.Sum(i=>1+i.Blocks.Sum(MarkdownUnits)),
        MdBlockQuote quote=>1+quote.Blocks.Sum(MarkdownUnits),
        _=>1
    };
    sealed record PreviewLine(int Index,string Text,Brush Background,bool Diff)
    {
        public string Number=>Diff?"":Index.ToString();
        public double Gutter=>Diff?0:50;
    }
    static ListBox LineList(PreviewLine[] lines)
    {
        var list=new ListBox{Background=Brushes.White,BorderThickness=new Thickness(0),Padding=new Thickness(0),
            FontFamily=RichReadingBox.Mono,FontSize=13,ItemsSource=lines,IsTextSearchEnabled=false,
            ItemContainerStyle=new Style(typeof(ListBoxItem)){Setters={
                new Setter(Control.PaddingProperty,new Thickness(0)),
                new Setter(Control.HorizontalContentAlignmentProperty,HorizontalAlignment.Stretch)}}
        };
        VirtualizingPanel.SetIsVirtualizing(list,true);
        VirtualizingPanel.SetVirtualizationMode(list,VirtualizationMode.Recycling);
        ScrollViewer.SetCanContentScroll(list,true);
        ScrollViewer.SetHorizontalScrollBarVisibility(list,ScrollBarVisibility.Auto);
        return list;
    }
    ListBox WorkspaceLines(string content,bool diff,int start=0,int end=0)
    {
        var rows=content.ReplaceLineEndings("\n").Split('\n').Select((line,i)=>{
            var background=diff?line.StartsWith('+')?AddedLine:line.StartsWith('-')?RemovedLine:
                line.StartsWith("@@",StringComparison.Ordinal)?HunkLine:Brushes.Transparent:
                i+1>=start&&i+1<=end?FocusedLine:Brushes.Transparent;
            return new PreviewLine(i+1,line,background,diff);
        }).ToArray();
        var list=LineList(rows);
        list.ItemTemplate=(DataTemplate)FindResource("WorkspaceLine");
        list.PreviewKeyDown+=(_,e)=>{
            var modifiers=testing&&sampleLineModifiers.HasValue?sampleLineModifiers.Value:Keyboard.Modifiers;
            if(modifiers!=ModifierKeys.Control||e.Key!=Key.C||list.SelectedItem is not PreviewLine row)return;
            e.Handled=true;
            CopyWorkspaceText(row.Text,"已复制当前行");
        };
        if(start>0){
            if(start>rows.Length)FileMeta.Text+=" · 行号超出预览范围";
            else list.Loaded+=(_,_)=>{
                list.ScrollIntoView(rows[start-1]);
                list.UpdateLayout();
                if(Descendants<ScrollViewer>(list).FirstOrDefault() is {} scroll)
                    scroll.ScrollToVerticalOffset(Math.Max(0,start-3));
            };
        }
        return list;
    }

    void ClearChanges()
    {
        gitGeneration++;
        gitLoaded=false;diffPath="";
        GitCount.Text=GitBranch.Text=DiffName.Text="";
        GitBranch.ToolTip=DiffName.ToolTip=null;
        ChangesHeight.Height=HalfPane;DiffHeight.Height=new(0);
        GitRows.Children.Clear();DiffPreview.Child=null;
        DiffHeader.Visibility=Visibility.Collapsed;
    }
    async Task LoadChanges()
    {
        if(chosen==null)return;
        int epoch=gitGeneration;
        gitLoaded=true;
        GitBranch.Text="正在读取变更…";
        var reply=await WorkspaceRead("git_status",chosen.Id);
        if(epoch!=gitGeneration)return;
        var page=reply.Deserialize<GitPage>(WorkspaceFormat)!;
        if(page.Error!=null||!page.IsGit){
            GitBranch.Text="Git";
            GitRows.Children.Add(WsMessage(WorkspaceMessage(page.Error??"not_git")));return;
        }
        GitBranch.Text=$"{page.Branch}   ↑ {page.Ahead}   ↓ {page.Behind}";
        GitBranch.ToolTip=GitBranch.Text;
        GitCount.Text=page.Truncated?$"已截断 · {page.Changes.Length} / {page.Total}":$"{page.Total} 项变更";
        if(page.Total==0)GitRows.Children.Add(WsLabel("当前工作区没有变更。"));
        foreach(var change in page.Changes){
            var row=WorkspaceRow(change.Path,change.Sensitive?"\uE72E":"\uE8A5",change.Path,
                ()=>workspaceNavigation=ShowDiff(change),change.Sensitive?"已锁定":change.Code.Trim()+" · "+
                (change.Code=="??"?"未跟踪":change.Staged&&change.Unstaged?"部分暂存":change.Staged?"已暂存":"未暂存"));
            row.Tag=change;GitRows.Children.Add(row);
        }
    }
    async Task ShowDiff(GitChange change)
    {
        if(chosen==null)return;
        int intent=++navigationId;
        var data=change.Sensitive?new DiffData(null,false,false,false,"blocked_secret"):
            (await WorkspaceRead("git_diff",chosen.Id,change.Path)).Deserialize<DiffData>(WorkspaceFormat)!;
        if(intent!=navigationId)return;
        diffPath=change.Path;
        ChangesHeight.Height=HalfPane;DiffHeight.Height=LargePane;
        DiffHeader.Visibility=Visibility.Visible;
        DiffName.Text=(data.Truncated?"已截断 · ":"")+Path.GetFileName(change.Path);
        DiffName.ToolTip=change.Path;
        ViewChange.IsEnabled=!change.Sensitive&&data.Error!= "blocked_secret";
        foreach(var row in GitRows.Children.OfType<Button>())row.Background=Equals(row.Tag,change)?Ink("#DBF0E9"):Brushes.Transparent;
        DiffPreview.Child=data.Error!=null?WsMessage(WorkspaceMessage(data.Error)):
            data.Binary?WsMessage("二进制文件，无法显示差异"):
            data.Empty?WsMessage(data.Truncated?"内容过大，无法显示差异":"没有可显示的差异。"):
            WorkspaceLines(data.Diff??"",true);
    }
    void ViewChangeClick(object sender,RoutedEventArgs e)=>workspaceNavigation=ShowFile(diffPath);
}
