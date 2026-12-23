namespace DrishtiRemote.Core.Services;

/// <summary>
/// A host-initiated file transfer offer awaiting a decision on the controller. The viewer
/// accepts or declines it; if nobody responds before <see cref="ExpiresAtUtc"/> the offer is declined.
/// </summary>
public sealed class HostFileOffer
{
    private readonly TaskCompletionSource<bool> _decision = new(TaskCreationOptions.RunContinuationsAsynchronously);

    internal HostFileOffer(Guid transferId, string fileName, long fileSize, DateTimeOffset expiresAtUtc, string? resumeKey = null, long resumeOffset = 0, string? clipboardGroup = null, bool clipboardLast = false)
    {
        TransferId = transferId;
        FileName = fileName;
        FileSize = fileSize;
        ExpiresAtUtc = expiresAtUtc;
        ResumeKey = resumeKey;
        ResumeOffset = Math.Clamp(resumeOffset, 0, Math.Max(0, fileSize));
        ClipboardGroup = clipboardGroup;
        ClipboardLast = clipboardLast;
    }

    public Guid TransferId { get; }

    public string FileName { get; }

    public long FileSize { get; }

    /// <summary>Bytes already staged locally for this file; the sender resumes after this offset.</summary>
    public long ResumeOffset { get; }

    public bool IsResume => ResumeOffset > 0;

    internal string? ResumeKey { get; }

    /// <summary>Non-null when this file is part of an automatic clipboard-files sync batch (accepted without a prompt).</summary>
    internal string? ClipboardGroup { get; }

    /// <summary>True for the last file of a clipboard-files sync batch; its completion updates the clipboard.</summary>
    internal bool ClipboardLast { get; }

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
