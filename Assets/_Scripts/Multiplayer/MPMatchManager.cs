using System.Collections;
using System.Collections.Generic;
using TMPro;
using Unity.Netcode;
using UnityEngine;
using UnityEngine.Events;
using UnityEngine.SceneManagement;
using UnityEngine.UI;

public enum MPPhase { Waiting, Drawing, Reveal, Racing, Finished }
public enum DrawEndMode { Timer, Button }   // how the drawing phase ends: only one at a time

// Split-board match: Waiting -> Drawing (timer / both press Done) -> Reveal (fog lifts, 3-2-1) -> Racing -> Finished.
// Netcode for GameObjects. The HOST is the authority (decides when drawing ends, who won, rematch).
// Needs a NetworkObject on the same object (in-scene placed). Practice / pressing Play on the map = a 1-player host
// using SoloTransport (no network, works in WebGL).
public class MPMatchManager : NetworkBehaviour
{
    public static MPMatchManager Instance { get; private set; }
    public static bool CanPlay => Instance == null || Instance.Phase == MPPhase.Racing;                  // players can move
    public static bool DrawAllowed => Instance == null || Instance.Phase == MPPhase.Racing ||
        (Instance.Phase == MPPhase.Drawing && !Instance.iDone && (!Instance.UsesTimer || Instance.DrawTimeLeft > 0f));
    public static bool LocalPaused => Instance != null && Instance.paused;                               // local menu open: my input is off, the match keeps running

    public NetworkObject playerPrefab;                   // the MPPlayer prefab (must be in the NetworkManager's Network Prefabs list)
    public Transform[] spawnPoints;                      // both near the START point: [0] = host, [1] = client
    public string lobbySceneName = "MP_Lobby";
    public int countdownSeconds = 3;

    [Header("Practice (single player)")]
    public bool practiceMode;
    public string menuSceneName = "MainMenu";

    [Header("Drawing phase")]
    public DrawEndMode endMode = DrawEndMode.Timer;      // Timer: ends when time runs out. Button: ends when both players press Done.
    public float drawSeconds = 60f;                      // only used in Timer mode
    public float drawChalkLimit = 100f;                  // chalk available in the drawing phase (same units as ChalkDrawer cost: line length x Cost Per Unit). Erasing refunds it.
    public float flushDelay = 0.6f;                      // wait after drawing ends so last strokes arrive before the reveal

    [Header("Race")]
    public KeyCode resetKey = KeyCode.R;                 // back to the spawn point (also callable from a UI button: ResetMyPlayer)
    [Range(2f, 20f)] public float raceEraseCooldown = 3f; // seconds to wait before the eraser works again (race only)

    [Header("UI")]
    public TMP_Text countdownText;
    public GameObject resultPanel;
    public TMP_Text resultText;

    [Header("Pause (local only, the match keeps running)")]
    public GameObject pausePanel;         // Resume button -> Resume(), Leave button -> LeaveToLobby()

    [Header("Respawn UI")]
    public GameObject respawnPanel;
    public TMP_Text respawnText;

    [Header("Rematch")]
    public Button rematchButton;
    public TMP_Text rematchText;          // optional: "Waiting for opponent..."

    [Header("Hook your camera follow here (Transform = local player)")]
    public UnityEvent<Transform> onLocalPlayerSpawned;

    public MPPhase Phase { get; private set; } = MPPhase.Waiting;
    public event System.Action<MPPhase> PhaseChanged;

    // ---------- time ----------
    static double Now => NetworkManager.Singleton ? NetworkManager.Singleton.ServerTime.Time : Time.timeAsDouble;

    // ---------- drawing-phase chalk (tracked here, not on the player) ----------
    public float DrawChalkLeft { get; private set; }

    public bool TrySpendDrawChalk(float cost)
    {
        if (DrawChalkLeft < cost) return false;
        DrawChalkLeft -= cost;
        SyncChalkBar();
        return true;
    }

    public void RefundDrawChalk(float amount)
    {
        DrawChalkLeft = Mathf.Min(drawChalkLimit, DrawChalkLeft + amount);
        SyncChalkBar();
    }

    // the normal chalk bar shows the remaining drawing chalk as a fraction
    void SyncChalkBar()
    {
        if (NetworkPlayer.Local) NetworkPlayer.Local.SetChalk(drawChalkLimit > 0f ? DrawChalkLeft / drawChalkLimit : 0f);
    }

    // ---------- race eraser cooldown ----------
    float eraseReadyAt;
    public bool RaceEraseReady => Time.time >= eraseReadyAt;
    public float RaceEraseWait => Mathf.Max(0f, eraseReadyAt - Time.time);
    public void StartRaceEraseCooldown() { eraseReadyAt = Time.time + raceEraseCooldown; }

    public void ResetMyPlayer()
    {
        if (Phase != MPPhase.Racing || paused) return;
        if (NetworkPlayer.Local) NetworkPlayer.Local.ResetToSpawn();
    }

    public bool UsesTimer => endMode == DrawEndMode.Timer;
    public bool UsesButton => endMode == DrawEndMode.Button;
    public bool Racing => Phase == MPPhase.Racing;
    public bool Revealed { get; private set; }           // opponent's strokes are visible
    public bool IsLocalDone => iDone;
    public float DrawTimeLeft => Phase == MPPhase.Drawing ? Mathf.Max(0f, (float)(drawEndAt - Now)) : 0f;

    bool finished, begun, endSent, iDone, paused, leaving;
    double drawEndAt;
    readonly HashSet<ulong> doneVotes = new HashSet<ulong>();          // server only
    readonly HashSet<ulong> rematchVotes = new HashSet<ulong>();       // server only
    bool iVoted;

    // host = player 1 (left), client = player 2 (right)
    public int MyIndex => IsServer || !NetworkManager.Singleton ? 0 : 1;
    public Vector3 MySpawn => SpawnPos(NetworkManager.Singleton ? NetworkManager.Singleton.LocalClientId : 0);
    Vector3 SpawnPos(ulong clientId)
    {
        int i = clientId == NetworkManager.ServerClientId ? 0 : 1;
        return spawnPoints[Mathf.Clamp(i, 0, spawnPoints.Length - 1)].position;
    }

    bool Solo => NetworkManager.Singleton && NetworkManager.Singleton.NetworkConfig.NetworkTransport is SoloTransport;

    void Awake()
    {
        ChalkStroke.Multiplayer = true;
        Instance = this;
        if (resultPanel) resultPanel.SetActive(false);
        if (pausePanel) pausePanel.SetActive(false);
        if (countdownText) countdownText.text = "";
        HideRespawn();
    }

    public override void OnDestroy()
    {
        ChalkStroke.Multiplayer = false;
        if (Instance == this) Instance = null;
        base.OnDestroy();
    }

    // ---------- startup ----------
    void Start()
    {
        // pressed Play directly on the map, or practice mode: run as a 1-player host (no network)
        var nm = NetworkManager.Singleton;
        if (!nm) { Debug.LogError("MPMatchManager: no NetworkManager. Start from MainMenu, or add one to this scene for testing.", this); return; }
        if (!nm.IsListening) StartSolo(nm);
    }

    void StartSolo(NetworkManager nm)
    {
        var sp = nm.GetComponent<SoloTransport>();
        if (!sp) { Debug.LogError("Add a SoloTransport component to the NetworkManager object.", nm); return; }
        nm.NetworkConfig.NetworkTransport = sp;
        nm.NetworkConfig.ConnectionApproval = false;
        nm.StartHost();
    }

    public override void OnNetworkSpawn()
    {
        var nm = NetworkManager.Singleton;
        nm.OnClientDisconnectCallback += OnPeerGone;

        if (MPBoard.Instance)
        {
            MPBoard.Instance.Configure(MyIndex);
            MPBoard.Instance.SetDrawingView(true);
        }

        if (!IsServer) return;

        if (Solo) StartCoroutine(BeginSoon());                          // no scene sync event in solo
        else nm.SceneManager.OnLoadEventCompleted += OnLoadCompleted;   // wait until BOTH players loaded the map
    }

    public override void OnNetworkDespawn()
    {
        var nm = NetworkManager.Singleton;
        if (nm)
        {
            nm.OnClientDisconnectCallback -= OnPeerGone;
            if (nm.SceneManager != null) nm.SceneManager.OnLoadEventCompleted -= OnLoadCompleted;
        }
    }

    IEnumerator BeginSoon()
    {
        yield return null;       // let in-scene objects finish spawning
        yield return null;
        BeginMatch();
    }

    void OnLoadCompleted(string scene, LoadSceneMode mode, List<ulong> completed, List<ulong> timedOut)
    {
        if (scene != gameObject.scene.name) return;
        BeginMatch();
    }

    // SERVER: spawn both players, then start the drawing phase
    void BeginMatch()
    {
        if (begun) return;
        begun = true;

        var nm = NetworkManager.Singleton;
        foreach (ulong id in nm.ConnectedClientsIds)
        {
            if (nm.ConnectedClients[id].PlayerObject != null) continue;
            var p = Instantiate(playerPrefab, SpawnPos(id), Quaternion.identity);
            p.SpawnAsPlayerObject(id, true);
        }
        BeginDrawingRpc(Now + drawSeconds);
    }

    // called by NetworkPlayer when the LOCAL player's object spawns
    public void RegisterLocalPlayer(NetworkPlayer np)
    {
        var ui = FindObjectOfType<ChalkHealthUI>();
        if (ui) ui.player = np.GetComponent<ChalkPlayer>();
        onLocalPlayerSpawned?.Invoke(np.transform);
    }

    void SetPhase(MPPhase p)
    {
        Phase = p;
        PhaseChanged?.Invoke(p);
    }

    // ---------- drawing phase ----------
    [Rpc(SendTo.Everyone)]
    void BeginDrawingRpc(double endAt)
    {
        drawEndAt = endAt;
        Revealed = false;
        iDone = false;
        endSent = false;
        doneVotes.Clear();
        if (countdownText) countdownText.text = "";
        if (MPBoard.Instance) MPBoard.Instance.SetDrawingView(true);
        DrawChalkLeft = drawChalkLimit;
        SyncChalkBar();
        SetPhase(MPPhase.Drawing);
    }

    // Done button (toggle: press again to take it back)
    public void RequestDone()
    {
        if (Phase != MPPhase.Drawing || !UsesButton) return;
        AudioManager.UIClick();
        iDone = !iDone;
        DoneRpc(iDone);
    }

    [Rpc(SendTo.Server, RequireOwnership = false)]
    void DoneRpc(bool done, RpcParams rpcParams = default)
    {
        ulong who = rpcParams.Receive.SenderClientId;
        if (done) doneVotes.Add(who); else doneVotes.Remove(who);
    }

    // ---------- local pause ----------
    public void Pause()
    {
        if (paused || Phase == MPPhase.Finished) return;
        AudioManager.UIClick();
        SetPaused(true);
    }

    public void Resume()
    {
        if (!paused) return;
        AudioManager.UIClick();
        SetPaused(false);
    }

    void SetPaused(bool on)
    {
        paused = on;
        if (pausePanel) pausePanel.SetActive(on);
    }

    void Update()
    {
        if (Input.GetKeyDown(KeyCode.Escape) || Input.GetKeyDown(KeyCode.P))
        {
            if (paused) Resume(); else Pause();
        }
        if (Input.GetKeyDown(resetKey)) ResetMyPlayer();

        // host decides when drawing ends: timer ran out, or everyone pressed Done
        if (Phase != MPPhase.Drawing || endSent || !IsSpawned || !IsServer) return;
        bool timeUp = UsesTimer && Now >= drawEndAt;
        bool allDone = UsesButton && doneVotes.Count >= NetworkManager.Singleton.ConnectedClientsList.Count;
        if (timeUp || allDone)
        {
            endSent = true;
            EndDrawingRpc(Now + flushDelay);
        }
    }

    [Rpc(SendTo.Everyone)]
    void EndDrawingRpc(double revealAt)
    {
        if (Phase != MPPhase.Drawing) return;
        SetPhase(MPPhase.Reveal);                 // drawing is locked from here (DrawAllowed = false)
        StartCoroutine(RevealThenRace(revealAt));
    }

    IEnumerator RevealThenRace(double revealAt)
    {
        while (Now < revealAt) yield return null;

        Revealed = true;
        if (MPBoard.Instance) MPBoard.Instance.SetDrawingView(false);
        foreach (var s in FindObjectsOfType<ChalkStroke>()) s.SetVisible(true);

        double goAt = revealAt + countdownSeconds;
        while (Now < goAt)
        {
            if (countdownText) countdownText.text = Mathf.CeilToInt((float)(goAt - Now)).ToString();
            yield return null;
        }

        SetPhase(MPPhase.Racing);
        if (NetworkPlayer.Local) NetworkPlayer.Local.SetChalk(1f);      // full chalk for the race
        eraseReadyAt = 0f;
        foreach (var s in FindObjectsOfType<ChalkStroke>()) s.SetFrozen(false);   // dynamic strokes start moving
        if (countdownText) countdownText.text = "GO!";
        yield return new WaitForSeconds(0.8f);
        if (countdownText) countdownText.text = "";
    }

    // ---- finish ----
    public void ReachedGoal()
    {
        if (Phase != MPPhase.Racing || finished) return;
        GoalRpc();
    }

    [Rpc(SendTo.Server, RequireOwnership = false)]
    void GoalRpc(RpcParams rpcParams = default)   // runs on the host only: first arrival wins
    {
        if (finished) return;
        finished = true;
        ResultRpc(rpcParams.Receive.SenderClientId);
    }

    [Rpc(SendTo.Everyone)]
    void ResultRpc(ulong winner)
    {
        finished = true;
        SetPhase(MPPhase.Finished);
        ShowResult(winner == NetworkManager.Singleton.LocalClientId ? "YOU WIN!" : "YOU LOSE");
    }

    // the other player left (host side), or the host is gone (client side)
    void OnPeerGone(ulong clientId)
    {
        if (leaving || Solo) return;
        if (rematchButton) rematchButton.gameObject.SetActive(false);   // no one to rematch with
        if (finished)
        {
            if (rematchText) rematchText.text = "Opponent left";
            return;
        }
        finished = true;
        StopAllCoroutines();
        SetPhase(MPPhase.Finished);
        if (countdownText) countdownText.text = "";
        ShowResult("Opponent left - you win!");
        if (rematchButton) rematchButton.gameObject.SetActive(false);
    }

    void ShowResult(string msg)
    {
        SetPaused(false);
        HideRespawn();
        if (MPBoard.Instance) MPBoard.Instance.SetDrawingView(false);
        if (resultText) resultText.text = msg;
        if (resultPanel) resultPanel.SetActive(true);
        if (rematchButton) { rematchButton.gameObject.SetActive(true); rematchButton.interactable = true; }
        if (rematchText) rematchText.text = "";
    }

    // button hook
    public async void LeaveToLobby()
    {
        if (leaving) return;
        leaving = true;
        AudioManager.UIClick();
        await RoomService.Instance.Leave();       // deletes the room, shuts down NGO
        SceneManager.LoadScene(practiceMode ? menuSceneName : lobbySceneName);
    }

    // Rematch button OnClick
    public void RequestRematch()
    {
        if (!finished || iVoted) return;
        AudioManager.UIClick();
        iVoted = true;
        if (rematchButton) rematchButton.interactable = false;
        RematchVoteRpc();
    }

    [Rpc(SendTo.Server, RequireOwnership = false)]
    void RematchVoteRpc(RpcParams rpcParams = default)
    {
        rematchVotes.Add(rpcParams.Receive.SenderClientId);
        RematchVoteStateRpc(rpcParams.Receive.SenderClientId);
        if (rematchVotes.Count >= NetworkManager.Singleton.ConnectedClientsList.Count)
            RematchGoRpc();
    }

    [Rpc(SendTo.Everyone)]
    void RematchVoteStateRpc(ulong voter)
    {
        if (rematchText)
            rematchText.text = voter == NetworkManager.Singleton.LocalClientId ? "Waiting for opponent..." : "Opponent wants a rematch";
    }

    [Rpc(SendTo.Everyone)]
    void RematchGoRpc()
    {
        HideRespawn();
        StopAllCoroutines();
        rematchVotes.Clear();
        iVoted = false;
        finished = false;

        if (resultPanel) resultPanel.SetActive(false);
        if (rematchText) rematchText.text = "";
        if (countdownText) { countdownText.gameObject.SetActive(true); countdownText.text = ""; }

        // wipe the old strokes on this client (each client holds its own copies)
        foreach (var s in FindObjectsOfType<ChalkStroke>()) Destroy(s.gameObject);
        foreach (var np in FindObjectsOfType<NetworkPlayer>()) np.ClearStrokeState();

        // put my player back at the start with full chalk
        if (NetworkPlayer.Local) NetworkPlayer.Local.ResetForRematch(MySpawn);

        // host starts a fresh drawing phase (RPCs are ordered, so this arrives after the reset)
        if (IsServer) BeginDrawingRpc(Now + drawSeconds);
    }

    public void ShowRespawn(float remaining, string reason)
    {
        if (finished) { HideRespawn(); return; }
        if (respawnPanel && !respawnPanel.activeSelf) respawnPanel.SetActive(true);
        if (respawnText) respawnText.text = reason + "\nRespawning in " + Mathf.CeilToInt(remaining);
    }

    public void HideRespawn() { if (respawnPanel) respawnPanel.SetActive(false); }
}