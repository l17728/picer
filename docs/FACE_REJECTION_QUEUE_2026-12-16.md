# 拒绝自动人脸建议的两阶段提交（2026-12-16）

账户图库「不是此人」和命令入口共用人脸操作日志。GUI 先写入独立日志，当前推荐卡片随即移出。后续按序提交给 IndexService，断线或重启后重发原操作编号。服务端写入针对该人物的拒绝记录并移除同一自动建议，在同一事务记录回执。若该归属已被人工确认，返回冲突交由 GUI 复核。

同一个操作编号重发时复用原回执。已提交的拒绝使用现有 Ctrl+Z 流程撤销并校验人脸状态版本。未发送的操作可取消。使用既有 schema 95。

- Windows x64 严格 Release 路径为 G:/picer/artifacts/face-rejection-queue-20261216/gui/Picer.App.exe，应用 DLL 的 SHA-256 为 F3261DF3D69C303B5FDADC94FA980411AC80A8727AAB2EFB330E7076516ABCFE。
- Linux x64 严格 Release 路径为 G:/picer/artifacts/face-rejection-queue-20261216/linux-x64/Picer.IndexService，应用 DLL 的 SHA-256 为 01414FF0E2B24DE48E1EF9EC67A5F1F506F97CD669F12CCE3B82286C64BC5E17。

## 生产上线

- 20 项定向回归通过，覆盖日志先于网络写入、重复提交、过期建议冲突、撤销和旧库迁移。
- IndexService 已部署提交 `98d46db63c38`，部署编号为 `20261216T094554002Z`。正式 Linux 单文件为 `G:/picer/artifacts/face-rejection-production-20261216/20261216T094554002Z/publish/Picer.IndexService`，SHA-256 为 `a4131fa6740659208bbbdbefd1b326e3b0138f44f98c638407e5967e1bb0ecbc`。五个数据库的停写备份位于 `/opt/picer-index.backup-20261216T094554002Z`。
- 生产凭据探测提交不存在的人脸，服务返回分类冲突，探测未修改实际人脸记录。真实拒绝、重放和撤销使用隔离数据验证。
- 原分类作业已续跑，生产配置为四路并发且不限制模型调用次数。
- GUI 已正常切换到上述 Release 路径，验证了主窗口可响应，并更新开始菜单快捷方式。
