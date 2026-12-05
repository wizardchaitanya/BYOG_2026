using System;
using System.Collections.Generic;
using System.Threading.Tasks;
using Unity.Netcode;
using Unity.Netcode.Transports.UTP;
using Unity.Networking.Transport.Relay;
using Unity.Services.Authentication;
using Unity.Services.Core;
using Unity.Services.Lobbies;
using Unity.Services.Lobbies.Models;
using Unity.Services.Relay;
using Unity.Services.Relay.Models;
using UnityEngine;

// Room system: host creates a room (appears in the list), opponent joins from the list, by password, or by invite code.
// Lobby = room list. Relay = the actual connection (works behind CGNAT and in WebGL).
// No scene setup needed: the first call to RoomService.Instance creates it. It survives scene loads.
// NOTE: no Task.Delay anywhere (WebGL has no threads). Timers run in Update.
public class RoomService : MonoBehaviour
{
    static RoomService inst;
    public static RoomService Instance
    {
        get
        {
            if (!inst)
            {
                var go = new GameObject("RoomService");
                inst = go.AddComponent<RoomService>();
                DontDestroyOnLoad(go);
            }
            return inst;
        }
    }

    public const int MaxPlayers = 2;
    public const int MinPassword = 3, MaxPassword = 12;      // what the player can type

    // Unity Lobby needs 8+ characters, so a fixed prefix is added behind the scenes (players never see it)
    static string LobbyPw(string pw) { return string.IsNullOrEmpty(pw) ? null : "chalk-" + pw; }
    const string RelayKey = "relay", HostKey = "host";
    const float HeartbeatEvery = 15f;

    // WebGL must use WebSockets over TLS. Android / PC use UDP (faster).
#if UNITY_WEBGL && !UNITY_EDITOR
    const string ConnType = "wss";
#else
    const string ConnType = "dtls";
#endif

    public string LastError { get; private set; }
    public bool IsHost { get; private set; }
    public bool Busy { get; private set; }
    public bool InMatch;                                  // set true by the match manager once the match starts (room stays locked)
    public string RoomCode => lobby != null ? lobby.LobbyCode : null;   // invite code (host shows this)
    public string RoomName => lobby != null ? lobby.Name : null;
    public bool InRoom => lobby != null;

    // fired on a client when the host is gone / connection failed. Argument = reason.
    public event Action<string> Disconnected;

    Lobby lobby;
    float nextBeat;
    bool hooked;

    // ---------------- sign in ----------------
    async Task Init()
    {
        if (UnityServices.State != ServicesInitializationState.Initialized)
            await UnityServices.InitializeAsync();
        if (!AuthenticationService.Instance.IsSignedIn)
            await AuthenticationService.Instance.SignInAnonymouslyAsync();
    }

    // ---------------- host ----------------
    // password: empty = none, otherwise 8-64 chars (Unity Lobby rule). isPrivate = hidden from the list, invite code only.
    public async Task<bool> CreateRoom(string roomName, string password, bool isPrivate)
    {
        if (Busy) return false;
        Busy = true; LastError = null;
        try
        {
            if (!string.IsNullOrEmpty(password) && (password.Length < MinPassword || password.Length > MaxPassword))
                throw new Exception("Password must be " + MinPassword + "-" + MaxPassword + " characters");

            var nm = NetworkManager.Singleton;
            if (!nm) throw new Exception("No NetworkManager in the scene");
            await Init();

            Allocation alloc = await RelayService.Instance.CreateAllocationAsync(MaxPlayers - 1);
            string joinCode = await RelayService.Instance.GetJoinCodeAsync(alloc.AllocationId);
            var ut = nm.GetComponent<UnityTransport>();
            nm.NetworkConfig.NetworkTransport = ut;          // practice may have swapped it
            ut.SetRelayServerData(new RelayServerData(alloc, ConnType));

            var opts = new CreateLobbyOptions
            {
                IsPrivate = isPrivate,
                Password = LobbyPw(password),
                Data = new Dictionary<string, DataObject>
                {
                    { RelayKey, new DataObject(DataObject.VisibilityOptions.Member, joinCode) },
                    { HostKey,  new DataObject(DataObject.VisibilityOptions.Public, PlayerProfile.PlayerName) },
                }
            };
            if (string.IsNullOrWhiteSpace(roomName)) roomName = PlayerProfile.PlayerName + "'s room";
            lobby = await LobbyService.Instance.CreateLobbyAsync(roomName, MaxPlayers, opts);
            IsHost = true;
            InMatch = false;
            nextBeat = Time.unscaledTime + HeartbeatEvery;

            Hook(nm);
            if (!nm.StartHost()) throw new Exception("StartHost failed");
            return true;
        }
        catch (Exception e)
        {
            LastError = Clean(e);
            Debug.LogWarning("CreateRoom: " + e);
            await Leave();
            return false;
        }
        finally { Busy = false; }
    }

    // ---------------- list ----------------
    // Only open, unlocked, public rooms come back (locked = full, so a full room leaves the list by itself).
    public async Task<List<Lobby>> ListRooms()
    {
        try
        {
            await Init();
            var q = new QueryLobbiesOptions
            {
                Count = 25,
                Filters = new List<QueryFilter>
                {
                    new QueryFilter(QueryFilter.FieldOptions.AvailableSlots, "0", QueryFilter.OpOptions.GT)
                },
                Order = new List<QueryOrder> { new QueryOrder(false, QueryOrder.FieldOptions.Created) }
            };
            var r = await LobbyService.Instance.QueryLobbiesAsync(q);
            return r.Results;
        }
        catch (Exception e)
        {
            LastError = Clean(e);
            return new List<Lobby>();
        }
    }

    public static string HostName(Lobby l)
    {
        return l != null && l.Data != null && l.Data.TryGetValue(HostKey, out var d) ? d.Value : "Someone";
    }

    // ---------------- join ----------------
    public Task<bool> JoinById(string lobbyId, string password)
    {
        return JoinInternal(() => LobbyService.Instance.JoinLobbyByIdAsync(lobbyId,
            new JoinLobbyByIdOptions { Password = LobbyPw(password) }));
    }

    public Task<bool> JoinByCode(string code, string password)
    {
        return JoinInternal(() => LobbyService.Instance.JoinLobbyByCodeAsync(code.Trim().ToUpperInvariant(),
            new JoinLobbyByCodeOptions { Password = LobbyPw(password) }));
    }

    async Task<bool> JoinInternal(Func<Task<Lobby>> join)
    {
        if (Busy) return false;
        Busy = true; LastError = null;
        try
        {
            var nm = NetworkManager.Singleton;
            if (!nm) throw new Exception("No NetworkManager in the scene");
            await Init();

            lobby = await join();
            IsHost = false;

            string relayCode = lobby.Data[RelayKey].Value;
            JoinAllocation ja = await RelayService.Instance.JoinAllocationAsync(relayCode);
            var ut = nm.GetComponent<UnityTransport>();
            nm.NetworkConfig.NetworkTransport = ut;
            ut.SetRelayServerData(new RelayServerData(ja, ConnType));

            Hook(nm);
            if (!nm.StartClient()) throw new Exception("StartClient failed");
            return true;
        }
        catch (Exception e)
        {
            LastError = Clean(e);
            Debug.LogWarning("Join: " + e);
            await Leave();
            return false;
        }
        finally { Busy = false; }
    }

    // ---------------- leave ----------------
    public async Task Leave()
    {
        var l = lobby; bool host = IsHost;
        lobby = null; IsHost = false; InMatch = false;

        try
        {
            if (l != null)
            {
                if (host) await LobbyService.Instance.DeleteLobbyAsync(l.Id);
                else await LobbyService.Instance.RemovePlayerAsync(l.Id, AuthenticationService.Instance.PlayerId);
            }
        }
        catch (Exception) { /* lobby may already be gone */ }

        var nm = NetworkManager.Singleton;
        if (nm)
        {
            Unhook(nm);
            if (nm.IsListening) nm.Shutdown();
            while (nm.ShutdownInProgress) await Task.Yield();   // finish before the next scene loads
        }
    }

    // ---------------- NGO callbacks ----------------
    void Hook(NetworkManager nm)
    {
        if (hooked) return;
        hooked = true;
        nm.NetworkConfig.ConnectionApproval = true;
        nm.ConnectionApprovalCallback = Approve;
        nm.OnClientConnectedCallback += OnConnected;
        nm.OnClientDisconnectCallback += OnDisconnect;
    }

    void Unhook(NetworkManager nm)
    {
        if (!hooked) return;
        hooked = false;
        nm.ConnectionApprovalCallback = null;
        nm.OnClientConnectedCallback -= OnConnected;
        nm.OnClientDisconnectCallback -= OnDisconnect;
    }

    // 2-player check. The host itself is always approved; the 3rd connection is rejected.
    void Approve(NetworkManager.ConnectionApprovalRequest req, NetworkManager.ConnectionApprovalResponse res)
    {
        var nm = NetworkManager.Singleton;
        bool isHostSelf = req.ClientNetworkId == NetworkManager.ServerClientId;
        res.CreatePlayerObject = false;                       // the match manager spawns players itself
        res.Approved = isHostSelf || nm.ConnectedClientsList.Count < MaxPlayers;
        if (!res.Approved) res.Reason = "Room full";
    }

    async void OnConnected(ulong id)
    {
        var nm = NetworkManager.Singleton;
        if (!nm || !nm.IsServer || lobby == null) return;
        if (nm.ConnectedClientsList.Count >= MaxPlayers)
            await SetLocked(true);                            // full: leaves the room list
    }

    async void OnDisconnect(ulong id)
    {
        var nm = NetworkManager.Singleton;
        if (!nm) return;

        if (nm.IsServer)
        {
            // opponent left before the match started: open the room again
            if (id != NetworkManager.ServerClientId && !InMatch && lobby != null) await SetLocked(false);
        }
        else
        {
            string reason = string.IsNullOrEmpty(nm.DisconnectReason) ? "Disconnected from host" : nm.DisconnectReason;
            Disconnected?.Invoke(reason);
        }
    }

    async Task SetLocked(bool locked)
    {
        try { lobby = await LobbyService.Instance.UpdateLobbyAsync(lobby.Id, new UpdateLobbyOptions { IsLocked = locked }); }
        catch (Exception e) { Debug.LogWarning("SetLocked: " + e.Message); }
    }

    // ---------------- heartbeat (host keeps the lobby alive) ----------------
    void Update()
    {
        if (!IsHost || lobby == null || Time.unscaledTime < nextBeat) return;
        nextBeat = Time.unscaledTime + HeartbeatEvery;
        Beat(lobby.Id);
    }

    async void Beat(string id)
    {
        try { await LobbyService.Instance.SendHeartbeatPingAsync(id); }
        catch (Exception e) { Debug.LogWarning("Heartbeat: " + e.Message); }
    }

    void OnApplicationQuit()
    {
        // best effort: free the room slot when the host closes the game
        if (IsHost && lobby != null) { try { _ = LobbyService.Instance.DeleteLobbyAsync(lobby.Id); } catch { } }
    }

    static string Clean(Exception e)
    {
        if (e is LobbyServiceException ls)
        {
            switch (ls.Reason)
            {
                case LobbyExceptionReason.IncorrectPassword: return "Wrong password";
                case LobbyExceptionReason.LobbyFull: return "Room is full";
                case LobbyExceptionReason.LobbyNotFound: return "Room not found";
                case LobbyExceptionReason.InvalidJoinCode: return "Invalid invite code";
                case LobbyExceptionReason.LobbyConflict: return "Room is locked";
                case LobbyExceptionReason.RateLimited: return "Too many requests, wait a moment";
            }
        }
        return e.Message;
    }
}