using System.Collections.Concurrent;

namespace Jige.Tray;

/// <summary>
/// 驱动不响应取消时，推送监听可能永远不退出。这里保证它只影响自己的接口：
/// 其他工作最多等待 <see cref="StopGrace"/>，同一接口在旧监听真正退出前不会再叠加新的监听。
/// </summary>
internal sealed class PushListenerGate
{
    public static readonly TimeSpan StopGrace = TimeSpan.FromSeconds(2);

    private readonly ConcurrentDictionary<string, SemaphoreSlim> gates = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>独占接口后运行监听；旧监听仍未退出时在此等待，可随时取消且不占用线程。</summary>
    public async Task RunAsync(string path, Func<Task> listen, CancellationToken token)
    {
        var gate = gates.GetOrAdd(path, static _ => new(1));
        await gate.WaitAsync(token).ConfigureAwait(false);
        try
        {
            await listen().ConfigureAwait(false);
        }
        finally
        {
            gate.Release();
        }
    }

    /// <summary>等待监听退出；超过宽限时间返回 false，调用方应继续后续工作。监听自身的异常不在此抛出。</summary>
    public static async Task<bool> WaitForExitAsync(Task listeners, TimeSpan grace, CancellationToken token)
    {
        try
        {
            await listeners.WaitAsync(grace, token).ConfigureAwait(false);
        }
        catch (TimeoutException) when (!listeners.IsCompleted)
        {
            return false;
        }
        catch (Exception) when (listeners.IsCompleted)
        {
        }
        return true;
    }
}
