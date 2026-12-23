using Loom.Core.Extraction;
using Loom.Core.Storage;

namespace Loom.Core.Intake;

/// <summary>Records, in a transaction of its own, the provider calls of an operation that serves no excerpt.</summary>
internal sealed class ProviderCallRecorder(IOwnerStore store, TimeProvider time)
{
    internal bool RecordCalls(LlmOperation operation, IReadOnlyList<ProviderCall> calls)
    {
        using var tx = store.Begin();
        var now = time.GetUtcNow();
        foreach (var call in calls)
        {
            tx.ProviderCalls.Add(new ProviderCallRecord(null, now, operation, call));
        }

        tx.Commit();
        return true;
    }
}
