using System;
using System.Collections.Generic;
using System.Linq;

namespace GrannyCoop
{
    internal enum CoopRole
    {
        Off,
        Host,
        Join,
    }

    /// <summary>
    /// Dependency-free session for up to three players (v0.18.0). The host owns
    /// the port and the authoritative world; each guest talks only to the host.
    /// Players are numbered: host 0, guests 1 and 2, and every datagram says
    /// who wrote it. The host forwards a guest's own messages (its pose, catch,
    /// pickups, world changes) to the other guest unchanged, so each end sees
    /// every other player while the wiring stays a star.
    /// Everyone sends their own player state 20 times a second, unreliable - a
    /// lost position packet is replaced by the next one, never retransmitted.
    /// Keep-alive is implicit in that traffic; five silent seconds drop a peer.
    /// </summary>
    internal sealed class CoopNet : IDisposable
    {
        public const byte HostId = 0;
        public const byte NoId = 255;

        private const double HelloIntervalSec = 0.5;
        // v0.19.2: 20 s. A new day reset froze a guest for ~15 s in an owner session; at
        // 5 s it was dropped, and the host went on a day ahead without it.
        private const double PeerTimeoutSec = 20.0;
        private const double RosterIntervalSec = 2.0;

        private sealed class Peer
        {
            public object Addr;
            public byte Id;
            public string Name = "";
            public DateTime LastHeard;
        }

        private ILink _link;
        // Host: the guests. Join: exactly one entry, the host (id 0), once dialled.
        private readonly List<Peer> _peers = new List<Peer>();
        private object _bindAddr;      // join only, the address to dial
        private bool _joined;          // join only: the host welcomed us
        private DateTime _lastHelloUtc = DateTime.MinValue;
        private DateTime _lastRosterUtc = DateTime.MinValue;
        private uint _seq;
        // Every other player in the session, id -> name (a guest learns the
        // other guest from the host's roster).
        private readonly SortedDictionary<byte, string> _names = new SortedDictionary<byte, string>();

        public CoopRole Role { get; }
        public string LocalName { get; }
        /// <summary>Our player id: host 0; a guest gets 1 or 2 in the host's welcome.</summary>
        public byte LocalId { get; private set; }
        public bool Connected { get; private set; }
        public string LastError { get; private set; } = "";
        public int Relayed { get; private set; }

        /// <summary>Raised on the main thread from Tick() for app messages.</summary>
        public event Action<MsgReader> AppMessage;
        /// <summary>Raised when Connected flips (first peer in / last peer gone).</summary>
        public event Action<bool> ConnectionChanged;
        /// <summary>Another player joined the session (also the host, for a guest).</summary>
        public event Action<byte> PeerJoined;
        /// <summary>Another player left the session.</summary>
        public event Action<byte> PeerLeft;

        /// <summary>Direct UDP (command line / harness and the lobby's IP box).</summary>
        public CoopNet(CoopRole role, string localName, string address, int port)
        {
            Role = role;
            LocalName = localName;
            LocalId = role == CoopRole.Host ? HostId : NoId;
            try
            {
                _link = new UdpLink(role == CoopRole.Host ? port : 0);
                if (!_link.Ok) throw new Exception(_link.Error);
                if (role == CoopRole.Join) _bindAddr = UdpLink.Resolve(address, port);
                LoggerUtil.Log($"COOP net {(role == CoopRole.Host ? $"listening on udp/{port}" : $"dialling {_bindAddr}")}");
            }
            catch (Exception e)
            {
                LastError = e.Message;
                LoggerUtil.Log("COOP net FAILED: " + LastError);
                try { _link?.Dispose(); } catch { }
                _link = null;
            }
        }

        /// <summary>Any link (Steam P2P from the lobby). dial is the host's
        /// address on that link, for a guest.</summary>
        public CoopNet(CoopRole role, string localName, ILink link, object dial)
        {
            Role = role;
            LocalName = localName;
            LocalId = role == CoopRole.Host ? HostId : NoId;
            _link = link;
            if (role == CoopRole.Join) _bindAddr = dial;
            LoggerUtil.Log($"COOP net on {link.Describe}: {(role == CoopRole.Host ? "hosting" : "dialling " + link.Name(dial))}");
        }

        public bool Ok => _link != null && _link.Ok;
        public string LinkName => _link != null ? _link.Describe : "-";

        /// <summary>The other players' ids, in order.</summary>
        public IReadOnlyList<byte> Others => _names.Keys.ToList();
        public int PlayerCount => 1 + _names.Count;
        public string NameOf(byte id)
        {
            if (id == LocalId) return LocalName;
            return _names.TryGetValue(id, out var n) && !string.IsNullOrEmpty(n) ? n : (id == HostId ? "host" : "player " + (id + 1));
        }
        /// <summary>Every other player's name, joined ("Anna & Bob").</summary>
        public string RemoteName => string.Join(" & ", _names.Keys.Select(NameOf));

        public void Tick()
        {
            if (_link == null) return;

            try
            {
                int guard = 0;
                while (guard++ < 512 && _link.TryReceive(out var data, out var from))
                    Handle(data, data.Length, from);
            }
            catch (Exception e) { LoggerUtil.Log("COOP receive error: " + e.GetType().Name + ": " + e.Message); }

            var now = DateTime.UtcNow;

            if (Role == CoopRole.Host)
            {
                for (int i = _peers.Count - 1; i >= 0; i--)
                {
                    var p = _peers[i];
                    if ((now - p.LastHeard).TotalSeconds <= PeerTimeoutSec) continue;
                    LoggerUtil.Log($"COOP peer '{p.Name}' (player {p.Id}) timed out after {PeerTimeoutSec:F0}s of silence");
                    DropGuest(p);
                }
                if (_peers.Count > 0 && (now - _lastRosterUtc).TotalSeconds >= RosterIntervalSec) SendRoster();
            }
            else if (Role == CoopRole.Join)
            {
                var host = _peers.Count > 0 ? _peers[0] : null;
                if (_joined && host != null && (now - host.LastHeard).TotalSeconds > PeerTimeoutSec)
                {
                    LoggerUtil.Log($"COOP host '{host.Name}' timed out after {PeerTimeoutSec:F0}s of silence");
                    LeaveHost();
                    _lastHelloUtc = DateTime.MinValue;
                }
                if (!_joined && (now - _lastHelloUtc).TotalSeconds >= HelloIntervalSec)
                {
                    _lastHelloUtc = now;
                    SendHello();
                }
            }
        }

        private Peer PeerAt(object addr)
        {
            foreach (var p in _peers) if (SameEndpoint(addr, p.Addr)) return p;
            return null;
        }

        private void Handle(byte[] data, int length, object from)
        {
            var r = new MsgReader(data, length);
            if (!r.Valid) return;
            if (Role == CoopRole.Host) HandleAsHost(r, data, length, from);
            else if (Role == CoopRole.Join) HandleAsGuest(r, from);
        }

        // ---- host ---------------------------------------------------------------

        private void HandleAsHost(MsgReader r, byte[] data, int length, object from)
        {
            var peer = PeerAt(from);
            if (r.Type == MsgType.Hello) { HandleHello(r, from, peer); return; }
            if (peer == null) return;   // only players in the session may talk
            peer.LastHeard = DateTime.UtcNow;

            switch (r.Type)
            {
                case MsgType.Welcome:
                case MsgType.Reject:
                case MsgType.Roster:
                case MsgType.Scene:
                case MsgType.Granny:
                    return;   // host -> guest only
                case MsgType.Bye:
                    LoggerUtil.Log($"COOP '{peer.Name}' (player {peer.Id}) said goodbye");
                    DropGuest(peer);
                    return;
            }

            if (r.From != peer.Id) return;   // a guest speaks only for itself
            AppMessage?.Invoke(r);

            // The other guest needs this player's own state too.
            if (_peers.Count > 1 && Relayable(r.Type, r.Peek))
            {
                byte[] copy = data;
                if (length != data.Length) { copy = new byte[length]; Buffer.BlockCopy(data, 0, copy, 0, length); }
                foreach (var p in _peers)
                    if (p != peer) { SendTo(p.Addr, copy); Relayed++; }
            }
        }

        /// <summary>What the host passes on from one guest to the other: the
        /// guest's own state and changes. Requests to the host (door requests,
        /// table requests) and host-only messages stay with the host, which
        /// answers or republishes them to everyone itself.</summary>
        private static bool Relayable(MsgType t, byte kind)
        {
            switch (t)
            {
                case MsgType.State:
                case MsgType.Catch:
                case MsgType.World:
                    return true;
                case MsgType.Item:
                    return kind == 0 /* one item */ || kind == 3 /* a drop's placement */;
                case MsgType.Lobby:
                    return kind == 3;   // "I am back in the menu"
                default:
                    return false;
            }
        }

        private void HandleHello(MsgReader r, object from, Peer peer)
        {
            var version = r.Byte();
            var name = r.Str();

            if (version != Protocol.Version)
            {
                SendTo(from, new MsgWriter(MsgType.Reject, NextSeq(), LocalId).Str("protocol v" + Protocol.Version + " required (update the mod)").ToArray());
                LoggerUtil.Log($"COOP rejected '{name}' from {_link.Name(from)}: protocol v{version}, we speak v{Protocol.Version}");
                return;
            }

            bool isNew = peer == null;
            if (isNew)
            {
                byte id = FreeId();
                if (id == NoId)
                {
                    SendTo(from, new MsgWriter(MsgType.Reject, NextSeq(), LocalId).Str("session full (" + Protocol.MaxPlayers + " players)").ToArray());
                    LoggerUtil.Log($"COOP rejected '{name}' from {_link.Name(from)}: session full");
                    return;
                }
                peer = new Peer { Addr = from, Id = id };
                _peers.Add(peer);
            }
            peer.Name = name;
            peer.LastHeard = DateTime.UtcNow;
            _names[peer.Id] = name;

            SendTo(from, new MsgWriter(MsgType.Welcome, NextSeq(), LocalId)
                .Byte(Protocol.Version)
                .Byte(peer.Id)
                .Str(LocalName)
                .ToArray());

            if (isNew)
            {
                LoggerUtil.Log($"COOP client '{name}' joined from {_link.Name(from)} as player {peer.Id} ({PlayerCount} players)");
                SendRoster();
                SetConnected(true);
                PeerJoined?.Invoke(peer.Id);
            }
        }

        private byte FreeId()
        {
            for (byte id = 1; id < Protocol.MaxPlayers; id++)
            {
                bool used = false;
                foreach (var p in _peers) if (p.Id == id) { used = true; break; }
                if (!used) return id;
            }
            return NoId;
        }

        private void DropGuest(Peer p)
        {
            _peers.Remove(p);
            _names.Remove(p.Id);
            SendRoster();
            PeerLeft?.Invoke(p.Id);
            if (_peers.Count == 0) SetConnected(false);
        }

        /// <summary>Host: who is in the session, to every guest.</summary>
        private void SendRoster()
        {
            _lastRosterUtc = DateTime.UtcNow;
            var w = new MsgWriter(MsgType.Roster, NextSeq(), LocalId).Byte((byte)_peers.Count);
            foreach (var p in _peers) w.Byte(p.Id).Str(p.Name);
            Broadcast(w.ToArray());
        }

        // ---- guest --------------------------------------------------------------

        private void HandleAsGuest(MsgReader r, object from)
        {
            if (!SameEndpoint(from, _bindAddr)) return;   // only the host talks to a guest
            var host = _peers.Count > 0 ? _peers[0] : null;
            if (host != null) host.LastHeard = DateTime.UtcNow;

            switch (r.Type)
            {
                case MsgType.Welcome:
                {
                    var version = r.Byte();
                    var playerId = r.Byte();
                    var hostName = r.Str();
                    if (version != Protocol.Version)
                    {
                        LoggerUtil.Log($"COOP host answered with protocol v{version}, we speak v{Protocol.Version}");
                        return;
                    }
                    if (host == null) { host = new Peer { Addr = _bindAddr, Id = HostId }; _peers.Add(host); }
                    host.Name = hostName;
                    host.LastHeard = DateTime.UtcNow;
                    LocalId = playerId;
                    if (_joined) return;
                    _joined = true;
                    _names[HostId] = hostName;
                    LoggerUtil.Log($"COOP joined host '{hostName}' as player {playerId}");
                    SetConnected(true);
                    PeerJoined?.Invoke(HostId);
                    return;
                }

                case MsgType.Reject:
                    LastError = r.Str();
                    LoggerUtil.Log("COOP host rejected join: " + LastError);
                    return;

                case MsgType.Roster:
                    if (_joined) ApplyRoster(r);
                    return;

                case MsgType.Bye:
                    LoggerUtil.Log("COOP host said goodbye");
                    LeaveHost();
                    return;

                case MsgType.Hello:
                    return;
            }

            if (r.From == LocalId) return;   // never our own echo
            AppMessage?.Invoke(r);
        }

        private void ApplyRoster(MsgReader r)
        {
            int n = r.Byte();
            var now = new Dictionary<byte, string>();
            for (int i = 0; i < n; i++) { byte id = r.Byte(); string name = r.Str(); if (id != LocalId) now[id] = name; }
            foreach (var id in _names.Keys.ToList())
            {
                if (id == HostId || now.ContainsKey(id)) continue;
                _names.Remove(id);
                LoggerUtil.Log($"COOP player {id} left the session");
                PeerLeft?.Invoke(id);
            }
            foreach (var kv in now)
            {
                bool fresh = !_names.ContainsKey(kv.Key);
                _names[kv.Key] = kv.Value;
                if (fresh)
                {
                    LoggerUtil.Log($"COOP player {kv.Key} '{kv.Value}' is in the session ({PlayerCount} players)");
                    PeerJoined?.Invoke(kv.Key);
                }
            }
        }

        private void LeaveHost()
        {
            _joined = false;
            _peers.Clear();
            var gone = _names.Keys.ToList();
            _names.Clear();
            foreach (var id in gone) PeerLeft?.Invoke(id);
            SetConnected(false);
        }

        private void SendHello()
        {
            SendTo(_bindAddr, new MsgWriter(MsgType.Hello, NextSeq(), LocalId)
                .Byte(Protocol.Version)
                .Str(LocalName)
                .ToArray());
        }

        // ---- sending ------------------------------------------------------------

        private MsgWriter W(MsgType t) => new MsgWriter(t, NextSeq(), LocalId);

        /// <summary>Host: to every guest. Guest: to the host.</summary>
        private bool Broadcast(byte[] data)
        {
            if (_peers.Count == 0) return false;
            foreach (var p in _peers) SendTo(p.Addr, data);
            return true;
        }

        public bool SendState(byte flags, float x, float y, float z, float yaw, float pitch, float camOff = 0f)
        {
            if (!Connected) return false;
            return Broadcast(W(MsgType.State)
                .Byte(LocalId)
                .Byte(flags)
                .Float(x).Float(y).Float(z)
                .Float(yaw).Float(pitch)
                .Float(camOff).ToArray());
        }

        public void SendScene(string scene)
        {
            if (Role != CoopRole.Host || !Connected) return;
            Broadcast(W(MsgType.Scene).Str(scene).ToArray());
        }

        /// <summary>Host only: the authoritative Granny transform, 20 Hz.</summary>
        public bool SendGranny(byte flags, float x, float y, float z, float yaw, string clip, byte chased)
        {
            if (Role != CoopRole.Host || !Connected) return false;
            return Broadcast(W(MsgType.Granny).Byte(flags).Float(x).Float(y).Float(z).Float(yaw)
                .Str(clip ?? "").Byte(chased).ToArray());
        }

        /// <summary>Either side: one door message. The body is built by DoorSync;
        /// this only wraps it in the usual header, so the payload layout stays in
        /// one place.</summary>
        public bool SendDoor(byte[] body)
        {
            if (body == null || body.Length == 0 || !Connected) return false;
            return Broadcast(W(MsgType.Door).Bytes(body).ToArray());
        }

        /// <summary>Either side: one inventory message. Same envelope as
        /// SendDoor; the body layout stays in ItemSync.</summary>
        public bool SendItem(byte[] body)
        {
            if (body == null || body.Length == 0 || !Connected) return false;
            return Broadcast(W(MsgType.Item).Bytes(body).ToArray());
        }

        /// <summary>Either side: this player was caught (alive=0) or is back
        /// (alive=1). cause is one of CatchSync.Cause*; it is only informational
        /// and lets the peers log why the other player dropped.</summary>
        public bool SendCatch(byte alive, byte cause)
        {
            if (!Connected) return false;
            return Broadcast(W(MsgType.Catch).Byte(alive).Byte(cause).ToArray());
        }

        /// <summary>Either side: one lobby message (body built by LobbyMenu).</summary>
        public bool SendLobby(byte[] body)
        {
            if (body == null || !Connected) return false;
            return Broadcast(W(MsgType.Lobby).Bytes(body).ToArray());
        }

        /// <summary>Either side: one world-sync message (body built by WorldSync).</summary>
        public bool SendWorld(byte[] body)
        {
            if (body == null || !Connected) return false;
            return Broadcast(W(MsgType.World).Bytes(body).ToArray());
        }

        public void SendBye()
        {
            if (!Connected) return;
            try { Broadcast(W(MsgType.Bye).ToArray()); } catch { }
        }

        private void SendTo(object to, byte[] data)
        {
            try { _link?.Send(to, data); }
            catch (Exception) { }
        }

        private uint NextSeq() => ++_seq;

        private bool SameEndpoint(object a, object b)
        {
            return a != null && b != null && _link != null && _link.Same(a, b);
        }

        private void SetConnected(bool value)
        {
            if (Connected == value) return;
            Connected = value;
            ConnectionChanged?.Invoke(value);
        }

        public void Dispose()
        {
            try { SendBye(); } catch { }
            try { _link?.Dispose(); } catch { }
            _link = null;
        }
    }

    internal static class LoggerUtil
    {
        public static void Log(string msg) => MelonLoader.MelonLogger.Msg(msg);
    }
}
