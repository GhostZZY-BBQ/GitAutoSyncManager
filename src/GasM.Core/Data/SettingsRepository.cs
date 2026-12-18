namespace GasM.Core.Data;

/// <summary>全局设置键值存储。</summary>
public sealed class SettingsRepository
{
    private readonly Database _db;

    internal SettingsRepository(Database db) => _db = db;

    public void Set(string key, string value) =>
        _db.Connection.Execute(
            "INSERT INTO settings(key,value) VALUES(?,?) ON CONFLICT(key) DO UPDATE SET value=excluded.value",
            key, value);

    public string? Get(string key) =>
        _db.Connection.Scalar("SELECT value FROM settings WHERE key=?", key) as string;

    public string Get(string key, string defaultValue) => Get(key) ?? defaultValue;

    public Dictionary<string, string> GetAll() =>
        _db.Connection.Query("SELECT key,value FROM settings")
            .ToDictionary(r => r.GetString("key") ?? "", r => r.GetString("value") ?? "");
}
