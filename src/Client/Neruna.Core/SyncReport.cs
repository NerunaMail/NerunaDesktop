using Microsoft.Extensions.Logging;
using Neruna.Core.Accounts;
using Neruna.Core.Providers;

namespace Neruna.Core;

/// <summary>Outcome of syncing several connections; one failing connection never stops the others.</summary>
public sealed class SyncReport
{
    private readonly List<(ServiceConnection Connection, Exception Error)> _failures = [];
    private readonly List<ServiceConnection> _skipped = [];

    public int SucceededConnections { get; private set; }

    public IReadOnlyList<(ServiceConnection Connection, Exception Error)> Failures => _failures;

    /// <summary>Connections whose provider is not available in this build (e.g. CalDAV before it ships).</summary>
    public IReadOnlyList<ServiceConnection> Skipped => _skipped;

    /// <summary>Runs <paramref name="sync"/> for every connection of <paramref name="kind"/> across all accounts.</summary>
    /// <param name="parallel">How many connections at the same time; 1: one after the other, in the order of the accounts.</param>
    internal static async Task<SyncReport> ForEachConnectionAsync(
        IAccountStore accounts,
        ServiceKind kind,
        Func<ServiceConnection, CancellationToken, Task> sync,
        ILogger logger,
        CancellationToken cancellationToken,
        SyncActivity? activity = null,
        int parallel = 1)
    {
        var report = new SyncReport();
        var connections = (await accounts.GetAccountsAsync(cancellationToken))
            .SelectMany(account => account.ConnectionsOf(kind).Select(connection => (account, connection))).ToList();
        if (parallel <= 1)
        {
            foreach (var (account, connection) in connections)
            {
                await report.RunAsync(account, connection, kind, sync, logger, activity, cancellationToken);
            }
        }
        else
        {
            await Parallel.ForEachAsync(connections, new ParallelOptions { MaxDegreeOfParallelism = parallel, CancellationToken = cancellationToken },
                async (c, token) => await report.RunAsync(c.account, c.connection, kind, sync, logger, activity, token));
        }

        return report;
    }

    private async Task RunAsync(Account account, ServiceConnection connection, ServiceKind kind, Func<ServiceConnection, CancellationToken, Task> sync,
        ILogger logger, SyncActivity? activity, CancellationToken cancellationToken)
    {
        activity?.Started(account, connection);
        try
        {
            await sync(connection, cancellationToken);
            lock (_failures)
            {
                SucceededConnections++;
            }

            activity?.Finished(connection, null);
        }
        catch (ProviderNotFoundException)
        {
            lock (_failures)
            {
                _skipped.Add(connection);
            }

            activity?.Skipped(connection);
        }
        catch (OperationCanceledException ex) when (cancellationToken.IsCancellationRequested)
        {
            activity?.Finished(connection, ex);
            throw;
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "{Kind} sync failed for connection {ConnectionId}", kind, connection.Id);
            lock (_failures)
            {
                _failures.Add((connection, ex));
            }

            activity?.Finished(connection, ex);
        }
    }
}
