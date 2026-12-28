using System.IO;
using System.Runtime.InteropServices;

namespace HMOL.Core.Diagnostics;

/// <summary>一次系统状态采样的结果。</summary>
public sealed record SystemMetrics(
    double CpuPercent,
    long MemoryUsedBytes,
    long MemoryTotalBytes,
    double MemoryPercent,
    long LauncherWorkingSetBytes,
    string DriveName,
    long DriveFreeBytes,
    long DriveTotalBytes,
    double DriveFreePercent);

/// <summary>
/// 系统状态小组件的数据来源：CPU 占用（两次 GetSystemTimes 差值的忙时比例）、
/// 物理内存占用（GlobalMemoryStatusEx）、启动器内存占用与游戏所在磁盘剩余空间。
/// 全部为只读系统调用，失败时返回 0 而不抛异常。
/// </summary>
public static class SystemMonitorService
{
    [StructLayout(LayoutKind.Sequential)]
    private struct FileTime
    {
        public uint LowDateTime;
        public uint HighDateTime;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct MemoryStatusEx
    {
        public uint Length;
        public uint MemoryLoad;
        public ulong TotalPhys;
        public ulong AvailPhys;
        public ulong TotalPageFile;
        public ulong AvailPageFile;
        public ulong TotalVirtual;
        public ulong AvailVirtual;
        public ulong AvailExtendedVirtual;
    }

    private static readonly object Gate = new();
    private static ulong _lastIdle;
    private static ulong _lastKernel;
    private static ulong _lastUser;
    private static bool _hasCpuSample;

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GlobalMemoryStatusEx(ref MemoryStatusEx buffer);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetSystemTimes(out FileTime idle, out FileTime kernel, out FileTime user);

    /// <summary>采样一次；<paramref name="gameDir"/> 用来决定显示哪块磁盘的剩余空间。</summary>
    public static SystemMetrics Sample(string? gameDir = null)
    {
        var cpu = SampleCpu();
        var (used, total, percent) = SampleMemory();
        var workingSet = SampleWorkingSet();
        var (driveName, free, totalDisk, freePercent) = SampleDrive(gameDir);

        return new SystemMetrics(cpu, used, total, percent, workingSet, driveName, free, totalDisk, freePercent);
    }

    private static double SampleCpu()
    {
        lock (Gate)
        {
            if (!GetSystemTimes(out var idleTime, out var kernelTime, out var userTime)) return 0;

            var idle = ToUlong(idleTime);
            var kernel = ToUlong(kernelTime);
            var user = ToUlong(userTime);

            var result = 0.0;

            if (_hasCpuSample)
            {
                var deltaIdle = idle - _lastIdle;
                var deltaKernel = kernel - _lastKernel;
                var deltaUser = user - _lastUser;
                var total = deltaKernel + deltaUser;

                // kernel 时间包含空闲时间，忙时 = 总时间 − 空闲时间
                if (total > 0)
                    result = Math.Clamp((total - deltaIdle) * 100.0 / total, 0, 100);
            }

            _lastIdle = idle;
            _lastKernel = kernel;
            _lastUser = user;
            _hasCpuSample = true;

            return result;
        }
    }

    private static (long Used, long Total, double Percent) SampleMemory()
    {
        try
        {
            var status = new MemoryStatusEx { Length = (uint)Marshal.SizeOf<MemoryStatusEx>() };
            if (!GlobalMemoryStatusEx(ref status)) return (0, 0, 0);

            var total = (long)Math.Min(status.TotalPhys, long.MaxValue);
            var avail = (long)Math.Min(status.AvailPhys, long.MaxValue);
            var used = Math.Max(0, total - avail);
            var percent = total > 0 ? used * 100.0 / total : 0;

            return (used, total, percent);
        }
        catch
        {
            return (0, 0, 0);
        }
    }

    private static long SampleWorkingSet()
    {
        try { return Environment.WorkingSet; }
        catch { return 0; }
    }

    private static (string DriveName, long Free, long Total, double FreePercent) SampleDrive(string? gameDir)
    {
        try
        {
            var path = !string.IsNullOrWhiteSpace(gameDir) && Directory.Exists(gameDir)
                ? gameDir
                : Path.GetTempPath();

            var root = Path.GetPathRoot(Path.GetFullPath(path));
            if (string.IsNullOrWhiteSpace(root)) return (string.Empty, 0, 0, 0);

            var drive = new DriveInfo(root);
            if (!drive.IsReady) return (string.Empty, 0, 0, 0);

            var free = drive.AvailableFreeSpace;
            var total = drive.TotalSize;
            var percent = total > 0 ? free * 100.0 / total : 0;

            return (drive.Name.TrimEnd('\\'), free, total, percent);
        }
        catch
        {
            return (string.Empty, 0, 0, 0);
        }
    }

    private static ulong ToUlong(FileTime time)
        => ((ulong)time.HighDateTime << 32) | time.LowDateTime;
}
