namespace NetPack.Server;

using Microsoft.Extensions.Hosting;

/// <summary>Leaves it to the command to react to Ctrl+C (see <see cref="Interruption"/>).</summary>
sealed class NoopConsoleLifetime : IHostLifetime
{
    public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;

    public Task WaitForStartAsync(CancellationToken cancellationToken) => Task.CompletedTask;
}
