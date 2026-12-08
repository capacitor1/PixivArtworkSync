using System.Collections.Concurrent;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace PixivArtworkSync.Core;

/// <summary>
/// 线程安全的 JSON 文件读写，写入采用临时文件 + 原子替换，避免进程异常退出时产生半个文件。
/// </summary>
public static class JsonFile
{
    /// <summary>PAS 自身文件的读取选项（宽松解析，容忍注释与尾逗号）。</summary>
    public static readonly JsonSerializerOptions ReadOptions = new(JsonSerializerDefaults.Web)
    {
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        PropertyNameCaseInsensitive = true,
        ReadCommentHandling = JsonCommentHandling.Skip,
        AllowTrailingCommas = true,
    };

    /// <summary>
    /// PAS 自身文件（Settings/SyncDatabase/SyncState/Authors/updates）的写入选项。
    /// 使用单行紧凑格式以节约空间；这些文件不参与哈希比对。
    /// </summary>
    public static readonly JsonSerializerOptions Options = new(ReadOptions)
    {
        WriteIndented = false,
    };

    /// <summary>设置文件用：保留 null 字段，方便用户手动填写。</summary>
    public static readonly JsonSerializerOptions SettingsOptions = new(Options)
    {
        DefaultIgnoreCondition = JsonIgnoreCondition.Never,
    };

    /// <summary>
    /// 与 FPBD 完全一致的序列化选项：new JsonSerializerOptions { WriteIndented = true }。
    /// 必须逐字节一致，否则 profile.json / list.json / 作品 JSON 的全文件 SHA256 会变化，
    /// 导致每次同步都把未改动的文件当成“已更新”而重复归档。
    /// </summary>
    public static readonly JsonSerializerOptions PixivOptions = new() { WriteIndented = true };

    /// <summary>按 FPBD 的方式序列化：GetBytes(UTF8) → 字节，无 BOM，供全文件哈希比较。</summary>
    public static byte[] SerializePixivBytes<T>(T value)
        => Encoding.UTF8.GetBytes(JsonSerializer.Serialize(value, PixivOptions));

    /// <summary>
    /// 原子替换文件（temp → 目标）。
    ///
    /// Windows 上目标文件被其他进程短暂持有（杀毒软件扫描、编辑器打开、索引服务）时，
    /// File.Move 抛出的可能是 <see cref="UnauthorizedAccessException"/> 而不是 IOException，
    /// 甚至会抛 IOException("文件正被占用")。两者都要重试。
    /// 重试耗尽后仍失败则退化为“直接覆盖写目标文件”，避免因为第三方软件瞬时占用而中断同步。
    /// </summary>
    private static void ReplaceFile(string temp, string path)
    {
        // 第一轮：File.Move 快速重试，覆盖绝大多数杀毒/索引器的瞬时占用。
        if (TryMove(temp, path, attempts: 10, baseDelayMs: 20)) return;

        // 第二轮：File.Move 失败通常是目标文件被打开。改用覆盖写，
        // 大多数以 FileShare.Read 打开的句柄允许覆盖内容。给更长的退避时间。
        for (var attempt = 0; attempt < 15; attempt++)
        {
            try
            {
                File.Copy(temp, path, true);
                TryDelete(temp);
                return;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                if (attempt == 14) throw;
                Thread.Sleep(Math.Min(100 * (attempt + 1), 500));
            }
        }
    }

    private static bool TryMove(string temp, string path, int attempts, int baseDelayMs)
    {
        for (var attempt = 0; attempt < attempts; attempt++)
        {
            try
            {
                File.Move(temp, path, true);
                return true;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                if (attempt == attempts - 1) return false;
                Thread.Sleep(Math.Min(baseDelayMs * (attempt + 1), 200));
            }
        }

        return false;
    }

    private static void TryDelete(string path)
    {
        try { if (File.Exists(path)) File.Delete(path); } catch { }
    }

    /// <summary>原子写入字节（无 BOM），用于需要哈希一致性的 Pixiv 内容文件。</summary>
    public static void WriteBytes(string path, byte[] bytes)
    {
        var gate = GateFor(path);
        gate.Wait();
        try
        {
            var directory = Path.GetDirectoryName(path);
            if (!string.IsNullOrEmpty(directory)) Directory.CreateDirectory(directory);
            var temp = path + ".tmp";
            File.WriteAllBytes(temp, bytes);
            ReplaceFile(temp, path);
        }
        finally
        {
            gate.Release();
        }
    }

    private static readonly ConcurrentDictionary<string, SemaphoreSlim> Gates = new(StringComparer.OrdinalIgnoreCase);

    private static SemaphoreSlim GateFor(string path)
        => Gates.GetOrAdd(Path.GetFullPath(path), static _ => new SemaphoreSlim(1, 1));

    public static T? Read<T>(string path)
    {
        var gate = GateFor(path);
        gate.Wait();
        try
        {
            if (!File.Exists(path)) return default;
            var text = File.ReadAllText(path, Encoding.UTF8);
            if (string.IsNullOrWhiteSpace(text)) return default;
            return JsonSerializer.Deserialize<T>(text, ReadOptions);
        }
        finally
        {
            gate.Release();
        }
    }

    public static bool TryRead<T>(string path, out T? value, out Exception? error)
    {
        var gate = GateFor(path);
        gate.Wait();
        try
        {
            value = default;
            error = null;
            if (!File.Exists(path)) return false;
            var text = File.ReadAllText(path, Encoding.UTF8);
            if (string.IsNullOrWhiteSpace(text)) return false;
            value = JsonSerializer.Deserialize<T>(text, ReadOptions);
            return value is not null;
        }
        catch (Exception ex)
        {
            value = default;
            error = ex;
            return false;
        }
        finally
        {
            gate.Release();
        }
    }

    public static void Write<T>(string path, T value, JsonSerializerOptions? options = null)
    {
        var gate = GateFor(path);
        gate.Wait();
        try
        {
            var directory = Path.GetDirectoryName(path);
            if (!string.IsNullOrEmpty(directory)) Directory.CreateDirectory(directory);

            var json = JsonSerializer.Serialize(value, options ?? Options);
            var temp = path + ".tmp";
            File.WriteAllText(temp, json, new UTF8Encoding(false));

            ReplaceFile(temp, path);
        }
        finally
        {
            gate.Release();
        }
    }

    public static void WriteRaw(string path, string content)
    {
        var gate = GateFor(path);
        gate.Wait();
        try
        {
            var directory = Path.GetDirectoryName(path);
            if (!string.IsNullOrEmpty(directory)) Directory.CreateDirectory(directory);
            var temp = path + ".tmp";
            File.WriteAllText(temp, content, new UTF8Encoding(false));
            ReplaceFile(temp, path);
        }
        finally
        {
            gate.Release();
        }
    }
}

