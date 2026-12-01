using AAEmu.Commons.Utils;
using AAEmu.Game.Core.Managers;
using AAEmu.Game.Core.Managers.Id;
using AAEmu.Game.Core.Packets.G2C;
using MySql.Data.MySqlClient;

namespace AAEmu.Game.Models.Game.Char;

public class CharacterFriends(Character owner)
{
    public Character Owner { get; set; } = owner;
    public Dictionary<uint, FriendTemplate> FriendsIdList { get; set; } = []; // friendId, Template
    private readonly List<uint> _removedFriends = []; // friendId

    public void AddFriend(string name)
    {
        var friend = FriendMananger.GetFriendInfo(name);
        if (friend == null || FriendsIdList.ContainsKey(friend.CharacterId))
        {
            // TODO - ERROR MESSAGE ALREADY ADDED
            return;
        }

        var template = new FriendTemplate
        {
            Id = FriendIdManager.Instance.GetNextId(),
            FriendId = friend.CharacterId,
            Owner = Owner.Id
        };
        FriendsIdList.Add(friend.CharacterId, template);
        FriendMananger.Instance.AddToAllFriends(template);
        Owner.SendPacket(new SCAddFriendPacket(friend, true, 0));
    }

    public void RemoveFriend(string name)
    {
        if (string.IsNullOrWhiteSpace(name))
            return;

        lock (SaveManager.PersistenceSyncRoot)
        {
            // Deleted characters leave the active name index, may carry a leading '!'
            // release tombstone in storage, and another character can reuse their name.
            // A removal must resolve the saved friend IDs.
            var normalizedName = NameManager.NormalizeRemovalName(name);
            var friends = FriendMananger.GetFriendInfo([.. FriendsIdList.Keys]);
            var friend = friends
                .Where(candidate => string.Equals(NameManager.NormalizeRemovalName(candidate.Name), normalizedName, StringComparison.Ordinal))
                .OrderBy(candidate => FriendsIdList[candidate.CharacterId].Id)
                .FirstOrDefault();
            if (friend == null || !FriendsIdList.TryGetValue(friend.CharacterId, out var value))
                return;

            FriendMananger.Instance.RemoveFromAllFriends(value.Id);
            FriendsIdList.Remove(friend.CharacterId);
            _removedFriends.Add(friend.CharacterId);
            Owner.SendPacket(new SCDeleteFriendPacket(friend.CharacterId, true, friend.Name, 0));
        }
    }

    public void Send()
    {
        if (FriendsIdList.Count <= 0) return;

        var allFriends = FriendMananger.GetFriendInfo([.. FriendsIdList.Keys]);
        var allFriendsArray = new Friend[allFriends.Count];
        allFriends.CopyTo(allFriendsArray, 0);
        Owner.SendPacket(new SCFriendsPacket(allFriendsArray.Length, allFriendsArray));
    }

    public void Load(MySqlConnection connection)
    {
        using (var command = connection.CreateCommand())
        {
            command.CommandText = "SELECT * FROM friends WHERE `owner` = @owner";
            command.Parameters.AddWithValue("@owner", Owner.Id);
            command.Prepare();
            using (var reader = command.ExecuteReader())
            {
                while (reader.Read())
                {
                    var template = new FriendTemplate
                    {
                        Id = reader.GetUInt32("id"),
                        FriendId = reader.GetUInt32("friend_id"),
                        Owner = reader.GetUInt32("owner")
                    };
                    FriendsIdList.Add(template.FriendId, template);
                }
            }
        }
    }

    public void Save(MySqlConnection connection, MySqlTransaction transaction)
    {
        Save(connection, transaction, null);
    }

    public void Save(PersistenceSaveContext context)
    {
        Save(context.Connection, context.Transaction, context);
    }

    private void Save(MySqlConnection connection, MySqlTransaction transaction, PersistenceSaveContext context)
    {
        if (_removedFriends.Count > 0)
        {
            var removedIds = _removedFriends.ToArray();
            using (var command = connection.CreateCommand())
            {
                command.Connection = connection;
                command.Transaction = transaction;

                command.CommandText = "DELETE FROM friends WHERE owner = @owner AND friend_id IN(" + string.Join(",", removedIds) + ")";
                command.Parameters.AddWithValue("@owner", Owner.Id);
                command.Prepare();
                command.ExecuteNonQuery();
                if (context == null)
                    _removedFriends.Clear();
                else
                    context.AfterCommit(() =>
                    {
                        foreach (var id in removedIds)
                            _removedFriends.Remove(id);
                    });
            }
        }

        foreach (var (_, value) in FriendsIdList)
        {
            using (var command = connection.CreateCommand())
            {
                command.Connection = connection;
                command.Transaction = transaction;

                command.CommandText = "REPLACE INTO friends(`id`,`friend_id`,`owner`) VALUES (@id, @friend_id, @owner)";
                command.Parameters.AddWithValue("@id", value.Id);
                command.Parameters.AddWithValue("@friend_id", value.FriendId);
                command.Parameters.AddWithValue("@owner", value.Owner);
                command.ExecuteNonQuery();
            }
        }
    }
}
