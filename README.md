# PixivArtworkSync (PAS)

Pixiv 作者作品自动同步器。由 [FurinaPixivBatchDown (FPBD)](https://github.com/capacitor1/FurinaPixivBatchDown) 重写而来，
核心变化是**从"固定间隔全量轮询"改为"按作者智能排期"**，并新增本地 Web 面板与远程管理。

- .NET 10 / ASP.NET Core Minimal API
- 发布为 `win-x64` 单文件，依赖系统共享运行时
- 控制台默认静默，所有状态通过本地 Web 页面查看

## 下载

前往 [Releases](https://github.com/capacitor1/PixivArtworkSync/releases) 下载 `PixivArtworkSync-vX.Y.Z-win-x64.zip`，
解压后直接运行 `PixivArtworkSync.exe`。需要系统已安装 **.NET 10 运行时（Desktop 或 ASP.NET Core）**。

首次启动会在同目录生成 `Settings.json`，填写 `cookie` 与管理密码后重启即可。

---

## 目录结构

运行目录（默认即 exe 所在目录）：

```
PixivArtworkSync.exe
Settings.json            # 配置（首次启动自动生成）
Authors.json             # 作者列表（JSON 数组，支持 priority）
SyncDatabase.json        # 智能同步数据库（间隔、样本、活跃度、小说哈希）
SyncState.json           # 运行状态（中断恢复、手动队列）
logs/                    # 内部日志（按天，控制台不输出）
wwwroot/                 # Web 前端（随程序发布）
tools/migrate_authors.py # 作者列表迁移：bytes → Authors.json（不参与编译）
favicon.ico
```

作品目录（`saveBasePath`，默认 `./Pixiv`）：

```
{作者名} [{userId}]/
    profile.json             # 与 FPBD 完全一致的写入方式（全文件 SHA256 比对）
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
updates/
    2026-12-03.json          # 当天实时更新的作品清单（作品页唯一数据源）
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
4. 首次启动会立即为所有作者排一次队（补全历史），之后按智能间隔运行。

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

1. **初始值**：所有作者从 `illust.initialIntervalMs`（默认 2 天）与
   `novel.initialIntervalMs`（默认 2 天）开始。首轮同步只建立基线，不调整间隔——
   避免"补全整个历史库"被误判成超高产。
2. **活跃度**：以两次检查之间实际新增作品数 / 经过天数计算观测速率，用 EMA 平滑
   （`smoothing` 越大越灵敏）。
3. **作品量因子**：作品总数按对数刻度映射（1 件≈0.15，100 件≈1.0），
   作品多的作者允许更短间隔，作品极少且不更新的作者会逐步拉长到 `maxIntervalMs`。
4. **空转膨胀**：连续无新增时基础间隔按 `staleGrowth` 逐次膨胀，一旦有新作品立刻重置。
5. **优先级**：`interval = base × (1 - priorityInfluence × priority/10)`。
   例如 `priorityInfluence=0.6` 时，10 级优先级的间隔是 0 级的 40%。
6. **小说内容变更**：除新增小说外，已有小说 `content` 的 SHA256 变化也计入活跃度，
   权重为 `contentChangeWeight`（默认 2 倍）。变更有独立记录，作品页会标记"内容更新"。
   点赞/收藏/浏览数等元数据变化不计入更新。

所有间隔单位都是**毫秒**，内部用 `double` 计算并存盘，避免整数截断漂移。
上下限、初始值、权重全部可在 `Settings.json` 调整。

### 404 自动清理

连续 `profile404Threshold`（默认 3）次访问作者 profile 返回 404 后，作者会从
`Authors.json` 与 `SyncDatabase.json` 中移除（本地已下载文件不删除）。

两点实现细节：

- 封禁/注销账号的 `profile/all` 仍是 200，只有 `?full=1` 返回 404，
  因此两个接口的 404 都会计入同一个计数。
- 失败后的重试间隔由 `failureRetryMs`（默认 10 分钟）控制，与正常更新间隔无关，
  保证连续 3 次判定能在约半小时内完成，而不是被拉长到数十天。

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
| `/` | 状态面板：空闲/同步/下载、累计与本次统计、72 小时速度折线、前后各 14 天智能计划、最近日志 |
| `/artworks` | 作品时间轴，按天翻页；详情 / 瀑布流两种视图；可按图片/小说筛选；预览图直接读本地原图 |
| `/artwork?kind=illust&id=123` | 单作品页，仿 Pixiv 风格；图片可缩放拖动，小说提供纯文本阅读 |
| `/admin` | 管理员面板：密码登录、作者增删改、优先级调整、立即同步 |

`Authors.json` 中的作者名**只由作者本人决定**：添加作者时不需要填写名字，
同步首次拉取 profile 后自动填入，作者改名后下一次成功同步会自动更新。
管理页不提供手动改名入口，避免“管理员自定义名”与“作者真实改名”冲突。

计划图里点击作者名会弹出**作者资料浮窗**（头像、背景、简介、作品统计），
数据来自公开接口 `GET /pixiv/api/authors/{userId}`，不需要管理员权限，
不会跳转到管理页。

- R18 判定：`xRestrict == 1`；R18G：`xRestrict == 2` 或标签命中 `r-18g/guro/ryona`。
  R18 点击遮罩显示，R18G 需要额外一次确认弹窗。
- 作品页提供「显示所有」按钮：确认后一键解除本页 **R-18** 遮罩，R-18G 仍需逐条确认。
- 作品页顶部的「图片 / 小说」按钮用于按类别筛选：默认两者都开启，
  可切换为仅图片、仅小说、都显示或都不显示（都不显示时为空白页，属预期行为）。
  该筛选状态不持久化。
  该状态不持久化，刷新或重新进入页面即失效。
- 动图（ugoira）：后端只保存原始 zip 与 metadata；前端在浏览器内解压 zip，
  按 metadata 的帧顺序与延时逐帧播放，无需服务端转码。
- 作品类型以 API 的 `illustType` 为准（0 插画 / 1 漫画 / 2 动图），
  不再用 URL 特征猜测。
- 作品页数据只来自 `updates/{date}.json`，访问时不扫描磁盘上的作品 JSON。
- 登录成功后使用 HttpOnly Cookie 保存短期会话令牌。

### 实时通道（WebSocket）

状态、流量、日志、更新日期这类高频数据**只走 WebSocket**，不提供 REST 版本；
REST 仅保留资源型接口（作品列表、作品详情、本地图片/JSON、管理操作）。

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
| `0x0003/0x8003` | C→S / S→C | 请求 / 返回日志（payload = take） |
| `0x0004/0x8004` | C→S / S→C | 请求 / 返回更新日期列表 |
| `0x0005/0x8005` | C→S / S→C | 心跳 |
| `0x0006/0x8006` | C→S / S→C | 握手（payload[0] 为能力位，bit0 = deflate） |

服务端每 1.5 秒推送一次状态，每 4.5 秒推送一次流量。

### 连接复用

前端是多页结构，但 WebSocket 建在 **SharedWorker**（`assets/ws-worker.js`）里：
页面切换或刷新时连接不重建，最后一个页面离开后额外保活 30 秒覆盖切页空档。
浏览器不支持时会自动回退为页内直连。

### 智能计划图

- 每位作者一条泳道，时间轴覆盖**过去 14 天 + 未来 14 天**，“今天”红线居中。
- 超过 20 位作者时分页；可点「显示所有」一次展开全部，再点折叠回分页。
- **描点而非估算长度**：每个任务时刻画成一个小方块。
  - 图片 = 蓝色，小说 = 绿色，两者同时到期 = 青紫合成色（合成一个点，不并排）。
  - **过去 14 天**的点来自 `SyncDatabase.json` 中真实执行过的任务记录（半透明）。
  - **未来 14 天**的点按 `NextDueAtMs` 与当前间隔推算（实心）。
- 时间轴区域可用鼠标滚轮横向平移，作者列固定不动，不显示滚动条。

### 速度图

后端按分钟累计增量字节数；前端把它压到画布像素宽度后绘制折线，
保留每组的峰值，兼顾长时段与高精度。历史覆盖**最近 72 小时**。

页面显示的实时速度是**瞬时值**（最近 1 秒的滑动窗口），不做 60 秒平均，
因此读数与实际吞吐一致，不会因空闲间隔被稀释。

交互（全部在前端完成）：

- **滚轮缩放**：10 分钟 ～ 72 小时，以鼠标位置为锚点，可对着某个时段持续放大；
- **拖拽平移**：按住左键左右拖动浏览历史，向右拖动回看更早的数据；
- **悬停**：竖线 + 数值浮窗，显示该时刻的时间与带宽；
- **双击复位**：回到最近 72 小时并贴紧最新数据；
- 卡片副标题实时显示当前窗口的绝对时间段（如 `23:20 – 01:55 · 2.6 小时`）。

---

## 相对 FPBD 的修复

| 问题 | 处理 |
| --- | --- |
| 图片断点续传用 ETag，但 Pixiv 不返回 ETag | 改用 `Last-Modified` + `Content-Range` 总长双重校验，不一致整份重下 |
| 下载用弃元 `_ =`，失败不可见、任务提前收尾 | 全部 `await`；分页并发但可等待、可捕获失败 |
| 固定间隔整体扫描，慢作者也被高频轮询 | 每作者每通道独立到期时间 |
| 小说必须手动开启，忘记就永不更新 | 小说纳入智能排期，默认开启 |
| 每次同步都重复请求被 AI 规则跳过的作品 | 记录到 `ignoredIllusts`，不再重复请求 |
| 作者目录名在小说先跑时可能错位 | 目录名统一由 profile 推导 |
| 统计信息刷屏控制台 | 控制台静默，改由 Web 读取内存统计 |
| 同步中途崩溃丢失进度 | `SyncState.json` + 心跳；未完成任务重启后优先补跑 |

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
```

发布目录会包含 `wwwroot/`、`favicon.ico`、`Settings.sample.json` 与 `tools/`。
`Program.cs` 以 exe 所在目录为工作目录与数据目录，可直接整体拷贝分发。

### JSON 兼容性

作品 JSON（`profile.json` / `list.json` / `{id}_idx.json`）使用与 FPBD **逐字节一致**的序列化方式：

```csharp
new JsonSerializerOptions { WriteIndented = true }   // 默认转义器、无驼峰、无 BOM
```

这是刻意保留的：作品 JSON 用全文件 SHA256 判断是否需要归档备份，
任何序列化差异都会让未改动的文件被重复归档进 `.backup.zip`。
（小说是否"更新"不看 JSON，而是看正文 TXT 的 SHA256。）

### PAS 自身文件的格式

`Settings.json`、`Authors.json`、`SyncDatabase.json`、`SyncState.json`、`updates/{date}.json`
全部使用**单行紧凑 JSON**（`WriteIndented = false`），以节约空间。

它们不参与任何哈希比对，因此可以安全地改写格式；
而作品目录内的 JSON（`profile.json` 等）必须保持上面的缩进格式。





### 任务合并

单个任务到期后如果立刻运行，很容易出现“多次启动、每次只处理一两个作者”的碎片化情况，
因为多数任务的到期时间挨得很近但并不同时。

`taskMergeWindowMs`（默认 600000，即 10 分钟）定义了合并窗口：
当有任务到期时，会顺带把该时刻之后 N 毫秒内即将到期的任务一并纳入本次运行。
设为 0 表示关闭合并，恢复“到期即跑”。

### 作品 ZIP 下载

作品页（详情视图与瀑布流）提供下载按钮，可把整部作品打包为 ZIP：

- **Store 模式**（不压缩），避免对大图做无意义的 CPU 压缩；
- **流式构建**：总长度在读取文件头时预先算出，数据直接从磁盘写入响应，不落任何临时文件；
- **支持断点续传**：返回 `Accept-Ranges: bytes` 与 `Content-Length`，支持单段 `Range` 请求，
  浏览器可显示进度、中断后可续传。

打包内容：

| 类型 | 包含文件 |
| --- | --- |
| 图片 / 漫画 | `{id}_idx.json` + 全部 `{id}_p*.ext` |
| 动图 | `{id}_idx.json` + `{id}_ugoira.json` + 动画 zip |
| 小说 | `{id}_idx.json` + `{id}.txt` + `{id}_cover.jpg` |

接口：`GET /pixiv/api/download/{kind}/{workId}`

### 小说体积统计

`updates/{date}.json` 中小说条目的 `bytes` 以正文 TXT 的文件长度为准（封面图不计入）。


