# 2026-12-30 缩略图滚动补载与共享加载

功能提交 adfc4ee。旧版人物页按批等待，失败条目保留已尝试标志，滚回后也可能跳过。12:47 至 12:52 的 81 次缓存发布中，取得远端数据耗时中位数为 5822 毫秒，加密和发布阶段分别为 1 和 2 毫秒。另有两次 HTTP 401，对应同批两张未显示。已有日志无法确定当时凭据被拒的具体原因，也无法证明全部取消均由滚动引起。

## 改动

> 本报告中的“尚未切换生产、未上传新包”只对应其记录的 `adfc4ee` 构建。后续 GUI 更新包已发布；当前构建、下载与目标机验收状态见[全窗口预取报告](THUMBNAIL_FULL_WINDOW_PREFETCH_2026-12-30.md)。

- 照片及视频网格、远程浏览、人脸、关键帧、分类和两类冲突预览共用远端缩略图加载器。保留本地文件读取、视频帧裁剪及不同页面的调度。冲突预览使用带空间和版本的独立缓存键。损坏的本地缓存失效后重新获取一次。
- 人物页按可见条目独立完成。屏内请求保留，离屏取消后释放状态。缓存命中直接解码，滚动时未命中最多缓冲 90 毫秒。可重试失败最多尝试三次，视口变化后允许缺图再次加载。空闲 350 毫秒后按窗口预取。视频人脸等待缩至 180 毫秒。
- 缩略图 GET 收到 401 后通过现有账号机制复用已更新的凭据或刷新，重新签名并重发一次。记录取消、超时、缓存命中、解码和人物条目完成时间。显示通知不代表屏幕实际绘制时间。
- 支持新能力的指定 MediaAgent 在原有授权目录内复用同图预览，按人脸框裁剪为 160 像素再传输。解码与编码移出接收循环，同时最多两个处理任务。旧代理沿用服务端裁剪。原片保持只读。

## 验证

Debug 严格构建通过。分轮运行 48 项媒体与缓存测试、18 项界面相关测试、14 项缓存与裁剪测试。最后调整代理能力探测后，7 项账号路由、授权与裁剪测试通过。各轮有重叠。未执行全量测试。新版 GUI 使用独立数据目录启动，进程 18908 路径与下方 GUI 一致，标题含 v1.0.0 · adfc4ee，正常关闭测试窗口。压缩包内主程序及两个 DLL 哈希与发布目录一致。

尚未切换生产环境，原 GUI 12772 和 MediaAgent 4064 及各自快捷方式保留。未上传新包，未在生产测量新版耗时。切换后应复测小幅滚动、快速离屏再返回、同图多张脸、冷缓存和热缓存，并检查授权重试结果。

## Release 自包含构建与 SHA-256

Windows x64 GUI 压缩包不含离线 runtime。索引服务为 Linux x64。

```text
G:\picer\artifacts\thumbs-20261230\Picer-GUI-win-x64-thumbs-20261230.zip F4DE166EBE961F6E6C4231A762F32579D313FD3C838EC97A0E96EF48763177DB
G:\picer\artifacts\thumbs-20261230\gui\Picer.App.exe 33E74DADC2423772BF98B1BDC0909A96D9F2DC8AE2E93C6A7C48FD2786CEA5F7
G:\picer\artifacts\thumbs-20261230\gui\Picer.App.dll D3C9AD4B79A2C233F392967407EB6E94619DA68E1E5F416C12225C6687FDBBDE
G:\picer\artifacts\thumbs-20261230\gui\Picer.Core.dll 6E02802E7F295A20493B58992B444AA6A571EFB2614374ED5330EFC250E3411E
G:\picer\artifacts\thumbs-20261230\agent\Picer.MediaAgent.exe 84E900CFC9204ED58BDC1417D61B6987D54520EC967B2FD90F1144BE4DE61F97
G:\picer\artifacts\thumbs-20261230\agent\Picer.MediaAgent.dll 9980C8FB50349C69A73E877DE3B7FF35B98770BC7E61309FBAE6AD467BC14E7F
G:\picer\artifacts\thumbs-20261230\server\Picer.IndexService 9C5917AE33F7609790AC171632F8783CAED57AEBD492353CB93ECA2B766BB931
G:\picer\artifacts\thumbs-20261230\server\Picer.IndexService.dll 34A9716E90237277DF4861EDD5F8FFC9D9BBC34D8721273D73B362D986675B78
```
