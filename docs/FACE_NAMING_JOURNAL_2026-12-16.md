# 待命名人脸创建人物的两阶段提交

账户图库在「待命名人物组」或单张人脸上创建人物并归类时，先把名称和人脸标识写入本机操作日志，随后从当前列表移走相应卡片。刷新时继续隐藏待提交的人脸。后台按序提交，断线或重启后以原操作编号续传。

IndexService 在同一事务中创建人物、更新人脸归属并写入操作回执。相同操作编号重试时返回原回执。人物条目随回执写入镜像。重名或索引版本变化时进入复核，GUI 重新加载列表。

未发送时按 Ctrl+Z 可取消整条操作。服务端已完成时，Ctrl+Z 恢复人脸的原归属并保留已创建的人物。仍使用数据库 schema 95。

Windows x64 Release 路径为 `G:/picer/artifacts/face-naming-journal-20261216/gui/Picer.App.exe`。

- Windows x64 Release DLL SHA-256 为 71F8F37CB88A1CD7222B084A78C5E80E66BF1459A225D8DEC6BC51C6B994A626。
- Linux x64 Release 构建路径为 G:/picer/artifacts/face-naming-journal-20261216/linux-x64/Picer.IndexService，DLL SHA-256 为 86899ED562A0DAF839E98CCB7DF6A34E80D2DC31FEA02EEE1EED65DBA3911641。
