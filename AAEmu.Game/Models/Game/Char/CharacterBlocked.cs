using AAEmu.Commons.Utils;
using AAEmu.Commons.Utils.DB;
using AAEmu.Game.Core.Managers;
using AAEmu.Game.Core.Managers.World;
using AAEmu.Game.Core.Packets.G2C;
using AAEmu.Game.Models.Game;
using MySql.Data.MySqlClient;

namespace AAEmu.Game.Models.Game.Char;

public class CharacterBlocked(Character owner)
{
    public Character Owner { get; set; } = owner;
    public Dictionary<uint, BlockedTemplate> BlockedList { get; set; } = []; // bvId, Template
    private readonly Dictionary<uint, long> _removedBlocked = [];
    private long _changeSequence;
    private readonly object _sync = new();

    public bool Contains(uint characterId)
    {
        lock (_sync)
            return BlockedList.ContainsKey(characterId);
    }

    public static bool IsBlockedBy(Character receiver, uint senderId) =>
        receiver?.Blocked?.Contains(senderId) == true;

    public static List<Blocked> GetBlockedInfo(List<uint> ids)
    {
        var blockedList = new List<Blocked>();
        var offlineIds = new List<uint>();
        foreach (var id in ids)
        {
            var friend = WorldManager.Instance.GetCharacterById(id);
            if (friend == null)
            {
                offlineIds.Add(id);
                continue;
            }

            var newBlocked = FormatBlocked(friend);
            blockedList.Add(newBlocked);
        }

        if (offlineIds.Count <= 0) return blockedList;

        using (var connection = MySQL.CreateConnection())
        {
            using (var command = connection.CreateCommand())
            {
                command.CommandText = "SELECT * FROM characters WHERE id IN(" + string.Join(",", offlineIds) + ")";
                command.Prepare();
                using (var reader = command.ExecuteReader())
                {
                    while (reader.Read())
                    {
                        var deleted = reader.GetInt32("deleted") != 0;
                        var template = new Blocked
                        {
                            Name = NameManager.GetDisplayName(reader.GetString("name"), deleted),
                            CharacterId = reader.GetUInt32("id"),
                        };
                        blockedList.Add(template);
                    }
                }
            }
        }
        return blockedList;
    }

    public void Send()
    {

        List<uint> ids;
        lock (_sync)
            ids = [.. BlockedList.Keys];
        if (ids.Count == 0) return;
        var allBlocked = GetBlockedInfo(ids);
        var allBlockedArray = new Blocked[allBlocked.Count];
        allBlocked.CopyTo(allBlockedArray, 0);
        Owner.SendPacket(new SCBlockedUsersPacket(allBlockedArray.Length, allBlockedArray));
    }

    public void Load(MySqlConnection connection)
    {
        using (var command = connection.CreateCommand())
        {
            command.CommandText = "SELECT * FROM blocked WHERE `owner` = @owner";
            command.Parameters.AddWithValue("@owner", Owner.Id);
            command.Prepare();
            using (var reader = command.ExecuteReader())
            {
                while (reader.Read())
                {
                    var template = new BlockedTemplate
                    {
                        Owner = reader.GetUInt32("owner"),
                        BlockedId = reader.GetUInt32("blocked_id")
                    };
                    BlockedList.Add(template.BlockedId, template);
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
        lock (_sync)
            SaveLocked(connection, transaction, context);
    }

    private void SaveLocked(MySqlConnection connection, MySqlTransaction transaction, PersistenceSaveContext context)
    {
        if (_removedBlocked.Count > 0)
        {
            var removed = _removedBlocked.ToArray();
            var removedIds = removed.Select(entry => entry.Key).ToArray();
            using (var command = connection.CreateCommand())
            {
                command.Connection = connection;
                command.Transaction = transaction;

                command.CommandText = "DELETE FROM blocked WHERE owner = @owner AND blocked_id IN(" + string.Join(",", removedIds) + ")";
                command.Parameters.AddWithValue("@owner", Owner.Id);
                command.Prepare();
                command.ExecuteNonQuery();
                if (context == null)
                    _removedBlocked.Clear();
                else
                    context.AfterCommit(() =>
                    {
                        lock (_sync)
                            foreach (var (id, sequence) in removed)
                                if (_removedBlocked.GetValueOrDefault(id) == sequence)
                                    _removedBlocked.Remove(id);
                    });
            }
        }

        foreach (var (_, value) in BlockedList)
        {
            using (var command = connection.CreateCommand())
            {
                command.Connection = connection;
                command.Transaction = transaction;

                command.CommandText = "REPLACE INTO blocked(`owner`,`blocked_id`) VALUES (@owner, @blocked_id)";
                command.Parameters.AddWithValue("@owner", value.Owner);
                command.Parameters.AddWithValue("@blocked_id", value.BlockedId);
                command.ExecuteNonQuery();
            }
        }
    }

    public void AddBlockedUser(string name)
    {
        if (string.IsNullOrWhiteSpace(name))
            return;
        var id = NameManager.Instance.GetCharacterId(name.NormalizeName());
        if (id == 0)
            return;
        if (id == Owner.Id)
        {
            Owner.SendErrorMessage(ErrorMessageType.CannotBlockUserSelf);
            return;
        }
        lock (_sync)
        {
            if (!BlockedList.TryAdd(id, new BlockedTemplate { BlockedId = id, Owner = Owner.Id }))
                return;
        }
        Owner.SendPacket(new SCAddBlockedUserPacket(id, NameManager.Instance.GetCharacterName(id), true, 0));
    }

    public void RemoveBlockedUser(string name)
    {
        if (string.IsNullOrWhiteSpace(name))
            return;

        // Deleted characters leave the active name index, may carry a leading '!'
        // release tombstone in storage, and another character can reuse their name.
        // Resolve against saved blocked IDs first so removals work for active,
        // deleted, and reused-name entries without hitting the active name index.
        var normalizedName = NameManager.NormalizeRemovalName(name);
        uint id = 0;
        string removedName = null;
        List<uint> unresolvedIds = null;

        lock (_sync)
        {
            foreach (var candidateId in BlockedList.Keys.OrderBy(static key => key))
            {
                var candidateName = NameManager.Instance.GetCharacterName(candidateId);
                if (string.IsNullOrEmpty(candidateName))
                {
                    unresolvedIds ??= [];
                    unresolvedIds.Add(candidateId);
                    continue;
                }

                if (string.Equals(NameManager.NormalizeRemovalName(candidateName), normalizedName, StringComparison.Ordinal))
                {
                    id = candidateId;
                    removedName = NameManager.NormalizeRemovalName(candidateName);
                    break;
                }
            }
        }

        if (id == 0 && unresolvedIds is { Count: > 0 })
        {
            var blocked = GetBlockedInfo(unresolvedIds)
                .Where(candidate => string.Equals(NameManager.NormalizeRemovalName(candidate.Name), normalizedName, StringComparison.Ordinal))
                .OrderBy(candidate => candidate.CharacterId)
                .FirstOrDefault();
            if (blocked != null)
            {
                id = blocked.CharacterId;
                removedName = blocked.Name;
            }
        }

        lock (_sync)
        {
            if (id == 0 || !BlockedList.Remove(id))
                return;
            _removedBlocked[id] = ++_changeSequence;
        }
        Owner.SendPacket(new SCDeleteBlockedUserPacket(id, true, removedName ?? normalizedName, 0));
    }

    private static Blocked FormatBlocked(Character blocked)
    {
        return new Blocked
        {
            CharacterId = blocked.Id,
            Name = blocked.Name
        };
    }
}

public class BlockedTemplate
{
    public uint Owner { get; set; }
    public uint BlockedId { get; set; }
}
