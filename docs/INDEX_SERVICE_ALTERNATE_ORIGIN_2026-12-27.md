# IndexService 双域名一键配置（2026-12-27）

## 故障与处理

原服务仅接受 PICER_INDEX_PUBLIC_ORIGIN 指定的 HTTPS 地址。通过 catown.cloud:8445 请求 /identity/service 时，服务在登录前就返回 HTTP 400。

保留主地址 https://47-103-99-229.sslip.io:8445，新增可选环境变量 PICER_INDEX_ALTERNATE_ORIGIN，值为 https://catown.cloud:8445。容器部署时需将该变量传入 IndexService 容器。未设置时仅接受主地址。两个地址共用服务标识、证书、签名密钥和账号数据，无需更新 GUI 或更换已有设备凭据。

服务对 HTTPS 域名和端口做完整匹配。服务发现、浏览器审批、设备认证文件和 DPoP 请求校验均使用本次请求匹配的配置值。未授权的主机名或错误端口继续返回 400。撤销备用地址前，应先将使用该地址的设备重新配置到主地址。

## 验收范围

AccountPortalTests 分别使用主地址与备用地址，覆盖 HTTPS 服务发现、账号注册、浏览器审批、设备激活、空间读取、撤销和一键配置签发。测试使用隔离账号与临时数据库。
