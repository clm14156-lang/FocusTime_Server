using System.Collections.Concurrent;
using System.Net;
using System.Security.Cryptography;
using System.Text.Json;
using FocusTime.Api.Modules.ClientUpdates;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace FocusTime.Api.Tests;

internal sealed class UpdateFeed : IUpdateMetadataReader
{
    private static readonly string PrivateKey = RSA.Create(3072).ExportPkcs8PrivateKeyPem();
    public string PublicKey { get; }
    public ConcurrentDictionary<string, byte[]> Objects { get; } = new(StringComparer.Ordinal);
    public ConcurrentDictionary<string, int> Reads { get; } = new(StringComparer.Ordinal);
    public UpdateManifest Manifest { get; } = MakeManifest("1.2.3");

    public UpdateFeed()
    {
        using var rsa = RSA.Create();
        rsa.ImportFromPem(PrivateKey);
        PublicKey = rsa.ExportSubjectPublicKeyInfoPem();
        Publish(Manifest);
        Publish(MakeManifest("1.2.2"));
        Objects["latest.json"] = JsonSerializer.SerializeToUtf8Bytes(
            new UpdateIndex("1.2.3", "1.2.3/manifest.json", "1.2.3/manifest.sig"), UpdateStorage.Json);
    }

    public static UpdateManifest MakeManifest(string version) => new(1, version, "win-x64", "1.0.0", "测试更新", [
        new("client", "FocusApp.exe", 12, new string('a', 64), version + "/files/client/FocusApp.exe"),
        new("service", "FocusService.exe", 20, new string('b', 64), version + "/files/service/FocusService.exe"),
        new("client", "中文 file (1).dll", 30, new string('c', 64), version + "/files/client/中文 file (1).dll")
    ], new(100, new string('d', 64), version + "/installer.exe"));

    public void Publish(UpdateManifest manifest) => PutSigned(manifest.Version,
        JsonSerializer.SerializeToUtf8Bytes(manifest, UpdateStorage.Json));
    public void PutSigned(string version, byte[] bytes)
    {
        using var rsa = RSA.Create();
        rsa.ImportFromPem(PrivateKey);
        Objects[version + "/manifest.json"] = bytes;
        Objects[version + "/manifest.sig"] = rsa.SignData(bytes, HashAlgorithmName.SHA256, RSASignaturePadding.Pss);
    }
    public Task<byte[]> ReadAsync(string relativeKey, int maximumBytes, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        Reads.AddOrUpdate(relativeKey, 1, (_, count) => count + 1);
        if (!Objects.TryGetValue(relativeKey, out var value) || value.Length > maximumBytes)
            throw UpdateStorage.Unavailable();
        return Task.FromResult(value.ToArray());
    }
}

internal sealed class FixedUpdateClock : TimeProvider
{
    public override DateTimeOffset GetUtcNow() => DateTimeOffset.FromUnixTimeSeconds(1800000000);
}

internal sealed class UpdateApi : IAsyncDisposable
{
    private readonly ApiFactory root;
    public UpdateFeed Feed { get; } = new();
    public WebApplicationFactory<Program> Factory { get; }
    public HttpClient Client { get; }
    public UpdateApi(bool enabled = true, int globalLimit = 120, int checkLimit = 60, int downloadLimit = 1200,
        bool credentials = true)
    {
        root = new ApiFactory(permitLimit: globalLimit, environment: "Production");
        Factory = root.WithWebHostBuilder(builder =>
        {
            builder.ConfigureAppConfiguration((_, configuration) => configuration.AddInMemoryCollection(
                new Dictionary<string, string?>
                {
                    ["ClientUpdates:SecretId"] = credentials ? "test-id" : "",
                    ["ClientUpdates:SecretKey"] = credentials ? "test-key" : "",
                    ["ClientUpdates:SessionToken"] = "", ["COS_SESSION_TOKEN"] = ""
                }));
            builder.ConfigureServices(services =>
            {
                services.RemoveAll<IUpdateMetadataReader>();
                services.AddSingleton<IUpdateMetadataReader>(Feed);
                services.AddSingleton<TimeProvider>(new FixedUpdateClock());
                services.PostConfigure<ClientUpdateOptions>(options =>
                {
                    options.Enabled = enabled;
                    options.PublicKeyPem = Feed.PublicKey;
                    options.PublishedVersions = ["1.2.3", "1.2.2"];
                    options.CheckPermitLimit = checkLimit;
                    options.DownloadPermitLimit = downloadLimit;
                });
            });
        });
        Client = Factory.CreateClient();
    }

    public async ValueTask DisposeAsync()
    {
        Client.Dispose();
        await Factory.DisposeAsync();
        await root.DisposeAsync();
    }
}

internal sealed class UpdateHttpHandler(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> send)
    : HttpMessageHandler
{
    public int Calls { get; private set; }
    protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        Calls++;
        return send(request, cancellationToken);
    }
}

internal sealed class ChunkedUpdateContent(byte[] bytes) : HttpContent
{
    protected override bool TryComputeLength(out long length) { length = 0; return false; }
    protected override Task SerializeToStreamAsync(Stream stream, TransportContext? context) => stream.WriteAsync(bytes).AsTask();
}
