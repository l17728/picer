# 缩略图窗口全量持续预取（2026-12-30）

## 实现

源码提交：`362731f`、`0e9949a`。

- 把原先最多三屏的 lookahead 改为遍历当前已加载结果集，并优先安排当前滚动方向上的任务。
- PhotoGrid、服务端浏览、人脸列表，以及使用通用 `ThumbnailPresenter` 的缩略图列表，在所属窗口保持活动时持续预取当前结果集。
- 本地直接模式也纳入调度：后台读取已有的本地缩略图或预览缓存以预热磁盘缓存，不把离屏图片解码并长期保存在内存中；屏内仍使用共享解码器显示。缺少独立缩略图文件时由可见条目沿用原有加载路径。
- 滚动不会取消离屏预取。窗口隐藏、卸载、结果集更换或页面退出时取消该窗口的未完成任务；重新进入时恢复调度。服务端浏览面板增加显式活动状态，面板隐藏期间停止任务。
- 失败项沿用现有重试退避策略，并受现有调度器并发限制；列表缓存按项目记录命中状态，避免每轮扫描都重新访问磁盘。

远程缩略图缓存仍遵循现有 2 GiB 磁盘预算。超过预算且长时间未访问的旧条目仍可能被清理，之后会在再次进入视口时重新取用；本次没有扩大缓存上限。

## 构建

严格 Debug 全解决方案构建通过，0 警告、0 错误：

```text
dotnet build picer.sln -c Debug --no-restore --warnaserror
```

Release 自包含 GUI 构建路径：

```text
G:\picer\artifacts\windowwarm-all-20261230\gui\Picer.App.exe
ProductVersion: 1.0.0+0e9949a8072c6fd453da5895f6dcfababde891cd
Picer.App.exe SHA-256: 9a451d465c8527cede6b09f0bda7f62f71d2092f8a05fcc122107d3e05a47765
Picer.App.dll SHA-256: 81e0ded31dd266824b4666da81dd8e6543a3d171cb7760221fb7d42834cca5f0
Picer.Core.dll SHA-256: b36acac70b0b86075478c2570f2f891956ee3bb49519cb2ea34b26e1d005ad7b
```

## 新电脑下载

[下载 Windows x64 GUI 压缩包](https://catown.cloud/picer/Picer-GUI-win-x64-windowwarm-20261230-0e9949a-portable.zip)

该压缩包是 GUI-only 直接更新包，不是新的正式 GitHub Release。目标电脑的程序目录尚未由本轮操作替换；安装后仍需完成现场滚动和页面恢复验收。

```text
本机：G:\picer\artifacts\windowwarm-all-20261230\Picer-GUI-win-x64-windowwarm-20261230-0e9949a-portable.zip
大小：384,927,639 字节
文件数：652
SHA-256：501d65c813e837d2524ac64183aef44f3ab79dc93f47179521295a128548d856
```

压缩包包含自包含 GUI、签名验证过的 VC 运行库和许可证文件；不包含离线模型 runtime。MediaAgent 继续按独立程序安装或升级。

安装时先关闭 GUI，再把压缩包内全部文件解压覆盖到 GUI 程序目录。需要一并替换 `Picer.App.exe`、DLL 和本机运行库文件，不能只替换 EXE。用户数据库和缩略图缓存位于应用数据目录，不在 GUI 程序目录内。

中转服务器文件 SHA-256 与本机一致；Nginx 精确下载路由已登记，`nginx -t` 通过并 reload。公网 HEAD 返回 HTTP 200，Content-Length 为 `384927639`。

本次未运行测试套件。
