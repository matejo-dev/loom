using Loom.Core.Extraction;
using Loom.Llm;

namespace Loom.Eval;

/// <summary>
/// Wraps the real provider to keep the last raw response (JSON, usage, reported model), which the
/// evaluation writes out but the operation's typed outcome does not carry. Calls are sequential.
/// </summary>
internal sealed class RecordingProvider(IStructuredCompletionProvider inner) : IStructuredCompletionProvider
{
    public StructuredCompletionResponse? Last { get; private set; }

    public string Name => inner.Name;

    public ProviderBilling Billing => inner.Billing;

    public async Task<StructuredCompletionResponse> CompleteAsync(StructuredCompletionRequest request, CancellationToken cancellationToken)
    {
        Last = null;
        Last = await inner.CompleteAsync(request, cancellationToken).ConfigureAwait(false);
        return Last;
    }
}
