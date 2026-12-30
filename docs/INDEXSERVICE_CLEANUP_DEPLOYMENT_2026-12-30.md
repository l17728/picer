# 2026-12-30 IndexService 清理与上线

## 清理结果

生产系统日志归档清理到保留近期约一周，vacuum 输出释放 1.2 GiB。当前 btmp 登录审计文件保留。

按部署备份日期清理七份较旧数据库归档（2026-12-14 至 12-29）。删除前为带校验文件的归档逐一验 SHA-256。保留最近三份已校验归档，分别是 20261230T012642084Z、055905809Z、072741283Z。之前失败预检产生的空备份目录和上传 zip/script 临时文件，核对线上仍运行旧版本后删除。早期失败预检包已从上一次清理移除。

清理前空间不足，第一次部署在预检阶段退出，服务没有停止。随后释放空间再部署，保留所有索引和控制数据库。部署停写窗口内，为五个数据库完成快照，体积约 2 GiB。本轮没有删除 /var/lib/picer-index 中任何数据。

## 模式说明

GUI 当前标题及运行日志为远程索引服务模式。该模式使用本机 SQLite 作为远程索引镜像，同时通过 MediaAgent 读取原始媒体。服务器租户 SQLite 保存权威索引元数据，远程目录浏览、人物复核和索引同步需要它们。原始照片不因索引服务部署而搬上服务器。

工程还支持本地索引模式。该模式浏览由 LocalGateway 使用 GUI 本地库。用户记得的转发职责对应本地索引与配对中转功能。它与当前启动中的远程模式是不同的配置。尚未切换本机当前配置，因此按当前远程模式保留云端索引数据库。

## 上线验证

部署器在受控停写窗口为五个数据库做快照，校验现有空间、完成升级前数据库完整性检查后启动新版本。/version 返回部署号和二进制 SHA 与发布 manifest 相符。/health 为 ok，protocol 2。当前服务 Active，部署后重启计数为 0。可用磁盘约 9.9 GiB。

source commit ed549486a7f8

deploymentId 20261230T082700442Z

G:\picer\artifacts\p0-20261230\deployment\picer-index-20261230T082700442Z.zip

archive SHA-256 9c6b4ec5de9380066619cc7db4c8fd181f922f8ea20abdc852d9261c4668a8d2

G:\picer\artifacts\p0-20261230\deployment\20261230T082700442Z\publish\Picer.IndexService

binary SHA-256 dce2a56e8982b5681ffd1b2bbaa07e5ee9985fa31d367ed035458c39736cc5ed

Linux install /opt/picer-index/Picer.IndexService

database backup /opt/picer-index.backup-20261230T082700442Z/database

下次升级前仍需检查自由空间。保留的旧快照是完整数据库归档，恢复前需解压，并遵照停写与哈希校验流程。
