using System.Collections.Generic;
using OpenPak.Photon;
using OpenPak.Server.Data;
using OpenPak.Server.LoadBalancing;
using Xunit;

namespace OpenPak.Server.Tests;

/// <summary>
/// OpSetProperties (252) handling. Regression cover for the live "kicked back to main menu" bug:
/// the client sets its player properties in-room and, when the server answered -2 "Unknown
/// operation", PUN aborted the room. The server must accept the op (rc=0) and persist the values.
/// </summary>
public class SetPropertiesTests
{
    private static GameServerHandler Handler(out TestDb db, out RoomRegistry registry)
    {
        db = new TestDb();
        db.Context.Realms.Add(new Realm { Name = "co-op", IsEnabled = true });
        db.Context.SaveChanges();
        registry = new RoomRegistry();
        var h = new GameServerHandler("s", registry, allowAnonymousLan: true, realms: new RealmService(db.Context));
        h.EnterRoom(new OperationRequest(227, new() { { 255, "co-op" } }), null);   // room must exist
        return h;
    }

    private static OperationRequest SetProps(Dictionary<object, object> props, int? actorNr) =>
        new(252, actorNr is int nr
            ? new() { { 251, props }, { 254, nr }, { 250, true } }
            : new() { { 251, props }, { 250, true } });

    [Fact]
    public void SetProperties_is_accepted_with_success()
    {
        var h = Handler(out var db, out _);
        using (db)
        {
            var resp = h.SetProperties("co-op", senderActor: 1, SetProps(new() { { "Team", 1 } }, actorNr: 1));
            Assert.Equal(0, resp.ReturnCode);
            Assert.Null(resp.DebugMessage);
        }
    }

    [Fact]
    public void SetProperties_persists_actor_player_properties()
    {
        var h = Handler(out var db, out var registry);
        using (db)
        {
            h.SetProperties("co-op", senderActor: 1, SetProps(new() { { "Team", 2 }, { "PlayerLevel", 7 } }, actorNr: 1));
            var actorProps = registry.Find("co-op")!.ActorProperties(1);
            Assert.Equal(2, actorProps["Team"]);
            Assert.Equal(7, actorProps["PlayerLevel"]);
        }
    }

    [Fact]
    public void SetProperties_without_actor_sets_game_properties()
    {
        var h = Handler(out var db, out var registry);
        using (db)
        {
            h.SetProperties("co-op", senderActor: 1, SetProps(new() { { "Round", 3 } }, actorNr: null));
            Assert.Equal(3, registry.Find("co-op")!.GameProperties["Round"]);
        }
    }

    [Fact]
    public void SetProperties_keeps_non_empty_knownPlayers_over_an_empty_overwrite()
    {
        // Outbound's host writes knownPlayers=<saved list> then "" 1 ms later; a joining client has no
        // local character save and decides new-vs-returning from the room snapshot, so the list must
        // survive the empty overwrite. Other keys and genuinely new lists still overwrite.
        var h = Handler(out var db, out var registry);
        using (db)
        {
            h.SetProperties("co-op", senderActor: 1, SetProps(new() { { "knownPlayers", "abc=,def=" }, { "scene", "s" } }, actorNr: null));
            var second = new Dictionary<object, object> { { "knownPlayers", "" }, { "scene", "s2" } };
            h.SetProperties("co-op", senderActor: 1, SetProps(second, actorNr: null));
            var gp = registry.Find("co-op")!.GameProperties;
            Assert.Equal("abc=,def=", gp["knownPlayers"]);
            Assert.Equal("s2", gp["scene"]);
            Assert.Equal("abc=,def=", second["knownPlayers"]);      // broadcast payload patched to the kept value
            h.SetProperties("co-op", senderActor: 1, SetProps(new() { { "knownPlayers", "xyz=" } }, actorNr: null));
            Assert.Equal("xyz=", registry.Find("co-op")!.GameProperties["knownPlayers"]);
        }
    }

    [Fact]
    public void SetProperties_for_unknown_room_still_acknowledges()
    {
        // An ack (rc=0) keeps the client alive even if we can't resolve the room; failing here is
        // what caused the kick. (roomName null mirrors a peer whose Tag was never set.)
        var h = Handler(out var db, out _);
        using (db)
            Assert.Equal(0, h.SetProperties(null, senderActor: 1, SetProps(new() { { "Team", 1 } }, actorNr: 1)).ReturnCode);
    }

    [Fact]
    public void SetProperties_rejects_spoofing_another_actors_properties()
    {
        var h = Handler(out var db, out var registry);
        using (db)
        {
            // Actor 2 joins the existing room (actor 1 is already inside).
            h.EnterRoom(new OperationRequest(226, new() { { 255, "co-op" } }), null);
            h.SetProperties("co-op", senderActor: 1, SetProps(new() { { "Team", 1 } }, actorNr: 1));

            // Actor 2 tries to overwrite actor 1's properties -> denied (-3), actor 1 unchanged.
            var denied = h.SetProperties("co-op", senderActor: 2, SetProps(new() { { "Team", 99 } }, actorNr: 1));
            Assert.Equal(-3, denied.ReturnCode);
            Assert.NotNull(denied.DebugMessage);
            Assert.Equal(1, registry.Find("co-op")!.ActorProperties(1)["Team"]);

            // Actor 2 updating its own properties succeeds.
            var ok = h.SetProperties("co-op", senderActor: 2, SetProps(new() { { "Team", 2 } }, actorNr: 2));
            Assert.Equal(0, ok.ReturnCode);
            Assert.Equal(2, registry.Find("co-op")!.ActorProperties(2)["Team"]);
        }
    }

    [Fact]
    public void SetProperties_rejects_non_master_mutating_reserved_room_properties()
    {
        var h = Handler(out var db, out var registry);
        using (db)
        {
            // Actor 2 joins; actor 1 is MasterClient.
            h.EnterRoom(new OperationRequest(226, new() { { 255, "co-op" } }), null);

            foreach (var reservedKey in new[]
            {
                PhotonCodes.RoomProperty.MasterClientId,
                PhotonCodes.RoomProperty.MaxPlayers,
                PhotonCodes.RoomProperty.IsOpen,
                PhotonCodes.RoomProperty.IsVisible,
                PhotonCodes.RoomProperty.PropsListedInLobby,
                PhotonCodes.RoomProperty.PlayerTtl,
                PhotonCodes.RoomProperty.EmptyRoomTtl,
            })
            {
                var denied = h.SetProperties("co-op", senderActor: 2, SetProps(new() { { reservedKey, 2 } }, actorNr: null));
                Assert.Equal(-3, denied.ReturnCode);
                Assert.False(registry.Find("co-op")!.GameProperties.ContainsKey(reservedKey));
            }

            // Non-master can still update regular string game properties.
            var customOk = h.SetProperties("co-op", senderActor: 2, SetProps(new() { { "Round", 5 } }, actorNr: null));
            Assert.Equal(0, customOk.ReturnCode);
            Assert.Equal(5, registry.Find("co-op")!.GameProperties["Round"]);

            // Master client (actor 1) can mutate reserved room properties.
            var masterOk = h.SetProperties("co-op", senderActor: 1, SetProps(new()
            {
                { PhotonCodes.RoomProperty.IsOpen, false },
                { PhotonCodes.RoomProperty.MaxPlayers, (byte)4 },
            }, actorNr: null));
            Assert.Equal(0, masterOk.ReturnCode);
            var gp = registry.Find("co-op")!.GameProperties;
            Assert.Equal(false, gp[PhotonCodes.RoomProperty.IsOpen]);
            Assert.Equal((byte)4, gp[PhotonCodes.RoomProperty.MaxPlayers]);
        }
    }
}
