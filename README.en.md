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
  <a href="#da-fulltext">Full-text search</a> &nbsp;·&nbsp;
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
<p><strong>🆕 New in 1.3.0</strong></p>
<ul>
<li><strong><a href="#da-fulltext">Rebuilt full-text search engine</a></strong>: Search inside document bodies across hundreds of thousands to millions of local files—plain text, source code, Office documents, PDFs, archives, and OCR-recognized screenshots or scans—using keywords, exact phrases, boolean logic, or regex without remembering filenames or uploading anything to the cloud. Under the hood, SQLite FTS5 is replaced by a custom segmented compact posting store (<code>postings\</code>) and SHA-256 shared-body deduplication (<code>content.daidx</code>). On a real <strong>2.457M-document</strong> local index, warm uncached queries return in <strong>2.38–17.80 ms</strong> (median) for common terms, single-document preview decode takes <strong>0.36 ms</strong> (median), and shared-body deduplication cuts duplicate compressed payloads by <strong>46.7%</strong> (saving <strong>1.76 GiB</strong>).</li>
<li><strong><a href="#da-formats">Configurable format scope &amp; explicit sync control</a></strong>: Pick any combination across <strong>230 extensions</strong> in 6 categories (20 common document types by default; saving never triggers a rebuild). Startup loads saved indexes, removes only deleted entries, and leaves pending extraction/OCR until you click <strong>Update text index</strong>; while running, the button turns into <strong>Stop indexing</strong> so you can cancel cleanly and keep all committed batches.</li>
<li><strong><a href="#da-ocr">Lossless large-image OCR &amp; original-image highlighting</a></strong>: An isolated local WinRT OCR worker (<code>DiskAtlas.OcrWorker.exe</code>) handles raster images up to <strong>256 MiB</strong> using single-pass WIC Fant scaling and overlapping tiles in memory without modifying source bytes; results support <strong>Original / Text</strong> dual preview with bounding-box match highlights drawn directly on the image.</li>
<li><strong><a href="#da-indexing-details">Live Indexing Details floating window</a></strong>: Open a modeless, pinnable floating inspector from the Full-text status bar with live Light/Dark theme sync, three tabs (<strong>Indexing / Indexed / Pending</strong>), high-FPS transitions, on-demand pagination across millions of rows, <code>OCR only</code> filtering, explicit unreadable-file diagnostics, and context-menu actions.</li>
</ul>
</td></tr>
</table>

## Examples and benchmarks

DiskAtlas pairs two complementary local search engines: **File search** for instant lookup by filename, path, metadata, and history, and **Full-text search** for repeated content lookup across multi-million document libraries, source trees, and OCR-recognized images.

### 1. File search: filenames, metadata, and changes

**Keywords and wildcards.** Type `report` or `物料明细` to match part of a filename, or use `*.xlsx` to match a filename pattern. Add a folder, date, or size filter to either kind of search. Use `content:` when you need an ad-hoc check inside the files that pass those filters.

**Turn a few clues into a reusable query.** In **Compare & save**, type `gallery PDF > 1 MB`. DiskAtlas turns it into `size:>1MB ext:pdf gallery`. Run it, copy it, or change the size limit and compare the two sets of results.

**Find recently modified files.** The query below lists XLSX and ODS files modified in the past seven days, newest first.

```text
ext:xlsx,ods date:7d sort:-modified
```

**File-index benchmark: 5.248 million entries.** Building a new index from synthetic NTFS file table records and saving it to disk took **2.06 s** (median). With the index ready, the first `report` search took **53.2 ms**, then **14.8 ms** after warm-up. The `*.xlsx` wildcard took **70.9 ms**, and the file type, date, and sort query above took **22.7 ms** (warm medians).

<sub>Windows 11 · Core i7‑13620H · 3 fresh index builds and 36 timed warm runs per query. The build excludes reading raw records from a real volume. Queries scanned the full synthetic index and returned up to 2,000 rows, excluding document reads and UI rendering.</sub>

<p align="center">
  <a href="docs/images/en/02-search-detail.png"><img src="docs/images/en/02-search-detail.png" width="980" alt="Spreadsheets sorted by modification date, with details for the selected file on the right"></a>
  <br><sub>File search: spreadsheets sorted by modification date with details on the right (synthetic data). Click to enlarge.</sub>
</p>

**From the results.** The first match here is `东区 · 物料明细.xlsx`. Select a row and press <kbd>Space</kbd> to preview it or <kbd>Ctrl</kbd> + <kbd>Enter</kbd> to locate it in Explorer. Append `content:验收` to look for “acceptance” in the matching spreadsheets. Files outside that set are left alone.

### 2. Full-text search: document bodies, code, and scanned images

**Search body text across formats.** When you remember a clause, an error message, a config key, or a phrase inside a screenshot or blueprint, open **Full-text search** directly beneath File search. Query with keywords, multi-word AND/OR (`config timeout`), exact phrases (`"using System"`), or regex across plain text, code, Office files, PDFs, archives, and OCR-recognized images, then narrow results with **Folder**, **Type**, **Name**, or column filters.

**Original-image OCR highlight & lossless large-image recognition.** Selecting a matched image or scan opens an **Original / Text** preview pane. Even high-resolution raster images up to **256 MiB** (such as 4K/5K engineering drawings or tall scrolling captures) are scaled and tiled read-only in memory inside the isolated OCR worker—leaving source bytes untouched—and matched terms are framed directly on the original image with zoom, pan, and **Prev / Next** navigation.

<p align="center">
  <a href="docs/images/en/18-fulltext.png"><img src="docs/images/en/18-fulltext.png" width="980" alt="Full-text search for Acceptance showing multi-format results on the left, original-image OCR bounding-box highlight on the right, and the live indexing details button on the status bar"></a>
  <br><sub>Full-text search for “Acceptance” with original-image OCR bounding-box highlight (synthetic documents). Click to enlarge.</sub>
</p>

**Full-text benchmark highlights (see [detailed benchmarks](#da-benchmarks) below):**

- **Multi-million-scale latency & deduplication**: On a real 4-drive production index with **2,457,728 documents** (919K images, 1.535M text/code files), warm uncached posting queries return in **0.42 ms** P50 for a rare code identifier (49 hits), **2.38 ms** for a common Chinese term (1,090 hits), **17.80 ms** for a medium-frequency term (6,593 hits), **20.40 ms** for exact phrase `"using System"` (26,744 hits), and **188.40 ms** for broad term `function` (269,486 hits). Single-document preview decode takes **0.36 ms** P50, and SHA-256 shared-body deduplication removes **46.7%** of duplicate compressed payloads (**1.76 GiB** saved).
- **Two-stage pipeline (fast text first, isolated async OCR)**: On 1,000 mixed documents (plain/code/Office/PDF) + 60 bilingual images, full indexing with OCR OFF completes in **0.35 s** (2,874 docs/s; main peak WS 116.9 MiB). With OCR ON, **all 1,000 text documents still publish in 0.33 s**, while the 60 images are recognized asynchronously inside `DiskAtlas.OcrWorker.exe` in **2.44 s** (~24.6 img/s; worker peak WS 60.7 MiB) without blocking text search.
- **Plain-text throughput & zero-churn incremental reuse**: 10,000 UTF-8 plain-text files rebuild cold in **1.49 s** median (**6,694 docs/s**, 8.78 MiB on disk) and complete a no-change incremental sync in **24.5 ms** (all 10,000 reused). A batch of 84 real 25–148 MiB high-resolution images completed lossless scaled OCR in **136.5 s** (~1.63 s/image) with 100% unchanged source SHA-256 hashes.

<sub>Windows 11 · Core i7‑13620H (10C/16T) · 16 GiB RAM · Measured December 30, 2026. Actual build times depend on selected file types, file sizes, and whether OCR is enabled; see <a href="#da-benchmarks">detailed benchmarks</a> for the full breakdown.</sub>

<a name="da-start"></a>

## Getting started

**System requirements:** 64-bit Windows 10 or 11. The release is a standalone executable. It needs no installer or separate .NET installation, and the index stays on your PC. Choose which drives and folders to index.

1. **Download and run `DiskAtlas.exe`.** Open the [latest GitHub release](../../releases/latest) and choose `DiskAtlas.exe` under **Assets**. If you have the source instead, [build it first](#da-build).
2. **Choose whether to grant administrator access.** With permission, DiskAtlas uses the Master File Table (MFT) where possible on selected NTFS volumes and can track changes through the USN journal. It scans directories on other file systems. If you decline, restricted mode scans your user profile by default plus any folders you add.
3. **Start searching.** DiskAtlas builds its first index in the background and loads the saved index on subsequent launches. Press <kbd>Ctrl</kbd> + <kbd>F</kbd> to focus the search box, type a query, and press <kbd>Enter</kbd> or click **Search**.

If a search is too broad, click **Stop** and narrow the query. Drag the navigation or details divider to make room for more columns. The main window and **Compare & save** adjust as you resize them. Dialogs, menus, and previews follow your light, dark, or system theme. Windows handles folder pickers and permission prompts.

<p align="center">
  <a href="docs/images/en/01-search.png"><img src="docs/images/en/01-search.png" width="47%" alt="Recent Markdown and text files listed by modification date"></a>
  <a href="docs/images/en/15-dark.png"><img src="docs/images/en/15-dark.png" width="47%" alt="File search in the dark theme"></a>
  <br><sub>File search in light and dark themes</sub>
</p>

<a name="da-fulltext"></a>

## Full-text search

Open **Full-text search** (directly below File search in the sidebar) when you remember a phrase, an ID, or words inside a scan or screenshot, but not the filename. In File search, `content:` inspects files that pass your current filters on demand. Full-text search maintains a separate local segmented posting and body index built for repeated searches across hundreds of thousands to millions of documents.

1. In **Settings**, enable **Enable full-text content index**, and choose which formats to index under **Full-text file types** (20 common document formats by default).
2. **Initial build and controlled updates.** If no text index exists yet, enabling the feature starts building one automatically. When a saved index already exists, subsequent launches load it, prune deleted paths, and report pending counts **without automatically triggering heavy extraction or OCR**. Click **Update text index** whenever you want to index newly added or pending files; while active, the button becomes **Stop indexing** so you can pause cleanly while keeping every committed batch.
3. Enter a query (such as `Acceptance`) and press Enter. Narrow results by **Folder**, **Type**, **Name**, column filters, or **Advanced** rules (required/excluded terms and proximity). Selecting a result displays highlighted matches in the right pane; for images and scans, switch between **Original** and **Text** views, zoom or pan the source image, and jump across highlighted bounding boxes using **Prev / Next**.

### Storage architecture and key design choices

Release 1.3.0 replaces the single SQLite FTS5 backend with a **segmented compact posting engine + SHA-256 shared-body store + isolated OCR worker**, balancing disk usage, memory predictability, and query speed at multi-million scale without cloud services or a resident background daemon:

- **Segmented compact postings (`postings\`)**: Lexicons and positional posting runs are flushed into bounded immutable segments with adaptive inline singletons and incremental publication, avoiding large-scale FTS5 merge stalls and write amplification after heavy churn.
- **Shared-body deduplication (`content.daidx`)**: Extracted document bodies are Brotli-compressed and deduplicated by SHA-256 fingerprint across reference-counted `body_data` / `body_ref` tables, with triggers reclaiming unreferenced blobs on delete. On a real 2.457M-document local corpus, 1,631,994 body references deduplicate to 869,718 unique payloads (**46.7% deduplication**, saving **1.76 GiB** of compressed body storage).
- **Decoupled filename and content indexes**: Names, paths, and timestamps come live from `index.daidx`, while bodies and postings live in `content.daidx` and `postings\`. Incremental updates reuse unchanged documents by `(volume, FRN, size, mtime)`.
- **Two-stage pipeline (fast text first, async OCR second)**: Plain text, code, Office XML, and selectable PDF text are extracted in parallel and published rapidly; image and scan OCR runs asynchronously in a separate compiled WinRT worker (`DiskAtlas.OcrWorker.exe`), isolating image decoding memory from the UI and text pipeline.

[Text extraction](DiskAtlas/Core/Content/ContentFormats.cs) · [Text index](DiskAtlas/Core/Content/ContentIndex.cs) · [Segmented postings](DiskAtlas/Core/Content/Postings/Search.cs) · [OCR for scans and Office images](DiskAtlas/Core/Content/ContentOcrDocuments.cs)

<a name="da-formats"></a>

### Configurable scan formats and indexing cost

Parsing cost varies widely across file formats. Under **Settings → Full-text file types**, you can choose any subset from **230 supported extensions** organized into six categories (**Documents 71 · Images 12 · Archives 16 · Code 101 · Data / config 27 · Other 3**):

- **Default common documents (20 types)**: `txt`, `md`, `pdf`, `doc`, `docx`, `xls`, `xlsx`, `ppt`, `pptx`, `wps`, `et`, `dps`, `rtf`, `odt`, `ods`, `odp`, `tex`, `one`, `pps`, `mmap`. Fastest build time and smallest disk/memory footprint for everyday office work.
- **Custom / All formats (up to 230 types)**: Filter by category or search extensions to include source code, configs, logs, archives, or raster images. **Removed types are excluded from search immediately; newly added types are picked up on the next Update text index. Saving never forces a full rebuild.**
- **Impact on indexing time**: Plain text and code typically extract at thousands of files per second; Office XML and PDF text layers are moderately heavier; adding archives (`.zip` / `.7z` / `.rar`) or image OCR increases wall time according to archive nesting, image count, and resolution. Select only the formats you actually search.

<p align="center">
  <a href="docs/images/en/19-fulltext-types.png"><img src="docs/images/en/19-fulltext-types.png" width="760" alt="Full-text file types picker showing 230 extensions across Documents, Images, Archives, Code, Data / config, and Other"></a>
  <br><sub>Full-text file types picker: filter by category or keyword and enable only the formats you need.</sub>
</p>

<a name="da-ocr"></a>

### Search text in images and scans (including lossless large-image OCR)

In **Settings**, enable both **Enable full-text content index** and **OCR images and scanned PDFs**. To index standalone images, also check the desired image extensions in **Full-text file types** (`PNG`, `JPG/JPEG`, `BMP`, `TIF/TIFF`, `WebP` where supported by Windows, and `GIF`). Scanned PDFs and embedded images inside `.docx`, `.xlsx`, and `.pptx` work without selecting standalone image extensions.

- **Lossless large-image scaling and overlapping tiling (up to 256 MiB)**: For images larger than 24 MiB or exceeding WinRT OCR dimension limits (such as 4K/5K blueprints or tall scrolling captures), the worker performs single-pass WIC Fant scaling in memory and splits ultra-tall or ultra-wide images into overlapping tiles, then merges text and remaps bounding coordinates. **Source files are opened read-only and never modified (SHA-256 unchanged)**; these items are labeled **Scale OCR** in the details window.
- **Animated GIF keyframe sampling**: Samples keyframes across animated GIFs rather than inspecting only frame 0.
- **Original-image highlight & text toggle**: Recognized images and scans offer **Original / Text** preview modes, with zoom, pan, refocus, and bounding-box highlights directly on the original image.
- **Local execution & limits**: OCR uses installed Windows WinRT language packs locally with zero cloud uploads. Selectable PDF text is always indexed directly; blurry text, missing language packs, encrypted documents, or corrupted files are reported transparently under the **Pending** tab with diagnostic tags (such as `Unreadable`, `Encrypted`, or `Empty`).

<a name="da-indexing-details"></a>

### Live Indexing Details floating window

Click the square details button at the far right of the Full-text status bar to open the **Indexing details** window. It runs modelessly beside the main window, offers **Pin on top**, Minimize, Maximize, and Close buttons on its title bar, and switches between Light and Dark themes in real time.

- **Indexing tab**: Updates in sync with active extraction and OCR throughput. Files currently being written stay pinned at the top with selected-row highlighting and a clean spinning indicator; completed items collapse and clear smoothly at high frame rate.
- **Indexed tab**: Appends newly finished items at the tail and supports bottom **Load more** pagination across millions of indexed files without jarring list jumps, paired with instant name/path search and a database-backed **OCR only** toggle (`OCR done` / `Scaled OCR`).
- **Pending tab**: Strictly unified with the main status bar count—newly discovered pending files appear first, while diagnosed unreadable/corrupted/encrypted items are grouped at the bottom with explicit reason badges.
- **Quick actions**: Double-click to open a file; right-click for Open file, Open folder, Copy full path / file name / folder path, and File properties & recognition details; export the active list from the footer.

<p align="center">
  <a href="docs/images/en/20-indexing-details.png"><img src="docs/images/en/20-indexing-details.png" width="47%" alt="Indexing details floating window in Light theme showing live active OCR queue including a 36 MB 4K Scale OCR blueprint"></a>
  <a href="docs/images/en/21-indexing-details-dark.png"><img src="docs/images/en/21-indexing-details-dark.png" width="47%" alt="Indexing details floating window in Dark theme showing Indexed tab with OCR only filter active"></a>
  <br><sub>Indexing details floating window · Live queue (Light) and Indexed / OCR-only view (Dark)</sub>
</p>

<a name="da-benchmarks"></a>

### 1.3.0 benchmarks (by format scope, OCR on/off, and scale)

All measurements below were collected on **December 30, 2026** on Windows 11 (Build 22631), **Intel Core i7-13620H (10 cores, 16 threads)**, and **16 GiB RAM**. Results are separated by **format scope, OCR on vs. off, and corpus scale**, reporting both main-process and external OCR-worker working sets transparently.

#### 1. Format mix & OCR off vs. on (1,000 mixed documents + 60 images)

Corpus: **700 plain/code files** (`txt`/`md`/`json`/`cs`, 3.49 MiB), **150 Office files** (75 `docx` + 75 `xlsx`, 0.18 MiB), **150 text-layer PDFs** (0.10 MiB), and **60 bilingual 1280×720 PNG/JPG images** (2.19 MiB). Medians of 3 clean-index runs after JIT warm-up (OS file cache not flushed):

| Configuration | Indexed docs | Text phase (throughput) | OCR phase (throughput) | Total wall time | Index size on disk | Main peak WS | OCR worker peak WS | Warm search (P50 / P95) |
| :--- | :---: | :---: | :---: | :---: | :---: | :---: | :---: | :---: |
| **Default docs · OCR OFF** (`txt/md/docx/xlsx/pdf`) | 650 | **0.22 s** (2,922 docs/s) | — | **0.22 s** | **2.45 MiB** | **105.3 MiB** | 0 MiB | **0.26 / 0.30 ms** |
| **All formats · OCR OFF** (incl. `json/cs`, skips 60 images) | 1,000 | **0.35 s** (2,874 docs/s) | — | **0.35 s** | **2.74 MiB** | **116.9 MiB** | 0 MiB | **0.43 / 0.65 ms** |
| **All formats · OCR ON** (1,000 docs + 60 images) | 1,060 | **0.33 s** (3,012 docs/s) | **2.44 s** (~24.6 img/s) | **2.77 s** | **6.35 MiB** | **128.9 MiB** | **60.7 MiB** | **0.31 / 0.41 ms** (image hit 0.57 ms) |

> **Key takeaway**: Enabling OCR does **not** slow down text availability (**0.33 s vs. 0.35 s**)—all 1,000 text documents become searchable within a third of a second while the extra **2.44 s** and **60.7 MiB** working set remain isolated inside `DiskAtlas.OcrWorker.exe`.

#### 2. 10,000 plain-text files rebuild (OCR OFF, same-corpus comparison)

96 folders, 10,000 UTF-8 files (2,500 each of TXT/MD/LOG/CSV, 34.64 MiB total, OCR off), medians across 3 fresh builds:

| Metric | 1.3.0 full-text engine result (OCR OFF) | Notes |
| :--- | :--- | :--- |
| Full cold rebuild (extract + write + posting commit) | **1.49 s** median (range 1.44–1.82 s; **6,694 docs/s**) | 10,000/10,000 extracted, 0 failed; commit 3 ms |
| No-change incremental update (reusing 10,000 docs) | **24.5 ms** (range 22.7–49.8 ms) | 10,000 reused, 0 re-extracted |
| Total index disk footprint (`content.daidx` + `postings\`) | **8.78 MiB** | ~25.3% of raw text input size |
| Process working set (peak / idle) | **105.1 MiB / 111.9 MiB** | Headless engine measurement without UI |
| Warm full-text search, 120 distinct terms (P50 / P95) | **0.47 / 0.68 ms** | Cached repeat: **0.056 / 0.105 ms** |

#### 3. Lossless large-image OCR (OCR ON)

- **Synthetic high-resolution suite**: 4 large images (`4096×4096` 48.0 MiB BMP, `4800×2600` 35.7 MiB BMP, `5120×2880` 42.2 MiB BMP, `2400×6800` tall PNG; **126.0 MiB** total) completed in **1.60 s** (**0.40 s/image**), `DiskAtlas.OcrWorker.exe` peak WS **271.1 MiB**, main peak WS **141.1 MiB**, index growth **369.4 KiB**, and **100% SHA-256 unchanged** on source files.
- **Real full-machine large-image batch**: **84 real 25–148 MiB images** (PNG/JPG/BMP/GIF) on disk completed in **136.5 s** (~**1.63 s/image**; 44 with recognized text, 42 text-free, 0 retries, 0 failures), zero source mutations.

#### 4. Full-machine production scale (5.918M files · 2.457M full-text documents)

Measured from a real 4-drive workstation (`C:`, `D:`, `E:`, `G:`) with 46 custom extensions enabled and **OCR ON**:

| Aspect | Measured result (5,918,301 nodes · 2,457,728 indexed docs) | Context |
| :--- | :--- | :--- |
| **Index composition** | **5,918,301** file nodes; **2,457,728** full-text docs (919K images with 93,664 text hits; 1.535M text/code/XML; 3,261 PDF/Office; 596 archives) | 4 fixed volumes, 46 custom extensions |
| **Disk footprint** | `index.daidx` **486.5 MiB**; `content.daidx` **4.95 GiB**; `postings\` **5.82 GiB** (~**11.25 GiB** total) | Shared-body dedup ratio **46.7%** (saves **1.76 GiB**) |
| **Cold startup & memory** | Filename index load **1.89 s**; text index warmup **0.06–0.71 s**; idle working set **864–937 MiB** (private **775–852 MiB**) | Window renders first; indexes load asynchronously |
| **Startup deleted-entry cleanup** | Reconciling 5.918M nodes & pruning deleted records: **14.9–24.3 s** (e.g., 6,700 pruned & 10,316 pending detected in **19.99 s**); WS **0.89–1.37 GiB** | Removes stale rows only; never auto-runs OCR |
| **Incremental update (text phase)** | 10,316 submitted (9,093 extracted, 2,448,553 reused): discovery 4.67 s · extraction **1.44 s (6,306 docs/s)** · SQLite write 1.32 s · commit 0.45 s; larger 33,042-doc batch extracted in **12.87 s** | 44 new images OCR'd asynchronously in **0.30 s** (0.74 s incl. publish) |
| **Bulk backlog OCR (full-disk)** | Initial backlog of **96,666 real images** (9,583 with text, 83,706 without text): **68.2 minutes** (~23.6 img/s) | Reported candidly: first-time OCR across ~100K images is an hour-scale job and can be stopped & resumed at any point |

**Full-text search latency on the real 2.457M-document index** (read-only load, app query cache invalidated before each uncached run, 9 runs per query):

| Query | Matches | First cold lookup | Warm uncached (P50 / P95) | Query cache hit (P50) |
| :--- | :---: | :---: | :---: | :---: |
| Exact identifier `ContentIndexService` | 49 | 77.52 ms | **0.42 / 0.53 ms** | 0.13 ms |
| Common Chinese term `配置文件` | 1,090 | 367.97 ms | **2.38 / 2.92 ms** | 0.30 ms |
| Medium Chinese term `索引` | 6,593 | 253.65 ms | **17.80 / 18.42 ms** | 0.22 ms |
| Multi-word AND `config timeout` | 11,263 | 460.41 ms | **31.00 / 33.38 ms** | 0.09 ms |
| Exact phrase `"using System"` | 26,744 | 498.55 ms | **20.40 / 22.75 ms** | 0.09 ms |
| High-freq + ext filter `function` (`ext:py`) | 102,778 | 134.70 ms | **131.33 / 143.61 ms** | 0.12 ms |
| Broad high-freq `function` (all docs) | 269,486 | 501.88 ms | **188.40 / 190.06 ms** | 0.19 ms |
| Broad + volume filter `image` (`E:`) | 12,714 | 372.46 ms | **68.81 / 71.70 ms** | 0.10 ms |
| Negative no-hit `qf_nonexistent_tok_98765` | 0 | 85.02 ms | **0.07 / 0.10 ms** | 0.05 ms |
| Single preview body decode (10 docs) | — | — | **0.36 / 2.13 ms** | — |

<details>
<summary>Environment, methodology, and caveats</summary>

- **Test machine**: Windows 11 (Build 22631), Intel Core i7-13620H (10C/16T), 16 GiB RAM, NVMe SSD. Measured December 30, 2026.
- **Methodology**: Warm uncached timings invalidate the in-app query cache before every iteration so segmented posting lookups, phrase verification, and path resolution execute fresh (Windows OS file cache is not purged; timings exclude UI painting and typing delays). Working set reflects actual Windows resident memory, with `DiskAtlas.OcrWorker.exe` tracked separately.
- **Caveats**: Small plain-text rebuild speed (10K files in 1.49 s) does not predict full-drive builds containing scanned PDFs, archives, or tens of thousands of images. Actual duration depends directly on selected formats, file sizes, drive speed, and whether OCR is enabled.

</details>

<a name="da-compare"></a>

## Compare & save

In **File search**, click **Compare & save** or press <kbd>Ctrl</kbd> + <kbd>Shift</kbd> + <kbd>L</kbd> in the search box. The query editor on the left and the comparison on the right work independently.

<p align="center">
  <a href="docs/images/en/03-compare.png"><img src="docs/images/en/03-compare.png" width="980" alt="Query editor beside a comparison of the older backup and current folder"></a>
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
| **B only** | Five paths appear only in `Current`, including `01 展厅定稿.md`. Start here when updating the backup. |
| **A only** | Five paths appear only in `Backup`, including `04 展厅初稿.md`. |
| **Both** | Fourteen relative paths exist in both folders. |
| **Diff** | Two of those fourteen differ. For example, `02 布置说明.txt` is 28 B in A and 40 B in B. |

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
| Main window | `Ctrl+Shift+B` · `Ctrl+Q` | Toggle floating button · Open exit options or save and quit |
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

To quit, press `Ctrl+Q` or right-click the DiskAtlas icon in the Windows notification area and choose **Exit**. [Choose what to do if indexing or searching is still running](#da-managed-exit).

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

### Startup and index disk space

- **Open the interface first:** The main window and Windows notification-area icon appear before index startup work. The filename index loads or scans in the background. An existing full-text index (`content.daidx` and `postings\`) opens, checks, and prunes deleted records in the background without auto-starting extraction or OCR, so other features remain available immediately.
- **Pause writes when disk space or budget is tight:** Before writing an index, DiskAtlas checks the volume that holds the data folder. It reserves at least **1 GiB** on the Windows system volume or **512 MiB** on other volumes, plus working space for the batch, checkpoint, or temporary filename copy, and enforces a configurable storage budget (~14.5 GB DB / 15 GB total). When space or budget is reached, DiskAtlas pauses writes with a notice while keeping committed data searchable.
- **Full-text index log:** SQLite periodically merges the write-ahead log (WAL) into the main database. DiskAtlas tries to reclaim it at around **64 MiB**. At around **256 MiB**, if the log still cannot be reclaimed, text indexing pauses before starting the next batch. These are check thresholds, not limits on a single batch or total index size. Do not delete `content.daidx-wal`, `content.daidx-shm`, or segment files inside `postings\` separately; they are integral parts of the full-text index.

<a name="da-managed-exit"></a>

### Exit when current work finishes

If **Minimize to tray on close** is enabled, clicking **×** only hides the window; DiskAtlas keeps running. To quit, use **Exit** in the tray menu, press `Ctrl+Q`, or click **×** with that setting off. DiskAtlas asks how to exit if it is opening, building, or updating an index, running OCR, or searching. This includes the first automatic build, an active background rescan, and manual updates and rebuilds. An idle watcher alone does not trigger the prompt.

- **Keep working and exit when done** hides the windows and keeps the same DiskAtlas process running in the notification area. DiskAtlas exits only after current jobs and their follow-on work finish and any required saves succeed. For example, a filename scan may be followed by a text index update and OCR. DiskAtlas does not start a second instance or install a Windows service. If a job is canceled, indexing pauses, or a write fails, the window reopens instead of quitting automatically.
- **Stop work and exit** asks unfinished jobs to cancel, then closes the app after they stop. Already saved index data remains available. An interrupted file scan is not guaranteed to resume from where it stopped.
- **Return to DiskAtlas** keeps the app open and the work running. To undo a scheduled exit without interrupting the work, reopen the main window or choose **Cancel automatic exit** in the tray menu.

### Performance and memory

- **Format scope vs. build speed and disk footprint:** Selecting more file types under **Settings → Full-text file types** (especially archives, PDFs/Office suites, or standalone images with OCR enabled) increases index build and update duration as well as the on-disk footprint of `content.daidx` and `postings\`. Enabling only the extensions you actively search keeps both build time and disk usage lean.
- **Dynamic adaptation to available system RAM:** DiskAtlas does not use a fixed, rigid memory cap during indexing; instead, it continuously samples available physical RAM via `GlobalMemoryStatusEx` and scales its workload dynamically:
  - **Adaptive concurrency and queue budgets:** When free RAM is plentiful, parser worker threads, posting pack parallelism, in-flight parse budgets (`2–768 MiB`), and write queue budgets (`1–96 MiB`) expand for higher throughput. When free RAM tightens—or while an interactive search is running—concurrency and queue sizes scale down automatically with progressive pacing delays (`3–140 ms`) to keep the desktop responsive.
  - **Dynamic SQLite cache and temp storage:** During indexing and verification, SQLite page cache adapts to free memory (e.g., 64 MiB write cache when ≥ 2 GiB RAM is free, falling back to 32 MiB below that, then shrinking back to 4 MiB with `PRAGMA shrink_memory` once idle) and switches `temp_store` between memory and disk accordingly.
  - **Elastic OCR worker pooling:** Concurrent `DiskAtlas.OcrWorker.exe` lanes scale between `1` and `4` according to available RAM. Individual workers recycle automatically if their private memory exceeds one-sixth of available RAM (capped at 240 MiB) or after 128 requests, and idle workers are not retained when free RAM drops below 640 MiB.
  - **Automatic low-RAM pause and resume:** If available physical RAM falls below ~**2.0 GiB**, indexing pauses new batches, releases idle buffers, and triggers a compacting GC (rate-limited), resuming automatically once free RAM stays stably above ~**2.2 GiB** to prevent OOM failures.
- **Idle reclamation & Windows reporting:** DiskAtlas reads and verifies the saved index at startup; building an index, filtering, or sorting temporarily increases memory usage. After enough idle time, DiskAtlas releases outdated results and caches without clearing the list on screen, its selection, or its scroll position. The working-set figure in Task Manager may not drop immediately.

<a name="da-build"></a>

## Build from source

Install the .NET 8 SDK on Windows x64, then run this from the repository root:

```powershell
.\build.ps1
```

The script restores dependencies, builds Release, and publishes the self-contained single-file `dist\DiskAtlas.exe` (plus the companion native OCR worker `dist\DiskAtlas.OcrWorker.exe` when the Windows 10 SDK `10.0.19041.0` metadata is present; otherwise DiskAtlas automatically falls back to its built-in script OCR). No installer or separate .NET installation is required to run it. `build.bat` produces the same output in `dist`.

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

## Release history

<p><strong>1.2.0</strong></p>
<ul>
<li><strong>Full-text search</strong>: Search indexed documents by text, folder, or format, including text recognized locally in images, scanned PDFs, and supported Office documents.</li>
<li><strong>Easier to browse results</strong>: Matching folder and type pickers, a checkbox for column filters, and live dividers for the table, preview, and match list.</li>
<li><strong>Consistent light and dark themes</strong>: Advanced search, export, bookmarks, history, floating preview, and Settings lists use the same styling.</li>
<li><strong><a href="#da-managed-exit">Exit when current work finishes</a></strong>: Let indexing or searches finish in the tray, then quit after saving.</li>
</ul>

<p><strong>1.1.0</strong></p>
<ul>
<li><strong><a href="#da-ai-space">AI Space</a></strong>: See which AI agents DiskAtlas detects on this PC and browse their conversations, caches, and settings.</li>
<li><strong><a href="#da-background">Background Manager</a></strong>: See what is running and what starts at sign-in. Change startup modes for eligible third-party services.</li>
<li><strong>Interface language</strong>: Choose Simplified Chinese or English under Settings → Appearance &amp; floating window → Language, then restart DiskAtlas. File names and paths stay as they are.</li>
</ul>
