namespace Picer.Core.People;

/// <summary>Monitors a remote training job without blocking the UI thread.</summary>
public sealed class TrainingJobMonitor
{
    private readonly FaceTrainingSubmissionService _submission;

    public TrainingJobMonitor(FaceTrainingSubmissionService submission) => _submission = submission;

    public async Task<TrainingSubmissionResult> WaitAsync(
        string jobId,
        IProgress<TrainingJobProgress>? progress = null,
        TimeSpan? timeout = null,
        CancellationToken cancellationToken = default,
        Func<TrainingSubmissionResult, CancellationToken, Task>? onStatus = null,
        string initialStatus = "queued")
    {
        using var timeoutSource = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeoutSource.CancelAfter(timeout ?? TimeSpan.FromHours(1));
        var token = timeoutSource.Token;
        var started = System.Diagnostics.Stopwatch.StartNew();
        var previousStatus = TrainingJobStateMachine.Normalize(initialStatus);
        TrainingSubmissionResult? previousResult = null;
        var delay = TimeSpan.FromSeconds(1);
        while (true)
        {
            await Task.Delay(delay, token).ConfigureAwait(false);
            var result = await _submission.PollAsync(jobId, token).ConfigureAwait(false);
            var currentStatus = TrainingJobStateMachine.Normalize(result.Status);
            if (!TrainingJobStateMachine.CanTransition(previousStatus, currentStatus))
                throw new InvalidOperationException($"训练任务状态非法跃迁：{previousStatus} -> {currentStatus}");
            previousStatus = currentStatus;
            if (result != previousResult && onStatus is not null)
                await onStatus(result, token).ConfigureAwait(false);
            previousResult = result;
            progress?.Report(new TrainingJobProgress(jobId, result.Status, started.Elapsed));
            if (TrainingJobStateMachine.IsTerminal(currentStatus)) return result;
            delay = TimeSpan.FromSeconds(currentStatus == "recoverable" ? 5 : 1);
        }
    }
}

public sealed record TrainingJobProgress(string JobId, string Status, TimeSpan Elapsed);
