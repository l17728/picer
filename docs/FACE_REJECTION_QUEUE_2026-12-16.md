# 拒绝自动人脸建议的两阶段提交（2026-12-16）

账户图库「不是此人」和命令入口共用人脸操作日志。GUI 先写入独立日志，当前推荐卡片随即移出。后续按序提交给 IndexService，断线或重启后重发原操作编号。服务端写入针对该人物的拒绝记录并移除同一自动建议，在同一事务记录回执。若该归属已被人工确认，返回冲突交由 GUI 复核。

同一个操作编号重发时复用原回执。已提交的拒绝使用现有 Ctrl+Z 流程撤销并校验人脸状态版本。未发送的操作可取消。使用既有 schema 95。

- Windows x64 严格 Release 路径为 G:/picer/artifacts/face-rejection-queue-20261216/gui/Picer.App.exe，应用 DLL 的 SHA-256 为 F3261DF3D69C303B5FDADC94FA980411AC80A8727AAB2EFB330E7076516ABCFE。
- Linux x64 严格 Release 路径为 G:/picer/artifacts/face-rejection-queue-20261216/linux-x64/Picer.IndexService，应用 DLL 的 SHA-256 为 01414FF0E2B24DE48E1EF9EC67A5F1F506F97CD669F12CCE3B82286C64BC5E17。
