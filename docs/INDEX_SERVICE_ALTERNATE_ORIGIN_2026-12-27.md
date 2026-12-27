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
