<h1 align="center"><img src="docs/images/logo.png" width="40" height="40" alt="DiskAtlas 雷达图标" align="absmiddle"> DiskAtlas</h1>

<p align="center">
  <strong>把磁盘变成一张可检索的地图</strong>
</p>

<p align="center">
  <strong>简体中文</strong> &nbsp;·&nbsp; <a href="README.en.md">English</a>
</p>

<p align="center">
  <a href="#da-start">下载与快速开始</a> &nbsp;·&nbsp;
  <a href="#da-compare">对照与收藏</a> &nbsp;·&nbsp;
  <a href="#da-examples">查询示例</a> &nbsp;·&nbsp;
  <a href="#da-cleanup">磁盘整理</a> &nbsp;·&nbsp;
  <a href="#da-utilities">AI 空间与后台</a> &nbsp;·&nbsp;
  <a href="#da-dialogs">窗口与主题</a> &nbsp;·&nbsp;
  <a href="#da-keys">快捷键</a> &nbsp;·&nbsp;
  <a href="#da-storage">数据与恢复</a> &nbsp;·&nbsp;
  <a href="#da-build">构建</a>
</p>

DiskAtlas 是一款 Windows 本地文件检索与磁盘整理工具。用本机索引快速定位文件，再对照工作目录和备份、核对重复副本，或查看 AI 应用的会话与缓存。

<table width="100%">
<tr><td>
<p><strong>🚀 1.1.0 更新</strong></p>
<ul>
<li><strong><a href="#da-ai-space">AI 空间</a></strong>：列出本机识别到的 AI Agent，可逐个查看它们的会话、缓存和配置。</li>
<li><strong><a href="#da-background">后台管理</a></strong>：看清哪些程序还在运行、哪些会随登录启动，并调整有权限的第三方服务的启动方式。</li>
</ul>
</td></tr>
</table>

## 用法示例与实测

**关键词和通配符。** 记得名字的一部分，就输入 `物料明细` 或 `report`，不必加 `*`；只记得后缀，就用 `*.xlsx` 匹配文件名。关键词和通配符都能继续加目录、日期或大小条件，需要时再用 `content:` 查符合条件的文件正文。

**把一句话变成可复用的查询。** 在「对照与收藏」写下「最近 7 天 大于 10 MB 的图片」，DiskAtlas 会生成搜索指令，可以直接运行，也可以复制后修改。查完还可以对照两次结果，看看哪些路径出现了、哪些不再命中。

**按时间找回最近修改的文件。** 下面这条查询只列出过去七天改过的 XLSX 和 ODS，最近修改的排在最前面。

```text
ext:xlsx,ods date:7d sort:-modified
```

**524.8 万条索引实测。** 从合成 NTFS 文件表记录建新索引并写盘，中位数 **2.06 秒**。索引就绪后，普通关键词 `report` 首次 **53.2 ms**、预热后 **14.8 ms**；通配符 `*.xlsx` **70.9 ms**，上面的类型、日期与排序组合 **22.7 ms**（均为预热后中位数）。

<sub>Windows 11 · Core i7‑13620H · 3 次新建索引，每种查询 36 次预热后计时。不含从真实卷读取原始记录、文档正文读取或界面绘制；查询遍历全部合成记录，最多返回 2,000 条。</sub>

<p align="center">
  <a href="docs/images/02-search-detail.png"><img src="docs/images/02-search-detail.png" width="980" alt="文件检索按修改时间列出近七天的表格，选中一行后右侧显示文件详情"></a>
  <br><sub>截图来自 Windows 实机运行，使用演示文件。状态栏数值仅供参考，点图可放大。</sub>
</p>

**从结果继续。** 图中第一项是 `东区 · 物料明细.xlsx`。选中一行，按 <kbd>空格</kbd> 预览，按 <kbd>Ctrl</kbd> + <kbd>Enter</kbd> 在资源管理器里定位。在查询末尾加上 `content:到货日期`，就能在这批命中的表格里搜正文，不用扫描所有文件的内容。

<a name="da-start"></a>

## 快速开始

**运行环境：** Windows 10 / 11 x64。发行版是单文件 EXE，下载后直接运行，无需安装程序或另装 .NET。索引保存在本机，可按所选磁盘和目录建立。

1. **下载并运行 `DiskAtlas.exe`。** 打开 [GitHub Releases 的最新版本](../../releases/latest)，在 **Assets** 中选择 `DiskAtlas.exe`。如果拿到的是源码，请[构建单文件程序](#da-build)。
2. **决定是否授权。** 如果允许以管理员身份运行，DiskAtlas 优先读取所选 NTFS 卷的主文件表（MFT），可通过 USN 日志追踪变化。非 NTFS 卷使用目录扫描。不授权也能用，受限模式默认扫描用户目录和手动添加的目录。
3. **开始检索。** 首次索引在后台建立，以后启动会加载已存索引。按 <kbd>Ctrl</kbd> + <kbd>F</kbd> 聚焦搜索框，输入条件后按 <kbd>Enter</kbd> 或点「搜索」。

检索范围太大时，点「停止」再加条件。要多看几列，可以拖动导航栏或详情栏的分隔条。主窗口和「对照与收藏」在拖动边缘时会随宽度重新排版。弹窗、菜单和预览会跟随当前主题。

<p align="center">
  <a href="docs/images/01-search.png"><img src="docs/images/01-search.png" width="47%" alt="文件检索列表，按修改时间从新到旧排列近期表格"></a>
  <a href="docs/images/15-dark.png"><img src="docs/images/15-dark.png" width="47%" alt="深色主题下的文件检索主窗口"></a>
  <br><sub>文件检索 · 浅色与深色主题</sub>
</p>

<a name="da-compare"></a>

## 对照与收藏

在文件检索页点 **对照与收藏**，或在搜索框里按 <kbd>Ctrl</kbd> + <kbd>Shift</kbd> + <kbd>L</kbd>。左边写查询，右边对照路径，两边可以分开用。

<p align="center">
  <a href="docs/images/03-compare.png"><img src="docs/images/03-compare.png" width="980" alt="对照与收藏：左侧由中文条件生成图片检索指令，右侧对照旧备份和当前版的文件路径"></a>
</p>

### 把中文条件变成指令

选「自由输入」，把「查询内容」里的原查询换成下面任意一句。也可以先选「近期资料」「大型文件」或「今日图片」等模板，再补文件名。

| 输入 | 生成的搜索指令 |
| :--- | :--- |
| 昨天修改的 PDF | `date:yesterday ext:pdf` |
| 最近 7 天 大于 10 MB 的图片 | `date:7d size:>10MB kind:image` |

鼠标移到「搜索指令」上就会出现 **复制**，也可按 `Alt+C`。想马上查，点 **应用到搜索**，或在「查询内容」框按 `Ctrl+Enter`。这里只生成检索条件，不接受移动、删除指令。

### 核对备份和当前目录

在 **文件夹** 页，把 A 设为旧备份，B 设为当前版。点击「浏览」或粘贴完整路径，选两个不同且互不包含的本机目录。点 **开始对照** 后，DiskAtlas 才会逐层读取两个目录，按相对路径配对。这个过程不依赖已有索引，途中可取消。

| 点哪个筛选 | 图中的例子 |
| :--- | :--- |
| **仅 B** | 当前版独有 5 条路径，包括 `01 展厅定稿.md`。补备份时先看这里。 |
| **仅 A** | 旧备份独有 5 条路径，包括 `04 展厅初稿.md`。 |
| **共同** | 12 条相对路径两边都有。 |
| **变化** | 上述 12 条里有 2 条发生变化。例如 `02 布置说明.txt` 从 28 B 变为 40 B。 |

选中一行，点「复制 A 路径」或「复制 B 路径」拿到完整路径，也可以点「收藏此行」。

文件大小或修改时间不同，就会标为「变化」。同一路径一边是文件、另一边是目录，也算变化。对照不读取文件内容，也不单列空目录。要确认两份文件的内容是否一致，请看[重复候选](#da-cleanup)。

<details>
<summary>「仅 A」和「仅 B」显示横线时</summary>

对照不跟随符号链接、目录联接等重解析点。每侧最多检查 20,000 个文件、8,000 个目录，完整路径累计不超过 2,000,000 个字符。如果跳过了链接、遇到无权读取的子目录或超出上限，结果只列出已配对的项目。此时不能判断剩余文件只在一侧存在，可缩小到具体子目录再试。

</details>

### 对照两次搜索，或暂存几条路径

- **查询结果：** 先搜 `ext:pdf`，等结果出来，打开「对照与收藏 → 查询结果」，点「将 B 设为 A」。再搜 `ext:pdf date:7d`，回到同一页看「仅 A」。这里对照的是两次检索返回的完整路径，每次最多 2,000 条不同路径。少一条不表示磁盘上的文件被删了。
- **收集篮：** 从详情栏点「收集路径」，或在对照表里点「收藏此行」。本次会话最多收集 512 条路径。焦点在收集篮列表里时，`Ctrl+C` 复制全部，`Delete` 只移除选中条目，不改文件。退出程序后清空。
- **下次再查：** 右键结果选「保存这次查找…」，以后从「搜索洞察 → 已存查找」恢复。

<a name="da-examples"></a>

## 查询示例

空格连接的条件要同时满足。文件名里有空格，用双引号保留短语；用 `|` 表示名称二选一，`!` 排除不想看到的词。

| 记得的线索 | 输入到搜索框 |
| :--- | :--- |
| 文件名里有「报告」或「总结」 | <code>报告&#124;总结</code> |
| 有「年度 预算」这段文字，排除草稿 | `"年度 预算" !草稿` |
| 下载目录中大于 1 GB 的视频，大的排在前面 | `path:Downloads kind:video size:>1GB sort:-size` |
| 今天创建的图片，不看缓存目录 | `kind:image dc:today path!:Cache` |
| 指定目录的代码或笔记里出现过一句话 | `path:"D:\Work Notes" ext:cs,md content:"connection string"` |
| 打过「待读」标签的 PDF | `tag:待读 ext:pdf` |
| 同名且同大小的压缩包候选 | `ext:zip,7z dupe:` |

路径示例请换成本机目录。`path:` 按路径片段匹配。开启「中文增强检索」后，拼音首字母、简繁写法和部分英文词形也能补充命中。

要找刚下载的文件，打开 **近期文件**，选文件夹和时间段。默认按修改时间查，勾选「按创建时间」可以换个角度。知道路径却搜不到，先核对「设置 → 索引范围」和排除目录；结果为空时可点「诊断一个路径…」。

<p align="center">
  <a href="docs/images/04-recent.png"><img src="docs/images/04-recent.png" width="980" alt="近期文件页展示本周的文件，以及文件夹和时间筛选项"></a>
</p>

<details>
<summary><strong>更多条件：</strong>名称、路径、大小、日期、排序和历史状态</summary>

| 条件 | 示例与说明 |
| :--- | :--- |
| 名称模式 | `*.log`、`q?ick*`、`~instal`（按顺序匹配字符）、`regex:^Quick.*\.log$` |
| 严格匹配 | `case:on exact:README.md` 区分大小写；`sw:report` / `ew:.bak` 匹配开头 / 结尾 |
| 范围 | `type:folder`、`type:file`、`path:Docs;Notes`、`path!:Temp`、`ext:!tmp` |
| 大小与时间 | `size:1MB..100MB`、`date:yesterday`、`dm:week` 按修改时间，`dc:month` 按创建时间 |
| 名称与层级 | `len:8..20` 含扩展名；`depth:0` 表示卷根下的项目 |
| 属性和标签 | `attr:hidden`、`attr:cloud`、`tag:"项目 A"`。能否命中取决于属性是否已采集、隐藏项是否可见 |
| 候选与排序 | `dupe:name`、`dupe:size` 只看同名或同大小；`sort:relevance` 按相关度，`sort:-size` 按大小降序 |
| 回看索引 | `asof:-3d ext:docx` 根据保留的变更日志回推索引。只读，不能恢复当时的文档内容 |

</details>

<details>
<summary><strong>正文检索的格式与范围</strong></summary>

`content:` 需要先用 `ext:`、`path:` 或 `kind:` 等条件限定范围，不能与 `asof:`、`del:` 或 `move:` 同用。正文按需提取，不建全文索引。

- 文本、代码、日志等仅处理支持的扩展名，单文件不超过 2 MiB，最多读取开头 512 KiB。
- DOCX、XLSX、PPTX、ODT、ODS、ODP 等文件上限为 64 MiB，只提取指定 XML 部分。PDF 可按文件名查找，`content:` 不提取 PDF 正文或图片文字。
- 单次正文检索最多检查 20,000 个候选文件，另有 200 MiB 读取预算。看到「达到上限」或跳过提示时，加上目录、日期或扩展名再查。没有命中不代表所有文件都读过。

[查询解析规则](DiskAtlas/Core/Search/QueryParser.cs) · [Office 文本提取范围](DiskAtlas/Core/Search/OfficeText.cs)

</details>

<a name="da-cleanup"></a>

## 磁盘整理

### 查看空间分布

打开 **分类统计**，按文件类型、扩展名、文件夹、分区、大小或时间分组。把鼠标放到环形图上看明细，点击支持筛选的分类可直接查文件。统计过程中可点「取消统计」。索引里记录的大小合计与实际磁盘占用可能有差异。

在 **搜索洞察** 里，「空间增长」可以看最近新增的文件集中在哪些目录；「文件版本」「同名文件」可帮你核对不同位置的副本。这里的「结构对比」用的是索引记录。想直接读两个文件夹的现状，打开[对照与收藏](#da-compare)。

<p align="center">
  <a href="docs/images/07-stats.png"><img src="docs/images/07-stats.png" width="47%" alt="按文件类型统计的空间分布环形图和明细表"></a>
  <a href="docs/images/08-insights.png"><img src="docs/images/08-insights.png" width="47%" alt="同名文件按名称分组，列出所在路径"></a>
  <br><sub>分类统计 · 搜索洞察</sub>
</p>

### 按内容核对重复副本

`dupe:` 只按名称和大小找出候选。要核对内容，打开 **重复候选 → 扫描重复**，按需要调整最小文件大小（默认 ≥ 1 MB）。

| 比对方式 | 如何判断 | 如何处理 |
| :--- | :--- | :--- |
| **精确重复** | 先按大小分组，排除内容不同的候选；最终用完整文件的 SHA-256 核对重复项。 | 可优先保留最新修改或路径最短的文件。删除前会复核涉及的保留项与副本，内容变化或无法读取时停止本批删除。 |
| **近似图片** | 默认关闭。用画面指纹（dHash）比较，可选 500 或 2,000 张的比对上限。 | 缩略图、调色版也可能归为一组。逐张核对后再决定，不能当作内容相同。 |

> **切换分组不会清空勾选。**「删除选中副本」处理所有组中勾选的副本，建议保留项除外。确认前核对总数和路径。

### 按风险审阅清理建议

**清理建议** 会列出命中规则、风险等级和处理建议。可以按目录或风险等级筛选结果，先导出清单，再决定处理哪些缓存、日志或安装残留。受保护的系统目录会标为「禁止删除」。也可以单独查看项目占用、空文件夹、回收站或敏感文件线索。[查看内置规则](DiskAtlas/Resources/rules.default.json)

<p align="center">
  <a href="docs/images/05-duplicates.png"><img src="docs/images/05-duplicates.png" width="47%" alt="重复候选按内容相同的文件分组，并列出待核对的副本"></a>
  <a href="docs/images/06-cleanup.png"><img src="docs/images/06-cleanup.png" width="47%" alt="清理建议页按命中规则和风险等级列出候选文件"></a>
  <br><sub>重复候选 · 清理建议</sub>
</p>

<a name="da-utilities"></a>

## AI 空间与后台管理

<a name="da-ai-space"></a>

### AI 空间

**这里只列 AI Agent，不是普通程序清单。** 结合已安装程序、运行信息、文件索引和固定磁盘的有限补查，可辨认 WorkBuddy、OpenCode、TRAE、Gemini CLI、Qoder 等 AI Agent，并区分已找到程序、仅发现数据和待确认候选。每个应用首次统计完成后，切回来直接显示缓存，不会清空表格或再读盘；需要更新时点「重新扫描」。支持的明文会话仅在点击预览时读取，不读取凭据内容。未覆盖的布局可以手动指定目录，只读检查。

**拖动小灰条调整宽度。** 把鼠标移到「本机应用」与文件列表之间的灰色手柄，按住向左或向右拖。应用列表和右侧表格会在拖动中同步排版，不用等松手；拖动也不会触发重新扫描。

**清理建议 · 先看标记，再做决定。** 文件列表说明哪些可暂存、哪些需先阅读、哪些不宜处理。通过检查的文件移到暂存区后可原位恢复；**暂存不会释放空间**。只允许在再次确认后永久删除已暂存且通过复检的缓存，不对会话、数据库或凭据提供永久删除按钮。列表中的右键菜单可定位、复制路径或执行当前文件允许的操作。

<p align="center">
  <a href="docs/images/16-ai-storage.png"><img src="docs/images/16-ai-storage.png" width="900" alt="AI 空间完整窗口，包含主导航、AI Agent 列表、灰色分隔手柄和示例文件详情"></a>
  <br><sub>AI 空间：拖动中间的小灰条即可调整宽度。图中为示例数据。</sub>
</p>

<a name="da-background"></a>

### 后台管理

**区分正在运行和下次是否启动。** 可查看当前进程、没有可见主窗口的程序、登录项和 Windows 服务。能可靠匹配时显示主窗口或父进程状态；匹配不了就标作未知，而不是把后台进程当成失效进程。

**启动方式 · 登录项和服务各找各的入口。** 「Windows 登录启动项」控制应用是否在登录时自启，关闭后仍可手动打开。「Windows 服务」管理服务的自动、手动或禁用。只有通过校验且有权限的第三方服务能在软件内修改，并在本次会话中撤销；更改不会结束运行中的服务。右键菜单提供定位、详情和该项适用的设置入口。跨盘补查和后台定时刷新可在设置页分别关闭。

<p align="center">
  <a href="docs/images/17-background.png"><img src="docs/images/17-background.png" width="900" alt="后台管理：完整窗口，列表展示示例进程、启动来源和主窗口状态"></a>
  <br><sub>后台管理：完整窗口，列表展示示例进程、启动来源和主窗口状态</sub>
</p>

<a name="da-dialogs"></a>

## 窗口与主题

「对照与收藏」、任务表单、报告和确认窗口采用同一套标题栏、间距和按钮样式。内容较长时可滚动查看，确认和取消放在操作区末尾。需要 Windows 接管的界面（例如系统目录选择和管理员授权）保留系统样式。

<p align="center">
  <a href="docs/images/09-operation-dialog.png"><img src="docs/images/09-operation-dialog.png" width="440" alt="操作确认：先核对范围，再决定是否执行"></a>
  <a href="docs/images/10-tag-dialog.png"><img src="docs/images/10-tag-dialog.png" width="440" alt="标签编辑：输入和操作分区"></a>
</p>

<a name="da-keys"></a>

## 快捷键

单击悬浮球打开快捷检索，空框按修改时间从新到旧列出最多 30 个文件。开始输入后，查的是整个已建好的索引。其它页面在扫描时，只转动雷达，不改变悬浮检索的内容。双击悬浮球回主窗口。输入关键词后，用方向键选中结果，按 `Enter` 打开，`Ctrl+Enter` 定位，`Esc` 收起面板。隐藏悬浮球后也可以从侧栏打开快捷检索。

<p align="center">
  <a href="docs/images/13-quick-panel.png"><img src="docs/images/13-quick-panel.png" width="400" alt="悬浮球打开的快捷检索面板，列出匹配的表格文件"></a>
</p>

| 所在位置 | 按键或动作 | 作用 |
| :--- | :--- | :--- |
| 主窗口 | `Ctrl+F` / `Ctrl+K` · `Ctrl+,` | 聚焦搜索框 · 打开设置 |
| 主窗口 | `Ctrl+1` 至 `Ctrl+8` | 依次打开文件检索、近期文件、分类统计、清理建议、重复候选、搜索洞察、设置、运行日志 |
| 主窗口 | `Ctrl+9` · `Ctrl+0` | 打开 AI 空间 · 打开后台管理 |
| 主窗口 | `F5` · `Ctrl+Shift+R` | 刷新当前工具页或请求增量同步 · 重建索引 |
| 主窗口 | `Ctrl+Shift+B` · `Ctrl+Q` | 显示或隐藏悬浮球 · 退出程序 |
| 主窗口 | `F1` / `?` · `Esc` | 查看快捷键 · 逐层关闭浮层、清空输入或返回检索 |
| 搜索框 | `Ctrl+Shift+L` | 打开对照与收藏 |
| 对照与收藏 | `Alt+C` · `Ctrl+Enter` | 复制指令 · 在「查询内容」框直接应用 |
| 结果行 | `空格` · `Enter` · `Ctrl+Enter` | 预览 · 打开 · 在资源管理器中定位 |
| 结果行 | `Ctrl+C` · `Ctrl+Shift+C` | 复制完整路径 · 复制文件名 |
| 结果行 | `F2` · `Delete` | 重命名 · 请求删除 |
| 表头 | 单击 · `Ctrl` + 单击 · 右键 | 排序 · 添加次级排序 · 调整列 |
| 文件检索或近期文件 | `Ctrl+Shift+E` | 导出 CSV、TSV、纯路径文本、JSON 或 EFU |

<a name="da-storage"></a>

## 数据与恢复

通过 **设置 → 存储与数据管理 → 打开数据目录** 查看实际位置。默认是 `%LOCALAPPDATA%\DiskAtlas`，其中有索引 `index.daidx`、配置 `config.json` 和本地日志。查询、路径、删除清单和导出文件可能包含私人信息，分享前请检查。

- **更换位置：** 可迁移现有数据，或选择「重新检索」，只带走配置和规则，在新位置重建索引。更改在重启后生效。
- **便携存储：** 在程序旁放置 `portable.txt`，可写时使用同级 `data\`；也可设置 `QUICKFIND_PORTABLE=1`。可用的自定义数据目录优先。
- **恢复操作：** 普通删除会请求 Windows 移入回收站。可在 **运行日志** 查看「操作事务」，或在有清单时使用「从删除清单还原…」。网络位置、某些可移动介质或已清空的回收站可能无法恢复，清单不是备份。

<p align="center">
  <a href="docs/images/11-log.png"><img src="docs/images/11-log.png" width="980" alt="运行日志中的示例操作记录"></a>
</p>

<details>
<summary><strong>批量移动、删除与永久清理的边界</strong></summary>

搜索框中的 `move:` 和 `del:` 是操作指令，必须限定范围。输入查询不会直接改动文件。先点「预演」检查路径和数量，再决定是否点「执行…」。移动只支持同卷已存在的目标目录，不覆盖同名项；批量删除需要输入 `删除` 确认。

按天数永久清理回收站默认关闭。启用后只处理能确认删除时间且已超过门槛的项目，执行前会展示清单并要求输入 `永久删除`。**此操作不可撤销。**

</details>

### 性能与内存

启动时会读取并校验已有索引。建立索引、筛选或排序时，内存占用可能暂时上升。空闲并满足回收条件后，程序会清理已淘汰的结果和缓存，保留当前列表、选中项和滚动位置。Windows 显示的内存数值不一定跟着立刻下降。

<a name="da-build"></a>

## 从源码构建

在 Windows x64 上安装 .NET 8 SDK，然后在仓库根目录运行：

```powershell
.\build.ps1
```

脚本会还原依赖、编译 Release，并生成 `dist\DiskAtlas.exe`。这是一个自包含的 Windows x64 单文件程序，无需安装或单独安装 .NET。也可运行 `build.bat` 生成同一产物。

- **只编译，不打包：** `.\build.ps1 -SkipPublish`。
- **另存到其他目录：** `.\build.ps1 -Output .\out`，产物为 `out\DiskAtlas.exe`。

### 命令行自检与离线查询

```powershell
.\dist\DiskAtlas.exe --selftest
.\dist\DiskAtlas.exe --search "ext:pdf date:7d" -n 20
```

- **`--selftest`** 运行内置自检，报告保存为 `selftest.txt`。
- **`--search`** 查询已有的 `index.daidx`，不会新建索引。`-n` 指定最多返回多少条，默认 20 条，限制在 1–500 条；结果保存为 `search.txt`。

两条命令都不请求管理员权限。报告写入当前数据目录（默认 `%LOCALAPPDATA%\DiskAtlas`），再次运行会覆盖对应文件。
