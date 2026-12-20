using System.Collections.Concurrent;
using OpenPak.Photon;
using OpenPak.Server.Core;

namespace OpenPak.Server.LoadBalancing;

/// <summary>An in-memory game room and its membership. Persistence is out of scope for Phase 1.</summary>
public sealed class Room
{
    /// <summary>The name the client gave the room: what clients, presence, federation and logs see.</summary>
    public required string Name { get; init; }

    /// <summary>The registry key: <see cref="Name"/> inside its (AppId, AppVersion) namespace. See
    /// <see cref="RoomRegistry.KeyFor"/>.</summary>
    public required string Key { get; init; }

    /// <summary>The Photon AppId (param 224) of the clients this room belongs to; empty when they sent none.</summary>
    public string AppId { get; init; } = "";

    /// <summary>The AppVersion (param 220) of the clients this room belongs to; empty when they sent none.</summary>
    public string AppVersion { get; init; } = "";
    /// <summary>Whether the room creator asked Photon to publish each actor's UserId in ActorProperties[253].</summary>
    public bool PublishUserId { get; set; }
    /// <summary>Whether OpSetProperties broadcasts EvPropertiesChanged back to the sender too (RoomOptionFlags 0x20).</summary>
    public bool BroadcastPropsChangeToAll { get; set; }
    public Dictionary<byte, object> Properties { get; } = new();
    public List<int> ActorNumbers { get; } = new();
    private int _nextActor;

    private readonly object _propsLock = new();
    private readonly Dictionary<object, object> _gameProps = new();
    private readonly Dictionary<int, Dictionary<object, object>> _actorProps = new();

    public int AddActor()
    {
        var actor = Interlocked.Increment(ref _nextActor);
        // Real actor numbers must stay below the bot range so their viewID blocks (actor*1000) never
        // overlap; this also catches the (absurd, ~2^31 joins) wraparound to a negative number.
        if (actor <= 0 || actor >= Bots.BotManager.BotActorBase)
            throw new InvalidOperationException($"Room '{Name}' exhausted its actor-number space ({actor})");
        lock (ActorNumbers) ActorNumbers.Add(actor);
        return actor;
    }

    /// <summary>Drops a departed actor so occupancy, the join-response actor list and the
    /// lowest-actor master hint stay truthful. Actor numbers are never reused.</summary>
    public void RemoveActor(int actor)
    {
        lock (ActorNumbers) ActorNumbers.Remove(actor);
        lock (_propsLock) _actorProps.Remove(actor);
    }

    /// <summary>
    /// Merges a property set into the room. With <paramref name="actorNr"/>, the values are that
    /// actor's player properties; without it, they are the shared game properties. This is how
    /// OpSetProperties (op 252) persists in-room state so later joiners / GetProperties see it.
    /// Keys/values are stored as-is (Photon's loosely-typed hashtable entries).
    /// </summary>
    public void SetProperties(int? actorNr, System.Collections.IDictionary props)
    {
        lock (_propsLock)
        {
            var target = actorNr is int nr
                ? (_actorProps.TryGetValue(nr, out var ap) ? ap : _actorProps[nr] = new())
                : _gameProps;
            List<object>? sticky = null;
            foreach (System.Collections.DictionaryEntry e in props)
            {
                if (e.Key is null) continue;
                // Sticky game property: Outbound's host writes knownPlayers=<saved list> and then
                // knownPlayers="" one millisecond later at host time. A joining client keeps NO local
                // character save (verified with FS tracing: "Save and Quit" writes only settings); it
                // decides new-vs-returning from the room snapshot at join, and the host only
                // re-broadcasts the list when it changes (never for a returning player). Keep the
                // non-empty list; the caller's hashtable is patched so any broadcast carries it too.
                // (First try of this was blamed for the host losing its own player list; that was the
                // PlayerData clobber fixed in FusionServerFactory, not this rule.)
                if (actorNr is null && e.Key is "knownPlayers" && e.Value is "" &&
                    target.TryGetValue(e.Key, out var cur) && cur is string s && s.Length > 0)
                {
                    (sticky ??= new()).Add(e.Key);
                    continue;
                }
                target[e.Key] = e.Value!;
            }
            if (sticky is not null) foreach (var k in sticky) props[k] = target[k];
        }
    }

    /// <summary>The room's current MasterClient actor number (explicit MasterClientId property if
    /// still in the room, otherwise the lowest active actor number), or null if the room is empty.</summary>
    public int? MasterClientId
    {
        get
        {
            int[] actors;
            lock (ActorNumbers) actors = ActorNumbers.ToArray();
            if (actors.Length == 0) return null;
            lock (_propsLock)
            {
                if (_gameProps.TryGetValue(PhotonCodes.RoomProperty.MasterClientId, out var v)
                    && v is int id && Array.IndexOf(actors, id) >= 0)
                    return id;
            }
            return actors.Min();
        }
    }

    /// <summary>Snapshot of the game (shared) properties.</summary>
    public IReadOnlyDictionary<object, object> GameProperties
    {
        get { lock (_propsLock) return new Dictionary<object, object>(_gameProps); }
    }

    /// <summary>Snapshot of one actor's player properties, or empty if none set.</summary>
    public IReadOnlyDictionary<object, object> ActorProperties(int actorNr)
    {
        lock (_propsLock)
            return _actorProps.TryGetValue(actorNr, out var ap)
                ? new Dictionary<object, object>(ap) : new Dictionary<object, object>();
    }

    /// <summary>Snapshot of all active actors' player properties, keyed by actor number (Photon's
    /// JoinGame/CreateGame response ParameterCode.PlayerProperties = 249 shape).</summary>
    public Dictionary<int, Dictionary<object, object>> AllActorProperties()
    {
        int[] actors;
        lock (ActorNumbers) actors = ActorNumbers.ToArray();
        var result = new Dictionary<int, Dictionary<object, object>>();
        lock (_propsLock)
        {
            foreach (var actor in actors)
            {
                if (_actorProps.TryGetValue(actor, out var ap) && ap.Count > 0)
                    result[actor] = new Dictionary<object, object>(ap);
            }
        }
        return result;
    }
}

/// <summary>Tracks rooms shared across the Master and Game server roles.</summary>
public sealed class RoomRegistry
{
    private readonly ConcurrentDictionary<string, Room> _rooms = new();
    private readonly ConcurrentDictionary<string, RoomSession> _sessions = new();
    private readonly Func<EventContext, RelayVerdict>? _relayPolicy;
    private readonly GameModeRegistry _modes;

    /// <param name="relayPolicy">The live relay decision for every in-room event (the plugin manager wires
    /// <c>PluginManager.Evaluate</c> here; authority/anti-cheat and game-mode logic live in plugins). It is
    /// evaluated per event — not baked into the chain — so plugins can be enabled / disabled / loaded /
    /// unloaded at runtime with immediate effect and no lingering references. When null the relay is pure
    /// pass-through — the vanilla server.</param>
    /// <param name="modes">Shared game-mode/team state, used by the game-mode plugin and the bot soak.</param>
    public RoomRegistry(Func<EventContext, RelayVerdict>? relayPolicy = null, GameModeRegistry? modes = null)
    {
        _relayPolicy = relayPolicy;
        _modes = modes ?? new GameModeRegistry();
    }

    /// <summary>The shared game-mode/team state, so the bot soak and game-mode plugin share one map.</summary>
    public GameModeRegistry Modes => _modes;

    /// <summary>
    /// The registry key for a room, which is what keeps game versions apart. Real Photon Cloud keeps
    /// every (AppId, AppVersion) pair in its own world: rooms, lobbies and room lists never cross it, so
    /// two builds of one game with the same room name are two rooms. Every registry, session, plugin and
    /// Fusion lookup goes by this key; the room's public <see cref="Room.Name"/> is unchanged.
    ///
    /// A client that sends neither value keys by its bare name, exactly as before versions counted (and
    /// as configured realms and the bot soak still do). Otherwise the key is
    /// <c>[appId/appVersion] name</c>, readable in a log line that missed <see cref="PublicName"/>. A bare
    /// name never starts with '[', and the delimiters inside an AppId ('/', ']') or AppVersion (']') become
    /// '_', which real values never contain, so the key parses back unambiguously. Both values are
    /// client-asserted: this separates versions, it does not secure them.
    /// </summary>
    public static string KeyFor(string? appId, string? appVersion, string name)
    {
        appId = (appId ?? "").Replace('/', '_').Replace(']', '_');
        appVersion = (appVersion ?? "").Replace(']', '_');
        if (appId.Length == 0 && appVersion.Length == 0 && !name.StartsWith('[')) return name;
        return $"[{appId}/{appVersion}] {name}";
    }

    /// <summary>The AppId (param 224) and AppVersion (param 220) an Authenticate request carries, each null
    /// when absent or not a string.</summary>
    public static (string? AppId, string? AppVersion) AppOf(OperationRequest request) => (
        request.Parameters.TryGetValue(PhotonCodes.Param.ApplicationId, out var appId) ? appId as string : null,
        request.Parameters.TryGetValue(PhotonCodes.Param.AppVersion, out var appVersion) ? appVersion as string : null);

    /// <summary>The public room name inside a key from <see cref="KeyFor"/>, for anything shown to people.</summary>
    public static string PublicName(string key) => ParseKey(key).Name;

    private static (string AppId, string AppVersion, string Name) ParseKey(string key)
    {
        if (!key.StartsWith('[')) return ("", "", key);
        int close = key.IndexOf("] ", StringComparison.Ordinal);
        if (close < 0) return ("", "", key);
        var space = key[1..close];
        int slash = space.IndexOf('/');
        if (slash < 0) return ("", "", key);
        return (space[..slash], space[(slash + 1)..], key[(close + 2)..]);
    }

    public Room GetOrCreate(string key) => _rooms.GetOrAdd(key, k =>
    {
        var (appId, appVersion, name) = ParseKey(k);
        return new Room { Key = k, Name = name, AppId = appId, AppVersion = appVersion };
    });
    public Room? Find(string key) => _rooms.TryGetValue(key, out var r) ? r : null;
    public IReadOnlyCollection<Room> All => (IReadOnlyCollection<Room>)_rooms.Values;

    /// <summary>Removes a dynamic room (and its relay session) when no actors remain, so dead rooms
    /// do not linger in lobby listings, leak memory, or preserve stale creator properties / actor
    /// counters if the same room code is hosted again later.</summary>
    public bool RemoveIfEmpty(string key)
    {
        if (!_rooms.TryGetValue(key, out var room)) return false;
        lock (room.ActorNumbers)
        {
            if (room.ActorNumbers.Count > 0) return false;
        }
        if (!_rooms.TryRemove(new KeyValuePair<string, Room>(key, room))) return false;
        if (_sessions.TryGetValue(key, out var session) && session.Count == 0)
            _sessions.TryRemove(new KeyValuePair<string, RoomSession>(key, session));
        return true;
    }

    /// <summary>Resolves an operator-typed room/realm name to the key of the room it names, tolerating dash
    /// variants (ASCII hyphen vs Unicode en/em-dash — the live room name carries an em-dash a console code
    /// page can't type), case, and whitespace. Matches the public name (or an exact key). When builds of
    /// different versions share a name, the first match wins. Returns null if none matches. Console
    /// commands should resolve through this before <see cref="Find"/>/<see cref="FindSession"/>.</summary>
    public string? ResolveName(string input)
    {
        if (_rooms.ContainsKey(input)) return input;             // exact, fast path
        var want = Normalize(input);
        foreach (var room in _rooms.Values)
            if (Normalize(room.Name) == want) return room.Key;
        return null;

        static string Normalize(string s)
        {
            var sb = new System.Text.StringBuilder(s.Length);
            bool prevSpace = false;
            foreach (var ch in s.Trim())
            {
                char c = ch is '‐' or '‑' or '‒' or '–' or '—' or '―' ? '-' : ch;
                if (char.IsWhiteSpace(c)) { if (prevSpace) continue; prevSpace = true; sb.Append(' '); }
                else { prevSpace = false; sb.Append(char.ToLowerInvariant(c)); }
            }
            return sb.ToString();
        }
    }

    /// <summary>Keys of the rooms known to the registry (snapshot), for inspection commands. A key is the
    /// room's name unless its clients sent an AppId/AppVersion; show <see cref="PublicName"/> of it.</summary>
    public IReadOnlyCollection<string> RoomNames => _rooms.Keys.ToArray();

    /// <summary>The relay session for a room WITHOUT creating one — for inspection that must not
    /// materialize empty sessions. Returns null if no session exists yet.</summary>
    public RoomSession? FindSession(string key) => _sessions.TryGetValue(key, out var s) ? s : null;

    /// <summary>The relay session for a room, created on first use. Its chain is a single interceptor that
    /// defers to the live relay policy (the plugin manager) on every event, so toggling / loading /
    /// unloading plugins takes effect without rebuilding the session. With no policy it is pure
    /// pass-through — the vanilla relay.</summary>
    public RoomSession Session(string key) =>
        _sessions.GetOrAdd(key, n =>
        {
            IEventInterceptor relay = _relayPolicy is null
                ? new PassthroughInterceptor()
                : new DelegatingInterceptor(_relayPolicy);
            return new RoomSession(n, new InterceptorChain(new[] { relay }));
        });
}

/// <summary>Adapts a per-event relay policy delegate (the plugin manager's live evaluation) into an
/// <see cref="IEventInterceptor"/>, so the room's chain holds no plugin instances and never needs
/// rebuilding when plugins change.</summary>
internal sealed class DelegatingInterceptor : IEventInterceptor
{
    private readonly Func<EventContext, RelayVerdict> _policy;
    public DelegatingInterceptor(Func<EventContext, RelayVerdict> policy) => _policy = policy;
    public RelayVerdict Intercept(EventContext ctx) => _policy(ctx);
}
