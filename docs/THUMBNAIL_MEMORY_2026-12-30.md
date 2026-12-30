# 2026-12-30 缩略图性能与索引服务内存

## 变更和运行验收

5e1eae6 为服务端及驻留代理提交。Linux x64 服务采用工作站 GC 和内存节约配置。小内存环境每个空间的预览缓存上限从 64 MiB 调整为 16 MiB，同时仅一项服务端人脸裁剪。沿用各空间的加密缩略图存储，按原图版本、来源和人脸框生成缓存键，空结果不落盘，按照片清理。每分钟记录 PreviewHealth 进程内存和累计命中、裁剪、未完成请求等统计。驻留代理在 512 MiB 的持久缓存内分批预留 16 MiB，减少逐图排序。

c5d2abc 为 GUI 提交。人物页本地缓存直接解码，远端未命中最多六项进入共享下载调度，滚动后延迟最多 180 毫秒。空闲 350 毫秒后沿用单路向前预取。共享下载初始三路，单次超过 10 秒、超时或观察到限流等拥塞时降到两路，连续六次健康完成后恢复，保留前台容量。记录队列负载。预取仅针对当前浏览附近的图片。

严格 Debug 构建通过，先后运行 8 项服务与媒体测试、1 项加密缓存重启和清理测试、10 项缓存调度相关测试、16 项界面测试，分组有重叠。未跑全量套件。Windows x64 自包含 GUI 进程 17672 和驻留代理 16236 均与下列路径一致，开始菜单和启动快捷方式已核对，GUI 标题含 c5d2abc。GUI 压缩包不含离线 runtime，已复核主程序和 DLL。

## 生产部署与测量

旧服务在 12:57、13:43、14:07 发生系统内存耗尽，内核记录其匿名驻留内存约 1.2 GiB。未确定单一泄漏点。首次部署磁盘预检拒绝执行，旧数据库备份 20261230T012642084Z 压缩为同名 tar.gz，经逐文件比对及 SHA-256 校验后回收未压缩副本。核实失败尝试只复制了两个与原安装完全相同的文件，清理该副本后重验原包。部署器完成 5 库停写备份、升级检查与版本验证。备份 /opt/picer-index.backup-20261230T055905809Z。14:10:35 新服务启动，约八分钟后 RSS 为 296 MiB，托管内存 27 MiB，整机可用约 1.1 GiB，观察期间未再次发生 OOM。需持续观察真实浏览高负载。

使用账号授权接口，三路并发读取同一组 12 张人脸，共 42209 字节，全部 HTTP 200。旧组合首轮 19.191 秒、第二轮 1.462 秒。切换后首轮 29.043 秒、第二轮 1.225 秒。内存缓存过期后再次请求耗时 5.762 秒，12 次磁盘命中，累计服务端缩略图处理时间增量约 3 毫秒，紧接着一轮 1.261 秒。测试包括请求与传输，不包括 GUI 绘制，各轮网络及进程预热状态不同。

服务注册表中的来源绑定与在线代理授权 ID 不一致，名称、账号、空间、路径相符，设备 ID 和公钥不同。精确代理不可用时没有向替代设备发送人脸框。普通预览先等待约 2.5 秒再走已有备用路径。监测显示首轮 12 张均由服务端裁剪。未变更来源授权，首次加载提速尚未验证。

## Release 路径及 SHA-256

```text
G:\picer\artifacts\mem-20261230\server\20261230T055905809Z\publish\Picer.IndexService 6369F7FB47A01BB4F57E2D391C4BCF6F58C833ACF25A6C77CD3C3F5A197F94C0
/opt/picer-index/Picer.IndexService 6369F7FB47A01BB4F57E2D391C4BCF6F58C833ACF25A6C77CD3C3F5A197F94C0
G:\picer\artifacts\mem-20261230\agent\Picer.MediaAgent.exe 41AE765FCA864D91D2514609FF72B4FF2F1017AA283D50D0888BC4ADAAD0901A
G:\picer\artifacts\mem-20261230\agent\Picer.MediaAgent.dll 4615DC356FBDE5AE373BB027F36012D928C0729CCC4FF12E369EA02EB3EFD84C
G:\picer\artifacts\mem-20261230\gui\Picer.App.exe F7CC3D25FD074643588D1905B2518304173A07CB9FB2A455AE94D9AE68514BDB
G:\picer\artifacts\mem-20261230\gui\Picer.App.dll 547BE75A79172426ECA7B465C8FB4E8E0222550550E152B1969EA620DEE34E02
G:\picer\artifacts\mem-20261230\gui\Picer.Core.dll 0B95302AC9EF0AC7DA3E70FB3F2B6A9BE7025C57D87CABDFAD1B558F352FE15F
G:\picer\artifacts\mem-20261230\Picer-GUI-win-x64-c5d2abc.zip E1C4BBA6450D4EC9AC92CB3AA993E8FF62C16556F60E60FC807B3B714D4EAB0F
```
