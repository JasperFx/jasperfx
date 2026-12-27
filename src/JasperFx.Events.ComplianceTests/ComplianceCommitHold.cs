using System;
using System.Threading;
using System.Threading.Tasks;

namespace JasperFx.Events.ComplianceTests;

/// <summary>
/// jasperfx#1531: stops one save between the last of its SQL and its commit, so a fact can start a second save while
/// the first still holds whatever it took. A fixture wires it in through
/// <see cref="EventStoreComplianceFixture{TOperations,TQuerySession}.HoldSaveAtCommit" />: the store's own
/// before-commit hook (Marten's and Polecat's <c>ITransactionParticipant.BeforeCommitAsync</c>) awaits
/// <see cref="WaitAtCommitAsync" />.
/// </summary>
public sealed class ComplianceCommitHold
{
    private readonly TaskCompletionSource<bool> _reached = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly TaskCompletionSource<bool> _release = new(TaskCreationOptions.RunContinuationsAsynchronously);

    /// <summary>How long a held save waits before it gives up, so a fact that never releases cannot hang a run.</summary>
    public TimeSpan Timeout { get; set; } = TimeSpan.FromSeconds(30);

    /// <summary>Completes once the held save has reached its commit point.</summary>
    public Task Reached => _reached.Task;

    /// <summary>Lets the held save commit.</summary>
    public void Release() => _release.TrySetResult(true);

    /// <summary>
    /// Called by the store's before-commit hook, inside the held save's open transaction: says the commit point was
    /// reached, then waits for <see cref="Release" />.
    /// </summary>
    public async Task WaitAtCommitAsync(CancellationToken token)
    {
        _reached.TrySetResult(true);
        await _release.Task.WaitAsync(Timeout, token).ConfigureAwait(false);
    }
}
