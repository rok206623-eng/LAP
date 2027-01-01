namespace LAP.Models.Engines.Common;

public interface IInferenceEngine
{
    EngineState State { get; }

    event EventHandler<EngineStateChangedEventArgs>? StateChanged;

    event EventHandler<EngineOutputEventArgs>? OutputReceived;

    Task StartAsync(
        EngineLaunchOptions options,
        CancellationToken cancellationToken = default);

    Task StopAsync(
        CancellationToken cancellationToken = default);
}