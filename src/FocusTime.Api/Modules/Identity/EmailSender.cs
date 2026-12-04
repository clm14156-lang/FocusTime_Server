using System.Net.Mail;
using System.Text;
using MailKit.Security;
using MimeKit;
using SmtpClient = MailKit.Net.Smtp.SmtpClient;

namespace FocusTime.Api.Modules.Identity;

public interface IEmailSender
{
    Task SendCodeAsync(string email, string purpose, string code, CancellationToken cancellationToken);
    Task SendSecurityNoticeAsync(string email, string subject, string body, CancellationToken cancellationToken);
}

public sealed class EmailSender(IConfiguration configuration, IHostEnvironment environment, ILogger<EmailSender> logger) : IEmailSender
{
    public Task SendCodeAsync(string email, string purpose, string code, CancellationToken cancellationToken)
    {
        var subject = purpose switch
        {
            "register" => "一念时光 注册验证码",
            "reset" => "一念时光 密码重置验证码",
            "closure" => "一念时光 注销账号验证码",
            _ => "一念时光 修改登录邮箱验证码"
        };
        return SendAsync(email, subject,
            $"您的验证码是：{code}。{AuthSecurity.EmailCodeLifetimeMinutes} 分钟内有效，请勿向他人提供。如非本人操作，请忽略此邮件。",
            cancellationToken, VerificationCodeEmailTemplate.Render(subject, code));
    }

    public Task SendSecurityNoticeAsync(string email, string subject, string body, CancellationToken cancellationToken) =>
        SendAsync(email, subject, body, cancellationToken);

    private async Task SendAsync(string email, string subject, string body, CancellationToken cancellationToken,
        string? htmlBody = null)
    {
        // Explicit development pickup remains available for isolated tests. Codes are never logged.
        if (environment.IsDevelopment() && configuration["Email:Mode"] == "Pickup")
        {
            var folder = configuration["Email:PickupDirectory"] ??
                Path.Combine(environment.ContentRootPath, ".artifacts", "mail");
            Directory.CreateDirectory(folder);
            using var message = new MailMessage("development@focustime.local", email, subject, body);
            if (htmlBody is not null)
                message.AlternateViews.Add(AlternateView.CreateAlternateViewFromString(htmlBody, Encoding.UTF8, "text/html"));
            using var pickup = new System.Net.Mail.SmtpClient
            {
                DeliveryMethod = SmtpDeliveryMethod.SpecifiedPickupDirectory,
                PickupDirectoryLocation = folder
            };
            await pickup.SendMailAsync(message, cancellationToken);
            return;
        }

        var host = configuration["Email:Host"];
        var username = configuration["Email:Username"];
        // This credential is accepted only from the backend process environment.
        var password = Environment.GetEnvironmentVariable("Email__Password");
        if (!string.Equals(configuration["Email:Mode"], "Smtp", StringComparison.OrdinalIgnoreCase) ||
            string.IsNullOrWhiteSpace(host) || string.IsNullOrWhiteSpace(username) || string.IsNullOrWhiteSpace(password) ||
            !MailboxAddress.TryParse(configuration["Email:From"], out var from) ||
            !MailboxAddress.TryParse(email, out var recipient))
            throw Unavailable();

        var security = configuration["Email:Security"] switch
        {
            "SslOnConnect" => SecureSocketOptions.SslOnConnect,
            "StartTls" => SecureSocketOptions.StartTls,
            _ => throw Unavailable()
        };
        if (!int.TryParse(configuration["Email:Port"], out var port) || port is < 1 or > 65535)
            throw Unavailable();

        from.Name = configuration["Email:FromName"] ?? "";
        var messageToSend = new MimeMessage();
        messageToSend.From.Add(from);
        messageToSend.To.Add(recipient);
        messageToSend.Subject = subject;
        messageToSend.Body = new BodyBuilder { TextBody = body, HtmlBody = htmlBody }.ToMessageBody();

        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(15));
        using var smtp = new SmtpClient { Timeout = 15000, CheckCertificateRevocation = true };
        try
        {
            await smtp.ConnectAsync(host, port, security, timeout.Token);
            await smtp.AuthenticateAsync(username, password, timeout.Token);
            await smtp.SendAsync(messageToSend, timeout.Token);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            logger.LogWarning("SMTP delivery timed out.");
            throw Unavailable();
        }
        catch (Exception error) when (error is MailKit.Net.Smtp.SmtpCommandException or
            MailKit.Net.Smtp.SmtpProtocolException or MailKit.Security.AuthenticationException or
            MailKit.Security.SslHandshakeException or MailKit.Security.SaslException or
            System.Security.Authentication.AuthenticationException or IOException or
            System.Net.Sockets.SocketException or NotSupportedException)
        {
            // SMTP replies can contain recipients, credentials or message data.
            logger.LogWarning("SMTP delivery failed ({FailureType}).", error.GetType().Name);
            throw Unavailable();
        }

        // The server has accepted the message. A failed QUIT must not trigger a duplicate send.
        try { await smtp.DisconnectAsync(true, timeout.Token); }
        catch (Exception error) when (error is IOException or OperationCanceledException or
            MailKit.Net.Smtp.SmtpProtocolException or MailKit.Net.Smtp.SmtpCommandException)
        {
            logger.LogWarning("SMTP disconnect failed after message acceptance ({FailureType}).", error.GetType().Name);
        }
    }

    private static AuthFault Unavailable() =>
        new(503, "email_unavailable", "Email delivery is unavailable. Please retry after the email cooldown.");
}
