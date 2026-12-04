using Microsoft.Extensions.DependencyInjection.Extensions;
using System.Net;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using FocusTime.Api.Modules.ClientUpdates;
using Microsoft.Extensions.DependencyInjection;

namespace FocusTime.Api.Tests;

public sealed class ClientUpdateApiTests
{
    private const string Latest = "/api/v1/client-updates/latest";
    private const string Download = "/api/v1/client-updates/download-url";

    [Fact]
    public async Task AnonymousLatest_PreservesExistingFeedContract_AndVerifiesManifest()
    {
        await using var app = new UpdateApi();
        using var response = await app.Client.GetAsync(Latest);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.True(response.Headers.CacheControl?.NoStore);
        var body = JsonDocument.Parse(await response.Content.ReadAsStringAsync()).RootElement;
        Assert.Equal(["version", "manifest", "signature"], body.EnumerateObject().Select(p => p.Name));
        Assert.Equal("1.2.3", body.GetProperty("version").GetString());
        Assert.Equal("1.2.3/manifest.json", body.GetProperty("manifest").GetString());
        Assert.Equal("1.2.3/manifest.sig", body.GetProperty("signature").GetString());
        Assert.Equal(1, app.Feed.Reads["1.2.3/manifest.sig"]);
    }

    [Theory]
    [InlineData("1.2.3/manifest.json")]
    [InlineData("1.2.3/manifest.sig")]
    [InlineData("1.2.3/files/client/FocusApp.exe")]
    [InlineData("1.2.3/files/service/FocusService.exe")]
    [InlineData("1.2.3/files/client/中文 file (1).dll")]
    [InlineData("1.2.3/installer.exe")]
    [InlineData("1.2.2/files/client/FocusApp.exe")]
    public async Task AnonymousPublishedFile_ReturnsOnlyHttpsGetTicketWithTenMinuteExpiry(string download)
    {
        await using var app = new UpdateApi();
        using var response = await app.Client.PostAsJsonAsync(Download, new { download });
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.True(response.Headers.CacheControl?.NoStore);
        var body = await response.Content.ReadAsStringAsync();
        var json = JsonDocument.Parse(body).RootElement;
        Assert.Equal(["url", "expiresAtUtc"], json.EnumerateObject().Select(p => p.Name));
        var link = JsonSerializer.Deserialize<UpdateDownloadLink>(body, UpdateStorage.Json)!;
        var uri = new Uri(link.Url);
        Assert.Equal("https", uri.Scheme);
        Assert.Equal(UpdateStorage.Host, uri.Host);
        Assert.Equal("/" + UpdateStorage.Prefix + download, Uri.UnescapeDataString(uri.AbsolutePath));
        Assert.Contains("q-ak=test-id&", uri.Query);
        Assert.Contains("q-sign-time=1800000000;1800000600", uri.Query);
        Assert.Contains("q-header-list=host", uri.Query);
        Assert.Equal(DateTimeOffset.FromUnixTimeSeconds(1800000600), link.ExpiresAtUtc);
        Assert.DoesNotContain("test-key", body);
        Assert.DoesNotContain("secretId", body, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("secretKey", body, StringComparison.OrdinalIgnoreCase);
    }

    [Theory]
    [InlineData("../secrets")]
    [InlineData("1.2.3/../manifest.json")]
    [InlineData("1.2.3/files/client/%2e%2e/x")]
    [InlineData("1.2.3/files/client/%252e%252e/x")]
    [InlineData("1.2.3/files/client/%2fsecret")]
    [InlineData("1.2.3/files/client/..\\secret")]
    [InlineData("/1.2.3/manifest.json")]
    [InlineData("https://attacker.invalid/x")]
    [InlineData("1.2.3/files/client/x?y=z")]
    [InlineData("1.2.3/files/client/x#z")]
    [InlineData("1.2.3/files/client/C:x")]
    [InlineData("1.2.3//manifest.json")]
    [InlineData("1.2.3/files/client/NUL.txt")]
    [InlineData("1.2.3/files/client/x.")]
    [InlineData("1.2.3/files/client/x ")]
    [InlineData("1.2.3/files/client/x\u0000")]
    [InlineData("latest.json")]
    [InlineData("")]
    public async Task UnsafeObjectRequests_AreRejectedBeforeCosAccess(string download)
    {
        await using var app = new UpdateApi();
        using var response = await app.Client.PostAsJsonAsync(Download, new { download });
        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Empty(app.Feed.Reads);
        Assert.DoesNotContain("q-signature", await response.Content.ReadAsStringAsync());
    }

    [Theory]
    [InlineData("1.2.3/files/client/unknown.exe")]
    [InlineData("1.2.3/files/client/focusapp.exe")]
    [InlineData("1.2.3/files/other/FocusApp.exe")]
    [InlineData("1.2.3/private-key.pem")]
    [InlineData("9.9.9/files/client/FocusApp.exe")]
    public async Task UnlistedFilesAndUnregisteredVersions_NeverReceiveTickets(string download)
    {
        await using var app = new UpdateApi();
        app.Feed.Publish(UpdateFeed.MakeManifest("9.9.9")); // Object existence does not publish a version.
        using var response = await app.Client.PostAsJsonAsync(Download, new { download });
        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
        Assert.DoesNotContain("q-signature", await response.Content.ReadAsStringAsync());
        Assert.DoesNotContain(app.Feed.Reads.Keys, key => key.StartsWith("9.9.9/", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData("{\"download\":\"1.2.3/manifest.json\",\"bucket\":\"other\"}")]
    [InlineData("{\"download\":\"1.2.3/manifest.json\",\"expires\":99999}")]
    [InlineData("{\"download\":\"1.2.3/manifest.json\",\"channel\":\"beta\"}")]
    [InlineData("{\"download\":\"1.2.3/manifest.json\",\"platform\":\"linux-x64\"}")]
    [InlineData("{\"download\":null}")]
    [InlineData("{}")]
    [InlineData("{broken")]
    public async Task InvalidTicketBodies_Return400(string body)
    {
        await using var app = new UpdateApi();
        using var response = await app.Client.PostAsync(Download, new StringContent(body, Encoding.UTF8, "application/json"));
        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Empty(app.Feed.Reads);
    }

    [Theory]
    [InlineData("?platform=linux-x64")]
    [InlineData("?channel=beta")]
    public async Task UnsupportedUpdateTarget_Returns400(string query)
    {
        await using var app = new UpdateApi();
        Assert.Equal(HttpStatusCode.BadRequest, (await app.Client.GetAsync(Latest + query)).StatusCode);
        Assert.Empty(app.Feed.Reads);
    }

    [Fact]
    public async Task DisabledFeatureAndMissingCredentials_FailClosed_WithoutBreakingExistingApi()
    {
        await using (var app = new UpdateApi(enabled: false))
        {
            Assert.Equal(HttpStatusCode.ServiceUnavailable, (await app.Client.GetAsync(Latest)).StatusCode);
            Assert.Equal(HttpStatusCode.ServiceUnavailable,
                (await app.Client.PostAsJsonAsync(Download, new { download = "1.2.3/manifest.json" })).StatusCode);
            Assert.Empty(app.Feed.Reads);
            Assert.Equal(HttpStatusCode.OK, (await app.Client.GetAsync("/api/v1/system/info")).StatusCode);
        }
        await using (var app = new UpdateApi(credentials: false))
        {
            using var response = await app.Client.PostAsJsonAsync(Download, new { download = "1.2.3/manifest.json" });
            Assert.Equal(HttpStatusCode.ServiceUnavailable, response.StatusCode);
            Assert.DoesNotContain("q-ak", await response.Content.ReadAsStringAsync());
        }
    }

    [Fact]
    public async Task TamperedSignature_BlocksBothCheckAndDownload_AndIsNotCached()
    {
        await using var app = new UpdateApi();
        var signature = app.Feed.Objects["1.2.3/manifest.sig"].ToArray();
        app.Feed.Objects["1.2.3/manifest.sig"][0] ^= 1;
        using var check = await app.Client.GetAsync(Latest);
        using var ticket = await app.Client.PostAsJsonAsync(Download, new { download = "1.2.3/manifest.json" });
        Assert.Equal(HttpStatusCode.ServiceUnavailable, check.StatusCode);
        Assert.Equal(HttpStatusCode.ServiceUnavailable, ticket.StatusCode);
        Assert.DoesNotContain("Cryptographic", await check.Content.ReadAsStringAsync());
        app.Feed.Objects["1.2.3/manifest.sig"] = signature;
        Assert.Equal(HttpStatusCode.OK, (await app.Client.GetAsync(Latest)).StatusCode);
        Assert.Equal(3, app.Feed.Reads["1.2.3/manifest.json"]);
    }

    [Theory]
    [InlineData("1.2.3", "https://attacker.invalid/manifest", "1.2.3/manifest.sig")]
    [InlineData("9.9.9", "9.9.9/manifest.json", "9.9.9/manifest.sig")]
    [InlineData("1.2.3", "1.2.3/../manifest.json", "1.2.3/manifest.sig")]
    public async Task InvalidLatestIndex_IsNeverReturned(string version, string manifest, string signature)
    {
        await using var app = new UpdateApi();
        app.Feed.Objects["latest.json"] = JsonSerializer.SerializeToUtf8Bytes(new { version, manifest, signature });
        Assert.Equal(HttpStatusCode.ServiceUnavailable, (await app.Client.GetAsync(Latest)).StatusCode);
        Assert.DoesNotContain(app.Feed.Reads.Keys, key => key != "latest.json");
    }

    [Fact]
    public async Task SequentialFileTickets_UseIndependentQuota_FromChecksAndExistingEndpoints()
    {
        await using var app = new UpdateApi(globalLimit: 2, checkLimit: 2, downloadLimit: 135);
        for (var i = 0; i < 135; i++)
            Assert.Equal(HttpStatusCode.OK,
                (await app.Client.PostAsJsonAsync(Download, new { download = "1.2.3/manifest.json" })).StatusCode);
        using var limited = await app.Client.PostAsJsonAsync(Download, new { download = "1.2.3/manifest.json" });
        Assert.Equal(HttpStatusCode.TooManyRequests, limited.StatusCode);
        Assert.NotNull(limited.Headers.RetryAfter);
        Assert.Equal(HttpStatusCode.OK, (await app.Client.GetAsync(Latest)).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await app.Client.GetAsync(Latest)).StatusCode);
        Assert.Equal(HttpStatusCode.TooManyRequests, (await app.Client.GetAsync(Latest)).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await app.Client.GetAsync("/api/v1/system/info")).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await app.Client.GetAsync("/api/v1/system/info")).StatusCode);
        Assert.Equal(HttpStatusCode.TooManyRequests, (await app.Client.GetAsync("/api/v1/system/info")).StatusCode);
        Assert.Equal(1, app.Feed.Reads["1.2.3/manifest.json"]);
    }

    [Fact]
    public async Task ExhaustingExistingQuota_DoesNotBlockUpdates()
    {
        await using var app = new UpdateApi(globalLimit: 1);
        Assert.Equal(HttpStatusCode.OK, (await app.Client.GetAsync("/api/v1/system/info")).StatusCode);
        Assert.Equal(HttpStatusCode.TooManyRequests, (await app.Client.GetAsync("/api/v1/system/info")).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await app.Client.GetAsync(Latest)).StatusCode);
        Assert.Equal(HttpStatusCode.OK,
            (await app.Client.PostAsJsonAsync(Download, new { download = "1.2.3/manifest.json" })).StatusCode);
    }

    [Fact]
    public async Task ConcurrentTickets_VerifyMetadataOnce()
    {
        await using var app = new UpdateApi();
        var responses = await Task.WhenAll(Enumerable.Range(0, 30).Select(_ =>
            app.Client.PostAsJsonAsync(Download, new { download = "1.2.3/files/client/FocusApp.exe" })));
        foreach (var response in responses)
        {
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            response.Dispose();
        }
        Assert.Equal(1, app.Feed.Reads["1.2.3/manifest.json"]);
        Assert.Equal(1, app.Feed.Reads["1.2.3/manifest.sig"]);
    }
    [Fact]
    public async Task StaleBearerCredential_DoesNotPreventGuestUpdates()
    {
        await using var app = new UpdateApi();
        app.Client.DefaultRequestHeaders.Authorization =
            new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", new string('A', 64));
        Assert.Equal(HttpStatusCode.OK, (await app.Client.GetAsync(Latest)).StatusCode);
        Assert.Equal(HttpStatusCode.OK,
            (await app.Client.PostAsJsonAsync(Download, new { download = "1.2.3/manifest.json" })).StatusCode);
    }

    [Fact]
    public async Task InstallerAbsentFromSignedManifest_IsNotWhitelisted()
    {
        await using var app = new UpdateApi();
        app.Feed.Publish(app.Feed.Manifest with { FullInstaller = null });
        Assert.Equal(HttpStatusCode.NotFound,
            (await app.Client.PostAsJsonAsync(Download, new { download = "1.2.3/installer.exe" })).StatusCode);
        Assert.Equal(HttpStatusCode.OK,
            (await app.Client.PostAsJsonAsync(Download, new { download = "1.2.3/manifest.json" })).StatusCode);
    }

    [Fact]
    public async Task UnknownUpdatePath_StillConsumesExistingGlobalQuota()
    {
        await using var app = new UpdateApi(globalLimit: 1);
        Assert.Equal(HttpStatusCode.NotFound, (await app.Client.GetAsync("/api/v1/client-updates/unknown")).StatusCode);
        Assert.Equal(HttpStatusCode.TooManyRequests, (await app.Client.GetAsync("/api/v1/system/info")).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await app.Client.GetAsync(Latest)).StatusCode);
    }
    [Fact]
    public async Task RealMetadataReader_CatalogAndSigner_WorkTogetherWithoutExternalNetwork()
    {
        await using var app = new UpdateApi();
        var outbound = new System.Collections.Concurrent.ConcurrentQueue<string>();
        await using var factory = app.Factory.WithWebHostBuilder(builder => builder.ConfigureServices(services =>
        {
            services.RemoveAll<IUpdateMetadataReader>();
            services.AddHttpClient<IUpdateMetadataReader, CosUpdateMetadataReader>()
                .ConfigurePrimaryHttpMessageHandler(() => new UpdateHttpHandler(async (request, token) =>
                {
                    Assert.Equal(HttpMethod.Get, request.Method);
                    Assert.Equal("https", request.RequestUri!.Scheme);
                    Assert.Equal(UpdateStorage.Host, request.RequestUri.Host);
                    Assert.Contains("q-header-list=host", request.RequestUri.Query);
                    var path = Uri.UnescapeDataString(request.RequestUri.AbsolutePath);
                    Assert.StartsWith("/" + UpdateStorage.Prefix, path);
                    var relative = path[("/" + UpdateStorage.Prefix).Length..];
                    outbound.Enqueue(relative);
                    return new HttpResponseMessage(HttpStatusCode.OK)
                    {
                        Content = new ByteArrayContent(await app.Feed.ReadAsync(relative, UpdateStorage.MaximumManifestBytes, token))
                    };
                }));
        }));
        using var client = factory.CreateClient();
        Assert.Equal(HttpStatusCode.OK, (await client.GetAsync(Latest)).StatusCode);
        Assert.Equal(HttpStatusCode.OK,
            (await client.PostAsJsonAsync(Download, new { download = "1.2.3/files/client/FocusApp.exe" })).StatusCode);
        Assert.Equal(["latest.json", "1.2.3/manifest.json", "1.2.3/manifest.sig"], outbound);
    }
}
