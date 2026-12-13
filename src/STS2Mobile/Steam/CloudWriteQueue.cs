using System;
using System.Collections.Concurrent;
using System.Threading;
using System.Threading.Tasks;

namespace STS2Mobile.Steam;

// Background thread work queue for cloud write operations. Processes actions
// sequentially to avoid mid-game stutters.
public class CloudWriteQueue : IDisposable
{
    private readonly BlockingCollection<Action> _queue = new();
    private readonly Thread _thread;

    public int Count => _queue.Count;

    public CloudWriteQueue()
    {
        _thread = new Thread(ProcessLoop) { IsBackground = true, Name = "CloudSaveWriter" };
        _thread.Start();
    }

    public void Enqueue(Action action)
    {
        _queue.Add(action);
    }

    // A FIFO marker also waits for the write already removed by the worker.
    public Task FlushAsync(int timeoutMs = 5000)
    {
        var drained = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        Enqueue(drained.SetResult);
        return drained.Task.WaitAsync(TimeSpan.FromMilliseconds(timeoutMs));
    }

    public void Dispose()
    {
        _queue.CompleteAdding();
        if (!_thread.Join(7000))
            throw new TimeoutException("Cloud writer is still running");
        _queue.Dispose();
    }

    private void ProcessLoop()
    {
        foreach (var action in _queue.GetConsumingEnumerable())
        {
            try
            {
                action();
            }
            catch (Exception ex)
            {
                PatchHelper.Log($"[Cloud] Background write failed: {ex.Message}");
            }
        }
    }
}
