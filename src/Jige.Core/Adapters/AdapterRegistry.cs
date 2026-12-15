namespace Jige.Core.Adapters;

public sealed record DetectedDevice(IDeviceAdapter Adapter, DeviceTarget Target)
{
    public bool IsMultiDevice => Adapter is IMultiDeviceAdapter;
    public PresenceProbeKind PresenceKind =>
        Adapter is IPresenceAdapter presence ? presence.PresenceKind : PresenceProbeKind.FullPollOnly;
}

public sealed class AdapterRegistry
{
    private sealed class ReceiverLock
    {
        public readonly SemaphoreSlim Gate = new(1);
        public int References;
    }

    private static readonly Dictionary<string, ReceiverLock> Receivers = new(StringComparer.OrdinalIgnoreCase);
    private readonly IDeviceAdapter[] adapters;

    public AdapterRegistry(params IDeviceAdapter[] adapters) => this.adapters = [.. adapters];

    public static AdapterRegistry CreateDefault(
        int sonyBaudRate = 115200,
        SafetyGateStore? gates = null,
        Func<bool>? isInzoneHubRunning = null) =>
        CreateDefault(sonyBaudRate, gates, isInzoneHubRunning, null);

    /// <summary>接收器槽位按接收器设备 ID 和槽号索引，仅用于恢复已读到过电量的设备身份。</summary>
    public static AdapterRegistry CreateDefault(
        IReadOnlyDictionary<string, DeviceIdentity> savedLogitechSlots, SafetyGateStore? gates) =>
        CreateDefault(115200, gates, null, savedLogitechSlots);

    private static AdapterRegistry CreateDefault(
        int sonyBaudRate, SafetyGateStore? gates, Func<bool>? isInzoneHubRunning,
        IReadOnlyDictionary<string, DeviceIdentity>? savedLogitechSlots, PassiveMouseAdapter? passiveMouse = null) =>
        new(new FinalmouseAdapter(gates), new SonyInzoneAdapter(sonyBaudRate, isInzoneHubRunning),
            new MouseReceiverAdapter(gates), new LogitechHidppAdapter(gates, savedLogitechSlots), new LogitechHeadsetAdapter(),
            new RazerFeatureAdapter(), new RazerHeadsetAdapter(gates: gates),
            new AsusHidAdapter(gates), new AsusOmniAdapter(gates), new MchoseKbAdapter(gates), new MchoseMouseAdapter(gates),
            passiveMouse ?? new PassiveMouseAdapter(), new RapooVt9Adapter(),
            new SteelSeriesAdapter(gates), new HyperXHeadsetAdapter(gates), new CorsairAdapter(gates),
            new SplitCompxAdapter(gates), new ExtendedPeripheralsAdapter(gates), new StandardHidBatteryAdapter());

    internal static AdapterRegistry CreateForDiagnostics(int sonyBaudRate, SafetyGateStore? gates, AdapterRegistry? liveRegistry) =>
        CreateDefault(sonyBaudRate, gates, null, null, liveRegistry?.adapters.OfType<PassiveMouseAdapter>().FirstOrDefault());

    internal IReadOnlyList<IDeviceAdapter> Adapters => adapters;

    /// <summary>拓扑重建、系统恢复或用户主动刷新时重置适配器离线退避、旁路与端点状态缓存。</summary>
    public void ResetPollingCaches()
    {
        foreach (var adapter in adapters)
        {
            if (adapter is SonyInzoneAdapter sony)
                sony.ResetBackoff();
            else if (adapter is MouseReceiverAdapter mouse)
                mouse.ResetPrimaryCache();
            else if (adapter is LogitechHidppAdapter logitech)
                logitech.ResetCache();
            else if (adapter is FinalmouseAdapter finalmouse)
                finalmouse.ResetCache();
            else if (adapter is StandardHidBatteryAdapter standard)
                standard.ResetBackoff();
        }
    }

    /// <summary>只为支持的接收器家族或已收录接收器读取 HID 描述符；托盘、探针、诊断共用这一判定。</summary>
    public static bool IsKnownHidReceiver(ushort? vid, ushort? pid) =>
        vid == 0x361D || vid == 0x373B || MouseReceiverCatalog.IsListed(vid, pid) || vid == 0x046D ||
        vid == 0x1532 && (RazerFeatureProtocol.Find(pid) is not null ||
            pid is 0x0565 or 0x057A or 0x0577 or RazerHeadsetProtocol.BlackShark2020Pid) ||
        vid == AsusHidProtocol.VendorId && AsusHidProtocol.IsKnownPid(pid) ||
        MchoseKbProtocol.Find(vid, pid) is not null ||
        MchoseMouseAdapter.Find(vid, pid) is not null || DomesticMouseStatus.Find(vid, pid) is not null ||
        vid == SteelSeriesProtocol.VendorId && SteelSeriesProtocol.Find(pid) is not null ||
        HyperXHeadsetProtocol.Find(vid, pid) is not null ||
        vid == CorsairProtocol.VendorId && CorsairProtocol.Find(pid) is not null ||
        SplitCompxProtocol.Find(vid, pid) is not null ||
        ExtendedPeripheralProtocol.Find(vid, pid) is not null;

    public IEnumerable<DetectedDevice> Detect(DeviceInventory inventory) =>
        adapters.SelectMany(adapter => adapter.Detect(inventory)
            .Where(target => !DeviceCatalog.IsDisabledPath(target.Endpoint, out _))
            .Select(target => new DetectedDevice(adapter, target)));

    public Task<BatteryReading> ReadAsync(
        DetectedDevice device, IReceiverTransport transport, FrameTrace? trace, CancellationToken cancellationToken)
    {
        // B3：登记在路径开关表中的设备在打开句柄之前即跳过。
        if (DeviceCatalog.IsDisabledPath(device.Target.Endpoint, out var disabled))
            return Task.FromResult(Failure(device.Target, ReadIssue.IoError, $"已识别，暂未启用：{disabled!.Reason}"));
        return ReadWithDeadlineAsync(device, token => device.Adapter.ReadAsync(device.Target, transport, trace, token),
            issue => issue, cancellationToken);
    }

    public Task<IReadOnlyList<BatteryReading>> ReadDevicesAsync(
        DetectedDevice device, IReceiverTransport transport, FrameTrace? trace, CancellationToken cancellationToken)
    {
        if (DeviceCatalog.IsDisabledPath(device.Target.Endpoint, out var disabled))
            return Task.FromResult<IReadOnlyList<BatteryReading>>(
                [Failure(device.Target, ReadIssue.IoError, $"已识别，暂未启用：{disabled!.Reason}")]);
        return device.Adapter is IMultiDeviceAdapter multi
            ? ReadWithDeadlineAsync(device, token => multi.ReadDevicesAsync(device.Target, transport, trace, token),
                issue => [issue], cancellationToken)
            : ReadSingleAsync(device, transport, trace, cancellationToken);
    }

    public Task<IReadOnlyList<BatteryReading>> RefreshSleepingLogitechAsync(
        DetectedDevice device, IReceiverTransport transport, IReadOnlySet<string> onlyDeviceIds, CancellationToken token) =>
        device.Adapter is LogitechHidppAdapter logitech && !DeviceCatalog.IsDisabledPath(device.Target.Endpoint, out _)
            ? ReadWithDeadlineAsync(device,
                inner => logitech.ReadSelectedAsync(device.Target, transport, null, inner, onlyDeviceIds),
                issue => [issue], token)
            : Task.FromResult<IReadOnlyList<BatteryReading>>([]);

    public async Task<PresenceUpdate?> CheckPresenceAsync(
        DetectedDevice device, IReceiverTransport transport, CancellationToken cancellationToken)
    {
        if (DeviceCatalog.IsDisabledPath(device.Target.Endpoint, out _))
            return null;
        if (device.Adapter is not IPresenceAdapter presence || presence.PresenceKind != PresenceProbeKind.Heartbeat)
            return null;
        try
        {
            return await OperationDeadline.RunAsync(
                token => ReadLockedAsync(device.Target.Endpoint.ReceiverId,
                    inner => presence.CheckPresenceAsync(device.Target, transport, inner), token),
                TimeSpan.FromSeconds(3), cancellationToken).ConfigureAwait(false);
        }
        catch (TimeoutException)
        {
            // R1：查询超时一律按休眠处理，仅协议明确返回未连接或接收器拔出才算离线。
            return new(device.Target.Endpoint.ReceiverId, null, device.Target.Device.Id, LinkState.Asleep, ReadIssue.Timeout);
        }
        catch (TransportException error)
        {
            var link = error.Issue switch
            {
                ReadIssue.Busy => LinkState.Busy,
                ReadIssue.Disconnected => LinkState.Offline,
                ReadIssue.Timeout => LinkState.Asleep,
                _ => LinkState.Unknown
            };
            return new(device.Target.Endpoint.ReceiverId, null, device.Target.Device.Id, link, error.Issue);
        }
        catch (Exception) when (!cancellationToken.IsCancellationRequested)
        {
            // 心跳阶段遇到非传输类异常时视作本次无结论，避免短暂把在线设备打成 Unknown 引起界面闪烁。
            return null;
        }
    }

    public Task ListenPushAsync(
        DetectedDevice device, IReceiverTransport transport, Action<PresenceUpdate> onUpdate, CancellationToken cancellationToken) =>
        device.Adapter is IPushPresenceAdapter push && !DeviceCatalog.IsDisabledPath(device.Target.Endpoint, out _)
            ? push.ListenPushAsync(device.Target, transport, onUpdate, cancellationToken)
            : Task.CompletedTask;

    private async Task<IReadOnlyList<BatteryReading>> ReadSingleAsync(
        DetectedDevice device, IReceiverTransport transport, FrameTrace? trace, CancellationToken token) =>
        [await ReadAsync(device, transport, trace, token).ConfigureAwait(false)];

    internal static TimeSpan ReadBudget(IDeviceAdapter adapter) =>
        adapter is IMultiDeviceAdapter ? TimeSpan.FromSeconds(13.5) : TimeSpan.FromSeconds(7);

    private static async Task<T> ReadWithDeadlineAsync<T>(DetectedDevice device,
        Func<CancellationToken, ValueTask<T>> read, Func<BatteryReading, T> failure, CancellationToken cancellationToken)
    {
        var budget = ReadBudget(device.Adapter);
        try
        {
            return await OperationDeadline.RunAsync(token => ReadLockedAsync(device.Target.Endpoint.ReceiverId, read, token),
                budget, cancellationToken).ConfigureAwait(false);
        }
        catch (TimeoutException)
        {
            return failure(Failure(device.Target, ReadIssue.Timeout, "接收器查询超时"));
        }
        catch (TransportException error)
        {
            return failure(Failure(device.Target, error.Issue, error.Message));
        }
        catch (Exception error) when (error is not OperationCanceledException)
        {
            var issue = error is ObjectDisposedException ? ReadIssue.Disconnected : ReadIssue.InvalidResponse;
            return failure(Failure(device.Target, issue, $"适配器读取异常（{error.GetType().Name}）"));
        }
    }

    internal static BatteryReading Failure(DeviceTarget target, ReadIssue issue, string detail)
    {
        var link = issue switch
        {
            ReadIssue.Busy => LinkState.Busy,
            ReadIssue.Disconnected => LinkState.Offline,
            _ => LinkState.Unknown
        };
        return new(target.Device, null, false, ChargingState.Unknown, link, DateTimeOffset.UtcNow, issue, detail);
    }

    private static async Task<T> ReadLockedAsync<T>(
        string id, Func<CancellationToken, ValueTask<T>> read, CancellationToken token)
    {
        ReceiverLock receiver;
        lock (Receivers)
        {
            if (!Receivers.TryGetValue(id, out receiver!))
                Receivers.Add(id, receiver = new());
            receiver.References++;
        }

        try
        {
            await receiver.Gate.WaitAsync(token).ConfigureAwait(false);
            try
            {
                token.ThrowIfCancellationRequested();
                return await read(token).ConfigureAwait(false);
            }
            finally
            {
                receiver.Gate.Release();
            }
        }
        finally
        {
            lock (Receivers)
            {
                if (--receiver.References == 0)
                {
                    Receivers.Remove(id);
                    receiver.Gate.Dispose();
                }
            }
        }
    }
}
