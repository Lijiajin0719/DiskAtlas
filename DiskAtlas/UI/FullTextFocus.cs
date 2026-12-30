using System.Diagnostics;
using System.Reflection;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Security.Cryptography;
using DiskAtlas.Core.Content;
using DiskAtlas.Infra;
using System.IO.Compression;
using SharpCompress.Archives;

namespace DiskAtlas.UI;

internal sealed class FullTextFocus
{
    private readonly Control page,preview,title,grid,tabsBar,tabs,statusLabel;
    private readonly AppShell shellRef;
    private readonly IndexingDetailButton detailBtn=new();
    private IndexingDetailsPopup? detailPopup;
    private bool layingOutDetail;
    private readonly SearchProgressBand band;
    private readonly FocusCanvas canvas=new();
    private readonly Label caption=new(){AutoEllipsis=true,TextAlign=ContentAlignment.MiddleLeft,Visible=false};
    private readonly PreviewTools toggle=new();
    private bool dual;
    private Rectangle bodyBounds;
    private int pageNumber;
    private static readonly System.Runtime.CompilerServices.ConditionalWeakTable<Control,FullTextFocus> owners=new();
    internal static int LimitDivider(int wanted,int min,int max,Control view)
    {
        if(owners.TryGetValue(view,out var owner)&&owner.dual&&!owner.HasSpaceBesideMetadata())
            min=Math.Min(max,min+(int)Math.Round(38*view.DeviceDpi/96d));
        return Math.Clamp(wanted,min,max);
    }
    private int FreeSpace(Control meta)=>meta.Width-TextRenderer.MeasureText(meta.Text,meta.Font).Width-(int)Math.Round(16*page.DeviceDpi/96d);
    private bool HasSpaceBesideMetadata(){
        var meta=Get<Control>("_metadata");
        return meta.Visible&&FreeSpace(meta)>=Math.Round(146*page.DeviceDpi/96d);
    }
    internal static void SetPreviewBounds(Control view,int x,int y,int width,int height)
    {
        if(!owners.TryGetValue(view,out var owner)){view.SetBounds(x,y,width,height);return;}
        owner.bodyBounds=new(x,y,width,height);owner.Layout();
    }
    private readonly System.Windows.Forms.Timer timer=new(){Interval=65};
    private readonly ToolTip tips=new();
    private readonly Dictionary<string,FieldInfo> fields;
    private CancellationTokenSource? loading,search;
    private ContentHit? current;
    private int match=-2;
    private string? body;
    private bool original=true;
    private T Get<T>(string key)=>(T)fields[key].GetValue(page)!;
    internal static void Attach(Control page)=>_ =new FullTextFocus(page);
    private FullTextFocus(Control owner)
    {
        page=owner;
        fields=page.GetType().GetFields(BindingFlags.Instance|BindingFlags.NonPublic|BindingFlags.Public).ToDictionary(x=>x.Name);
        grid=Get<Control>("_grid");preview=Get<Control>("_preview");title=Get<Control>("_previewTitle");
        tabsBar=Get<Control>("_tabsBar");tabs=Get<Control>("_tabs");statusLabel=Get<Control>("_status");
        band=new SearchProgressBand{Visible=false,OverlayTarget=grid};
        grid.Parent!.Controls.Add(band);
        band.StopRequested+=()=>{if(search!=null && ReferenceEquals(search,Get<CancellationTokenSource?>("_searchCts")))search.Cancel();};
        grid.LocationChanged+=(_,_)=>band.Align();grid.SizeChanged+=(_,_)=>band.Align();
        toggle.SelectMode+=value=>{if(original!=value){original=value;RefreshView();}};
        toggle.Magnify+=canvas.Adjust;
        var metadata=Get<Control>("_metadata");
        metadata.TextChanged+=Layout;metadata.SizeChanged+=Layout;metadata.VisibleChanged+=Layout;
        metadata.FontChanged+=Layout;title.FontChanged+=Layout;
        preview.Parent!.Controls.Add(canvas);title.Parent!.Controls.Add(toggle);title.Parent.Controls.Add(caption);
        bodyBounds=preview.Bounds;owners.Add(preview,this);
        title.LocationChanged+=Layout;title.SizeChanged+=Layout;title.ForeColorChanged+=Layout;
        tips.SetToolTip(canvas,L10n.T("滚轮缩放 · 左键拖动 · 双击重新定位","Wheel to zoom · Drag to pan · Double-click to refocus"));
        Get<Control>("_findCount").TextChanged+=(_,_)=>{if(!page.IsDisposed&&page.Visible)Tick(null,EventArgs.Empty);};
        var shell=shellRef=Get<AppShell>("_shell");
        var service=shell.Service;
        var content=service.Content;
        tabsBar.Controls.Add(detailBtn);
        tips.SetToolTip(detailBtn,L10n.T("查看索引实时详情（悬浮窗）","View live indexing details (floating window)"));
        detailBtn.Click+=(_,_)=>ToggleDetailPopup();
        tabsBar.Layout+=(_,_)=>LayoutDetailButton();
        tabsBar.SizeChanged+=(_,_)=>LayoutDetailButton();
        statusLabel.LocationChanged+=(_,_)=>LayoutDetailButton();
        statusLabel.SizeChanged+=(_,_)=>LayoutDetailButton();
        statusLabel.TextChanged+=(_,_)=>{SyncSearch();LayoutDetailButton();};
        page.BackColorChanged+=(_,_)=>{detailBtn.Invalidate();detailPopup?.ApplyTheme();};
        content.EntriesRemoved+=RefreshAfterCleanup;
        Action<DiskAtlas.Core.IndexPhase,string> onPhase=(_,_)=>RefreshHostActions();
        Action onRebuild=()=>RefreshHostActions();
        service.PhaseChanged+=onPhase;
        service.ManagedRebuildChanged+=onRebuild;
        var syncBtn=Get<Control>("_syncBtn");
        syncBtn.TextChanged+=(_,_)=>{if(!page.IsDisposed&&page.IsHandleCreated)page.PerformLayout();};
        page.Disposed+=(_,_)=>{
            content.EntriesRemoved-=RefreshAfterCleanup;
            service.PhaseChanged-=onPhase;
            service.ManagedRebuildChanged-=onRebuild;
            detailPopup?.ClosePermanently();
            detailPopup?.Dispose();
            detailPopup=null;
        };
        timer.Tick+=Tick;
        page.VisibleChanged+=(_,_)=>{timer.Enabled=page.Visible;if(page.Visible){RefreshHostActions();LayoutDetailButton();Tick(null,EventArgs.Empty);}else{StopLoading();canvas.Clear();body=null;}};
        page.Disposed+=(_,_)=>{timer.Dispose();tips.Dispose();StopLoading();};
        timer.Enabled=page.Visible;
        LayoutDetailButton();
    }
    private void ToggleDetailPopup()
    {
        if(page.IsDisposed)return;
        if(detailPopup==null||detailPopup.IsDisposed)
        {
            detailPopup=new IndexingDetailsPopup(shellRef,
                msg=>page.GetType().GetMethod("ShowStatusNotice",BindingFlags.Instance|BindingFlags.NonPublic|BindingFlags.Public)?.Invoke(page,[msg]),
                open=>detailBtn.PopupOpen=open);
        }
        detailPopup.ToggleNear(detailBtn);
    }
    private void LayoutDetailButton()
    {
        if(layingOutDetail||page.IsDisposed||tabsBar.IsDisposed||tabsBar.Width<60)return;
        layingOutDetail=true;
        try
        {
            int D(int n)=>Math.Max(1,(int)Math.Round(n*Math.Max(96,tabsBar.DeviceDpi)/96d));
            int sz=Math.Min(D(26),Math.Max(D(18),tabsBar.Height-D(6)));
            int bx=tabsBar.Width-sz-D(2);
            int by=Math.Max(0,(tabsBar.Height-1-sz)/2);
            detailBtn.Visible=true;
            detailBtn.SetBounds(bx,by,sz,sz);
            detailBtn.BringToFront();

            int statusRight=bx-D(8);
            int measured=TextRenderer.MeasureText(statusLabel.Text,statusLabel.Font,Size.Empty,TextFormatFlags.SingleLine|TextFormatFlags.NoPadding|TextFormatFlags.NoPrefix).Width+D(12);
            int maxW=Math.Max(0,Math.Min(tabsBar.Width*70/100,statusRight-D(110)));
            int sw=Math.Min(measured,maxW);
            statusLabel.SetBounds(Math.Max(0,statusRight-sw),statusLabel.Top,sw,statusLabel.Height);

            int tabsMaxW=Math.Max(D(44),statusLabel.Left-D(10)-tabs.Left);
            if(tabs.Width!=tabsMaxW)tabs.Width=tabsMaxW;
        }
        finally{layingOutDetail=false;}
    }
    private void RefreshHostActions()
    {
        if(page.IsDisposed||!page.IsHandleCreated)return;
        try
        {
            page.BeginInvoke((Action)(()=>{
                if(page.IsDisposed||page.Disposing)return;
                var flags=BindingFlags.Instance|BindingFlags.NonPublic|BindingFlags.Public;
                var type=page.GetType();
                type.GetMethod("UpdateIndexStatus",flags)?.Invoke(page,[null]);
                type.GetMethod("RefreshProgress",flags)?.Invoke(page,null);
            }));
        }
        catch(InvalidOperationException){}
    }
    private readonly HashSet<ContentQuery> _staleTabs=new(ReferenceEqualityComparer.Instance);
    private bool _refreshInFlight;
    private void RefreshResultsIfNeeded(){
        if(_staleTabs.Count==0&&!_refreshInFlight)return;
        if(Get<CancellationTokenSource?>("_searchCts")!=null)return;
        var query=Get<ContentQuery?>("_lastQuery");
        bool force=_refreshInFlight;_refreshInFlight=false;
        if(query==null||(!_staleTabs.Remove(query)&&!force))return;
        page.GetType().GetMethod("RequestPage",BindingFlags.Instance|BindingFlags.NonPublic)!.Invoke(page,[query.Page,null]);
    }
    private void RefreshAfterCleanup(long count,double rate)
    {
        if(page.IsDisposed||!page.IsHandleCreated)return;
        page.BeginInvoke((Action)(()=>{
            if(page.IsDisposed||page.Disposing)return;
            var flags=BindingFlags.Instance|BindingFlags.NonPublic|BindingFlags.Public;
            var type=page.GetType();
            // Refresh the selected result page, not the text currently being typed.
            // A query already in flight may still hold a pre-cleanup read transaction.
            _staleTabs.Clear();
            foreach(var tab in Get<System.Collections.IEnumerable>("_tabStates"))
                if(tab.GetType().GetField("LastQuery",flags)?.GetValue(tab) is ContentQuery saved)_staleTabs.Add(saved);
            if(Get<ContentQuery?>("_lastQuery") is {} query)_staleTabs.Add(query);
            _refreshInFlight=Get<CancellationTokenSource?>("_searchCts")!=null;
            RefreshResultsIfNeeded();
            type.GetMethod("ShowStatusNotice",flags)!.Invoke(page,[L10n.T(
                $"已清理 {count:N0} 项 · {rate:N0} 项/秒",$"Removed {count:N0} entries · {rate:N0}/s")]);
        }));
    }
    private void Layout(object? sender=null,EventArgs? e=null)
    {
        if(page.IsDisposed||page.Disposing||preview.IsDisposed)return;
        var meta=Get<Control>("_metadata");
        int D(int n)=>Math.Max(1,(int)Math.Round(n*title.DeviceDpi/96d));
        var rect=bodyBounds;
        if(dual){
            int free=FreeSpace(meta);
            bool byMetadata=HasSpaceBesideMetadata();
            string label=pageNumber>0?L10n.T($"第 {pageNumber} 页",$"Page {pageNumber}"):"";
            if(byMetadata)toggle.Arrange(meta.Right,meta.Top+meta.Height/2,free,original,false,label);
            else{
                // Never take space from the filename, path or actions. Reserve a real row above the viewport.
                int row=Math.Min(D(36),Math.Max(0,rect.Height-D(12)));
                toggle.Arrange(rect.Right,rect.Top+D(14),rect.Width,original,true,label);
                rect.Y+=row;rect.Height-=row;
                if(row<D(28)){
                    // During a short-lived splitter resize, keep the content inside the remaining client area.
                    rect.Height=Math.Max(0,bodyBounds.Height-D(28));
                    rect.Y=bodyBounds.Top+D(28);
                }
            }
            caption.Text=byMetadata&&label.Length>0?label+" · "+title.Text:title.Text;
            caption.Font=title.Font;caption.ForeColor=title.ForeColor;caption.BackColor=title.Parent!.BackColor;
            caption.Bounds=title.Bounds;
            toggle.BringToFront();
        }
        preview.Bounds=rect;
        canvas.Bounds=preview.Bounds;
        canvas.BackColor=Theme.Current.ImageCanvas;canvas.ForeColor=title.ForeColor;
    }
    private void SyncSearch()
    {
        if(page.IsDisposed||band.IsDisposed)return;
        var next=Get<CancellationTokenSource?>("_searchCts");
        if(ReferenceEquals(search,next))return;
        if(search!=null)band.End(search);
        search=next;
        if(next!=null){band.Begin(next,L10n.T("正在检索…","Searching…"));band.BringToFront();}
    }
    private (int,int) span;
    private void Tick(object? sender,EventArgs e)
    {
        SyncSearch();
        RefreshResultsIfNeeded();
        bool running=shellRef.Service.Content.IsIndexingActive(shellRef.Service);
        detailBtn.LiveRunning=running;
        if(running)detailBtn.StepPulse(0.24f);
        var hit=Get<ContentHit?>("_selected");
        int i=Get<int>("_currentMatch");
        string raw=Get<string>("_content");
        var list=Get<List<(int,int)>>("_matchesInContent");
        var pos=(uint)i<(uint)list.Count?list[i]:default;
        if(ReferenceEquals(current,hit)&&match==i&&ReferenceEquals(body,raw)&&pos==span)return;
        current=hit;match=i;body=raw;span=pos;
        RefreshView();
    }
    private void StopLoading(){loading?.Cancel();loading?.Dispose();loading=null;}
    private async void RefreshView()
    {
        StopLoading();canvas.Clear();
        var hit=current;
        var raw=body??"";
        var (offset,len)=span;
        if(offset<0||len<0||offset>raw.Length-len){offset=0;len=0;}
        var request=hit==null?null:FocusRequest.Create(hit,raw,offset,len);
        pageNumber=request?.Number??0;
        bool wasDual=dual;
        dual=request!=null;toggle.Visible=dual;
        if(wasDual!=dual)page.PerformLayout();

        toggle.BringToFront();
        canvas.Visible=request!=null&&original;
        // Keep the full title bounds even in compact mode.
        title.Visible=request==null;
        caption.Visible=request!=null;caption.Text=title.Text;caption.BringToFront();Layout();
        if(request==null||!original)return;
        canvas.BringToFront();Layout();
        canvas.Message=L10n.T("正在定位原图…","Locating match…");
        var job=loading=new CancellationTokenSource(TimeSpan.FromSeconds(50));
        var token=job.Token;
        try{
            await Task.Delay(120,token);
            var frame=await Task.Run(()=>request.Render(token),token);
            if(job!=loading||canvas.IsDisposed){frame.Image.Dispose();return;}
            canvas.ShowFrame(frame);
            if(request.Ext is "pdf" or "tiff" or "tif")pageNumber=frame.Page;
            Layout();
        }catch(Exception){
            if(job==loading&&!canvas.IsDisposed)canvas.Message=L10n.T("无法定位原图，可切换到文本查看","Original unavailable. Switch to text.");
        }
    }
}

internal sealed record FocusRequest(string PathName,string Ext,string Keyword,int Number,int Occurrence,string? Member)
{
    private string Body {get;init;}="";
    private int Offset {get;init;}
    private int PageStart {get;init;}
    private int PageEnd {get;init;}
    private long ExpectedSize {get;init;}
    private long ExpectedTime {get;init;}
    private static readonly Regex Heading=new(@"(?m)^(?:【第 (\d+) 页】|\[Page (\d+)\]|【嵌入图片 (\d+)：(.+)】|\[Embedded image (\d+): (.+)\]|===== (.+) =====)\r?$",RegexOptions.CultureInvariant,TimeSpan.FromMilliseconds(200));
    internal static FocusRequest? Create(ContentHit hit,string body,int offset,int length)
    {
        string ext=hit.Ext.TrimStart('.').ToLowerInvariant();
        bool office=ContentFormats.OcrOfficeContainer(ext),archive=ContentFormats.ArchiveExts.Contains(ext);
        if(!office&&!archive&&ext!="pdf"&&!ContentFormats.ImageExts.Contains(ext))return null;
        int page=0,start=0,end=body.Length;string? member=null;
        if(office||archive||ext is "pdf" or "tif" or "tiff"){
            try{
                foreach(Match h in Heading.Matches(body)){
                    if(h.Index>offset){end=h.Index;break;}
                    if(h.Groups[7].Success){member=h.Groups[7].Value;page=0;}
                    else if(h.Groups[3].Success||h.Groups[5].Success)member=h.Groups[4].Value+h.Groups[6].Value;
                    else int.TryParse(h.Groups[1].Value+h.Groups[2].Value,out page);
                    start=h.Index+h.Length;
                }
            }catch(RegexMatchTimeoutException){return null;}
            if((office||archive)&&member==null)return null;
        }
        string key=length is >0 and <=2048?body.Substring(offset,length):"";
        int occurrence=0;
        if(key.Length!=0)for(int i=start;i<offset;){
            i=body.IndexOf(key,i,offset-i,StringComparison.OrdinalIgnoreCase);if(i<0)break;
            occurrence++;i+=key.Length;
        }
        return new(hit.Path,ext,key,page,occurrence,member){Body=body,Offset=offset,PageStart=start,PageEnd=end,
            ExpectedSize=hit.Size,ExpectedTime=hit.ModifiedFileTime};
    }
    internal sealed record Frame(Bitmap Image,RectangleF Highlight,int Page);
    private sealed record Box(int Page,float X,float Y,float R,float B);
    internal Frame Render(CancellationToken token)
    {
        if(ExpectedTime>0){
            var file=new FileInfo(PathName);
            if(!file.Exists||file.Length!=ExpectedSize||file.LastWriteTimeUtc.ToFileTimeUtc()!=ExpectedTime)
                throw new IOException("Source no longer matches index");
        }
        if(Member==null)return Read(PathName,Ext,token);
        string suffix=Path.GetExtension(Member).TrimStart('.').ToLowerInvariant();
        if(!ContentFormats.ImageExts.Contains(suffix)&&suffix!="pdf")throw new InvalidDataException();
        string temp=Path.Combine(Path.GetTempPath(),$"da-view-{Guid.NewGuid():N}.{suffix}");
        using(var output=new FileStream(temp,FileMode.CreateNew,FileAccess.Write,FileShare.None)){
            try{
                if(ContentFormats.OcrOfficeContainer(Ext)){
                    using var zip=ZipFile.OpenRead(PathName);
                    var item=ContentFormats.OfficeMedia(zip,Ext).First(x=>Path.GetFileName(x.FullName)==Member);
                    using var input=item.Open();Copy(input);
                }else{
                    using var archive=ArchiveFactory.OpenArchive(PathName);
                    using var input=archive.Entries.First(x=>x.Key==Member).OpenEntryStream();Copy(input);
                }
                void Copy(Stream input){
                    var buf=new byte[65536];int n;
                    while((n=input.Read(buf))>0){
                        token.ThrowIfCancellationRequested();
                        if(output.Length+n>24*1024*1024)throw new InvalidDataException();
                        output.Write(buf,0,n);
                    }
                }
            }catch{output.Close();File.Delete(temp);throw;}
        }
        try{return Read(temp,suffix,token);}finally{File.Delete(temp);}
    }
    private sealed record Location(string Anchor,int Column,int Repeat,int Total,int Page,RectangleF? Native=null);
    private Location Locate(string ext,string path,CancellationToken token)
    {
        static string Compact(string s)=>string.Concat(s.Where(ch=>!char.IsWhiteSpace(ch)));
        int first=Offset==0?0:Body.LastIndexOf('\n',Offset-1)+1;
        int last=Body.IndexOf('\n',Offset);if(last<0)last=Body.Length;
        string anchor=Compact(Body[first..last]);
        int before=0,total=0;
        if(Keyword.Length>0&&first>=PageStart&&anchor.Length<=32768){
            for(int i=PageStart;i<PageEnd;){
                token.ThrowIfCancellationRequested();
                int end=Body.IndexOf('\n',i,PageEnd-i);if(end<0)end=PageEnd;
                if(Compact(Body[i..end])==anchor){total++;if(i<first)before++;}
                i=end+1;
            }
        }
        var ocr=new Location(anchor.Length>32768?"":anchor,Compact(Body[first..Offset]).Length,before,total,Number);
        if(ext!="pdf"||Keyword.Length==0||Offset<PageStart)return ocr;
        // Mixed pages put the native text first. Use the exact indexed character interval,
        // including the page offset, before considering the OCR-only remainder.
        try{
            using var document=UglyToad.PdfPig.PdfDocument.Open(path,new UglyToad.PdfPig.ParsingOptions{UseLenientParsing=true,SkipMissingFonts=true});
            int cursor=PageStart;
            for(int n=Math.Max(1,Number);n<=(Number>0?Number:Math.Min(600,document.NumberOfPages));n++){
                token.ThrowIfCancellationRequested();
                var page=document.GetPage(n);
                string native=ContentFormats.Clean(page.Text);
                if(native.Length==0)continue;
                while(cursor<PageEnd&&Body[cursor]=='\n')cursor++;
                if(!Body.AsSpan(cursor,PageEnd-cursor).StartsWith(native,StringComparison.Ordinal))break;
                if(Offset>=cursor+native.Length){cursor+=native.Length;continue;}
                var fallback=ocr with{Page=n,Anchor="",Total=0};
                if(Offset<cursor||Offset+Keyword.Length>cursor+native.Length||page.Rotation.Value!=0||
                    page.CropBox.Bounds.Left!=0||page.CropBox.Bounds.Bottom!=0)return fallback;
                var raw=string.Concat(page.Letters.Select(l=>l.Value));
                int origin=raw.IndexOf(native,StringComparison.Ordinal);
                if(origin<0||origin!=raw.LastIndexOf(native,StringComparison.Ordinal))return fallback;
                int begin=origin+Offset-cursor,pos=0;
                double x=page.Width,y=page.Height,r=0,b=0;
                foreach(var letter in page.Letters){
                    if(pos>=begin+Keyword.Length)break;
                    pos+=letter.Value.Length;
                    if(pos<=begin||string.IsNullOrWhiteSpace(letter.Value))continue;
                    var box=letter.BoundingBox;
                    x=Math.Min(x,box.Left);r=Math.Max(r,box.Right);
                    y=Math.Min(y,page.Height-box.Top);b=Math.Max(b,page.Height-box.Bottom);
                }
                if(x<0||y<0||r>page.Width||b>page.Height||x>=r||y>=b)return fallback;
                return fallback with{Native=RectangleF.FromLTRB((float)(x/page.Width),(float)(y/page.Height),
                    (float)(r/page.Width),(float)(b/page.Height))};
            }
        }catch(Exception ex)when(ex is not OperationCanceledException and not OutOfMemoryException){ }
        return ocr;
    }
    private Frame Read(string path,string ext,CancellationToken token)
    {
        string exe=Path.Combine(AppContext.BaseDirectory,"DiskAtlas.OcrWorker.exe");
        using var expected=typeof(ContentFormats).Assembly.GetManifestResourceStream("DiskAtlas.Resources.NativeOcr.exe")!;
        using var file=File.Open(exe,FileMode.Open,FileAccess.Read,FileShare.Read);
        if(File.Exists(exe+".config")||(File.GetAttributes(exe)&FileAttributes.ReparsePoint)!=0||
           file.Length!=expected.Length||!SHA256.HashData(file).AsSpan().SequenceEqual(SHA256.HashData(expected)))throw new InvalidDataException();
        using var worker=Process.Start(new ProcessStartInfo(exe){UseShellExecute=false,CreateNoWindow=true,RedirectStandardInput=true,RedirectStandardOutput=true,
            StandardInputEncoding=new UTF8Encoding(false),StandardOutputEncoding=Encoding.UTF8})!;
        void Stop(){try{if(!worker.HasExited)worker.Kill();}catch(InvalidOperationException){}}
        using var reg=token.Register(Stop);
        try{
            if(worker.StandardOutput.ReadLine()!="@@READY@@")throw new IOException();
            string kind=ext=="pdf"?"pdf":ext is "tif" or "tiff"?"tiff":"image";
            var location=Locate(ext,path,token);
            foreach(string key in location.Native==null&&Keyword.Length>0?new[]{Keyword,""}:new[]{""}){
                token.ThrowIfCancellationRequested();
                int[]? pages=location.Page>0?[location.Page]:key.Length==0?[1]:null;
                worker.StandardInput.WriteLine(JsonSerializer.Serialize(new{Path=Path.GetFullPath(path),Kind=kind,Pages=pages,Focus=key,location.Anchor,location.Column,location.Repeat,location.Total}));
                worker.StandardInput.Flush();
                string? line=worker.StandardOutput.ReadLine();
                if(line=="@@END@@")continue;
                if(line?.StartsWith("@@FOCUS@@",StringComparison.Ordinal)!=true)throw new IOException();
                var box=JsonSerializer.Deserialize<Box>(line[9..])!;
                using var stream=new MemoryStream(Convert.FromBase64String(worker.StandardOutput.ReadLine()!));
                using var image=new Bitmap(stream);
                var highlight=RectangleF.FromLTRB(box.X,box.Y,box.R,box.B);
                if(location.Native is {} n && box.Page==location.Page)
                    highlight=new(n.X*image.Width,n.Y*image.Height,n.Width*image.Width,n.Height*image.Height);
                return new(new Bitmap(image),highlight,box.Page);
            }
            throw new InvalidDataException();
        }finally{Stop();worker.WaitForExit(2000);}
    }
}

internal sealed class FocusCanvas:Control,IWheelScrollTarget
{
    private FocusRequest.Frame? frame;
    private float zoom,x,y;
    private Point drag;
    private string message="";
    internal string Message{set{message=value;Invalidate();}}
    public FocusCanvas(){DoubleBuffered=true;ResizeRedraw=true;Visible=false;Cursor=Cursors.Hand;}
    internal void Clear(){frame?.Image.Dispose();frame=null;Capture=false;Message="";}
    internal void ShowFrame(FocusRequest.Frame value){Clear();frame=value;Center();}
    protected override void Dispose(bool disposing){if(disposing)Clear();base.Dispose(disposing);}
    protected override void OnSizeChanged(EventArgs e){base.OnSizeChanged(e);Center();}
    protected override void OnDoubleClick(EventArgs e){base.OnDoubleClick(e);Center();}
    internal void Adjust(int direction){if(direction==0)Center();else Zoom(new(Width/2,Height/2),direction*120);}
    private void Center(){
        if(frame==null||Width==0||Height==0)return;
        var box=frame.Highlight;var image=frame.Image;
        float fit=Math.Min((float)Width/image.Width,(float)Height/image.Height);
        float target=Math.Min(Height*.46f,Math.Max(Height*.105f,20f*DeviceDpi/96f));
        zoom=box.IsEmpty?fit:Math.Max(fit,Math.Min(Width*.54f/box.Width,target/box.Height));
        zoom=Math.Clamp(zoom,.01f,12);
        x=Width/2f-(box.X+box.Width/2)*zoom;y=Height/2f-(box.Y+box.Height/2)*zoom;
        Clamp();
    }
    private void Clamp(){
        static float Limit(float p,float spare)=>spare>=0?spare/2:Math.Clamp(p,spare,0);
        x=Limit(x,Width-frame!.Image.Width*zoom);y=Limit(y,Height-frame.Image.Height*zoom);Invalidate();
    }
    internal (float Zoom,float X,float Y) Transform=>(zoom,x,y);
    public bool HandleWheel(int delta){Zoom(PointToClient(MousePosition),delta);return true;}
    protected override void OnMouseWheel(MouseEventArgs e)=>Zoom(e.Location,e.Delta);
    private void Zoom(Point p,int delta){
        if(frame==null||zoom<=0)return;
        float next=Math.Clamp(zoom*MathF.Pow(1.18f,delta/120f),.01f,24);
        x=p.X+(x-p.X)*next/zoom;y=p.Y+(y-p.Y)*next/zoom;zoom=next;Clamp();
    }
    protected override void OnMouseDown(MouseEventArgs e){if(e.Button==MouseButtons.Left){Focus();drag=e.Location;Capture=true;Cursor=Cursors.SizeAll;}}
    protected override void OnMouseMove(MouseEventArgs e){if(Capture&&frame!=null){x+=e.X-drag.X;y+=e.Y-drag.Y;drag=e.Location;Clamp();}}
    protected override void OnMouseUp(MouseEventArgs e){Capture=false;Cursor=Cursors.Hand;}
    protected override void OnPaint(PaintEventArgs e){
        if(frame==null){TextRenderer.DrawText(e.Graphics,message,Font,ClientRectangle,ForeColor,TextFormatFlags.HorizontalCenter|TextFormatFlags.VerticalCenter|TextFormatFlags.WordBreak);return;}
        var g=e.Graphics;var b=frame.Highlight;
        g.DrawImage(frame.Image,x,y,frame.Image.Width*zoom,frame.Image.Height*zoom);
        if(!b.IsEmpty){
            var r=new RectangleF(x+b.X*zoom-2,y+b.Y*zoom-2,b.Width*zoom+4,b.Height*zoom+4);
            using var fill=new SolidBrush(Color.FromArgb(76,255,205,0));using var edge=new Pen(Color.DarkOrange,2);
            g.FillRectangle(fill,r);g.DrawRectangle(edge,r);
        }else TextRenderer.DrawText(g,L10n.T("未识别到准确位置","Exact location unavailable"),Font,new Point(4,4),Color.White,Color.FromArgb(50,56,66));
    }
}
