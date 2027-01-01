namespace LAP.Models.Resources;

/// <summary>
/// A point-in-time snapshot of hardware data available to LAP.
/// Nullable measurements indicate that the operating system did not provide the value.
/// </summary>
public sealed record ResourceSnapshot(
    DateTimeOffset CapturedAtUtc,
    ulong? TotalPhysicalMemoryBytes,
    ulong? AvailablePhysicalMemoryBytes,
    int? LogicalProcessorCount,
    string? ProcessorName,
    IReadOnlyList<GpuResourceInfo> GpuAdapters,
    IReadOnlyList<string> Warnings);

/// <summary>
/// Adapter information reported by DXGI. LocalMemoryBudgetBytes is an OS graphics
/// budget and is not a guarantee of memory available to a Vulkan process.
/// </summary>
public sealed record GpuResourceInfo(
    string Name,
    uint VendorId,
    uint DeviceId,
    ulong? DedicatedVideoMemoryBytes,
    ulong? SharedSystemMemoryBytes,
    ulong? LocalMemoryBudgetBytes,
    ulong? LocalMemoryUsageBytes);
