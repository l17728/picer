# IndexService 双域名一键配置（2026-12-27）

## 故障与处理

原服务仅接受 PICER_INDEX_PUBLIC_ORIGIN 指定的 HTTPS 地址。通过 catown.cloud:8445 请求 /identity/service 时，服务在登录前就返回 HTTP 400。

保留主地址 https://47-103-99-229.sslip.io:8445，新增可选环境变量 PICER_INDEX_ALTERNATE_ORIGIN，值为 https://catown.cloud:8445。容器部署时需将该变量传入 IndexService 容器。未设置时仅接受主地址。两个地址共用服务标识、证书、签名密钥和账号数据，无需更新 GUI 或更换已有设备凭据。

服务对 HTTPS 域名和端口做完整匹配。服务发现、浏览器审批、设备认证文件和 DPoP 请求校验均使用本次请求匹配的配置值。未授权的主机名或错误端口继续返回 400。撤销备用地址前，应先将使用该地址的设备重新配置到主地址。

## 验收范围

AccountPortalTests 分别使用主地址与备用地址，覆盖 HTTPS 服务发现、账号注册、浏览器审批、设备激活、空间读取、撤销和一键配置签发。测试使用隔离账号与临时数据库。

## 正式构建

- 源码提交 fa18c617d126，Release linux-x64，自包含单文件。
- 服务程序 G:\picer\artifacts\catown-20261227\20261227T064028348Z\publish\Picer.IndexService
- 程序 SHA-256 为 88a0c988eaa94d696a6301e9f0e111ea6dd65d7584c9b772c020f110e68536c3。
- 部署包 G:\picer\artifacts\catown-20261227\picer-index-20261227T064028348Z.zip
- 部署包 SHA-256 为 66659dc9fe0af8357f68488dcb6ad8202fe19c05d5056f83721797987a71c7fc。
- Debug 定向测试 AccountPortalTests 和 AccountAuthorizationTests 共 41 项通过，0 失败，0 跳过。未重新构建 GUI。本节记录打包结果，不代表已部署。

## 生产部署与验证

2026-12-27 部署 20261227T064028348Z。生产程序 /opt/picer-index/Picer.IndexService 的 SHA-256 与上述正式构建一致。部署器在停写期间备份 5 个数据库，回滚目录为 /opt/picer-index.backup-20261227T064028348Z。新增 /etc/systemd/system/picer-index.service.d/94-catown-20261227.conf，保留原容器参数，并传入备用地址。回退至旧程序时一并撤销该配置并重新加载 systemd。

服务已启动。两个域名在服务器本机的服务发现、健康检查及版本接口均返回 200，两者的服务标识、签名公钥、证书公钥一致，证书指纹与升级前相同。直接 IP 和错误端口均返回 400。

Windows 公网 .NET 8 探针验证 catown.cloud:8445 服务发现与健康检查成功。旧 sslip.io 域名在同一网络 TLS 握手中断，服务器本机指定该域名作为 SNI 可返回 200。未验证现有设备自动重连或使用真实账号登录。

## 2026-12-28 新电脑登录复验

使用 v1.6.7 和 `https://catown.cloud:8445`。下表按北京时间列出生产日志结果。

| 时间 | 服务发现 | 账号登录 | 设备注册 | 凭据兑换 | 激活 |
| --- | --- | --- | --- | --- | --- |
| 19:55:30–31 | 200 | 200 | 200 | 400 | 未执行 |
| 20:16:36–37 | 200 | 200 | 200 | 200 | 200 |

用户同步 Windows 时间后重试并确认成功。服务器已启用 NTP。设备证明允许的时差为 60 秒，首次失败时缺少精确时差与具体校验失败原因，不能仅凭 400 确认时钟偏差。

旧域名的公网直连测试在 TLS 握手阶段收到连接重置。同一 IP 使用 catown.cloud 握手成功，服务器本机两个域名均可用。尚未定位重置来源。此次验证覆盖新设备登录与激活，未复验旧设备自动重连。操作步骤见[新电脑登录与排障](LOCAL_ACCOUNT_REMOTE_GUI_GUIDE.md)。
