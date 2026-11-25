using System.Net.Sockets;

namespace LanScreenStreaming.Core.Media;

/// <summary>
/// Socket options for low-latency unicast RTP on a LAN. Applied to both senders
/// and receivers so a closed viewer cannot abort the presenter's UDP socket
/// (Windows <c>SIO_UDP_CONNRESET</c>) and so the kernel has enough buffer not to
/// drop datagrams under a short burst of 5 viewers.
/// </summary>
internal static class UdpLan
{
    // IOC_IN | IOC_VENDOR | 12 — disable ICMP port-unreachable aborting the socket.
    private const int SioUdpConnreset = -1744830452;

    private const int BufferBytes = 2 * 1024 * 1024;

    public static void Configure(UdpClient client)
    {
        ArgumentNullException.ThrowIfNull(client);

        var socket = client.Client;
        socket.SendBufferSize = BufferBytes;
        socket.ReceiveBufferSize = BufferBytes;

        try
        {
            socket.IOControl(SioUdpConnreset, [0, 0, 0, 0], null);
        }
        catch (SocketException)
        {
            // Non-Windows or unsupported; safe to ignore.
        }
    }
}
