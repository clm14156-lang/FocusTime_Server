using System.ComponentModel.DataAnnotations;
using System.Text.Json;
using System.Text.Json.Serialization;
using FocusTime.Api.Modules.Identity;

namespace FocusTime.Api.Modules.ClientUpdates;

public sealed class ClientUpdateOptions
{
    public bool Enabled { get; set; }
    public string PublicKeyPem { get; set; } = "";
    public string[] PublishedVersions { get; set; } = [];
    [Range(1, 300)] public int MetadataCacheSeconds { get; set; } = 60;
    [Range(1, 10000)] public int CheckPermitLimit { get; set; } = 60;
    [Range(1, 10000)] public int DownloadPermitLimit { get; set; } = 1200;
}

public static class UpdateStorage
{
    public const string Bucket = "yinianshiguang-download-1258833567";
    public const string Region = "ap-chengdu";
    public const string Prefix = "updates/stable/win-x64/";
    public const string Host = Bucket + ".cos." + Region + ".myqcloud.com";
    public const int LinkSeconds = 600;
    public const int MaximumManifestBytes = 8 * 1024 * 1024;
    public static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    {
        PropertyNameCaseInsensitive = false, UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow
    };
    public static AuthFault Unavailable() => new(503, "updates_unavailable", "Software updates are temporarily unavailable.");
    public static AuthFault InvalidRequest() => new(400, "validation_failed", "Invalid software update request.");
    public static AuthFault NotFound() => new(404, "update_file_not_published", "The requested update file is not published.");
}

// Keep the existing client feed wire format unchanged.
public sealed record UpdateIndex(string Version, string Manifest, string Signature);
public sealed record UpdateFile(string Component, string Path, long Size, string Sha256, string Download);
public sealed record UpdateInstaller(long Size, string Sha256, string Download);
public sealed record UpdateManifest(int SchemaVersion, string Version, string Platform, string MinUpdaterVersion,
    string Notes, UpdateFile[] Files, UpdateInstaller? FullInstaller);

[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record UpdateDownloadRequest(
    [Required, StringLength(220)] string Download, string Platform = "win-x64", string Channel = "stable");
public sealed record UpdateDownloadLink(string Url, DateTimeOffset ExpiresAtUtc);
[AttributeUsage(AttributeTargets.Class)]
public sealed class ClientUpdateEndpointAttribute : Attribute;
