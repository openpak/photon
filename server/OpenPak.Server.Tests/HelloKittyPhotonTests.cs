using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Text;
using System.Threading.Tasks;
using OpenPak.Photon;
using OpenPak.Server.Core;
using OpenPak.Server.LoadBalancing;
using Xunit;

namespace OpenPak.Server.Tests;

/// <summary>
/// End-to-end Photon Realtime protocol & Rewards tests for Hello Kitty Island Adventure
/// (Switch v3.1.8, AppId e13ef260-0318-4b36-8a4d-1dbc151f75f3):
///   - Custom auth params: platform=switch&amp;userId=&lt;stableId&gt;&amp;zz_token=&lt;jwt&gt;
///   - RoomOptions.PublishUserId (239) -> ActorProperties[253] (UserId) on JoinGame response and EvJoin
///   - RoomOptions.BroadcastPropsChangeToAll (RoomOptionFlags 191, bit 0x20)
///   - OpRaiseEvent with PActorNr (254) sender stamp, TargetActors (252), and PhotonCustomData payload
///   - RewardsWatcher emitting game_sessions.hello-kitty-island-adventure, hkia_sessions_hosted, hkia_sessions_visited
/// </summary>
public class HelloKittyPhotonTests
{
    private const string HkiaAppId = "e13ef260-0318-4b36-8a4d-1dbc151f75f3";
    private const string Secret = "test-secret";

    private sealed class NullHandler : IOperationHandler
    {
        public void OnConnect(PeerConnection peer) { }
        public void OnOperationRequest(PeerConnection peer, OperationRequest request) { }
        public void OnDisconnect(PeerConnection peer) { }
    }

    private sealed class Client
    {
        public PeerConnection Peer { get; } =
            new("hkia", new IPEndPoint(IPAddress.Loopback, 0), new NullHandler(), (_, _) => { });
        public List<OperationResponse> Responses { get; } = new();
        public List<EventData> Events { get; } = new();

        public Client()
        {
            Peer.OnResponse = Responses.Add;
            Peer.OnRaised = Events.Add;
        }
    }

    private static string MakeJwt(string bsdid)
    {
        static string B64(string s) => Convert.ToBase64String(Encoding.UTF8.GetBytes(s)).TrimEnd('=').Replace('+', '-').Replace('/', '_');
        return $"{B64("{\"alg\":\"none\"}")}.{B64($"{{\"bs:did\":\"{bsdid}\"}}")}.sig";
    }

    [Fact]
    public void AccountIdentityRegistry_honors_requested_userId_and_blocks_hijack()
    {
        var ids = new AccountIdentityRegistry();
        var authParams = $"platform=switch&userId=stable-host-001&zz_token={MakeJwt("dev-a")}";
        var token = AccountIdentityRegistry.ExtractToken(authParams);
        var reqUid = AccountIdentityRegistry.ExtractRequestedUserId(authParams);
        Assert.Equal("bsdid:dev-a", token);
        Assert.Equal("stable-host-001", reqUid);

        var assigned = ids.Register(token!, reqUid);
        Assert.Equal("stable-host-001", assigned);
        Assert.Equal("bsdid:dev-a", ids.Find("stable-host-001"));

        // A different OpenPak account trying to claim the same stableId falls back to openpak:<hash>.
        var attacker = ids.Register("bsdid:dev-b", "stable-host-001");
        Assert.StartsWith("openpak:", attacker);
        Assert.Equal("bsdid:dev-a", ids.Find("stable-host-001"));
    }

    [Fact]
    public void PublishUserId_and_RoomOwner_and_TargetActors_NetCode_relay_work_end_to_end()
    {
        var registry = new RoomRegistry();
        var ids = new AccountIdentityRegistry();
        var name = new NameServerHandler("127.0.0.1:5055", Secret, TestAccounts.Create(),
            allowAnonymousLan: true, accountIdentities: ids);
        var game = new GameServerHandler(Secret, registry, allowAnonymousLan: true);

        Client AuthGame(string bsdid, string stableId)
        {
            var nc = new Client();
            name.OnOperationRequest(nc.Peer, new OperationRequest(PhotonCodes.Op.Authenticate, new()
            {
                { PhotonCodes.Param.ApplicationId, HkiaAppId },
                { PhotonCodes.Param.AppVersion, "3.1.8" },
                { PhotonCodes.Param.ClientAuthenticationParams, $"platform=switch&userId={stableId}&zz_token={MakeJwt(bsdid)}" },
            }));
            var nameResp = nc.Responses[^1];
            Assert.Equal(0, nameResp.ReturnCode);
            Assert.Equal(stableId, nameResp.Parameters[PhotonCodes.Param.UserId]);
            var token = (string)nameResp.Parameters[PhotonCodes.Param.Secret];

            var gc = new Client();
            game.OnOperationRequest(gc.Peer, new OperationRequest(PhotonCodes.Op.Authenticate, new()
            {
                { PhotonCodes.Param.Secret, token },
            }));
            Assert.Equal(0, gc.Responses[^1].ReturnCode);
            Assert.Equal(stableId, gc.Peer.SteamId);
            return gc;
        }

        var host = AuthGame("dev-host", "host-stable-id");
        var guest1 = AuthGame("dev-guest1", "guest1-stable-id");
        var guest2 = AuthGame("dev-guest2", "guest2-stable-id");

        // Host creates room with PublishUserId=true, BroadcastPropsChangeToAll=true, RoomOwner=host-stable-id.
        game.OnOperationRequest(host.Peer, new OperationRequest(PhotonCodes.Op.CreateGame, new()
        {
            { PhotonCodes.Param.RoomName, "island-room-1" },
            { PhotonCodes.Param.PublishUserId, true },
            { PhotonCodes.Param.RoomOptionFlags, PhotonCodes.RoomOptionFlag.BroadcastPropsChangeToAll },
            { PhotonCodes.Param.GameProperties, new Dictionary<object, object> { { "RoomOwner", "host-stable-id" }, { PhotonCodes.RoomProperty.MaxPlayers, (byte)4 } } },
        }));
        Assert.Equal(0, host.Responses[^1].ReturnCode);

        // Guest 1 joins -> JoinGame response MUST carry actor 1's UserId (key 253) matching RoomOwner!
        game.OnOperationRequest(guest1.Peer, new OperationRequest(PhotonCodes.Op.JoinGame, new()
        {
            { PhotonCodes.Param.RoomName, "island-room-1" },
        }));
        var g1Resp = guest1.Responses[^1];
        Assert.Equal(0, g1Resp.ReturnCode);
        var gp = Assert.IsType<Dictionary<object, object>>(g1Resp.Parameters[PhotonCodes.Param.GameProperties]);
        Assert.Equal("host-stable-id", gp["RoomOwner"]);
        var ap = Assert.IsType<Dictionary<int, Dictionary<object, object>>>(g1Resp.Parameters[PhotonCodes.Param.PlayerProperties]);
        Assert.Equal("host-stable-id", ap[1][PhotonCodes.ActorProperty.UserId]);
        Assert.Equal("guest1-stable-id", ap[2][PhotonCodes.ActorProperty.UserId]);

        // Host's EvJoin for guest 1 carries guest 1's ActorProperties with UserId=guest1-stable-id.
        var hostJoinEv = host.Events.Last(e => e.Code == PhotonCodes.Event.Join);
        var joinedProps = Assert.IsType<Dictionary<object, object>>(hostJoinEv.Parameters[PhotonCodes.Param.PlayerProperties]);
        Assert.Equal("guest1-stable-id", joinedProps[PhotonCodes.ActorProperty.UserId]);

        // Guest 1 sets JoinKey -> EvPropertiesChanged reaches host AND guest 1 (BroadcastPropsChangeToAll=true).
        guest1.Events.Clear();
        host.Events.Clear();
        game.OnOperationRequest(guest1.Peer, new OperationRequest(PhotonCodes.Op.SetProperties, new()
        {
            { PhotonCodes.Param.ActorNr, 2 },
            { PhotonCodes.Param.Broadcast, true },
            { PhotonCodes.Param.Properties, new Dictionary<object, object> { { "JoinKey", "jk-99" } } },
        }));
        Assert.Contains(host.Events, e => e.Code == PhotonCodes.Event.PropertiesChanged && (int)e.Parameters[PhotonCodes.Param.TargetActorNr] == 2);
        Assert.Contains(guest1.Events, e => e.Code == PhotonCodes.Event.PropertiesChanged && (int)e.Parameters[PhotonCodes.Param.TargetActorNr] == 2);

        // Guest 2 joins, then Host sends NetCodePacket (EventCode 2) addressed ONLY to Guest 1 via TargetActors=[2].
        game.OnOperationRequest(guest2.Peer, new OperationRequest(PhotonCodes.Op.JoinGame, new()
        {
            { PhotonCodes.Param.RoomName, "island-room-1" },
        }));
        guest1.Events.Clear();
        guest2.Events.Clear();
        var netcodePacket = new PhotonCustomData(78, new byte[] { 1, 2, 3, 4 });
        game.OnOperationRequest(host.Peer, new OperationRequest(PhotonCodes.Op.RaiseEvent, new()
        {
            { PhotonCodes.Param.Code, (byte)2 },
            { PhotonCodes.Param.Data, netcodePacket },
            { PhotonCodes.Param.ActorList, new[] { 2 } },
        }));

        var g1NetEv = Assert.Single(guest1.Events, e => e.Code == 2);
        Assert.Equal(1, g1NetEv.Parameters[PhotonCodes.Param.ActorNr]);
        var payload = Assert.IsType<PhotonCustomData>(g1NetEv.Parameters[PhotonCodes.Param.Data]);
        Assert.Equal((byte)78, payload.Code);
        Assert.Equal(new byte[] { 1, 2, 3, 4 }, payload.Data);
        Assert.DoesNotContain(guest2.Events, e => e.Code == 2);
    }

    [Fact]
    public async Task RewardsWatcher_emits_hkia_hosted_and_visited_metrics()
    {
        var reg = new RoomRegistry();
        var ids = new AccountIdentityRegistry();
        var uHost = ids.Register("bsdid:host", "host-stable-id");
        var uGuest = ids.Register("bsdid:guest", "guest-stable-id");
        var key = RoomRegistry.KeyFor(HkiaAppId, "3.1.8", "island-visit-1");
        var room = reg.GetOrCreate(key);
        room.SetProperties(null, new Dictionary<object, object> { { "RoomOwner", "host-stable-id" } });
        var sess = reg.Session(key);
        sess.Join(1, new PeerConnection("h", new IPEndPoint(IPAddress.Loopback, 0), new NullHandler(), (_, _) => { }) { SteamId = uHost, AppId = HkiaAppId });
        sess.Join(2, new PeerConnection("g", new IPEndPoint(IPAddress.Loopback, 0), new NullHandler(), (_, _) => { }) { SteamId = uGuest, AppId = HkiaAppId });

        var now = new DateTime(2026, 12, 20, 0, 0, 0, DateTimeKind.Utc);
        var sent = new List<SessionEvent>();
        var watcher = new RewardsWatcher(reg, ids,
            PhotonRewards.Parse($"{HkiaAppId}=hello-kitty-island-adventure"),
            TimeSpan.FromMinutes(3),
            id => Task.FromResult<string?>(id == "bsdid:host" ? "baas-host" : "baas-guest"),
            sent.Add, () => now);

        await watcher.TickAsync();
        now = now.AddMinutes(3.5);
        await watcher.TickAsync();

        Assert.Equal(2, sent.Count(e => e.Metric == "game_sessions.hello-kitty-island-adventure"));
        Assert.Single(sent, e => e.Metric == "hkia_sessions_hosted" && e.Subject == "baas-host");
        Assert.DoesNotContain(sent, e => e.Metric == "hkia_sessions_hosted" && e.Subject == "baas-guest");
        Assert.Single(sent, e => e.Metric == "hkia_sessions_visited" && e.Subject == "baas-guest");
        Assert.DoesNotContain(sent, e => e.Metric == "hkia_sessions_visited" && e.Subject == "baas-host");
    }
}
