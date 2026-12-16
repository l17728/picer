# Relay 原图读取与照片描述弹窗修复

生产公网探针复现原图整文件 GET 返回 HTTP 416，同一照片的预览请求正常解码。GUI 原图缓存现使用 Relay 的带版本分段下载，复用已有的大小上限和哈希校验。播放错误提示会显示服务返回的 HTTP 状态。

编辑描述窗口此前在等待本机写入时禁用整个对话框，并拦截关闭。现在只有保存按钮和编辑输入在写入期间受限，取消按钮和关闭操作可取消尚未开始的写入。排队等待 15 秒后保留输入并提示重试。已经开始的事务继续到完成，随后按保存或关闭结果结束对话框。远程描述同步在本机保存和弹窗关闭后执行。

描述编辑和共享图像缓存专项 8 项通过，包含等待保存时关闭和 Relay 原图分段请求。Windows x64 Release 严格构建完成。

| 文件 | 构建路径 | SHA-256 |
| --- | --- | --- |
| GUI | `G:\picer\artifacts\relay-original-photo-20261216\gui\Picer.App.exe` | `B84F904AE0738A4E073F8FB3560D8948D41BA59F93B450AACAA042B6FE6D029A` |
| GUI 程序集 | `G:\picer\artifacts\relay-original-photo-20261216\gui\Picer.App.dll` | `95C0ED795B194D20CBD34BE831AF05B9F55456C7DBE76BB01442772BB7F82A29` |
| 核心程序集 | `G:\picer\artifacts\relay-original-photo-20261216\gui\Picer.Core.dll` | `BCC4B771634C7FE01FDF9DAD5630966E3832C13BEBBCA1D77634A178409274E7` |
