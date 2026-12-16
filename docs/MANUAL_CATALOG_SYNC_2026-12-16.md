# 标签与相册目录编号同步（2026-12-16）

账户图库的手工建标签、同名相册、独立相册、接受标签建议及照片批量标签修改使用已有持久化操作队列。服务端在同一事务内分配正式目录编号、写入照片关联并记录幂等回执。断线重发返回原结果，客户端按正式编号合入索引；如与历史本机编号冲突，保留待复核记录。仅提交批量标签对话框中实际变更的勾选项。此次沿用 schema 95。

严格 Release 构建与 5 项回归通过。隔离账户测试覆盖权限、重复请求的相同编号、照片关联、本机历史编号冲突和断线后沿用同一操作编号。

- GUI 路径为 G:/picer/artifacts/manual-catalog-sync-20261216/gui/Picer.App.exe，应用 DLL 的 SHA-256 为 33CF99A0D204E29ED54E7BF66AFF16F935F992F412B4C04B9B1E146B6BEDC1EC。
- Linux x64 服务路径为 G:/picer/artifacts/manual-catalog-sync-20261216/linux-x64/Picer.IndexService，应用 DLL 的 SHA-256 为 6D12F666D22D782F514E080CFBC4800FAE388793B9A629155373B4646F1D4A9A。

## 生产上线

生产部署号为 20261216T081226541Z，源码提交为 e3ce24f。单文件位于 G:/picer/artifacts/manual-catalog-production-20261216/20261216T081226541Z/publish/Picer.IndexService，SHA-256 为 1DF1BE86E977EB2CFD52C65434D17A01A23E4782FA7E5C7BD73BD359875F5A11。五个数据库的停写备份位于 /opt/picer-index.backup-20261216T081226541Z。

首次发布在空间预检停止，原服务继续运行。清理获授权的旧归档系统日志共 448 MiB 后，新发布包通过预检、备份、健康及版本验证。原分类作业已续跑，生产配置为 4 路且不强制模型预算。

新版 GUI 主窗口已显示，开始菜单已切换。生产环境使用已有授权通过无写入接口探测。创建目录、关联照片及重复提交测试在隔离空间验证。
