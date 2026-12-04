using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text;

namespace PixivArtworkSync.Web;

/// <summary>
/// 管理页会话。这里只负责登录成功后的短期会话令牌与登录限流。
/// </summary>
public sealed class AdminAuth
{
    public const string CookieName = "pas_admin";

    private readonly Config.SettingsService _settings;
    private readonly ConcurrentDictionary<string, DateTime> _sessions = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, (int Failures, DateTime LockedUntil)> _attempts = new(StringComparer.Ordinal);

    public AdminAuth(Config.SettingsService settings) => _settings = settings;

    public bool CheckPassword(string? password)
        => !string.IsNullOrEmpty(password)
           && string.Equals(password, _settings.Current.Web.AdminPassword, StringComparison.Ordinal);

    public bool IsLocked(string key)
        => _attempts.TryGetValue(key, out var state) && state.LockedUntil > DateTime.UtcNow;

    public void RegisterFailure(string key)
    {
        _attempts.AddOrUpdate(key,
            _ => (1, DateTime.MinValue),
            (_, old) =>
            {
                var failures = old.Failures + 1;
                // 5 次失败锁 5 分钟
                var locked = failures >= 5 ? DateTime.UtcNow.AddMinutes(5) : DateTime.MinValue;
                return (locked > DateTime.MinValue ? 0 : failures, locked);
            });
    }

    public void ResetFailures(string key) => _attempts.TryRemove(key, out _);

    public string CreateSession()
    {
        var token = Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(24));
        _sessions[token] = DateTime.UtcNow.AddMinutes(_settings.Current.Web.SessionMinutes);
        Prune();
        return token;
    }

    public bool Validate(string? token)
    {
        if (string.IsNullOrEmpty(token)) return false;
        if (!_sessions.TryGetValue(token, out var expires)) return false;
        if (expires < DateTime.UtcNow)
        {
            _sessions.TryRemove(token, out _);
            return false;
        }
        return true;
    }

    public void Revoke(string? token)
    {
        if (string.IsNullOrEmpty(token)) return;
        _sessions.TryRemove(token, out _);
    }

    private void Prune()
    {
        var now = DateTime.UtcNow;
        foreach (var kv in _sessions.Where(kv => kv.Value < now).ToArray())
            _sessions.TryRemove(kv.Key, out _);
    }

    public static string ConstantTimeEquals(string a, string b)
    {
        var ba = Encoding.UTF8.GetBytes(a);
        var bb = Encoding.UTF8.GetBytes(b);
        return CryptographicOperations.FixedTimeEquals(ba, bb) ? "1" : "0";
    }
}
