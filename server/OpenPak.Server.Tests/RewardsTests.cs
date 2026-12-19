using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Threading.Tasks;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using OpenPak.Photon;
using OpenPak.Server.Data;
using OpenPak.Server.Core;
using OpenPak.Server.LoadBalancing;
using Xunit;

namespace OpenPak.Server.Tests;

public class RewardsTests
{
    static readonly DateTime T0 = new(2026, 11, 3, 12, 0, 0, DateTimeKind.Utc);
    static ClockRoom Room(string id, params string[] subjects) => new(id, "game_sessions.outbound", subjects);

    [Fact]
    public void Parse_maps_appids_case_insensitively_to_metrics()
    {
        var map = PhotonRewards.Parse("AAA-1=Outbound, bbb-2=moving-out-2 ,junk,=x,y=");
        Assert.Equal(2, map.Count);
        Assert.Equal("game_sessions.outbound", map["aaa-1"]);
        Assert.Equal("game_sessions.moving-out-2", map["BBB-2"]);
        Assert.Empty(PhotonRewards.Parse(null));
    }

    [Fact]
    public void SessionMin_default_and_override()
    {
        Assert.Equal(TimeSpan.FromMinutes(3), PhotonRewards.SessionMin(null));
        Assert.Equal(TimeSpan.FromSeconds(90), PhotonRewards.SessionMin("90s"));
        Assert.Equal(TimeSpan.FromMinutes(5), PhotonRewards.SessionMin("5m"));
        Assert.Equal(TimeSpan.FromMinutes(3), PhotonRewards.SessionMin("nonsense"));
    }

    [Fact]
    public void Alone_never_counts_and_two_players_count_after_three_minutes_once()
    {
        var c = new SessionClock(TimeSpan.FromMinutes(3));
        Assert.Empty(c.Tick(T0, new[] { Room("r@1", "a") }));
        Assert.Empty(c.Tick(T0.AddMinutes(10), new[] { Room("r@1", "a") }));
        Assert.Empty(c.Tick(T0.AddMinutes(11), new[] { Room("r@1", "a", "b") }));
        Assert.Empty(c.Tick(T0.AddMinutes(13), new[] { Room("r@1", "a", "b") }));
        var ev = c.Tick(T0.AddMinutes(14), new[] { Room("r@1", "a", "b") });
        Assert.Equal(2, ev.Count);
        Assert.Contains(ev, e => e.EventId == "game_sessions.outbound:r@1:switch:a");
        Assert.Empty(c.Tick(T0.AddMinutes(20), new[] { Room("r@1", "a", "b") }));
    }

    [Fact]
    public void Leaving_resets_the_clock_and_a_return_does_not_double_count()
    {
        var c = new SessionClock(TimeSpan.FromMinutes(3));
        c.Tick(T0, new[] { Room("r", "a", "b") });
        c.Tick(T0.AddMinutes(2), new[] { Room("r", "a", "b") });
        c.Tick(T0.AddMinutes(2.5), new[] { Room("r", "a") });                  // b left: resets both
        Assert.Empty(c.Tick(T0.AddMinutes(4), new[] { Room("r", "a", "b") })); // clock restarts
        Assert.Empty(c.Tick(T0.AddMinutes(6), new[] { Room("r", "a", "b") }));
        Assert.Equal(2, c.Tick(T0.AddMinutes(7), new[] { Room("r", "a", "b") }).Count);
        c.Tick(T0.AddMinutes(8), new[] { Room("r", "a") });
        Assert.Empty(c.Tick(T0.AddMinutes(20), new[] { Room("r", "a", "b") }));
        Assert.Empty(c.Tick(T0.AddMinutes(30), new[] { Room("r", "a", "b") }));
    }

    [Fact]
    public void Unmapped_players_do_not_count_as_the_other_player()
    {
        var c = new SessionClock(TimeSpan.Zero);
        Assert.Empty(c.Tick(T0, new[] { Room("r", "a", "") }));
        Assert.Empty(c.Tick(T0.AddMinutes(9), new[] { Room("r", "a", "") }));
    }

    static PeerConnection Peer(string userId, string appId) =>
        new("t", new IPEndPoint(IPAddress.Loopback, 0), new NullHandler(), (_, _) => { }) { SteamId = userId, AppId = appId };

    [Fact]
    public async Task Watcher_resolves_accounts_skips_unmapped_apps_and_unknown_identities()
    {
        var reg = new RoomRegistry();
        var ids = new AccountIdentityRegistry();
        var ua = ids.Register("bsdid:a"); var ub = ids.Register("bsdid:b"); var uz = ids.Register("bsdid:unknown");
        var key = RoomRegistry.KeyFor("app-1", "1", "room");
        var room = reg.GetOrCreate(key);
        var sess = reg.Session(key);
        sess.Join(1, Peer(ua, "app-1")); sess.Join(2, Peer(ub, "app-1")); sess.Join(3, Peer(uz, "app-1"));
        var other = RoomRegistry.KeyFor("app-9", "1", "other");   // an AppId with no metric
        reg.GetOrCreate(other);
        reg.Session(other).Join(1, Peer(ua, "app-9")); reg.Session(other).Join(2, Peer(ub, "app-9"));

        var now = T0;
        var sent = new List<SessionEvent>();
        var w = new RewardsWatcher(reg, ids, PhotonRewards.Parse("app-1=outbound"), TimeSpan.FromMinutes(3),
            id => Task.FromResult<string?>(id switch { "bsdid:a" => "baas-a", "bsdid:b" => "baas-b", _ => null }),
            sent.Add, () => now);
        await w.TickAsync();
        now = T0.AddMinutes(3.5);
        await w.TickAsync();
        var sessions = sent.Where(e => e.Metric == "game_sessions.outbound").ToList();
        Assert.Equal(2, sessions.Count);
        Assert.All(sessions, e => Assert.StartsWith("game_sessions.outbound:room@", e.EventId));
        Assert.Equal(new[] { "baas-a", "baas-b" }, sessions.Select(e => e.Subject).OrderBy(s => s).ToArray());
        var hosted = Assert.Single(sent, e => e.Metric == "outbound_sessions_hosted");
        Assert.Equal("baas-a", hosted.Subject);
        now = T0.AddMinutes(9);
        await w.TickAsync();
        Assert.Equal(3, sent.Count);
    }

    sealed class Factory(SqliteConnection c) : IDbContextFactory<OpenPakDbContext>
    {
        public OpenPakDbContext CreateDbContext() => new(new DbContextOptionsBuilder<OpenPakDbContext>().UseSqlite(c).Options);
    }

    [Fact]
    public async Task Restart_keeps_clock_event_ids_identities_and_unsent_events()
    {
        var conn = new SqliteConnection("DataSource=:memory:"); conn.Open();   // the "disk": outlives each boot
        var reg = new RoomRegistry();
        var ids = new AccountIdentityRegistry();
        var ua = ids.Register("bsdid:a"); var ub = ids.Register("bsdid:b");
        var key = RoomRegistry.KeyFor("app-1", "1", "room");
        reg.GetOrCreate(key);
        void Fill() { var se = reg.Session(key); se.Join(1, Peer(ua, "app-1")); se.Join(2, Peer(ub, "app-1")); }
        Fill();
        var calls = 0;
        Func<string, Task<string?>> resolve = id => { calls++; return Task.FromResult<string?>("baas-" + id[^1]); };
        var map = PhotonRewards.Parse("app-1=outbound");

        // boot 1: two minutes in, then the server stops
        var now = T0; var first = new List<SessionEvent>();
        var w1 = new RewardsWatcher(reg, ids, map, TimeSpan.FromMinutes(3), resolve, first.Add, () => now, new SqlRewardsStore(new Factory(conn)));
        await w1.TickAsync(); now = T0.AddMinutes(2); await w1.TickAsync();
        Assert.Empty(first); Assert.Equal(2, calls);

        // boot 2, 30 s later: players are back, nothing is looked up again, the clock goes on
        now = T0.AddMinutes(2.5);
        var second = new List<SessionEvent>();
        var w2 = new RewardsWatcher(reg, ids, map, TimeSpan.FromMinutes(3), resolve, second.Add, () => now, new SqlRewardsStore(new Factory(conn)));
        now = T0.AddMinutes(3.5); await w2.TickAsync();
        Assert.Equal(2, calls);
        var sessionEvents = second.Where(e => e.Metric == "game_sessions.outbound").ToList();
        Assert.Equal(2, sessionEvents.Count);
        var firstIds = sessionEvents.Select(e => e.EventId).OrderBy(x => x).ToArray();
        Assert.All(firstIds, i => Assert.StartsWith("game_sessions.outbound:room@" + new DateTimeOffset(T0).ToUnixTimeSeconds() + ":switch:", i));
        var hostedEv = Assert.Single(second, e => e.Metric == "outbound_sessions_hosted");
        Assert.Equal("baas-a", hostedEv.Subject);
        Assert.Equal("room@" + new DateTimeOffset(T0).ToUnixTimeSeconds(), hostedEv.RoomId);

        // boot 3: already counted, never again, even though the registry was empty for a while
        now = T0.AddMinutes(6);
        var third = new List<SessionEvent>();
        var w3 = new RewardsWatcher(reg, ids, map, TimeSpan.FromMinutes(3), resolve, third.Add, () => now, new SqlRewardsStore(new Factory(conn)));
        await w3.TickAsync(); now = T0.AddMinutes(12); await w3.TickAsync(); now = T0.AddMinutes(20); await w3.TickAsync();
        Assert.Empty(third);
    }

    sealed class Down : HttpMessageHandler
    {
        public bool Up; public int Posts;
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage r, System.Threading.CancellationToken ct)
        { Posts++; return Task.FromResult(new HttpResponseMessage(Up ? System.Net.HttpStatusCode.OK : System.Net.HttpStatusCode.ServiceUnavailable)); }
    }

    [Fact]
    public async Task Unsent_events_survive_a_restart_and_go_out_once_rewards_is_back()
    {
        var conn = new SqliteConnection("DataSource=:memory:"); conn.Open();
        var h = new Down();
        var e1 = new RewardsEmitter(new HttpClient(h), "http://rewards", "k", new SqlRewardsStore(new Factory(conn)), TimeSpan.FromMilliseconds(20));
        e1.Enqueue(new SessionEvent("game_sessions.outbound:r@1:switch:a", "game_sessions.outbound", "r@1", "a", DateTime.UtcNow));
        await Task.Delay(150);
        await e1.DisposeAsync();
        Assert.True(h.Posts > 0);

        h.Up = true;
        var e2 = new RewardsEmitter(new HttpClient(h), "http://rewards", "k", new SqlRewardsStore(new Factory(conn)), TimeSpan.FromMilliseconds(20));
        Assert.Equal(1, e2.Pending);
        for (var i = 0; i < 100 && e2.Pending > 0; i++) await Task.Delay(50);
        Assert.Equal(0, e2.Pending);
        await e2.DisposeAsync();
        var e3 = new RewardsEmitter(new HttpClient(h), "http://rewards", "k", new SqlRewardsStore(new Factory(conn)), TimeSpan.FromMilliseconds(20));
        Assert.Equal(0, e3.Pending);
        await e3.DisposeAsync();
    }

    sealed class BaasStub : HttpMessageHandler
    {
        public string? SeenKey;
        public HttpStatusCode Status = HttpStatusCode.OK;
        public string Body = "{\"baas_user_id\":\"00aa11bb22cc33dd\"}";
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage r, System.Threading.CancellationToken ct)
        {
            SeenKey = r.Headers.TryGetValues("X-Internal-Key", out var v) ? v.Single() : null;
            return Task.FromResult(new HttpResponseMessage(Status) { Content = new StringContent(Body) });
        }
    }

    [Fact]
    public async Task BaasResolver_sends_internal_key_and_returns_null_on_401()
    {
        var stub = new BaasStub();
        var resolve = RewardsWatcher.BaasResolver(new HttpClient(stub), "http://nx-baas:20070/", "nx-secret");
        Assert.Equal("00aa11bb22cc33dd", await resolve("bsdid:x"));
        Assert.Equal("nx-secret", stub.SeenKey);

        stub.Status = HttpStatusCode.Unauthorized;
        Assert.Null(await resolve("bsdid:x"));
    }

    [Fact]
    public async Task Outbound_emits_hosted_full_convoy_and_distinct_biomes()
    {
        var reg = new RoomRegistry();
        var ids = new AccountIdentityRegistry();
        var u1 = ids.Register("bsdid:1"); var u2 = ids.Register("bsdid:2");
        var u3 = ids.Register("bsdid:3"); var u4 = ids.Register("bsdid:4");
        var key = RoomRegistry.KeyFor("ob-app", "1.3.7", "CAMP42");
        var room = reg.GetOrCreate(key);
        room.SetProperties(null, new Dictionary<object, object> { { "scene", "title" } }); // ignored menu scene
        var sess = reg.Session(key);
        sess.Join(1, Peer(u1, "ob-app"));
        sess.Join(2, Peer(u2, "ob-app"));
        sess.Join(3, Peer(u3, "ob-app"));

        var now = T0;
        var sent = new List<SessionEvent>();
        var w = new RewardsWatcher(reg, ids, PhotonRewards.Parse("ob-app=outbound"), TimeSpan.FromMinutes(3),
            id => Task.FromResult<string?>("sub-" + id[^1]), sent.Add, () => now);

        // 3 players in menu scene -> only game_sessions + hosted after 3m (no convoy, no biome)
        await w.TickAsync();
        now = T0.AddMinutes(3.5);
        await w.TickAsync();
        Assert.Equal(3, sent.Count(e => e.Metric == "game_sessions.outbound"));
        Assert.Single(sent, e => e.Metric == "outbound_sessions_hosted" && e.Subject == "sub-1");
        Assert.DoesNotContain(sent, e => e.Metric == "outbound_full_convoy");
        Assert.DoesNotContain(sent, e => e.Metric == "outbound_biomes_visited");

        // 4th player joins and host enters startingLevel -> after 3m, full convoy + starting biome fire
        sess.Join(4, Peer(u4, "ob-app"));
        room.SetProperties(null, new Dictionary<object, object> { { "scene", "startingLevel" } });
        now = T0.AddMinutes(4);
        await w.TickAsync();
        now = T0.AddMinutes(7.5);
        await w.TickAsync();
        Assert.Equal(4, sent.Count(e => e.Metric == "outbound_full_convoy"));
        Assert.Equal(4, sent.Count(e => e.Metric == "outbound_biomes_visited" && e.RoomId == "starting"));

        // Crew transitions to pacificCoast -> after 3m, coast biome fires for all 4
        room.SetProperties(null, new Dictionary<object, object> { { "scene", "pacificCoast" } });
        now = T0.AddMinutes(8);
        await w.TickAsync();
        now = T0.AddMinutes(11.5);
        await w.TickAsync();
        Assert.Equal(4, sent.Count(e => e.Metric == "outbound_biomes_visited" && e.RoomId == "coast"));
        Assert.Equal(1, sent.Count(e => e.Metric == "outbound_sessions_hosted"));
        Assert.Equal(4, sent.Count(e => e.Metric == "outbound_full_convoy"));
    }

    [Theory]
    [InlineData("startingLevel", "starting")]
    [InlineData("pacificCoast", "coast")]
    [InlineData("canyons", "canyons")]
    [InlineData("mountains", "mountains")]
    [InlineData("title", null)]
    [InlineData("loadingScreen", null)]
    [InlineData("custom-spoofed", null)]
    [InlineData(null, null)]
    public void OutboundBiome_allowlists_playable_scenes_only(string? scene, string? expected) =>
        Assert.Equal(expected, RewardsWatcher.OutboundBiome(scene));

    sealed class NullHandler : IOperationHandler
    {
        public void OnConnect(PeerConnection peer) { }
        public void OnOperationRequest(PeerConnection peer, OperationRequest request) { }
        public void OnDisconnect(PeerConnection peer) { }
    }
}
