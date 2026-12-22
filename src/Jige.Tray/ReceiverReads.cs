namespace Jige.Tray;

/// <summary>
/// 按接收器分组读取：不同接收器最多同时读几个，避免一台休眠设备的超时拖慢其他设备；
/// 同一接收器内仍逐个读取，结果保持输入顺序。等待的是设备回复，不增加 CPU 占用。
/// </summary>
internal static class ReceiverReads
{
    public const int MaxParallel = 3;

    public static async Task<TResult[]> RunAsync<TItem, TResult>(IReadOnlyList<TItem> items,
        Func<TItem, string> receiver, Func<TItem, Task<TResult>> read, CancellationToken token)
    {
        var results = new TResult[items.Count];
        var groups = Enumerable.Range(0, items.Count)
            .GroupBy(index => receiver(items[index]), StringComparer.OrdinalIgnoreCase);
        await Parallel.ForEachAsync(groups,
            new ParallelOptions { MaxDegreeOfParallelism = MaxParallel, CancellationToken = token },
            async (group, inner) =>
            {
                foreach (int index in group)
                {
                    inner.ThrowIfCancellationRequested();
                    results[index] = await read(items[index]).ConfigureAwait(false);
                }
            }).ConfigureAwait(false);
        return results;
    }
}
