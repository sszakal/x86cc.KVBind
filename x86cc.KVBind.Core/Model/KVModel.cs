using System;

namespace x86cc.KVBind.Core.Model;

public class KVModel
{
    private readonly KVOverlayRef overlayRef;

    // Where this object is in the draft and in the snapshot, remembered between reads.
    private KVDictionary.Place? draftPlace;
    private KVDictionary.Place? snapshotPlace;

    public KVModel()
        : this(KVOverlayRef.From(KVOverlay.Create(new KVSnapshot(), "system")), string.Empty)
    {
    }

    public KVModel(KVOverlay overlay)
        : this(KVOverlayRef.From(overlay), string.Empty)
    {
    }

    internal KVModel(KVOverlayRef overlayRef, string dataPath)
    {
        this.overlayRef = overlayRef;
        this.DataPath = KVPath.Normalize(dataPath);
    }

    public KVOverlay Overlay => this.overlayRef.Value;

    internal string DataPath { get; }

    public TValue Get<TValue>(string segment)
    {
        ArgumentNullException.ThrowIfNull(segment);

        if (!this.TryGetValue(segment, out var value) || value?.Value is null)
        {
            return default!;
        }

        return value.Value is TValue typed
            ? KVListValue.Copy(typed)
            : throw new InvalidCastException($"Stored value '{this.ResolveDataPath(segment)}' is '{value.Value.GetType().FullName}', not '{typeof(TValue).FullName}'.");
    }

    public void Set<TValue>(string segment, TValue value)
    {
        this.Overlay.Set(this.ResolveDataPath(segment), new KVValue<TValue>(KVListValue.Copy(value)));
    }

    public bool Remove(string segment)
    {
        ArgumentNullException.ThrowIfNull(segment);
        return this.Overlay.Remove(this.ResolveDataPath(segment));
    }

    public void ReplaceOverlay(KVOverlay overlay)
    {
        ArgumentNullException.ThrowIfNull(overlay);
        this.overlayRef.Value = overlay;
    }

    internal KVModel CreateChildModel(string childSegment)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(childSegment);
        return new KVModel(this.overlayRef, KVPath.Combine(this.DataPath, childSegment));
    }

    internal bool TryGetValue(string segment, out KVValue? value)
    {
        ArgumentNullException.ThrowIfNull(segment);

        // The common case, a field of this node, is looked up by its two parts, without putting the path together.
        var field = segment.AsSpan().Trim('/');
        return field.Contains('/')
            ? this.Overlay.TryGet(this.ResolveDataPath(segment), out value)
            : this.Overlay.TryGet(this.DataPath, field, ref this.draftPlace, ref this.snapshotPlace, out value);
    }

    internal void SetValue(string segment, KVValue value)
    {
        this.Overlay.Set(this.ResolveDataPath(segment), value);
    }

    private string ResolveDataPath(string segment)
    {
        ArgumentNullException.ThrowIfNull(segment);
        return KVPath.Combine(this.DataPath, KVPath.Normalize(segment));
    }
}

// Shared mutable overlay reference — all KVModel instances created from the same root
// share one KVOverlayRef, so ReplaceOverlay is O(1) with no tree traversal.
internal sealed class KVOverlayRef
{
    public KVOverlay Value { get; set; } = null!;

    public static KVOverlayRef From(KVOverlay overlay) => new() { Value = overlay };
}
