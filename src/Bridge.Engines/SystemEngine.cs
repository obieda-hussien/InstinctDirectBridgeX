using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using Bridge.Core.Domain;

namespace Bridge.Engines;

public interface ISystemEngine
{
    SystemInfoDto GetInfo();
    IReadOnlyList<DriveInfoDto> GetDrives();
    string? GetEnvironmentVariable(string name, string scope);
    void SetEnvironmentVariable(string name, string? value, string scope);
    IReadOnlyList<ServiceInfoDto> GetServices(string? filter, int max);
    IReadOnlyList<NetworkAdapterDto> GetNetworkAdapters();
}

public sealed class SystemEngine : ISystemEngine
{
    public SystemInfoDto GetInfo()
    {
        var (total, available) = ReadMemory();
        return new SystemInfoDto(
            MachineName: Environment.MachineName,
            OsDescription: RuntimeInformation.OSDescription,
            OsVersion: Environment.OSVersion.VersionString,
            Architecture: RuntimeInformation.OSArchitecture.ToString(),
            UserName: Environment.UserName,
            IsElevated: DeviceIdentity.IsElevated(),
            ProcessorCount: Environment.ProcessorCount,
            TotalMemoryBytes: total,
            AvailableMemoryBytes: available,
            UptimeSeconds: Environment.TickCount64 / 1000,
            DotNetVersion: Environment.Version.ToString(),
            LocalTime: DateTimeOffset.Now.ToString("O"),
            TimeZone: TimeZoneInfo.Local.Id,
            CurrentDirectory: Environment.CurrentDirectory,
            TempPath: Path.GetTempPath());
    }

    private static (long Total, long Available) ReadMemory()
    {
        if (OperatingSystem.IsWindows())
        {
            try
            {
                var status = new MEMORYSTATUSEX { dwLength = (uint)Marshal.SizeOf<MEMORYSTATUSEX>() };
                if (GlobalMemoryStatusEx(ref status))
                    return ((long)status.ullTotalPhys, (long)status.ullAvailPhys);
            }
            catch { }
            return (0, 0);
        }

        try
        {
            long total = 0, available = 0;
            foreach (var line in File.ReadLines("/proc/meminfo"))
            {
                if (line.StartsWith("MemTotal:", StringComparison.Ordinal))
                    total = ParseKb(line) * 1024;
                else if (line.StartsWith("MemAvailable:", StringComparison.Ordinal))
                    available = ParseKb(line) * 1024;
            }
            return (total, available);
        }
        catch { return (0, 0); }
    }

    private static long ParseKb(string line)
    {
        var digits = new string(line.Where(char.IsDigit).ToArray());
        return long.TryParse(digits, out var value) ? value : 0;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct MEMORYSTATUSEX
    {
        public uint dwLength;
        public uint dwMemoryLoad;
        public ulong ullTotalPhys;
        public ulong ullAvailPhys;
        public ulong ullTotalPageFile;
        public ulong ullAvailPageFile;
        public ulong ullTotalVirtual;
        public ulong ullAvailVirtual;
        public ulong ullAvailExtendedVirtual;
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GlobalMemoryStatusEx(ref MEMORYSTATUSEX lpBuffer);

    public IReadOnlyList<DriveInfoDto> GetDrives()
    {
        var list = new List<DriveInfoDto>();
        foreach (var drive in DriveInfo.GetDrives())
        {
            try
            {
                if (!drive.IsReady)
                {
                    list.Add(new DriveInfoDto(drive.Name, null, "", 0, 0, drive.DriveType.ToString()));
                    continue;
                }
                list.Add(new DriveInfoDto(drive.Name, drive.VolumeLabel, drive.DriveFormat,
                    drive.TotalSize, drive.AvailableFreeSpace, drive.DriveType.ToString()));
            }
            catch (Exception ex)
            {
                list.Add(new DriveInfoDto(drive.Name, null, "", 0, 0, "unreadable: " + ex.GetType().Name));
            }
        }
        return list;
    }

    public string? GetEnvironmentVariable(string name, string scope)
    {
        var target = ParseScope(scope);
        return Environment.GetEnvironmentVariable(name, target);
    }

    public void SetEnvironmentVariable(string name, string? value, string scope)
    {
        if (string.IsNullOrWhiteSpace(name))
            throw new BridgeToolException("system.empty_variable", "variable name must not be empty");
        var target = ParseScope(scope);
        if (target == EnvironmentVariableTarget.Machine && !DeviceIdentity.IsElevated())
            throw new BridgeToolException("system.machine_scope_requires_elevation",
                "writing machine-scope environment variables needs the elevated helper");
        Environment.SetEnvironmentVariable(name, value, target);
    }

    private static EnvironmentVariableTarget ParseScope(string? scope) => (scope ?? "process").ToLowerInvariant() switch
    {
        "process" => EnvironmentVariableTarget.Process,
        "user" => EnvironmentVariableTarget.User,
        "machine" => EnvironmentVariableTarget.Machine,
        var other => throw new BridgeToolException("system.unknown_scope", "scope must be process, user or machine; got " + other)
    };

    public IReadOnlyList<ServiceInfoDto> GetServices(string? filter, int max)
    {
        if (!OperatingSystem.IsWindows())
            throw new BridgeToolException("system.windows_only", "service enumeration is only available on Windows");

        max = Math.Clamp(max <= 0 ? 200 : max, 1, 2000);
        var list = new List<ServiceInfoDto>();
        foreach (var service in System.ServiceProcess.ServiceController.GetServices())
        {
            using (service)
            {
                if (!string.IsNullOrWhiteSpace(filter) &&
                    service.ServiceName.IndexOf(filter, StringComparison.OrdinalIgnoreCase) < 0 &&
                    (service.DisplayName ?? "").IndexOf(filter, StringComparison.OrdinalIgnoreCase) < 0)
                    continue;
                string startType;
                try { startType = service.StartType.ToString(); } catch { startType = "unknown"; }
                list.Add(new ServiceInfoDto(service.ServiceName, service.DisplayName ?? service.ServiceName,
                    service.Status.ToString(), startType));
                if (list.Count >= max) break;
            }
        }
        return list;
    }

    public IReadOnlyList<NetworkAdapterDto> GetNetworkAdapters()
    {
        var list = new List<NetworkAdapterDto>();
        foreach (var nic in NetworkInterface.GetAllNetworkInterfaces())
        {
            try
            {
                var properties = nic.GetIPProperties();
                var addresses = properties.UnicastAddresses
                    .Where(a => a.Address.AddressFamily is AddressFamily.InterNetwork or AddressFamily.InterNetworkV6)
                    .Select(a => a.Address.ToString())
                    .ToArray();
                var gateways = properties.GatewayAddresses.Select(g => g.Address.ToString()).ToArray();
                var macBytes = nic.GetPhysicalAddress().GetAddressBytes();
                string? mac = macBytes.Length > 0 ? string.Join(":", macBytes.Select(b => b.ToString("X2"))) : null;
                list.Add(new NetworkAdapterDto(nic.Name, nic.Description, nic.OperationalStatus.ToString(),
                    nic.NetworkInterfaceType.ToString(), mac, (long)nic.Speed, addresses, gateways, !OperatingSystem.IsMacOS() && properties.DhcpServerAddresses.Count > 0));
            }
            catch { /* adapters can vanish mid-enumeration */ }
        }
        return list;
    }
}
