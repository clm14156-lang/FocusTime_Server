using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;

namespace FocusTime.Api.Modules.ClientUpdates;

public interface ICosUpdateSigner
{
    UpdateDownloadLink Sign(string relativeKey);
}

// Constrained GET/host signing, matching cos-nodejs-sdk-v5's getAuthorization.
// Credentials never enter exceptions/logging. q-ak in the resulting URL is required by COS.
public sealed partial class CosUpdateSigner(IConfiguration configuration, TimeProvider clock) : ICosUpdateSigner
{
    public UpdateDownloadLink Sign(string relativeKey)
    {
        UpdateManifestValidator.ValidatePath(relativeKey);
        var id = configuration["ClientUpdates:SecretId"] ?? configuration["COS_SECRET_ID"];
        var key = configuration["ClientUpdates:SecretKey"] ?? configuration["COS_SECRET_KEY"];
        if (id is null || !Identifier().IsMatch(id) || string.IsNullOrWhiteSpace(key) ||
            !string.IsNullOrEmpty(configuration["COS_SESSION_TOKEN"]) ||
            !string.IsNullOrEmpty(configuration["ClientUpdates:SessionToken"]))
            throw UpdateStorage.Unavailable();

        var start = clock.GetUtcNow().ToUnixTimeSeconds();
        var end = checked(start + UpdateStorage.LinkSeconds);
        var time = start.ToString(CultureInfo.InvariantCulture) + ";" + end.ToString(CultureInfo.InvariantCulture);
        var objectKey = UpdateStorage.Prefix + relativeKey;
        var signKey = Hmac(key, time);
        var format = $"get\n/{objectKey}\n\nhost={Uri.EscapeDataString(UpdateStorage.Host)}\n";
        var hash = Convert.ToHexString(SHA1.HashData(Encoding.UTF8.GetBytes(format))).ToLowerInvariant();
        var signature = Hmac(signKey, $"sha1\n{time}\n{hash}\n");
        var path = string.Join("/", objectKey.Split('/').Select(Uri.EscapeDataString));
        var query = $"q-sign-algorithm=sha1&q-ak={id}&q-sign-time={time}&q-key-time={time}" +
            $"&q-header-list=host&q-url-param-list=&q-signature={signature}";
        return new($"https://{UpdateStorage.Host}/{path}?{query}", DateTimeOffset.FromUnixTimeSeconds(end));
    }

    private static string Hmac(string key, string value) => Convert.ToHexString(
        HMACSHA1.HashData(Encoding.UTF8.GetBytes(key), Encoding.UTF8.GetBytes(value))).ToLowerInvariant();
    [GeneratedRegex(@"\A[A-Za-z0-9_-]{1,128}\z", RegexOptions.CultureInvariant)]
    private static partial Regex Identifier();
}
