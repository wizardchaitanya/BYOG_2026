using System;
using Unity.Netcode;
using UnityEngine;

// Fake transport for 1-player mode (practice, or pressing Play on a map). Sends nothing, opens no sockets,
// so it works everywhere including WebGL. Add it to the same object as the NetworkManager.
public class SoloTransport : NetworkTransport
{
    public override ulong ServerClientId => 0;
    public override bool IsSupported => true;

    public override void Initialize(NetworkManager networkManager = null) { }
    public override bool StartServer() => true;
    public override bool StartClient() => true;
    public override void Send(ulong clientId, ArraySegment<byte> payload, NetworkDelivery delivery) { }

    public override NetworkEvent PollEvent(out ulong clientId, out ArraySegment<byte> payload, out float receiveTime)
    {
        clientId = 0;
        payload = default;
        receiveTime = Time.realtimeSinceStartup;
        return NetworkEvent.Nothing;
    }

    public override void DisconnectRemoteClient(ulong clientId) { }
    public override void DisconnectLocalClient() { }
    public override ulong GetCurrentRtt(ulong clientId) => 0;
    public override void Shutdown() { }
}
