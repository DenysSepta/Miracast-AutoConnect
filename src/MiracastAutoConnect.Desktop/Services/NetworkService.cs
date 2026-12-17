using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;

namespace MiracastAutoConnect.Services;

public sealed record NetworkAddress(string Name, string Address, string? Gateway, string InterfaceType)
{
    public string DisplayName => InterfaceType.Length == 0 ? Name :
        $"{Name} ({InterfaceType}) — {Address}" +
        (Gateway is null ? "" : $" · gateway {Gateway}");
}

public sealed class NetworkService
{
    public IReadOnlyList<NetworkAddress> GetUsableIpv4Addresses()
    {
        var result = new List<NetworkAddress>();
        foreach (var nic in NetworkInterface.GetAllNetworkInterfaces())
        {
            if (nic.OperationalStatus != OperationalStatus.Up ||
                nic.NetworkInterfaceType is NetworkInterfaceType.Loopback or NetworkInterfaceType.Tunnel)
                continue;

            var properties = nic.GetIPProperties();
            var gateway = properties.GatewayAddresses
                .Select(g => g.Address)
                .FirstOrDefault(a => a.AddressFamily == AddressFamily.InterNetwork && !a.Equals(IPAddress.Any));

            foreach (var unicast in properties.UnicastAddresses.Where(a =>
                         a.Address.AddressFamily == AddressFamily.InterNetwork &&
                         !IPAddress.IsLoopback(a.Address) &&
                         !a.Address.ToString().StartsWith("169.254.", StringComparison.Ordinal)))
            {
                result.Add(new NetworkAddress(nic.Name, unicast.Address.ToString(), gateway?.ToString(), nic.NetworkInterfaceType.ToString()));
            }
        }
        return result.OrderBy(address => address.Name, StringComparer.OrdinalIgnoreCase)
            .ThenBy(address => address.Address, StringComparer.Ordinal).ToArray();
    }

    // UDP Connect chooses a source route without sending a datagram.
    public string? GetSourceIpv4(string? destination)
    {
        if (!IPAddress.TryParse(destination, out var address) ||
            address.AddressFamily != AddressFamily.InterNetwork || address.Equals(IPAddress.Any) ||
            address.Equals(IPAddress.Broadcast) || IPAddress.IsLoopback(address)) return null;
        try
        {
            using var socket = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
            socket.Connect(new IPEndPoint(address, 9));
            return (socket.LocalEndPoint as IPEndPoint)?.Address.ToString();
        }
        catch (SocketException) { return null; }
    }

    public bool IsUdpPortAvailable(int port, IPAddress? bindAddress = null)
    {
        if (port is < 1 or > 65535) return false;
        try
        {
            using var socket = new UdpClient(new IPEndPoint(bindAddress ?? IPAddress.Any, port));
            return true;
        }
        catch (SocketException) { return false; }
        catch (ArgumentException) { return false; }
    }
}
