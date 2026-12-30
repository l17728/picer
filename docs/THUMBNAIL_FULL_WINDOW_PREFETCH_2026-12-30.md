# 缩略图窗口全量持续预取（2026-12-30）

## 实现

功能源码提交：`362731f`（`feat: warm thumbnails until active window completes`）。

- 把原先最多三屏的 lookahead 改为遍历当前已加载结果集，并先按滚动方向安排任务。
- PhotoGrid、服务端浏览、人脸列表，以及使用通用 `ThumbnailPresenter` 的远程缩略图列表，都在所属窗口保持可见时继续预取，直到结果集完成或条目进入重试等待。
- 滚动时不取消离屏预取。窗口隐藏、卸载、结果集更换或页面退出时取消该窗口的未完成任务；再次进入会恢复调度。
- 离屏照片和视频只写入持久缩略图缓存，不解码成常驻 Bitmap；屏内按既有共享解码器显示。并发仍受现有调度器限制。
- 失败项按现有重试退避策略重新调度。列表缓存命中状态按项目记忆，避免每次扫描都重新访问磁盘。

远程缩略图缓存仍遵循现有 2 GiB 磁盘预算。超过预算且长时间未访问的旧条目仍可能被清理，之后会在再次进入视口时重新取用；此改动不扩大缓存上限。

## 构建

严格 Debug 构建通过，0 警告、0 错误：

```text
dotnet build picer.sln -c Debug --no-restore --warnaserror
dotnet build src/Picer.App/Picer.App.csproj -c Debug --no-restore --warnaserror
```

Release 自包含 GUI 构建路径：

```text
G:\picer\artifacts\windowwarm-20261230\gui-only\Picer.App.exe
ProductVersion: 1.0.0+362731faa1d963301ce48834d06415bc1e42a8b3
Picer.App.exe SHA-256: 513ceaf6909fa4467105e1d04028c9049c4cbbb17a7fc21649fc19d7e74e43b5
Picer.App.dll SHA-256: 5f99aec3e98d3e12cb4e1fb5f877a72e1283753fb2eb9b41ee303b4526a6650e
Picer.Core.dll SHA-256: 237c21cdd2023eb9fbe07495cfae904e47635f4d51d5bec6d7cb297e2f1be101
```

## 新电脑下载

[下载 Windows x64 GUI 压缩包](https://catown.cloud/picer/Picer-GUI-win-x64-windowwarm-20261230-362731f-portable.zip)

```text
本机：G:\picer\artifacts\windowwarm-20261230\Picer-GUI-win-x64-windowwarm-20261230-362731f-portable.zip
大小：384,925,039 字节
文件数：652
SHA-256：e56d58c8e52060107a196f5c10b3751e6fc5f1f52232d7622ac2d2794c6eb65d
```

包内包含自包含 GUI、签名验证过的 VC 运行库和许可证文件；不包含离线模型 runtime。MediaAgent 继续按独立程序安装或升级。

安装时先关闭 GUI，再把压缩包内全部文件解压覆盖到 GUI 程序目录。需要一并替换 `Picer.App.exe`、DLL 和本机运行库文件，不能只替换 EXE。用户数据库和缩略图缓存位于应用数据目录，不在 GUI 程序目录内。

中转服务器文件的 SHA-256 与本机一致；Nginx 精确下载路由已登记，`nginx -t` 通过并 reload。公网 HEAD 返回 HTTP 200，Content-Length 为 `384925039`。

本次未运行测试套件。
