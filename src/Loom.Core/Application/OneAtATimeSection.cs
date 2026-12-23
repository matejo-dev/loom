namespace Loom.Core.Application;

/// <summary>
/// Runs commands, queries and the steps of a poll one at a time: each waits for the one before to end. Reads of a source and
/// calls to a model are made outside it.
/// </summary>
internal sealed class OneAtATimeSection : IDisposable
{
    private readonly SemaphoreSlim _oneAtATime = new(1, 1);

    public async Task<T> RunAsync<T>(Func<T> body, CancellationToken cancellationToken)
    {
        await _oneAtATime.WaitAsync(cancellationToken);
        try
        {
            return body();
        }
        finally
        {
            _oneAtATime.Release();
        }
    }

    public void Dispose()
    {
        // The semaphore needs no disposal: its wait handle is never created.
    }
}
