# 待命名人脸创建人物的两阶段提交

账户图库在「待命名人物组」或单张人脸上创建人物并归类时，先把名称和人脸标识写入本机操作日志，随后从当前列表移走相应卡片。刷新时继续隐藏待提交的人脸。后台按序提交，断线或重启后以原操作编号续传。

IndexService 在同一事务中创建人物、更新人脸归属并写入操作回执。相同操作编号重试时返回原回执。人物条目随回执写入镜像。重名或索引版本变化时进入复核，GUI 重新加载列表。

未发送时按 Ctrl+Z 可取消整条操作。服务端已完成时，Ctrl+Z 恢复人脸的原归属并保留已创建的人物。仍使用数据库 schema 95。

照片人脸队列收到终态回执后通知已打开的人物页，后台重试与首次提交使用同一路径更新列表。需要复核时解除待同步隐藏并显示提示。刷新沿用当前分类视图和原有选择规则。

Ctrl+Z 遇到最新照片操作正在从独立日志导入时，会等待该操作的结果。视频新建人物的待同步日志独立于照片撤销判断。

账户图库可连续按 Ctrl+Z 按顺序撤销仍可用的照片归类。每次回执只影响对应的原操作。归属已发生变化时，服务端原有的版本校验会拦住撤销并提示复核。

纯本地图库在当前窗口内也保留多条照片人脸撤销记录。对同一张人脸连续改标后，可以逐条恢复；只有刚撤销的结果与上一条记录的快照吻合时，才接续对应版本。窗口关闭后，本地撤销历史随窗口结束。

Windows x64 Release 路径为 `G:/picer/artifacts/face-naming-journal-20261216/gui/Picer.App.exe`。

- Windows x64 Release DLL SHA-256 为 71F8F37CB88A1CD7222B084A78C5E80E66BF1459A225D8DEC6BC51C6B994A626。
- Linux x64 Release 构建路径为 G:/picer/artifacts/face-naming-journal-20261216/linux-x64/Picer.IndexService，DLL SHA-256 为 86899ED562A0DAF839E98CCB7DF6A34E80D2DC31FEA02EEE1EED65DBA3911641。

## 生产上线

- 21 项定向回归通过，覆盖独立日志写入、启动后回执恢复、服务端幂等和撤销。
- 生产 IndexService 已部署 `1b129f7`，部署编号为 `20261216T121754824Z`。正式 Linux 单文件为 `G:/picer/artifacts/face-naming-production-20261216/20261216T121754824Z/publish/Picer.IndexService`，SHA-256 为 `51c59f2f552ccbff03b1ec822d48cd8103f5dfe00853e1e7b5e70a15faf58222`。数据库停写备份位于 `/opt/picer-index.backup-20261216T121754824Z`。
- 生产接口以不存在的人脸探测，返回预期冲突。成功创建、重放和撤销使用隔离数据验证。
- 正式 GUI 已从新构建路径启动，主窗口可响应，开始菜单入口已切换。原分类作业已继续运行，仍为四路并发且不限制调用次数。

## 照片人脸后台回执更新

- 18 项照片人物焦点与视频详情桌面回归通过。照片专项模拟首次请求暂时失败，随后后台重试收到冲突回执，验证界面自动解除隐藏并提示复核。
- 正式 GUI 来自隔离构建提交 `aa9bbfd`，路径为 `G:/picer/artifacts/photo-face-replay-20261216/gui/Picer.App.exe`，应用 DLL SHA-256 为 `C2FE183DD02898B01BF26B04DAEB1389C45D97DACE15AA230D030A2303A12724`。主窗口和开始菜单入口已核对。继续使用现有 IndexService 接口。

## 照片人脸撤销顺序

- 12 项核心测试和 8 项桌面回归通过，覆盖导入竞争、待提交视频命名与照片撤销并存，以及人物页焦点和重启恢复。
- 正式 GUI 来自隔离构建提交 `b49287a`，路径为 `G:/picer/artifacts/photo-undo-order-20261216/gui/Picer.App.exe`，应用 DLL SHA-256 为 `3AC309E7D3CEC4875CA6F46F97180EF01C9CC58F46807191763E151C07783D19`。开始菜单已切换，现用 IndexService 无需升级。

## 连续撤销上线（2026-12-17）

- 13 项核心测试和 2 项照片人物桌面回归通过。补测验证一次撤销仅排除对应回执，仍能找到更早的可撤销操作。
- 正式 GUI 来自隔离构建提交 `be16f0b`，路径为 `G:/picer/artifacts/photo-multiple-undo-20261216/gui/Picer.App.exe`，应用 DLL SHA-256 为 `8FA17DB48EE62FA550B2987B1C859B39FDB6C589DCDA6879EEFDCCF3737E843F`。主窗口和开始菜单已切换，继续使用现有 IndexService。

## 本地图库连续撤销（2026-12-17）

- 14 项核心回归和 2 项照片人物桌面回归通过。桌面用例对同一人脸先移回待分类再标为不分类，连续撤销两次后恢复原确认人物。
- 正式 GUI 来自隔离构建提交 `4d0b351`，路径为 `G:/picer/artifacts/local-photo-undo-20261217/gui/Picer.App.exe`，应用 DLL SHA-256 为 `13103139EC63E7AECAFD6BCB2747056CA58920F318A5C4683C4AAFA5E342500F`。主窗口与开始菜单入口已核对。生产 IndexService 无需升级。
