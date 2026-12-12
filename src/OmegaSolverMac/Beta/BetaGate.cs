using System.Globalization;
using System.Reflection;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace OmegaSolver.Beta;

public static class BetaGate
{
    public const string Version = "v5.1.0-beta-macos";
    public static string Badge => IsEnabled
        ? "OMEGASOLVER v5.1.0-BETA [PRIVATE MACOS BUILD]"
        : "OMEGASOLVER v5.1.0-BETA [MACOS]";

    private static readonly Assembly AppAssembly = typeof(BetaGate).Assembly;
    private static readonly string? BuildDateTicks = AppAssembly.GetCustomAttributes<AssemblyMetadataAttribute>()
        .SingleOrDefault(attribute => attribute.Key == "BetaBuildDateUtcTicks")?.Value;
    private static readonly HashSet<string> ValidHashes = LoadHashes();

    public static bool IsEnabled => BuildDateTicks is not null;

    private static DateTime ExpiryUtc => long.TryParse(BuildDateTicks, NumberStyles.None, CultureInfo.InvariantCulture, out var ticks)
        && ticks >= 0 && ticks <= DateTime.MaxValue.AddDays(-30).Ticks
        ? new DateTime(ticks, DateTimeKind.Utc).AddDays(30)
        : DateTime.MinValue;

    private static HashSet<string> LoadHashes()
    {
        var hashes = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (!IsEnabled) return hashes;

        using var stream = AppAssembly.GetManifestResourceStream("OmegaSolver.Beta.KeyHashes");
        if (stream is null) return hashes;
        using var reader = new StreamReader(stream);
        while (reader.ReadLine() is { } line)
        {
            var hash = line.Trim();
            if (hash.Length == 0) continue;
            if (hash.Length != 64 || !hash.All(Uri.IsHexDigit))
            {
                hashes.Clear();
                break;
            }
            hashes.Add(hash);
        }
        return hashes;
    }

    private sealed record Session(string KeyHash, string FirstRunUtc, string ExpiresUtc);

    public static bool IsExpired() => IsEnabled && DateTime.UtcNow >= ExpiryUtc;

    public static int DaysLeft() => Math.Max(0, (int)Math.Ceiling((ExpiryUtc - DateTime.UtcNow).TotalDays));

    public static string? Validate(string key)
    {
        if (string.IsNullOrWhiteSpace(key)) return null;
        var bytes = Encoding.UTF8.GetBytes(key.Trim().ToUpperInvariant());
        var hash = Convert.ToHexString(SHA256.HashData(bytes));
        return ValidHashes.Contains(hash) ? hash : null;
    }

    public static void SaveSession(string keyHash)
    {
        try
        {
            Core.MacPaths.EnsureDirs();
            var session = new Session(
                keyHash,
                DateTime.UtcNow.ToString("o"),
                ExpiryUtc.ToString("o"));
            File.WriteAllText(Core.MacPaths.BetaSessionPath,
                JsonSerializer.Serialize(session, new JsonSerializerOptions { WriteIndented = true }),
                new UTF8Encoding(false));
        }
        catch { }
    }

    public static bool HasValidSession()
    {
        try
        {
            if (!File.Exists(Core.MacPaths.BetaSessionPath)) return false;
            var session = JsonSerializer.Deserialize<Session>(File.ReadAllText(Core.MacPaths.BetaSessionPath));
            return session is not null && ValidHashes.Contains(session.KeyHash);
        }
        catch { return false; }
    }
}
