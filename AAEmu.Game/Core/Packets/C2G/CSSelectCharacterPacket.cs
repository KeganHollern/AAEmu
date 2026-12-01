using AAEmu.Commons.Network;
using AAEmu.Game.Core.Managers;
using AAEmu.Game.Core.Managers.Id;
using AAEmu.Game.Core.Managers.UnitManagers;
using AAEmu.Game.Core.Managers.World;
using AAEmu.Game.Core.Network.Game;
using AAEmu.Game.Core.Network.Connections;
using AAEmu.Game.Core.Packets.G2C;
using AAEmu.Game.Models.Game.Char;
using AAEmu.Game.Models.Game.Skills;
using AAEmu.Game.Models.Game.Units.Route;
using AAEmu.Game.Services.Security;

namespace AAEmu.Game.Core.Packets.C2G;

public class CSSelectCharacterPacket() : GamePacket(CSOffsets.CSSelectCharacterPacket, 1)
{
    public override void Read(PacketStream stream)
    {
        if (!Connection.IsAuthenticated || Connection.AccountId == 0 || Connection.IsClosed ||
            Connection.State != GameState.Lobby || Connection.ActiveChar != null)
        {
            Connection.Shutdown();
            return;
        }
        var characterId = stream.ReadUInt32();
        _ = stream.ReadBoolean(); // gm
        stream.ReadByte();

        if (!Connection.Characters.TryGetValue(characterId, out var character) || character.AccountId != Connection.AccountId)
        {
            // TODO: Character not found
            Logger.Error($"Character {characterId} not found in list of loaded characters of this account {Connection.AccountId}");
            return;
        }

        if (!Connection.TryBeginCharacterSelection())
        {
            Connection.Shutdown(SecurityDisconnectReason.InvalidState);
            return;
        }

        _ = CompleteSelectionAsync(Connection, character);
    }

    internal static async Task CompleteSelectionAsync(GameConnection connection, Character character)
    {
        var accountId = connection.AccountId;
        SessionCheckStatus status;
        try
        {
            status = await SessionCheckManager.Instance.VerifySessionAsync(accountId);
        }
        catch (Exception exception)
        {
            Logger.Error(exception, "Session verification threw while selecting character {CharacterId} on connection {ConnectionId}",
                character.Id, connection.Id);
            status = SessionCheckStatus.Unavailable;
        }

        lock (connection.SessionSyncRoot)
        {
            if (!connection.EndCharacterSelection() || connection.IsClosed || !connection.IsAuthenticated ||
                connection.AccountId != accountId || connection.State != GameState.Lobby || connection.ActiveChar != null)
            {
                return;
            }

            if (status != SessionCheckStatus.Allowed)
            {
                Logger.Warn("Rejecting character selection for character {CharacterId} on connection {ConnectionId}: session check status {Status}",
                    character.Id, connection.Id, status);
                var message = status == SessionCheckStatus.Denied
                    ? "Your session is no longer valid. Please log in again."
                    : "Your account status could not be verified. Please log in again.";
                connection.Kick(message, SecurityDisconnectReason.AuthenticationRejected);
                return;
            }

            if (!connection.Characters.TryGetValue(character.Id, out var currentCharacter) ||
                !ReferenceEquals(currentCharacter, character) || character.AccountId != accountId)
            {
                Logger.Error("Character {CharacterId} not found in loaded characters for connection {ConnectionId}",
                    character.Id, connection.Id);
                return;
            }

            try
            {
                SelectLoadedCharacter(connection, character);
            }
            catch (Exception exception)
            {
                Logger.Error(exception, "Failed to enter character {CharacterId} on connection {ConnectionId}",
                    character.Id, connection.Id);
                connection.Shutdown(SecurityDisconnectReason.ProtocolError);
            }
        }
    }

    private static void SelectLoadedCharacter(GameConnection connection, Character character)
    {
        if (!CharacterManager.Instance.TrySelectCharacter(connection, character))
        {
            connection.Shutdown();
            return;
        }
        // Force player into main_world when coming from character select
        character.Transform.InstanceId = WorldManager.DefaultInstanceId;
        // Despawn any old pets this character might have even before loading it
        character.Load();
        character.Connection = connection;
        var houses = connection.Houses.Values.Where(x => x.OwnerId == character.Id);
        // Remove old pets from all world instances
        foreach (var worldInstance in WorldManager.Instance.GetWorlds())
        {
            worldInstance.MateManager.RemoveAndDespawnAllActiveOwnedMates(character);
        }

        if (Character.UsedCharacterObjIds.TryGetValue(character.Id, out var oldObjId))
        {
            connection.ActiveChar.ObjId = oldObjId;
        }
        else
        {
            connection.ActiveChar.ObjId = ObjectIdManager.Instance.GetNextId();
            Character.UsedCharacterObjIds.TryAdd(character.Id, character.ObjId);
        }
        // Add to server pool
        if (WorldManager.Instance.TryAddCharacter(character))
        {
            character.ParentWorld.SlaveManager.ResumeSelectedOwnersVehicle(character);
            SaveManager.Instance.ClaimArenaHonorOnEntry(character);
        }

        connection.ActiveChar.Simulation = new Simulation(character);

        connection.SendPacket(new SCCharacterStatePacket(character));
        // Queue the initial balance in order with in-world Honor changes.
        lock (SaveManager.PersistenceSyncRoot)
            connection.SendPacket(new SCCharacterGamePointsPacket(character));
        connection.ActiveChar.Inventory.Send();
        connection.SendPacket(new SCActionSlotsPacket(connection.ActiveChar.Slots));

        connection.ActiveChar.Quests.Send();
        connection.ActiveChar.Quests.SendCompleted();
        // Send the current mail list before the final login hook can add achievement reward mail.
        // A new reward mail then sends one incremental notification.
        MailManager.Instance.GetCurrentMailList(connection.ActiveChar.Id);

        connection.ActiveChar.Actability.Send();
        connection.ActiveChar.Mails.SendUnreadMailCount();
        connection.ActiveChar.Appellations.Send();
        connection.ActiveChar.Portals.Send();
        connection.ActiveChar.Friends.Send();
        connection.ActiveChar.Blocked.Send();

        foreach (var house in houses)
        {
            connection.SendPacket(new SCMyHousePacket(house));
        }

        foreach (var conflict in ZoneManager.Instance.GetConflicts())
        {
            var state = conflict.GetSnapshot();
            connection.SendPacket(new SCConflictZoneStatePacket(conflict.ZoneGroupId, state.State, state.NextStateTime));
        }

        FactionManager.Instance.SendFactions(connection.ActiveChar);
        FactionManager.Instance.SendRelations(connection.ActiveChar);
        ExpeditionManager.Instance.SendExpeditions(connection.ActiveChar);
        DominionManager.Instance.SendStates(connection.ActiveChar);

        if (connection.ActiveChar.Expedition != null)
        {
            ExpeditionManager.SendExpeditionInfo(connection.ActiveChar);
        }

        connection.ActiveChar.SendOption(1);
        connection.ActiveChar.SendOption(2);
        connection.ActiveChar.SendOption(5);

        connection.ActiveChar.Buffs.AddBuff((uint)BuffConstants.LoggedOn, connection.ActiveChar);

        var template = CharacterManager.Instance.GetTemplate(character.Race, character.Gender);

        foreach (var buff in template.Buffs)
        {
            var buffTemplate = SkillManager.Instance.GetBuffTemplate(buff);
            var casterObj = new SkillCasterUnit(character.ObjId);
            character.Buffs.AddBuff(new Buff(character, character, casterObj, buffTemplate, null, DateTime.UtcNow) { Passive = true });
        }

        // Load persistent buffs from database
        character.Buffs.LoadActiveBuffs(character);
        // Restore persisted skill cooldowns
        character.Cooldowns.Load(character.Id);
        character.CheckWantedThreshold();

        character.UpdateGearBonuses(null, null);
        character.RestoreSavedHpMp();

        character.Breath = character.LungCapacity;

        connection.ActiveChar.OnZoneChange(0, connection.ActiveChar.Transform.ZoneId);
    }
}
