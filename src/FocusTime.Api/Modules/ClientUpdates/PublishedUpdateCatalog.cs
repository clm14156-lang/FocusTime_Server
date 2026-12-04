using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Options;

namespace FocusTime.Api.Modules.ClientUpdates;

// PublishedVersions is an operator-maintained release registry, independent of COS object existence.
// Only a registered version with an intact RSA-PSS manifest can expand the file allowlist.
public sealed class PublishedUpdateCatalog(IOptionsMonitor<ClientUpdateOptions> options, IUpdateMetadataReader reader)
    : IDisposable
{
    private readonly MemoryCache cache = new(new MemoryCacheOptions { SizeLimit = 8 });
    private readonly SemaphoreSlim refresh = new(1, 1);

    public async Task<UpdateIndex> LatestAsync(CancellationToken token)
    {
        var settings = Current();
        var index = await CachedAsync("latest:" + Fingerprint(settings), settings, async () =>
        {
            var parsed = UpdateManifestValidator.ReadJson<UpdateIndex>(await reader.ReadAsync("latest.json", 16384, token));
            if (!UpdateManifestValidator.IsVersion(parsed.Version) ||
                parsed.Manifest != parsed.Version + "/manifest.json" || parsed.Signature != parsed.Version + "/manifest.sig" ||
                !Registered(settings, parsed.Version)) throw new InvalidDataException();
            return parsed;
        }, token);
        if (!Registered(Current(), index.Version)) throw UpdateStorage.NotFound();
        _ = await FilesAsync(settings, index.Version, token);
        if (!Registered(Current(), index.Version)) throw UpdateStorage.NotFound();
        return index;
    }

    public async Task DemandFileAsync(string download, CancellationToken token)
    {
        try { UpdateManifestValidator.ValidatePath(download); }
        catch (InvalidDataException) { throw UpdateStorage.InvalidRequest(); }
        var version = download.Split('/')[0];
        if (!UpdateManifestValidator.IsVersion(version)) throw UpdateStorage.InvalidRequest();
        var settings = Current();
        var files = await FilesAsync(settings, version, token);
        if (!files.Contains(download) || !Registered(Current(), version)) throw UpdateStorage.NotFound();
    }

    private Task<HashSet<string>> FilesAsync(ClientUpdateOptions settings, string version, CancellationToken token)
    {
        if (!Registered(settings, version)) throw UpdateStorage.NotFound();
        return CachedAsync("files:" + version + ":" + Fingerprint(settings), settings, async () =>
        {
            var bytes = await reader.ReadAsync(version + "/manifest.json", UpdateStorage.MaximumManifestBytes, token);
            var signature = await reader.ReadAsync(version + "/manifest.sig", 1024, token);
            return UpdateManifestValidator.Verify(bytes, signature, settings.PublicKeyPem, version);
        }, token);
    }

    private ClientUpdateOptions Current()
    {
        var settings = options.CurrentValue;
        if (!settings.Enabled || string.IsNullOrWhiteSpace(settings.PublicKeyPem) || settings.PublicKeyPem.Length > 16384 ||
            settings.PublishedVersions is not { Length: > 0 and <= 256 } ||
            settings.PublishedVersions.Any(v => !UpdateManifestValidator.IsVersion(v))) throw UpdateStorage.Unavailable();
        return settings;
    }

    private static bool Registered(ClientUpdateOptions settings, string version) =>
        settings.PublishedVersions.Contains(version, StringComparer.Ordinal);
    private static string Fingerprint(ClientUpdateOptions settings) => Convert.ToHexString(
        SHA256.HashData(Encoding.UTF8.GetBytes(settings.PublicKeyPem + "\n" + string.Join("\n", settings.PublishedVersions))));

    private async Task<T> CachedAsync<T>(string key, ClientUpdateOptions settings, Func<Task<T>> fetch, CancellationToken token)
        where T : class
    {
        if (cache.TryGetValue<T>(key, out var value)) return value!;
        await refresh.WaitAsync(token);
        try
        {
            if (cache.TryGetValue<T>(key, out value)) return value!;
            value = await fetch();
            cache.Set(key, value, new MemoryCacheEntryOptions
            {
                Size = 1, AbsoluteExpirationRelativeToNow = TimeSpan.FromSeconds(settings.MetadataCacheSeconds)
            });
            return value;
        }
        catch (Exception exception) when (exception is JsonException or InvalidDataException or
            CryptographicException or ArgumentException or OverflowException)
        {
            throw UpdateStorage.Unavailable();
        }
        finally { refresh.Release(); }
    }

    public void Dispose() { cache.Dispose(); refresh.Dispose(); }
}
