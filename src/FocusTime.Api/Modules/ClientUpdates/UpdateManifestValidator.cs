using System.Security.Cryptography;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace FocusTime.Api.Modules.ClientUpdates;

public static partial class UpdateManifestValidator
{
    public static bool IsVersion(string? value) => value is { Length: <= 50 } &&
        VersionPattern().IsMatch(value) && Version.TryParse(value, out _);

    public static void ValidatePath(string path)
    {
        if (string.IsNullOrEmpty(path) || path.Length > 220 || path.Contains('\\') || path.Contains(':') ||
            path.Any(c => c < 32 || "<>\"|?*%#".Contains(c))) throw new InvalidDataException();
        foreach (var part in path.Split('/'))
        {
            var stem = part.Split('.')[0].ToUpperInvariant();
            if (part.Length == 0 || part is "." or ".." || part.EndsWith('.') || part.EndsWith(' ') ||
                stem is "CON" or "PRN" or "AUX" or "NUL" ||
                (stem.Length == 4 && (stem.StartsWith("COM", StringComparison.Ordinal) ||
                    stem.StartsWith("LPT", StringComparison.Ordinal)) && stem[3] is >= '1' and <= '9'))
                throw new InvalidDataException();
        }
    }

    public static T ReadJson<T>(byte[] bytes)
    {
        using var document = JsonDocument.Parse(bytes);
        DemandUniqueProperties(document.RootElement);
        return JsonSerializer.Deserialize<T>(bytes, UpdateStorage.Json) ?? throw new InvalidDataException();
    }

    private static void DemandUniqueProperties(JsonElement element)
    {
        if (element.ValueKind == JsonValueKind.Object)
        {
            var names = new HashSet<string>(StringComparer.Ordinal);
            foreach (var property in element.EnumerateObject())
            {
                if (!names.Add(property.Name)) throw new InvalidDataException();
                DemandUniqueProperties(property.Value);
            }
        }
        else if (element.ValueKind == JsonValueKind.Array)
            foreach (var child in element.EnumerateArray()) DemandUniqueProperties(child);
    }

    public static HashSet<string> Verify(byte[] bytes, byte[] signature, string publicKeyPem, string version)
    {
        if (bytes.Length > UpdateStorage.MaximumManifestBytes || signature.Length > 1024)
            throw new InvalidDataException();
        using var rsa = RSA.Create();
        rsa.ImportFromPem(publicKeyPem);
        if (rsa.KeySize < 3072 || !rsa.VerifyData(bytes, signature, HashAlgorithmName.SHA256, RSASignaturePadding.Pss))
            throw new CryptographicException();
        var manifest = ReadJson<UpdateManifest>(bytes);
        if (manifest.SchemaVersion != 1 || manifest.Platform != "win-x64" || manifest.Version != version ||
            !IsVersion(manifest.Version) || !IsVersion(manifest.MinUpdaterVersion) ||
            manifest.Notes is null || manifest.Notes.Length > 16000 ||
            manifest.Files is not { Length: > 0 and <= 20000 }) throw new InvalidDataException();

        var paths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var downloads = new HashSet<string>(StringComparer.Ordinal) { version + "/manifest.json", version + "/manifest.sig" };
        long total = 0;
        foreach (var file in manifest.Files)
        {
            if (file is null || file.Component is not ("client" or "service")) throw new InvalidDataException();
            ValidatePath(file.Path);
            ValidateArtifact(file.Size, file.Sha256, file.Download);
            if (file.Download != $"{version}/files/{file.Component}/{file.Path}" ||
                !paths.Add(file.Component + "/" + file.Path) || !downloads.Add(file.Download))
                throw new InvalidDataException();
            total = checked(total + file.Size);
        }
        foreach (var path in paths)
        {
            var parent = path;
            while (parent.LastIndexOf('/') is var slash && slash >= 0)
            {
                parent = parent[..slash];
                if (paths.Contains(parent)) throw new InvalidDataException();
            }
        }
        if (total > 32L * 1024 * 1024 * 1024) throw new InvalidDataException();
        if (manifest.FullInstaller is { } installer)
        {
            ValidateArtifact(installer.Size, installer.Sha256, installer.Download);
            if (installer.Download != version + "/installer.exe" || !downloads.Add(installer.Download))
                throw new InvalidDataException();
        }
        return downloads;
    }

    private static void ValidateArtifact(long size, string hash, string download)
    {
        if (size < 0 || size > 8L * 1024 * 1024 * 1024 || hash is null || !HashPattern().IsMatch(hash))
            throw new InvalidDataException();
        ValidatePath(download);
    }

    [GeneratedRegex(@"\A[0-9]+\.[0-9]+\.[0-9]+\z", RegexOptions.CultureInvariant)]
    private static partial Regex VersionPattern();
    [GeneratedRegex(@"\A[0-9a-fA-F]{64}\z", RegexOptions.CultureInvariant)]
    private static partial Regex HashPattern();
}
