using System.Collections.Concurrent;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Text;

namespace DisplayCast;

/// <summary>Finds other DisplayCast instances on the LAN (while <c>discovery</c> is on): each one multicasts "DisplayCast1|id|port|name" every few seconds on every interface.</summary>
static class Discovery
{
    static readonly IPEndPoint Group = new(IPAddress.Parse("239.255.68.67"), 5368);
    static readonly string Self = Guid.NewGuid().ToString("N");
    static readonly ConcurrentDictionary<string, (string Name, string Url, DateTime Seen)> peers = new();

    public static string Name => App.Config.Name ?? Environment.MachineName;

    public static List<object> Peers() => !App.Config.Discovery ? [] :
        [.. peers.Values.Where(p => DateTime.UtcNow - p.Seen < TimeSpan.FromSeconds(15)).OrderBy(p => p.Name).Select(p => new { p.Name, p.Url })];

    public static void Start()
    {
        var rx = new UdpClient();
        rx.Client.SetSocketOption(SocketOptionLevel.Socket, SocketOptionName.ReuseAddress, true);
        rx.Client.Bind(new IPEndPoint(IPAddress.Any, Group.Port));
        Task.Run(async () =>
        {
            while (true)
            {
                var r = await rx.ReceiveAsync();
                if (Encoding.UTF8.GetString(r.Buffer).Split('|', 4) is ["DisplayCast1", var id, var port, var name] && id != Self && int.TryParse(port, out _))
                    peers[id] = (name, $"http://{r.RemoteEndPoint.Address}:{port}", DateTime.UtcNow);
            }
        });
        Task.Run(async () =>
        {
            for (; ; await Task.Delay(5000))
            {
                if (!App.Config.Discovery) continue; // can be turned on and off at run time
                var beacon = Encoding.UTF8.GetBytes($"DisplayCast1|{Self}|{App.Config.Port}|{Name}");
                foreach (var ip in Addresses())
                    try
                    {
                        try { rx.JoinMulticastGroup(Group.Address, ip); } catch (SocketException) { } // already joined
                        using var tx = new UdpClient(new IPEndPoint(ip, 0));
                        tx.Client.SetSocketOption(SocketOptionLevel.IP, SocketOptionName.MulticastInterface, ip.GetAddressBytes());
                        await tx.SendAsync(beacon, Group);
                    }
                    catch (SocketException) { } // interface went away
            }
        });
    }

    /// <summary>IPv4 addresses of the network interfaces that are up, re-read every round so newly connected networks are picked up.</summary>
    static IEnumerable<IPAddress> Addresses() => NetworkInterface.GetAllNetworkInterfaces()
        .Where(n => n.OperationalStatus == OperationalStatus.Up && n.SupportsMulticast && n.NetworkInterfaceType != NetworkInterfaceType.Loopback)
        .SelectMany(n => n.GetIPProperties().UnicastAddresses).Select(a => a.Address).Where(a => a.AddressFamily == AddressFamily.InterNetwork);
}
