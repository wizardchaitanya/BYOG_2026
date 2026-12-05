using Unity.Netcode.Components;

// NetworkTransform where the OWNER (the player who controls the object) moves it, not the host.
// Use this on the MPPlayer prefab instead of NetworkTransform.
public class ClientNetworkTransform : NetworkTransform
{
    protected override bool OnIsServerAuthoritative() => false;
}
