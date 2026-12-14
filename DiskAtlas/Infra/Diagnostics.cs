using System.Diagnostics;
using DiskAtlas.Core;
using DiskAtlas.Core.Ntfs;
using DiskAtlas.Core.Rules;
using DiskAtlas.Core.Search;
using DiskAtlas.Core.Volume;
using DiskAtlas.Native;
using DiskAtlas.UI;

namespace DiskAtlas.Infra;

/// <summary>Headless modes: --diagnose, --search, --orphans, --selftest; output also goes to a .txt in the data directory.</summary>
public static class Diagnostics
{
    public static int Run(string[] args)
    {
        if (args.Any(a => a.Equals("--search", StringComparison.OrdinalIgnoreCase)))
        {
            return RunSearch(args);
        }

        if (args.Any(a => a.Equals("--orphans", StringComparison.OrdinalIgnoreCase)))
        {
            return RunOrphans(args);
        }

        if (args.Any(a => a.Equals("--selftest", StringComparison.OrdinalIgnoreCase)))
        {
            return RunSelfTest();
        }

        return RunVolumeDiagnose(args);
    }

    /// <summary>Runs a query against the saved index; needs no admin rights.</summary>
    private static int RunSearch(string[] args)
    {
        int searchIndex = Array.FindIndex(args, a => a.Equals("--search", StringComparison.OrdinalIgnoreCase));
        string queryText = searchIndex >= 0 && searchIndex + 1 < args.Length ? args[searchIndex + 1] : string.Empty;

        int count = 20;
        int nIndex = Array.FindIndex(args, a => a == "-n");
        if (nIndex >= 0 && nIndex + 1 < args.Length && int.TryParse(args[nIndex + 1], out var parsedN))
        {
            count = Math.Clamp(parsedN, 1, 500);
        }

        var output = new List<string>
        {
            L10n.T("DiskAtlas 离线检索", "DiskAtlas offline search"),
            L10n.T("时间：", "Time: ") + DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss"),
            L10n.T("索引文件：", "Index file: ") + Paths.IndexFile,
            string.Empty,
        };

        var engine = new IndexEngine { Probe = new WinFileProbe() };
        var loaded = IndexStore.Load(engine, Paths.IndexFile);
        if (!loaded.Success)
        {
            output.Add(L10n.IsEnglish
                ? $"Could not load the index: {loaded.Error}"
                : $"索引加载失败：{loaded.Error}");
            WriteAndPrint(output, "search");
            return 2;
        }

        output.Add(L10n.IsEnglish
            ? $"Index loaded: {loaded.NodeCount:N0} nodes on volumes {string.Join(", ", loaded.Volumes)}"
            : $"已加载索引：{loaded.NodeCount:N0} 个节点，卷 {string.Join(", ", loaded.Volumes)}");
        output.Add(string.Empty);

        var search = new SearchEngine(engine);
        var query = QueryParser.Parse(queryText);
        if (query.Errors.Count > 0)
        {
            output.Add(L10n.T("查询语法警告：", "Query syntax warning: ") + string.Join(L10n.T("；", "; "), query.Errors));
        }

        var result = search.Run(query, Math.Max(count, 1), CancellationToken.None);
        output.Add(L10n.IsEnglish
            ? $"Query “{queryText}”: {result.Hits.Count:N0} matches in {result.ElapsedMs} ms ({result.Scanned:N0} records scanned)"
            : $"查询 “{queryText}” 命中 {result.Hits.Count:N0} 项（耗时 {result.ElapsedMs} ms，扫描 {result.Scanned:N0} 条记录）");
        output.Add(string.Empty);

        foreach (var hit in result.Hits.Take(count))
        {
            string size = hit.Node.IsDirectory ? L10n.T("<目录>", "<directory>") : (hit.Node.Size >= 0 ? hit.Node.Size.ToString("N0") + " B" : L10n.T("大小未知", "Size unknown"));
            output.Add(L10n.IsEnglish
                ? $"  [{hit.Letter}:] {hit.Path}   {size}   Modified {hit.Node.ModifiedUtc.ToLocalTime():yyyy-MM-dd HH:mm}"
                : $"  [{hit.Letter}:] {hit.Path}   {size}   修改于 {hit.Node.ModifiedUtc.ToLocalTime():yyyy-MM-dd HH:mm}");
        }

        WriteAndPrint(output, "search");
        return 0;
    }

    /// <summary>Counts nodes whose path is not rooted (broken parent chain) and samples them.</summary>
    private static int RunOrphans(string[] args)
    {
        int samples = 20;
        int nIndex = Array.FindIndex(args, a => a == "-n");
        if (nIndex >= 0 && nIndex + 1 < args.Length && int.TryParse(args[nIndex + 1], out var parsedN))
        {
            samples = Math.Clamp(parsedN, 1, 200);
        }

        var output = new List<string>
        {
            L10n.T("DiskAtlas 孤儿节点分析", "DiskAtlas orphaned node analysis"),
            L10n.T("时间：", "Time: ") + DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss"),
            string.Empty,
        };

        var engine = new IndexEngine();
        var loaded = IndexStore.Load(engine, Paths.IndexFile);
        if (!loaded.Success)
        {
            output.Add(L10n.IsEnglish
                ? $"Could not load the index: {loaded.Error}"
                : $"索引加载失败：{loaded.Error}");
            WriteAndPrint(output, "orphans");
            return 2;
        }

        long total = 0;
        long orphaned = 0;
        long parentMissing = 0;
        long parentIsRoot = 0;
        long parentSeqMismatch = 0;
        var sampleLines = new List<string>();

        const long FrnMask = 0x0000FFFFFFFFFFFFL;

        foreach (var letter in engine.Letters)
        {
            var vol = engine.GetVolume(letter);
            if (vol is null)
            {
                continue;
            }

            // Record numbers without sequence numbers, to tell a sequence mismatch from a missing record.
            var recordNumbers = new HashSet<long>(vol.FrnToIndex.Keys.Select(k => k & FrnMask));
            long minRec = long.MaxValue;
            long maxRec = 0;
            foreach (var key in vol.FrnToIndex.Keys)
            {
                long rec = key & FrnMask;
                if (rec < minRec) minRec = rec;
                if (rec > maxRec) maxRec = rec;
            }

            output.Add(L10n.IsEnglish
                ? $"Volume [{letter}]: {vol.Nodes.Count:N0} nodes, {vol.FrnToIndex.Count:N0} FRN entries, record range {minRec}..{maxRec}"
                : $"卷 [{letter}]：节点 {vol.Nodes.Count:N0}，FRN 索引项 {vol.FrnToIndex.Count:N0}，记录号范围 {minRec}..{maxRec}");

            for (int i = 0; i < vol.Nodes.Count && i < vol.Paths.Count; i++)
            {
                total++;
                string path = vol.Paths[i];
                bool rooted = path.Length >= 3 && char.IsLetter(path[0]) && path[1] == ':' && path[2] == '\\';
                bool unc = path.StartsWith("\\\\", StringComparison.Ordinal);
                if (rooted || unc)
                {
                    continue;
                }

                orphaned++;
                var node = vol.Nodes[i];
                bool parentKnown = IndexEngine.IsRootFrn(node.ParentFrn) || vol.FrnToIndex.ContainsKey(node.ParentFrn);
                if (parentKnown)
                {
                    parentIsRoot++;
                }
                else if (recordNumbers.Contains(node.ParentFrn & FrnMask))
                {
                    // Parent record is present but its sequence number differs.
                    parentSeqMismatch++;
                }
                else
                {
                    parentMissing++;
                }

                if (sampleLines.Count < samples)
                {
                    sampleLines.Add(L10n.IsEnglish
                        ? $"  [{letter}] “{path}”  FRN=0x{node.Frn:X}  parent FRN=0x{node.ParentFrn:X} parent indexed={(parentKnown ? "yes" : "no")} directory={node.IsDirectory}"
                        : $"  [{letter}] “{path}”  FRN=0x{node.Frn:X}  父FRN=0x{node.ParentFrn:X} 父在索引={(parentKnown ? "是" : "否")} 目录={node.IsDirectory}");
                }
            }
        }

        double percent = total == 0 ? 0 : orphaned * 100.0 / total;
        output.Add(L10n.IsEnglish
            ? $"Total nodes: {total:N0}. Incomplete paths: {orphaned:N0} ({percent:F3}%)"
            : $"总节点 {total:N0}，路径不完整 {orphaned:N0}（{percent:F3}%）");
        output.Add(L10n.IsEnglish
            ? $"Missing parent record: {parentMissing:N0}, parent sequence mismatch: {parentSeqMismatch:N0}, volume root as parent: {parentIsRoot:N0}"
            : $"其中：父节点缺失（记录号不在索引中）{parentMissing:N0}，父记录存在但序列号不一致 {parentSeqMismatch:N0}，父为卷根 {parentIsRoot:N0}");
        output.Add(string.Empty);
        output.Add(L10n.T("样本：", "Samples: "));
        output.AddRange(sampleLines);

        WriteAndPrint(output, "orphans");
        return 0;
    }

    private static int RunSelfTest()
    {
        var output = new List<string> { L10n.T("DiskAtlas 自检断言", "DiskAtlas self-test"), string.Empty };
        int passed = 0;
        int failed = 0;

        void Check(string name, bool ok)
        {
            if (ok)
            {
                passed++;
                output.Add($"  [PASS] {name}");
            }
            else
            {
                failed++;
                output.Add($"  [FAIL] {name}");
            }
        }

        void CheckContains(string name, string? actual, string expected)
        {
            Check(L10n.IsEnglish ? $"{name} (expected {expected})" : $"{name}（期望 {expected}）", string.Equals(actual, expected, StringComparison.Ordinal));
        }

        try
        {
            var q1 = QueryParser.Parse("readme");
            Check(L10n.T("普通词解析", "Parse a plain search term"), q1.HasTerms && q1.OrGroups.Count == 1);

            var q2 = QueryParser.Parse("*.log");
            Check(L10n.T("通配符解析", "Parse a wildcard"), q2.HasTerms && q2.OrGroups[0][0].Mode == MatchMode.Wildcard);

            var q3 = QueryParser.Parse("~instal");
            Check(L10n.T("模糊匹配解析", "Parse a fuzzy query"), q3.HasTerms && q3.OrGroups[0][0].Mode == MatchMode.Fuzzy);

            var q4 = QueryParser.Parse("regex:^Quick.*$");
            Check(L10n.T("正则解析", "Parse a regular expression"), q4.HasTerms && q4.OrGroups[0][0].Mode == MatchMode.Regex && q4.OrGroups[0][0].Expression is not null);

            var q5 = QueryParser.Parse("ext:log,tmp");
            Check(L10n.T("扩展名解析", "Parse file extensions"), q5.Extensions.Count == 2 && q5.Extensions.Contains("log"));

            var q6 = QueryParser.Parse("ext:!log");
            Check(L10n.T("排除扩展名解析", "Parse excluded extensions"), q6.ExcludedExtensions.Contains("log"));

            var q7 = QueryParser.Parse("size:>10MB");
            Check(L10n.T("大小下限解析", "Parse a minimum size"), q7.MinSize == 10L * 1024 * 1024);

            var q8 = QueryParser.Parse("size:1MB..100MB");
            Check(L10n.T("大小区间解析", "Parse a size range"), q8.MinSize == 1024 * 1024 && q8.MaxSize == 100L * 1024 * 1024);

            var q9 = QueryParser.Parse("date:today");
            Check(L10n.T("今天时间解析", "Parse today's date filter"), q9.MinModified.HasValue);

            var q10 = QueryParser.Parse("type:folder");
            Check(L10n.T("类型解析", "Parse a file type"), q10.WantsFile == false);

            var q11 = QueryParser.Parse("readme !draft");
            Check(L10n.T("排除词解析", "Parse excluded terms"), q11.OrGroups.Count >= 1 && q11.OrGroups.Any(g => g.Any(t => t.Negate)));

            var q12 = QueryParser.Parse("alpha | beta");
            Check(L10n.T("OR 分组解析", "Parse OR groups"), q12.OrGroups.Count == 2);

            var q13 = QueryParser.Parse("path:C:\\Users");
            CheckContains(L10n.T("路径过滤解析", "Parse a path filter"), q13.PathContains, "C:\\Users");

            var q14 = QueryParser.Parse("size:1QB");
            Check(L10n.T("非法大小给出错误提示", "Reject an invalid size"), q14.Errors.Count > 0);

            var q15 = QueryParser.Parse("\"my documents\"");
            Check(L10n.T("引号短语解析", "Parse a quoted phrase"), q15.HasTerms && q15.OrGroups[0][0].Text == "my documents");

            var q16 = QueryParser.Parse("readme case:on");
            Check(L10n.T("区分大小写解析", "Parse case-sensitive terms"), q16.OrGroups.Any(g => g.All(t => t.CaseSensitive)));

            var q17 = QueryParser.Parse("attr:cloud attr:加密 attr:稀疏");
            Check(L10n.T("attr: 扩展属性解析", "Parse extended attributes with attr:"), q17.Errors.Count == 0 &&
                  q17.Attributes.Contains("cloud") && q17.Attributes.Contains("encrypted") &&
                  q17.Attributes.Contains("sparse"));
            Check(L10n.T("attr: 未知属性仍拒绝", "Reject an unknown attr: value"), QueryParser.Parse("attr:notarealattr").Errors.Count > 0);

            var term = new QueryTerm { Text = "abc", Mode = MatchMode.Substring };
            Check(L10n.T("子串匹配", "Match a substring"), SearchEngine.MatchesTerm(term, "xxabcxx".AsSpan()));
            Check(L10n.T("子串不匹配", "Reject a substring mismatch"), !SearchEngine.MatchesTerm(term, "xyz".AsSpan()));

            var wild = new QueryTerm { Text = "*.log", Mode = MatchMode.Wildcard };
            Check(L10n.T("通配符匹配", "Match a wildcard"), SearchEngine.MatchesTerm(wild, "a.log".AsSpan()));
            Check(L10n.T("通配符不匹配", "Reject a wildcard mismatch"), !SearchEngine.MatchesTerm(wild, "a.txt".AsSpan()));

            var fuzzy = new QueryTerm { Text = "instal", Mode = MatchMode.Fuzzy };
            Check(L10n.T("模糊匹配", "Match a fuzzy term"), SearchEngine.MatchesTerm(fuzzy, "installer".AsSpan()));

            var rules = new RuleEngine(RuleEngine.Default());
            Check(L10n.T("规则引擎默认规则非空", "Load default rules"), rules.Rules.Rules.Count > 0);
            Check(L10n.T("Windows 目录受保护", "Protect the Windows directory"), rules.IsProtected("C:\\Windows\\System32\\cmd.exe"));
            Check(L10n.T("Program Files 受保护", "Protect Program Files"), rules.IsProtected("C:\\Program Files\\Test\\app.exe"));

            var nowUtc = DateTime.UtcNow;
            // The temp-file rule has olderThanDays=1, so the fixture must be old to match.
            var tmpNode = new FileNode { Modified = nowUtc.AddDays(-7).ToFileTime() };
            var tmpSug = rules.Evaluate(tmpNode, "C:\\Users\\me\\AppData\\Local\\Temp\\x.tmp", nowUtc);
            Check(L10n.T("tmp 识别为低风险", "Classify tmp as low risk"), tmpSug is not null && tmpSug.Risk <= RiskLevel.Low);

            // The dependency rule matches the directory itself by name.
            var nmNode = new FileNode { Flags = NodeFlags.IsDirectory, Modified = nowUtc.ToFileTime() };
            var nmSug = rules.Evaluate(nmNode, "C:\\proj\\node_modules", nowUtc);
            Check(L10n.T("node_modules 中风险", "Classify node_modules as medium risk or higher"), nmSug is not null && nmSug.Risk >= RiskLevel.Medium);

            Check(L10n.T("自然序 file2 < file10", "Sort file2 before file10"), NaturalComparer.Instance.Compare("file2", "file10") < 0);

            CheckContains(L10n.T("大小格式化", "Format a file size"), Ui.FormatSize(1536), "1.50 KB");
            CheckContains(L10n.T("空大小格式化", "Format an unknown size"), Ui.FormatSize(-1), "—");

            string tempDir = Path.Combine(Path.GetTempPath(), "qf-selftest-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(tempDir);
            try
            {
                var engine = new IndexEngine();
                var vol = new VolumeIndex { Letter = 'T', Root = tempDir + "\\" };
                // ValidatePaths (load time) requires a non-empty directory table or the whole volume is
                // treated as bad; DirId=-1 makes GetPath return the bare file name.
                vol.Directories.Add(vol.Root);
                vol.AttributeSchema = 5;
                vol.Nodes.Add(new FileNode
                {
                    Frn = 1,
                    ParentFrn = 5,
                    Size = 10,
                    DirId = -1,
                    Flags = NodeFlags.SizeKnown,
                    Flags2 = NodeFlags2.Encrypted | NodeFlags2.CloudPlaceholder,
                });
                vol.Names.Add("a.txt");
                vol.FrnToIndex[1] = 0;
                engine.ReplaceVolume('T', vol);

                string file = Path.Combine(tempDir, "roundtrip.daidx");
                IndexStore.Save(engine, file, CancellationToken.None);

                var engine2 = new IndexEngine();
                var outcome = IndexStore.Load(engine2, file);
                Check(L10n.T("索引保存/加载往返", "Save and reload an index"), outcome.Success && outcome.NodeCount == 1);
                var loaded = engine2.GetVolume('T');
                Check(L10n.T("往返后路径保持", "Preserve paths after reloading"), loaded is not null && loaded.Paths.Count == 1 && loaded.Paths[0] == "a.txt");
                Check(L10n.T("v5 扩展属性字节往返", "Preserve v5 extended attribute bytes"), loaded is not null &&
                      loaded.Nodes[0].Flags2 == (NodeFlags2.Encrypted | NodeFlags2.CloudPlaceholder));
                Check(L10n.T("v5 属性采集代次往返", "Preserve the v5 attribute schema version"), loaded is not null && loaded.AttributeSchema == 5 &&
                      engine2.ExtendedAttributesCollected);

                byte[] bytes = File.ReadAllBytes(file);
                bytes[bytes.Length / 2] ^= 0xFF;
                File.WriteAllBytes(file, bytes);
                var engine3 = new IndexEngine();
                var bad = IndexStore.Load(engine3, file);
                Check(L10n.T("索引损坏被检测（CRC）", "Detect a corrupted index (CRC)"), bad.Corrupted);
            }
            finally
            {
                try { Directory.Delete(tempDir, true); } catch { }
            }
        }
        catch (Exception ex)
        {
            failed++;
            output.Add(L10n.IsEnglish
                ? $"  [FAIL] Error running self-test: {ex}"
                : $"  [FAIL] 断言执行异常：{ex}");
        }

        output.Add(string.Empty);
        output.Add(L10n.IsEnglish
            ? $"Result: {passed} passed, {failed} failed"
            : $"结果：{passed} 通过，{failed} 失败");
        WriteAndPrint(output, "selftest");
        return failed == 0 ? 0 : 1;
    }

    /// <summary>Diagnoses volume discovery, USN journal state and $MFT enumeration.</summary>
    private static int RunVolumeDiagnose(string[] args)
    {
        var letters = args
            .Where(a => a.Length == 1 && char.IsLetter(a[0]))
            .Select(a => char.ToUpperInvariant(a[0]))
            .Distinct()
            .ToList();

        int samples = 10;
        int sampleIndex = Array.FindIndex(args, a => a == "-n");
        if (sampleIndex >= 0 && sampleIndex + 1 < args.Length && int.TryParse(args[sampleIndex + 1], out var parsed))
        {
            samples = parsed;
        }

        var output = new List<string>
        {
            L10n.T("DiskAtlas 自检", "DiskAtlas volume diagnostics"),
            L10n.T("时间：", "Time: ") + DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss"),
            L10n.T("管理员：", "Administrator: ") + CrashHandler.IsAdministrator(),
            L10n.T("进程：", "Process ID: ") + Environment.ProcessId,
            string.Empty,
        };

        var manager = new VolumeManager(new IndexEngine(), new WinFileProbe(), 4_000_000);
        manager.Discover(letters.Count > 0 ? letters : null);

        foreach (var vol in manager.Volumes)
        {
            output.Add(L10n.IsEnglish
                ? $"[{vol.Letter}:] {vol.FileSystem} fixed={vol.IsFixed} NTFS={vol.IsNtfs} access={vol.Access} {vol.AccessReason}"
                : $"[{vol.Letter}:] {vol.FileSystem} 固定盘={vol.IsFixed} NTFS={vol.IsNtfs} 访问={vol.Access} {vol.AccessReason}");
        }

        output.Add(string.Empty);

        foreach (var vol in manager.Volumes.Where(v => v.IsNtfs))
        {
            output.Add($"=== {vol.Root} ===");
            var sw = Stopwatch.StartNew();

            using var journal = UsnJournal.TryOpen(vol.Root, writeAccess: false);
            if (!journal.IsOpen)
            {
                output.Add(L10n.IsEnglish
                    ? $"  Could not open volume: {journal.LastErrorMessage} (0x{journal.LastError:X8})"
                    : $"  打开卷失败：{journal.LastErrorMessage} (0x{journal.LastError:X8})");
                continue;
            }

            output.Add(L10n.T("  打开卷句柄：成功", "  Volume handle opened"));
            if (journal.Query(out var data, out var qErr))
            {
                output.Add(L10n.T("  USN Journal：", "  USN Journal: ") +
                           $"ID={data.UsnJournalId:X16} Next={data.NextUsn:N0} Lowest={data.LowestValidUsn:N0} MaxUsn={data.MaxUsn:N0} " +
                           L10n.T("日志上限=", "limit=") + $"{data.MaximumByteCount:N0} B " +
                           L10n.T("状态标志=", "flags=") + $"0x{data.JournalState:X8}");
            }
            else
            {
                output.Add(L10n.IsEnglish
                    ? $"  USN Journal query failed: {Win32.Message(qErr)} (0x{qErr:X8})"
                    : $"  USN Journal 查询失败：{Win32.Message(qErr)} (0x{qErr:X8})");
            }

            var handle = journal.Handle;
            if (handle is null || handle.IsInvalid)
            {
                output.Add(L10n.T("  无卷句柄，跳过 MFT 读取", "  Skipping MFT read: no volume handle"));
                continue;
            }

            var geo = NtfsReader.ReadGeometry(handle);
            if (geo is null)
            {
                output.Add(L10n.T("  读取引导扇区/几何信息失败（非管理员时属预期：无法读取原始扇区）", "  Could not read the boot sector or disk geometry. Raw sector access normally requires administrator privileges."));
                continue;
            }

            output.Add(L10n.IsEnglish
                ? $"  Geometry: bytes per sector={geo.BytesPerSector} cluster size={geo.ClusterSize} MFT record size={geo.MftRecordSize} MFT offset={geo.MftStartByte}"
                : $"  几何：扇区={geo.BytesPerSector} 簇={geo.ClusterSize} 记录={geo.MftRecordSize} 起始字节={geo.MftStartByte}");

            var reader = NtfsReader.TryCreate(handle);
            if (reader is null)
            {
                output.Add(L10n.T("  解析 $MFT mapping pairs 失败", "  Could not parse $MFT mapping pairs"));
                continue;
            }

            output.Add(L10n.IsEnglish
                ? $"  $MFT: records={reader.RecordCount:N0} runs={reader.RunCount}"
                : $"  $MFT：记录数={reader.RecordCount:N0} 片段数={reader.RunCount}");

            int records = 0;
            int nodes = 0;
            int directories = 0;
            int withSize = 0;
            long totalBytes = 0;
            var sample = new List<string>();

            reader.ReadRecords((ref MftRecord r) =>
            {
                records++;
                if (r.PrimaryName is null || r.PrimaryName.Length == 0 || r.PrimaryName[0] == '$')
                {
                    return;
                }

                nodes++;
                if (r.IsDirectory)
                {
                    directories++;
                }
                if (r.DataSize.HasValue && r.DataSize.Value > 0)
                {
                    withSize++;
                    totalBytes += r.DataSize.Value;
                }

                if (sample.Count < samples)
                {
                    sample.Add(L10n.IsEnglish
                        ? $"    · {(r.IsDirectory ? "[D] " : "    ")}{r.PrimaryName}  parent FRN=0x{r.ParentFrn:X} FRN=0x{r.Frn:X} size={(r.DataSize?.ToString() ?? "?")}"
                        : $"    · {(r.IsDirectory ? "[D] " : "    ")}{r.PrimaryName}  父FRN=0x{r.ParentFrn:X} FRN=0x{r.Frn:X} 大小={(r.DataSize?.ToString() ?? "?")}");
                }
            });

            sw.Stop();

            output.Add(L10n.IsEnglish
                ? $"  Scan: {sw.ElapsedMilliseconds} ms, {records:N0} valid records, {nodes:N0} indexable nodes ({directories:N0} directories, {withSize:N0} with known size, {totalBytes / 1024 / 1024} MiB total)"
                : $"  扫描：{sw.ElapsedMilliseconds} ms，有效记录 {records:N0}，可索引节点 {nodes:N0}（目录 {directories:N0}，有大小 {withSize:N0}，合计 {totalBytes / 1024 / 1024} MB）");
            output.AddRange(sample);
            output.Add(string.Empty);
        }

        WriteAndPrint(output, "diagnose");
        return 0;
    }

    private static void WriteAndPrint(List<string> output, string tag)
    {
        string file = Path.Combine(Paths.DataDir, tag + ".txt");
        try
        {
            File.WriteAllLines(file, output);
        }
        catch
        {
        }

        foreach (var line in output)
        {
            Console.WriteLine(line);
            try { Log.Current.Write("INFO", $"[{tag}] " + line); } catch { }
        }

        try { Log.Current.Write("INFO", L10n.IsEnglish ? $"Diagnostic results saved to {file}" : $"自检结果已写入：{file}"); } catch { }
        Console.WriteLine(L10n.IsEnglish ? $"(Results saved to {file})" : $"（结果已写入 {file}）");
    }
}
