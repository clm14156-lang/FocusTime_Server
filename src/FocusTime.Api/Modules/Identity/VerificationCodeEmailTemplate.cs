using System.Net;

namespace FocusTime.Api.Modules.Identity;

internal static class VerificationCodeEmailTemplate
{
    public static string Render(string subject, string code)
    {
        var title = WebUtility.HtmlEncode(subject);
        var safeCode = WebUtility.HtmlEncode(code);
        return $"""
            <!DOCTYPE html>
            <html lang="zh-CN">
            <head>
              <meta charset="utf-8">
              <meta name="viewport" content="width=device-width, initial-scale=1.0">
              <title>{title}</title>
            </head>
            <body style="margin:0;padding:0;width:100%;background-color:#f4f5f7;color:#263247;font-family:-apple-system,BlinkMacSystemFont,'Segoe UI','Microsoft YaHei',Arial,sans-serif;-webkit-text-size-adjust:100%;">
              <table role="presentation" width="100%" cellpadding="0" cellspacing="0" border="0" bgcolor="#f4f5f7" style="width:100%;background-color:#f4f5f7;border-collapse:collapse;">
                <tr>
                  <td align="center" style="padding:32px 16px;">
                    <table role="presentation" width="100%" cellpadding="0" cellspacing="0" border="0" bgcolor="#ffffff" style="width:100%;max-width:560px;background-color:#ffffff;border:1px solid #e8ebf0;border-top:4px solid #ff8a00;border-radius:12px;">
                      <tr>
                        <td style="padding:28px 24px 20px;border-bottom:1px solid #eef0f3;">
                          <p style="margin:0;color:#ff8a00;font-size:24px;line-height:34px;font-weight:700;">一念时光</p>
                          <p style="margin:6px 0 0;color:#7a8494;font-size:13px;line-height:22px;">专注当下，让每一刻都有意义</p>
                        </td>
                      </tr>
                      <tr>
                        <td style="padding:28px 24px;">
                          <h1 style="margin:0 0 16px;color:#263247;font-size:20px;line-height:30px;font-weight:700;">{title}</h1>
                          <p style="margin:0 0 20px;color:#596579;font-size:15px;line-height:26px;">您好，请使用以下验证码完成本次操作：</p>
                          <table role="presentation" width="100%" cellpadding="0" cellspacing="0" border="0" style="width:100%;border-collapse:collapse;">
                            <tr>
                              <td align="center" bgcolor="#fff3e6" style="padding:22px 12px;background-color:#fff3e6;border:1px solid #ffe0b8;border-radius:8px;color:#d96500;font-size:32px;line-height:44px;font-weight:700;letter-spacing:6px;text-align:center;">{safeCode}</td>
                            </tr>
                          </table>
                          <p style="margin:16px 0 24px;color:#596579;font-size:14px;line-height:24px;text-align:center;">验证码 <strong style="color:#d96500;font-weight:700;">{AuthSecurity.EmailCodeLifetimeMinutes} 分钟</strong>内有效，请及时使用。</p>
                          <p style="margin:0;padding:16px;background-color:#f7f8fa;border-radius:8px;color:#697386;font-size:13px;line-height:24px;"><strong style="color:#465267;">安全提醒</strong><br>请勿将验证码告知他人，一念时光团队不会向您索取验证码。<br>如非本人操作，请忽略此邮件。</p>
                        </td>
                      </tr>
                      <tr>
                        <td style="padding:20px 24px 24px;border-top:1px solid #eef0f3;">
                          <p style="margin:0 0 6px;color:#465267;font-size:14px;line-height:24px;font-weight:700;">一念时光团队</p>
                          <p style="margin:0;color:#8b93a1;font-size:12px;line-height:22px;">此邮件由系统自动发送，请勿回复</p>
                        </td>
                      </tr>
                    </table>
                  </td>
                </tr>
              </table>
            </body>
            </html>
            """;
    }
}
