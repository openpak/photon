using System;
using System.Collections;
using System.Linq;
using OpenPak.Photon;
using OpenPak.Server.Core;
using OpenPak.Server.Data;

namespace OpenPak.Server.LoadBalancing;

/// <summary>Per-peer in-room state stashed on PeerConnection.Tag once a peer joins a room.
/// <paramref name="RoomKey"/> is the room's registry key (<see cref="RoomRegistry.KeyFor"/>): every
/// registry, session, plugin and Fusion lookup goes by it.</summary>
public sealed record PeerRoomState(string RoomKey, int Actor)
{
    /// <summary>The room's public name, for logs and anything else shown to people.</summary>
    public string RoomName => RoomRegistry.PublicName(RoomKey);

    /// <summary>Set once we've answered a Fusion Join Request with a Confirmation, cleared once the
    /// matching Start has been sent. A real Photon Cloud server sends Start only after the client's
    /// own NetworkConfigSync arrives (confirmed via a live capture) — sending it immediately after
    /// Confirmation instead raced the client into an immediate abort against our near-zero-latency
    /// local server. See GameServerHandler.HandleRaiseEvent.</summary>
    public FusionProtocol.JoinMessage? PendingFusionJoin { get; set; }

    /// <summary>How many raised events were logged for this peer (only the first few are, to see what a client sends).</summary>
    public int RaisedLogged { get; set; }

    /// <summary>The Fusion topology the client asked for in its JoinGame (parameter 213): "Shared"
    /// or "ClientServer". Outbound asks for Shared, where the authoritative simulation belongs to the
    /// cloud plugin and we host it (see Fusion.FusionSharedHost). Moving Out 2 asks for
    /// **ClientServer**, where the host *client* owns the simulation and the server is a plain relay —
    /// hosting a Shared simulation for one of those, and answering it as actor 0, makes the client
    /// drop the session after a few seconds. Null means the client did not say, and everything then
    /// keeps the Shared behaviour this server was built around.</summary>
    public string? FusionTopology { get; set; }

    /// <summary>True when this peer explicitly asked for ClientServer.</summary>
    public bool IsClientServerTopology => string.Equals(FusionTopology, "ClientServer", StringComparison.Ordinal);

    /// <summary>Fusion sends its relay Connect more than once over distinct unsequenced ENet groups.
    /// Accept each logical UniqueId once; the reliable Accepted event itself handles packet loss.</summary>
    public HashSet<string> AcceptedFusionRelayIds { get; } = new(StringComparer.Ordinal);

    /// <summary>The peer's Fusion protocol/serialization version, captured from its Join and kept for the
    /// life of the session so the server can address later protocol-package messages (e.g. PlayerRefMapping)
    /// to it. Null until the Join is seen.</summary>
    public FusionProtocol.JoinMessage? FusionVersion { get; set; }

    /// <summary>Set once this peer's Fusion Start has been sent (it is now fully in the shared session and
    /// can receive PlayerRefMapping for the other players).</summary>
    public bool FusionStarted { get; set; }

    /// <summary>
    /// Actors this peer still has to be told about, held back until its Fusion runner exists.
    /// The client's <c>HandleStartMessage</c> awaits <c>NetworkRunner.Initialize</c> — which is what
    /// creates the simulation — and its <c>HandlePlayerRefMapping</c> calls
    /// <c>_runner._simulation.RegisterUniqueIdPlayerMapping(...)</c> with no null guard. A mapping that
    /// arrives inside that window (measured on Moving Out 2: 850 ms, and our mapping landed 1 ms after
    /// Start) dereferences a null simulation and the client tears the session down. Flushed on the first
    /// Fusion packet the peer sends after its Start, which proves the runner is up.
    /// </summary>
    public List<int> PendingFusionMappings { get; } = new();
}

/// <summary>
/// Photon Game Server role: re-authenticates via token, enters the actual room (CreateGame/JoinGame),
/// assigns an actor number, and raises the Join event (255) — the in-room milestone.
/// </summary>
public sealed class GameServerHandler : IOperationHandler, IInitTokenHandler
{
    // Local aliases for the Photon codes this role uses; values come from PhotonCodes (single source of truth).
    private const byte OpAuthenticate = PhotonCodes.Op.Authenticate, OpCreateGame = PhotonCodes.Op.CreateGame, OpJoinGame = PhotonCodes.Op.JoinGame;
    private const byte OpRaiseEvent = PhotonCodes.Op.RaiseEvent, OpSetProperties = PhotonCodes.Op.SetProperties,
                       OpLeave = PhotonCodes.Op.Leave;
    private const byte PEventCode = PhotonCodes.Param.Code, PData = PhotonCodes.Param.Data;  // RaiseEvent: event code + data
    private const byte EvJoin = PhotonCodes.Event.Join;
    private const byte EvLeave = PhotonCodes.Event.Leave;
    private const byte EvPropertiesChanged = PhotonCodes.Event.PropertiesChanged;
    private const byte PRoomName = PhotonCodes.Param.RoomName, PSecret = PhotonCodes.Param.Secret,
                       PActorNr = PhotonCodes.Param.ActorNr, PActorList = PhotonCodes.Param.ActorList,
                       PGameProperties = PhotonCodes.Param.GameProperties, PActorProperties = PhotonCodes.Param.PlayerProperties,
                       PProperties = PhotonCodes.Param.Properties;
    private const byte PBroadcast = PhotonCodes.Param.Broadcast;
    private const byte PTargetActorNr = PhotonCodes.Param.TargetActorNr;  // EvPropertiesChanged: whose properties changed
    private const byte PLeaveMasterClientId = PhotonCodes.Param.MasterClientId;
    private const byte PFusionTopology = 213;  // JoinGame: "Shared" or "ClientServer", Fusion's own key
    private const byte RoomMasterClientId = PhotonCodes.RoomProperty.MasterClientId;
    private const byte RoomIsOpen = PhotonCodes.RoomProperty.IsOpen;
    private const short ErrorOperationDenied = -3; // Photon ErrorCode.OperationNotAllowedInCurrentState
    private const short ErrorGameClosed = 32764;   // Photon ErrorCode.GameClosed
    private const short ErrorGameFull = 32765;     // Photon ErrorCode.GameFull

    private static bool IsReservedRoomPropertyKey(object? key)
        => key is byte b && b >= PhotonCodes.RoomProperty.EmptyRoomTtl;

    private readonly TokenKeys _keys;
    private readonly RoomRegistry _registry;
    private readonly bool _allowAnonymousLan;
    private readonly AccountService? _accounts;
    private readonly RealmService? _realms;
    private readonly MotdService? _motd;
    private readonly ChatCommandHandler _chat;
    private readonly OperationRouter _router;
    private readonly IRoomLifecycleListener? _lifecycle;
    private readonly bool _trustLanAdmin;
    private readonly Action<PeerConnection, string>? _roomCreated;
    private readonly Action<PeerConnection, string>? _roomLeft;
    /// <summary>Region node: a room's membership changed, report it home. The peer is the creator on
    /// the first join (so home can publish presence), or the departing host when leaving (so home can
    /// clear presence), null otherwise.</summary>
    private readonly Action<Room, PeerConnection?>? _roomChanged;
    private readonly IFusionSessionHost? _fusion;
    private readonly Quantum.QuantumHost? _quantum;
    private readonly Quantum.StumbleLobbyHost? _stumble;
    private readonly System.Diagnostics.Stopwatch _stumbleClock = System.Diagnostics.Stopwatch.StartNew();
    private readonly HashSet<string> _quantumAppIds;

    /// <param name="allowAnonymousLan">
    /// When true, tokenless auth (LAN mode) is accepted from loopback/private-range peers only.
    /// Defaults to false (secure): a valid token from the Master/Name Server is required.
    /// </param>
    /// <param name="accounts">Account store for ban enforcement on the resolved SteamID (optional in tests).</param>
    /// <param name="realms">Realm definitions whose ruleset is applied on join (optional in tests).</param>
    /// <param name="motd">Message of the Day service; when provided the resolved MOTD is stamped as a room property.</param>
    /// <param name="lifecycle">Optional sink fired on actor join/leave (the plugin manager); null = no plugins.</param>
    /// <param name="chatCommands">Commands runnable from in-game chat (the "/command" surface). Each command's
    /// MinLevel gates it against the caller's VERIFIED level; null → only built-in /motd works.</param>
    public GameServerHandler(string secret, RoomRegistry registry, bool allowAnonymousLan = false,
                             AccountService? accounts = null, RealmService? realms = null, MotdService? motd = null,
                             IRoomLifecycleListener? lifecycle = null, CommandRegistry? chatCommands = null,
                             bool trustLanAdmin = false, Action<PeerConnection, string>? roomCreated = null,
                             IFusionSessionHost? fusion = null, Action<Room, PeerConnection?>? roomChanged = null,
                             TokenKeys? keys = null, Quantum.QuantumHost? quantum = null,
                             IEnumerable<string>? quantumAppIds = null, Quantum.StumbleLobbyHost? stumble = null,
                             Action<PeerConnection, string>? roomLeft = null)
    {
        _quantum = quantum;
        _stumble = stumble;
        _quantumAppIds = new HashSet<string>(quantumAppIds ?? Array.Empty<string>(), StringComparer.OrdinalIgnoreCase);
        _roomChanged = roomChanged;
        _fusion = fusion;
        // A region node is given home's public key only (verify, never mint); home and tests derive the
        // key from the shared secret when no explicit key is configured.
        _keys = keys ?? TokenKeys.FromSecret(secret);
        _registry = registry;
        _realms = realms;
        _allowAnonymousLan = allowAnonymousLan;
        _trustLanAdmin = trustLanAdmin;
        _roomCreated = roomCreated;
        _roomLeft = roomLeft;
        _accounts = accounts;
        _motd = motd;
        _lifecycle = lifecycle;
        _chat = new ChatCommandHandler(realms, motd, chatCommands);

        // OpRaiseEvent/OpSetProperties also still guard on PeerRoomState (peer.Tag) internally, so the
        // InRoom requirement here is detection-only telemetry, not the sole gate.
        _router = new OperationRouter("GameServer")
            .On(OpAuthenticate, HandleAuthenticate)
            .On(OpCreateGame, HandleEnterRoom, SessionStatus.Authenticated)
            .On(OpJoinGame, HandleEnterRoom, SessionStatus.Authenticated)
            .On(OpLeave, HandleLeave, SessionStatus.InRoom)
            .On(OpSetProperties, HandleSetProperties, SessionStatus.InRoom)
            .On(OpRaiseEvent, HandleRaiseEvent, SessionStatus.InRoom);
    }

    /// <summary>True while any Stumble lobby needs ticking.</summary>
    public bool HasActiveStumble => _stumble is { HasLobbies: true };

    /// <summary>Advance the Stumble lobbies (rounds, LOAD, START); on the game listener loop.</summary>
    public void TickStumble() => _stumble?.Tick(_stumbleClock.Elapsed.TotalSeconds);

    public void OnConnect(PeerConnection peer) { }

    public void OnDisconnect(PeerConnection peer)
    {
        LeaveRoom(peer);
    }

    private void HandleLeave(PeerConnection peer, OperationRequest request)
    {
        LeaveRoom(peer);
        peer.Status = SessionStatus.Authenticated;
        peer.SendResponse(new OperationResponse(request.OperationCode, 0, null, new()));
    }

    private void LeaveRoom(PeerConnection peer)
    {
        if (peer.Tag is not PeerRoomState state) return;
        peer.Tag = null; // make a later eNet disconnect idempotent
        var session = _registry.Session(state.RoomKey);
        // Notify remaining actors that this actor left (event 254, ActorNr = leaver). The master is the
        // lowest actor (RoomMasterClientId), so when it leaves the event also names the next one, as
        // Photon's does — a Fusion Shared client takes IsSharedModeMasterClient from exactly that.
        var leave = new EventData(EvLeave, new() { { PActorNr, state.Actor } });
        var remaining = session.Actors().Where(a => a != state.Actor).ToArray();
        if (remaining.Length > 0 && state.Actor < remaining.Min()) leave.Parameters[PLeaveMasterClientId] = remaining.Min();
        session.RelayFrom(state.Actor, leave);
        session.Leave(state.Actor);
        if (state.IsClientServerTopology)
        {
            if (remaining.Length == 0)
            {
                session.FusionHostActor = 0;
                session.FusionTopology = null;
            }
            else if (state.Actor == session.FusionHostActor)
            {
                session.FusionHostActor = remaining.Min();
            }
        }
        var left = _registry.Find(state.RoomKey);
        left?.RemoveActor(state.Actor);
        if (state.Actor == 1) _roomLeft?.Invoke(peer, state.RoomName);
        if (left is not null) _roomChanged?.Invoke(left, state.Actor == 1 ? peer : null);
        _fusion?.PlayerLeft(state.RoomKey, state.Actor);
        _quantum?.PlayerLeft(state.RoomKey, state.Actor);
        _stumble?.Left(state.RoomKey, state.Actor);
        _lifecycle?.OnLeft(state.RoomKey, state.Actor, session);   // plugins free per-actor state (e.g. team slot)
        if (left is not null && _realms?.Get(state.RoomName) is null && session.Count == 0)
            _registry.RemoveIfEmpty(state.RoomKey);
    }

    public void OnOperationRequest(PeerConnection peer, OperationRequest request) => _router.Dispatch(peer, request);

    private void HandleAuthenticate(PeerConnection peer, OperationRequest request)
    {
        var response = Authenticate(request, _allowAnonymousLan && TrustedNetwork.IsLanOrLoopback(peer.Remote), peer);
        if (response.ReturnCode == 0) peer.Status = SessionStatus.Authenticated;
        peer.SendResponse(response);
    }

    private void HandleEnterRoom(PeerConnection peer, OperationRequest request)
    {
        // Reject a second join from a peer already in a room — otherwise it would orphan its previous
        // actor (still in the room's membership) while overwriting peer.Tag with the new one.
        if (peer.Tag is PeerRoomState already)
        {
            var requestedRoom = request.Parameters.TryGetValue(PRoomName, out var requested)
                ? requested as string : null;
            if (requestedRoom == already.RoomName && _registry.Find(already.RoomKey) is { } existingRoom)
            {
                // Fusion may repeat its create-if-missing JoinGame before processing the first
                // response. Treat the same peer entering the same room as an idempotent retry.
                var gameProperties = new Dictionary<object, object>(existingRoom.GameProperties)
                {
                    [RoomMasterClientId] = existingRoom.ActorNumbers.Min(),
                };
                peer.SendResponse(new OperationResponse(request.OperationCode, 0, null, new()
                {
                    { PActorNr, already.Actor },
                    { PGameProperties, gameProperties },
                    { PActorProperties, existingRoom.AllActorProperties() },
                }));
                Log.Debug("GameServer", $"{peer.PeerTag} repeated join for {Redact.Room(already.RoomName)} actor={already.Actor}");
                return;
            }
            Log.Warn("GameServer", $"{peer.PeerTag} tried to join while already in {Redact.Room(already.RoomName)} -> rc=-7");
            peer.SendResponse(new OperationResponse(request.OperationCode, -7, "Already in a room", new()));
            return;
        }

        var (response, join) = EnterRoom(request, ExtractJoinPassword(request), peer);
        peer.SendResponse(response);
        if (response.ReturnCode != 0) return;

        // Room name is client-supplied: take it only if it's actually a string (never coerce/NRE a null).
        var roomName = request.Parameters.TryGetValue(PRoomName, out var rn) && rn is string rns ? rns : "room";
        var roomKey = RoomRegistry.KeyFor(peer.AppId, peer.AppVersion, roomName);
        var actor = join.Parameters.TryGetValue(PActorNr, out var an) && an is int ai ? ai : 0;
        var topology = request.Parameters.TryGetValue(PFusionTopology, out var topo) && topo is string topoText ? topoText : null;
        var session = _registry.Session(roomKey);
        // The room's topology is its creator's. A joiner inherits it rather than stating it.
        if (session.Count == 0 || session.FusionTopology is null)
        {
            session.FusionTopology = topology;
            session.FusionHostActor = actor;
        }
        topology ??= session.FusionTopology;
        peer.Tag = new PeerRoomState(roomKey, actor) { FusionTopology = topology };
        if (topology is not null)
        {
            Log.Info("GameServer", $"{Redact.Room(roomName)} actor={actor} Fusion topology \"{topology}\" host={session.FusionHostActor}");
        }
        peer.Status = SessionStatus.InRoom;
        session.Join(actor, peer);
        session.RelayFrom(actor, join);   // tell already-present actors this actor arrived (255)
        peer.RaiseEvent(join);             // and give the newcomer its own join
        session.ReplayCacheTo(actor);      // then replay cached spawns so it renders the existing world
        if (_stumble is not null && peer.AppId is { } stumbleApp && _quantumAppIds.Contains(stumbleApp))
            _stumble.Joined(roomKey, actor, _stumbleClock.Elapsed.TotalSeconds);
        _lifecycle?.OnJoined(roomKey, actor, session);   // plugins (e.g. game modes) react to the join
        // Fusion hosts enter through JoinGame with create-if-missing rather than Photon CreateGame.
        // Actor 1 is the room creator in either flow; later joiners must not overwrite its presence.
        if (actor == 1) _roomCreated?.Invoke(peer, roomName);
        if (_registry.Find(roomKey) is { } changed) _roomChanged?.Invoke(changed, actor == 1 ? peer : null);
    }

    private void HandleSetProperties(PeerConnection peer, OperationRequest request)
    {
        var prs = peer.Tag as PeerRoomState;
        peer.SendResponse(SetProperties(prs?.RoomKey, prs?.Actor, request));
    }

    /// <summary>The permission level to run a chat "/command" at. The account level is honored for a peer that
    /// is EITHER Steam-verified OR on a trusted local network when anonymous-LAN is enabled (the project's
    /// existing dev/operator trust boundary — no Steam validation runs on LAN, so requiring verification there
    /// would make in-game commands unusable for the operator). A public, unverified peer is always
    /// <c>Player</c>, regardless of the level its (spoofable) SteamID claims. Capped at <c>Admin</c>:
    /// <c>Console</c>-tier commands (e.g. loglevel/promote/ban) stay server-console-only even in chat.</summary>
    private PlayerLevel ChatLevelOf(PeerConnection peer)
    {
        // SECURE DEFAULT: only a Steam-VERIFIED identity is trusted for above-Player chat. The LAN-operator
        // opt-in (_trustLanAdmin) additionally trusts a trusted-local peer's account level — but the LAN
        // SteamID is asserted/spoofable, so it's off unless the operator enables it for a private LAN.
        bool trusted = peer.IsVerified
                       || (_trustLanAdmin && _allowAnonymousLan && TrustedNetwork.IsLanOrLoopback(peer.Remote));
        if (!trusted || peer.SteamId is null) return PlayerLevel.Player;
        var level = _accounts?.Find(peer.SteamId)?.Level ?? PlayerLevel.Player;
        return level > PlayerLevel.Admin ? PlayerLevel.Admin : level;   // Console-tier stays console-only
    }

    private void HandleRaiseEvent(PeerConnection peer, OperationRequest request)
    {
        var state = peer.Tag as PeerRoomState;
        var replies = _chat.TryHandle(state?.RoomName, request, ChatLevelOf(peer));
        if (replies is not null)
        {
            foreach (var reply in replies) peer.RaiseEvent(reply);   // server command handled (chunked); not relayed
            return;
        }
        if (state is not null
            && request.Parameters.TryGetValue(PEventCode, out var ecRaw) && ecRaw is byte ec
            && request.Parameters.TryGetValue(PData, out var data))
        {
            // Packet validation: a client must not raise the server-only lifecycle events (Join/Leave/
            // PropertiesChanged) — those are emitted by the server, and relaying a client-forged one would
            // let it spoof another player joining/leaving or changing properties. Drop the attempt.
            if (state.RaisedLogged < 40)
            {
                state.RaisedLogged++;
                Log.Info("GameServer", $"{Redact.Room(state.RoomKey)} actor {state.Actor} raised event {ec} ({(data as byte[])?.Length ?? -1}B) quantumApp={(peer.AppId is { } a && _quantumAppIds.Contains(a))}");
            }
            if (!IsClientRaisable(ec))
            {
                Log.Warn("GameServer", $"actor {state.Actor} in {Redact.Room(state.RoomName)} tried to raise reserved " +
                                       $"server event {PhotonNames.Event(ec)} -> dropped");
                return;
            }
            // A Quantum room (its AppId is in OPENPAK_QUANTUM_APPIDS): events 100/101 are the deterministic
            // session protocol and 102 the tick inputs, all addressed to the server, which answers them as
            // Photon Cloud's Quantum plugin does (Quantum.QuantumHost). None of them is relayed.
            if (_quantum is not null && ec is >= Photon.QuantumProtocol.ProtocolEvent and <= Photon.QuantumProtocol.InputEvent
                && peer.AppId is { } quantumApp && _quantumAppIds.Contains(quantumApp) && data is byte[] quantumPayload)
            {
                _quantum.Feed(state.RoomKey, state.Actor, ec, quantumPayload);
                return;
            }
            // Fusion's own session-negotiation protocol rides on this same event code (100, "protocol
            // package") — see FusionProtocol. A solo host's Join Request has no other real peer to
            // relay it to (that's the whole point: it's negotiating with whoever it's about to play
            // with), so without an answer the client waits ~30s and gives up. Answer its own Join
            // directly so a solo-host session can complete; still also relay below in case a second
            // real peer is present to negotiate with. Best-effort/reverse-engineered — see HANDOFF.md.
            // Every topology gets an answer, and a hosted simulation. Measured on Moving Out 2, which
            // asks for ClientServer: answered with nothing it sends one Join Request and times out
            // after 15 s; answered without a hosted simulation it drops the room in ~1 s, whether the
            // flag is StartRequestsNone or ConnectToShared; answered with a hosted Shared simulation it
            // lasts ~5 s and exchanges real traffic. It wants a server simulation talking to it — and
            // in Fusion, ClientServer means a *dedicated server* session, which on Photon Cloud the
            // plugin hosts. Hosting one in ClientServer topology (rather than Shared) is the next piece
            // of work; PeerRoomState.FusionTopology is recorded and logged for it.
            // Any Fusion packet from a started peer proves its runner (and so its simulation) exists —
            // release the player mappings held back for it.
            if (state.FusionStarted && state.PendingFusionMappings.Count > 0
                && ec is FusionProtocol.ProtocolPackageEventCode or FusionRelayProtocol.DataEventCode)
                FlushFusionPlayerRefMappings(peer, state);

            // In a ClientServer session the simulation is the host CLIENT's, so Fusion's relay transport
            // (101) runs between the peers themselves and the server only carries it: each packet goes
            // to the actors it names, stamped with its sender. Packets for actor 0 are still ours.
            if (ec == FusionRelayProtocol.DataEventCode && state.IsClientServerTopology
                && request.Parameters.TryGetValue(PActorList, out var listed) && listed is int[] targets
                && Array.Exists(targets, t => t != 0))
            {
                var session = _registry.Session(state.RoomKey);
                var relayed = new EventData(ec, new() { { PActorNr, state.Actor }, { PData, data } });
                foreach (var target in targets)
                    if (target != 0 && target != state.Actor)
                        session.PeerOf(target)?.RaiseEvent(relayed, peer.CurrentInboundUnreliable);
                return;
            }

            if (ec == FusionProtocol.ProtocolPackageEventCode && data is byte[] payload)
            {
                if (FusionProtocol.TryDecodeJoin(payload) is { Type: FusionProtocol.JoinTypeRequest } join)
                {
                    // A client of a ClientServer session is asked for its reflexive info. It sends
                    // that once its runner is up, which is the one moment it is safe to tell it
                    // where its host is (see the ReflexiveInfo arm below).
                    var asksWhereItIs = IsFusionClientOf(state, out _) ? FusionProtocol.JoinRequestsReflexiveInfo : 0u;
                    var confirmation = FusionProtocol.EncodeJoinConfirmation(join, state.Actor, asksWhereItIs);
                    peer.RaiseEvent(ServerFusionEvent(ec, confirmation));
                    // Tell the hosted Fusion server (if any) this peer's actor -> stable UniqueId mapping
                    // before its relay Connect (event 101) arrives, or the sim answers that Connect "Waiting".
                    _fusion?.PlayerJoined(state.RoomKey, state.Actor, FusionProtocol.UniqueIdForActor(state.Actor),
                                          state.IsClientServerTopology, RoomMaxPlayers(state.RoomKey));
                    // Defer Start until the client's own NetworkConfigSync arrives below — see
                    // PeerRoomState.PendingFusionJoin.
                    state.PendingFusionJoin = join;
                    state.FusionVersion = join;
                }
                else if (FusionProtocol.PeekMessageId(payload) == FusionProtocol.MsgIdReflexiveInfo
                         && IsFusionClientOf(state, out var host) && state.FusionVersion is { } mine)
                {
                    // The client's runner exists now, so its RemoteReflexiveInfo does too: it is set
                    // after NetworkRunner.Initialize, and HandleReflexiveInfoMessage reads it with no
                    // null guard. Tell the client where its host is, and the host who is coming.
                    peer.RaiseEvent(ServerFusionEvent(ec, FusionProtocol.EncodeReflexiveInfo(
                        mine.ProtocolVersion, mine.Major, mine.Minor, mine.Build,
                        host, FusionProtocol.UniqueIdForActor(host))));
                    if (_registry.Session(state.RoomKey).PeerOf(host) is { Tag: PeerRoomState { FusionVersion: { } theirs } } hostPeer)
                        hostPeer.RaiseEvent(ServerFusionEvent(ec, FusionProtocol.EncodeReflexiveInfo(
                            theirs.ProtocolVersion, theirs.Major, theirs.Minor, theirs.Build,
                            state.Actor, FusionProtocol.UniqueIdForActor(state.Actor))));
                    Log.Info("GameServer", $"{Redact.Room(state.RoomName)} Fusion client actor={state.Actor} introduced to host actor={host}");
                }
                else if (state.PendingFusionJoin is { } pending && FusionProtocol.PeekMessageId(payload) == FusionProtocol.MsgIdNetworkConfigSync)
                {
                    // The client's own NetworkProjectConfig, as JSON. The only description we ever get
                    // of how a title's Fusion is set up, and replayable into a stock host of the same
                    // SDK version (local lab fixture) — which is how a config-specific failure
                    // gets reproduced without the game.
                    if (Log.Enabled(LogLevel.Debug) && FusionProtocol.TryDecodeNetworkConfigSync(payload) is { } sync)
                        Log.Debug("GameServer", $"actor {state.Actor} NetworkConfigSync type={sync.SyncType} " +
                                                $"config={sync.Config}");

                    // GameMode came back Shared (2) on the wire (PluginGameMode), not ClientServer —
                    // Fusion's Shared-mode client only actually connects (and resolves
                    // StartGameOperation) when told to via the ConnectToShared flag; matches the
                    // user's own observation that a hosted session has no single fixed host and
                    // survives them leaving the screen.
                    // ConnectToShared is a Shared-mode instruction: it tells the client to bring up
                    // Fusion's own relay transport to the plugin. A ClientServer session has a real
                    // server simulation instead (hosted above in that topology), so it gets
                    // StartRequestsNone. Every earlier combination was measured on Moving Out 2 —
                    // ConnectToShared with a Shared simulation lasted ~5 s, either flag with no
                    // simulation ~1 s, no answer at all 15 s — and this pairing is the one that has
                    // never been tried: the topology it asked for, answered as that topology.
                    var startRequests = state.IsClientServerTopology
                        ? FusionProtocol.StartRequestsNone
                        : FusionProtocol.StartRequestsConnectToShared;
                    // A client of a ClientServer session is told who its server is: the host's actor.
                    // Its runner then opens Fusion's relay transport to NetAddress.FromActorId(that),
                    // and with 0 -- "the plugin" -- it waited for ever on a peer that is not the host.
                    // Measured with a real Fusion client (local lab fixture, FUSIONHOST_MODE=client):
                    // `Start: RemoteServerID=0`, and StartGame never returned.
                    var remoteServerId = IsFusionClientOf(state, out var hostActor) ? hostActor : 0;
                    var start = FusionProtocol.EncodeStart(pending.ProtocolVersion, pending.Major, pending.Minor, pending.Build,
                                                           remoteServerId, startRequests);
                    peer.RaiseEvent(ServerFusionEvent(ec, start));
                    state.PendingFusionJoin = null;
                    state.FusionStarted = true;
                    // A real Shared session also tells each client which actor <-> PlayerRef <-> UniqueId the
                    // OTHER players are, or they relay state but never spawn one another. Now that this peer is
                    // started, send it a mapping for every already-started actor, and send those actors this
                    // peer's mapping. Each message is addressed with the RECIPIENT's own protocol version.
                    BroadcastFusionPlayerRefMappings(state);
                }
            }
            // Fusion's OTHER channel (101, "DATA") is its own separate low-level transport
            // (NetPeerGroup/NetSocketRelay) — see FusionRelayProtocol. Right after Start, the
            // client tries to Connect over this channel too (even a solo host connects, to the server
            // at actor 0); without an Accepted reply it times out and disconnects, same
            // shape of problem as the code-100 Join above. Best-effort/reverse-engineered — see
            // HANDOFF.md.
            else if (ec == FusionRelayProtocol.DataEventCode && data is byte[] relayIn && _fusion is not null
                     && _fusion.FeedRelay(state.RoomKey, state.Actor, relayIn))
            {
                // A Shared simulation hosts this room and took the packet: it runs the relay transport
                // and replicates state between peers, emitting its own event-101 packets back through
                // the send callback (see Host wiring). Never relay 101 peer-to-peer; it is client<->server.
                return;
            }
            // No simulation for this room (a ClientServer room, whose peers are measured never to send
            // to actor 0, or a packet before any Fusion Join): the pre-simulation paths below.
            else if (ec == FusionRelayProtocol.DataEventCode && data is byte[] relayPayload
                     && FusionRelayProtocol.TryDecodeConnect(relayPayload) is { } connect
                     && state.AcceptedFusionRelayIds.Add(Convert.ToHexString(connect.UniqueId)))
            {
                // Legacy solo-host fallback (no simulation for the room): self-loopback accept. Counter 1 is
                // the first connection's namespace; this path only ever serves a room's one client.
                peer.RaiseEvent(ServerFusionEvent(ec, FusionRelayProtocol.EncodeAccepted(connect.ConnectionId, counter: 1)));
            }
            else if (ec == FusionRelayProtocol.DataEventCode && data is byte[] relayData
                     && FusionRelayProtocol.IsNotifyAcksPacket(relayData)
                     && _registry.Session(state.RoomKey).Count == 1)
            {
                // Echo a solo Shared host's ack-only keepalives back: with no server simulation, these keep
                // its relay connection from timing out (its own NotifyData is not echoed).
                peer.RaiseEvent(ServerFusionEvent(ec, relayData));
            }
            // When a Fusion server hosts the room, its protocol-package (100) traffic is client<->server
            // too — don't relay it peer-to-peer either. Only for a Fusion peer (one that sent a Fusion
            // Join): plain Realtime titles use code 100 for their own traffic (Unrailed's keepalive),
            // and swallowing it made both players time out ~14 s after joining.
            if (_fusion is not null && ec == FusionProtocol.ProtocolPackageEventCode && state.FusionVersion is not null) return;
            // Not a server command: relay this gameplay event to the target actors in the room,
            // stamped with PActorNr (254) so LoadBalancingClient exposes EventData.Sender (required
            // by Netcode-over-Photon titles like Hello Kitty Island Adventure).
            var relaySession = _registry.Session(state.RoomKey);
            var relayedEvent = new EventData(ec, new() { { PActorNr, state.Actor }, { PData, data } });
            if (request.Parameters.TryGetValue(PActorList, out var rawTargets) && rawTargets is int[] targetActors && targetActors.Length > 0)
            {
                relaySession.RelayToActors(state.Actor, relayedEvent, targetActors, peer.CurrentInboundUnreliable);
            }
            else if (request.Parameters.TryGetValue(PhotonCodes.Param.ReceiverGroup, out var rawGroup) && rawGroup is byte group && group != 0)
            {
                if (group == 1) // ReceiverGroup.All
                    relaySession.RelayToAll(state.Actor, relayedEvent, peer.CurrentInboundUnreliable);
                else if (group == 2 && _registry.Find(state.RoomKey)?.MasterClientId is int master) // ReceiverGroup.MasterClient
                    relaySession.RelayToActors(state.Actor, relayedEvent, new[] { master }, peer.CurrentInboundUnreliable);
                else
                    relaySession.RelayFrom(state.Actor, relayedEvent, peer.CurrentInboundUnreliable);
            }
            else
            {
                relaySession.RelayFrom(state.Actor, relayedEvent, peer.CurrentInboundUnreliable);
            }
        }
    }

    /// <summary>The room's MaxPlayers game property (255 or 243) as its creator set it, or 0 when absent.</summary>
    private int RoomMaxPlayers(string roomKey)
    {
        var gp = _registry.Find(roomKey)?.GameProperties;
        if (gp is null) return 0;
        if ((gp.TryGetValue(PhotonCodes.RoomProperty.MaxPlayers, out var value) || gp.TryGetValue((byte)243, out value))
            && value is byte or short or int or long)
            return Convert.ToInt32(value);
        return 0;
    }

    /// <summary>True for a peer that joined a ClientServer room somebody else made: a Fusion client,
    /// whose server is the room's host actor.</summary>
    private bool IsFusionClientOf(PeerRoomState state, out int host)
    {
        host = _registry.Session(state.RoomKey).FusionHostActor;
        return state.IsClientServerTopology && host != 0 && host != state.Actor;
    }

    /// <summary>Exchange Fusion PlayerRefMapping messages between <paramref name="joined"/> (whose Start was
    /// just sent) and every other already-started actor in the room, so all clients register each other. The
    /// mapping for an actor is deterministic: PlayerRef == actor number, UniqueId == UniqueIdForActor(actor).</summary>
    private void BroadcastFusionPlayerRefMappings(PeerRoomState joined)
    {
        var session = _registry.Session(joined.RoomKey);
        foreach (var actor in session.Actors())
        {
            if (session.PeerOf(actor) is not { } otherPeer || otherPeer.Tag is not PeerRoomState os) continue;
            if (actor == joined.Actor) continue;   // nobody needs to be told who they are: the Join
                                                   // Confirmation already carried its PlayerRef + UniqueId,
                                                   // and this self-mapping is what killed a solo host.

            // the just-joined peer learns about `actor` — but not yet: its runner is still initialising
            joined.PendingFusionMappings.Add(actor);

            // every OTHER already-started actor learns about the just-joined peer. Those have been
            // running for a while, so they take it immediately.
            if (os.FusionStarted)
                SendFusionPlayerRefMapping(otherPeer, os.FusionVersion, joined.Actor);
        }
    }

    /// <summary>Sends the mappings held back in <see cref="PeerRoomState.PendingFusionMappings"/>.</summary>
    private void FlushFusionPlayerRefMappings(PeerConnection peer, PeerRoomState state)
    {
        var pending = state.PendingFusionMappings.ToArray();
        state.PendingFusionMappings.Clear();
        foreach (var actor in pending)
            SendFusionPlayerRefMapping(peer, state.FusionVersion, actor);
    }

    private static void SendFusionPlayerRefMapping(PeerConnection? recipient, FusionProtocol.JoinMessage? ver, int actor)
    {
        if (recipient is null || ver is null) return;
        // PlayerRefMapping is message id 8 — but only in Fusion 2.x. In Fusion 1.x that id is
        // DummyTrafficSync, and a 1.x peer reads ours as one: fed through the 1.1.12 SDK's own
        // deserializer, our 35-byte mapping came out as two DummyTrafficSync messages, the first
        // telling the client to send dummy traffic every 100 ms. The peer's own serialization version
        // rides in its Join, so a 1.x peer simply does not get this message (it has no equivalent).
        if (ver.Major < 2)
        {
            Log.Debug("GameServer", $"actor {actor} mapping withheld from a Fusion {ver.Major}.{ver.Minor}.{ver.Build} " +
                                    "peer: PlayerRefMapping does not exist before Fusion 2");
            return;
        }
        var msg = FusionProtocol.EncodePlayerRefMapping(ver.ProtocolVersion, ver.Major, ver.Minor, ver.Build,
                                                        actor, actor, FusionProtocol.UniqueIdForActor(actor));
        recipient.RaiseEvent(ServerFusionEvent(FusionProtocol.ProtocolPackageEventCode, msg));
    }

    // Fusion distinguishes server bootstrap traffic by Photon sender actor 0. Omitting Sender is
    // not equivalent: Photon/Fusion's event layer uses a missing actor as an unset/invalid sender,
    // so the eNet packet can be received and ACKed while the inner Confirmation/Start/Accepted is
    // ignored. Real Photon Cloud includes ActorNr=0 on each of these server-originated events.
    private static EventData ServerFusionEvent(byte eventCode, byte[] data) =>
        new(eventCode, new() { { PActorNr, 0 }, { PData, data } });

    /// <summary>Event codes a client may legitimately raise. The server-emitted lifecycle events
    /// (Join/Leave/PropertiesChanged) are off-limits so a client can't forge them onto other actors.</summary>
    private static bool IsClientRaisable(byte eventCode) =>
        eventCode is not (PhotonCodes.Event.Join or PhotonCodes.Event.Leave or PhotonCodes.Event.PropertiesChanged);

    /// <summary>Authenticates from a web-style Init's token (AuthenticateOnce clients), the same check as
    /// a token-only OpAuthenticate. The caller sends the response: the client waits for it.</summary>
    public OperationResponse OnInitToken(PeerConnection peer, IEnumerable<string> candidates)
    {
        foreach (var candidate in candidates)
        {
            if (candidate.Length is < 16 or > 4096) continue;
            var response = Authenticate(new OperationRequest(OpAuthenticate, new() { { PSecret, candidate } }), false, peer);
            if (response.ReturnCode == 0) { peer.Status = SessionStatus.Authenticated; return response; }
            if (response.ReturnCode == -3) return response;  // banned: stop, do not try the rest
        }
        return new OperationResponse(OpAuthenticate, -1, "Invalid token", new());
    }

    public OperationResponse Authenticate(OperationRequest r, bool allowAnonymous = false, PeerConnection? peer = null)
    {
        // A new connection, re-authenticated with the token alone: the token carries the AppId/AppVersion
        // the client gave the Name Server (or a LAN-mode Master), which place its rooms in its own build's.
        if (peer is not null) (peer.AppId, peer.AppVersion) = RoomRegistry.AppOf(r);

        if (r.Parameters.TryGetValue(PSecret, out var t) && t is string token)
        {
            if (!AuthToken.Validate(token, _keys).TryGet(out var ident))
                return new OperationResponse(OpAuthenticate, -1, "Invalid token", new());
            if (_accounts?.Find(ident.UserId)?.IsBanned == true)
                return new OperationResponse(OpAuthenticate, -3, "Account banned", new());
            // Bind the identity the Name Server proved (or asserted) onto this connection. Anti-cheat/admin
            // gating trusts it only when Verified (a Steam ticket validated upstream).
            if (peer is not null) { peer.SteamId = ident.UserId; peer.IsVerified = ident.Verified; }
            if (peer is not null && (ident.AppId is not null || ident.AppVersion is not null))
                (peer.AppId, peer.AppVersion) = (ident.AppId, ident.AppVersion);
            return new OperationResponse(OpAuthenticate, 0, null, new());
        }

        return allowAnonymous
            ? new OperationResponse(OpAuthenticate, 0, null, new())
            : new OperationResponse(OpAuthenticate, -1, "Authentication token required", new());
    }

    /// <param name="peer">The joining connection: its AppId + AppVersion pick which build's room of this
    /// name it enters. Null (tests) is the empty namespace.</param>
    public (OperationResponse Response, EventData Join) EnterRoom(OperationRequest r, string? joinPassword, PeerConnection? peer = null)
    {
        // Room name is client-supplied: accept only a real string, never coerce a wrong type or NRE a null.
        var name = r.Parameters.TryGetValue(PRoomName, out var n) && n is string ns ? ns : "room";
        var realm = _realms?.Get(name);
        Log.Debug("GameServer", $"EnterRoom name={Redact.Room(name)} realm={(realm is null ? "<none>" : $"{Redact.Room(realm.Name)} enabled={realm.IsEnabled} pwd={(realm.Password.Length > 0)}")}");

        // A room name that matches a configured realm must be enabled (and password-gated below).
        // A room name that DOESN'T match any realm is a dynamic/ad-hoc room — e.g. a Fusion client's
        // own session code, created via Master's CreateGame/JoinGame before ever reaching here — and
        // is let through open, same as when no realms are configured at all (tests).
        if (realm is not null && !realm.IsEnabled)
        {
            Log.Warn("GameServer", $"EnterRoom rejected {Redact.Room(name)}: realm disabled -> rc=-4");
            return (new OperationResponse(r.OperationCode, -4, "No such realm", new()), new EventData(EvJoin, new()));
        }
        if (realm is not null && realm.Password.Length > 0 && joinPassword != realm.Password)
        {
            Log.Warn("GameServer", $"EnterRoom rejected {Redact.Room(name)}: wrong password -> rc=-5");
            return (new OperationResponse(r.OperationCode, -5, "Wrong password", new()), new EventData(EvJoin, new()));
        }

        var room = _registry.GetOrCreate(RoomRegistry.KeyFor(peer?.AppId, peer?.AppVersion, name));

        // Enforce the realm's capacity (MaxPlayers <= 0 means unlimited, so a misconfigured realm can't
        // lock everyone out). Without realms configured (tests) the room is open.
        if (realm is not null && realm.MaxPlayers > 0 && room.ActorNumbers.Count >= realm.MaxPlayers)
        {
            Log.Warn("GameServer", $"EnterRoom rejected {Redact.Room(name)}: full ({room.ActorNumbers.Count}/{realm.MaxPlayers}) -> rc=-6");
            return (new OperationResponse(r.OperationCode, -6, "Room full", new()), new EventData(EvJoin, new()));
        }

        // Enforce Photon room open/capacity state on dynamic (non-realm) rooms once populated (e.g.
        // Outbound's 4-player cap and closed sessions).
        if (realm is null && room.ActorNumbers.Count > 0)
        {
            var gp = room.GameProperties;
            if (gp.TryGetValue((object)RoomIsOpen, out var open) && open is false)
            {
                Log.Warn("GameServer", $"EnterRoom rejected {Redact.Room(name)}: room closed -> rc={ErrorGameClosed}");
                return (new OperationResponse(r.OperationCode, ErrorGameClosed, "Game closed", new()), new EventData(EvJoin, new()));
            }
            if ((gp.TryGetValue((object)PhotonCodes.RoomProperty.MaxPlayers, out var mp) || gp.TryGetValue((object)(byte)243, out mp))
                && mp is byte or short or int or long && Convert.ToInt32(mp) is int maxPlayers
                && maxPlayers > 0 && room.ActorNumbers.Count >= maxPlayers)
            {
                Log.Warn("GameServer", $"EnterRoom rejected {Redact.Room(name)}: full ({room.ActorNumbers.Count}/{maxPlayers}) -> rc={ErrorGameFull}");
                return (new OperationResponse(r.OperationCode, ErrorGameFull, "Game full", new()), new EventData(EvJoin, new()));
            }
        }

        int actor = room.AddActor();
        Log.Info("GameServer", $"EnterRoom {Redact.Room(name)} actor={actor} occupants=[{string.Join(",", room.ActorNumbers)}]");

        // Persist the CREATOR's incoming GameProperties (248) so the Master lobby's GameList can
        // advertise the custom props Fusion filters candidate sessions by — scene, vehicleType,
        // knownPlayers and especially "version" (the host lists them under key 250). These have
        // STRING keys, so they live in the object-keyed game-property store, not the byte-keyed
        // Properties dict. Without them the joiner caches the room but its Fusion never matches the
        // session and never sends OpJoinGame (observed 2026-09-02: the GameList entry carried only
        // the four well-known keys, and the joiner stalled after OpJoinLobby).
        if (actor == 1 && r.Parameters.TryGetValue(PGameProperties, out var creatorGp)
                        && creatorGp is System.Collections.IDictionary creatorProps)
            room.SetProperties(null, creatorProps);
        if (actor == 1)
        {
            if (r.Parameters.TryGetValue(PhotonCodes.Param.PublishUserId, out var pubUid) && pubUid is true)
                room.PublishUserId = true;
            if (r.Parameters.TryGetValue(PhotonCodes.Param.RoomOptionFlags, out var rawFlags)
                && rawFlags is byte or short or int or long
                && (Convert.ToInt32(rawFlags) & PhotonCodes.RoomOptionFlag.BroadcastPropsChangeToAll) != 0)
                room.BroadcastPropsChangeToAll = true;
        }
        if (actor == 1 && _stumble is not null && peer?.AppId is { } stumbleCreatorApp && _quantumAppIds.Contains(stumbleCreatorApp))
            room.SetProperties(null, _stumble.InitialProperties(room.Key));

        // Persist any incoming PlayerProperties (249) sent on join, and stamp ActorProperty.UserId
        // (253) when the room creator set PublishUserId = true (required by HKIA's RoomOwner check).
        if (r.Parameters.TryGetValue(PActorProperties, out var incomingAp) && incomingAp is System.Collections.IDictionary actorPropsDict)
            room.SetProperties(actor, actorPropsDict);
        if (room.PublishUserId && peer?.SteamId is { Length: > 0 } actorUserId)
            room.SetProperties(actor, new Dictionary<object, object> { [PhotonCodes.ActorProperty.UserId] = actorUserId });

        // Stamp the realm ruleset into the room's game properties so the client sees it in-room.
        // MasterClientId is a well-known Photon room property (never previously populated here) that
        // every client reads to determine who's authoritative for the room; its absence looks to a
        // Fusion client like a room with no valid master, and it aborts the join (OpLeave) right after
        // entering. Convention (matches classic Photon): the lowest actor number currently in the room.
        // Photon's JoinGame response carries the room's CURRENT game properties (the Fusion/Outbound
        // custom keys included), not just the well-known ones; the client's Room.CustomProperties are
        // seeded from it. The repeated-join path already did this; the first join only sent MasterClientId.
        var gameProps = new Dictionary<object, object>(room.GameProperties) { [RoomMasterClientId] = room.ActorNumbers.Min() };
        if (realm is not null)
        {
            gameProps["PVP"] = realm.Pvp;
            gameProps["HackDifficultyIncrease"] = realm.HackDifficultyIncrease;
            gameProps["Password"] = realm.Password;
        }

        var motdText = _motd?.Resolve(realm);
        if (!string.IsNullOrWhiteSpace(motdText)) gameProps["motd"] = motdText!;
        Log.Debug("GameServer", $"EnterRoom gameProps={Redact.Value(gameProps)} motd={(motdText is null ? "<none>" : $"\"{motdText}\"")}");

        var allActorProps = room.AllActorProperties();
        var joiningActorProps = room.ActorProperties(actor);
        var response = new OperationResponse(r.OperationCode, 0, null, new()
        {
            { PActorNr, actor },
            { PGameProperties, gameProps },
            { PActorProperties, allActorProps },
        });
        var joinParams = new Dictionary<byte, object>
        {
            { PActorNr, actor },
            { PActorList, room.ActorNumbers.ToArray() },
        };
        if (joiningActorProps.Count > 0)
            joinParams[PActorProperties] = new Dictionary<object, object>(joiningActorProps);
        var join = new EventData(EvJoin, joinParams);
        return (response, join);
    }

    /// <summary>
    /// Handles OpSetProperties (252): the client sets its player properties (ActorNr present) or the
    /// shared game properties, optionally broadcasting the change. We persist the values in the room,
    /// acknowledge success, and — when Broadcast(250) is set — relay an EvPropertiesChanged (253) event
    /// to the OTHER actors so they learn the change (e.g. a player's appearance/gear).
    ///
    /// Rejecting this op (the previous default-case behavior) made the PUN client treat the in-room
    /// property set as failed and abort back to the main menu — accepting it is required to stay
    /// in-game. Without the broadcast relay, remote clients never received the appearance properties
    /// and rendered each other with default/missing gear.
    ///
    /// Wire shape of the relayed event matches what the LoadBalancing client reads in its event 253
    /// handler: key TargetActorNr(253) = the actor whose properties changed (0/absent for shared game
    /// properties), key Properties(251) = the changed hashtable. The change is relayed reliably:
    /// appearance is not a position stream and must not be dropped.
    /// </summary>
    public OperationResponse SetProperties(string? roomKey, int? senderActor, OperationRequest req)
    {
        var room = roomKey is not null ? _registry.Find(roomKey) : null;
        if (room is not null && req.Parameters.TryGetValue(PProperties, out var p) && p is IDictionary props)
        {
            // Player properties carry an explicit positive ActorNr; absent or 0 means the shared game properties.
            int? actorNr = req.Parameters.TryGetValue(PActorNr, out var a) && a is int ai && ai != 0 ? ai : null;
            if (actorNr is int targetActor && senderActor != targetActor)
            {
                Log.Warn("GameServer", $"SetProperties denied: actor {senderActor?.ToString() ?? "<none>"} attempted to modify actor {targetActor} in {Redact.Room(roomKey)}");
                return new OperationResponse(OpSetProperties, ErrorOperationDenied, "Cannot modify another actor's properties", new());
            }

            if (actorNr is null)
            {
                foreach (DictionaryEntry e in props)
                {
                    if (!IsReservedRoomPropertyKey(e.Key)) continue;
                    var master = room.MasterClientId;
                    if (senderActor is null || master is null || senderActor != master)
                    {
                        Log.Warn("GameServer", $"SetProperties denied: non-master actor {senderActor?.ToString() ?? "<none>"} attempted to modify reserved room property {e.Key} in {Redact.Room(roomKey)}");
                        return new OperationResponse(OpSetProperties, ErrorOperationDenied, "Only the master client may modify reserved room properties", new());
                    }
                    break;
                }
            }

            room.SetProperties(actorNr, props);
            if (actorNr is int stumbleActor && roomKey is not null) _stumble?.PlayerProperties(roomKey, stumbleActor, props);

            var broadcast = req.Parameters.TryGetValue(PBroadcast, out var b) && b is bool flag && flag;
            if (broadcast && senderActor is int sender)
            {
                // TargetActorNr identifies whose props these are: the named actor for player props,
                // or 0 for shared game props (the client reads 0 as "game properties").
                var target = actorNr ?? 0;
                var ev = new EventData(EvPropertiesChanged, new()
                {
                    { PActorNr, sender },
                    { PProperties, props },
                    { PTargetActorNr, target },
                });
                if (room.BroadcastPropsChangeToAll)
                    _registry.Session(roomKey!).RelayToAll(sender, ev);
                else
                    _registry.Session(roomKey!).RelayFrom(sender, ev);   // reliable: appearance must not drop
            }
        }
        else
        {
            Log.Warn("GameServer", $"SetProperties: unresolved room ({Redact.Room(roomKey)}) or missing Properties(251)");
        }
        return new OperationResponse(OpSetProperties, 0, null, new());
    }

    /// <summary>Reads a join password from the request's GameProperties hashtable, if present.</summary>
    private static string? ExtractJoinPassword(OperationRequest r)
        => r.Parameters.TryGetValue(PGameProperties, out var gp)
           && gp is System.Collections.IDictionary d && d.Contains("Password")
            ? d["Password"]?.ToString() : null;
}
