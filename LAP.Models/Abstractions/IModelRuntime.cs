using LAP.Models.Domain;

namespace LAP.Models.Abstractions;

public interface IModelRuntime
{
    Task StartAsync(
        ModelLaunchOptions options,
        CancellationToken cancellationToken = default
    );

    Task StopAsync(
        CancellationToken cancellationToken = default
    );

    Task<ModelRuntimeStatus> GetStatusAsync(
        CancellationToken cancellationToken = default
    );
}