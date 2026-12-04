using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using FocusTime.Api.Modules.ClientUpdates;
using FocusTime.Api.Modules.Identity;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace FocusTime.Api.Tests;

public sealed class ClientUpdateSecurityTests
{
    private static IConfiguration Config(string? id = "test-id", string? key = "test-key", string? token = "") =>
        new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["ClientUpdates:SecretId"] = id, ["ClientUpdates:SecretKey"] = key, ["COS_SESSION_TOKEN"] = token
        }).Build();

    // Independently generated with the already-validated cos-nodejs-sdk-v5 3.0.0.
    // KeyTime=1800000000;1800000600, ForceSignHost=true, fake test-id/test-key.
    [Theory]
    [InlineData("1.2.3/manifest.json", "1fca31a81ad73f64bb4b2396f1391d7b9e31eb29")]
    [InlineData("1.2.3/files/client/中文 file (1).dll", "884719fb623b587d8bcf96539a1256d46d9e5cef")]
    [InlineData("1.2.3/files/client/a+b&c.dll", "296bd526b5d051f43316df037ff707e3a2f1d171")]
    public void CosSignature_MatchesOfficialSdkVectors(string key, string signature)
    {
        var link = new CosUpdateSigner(Config(), new FixedUpdateClock()).Sign(key);
        Assert.EndsWith("q-signature=" + signature, link.Url);
        Assert.Equal(DateTimeOffset.FromUnixTimeSeconds(1800000600), link.ExpiresAtUtc);
        Assert.Equal("/" + UpdateStorage.Prefix + key, Uri.UnescapeDataString(new Uri(link.Url).AbsolutePath));
        Assert.DoesNotContain("test-key", link.Url);
    }

    [Theory]
    [InlineData("", "test-key", "")]
    [InlineData("test-id", "", "")]
    [InlineData("invalid&id", "test-key", "")]
    [InlineData("test-id", "test-key", "unsupported-session-token")]
    public void MissingOrInvalidCredentialConfiguration_FailsWithoutDisclosingValues(string id, string key, string token)
    {
        var error = Assert.Throws<AuthFault>(() =>
            new CosUpdateSigner(Config(id, key, token), new FixedUpdateClock()).Sign("1.2.3/manifest.json"));
        Assert.Equal(503, error.Status);
        Assert.Null(error.InnerException);
        Assert.DoesNotContain("test-key", error.ToString());
        Assert.DoesNotContain("unsupported-session-token", error.ToString());
    }

    [Theory]
    [InlineData("schema")]
    [InlineData("platform")]
    [InlineData("version")]
    [InlineData("minimum-version")]
    [InlineData("component")]
    [InlineData("traversal")]
    [InlineData("cross-version")]
    [InlineData("wrong-directory")]
    [InlineData("hash")]
    [InlineData("negative-size")]
    [InlineData("large-file")]
    [InlineData("total-size")]
    [InlineData("duplicate-case")]
    [InlineData("directory-conflict")]
    [InlineData("installer")]
    [InlineData("empty-files")]
    [InlineData("missing-notes")]
    public void EvenSignedManifest_CannotExpandAllowlistWithInvalidData(string mutation)
    {
        var feed = new UpdateFeed();
        var original = feed.Manifest;
        var file = original.Files[0];
        var changed = mutation switch
        {
            "schema" => original with { SchemaVersion = 2 },
            "platform" => original with { Platform = "linux-x64" },
            "version" => original with { Version = "9.9.9" },
            "minimum-version" => original with { MinUpdaterVersion = "1.0" },
            "component" => original with { Files = [file with { Component = "admin" }] },
            "traversal" => original with { Files = [file with { Path = "../secret" }] },
            "cross-version" => original with { Files = [file with { Download = "1.2.2/files/client/FocusApp.exe" }] },
            "wrong-directory" => original with { Files = [file with { Download = "1.2.3/private/FocusApp.exe" }] },
            "hash" => original with { Files = [file with { Sha256 = "invalid" }] },
            "negative-size" => original with { Files = [file with { Size = -1 }] },
            "large-file" => original with { Files = [file with { Size = 8L * 1024 * 1024 * 1024 + 1 }] },
            "total-size" => original with { Files = Enumerable.Range(0, 5).Select(i =>
                new UpdateFile("client", i + ".exe", 8L * 1024 * 1024 * 1024, new string('a', 64),
                    $"1.2.3/files/client/{i}.exe")).ToArray() },
            "duplicate-case" => original with { Files = [file, file with { Path = "focusapp.exe",
                Download = "1.2.3/files/client/focusapp.exe" }] },
            "directory-conflict" => original with { Files = [file, file with { Path = "FocusApp.exe/child",
                Download = "1.2.3/files/client/FocusApp.exe/child" }] },
            "installer" => original with { FullInstaller = original.FullInstaller! with { Download = "1.2.3/other.exe" } },
            "empty-files" => original with { Files = [] },
            "missing-notes" => original with { Notes = null! },
            _ => throw new ArgumentException(nameof(mutation))
        };
        // Always store under the requested release, even for the mismatched-version mutation.
        feed.PutSigned("1.2.3", JsonSerializer.SerializeToUtf8Bytes(changed, UpdateStorage.Json));
        Assert.Throws<InvalidDataException>(() => UpdateManifestValidator.Verify(feed.Objects["1.2.3/manifest.json"],
            feed.Objects["1.2.3/manifest.sig"], feed.PublicKey, "1.2.3"));
    }

    [Theory]
    [InlineData("unknown-field")]
    [InlineData("duplicate-field")]
    [InlineData("oversized")]
    [InlineData("invalid-json")]
    public void MalformedSignedJson_IsRejected(string mutation)
    {
        var feed = new UpdateFeed();
        var json = Encoding.UTF8.GetString(feed.Objects["1.2.3/manifest.json"]);
        var bytes = mutation switch
        {
            "unknown-field" => Encoding.UTF8.GetBytes(json.Insert(1, "\"unrecognized\":true,")),
            "duplicate-field" => Encoding.UTF8.GetBytes(json.Insert(1, "\"version\":\"1.2.3\",")),
            "oversized" => new byte[UpdateStorage.MaximumManifestBytes + 1],
            _ => Encoding.UTF8.GetBytes("{broken")
        };
        feed.PutSigned("1.2.3", bytes);
        var error = Record.Exception(() => UpdateManifestValidator.Verify(bytes, feed.Objects["1.2.3/manifest.sig"],
            feed.PublicKey, "1.2.3"));
        Assert.True(error is InvalidDataException or JsonException);
    }

    [Fact]
    public void RsaPssRawByteContract_RejectsWrongKeyWeakKeyPkcs1AndReserialization()
    {
        var feed = new UpdateFeed();
        var bytes = feed.Objects["1.2.3/manifest.json"];
        var signature = feed.Objects["1.2.3/manifest.sig"];
        Assert.Contains("1.2.3/files/client/FocusApp.exe",
            UpdateManifestValidator.Verify(bytes, signature, feed.PublicKey, "1.2.3"));
        var whitespaceChanged = bytes.Concat(new byte[] { (byte)' ' }).ToArray();
        Assert.Throws<CryptographicException>(() =>
            UpdateManifestValidator.Verify(whitespaceChanged, signature, feed.PublicKey, "1.2.3"));
        using var weak = RSA.Create(2048);
        Assert.Throws<CryptographicException>(() => UpdateManifestValidator.Verify(bytes,
            weak.SignData(bytes, HashAlgorithmName.SHA256, RSASignaturePadding.Pss),
            weak.ExportSubjectPublicKeyInfoPem(), "1.2.3"));
        using var other = RSA.Create(3072);
        Assert.Throws<CryptographicException>(() =>
            UpdateManifestValidator.Verify(bytes, signature, other.ExportSubjectPublicKeyInfoPem(), "1.2.3"));
        Assert.Throws<CryptographicException>(() => UpdateManifestValidator.Verify(bytes,
            other.SignData(bytes, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1),
            other.ExportSubjectPublicKeyInfoPem(), "1.2.3"));
    }

    [Fact]
    public async Task RevokingRegisteredRelease_ImmediatelyOverridesCachedAllowlist()
    {
        var feed = new UpdateFeed();
        var monitor = new MutableOptions(new() { Enabled = true, PublicKeyPem = feed.PublicKey,
            PublishedVersions = ["1.2.3", "1.2.2"] });
        using var catalog = new PublishedUpdateCatalog(monitor, feed);
        await catalog.DemandFileAsync("1.2.3/manifest.json", default);
        monitor.Value = new() { Enabled = true, PublicKeyPem = feed.PublicKey, PublishedVersions = ["1.2.2"] };
        var error = await Assert.ThrowsAsync<AuthFault>(() => catalog.DemandFileAsync("1.2.3/manifest.json", default));
        Assert.Equal(404, error.Status);
        await catalog.DemandFileAsync("1.2.2/manifest.json", default);
        monitor.Value.Enabled = false;
        Assert.Equal(503, (await Assert.ThrowsAsync<AuthFault>(() =>
            catalog.DemandFileAsync("1.2.2/manifest.json", default))).Status);
    }

    [Theory]
    [InlineData(302)]
    [InlineData(403)]
    [InlineData(404)]
    [InlineData(500)]
    public async Task MetadataReader_RejectsRedirectAndCosErrors(int status)
    {
        using var handler = new UpdateHttpHandler((_, _) => Task.FromResult(new HttpResponseMessage((HttpStatusCode)status)
        {
            Headers = { Location = new Uri("https://attacker.invalid/") }, Content = new StringContent("private error")
        }));
        using var client = new HttpClient(handler);
        var reader = new CosUpdateMetadataReader(client, new CosUpdateSigner(Config(), new FixedUpdateClock()));
        var error = await Assert.ThrowsAsync<AuthFault>(() => reader.ReadAsync("latest.json", 100, default));
        Assert.Equal(503, error.Status);
        Assert.Equal(1, handler.Calls);
        Assert.DoesNotContain("private error", error.ToString());
        Assert.Null(error.InnerException);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task MetadataReader_BoundsBothDeclaredAndStreamingLengths(bool declared)
    {
        using var handler = new UpdateHttpHandler((request, _) =>
        {
            Assert.Equal(HttpMethod.Get, request.Method);
            Assert.Equal(UpdateStorage.Host, request.RequestUri!.Host);
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = declared ? new ByteArrayContent(new byte[101]) : new ChunkedUpdateContent(new byte[101])
            });
        });
        using var client = new HttpClient(handler);
        var reader = new CosUpdateMetadataReader(client, new CosUpdateSigner(Config(), new FixedUpdateClock()));
        Assert.Equal(503, (await Assert.ThrowsAsync<AuthFault>(() => reader.ReadAsync("latest.json", 100, default))).Status);
    }

    [Fact]
    public async Task MetadataReader_HandlesSuccessAndCallerCancellation()
    {
        using var handler = new UpdateHttpHandler((request, _) =>
        {
            Assert.Equal("/" + UpdateStorage.Prefix + "latest.json", request.RequestUri!.AbsolutePath);
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent([1, 2, 3]) });
        });
        using var client = new HttpClient(handler);
        var reader = new CosUpdateMetadataReader(client, new CosUpdateSigner(Config(), new FixedUpdateClock()));
        Assert.Equal(new byte[] { 1, 2, 3 }, await reader.ReadAsync("latest.json", 3, default));
        using var canceled = new CancellationTokenSource();
        canceled.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => reader.ReadAsync("latest.json", 3, canceled.Token));
    }

    [Fact]
    public async Task MetadataNetworkFailure_AndHttpClientLogging_NeverExposeSignedUriOrSecret()
    {
        var logs = new UpdateLogProvider();
        var services = new ServiceCollection();
        services.AddSingleton<IConfiguration>(Config());
        services.AddSingleton<TimeProvider>(new FixedUpdateClock());
        services.AddLogging(builder => builder.SetMinimumLevel(LogLevel.Trace).AddProvider(logs));
        services.AddClientUpdates();
        services.AddHttpClient<IUpdateMetadataReader, CosUpdateMetadataReader>()
            .ConfigurePrimaryHttpMessageHandler(() => new UpdateHttpHandler((request, _) =>
                throw new HttpRequestException("test-key:" + request.RequestUri)));
        using var provider = services.BuildServiceProvider();
        var reader = provider.GetRequiredService<IUpdateMetadataReader>();
        var error = await Assert.ThrowsAsync<AuthFault>(() => reader.ReadAsync("latest.json", 100, default));
        var output = string.Join("\n", logs.Messages) + error;
        Assert.Equal(503, error.Status);
        Assert.Null(error.InnerException);
        Assert.DoesNotContain("test-key", output);
        Assert.DoesNotContain("q-ak", output);
        Assert.DoesNotContain("q-signature", output);
    }

    private sealed class MutableOptions(ClientUpdateOptions value) : IOptionsMonitor<ClientUpdateOptions>
    {
        public ClientUpdateOptions Value { get; set; } = value;
        public ClientUpdateOptions CurrentValue => Value;
        public ClientUpdateOptions Get(string? name) => Value;
        public IDisposable? OnChange(Action<ClientUpdateOptions, string?> listener) => null;
    }

    private sealed class UpdateLogProvider : ILoggerProvider
    {
        public List<string> Messages { get; } = [];
        public ILogger CreateLogger(string categoryName) => new Collector(Messages);
        public void Dispose() { }
        private sealed class Collector(List<string> messages) : ILogger
        {
            public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
            public bool IsEnabled(LogLevel logLevel) => true;
            public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception,
                Func<TState, Exception?, string> formatter) => messages.Add(formatter(state, exception) + exception);
        }
    }
    [Fact]
    public async Task MetadataReader_EnforcesTotalDeadlineWhileResponseBodyIsStalled()
    {
        using var handler = new UpdateHttpHandler((_, _) => Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StreamContent(new StalledReadStream())
        }));
        using var client = new HttpClient(handler);
        var reader = new CosUpdateMetadataReader(client, new CosUpdateSigner(Config(), new FixedUpdateClock()));
        var error = await Assert.ThrowsAsync<AuthFault>(() =>
            reader.ReadAsync("latest.json", 100, default).WaitAsync(TimeSpan.FromSeconds(30)));
        Assert.Equal(503, error.Status);
        Assert.Null(error.InnerException);
    }

    private sealed class StalledReadStream : MemoryStream
    {
        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            await Task.Delay(Timeout.Infinite, cancellationToken);
            return 0;
        }
    }
}
