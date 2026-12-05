using System.Diagnostics;
using System.IO;
using System.Net.NetworkInformation;
using System.Runtime.InteropServices;

namespace Alostora.RestHouse;

/// <summary>Samples Windows host and application resource usage for the management dashboard.</summary>
public sealed class SystemResourceMonitor
{
    [StructLayout(LayoutKind.Sequential)]
    private struct FileTime { public uint Low; public uint High; public long Value => ((long)High << 32) | Low; }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Auto)]
    private sealed class MemoryStatus
    {
        public uint Length = (uint)Marshal.SizeOf<MemoryStatus>();
        public uint MemoryLoad;
        public ulong TotalPhysical;
        public ulong AvailablePhysical;
        public ulong TotalPageFile;
        public ulong AvailablePageFile;
        public ulong TotalVirtual;
        public ulong AvailableVirtual;
        public ulong AvailableExtendedVirtual;
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool GetSystemTimes(out FileTime idle, out FileTime kernel, out FileTime user);
    [DllImport("kernel32.dll", CharSet = CharSet.Auto, SetLastError = true)]
    private static extern bool GlobalMemoryStatusEx([In, Out] MemoryStatus buffer);

    private long _previousIdle, _previousKernel, _previousUser;
    private bool _cpuInitialized;
    private long _previousReceived, _previousSent;
    private DateTime _previousSampleUtc = DateTime.UtcNow;
    private TimeSpan _previousProcessCpu;
    private readonly Process _process = Process.GetCurrentProcess();

    public SystemResourceSnapshot Sample(string applicationRoot)
    {
        var now = DateTime.UtcNow;
        var seconds = Math.Max(0.1, (now - _previousSampleUtc).TotalSeconds);
        var cpu = ReadCpuPercent();
        var memory = new MemoryStatus();
        var memoryOk = GlobalMemoryStatusEx(memory);
        var totalMemory = memoryOk ? memory.TotalPhysical : 0;
        var availableMemory = memoryOk ? memory.AvailablePhysical : 0;
        var usedMemory = Math.Max(0, totalMemory - availableMemory);
        var processCpuNow = _process.TotalProcessorTime;
        var processCpu = Math.Clamp((processCpuNow - _previousProcessCpu).TotalMilliseconds / (seconds * Environment.ProcessorCount * 10d), 0, 100);
        _previousProcessCpu = processCpuNow;

        long received = 0, sent = 0;
        foreach (var nic in NetworkInterface.GetAllNetworkInterfaces())
        {
            if (nic.OperationalStatus != OperationalStatus.Up || nic.NetworkInterfaceType == NetworkInterfaceType.Loopback) continue;
            try { var stats = nic.GetIPv4Statistics(); received += stats.BytesReceived; sent += stats.BytesSent; }
            catch { }
        }
        var rxMbps = _previousReceived == 0 ? 0 : Math.Max(0, (received - _previousReceived) * 8d / seconds / 1_000_000d);
        var txMbps = _previousSent == 0 ? 0 : Math.Max(0, (sent - _previousSent) * 8d / seconds / 1_000_000d);
        _previousReceived = received;
        _previousSent = sent;
        _previousSampleUtc = now;

        long diskTotal = 0, diskFree = 0;
        try
        {
            var root = Path.GetPathRoot(Path.GetFullPath(applicationRoot));
            if (!string.IsNullOrWhiteSpace(root))
            {
                var drive = new DriveInfo(root);
                if (drive.IsReady) { diskTotal = drive.TotalSize; diskFree = drive.AvailableFreeSpace; }
            }
        }
        catch { }

        return new SystemResourceSnapshot(
            cpu, memoryOk ? memory.MemoryLoad : 0, totalMemory, usedMemory, availableMemory,
            diskTotal, diskFree, rxMbps, txMbps, processCpu,
            TimeSpan.FromMilliseconds(Math.Max(0, Environment.TickCount64)));
    }

    private double ReadCpuPercent()
    {
        if (!GetSystemTimes(out var idle, out var kernel, out var user)) return 0;
        var idleNow = idle.Value; var kernelNow = kernel.Value; var userNow = user.Value;
        var idleDelta = idleNow - _previousIdle;
        var totalDelta = (kernelNow - _previousKernel) + (userNow - _previousUser);
        if (!_cpuInitialized) { _previousIdle = idleNow; _previousKernel = kernelNow; _previousUser = userNow; _cpuInitialized = true; return 0; }
        _previousIdle = idleNow; _previousKernel = kernelNow; _previousUser = userNow;
        return totalDelta <= 0 ? 0 : Math.Clamp((totalDelta - idleDelta) * 100d / totalDelta, 0, 100);
    }
}

public sealed record SystemResourceSnapshot(
    double CpuPercent, uint MemoryLoadPercent, ulong TotalMemoryBytes, ulong UsedMemoryBytes, ulong AvailableMemoryBytes,
    long DiskTotalBytes, long DiskFreeBytes, double NetworkReceiveMbps, double NetworkSendMbps, double AppCpuPercent,
    TimeSpan SystemUptime);
