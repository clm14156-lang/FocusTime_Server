using System.Net;
using FocusTime.Api.Modules.Identity;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.FileProviders;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging.Abstractions;
using MimeKit;

namespace FocusTime.Api.Tests;

public sealed class VerificationCodeEmailTests
{
    [Theory]
    [InlineData("register", "一念时光 注册验证码")]
    [InlineData("reset", "一念时光 密码重置验证码")]
    [InlineData("closure", "一念时光 注销账号验证码")]
    [InlineData("email-current", "一念时光 修改登录邮箱验证码")]
    [InlineData("email-new", "一念时光 修改登录邮箱验证码")]
    public async Task CodeDelivery_ContainsBrandedHtmlAndOriginalPlainText(string purpose, string subject)
    {
        await WithPickup(async (sender, directory) =>
        {
            await sender.SendCodeAsync("recipient@example.test", purpose, "012345", default);
            using var message = await MimeMessage.LoadAsync(Assert.Single(Directory.GetFiles(directory)));
            Assert.Equal(subject, message.Subject);
            Assert.Equal("recipient@example.test", Assert.Single(message.To.Mailboxes).Address);
            Assert.True(Assert.IsAssignableFrom<MimeEntity>(message.Body).ContentType.IsMimeType("multipart", "alternative"));
            Assert.Equal($"您的验证码是：012345。{AuthSecurity.EmailCodeLifetimeMinutes} 分钟内有效，请勿向他人提供。如非本人操作，请忽略此邮件。",
                Assert.IsType<string>(message.TextBody).TrimEnd('\r', '\n'));
            var html = message.HtmlBody;
            Assert.NotNull(html);
            var decoded = WebUtility.HtmlDecode(html);
            foreach (var expected in new[] { subject, "一念时光", "012345", "安全提醒", "请勿将验证码告知他人",
                         "如非本人操作，请忽略此邮件", "一念时光团队", "此邮件由系统自动发送，请勿回复",
                         $"{AuthSecurity.EmailCodeLifetimeMinutes} 分钟" })
                Assert.Contains(expected, decoded);
            Assert.Contains("font-size:32px", html);
            Assert.Contains("font-weight:700", html);
            Assert.Contains("text-align:center", html);
            Assert.Contains("#fff3e6", html);
            Assert.Contains("#ffffff", html);
            Assert.Contains("#f4f5f7", html);
            Assert.Contains("#ff8a00", html);
            Assert.Contains("name=\"viewport\"", html);
            Assert.Contains("max-width:560px", html);
            foreach (var forbidden in new[] { "<style", "<script", "<img", "<link", "@import", "http://", "https://" })
                Assert.DoesNotContain(forbidden, html, StringComparison.OrdinalIgnoreCase);
            Assert.Empty(message.Attachments);
        });
    }

    [Fact]
    public async Task DynamicCode_IsHtmlEncoded_WhilePlainTextIsPreserved()
    {
        const string code = "<b>0&1\"</b>";
        await WithPickup(async (sender, directory) =>
        {
            await sender.SendCodeAsync("recipient@example.test", "register", code, default);
            using var message = await MimeMessage.LoadAsync(Assert.Single(Directory.GetFiles(directory)));
            Assert.Contains(WebUtility.HtmlEncode(code), message.HtmlBody);
            Assert.DoesNotContain(code, message.HtmlBody);
            Assert.Contains(code, message.TextBody);
        });
    }

    [Fact]
    public async Task SecurityNotices_KeepTheirOriginalPlainTextFormat()
    {
        await WithPickup(async (sender, directory) =>
        {
            await sender.SendSecurityNoticeAsync("recipient@example.test", "安全通知", "您的账号信息已更新。", default);
            using var message = await MimeMessage.LoadAsync(Assert.Single(Directory.GetFiles(directory)));
            Assert.Equal("安全通知", message.Subject);
            Assert.Equal("您的账号信息已更新。", Assert.IsType<string>(message.TextBody).TrimEnd('\r', '\n'));
            Assert.Null(message.HtmlBody);
        });
    }

    private static async Task WithPickup(Func<EmailSender, string, Task> verify)
    {
        var directory = Path.Combine(Path.GetTempPath(), "focustime-mail-tests-" + Guid.NewGuid().ToString("N"));
        try
        {
            var configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["Email:Mode"] = "Pickup", ["Email:PickupDirectory"] = directory
            }).Build();
            var sender = new EmailSender(configuration, new PickupEnvironment(), NullLogger<EmailSender>.Instance);
            await verify(sender, directory);
        }
        finally
        {
            if (Directory.Exists(directory)) Directory.Delete(directory, recursive: true);
        }
    }

    private sealed class PickupEnvironment : IHostEnvironment
    {
        public string EnvironmentName { get; set; } = Environments.Development;
        public string ApplicationName { get; set; } = nameof(VerificationCodeEmailTests);
        public string ContentRootPath { get; set; } = Path.GetTempPath();
        public IFileProvider ContentRootFileProvider { get; set; } = new NullFileProvider();
    }
}
