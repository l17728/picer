using Picer.Core.Models;

namespace Picer.Core.Vision;

public sealed record NormalizedFaceBox(float X, float Y, float Width, float Height);

public sealed record FaceDetection(
    NormalizedFaceBox Box,
    float Confidence,
    IReadOnlyList<float>? Landmarks = null,
    IReadOnlyList<float>? Embedding = null);

public sealed record FaceAnalysisResult(IReadOnlyList<FaceDetection> Faces)
{
    /// <summary>The exact embedding space reported by the model service.</summary>
    public string? ModelVersion { get; init; }
}

public sealed record TrainedFacePrototype(long PersonId, float[] Centroid, double Threshold, int SampleCount);

public sealed record VisionAnalysisRecord(
    long ImageId,
    string Analyzer,
    string ModelVersion,
    long SourceFileSize,
    DateTime SourceModifiedUtc,
    string Status,
    int FaceCount,
    string? ErrorCode,
    DateTime AnalyzedUtc);

public interface IImageFaceAnalyzer
{
    string AnalyzerName { get; }
    string ModelVersion { get; }
    Task<FaceAnalysisResult> AnalyzeAsync(ImageRecord image, CancellationToken cancellationToken);
}

public sealed record VisionBatchResult(int Requested, int Analyzed, int Skipped, int Failed);

public sealed record UnassignedFaceRecord(
    long FaceId,
    long ImageId,
    string ImagePath,
    string? ThumbnailPath,
    int Ordinal,
    NormalizedFaceBox Box,
    float Confidence,
    long? SuggestedPersonId = null,
    string? SuggestedPersonName = null,
    string? AssignmentState = null,
    long? ManualPersonId = null,
    string? ManualPersonName = null);

public sealed record FaceEmbeddingRecord(long FaceId, long ImageId, string ModelVersion, long? PersonId,
    string? AssignmentState, float[] Embedding, float DetectionConfidence = 1, float RelativeArea = 1,
    bool CanReviewManualAssignment = false, bool ConflictResolved = false);
public sealed record RejectedFaceEmbeddingRecord(long FaceId, long ImageId, string ModelVersion, long PersonId,
    float[] Embedding, float DetectionConfidence = 1, float RelativeArea = 1);
public sealed record VideoTrainingFaceRecord(long VideoFaceId, long VideoId, long PersonId, string Label,
    float[] Embedding, float DetectionConfidence = 1, float RelativeArea = 1);
public sealed record FaceLearnedPolicy(long PersonId, string ArtifactId, string ModelVersion, float[] Prototype, double MatchThreshold);
public sealed record FaceTrainingArtifactSummary(string ArtifactId, string DatasetId, string ModelVersion, double FalseAcceptRate, double FalseRejectRate, string State, DateTime CreatedUtc, DateTime? AppliedUtc, double ValidationAccuracy = 0);
public sealed record FaceWorkQueueCounts(int Total, int Suggested, int Unassigned, int Candidate = 0);
public sealed record FacePartitionCounts(int Total, int Ignored, int Named, int Suggested, int Candidate, int Unassigned)
{
    public bool IsConserved => Total == Ignored + Named + Suggested + Candidate + Unassigned;
}
public sealed record CandidateClusterDraft(IReadOnlyList<(long FaceId, double Similarity)> Members);
public sealed record FaceCandidateClusterRecord(long Id, string ModelVersion, IReadOnlyList<UnassignedFaceRecord> Faces);
public sealed record SuggestedPersonGroupRecord(long PersonId, string PersonName, IReadOnlyList<UnassignedFaceRecord> Faces,
    bool IsAssignmentConflict = false);
public sealed record ImageFaceRecord(long FaceId, int Ordinal, NormalizedFaceBox Box, float Confidence,
    long? PersonId, string? PersonName, string? AssignmentState);
public sealed record FaceVectorBackfillSource(long FaceId, long ImageId, string ImagePath, int Ordinal,
    NormalizedFaceBox Box, float Confidence);
public sealed record FaceSnapshotModelSample(long FaceId, long PersonId, string Split,
    string LeakageGroup, float[] Embedding);

public sealed record VisionAnalysisSummary(int TotalImages, int CompletedImages, int FailedImages, int FaceCount);
