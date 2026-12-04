using System.Net;
using System.Net.Sockets;
using FocusTime.Api.Modules.Identity;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.FileProviders;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging.Abstractions;

namespace FocusTime.Api.Tests;

public sealed class SmtpEmailTests
{
    private sealed class TestEnvironment : IHostEnvironment
    {
        public string EnvironmentName { get; set; } = Environments.Production;
        public string ApplicationName { get; set; } = "SmtpEmailTests";
        public string ContentRootPath { get; set; } = Path.GetTempPath();
        public IFileProvider ContentRootFileProvider { get; set; } = new NullFileProvider();
    }

    private static EmailSender Sender(Dictionary<string, string?> settings) =>
        new(new ConfigurationBuilder().AddInMemoryCollection(settings).Build(), new TestEnvironment(),
            NullLogger<EmailSender>.Instance);

    [Theory]
    [InlineData("Log")]
    [InlineData("Pickup")]
    [InlineData("Unknown")]
    public async Task UnsupportedModes_FailWithoutReportingDelivery(string mode)
    {
        var sender = Sender(new() { ["Email:Mode"] = mode });
        var fault = await Assert.ThrowsAsync<AuthFault>(() =>
            sender.SendCodeAsync("recipient@example.test", "register", "123456", default));
        Assert.Equal("email_unavailable", fault.Code);
        Assert.Equal(503, fault.Status);
    }

    [Fact]
    public async Task ImplicitTls_StartsWithHandshake_AndRejectsInvalidServer()
    {
        var previous = Environment.GetEnvironmentVariable("Email__Password");
        Environment.SetEnvironmentVariable("Email__Password", "smtp-test-fixture");
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        try
        {
            var port = ((IPEndPoint)listener.LocalEndpoint).Port;
            var sender = Sender(new()
            {
                ["Email:Mode"] = "Smtp", ["Email:Host"] = "127.0.0.1",
                ["Email:Port"] = port.ToString(System.Globalization.CultureInfo.InvariantCulture),
                ["Email:Security"] = "SslOnConnect", ["Email:Username"] = "sender@example.test",
                ["Email:From"] = "sender@example.test"
            });
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(20));
            var sending = sender.SendCodeAsync("recipient@example.test", "register", "123456", timeout.Token);
            using var connection = await listener.AcceptTcpClientAsync(timeout.Token);
            var record = new byte[5];
            await connection.GetStream().ReadExactlyAsync(record, timeout.Token);
            Assert.Equal(22, record[0]); // TLS handshake record, before any SMTP or credentials.
            connection.Close();
            var fault = await Assert.ThrowsAsync<AuthFault>(() => sending);
            Assert.Equal("email_unavailable", fault.Code);
            Assert.DoesNotContain("123456", fault.Message);
            Assert.DoesNotContain("smtp-test-fixture", fault.Message);
        }
        finally { Environment.SetEnvironmentVariable("Email__Password", previous); }
    }

    [Fact]
    public async Task PasswordInConfiguration_IsNotUsed()
    {
        var previous = Environment.GetEnvironmentVariable("Email__Password");
        Environment.SetEnvironmentVariable("Email__Password", null);
        try
        {
            var sender = Sender(new()
            {
                ["Email:Mode"] = "Smtp", ["Email:Host"] = "127.0.0.1", ["Email:Port"] = "465",
                ["Email:Security"] = "SslOnConnect", ["Email:Username"] = "sender@example.test",
                ["Email:From"] = "sender@example.test", ["Email:Password"] = "configuration-is-not-a-secret-source"
            });
            var fault = await Assert.ThrowsAsync<AuthFault>(() =>
                sender.SendCodeAsync("recipient@example.test", "reset", "123456", default));
            Assert.Equal(503, fault.Status);
        }
        finally { Environment.SetEnvironmentVariable("Email__Password", previous); }
    }
}
