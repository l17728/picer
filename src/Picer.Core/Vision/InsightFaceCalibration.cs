namespace Picer.Core.Vision;

public sealed record InsightFaceCalibrationResult(string Status, double CurrentThreshold, double? ProposedThreshold,
    int ValidationPositiveGroups, int ValidationNegativeGroups, int TestPositiveGroups, int TestNegativeGroups);

/// <summary>Evaluates a proposed threshold on independent, manually labelled samples.</summary>
public sealed class InsightFaceCalibration(VisionAnalysisRepository repository)
{
    public const string ModelVersion = "insightface-arcface";

    public InsightFaceCalibrationResult Evaluate(CancellationToken token = default)
    {
        var current = repository.GetFaceMatchThreshold(ModelVersion) ?? .415;
        var (_, members) = new FaceEvaluationSnapshotService(repository).CaptureMembers(ModelVersion);
        token.ThrowIfCancellationRequested();
        var policy = FaceEvaluationService.BuildPolicy("insightface-calibration", members, current);
        var validation = Score("validation");
        var test = Score("test");
        var vp = CountGroups(validation, true);
        var vn = CountGroups(validation, false);
        var tp = CountGroups(test, true);
        var tn = CountGroups(test, false);
        if (policy.Prototypes.Count < 2 || vp < 20 || tp < 20 || vn < 10 || tn < 10)
            return Finish("needs_independent_labels");

        var validationBaseline = Measure(validation, current);
        var proposals = Enumerable.Range(40, 131).Select(value => value / 200d)
            .Select(threshold => (Threshold: threshold, Metrics: Measure(validation, threshold)))
            .Where(result => result.Metrics.Far <= .01 && result.Metrics.Far <= validationBaseline.Far &&
                result.Metrics.Frr <= validationBaseline.Frr && result.Metrics != validationBaseline)
            .OrderBy(result => result.Metrics.Frr).ThenBy(result => result.Metrics.Far)
            .ThenBy(result => Math.Abs(result.Threshold - current)).ToArray();
        if (proposals.Length == 0) return Finish("no_validation_improvement");

        token.ThrowIfCancellationRequested();
        var threshold = proposals[0].Threshold;
        var baseline = Measure(test, current);
        var candidate = Measure(test, threshold);
        return candidate.Far <= .01 && candidate.Far <= baseline.Far && candidate.Frr <= baseline.Frr && candidate != baseline
            ? Finish("proposal_passed", threshold)
            : Finish("proposal_failed_holdout");

        ScoreRow[] Score(string partition) => members.Where(member => member.Partition == partition && policy.Prototypes.ContainsKey(member.PersonId))
            .Select(member => new ScoreRow(member.Label == "positive", member.LeakageGroup,
                FaceEvaluationService.Cosine(member.Embedding, policy.Prototypes[member.PersonId])))
            .Where(row => row.Score > -1).ToArray();

        InsightFaceCalibrationResult Finish(string status, double? proposed = null) => new(status, current, proposed, vp, vn, tp, tn);
    }

    private static int CountGroups(IEnumerable<ScoreRow> rows, bool positive) =>
        rows.Where(row => row.Positive == positive).Select(row => row.Group).Distinct(StringComparer.Ordinal).Count();

    private static (double Far, double Frr) Measure(ScoreRow[] rows, double threshold) => (
        rows.Count(row => !row.Positive && row.Score >= threshold) / (double)rows.Count(row => !row.Positive),
        rows.Count(row => row.Positive && row.Score < threshold) / (double)rows.Count(row => row.Positive));

    private sealed record ScoreRow(bool Positive, string Group, double Score);
}
