using System.Security.Cryptography;
using System.Text;
using Microsoft.Extensions.Logging;

namespace LightRouter.Configuration;

public sealed record ApplyResult(bool Ok, IReadOnlyList<string> Errors, IReadOnlyList<string> Warnings, RouterConfig? Config)
{
    public static ApplyResult Fail(params string[] errors) => new(false, errors, Array.Empty<string>(), null);
}

public sealed record FirstRunCredentials(string? ClientKey, string? AdminPassword, bool CreatedConfig);

/// <summary>
/// Holds the single authoritative config snapshot. All changes are validated first and
/// swapped atomically, so an in-flight request keeps a consistent snapshot.
/// </summary>
public sealed class ConfigStore
{
    private readonly AppPaths _paths;
    private readonly SecretStore _secrets;
    private readonly ILogger<ConfigStore> _log;
    private readonly object _writeLock = new();

    private RouterConfig _current = RouterConfig.CreateDefault();
    private string _currentHash = "";
    private long _writeStamp;

    public ConfigStore(AppPaths paths, SecretStore secrets, ILogger<ConfigStore> log)
    {
        _paths = paths;
        _secrets = secrets;
        _log = log;
    }

    public RouterConfig Current => Volatile.Read(ref _current);

    /// <summary>Raised after a successful atomic apply (admin change, import, rollback or hot reload).</summary>
    public event Action<RouterConfig>? Changed;
    public event Action<string>? ReloadFailed;

    public FirstRunCredentials Initialize()
    {
        lock (_writeLock)
        {
            bool created = false;
            RouterConfig config;
            if (File.Exists(_paths.ConfigPath))
            {
                try
                {
                    config = LoadFile(_paths.ConfigPath);
                    var result = ConfigValidator.Validate(config);
                    if (!result.Ok)
                    {
                        _log.LogError("config.json is invalid: {Errors}", string.Join("; ", result.Errors));
                        config = TryBackup() ?? RouterConfig.CreateDefault();
                        ConfigValidator.Normalize(config);
                    }
                }
                catch (Exception ex)
                {
                    _log.LogError(ex, "config.json could not be parsed; trying backup.");
                    config = TryBackup() ?? RouterConfig.CreateDefault();
                    ConfigValidator.Normalize(config);
                }
            }
            else
            {
                config = RouterConfig.CreateDefault();
                ConfigValidator.Normalize(config);
                created = true;
            }

            var creds = EnsureTokensLocked(config);
            ConfigValidator.Normalize(config); // syncs the client-key list with the primary hash
            Volatile.Write(ref _current, config);
            if (created || !File.Exists(_paths.ConfigPath))
            {
                WriteLocked(config, backup: false);
            }
            _currentHash = HashFile(_paths.ConfigPath);
            return new FirstRunCredentials(creds.Client, creds.AdminPassword, created);
        }
    }

    public ApplyResult Apply(RouterConfig candidate, bool makeBackup = true, bool persist = true,
        bool preserveTokenHashes = true)
    {
        lock (_writeLock)
        {
            if (candidate is null) return ApplyResult.Fail("Configuration body is empty.");
            var result = ConfigValidator.Validate(candidate);
            if (!result.Ok)
                return new ApplyResult(false, result.Errors, result.Warnings, null);

            candidate.UpdatedAt = DateTimeOffset.UtcNow.ToString("o");

            // Local tokens can only be changed through RotateTokens, never through a config
            // import or a hand-edited file. This prevents accidental lockout.
            if (preserveTokenHashes)
            {
                candidate.Server.ClientKeySha256 = _current.Server.ClientKeySha256;
                candidate.Server.AdminPasswordHash = _current.Server.AdminPasswordHash;
                // The panel posts back a redacted config (no token hashes); the accepted
                // client-key list must survive that untouched. Key management and token
                // rotation opt out via preserveTokenHashes: false.
                candidate.Server.ClientKeys = (_current.Server.ClientKeys ?? new())
                    .Select(k => new ClientKeyRecord { Hash = k.Hash, Label = k.Label, CreatedAt = k.CreatedAt })
                    .ToList();
            }

            if (persist)
            {
                try { WriteLocked(candidate, makeBackup); }
                catch (Exception ex)
                {
                    _log.LogError(ex, "Failed to persist configuration.");
                    return ApplyResult.Fail("Could not write config.json: " + ex.Message);
                }
            }

            Volatile.Write(ref _current, candidate);
            _currentHash = HashFile(_paths.ConfigPath);
            _log.LogInformation("Configuration applied (mode={Mode}, profile={Profile}, connections={Count}).",
                candidate.Mode, candidate.ActiveProfile, candidate.Connections.Count);
            Changed?.Invoke(candidate);
            return new ApplyResult(true, Array.Empty<string>(), result.Warnings, candidate);
        }
    }

    public ApplyResult Rollback()
    {
        lock (_writeLock)
        {
            if (!File.Exists(_paths.BackupPath))
                return ApplyResult.Fail("No backup configuration exists yet.");
            RouterConfig backup;
            try
            {
                backup = LoadFile(_paths.BackupPath);
            }
            catch (Exception ex)
            {
                return ApplyResult.Fail("Backup is unreadable: " + ex.Message);
            }
            var result = ConfigValidator.Validate(backup);
            if (!result.Ok)
                return new ApplyResult(false, result.Errors, result.Warnings, null);

            // Keep the current file as the new backup so rollback is reversible.
            var previous = _current;
            try
            {
                File.Copy(_paths.ConfigPath, _paths.BackupPath, true);
                WriteLocked(backup, backup: false);
            }
            catch (Exception ex)
            {
                return ApplyResult.Fail("Rollback failed: " + ex.Message);
            }

            Volatile.Write(ref _current, backup);
            _currentHash = HashFile(_paths.ConfigPath);
            _log.LogInformation("Configuration rolled back (previous mode={Mode}).", previous.Mode);
            Changed?.Invoke(backup);
            return new ApplyResult(true, Array.Empty<string>(), result.Warnings, backup);
        }
    }

    /// <summary>Called by the background watcher. Applies externally edited config.json.</summary>
    public ApplyResult? ReloadFromDiskIfChanged()
    {
        lock (_writeLock)
        {
            if (!File.Exists(_paths.ConfigPath)) return null;
            var hash = HashFile(_paths.ConfigPath);
            if (hash == _currentHash) return null;

            RouterConfig candidate;
            try
            {
                candidate = LoadFile(_paths.ConfigPath);
            }
            catch (Exception ex)
            {
                _log.LogWarning(ex, "Hot reload: config.json parse failed; keeping the active configuration.");
                ReloadFailed?.Invoke("config.json parse failed: " + ex.Message);
                _currentHash = hash;
                return ApplyResult.Fail("parse failed: " + ex.Message);
            }

            var result = ConfigValidator.Validate(candidate);
            if (!result.Ok)
            {
                _log.LogWarning("Hot reload rejected: {Errors}", string.Join("; ", result.Errors));
                ReloadFailed?.Invoke("hot reload rejected: " + string.Join("; ", result.Errors));
                _currentHash = hash; // do not retry the same broken file every tick
                return new ApplyResult(false, result.Errors, result.Warnings, null);
            }

            candidate.UpdatedAt = DateTimeOffset.UtcNow.ToString("o");
            Volatile.Write(ref _current, candidate);
            _currentHash = hash;
            _log.LogInformation("Configuration hot-reloaded from disk.");
            Changed?.Invoke(candidate);
            return new ApplyResult(true, Array.Empty<string>(), result.Warnings, candidate);
        }
    }

    /// <summary>Config JSON without token hashes. Provider keys are never part of config.</summary>
    public RouterConfig ExportRedacted()
    {
        var clone = Current.Clone();
        clone.Server.ClientKeySha256 = "";
        clone.Server.AdminPasswordHash = "";
        if (clone.Server.ClientKeys is not null)
            foreach (var k in clone.Server.ClientKeys) k.Hash = "";
        return clone;
    }

    public (string? Client, string? AdminPassword) RotateTokens(bool rotateClient, bool rotateAdmin)
    {
        lock (_writeLock)
        {
            var config = Current.Clone();
            string? client = null, admin = null;
            if (rotateClient)
            {
                client = SecretStore.GenerateToken("lr-");
                _secrets.Set("system:client-key", client);
                // Rotation revokes the old primary key; Normalize re-adds the new one.
                var oldHash = config.Server.ClientKeySha256;
                config.Server.ClientKeys?.RemoveAll(k =>
                    string.Equals(k.Hash, oldHash, StringComparison.OrdinalIgnoreCase));
                config.Server.ClientKeySha256 = SecretStore.HashToken(client);
            }
            if (rotateAdmin)
            {
                // Simple admin password, not a long token.
                admin = SecretStore.GenerateToken("pass-");
                _secrets.Set("system:admin-password", admin);
                config.Server.AdminPasswordHash = SecretStore.HashToken(admin);
            }
            var result = Apply(config, makeBackup: true, persist: true, preserveTokenHashes: false);
            if (!result.Ok) return (null, null);
            return (client, admin);
        }
    }

    public string? GetClientKey() => _secrets.Get("system:client-key");
    public string? GetAdminPassword() => _secrets.Get("system:admin-password");
    public SecretStore Secrets => _secrets;

    private (string? Client, string? AdminPassword) EnsureTokensLocked(RouterConfig config)
    {
        string? client = null, admin = null;
        if (string.IsNullOrWhiteSpace(config.Server.ClientKeySha256))
        {
            client = _secrets.Get("system:client-key") ?? SecretStore.GenerateToken("lr-");
            _secrets.Set("system:client-key", client);
            config.Server.ClientKeySha256 = SecretStore.HashToken(client);
        }
        if (string.IsNullOrWhiteSpace(config.Server.AdminPasswordHash))
        {
            admin = _secrets.Get("system:admin-password") ?? SecretStore.GenerateToken("pass-");
            _secrets.Set("system:admin-password", admin);
            config.Server.AdminPasswordHash = SecretStore.HashToken(admin);
        }
        return (client, admin);
    }

    private RouterConfig? TryBackup()
    {
        try
        {
            if (!File.Exists(_paths.BackupPath)) return null;
            var cfg = LoadFile(_paths.BackupPath);
            return ConfigValidator.Validate(cfg).Ok ? cfg : null;
        }
        catch { return null; }
    }

    private static RouterConfig LoadFile(string path)
    {
        var bytes = File.ReadAllBytes(path);
        var cfg = JsonDefaults.FromJson<RouterConfig>(bytes);
        if (cfg is null) throw new InvalidDataException("Config deserialized to null.");
        cfg.Server ??= new ServerConfig();
        return cfg;
    }

    private void WriteLocked(RouterConfig config, bool backup)
    {
        var json = JsonDefaults.ToJson(config);
        var tmp = _paths.ConfigPath + ".tmp";

        if (backup && File.Exists(_paths.ConfigPath))
        {
            try { File.Copy(_paths.ConfigPath, _paths.BackupPath, true); }
            catch (Exception ex) { _log.LogWarning(ex, "Could not create config backup."); }
        }

        File.WriteAllText(tmp, json, new UTF8Encoding(false));
        File.Move(tmp, _paths.ConfigPath, true);
        _writeStamp = DateTime.UtcNow.Ticks;
    }

    private static string HashFile(string path)
    {
        try
        {
            return Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(path)));
        }
        catch { return ""; }
    }
}
