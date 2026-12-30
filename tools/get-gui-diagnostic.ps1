param(
    [Parameter(Mandatory)][ValidatePattern('^[a-f0-9]{32}$')][string]$Id,
    [ValidatePattern('^[a-zA-Z0-9._@]+$')][string]$Server = 'root@47.103.99.229'
)
$ErrorActionPreference = 'Stop'
$report = ssh -o BatchMode=yes -o ConnectTimeout=10 $Server "cd /var/lib/picer-index/gui-diagnostics && cat -- *-$Id.json"
if ($LASTEXITCODE -ne 0 -or !$report) { throw 'Diagnostic report unavailable' }
$payload = $report | ConvertFrom-Json
$mirror = $payload.report.Mirror
if ($mirror) {
    $counts = $mirror.Counts
    Write-Host ("最近拉取 UTC {0}，最近完成 UTC {1}，连续未完成 {2} 次" -f $mirror.LastPullUtc,$mirror.LastSuccessUtc,$mirror.ConsecutiveFailures)
    Write-Host ("待处理 {0}，其中相册 {1}、标签 {2}、描述 {3}、人物等 {4}、分类及目录操作 {5}。历史操作复核记录 {6} 条（非待分类人脸数）、元数据冲突 {7}" -f $counts.Pending,$counts.AlbumLinks,$counts.TagLinks,$counts.Descriptions,$counts.OtherEdits,$counts.FaceQueue,$counts.FaceReviews,$counts.Conflicts)
    if ($mirror.Catalog) {
        $catalog = $mirror.Catalog
        Write-Host ("同一索引代次 {0}，本地版本 {1}/{2}，云端版本 {3}/{4}，缺失相册/标签关联目标 {5}/{6}" -f $catalog.EpochMatches,$counts.MediaRevision,$counts.MetadataRevision,$catalog.RemoteMedia,$catalog.RemoteMetadata,$catalog.MissingAlbumLinks,$catalog.MissingTagLinks)
    }
    if ($mirror.LastFailure) {
        $failure = $mirror.LastFailure
        $stages = 'Idle FaceQueue Descriptions MetadataEdits FaceReviews Sources Preferences Changes Tags Albums People Images Videos Metadata FaceVectors Relationships Faces Training VideoMetadata Links Checkpoint PendingCheck CatalogCheck Publication'.Split(' ')
        $issues = 'None PendingEdits SnapshotExpired SnapshotRequired Conflict Unauthorized Dns Connection Tls Timeout DatabaseBusy Database InvalidData InvalidState Http Other MissingCatalog Incomplete BaselineRequired'.Split(' ')
        Write-Host ("上次异常 {0} / {1}，HTTP {2}，SQLite {3}，耗时 {4} ms，追踪编号 {5}" -f $stages[$failure.Stage],$issues[$failure.Issue],$failure.HttpStatus,$failure.SqliteCode,$failure.ElapsedMs,($failure.Trace -replace '-',''))
    }
}
$folder = New-Item -ItemType Directory -Force -Path (Join-Path $PSScriptRoot '../artifacts/gui-diagnostics')
$file = Join-Path $folder.FullName "$Id.json"
[IO.File]::WriteAllText($file, ($report -join [Environment]::NewLine))
$file
