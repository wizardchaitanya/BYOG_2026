using System;
using System.Collections.Generic;
using System.Threading.Tasks;
using TMPro;
using Unity.Netcode;
using Unity.Services.Lobbies.Models;
using UnityEngine;
using UnityEngine.SceneManagement;
using UnityEngine.UI;
using Random = UnityEngine.Random;

// Room browser. One player creates a room (optional password / private), the other picks it from the list
// or types the invite code. When both are in, the host loads a random map for both.
// All buttons are hooked in code: you only drag references in the Inspector.
public class MPLobby : MonoBehaviour
{
    [Header("Scenes")]
    public string[] mapScenes = { "MP_Map1" };        // one is picked at random when the room fills
    public string menuSceneName = "MainMenu";

    [Header("Browse panel")]
    public GameObject browsePanel;
    public MPMapButton roomButtonPrefab;              // same prefab as before: name + status text + button
    public Transform roomButtonContainer;             // Layout Group
    public TMP_Text emptyText;                        // "No rooms yet" (optional)
    public Button openCreateButton;                   // "Create room"
    public Button refreshButton;                      // optional
    public float refreshInterval = 2f;
    public TMP_InputField codeInput;                  // invite code
    public Button joinCodeButton;

    [Header("Create panel")]
    public GameObject createPanel;
    public TMP_InputField roomNameInput;              // optional, defaults to "<name>'s room"
    public TMP_InputField createPasswordInput;        // empty = no password, otherwise 8-64 chars
    public Toggle privateToggle;                      // private = not in the list, invite code only
    public Button createButton;
    public Button createCancelButton;

    [Header("Password prompt (joining a locked room)")]
    public GameObject passwordPanel;
    public TMP_InputField joinPasswordInput;
    public Button joinPasswordConfirm;
    public Button joinPasswordCancel;

    [Header("Waiting panel (after creating / joining)")]
    public GameObject waitingPanel;
    public TMP_Text waitingText;
    public TMP_Text roomCodeText;                     // host sees the invite code here
    public Button copyCodeButton;                     // copies the invite code (host only)
    public Button cancelButton;                       // leaves the room

    [Header("Common")]
    public TMP_Text statusText;
    public Button backButton;                         // back to main menu

    enum View { Browse, Create, Password, Waiting }
    View view;

    RoomService rs;
    readonly Dictionary<string, MPMapButton> rows = new Dictionary<string, MPMapButton>();
    bool busy, polling, started;
    float nextPoll;
    string pendingId, pendingCode;                    // room waiting for a password

    void Start()
    {
        rs = RoomService.Instance;
        rs.Disconnected += OnDisconnected;

        Hook(openCreateButton, () => { AudioManager.UIClick(); Show(View.Create); });
        Hook(refreshButton, () => { AudioManager.UIClick(); nextPoll = 0f; });
        Hook(joinCodeButton, JoinByCode);
        Hook(createButton, CreateRoom);
        Hook(createCancelButton, () => { AudioManager.UIClick(); Show(View.Browse); });
        Hook(joinPasswordConfirm, ConfirmPassword);
        Hook(joinPasswordCancel, () => { AudioManager.UIClick(); Show(View.Browse); });
        Hook(copyCodeButton, CopyCode);
        Hook(cancelButton, Cancel);
        Hook(backButton, Back);

        if (codeInput) codeInput.characterLimit = 8;
        if (createPasswordInput) createPasswordInput.characterLimit = RoomService.MaxPassword;
        if (joinPasswordInput) joinPasswordInput.characterLimit = RoomService.MaxPassword;
        if (roomNameInput) roomNameInput.characterLimit = 24;

        // the scene can reload on the client when NGO syncs it with the host: restore the waiting view
        if (rs.InRoom)
        {
            Show(View.Waiting);
            SetWaiting();
            if (rs.IsHost) WatchForOpponent();
        }
        else
        {
            Show(View.Browse);
            Status("Pick a room or create one");
        }
    }

    void OnDestroy()
    {
        if (rs) rs.Disconnected -= OnDisconnected;
        var nm = NetworkManager.Singleton;
        if (nm && nm.SceneManager != null) nm.SceneManager.OnSynchronizeComplete -= OnClientSynced;
    }

    static void Hook(Button b, Action a) { if (b) b.onClick.AddListener(() => a()); }
    void Status(string s) { if (statusText) statusText.text = s; }

    void Show(View v)
    {
        view = v;
        if (browsePanel) browsePanel.SetActive(v == View.Browse);
        if (createPanel) createPanel.SetActive(v == View.Create);
        if (passwordPanel) passwordPanel.SetActive(v == View.Password);
        if (waitingPanel) waitingPanel.SetActive(v == View.Waiting);
        if (v == View.Browse) nextPoll = 0f;
        if (backButton) backButton.interactable = v == View.Browse;
    }

    void SetBusy(bool on)
    {
        busy = on;
        if (openCreateButton) openCreateButton.interactable = !on;
        if (joinCodeButton) joinCodeButton.interactable = !on;
        if (createButton) createButton.interactable = !on;
        if (joinPasswordConfirm) joinPasswordConfirm.interactable = !on;
        foreach (var r in rows.Values) if (r) r.SetInteractable(!on);
    }

    void SetWaiting()
    {
        if (copyCodeButton) copyCodeButton.gameObject.SetActive(rs.IsHost);
        if (rs.IsHost)
        {
            if (waitingText) waitingText.text = "Waiting for an opponent...";
            if (roomCodeText) roomCodeText.text = "Invite code: " + rs.RoomCode;
            Status("Room open");
        }
        else
        {
            if (waitingText) waitingText.text = "Connected. Waiting for the host...";
            if (roomCodeText) roomCodeText.text = "";
            Status("Joined " + rs.RoomName);
        }
    }

    // ---------------- room list ----------------
    void Update()
    {
        if (view != View.Browse || busy || polling || Time.unscaledTime < nextPoll) return;
        nextPoll = Time.unscaledTime + refreshInterval;
        Poll();
    }

    async void Poll()
    {
        polling = true;
        var list = await rs.ListRooms();
        polling = false;
        if (this == null || view != View.Browse) return;
        Rebuild(list);
    }

    void Rebuild(List<Lobby> list)
    {
        var seen = new HashSet<string>();
        foreach (var l in list)
        {
            seen.Add(l.Id);
            if (!rows.TryGetValue(l.Id, out var row) || !row)
            {
                row = Instantiate(roomButtonPrefab, roomButtonContainer);
                rows[l.Id] = row;
            }
            var lobby = l;
            row.Setup(l.Name, () => OnRoomClicked(lobby));
            row.SetStatus("Host: " + RoomService.HostName(l) + "   " + l.Players.Count + "/" + l.MaxPlayers
                          + (l.HasPassword ? "   [Password]" : ""));
            row.SetInteractable(!busy);
        }

        var stale = new List<string>();
        foreach (var kv in rows) if (!seen.Contains(kv.Key)) stale.Add(kv.Key);
        foreach (var id in stale)
        {
            if (rows[id]) Destroy(rows[id].gameObject);
            rows.Remove(id);
        }

        if (emptyText) emptyText.gameObject.SetActive(list.Count == 0);
    }

    // ---------------- create ----------------
    async void CreateRoom()
    {
        if (busy) return;
        AudioManager.UIClick();
        SetBusy(true);
        Status("Creating room...");
        string pw = createPasswordInput ? createPasswordInput.text : "";
        bool priv = privateToggle && privateToggle.isOn;
        string name = roomNameInput ? roomNameInput.text : "";

        bool ok = await rs.CreateRoom(name, pw, priv);
        SetBusy(false);
        if (this == null) return;

        if (ok)
        {
            started = false;
            Show(View.Waiting);
            SetWaiting();
            WatchForOpponent();
        }
        else Status(rs.LastError ?? "Could not create room");
    }

    // ---------------- join ----------------
    void OnRoomClicked(Lobby l)
    {
        if (busy) return;
        AudioManager.UIClick();
        if (l.HasPassword)
        {
            pendingId = l.Id; pendingCode = null;
            if (joinPasswordInput) joinPasswordInput.text = "";
            Show(View.Password);
        }
        else Join(() => rs.JoinById(l.Id, null));
    }

    void JoinByCode()
    {
        if (busy || !codeInput) return;
        string code = codeInput.text.Trim();
        if (code.Length == 0) { Status("Enter an invite code"); return; }
        AudioManager.UIClick();
        pendingId = null; pendingCode = code;
        Join(() => rs.JoinByCode(code, null), true);
    }

    void ConfirmPassword()
    {
        if (busy) return;
        AudioManager.UIClick();
        string pw = joinPasswordInput ? joinPasswordInput.text : "";
        string id = pendingId, code = pendingCode;
        if (!string.IsNullOrEmpty(id)) Join(() => rs.JoinById(id, pw));
        else if (!string.IsNullOrEmpty(code)) Join(() => rs.JoinByCode(code, pw));
    }

    async void Join(Func<Task<bool>> join, bool askPasswordOnFail = false)
    {
        SetBusy(true);
        Status("Joining...");
        bool ok = await join();
        SetBusy(false);
        if (this == null) return;

        if (ok)
        {
            Show(View.Waiting);
            SetWaiting();
            return;
        }

        // invite code of a room that has a password: ask for it
        if (askPasswordOnFail && rs.LastError == "Wrong password")
        {
            if (joinPasswordInput) joinPasswordInput.text = "";
            Show(View.Password);
            Status("This room needs a password");
            return;
        }

        Status(rs.LastError ?? "Could not join");
        Show(View.Browse);
    }

    // ---------------- host: start when the opponent has fully synced ----------------
    void WatchForOpponent()
    {
        var nm = NetworkManager.Singleton;
        if (!nm || nm.SceneManager == null) return;
        nm.SceneManager.OnSynchronizeComplete -= OnClientSynced;
        nm.SceneManager.OnSynchronizeComplete += OnClientSynced;
    }

    void OnClientSynced(ulong clientId)
    {
        var nm = NetworkManager.Singleton;
        if (!nm || !nm.IsServer || started) return;
        if (clientId == NetworkManager.ServerClientId) return;
        if (nm.ConnectedClientsList.Count < RoomService.MaxPlayers) return;

        started = true;
        rs.InMatch = true;                            // keep the room locked
        Status("Opponent found!");
        string map = mapScenes[Random.Range(0, mapScenes.Length)];
        nm.SceneManager.LoadScene(map, LoadSceneMode.Single);   // loads for both players
    }

    // ---------------- copy invite code ----------------
    void CopyCode()
    {
        if (string.IsNullOrEmpty(rs.RoomCode)) return;
        AudioManager.UIClick();
        GUIUtility.systemCopyBuffer = rs.RoomCode;
        Status("Invite code copied");
    }

    // ---------------- leave ----------------
    async void Cancel()
    {
        AudioManager.UIClick();
        SetBusy(true);
        var nm = NetworkManager.Singleton;
        if (nm && nm.SceneManager != null) nm.SceneManager.OnSynchronizeComplete -= OnClientSynced;
        await rs.Leave();
        started = false;
        SetBusy(false);
        if (this == null) return;
        Show(View.Browse);
        Status("Pick a room or create one");
    }

    async void Back()
    {
        if (view != View.Browse || busy) return;
        AudioManager.UIClick();
        await rs.Leave();
        SceneManager.LoadScene(menuSceneName);
    }

    // host is gone / connection dropped (client side)
    async void OnDisconnected(string reason)
    {
        await rs.Leave();
        if (this == null) return;
        started = false;
        SetBusy(false);
        Show(View.Browse);
        Status(reason);
    }
}