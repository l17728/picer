# 视频撤销、Relay 与标签联验

- 生产 IndexService 发布源为 `1aa90b3`，发布标识为 `20261217T025538225Z`。Linux x64 正式构建为 `G:/picer/artifacts/video-naming-undo-production-20261217/20261217T025538225Z/publish/Picer.IndexService`，停写备份位于 `/opt/picer-index.backup-20261217T025538225Z`。健康检查通过，原分类作业续跑。
- 视频新建人物成功后，可使用由服务端签发的撤销凭据恢复人脸归属，保留已创建的人物条目。凭据有效期为八小时，升级前的操作没有此凭据。常规视频标注的撤销记录与标注一并落库，重启后可恢复。
- 隔离账户验证了接受标签、生成同名自动相册、分类树读回，以及移除标签后三处关联的一致性。普通手工相册成员关系独立保留。正式图库验收采用只读操作。
- 正式 GUI 构建 `G:/picer/artifacts/video-naming-undo-acceptance-20261217/gui/Picer.App.exe`。生产窗口已验证 Relay 双击照片后预览解码，以及从预览发起读取原图。该轮核心回归 39 项、桌面回归 24 项通过。
- 播放超时处理提交为 `872d7b6`。视频元数据及分块在传输超时后重试一次。外部取消保持原有语义。界面使用中文超时提示，日志记录元数据、流式播放、下载或启动播放器阶段及异常类型。
- 播放修复后的正式 GUI 构建为 `G:/picer/artifacts/relay-playback-20261217/gui/Picer.App.exe`，已更新开始菜单并打开。Release 构建零警告、零错误。应用 DLL 的 SHA-256 为 `7EE033CFBFDD5C45B3690CC21DF461BF27D528D6E8979CEDF48239A7055F93EC`。
- 媒体流回归 34 项通过，覆盖分块首次超时后重试，以及播放会话取消后停止读取。
