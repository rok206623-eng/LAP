using System.Runtime.InteropServices;
using Microsoft.Win32;

namespace LAP.Models.Resources;

/// <summary>
/// Collects best-effort Windows hardware resource information without making
/// graphics-driver availability a prerequisite for application startup.
/// </summary>
public sealed class WindowsResourceProbe
{
    public ResourceSnapshot Capture()
    {
        var warnings = new List<string>();
        ulong? totalMemory = null;
        ulong? availableMemory = null;
        int? logicalProcessorCount = null;
        string? processorName = null;
        IReadOnlyList<GpuResourceInfo> adapters = Array.Empty<GpuResourceInfo>();

        if (!OperatingSystem.IsWindows())
        {
            warnings.Add("Windows resource probing is unavailable on this operating system.");
        }
        else
        {
            try
            {
                var memoryStatus = new MemoryStatusEx { Length = (uint)Marshal.SizeOf<MemoryStatusEx>() };
                if (GlobalMemoryStatusEx(ref memoryStatus))
                {
                    totalMemory = memoryStatus.TotalPhysical;
                    availableMemory = memoryStatus.AvailablePhysical;
                }
                else
                {
                    warnings.Add($"GlobalMemoryStatusEx failed with Win32 error {Marshal.GetLastWin32Error()}.");
                }
            }
            catch (Exception ex) when (ex is not OutOfMemoryException and not StackOverflowException)
            {
                warnings.Add($"Physical memory information is unavailable: {ex.Message}");
            }

            try
            {
                logicalProcessorCount = Environment.ProcessorCount;
            }
            catch (Exception ex) when (ex is not OutOfMemoryException and not StackOverflowException)
            {
                warnings.Add($"Logical processor count is unavailable: {ex.Message}");
            }

            processorName = ReadProcessorName();
            if (processorName is null)
            {
                warnings.Add("The processor name could not be read from the registry.");
            }

            try
            {
                adapters = DxgiAdapterProbe.TryCapture(out var dxgiWarning);
                if (dxgiWarning is not null)
                {
                    warnings.Add(dxgiWarning);
                }
            }
            catch (Exception ex) when (ex is not OutOfMemoryException and not StackOverflowException)
            {
                warnings.Add($"DXGI GPU information is unavailable: {ex.Message}");
            }
        }

        return new ResourceSnapshot(
            DateTimeOffset.UtcNow,
            totalMemory,
            availableMemory,
            logicalProcessorCount,
            processorName,
            adapters,
            warnings.AsReadOnly());
    }

    private static string? ReadProcessorName()
    {
        try
        {
            using var key = Registry.LocalMachine.OpenSubKey(@"HARDWARE\DESCRIPTION\System\CentralProcessor\0");
            return key?.GetValue("ProcessorNameString") as string;
        }
        catch (UnauthorizedAccessException)
        {
            return null;
        }
        catch (System.Security.SecurityException)
        {
            return null;
        }
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GlobalMemoryStatusEx(ref MemoryStatusEx buffer);

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Auto)]
    private struct MemoryStatusEx
    {
        public uint Length;
        public uint MemoryLoad;
        public ulong TotalPhysical;
        public ulong AvailablePhysical;
        public ulong TotalPageFile;
        public ulong AvailablePageFile;
        public ulong TotalVirtual;
        public ulong AvailableVirtual;
        public ulong AvailableExtendedVirtual;
    }

    private static class DxgiAdapterProbe
    {
        private const uint DxgiMemorySegmentGroupLocal = 0;
        private const uint DxgiMemorySegmentGroupNonLocal = 1;

        public static IReadOnlyList<GpuResourceInfo> TryCapture(out string? warning)
        {
            warning = null;
            IDXGIFactory1? factory = null;
            var results = new List<GpuResourceInfo>();

            try
            {
                var factoryId = typeof(IDXGIFactory1).GUID;
                var result = CreateDXGIFactory1(ref factoryId, out var factoryObject);
                if (result < 0)
                {
                    warning = $"DXGI factory creation failed (HRESULT 0x{result:X8}).";
                    return results;
                }

                factory = (IDXGIFactory1)factoryObject;
                for (uint index = 0; ; index++)
                {
                    var resultCode = factory.EnumAdapters1(index, out var adapter);
                    if (resultCode == unchecked((int)0x887A0002))
                    {
                        break;
                    }
                    if (resultCode < 0)
                    {
                        warning = $"DXGI adapter enumeration stopped (HRESULT 0x{resultCode:X8}).";
                        break;
                    }

                    try
                    {
                        if (adapter.GetDesc1(out var description) < 0)
                        {
                            warning = $"DXGI adapter description could not be read for adapter {index}.";
                            continue;
                        }

                        ulong? localBudget = null;
                        ulong? localUsage = null;
                        if (adapter is IDXGIAdapter3 adapter3)
                        {
                            if (adapter3.QueryVideoMemoryInfo(0, DxgiMemorySegmentGroupLocal, out var local) >= 0)
                            {
                                localBudget = local.Budget;
                                localUsage = local.CurrentUsage;
                            }
                        }

                        results.Add(new GpuResourceInfo(
                            description.Description,
                            description.VendorId,
                            description.DeviceId,
                            (ulong)description.DedicatedVideoMemory,
                            (ulong)description.SharedSystemMemory,
                            localBudget,
                            localUsage));
                    }
                    finally
                    {
                        Marshal.ReleaseComObject(adapter);
                    }
                }
            }
            catch (Exception ex) when (ex is not OutOfMemoryException and not StackOverflowException)
            {
                warning = $"DXGI GPU information is unavailable: {ex.Message}";
            }
            finally
            {
                if (factory is not null)
                {
                    Marshal.ReleaseComObject(factory);
                }
            }

            return results.AsReadOnly();
        }

        [DllImport("dxgi.dll", ExactSpelling = true)]
        private static extern int CreateDXGIFactory1(ref Guid riid, [MarshalAs(UnmanagedType.Interface)] out object factory);

        [ComImport]
        [Guid("770AAE78-F26F-4DBA-A829-253C83D1B387")]
        [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        private interface IDXGIFactory1
        {
            [PreserveSig] int SetPrivateData(ref Guid name, uint dataSize, IntPtr data);
            [PreserveSig] int SetPrivateDataInterface(ref Guid name, IntPtr unknown);
            [PreserveSig] int GetPrivateData(ref Guid name, ref uint dataSize, IntPtr data);
            [PreserveSig] int GetParent(ref Guid riid, out IntPtr parent);
            [PreserveSig] int EnumAdapters(uint index, out IntPtr adapter);
            [PreserveSig] int MakeWindowAssociation(IntPtr windowHandle, uint flags);
            [PreserveSig] int GetWindowAssociation(out IntPtr windowHandle);
            [PreserveSig] int CreateSwapChain(IntPtr device, IntPtr description, out IntPtr swapChain);
            [PreserveSig] int CreateSoftwareAdapter(IntPtr module, out IntPtr adapter);
            [PreserveSig] int EnumAdapters1(uint index, [MarshalAs(UnmanagedType.Interface)] out IDXGIAdapter1 adapter);
            [PreserveSig] [return: MarshalAs(UnmanagedType.Bool)] bool IsCurrent();
        }

        [ComImport]
        [Guid("29038F61-3839-4626-91FD-086879011A05")]
        [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        private interface IDXGIAdapter1
        {
            [PreserveSig] int SetPrivateData(ref Guid name, uint dataSize, IntPtr data);
            [PreserveSig] int SetPrivateDataInterface(ref Guid name, IntPtr unknown);
            [PreserveSig] int GetPrivateData(ref Guid name, ref uint dataSize, IntPtr data);
            [PreserveSig] int GetParent(ref Guid riid, out IntPtr parent);
            [PreserveSig] int EnumOutputs(uint index, out IntPtr output);
            [PreserveSig] int GetDesc(out IntPtr description);
            [PreserveSig] int CheckInterfaceSupport(ref Guid interfaceName, out long userModeVersion);
            [PreserveSig] int GetDesc1(out AdapterDescription1 description);
        }

        [ComImport]
        [Guid("645967A4-1392-4310-A798-8053CE3E93FD")]
        [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        private interface IDXGIAdapter3
        {
            [PreserveSig] int SetPrivateData(ref Guid name, uint dataSize, IntPtr data);
            [PreserveSig] int SetPrivateDataInterface(ref Guid name, IntPtr unknown);
            [PreserveSig] int GetPrivateData(ref Guid name, ref uint dataSize, IntPtr data);
            [PreserveSig] int GetParent(ref Guid riid, out IntPtr parent);
            [PreserveSig] int EnumOutputs(uint index, out IntPtr output);
            [PreserveSig] int GetDesc(out IntPtr description);
            [PreserveSig] int CheckInterfaceSupport(ref Guid interfaceName, out long userModeVersion);
            [PreserveSig] int GetDesc1(out AdapterDescription1 description);
            [PreserveSig] int GetDesc2(out AdapterDescription1 description);
            [PreserveSig] int RegisterHardwareContentProtectionTeardownStatusEvent(IntPtr handle, out uint cookie);
            [PreserveSig] int UnregisterHardwareContentProtectionTeardownStatus(uint cookie);
            [PreserveSig] int RegisterVideoMemoryBudgetChangeNotificationEvent(IntPtr handle, out uint cookie);
            [PreserveSig] int UnregisterVideoMemoryBudgetChangeNotification(uint cookie);
            [PreserveSig] int QueryVideoMemoryInfo(uint nodeIndex, uint segmentGroup, out DxgiVideoMemoryInfo memoryInfo);
        }

        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
        private struct AdapterDescription1
        {
            [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)]
            public string Description;
            public uint VendorId;
            public uint DeviceId;
            public uint SubSysId;
            public uint Revision;
            public nuint DedicatedVideoMemory;
            public nuint DedicatedSystemMemory;
            public nuint SharedSystemMemory;
            public long AdapterLuid;
            public uint Flags;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct DxgiVideoMemoryInfo
        {
            public ulong Budget;
            public ulong CurrentUsage;
            public ulong AvailableForReservation;
            public ulong CurrentReservation;
        }
    }
}
