using System;
using System.Threading;
using System.Threading.Tasks;

namespace IptvPlayer.Services;

//iptvplayer_cache.db is shared by the playlist cache and the resume-position
// store: playlist maintenance holds its write lock for seconds, and the
// periodic resume saves skip such windows instead of queueing behind them
internal static class CacheDbCoordinator
{
    private static int _heavyOperations;

    public static bool HeavyOperationRunning => Volatile.Read(ref _heavyOperations) > 0;

    // Runs a playlist cache operation off the UI thread under the heavy marker
    public static Task RunHeavyAsync(Func<Task> operation) => Task.Run(async () =>
    {
        Interlocked.Increment(ref _heavyOperations);
        try
        {
            await operation();
        }
        finally
        {
            Interlocked.Decrement(ref _heavyOperations);
        }
    });
}
