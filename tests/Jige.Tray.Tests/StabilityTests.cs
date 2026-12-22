namespace Jige.Tray.Tests;

public sealed class StabilityTests
{
    private static readonly TimeSpan Patience = TimeSpan.FromSeconds(10);

    private static TaskCompletionSource Signal() => new(TaskCreationOptions.RunContinuationsAsynchronously);

    [Fact]
    public async Task StuckListenerDoesNotBlockTheNextPoll()
    {
        var stuck = Signal();
        Assert.False(await PushListenerGate.WaitForExitAsync(stuck.Task, TimeSpan.FromMilliseconds(30), default)
            .WaitAsync(Patience));

        Assert.True(await PushListenerGate.WaitForExitAsync(Task.CompletedTask, TimeSpan.Zero, default));
        // 监听自身异常或取消都算已退出，不影响轮询；监听抛出的 TimeoutException 也不能误判为等待超时。
        Assert.True(await PushListenerGate.WaitForExitAsync(Task.FromException(new TimeoutException()), Patience, default));
        Assert.True(await PushListenerGate.WaitForExitAsync(Task.FromCanceled(new(true)), Patience, default));

        using var exit = new CancellationTokenSource();
        var waiting = PushListenerGate.WaitForExitAsync(stuck.Task, Patience, exit.Token);
        exit.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => waiting);
    }

    [Fact]
    public async Task StuckInterfaceNeverStacksListenersAndRecovers()
    {
        var gate = new PushListenerGate();
        var stuck = Signal();
        int started = 0;
        var first = gate.RunAsync("hid-a", () => { started++; return stuck.Task; }, default);

        // 多轮重建都不会再打开卡住的接口，且能立即取消。
        for (int i = 0; i < 5; i++)
        {
            using var round = new CancellationTokenSource();
            var retry = gate.RunAsync("HID-A", () => { started++; return Task.CompletedTask; }, round.Token);
            Assert.False(retry.IsCompleted);
            round.Cancel();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => retry);
        }
        Assert.Equal(1, started);

        // 其他接口不受影响。
        bool other = false;
        await gate.RunAsync("hid-b", () => { other = true; return Task.CompletedTask; }, default).WaitAsync(Patience);
        Assert.True(other);

        // 驱动恢复后，等待中的监听自动接上；监听失败也会释放接口。
        var next = gate.RunAsync("hid-a", () => { started++; throw new IOException(); }, default);
        stuck.SetResult();
        await first.WaitAsync(Patience);
        await Assert.ThrowsAsync<IOException>(() => next.WaitAsync(Patience));
        await gate.RunAsync("hid-a", () => { started++; return Task.CompletedTask; }, default).WaitAsync(Patience);
        Assert.Equal(3, started);
    }

    [Fact]
    public async Task WriterKeepsOnlyTheLatestPendingValueAndSurvivesErrors()
    {
        using var entered = new SemaphoreSlim(0);
        using var release = new SemaphoreSlim(0);
        List<string> written = [];
        int errors = 0;
        var writer = new LatestWriter<string>(value =>
        {
            entered.Release();
            Assert.True(release.Wait(Patience));
            if (value == "a")
                throw new IOException();
            written.Add(value);
        }, _ => { errors++; throw new InvalidOperationException(); });

        writer.Post("a");
        Assert.True(await entered.WaitAsync(Patience));
        writer.Post("b");
        writer.Post("c");
        release.Release(2);
        await writer.Work.WaitAsync(Patience);
        Assert.Equal(new[] { "c" }, written);
        Assert.Equal(1, errors);
    }

    [Fact]
    public async Task ConcurrentPostsNeverOverlapWritesOrLoseTheLastValue()
    {
        int active = 0, overlaps = 0;
        string last = "";
        var writer = new LatestWriter<string>(value =>
        {
            if (Interlocked.Increment(ref active) != 1)
                Interlocked.Increment(ref overlaps);
            Thread.SpinWait(20);
            last = value;
            Interlocked.Decrement(ref active);
        }, _ => { });

        // 每次提交都尽量撞上写入任务刚要结束的瞬间。
        for (int i = 0; i < 20_000; i++)
        {
            writer.Post(i.ToString());
            Thread.SpinWait(i % 60);
        }
        await writer.Work.WaitAsync(Patience);
        Assert.Equal(0, overlaps);
        Assert.Equal("19999", last);
    }
}
