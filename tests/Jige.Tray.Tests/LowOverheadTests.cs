using Jige.Tray;

namespace Jige.Tray.Tests;

public sealed class LowOverheadTests
{
    private static TraySettings Load(string json, out string saved)
    {
        var folder = Directory.CreateTempSubdirectory("jige-defaults-");
        try
        {
            var files = new TrayFiles(folder.FullName);
            File.WriteAllText(files.ConfigPath, json);
            Assert.True(files.TryLoadSettings(out var settings));
            saved = File.ReadAllText(files.ConfigPath);
            return settings;
        }
        finally
        {
            folder.Delete(recursive: true);
        }
    }

    private static void AssertDefaults(TraySettings settings)
    {
        Assert.Equal(15, settings.LowBatteryThreshold);
        Assert.Equal(60, settings.PollSeconds);
        Assert.Equal(300, settings.GamePollSeconds);
        Assert.True(settings.ShowBluetoothDevices);
        Assert.True(settings.GameSilent);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void InstallerConfigKeepsDefaultsForMissingFields(bool autostart)
    {
        // 与 installer/jige.iss 的 CurStepChanged 写出的内容一致。
        var settings = Load($"{{\"startWithWindows\":{(autostart ? "true" : "false")},\"welcomeShown\":false}}", out _);
        AssertDefaults(settings);
        Assert.Equal(autostart, settings.StartWithWindows);
        Assert.False(settings.WelcomeShown);
    }

    [Fact]
    public void DamagedLegacyConfigIsRepairedAndSaved()
    {
        var settings = Load("""
            {"lowBatteryThreshold":0,"pollSeconds":30,"gamePollSeconds":30,"gameSilent":false,
             "showBluetoothDevices":false,"startWithWindows":false,"deviceAliases":{"mouse:1":"鼠标"}}
            """, out string saved);
        AssertDefaults(settings);
        Assert.False(settings.StartWithWindows);
        Assert.Equal("鼠标", settings.DeviceAliases["mouse:1"]);
        Assert.Contains("\"settingsVersion\": 1", saved);
    }

    [Fact]
    public void RepairRespectsUserChoicesAndRunsOnce()
    {
        // 改过阈值的旧配置：开关可能是用户自己关的，不动；只修正界面无法设置的游戏间隔。
        var chosen = Load("""
            {"lowBatteryThreshold":20,"pollSeconds":120,"gamePollSeconds":120,"gameSilent":false,"showBluetoothDevices":false}
            """, out _);
        Assert.Equal(20, chosen.LowBatteryThreshold);
        Assert.Equal(120, chosen.PollSeconds);
        Assert.Equal(300, chosen.GamePollSeconds);
        Assert.False(chosen.GameSilent);
        Assert.False(chosen.ShowBluetoothDevices);

        var manual = Load("""
            {"settingsVersion":1,"lowBatteryThreshold":0,"pollSeconds":30,"gamePollSeconds":30,"gameSilent":false,"showBluetoothDevices":false}
            """, out _);
        Assert.Equal(0, manual.LowBatteryThreshold);
        Assert.Equal(30, manual.GamePollSeconds);
        Assert.False(manual.ShowBluetoothDevices);
    }

    [Fact]
    public void HeartbeatSlowsWhenQuietOrIdleAndRecoversOnChange()
    {
        var schedule = new PollSchedule(0);
        schedule.Start(0, game: false);
        schedule.Complete();
        long Interval(bool game = false, bool idle = false) => schedule.HeartbeatDue(0, game, true, idle)!.Value;

        Assert.Equal(8_000, Interval());
        for (int i = 0; i < PollSchedule.QuietHeartbeatThreshold; i++)
        {
            Assert.Equal(8_000, Interval());
            schedule.RecordHeartbeatOutcome(changed: false);
        }
        Assert.Equal(16_000, Interval());
        Assert.Equal(30_000, Interval(idle: true));
        Assert.Equal(30_000, Interval(game: true));

        schedule.RecordHeartbeatOutcome(changed: true);
        Assert.Equal(8_000, Interval());
        for (int i = 0; i < 5; i++)
            schedule.RecordHeartbeatOutcome(changed: false);
        schedule.NotifyDeviceChange();
        Assert.Equal(8_000, Interval());
    }

    [Fact]
    public void IdleAndNewInputUseWrappingTicks()
    {
        Assert.False(PollSchedule.IsUserIdle(null, 500_000));
        Assert.False(PollSchedule.IsUserIdle(400_000, 500_000));
        Assert.True(PollSchedule.IsUserIdle(380_000, 500_000));
        Assert.True(PollSchedule.IsUserIdle(uint.MaxValue - 60_000, 60_000));
        // 取时间戳之后又有新输入，差值为负，不算空闲。
        Assert.False(PollSchedule.IsUserIdle(500_010, 500_000));

        var schedule = new PollSchedule(0);
        Assert.True(schedule.HasNewInput(10));
        schedule.SyncLastInputTick(10);
        Assert.False(schedule.HasNewInput(10));
        Assert.True(schedule.HasNewInput(11));
        Assert.False(schedule.HasNewInput(null));
        Assert.Equal(500, schedule.InputCheckDelayMs(100_000));
        Assert.Equal(1_000, schedule.InputCheckDelayMs(100_000, userIdle: true));
    }

    [Fact]
    public async Task SlowReceiverDoesNotBlockOthersAndSameReceiverStaysSerial()
    {
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var others = new CountdownEvent(2);
        int sameReceiver = 0;
        (string Receiver, int Id)[] items = [("slow", 0), ("b", 1), ("SLOW", 2), ("c", 3)];
        var work = ReceiverReads.RunAsync(items, item => item.Receiver, async item =>
        {
            if (item.Receiver.Equals("slow", StringComparison.OrdinalIgnoreCase))
            {
                Assert.Equal(1, Interlocked.Increment(ref sameReceiver));
                await release.Task;
                Interlocked.Decrement(ref sameReceiver);
            }
            else
                others.Signal();
            return item.Id;
        }, CancellationToken.None);

        Assert.True(others.Wait(TimeSpan.FromSeconds(10)));
        Assert.False(work.IsCompleted);
        release.SetResult();
        int[] order = await work;
        Assert.Equal(new[] { 0, 1, 2, 3 }, order);
    }

    [Fact]
    public async Task ParallelReadsAreBoundedAndCancellable()
    {
        int active = 0, peak = 0;
        await ReceiverReads.RunAsync(Enumerable.Range(0, 12).ToArray(), item => item.ToString(), async item =>
        {
            int now = Interlocked.Increment(ref active);
            int seen;
            while (now > (seen = Volatile.Read(ref peak)) && Interlocked.CompareExchange(ref peak, now, seen) != seen) { }
            await Task.Delay(10);
            Interlocked.Decrement(ref active);
            return item;
        }, CancellationToken.None);
        Assert.InRange(peak, 1, ReceiverReads.MaxParallel);

        using var cancelled = new CancellationTokenSource();
        cancelled.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => ReceiverReads.RunAsync(
            [1], item => "a", Task.FromResult, cancelled.Token));
    }
}
