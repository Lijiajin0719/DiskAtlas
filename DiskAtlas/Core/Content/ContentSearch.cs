using System.Buffers;
using System.Diagnostics;
using System.IO.Compression;
using System.Text;
using System.Text.RegularExpressions;
using DiskAtlas.Core.Search;
using DiskAtlas.Infra;
using Microsoft.Data.Sqlite;

namespace DiskAtlas.Core.Content;

public sealed partial class ContentIndexService
{
    private readonly record struct Row(int Id, char Vol, long Frn, string Ext, long Size, long Time, double Rank, long NameHash);
    private sealed record CachedPage(Row[] Rows, int Total)
    {
        internal bool Speculative;
        internal long Touched;
    }
    private long _pageClock;
    private readonly Dictionary<string, CachedPage> _pages = new(StringComparer.Ordinal);
    private long _revision;
    private SqliteConnection? _observer;
    private long _dataVersion;

    private void CloseCache()
    {
        lock (_pages)
        {
            _observer?.Dispose();
            _observer = null;
            _lastPreview = null;
            _pages.Clear();
        }
    }

    private void ObserveDatabase()
    {
        _observer ??= Open(reader: true);
        long value = Convert.ToInt64(Scalar(_observer, "PRAGMA data_version"));
        if (value == _dataVersion) return;
        _dataVersion = value;
        InvalidateQueries();
    }

    private void InvalidateQueries()
    {
        lock (_pages)
        {
            _pages.Clear();
            _revision++;
        }
    }

    public ContentResult Search(ContentQuery q, IndexEngine index, SearchEngine search, CancellationToken ct = default) =>
        Search(q, index, search, ct, firstPageReady: null);

    internal ContentResult Search(ContentQuery q, IndexEngine index, SearchEngine search, CancellationToken ct,
        Action<ContentResult>? firstPageReady)
    {
        using var work = ExitWork?.TryStart(WorkKind.Search, ct);
        if (ExitWork != null && work == null)
            return new ContentResult { Error = L10n.T("正在退出，未启动新的搜索。", "The app is exiting; no new search was started.") };
        var scope=CurrentTypePolicy;
        Action<ContentResult>? first=firstPageReady is null?null:r=>
        {
            if(ReferenceEquals(scope,CurrentTypePolicy))firstPageReady(r);
        };
        ContentResult result;
        RebuildFlow.QueryStarted();
        try{result=SearchCore(q,index,search,scope,work?.Token??ct,first);}
        finally{RebuildFlow.QueryFinished();}
        if(!ReferenceEquals(scope,CurrentTypePolicy))
            return new ContentResult { PartialIndex=true };
        if (result.Error.Length > 0 && DbExists() && (!string.IsNullOrWhiteSpace(q.Text) || q.Advanced != null) &&
            !result.Error.StartsWith(L10n.T("正则表达式无效：", "Invalid regular expression:"), StringComparison.Ordinal))
            work?.Fail(result.Error);
        return result;
    }

    private ContentResult SearchCore(ContentQuery q,IndexEngine index,SearchEngine search,TypePolicy scope,CancellationToken ct,
        Action<ContentResult>? firstPageReady)
    {
        var sw = Stopwatch.StartNew();
        var result = new ContentResult { PartialIndex=TypeScopePending };
        ct.ThrowIfCancellationRequested();
        if (!DbExists())
        {
            if (IsBusy || OcrBusy) { result.PartialIndex = true; return result; }
            result.Error = L10n.T("文字索引尚未建立", "Text index has not been built yet");
            return result;
        }
        try
        {
            EnsureSearchSchema();
            if(scope.Selectable.Length==0)return result;
            var filterExts=new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            if(q.Exts is { Count:>0 })
            {
                foreach(var e in q.Exts)
                {
                    string ext=e.Trim().TrimStart('.').ToLowerInvariant();
                    if(scope.Allows(ext))filterExts.Add(ext);
                }
                if(filterExts.Count==0)return result;
            }
            if (!string.IsNullOrWhiteSpace(q.TypeExpr))
            {
                var known=scope.Selectable.Select(e=>"."+e).ToArray();
                var matched = ResolveTypeExpr(q.TypeExpr!, known);
                if (filterExts.Count == 0) filterExts = new HashSet<string>(matched.Select(e => e.TrimStart('.')), StringComparer.OrdinalIgnoreCase);
                else filterExts.IntersectWith(matched.Select(e => e.TrimStart('.')));
                if (filterExts.Count == 0) return result;
            }
            if (string.IsNullOrWhiteSpace(q.Text) && q.Advanced is null)
            {
                result.Error = L10n.T("请输入搜索关键字", "Enter search keywords");
                return result;
            }
            var where=new List<string>();
            if(filterExts.Count==0)where.Add($"d.ext IN ({scope.SqlExtensions})");
            var args = new SqlArgs();
            if (filterExts.Count > 0)
            {
                var names = filterExts.Select(e => args.Add(e)).ToArray();
                where.Add($"d.ext IN ({string.Join(",", names)})");
            }
            if (q.Volume is char volLetter)
            {
                where.Add($"d.vol = {args.Add(volLetter.ToString())}");
            }
            if (PhysicalScopeVolumes(q.Folder, index) is { Length: > 0 } physicalVolumes)
                where.Add($"d.vol IN ({string.Join(",", physicalVolumes.Select(v => args.Add(v.ToString())))})");
            long? minSize = null, maxSize = null;
            if (!string.IsNullOrWhiteSpace(q.SizeExpr)) ParseSizeExpr(q.SizeExpr!, out minSize, out maxSize);
            if (minSize is long lo) { where.Add($"d.size >= {args.Add(lo)}"); }
            if (maxSize is long hi) { where.Add($"d.size <= {args.Add(hi)}"); }
            long? from = null, to = null;
            if (!string.IsNullOrWhiteSpace(q.MtimeExpr)) ParseDateExpr(q.MtimeExpr!, out from, out to);
            if (from is long f) { where.Add($"d.mtime >= {args.Add(f)}"); }
            if (to is long toFt) { where.Add($"d.mtime <= {args.Add(toFt)}"); }


            bool scan = !string.IsNullOrWhiteSpace(q.Folder) || !string.IsNullOrWhiteSpace(q.NameFilter)
                || !string.IsNullOrWhiteSpace(q.NameExpr) || !string.IsNullOrWhiteSpace(q.DirExpr)
                || q.Advanced is not null || q.CaseSensitive || q.Sort != 0 || q.Regex;
            int limit = Math.Clamp(q.PageSize, 1, 2000);
            long offset = (long)Math.Max(0, q.Page) * limit;
            var terms = new List<string>();
            Regex? regex = null;
            string fromSql = "FROM docs d";
            bool ranked = false;
            Postings.Recipe? postingRecipe = null;
            if (q.Regex)
            {
                try
                {
                    var options = RegexOptions.CultureInvariant | (q.CaseSensitive ? RegexOptions.None : RegexOptions.IgnoreCase);
                    try { regex = new Regex(q.Text, options | RegexOptions.NonBacktracking, TimeSpan.FromSeconds(2)); }
                    catch (NotSupportedException) { regex = new Regex(q.Text, options, TimeSpan.FromSeconds(2)); }
                }
                catch (ArgumentException ex)
                {
                    result.Error = L10n.T("正则表达式无效：", "Invalid regular expression: ") + ex.Message;
                    return result;
                }
            }
            else
            {
                string text = q.Text ?? string.Empty;
                var node = ContentText.ParseQuery(text);
                if (node is null && q.Advanced is null) return result;
                terms = ContentText.ExtractTerms(node);
                bool fuzzy = q.Advanced is null && q.Fuzzy;
                if (node is not null)
                {
                    postingRecipe = MakePostingRecipe(node, q, text, fuzzy, out ranked);
                    if (postingRecipe is null) return result;
                    // With the publication high-water mark, SQLite otherwise scans every document even for an empty hit set.
                    fromSql = "FROM posting_hits p CROSS JOIN docs d ON d.id=p.id";
                }
            }
            using var cn = Open(reader: true);
            if (postingRecipe is not null)
                Exec(cn, IndexedDocs < 50_000 || IndexMemoryPressure.Read().Free >= 1024L * 1024 * 1024 ? "PRAGMA temp_store=MEMORY" : "PRAGMA temp_store=FILE");
            using var registration = ct.Register(static obj =>
                SQLitePCL.raw.sqlite3_interrupt(((SqliteConnection)obj!).Handle), cn);
            using var tx = cn.BeginTransaction(deferred: true);
            var view=ReadLiveView(cn,tx);
            result.PartialIndex=TypeScopePending||!view.Ready||IsBusy||OcrBusy||(view.Ocr&&scope.Ocr);
            if(view.Json.Length!=0 || !view.Ready)
                where.Add($"d.id <= {view.High}");
            if(postingRecipe is null)where.Add("NOT EXISTS (SELECT 1 FROM posting_gone WHERE doc=d.id)");
            bool useBody = q.Regex || q.Advanced is not null || q.CaseSensitive;
            string whereSql = where.Count > 0 ? " WHERE " + string.Join(" AND ", where) : "";
            string metadataSql = fromSql + whereSql;
            if (useBody) fromSql += " LEFT JOIN doc_text t ON d.id=t.id";
            fromSql += whereSql;
            const string bm25 = "p.score";
            string rank = ranked && (q.Sort == 0 || postingRecipe is not null) ? bm25 : "0.0";
            string metaFields = $"SELECT d.id,d.vol,d.frn,d.ext,d.size,d.mtime,{rank} AS score,d.nkey";
            string fields = metaFields + (useBody ? ",t.zdata " : " ");
            long version = 0;
            string? key = null;
            if (!IsBusy && !OcrBusy && !TypeScopePending && q.Text is { Length: < 2000 } && args.Items.Count < 128 && limit <= 512)
            {
                key = MakePageKey(q, fromSql, args, index, offset, limit)+$"|{view.Folder}|{view.High}";
                if (q.MixedZh) key += "|mixed-zh";
                CachedPage? cached;
                lock (_pages)
                {
                    if (_lifetime.IsCancellationRequested) throw new ObjectDisposedException(nameof(ContentIndexService));
                    ObserveDatabase();
                    version = _revision;
                    if(_pages.TryGetValue(key,out cached)){
                        cached.Speculative=false;
                        cached.Touched=++_pageClock;
                    }
                }
                if (cached is not null)
                {
                    Materialize(cached, result, index, terms, ct);
                    return result;
                }
            }
            int staged=0;
            if (postingRecipe is not null && (staged=PopulatePostingHits(cn, tx, postingRecipe, view, ct,
                $"{q.MixedZh}|{q.Fuzzy && q.Advanced is null}|{q.Text}",q.Volume))==0){
                ct.ThrowIfCancellationRequested();
                StorePage(key,version,new CachedPage([],0));
                return result;
            }
            using var cmd = cn.CreateCommand();
            cmd.Transaction = tx;
            args.Bind(cmd);
            ct.ThrowIfCancellationRequested();
            int fetch = key is { Length: < 4096 } && limit <= 256 ? limit * 3 : limit;
            if (!scan)
            {
                Row[] pageRows;
                int total;
                if (postingRecipe is not null && staged >= 16384 && offset + fetch <= 4096)
                {
                    int need = (int)(offset + fetch);
                    int CompareRow(Row a, Row b)
                    {
                        int c = ranked ? a.Rank.CompareTo(b.Rank) : 0;
                        if (c == 0) c = b.Time.CompareTo(a.Time);
                        if (c == 0) c = a.Id.CompareTo(b.Id);
                        return q.Reverse ? -c : c;
                    }
                    var top = new PriorityQueue<Row, Row>(Math.Min(need, 256), Comparer<Row>.Create((a, b) => CompareRow(b, a)));
                    cmd.CommandText = fields + fromSql;
                    total = 0;
                    using (var rd = cmd.ExecuteReader())
                    {
                        while (rd.Read())
                        {
                            ct.ThrowIfCancellationRequested();
                            total++;
                            if (top.Count >= need)
                            {
                                var worst = top.Peek();
                                if (ranked)
                                {
                                    double s = rd.GetDouble(6);
                                    int sc = q.Reverse ? worst.Rank.CompareTo(s) : s.CompareTo(worst.Rank);
                                    if (sc > 0) continue;
                                    if (sc == 0)
                                    {
                                        long mt = rd.GetInt64(5);
                                        int mc = q.Reverse ? mt.CompareTo(worst.Time) : worst.Time.CompareTo(mt);
                                        if (mc > 0) continue;
                                        if (mc == 0)
                                        {
                                            int id = rd.GetInt32(0);
                                            int ic = q.Reverse ? worst.Id.CompareTo(id) : id.CompareTo(worst.Id);
                                            if (ic >= 0) continue;
                                        }
                                    }
                                }
                                else
                                {
                                    long mt = rd.GetInt64(5);
                                    int mc = q.Reverse ? mt.CompareTo(worst.Time) : worst.Time.CompareTo(mt);
                                    if (mc > 0) continue;
                                    if (mc == 0)
                                    {
                                        int id = rd.GetInt32(0);
                                        int ic = q.Reverse ? worst.Id.CompareTo(id) : id.CompareTo(worst.Id);
                                        if (ic >= 0) continue;
                                    }
                                }
                                var row = ReadRow(rd);
                                top.DequeueEnqueue(row, row);
                            }
                            else
                            {
                                var row = ReadRow(rd);
                                top.Enqueue(row, row);
                            }
                        }
                    }
                    int kept = (int)Math.Max(0, top.Count - offset);
                    pageRows = new Row[kept];
                    for (int i = kept - 1; i >= 0; --i) pageRows[i] = top.Dequeue();
                }
                else
                {
                    string asc = q.Reverse ? " DESC" : " ASC";
                    string desc = q.Reverse ? " ASC" : " DESC";
                    string sort = q.Sort switch
                    {
                        1 => "d.mtime" + desc,
                        2 => "d.mtime" + asc,
                        4 => "d.size" + desc,
                        5 => "d.size" + asc,
                        6 => "d.ext" + asc,
                        _ => (ranked ? "score" + asc + "," : "") + "d.mtime" + desc,
                    };
                    cmd.CommandText = $"{fields}{fromSql} ORDER BY {sort},d.id{asc} LIMIT {fetch + 1} OFFSET {offset}";
                    var rows = new List<Row>(fetch);
                    bool more = false;
                    using (var rd = cmd.ExecuteReader())
                    {
                        while (rd.Read())
                        {
                            ct.ThrowIfCancellationRequested();
                            if (rows.Count >= fetch) { more = true; break; }
                            rows.Add(ReadRow(rd));
                        }
                    }
                    if (more || (offset != 0 && rows.Count == 0))
                    {
                        cmd.CommandText = "SELECT COUNT(*) " + fromSql;
                        total = Convert.ToInt32(cmd.ExecuteScalar());
                    }
                    else total = checked((int)(offset + rows.Count));
                    pageRows = rows.ToArray();
                }
                var page = new CachedPage(pageRows, total);
                var visiblePage = SavePageGroup(key, offset, limit, version, page);
                Materialize(visiblePage, result, index, terms, ct);
            }
            else
            {
                if (firstPageReady is not null && useBody && regex is null && IndexedDocs >= 20_000 &&
                    q.Page == 0 && q.Sort == 0 && limit <= 512)
                {
                    // Rank only metadata; fetching bodies into the SQL sorter would read the entire index.
                    string order = q.Reverse ? "score DESC,d.mtime,d.id DESC" : "score,d.mtime DESC,d.id";
                    int probeSize = Math.Max(limit, Math.Min(1600, limit * 6));
                    cmd.CommandText = $"{metaFields} {metadataSql} ORDER BY {order} LIMIT {probeSize}";
                    using var body = cn.CreateCommand();
                    body.Transaction = tx;
                    body.CommandText = "SELECT zdata FROM doc_text WHERE id=@id";
                    var id = body.Parameters.AddWithValue("@id", 0);
                    using (var sorted = cmd.ExecuteReader())
                    {
                        var first = Scan(sorted, q, index, terms, regex, 0, limit, ct,
                            docId => { id.Value = docId; return Decompress(body.ExecuteScalar() as byte[]); });
                        if (first.Rows.Length == limit)
                        {
                            var provisional = new ContentResult { PartialIndex=result.PartialIndex, ElapsedMs = sw.Elapsed.TotalMilliseconds };
                            Materialize(first, provisional, index, terms, ct);
                            if (provisional.Hits.Count == limit) firstPageReady(provisional);
                        }
                    }
                }
                cmd.CommandText = fields + fromSql;
                CachedPage page;
                using (var reader = cmd.ExecuteReader())
                    page = Scan(reader, q, index, terms, regex, offset, fetch, ct,
                        parallelBody: useBody && IndexedDocs >= 40_000 && !IsBusy && !OcrBusy
                            ? Math.Clamp(Environment.ProcessorCount / 4, 1, 4) : 1);
                if (ranked && q.Sort != 0 && postingRecipe is null && page.Rows.Length > 0)
                {
                    // A different sort does not use relevance; only score the rows that will be returned.
                    string ids = string.Join(",", page.Rows.Select(r => r.Id));
                    cmd.CommandText = $"SELECT d.id,{bm25} {fromSql}{(where.Count == 0 ? " WHERE " : " AND ")}d.id IN ({ids})";
                    using var scored = cmd.ExecuteReader();
                    var ranks = new Dictionary<int, double>(page.Rows.Length);
                    while (scored.Read()) ranks.Add(scored.GetInt32(0), scored.GetDouble(1));
                    for (int i = 0; i < page.Rows.Length; ++i)
                    {
                        var row = page.Rows[i];
                        if (ranks.TryGetValue(row.Id, out double score)) page.Rows[i] = row with { Rank = score };
                    }
                }
                var visiblePage = SavePageGroup(key, offset, limit, version, page);
                Materialize(visiblePage, result, index, terms, ct);
            }
            if (postingRecipe is not null)
            {
                cmd.CommandText = staged>=2048?"DROP TABLE temp.posting_hits;":"DELETE FROM temp.posting_hits;";
                cmd.ExecuteNonQuery();
            }
            tx.Commit();
            return result;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            ct.ThrowIfCancellationRequested();
            result.Error = ex.Message;
            return result;
        }
        finally { result.ElapsedMs = sw.Elapsed.TotalMilliseconds; }
    }

    private string MakePageKey(ContentQuery q, string sql, SqlArgs args, IndexEngine index, long offset, int limit)
    {
        var key = new StringBuilder().Append(offset).Append('|').Append(limit).Append('|').Append(sql)
            .Append('|').Append(q.Mode).Append('|').Append(q.Sort).Append('|').Append(q.CaseSensitive).Append('|').Append(q.Reverse);
        void Add(string? value)
        {
            string text = value ?? "";
            key.Append('|').Append(text.Length).Append(':').Append(text);
        }
        Add(q.Text);
        Add(q.Folder);
        Add(q.NameFilter);
        Add(q.NameExpr);
        Add(q.DirExpr);
        if (q.Advanced is { } adv)
        {
            key.Append("|adv|").Append(adv.Exact).Append('|').Append(adv.SameParagraph).Append('|').Append(adv.MaxGap);
            foreach (var group in new[] { adv.IncludeAll, adv.IncludeAny, adv.Exclude })
            {
                key.Append('|').Append(group.Count);
                foreach (string term in group) Add(term);
            }
        }
        foreach (var (_, value) in args.Items) Add(value.ToString());
        foreach (char letter in index.Letters)
            if (index.GetVolume(letter) is { } volume)
                key.Append('|').Append(letter).Append(':').Append(volume.Generation).Append(':').Append(volume.Revision)
                    .Append(':').Append(volume.Serial).Append(':').Append(volume.Count).Append(':').Append(volume.NextUsn);
        return key.ToString();
    }

    private CachedPage SavePageGroup(string? key, long offset, int limit, long version, CachedPage page)
    {
        if (page.Rows.Length <= limit)
        {
            StorePage(key, version, page);
            return page;
        }
        var first = new CachedPage(page.Rows[..limit], page.Total);
        StorePage(key, version, first);
        if (key is null) return first;
        string keyTail = key[key.IndexOf('|')..];
        for (int i = limit; i < page.Rows.Length; i += limit)
            StorePage((offset + i).ToString(System.Globalization.CultureInfo.InvariantCulture) + keyTail, version,
                new CachedPage(page.Rows[i..Math.Min(i + limit, page.Rows.Length)], page.Total){Speculative=true});
        return first;
    }

    private void StorePage(string? key, long version, CachedPage page)
    {
        if (key is null || key.Length >= 4096) return;
        lock (_pages)
        {
            if (version != _revision || IsBusy || OcrBusy) return;
            if(_pages.TryGetValue(key,out var previous)){
                if(page.Speculative&&!previous.Speculative)return;
            }else if(_pages.Count>=24){
                // The foreground page has priority over any lookahead. Never evict a
                // displayed page just to prefetch another page that may not be opened.
                string? victim=null;
                CachedPage? oldest=null;
                foreach(var (candidate,value) in _pages){
                    if(oldest==null || (value.Speculative&&!oldest.Speculative) ||
                       (value.Speculative==oldest.Speculative&&value.Touched<oldest.Touched)){
                        victim=candidate;oldest=value;
                    }
                }
                if(page.Speculative&&!oldest!.Speculative)return;
                _pages.Remove(victim!);
            }
            page.Touched=++_pageClock;
            _pages[key] = page;
        }
    }

    private static char[]? PhysicalScopeVolumes(string? folder, IndexEngine index)
    {
        if (folder is not { Length: >= 3 } || !char.IsAsciiLetter(folder[0]) || folder[1] != ':' ||
            folder[2] is not ('\\' or '/')) return null;
        char drive = char.ToUpperInvariant(folder[0]);
        var letters = index.Letters;
        var possible = letters.Where(letter =>
        {
            if (char.ToUpperInvariant(letter) == drive || index.GetVolume(letter) is not { } volume) return true;
            string root = volume.Root;
            return volume.Serial == 0 || volume.FileSystem != "NTFS" || root.Length != 3 ||
                char.ToUpperInvariant(root[0]) != char.ToUpperInvariant(letter) || root[1] != ':' || root[2] != '\\';
        }).ToArray();
        return possible.Length < letters.Count ? possible : null;
    }

    private static Row ReadRow(SqliteDataReader rd) => new(rd.GetInt32(0), rd.GetString(1)[0], rd.GetInt64(2),
        rd.GetString(3), rd.GetInt64(4), rd.GetInt64(5), rd.GetDouble(6), rd.GetInt64(7));

    private static ContentHit? Resolve(in Row r, IndexEngine index)
    {
        var vol = index.GetVolume(r.Vol);
        if (vol is null) return null;
        lock (vol)
        {
            if (!vol.TryGetIndex(r.Frn, out int ni) || (uint)ni >= (uint)vol.Count) return null;
            var n = vol.Nodes[ni];
            if (n.Frn != r.Frn || n.IsDirectory || n.Size != r.Size || n.Modified != r.Time) return null;
            if (r.NameHash != 0 && NameKey(vol.GetName(ni), vol.Serial) != r.NameHash) return null;
            return new ContentHit
            {
                DocId = r.Id, Volume = r.Vol, Frn = r.Frn, NodeIndex = ni,
                Name = vol.GetName(ni), Dir = vol.GetDirectory(ni), Path = vol.GetPath(ni),
                Ext = r.Ext, Size = r.Size, ModifiedFileTime = r.Time, Rank = r.Rank
            };
        }
    }

    private void Materialize(CachedPage page, ContentResult result, IndexEngine index,
        List<string> terms, CancellationToken ct)
    {
        result.Total = page.Total;
        foreach (var row in page.Rows)
        {
            ct.ThrowIfCancellationRequested();
            var hit = Resolve(row, index);
            if (hit is null) { result.Total--; continue; }
            hit.Attach(this, terms);
            result.Hits.Add(hit);
        }
    }

    private readonly record struct RankedRow(Row Row, string Name, string Directory);

    private static CachedPage Scan(SqliteDataReader reader, ContentQuery q, IndexEngine index, List<string> terms,
        Regex? regex, long offset, int limit, CancellationToken ct, Func<int, string>? rankedBody = null,
        int parallelBody = 1)
    {
        int Compare(RankedRow a, RankedRow b)
        {
            int c = q.Sort switch
            {
                1 => b.Row.Time.CompareTo(a.Row.Time),
                2 => a.Row.Time.CompareTo(b.Row.Time),
                3 => string.Compare(a.Name, b.Name, StringComparison.OrdinalIgnoreCase),
                4 => b.Row.Size.CompareTo(a.Row.Size),
                5 => a.Row.Size.CompareTo(b.Row.Size),
                6 => string.Compare(a.Row.Ext, b.Row.Ext, StringComparison.OrdinalIgnoreCase),
                7 => string.Compare(a.Directory, b.Directory, StringComparison.OrdinalIgnoreCase),
                _ => a.Row.Rank.CompareTo(b.Row.Rank)
            };
            if (c == 0 && q.Sort == 0) c = b.Row.Time.CompareTo(a.Row.Time);
            if (c == 0 && q.Sort != 0) c = string.Compare(a.Name, b.Name, StringComparison.OrdinalIgnoreCase);
            if (c == 0) c = a.Row.Id.CompareTo(b.Row.Id);
            return q.Reverse ? -c : c;
        }

        var top = new PriorityQueue<RankedRow, RankedRow>(Comparer<RankedRow>.Create((a, b) => Compare(b, a)));
        string? folder = string.IsNullOrWhiteSpace(q.Folder) ? null :
            q.Folder.TrimEnd('\\','/');
        string? prefix = folder + "\\";
        var nameDirFilter = ContentText.PrepareTextFilter(q.NameFilter);
        var nameFilter = ContentText.PrepareTextFilter(q.NameExpr);
        var dirFilter = ContentText.PrepareTextFilter(q.DirExpr);
        var advanced = q.Advanced is null ? null : ContentText.PrepareAdvanced(q.Advanced);
        bool needDir = folder is not null || q.Sort == 7 || dirFilter is not null || nameDirFilter is not null;
        bool caseCheck = q.CaseSensitive && regex is null;
        int total = 0;
        using var bodies = new SearchBodyBuffer();
        Row[]? visible = rankedBody is null ? null : new Row[limit];
        using var batch = parallelBody <= 1 ? null : new BodyBatch(parallelBody, ct);

        bool BodyMatches(RankedRow row, string content, bool regexNeedsBody, bool caseNeedsBody)
        {
            if (regexNeedsBody && !regex!.IsMatch(content)) return false;
            if (caseNeedsBody)
                foreach (string term in terms)
                    if (!content.Contains(term, StringComparison.Ordinal) &&
                        !row.Name.Contains(term, StringComparison.Ordinal)) return false;
            return advanced is null || advanced(content);
        }

        void Keep(RankedRow candidate)
        {
            total++;
            if (top.Count < offset + limit) top.Enqueue(candidate, candidate);
            else if (Compare(candidate, top.Peek()) < 0) top.DequeueEnqueue(candidate, candidate);
        }

        while (reader.Read())
        {
            ct.ThrowIfCancellationRequested();
            var row = ReadRow(reader);
            if (index.GetVolume(row.Vol) is not { } volume) continue;
            string name, dir;
            lock (volume)
            {
                if (!volume.TryGetIndex(row.Frn, out int ni) || (uint)ni >= (uint)volume.Count) continue;
                var node = volume.Nodes[ni];
                if (node.Frn != row.Frn || node.IsDirectory || node.Size != row.Size || node.Modified != row.Time) continue;
                name = volume.GetName(ni);
                if (row.NameHash != 0 && NameKey(name, volume.Serial) != row.NameHash) continue;
                dir = needDir ? volume.GetDirectory(ni) : "";
                if (folder is not null)
                {
                    bool normal = (uint)node.DirId < (uint)volume.Directories.Count && name.AsSpan().IndexOfAny('\\','/') < 0;
                    bool within = normal
                        ? dir.TrimEnd('\\').Equals(folder, StringComparison.OrdinalIgnoreCase) || dir.StartsWith(prefix!, StringComparison.OrdinalIgnoreCase)
                        : volume.GetPath(ni).StartsWith(prefix!, StringComparison.OrdinalIgnoreCase);
                    if (!within) continue;
                }
            }
            if (nameDirFilter is not null && !nameDirFilter(name + " " + dir)) continue;
            if (nameFilter is not null && !nameFilter(name)) continue;
            if (dirFilter is not null && !dirFilter(dir)) continue;
            bool regexNeedsBody = regex is not null && !regex.IsMatch(name);
            bool caseNeedsBody = false;
            if (caseCheck)
                foreach (string term in terms)
                    if (!name.Contains(term, StringComparison.Ordinal)) { caseNeedsBody = true; break; }
            var candidate = new RankedRow(row, name, dir);
            if ((reader.FieldCount > 8 || rankedBody is not null) &&
                (regexNeedsBody || caseNeedsBody || advanced is not null))
            {
                if (batch is not null && batch.TryAdd(reader, candidate, regexNeedsBody, caseNeedsBody))
                {
                    if (batch.IsFull) batch.Run(BodyMatches, Keep);
                    continue;
                }
                string content = rankedBody is null ? bodies.Decode(reader) : rankedBody(row.Id);
                if (!BodyMatches(candidate, content, regexNeedsBody, caseNeedsBody)) continue;
            }
            if (visible is not null)
            {
                visible[total++] = row;
                if (total == limit) return new CachedPage(visible, total);
                continue;
            }
            Keep(candidate);
        }
        batch?.Run(BodyMatches, Keep);
        int kept = (int)Math.Max(0, top.Count - offset);
        var rows = new Row[kept];
        for (int i = kept - 1; i >= 0; --i) rows[i] = top.Dequeue().Row;
        return new CachedPage(rows, total);
    }

    private sealed class BodyBatch : IDisposable
    {
        private struct Entry(RankedRow row, byte[] bytes, int length, bool regex, bool caseCheck)
        {
            internal RankedRow Row = row;
            internal byte[] Bytes = bytes;
            internal int Length = length;
            internal bool Regex = regex, Case = caseCheck, Pass;
        }

        private const int MaxBatchBytes = 4 * 1024 * 1024;
        private readonly Entry[] _entries = new Entry[256];
        private readonly SearchBodyBuffer[] _buffers;
        private readonly ParallelOptions _options;
        private int _count, _bytes;
        internal bool IsFull => _count == _entries.Length || _bytes >= MaxBatchBytes;

        internal BodyBatch(int workers, CancellationToken token)
        {
            _buffers = Enumerable.Range(0, workers).Select(_ => new SearchBodyBuffer()).ToArray();
            _options = new ParallelOptions { MaxDegreeOfParallelism = workers, CancellationToken = token };
        }

        internal bool TryAdd(SqliteDataReader reader, RankedRow row, bool regex, bool caseCheck)
        {
            if (reader.IsDBNull(8)) return false;
            var source=SQLitePCL.raw.sqlite3_column_blob(reader.Handle,8);
            int size=source.Length;
            if (size <= 0 || size > 512 * 1024) return false;
            var bytes = ArrayPool<byte>.Shared.Rent(size);
            try
            {
                source.CopyTo(bytes);int read=size;
                _entries[_count++] = new Entry(row, bytes, read, regex, caseCheck);
                _bytes += bytes.Length;
                return true;
            }
            catch
            {
                ArrayPool<byte>.Shared.Return(bytes, clearArray: true);
                throw;
            }
        }

        internal void Run(Func<RankedRow, string, bool, bool, bool> matches, Action<RankedRow> keep)
        {
            if (_count == 0) return;
            try
            {
                int lanes = Math.Min(_count, _buffers.Length);
                Parallel.For(0, lanes, _options, lane =>
                {
                    for (int i = lane; i < _count; i += lanes)
                    {
                        _options.CancellationToken.ThrowIfCancellationRequested();
                        ref var entry = ref _entries[i];
                        string content = _buffers[lane].DecodeBytes(entry.Bytes.AsSpan(0, entry.Length))
                            ?? Decompress(entry.Bytes.AsSpan(0, entry.Length).ToArray());
                        entry.Pass = matches(entry.Row, content, entry.Regex, entry.Case);
                    }
                });
                for (int i = 0; i < _count; ++i)
                    if (_entries[i].Pass) keep(_entries[i].Row);
            }
            catch (AggregateException ex) when (ex.InnerException is RegexMatchTimeoutException timeout)
            {
                throw timeout;
            }
            finally { ReleaseEntries(); }
        }

        private void ReleaseEntries()
        {
            for (int i = 0; i < _count; ++i)
            {
                ArrayPool<byte>.Shared.Return(_entries[i].Bytes, clearArray: true);
                _entries[i] = default;
            }
            _count = _bytes = 0;
        }

        public void Dispose()
        {
            ReleaseEntries();
            foreach (var buffer in _buffers) buffer.Dispose();
        }
    }

    private sealed class SearchBodyBuffer : IDisposable
    {
        private const int NormalLimit = 4 * 1024 * 1024;
        private byte[]? _expanded;

        private static void EnsureSize(ref byte[]? buffer, int size)
        {
            if (buffer is { Length: var available } && available >= size) return;
            if (buffer is not null) ArrayPool<byte>.Shared.Return(buffer, clearArray: true);
            buffer = ArrayPool<byte>.Shared.Rent(size);
        }

        internal string Decode(SqliteDataReader reader) => ReadUtf8(reader,8) is { } bytes
            ? Encoding.UTF8.GetString(bytes.Span) : Decompress((byte[])reader.GetValue(8));

        internal ReadOnlyMemory<byte>? ReadUtf8(SqliteDataReader reader,int column)
        {
            if (reader.IsDBNull(column)) return ReadOnlyMemory<byte>.Empty;
            var source=SQLitePCL.raw.sqlite3_column_blob(reader.Handle,column);
            if(source.IsEmpty)return ReadOnlyMemory<byte>.Empty;
            if(source.Length>NormalLimit)return null;
            return Expand(source);
        }

        internal string? DecodeBytes(ReadOnlySpan<byte> input) => Expand(input) is { } bytes
            ? Encoding.UTF8.GetString(bytes.Span) : null;

        private ReadOnlyMemory<byte>? Expand(ReadOnlySpan<byte> input)
        {
            EnsureSize(ref _expanded, Math.Max(4096, Math.Min(NormalLimit, input.Length * 4)));
            while (true)
            {
                using var decoder = new BrotliDecoder();
                var status = decoder.Decompress(input, _expanded, out _, out int bytes);
                if (status == OperationStatus.Done)
                {
                    ReadOnlyMemory<byte> expanded = _expanded.AsMemory(0, bytes);
                    return expanded.Span.StartsWith(Encoding.UTF8.Preamble) ? expanded[Encoding.UTF8.Preamble.Length..] : expanded;
                }
                if (status != OperationStatus.DestinationTooSmall) return ReadOnlyMemory<byte>.Empty;
                if (_expanded!.Length >= NormalLimit) return null;
                EnsureSize(ref _expanded, Math.Min(NormalLimit, _expanded.Length * 2));
            }
        }

        public void Dispose()
        {

            if (_expanded is not null) ArrayPool<byte>.Shared.Return(_expanded, clearArray: true);
        }
    }
}
