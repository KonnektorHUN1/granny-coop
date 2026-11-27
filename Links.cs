using System;
using System.Net;
using System.Net.Sockets;

namespace GrannyCoop
{
    /// <summary>
    /// Datagram link under CoopNet (v0.11.0): UDP for direct IP / virtual LAN,
    /// Steam P2P for friend invites. Addresses are opaque objects compared with
    /// <see cref="Same"/>; CoopNet never looks inside them.
    /// </summary>
    internal interface ILink : IDisposable
    {
        bool Ok { get; }
        string Error { get; }
        string Describe { get; }
        bool TryReceive(out byte[] data, out object from);
        void Send(object to, byte[] data);
        bool Same(object a, object b);
        string Name(object addr);
    }

    internal sealed class UdpLink : ILink
    {
        private UdpClient _udp;
        public bool Ok => _udp != null;
        public string Error { get; private set; } = "";
        public string Describe { get; }

        /// <summary>port &gt; 0 listens there (host); 0 takes any port (guest).</summary>
        public UdpLink(int port)
        {
            try
            {
                _udp = new UdpClient(new IPEndPoint(IPAddress.Any, port));
                _udp.Client.Blocking = false;
                _udp.Client.ReceiveBufferSize = 64 * 1024;
                // Windows reports an ICMP "port unreachable" from an earlier send
                // as a reset on the next receive; ignore it (SIO_UDP_CONNRESET).
                try { _udp.Client.IOControl(-1744830452, new byte[] { 0 }, null); } catch { }
                Describe = port > 0 ? "udp/" + port : "udp/any";
            }
            catch (Exception e)
            {
                Error = e is SocketException se && se.SocketErrorCode == SocketError.AddressAlreadyInUse
                    ? "port " + port + " is already in use"
                    : e.GetType().Name + ": " + e.Message;
                Describe = "udp (failed)";
                _udp = null;
            }
        }

        public static IPEndPoint Resolve(string host, int port)
        {
            if (IPAddress.TryParse(host, out var ip)) return new IPEndPoint(ip, port);
            foreach (var a in Dns.GetHostAddresses(host))
                if (a.AddressFamily == AddressFamily.InterNetwork) return new IPEndPoint(a, port);
            throw new Exception("cannot resolve '" + host + "'");
        }

        public bool TryReceive(out byte[] data, out object from)
        {
            data = null; from = null;
            if (_udp == null) return false;
            try
            {
                if (_udp.Available <= 0) return false;
                var ep = new IPEndPoint(IPAddress.Any, 0);
                data = _udp.Receive(ref ep);
                from = ep;
                return true;
            }
            catch (SocketException) { return false; }
            catch (ObjectDisposedException) { return false; }
        }

        public void Send(object to, byte[] data)
        {
            if (_udp == null || !(to is IPEndPoint ep)) return;
            try { _udp.Send(data, data.Length, ep); }
            catch (SocketException) { }
            catch (ObjectDisposedException) { }
        }

        public bool Same(object a, object b)
        {
            return a is IPEndPoint x && b is IPEndPoint y && x.Port == y.Port && x.Address.Equals(y.Address);
        }

        public string Name(object addr) => addr?.ToString() ?? "-";

        public void Dispose()
        {
            try { _udp?.Close(); } catch { }
            _udp = null;
        }
    }

    /// <summary>
    /// Steam P2P through the game's own Steamworks.NET (ISteamNetworking, the
    /// polled API: no callbacks needed). Valve relays the packets, so no port
    /// forwarding. Sessions are accepted only from members of our lobby.
    /// </summary>
    internal sealed class SteamLink : ILink
    {
        private readonly Func<ulong, bool> _allowed;
        private readonly Il2CppInterop.Runtime.InteropTypes.Arrays.Il2CppStructArray<byte> _buf =
            new Il2CppInterop.Runtime.InteropTypes.Arrays.Il2CppStructArray<byte>(4096);
        private readonly System.Collections.Generic.HashSet<ulong> _accepted =
            new System.Collections.Generic.HashSet<ulong>();
        private bool _ok = true;

        public bool Ok => _ok;
        public string Error { get; private set; } = "";
        public string Describe => "steam-p2p";

        public SteamLink(Func<ulong, bool> allowed) { _allowed = allowed; }

        /// <summary>Accept (or re-accept) a P2P session with this user.</summary>
        public void Accept(ulong id)
        {
            try
            {
                Il2CppSteamworks.SteamNetworking.AcceptP2PSessionWithUser(new Il2CppSteamworks.CSteamID(id));
                if (_accepted.Add(id)) LoggerUtil.Log("COOP steam: P2P session accepted with " + id);
            }
            catch (Exception e) { LoggerUtil.Log("COOP steam: accept FAILED: " + e.Message); }
        }

        public bool TryReceive(out byte[] data, out object from)
        {
            data = null; from = null;
            try
            {
                uint size;
                if (!Il2CppSteamworks.SteamNetworking.IsP2PPacketAvailable(out size, 0)) return false;
                if (size == 0 || size > _buf.Length) size = (uint)_buf.Length;
                uint read;
                Il2CppSteamworks.CSteamID remote;
                if (!Il2CppSteamworks.SteamNetworking.ReadP2PPacket(_buf, size, out read, out remote, 0)) return false;
                ulong id = remote.m_SteamID;
                if (!_accepted.Contains(id))
                {
                    if (_allowed == null || !_allowed(id)) return false;
                    Accept(id);
                }
                data = new byte[read];
                for (int i = 0; i < read; i++) data[i] = _buf[i];
                from = id;
                return true;
            }
            catch (Exception e)
            {
                if (_ok) LoggerUtil.Log("COOP steam: receive FAILED: " + e.GetType().Name + ": " + e.Message);
                _ok = false;
                Error = e.Message;
                return false;
            }
        }

        public void Send(object to, byte[] data)
        {
            if (!(to is ulong id)) return;
            try
            {
                Il2CppSteamworks.SteamNetworking.SendP2PPacket(new Il2CppSteamworks.CSteamID(id), data, (uint)data.Length,
                    Il2CppSteamworks.EP2PSend.k_EP2PSendUnreliable, 0);
            }
            catch (Exception e)
            {
                if (_ok) LoggerUtil.Log("COOP steam: send FAILED: " + e.GetType().Name + ": " + e.Message);
            }
        }

        public bool Same(object a, object b) => a is ulong x && b is ulong y && x == y;

        public string Name(object addr) => addr is ulong id ? SteamGlue.NameOf(id) : "-";

        public void Dispose()
        {
            foreach (var id in _accepted)
            {
                try { Il2CppSteamworks.SteamNetworking.CloseP2PSessionWithUser(new Il2CppSteamworks.CSteamID(id)); } catch { }
            }
            _accepted.Clear();
        }
    }
}
