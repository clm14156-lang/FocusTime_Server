# 客户端更新接口（第一阶段：后端）

本模块将现有文件级更新源接入腾讯云 COS。接口无需登录、会员资格或数据库访问。客户端增量更新引擎、清单格式及签名算法保持不变。本次未部署，也未启用真实更新源；默认 Enabled=false。

## 接口

### GET /api/v1/client-updates/latest

可选参数 platform=win-x64、channel=stable；其他值返回 400。

返回原有 latest.json 的三个字段，不增加签名 URL、不重写 manifest：

    {"version":"1.2.3","manifest":"1.2.3/manifest.json","signature":"1.2.3/manifest.sig"}

服务端仅在版本已登记且该版本清单的原始字节通过 RSA-PSS/SHA-256 验签后返回。版本判断、minUpdaterVersion 判断仍由现有客户端负责。

### POST /api/v1/client-updates/download-url

    {"download":"1.2.3/files/client/FocusApp.exe"}

可选 platform、channel 与上面相同。返回仅有 url、expiresAtUtc：

    {"url":"https://<固定COS域名>/<对象路径>?<COS签名参数>","expiresAtUtc":"<UTC时间>"}

- URL 为 HTTPS GET 签名，Host 参与签名，有效期固定 600 秒，调用方不能调整。
- COS 协议要求 URL 中包含 q-ak（SecretId 标识），已获用户确认；不单独下发 SecretId，不包含 SecretKey。
- 已发布版本中的 manifest.json、manifest.sig、清单 files[].download 及可选 fullInstaller.download 可申请链接。
- 不允许申请 latest.json 链接；latest 经上面的检查接口获取。
- 不接受桶名、域名、Region、完整 URL、前缀或额外字段；不提供任意对象签名。
- 所有响应 no-store。错误采用项目现有 ProblemDetails：400 参数错误、404 未发布/未列入白名单、429 限流（Retry-After）、503 未启用/配置缺失/上游或清单异常。
- 请求正文仍受项目统一大小限制。未知接口路径仍按既有限流处理。

## 配置与凭据

固定存储位置：

    Bucket: yinianshiguang-download-1258833567
    Region: ap-chengdu
    Prefix: updates/stable/win-x64/

通过服务进程环境变量或现有安全配置提供：

| 配置 | 作用 |
| --- | --- |
| COS_SECRET_ID / COS_SECRET_KEY | cos-download-user 下载子账号的凭据；不写入仓库或日志 |
| ClientUpdates__SecretId / ClientUpdates__SecretKey | 安全配置使用的替代键，优先于 COS_SECRET_*；选一组使用 |
| ClientUpdates__Enabled | 配置完成后设 true |
| ClientUpdates__PublicKeyPem | 现有发布私钥对应的 RSA 公钥 PEM（至少 3072 位）；须与客户端信任公钥一致 |
| ClientUpdates__PublishedVersions__0、__1… | 显式登记的已发布版本，最多 256 个；不能仅凭 COS 上存在文件就视为已发布 |
| ClientUpdates__MetadataCacheSeconds | 元数据缓存 1–300 秒，默认 60 |
| ClientUpdates__CheckPermitLimit | 每 IP 每分钟更新检查次数，默认 60，范围 1–10000 |
| ClientUpdates__DownloadPermitLimit | 每 IP 每分钟签链次数，默认 1200，范围 1–10000 |

该实现与已验证的下载子账号长期密钥方式一致，拒绝混入 COS_SESSION_TOKEN；如将来改为 STS 凭据，需要单独适配。代码不读取 F 盘测试项目的密钥文件、不调用 CAM/STS 或云函数，不改变其权限。

仅赋予下载子账号固定前缀下必要的 GetObject 权限；本模块不需要 List/Put/Delete 权限。账号身份和 CAM 权限需由部署方核验，服务端不凭 SecretId 自动推断账号身份。PublicKeyPem 是公钥，不应配置发布私钥。

环境变量变更需重启进程；若使用支持热更新的安全配置提供程序，已登记版本撤回和关闭开关会在下一次请求重新检查。已发出的 COS 链接最长仍可用 10 分钟，登记撤回不能单独撤销它。

## 原有目录和发布流程

    updates/stable/win-x64/
      latest.json
      1.2.3/
        manifest.json
        manifest.sig
        files/
          client/<原相对路径>
          service/<原相对路径>
        installer.exe             # 可选

继续使用现有客户端发布脚本生成原始清单和 RSA-PSS/SHA-256 签名。服务端验签原始清单字节，不重新序列化后验签，不改变 manifest.sig。

1. 用现有发布脚本构建版本，在本地验证文件 SHA-256 与清单/签名。
2. 上传整个版本目录到固定前缀，保持版本目录不可变；核对所有对象存在且内容正确。
3. 将该版本加入 PublishedVersions；同步到所有 API 实例。
4. 最后上传 latest.json 指向新版本。缓存最多延迟 MetadataCacheSeconds 生效。
5. 保留上一版本的登记及对象供已开始的更新继续下载；撤回版本时先移除登记，必要时回退 latest。

服务端只为符合现有目录规则的下载字段授权，且检查路径穿越、URL/编码绕过、Windows 保留名、重复路径、文件与目录冲突、清单大小和文件大小上限。COS 大小写敏感，download 必须精确匹配。清单中的客户端路径按 Windows 规则检查重复。

latest.json 本身保持现有未签名索引格式。它只能选择已登记且验签通过的版本；客户端仍需执行现有的版本比较和防降级逻辑。

## 独立限流与运行行为

仅匹配到这两个控制器端点的请求绕过现有全局额度，分别执行更新检查、下载签链的独立固定窗口限流；它们不消耗登录/会员/专注接口的既有额度，反之亦然。无排队。下载额度较高以支持文件级连续申请；客户端下一阶段应逐文件申请并及时下载，收到 429 按 Retry-After 退避，不预先缓存整版所有链接。

限流按当前连接来源 IP、单 API 实例计数。公网反向代理部署前需沿用项目经核验的可信代理/IP 配置；多实例如需共享总限额，应后续采用共享存储。本阶段不改公网代理配置。

元数据由服务端使用相同 GET 签链机制读取，禁止重定向、Cookie 及压缩响应，15 秒总超时、流式字节数上限；缓存只存已解析索引及验签后的文件白名单。HttpClient 请求日志已关闭，异常转换为无内部详情的通用错误，避免完整签名 URL 被记录。不要额外启用请求/响应正文日志或 HTTP 诊断导出完整 URL；反向代理不得缓存接口响应。

元数据最多缓存 8 项；失败不缓存。版本登记不是上传工具：不会扫描桶或自动公布新版本；不负责确认已登记的大文件实际存在，发布时必须核对。客户端下载后继续执行原有 SHA-256 与签名验证。

## 自动化测试

    .\.tools\dotnet\dotnet.exe test tests\FocusTime.Api.Tests\FocusTime.Api.Tests.csproj --filter "FullyQualifiedName~ClientUpdate"

正式测试使用虚构凭据、测试生成的 RSA 密钥、内存 COS 替身和不可用数据库地址，不访问真实 COS，不写真实用户数据。覆盖游客接口、原有合同、白名单、版本登记/撤回、清单验签、路径安全、错误脱敏、读取上限、连续/并发签链及独立限流。

签链测试向量来自 F:\wz\cos-download-test 已验证的 cos-nodejs-sdk-v5 3.0.0，通过固定 KeyTime 和虚构 test-id/test-key 生成，覆盖 ASCII、中文空格和特殊字符；运行后端不依赖 Node 或 F 盘。COS 请求的 HMAC-SHA1 是其协议算法，与更新清单的 RSA-PSS/SHA-256 分开。

下一阶段先在隔离环境注入下载子账号凭据与真实发布公钥，登记一个测试版本，验证真实下载、600 秒过期及实际对象权限。之后再在客户端新增后端更新源适配，将 OpenReadAsync 的相对 download 字段换取临时链接；继续复用现有验签、校验、复用、准备和应用逻辑。
