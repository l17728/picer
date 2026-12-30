# Picer 文档导航

2026-12-30 更新。文档按源码现状、使用说明和历史证据阅读。以[当前能力与验证状态](CURRENT_CAPABILITIES_2026-10-09.md)和[开发计划](DEVELOPMENT_PLAN.md)判断哪些功能已经实现、验证或部署；历史报告中的“当前”“未完成”和旧测试数量仅指报告编写时。

新用户请先看[安装指南](RELEASE_GUIDE.md)和[新电脑登录与排障](LOCAL_ACCOUNT_REMOTE_GUI_GUIDE.md)。Windows 客户端见 [v1.6.7 发布记录](RELEASE_1_6_7_2026-12-18.md)。生产 IndexService 的版本和 12 月 28 日登录结果见[双域名部署与实机验证](INDEX_SERVICE_ALTERNATE_ORIGIN_2026-12-27.md)。四项真实质量与硬件验收仍暂停。

## 当前说明

| 文档 | 用途 |
|---|---|
| [发布安装指南](RELEASE_GUIDE.md) | GUI/代理安装器、角色依赖、首次配对和服务器配置 |
| [用户指南](USER_GUIDE.md) | 安装、目录照片和视频描述、搜索、移动修复、手动清除 |
| [产品设计](PRODUCT_DESIGN.md) | 用户流程、功能范围和交互约束 |
| [架构规格](SDD.md) | 数据模型、同步、模型服务、安全边界和数据库迁移 |
| [开发计划](DEVELOPMENT_PLAN.md) | 已完成代码、性能交付与暂停的真实环境验收 |
| [性能说明](PERFORMANCE.md) | 扫描、并发、缓存和性能验证范围 |
| [服务部署说明](../server/README.md) | ModelServer 与 IndexService 的部署和配置 |
| [Linux 升级流程](INDEX_SERVICE_AUTOMATED_UPGRADE_2026-09-30.md) | 备份、升级、健康检查和回滚 |
| [仓库协作约定](../AGENTS.md) | 构建、测试和架构不变量 |
| [全部历史报告](ARCHIVE_INDEX.md) | 按日期浏览保留的设计、修复、评审与验收证据 |
| [缩略图窗口全量预取](THUMBNAIL_FULL_WINDOW_PREFETCH_2026-12-30.md) | 当前 GUI 更新包、持续预取行为、构建哈希和发布核验 |
| [历史文档刷新记录](DOCUMENTATION_REFRESH_2026-10-10.md) | 2026-10-10 文档校对范围和当时的检查证据 |

## 账户系统设计与当前开发

- [账号、空间与设备授权设计](ACCOUNT_SPACE_DEVICE_AUTH_SDD_2026-10-12.md)：方案与专家评审基线；账号门户、多租户空间与逐设备授权已经启用。
- [一键配置设计](ONE_CLICK_SERVICE_BOOTSTRAP_SDD_2026-11-14.md)与[实现记录](ONE_CLICK_SERVICE_BOOTSTRAP_IMPLEMENTATION_2026-11-14.md)列出设计目标及实际交付差异。
- [账号、空间与设备授权实现记录](ACCOUNT_SPACE_DEVICE_AUTH_IMPLEMENTATION_2026-10-13.md)：记录候选实现范围、已验证项及发布门禁。

- [跨电脑接入建议方案](ACCOUNT_SPACE_DEVICE_AUTH_PROPOSAL_2026-10-12.md)：登录、照片空间、设备授权与产品流程。
- [账号、空间与设备授权 SDD 1.0](ACCOUNT_SPACE_DEVICE_AUTH_SDD_2026-10-12.md)：权限、协议、数据同步、迁移恢复、并发和验收契约。
- [专家评审汇总](ACCOUNT_SPACE_DEVICE_AUTH_REVIEW_2026-10-12.md)：三个独立代理覆盖多领域，23项发现修订复核关闭；不代表代码已实现。

## 最近实现与验证

- [缩略图窗口全量预取（2026-12-30）](THUMBNAIL_FULL_WINDOW_PREFETCH_2026-12-30.md)：本地与远程缩略图页面覆盖当前已加载结果集；GUI-only 更新包已发布并核验，目标电脑现场验收仍待完成。
- [七项性能与后台维护改造](PERFORMANCE_FOLLOWUP_IMPLEMENTATION_2026-10-10.md)：缓存锁、并发预读、小 Range、连接复用、源端预处理、缩略图优先和独立后台检查，本次发布证据集中记录于此。

- [远程媒体实施与验收](MEDIA_STREAMING_IMPLEMENTATION_2026-10-10.md)：保留 v1.3.5 的照片预览、二进制 Range、播放器策略、639 单元/88 桌面测试及当时的部署证据；v1.4.0 新增交付以本版记录为准。
- [收尾文档基线 CI](https://github.com/l17728/picer/actions/runs/38045197905)：33ae018 的 639 单元、88 桌面通过；后续文档更新各自的 CI 结果不回写成发布标签的测试身份。
- [当前能力状态](CURRENT_CAPABILITIES_2026-10-09.md)：本机五处程序、ModelServer、远端 IndexService 及三数据库 schema 45 的验证状态。
- [性能说明](PERFORMANCE.md)：已实现的远程媒体读取与播放、测量条件及验收边界。
- [历史安装实现与验收](INSTALLER_IMPLEMENTATION_2026-10-10.md)：v1.2.1 安装器、首次配对、离线资产及历史发布证据。
- [历史发布部署](RELEASE_DEPLOYMENT_2026-10-09.md)：v1.1.2 已发布及此前 CI、备份、部署证据。
- [视频 USN 修复](VIDEO_HASH_USN_FIX_2026-10-09.md)、[代码复查](RESIDUAL_CODE_FIXES_2026-10-09.md)、[四项代码补齐](REMAINING_CODE_IMPLEMENTATION_2026-10-09.md)：此前已实现能力的历史证据。

## 历史文档的使用规则

带日期的设计、计划和实施报告保留原始事实，页首说明被哪些实现替代。旧版 schema、测试数量、进程 PID、安装目录或“尚未实现”不能直接作为当前运行状态。历史报告中的 `artifacts/` 路径指本机验证证据，构建产物不随仓库提交。

人脸质量、人工 ASR 对照、真人 AEC3、低显存四项旧 P2 验收仍暂停；代码完成、包可启动和真实模型质量达标是不同结论。发布必须另外记录来源提交、部署位置、备份、数据库版本及健康检查。

最新维护变更：[v1.5.6 发布记录](RELEASE_1_5_6_2026-10-20.md)及[目录描述流式发现与媒体通道可靠性修复](DESCRIPTION_STREAMING_RELIABILITY_2026-10-13.md)；此前记录见[目录描述解耦与性能复查](DIRECTORY_DESCRIPTION_SEPARATION_2026-10-10.md)。源码、Release 和生产安装版本分别记录。
