using System.Reflection;

using AAEmu.Commons.Utils;
using AAEmu.Commons.Utils.DB;
using AAEmu.Game.Core.Managers;
using AAEmu.Game.Models.Game.Char;

using Xunit;

namespace AAEmu.IntegrationTests.Core.Manager;

public sealed partial class CharacterNameLookupTests
{
    private const uint FriendOwnerId = 9_438_003;
    private const uint FirstFriendRowId = 9_438_011;
    private const uint SecondFriendRowId = 9_438_012;

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public void RemoveFriend_DeletedCharacterOrReusedName_RemovesTheSavedIdentity(bool releaseName, bool reusedName)
    {
        MarkAccentDeleted(releaseName, reusedName);
        using var scope = new FriendLookupScope();
        var book = scope.LoadBook(AccentId);

        var loaded = Assert.Single(FriendMananger.GetFriendInfo([AccentId]));
        Assert.Equal("Éva", loaded.Name);

        book.RemoveFriend("ÉVA");
        scope.SaveBook(book);

        Assert.Empty(book.FriendsIdList);
        Assert.Empty(scope.LoadBook().FriendsIdList);
        Assert.Equal(reusedName ? PlainId : 0u, _names.GetCharacterId("Éva"));
    }

    [Fact]
    public void RemoveFriend_AccentName_RemovesOnlyTheExactSavedName()
    {
        using var scope = new FriendLookupScope();
        var book = scope.LoadBook(PlainId, AccentId);

        book.RemoveFriend("ÉVA");
        scope.SaveBook(book);

        Assert.Single(book.FriendsIdList);
        Assert.True(book.FriendsIdList.ContainsKey(PlainId));
        var restarted = scope.LoadBook();
        Assert.Single(restarted.FriendsIdList);
        Assert.True(restarted.FriendsIdList.ContainsKey(PlainId));
    }

    [Fact]
    public void RemoveFriend_DeletedWithReleasePrefix_PreservesAccentSibling()
    {
        MarkAccentDeleted(releaseName: true, reusedName: false);
        using var scope = new FriendLookupScope();
        var book = scope.LoadBook(PlainId, AccentId);

        var info = FriendMananger.GetFriendInfo([PlainId, AccentId])
            .ToDictionary(friend => friend.CharacterId, friend => friend.Name);
        Assert.Equal("Eva", info[PlainId]);
        Assert.Equal("Éva", info[AccentId]);

        book.RemoveFriend("Éva");
        scope.SaveBook(book);

        Assert.Single(book.FriendsIdList);
        Assert.True(book.FriendsIdList.ContainsKey(PlainId));
        var restarted = scope.LoadBook();
        Assert.Single(restarted.FriendsIdList);
        Assert.True(restarted.FriendsIdList.ContainsKey(PlainId));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void RemoveFriend_DeletedAndRecreatedNames_RemovesOneSavedIdentityPerRequest(bool releaseName)
    {
        MarkAccentDeleted(releaseName, reusedName: true);
        using var scope = new FriendLookupScope();
        var book = scope.LoadBook(AccentId, PlainId);

        book.RemoveFriend("Éva");
        scope.SaveBook(book);

        Assert.Single(book.FriendsIdList);
        Assert.True(book.FriendsIdList.ContainsKey(PlainId));
        book = scope.LoadBook();
        Assert.Single(book.FriendsIdList);
        Assert.True(book.FriendsIdList.ContainsKey(PlainId));

        book.RemoveFriend("Éva");
        scope.SaveBook(book);

        Assert.Empty(book.FriendsIdList);
        Assert.Empty(scope.LoadBook().FriendsIdList);
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public void RemoveBlockedUser_DeletedCharacterOrReusedName_RemovesTheSavedIdentity(bool releaseName, bool reusedName)
    {
        MarkAccentDeleted(releaseName, reusedName);
        using var scope = new BlockedLookupScope();
        var book = scope.LoadBook(PlainId, AccentId);

        var loaded = CharacterBlocked.GetBlockedInfo([AccentId]);
        Assert.Equal("Éva", Assert.Single(loaded).Name);

        book.RemoveBlockedUser("ÉVA");
        scope.SaveBook(book);

        if (reusedName)
        {
            // PlainId was renamed to "Éva" and has a lower ID than AccentId, so remove both cleanly.
            Assert.Single(book.BlockedList);
            book.RemoveBlockedUser("Éva");
            scope.SaveBook(book);
            Assert.Empty(book.BlockedList);
            Assert.Empty(scope.LoadBook().BlockedList);
        }
        else
        {
            Assert.Single(book.BlockedList);
            Assert.True(book.BlockedList.ContainsKey(PlainId));
            var restarted = scope.LoadBook();
            Assert.Single(restarted.BlockedList);
            Assert.True(restarted.BlockedList.ContainsKey(PlainId));
        }
    }

    private void MarkAccentDeleted(bool releaseName, bool reusedName)
    {
        var deletedName = releaseName ? "!Éva" : "Éva";
        using var connection = MySQL.CreateConnection();
        using var command = connection.CreateCommand();
        command.CommandText = "UPDATE characters SET deleted = 1, name = @deletedName WHERE id = @accent";
        command.Parameters.AddWithValue("@deletedName", deletedName);
        command.Parameters.AddWithValue("@accent", AccentId);
        command.ExecuteNonQuery();
        if (releaseName)
            _names.MarkCharacterDeleted(AccentId, deletedName, true);
        else
            _names.RemoveCharacterId(AccentId);
        if (!reusedName)
            return;
        command.CommandText = "UPDATE characters SET name = @name WHERE id = @plain";
        command.Parameters.AddWithValue("@name", "Éva");
        command.Parameters.AddWithValue("@plain", PlainId);
        command.ExecuteNonQuery();
        _names.RemoveCharacterId(PlainId);
        _names.AddCharacter(PlainId, "Éva", PlainId);
    }

    private sealed class FriendLookupScope : IDisposable
    {
        private static readonly FieldInfo s_friends = typeof(Singleton<FriendMananger>)
            .GetField("s_instance", BindingFlags.Static | BindingFlags.NonPublic)!;
        private readonly object _previousFriends = s_friends.GetValue(null);
        private readonly FriendMananger _friends = new();
        private readonly Character _owner = new(null) { Id = FriendOwnerId };

        public FriendLookupScope()
        {
            DeleteRows();
            s_friends.SetValue(null, _friends);
        }

        public CharacterFriends LoadBook(params uint[] friendIds)
        {
            using var connection = MySQL.CreateConnection();
            for (var index = 0; index < friendIds.Length; index++)
            {
                using var command = connection.CreateCommand();
                command.CommandText = "INSERT INTO friends (id, friend_id, owner) VALUES (@id, @friend, @owner)";
                command.Parameters.AddWithValue("@id", FirstFriendRowId + (uint)index);
                command.Parameters.AddWithValue("@friend", friendIds[index]);
                command.Parameters.AddWithValue("@owner", FriendOwnerId);
                command.ExecuteNonQuery();
            }

            _friends.Load();
            var book = new CharacterFriends(_owner);
            book.Load(connection);
            return book;
        }

        public void SaveBook(CharacterFriends book)
        {
            using var connection = MySQL.CreateConnection();
            using var transaction = connection.BeginTransaction();
            book.Save(connection, transaction);
            transaction.Commit();
        }

        public void Dispose()
        {
            try
            {
                DeleteRows();
            }
            finally
            {
                s_friends.SetValue(null, _previousFriends);
            }
        }

        private static void DeleteRows()
        {
            using var connection = MySQL.CreateConnection();
            using var command = connection.CreateCommand();
            command.CommandText = "DELETE FROM friends WHERE owner = @owner AND id IN (@first, @second)";
            command.Parameters.AddWithValue("@owner", FriendOwnerId);
            command.Parameters.AddWithValue("@first", FirstFriendRowId);
            command.Parameters.AddWithValue("@second", SecondFriendRowId);
            command.ExecuteNonQuery();
        }
    }

    private sealed class BlockedLookupScope : IDisposable
    {
        private readonly Character _owner = new(null) { Id = FriendOwnerId };

        public BlockedLookupScope()
        {
            DeleteRows();
        }

        public CharacterBlocked LoadBook(params uint[] blockedIds)
        {
            using var connection = MySQL.CreateConnection();
            foreach (var blockedId in blockedIds)
            {
                using var command = connection.CreateCommand();
                command.CommandText = "INSERT INTO blocked (owner, blocked_id) VALUES (@owner, @blocked)";
                command.Parameters.AddWithValue("@owner", FriendOwnerId);
                command.Parameters.AddWithValue("@blocked", blockedId);
                command.ExecuteNonQuery();
            }

            var book = new CharacterBlocked(_owner);
            book.Load(connection);
            return book;
        }

        public void SaveBook(CharacterBlocked book)
        {
            using var connection = MySQL.CreateConnection();
            using var transaction = connection.BeginTransaction();
            book.Save(connection, transaction);
            transaction.Commit();
        }

        public void Dispose()
        {
            DeleteRows();
        }

        private static void DeleteRows()
        {
            using var connection = MySQL.CreateConnection();
            using var command = connection.CreateCommand();
            command.CommandText = "DELETE FROM blocked WHERE owner = @owner AND blocked_id IN (@plain, @accent)";
            command.Parameters.AddWithValue("@owner", FriendOwnerId);
            command.Parameters.AddWithValue("@plain", PlainId);
            command.Parameters.AddWithValue("@accent", AccentId);
            command.ExecuteNonQuery();
        }
    }
}
