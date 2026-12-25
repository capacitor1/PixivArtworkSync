# PixivArtworkSync (PAS)

Pixiv 作者作品自动同步器。由 [FurinaPixivBatchDown (FPBD)](https://github.com/capacitor1/FurinaPixivBatchDown) 重写而来，
核心变化是**从「固定间隔全量轮询」改为「按作者智能排期」**，并提供本地 Web 面板与远程管理。

- .NET 10 / ASP.NET Core Minimal API
- 发布为 `win-x64` 单文件，依赖系统共享运行时
- 控制台默认静默，状态通过 Web 页面查看

## 下载

前往 [Releases](https://github.com/capacitor1/PixivArtworkSync/releases) 下载
`PixivArtworkSync-vX.Y.Z-win-x64.zip`，解压后直接运行 `PixivArtworkSync.exe`。
需要系统已安装 **.NET 10 运行时（Desktop 或 ASP.NET Core）**。

首次启动会在同目录生成 `Settings.json`，填写 `cookie` 与管理密码后重启即可。

---

## 目录结构

运行目录（默认即 exe 所在目录）：

```
PixivArtworkSync.exe
Settings.json            # 配置（首次启动自动生成）
Authors.json             # 作者列表
SyncDatabase.json        # 智能同步数据库（间隔、样本、活跃度、流量、小说哈希）
SyncState.json           # 运行状态（中断恢复、手动队列）
*.json.bak               # 上述三个文件的每日备份（启动时 + 每 24 小时）
updates/                 # 按天记录的作品更新清单
    {yyyy-MM-dd}.json    # 当天更新了哪些作品
    noveldb/             # 小说私有 CAS 存储（内容寻址，见下文）
logs/                    # 内部日志（按天）
wwwroot/                 # Web 前端
tools/migrate_authors.py # 作者列表迁移工具（不参与编译）
```

作品目录（`saveBasePath`，默认 `./Pixiv`）：

```
{作者名} [{userId}]/
    profile.json             # 全文件 SHA256 比对后写入
    list.json                # profile/all 原始结果
    avatar.png / bg.png
    Illusts/
        {id}_idx.json
        {id}_p0.jpg ...
        {id}_ugoira.json + {id}.zip
    Novels/
        {id}_idx.json
        {id}.txt
        {id}_cover.jpg
DownloadedIllusts.bytes      # 旧格式保持不变
DownloadedNovels.bytes       # 旧格式保持不变
```

---

## 快速开始

1. 把 `Settings.json` 放在 exe 同目录，至少填写：
   ```json
   {
     "cookie": "PHPSESSID=xxxxxxxx",
     "saveBasePath": "D:\\Files\\Pixiv",
     "web": { "adminPassword": "你的密码" }
   }
   ```
2. 启动程序。控制台无输出，用浏览器打开 `http://localhost:59002/pixiv/`。
3. 在 `/admin` 添加作者（粘贴用户 ID 或主页链接），设置优先级 0–10。
4. 首次启动会立即为所有作者排队补全历史，之后按智能间隔运行。

> 默认 `web.pathBase` 为 `/pixiv/`。改成 `"/"` 则直接访问 `http://localhost:59002/`。

---

## 智能同步

每位作者的**图片**与**小说**是两条独立通道，各自维护：

| 字段 | 含义 |
| --- | --- |
| `baseIntervalMs` | 由活跃度推导的基础间隔（不含优先级） |
| `intervalMs` | 实际间隔 = 基础间隔 × 优先级因子 |
| `nextDueAtMs` | 下一次到期时间（毫秒精度） |
| `activity` | EMA 平滑后的加权更新速率（件/天） |
| `staleCount` | 连续无更新的次数 |
| `samples` | 最近 64 次检查样本（重启后继续推算） |

### 计算方式

1. **初始值**：所有作者从 `illust.initialIntervalMs` 与 `novel.initialIntervalMs`（默认均为 2 天）开始。
   首轮同步只建立基线，不调整间隔，避免「补全整个历史库」被误判为高活跃。
2. **活跃度**：两次检查之间实际新增作品数 / 经过天数，用 EMA 平滑（`smoothing` 越大越灵敏）。
3. **作品量因子**：作品总数按对数刻度映射（1 件≈0.15，100 件≈1.0），
   作品多则允许更短间隔；作品极少且不更新的作者会逐步拉长到 `maxIntervalMs`。
4. **空转膨胀**：连续无新增时基础间隔按 `staleGrowth` 逐次膨胀，有新作品后立即重置。
5. **优先级**：`interval = base × (1 - priorityInfluence × priority/10)`。
   例如 `priorityInfluence=0.6` 时，10 级优先级的间隔是 0 级的 40%。
6. **小说内容变更**：除新增小说外，已有小说正文的 SHA256 变化也计入活跃度，
   权重为 `contentChangeWeight`（默认 2 倍）。点赞/收藏/浏览数等元数据变化不计入更新。

所有间隔单位均为**毫秒**，内部用 `double` 计算并存盘，避免整数截断漂移。
上下限、初始值、权重均可在 `Settings.json` 调整。

### 任务合并

`taskMergeWindowMs`（默认 600000，即 10 分钟）定义合并窗口：
当最早的任务到期时，会把该时刻之后 N 毫秒内即将到期的任务一并纳入本次运行，
避免「多个任务挨得很近但不同时」导致频繁启动、每次只跑一两个作者。
设为 0 表示关闭合并，恢复「到期即跑」。

### 404 自动清理

连续 `profile404Threshold`（默认 3）次访问作者 profile 返回 404 后，作者会从
`Authors.json` 与 `SyncDatabase.json` 中移除（本地已下载文件不删除）。

- 封禁/注销账号的 `profile/all` 仍可能返回 200，只有 `?full=1` 返回 404，
  因此两个接口的 404 都计入同一计数。
- 失败后的重试间隔由 `failureRetryMs`（默认 10 分钟）控制，与正常更新间隔无关，
  保证连续 3 次判定能在合理时间内完成。

---

## 配置文件

```json
{
  "cookie": "PHPSESSID=...",
  "saveBasePath": "D:\\Files\\Pixiv",
  "needAI": true,
  "authorListPath": "Authors.json",
  "apiRequestDelay": 1000,
  "init429Delay": 30000,
  "downloadConcurrency": 32,
  "profile404Threshold": 3,
  "failureRetryMs": 600000,
  "taskMergeWindowMs": 600000,
  "trafficHistoryHours": 72,
  "illust": {
    "initialIntervalMs": 172800000,
    "minIntervalMs": 21600000,
    "maxIntervalMs": 2592000000,
    "priorityInfluence": 0.6,
    "activityReferencePerDay": 2.0,
    "smoothing": 0.4,
    "staleGrowth": 0.35
  },
  "novel": {
    "enabled": true,
    "initialIntervalMs": 172800000,
    "minIntervalMs": 43200000,
    "maxIntervalMs": 2592000000,
    "priorityInfluence": 0.6,
    "activityReferencePerDay": 1.0,
    "contentChangeWeight": 2.0,
    "smoothing": 0.4,
    "staleGrowth": 0.35
  },
  "web": {
    "enabled": true,
    "host": "localhost",
    "port": 59002,
    "pathBase": "/pixiv/",
    "adminPassword": "changeme",
    "sessionMinutes": 240
  },
  "logging": { "enabled": true, "console": false, "retainDays": 30 }
}
```

---

## Web 页面

| 路径 | 说明 |
| --- | --- |
| `/` | 状态面板：运行状态、累计/本次统计、72 小时速度折线、60 秒实时吞吐、智能计划、最近日志 |
| `/artworks` | 作品时间轴，按天切换；详情 / 瀑布流两种视图；按图片/小说筛选 |
| `/artwork?kind=illust&id=123` | 单作品页：图片缩放拖动、小说阅读、小说封面、动图播放、原始 JSON |
| `/admin` | 管理员面板：登录、作者增删改、优先级、立即同步、分页/排序/搜索 |

### 管理页

- 作者名**只由作者本人决定**：添加时无需填写，首次同步从 profile 自动填入，改名后自动更新。
- 作者列表每页 20 位，可一键展开全部。
- 支持按名称、ID、下次更新时间、优先级排序；再次点击同一按钮切换正/倒序。
- 支持按作者名或用户 ID 搜索。

### 作品页

- R18 判定：`xRestrict == 1`；R18G：`xRestrict == 2` 或标签命中 `r-18g / guro / ryona`。
  R18 点击遮罩即可显示，R18G 需要额外确认。
- 「显示所有」按钮可一键解除当前页的 **R-18** 遮罩；R18G 仍需逐条确认。
- 「图片 / 小说」筛选默认同时开启，可任意组合；筛选状态不持久化，刷新后恢复。
- 图片与小说封面共用同一查看器：拖拽平移、滚轮缩放、双击复位、键盘缩放/关闭。
- 原始 JSON 默认展开显示，不提供折叠/展开交互。
- 动图（ugoira）：后端只保存原始 zip 与 metadata，前端在浏览器内解压并按帧延时播放。
- 作品类型以 API 的 `illustType` 为准（0 插画 / 1 漫画 / 2 动图）。
- 作品页数据只来自 `updates/{date}.json`，访问时不扫描磁盘上的作品 JSON。

### aiType 语义

Pixiv 的 `aiType` 有三种取值，**只有 2 才是 AI 作品**：

| 值 | 含义 |
| --- | --- |
| `0` | 历史作品回填，作者未作标注。既不是「AI」，也不是「已确认非 AI」 |
| `1` | 作者明确标注为**非 AI** |
| `2` | 作者明确标注为 **AI 生成** |

`needAI = false` 时只跳过 `aiType == 2`。旧实现用 `aiType > 0` 判断，会把
「明确标注为非 AI」的作品误当成 AI 一并过滤掉，现已修正。

`updates` 同时记录原始值与判定结果：`aiType`（原值）与 `isAi`（等价于 `aiType == 2`）。
- 登录成功后使用 HttpOnly Cookie 保存短期会话令牌。

### 智能计划图

- 每位作者一条泳道，时间轴覆盖**过去 14 天 + 未来 14 天**，「今天」红线居中。
- 超过 20 位作者时分页；可点「显示所有」一次展开全部，再点折叠回分页。
- **描点而非估算长度**：每个任务时刻画成一个小方块。
  - 图片 = 蓝色，小说 = 绿色，两者同时到期 = 青紫合成色。
  - 过去 14 天的点来自 `SyncDatabase.json` 中真实执行过的任务记录（半透明）。
  - 未来 14 天的点按 `nextDueAtMs` 与当前间隔推算（实心）。
- 时间轴区域可用鼠标滚轮横向平移，作者列固定不动，不显示滚动条。
- 点击作者名弹出作者资料浮窗（头像、背景、简介、作品统计），
  数据来自公开接口 `GET /pixiv/api/authors?userId={userId}`，不需要管理员权限。

### 速度图

- 后端按分钟累计增量字节，历史覆盖**最近 72 小时**。
- 前端把数据压到画布像素宽度后绘制折线，保留每组峰值。
- 交互：滚轮缩放（10 分钟～72 小时）、拖拽平移、悬停十字线与浮窗、双击复位。
- 页面实时速度取最近 **2 秒**的滑动窗口，不做 60 秒平均。
- 实时吞吐折线保留最近 **30** 个采样点（约 60 秒）。

---

## HTTP API

所有接口统一使用查询参数传递标识，不在路径中携带 kind / workId / userId。
实时状态、流量、日志、更新日期只走 WebSocket，不提供 REST 版本。

| 接口 | 说明 |
| --- | --- |
| `GET /pixiv/api/artworks?date=YYYY-MM-DD` | 某天的作品列表；缺省返回最近一天 |
| `GET /pixiv/api/artwork?kind=illust&id=123` | 作品详情 |
| `GET /pixiv/api/authors?userId=123` | 公开作者资料 |
| `GET /pixiv/api/file?p=相对路径` | 原图 / 原始 JSON / 动图 zip / 小说封面等本地文件 |
| `GET/HEAD /pixiv/api/download?kind=illust&id=123` | 整部作品 ZIP 下载 |
| `POST /pixiv/api/admin/login` | 管理员登录 |
| `POST /pixiv/api/admin/logout` | 管理员退出 |
| `GET /pixiv/api/admin/session` | 当前会话状态 |
| `GET/POST /pixiv/api/admin/authors` | 作者列表 / 添加作者 |
| `PATCH/DELETE /pixiv/api/admin/authors?userId=123` | 修改 / 删除作者 |
| `POST /pixiv/api/admin/run?userId=123&lane=illust` | 立即同步；省略 `userId` 时触发全局同步 |
| `GET /pixiv/api/admin/settings` | 只读运行配置 |

### 实时通道（WebSocket）

帧格式（全部小端序）：

```
[PktLength: UInt32][CmdId: UInt16][Codec: UInt8][Payload]
```

- `PktLength` 覆盖 `CmdId` 之后的全部字节（2 + 1 + payload）。
- `Codec`：`0` = 明文 JSON(UTF-8)，`1` = Deflate(raw) 压缩 JSON。
  浏览器 `DecompressionStream('deflate-raw')` 可用时才压缩，否则服务端发明文。
- 客户端请求体是纯二进制明文（例如日志请求就是一个 `UInt16` 的 take）。

| CmdId | 方向 | 说明 |
| --- | --- | --- |
| `0x0001/0x8001` | C→S / S→C | 请求 / 返回状态与计划页 |
| `0x0002/0x8002` | C→S / S→C | 请求 / 返回流量桶 |
| `0x0003/0x8003` | C→S / S→C | 请求 / 返回日志（首次 take 条，之后仅新增） |
| `0x0004/0x8004` | C→S / S→C | 请求 / 返回更新日期列表 |
| `0x0005/0x8005` | C→S / S→C | 心跳 |
| `0x0006/0x8006` | C→S / S→C | 握手（payload[0] 为能力位，bit0 = deflate） |
| `0x0007/0x8007` | C→S / S→C | 请求 / 返回轻量状态（实时速度等高频小字段，不含计划泳道） |

- 轻量状态每 0.5 秒推送一次（2 Hz），单帧只有几十字节。
- 完整状态（含计划泳道）每 1.5 秒检查一次，流量每 3 秒检查一次。
- 推送按**连接**做增量：只发送变化的字段、流量桶或新增日志。
- 没有任何变化时**完全不发送数据包**（连空 JSON 也不发）。
- 日志首次返回最近 N 条，之后只返回序号更大的新增条目；前端按序号去重并只保留最近 200 条。
- 计划泳道只在排期变化时重传。

WebSocket 由页面直接建立，页面切换/关闭时连接随之关闭，不做后台保活。

---

## 从 FPBD 迁移

迁移只处理一件事：**作者列表格式不同**。
FPBD 把作者 ID 存成无头部的二进制文件（小端 `uint32` 数组），
PAS 用 JSON 数组存储以便附加 `priority` 等字段。

配置文件不迁移（手动填写 `Settings.json` 即可），
已下载作品的 bytes 索引也不用改（PAS 直接复用旧格式）。

### 用法

```powershell
# 拖拽：把 .bytes 文件拖到脚本上即可
python tools\migrate_authors.py

# 命令行
python tools\migrate_authors.py "D:\OldFPBD\PixivUsersUpdateList.bytes"

# 指定输出位置
python tools\migrate_authors.py input.bytes -o "D:\PAS\Authors.json"

# 只预览
python tools\migrate_authors.py input.bytes --dry-run
```

脚本会：

1. 按小端 `uint32` 读取所有作者 ID；
2. 去掉 `0` 与重复项；
3. 按 ID 升序生成 `Authors.json`（`priority=0`、`enabled=true`）；
4. 输出到输入文件同目录，或 `-o` 指定位置。

不会读取 `Config.json`，不会改动 `DownloadedIllusts.bytes` / `DownloadedNovels.bytes`，
也不会触碰任何已下载文件。

---

## 构建与发布

```powershell
# 开发构建
dotnet build

# 单文件发布（win-x64，依赖系统运行时）
dotnet publish -c Release
# 产物在 bin\Release\net10.0\win-x64\publish\

# 可选：安装前端压缩依赖
npm install

# 一键发布 + 打包 GitHub Release
.\publish.ps1
# 跳过前端压缩
.\publish.ps1 -NoMinify
```

`publish.ps1` 会读取 csproj 版本号，发布到 `bin\Release\dist\PixivArtworkSync\`，
并生成 `bin\Release\dist\PixivArtworkSync-v{version}-win-x64.zip`。
压缩包结构与历史 GitHub Release 一致：顶层为 `PixivArtworkSync/`，包含
`PixivArtworkSync.exe`、`LICENSE`、`README.md`、`Settings.sample.json`、`tools/` 与 `wwwroot/`。

前端压缩使用项目本地、全局或 `node_modules/.bin` 中的 `esbuild` 与 `html-minifier-terser`：

- `esbuild` 压缩 JS、CSS 与页面内联模块脚本；
- `html-minifier-terser` 压缩 HTML 空白、注释与属性；
- 工具缺失时直接跳过并提示，**不会自动安装**；
- 压缩只作用于发布暂存目录，源码 `wwwroot/` 不会被覆盖。

### JSON 兼容性

作品 JSON（`profile.json` / `list.json` / `{id}_idx.json`）使用与 FPBD **逐字节一致**的序列化方式：

```csharp
new JsonSerializerOptions { WriteIndented = true }   // 默认转义器、无驼峰、无 BOM
```

这是刻意保留的：作品 JSON 用全文件 SHA256 判断是否需要归档备份，
任何序列化差异都会让未改动的文件被重复归档进 `.backup.zip`。
小说是否「更新」不看 JSON，而是看正文 TXT 的 SHA256。

### PAS 自身文件的格式

`Settings.json`、`Authors.json`、`SyncDatabase.json`、`SyncState.json`、`updates/{date}.json`
全部使用**单行紧凑 JSON**（`WriteIndented = false`），以节约空间。

它们不参与任何哈希比对，因此可以安全地改写格式；
作品目录内的 JSON（`profile.json` 等）必须保持上面的缩进格式。

### 落盘策略与备份

`Authors.json`、`SyncDatabase.json`、`SyncState.json` 只在**产生了新的实际工作**之后才写入，
且最多每 30 秒写一次：

- 下到新作品、同步排期发生变化、管理员增删改作者 —— 会触发落盘
- 心跳、运行进度更新 —— 只改内存，不写盘
- 空闲时完全不写盘

这样做的原因是：频繁重写会让文件在掉电时更容易处于「长度正确但内容为全 0」的不稳定状态。

同时程序会在**启动时**以及**此后每 24 小时**把这三个文件复制为同目录的 `.bak`：

```
Authors.json      → Authors.json.bak
SyncState.json    → SyncState.json.bak
SyncDatabase.json → SyncDatabase.json.bak
```

- 间隔固定为 24 小时，不可配置，默认启用
- 每次直接覆盖旧备份，只保留最近一份
- 备份通过「临时文件 + 原子替换」写入，避免产生半截 `.bak`

恢复方式：停止程序，把 `.bak` 复制回原文件名即可。

### 作品 ZIP 下载

作品页（详情视图与瀑布流）提供下载按钮，可把整部作品打包为 ZIP：

- **Store 模式**（不压缩），避免对大图做无意义的 CPU 压缩；
- **流式构建**：总长度预先算出，数据直接从磁盘写入响应，不落临时文件；
- **支持断点续传**：返回 `Accept-Ranges: bytes` 与 `Content-Length`，支持单段 `Range`。

| 类型 | 包含文件 |
| --- | --- |
| 图片 / 漫画 | `{id}_idx.json` + 全部 `{id}_p*.ext` |
| 动图 | `{id}_idx.json` + `{id}_ugoira.json` + 动画 zip |
| 小说 | `{id}_idx.json` + `{id}.txt` + `{id}_cover.jpg` |

接口：`GET /pixiv/api/download?kind={kind}&id={workId}`

### 小说体积统计

`updates/{date}.json` 中小说条目的 `bytes` 以正文长度为准（封面图不计入）。

### 小说 CAS 存储（updates/noveldb）

小说与插画的关键差异：插画的每一页是独立文件（`{id}_p0.png`…），历史条目天然
能看到历史文件；而小说的正文 `{id}.txt` 与封面 `{id}_cover.jpg` 是**原地覆盖**的，
同一天多次更新会覆盖同一路径，导致「打开旧的 updates 条目却看到最新正文」。

因此小说额外写一份内容寻址快照：

```
updates/noveldb/
  ab/cd/abcd1234...ef        # 文件名 = 内容的 SHA256，前 2/2 位作两级目录
```

- `updates/{date}.json` 里只记录引用：`textUrl` / `jsonUrl` / `coverUrl` / `diffUrl`，
  形如 `cas://<sha256>`；
- 归档目录（`Pixiv/{作者}/Novels/`）**仍然按原逻辑原地覆盖**，保持「本地文件是最新版」
  的语义，两者互不影响；
- 内容相同则只存一份（幂等）；写入是原子的，并发安全；
- 内容类型由文件头嗅探，不需要额外元数据。

读取接口：`GET /api/noveldb?p={sha256}`

- 参数同时接受裸哈希与 `cas://<sha256>`；非法哈希返回 400，不存在返回 404；
- 正文（文本）、原始 JSON、封面（图片）、DIFF 都走这一个接口，靠嗅探决定 MIME。

### 小说行级 DIFF

正文发生变化时（`changed = true` 且存在上一版），用 Myers 差异算法按行比较，
结果作为独立 blob 存入 CAS，引用写进 `diffUrl`。

- 只保留变更附近 ±3 行的上下文，相距 6 行内的相邻改动合并成一个 hunk；
- 输出 GitHub 风格的 `@@ -旧起,旧行数 +新起,新行数 @@`；
- 20000 行文本、3 处修改约 6ms；完全无关的长文本超过编辑距离上限时退化为整体替换；
- **DIFF 只存 CAS，不写回归档目录**。

前端在「变更的小说」详情页提供「最新 / DIFF」切换：最新显示完整正文，DIFF 用红绿
行高亮展示变动，左侧同步显示新旧行号。
