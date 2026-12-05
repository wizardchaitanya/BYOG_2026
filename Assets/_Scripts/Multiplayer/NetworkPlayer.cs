using System.Collections;
using System.Collections.Generic;
using TMPro;
using Unity.Collections;
using Unity.Netcode;
using Unity.Netcode.Components;
using UnityEngine;

// On the MPPlayer prefab. Needs: NetworkObject + NetworkTransform (Authority Mode = Owner; Pos X/Y, Rot Z, Scale X).
// Split-board mode: no live drawing. Finished strokes are sent to the opponent (hidden + frozen until the reveal),
// erased strokes are removed on the opponent's side, dynamic strokes are synced during the race.
// Pattern used for "owner -> opponent" messages: owner calls a *RelayRpc (to the host), the host forwards it with
// the real Rpc (to everyone except the owner). Works on every NGO 2.x version without permission settings.
[RequireComponent(typeof(NetworkObject))]
public class NetworkPlayer : NetworkBehaviour
{
    public static NetworkPlayer Local { get; private set; }

    public float respawnDelay = 1.5f;

    [Header("Sync")]
    public float stateSendInterval = 0.05f;     // dynamic stroke sync rate during the race (0.05 = 20/sec)
    const int MaxStateStrokes = 32;             // unreliable messages must stay under ~1.4 KB

    [Header("Name tag")]
    public TMP_FontAsset nameFont;
    public float nameSize = 3f;
    public float nameHeight = 0.35f;
    public Color localNameColor = new Color(0.6f, 1f, 0.6f);
    public Color opponentNameColor = Color.white;

    // synced values (the owner writes, everyone reads). character = -1 until the owner has set it.
    readonly NetworkVariable<int> character = new NetworkVariable<int>(-1,
        NetworkVariableReadPermission.Everyone, NetworkVariableWritePermission.Owner);
    readonly NetworkVariable<FixedString32Bytes> playerName = new NetworkVariable<FixedString32Bytes>(default,
        NetworkVariableReadPermission.Everyone, NetworkVariableWritePermission.Owner);
    readonly NetworkVariable<float> health = new NetworkVariable<float>(100f,
        NetworkVariableReadPermission.Everyone, NetworkVariableWritePermission.Owner);

    ChalkPlayer chalk;
    ChalkDrawer drawer;
    ChalkPlayerController controller;
    ChalkPlayerFX fx;
    CharacterApplier applier;
    ChalkBodyHealth body;
    NetworkTransform nt;
    Rigidbody2D rb;
    SpriteRenderer[] sprites;
    bool characterApplied;

    public ChalkDrawer Drawer => drawer;

    static double Now => NetworkManager.Singleton ? NetworkManager.Singleton.ServerTime.Time : Time.timeAsDouble;

    // strokes
    int nextStrokeId;
    readonly Dictionary<int, ChalkStroke> owned = new Dictionary<int, ChalkStroke>();         // my strokes (static + dynamic)
    readonly Dictionary<int, ChalkStroke> remoteStrokes = new Dictionary<int, ChalkStroke>(); // opponent's copies
    readonly List<int> goneBuf = new List<int>();
    readonly List<float> stateBuf = new List<float>();
    float nextState;

    // name tag
    TextMeshPro nameTag;
    Collider2D bodyCol;

    // ---------------- spawn / despawn (replaces OnPhotonInstantiate) ----------------
    public override void OnNetworkSpawn()
    {
        chalk = GetComponent<ChalkPlayer>();
        controller = GetComponent<ChalkPlayerController>();
        fx = GetComponent<ChalkPlayerFX>();
        rb = GetComponent<Rigidbody2D>();
        nt = GetComponent<NetworkTransform>();
        applier = GetComponent<CharacterApplier>();
        body = GetComponent<ChalkBodyHealth>();
        sprites = GetComponentsInChildren<SpriteRenderer>(true);

        // drawer on the player prefab, or the one sitting in the scene
        drawer = GetComponentInChildren<ChalkDrawer>();
        if (!drawer) drawer = FindObjectOfType<ChalkDrawer>();
        bool drawerOnPlayer = drawer && drawer.transform.IsChildOf(transform);

        character.OnValueChanged += OnCharacterChanged;
        playerName.OnValueChanged += OnNameChanged;

        if (IsOwner)
        {
            Local = this;
            chalk.regenEnabled = true;
            chalk.noChalkDeath = true;          // running out of chalk doesn't kill, it just stops you drawing
            chalk.Died += OnDied;
            if (drawer)
            {
                drawer.player = chalk;
                drawer.StrokeCreated += SendStroke;
            }
            else Debug.LogError("NetworkPlayer: no ChalkDrawer found", this);

            // my character / name: apply here, tell everyone through the NetworkVariables
            int c = PlayerProfile.CharacterIndex;
            ApplyCharacter(c);
            character.Value = c;
            playerName.Value = new FixedString32Bytes(PlayerProfile.PlayerName);
            health.Value = chalk.health;

            var m = MPMatchManager.Instance;
            if (m) m.RegisterLocalPlayer(this);
        }
        else
        {
            // opponent's copy: no input, no physics of its own, NetworkTransform moves it
            chalk.isRemote = true;
            chalk.enabled = false;
            controller.enabled = false;
            if (drawerOnPlayer) drawer.enabled = false;
            if (fx) fx.enabled = false;
            rb.bodyType = RigidbodyType2D.Kinematic;
            rb.interpolation = RigidbodyInterpolation2D.None;

            if (character.Value >= 0) ApplyCharacter(character.Value);   // value arrived with the spawn
            chalk.health = health.Value;
        }

        CreateNameTag();
    }

    public override void OnNetworkDespawn()
    {
        character.OnValueChanged -= OnCharacterChanged;
        playerName.OnValueChanged -= OnNameChanged;

        if (IsOwner)
        {
            if (chalk) chalk.Died -= OnDied;
            if (drawer) drawer.StrokeCreated -= SendStroke;
        }
        if (Local == this) Local = null;
        if (nameTag) Destroy(nameTag.gameObject);
    }

    public override void OnDestroy()
    {
        if (nameTag) Destroy(nameTag.gameObject);
        base.OnDestroy();
    }

    // apply the owner's character once (CharacterApplier scales the sprite, so never apply twice)
    void ApplyCharacter(int index)
    {
        if (characterApplied) return;
        characterApplied = true;
        if (applier) applier.Apply(index);
        if (body) body.Capture();
        sprites = GetComponentsInChildren<SpriteRenderer>(true);
    }

    void OnCharacterChanged(int oldValue, int newValue)
    {
        if (newValue >= 0) ApplyCharacter(newValue);
    }

    void OnNameChanged(FixedString32Bytes oldValue, FixedString32Bytes newValue)
    {
        if (nameTag) nameTag.text = NameFor(newValue.ToString());
    }

    static string NameFor(string n) { return string.IsNullOrEmpty(n) ? "Player" : n; }

    // ---------------- respawn / rematch ----------------
    void OnDied() { StartCoroutine(Respawn()); }

    IEnumerator Respawn()
    {
        controller.enabled = false;
        SetDeadState(true);
        DeadRelayRpc(true);

        float end = Time.time + respawnDelay;
        var m = MPMatchManager.Instance;
        while (Time.time < end)
        {
            if (m) m.ShowRespawn(end - Time.time, chalk.LastDeathReason);
            yield return null;
        }
        if (m) m.HideRespawn();

        MoveTo(m ? m.MySpawn : transform.position);
        SetDeadState(false);
        rb.velocity = Vector2.zero;
        chalk.Revive();
        controller.enabled = true;
        DeadRelayRpc(false);
    }

    // teleport without the opponent seeing the player slide across the map
    void MoveTo(Vector3 p)
    {
        rb.position = p;
        transform.position = p;
        if (nt && IsOwner && nt.CanCommitToTransform) nt.Teleport(p, transform.rotation, transform.localScale);
    }

    // dead = hidden and frozen (no falling, no collisions) until the timer ends
    void SetDeadState(bool dead)
    {
        if (sprites != null)
            foreach (var sr in sprites) if (sr) sr.enabled = !dead;
        if (nameTag) nameTag.gameObject.SetActive(!dead);
        rb.simulated = !dead;
        if (dead) rb.velocity = Vector2.zero;
    }

    [Rpc(SendTo.Server)]
    void DeadRelayRpc(bool dead) { DeadRpc(dead); }

    [Rpc(SendTo.NotOwner)]
    void DeadRpc(bool dead)
    {
        if (dead) SetDeadState(true);
        else StartCoroutine(ShowGhostLater());
    }

    // let NetworkTransform teleport the ghost to the spawn first, so it doesn't flash at the death spot
    IEnumerator ShowGhostLater()
    {
        yield return new WaitForSeconds(0.2f);
        SetDeadState(false);
    }

    public void ClearStrokeState()
    {
        owned.Clear();
        remoteStrokes.Clear();
    }

    public void ResetForRematch(Vector3 spawn)
    {
        StopAllCoroutines();                       // cancel a pending respawn
        SetDeadState(false);
        MoveTo(spawn);
        rb.velocity = Vector2.zero;
        chalk.Revive();
        controller.enabled = true;
    }

    // R key / reset button: back to the start, chalk is NOT refilled
    public void ResetToSpawn()
    {
        var m = MPMatchManager.Instance;
        if (!m || !chalk || !chalk.enabled) return;     // dead / respawning already
        MoveTo(m.MySpawn);
        rb.velocity = Vector2.zero;
    }

    // set chalk to a fraction of full (drawing-phase budget, or 1 = full at GO)
    public void SetChalk(float fraction)
    {
        if (chalk) chalk.health = chalk.maxHealth * Mathf.Clamp01(fraction);
    }

    // ---------------- strokes ----------------
    void SendStroke(Vector2[] pts, float life, bool dyn, Color c)
    {
        int id = ++nextStrokeId;
        if (drawer.LastStroke) owned[id] = drawer.LastStroke;

        var f = new float[pts.Length * 2];
        for (int i = 0; i < pts.Length; i++) { f[i * 2] = pts[i].x; f[i * 2 + 1] = pts[i].y; }
        StrokeRelayRpc(f, life, dyn, c.r, c.g, c.b, id, Now);
    }

    [Rpc(SendTo.Server)]
    void StrokeRelayRpc(float[] f, float life, bool dyn, float r, float g, float b, int id, double sentAt)
    {
        StrokeRpc(f, life, dyn, r, g, b, id, sentAt);
    }

    [Rpc(SendTo.NotOwner)]
    void StrokeRpc(float[] f, float life, bool dyn, float r, float g, float b, int id, double sentAt)
    {
        var pts = new Vector2[f.Length / 2];
        for (int i = 0; i < pts.Length; i++) pts[i] = new Vector2(f[i * 2], f[i * 2 + 1]);

        var s = drawer.SpawnStroke(pts, life, dyn, new Color(r, g, b, 1f));

        // drawing phase: opponent's strokes stay hidden and dynamic ones frozen until the reveal / GO
        var m = MPMatchManager.Instance;
        if (m)
        {
            s.SetFrozen(!m.Racing);
            s.SetPermanent(!m.Racing);          // drawing-phase strokes stay, race strokes dissolve like before
            if (!m.Revealed) s.SetVisible(false);
        }

        if (id > 0)
        {
            remoteStrokes[id] = s;
            if (dyn && s.Body) s.MarkReplica(Mathf.Clamp((float)(Now - sentAt), 0f, 0.5f));
        }
    }

    [Rpc(SendTo.Server)]
    void StrokeGoneRelayRpc(int id) { StrokeGoneRpc(id); }

    [Rpc(SendTo.NotOwner)]
    void StrokeGoneRpc(int id)
    {
        if (remoteStrokes.TryGetValue(id, out var s))
        {
            remoteStrokes.Remove(id);
            if (s) Destroy(s.gameObject);
        }
    }

    // race eraser: remove a race stroke, mine or the opponent's. For the opponent's, ask the owner to delete the original.
    public static void EraseRaceStroke(ChalkStroke s)
    {
        foreach (var np in FindObjectsOfType<NetworkPlayer>())
        {
            if (!np.IsSpawned) continue;

            foreach (var kv in np.owned)
                if (kv.Value == s)
                {
                    if (np.IsOwner) Destroy(s.gameObject);     // PruneOwned tells the opponent
                    return;
                }

            foreach (var kv in np.remoteStrokes)
                if (kv.Value == s)
                {
                    int id = kv.Key;
                    np.remoteStrokes.Remove(id);
                    np.EraseRequestRelayRpc(id);
                    Destroy(s.gameObject);
                    return;
                }
        }
    }

    // called by the OPPONENT (not the owner of this object), so ownership must not be required
    [Rpc(SendTo.Server, RequireOwnership = false)]
    void EraseRequestRelayRpc(int id) { EraseRequestRpc(id); }

    [Rpc(SendTo.Owner)]
    void EraseRequestRpc(int id)
    {
        if (owned.TryGetValue(id, out var s) && s && !s.IsPermanent) Destroy(s.gameObject);
    }

    // my stroke was erased / crushed -> tell the opponent to remove their copy
    void PruneOwned()
    {
        if (owned.Count == 0) return;
        goneBuf.Clear();
        foreach (var kv in owned) if (!kv.Value) goneBuf.Add(kv.Key);
        foreach (int id in goneBuf)
        {
            owned.Remove(id);
            StrokeGoneRelayRpc(id);
        }
    }

    // ---------------- per-frame sync (replaces OnPhotonSerializeView) ----------------
    static bool Dyn(ChalkStroke s) { return s && s.Body; }

    void Update()
    {
        if (!IsSpawned) return;

        if (IsOwner)
        {
            PruneOwned();
            if (Mathf.Abs(health.Value - chalk.health) > 0.25f) health.Value = chalk.health;
            SendStrokeState();
        }
        else if (chalk)
        {
            chalk.health = health.Value;       // ChalkBodyHealth smooths it
        }
    }

    // dynamic strokes are only synced during the race (before that they are frozen)
    void SendStrokeState()
    {
        var m = MPMatchManager.Instance;
        if (!m || !m.Racing || owned.Count == 0) return;
        if (Time.unscaledTime < nextState) return;
        nextState = Time.unscaledTime + stateSendInterval;

        stateBuf.Clear();
        int n = 0;
        foreach (var kv in owned)
        {
            var s = kv.Value;
            if (!Dyn(s)) continue;
            if (n++ >= MaxStateStrokes) break;
            Vector2 p = s.transform.position, v = s.Body.velocity;
            stateBuf.Add(kv.Key);
            stateBuf.Add(p.x); stateBuf.Add(p.y);
            stateBuf.Add(s.transform.eulerAngles.z);
            stateBuf.Add(s.Age01);
            stateBuf.Add(v.x); stateBuf.Add(v.y);
            stateBuf.Add(s.Body.angularVelocity);
        }
        if (stateBuf.Count == 0) return;
        StrokeStateRelayRpc(stateBuf.ToArray(), Now);
    }

    [Rpc(SendTo.Server, Delivery = RpcDelivery.Unreliable)]
    void StrokeStateRelayRpc(float[] d, double sentAt) { StrokeStateRpc(d, sentAt); }

    [Rpc(SendTo.NotOwner, Delivery = RpcDelivery.Unreliable)]
    void StrokeStateRpc(float[] d, double sentAt)
    {
        float lag = Mathf.Clamp((float)(Now - sentAt), 0f, 0.5f);
        for (int i = 0; i + 7 < d.Length; i += 8)
        {
            int id = (int)d[i];
            if (remoteStrokes.TryGetValue(id, out var s) && s)
                s.SetNetState(new Vector2(d[i + 1], d[i + 2]), d[i + 3], d[i + 4],
                              new Vector2(d[i + 5], d[i + 6]), d[i + 7], lag);
        }
    }

    // ---------------- name tag ----------------
    void CreateNameTag()
    {
        foreach (var c in GetComponentsInChildren<Collider2D>())
            if (!c.isTrigger) { bodyCol = c; break; }

        var go = new GameObject("NameTag");        // not parented, so the player's mirroring can't flip it
        nameTag = go.AddComponent<TextMeshPro>();
        if (nameFont) nameTag.font = nameFont;

        nameTag.text = NameFor(IsOwner ? PlayerProfile.PlayerName : playerName.Value.ToString());
        nameTag.fontSize = nameSize;
        nameTag.alignment = TextAlignmentOptions.Center;
        nameTag.enableWordWrapping = false;
        nameTag.color = IsOwner ? localNameColor : opponentNameColor;
        nameTag.outlineWidth = 0.2f;
        nameTag.outlineColor = new Color32(0, 0, 0, 255);
        nameTag.rectTransform.sizeDelta = new Vector2(8f, 1f);
        nameTag.sortingOrder = 20;
    }

    void LateUpdate()
    {
        if (!nameTag) return;
        float top = bodyCol ? bodyCol.bounds.max.y : transform.position.y + 1f;
        nameTag.transform.position = new Vector3(transform.position.x, top + nameHeight, 0f);
    }
}