# Linux 演练环境一键更换 IP

在 Ubuntu 上运行脚本，自动检测当前默认网卡的 IPv4 地址，并更新当前已部署的 API、网站和管理后台：

```bash
cd ~/FocusTime_Server
sudo python3 scripts/set-linux-lab-ip.py
```

也可以手动指定本机已分配的地址，或先预演：

```bash
sudo python3 scripts/set-linux-lab-ip.py 192.168.1.13 --dry-run
sudo python3 scripts/set-linux-lab-ip.py 192.168.1.13
```

脚本针对目前的 `focustime_server-api-1`、`focustime_website-web-1`、`focustime_website-website-1` 及可选的 `focustime_admin-admin-1`，从 Docker 标签读取 Compose 项目和配置路径，从挂载信息定位 Nginx 配置和 HTTPS 证书。文件名或项目布局有变化时，应先预演并确认目标。

处理内容包括 API 的 5080 端口绑定、Nginx 的旧 IP 和 API 转发、网站的 API 地址及 Origin、Node 的公开证书挂载和 `NODE_EXTRA_CA_CERTS`。API 同时监听本机回环地址和指定的网卡地址。证书仍覆盖当前 IP 且剩余有效期超过一天时复用原证书，换 IP 时生成新的测试证书。网站 HTTPS 端口沿用当前的 8443。

配置和证书备份保存到后端 `.artifacts/linux-lab-ip/`，该目录仅 root 可访问。脚本使用 Compose 解析后的配置生成私有 JSON 部署文件，并保存原始 Compose 文件位置供下次重新读取。私有部署文件可能包含数据库密码，必须保留在本地。原数据库卷名称和内容沿用现有部署，脚本仅重新创建 API、网站和管理后台服务，现有数据库容器继续运行。

以后换 IP 或需要按这套配置重新启动应用，继续运行此脚本。直接运行原目录的 `docker compose up` 会使用原 Compose 文件，可能恢复旧地址。脚本生成的文件都在后端的 `.artifacts` 内，不应提交到 Git。

应用前校验生成的 Compose 配置，应用后检查 API 和数据库就绪、Nginx 配置、HTTPS 网站，以及 Node 到 API 的证书验证。任何步骤失败都会返回非零退出码，并保留备份；脚本没有自动回滚，需结合输出检查后重试。重建网站容器会清空当前进程内的网站登录会话，需要重新登录。

浏览器所在电脑仍需信任新生成的公开测试证书；Windows 的 SSH 转发也需要在连接目标变更后重连。例如在 Windows PowerShell 运行：

```powershell
ssh -N -L 127.0.0.1:5080:127.0.0.1:5080 jingcai@192.168.1.13
```

运行上述转发前需退出使用同一本机端口的旧 SSH 转发。正式部署使用域名和受信任的 HTTPS 证书时，应使用正式部署配置。

离线测试：

```bash
python3 -m unittest discover -s tests/linux_lab -v
```
