namespace Jige.Tray;

/// <summary>
/// 后台写入最新值：同一时刻只有一个写入任务，写入期间到达的多个值只保留最后一个。
/// 「正在写」标记只在确认没有待写内容的同一把锁内清除，避免误清后续任务的标记而并发写同一文件。
/// </summary>
internal sealed class LatestWriter<T>(Action<T> write, Action<Exception> onError) where T : class
{
    private readonly Lock gate = new();
    private T? pending;
    private bool active;
    private Task work = Task.CompletedTask;

    /// <summary>当前写入任务；已提交的值全部写完后结束。</summary>
    public Task Work
    {
        get
        {
            lock (gate)
                return work;
        }
    }

    public void Post(T value)
    {
        lock (gate)
        {
            pending = value;
            if (active)
                return;
            active = true;
            work = Task.Run(Drain);
        }
    }

    private void Drain()
    {
        while (true)
        {
            T next;
            lock (gate)
            {
                if (pending is null)
                {
                    active = false;
                    return;
                }
                next = pending;
                pending = null;
            }
            try
            {
                write(next);
            }
            catch (Exception error)
            {
                try { onError(error); }
                catch { /* 记录失败也不能中断后续写入。 */ }
            }
        }
    }
}
