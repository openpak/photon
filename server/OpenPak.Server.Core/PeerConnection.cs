using System.Diagnostics;
using System.Net;
using OpenPak.Photon;
using OpenPak.Photon.Crypto;
using OpenPak.Photon.Transport;

namespace OpenPak.Server.Core;

/// <summary>
/// One connected client. Owns the eNet transport state and (once established) the DH crypto
/// provider. Parses inbound application messages, transparently handles the InitEncryption
/// handshake, and dispatches operations to the role handler. Outbound responses/events are
/// framed and sent through the listener's send callback.
/// </summary>
public sealed class PeerConnection
{
    private readonly EnetPeer _enet = new();
    private readonly IOperationHandler _handler;
    private readonly Action<IReadOnlyList<NCommand>, int> _send;
    // Set for a stream transport (WebSocket): whole Photon messages go out as they are, with no eNet
    // commands around them, and inbound messages arrive through HandleMessage.
    private readonly Action<byte[]>? _rawSend;
    private readonly Action? _close;
    private readonly string _role;
    private DiffieHellmanCryptoProvider? _crypto;

    public IPEndPoint Remote { get; }
    /// <summary>Log-safe stand-in for <see cref="Remote"/>: logs never carry a client address.</summary>
    public string PeerTag => Redact.Peer(Remote);
    /// <summary>Per-peer slot for role handlers to stash state (e.g. authenticated userId).</summary>
    public object? Tag { get; set; }

    /// <summary>The connection's resolved SteamID — verified when <see cref="IsVerified"/>, otherwise the
    /// client-asserted or anonymous id. Null before authentication.</summary>
    public string? SteamId { get; set; }

    /// <summary>The Photon AppId this connection authenticated with (param 224). One server hosts
    /// several titles, so this is what says which one a room belongs to. Null when the client
    /// omits it.</summary>
    public string? AppId { get; set; }

    /// <summary>The AppVersion this connection authenticated with (param 220). Rooms are kept apart per
    /// (AppId, AppVersion), as Photon Cloud does, so two builds of one game never meet. Null when the
    /// client omits it.</summary>
    public string? AppVersion { get; set; }

    /// <summary>The Photon region the client asked the Name Server for (param 210, "sa/*" kept as "sa"),
    /// carried in its token to the Master, which places a new room by it. Null when it sent none.</summary>
    public string? Region { get; set; }

    /// <summary>True once a Steam game-server ticket proved this identity (see the auth flow). Admin/anti-cheat
    /// gating trusts the SteamID/level ONLY when this is true; an asserted or anonymous-LAN identity is not.</summary>
    public bool IsVerified { get; set; }

    /// <summary>
    /// Where this peer is in the connect flow. Role handlers advance it (Authenticated after a
    /// successful auth, InRoom after a join); the <see cref="OperationRouter"/> uses it to flag
    /// operations that arrive out of order.
    /// </summary>
    public SessionStatus Status { get; set; } = SessionStatus.Connected;

    /// <summary>UTC of the last datagram received from this peer — drives keepalive + dead-peer eviction.</summary>
    public DateTime LastInboundUtc { get; private set; } = DateTime.UtcNow;
    private DateTime _lastPingSentUtc = DateTime.UtcNow;

    /// <summary>Start time of each operation still waiting for its response, for the per-operation duration line.</summary>
    private readonly System.Collections.Concurrent.ConcurrentDictionary<byte, long> _opStart = new();

    public PeerConnection(string role, IPEndPoint remote, IOperationHandler handler, Action<IReadOnlyList<NCommand>, int> send)
    {
        _role = role;
        Remote = remote;
        _handler = handler;
        _send = send;
    }

    /// <summary>A peer on a message transport (WebSocket): no eNet layer, one Photon message per frame.</summary>
    public PeerConnection(string role, IPEndPoint remote, IOperationHandler handler, Action<byte[]> rawSend, Action close)
        : this(role, remote, handler, (_, _) => { })
    {
        _rawSend = rawSend;
        _close = close;
    }

    /// <summary>One whole Photon message from a message transport.</summary>
    public void HandleMessage(byte[] payload)
    {
        LastInboundUtc = DateTime.UtcNow;
        HandleAppPayload(payload);
    }

    public void HandlePacket(PhotonHeader header, IReadOnlyList<NCommand> commands)
    {
        LastInboundUtc = DateTime.UtcNow;
        _enet.NoteChallenge(header.Challenge);

        // Two passes, and the order matters: acknowledge everything in this packet BEFORE doing any
        // application work with it. eNet retransmits an unacknowledged reliable command on a timer,
        // and the work can take most of a second — a Fusion Join creates the room's whole simulation
        // (heap pages, SDK init). Acknowledging afterwards had Moving Out 2's client retransmitting
        // its Join and its 2.8 KB config sync until the peer was dropped ~3 s after entering the room:
        // an ACK measured 830 ms behind the command it answered.
        var control = new List<NCommand>();
        var payloads = new List<(NCommand Command, byte[] Payload)>();

        foreach (var cmd in commands)
        {
            control.AddRange(_enet.HandleCommand(cmd, header.ServerTime, out var payload));

            if (payload is not null)
            {
                payloads.Add((cmd, payload));
            }
        }

        if (control.Count > 0) _send(control, _enet.Challenge);

        // Now the work: lifecycle first (Connect/Disconnect), then the application payloads in the
        // order they arrived.
        foreach (var cmd in commands)
        {
            if (cmd.CommandType == NCommand.Connect)
            {
                Log.Info(_role, $"{PeerTag} connect");
                _handler.OnConnect(this);
            }
            if (cmd.CommandType == NCommand.Disconnect)
            {
                // The client is telling us it's leaving. We don't tear down transport state yet
                // (Phase 1), but record it — a Disconnect here vs. a silent timeout are very
                // different failure modes when diagnosing "kicked out of the game".
                Log.Info(_role, $"{PeerTag} disconnect (client)");
                _handler.OnDisconnect(this);
            }
        }

        foreach (var (cmd, payload) in payloads)
        {
            CurrentInboundUnreliable = cmd.CommandType is NCommand.SendUnreliable or NCommand.SendUnsequenced;
            HandleAppPayload(payload);
            CurrentInboundUnreliable = false;
        }
    }

    private void HandleAppPayload(byte[] payload)
    {
        // Web-style Init ("POST /?init=&app=..."), the Photon C++ SDK's first message on the Master and
        // Game hops after AuthenticateOnce. Answered like the binary Init; the token it carries
        // authenticates the peer, since no OpAuthenticate follows.
        if (WebInit.TryParse(payload, out var webInit))
        {
            Log.Info(_role, $"{PeerTag} web Init {webInit.Describe()} -> InitResponse");
            SendRaw(WireMessage.InitResponseMessage());
            if (_handler is IInitTokenHandler tokens)
            {
                var auth = tokens.OnInitToken(this, webInit.TokenCandidates());
                Log.Info(_role, $"{PeerTag} web Init token {(auth.ReturnCode == 0 ? "accepted" : "absent or invalid")}");
                SendResponse(auth);
            }
            return;
        }

        if (!WireMessage.TryPeekType(payload, out var type, out var encrypted))
        {
            // The first 16 bytes always: a header, enough to recognise an unknown framing (e.g. a client
            // that wraps its Init differently), and too short to hold a token. The rest only under trace.
            Log.Warn(_role, $"{PeerTag} dropped non-Photon payload ({payload.Length}B, starts " +
                            $"{PhotonNames.Hex(payload, 16)}: {Redact.Hex(payload, 64)})");
            return;
        }

        // Init handshake: a fixed 41-byte blob naming the target app. The client only needs a
        // 2-byte InitResponse back before it proceeds to encryption + authentication.
        if (type == WireMessage.Init)
        {
            Log.Info(_role, $"{PeerTag} Init -> InitResponse");
            SendRaw(WireMessage.InitResponseMessage());
            return;
        }

        WireMessage.Parsed msg;
        try
        {
            msg = WireMessage.Parse(payload, _crypto is not null ? b => _crypto!.Decrypt(b) : null);
        }
        catch (Exception ex)
        {
            // Deliberate boundary (nothing better): the GpBinary wire codec signals malformed/undecryptable
            // input by throwing, so we translate that to a log-and-drop here rather than letting one bad
            // datagram tear down the peer. Expected-failure paths in our own code use Result instead.
            Log.Exception(_role, $"{PeerTag} dropped malformed {PhotonNames.MessageType(type)} message " +
                                 $"(enc={encrypted}, {payload.Length}B)", ex);
            return;
        }

        if (msg is { MessageType: WireMessage.InternalOperationRequest, Code: 0 })
        {
            Log.Info(_role, $"{PeerTag} InitEncryption -> deriving shared key");
            EstablishEncryption(msg.Parameters);
            return;
        }

        // RaiseEvent is the per-packet relay path (Fusion's 101 at the send rate, PUN's serialize stream):
        // Debug, and formatted only when enabled. Every other operation stays an Info line.
        // The Info line per operation is the "cmd <op> -> rc=<n> <ms>ms" written when its response goes out
        // (SendResponse); the request itself, with its redacted parameters, is Debug.
        var hotPath = msg.MessageType == WireMessage.Operation && msg.Code == PhotonCodes.Op.RaiseEvent;
        if (msg.MessageType == WireMessage.Operation && !hotPath) _opStart[msg.Code] = Stopwatch.GetTimestamp();
        if (Log.Enabled(LogLevel.Debug))
        {
            if (msg.MessageType == WireMessage.Operation)
                Log.Debug(_role, $"{PeerTag} <- {PhotonNames.Op(msg.Code)} [{Redact.Params(msg.Parameters)}]");
            else
                Log.Debug(_role, $"{PeerTag} <- {PhotonNames.MessageType(msg.MessageType)} code={msg.Code} " +
                                 $"[{Redact.Params(msg.Parameters)}]");
        }

        try
        {
            _handler.OnOperationRequest(this, new OperationRequest(msg.Code, msg.Parameters));
        }
        catch (Exception ex)
        {
            // A handler throwing on one operation must not kill the peer/listener silently. Log it
            // with the offending op so we can see exactly which message broke processing.
            Log.Exception(_role, $"{PeerTag} handler threw on {PhotonNames.Op(msg.Code)}", ex);
        }
    }

    /// <summary>InitEncryption: derive the shared key from the client's public key, return ours.</summary>
    private void EstablishEncryption(Dictionary<byte, object> parameters)
    {
        // The client key (param 1) is untrusted: it may be missing or the wrong type. Reject cleanly
        // rather than throwing a KeyNotFound/InvalidCast out of an unchecked cast.
        if (!parameters.TryGetValue(1, out var raw) || raw is not byte[] clientPublicKey)   // PhotonCodes.ClientKey
        {
            Log.Warn(_role, $"{PeerTag} InitEncryption without a valid ClientKey (param 1) — ignored");
            return;
        }

        // Derive first; only adopt the provider once the (validating) key agreement succeeds, so a bad
        // key leaves the peer unencrypted rather than half-initialised.
        var crypto = new DiffieHellmanCryptoProvider();
        crypto.DeriveSharedKey(clientPublicKey);
        _crypto = crypto;
        var serverPublicKey = crypto.PublicKey;
        Log.Info(_role, $"{PeerTag} shared key derived (clientKey {clientPublicKey.Length}B, serverKey {serverPublicKey.Length}B)");
        var response = new OperationResponse(0, 0, null, new() { { 1, serverPublicKey } }); // ServerKey
        SendRaw(WireMessage.Response(response, WireMessage.InternalOperationResponse));
    }

    /// <summary>
    /// Sends a keepalive Ping if the peer has been inbound-silent for at least <paramref name="quietFor"/>
    /// and we haven't already pinged within that window (so we probe at most once per window, not every
    /// maintenance tick). A live client answers with an ack, refreshing <see cref="LastInboundUtc"/>.
    /// </summary>
    public void MaybePing(DateTime now, TimeSpan quietFor)
    {
        if (_rawSend is not null) return;   // the stream transport keeps itself alive
        if (now - LastInboundUtc < quietFor || now - _lastPingSentUtc < quietFor) return;
        _lastPingSentUtc = now;
        Log.Trace(_role, $"{PeerTag} -> keepalive Ping (quiet {(now - LastInboundUtc).TotalSeconds:F1}s)");
        _send(new[] { _enet.Ping() }, _enet.Challenge);
    }

    /// <summary>Set once the server has decided to drop this peer (a hard kick); the listener evicts it
    /// on the next maintenance pass. The eNet Disconnect command is sent immediately by <see cref="Disconnect"/>.</summary>
    public bool WantsDisconnect { get; private set; }

    /// <summary>
    /// Hard-disconnects this peer: sends the client a reliable eNet Disconnect so it tears down promptly,
    /// and flags the connection for eviction by the listener's next maintenance pass. Must be called on
    /// the listener thread (it sends through the peer's transport state).
    /// </summary>
    public void Disconnect()
    {
        if (WantsDisconnect) return;
        WantsDisconnect = true;
        if (_close is not null) { _close(); Log.Info(_role, $"{PeerTag} hard-disconnected (server kick)"); return; }
        try { _send(new[] { _enet.Disconnect() }, _enet.Challenge); }
        catch (Exception ex) { Log.Exception(_role, $"{PeerTag} disconnect send failed", ex); }
        Log.Info(_role, $"{PeerTag} hard-disconnected (server kick)");
    }

    /// <summary>Notifies the role handler that this peer is being dropped (graceful quit or eviction).</summary>
    public void NotifyDisconnect() => _handler.OnDisconnect(this);

    public void SendResponse(OperationResponse response)
    {
        var ms = _opStart.TryRemove(response.OperationCode, out var t0) ? (long)Stopwatch.GetElapsedTime(t0).TotalMilliseconds : 0;
        Log.Info(_role, $"{PeerTag} cmd {PhotonNames.Op(response.OperationCode)} -> rc={response.ReturnCode} {ms}ms");
        if (Log.Enabled(LogLevel.Debug))
            Log.Debug(_role, $"{PeerTag} -> {PhotonNames.Op(response.OperationCode)} response rc={response.ReturnCode}" +
                             $"{(response.DebugMessage is null ? "" : $" \"{response.DebugMessage}\"")} " +
                             $"[{Redact.Params(response.Parameters)}]");
        OnResponse?.Invoke(response);
        SendRaw(WireMessage.Response(response, encrypt: _crypto is { IsInitialized: true } c ? c.Encrypt : null));
    }

    /// <summary>Test/diagnostic observation hook: when set, every operation response is also handed here
    /// before being sent. Production leaves this null; auth tests use it to assert the response without a socket
    /// (auth can complete asynchronously, so capturing the response object is cleaner than decoding the wire).</summary>
    public System.Action<OperationResponse>? OnResponse { get; set; }

    /// <summary>Test/diagnostic observation hook: when set, every raised event is also handed here
    /// before being sent. Production leaves this null; relay tests use it to assert fan-out without a socket.</summary>
    public System.Action<EventData>? OnRaised { get; set; }

    /// <summary>Test/diagnostic hook reporting each raised event AND whether it was sent unreliably.</summary>
    public System.Action<EventData, bool>? OnRaisedClassified { get; set; }

    /// <summary>Delivery class of the operation currently being dispatched to the handler — set by the
    /// transport as it unwraps each command so the handler can relay an event with matching semantics.</summary>
    public bool CurrentInboundUnreliable { get; set; }

    public void RaiseEvent(EventData ev) => RaiseEvent(ev, unreliable: false);

    public void RaiseEvent(EventData ev, bool unreliable)
    {
        if (Log.Enabled(LogLevel.Debug))
            Log.Debug(_role, $"{PeerTag} -> raise {PhotonNames.Event(ev.Code)} ({(unreliable ? "unreliable" : "reliable")}) [{Redact.Params(ev.Parameters)}]");
        OnRaised?.Invoke(ev);
        OnRaisedClassified?.Invoke(ev, unreliable);
        // Fusion's high-frequency session events (code 100 "protocol package" and 101 "relay data")
        // are sent PLAINTEXT even on an encrypted connection -- confirmed against a real Photon Cloud
        // capture, where auth and the classic room events (EvJoin) are encrypted but every 100/101 event
        // is clear. Encrypting them is a wire mismatch the Fusion client may not apply as state. Other
        // events keep the connection's encryption.
        bool fusionEvent = ev.Code is 100 or 101 or 102;
        var msg = WireMessage.EventMessage(ev,
            encrypt: !fusionEvent && _crypto is { IsInitialized: true } c ? c.Encrypt : null);
        if (_rawSend is not null) _rawSend(msg);
        else if (unreliable) _send(new[] { _enet.WrapUnreliable(msg) }, _enet.Challenge);
        else SendRaw(msg);
    }

    private void SendRaw(byte[] appMessage)
    {
        if (_rawSend is not null) _rawSend(appMessage);
        else _send(_enet.WrapReliableFragmented(appMessage), _enet.Challenge);
    }
}
