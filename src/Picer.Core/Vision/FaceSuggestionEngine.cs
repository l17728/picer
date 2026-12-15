using Picer.Core.People;

namespace Picer.Core.Vision;

public sealed record FaceSuggestionResult(int Considered, int Suggested, int BelowThreshold, double AppliedThreshold,
    int LowQualityDeferred = 0, int AmbiguousDeferred = 0, int NegativeConflictDeferred = 0,
    int MultiPrototypePeople = 0, int NegativeSamples = 0);

/// <summary>Suggests matches against user-confirmed people; it never confirms an identity.</summary>
public sealed class FaceSuggestionEngine(VisionAnalysisRepository repository, PeopleService people)
{
    public FaceSuggestionResult Suggest(double? cosineThreshold = null,
        IProgress<(int Completed, int Total)>? progress = null, string? modelVersion = null, string? ownerKey = null,
        string? expectedEpoch = null, CancellationToken cancellationToken = default)
    {
        if (cosineThreshold is < 0 or > 1) throw new ArgumentOutOfRangeException(nameof(cosineThreshold));
        var initialEmbeddings = repository.GetEmbeddingsForMatching(modelVersion, ownerKey);
        var selectedVersion = modelVersion ?? initialEmbeddings.Where(face => face.AssignmentState == "confirmed")
            .GroupBy(face => face.ModelVersion).OrderByDescending(group => group.Count())
            .Select(group => group.Key).FirstOrDefault();
        // Once a space is selected, all positives and candidates must come
        // from that exact vector space.  A null model argument selects one
        // dominant space; it must never mean “compare every space together”.
        var embeddings = selectedVersion is null ? [] : repository.GetEmbeddingsForMatching(selectedVersion, ownerKey);
        var appliedThreshold = cosineThreshold ?? (selectedVersion is null ? null : repository.GetFaceMatchThreshold(selectedVersion)) ?? 0.55;
        var adapter = selectedVersion is null ? null : repository.GetActiveFaceAdapter(selectedVersion, ownerKey);
        var allowedPeople = ReadAllowedPeople(ownerKey);
        var reviewedSamples = embeddings
            .Where(face => face.AssignmentState == "confirmed" && face.PersonId is not null)
            .ToDictionary(face => face.FaceId, face => (PersonId: face.PersonId!.Value, Embedding: ApplyAdapter(face.Embedding, adapter)));
        var confirmed = reviewedSamples.Values
            .Concat(selectedVersion is not null
                ? people.GetConfirmedVideoFaceEmbeddings(selectedVersion, ownerKey).Select(face =>
                    (PersonId: face.PersonId, Embedding: ApplyAdapter(face.Embedding, adapter)))
                : []).ToArray();
        var alternateSamples = confirmed.GroupBy(sample => sample.PersonId)
            .ToDictionary(group => group.Key, group => group.Take(2).Select(sample => sample.Embedding).ToArray());
        var prototypes = confirmed
            .GroupBy(face => face.PersonId)
            .ToDictionary(group => group.Key, group => BuildPrototypes(group.Select(face => face.Embedding)));
        var learnedPolicies = selectedVersion is null
            ? new Dictionary<long, FaceLearnedPolicy>()
            : repository.GetLearnedFacePolicies(selectedVersion).Where(pair => allowedPeople is null || allowedPeople.Contains(pair.Key)).ToDictionary(pair => pair.Key, pair => pair.Value);
        foreach (var policy in learnedPolicies.Values)
        {
            if (prototypes.TryGetValue(policy.PersonId, out var existing))
                prototypes[policy.PersonId] = existing.Concat([policy.Prototype]).ToArray();
        }
        var trainedPolicies = selectedVersion is null ? [] : repository.GetTrainedFacePrototypes(selectedVersion)
            .Where(policy => allowedPeople is null || allowedPeople.Contains(policy.PersonId)).ToArray();
        foreach (var policy in trainedPolicies)
        {
            var prototype = ApplyAdapter(policy.Centroid, adapter);
            if (prototypes.TryGetValue(policy.PersonId, out var existing))
                prototypes[policy.PersonId] = existing.Concat([prototype]).ToArray();
            else prototypes[policy.PersonId] = [prototype];
        }
        var negativePrototypes = repository.GetRejectedFaceEmbeddings(selectedVersion, ownerKey)
            .GroupBy(face => face.PersonId)
            .ToDictionary(group => group.Key, group => BuildPrototypes(group.Select(face => ApplyAdapter(face.Embedding, adapter)), 12));
        var adaptiveThresholds = BuildAdaptiveThresholds(appliedThreshold, prototypes, negativePrototypes);
        foreach (var policy in learnedPolicies.Values)
            adaptiveThresholds[policy.PersonId] = Math.Max(appliedThreshold, policy.MatchThreshold);
        foreach (var policy in trainedPolicies)
            adaptiveThresholds[policy.PersonId] = Math.Max(adaptiveThresholds.GetValueOrDefault(policy.PersonId, appliedThreshold), policy.Threshold);
        var candidates = embeddings.Where(face => !face.ConflictResolved &&
            (face.CanReviewManualAssignment || face.AssignmentState is null or "suggested")).ToArray();
        var suggested = 0;
        var below = 0;
        var lowQualityDeferred = 0;
        var ambiguousDeferred = 0;
        var negativeConflictDeferred = 0;
        var staleSuggestionIds = new List<long>();
        var conflicts = new List<(long Face, long Manual, long Suggested)>();
        var considered = 0;

        for (var index = 0; index < candidates.Length; index++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var face = candidates[index];
            var isManual = face.CanReviewManualAssignment && reviewedSamples.ContainsKey(face.FaceId);
            if (!isManual) considered++;
            var candidateEmbedding = isManual ? reviewedSamples[face.FaceId].Embedding : ApplyAdapter(face.Embedding, adapter);
            var matches = prototypes
                .Select(pair => (PersonId: pair.Key, Score: isManual && pair.Key == face.PersonId
                    ? pair.Value.Concat(alternateSamples.GetValueOrDefault(pair.Key) ?? [])
                        .Where(prototype => !ReferenceEquals(prototype, candidateEmbedding))
                        .Select(prototype => Cosine(candidateEmbedding, prototype)).DefaultIfEmpty(-1).Max()
                    : pair.Value.Max(prototype => Cosine(candidateEmbedding, prototype))))
                .OrderByDescending(value => value.Score)
                .Take(2).ToArray();
            if (matches.Length == 0)
            {
                if (!isManual) below++;
                if (face.AssignmentState == "suggested") staleSuggestionIds.Add(face.FaceId);
                continue;
            }
            var match = matches.FirstOrDefault();
            var secondBestScore = matches.Length > 1 ? matches[1].Score : -1;
            var requiredThreshold = QualityAdjustedThreshold(appliedThreshold, face);
            var rejectedSimilarity = negativePrototypes.TryGetValue(match.PersonId, out var negatives)
                ? negatives.Max(prototype => Cosine(candidateEmbedding, prototype)) : -1;
            var adaptiveThreshold = adaptiveThresholds.GetValueOrDefault(match.PersonId, appliedThreshold);
            var deferred = false;
            if (match.Score < appliedThreshold)
            {
                if (!isManual) below++;
                deferred = true;
            }
            else if (match.Score < requiredThreshold) { if (!isManual) lowQualityDeferred++; deferred = true; }
            else if (match.Score - secondBestScore < 0.025) { if (!isManual) ambiguousDeferred++; deferred = true; }
            else if (match.Score < adaptiveThreshold || match.Score - rejectedSimilarity < 0.03)
            { if (!isManual) negativeConflictDeferred++; deferred = true; }

            if (deferred)
            {
                if (face.AssignmentState == "suggested") staleSuggestionIds.Add(face.FaceId);
            }
            else if (isManual)
            {
                if (face.PersonId is long assigned && assigned != match.PersonId)
                    conflicts.Add((face.FaceId, assigned, match.PersonId));
            }
            else if (!(face.AssignmentState == "suggested" && face.PersonId == match.PersonId) &&
                     people.SuggestFace(face.FaceId, match.PersonId, match.Score, expectedEpoch)) suggested++;
            if ((index + 1) % 100 == 0 || index + 1 == candidates.Length)
                progress?.Report((index + 1, candidates.Length));
        }
        cancellationToken.ThrowIfCancellationRequested();
        people.RecordAssignmentConflicts(conflicts, expectedEpoch);
        people.ClearAutomaticSuggestions(staleSuggestionIds, expectedEpoch);
        return new FaceSuggestionResult(considered, suggested, below, appliedThreshold,
            lowQualityDeferred, ambiguousDeferred, negativeConflictDeferred,
            prototypes.Count(pair => pair.Value.Count > 1), negativePrototypes.Sum(pair => pair.Value.Count));
    }

    /// <summary>Builds an immutable, model-scoped matcher for video detections.</summary>
    public Matcher CreateMatcher(string modelVersion, string? ownerKey = null)
    {
        if (string.IsNullOrWhiteSpace(modelVersion)) throw new ArgumentException("Model version is required.", nameof(modelVersion));
        var threshold = repository.GetFaceMatchThreshold(modelVersion) ?? 0.55;
        var adapter = repository.GetActiveFaceAdapter(modelVersion, ownerKey);
        var allowedPeople = ReadAllowedPeople(ownerKey);
        var positives = repository.GetEmbeddingsForMatching(modelVersion, ownerKey)
            .Where(face => face.AssignmentState == "confirmed" && face.PersonId is not null)
            .Select(face => (face.PersonId!.Value, Embedding: ApplyAdapter(face.Embedding, adapter)))
            .Concat(people.GetConfirmedVideoFaceEmbeddings(modelVersion, ownerKey)
                .Select(face => (face.PersonId, Embedding: ApplyAdapter(face.Embedding, adapter))));
        var prototypes = positives.GroupBy(face => face.Item1)
            .ToDictionary(group => group.Key, group => BuildPrototypes(group.Select(face => face.Embedding)));
        var personThresholds = new Dictionary<long, double>();
        foreach (var policy in repository.GetLearnedFacePolicies(modelVersion).Values)
        {
            if (allowedPeople is not null && !allowedPeople.Contains(policy.PersonId)) continue;
            if (prototypes.TryGetValue(policy.PersonId, out var existing))
                prototypes[policy.PersonId] = existing.Concat([ApplyAdapter(policy.Prototype, adapter)]).ToArray();
            personThresholds[policy.PersonId] = Math.Max(threshold, policy.MatchThreshold);
        }
        foreach (var policy in repository.GetTrainedFacePrototypes(modelVersion))
        {
            if (allowedPeople is not null && !allowedPeople.Contains(policy.PersonId)) continue;
            if (prototypes.TryGetValue(policy.PersonId, out var existing))
                prototypes[policy.PersonId] = existing.Concat([ApplyAdapter(policy.Centroid, adapter)]).ToArray();
            else prototypes[policy.PersonId] = [ApplyAdapter(policy.Centroid, adapter)];
            personThresholds[policy.PersonId] = Math.Max(personThresholds.GetValueOrDefault(policy.PersonId, threshold), policy.Threshold);
        }
        var negatives = repository.GetRejectedFaceEmbeddings(modelVersion, ownerKey)
            .GroupBy(face => face.PersonId)
            .ToDictionary(group => group.Key, group => BuildPrototypes(group.Select(face => ApplyAdapter(face.Embedding, adapter)), 12));
        return new Matcher(modelVersion, threshold, adapter, prototypes, negatives, personThresholds);
    }

    private HashSet<long>? ReadAllowedPeople(string? ownerKey)
    {
        if (ownerKey is null) return null;
        var publisher = ownerKey.StartsWith("publisher:", StringComparison.Ordinal) ? ownerKey[10..] : null;
        using var query = repository.Database.Command("""
            SELECT p.id FROM people p WHERE
                ($publisher IS NOT NULL AND EXISTS(SELECT 1 FROM sync_active_entity_identities e
                    WHERE e.kind='person' AND e.target_id=p.id AND e.publisher_id=$publisher))
                OR ($publisher IS NULL AND NOT EXISTS(SELECT 1 FROM sync_active_entity_identities e
                    JOIN sync_publishers s ON s.publisher_id=e.publisher_id
                    WHERE e.kind='person' AND e.target_id=p.id AND s.state='receiving'))
            """);
        query.Parameters.AddWithValue("$publisher", (object?)publisher ?? DBNull.Value);
        var result = new HashSet<long>();
        using var rows = query.ExecuteReader();
        while (rows.Read()) result.Add(rows.GetInt64(0));
        return result;
    }

    public sealed class Matcher(string modelVersion, double threshold, float[]? adapter,
        IReadOnlyDictionary<long, IReadOnlyList<float[]>> prototypes,
        IReadOnlyDictionary<long, IReadOnlyList<float[]>> negatives,
        IReadOnlyDictionary<long, double> personThresholds)
    {
        public string ModelVersion { get; } = modelVersion;

        public (long? PersonId, double? Score) Match(IReadOnlyList<float>? embedding,
            float detectionConfidence, double relativeArea)
        {
            if (embedding is null || prototypes.Count == 0) return (null, null);
            var candidate = ApplyAdapter(embedding.ToArray(), adapter);
            var matches = prototypes.Select(pair => (PersonId: pair.Key,
                    Score: pair.Value.Max(prototype => Cosine(candidate, prototype))))
                .OrderByDescending(match => match.Score).Take(2).ToArray();
            var best = matches[0];
            var second = matches.Length > 1 ? matches[1].Score : -1;
            var required = QualityAdjustedThreshold(threshold, detectionConfidence, relativeArea);
            if (best.Score < required || best.Score - second < 0.025) return (null, best.Score);
            var perPerson = personThresholds.GetValueOrDefault(best.PersonId, threshold);
            var negativeSimilarity = negatives.TryGetValue(best.PersonId, out var excluded)
                ? excluded.Max(prototype => Cosine(candidate, prototype)) : -1;
            if (best.Score < perPerson || best.Score - negativeSimilarity < 0.03) return (null, best.Score);
            return (best.PersonId, best.Score);
        }
    }

    private static float[] Mean(IEnumerable<float[]> vectors)
    {
        var items = vectors.Where(vector => vector.Length > 0).ToArray();
        if (items.Length == 0) return [];
        var length = items.Min(vector => vector.Length);
        var result = new float[length];
        foreach (var vector in items)
            for (var index = 0; index < length; index++) result[index] += vector[index];
        for (var index = 0; index < result.Length; index++) result[index] /= items.Length;
        var norm = Math.Sqrt(result.Sum(value => value * value));
        if (norm > double.Epsilon)
            for (var index = 0; index < result.Length; index++) result[index] = (float)(result[index] / norm);
        return result;
    }

    private static IReadOnlyList<float[]> BuildPrototypes(IEnumerable<float[]> vectors, int maximum = 8)
    {
        var samples = vectors.Where(vector => vector.Length > 0).ToArray();
        if (samples.Length == 0) return [];
        var mean = Mean(samples);
        var prototypes = new List<float[]>
        {
            samples.OrderByDescending(sample => Cosine(sample, mean)).First()
        };
        while (prototypes.Count < maximum)
        {
            var candidate = samples
                .Select(sample => (Sample: sample, Similarity: prototypes.Max(prototype => Cosine(sample, prototype))))
                .OrderBy(value => value.Similarity).First();
            if (candidate.Similarity >= 0.92) break;
            prototypes.Add(candidate.Sample);
        }
        return prototypes;
    }

    private static double QualityAdjustedThreshold(double baseline, FaceEmbeddingRecord face) =>
        QualityAdjustedThreshold(baseline, face.DetectionConfidence, face.RelativeArea);

    private static double QualityAdjustedThreshold(double baseline, float detectionConfidence, double relativeArea)
    {
        var adjustment = 0d;
        if (detectionConfidence < 0.85f) adjustment += 0.04;
        if (relativeArea < 0.01f) adjustment += 0.05;
        else if (relativeArea < 0.025f) adjustment += 0.03;
        return Math.Min(0.98, baseline + adjustment);
    }

    private static Dictionary<long, double> BuildAdaptiveThresholds(double baseline,
        IReadOnlyDictionary<long, IReadOnlyList<float[]>> positives,
        IReadOnlyDictionary<long, IReadOnlyList<float[]>> negatives)
    {
        var result = new Dictionary<long, double>();
        foreach (var (personId, negativeSamples) in negatives)
        {
            if (negativeSamples.Count < 3 || !positives.TryGetValue(personId, out var positivePrototypes)) continue;
            var scores = negativeSamples.Select(sample =>
                    positivePrototypes.Max(prototype => Cosine(sample, prototype)))
                .OrderBy(score => score).ToArray();
            var percentileIndex = Math.Clamp((int)Math.Ceiling(scores.Length * 0.95) - 1, 0, scores.Length - 1);
            result[personId] = Math.Min(0.98, Math.Max(baseline, scores[percentileIndex] + 0.03));
        }
        return result;
    }

    private static double Cosine(float[] left, float[] right)
    {
        if (left.Length == 0 || left.Length != right.Length) return -1;
        var length = left.Length;
        double dot = 0, leftNorm = 0, rightNorm = 0;
        for (var index = 0; index < length; index++)
        {
            dot += left[index] * right[index];
            leftNorm += left[index] * left[index];
            rightNorm += right[index] * right[index];
        }
        return leftNorm <= 0 || rightNorm <= 0 ? -1 : dot / Math.Sqrt(leftNorm * rightNorm);
    }

    private static float[] ApplyAdapter(float[] vector, float[]? weights)
    {
        if (weights is null || weights.Length != vector.Length) return vector;
        var result = new float[vector.Length];
        double norm = 0;
        for (var index = 0; index < vector.Length; index++)
        {
            result[index] = vector[index] * weights[index];
            norm += result[index] * result[index];
        }
        if (norm <= 0) return vector;
        var scale = 1 / Math.Sqrt(norm);
        for (var index = 0; index < result.Length; index++) result[index] = (float)(result[index] * scale);
        return result;
    }
}
