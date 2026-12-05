using System.Text.Json;
using PixivArtworkSync.Core;

namespace PixivArtworkSync.Config;

/// <summary>
/// Settings.json 的加载入口。
/// 配置被视为“启动时读取、运行期只读”，因此不提供热更新接口；
/// 修改配置后重启程序生效。
/// </summary>
public sealed class SettingsService
{
    public const string FileName = "Settings.json";

    private readonly object _gate = new();
    private readonly AppSettings _settings;

    public string AppDir { get; }
    public string SettingsPath { get; }
    public string SaveBasePath { get; }
    public AppSettings Current { get { lock (_gate) return _settings; } }

    public SettingsService(string appDir)
    {
        AppDir = appDir;
        SettingsPath = Path.Combine(appDir, FileName);
        _settings = Load();

        // 生成的配置文件必须自带可用的默认值，否则用户无从下手。
        if (_settings.Cookie is null) _settings.Cookie = string.Empty;
        if (string.IsNullOrWhiteSpace(_settings.SaveBasePath))
            _settings.SaveBasePath = Path.Combine(appDir, "Pixiv");

        SaveBasePath = _settings.ResolveSaveBasePath(appDir);

        if (!File.Exists(SettingsPath)) Save();

        Directory.CreateDirectory(SaveBasePath);
        // updates 固定在程序根目录，与作品保存目录解耦。
        Directory.CreateDirectory(Path.Combine(AppDir, Constants.UpdatesDirName));
        Directory.CreateDirectory(Path.Combine(AppDir, "wwwroot"));
    }

    private AppSettings Load()
    {
        if (!File.Exists(SettingsPath)) return new AppSettings().Normalize();

        try
        {
            var text = File.ReadAllText(SettingsPath);
            var parsed = JsonSerializer.Deserialize<AppSettings>(text, JsonFile.ReadOptions);
            if (parsed is null) return new AppSettings().Normalize();
            return parsed.Normalize();
        }
        catch
        {
            // 配置损坏时保留原文件备份，避免直接覆盖用户内容。
            try { File.Copy(SettingsPath, SettingsPath + ".broken-" + DateTime.Now.ToString("yyyyMMddHHmmss"), true); } catch { }
            return new AppSettings().Normalize();
        }
    }

    /// <summary>仅用于首次生成默认配置文件。使用保留 null 的选项，保证字段齐全。</summary>
    private void Save()
    {
        lock (_gate)
        {
            JsonFile.Write(SettingsPath, _settings, JsonFile.SettingsOptions);
        }
    }
}

