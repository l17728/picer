# 2026-12-30 主窗口版本和人脸冲突预览

提交 b483a67。主窗口读取程序集信息版本，缩短标准 Git 提交编号，保留预发布标识。远程、单机、Relay 只读窗口沿用原模式提示。工具菜单新增「处理同步冲突…」，原索引巡检入口保留。选中照片人脸归属冲突时显示对应缩略图和两次修改的本地时间。预览失败提示重试，切换选项后忽略旧请求。用户决定后才提交，当前登录空间的镜像仅在代次、操作和回读结果吻合时合并处理结果。

Windows x64 Release 自包含路径 G:\picer\artifacts\title-20261230\gui\Picer.App.exe。开始菜单与运行进程 12772 路径一致，实际标题包含 v1.0.0 · b483a67。UI Automation 通过工具菜单打开真实冲突窗口，两条人脸记录均加载预览，切回首条也成功，未代用户提交。11 项专项测试通过，未跑全量或在生产提交冲突决定。

SHA-256 校验值如下。

- Picer.App.exe D8FBD86FF778BC4570EA4592F10063163742A24927CD56E69BF1A8CB30CEE149
- Picer.App.dll A986035F559BD9B29100029F894E700DB65600D3924E0F4B53C531BEE1FE2DD0
- Picer.Core.dll 31901281BF6E32FF13AA5594EAAA704497AB068B144201C9AB1CAE0D0371CD9C
- [公开下载](https://catown.cloud/picer/Picer-GUI-win-x64-title-20261230.zip) 对应 G:\picer\artifacts\title-20261230\Picer-GUI-win-x64-title-20261230.zip，不含离线 runtime。完整下载 HTTP 200，154137586 字节，SHA-256 一致，为 ae01671fa3eb0d4bcb1e4c18bd349184d3ed9ec204b8ae25b1a6df18e2938078。
