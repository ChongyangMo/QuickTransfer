using System;
using System.Collections.Generic;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;

namespace QuickTransfer.Services;

/// <summary>
/// 在 iPhone 热点或开启 TUN 代理导致 UDP 组播 / .local 解析失效时，
/// 通过本机 ARP 邻接表与小网段并发 TCP 探测补充发现同局域网快传设备。
/// </summary>
public sealed class LanPeerScanner
{
    private int scanning;

    public void ScanInBackground(int port, Action<string, int> onCandidate)
    {
        if (port <= 0 || port > 65535) return;
        if (Interlocked.CompareExchange(ref scanning, 1, 0) != 0) return;

        _ = Task.Run(async () =>
        {
            try
            {
                var candidates = CollectCandidateHosts();
                if (candidates.Count == 0) return;

                using var semaphore = new SemaphoreSlim(16);
                var tasks = new List<Task>(candidates.Count);
                foreach (var ip in candidates)
                {
                    tasks.Add(ProbeHostAsync(ip, port, semaphore, onCandidate));
                }
                await Task.WhenAll(tasks);
            }
            catch
            {
                // 扫描异常不中断主流程
            }
            finally
            {
                Interlocked.Exchange(ref scanning, 0);
            }
        });
    }

    private static async Task ProbeHostAsync(string host, int port, SemaphoreSlim semaphore, Action<string, int> onCandidate)
    {
        await semaphore.WaitAsync();
        try
        {
            using var client = new TcpClient(AddressFamily.InterNetwork);
            using var cts = new CancellationTokenSource(280);
            await client.ConnectAsync(host, port, cts.Token);
            onCandidate(host, port);
        }
        catch
        {
            // 端口未开放或不可达，忽略
        }
        finally
        {
            semaphore.Release();
        }
    }

    private static HashSet<string> CollectCandidateHosts()
    {
        var selfIps = new HashSet<string>(StringComparer.Ordinal);
        var activeSubnets = new List<(uint Network, uint Mask, int Prefix)>();

        foreach (var nic in NetworkInterface.GetAllNetworkInterfaces())
        {
            if (nic.OperationalStatus != OperationalStatus.Up) continue;
            if (nic.NetworkInterfaceType is NetworkInterfaceType.Loopback or NetworkInterfaceType.Tunnel) continue;
            var name = nic.Name ?? "";
            var desc = nic.Description ?? "";
            if (IsVirtualOrProxyAdapter(name, desc)) continue;

            IPInterfaceProperties props;
            try { props = nic.GetIPProperties(); }
            catch { continue; }

            foreach (var unicast in props.UnicastAddresses)
            {
                if (unicast.Address.AddressFamily != AddressFamily.InterNetwork) continue;
                var bytes = unicast.Address.GetAddressBytes();
                if (!IsPrivateLanIpv4(bytes)) continue;

                selfIps.Add(unicast.Address.ToString());
                var prefix = unicast.PrefixLength;
                if (prefix is >= 16 and <= 30)
                {
                    var ipVal = ToUInt32(bytes);
                    var mask = prefix == 0 ? 0u : uint.MaxValue << (32 - prefix);
                    activeSubnets.Add((ipVal & mask, mask, prefix));
                }
            }
        }

        var result = new HashSet<string>(StringComparer.Ordinal);

        // 1. 读取 Windows ARP 邻接表，零延迟获取当前同网段活跃邻居（含热点客户端与有线直连设备）
        foreach (var ip in ReadArpNeighbors())
        {
            if (selfIps.Contains(ip)) continue;
            if (!IPAddress.TryParse(ip, out var parsed) || parsed.AddressFamily != AddressFamily.InterNetwork) continue;
            var bytes = parsed.GetAddressBytes();
            if (!IsPrivateLanIpv4(bytes)) continue;
            var val = ToUInt32(bytes);
            foreach (var subnet in activeSubnets)
            {
                if ((val & subnet.Mask) == subnet.Network)
                {
                    result.Add(ip);
                    break;
                }
            }
        }

        // 2. 对小网段（例如 iPhone 热点 /28，共 14 个主机位）全量补充候选，覆盖尚未进 ARP 缓存的新设备
        foreach (var subnet in activeSubnets)
        {
            if (subnet.Prefix < 26) continue;
            var hostCount = (1u << (32 - subnet.Prefix)) - 2u;
            for (uint offset = 1; offset <= hostCount; offset++)
            {
                var candidate = FromUInt32(subnet.Network + offset);
                if (!selfIps.Contains(candidate))
                {
                    result.Add(candidate);
                }
            }
        }

        return result;
    }

    private static bool IsVirtualOrProxyAdapter(string name, string description)
    {
        var combined = (name + " " + description).ToLowerInvariant();
        return combined.Contains("vmware")
            || combined.Contains("virtualbox")
            || combined.Contains("vethernet")
            || combined.Contains("hyper-v")
            || combined.Contains("meta")
            || combined.Contains("clash")
            || combined.Contains("mihomo")
            || combined.Contains("wintun")
            || combined.Contains("tap-windows")
            || combined.Contains("zerotier")
            || combined.Contains("tailscale");
    }

    private static bool IsPrivateLanIpv4(byte[] b)
    {
        if (b.Length != 4) return false;
        if (b[0] == 10) return true;
        if (b[0] == 172 && b[1] >= 16 && b[1] <= 31) return true;
        if (b[0] == 192 && b[1] == 168) return true;
        return false;
    }

    private static uint ToUInt32(byte[] b) =>
        ((uint)b[0] << 24) | ((uint)b[1] << 16) | ((uint)b[2] << 8) | b[3];

    private static string FromUInt32(uint v) =>
        $"{(v >> 24) & 0xFF}.{(v >> 16) & 0xFF}.{(v >> 8) & 0xFF}.{v & 0xFF}";

    private static List<string> ReadArpNeighbors()
    {
        var list = new List<string>();
        int bytesNeeded = 0;
        _ = GetIpNetTable(IntPtr.Zero, ref bytesNeeded, false);
        if (bytesNeeded <= 0) return list;

        var buffer = Marshal.AllocHGlobal(bytesNeeded);
        try
        {
            if (GetIpNetTable(buffer, ref bytesNeeded, false) != 0) return list;
            int count = Marshal.ReadInt32(buffer);
            var rowPtr = IntPtr.Add(buffer, 4);
            var rowSize = Marshal.SizeOf<MibIpNetRow>();
            for (int i = 0; i < count; i++)
            {
                var row = Marshal.PtrToStructure<MibIpNetRow>(rowPtr);
                rowPtr = IntPtr.Add(rowPtr, rowSize);
                // 3 = Dynamic, 4 = Static
                if (row.Type is 3 or 4)
                {
                    var ip = new IPAddress(row.Addr).ToString();
                    if (!ip.EndsWith(".255", StringComparison.Ordinal))
                    {
                        list.Add(ip);
                    }
                }
            }
        }
        finally
        {
            Marshal.FreeHGlobal(buffer);
        }
        return list;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct MibIpNetRow
    {
        public uint Index;
        public uint PhysAddrLen;
        [MarshalAs(UnmanagedType.ByValArray, SizeConst = 8)]
        public byte[] PhysAddr;
        public uint Addr;
        public uint Type;
    }

    [DllImport("iphlpapi.dll", ExactSpelling = true)]
    private static extern int GetIpNetTable(IntPtr ipNetTable, ref int size, bool order);
}
