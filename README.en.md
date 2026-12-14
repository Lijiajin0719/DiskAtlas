<p align="center">
  <picture>
    <source media="(prefers-color-scheme: dark)" srcset="docs/images/wordmark-dark.svg">
    <img src="docs/images/wordmark-light.svg" width="170" height="40" alt="DiskAtlas">
  </picture>
</p>

<p align="center">
  <strong>A searchable map of your drives</strong>
</p>

<p align="center">
  <a href="README.md">简体中文</a> &nbsp;·&nbsp; <strong>English</strong>
</p>

<p align="center">
  <a href="#da-start">Download &amp; get started</a> &nbsp;·&nbsp;
  <a href="#da-compare">Compare &amp; save</a> &nbsp;·&nbsp;
  <a href="#da-examples">Search examples</a> &nbsp;·&nbsp;
  <a href="#da-cleanup">Disk cleanup</a> &nbsp;·&nbsp;
  <a href="#da-utilities">AI Space &amp; Background Manager</a> &nbsp;·&nbsp;
  <a href="#da-keys">Shortcuts</a> &nbsp;·&nbsp;
  <a href="#da-storage">Data and recovery</a> &nbsp;·&nbsp;
  <a href="#da-build">Build</a>
</p>

DiskAtlas is a Windows app for finding files and making sense of disk usage. Search a local index, check a working folder against its backup, verify duplicate copies, or see how much space AI conversations and caches use.

<table width="100%">
<tr><td>
<p><strong>🚀 New in 1.1.0</strong></p>
<ul>
<li><strong><a href="#da-ai-space">AI Space</a></strong>: See which AI agents DiskAtlas detects on this PC and browse their conversations, caches, and settings.</li>
<li><strong><a href="#da-background">Background Manager</a></strong>: See what is running and what starts at sign-in. Change startup modes for eligible third-party services.</li>
<li><strong>Interface language</strong>: Choose Simplified Chinese or English under Settings → Appearance &amp; floating window → Language, then restart DiskAtlas. File names and paths stay as they are.</li>
</ul>
</td></tr>
</table>

## Examples and benchmarks

**Keywords and wildcards.** Type `report` or `物料明细` to match part of a filename, or use `*.xlsx` to match a filename pattern. Add a folder, date, or size filter to either kind of search. Use `content:` when you need to look inside the files that pass those filters.

**Turn a few clues into a reusable query.** In **Compare & save**, type `gallery PDF > 1 MB`. DiskAtlas turns it into `size:>1MB ext:pdf gallery`. Run it, copy it, or change the size limit and compare the two sets of results.

**Find recently modified files.** The query below lists XLSX and ODS files modified in the past seven days, newest first.

```text
ext:xlsx,ods date:7d sort:-modified
```

**Benchmark: 5.248 million index entries.** Building a new index from synthetic NTFS file table records and saving it to disk took **2.06 s** (median). With the index ready, the first `report` search took **53.2 ms**, then **14.8 ms** after warm-up. The `*.xlsx` wildcard took **70.9 ms**, and the file type, date, and sort query above took **22.7 ms** (warm medians).

<sub>Windows 11 · Core i7‑13620H · 3 fresh index builds and 36 timed warm runs per query. The build excludes reading raw records from a real volume. Queries scanned the full synthetic index and returned up to 2,000 rows, excluding document reads and UI rendering.</sub>

<p align="center">
  <a href="docs/images/en/02-search-detail.png"><img src="docs/images/en/02-search-detail.png" width="980" alt="Spreadsheets sorted by modification date, with details for the selected file on the right"></a>
  <br><sub>Click any screenshot to enlarge it. The examples use synthetic data. Status bar readings are for illustration only.</sub>
</p>

**From the results.** The first match here is `东区 · 物料明细.xlsx`. Select a row and press <kbd>Space</kbd> to preview it or <kbd>Ctrl</kbd> + <kbd>Enter</kbd> to locate it in Explorer. Append `content:到货日期` to look for “delivery date” in the matching spreadsheets. Files outside that set are left alone.

<a name="da-start"></a>

## Getting started

**System requirements:** 64-bit Windows 10 or 11. The release is a standalone executable. It needs no installer or separate .NET installation, and the index stays on your PC. Choose which drives and folders to index.

1. **Download and run `DiskAtlas.exe`.** Open the [latest GitHub release](../../releases/latest) and choose `DiskAtlas.exe` under **Assets**. If you have the source instead, [build it first](#da-build).
2. **Choose whether to grant administrator access.** With permission, DiskAtlas uses the Master File Table (MFT) where possible on selected NTFS volumes and can track changes through the USN journal. It scans directories on other file systems. If you decline, restricted mode scans your user profile by default plus any folders you add.
3. **Start searching.** DiskAtlas builds its first index in the background and loads the saved index on subsequent launches. Press <kbd>Ctrl</kbd> + <kbd>F</kbd> to focus the search box, type a query, and press <kbd>Enter</kbd> or click **Search**.

If a search is too broad, click **Stop** and narrow the query. Drag the navigation or details divider to make room for more columns. The main window and **Compare & save** adjust as you resize them. Dialogs, menus, and previews follow your light, dark, or system theme. Windows handles folder pickers and permission prompts.

<p align="center">
  <a href="docs/images/en/01-search.png"><img src="docs/images/en/01-search.png" width="47%" alt="Recent spreadsheets listed by modification date"></a>
  <a href="docs/images/en/15-dark.png"><img src="docs/images/en/15-dark.png" width="47%" alt="File search in the dark theme"></a>
  <br><sub>File search in light and dark themes</sub>
</p>

<a name="da-compare"></a>

## Compare & save

In **File search**, click **Compare & save** or press <kbd>Ctrl</kbd> + <kbd>Shift</kbd> + <kbd>L</kbd> in the search box. The query editor on the left and the comparison on the right work independently.

<p align="center">
  <a href="docs/images/en/03-compare.png"><img src="docs/images/en/03-compare.png" width="980" alt="A query for gallery PDFs over 1 MB beside a comparison of the Backup and Current folders"></a>
</p>

### Build a query from a name, file type, or size

Choose **Custom** and type in **Search for**. The editor recognizes file extensions, size comparisons, and common Chinese date and file-type phrases. You can also start with **Docs**, **Large files**, or **Pictures** and add part of a filename.

| Search for | Generated query |
| :--- | :--- |
| `gallery PDF > 1 MB` | `size:>1MB ext:pdf gallery` |
| `昨天修改的 PDF` (PDFs edited yesterday) | `date:yesterday ext:pdf` |
| `最近 7 天 大于 10 MB 的图片` (images over 10 MB edited in the past week) | `date:7d size:>10MB kind:image` |

Hover over **Query** to reveal **Copy**, or press `Alt+C`. To run the query instead, click **Run search** or press `Ctrl+Enter` in the input field. The editor rejects move and delete commands.

### Check a backup against the working folder

On the **Folders** tab, choose **Browse** or paste the full paths of two different local folders. Neither folder can be inside the other. Here A is the `Backup` folder and B is `Current`. Click **Compare** to match files by relative path. DiskAtlas scans both folders directly, without using the index. You can cancel the scan.

| Filter | In the screenshot |
| :--- | :--- |
| **B only** | Five paths appear only in `Current`, including `01 Gallery plan.md`. Start here when updating the backup. |
| **A only** | Five paths appear only in `Backup`, including `04 First draft.md`. |
| **Both** | Twelve relative paths exist in both folders. |
| **Diff** | Two of those twelve differ. For example, `02 Layout notes.txt` is 28 B in A and 40 B in B. |

Select a row and click **Copy A** or **Copy B** to copy the full path from that side. Choose **Save row** to keep the paths in the **Saved** tab.

A change means the size or modification time differs, or a file on one side is a directory on the other. The comparison does not read file contents or list empty folders separately. To check the contents of two copies, see [duplicate detection](#da-cleanup).

<details>
<summary>When the A-only and B-only counts show a dash</summary>

DiskAtlas skips reparse points, including symbolic links and junctions. Each side has limits of 20,000 files, 8,000 directories, and 2,000,000 characters across full paths. If the scan skips a link, cannot read a subfolder, or exceeds a limit, it only lists confirmed pairs. It cannot establish which files exist on just one side. Try comparing a smaller pair of folders.

</details>

### Compare search results or keep a list of paths

- **Results:** Search for `ext:pdf`. When the search finishes, open **Compare & save → Results** and click **Use B as A**. Search for `ext:pdf date:7d`, reopen the same tab, and check **A only**. Each snapshot holds up to 2,000 distinct full paths returned by that search. A missing result doesn’t prove that a file was deleted.
- **Saved:** Click **Save path** in the details pane or **Save row** in the comparison table. You can keep up to 512 paths per session. With the list focused, `Ctrl+C` copies all paths and `Delete` removes the selected entry without touching the file. The list clears when you quit.
- **To repeat a search later,** right-click a result, choose **Save this search…**, and reopen it under **Insights → Saved searches**.

<a name="da-examples"></a>

## Search examples

Combine terms with spaces to require all of them. Use quotes for a phrase, `|` for alternative names, and `!` to exclude a word.

| What you remember | Search box |
| :--- | :--- |
| The name contains “report” or “summary” | <code>report&#124;summary</code> |
| The name contains “annual budget” but not “draft” | `"annual budget" !draft` |
| Videos over 1 GB in Downloads, largest first | `path:Downloads kind:video size:>1GB sort:-size` |
| Images created today outside cache folders | `kind:image dc:today path!:Cache` |
| A phrase in source code or notes under a known path | `path:"D:\Work Notes" ext:cs,md content:"connection string"` |
| PDFs tagged “Reading” | `tag:Reading ext:pdf` |
| Archives with the same name and size | `ext:zip,7z dupe:` |

Replace the example path with your own. `path:` matches a path fragment. With **Match pinyin initials and word variants** enabled, search can also find Chinese names by pinyin initials, match simplified and traditional forms, and recognize some English word variants.

To find a recent download, choose its folder and a date range in **Recent files**. By default, DiskAtlas uses the modification time. Choose **Date created** to use creation time instead. If a known file is missing, check **Settings → Index scope** and the excluded folders. When a search returns no results, **Check a path…** checks a specific file or folder.

<p align="center">
  <a href="docs/images/en/04-recent.png"><img src="docs/images/en/04-recent.png" width="980" alt="Recent files with this week selected and a folder filter"></a>
</p>

<details>
<summary><strong>More filters:</strong> names, paths, sizes, dates, sorting, and history</summary>

| Filter | Examples and behavior |
| :--- | :--- |
| Name patterns | `*.log`, `q?ick*`, `~instal` (characters in order), `regex:^Quick.*\.log$` |
| Strict matching | `case:on exact:README.md` respects case. `sw:report` and `ew:.bak` match the start and end of a name. |
| Scope | `type:folder`, `type:file`, `path:Docs;Notes`, `path!:Temp`, `ext:!tmp` |
| Size and date | `size:1MB..100MB`, `date:yesterday`, `dm:week` (modified), `dc:month` (created) |
| Length and depth | `len:8..20` includes the extension. `depth:0` matches items in a volume root. |
| Attributes and tags | `attr:hidden`, `attr:cloud`, `tag:"Project A"`. Matches depend on which attributes were indexed and whether hidden items are visible. |
| Candidates and order | `dupe:name` or `dupe:size` compares names or sizes alone. `sort:relevance` ranks matches. `sort:-size` puts the largest first. |
| Past index state | `asof:-3d ext:docx` reconstructs a read-only view from retained change records. It cannot recover a document’s old contents. |

</details>

<details>
<summary><strong>What content search can read</strong></summary>

Scope `content:` with a filter such as `ext:`, `path:`, or `kind:`. It can’t be combined with `asof:`, `del:`, or `move:`. Text is extracted on demand, without a full-text index.

- For supported text, code, and log formats, files must be at most 2 MiB. Only the first 512 KiB is read.
- For supported Office and OpenDocument formats such as DOCX, XLSX, PPTX, ODT, ODS, and ODP, the limit is 64 MiB per file. Only selected XML entries are read. You can find PDFs by name, but `content:` doesn’t extract PDF text or read text from images.
- Each content search has a 20,000-file ceiling and a 200 MiB read budget. If the app reports a limit or skipped files, narrow the folder, date, or extension and try again. An empty result doesn’t mean every file was read.

[Query parser](DiskAtlas/Core/Search/QueryParser.cs) · [Office text extraction](DiskAtlas/Core/Search/OfficeText.cs)

</details>

<a name="da-cleanup"></a>

## Disk cleanup

### See where disk space goes

**Statistics** groups indexed files by type, extension, folder, volume, size, or time. Hover over the chart for details or click a supported category to search for its files. Click **Stop** to cancel a calculation. Indexed sizes can differ from actual space used on disk.

Under **Insights**, **Growth** shows which folders have gained files recently. **Versions** and **Same name** help you check related files. **Compare** uses index records. To check two folders directly on disk, use [Compare & save](#da-compare).

<p align="center">
  <a href="docs/images/en/07-stats.png"><img src="docs/images/en/07-stats.png" width="47%" alt="Disk space by file type, with a ring chart and detailed breakdown"></a>
  <a href="docs/images/en/08-insights.png"><img src="docs/images/en/08-insights.png" width="47%" alt="Files grouped by name with their locations"></a>
  <br><sub>Statistics and Insights</sub>
</p>

### Verify copies by content

`dupe:` shortlists files by name and size. To compare their contents, open **Duplicates → Find duplicates**. Adjust the minimum file size if needed. It defaults to 1 MB.

| Mode | How it works | What to check |
| :--- | :--- | :--- |
| **Exact duplicates** | Files are grouped by size. The scanner rules out mismatches, then checks complete SHA-256 hashes before reporting duplicates. | Choose which copy to keep by modification date, shortest path, or another rule. Before deletion, DiskAtlas rechecks the affected copies and keepers. A mismatch or read failure stops the batch. |
| **Similar images** | Optional and off by default. A perceptual hash (dHash) compares up to 500 or 2,000 candidate images. | Thumbnails and color edits can look alike. Review them individually. Similarity doesn’t establish identical contents. |

> **Selections persist across groups.** **Remove selected** applies to checked copies in every group, excluding the copies marked to keep. Check the total and paths before confirming.

### Review cleanup candidates by risk

**Cleanup** shows the matching rule, risk level, and recommendation. Filter by folder or risk and export a list before deciding which caches, logs, or installer leftovers to remove. Protected system paths are marked **Protected**. Separate views cover project space, empty folders, the Recycle Bin, and potentially sensitive files. [Inspect the built-in rules](DiskAtlas/Resources/rules.default.json)

<p align="center">
  <a href="docs/images/en/05-duplicates.png"><img src="docs/images/en/05-duplicates.png" width="47%" alt="Groups of matching files and the copies available for review"></a>
  <a href="docs/images/en/06-cleanup.png"><img src="docs/images/en/06-cleanup.png" width="47%" alt="Cleanup candidates organized by rule and risk level"></a>
  <br><sub>Duplicates and Cleanup</sub>
</p>

<a name="da-utilities"></a>

## AI Space and Background Manager

<a name="da-ai-space"></a>

### AI Space

**Find an agent and its files.** DiskAtlas checks Windows app records, the local index, and a limited set of folders on fixed drives for agents such as WorkBuddy, OpenCode, TRAE, Gemini CLI, and Qoder. **Data only** means it found files but could not verify the app. Unverified matches are read-only. Use **Add folder** to inspect a custom location without modifying it.

**Browse without rescanning.** Switching back to an app reuses its file list. Choose **Rescan** to refresh it. Drag the gray handle to resize the panes without restarting the scan. DiskAtlas reads supported conversations locally for **Preview chat** and when verifying a hold.

**Check the advice before removing a file.** Right-click a row to see its available actions. **Put on hold** moves an eligible file aside so you can restore it later. It still takes up disk space. **Delete cache** permanently removes a verified cache file only after you put it on hold and confirm again. Conversations and credentials cannot be permanently deleted here.

<p align="center">
  <a href="docs/images/en/16-ai-storage.png"><img src="docs/images/en/16-ai-storage.png" width="900" alt="AI Space with navigation, the AI agent list, gray resize handle, and sample file details"></a>
  <br><sub>AI Space with sample data. Drag the gray handle to resize the panes.</sub>
</p>

<a name="da-background"></a>

### Background Manager

**See what is still running.** Use **No window** to find processes without visible windows and **Parent exited** to check which processes outlived their parent. DiskAtlas identifies the main window or parent process when it can. An unknown association does not mean the process is safe to stop.

**Change what starts automatically.** Open **Windows startup apps** to manage programs that run at sign-in. Turning one off still lets you launch it manually. To adjust a service, select **Editable**, choose a verified third-party service and a different startup mode, then click **Change startup**. Windows permissions apply. This does not stop the running service. **Restore** reverses your change within the same session.

<p align="center">
  <a href="docs/images/en/17-background.png"><img src="docs/images/en/17-background.png" width="900" alt="Full Background Manager window showing sample processes, startup sources, and window states"></a>
  <br><sub>Background Manager with sample processes, startup sources, and window states</sub>
</p>

<a name="da-keys"></a>

## Shortcuts

Click the floating button to open quick search. Leave the query blank to see up to 30 files, newest modification first. Start typing to search the full index. Scans on other pages animate the radar without changing the quick-search results. Double-click the button to return to the main window. Use the arrow keys to select a result, `Enter` to open it, `Ctrl+Enter` to locate it, and `Esc` to hide the panel. The sidebar can open quick search even when the floating button is hidden.

<p align="center">
  <a href="docs/images/en/13-quick-panel.png"><img src="docs/images/en/13-quick-panel.png" width="400" alt="Quick search panel showing matching spreadsheets"></a>
</p>

| Focus | Key or action | Effect |
| :--- | :--- | :--- |
| Main window | `Ctrl+F` / `Ctrl+K` · `Ctrl+,` | Focus search · Open settings |
| Main window | `Ctrl+1` to `Ctrl+8` | File search, Recent files, Statistics, Cleanup, Duplicates, Insights, Settings, and Activity log, in that order |
| Main window | `Ctrl+9` · `Ctrl+0` | Open AI Space · Open Background Manager |
| Main window | `F5` · `Ctrl+Shift+R` | Refresh the current utility or request incremental sync · Rebuild index |
| Main window | `Ctrl+Shift+B` · `Ctrl+Q` | Toggle floating button · Quit |
| Main window | `F1` / `?` · `Esc` | Show shortcuts · Dismiss a layer, clear input, or return to search |
| Search box | `Ctrl+Shift+L` | Compare & save |
| Compare & save | `Alt+C` · `Ctrl+Enter` | Copy the generated query · Run it from the input field |
| Result row | `Space` · `Enter` · `Ctrl+Enter` | Preview · Open · Locate in Explorer |
| Result row | `Ctrl+C` · `Ctrl+Shift+C` | Copy full paths · Copy names |
| Result row | `F2` · `Delete` | Rename · Request deletion |
| Column header | Click · `Ctrl` + click · Right-click | Sort · Add secondary sort · Manage columns |
| Search or recent files | `Ctrl+Shift+E` | Export CSV, TSV, plain paths, JSON, or EFU |

<a name="da-storage"></a>

## Data and recovery

Open **Settings → Storage & data → Open data folder** to see the active data directory. The default is `%LOCALAPPDATA%\DiskAtlas`. It holds the index (`index.daidx`), configuration (`config.json`), and local logs. Queries, paths, deletion manifests, and exports can contain private information. Check before sharing.

- **Relocation:** Choose **Move data** to migrate the existing data or **Rebuild index** to carry over only configuration and rules. The change takes effect on restart.
- **Portable storage:** Place `portable.txt` beside the executable to use a writable `data\` folder there, or set `QUICKFIND_PORTABLE=1`. A usable custom data directory takes priority.
- **Recovery:** Normal deletion asks Windows to send items to the Recycle Bin. In **Activity log**, check **Transactions** or choose **Restore from list…** if you have a deletion manifest. Network locations, some removable media, or an emptied Recycle Bin may make recovery impossible. A manifest is not a backup.

<p align="center">
  <a href="docs/images/en/11-log.png"><img src="docs/images/en/11-log.png" width="980" alt="Sample entries in the operation log"></a>
</p>

<details>
<summary><strong>Batch moves, deletion, and permanent cleanup</strong></summary>

`move:` and `del:` are scoped operations. Entering a query alone does not change files. Use **Preview** to review the paths and count before choosing **Run…**. Moves require an existing destination on the same volume. Items with conflicting names are not overwritten. Batch deletion requires typing `DELETE` to confirm.

Permanent removal of old Recycle Bin entries is off by default. When enabled, it only considers items with a known deletion time older than the threshold. The app shows a list and requires typing `PURGE`. **This cannot be undone.**

</details>

### Performance and memory

DiskAtlas reads and verifies the saved index at startup. Building an index, filtering, or sorting can temporarily increase memory use. After enough idle time, DiskAtlas can release outdated results and caches without clearing the list on screen, its selection, or its scroll position. The memory figure in Windows may not drop immediately.

<a name="da-build"></a>

## Build from source

Install the .NET 8 SDK on Windows x64, then run this from the repository root:

```powershell
.\build.ps1
```

The script restores dependencies, builds Release, and produces `dist\DiskAtlas.exe`. This is a self-contained, single-file Windows x64 executable. No installer or separate .NET installation is required to run it. `build.bat` produces the same executable in `dist`.

- **Compile without publishing:** `.\build.ps1 -SkipPublish`.
- **Choose another output directory:** `.\build.ps1 -Output .\out` writes `out\DiskAtlas.exe`.

<details>
<summary><strong>Command-line self-test and offline search</strong></summary>

```powershell
.\dist\DiskAtlas.exe --selftest
.\dist\DiskAtlas.exe --search "ext:pdf date:7d" -n 20
```

- **`--selftest`** runs the built-in checks and saves the report as `selftest.txt`.
- **`--search`** queries the saved `index.daidx` without building a new index. `-n` controls the result limit (default 20, capped to 1–500). Results are saved as `search.txt`.

Neither command requests administrator rights. Reports go to the active data directory, `%LOCALAPPDATA%\DiskAtlas` by default. Each run overwrites the corresponding report.

</details>
