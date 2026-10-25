using System;
using System.IO;
using System.Linq;
using SisterShip.Server.Data;
using SisterShip.Shared;
using Xunit;

namespace SisterShip.Tests
{
    public class StoreTests
    {
        private static RoomUpsertRequest Room(string id, int players = 3)
            => new RoomUpsertRequest { RoomId = id, RoomName = id, CurrentPlayers = players, MaxPlayers = 10, IsPublic = true };

        [Fact]
        public void Room_can_only_be_refreshed_by_its_owner()
        {
            var store = new IStore();
            Assert.Equal(IStore.UpsertOutcome.Ok, store.UpsertRoom(Room("ABC"), "p_owner", out _));
            Assert.Equal(IStore.UpsertOutcome.NotOwner, store.UpsertRoom(Room("ABC", 9), "p_other", out _));
            Assert.Equal(3, store.PublicRooms().Single().CurrentPlayers);
        }

        [Fact]
        public void A_player_advertises_one_room_at_a_time()
        {
            var store = new IStore();
            store.UpsertRoom(Room("ONE"), "p1", out _);
            store.UpsertRoom(Room("TWO"), "p1", out _);
            Assert.Equal(new[] { "TWO" }, store.PublicRooms().Select(r => r.RoomId).ToArray());
        }

        [Fact]
        public void Only_the_owner_can_remove_a_room()
        {
            var store = new IStore();
            store.UpsertRoom(Room("R"), "p1", out _);
            Assert.False(store.RemoveRoom("R", "p2"));
            Assert.True(store.RemoveRoom("R", "p1"));
            Assert.Empty(store.PublicRooms());
        }

        [Fact]
        public void Sessions_per_player_are_capped()
        {
            var store = new IStore();
            var p = store.GetOrCreatePlayer("pf:ABC", "Tester", "1");
            for (int i = 0; i < 20; i++) store.CreateSession(p.PlayerId, TimeSpan.FromHours(1));
            Assert.True(store.SessionCount() <= 5);
        }

        [Fact]
        public void Expired_sessions_are_pruned()
        {
            var store = new IStore();
            var p = store.GetOrCreatePlayer("pf:EXP", "Tester", "1");
            store.CreateSession(p.PlayerId, TimeSpan.FromSeconds(-1));
            store.Prune();
            Assert.Equal(0, store.SessionCount());
        }

        [Fact]
        public void Players_restrictions_and_config_survive_a_restart()
        {
            string path = Path.Combine(Path.GetTempPath(), "sistership-test-" + Guid.NewGuid().ToString("N") + ".json");
            try
            {
                var first = new IStore(path);
                var p = first.GetOrCreatePlayer("pf:KEEP", "Keeper", "1");
                first.SetRestriction(p.PlayerId, true, "testing", null);
                first.SetConfig(new GameConfigurationDto { Motd = "hello", MaxPlayersPerRoom = 8 });
                first.SaveIfDirty();

                var second = new IStore(path);
                var again = second.GetOrCreatePlayer("pf:KEEP", "Keeper", "1");
                Assert.Equal(p.PlayerId, again.PlayerId);
                Assert.True(again.IsRestricted);
                Assert.Equal("hello", second.GetConfig().Motd);
                Assert.True(second.ConfigLoadedFromSnapshot);
            }
            finally
            {
                if (File.Exists(path)) File.Delete(path);
            }
        }

        [Fact]
        public void Display_name_never_comes_from_the_login_key()
        {
            var store = new IStore();
            var p = store.GetOrCreatePlayer("dev:SECRETDEVICEID", "", "1");
            Assert.DoesNotContain("SECRET", p.DisplayName);
        }
    }
}
