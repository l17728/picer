# 照片描述与人物手工编辑

在照片网格右键选择「编辑照片描述与人物…」可新增或修改描述，逐行补充人物姓名。手工人物随描述版本保存在索引中，参加文字检索，并与识别确认的人物一起显示在图片信息中。自动分析保留独立版本和识别记录，最新人工描述优先显示。

- 源码提交 `9d1e697`。隔离索引通过手工描述新增、同步回读、后续自动描述保留手工结果、仅补充姓名的回归。桌面回归验证编辑窗口能提交描述和人物名单。
- Windows x64 自包含 Release 1.6.5 为 `G:\picer\artifacts\photo-description-20261215\gui\Picer.App.exe`，SHA-256 `052BEEB4E68B16FBE861B4AE5DC9DB9A59FDC2D29E62B0839AFAEE6C026DA9E8`。同目录 DLL 的 SHA-256 为 `FD3664164A9F86B58EE3455A4AD22787B58BF18ED795F09F3CB5AA186CB9076E`。隔离启动、响应和正常退出通过。G 盘入口与开始菜单指向新版，原入口保存在构建根目录的 `shortcuts-before`。
- Linux x64 Release 为 `G:\picer\artifacts\photo-description-20261215\server\20261215T022053779Z\publish\Picer.IndexService`，SHA-256 `b4dc022bcfd624ee03e795bdba0c94c8f1016f6d05fcdc78cb08a425eee517b8`。生产部署 `20261215T022053779Z` 通过健康版本检查，五库备份在 `/opt/picer-index.backup-20261215T022053779Z`。分类原作业续跑，保留 2 路配置与 10,000 次上限，Relay 在线 1 台。

## 离线安装候选

同一源码提交构建的 Windows x64 安装包位于 `G:\picer\artifacts\photo-description-offline-20261215\installers`。

| 安装包 | SHA-256 |
| --- | --- |
| `Picer-v1.6.5-win-x64-setup.exe` | `1be02c9640ee1acce87af36a15331592fe3a3ea3088ef85663bc980bb148bbb8` |
| `Picer.MediaAgent-v1.6.5-win-x64-setup.exe` | `163a5ee71aff2d984880d31117d1c342255cc85a201ee90b28da75eaf6c7d83f` |

两个包均通过隔离安装、重复升级、卸载、用户文件保留和内置 FFmpeg、FFprobe 检查。已安装 GUI 使用包内 `coreclr.dll` 启动，窗口响应后正常退出。验收证据位于构建目录下 `installer-validation/a6b700425947498fbd3ffbbd4613a354/result.json`。尚未创建发行标签。

完整普通桌面首轮 185 项中通过 182 项。人物页和 AI 问答启动测试调整为等待 Picer 主窗口，人物页操作计时从选中标签开始，原有页面响应断言继续使用。调整后的严格构建和两个定向测试均通过。多来源本地账号路径首轮等待空间巡检超时，单独复跑的单来源和多来源两种场景均通过。完整普通核心回归仍在执行。
