namespace Tereditor.Host.Remote;

/// <summary>
/// The lifetime of a web server that lives inside a process that is not its own. It does nothing on purpose: ASP.NET's default catches SIGTERM,
/// SIGINT and SIGQUIT for the whole process, cancels their default action and stops only its own server, so the app would keep running.
/// </summary>
internal sealed class EmbeddedLifetime : IHostLifetime
{
    public Task WaitForStartAsync(CancellationToken cancellationToken) => Task.CompletedTask;
    public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;
}