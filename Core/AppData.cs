using System.Text.Json;
using PixivArtworkSync.Config;
using PixivArtworkSync.Model;

namespace PixivArtworkSync.Core;

/// <summary>
/// 所有持久化数据的唯一入口。任何修改都通过这里完成并立即（或去抖后）落盘，
/// 保证“每次 sync 结束 / 每次 admin 修改后”文件都是最新的。
///
/// 并发策略：DatabaseLock 保护 SyncDatabase 的所有读写；Web 侧只拿到深拷贝。
/// </summary>
public sealed class AppData
{
    private readonly object _gate = new();
    private readonly SettingsService _settings;

    private List<AuthorEntry> _authors;
    private SyncDatabase _db;
    private SyncState _state;

    private readonly Dictionary<string, DailyUpdateFile> _dailyCache = new(StringComparer.Ordinal);
    private readonly Dictionary<string, DaySummary> _daySummaries = new(StringComparer.Ordinal);
    private readonly Dictionary<string, DailyUpdateItem> _workIndex = new(StringComparer.OrdinalIgnoreCase);
    private readonly HashSet<string> _dirtyDays = new(StringComparer.Ordinal);

    /// <summary>
    /// 自上次落盘以来是否产生了需要持久化的新工作。
    ///
    /// 只有真正完成了下载/同步/管理操作才会置位，由调度器定期检查并落盘。
    /// 空闲时这个标记一直是 false，因此不会反复重写三个 json 文件。
    /// </summary>
    private bool _databaseDirty;
    private bool _stateDirty;

    /// <summary>自上次落盘以来是否有新的实际工作。</summary>
    public bool HasPendingWork
    {
        get { lock (_gate) return _databaseDirty || _stateDirty || _dirtyDays.Count > 0; }
    }

    /// <summary>标记数据库已发生需要持久化的变更（由同步流程调用）。</summary>
    public void MarkDatabaseDirty()
    {
        lock (_gate) _databaseDirty = true;
    }

    /// <summary>保护 SyncDatabase / Authors / SyncState 的可变对象。</summary>
    public object DatabaseLock { get; } = new();

    public string SaveBasePath => _settings.SaveBasePath;
    public string AuthorsPath { get; }
    public string DatabasePath { get; }
    public string StatePath { get; }
    /// <summary>updates 目录固定位于程序根目录，与作品保存目录解耦。</summary>
    public string UpdatesDir => Path.Combine(_settings.AppDir, Constants.UpdatesDirName);
    public string IllustsIndexPath => Path.Combine(SaveBasePath, Constants.DownloadedIllustsFileName);
    public string NovelsIndexPath => Path.Combine(SaveBasePath, Constants.DownloadedNovelsFileName);

    /// <summary>
    /// 小说私有数据库（updates/noveldb）：按 SHA256 内容寻址。
    /// 归档目录的 txt / json / cover 仍是「原地覆盖」，但那只是给本地文件用的；
    /// updates 页面读的是 CAS，因此历史条目永远指向当时的内容。
    /// </summary>
    public CasStore NovelCas { get; }

    public AppData(SettingsService settings)
    {
        _settings = settings;
        AuthorsPath = settings.Current.ResolveAuthorListPath(settings.AppDir);
        DatabasePath = Path.Combine(settings.AppDir, Constants.SyncDatabaseFileName);
        StatePath = Path.Combine(settings.AppDir, Constants.SyncStateFileName);

        Directory.CreateDirectory(UpdatesDir);

        NovelCas = new CasStore(Path.Combine(UpdatesDir, Constants.NovelDbDirName));
        NovelCas.EnsureReady();

        _authors = JsonFile.Read<List<AuthorEntry>>(AuthorsPath) ?? [];
        _db = JsonFile.Read<SyncDatabase>(DatabasePath) ?? new SyncDatabase();
        _state = JsonFile.Read<SyncState>(StatePath) ?? new SyncState();

        NormalizeLoaded();
        LoadUpdateIndex();
    }

    private void NormalizeLoaded()
    {
        // 作者去重 + 稳定排序
        var seen = new HashSet<uint>();
        var cleaned = new List<AuthorEntry>(_authors.Count);
        foreach (var a in _authors)
        {
            if (a.UserId == 0 || !seen.Add(a.UserId)) continue;
            a.Priority = Math.Clamp(a.Priority, 0, 10);
            cleaned.Add(a);
        }
        _authors = [.. cleaned.OrderBy(a => a.UserId)];

        _db ??= new SyncDatabase();
        _db.Authors ??= [];
        _db.Traffic ??= new TrafficHistory();
        _db.Traffic.Minutes ??= [];
        _db.Traffic.Hours ??= [];

        // 清理孤立记录
        var validIds = _authors.Select(a => a.UserId).ToHashSet();
        foreach (var id in _db.Authors.Keys.Where(id => !validIds.Contains(id)).ToArray())
        {
            _db.Authors.Remove(id);
        }

        _state.Interrupted ??= [];
        _state.ManualQueue ??= [];
    }

    /// <summary>启动时一次性建立“作品 → 更新条目”索引与按天汇总，访问页面时不再扫描磁盘。</summary>
    private void LoadUpdateIndex()
    {
        if (!Directory.Exists(UpdatesDir)) return;

        var files = Directory.EnumerateFiles(UpdatesDir, "*.json")
            .Select(f => (Path: f, Name: Path.GetFileNameWithoutExtension(f)))
            .Where(x => x.Name.Length == 10)
            .OrderByDescending(x => x.Name, StringComparer.Ordinal)
            .Take(400)
            .ToList();

        foreach (var (path, name) in files)
        {
            var file = JsonFile.Read<DailyUpdateFile>(path);
            if (file is null) continue;

            _dailyCache[name] = file;
            _daySummaries[name] = Summarize(name, file);
            foreach (var item in file.Items)
            {
                var key = $"{item.Kind}:{item.WorkId}";
                // 同一作品可能出现在多天的文件里：索引指向最新那条。
                if (_workIndex.TryGetValue(key, out var existing)
                    && existing.DownloadedAtMs >= item.DownloadedAtMs)
                {
                    continue;
                }

                _workIndex[key] = item;
            }
        }
    }

    private static DaySummary Summarize(string date, DailyUpdateFile file) => new(
        date,
        file.Items.Count,
        file.Items.Count(i => i.Kind != Constants.KindNovel),
        file.Items.Count(i => i.Kind == Constants.KindNovel),
        file.Items.Sum(i => i.Bytes));

    // ---------------------------------------------------------------- authors

    public List<AuthorEntry> SnapshotAuthors()
    {
        lock (_gate) return [.. _authors.Select(Clone)];
    }

    public AuthorEntry? GetAuthor(uint userId)
    {
        lock (_gate)
        {
            var a = _authors.FirstOrDefault(x => x.UserId == userId);
            return a is null ? null : Clone(a);
        }
    }

    public bool AddAuthor(AuthorEntry entry)
    {
        lock (_gate)
        {
            if (_authors.Any(a => a.UserId == entry.UserId)) return false;
            entry.Priority = Math.Clamp(entry.Priority, 0, 10);
            if (entry.AddedAtMs == 0) entry.AddedAtMs = Scheduler.Now;
            _authors.Add(entry);
            _authors.Sort((x, y) => x.UserId.CompareTo(y.UserId));
            PersistAuthorsLocked();
        }

        lock (DatabaseLock)
        {
            if (!_db.Authors.ContainsKey(entry.UserId))
            {
                _db.Authors[entry.UserId] = new AuthorSyncState
                {
                    UserId = entry.UserId,
                    Name = entry.Name,
                    Priority = entry.Priority,
                };
            }
            PersistDatabaseLocked();
        }

        return true;
    }

    public bool RemoveAuthor(uint userId)
    {
        bool removed;
        lock (_gate)
        {
            removed = _authors.RemoveAll(a => a.UserId == userId) > 0;
            if (!removed) return false;
            _state.ManualQueue.RemoveAll(t => t.UserId == userId);
            _state.Interrupted.RemoveAll(t => t.UserId == userId);
            if (_state.Current?.UserId == userId) _state.Current.UserId = null;
            PersistAuthorsLocked();
            PersistStateLocked();
        }

        // 数据库使用独立锁，且必须在 _gate 之外获取，避免与 ReadDatabase 形成锁序反转。
        lock (DatabaseLock)
        {
            _db.Authors.Remove(userId);
            PersistDatabaseLocked();
        }

        return true;
    }

    /// <summary>
    /// 修改作者的管理属性（优先级/启用/小说开关/备注）。
    /// <para>
    /// 注意：<see cref="AuthorEntry.Name"/> 不在此处修改。作者名只由作者本人决定，
    /// 唯一写入点是同步流程（从 profile 读取）。这样避免了“管理员自定名”与
    /// “作者真实改名”无法区分的冲突。
    /// </para>
    /// </summary>
    public bool UpdateAuthor(uint userId, Action<AuthorEntry> mutate)
    {
        AuthorEntry? updated;
        lock (_gate)
        {
            var entry = _authors.FirstOrDefault(a => a.UserId == userId);
            if (entry is null) return false;

            mutate(entry);
            entry.Priority = Math.Clamp(entry.Priority, 0, 10);
            PersistAuthorsLocked();
            updated = Clone(entry);
        }

        lock (DatabaseLock)
        {
            if (_db.Authors.TryGetValue(userId, out var state))
            {
                state.Priority = updated.Priority;
            }
        }

        return true;
    }

    /// <summary>
    /// 由同步流程调用：用作者 profile 中的真实名字覆盖本地记录。
    /// 这是作者名唯一的写入路径。
    /// </summary>
    public void SetAuthorName(uint userId, string? name)
    {
        if (string.IsNullOrWhiteSpace(name)) return;

        lock (_gate)
        {
            var entry = _authors.FirstOrDefault(a => a.UserId == userId);
            if (entry is null) return;
            if (entry.Name == name) return;

            entry.Name = name;
            PersistAuthorsLocked();
        }
    }

    // ---------------------------------------------------------------- sync state

    public SyncState SnapshotState()
    {
        lock (_gate)
        {
            return new SyncState
            {
                Version = _state.Version,
                LastRunId = _state.LastRunId,
                LastHeartbeatAtMs = _state.LastHeartbeatAtMs,
                LastCleanShutdown = _state.LastCleanShutdown,
                Current = _state.Current,
                Interrupted = [.. _state.Interrupted],
                ManualQueue = [.. _state.ManualQueue],
                DownloadedIllustsCount = _state.DownloadedIllustsCount,
                DownloadedNovelsCount = _state.DownloadedNovelsCount,
            };
        }
    }

    public void BeginRun(string runId)
    {
        lock (_gate)
        {
            _state.Current = new CurrentRun
            {
                RunId = runId,
                StartedAtMs = Scheduler.Now,
                Phase = "starting",
            };
            _state.LastRunId = runId;
            _state.LastCleanShutdown = false;
            _state.LastHeartbeatAtMs = Scheduler.Now;
            _stateDirty = true;
        }
    }

    public void UpdateRun(Action<CurrentRun> mutate)
    {
        lock (_gate)
        {
            if (_state.Current is null) return;
            mutate(_state.Current);
            _state.LastHeartbeatAtMs = Scheduler.Now;
            // 只改内存。进度类信息不参与崩溃恢复，由调用方在真正完成工作时统一落盘。
        }
    }

    /// <summary>
    /// 心跳。只更新内存中的时间戳，不落盘。
    ///
    /// 崩溃恢复只依赖 <see cref="SyncState.Interrupted"/> 列表与
    /// <see cref="SyncState.LastCleanShutdown"/>，心跳时间不参与任何决策，
    /// 因此没有必要为它反复重写 SyncState.json —— 空闲时每 30 秒写一次盘
    /// 只会增加掉电时数据损坏的概率。
    /// </summary>
    public void Heartbeat()
    {
        lock (_gate)
        {
            _state.LastHeartbeatAtMs = Scheduler.Now;
        }
    }

    public void EndRun(bool clean = true)
    {
        lock (_gate)
        {
            _state.Current = null;
            _state.LastCleanShutdown = clean;
            _state.LastHeartbeatAtMs = Scheduler.Now;
            _stateDirty = true;
        }
    }

    public void SetIndexCounts(int illusts, int novels)
    {
        lock (_gate)
        {
            if (_state.DownloadedIllustsCount == illusts && _state.DownloadedNovelsCount == novels) return;
            _state.DownloadedIllustsCount = illusts;
            _state.DownloadedNovelsCount = novels;
            _stateDirty = true;
        }
    }

    public void EnqueueManual(uint userId, string lane)
    {
        lock (_gate)
        {
            if (_state.ManualQueue.Any(t => t.UserId == userId && t.Lane == lane)) return;
            _state.ManualQueue.Add(new ManualTask { UserId = userId, Lane = lane, RequestedAtMs = Scheduler.Now });

            // 手动任务必须立即落盘：用户可能随即关闭程序，重启后要能恢复这次请求。
            PersistStateLocked();
            _stateDirty = false;
        }
    }

    public void RemoveManualTasks(HashSet<(uint UserId, string Lane)> handled)
    {
        lock (_gate)
        {
            if (_state.ManualQueue.RemoveAll(t => handled.Contains((t.UserId, t.Lane))) > 0)
            {
                PersistStateLocked();
                _stateDirty = false;
            }
        }
    }

    public List<ManualTask> PeekManualQueue()
    {
        lock (_gate) return [.. _state.ManualQueue];
    }

    public void ClearInterrupted()
    {
        lock (_gate)
        {
            if (_state.Interrupted.Count == 0) return;
            _state.Interrupted.Clear();

            // 中断列表参与重启恢复，变更后立即落盘。
            PersistStateLocked();
            _stateDirty = false;
        }
    }

    public void MarkInterrupted(IEnumerable<(uint UserId, string Lane)> pending)
    {
        lock (_gate)
        {
            _state.Interrupted = [.. pending.Select(p => new InterruptedTask
            {
                UserId = p.UserId,
                Lane = p.Lane,
                DueAtMs = Scheduler.Now,
            })];

            // 中断列表参与重启恢复，变更后立即落盘。
            PersistStateLocked();
            _stateDirty = false;
        }
    }

    // ---------------------------------------------------------------- database

    /// <summary>返回 SyncDatabase 的深拷贝，供 Web 序列化使用（避免与同步线程并发）。</summary>
    public SyncDatabase SnapshotDatabase()
    {
        lock (DatabaseLock)
        {
            return CloneDatabase(_db);
        }
    }

    public T ReadDatabase<T>(Func<SyncDatabase, T> read)
    {
        lock (DatabaseLock) return read(_db);
    }

    /// <summary>只复制调度状态，不复制流量桶，供计划图等高频读取使用。</summary>
    public Dictionary<uint, AuthorSyncState> SnapshotSyncStates()
    {
        lock (DatabaseLock)
        {
            var copy = new Dictionary<uint, AuthorSyncState>(_db.Authors.Count);
            foreach (var (id, state) in _db.Authors) copy[id] = CloneState(state);
            return copy;
        }
    }

    public AuthorSyncState GetOrCreateSyncState(uint userId)
    {
        lock (DatabaseLock)
        {
            if (!_db.Authors.TryGetValue(userId, out var state))
            {
                state = new AuthorSyncState { UserId = userId };
                _db.Authors[userId] = state;
            }
            return state;
        }
    }

    /// <summary>数据库里是否仍存在该作者的调度状态。</summary>
    public bool ContainsState(uint userId)
    {
        lock (DatabaseLock) return _db.Authors.ContainsKey(userId);
    }

    /// <summary>在锁内读取某作者的调度状态。</summary>
    public T ReadState<T>(uint userId, Func<AuthorSyncState, T> read)
    {
        lock (DatabaseLock)
        {
            if (!_db.Authors.TryGetValue(userId, out var state))
            {
                state = new AuthorSyncState { UserId = userId };
                _db.Authors[userId] = state;
            }
            return read(state);
        }
    }

    public void PersistDatabase()
    {
        lock (DatabaseLock)
        {
            PersistDatabaseLocked();
        }

        lock (_gate) _databaseDirty = false;
    }

    public void PersistAll()
    {
        lock (_gate)
        {
            PersistAuthorsLocked();
            PersistStateLocked();
            _stateDirty = false;
        }
        lock (DatabaseLock)
        {
            PersistDatabaseLocked();
        }
        FlushDaily();

        lock (_gate) _databaseDirty = false;
    }

    // ---------------------------------------------------------------- daily updates

    /// <summary>记录作品更新（按天合并）。写入内存后由 FlushDaily 去抖落盘。</summary>
    public void RecordDailyUpdate(DailyUpdateItem item)
    {
        lock (_gate)
        {
            var key = FileNameHelper.DateFileName(DateTime.Now);
            if (!_dailyCache.TryGetValue(key, out var file))
            {
                file = new DailyUpdateFile { Date = key };
                _dailyCache[key] = file;
            }

            var existing = file.Items.FirstOrDefault(i => i.WorkId == item.WorkId && i.Kind == item.Kind);
            if (existing is not null) file.Items.Remove(existing);

            if (item.DownloadedAtMs == 0) item.DownloadedAtMs = Scheduler.Now;
            file.Items.Add(item);
            file.Items.Sort((a, b) => a.DownloadedAtMs.CompareTo(b.DownloadedAtMs));
            file.UpdatedAtMs = Scheduler.Now;

            _workIndex[$"{item.Kind}:{item.WorkId}"] = item;
            _daySummaries[key] = Summarize(key, file);
            _dirtyDays.Add(key);

            // 真正下到了新作品：标记为产生了待持久化的工作。
            _databaseDirty = true;
        }
    }

    /// <summary>把待写日期文件落盘（最多每 1.5 秒由调度器调用一次）。</summary>
    public void FlushDaily()
    {
        string[] dirty;
        lock (_gate)
        {
            if (_dirtyDays.Count == 0) return;
            dirty = [.. _dirtyDays];
            _dirtyDays.Clear();
        }

        foreach (var day in dirty)
        {
            DailyUpdateFile? file;
            lock (_gate) _dailyCache.TryGetValue(day, out file);
            if (file is null) continue;
            JsonFile.Write(DailyUpdatePath(day), file);
        }
    }

    public DailyUpdateFile? ReadDailyUpdate(string date)
    {
        lock (_gate)
        {
            if (_dailyCache.TryGetValue(date, out var cached)) return cached;
            var file = JsonFile.Read<DailyUpdateFile>(DailyUpdatePath(date));
            if (file is null) return null;
            _dailyCache[date] = file;
            _daySummaries[date] = Summarize(date, file);
            foreach (var item in file.Items) _workIndex[$"{item.Kind}:{item.WorkId}"] = item;
            return file;
        }
    }

    /// <summary>内存索引查找，不访问磁盘。</summary>
    public DailyUpdateItem? FindWork(string kind, string workId)
    {
        lock (_gate)
        {
            return _workIndex.TryGetValue($"{kind}:{workId}", out var item) ? item : null;
        }
    }

    public List<DaySummary> ListDaySummaries(int take = 180)
    {
        lock (_gate)
        {
            return [.. _daySummaries.Values
                .OrderByDescending(s => s.Date, StringComparer.Ordinal)
                .Take(take)];
        }
    }

    public string DailyUpdatePath(string date) => Path.Combine(UpdatesDir, date + ".json");

    // ---------------------------------------------------------------- internals

    /// <summary>
    /// 三个核心 json 的备份文件路径（与源文件同目录，追加 .bak）。
    /// </summary>
    public IReadOnlyList<(string Source, string Backup)> BackupTargets =>
    [
        (AuthorsPath, AuthorsPath + BackupSuffix),
        (StatePath, StatePath + BackupSuffix),
        (DatabasePath, DatabasePath + BackupSuffix),
    ];

    /// <summary>备份文件后缀。</summary>
    public const string BackupSuffix = ".bak";

    /// <summary>
    /// 把 Authors / SyncState / SyncDatabase 复制到旁边的 .bak 文件。
    ///
    /// 备份前先做一次完整落盘，确保 .bak 反映的是最新内容。
    /// 源文件不存在时跳过（尚未产生过该文件）。
    /// </summary>
    public void BackupCoreFiles()
    {
        PersistAll();

        foreach (var (source, backup) in BackupTargets)
        {
            try
            {
                if (!File.Exists(source)) continue;

                // 先写临时文件再替换，避免备份过程本身产生半截 .bak。
                var temp = backup + ".tmp";
                File.Copy(source, temp, overwrite: true);
                File.Move(temp, backup, overwrite: true);
            }
            catch
            {
                // 备份失败不应影响主流程。
            }
        }
    }

    private void PersistAuthorsLocked()
    {
        JsonFile.Write(AuthorsPath, _authors);
    }

    private void PersistDatabaseLocked()
    {
        _db.UpdatedAtMs = Scheduler.Now;
        JsonFile.Write(DatabasePath, _db);
    }

    private void PersistStateLocked()
    {
        JsonFile.Write(StatePath, _state);
    }

    private static AuthorEntry Clone(AuthorEntry a) => new()
    {
        UserId = a.UserId,
        Name = a.Name,
        Priority = a.Priority,
        Enabled = a.Enabled,
        NovelsEnabled = a.NovelsEnabled,
        AddedAtMs = a.AddedAtMs,
        Note = a.Note,
    };

    private static SyncDatabase CloneDatabase(SyncDatabase src)
    {
        var copy = new SyncDatabase
        {
            Version = src.Version,
            UpdatedAtMs = src.UpdatedAtMs,
            Authors = new Dictionary<uint, AuthorSyncState>(src.Authors.Count),
            Traffic = new TrafficHistory
            {
                Minutes = [.. src.Traffic.Minutes.Select(CloneBucket)],
                Hours = [.. src.Traffic.Hours.Select(CloneBucket)],
            },
        };

        foreach (var (id, state) in src.Authors) copy.Authors[id] = CloneState(state);

        return copy;
    }

    private static AuthorSyncState CloneState(AuthorSyncState state) => new()
    {
        UserId = state.UserId,
        Name = state.Name,
        Priority = state.Priority,
        Profile404Count = state.Profile404Count,
        LastProfileOkAtMs = state.LastProfileOkAtMs,
        Illust = CloneLane(state.Illust),
        Novel = CloneLane(state.Novel),
        IgnoredIllusts = [.. state.IgnoredIllusts],
        NovelHashes = new Dictionary<string, string>(state.NovelHashes),
        History = [.. state.History.Select(h => new TaskRecord
        {
            AtMs = h.AtMs,
            Lanes = [.. h.Lanes],
        })],
    };

    private static LaneState CloneLane(LaneState l) => new()
    {
        BaseIntervalMs = l.BaseIntervalMs,
        IntervalMs = l.IntervalMs,
        NextDueAtMs = l.NextDueAtMs,
        LastRunAtMs = l.LastRunAtMs,
        LastActivityAtMs = l.LastActivityAtMs,
        Activity = l.Activity,
        StaleCount = l.StaleCount,
        RunCount = l.RunCount,
        TotalWorks = l.TotalWorks,
        DownloadedWorks = l.DownloadedWorks,
        NewWorksTotal = l.NewWorksTotal,
        ContentChangesTotal = l.ContentChangesTotal,
        Samples = [.. l.Samples.Select(s => new ActivitySample
        {
            AtMs = s.AtMs,
            NewWorks = s.NewWorks,
            IntervalMs = s.IntervalMs,
        })],
    };

    private static TrafficBucket CloneBucket(TrafficBucket b) => new()
    {
        StartMs = b.StartMs,
        Bytes = b.Bytes,
        Files = b.Files,
        Works = b.Works,
    };
}

public sealed record DaySummary(string Date, int Count, int Illusts, int Novels, long Bytes);

