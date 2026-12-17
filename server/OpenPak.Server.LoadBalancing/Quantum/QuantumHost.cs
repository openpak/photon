using System.Diagnostics;
using OpenPak.Photon;
using OpenPak.Server.Core;

namespace OpenPak.Server.LoadBalancing.Quantum;

/// <summary>
/// What Photon Cloud's Quantum plugin does for a Quantum 2 room: the deterministic session's server half.
/// Quantum is lockstep: every client simulates the whole game, so the server never simulates. It hands out
/// player slots, collects the session and runtime configs, starts the simulation, keeps the tick clock and
/// turns every player's inputs into one confirmed input stream (event 102) that all clients play back.
/// Player data and commands (RPCs) arrive as protocol messages and are folded into that player's next
/// confirmed input. Wire formats: <see cref="QuantumProtocol"/>.
/// </summary>
public sealed class QuantumHost
{
    /// <summary>(room, actor, event code, payload, reliable).</summary>
    private readonly Action<string, int, byte, byte[], bool> _send;
    private readonly Dictionary<string, QuantumRoom> _rooms = new();
    private readonly object _gate = new();
    private readonly Stopwatch _clock = Stopwatch.StartNew();
    private readonly Func<double>? _now;

    public QuantumHost(Action<string, int, byte, byte[], bool> send, Func<double>? now = null) { _send = send; _now = now; }

    public double Now => _now is not null ? _now() : _clock.Elapsed.TotalSeconds;

    /// <summary>Ticks a confirmed tick may wait for a late player's input before the server fills it in.</summary>
    public int HardTolerance { get; set; } = 8;

    public QuantumRoom Room(string room)
    {
        lock (_gate)
        {
            if (!_rooms.TryGetValue(room, out var r)) _rooms[room] = r = new QuantumRoom(this, room);
            return r;
        }
    }

    public bool Has(string room) { lock (_gate) return _rooms.ContainsKey(room); }

    /// <summary>A Quantum event (100/101 protocol, 102 input) from <paramref name="actor"/>.</summary>
    public void Feed(string room, int actor, byte eventCode, byte[] payload)
    {
        var r = Room(room);
        lock (r)
        {
            try
            {
                if (eventCode == QuantumProtocol.InputEvent) r.OnInputs(actor, payload);
                else r.OnProtocol(actor, payload);
            }
            catch (EndOfStreamException ex)
            {
                Log.Warn("Quantum", $"{Redact.Room(room)} actor {actor} ev {eventCode}: {ex.Message} ({payload.Length}B {PhotonNames.Hex(payload, 24)})");
            }
        }
    }

    public void PlayerLeft(string room, int actor)
    {
        QuantumRoom? r;
        lock (_gate) _rooms.TryGetValue(room, out r);
        if (r is null) return;
        lock (r)
        {
            r.Leave(actor);
            if (r.Empty) lock (_gate) _rooms.Remove(room);
        }
    }

    public bool HasRooms { get { lock (_gate) return _rooms.Count > 0; } }

    public void Tick()
    {
        QuantumRoom[] rooms;
        lock (_gate)
        {
            if (_rooms.Count == 0) return;
            rooms = _rooms.Values.ToArray();
        }
        foreach (var r in rooms) lock (r) r.Tick(Now);
    }

    internal void Send(string room, int actor, byte code, byte[] payload, bool reliable) => _send(room, actor, code, payload, reliable);
}

public sealed class QuantumRoom
{
    private readonly QuantumHost _host;
    private readonly string _room;
    private readonly Dictionary<int, int[]> _slotsByActor = new();
    private readonly Dictionary<int, int> _actorBySlot = new();
    private readonly HashSet<int> _startedActors = new();
    private readonly SortedDictionary<int, Dictionary<int, TickInput>> _pending = new();
    private readonly Dictionary<int, Queue<(byte[] Data, bool Command)>> _rpcs = new();
    private readonly Dictionary<int, TickInput> _last = new();
    private readonly LinkedList<byte[]> _recentBlocks = new();
    private readonly Dictionary<int, byte[]> _history = new();
    private byte[]? _sessionConfig;     // DeterministicSessionConfig bits, as the first client sent them
    private int _sessionConfigBits;
    private byte[]? _runtimeConfig;
    private bool _started;
    private bool _clockRunning;
    private double _startedAt;
    private double _startTime;
    private int _initialTick;
    private int _rollbackWindow;
    private int _confirmedTick;         // last tick broadcast
    private int _playerCount;
    private int _updateFps = 60;
    private bool _fixedSizeEnabled;
    private int _fixedSize;

    private int StartTick => _initialTick > 0 ? _initialTick : Math.Max(1, _rollbackWindow);

    internal QuantumRoom(QuantumHost host, string room) { _host = host; _room = room; }

    public bool Empty => _slotsByActor.Count == 0;
    public bool Started => _started;
    public int ConfirmedTick => _confirmedTick;

    private sealed record TickInput(byte[]? Data, byte[]? Rpc, int Flags);

    // --- protocol (events 100/101) ---

    internal void OnProtocol(int actor, byte[] payload)
    {
        var r = new QuantumBitReader(payload);
        while (r.CanRead(8))
        {
            var id = r.ReadByte();
            switch (id)
            {
                case QuantumProtocol.Join:
                {
                    var joinId = r.ReadString();
                    var version = r.ReadString();
                    var slotsWanted = r.ReadInt();
                    var initialTick = r.ReadInt();
                    var playerCount = r.ReadInt();
                    if (r.CanRead(1)) r.ReadBool();     // Rejoin (newer protocols)
                    HandleJoin(actor, version, Math.Max(1, slotsWanted), initialTick, playerCount);
                    break;
                }
                case QuantumProtocol.SessionConfig:
                {
                    var requested = r.ReadBool();
                    var start = r.BitPosition;
                    var isNull = r.ReadBool();
                    if (!isNull) r.BitPosition = start + QuantumProtocol.SessionConfigBits;
                    if (!requested && !isNull && _sessionConfig is null)
                    {
                        StoreSessionConfig(payload, start, r.BitPosition - start);
                        TryAutoStart();
                    }
                    break;
                }
                case QuantumProtocol.RuntimeConfig:
                {
                    var requested = r.ReadBool();
                    var cfg = r.ReadByteArray();
                    if (!requested && cfg is not null && _runtimeConfig is null)
                    {
                        _runtimeConfig = cfg;
                        Log.Info("Quantum", $"{Redact.Room(_room)} runtime config: {cfg.Length}B");
                        TryAutoStart();
                    }
                    break;
                }
                case QuantumProtocol.StartRequest:
                    HandleStartRequest(actor);
                    break;
                case QuantumProtocol.SetPlayerData:
                case QuantumProtocol.Command:
                {
                    var index = r.ReadInt();
                    var data = r.ReadByteArray();
                    var slot = SlotOf(actor, index);
                    if (slot >= 0 && data is not null)
                    {
                        if (!_rpcs.TryGetValue(slot, out var q)) _rpcs[slot] = q = new();
                        q.Enqueue((data, id == QuantumProtocol.Command));
                    }
                    EnsureClockRunning();
                    break;
                }
                case QuantumProtocol.RttUpdate: r.ReadInt(); EnsureClockRunning(); break;
                case QuantumProtocol.TickChecksum: r.ReadInt(); r.ReadULong(); break;
                case QuantumProtocol.InputMissing:
                {
                    var players = r.ReadInt();
                    var count = r.ReadInt(); // BitStream.SerializeArrayLength writes a 32-bit length
                    var maskBits = Math.Min(64, Math.Max(1, players > 0 ? players : _playerCount));
                    var wanted = new List<int>(Math.Clamp(count, 0, 256));
                    for (var i = 0; i < count && r.CanRead(32 + maskBits); i++)
                    {
                        wanted.Add(r.ReadInt());
                        r.ReadBits(maskBits);
                    }
                    ResendMissing(actor, wanted);
                    break;
                }
                case QuantumProtocol.Disconnect: r.ReadString(); break;
                default:
                    Log.Info("Quantum", $"{Redact.Room(_room)} actor {actor} sent protocol message {id}; not handled, rest of the packet dropped");
                    return;
            }
        }
    }

    private void HandleJoin(int actor, string? version, int slotsWanted, int initialTick, int playerCount)
    {
        if (playerCount > 0 && _playerCount == 0) _playerCount = playerCount;
        if (!_slotsByActor.TryGetValue(actor, out var slots))
        {
            var list = new List<int>();
            for (var s = 0; list.Count < slotsWanted && s < Math.Max(_playerCount, 64); s++)
                if (!_actorBySlot.ContainsKey(s)) list.Add(s);
            slots = list.ToArray();
            _slotsByActor[actor] = slots;
            foreach (var s in slots) _actorBySlot[s] = actor;
        }
        if (_initialTick == 0) _initialTick = initialTick;
        Log.Info("Quantum", $"{Redact.Room(_room)} actor {actor} Join v{version} slots=[{string.Join(",", slots)}] players={_playerCount}");
        var w = new QuantumBitWriter();
        w.WriteByte(QuantumProtocol.Joined);
        // Photon.Deterministic.Protocol.Joined.Serialize (PhotonDeterministic.dll):
        // protocol >= V2_1_0_0 (enum >= 6, incl. 2.2.0.0) serializes Status (int32) ONLY — no Confirmed bool.
        // Older protocols (< 2.1) serialize Confirmed (bool) ONLY.
        if (IsLegacyJoinedProtocol(version)) w.WriteBool(true);
        else w.WriteInt(QuantumProtocol.JoinConfirmed);
        w.WriteIntArray(slots);                              // PlayerSlots
        if (_sessionConfig is null) { w.WriteByte(QuantumProtocol.SessionConfig); w.WriteBool(true); w.WriteBool(true); }
        if (_runtimeConfig is null) { w.WriteByte(QuantumProtocol.RuntimeConfig); w.WriteBool(true); w.WriteByteArray(null); }
        _host.Send(_room, actor, QuantumProtocol.ProtocolEvent, w.ToArray(), true);
        if (_sessionConfig is not null && _runtimeConfig is not null) HandleStartRequest(actor);
    }

    private void TryAutoStart()
    {
        if (_sessionConfig is null || _runtimeConfig is null) return;
        foreach (var actor in _slotsByActor.Keys.ToArray())
            if (!_startedActors.Contains(actor)) HandleStartRequest(actor);
    }

    private static bool IsLegacyJoinedProtocol(string? version) =>
        version is not null && (version.StartsWith("1.", StringComparison.Ordinal) || version.StartsWith("2.0.", StringComparison.Ordinal));

    private void StoreSessionConfig(byte[] payload, int start, int bits)
    {
        var w = new QuantumBitWriter();
        var src = new QuantumBitReader(payload);
        w.WriteBitsFrom(src, start, bits);
        _sessionConfig = w.ToArray();
        _sessionConfigBits = bits;
        // Read the fields the server itself needs (order: see QuantumProtocol.SessionConfigBits).
        var r = new QuantumBitReader(_sessionConfig);
        r.ReadBool();                       // null bit
        r.ReadInt();                        // BackgroundThreadPriority
        var players = r.ReadInt();
        for (var i = 0; i < 5; i++) r.ReadBool();
        r.ReadInt(); r.ReadInt(); r.ReadInt();  // InputDelayMin/Max/PingStart
        var fps = r.ReadInt();
        r.ReadInt();                        // ChecksumInterval
        var rollback = r.ReadInt();         // RollbackWindow
        for (var i = 0; i < 11; i++) r.ReadInt();
        r.ReadBool();                       // ChecksumCrossPlatformDeterminism
        _fixedSizeEnabled = r.ReadBool();
        _fixedSize = r.ReadInt();
        if (players > 0) _playerCount = players;
        if (fps is > 0 and <= 240) _updateFps = fps;
        if (rollback > 0) _rollbackWindow = rollback;
        Log.Info("Quantum", $"{Redact.Room(_room)} session config: players={_playerCount} fps={_updateFps} rollback={_rollbackWindow} fixedInput={(_fixedSizeEnabled ? _fixedSize : 0)}");
    }

    private void HandleStartRequest(int actor)
    {
        if (_sessionConfig is null || _runtimeConfig is null)
        {
            Log.Warn("Quantum", $"{Redact.Room(_room)} actor {actor} StartRequest before the configs arrived; asking again");
            var q = new QuantumBitWriter();
            if (_sessionConfig is null) { q.WriteByte(QuantumProtocol.SessionConfig); q.WriteBool(true); q.WriteBool(true); }
            if (_runtimeConfig is null) { q.WriteByte(QuantumProtocol.RuntimeConfig); q.WriteBool(true); q.WriteByteArray(null); }
            _host.Send(_room, actor, QuantumProtocol.ProtocolEvent, q.ToArray(), true);
            _deferredStarts.Add(actor);
            return;
        }
        if (!_started)
        {
            _started = true;
            _clockRunning = false;
            _startedAt = _host.Now;
            _startTime = _startedAt;
            _confirmedTick = StartTick - 1;
            Log.Info("Quantum", $"{Redact.Room(_room)} simulation started by actor {actor} at tick {StartTick}");
        }
        if (!_startedActors.Add(actor)) return;
        var w = new QuantumBitWriter();
        w.WriteByte(QuantumProtocol.SimulationStart);
        w.WriteBool(false);                     // Reconnect
        w.WriteDouble(SimTime(_host.Now));      // ServerTime (simulation-relative seconds)
        w.WriteByteArray(_runtimeConfig);
        w.WriteBitsFrom(new QuantumBitReader(_sessionConfig), 0, _sessionConfigBits);
        _host.Send(_room, actor, QuantumProtocol.ProtocolEvent, w.ToArray(), true);
    }

    private double SimTime(double now) =>
        (_initialTick > 0 ? _initialTick : _rollbackWindow) / (double)_updateFps + (_clockRunning ? Math.Max(0.0, now - _startTime) : 0.0);

    private void EnsureClockRunning()
    {
        if (!_started || _clockRunning) return;
        _clockRunning = true;
        _startTime = _host.Now;
        Log.Info("Quantum", $"{Redact.Room(_room)} tick clock started");
    }

    private readonly HashSet<int> _deferredStarts = new();

    // --- inputs (event 102) ---

    /// <summary>A client's input packet: back-to-back records of u8 player index, u32 tick, data
    /// (presence bit + u16 length + bytes), one rpc bit (always 0 from the client), 8-bit flags.</summary>
    internal void OnInputs(int actor, byte[] payload)
    {
        EnsureClockRunning();
        var r = new QuantumBitReader(payload);
        while (r.BitsLeft >= 8 + 32 + 1 + 1 + 8)
        {
            var index = r.ReadByte();
            var tick = r.ReadInt();
            byte[]? data = null;
            if (r.ReadBool()) data = r.ReadBytes((int)r.ReadBits(16));
            if (r.ReadBool()) { r.ReadBytes((int)r.ReadBits(16)); }   // an rpc here is a client bug; skip it
            var flags = r.ReadByte();
            var slot = SlotOf(actor, index);
            if (slot < 0 || tick <= _confirmedTick) continue;
            if (!_pending.TryGetValue(tick, out var perSlot)) _pending[tick] = perSlot = new();
            perSlot.TryAdd(slot, new TickInput(data, null, flags));
        }
    }

    private int SlotOf(int actor, int index)
    {
        if (!_slotsByActor.TryGetValue(actor, out var slots)) return -1;
        // The client names its player by local index or by its global slot; accept either.
        if (Array.IndexOf(slots, index) >= 0) return index;
        return index >= 0 && index < slots.Length ? slots[index] : -1;
    }

    internal void Leave(int actor)
    {
        if (_slotsByActor.Remove(actor, out var slots))
            foreach (var s in slots) { _actorBySlot.Remove(s); _last.Remove(s); }
        _startedActors.Remove(actor);
    }

    internal void Tick(double now)
    {
        foreach (var a in _deferredStarts.ToArray())
            if (_sessionConfig is not null && _runtimeConfig is not null) { _deferredStarts.Remove(a); HandleStartRequest(a); }
        if (!_started || _startedActors.Count == 0) return;
        if (!_clockRunning)
        {
            if (now - _startedAt < 5.0) return;
            _clockRunning = true;
            _startTime = now;
            Log.Info("Quantum", $"{Redact.Room(_room)} tick clock started (fallback)");
        }
        var serverTick = (StartTick - 1) + (int)((now - _startTime) * _updateFps);
        var blocks = new List<(int Tick, byte[] Block)>();
        while (_confirmedTick < serverTick)
        {
            var t = _confirmedTick + 1;
            _pending.TryGetValue(t, out var have);
            var allIn = _actorBySlot.Keys.All(s => have is not null && have.ContainsKey(s));
            if (!allIn && t > serverTick - _host.HardTolerance) break;
            blocks.Add((t, EncodeTick(t, have)));
            _pending.Remove(t);
            _confirmedTick = t;
        }
        if (blocks.Count == 0) return;
        foreach (var (t, b) in blocks)
        {
            _recentBlocks.AddLast(b);
            if (_recentBlocks.Count > 8) _recentBlocks.RemoveFirst();
            _history[t] = b;
            _history.Remove(t - 256);
        }
        Broadcast(_recentBlocks.ToList());
    }

    private void ResendMissing(int actor, List<int> wanted)
    {
        var blocks = new List<byte[]>();
        foreach (var t in wanted.OrderBy(x => x))
            if (_history.TryGetValue(t, out var b)) blocks.Add(b);
        if (blocks.Count == 0)
        {
            if (_recentBlocks.Count == 0) return;
            _host.Send(_room, actor, QuantumProtocol.InputEvent, Packet(_recentBlocks.ToList()), false);
            return;
        }
        for (var i = 0; i < blocks.Count; i += 8)
            _host.Send(_room, actor, QuantumProtocol.InputEvent, Packet(blocks.GetRange(i, Math.Min(8, blocks.Count - i))), false);
    }

    private void Broadcast(List<byte[]> blocks)
    {
        var packet = Packet(blocks);
        foreach (var actor in _startedActors) _host.Send(_room, actor, QuantumProtocol.InputEvent, packet, false);
    }

    private byte[] Packet(List<byte[]> blocks)
    {
        var w = new QuantumBitWriter();
        // DeterministicTickInputEncodeHeader.
        w.WriteBits(100, 32);                       // MaxPing
        w.WriteDouble(SimTime(_host.Now));          // ServerTime (simulation-relative seconds)
        w.WriteDouble(1.0);                         // ServerTimeScale
        w.WriteByte((byte)_playerCount);
        w.WriteBool(_fixedSizeEnabled);
        if (_fixedSizeEnabled) w.WriteBits((ulong)_fixedSize, 10);
        foreach (var b in blocks)
        {
            w.AlignToByte();
            w.WriteBytes(b);
        }
        return w.ToArray();
    }

    /// <summary>One confirmed tick: u32 tick, 1 bit complete, the received mask, then each player's input.</summary>
    private byte[] EncodeTick(int tick, Dictionary<int, TickInput>? have)
    {
        var w = new QuantumBitWriter();
        w.WriteInt(tick);
        w.WriteBool(true);                          // complete: every slot is in the mask
        var n = Math.Max(1, _playerCount);
        ulong mask = n >= 64 ? ulong.MaxValue : (1UL << n) - 1;
        if (n > 32) { w.WriteBits(mask & 0xFFFFFFFF, 32); w.WriteBits(mask >> 32, 32); }
        else w.WriteBits(mask, n);
        for (var slot = 0; slot < n; slot++)
        {
            TickInput input;
            if (have is not null && have.TryGetValue(slot, out var got)) input = got;
            else if (_actorBySlot.ContainsKey(slot) && _last.TryGetValue(slot, out var prev))
                input = prev with { Rpc = null, Flags = prev.Flags | QuantumProtocol.FlagReplacedByServer };
            else if (_actorBySlot.ContainsKey(slot)) input = new TickInput(null, null, QuantumProtocol.FlagReplacedByServer);
            else input = new TickInput(null, null, QuantumProtocol.FlagRepeatable | QuantumProtocol.FlagPlayerNotPresent);

            if (_rpcs.TryGetValue(slot, out var q) && q.Count > 0)
            {
                var (rpc, command) = q.Dequeue();
                input = input with { Rpc = rpc, Flags = command ? input.Flags | QuantumProtocol.FlagCommand : input.Flags & ~QuantumProtocol.FlagCommand };
            }
            if (have is not null && have.ContainsKey(slot)) _last[slot] = input with { Rpc = null, Flags = input.Flags & ~QuantumProtocol.FlagCommand };

            // SerializeForDecoder.
            var empty = input.Flags == (QuantumProtocol.FlagRepeatable | QuantumProtocol.FlagPlayerNotPresent) && input.Data is null && input.Rpc is null;
            w.WriteBool(empty);
            if (empty) continue;
            if (_fixedSizeEnabled && _fixedSize >= 1)
            {
                w.WriteBool(true);
                var fixedData = new byte[_fixedSize];
                input.Data?.AsSpan(0, Math.Min(_fixedSize, input.Data.Length)).CopyTo(fixedData);
                w.WriteBytes(fixedData);
            }
            else w.WriteByteArray(input.Data ?? Array.Empty<byte>());
            w.WriteByteArray(input.Rpc);
            w.WriteBits((ulong)(input.Flags & 0xF), 4);
        }
        return w.ToArray();
    }
}
