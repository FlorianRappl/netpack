namespace NetPack.Server;

using System;
using System.Runtime.InteropServices;
using System.Threading.Tasks;

/// <summary>
/// Waits for the request to stop, i.e. Ctrl+C or a signal of another process, so that
/// there is a chance to finish properly. Whoever asks twice does not want to wait for that.
/// </summary>
internal sealed class Interruption : IDisposable
{
    private readonly TaskCompletionSource _requested = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly PosixSignalRegistration[] _registrations;

    public Interruption()
    {
        _registrations = [.. new[] { PosixSignal.SIGINT, PosixSignal.SIGTERM, PosixSignal.SIGHUP }.Select(m => PosixSignalRegistration.Create(m, Handle))];
    }

    public Task Requested => _requested.Task;

    private void Handle(PosixSignalContext context) => context.Cancel = _requested.TrySetResult();

    public void Dispose()
    {
        foreach (var registration in _registrations)
        {
            registration.Dispose();
        }
    }
}
