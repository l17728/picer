using Picer.Core.Data;
using Picer.Core.Logging;
using Picer.Core.Vision;

namespace Picer.IndexService;

internal static class InsightFaceCalibrationWorker
{
    public static async Task RunAsync(Func<PicerDatabase> openDatabase, CancellationToken token)
    {
        string? lastRevision = null;
        using var timer = new PeriodicTimer(TimeSpan.FromMinutes(10));
        try
        {
            do
            {
                try
                {
                    token.ThrowIfCancellationRequested();
                    using var db = openDatabase();
                    var revision = ReadRevision(db);
                    if (revision == lastRevision) continue;
                    var result = new InsightFaceCalibration(new VisionAnalysisRepository(db)).Evaluate(token);
                    lastRevision = revision;
                    AppLogger.Info(FormattableString.Invariant($"InsightFace automatic calibration; status={result.Status}; current={result.CurrentThreshold:F3}; proposed={result.ProposedThreshold:F3}; validationPositiveGroups={result.ValidationPositiveGroups}; validationNegativeGroups={result.ValidationNegativeGroups}; testPositiveGroups={result.TestPositiveGroups}; testNegativeGroups={result.TestNegativeGroups}"));
                }
                catch (Exception error) when (error is not OperationCanceledException)
                {
                    AppLogger.Warn($"InsightFace automatic calibration failed; errorType={error.GetType().Name}");
                }
            } while (await timer.WaitForNextTickAsync(token).ConfigureAwait(false));
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
    }

    private static string ReadRevision(PicerDatabase db)
    {
        using var command = db.Command("""
            SELECT
                (SELECT count(*)||':'||coalesce(max(updated_utc),'') FROM face_person_assignments a
                 JOIN detected_faces f ON f.id=a.face_id WHERE f.model_version=$model AND a.state='confirmed') || '|' ||
                (SELECT count(*)||':'||coalesce(max(r.created_utc),'') FROM face_person_rejections r
                 JOIN detected_faces f ON f.id=r.face_id WHERE f.model_version=$model) || '|' ||
                (SELECT count(*)||':'||coalesce(max(coalesce(updated_utc,created_utc)),'')
                 FROM video_detected_faces WHERE model_version=$model AND assignment_state IS NOT NULL) || '|' ||
                (SELECT count(*)||':'||coalesce(max(r.created_utc),'') FROM video_face_person_rejections r
                 JOIN video_detected_faces f ON f.id=r.video_face_id WHERE f.model_version=$model)
            """);
        command.Parameters.AddWithValue("$model", InsightFaceCalibration.ModelVersion);
        return (string)command.ExecuteScalar()!;
    }
}
