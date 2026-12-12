using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.Logging;

namespace LightRouter.Configuration;

/// <summary>
/// DPAPI (current user) protected secret vault. Stores provider API keys and the
/// generated local tokens. The config file only ever contains SHA-256 hashes.
/// </summary>
public sealed class SecretStore
{
    private static readonly byte[] Entropy = SHA256.HashData(Encoding.UTF8.GetBytes("LightRouter.Secrets.v1"));
    private static readonly byte[] Magic = Encoding.ASCII.GetBytes("LRSE1");

    private readonly AppPaths _paths;
    private readonly ILogger<SecretStore> _log;
    private readonly object _lock = new();
    private Dictionary<string, string> _map = new(StringComparer.OrdinalIgnoreCase);

    public SecretStore(AppPaths paths, ILogger<SecretStore> log)
    {
        _paths = paths;
        _log = log;
        Load();
    }

    private void Load()
    {
        try
        {
            if (!File.Exists(_paths.SecretsPath)) return;
            var raw = File.ReadAllBytes(_paths.SecretsPath);
            if (raw.Length < Magic.Length + 4 || !raw.AsSpan(0, Magic.Length).SequenceEqual(Magic))
                throw new InvalidDataException("Unrecognized secrets file format.");
            var len = BitConverter.ToInt32(raw, Magic.Length);
            if (len <= 0 || len > raw.Length - Magic.Length - 4)
                throw new InvalidDataException("Corrupted secrets file.");
            var protectedBytes = raw.AsSpan(Magic.Length + 4, len).ToArray();
            var plain = ProtectedData.Unprotect(protectedBytes, Entropy, DataProtectionScope.CurrentUser);
            var map = JsonSerializer.Deserialize<Dictionary<string, string>>(plain);
            if (map is not null)
                _map = new Dictionary<string, string>(map, StringComparer.OrdinalIgnoreCase);
        }
        catch (Exception ex)
        {
            _log.LogError(ex, "Failed to load secret vault; starting with an empty vault.");
            _map = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        }
    }

    public bool Has(string key)
    {
        lock (_lock) return _map.TryGetValue(key, out var v) && !string.IsNullOrEmpty(v);
    }

    public string? Get(string key)
    {
        lock (_lock) return _map.TryGetValue(key, out var v) && !string.IsNullOrEmpty(v) ? v : null;
    }

    public void Set(string key, string? value)
    {
        lock (_lock)
        {
            if (string.IsNullOrEmpty(value)) _map.Remove(key);
            else _map[key] = value;
            SaveLocked();
        }
    }

    private void SaveLocked()
    {
        var plain = JsonSerializer.SerializeToUtf8Bytes(_map);
        var encrypted = ProtectedData.Protect(plain, Entropy, DataProtectionScope.CurrentUser);
        var buffer = new byte[Magic.Length + 4 + encrypted.Length];
        Magic.CopyTo(buffer, 0);
        BitConverter.GetBytes(encrypted.Length).CopyTo(buffer, Magic.Length);
        encrypted.CopyTo(buffer, Magic.Length + 4);

        var tmp = _paths.SecretsPath + ".tmp";
        File.WriteAllBytes(tmp, buffer);
        File.Move(tmp, _paths.SecretsPath, true);
    }

    /// <summary>Verifies a token against a stored SHA-256 hex hash in constant time.</summary>
    public static bool VerifyHash(string? providedToken, string? expectedSha256Hex)
    {
        if (string.IsNullOrWhiteSpace(expectedSha256Hex)) return false;
        if (string.IsNullOrWhiteSpace(providedToken)) return false;
        var hash = SHA256.HashData(Encoding.UTF8.GetBytes(providedToken));
        byte[] expected;
        try { expected = Convert.FromHexString(expectedSha256Hex); }
        catch { return false; }
        return expected.Length == hash.Length && CryptographicOperations.FixedTimeEquals(hash, expected);
    }

    public static string HashToken(string token) =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(token))).ToLowerInvariant();

    public static string GenerateToken(string prefix) =>
        prefix + Convert.ToHexString(RandomNumberGenerator.GetBytes(24)).ToLowerInvariant();
}
