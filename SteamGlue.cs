using System;
using System.Runtime.InteropServices;
using Il2CppSteamworks;

namespace GrannyCoop
{
    /// <summary>
    /// Steam lobby and invite plumbing on top of the game's own Steam session
    /// (v0.11.0). The game ships Steamworks.NET (Assembly-CSharp-firstpass) and
    /// its SteamManager pumps SteamAPI_RunCallbacks every frame, so:
    ///  - lobby create/join results are polled with SteamUtils.IsAPICallCompleted
    ///    and GetAPICallResult (no CallResult objects needed);
    ///  - "Join game" on an invite while the game runs arrives as callback
    ///    GameLobbyJoinRequested_t (333), registered here with
    ///    SteamAPI_RegisterCallback and a hand-made CCallbackBase;
    ///  - an invite accepted while the game is closed starts it with
    ///    "+connect_lobby &lt;id&gt;" on the command line.
    /// </summary>
    internal static class SteamGlue
    {
        private const int LobbyCreatedId = 513;     // LobbyCreated_t, 16 bytes
        private const int LobbyEnterId = 504;       // LobbyEnter_t, 24 bytes
        private const int JoinRequestedId = 333;    // GameLobbyJoinRequested_t

        public static bool Available { get; private set; }
        public static ulong PendingJoinLobby;       // set by an invite, consumed by the lobby UI

        private static bool _inited;

        public static void Init()
        {
            if (_inited) return;
            _inited = true;
            try
            {
                Available = SteamAPI.IsSteamRunning();
                LoggerUtil.Log("COOP steam: running=" + Available + " me='" + MyName() + "' id=" + MyId());
            }
            catch (Exception e)
            {
                Available = false;
                LoggerUtil.Log("COOP steam: not available: " + e.GetType().Name + ": " + e.Message);
            }
            if (!Available) return;

            // "+connect_lobby" "<id>" arrive as two arguments.
            var args = Environment.GetCommandLineArgs();
            for (int i = 0; i < args.Length - 1; i++)
            {
                if (args[i] == "+connect_lobby" && ulong.TryParse(args[i + 1], out var id))
                {
                    PendingJoinLobby = id;
                    LoggerUtil.Log("COOP steam: started from an invite, lobby " + id);
                }
            }
            RegisterJoinCallback();
        }

        public static ulong MyId()
        {
            try { return SteamUser.GetSteamID().m_SteamID; } catch { return 0; }
        }

        public static string MyName()
        {
            try { return SteamFriends.GetPersonaName(); } catch { return ""; }
        }

        public static string NameOf(ulong id)
        {
            try { return SteamFriends.GetFriendPersonaName(new CSteamID(id)); } catch { return id.ToString(); }
        }

        // ---- lobbies --------------------------------------------------------

        public static ulong CreateLobbyCall()
        {
            return SteamMatchmaking.CreateLobby(ELobbyType.k_ELobbyTypeFriendsOnly, Protocol.MaxPlayers).m_SteamAPICall;
        }

        public static ulong JoinLobbyCall(ulong lobby)
        {
            return SteamMatchmaking.JoinLobby(new CSteamID(lobby)).m_SteamAPICall;
        }

        /// <summary>Poll an API call. Returns false while it runs; then ok tells
        /// whether it succeeded and buf holds the result struct.</summary>
        private static bool Poll(ulong call, int id, int size, out bool ok, out byte[] buf)
        {
            ok = false; buf = null;
            var h = new SteamAPICall_t(call);
            bool failed;
            if (!SteamUtils.IsAPICallCompleted(h, out failed)) return false;
            if (failed) return true;
            IntPtr mem = Marshal.AllocHGlobal(size);
            try
            {
                if (SteamUtils.GetAPICallResult(h, mem, size, id, out failed) && !failed)
                {
                    buf = new byte[size];
                    Marshal.Copy(mem, buf, 0, size);
                    ok = true;
                }
            }
            finally { Marshal.FreeHGlobal(mem); }
            return true;
        }

        /// <summary>LobbyCreated_t: EResult at 0, lobby id at 8.</summary>
        public static bool PollCreate(ulong call, out bool ok, out ulong lobby)
        {
            lobby = 0;
            if (!Poll(call, LobbyCreatedId, 16, out ok, out var b)) return false;
            if (ok)
            {
                int result = BitConverter.ToInt32(b, 0);
                lobby = BitConverter.ToUInt64(b, 8);
                ok = result == 1 && lobby != 0;
                if (!ok) LoggerUtil.Log("COOP steam: CreateLobby result " + result);
            }
            return true;
        }

        /// <summary>LobbyEnter_t: lobby id at 0, EChatRoomEnterResponse at 16 (1 = success).</summary>
        public static bool PollJoin(ulong call, out bool ok)
        {
            if (!Poll(call, LobbyEnterId, 24, out ok, out var b)) return false;
            if (ok)
            {
                uint response = BitConverter.ToUInt32(b, 16);
                ok = response == 1;
                if (!ok) LoggerUtil.Log("COOP steam: JoinLobby response " + response);
            }
            return true;
        }

        public static void TagLobby(ulong lobby, string hostName)
        {
            try
            {
                var id = new CSteamID(lobby);
                SteamMatchmaking.SetLobbyData(id, "granny_coop", "1");
                SteamMatchmaking.SetLobbyData(id, "host", hostName ?? "");
            }
            catch (Exception e) { LoggerUtil.Log("COOP steam: SetLobbyData FAILED: " + e.Message); }
        }

        /// <summary>Opens the invite overlay; false when Steam's overlay is off
        /// (game not started from Steam, or overlay disabled in settings).</summary>
        public static bool Invite(ulong lobby)
        {
            bool overlay = true;
            try { overlay = SteamUtils.IsOverlayEnabled(); } catch { }
            try
            {
                if (!overlay)
                    LoggerUtil.Log("COOP steam: the Steam overlay is disabled; the invite dialog cannot open");
                SteamFriends.ActivateGameOverlayInviteDialog(new CSteamID(lobby));
                LoggerUtil.Log("COOP steam: invite dialog opened for lobby " + lobby);
            }
            catch (Exception e) { LoggerUtil.Log("COOP steam: invite FAILED: " + e.Message); return false; }
            return overlay;
        }

        public static ulong LobbyOwner(ulong lobby)
        {
            try { return SteamMatchmaking.GetLobbyOwner(new CSteamID(lobby)).m_SteamID; } catch { return 0; }
        }

        public static bool IsMember(ulong lobby, ulong user)
        {
            try
            {
                var l = new CSteamID(lobby);
                int n = SteamMatchmaking.GetNumLobbyMembers(l);
                for (int i = 0; i < n; i++)
                    if (SteamMatchmaking.GetLobbyMemberByIndex(l, i).m_SteamID == user) return true;
            }
            catch { }
            return false;
        }

        public static System.Collections.Generic.List<ulong> Members(ulong lobby)
        {
            var list = new System.Collections.Generic.List<ulong>();
            try
            {
                var l = new CSteamID(lobby);
                int n = SteamMatchmaking.GetNumLobbyMembers(l);
                for (int i = 0; i < n; i++) list.Add(SteamMatchmaking.GetLobbyMemberByIndex(l, i).m_SteamID);
            }
            catch { }
            return list;
        }

        public static void Leave(ulong lobby)
        {
            if (lobby == 0) return;
            try { SteamMatchmaking.LeaveLobby(new CSteamID(lobby)); } catch { }
        }

        // ---- native callback for "Join game" while running -------------------

        [UnmanagedFunctionPointer(CallingConvention.ThisCall)]
        private delegate void RunDel(IntPtr self, IntPtr param);
        [UnmanagedFunctionPointer(CallingConvention.ThisCall)]
        private delegate void RunResultDel(IntPtr self, IntPtr param, byte ioFailure, ulong call);
        [UnmanagedFunctionPointer(CallingConvention.ThisCall)]
        private delegate int SizeDel(IntPtr self);
        [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
        private delegate void RegisterDel(IntPtr callback, int id);

        [DllImport("kernel32", CharSet = CharSet.Ansi)] private static extern IntPtr GetModuleHandleA(string name);
        [DllImport("kernel32", CharSet = CharSet.Ansi)] private static extern IntPtr GetProcAddress(IntPtr mod, string name);

        // Kept alive for the life of the process: Steam holds raw pointers.
        private static RunDel _run;
        private static RunResultDel _runResult;
        private static SizeDel _size;
        private static IntPtr _vtable;
        private static IntPtr _cb;

        private static void OnJoinRequested(IntPtr param)
        {
            try
            {
                ulong lobby = (ulong)Marshal.ReadInt64(param, 0);
                ulong friend = (ulong)Marshal.ReadInt64(param, 8);
                PendingJoinLobby = lobby;
                LoggerUtil.Log("COOP steam: join requested for lobby " + lobby + " (friend " + NameOf(friend) + ")");
            }
            catch (Exception e) { LoggerUtil.Log("COOP steam: join callback FAILED: " + e.Message); }
        }

        private static void RegisterJoinCallback()
        {
            try
            {
                var mod = GetModuleHandleA("steam_api64.dll");
                var reg = mod != IntPtr.Zero ? GetProcAddress(mod, "SteamAPI_RegisterCallback") : IntPtr.Zero;
                if (reg == IntPtr.Zero) { LoggerUtil.Log("COOP steam: SteamAPI_RegisterCallback not found"); return; }

                // Both "Run" slots take (this, param) first; the MSVC vtable order
                // of the two overloads does not matter if both handlers only use
                // param, so both point at callbacks that do just that.
                _run = (self, param) => OnJoinRequested(param);
                _runResult = (self, param, io, call) => OnJoinRequested(param);
                _size = self => 16;
                _vtable = Marshal.AllocHGlobal(IntPtr.Size * 3);
                Marshal.WriteIntPtr(_vtable, 0, Marshal.GetFunctionPointerForDelegate(_runResult));
                Marshal.WriteIntPtr(_vtable, IntPtr.Size, Marshal.GetFunctionPointerForDelegate(_run));
                Marshal.WriteIntPtr(_vtable, IntPtr.Size * 2, Marshal.GetFunctionPointerForDelegate(_size));

                // class CCallbackBase { vtable*; uint8 m_nCallbackFlags; int m_iCallback; }
                _cb = Marshal.AllocHGlobal(16);
                for (int i = 0; i < 16; i++) Marshal.WriteByte(_cb, i, 0);
                Marshal.WriteIntPtr(_cb, 0, _vtable);
                Marshal.WriteInt32(_cb, 12, JoinRequestedId);

                var register = Marshal.GetDelegateForFunctionPointer<RegisterDel>(reg);
                register(_cb, JoinRequestedId);
                LoggerUtil.Log("COOP steam: listening for invites (callback " + JoinRequestedId + ")");
            }
            catch (Exception e) { LoggerUtil.Log("COOP steam: register callback FAILED: " + e.GetType().Name + ": " + e.Message); }
        }
    }
}
