using IptvPlayer.Services;

namespace IptvPlayer.Tests;

public class UiHangProbeTests
{
    [Fact]
    public void Describe_ReportsWaitReasonAndNativeFramesOfABlockedThread()
    {
        using var started = new ManualResetEventSlim();
        using var release = new ManualResetEventSlim();
        var worker = new Thread(() =>
        {
            UiHangProbe.Capture();
            started.Set();
            release.Wait();
        }) { IsBackground = true };
        worker.Start();
        Assert.True(started.Wait(TimeSpan.FromSeconds(5)));

        try
        {
            // Let the slim event finish spinning: the wait moves into the kernel
            Thread.Sleep(200);
            var description = UiHangProbe.Describe();

            Assert.Contains("Wait/", description);
            Assert.Contains("IP=", description);
            Assert.Contains("стек:", description);
            Assert.True(description.Contains("ntdll", StringComparison.OrdinalIgnoreCase), description);
        }
        finally
        {
            release.Set();
            worker.Join(TimeSpan.FromSeconds(5));
        }
    }

    [Fact]
    public void Recent_KeepsTheThreadPhasesInOrder()
    {
        var threadId = Environment.CurrentManagedThreadId;

        UiTrace.Mark("first");
        UiTrace.Mark("second");

        var recent = UiTrace.Recent(threadId);
        Assert.Contains("first → second (+", recent);
        Assert.EndsWith("мс)", recent);
    }
}
