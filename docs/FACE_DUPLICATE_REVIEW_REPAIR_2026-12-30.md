# 2026-12-30 历史人脸拒绝记录补齐与重复复核归档

实现提交 6d39c08。经用户授权，核对本机镜像与生产空间的原始成功回执、当前归属、模型、索引代次和版本。73 条历史复核均能找到更早、请求完全相同的成功操作。其中 32 条在 12 月 18 日 09:21 提交，早于拒绝建议功能部署，原回执只有人脸归属。其余 41 条已有拒绝记录。

本机镜像目录下 backups/before-review-repair-20261230.db 为 SQLite 在线备份，已通过 quick_check 和范围核对。一次性维护程序经本机已授权账号，通过既有带代次和因果版本校验的 metadata-edits 接口提交 32 条 face-rejection。限定无现存拒绝或取消版本的记录，逐条校验云端分配的版本及回执。未改变归属，未重写历史回执，未重新训练。生产库只读复查 73 条均有对应拒绝关系，归属、模型与原始版本一致。本机合并后核对结果相同。

新版账号同步合并后检查同代次、相同请求的历史重复操作。只有原成功回执和当前确认归属相符、冲突已关闭、无待处理元数据冲突、拒绝关系存在且两项版本与本轮云端返回匹配，才把重复项改为 archived-duplicate。保留原请求和成功操作。缺少拒绝记录时不会自动补写。自动归档不参与撤销。

18 项专项测试通过，未跑全量回归。正式 GUI 进程 16708，开始菜单和实际运行路径一致。UI Automation 验收待分类 2、待提交 0、复核 0、重复归档 73。保存成功的分类历史仍为 893 条。无关的两条人脸状态冲突未动。旧 GUI 退出中断一轮后台拉取，新版已重新同步人脸数据。

Windows x64 自包含 Release 位于 G:\picer\artifacts\resolved-20261230\gui\Picer.App.exe。SHA-256 如下。

- Picer.App.exe DE9FD1AC6B6A722C3BED5745F4D028276ECD048F8346C11F53BED40B944A304C
- Picer.App.dll 8C4958A76B0F323F28020AE968F75EB07E0A0441FB4EC67EA4B58E18407A5AFA
- Picer.Core.dll A234E862E74054260E8B66424D1AA71CEF044457188079F054777FA138EFDB6C
- [中转站下载](https://catown.cloud/picer/Picer-GUI-win-x64-resolved-20261230.zip) 对应 G:\picer\artifacts\resolved-20261230\Picer-GUI-win-x64-resolved-20261230.zip，不含离线 runtime。完整下载 HTTP 200，154134657 字节，SHA-256 一致，为 b1749e068b92e848362f9b6591ac6cc6b7c843bcc762e65014e8a58b196ec11b。
