namespace StorageChronicle.Core;

/// <summary>An immutable in-flight retention preview request bound to its draft, database context and generation.</summary>
public sealed record RetentionPreviewRequest(long Generation, string ContextKey, RetentionPolicy Draft);

/// <summary>A completed retention preview verified against the exact draft, database context and generation that produced it.</summary>
public sealed record VerifiedRetentionPreview(long Generation, string ContextKey, RetentionPolicy Draft, SnapshotRemovalPlan Plan);

/// <summary>
/// Tracks asynchronous retention preview requests and guarantees that only a current, completed preview
/// bound to the exact immutable draft, database context and generation can authorize saving an enabled
/// retention policy. Disabling retention never requires a preview.
/// </summary>
public sealed class RetentionPreviewCoordinator
{
    private long _generation;
    private string? _contextKey;
    private VerifiedRetentionPreview? _completed;

    public long CurrentGeneration => _generation;
    public string? CurrentContextKey => _contextKey;
    public VerifiedRetentionPreview? CompletedPreview => _completed;

    /// <summary>Binds the coordinator to a database/refresh context and invalidates any previous or pending preview.</summary>
    public void SetContext(string contextKey)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(contextKey);
        _contextKey = contextKey;
        _generation++;
        _completed = null;
    }

    /// <summary>Invalidates any pending or completed preview (on edits, toggles, refresh or invalid input).</summary>
    public void Invalidate()
    {
        _generation++;
        _completed = null;
    }

    /// <summary>Starts a new preview request for an immutable draft, invalidating any earlier request or result.</summary>
    public RetentionPreviewRequest BeginPreview(RetentionPolicy draft)
    {
        ArgumentNullException.ThrowIfNull(draft);
        draft.Validate();
        if (string.IsNullOrWhiteSpace(_contextKey))
            throw new InvalidOperationException("No snapshot database is attached.");
        _generation++;
        _completed = null;
        return new(_generation, _contextKey, draft);
    }

    /// <summary>
    /// Publishes a preview result only when its generation, database context and immutable draft still match
    /// the active state. Stale or out-of-order completions (including after editing away and back) are ignored.
    /// </summary>
    public bool TryComplete(RetentionPreviewRequest request, SnapshotRemovalPlan plan, RetentionPolicy? currentDraft)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(plan);
        if (request.Generation != _generation ||
            !string.Equals(request.ContextKey, _contextKey, StringComparison.Ordinal) ||
            currentDraft is null ||
            currentDraft != request.Draft)
            return false;
        _completed = new(request.Generation, request.ContextKey, request.Draft, plan);
        return true;
    }

    /// <summary>
    /// Handles a preview failure only when the request is still current. Stale errors are ignored and never
    /// overwrite newer feedback or clear a newer valid preview.
    /// </summary>
    public bool TryFail(RetentionPreviewRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (request.Generation != _generation ||
            !string.Equals(request.ContextKey, _contextKey, StringComparison.Ordinal))
            return false;
        _generation++;
        _completed = null;
        return true;
    }

    /// <summary>
    /// Verifies whether the current draft may be saved. Disabling retention is permitted without a preview;
    /// enabling retention requires a completed preview bound to the exact current draft, context and generation.
    /// </summary>
    public bool TryAuthorizeSave(RetentionPolicy? currentDraft, string? currentContextKey, out RetentionPolicy? policyToSave)
    {
        policyToSave = null;
        if (currentDraft is null || string.IsNullOrWhiteSpace(currentContextKey) ||
            !string.Equals(currentContextKey, _contextKey, StringComparison.Ordinal))
            return false;
        try { currentDraft.Validate(); }
        catch (ArgumentException) { return false; }

        if (!currentDraft.Enabled)
        {
            policyToSave = currentDraft;
            return true;
        }

        if (_completed is not { } completed ||
            completed.Generation != _generation ||
            !string.Equals(completed.ContextKey, currentContextKey, StringComparison.Ordinal) ||
            !completed.Draft.Enabled ||
            completed.Draft != currentDraft)
            return false;

        policyToSave = completed.Draft;
        return true;
    }
}
