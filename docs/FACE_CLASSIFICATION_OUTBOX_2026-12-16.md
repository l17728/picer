# 人脸分类断线续传（2026-12-16）

客户端账户空间的归类、不分类、退回待分类、冲突确认及撤销操作先写入 SQLite 待提交队列，按入队顺序发送。操作编号与空间代次在重启后保留。临时传输失败保留待提交项，明确冲突或空间代次变更转为需复核。界面刷新显示两类数量，收到保存回执后才移出相关卡片。

服务端持久化接口在分类写入的同一事务记录操作编号、设备、空间代次、请求摘要及原回执。相同请求重发返回原回执，同编号的变更请求被拒绝。旧客户端接口保留。撤销可取消最近的未发送操作；已保存操作沿用具备版本核验的服务端撤销回执，回执仍为八小时有效。

进程重开后使用原操作编号续传、服务端重复请求返回原撤销回执、不同请求复用编号被拒绝；三项相关测试通过。严格 Release 发布通过。

- GUI 路径为 G:/picer/artifacts/face-classification-outbox-20261216/gui/Picer.App.exe，应用 DLL 的 SHA-256 为 1B08075C37143A68FA2C22C2DC4AFD73B4D2A00979F715C4B22264E151A609F2。
- Linux x64 IndexService 路径为 G:/picer/artifacts/face-classification-outbox-20261216/linux-x64/Picer.IndexService，应用 DLL 的 SHA-256 为 7D5E816E0C542A65C922A1CB86FE19799BABF46B13F49B018126A80B36BA136F。

Schema 95 发布需要先停写备份并升级生产 IndexService，再关闭旧 GUI 切换客户端。旧的候选组 108 张没有可续传记录。
