using System.Net;
using System.Net.Sockets;
using Microsoft.AspNetCore.Server.Kestrel.Transport.Sockets;

namespace VibeRails.Utils;

public static class PortFinder
{
    /// <summary>Returns a snapshot of availability. Backend startup holds a reservation instead.</summary>
    public static int FindOpenPort(int startPort = 5000, int endPort = 5999)
    {
        using var reservation = Reserve(startPort, endPort);
        return reservation.Port;
    }

    // Hand the successful probe sockets to Kestrel. Releasing them and binding again after
    // startup checks let two backends choose the same port. Even Bind alone isn't enough on
    // Unix, where two sockets may bind successfully before either starts listening.
    internal static LoopbackPort Reserve(int startPort = 5000, int endPort = 5999)
    {
        for (int port = startPort; port <= endPort; port++)
        {
            var candidate = new LoopbackPort(port);
            try
            {
                candidate.Start();
                return candidate;
            }
            catch (SocketException)
            {
                // A conflict on either loopback address disqualifies the entire port.
                candidate.Dispose();
            }
        }

        throw new InvalidOperationException($"No available port found in range {startPort}-{endPort}");
    }

    internal sealed class LoopbackPort(int port) : IDisposable
    {
        private readonly TcpListener _ipv4 = new(IPAddress.Loopback, port);
        private TcpListener? _ipv6;

        internal int Port => port;

        internal void Start()
        {
            _ipv4.Start();
            if (!Socket.OSSupportsIPv6) return;

            try
            {
                _ipv6 = new TcpListener(IPAddress.IPv6Loopback, port);
                _ipv6.Start();
            }
            catch (SocketException ex) when (ex.SocketErrorCode is SocketError.AddressNotAvailable
                or SocketError.AddressFamilyNotSupported or SocketError.ProtocolNotSupported)
            {
                // As with ListenLocalhost, allow IPv4-only hosts with no configured ::1.
                _ipv6?.Dispose();
                _ipv6 = null;
            }
        }

        // Only Kestrel accepts requests. Never create an extra socket for a different endpoint.
        internal void Configure(SocketTransportOptions options) => options.CreateBoundListenSocket = endpoint =>
        {
            if (endpoint.Equals(_ipv4.LocalEndpoint)) return _ipv4.Server;
            if (endpoint.Equals(_ipv6?.LocalEndpoint)) return _ipv6!.Server;
            throw new SocketException((int)SocketError.AddressNotAvailable);
        };

        public void Dispose()
        {
            _ipv4.Dispose();
            _ipv6?.Dispose();
        }
    }
}
