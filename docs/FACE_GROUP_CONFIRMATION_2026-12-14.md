# 高相似人脸整组确认等候索引回执

整组确认复用逐张确认的索引发布路径。服务端回执返回后移除当前组已处理的卡片，继续保留原组焦点。本机已保存但尚无服务端回执时，界面保留原组供重试并显示同步状态。

- 源码提交 `c244826671a67465582a7869927436a631a8263f`。定向回归通过。
- Windows x64 自包含 Release 1.6.5，`G:\picer\artifacts\face-group-confirmation-20261214\gui\Picer.App.exe`，SHA-256 `AB425A89A4A9DF180C16895F8F35553E239C298D864960360E3DFFBF3E49C190`。
- 同目录 `Picer.App.dll` 的 SHA-256 为 `30D0D72E2BC6AC4A76052EA5525B4C9E6632C6D0B84EBA79CAECEC771C5DFB27`。
- 确认进程 10848 从该路径打开生产照片空间且窗口响应。G 盘主入口及开始菜单已更新，旧入口备份在 `G:\picer\artifacts\face-group-confirmation-20261214\shortcuts-before`。
- 真实分组的确认及重启复验、原图剪贴板手动验证仍待完成。
