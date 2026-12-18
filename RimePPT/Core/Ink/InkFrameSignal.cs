using System.Threading.Tasks;

namespace RimePPT.Core.Ink;

// Owned by the XAML thread. Device loss must not abandon a pending first draw.
internal sealed class InkFrameSignal
{
    private TaskCompletionSource<bool> _source = new(TaskCreationOptions.RunContinuationsAsynchronously);
    internal Task<bool> Pending => _source.Task;
    internal bool Ready => Pending.IsCompletedSuccessfully && Pending.Result;
    internal bool Complete(bool success) => _source.TrySetResult(success);

    internal static Task WaitForRetryAsync(System.Threading.CancellationToken cancellationToken)
        => Task.Delay(System.TimeSpan.FromSeconds(3), cancellationToken);

    internal void Restart()
    {
        Complete(false);
        _source = new(TaskCreationOptions.RunContinuationsAsynchronously);
    }

    internal void DeviceReset()
    {
        if (Pending.IsCompleted) Restart();
    }
}
