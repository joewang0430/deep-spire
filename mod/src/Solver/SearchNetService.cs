using System;
using MegaCrit.Sts2.Core.Entities.Multiplayer;
using MegaCrit.Sts2.Core.Multiplayer;
using MegaCrit.Sts2.Core.Multiplayer.Game;
using MegaCrit.Sts2.Core.Multiplayer.Quality;
using MegaCrit.Sts2.Core.Multiplayer.Serialization;
using MegaCrit.Sts2.Core.Platform;

namespace DeepSpire.Solver;

/// The game asks its "net service" which kind of game is running; the rules take a slightly different path for each kind.
/// A fight rebuilt from a recording runs as kind "replay": a requested move is not executed and card choices are only
/// taken from the recording. During a search the rules objects are pointed at this service instead, which answers
/// "single-player" and otherwise does nothing, like the game's own single-player service. It keeps the player id of
/// the service it stands in for (the game's own single-player service always has id 1; a recording has another id).
public sealed class SearchNetService : INetGameService
{
    public SearchNetService(INetGameService standsInFor)
    {
        NetId = standsInFor.NetId;
        LocalVersion = standsInFor.LocalVersion;
    }

    public ulong NetId { get; }
    public bool IsConnected => true;
    public bool IsGameLoading => false;
    public NetGameType Type => NetGameType.Singleplayer;
    public PlatformType Platform => PlatformType.None;
    public PeerVersionInfo LocalVersion { get; }

#pragma warning disable CS0067   // required by the interface, never raised
    public event Action<NetErrorInfo>? Disconnected;
#pragma warning restore CS0067

    public void SendMessage<T>(T message, ulong playerId) where T : INetMessage { }
    public void SendMessage<T>(T message) where T : INetMessage { }
    public void RegisterMessageHandler<T>(MessageHandlerDelegate<T> handler) where T : INetMessage { }
    public void UnregisterMessageHandler<T>(MessageHandlerDelegate<T> handler) where T : INetMessage { }
    public void Update() { }
    public void Disconnect(NetError reason, bool now = false) { }
    public ConnectionStats? GetStatsForPeer(ulong peerId) => null;
    public void SetGameLoading(bool isLoading) { }
    public void SetBufferMessages(bool bufferMessages) { }
    public string? GetRawLobbyIdentifier() => null;
}
