# 阿里云 SMTP 邮箱验证码

后端默认使用真实 SMTP。注册和找回密码沿用原验证码表、随机数生成、摘要校验、用途隔离和会话机制。官网接口和 UI 布局无需更改。

## 配置

默认非敏感配置位于 `src/FocusTime.Api/appsettings.json`。

| 变量 | 默认值 |
| --- | --- |
| Email__Mode | Smtp |
| Email__Host | smtpdm.aliyun.com |
| Email__Port | 465 |
| Email__Security | SslOnConnect |
| Email__Username | noreply@mail.yinianshiguang.com |
| Email__From | noreply@mail.yinianshiguang.com |
| Email__FromName | 一念时光 |

`Email__Password` 只从后端进程环境读取。应用配置文件中的 `Email:Password` 不会作为密码来源。SMTP 使用 MailKit、隐式 TLS 和系统证书校验，全流程超时为 15 秒。保留显式 `StartTls` 配置供现有其他 SMTP 服务使用，默认 465 使用 `SslOnConnect`。

不启用 SMTP 协议日志，失败日志只记录异常类型。验证码不输出到日志。开发环境只有显式设置 `Email__Mode=Pickup` 时才会写入本地邮件文件，用于隔离测试，正常启动与 Docker 配置均为 `Smtp`。`Log` 模式会拒绝发送。

## 本地 Windows

可以在 Windows 的“用户环境变量”中添加 `Email__Password`。已有 `scripts/Start-LocalApi.ps1` 会从当前进程或用户环境读取该变量，并传入启动的后端进程。修改变量后需要重启后端。已有运行进程不会自动重新加载密码。

也可只在当前 PowerShell 会话中输入密码并启动后端，密码输入不回显。

```powershell
$smtpSecret = Read-Host '阿里云 SMTP 密码' -AsSecureString
$env:Email__Password = [Net.NetworkCredential]::new('', $smtpSecret).Password
./scripts/Start-LocalApi.ps1 -Port 5082
Remove-Item Env:Email__Password
```

编译并更新本地服务的运行 DLL 后，先使用现有 `Stop-LocalApi.ps1` 停止对应实例，再启动。连接串和认证密钥沿用现有本机服务配置。

## Linux Docker 测试环境

`compose.yaml` 将 SMTP 配置传入 API 容器，启动时要求环境中存在密码。密码不写入源码、Compose YAML 或示例文件。

```sh
cd /home/jingcai/FocusTime_Server
read -rsp '阿里云 SMTP 密码: ' Email__Password
printf '\n'
export Email__Password
sudo --preserve-env=Email__Password docker compose up -d --build api
unset Email__Password
```

本次现有测试机已从旧地址变更为 `192.168.1.8`，官网为 `https://192.168.1.8:8443`。该机器沿用 IP 更新工具生成的 Compose 配置，并增加仅含环境变量占位符的 SMTP 覆盖文件。重建该测试机 API 时，在上面的交互输入并导出密码后使用下列命令。

```sh
sudo --preserve-env=Email__Password docker compose \
  --project-directory /home/jingcai/FocusTime_Server -p focustime_server \
  -f .artifacts/linux-lab-ip/focustime_server.compose.json \
  -f .artifacts/aliyun-smtp/compose.smtp.json up -d --build --no-deps api
```

若其他服务器存在 `compose.override.yaml`，检查其是否覆盖了 `Email__Mode`。最终应为 `Smtp`，并清除原本的 `Pickup` 或 `Log` 覆盖。不要将 `docker compose config`、`docker inspect` 的完整输出写入日志或发送到聊天，因为它们可能展开容器环境变量。

运行中的容器保留启动时注入的环境，后续重建容器仍需在调用 Compose 的进程中提供密码。SMTP 密码应使用阿里云邮件推送中的 SMTP 密码。

## 验证码规则与异常

- 安全随机生成 6 位数字，数据库仅存与用途、邮箱及挑战 ID 绑定的摘要。
- 注册用途为 `register`，找回密码为 `reset`，不同用途无法互相验证。
- 有效期为 10 分钟。邮件文案和注册/找回验证码期限引用同一常量。
- 同一邮箱至少间隔 60 秒，每小时最多 5 次，与账号安全验证码共享额度。
- 最多尝试 5 次。同用途新验证码替代旧验证码，使用后的验证码和重置凭证失效。
- SMTP 失败返回 `503 email_unavailable` 和 `Retry-After: 60`，失败挑战立即失效，同时消耗发送额度。前端保持原有发送失败反馈。
- 找回密码对已注册、未注册及已注销地址投递相同中性文案，成功与失败响应不依赖账号存在性。后续发放重置凭证仍要求账号存在且未注销。
- 普通 HTTP 发送成功表示 SMTP 服务已接受邮件。收件箱投递、垃圾邮件分类仍需人工收信验证。

## HTML 验证码邮件

验证码邮件通过现有 MailKit SMTP 发送，使用 `BodyBuilder` 同时设置 HTML 和纯文本正文，组成 `multipart/alternative` 邮件。支持 HTML 的邮箱展示品牌模板，其他客户端仍可读取原纯文本验证码。开发环境的显式 Pickup 模式同样保留两种正文，方便离线验证。

注册、找回密码、注销账号、验证当前邮箱和验证新邮箱共用 `VerificationCodeEmailTemplate`。模板包含“一念时光”品牌、灰色背景、白色卡片、橙色装饰、32px 加粗居中验证码、有效时间、安全提醒和团队页脚。模板采用表格布局及内联 CSS，限制卡片最大宽度并随窄屏收缩，不加载外部图片、字体或样式。动态内容经过 HTML 编码。

邮件标题和纯文本文案保持原样，有效时间仍引用 `AuthSecurity.EmailCodeLifetimeMinutes`。SMTP 配置、认证及 TLS 校验、验证码生成和校验、限流、错误映射均沿用现有实现。安全通知邮件继续使用原来的纯文本格式。

本次 HTML 升级验证：12 项邮件自动化测试通过，覆盖五种用途的 MIME 和正文、HTML 编码、纯文本安全通知，以及现有 SMTP 模式、TLS 与密码来源检查。已检查桌面 800px 和手机 375px 宽度下的渲染，没有横向溢出，验证码字号、字重及居中符合要求。已通过现有阿里云 SMTP 发出注册和找回密码两封模板测试邮件，服务器均接受；测试邮件中的展示验证码未写入业务挑战，不能用于注册或重置密码。QQ 邮箱实际收件和显示效果以收件人确认为准。

升级源码后，正在运行的后端需要按原部署方式重新构建并重启才能使用新模板，无需数据库迁移或修改邮件配置。

## 真实投递测试

1. 使用专用测试邮箱，在官网注册弹窗发送验证码，确认真实邮件发件人为“一念时光”、地址和有效期正确。
2. 先检查错误码和跨用途码无法通过，再用最新验证码完成注册并确认自动登录。
3. 满 60 秒后进入找回密码，确认收到另一封重置验证码，完成密码重置。
4. 确认原密码失效、新密码可登录，重放验证码或重置凭证失败。
5. 在独立测试数据库执行过期、并发和错误次数测试，避免修改真实用户数据。
6. 对未配置密码、SMTP 无法连接及错误密码进行测试，确认页面显示失败、无成功反馈、后续请求受到限制。

## 修改文件

| 文件 | 修改 |
| --- | --- |
| `src/FocusTime.Api/Modules/Identity/EmailSender.cs`、`src/FocusTime.Api/FocusTime.Api.csproj` | MailKit 465 隐式 TLS、发件人名称、环境变量密码、超时及安全错误映射 |
| `src/FocusTime.Api/Modules/Identity/AccountService.cs`、`AuthSecurity.cs` | 复用验证码机制，共享 10 分钟期限常量，发送失败计入额度，找回密码响应不泄露账号状态 |
| `src/FocusTime.Api/Common/ApiExceptionHandler.cs` | 发送失败响应输出重发等待时间 |
| `src/FocusTime.Api/appsettings.json`、`appsettings.Development.json`、`compose.yaml`、`.env.example`、`scripts/Start-LocalApi.ps1` | 默认真实 SMTP 和本地/Docker 环境变量注入 |
| `tests/FocusTime.Api.Tests/SmtpEmailTests.cs`、`AccountTests.cs`、`AccountSecurityTests.cs` | SMTP 错误、隐式 TLS、密码来源、限流、找回密码隐私和安全回归 |
| `README.md`、`docs/ALIYUN_SMTP.md` | 配置、测试步骤和验证记录 |

本次无需修改网站前端源码或数据库结构。

## 本次验证记录

2026 年 12 月 3 日，本机对阿里云 465 端口的 TLS 连接和 SMTP 认证均通过。测试收件人已人工确认收到注册、找回密码邮件，并回填真实验证码。Chrome 已验证注册成功及自动登录、密码重置、新密码登录和刷新会话。

16 项 PostgreSQL 注册/验证码/账号安全回归通过，覆盖错误验证码、跨用途、过期、重复使用、发送频率、并发、自动登录及安全业务。新增 5 项 SMTP 测试通过，覆盖隐式 TLS 握手开始、无效服务器、配置密码来源及禁用模式拒绝。初次测试发现握手异常未统一转换，已修复并复测通过。实际错误密码认证和无法连接的 SMTP 端口，均经发送适配器返回 `503 email_unavailable`。前端现有注册、找回密码与登录测试通过。

常用本地 5082 API 已备份旧运行文件并更新、启动，健康检查返回 200。真实投递测试在独立数据库中进行，避免创建或重置现有数据库中的真实用户。

Linux 测试机 IP 已通过 Hyper-V 网卡 MAC 地址和原 SSH 主机密钥确认变更为 `192.168.1.8`。已恢复其 Docker 网络与 HTTPS 地址配置，备份原 API 镜像及本次涉及的源码后，在原服务器版本上应用 SMTP 专项补丁并完成镜像构建和 API 重建。后端与官网健康访问均为 200，SMTP 密码直接经加密 SSH 标准输入注入容器环境，服务器的 SMTP 覆盖文件仅含变量占位符。Linux 官网实际发送成功后，重发请求返回 429，收件人已确认收到 Linux 发出的最新测试邮件。完整注册、自动登录、密码重置和新密码登录验证在本地隔离数据库完成，Linux 本轮验证了邮件投递、网页反馈及限流，没有重复执行完整注册/重置。

已验证连接拒绝、无效 TLS 服务器及错误密码。15 秒全流程超时已配置，但未单独做完整超时等待实验或批量压力测试。部署范围仅为本地开发和这台 Linux Docker 测试机。

测试产物位于 `.artifacts/aliyun-smtp/`，官网截图和联调脚本位于官网的 `.preview/aliyun-smtp-live/`。回填的临时验证码文件已在读取后删除，密码始终通过环境变量读取，未写入源码或测试报告。
