namespace DrishtiRemote.Core.Services;

/// <summary>
/// A host-initiated file transfer offer awaiting a decision on the controller. The viewer
/// accepts or declines it; if nobody responds before <see cref="ExpiresAtUtc"/> the offer is declined.
/// </summary>
public sealed class HostFileOffer
{
    private readonly TaskCompletionSource<bool> _decision = new(TaskCreationOptions.RunContinuationsAsynchronously);

    internal HostFileOffer(Guid transferId, string fileName, long fileSize, DateTimeOffset expiresAtUtc)
    {
        TransferId = transferId;
        FileName = fileName;
        FileSize = fileSize;
        ExpiresAtUtc = expiresAtUtc;
    }

    public Guid TransferId { get; }

    public string FileName { get; }

    public long FileSize { get; }

    public DateTimeOffset ExpiresAtUtc { get; }

    public Task<bool> Decision => _decision.Task;

    public bool IsCompleted => _decision.Task.IsCompleted;

    public void Accept() => _decision.TrySetResult(true);

    public void Decline() => _decision.TrySetResult(false);

    internal async Task<bool> WaitForDecisionAsync(CancellationToken cancellationToken)
    {
        return await _decision.Task.WaitAsync(cancellationToken).ConfigureAwait(false);
    }
}
