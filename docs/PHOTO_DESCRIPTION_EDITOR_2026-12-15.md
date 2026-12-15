# 照片描述与人物手工编辑

在照片网格右键选择「编辑照片描述与人物…」可新增或修改描述，逐行补充人物姓名。手工人物随描述版本保存在索引中，参加文字检索，并与识别确认的人物一起显示在图片信息中。自动分析保留独立版本和识别记录，最新人工描述优先显示。

- 源码提交 `9d1e697`。隔离索引通过手工描述新增、同步回读、后续自动描述保留手工结果、仅补充姓名的回归。桌面回归验证编辑窗口能提交描述和人物名单。
- Windows x64 自包含 Release 1.6.5 为 `G:\picer\artifacts\photo-description-20261215\gui\Picer.App.exe`，SHA-256 `052BEEB4E68B16FBE861B4AE5DC9DB9A59FDC2D29E62B0839AFAEE6C026DA9E8`。同目录 DLL 的 SHA-256 为 `FD3664164A9F86B58EE3455A4AD22787B58BF18ED795F09F3CB5AA186CB9076E`。隔离启动、响应和正常退出通过。G 盘入口与开始菜单指向新版，原入口保存在构建根目录的 `shortcuts-before`。
- Linux x64 Release 为 `G:\picer\artifacts\photo-description-20261215\server\20261215T022053779Z\publish\Picer.IndexService`，SHA-256 `b4dc022bcfd624ee03e795bdba0c94c8f1016f6d05fcdc78cb08a425eee517b8`。生产部署 `20261215T022053779Z` 通过健康版本检查，五库备份在 `/opt/picer-index.backup-20261215T022053779Z`。分类原作业续跑，保留 2 路配置与 10,000 次上限，Relay 在线 1 台。
