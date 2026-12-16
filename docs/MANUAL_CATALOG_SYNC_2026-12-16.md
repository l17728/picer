# 标签与相册目录编号同步（2026-12-16）

账户图库的手工建标签、同名相册、独立相册、接受标签建议及照片批量标签修改使用已有持久化操作队列。服务端在同一事务内分配正式目录编号、写入照片关联并记录幂等回执。断线重发返回原结果，客户端按正式编号合入索引；如与历史本机编号冲突，保留待复核记录。仅提交批量标签对话框中实际变更的勾选项。此次沿用 schema 95。

严格 Release 构建与 5 项回归通过。隔离账户测试覆盖权限、重复请求的相同编号、照片关联、本机历史编号冲突和断线后沿用同一操作编号。

- GUI 路径为 G:/picer/artifacts/manual-catalog-sync-20261216/gui/Picer.App.exe，应用 DLL 的 SHA-256 为 33CF99A0D204E29ED54E7BF66AFF16F935F992F412B4C04B9B1E146B6BEDC1EC。
- Linux x64 服务路径为 G:/picer/artifacts/manual-catalog-sync-20261216/linux-x64/Picer.IndexService，应用 DLL 的 SHA-256 为 6D12F666D22D782F514E080CFBC4800FAE388793B9A629155373B4646F1D4A9A。
