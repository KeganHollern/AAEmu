using System.Numerics;

using AAEmu.Commons.Utils;
using AAEmu.Commons.Utils.DB;
using AAEmu.Game.Core.Managers.Id;
using AAEmu.Game.Core.Managers.UnitManagers;
using AAEmu.Game.Core.Managers.World;
using AAEmu.Game.Core.Network.Connections;
using AAEmu.Game.Core.Packets.G2C;
using AAEmu.Game.GameData;
using AAEmu.Game.Models.Game;
using AAEmu.Game.Models.Game.Char;
using AAEmu.Game.Models.Game.DoodadObj;
using AAEmu.Game.Models.Game.DoodadObj.Static;
using AAEmu.Game.Models.Game.Items;
using AAEmu.Game.Models.Game.Items.Actions;
using AAEmu.Game.Models.Game.Items.Templates;
using AAEmu.Game.Models.Game.Models;
using AAEmu.Game.Models.Game.Names;
using AAEmu.Game.Models.Game.Skills;
using AAEmu.Game.Models.Game.Skills.Buffs;
using AAEmu.Game.Models.Game.Skills.SkillControllers;
using AAEmu.Game.Models.Game.Slaves;
using AAEmu.Game.Models.Game.Units;
using AAEmu.Game.Models.Game.Units.Static;
using AAEmu.Game.Models.Game.World;
using AAEmu.Game.Models.Game.World.Transform;
using AAEmu.Game.Models.Tasks.Slave;
using MySql.Data.MySqlClient;

using NLog;

namespace AAEmu.Game.Core.Managers;

public partial class SlaveManager(WorldInstance parentWorldInstance)
{
    private enum RemovalRequest { Player, VisibilityTimeout, Cleanup }

    private static Logger Logger { get; } = LogManager.GetCurrentClassLogger();
    private WorldInstance World { get; init; } = parentWorldInstance;
    private SendMySlaveTask _sendMySlaveTask;
    internal Func<Slave, bool> SaveForRemoval { get; set; } = slave => slave.Save();

    // ReSharper disable once ChangeFieldTypeToSystemThreadingLock
    private readonly object _slaveListLock = new();

    public Slave GetActiveSlaveByOwnerObjId(uint objId)
    {
        lock (_slaveListLock)
        {
            var slaves = World.GetAllSlaves();
            return slaves.FirstOrDefault(slave => slave.Summoner?.ObjId == objId && !slave.IsDead &&
                slave.ParentObj is not Slave && slave.OwnerType != BaseUnitType.Slave);
        }
    }

    internal void RenameVehicle(Character owner, ushort tlId, string name)
    {
        if (owner == null || NameRules.Validate(name, NameType.Summon) != NameValidationResult.Valid)
            return;

        var vehicle = GetActiveSlaveByOwnerObjId(owner.ObjId);
        if (vehicle == null || vehicle.TlId != tlId)
            return;

        lock (SaveManager.PersistenceSyncRoot)
        lock (vehicle.AttachmentSyncRoot)
        {
            if (!ReferenceEquals(vehicle.Summoner, owner) || vehicle.OwnerId != owner.Id ||
                vehicle.OwnerType != BaseUnitType.Character || vehicle.Id == 0 ||
                vehicle.SummoningItem is not SummonSlave scroll || scroll.SlaveDbId != vehicle.Id ||
                vehicle.AttachmentsRetired || vehicle.IsDead || !vehicle.IsVisible ||
                !WorldManager.GetAround<Slave>(owner).Contains(vehicle))
                return;

            vehicle.Name = name.FirstCharToUpper();
            vehicle.BroadcastPacket(new SCUnitNameChangedPacket(vehicle.ObjId, vehicle.Name), false);
        }
    }

    internal void ResumeSelectedOwnersVehicle(Character owner)
    {
        var slave = GetActiveSlaveByOwnerObjId(owner.ObjId);
        if (slave == null)
            return;

        lock (SaveManager.PersistenceSyncRoot)
        lock (slave.AttachmentSyncRoot)
        {
            var previous = slave.Summoner;
            if (previous == null || previous.Id != owner.Id || previous.AccountId != owner.AccountId ||
                slave.AttachmentsRetired || slave.IsDead || !ReferenceEquals(GetSlaveByObjId(slave.ObjId), slave) ||
                !ReferenceEquals(owner.ParentWorld, World) || !ReferenceEquals(slave.ParentWorld, World))
                return;

            // The character list reloads the Character but reuses its persistent item containers.
            // Only the original scroll for this saved hull can restore its in-memory owner.
            if (!ReferenceEquals(previous, owner) && slave.SummoningItem is SummonSlave scroll)
            {
                if (previous.Connection is { IsClosed: false } session && ReferenceEquals(session.ActiveChar, previous))
                    return;
                if (slave.OwnerType != BaseUnitType.Character || slave.OwnerId != owner.Id || slave.OwnerObjId != owner.ObjId ||
                    slave.Id == 0 || scroll.SlaveDbId != slave.Id ||
                    !ReferenceEquals(owner.Inventory?.GetItemById(scroll.Id), scroll))
                    return;

                slave.Summoner = owner;
                foreach (var child in slave.AttachedSlaves)
                {
                    if (ReferenceEquals(child.ParentObj, slave) && ReferenceEquals(child.Summoner, previous))
                        child.Summoner = owner;
                }
            }
            slave.CancelTokenSource?.Cancel();
        }
    }

    /// <summary>
    /// Returns a list of all Slaves of specific SlaveKind
    /// </summary>
    /// <param name="kind"></param>
    /// <param name="worldId">When set, only return from specific world</param>
    /// <returns></returns>
    public IEnumerable<Slave> GetActiveSlavesByKind(SlaveKind kind, uint worldId = uint.MaxValue)
    {
        lock (_slaveListLock)
        {
            var slaves = World.GetAllSlaves();
            if (worldId >= uint.MaxValue)
            {
                return slaves.Where(s => s.Template.SlaveKind == kind);
            }

            return slaves.Where(s => s.Template.SlaveKind == kind && s.Transform.WorldId == worldId);
        }
    }

    /// <summary>
    /// Returns a list of all Slaves of specific SlaveKind
    /// </summary>
    /// <param name="kinds"></param>
    /// <param name="worldId">When set, only return from specific world</param>
    /// <returns></returns>
    public IEnumerable<Slave> GetActiveSlavesByKinds(SlaveKind[] kinds, uint worldId = uint.MaxValue)
    {
        lock (_slaveListLock)
        {
            var slaves = World.GetAllSlaves();
            if (worldId >= uint.MaxValue)
                return slaves.Where(s => kinds.Contains(s.Template.SlaveKind))
                    .Select(s => s);

            return slaves.Where(s => kinds.Contains(s.Template.SlaveKind))
                .Where(s => s.Transform.WorldId == worldId)
                .Select(s => s);
        }
    }

    private Slave GetSlaveByTlId(uint tlId)
    {
        lock (_slaveListLock)
        {
            var slaves = World.GetAllSlaves();
            foreach (var slave in slaves.Where(slave => slave.TlId == tlId))
            {
                return slave;
            }
            return null;
        }
    }

    public Slave GetSlaveByObjId(uint objId)
    {
        lock (_slaveListLock)
        {
            var slaves = World.GetAllSlaves();
            foreach (var slave in slaves.Where(slave => slave.ObjId == objId))
            {
                return slave;
            }
        }
        return null;
    }

    private Slave GetSlaveByDbId(uint dbId)
    {
        lock (_slaveListLock)
        {
            var slaves = World.GetAllSlaves();
            foreach (var slave in slaves.Where(slave => slave.Id == dbId))
            {
                return slave;
            }
        }
        return null;
    }

    /// <summary>
    /// Unmounts a player from a vehicle
    /// </summary>
    /// <param name="character"></param>
    /// <param name="tlId"></param>
    /// <param name="reason"></param>
    public void UnbindSlave(Character character, uint tlId, AttachUnitReason reason)
    {
        var slave = GetSlaveByTlId(tlId);
        if (character == null || slave == null)
            return;
        lock (character.AttachmentSyncRoot)
        lock (slave.AttachmentSyncRoot)
        {
            var attachPoint = character.AttachedPoint;
            if (!ReferenceEquals(character.ParentWorld, slave.ParentWorld) ||
                !MountSeatAuthorization.IsAttached(character, slave) ||
                !slave.AttachedCharacters.TryGetValue(attachPoint, out var passenger) ||
                !ReferenceEquals(passenger, character))
                return;

            slave.AttachedCharacters.Remove(attachPoint);
            if (attachPoint == AttachPointKind.Driver)
                slave.DriverEscapeDeparture = null;
            ClearSlaveAttachmentState(character);
        }
        ShipHarpoonRopeController.OnOperatorLeftSlave(slave, character);
        character.Buffs.TriggerRemoveOn(BuffRemoveOn.Unmount);
        character.BroadcastPacket(new SCUnitDetachedPacket(character.ObjId, reason), true);
    }

    /// <summary>
    /// Mounts a player on a vehicle
    /// </summary>
    /// <param name="character"></param>
    /// <param name="objId"></param>
    /// <param name="attachPoint"></param>
    /// <param name="bondKind"></param>
    public void BindSlave(Character character, uint objId, AttachPointKind attachPoint, AttachUnitReason bondKind, Doodad interaction = null)
    {
        var slave = GetSlaveByObjId(objId);
        if (character == null || slave == null)
            return;

        lock (character.AttachmentSyncRoot)
        lock (slave.AttachmentSyncRoot)
        {
            if (!ReferenceEquals(GetSlaveByObjId(objId), slave) ||
                !CanEnterSeat(character, slave, attachPoint, interaction, out var position))
                return;

            if (attachPoint == AttachPointKind.Driver && slave.Buffs.CheckBuff((uint)BuffConstants.OwnersMark) &&
                slave.Summoner?.ObjId != character.ObjId)
            {
                character.SendErrorMessage(ErrorMessageType.SlaveAlreadyHasMaster);
                return;
            }

            slave.AttachedCharacters.Add(attachPoint, character);
            if (attachPoint == AttachPointKind.Driver)
                slave.VehicleVelocity = Vector3.Zero;
            character.AttachedPoint = attachPoint;
            character.Transform.StickyParent = null;
            character.Transform.Parent = slave.Transform;
            var points = SlaveGameData.Instance.GetAttachPointsForSlave(slave.ModelId);
            var point = points?.GetValueOrDefault(attachPoint);
            var localPosition = point?.AsPositionVector() ?? Vector3.Transform(
                position - slave.Transform.World.Position, Quaternion.Inverse(slave.Transform.World.ToQuaternion())) / slave.Scale;
            character.Transform.Local.SetPosition(localPosition.X, localPosition.Y, localPosition.Z,
                point?.Roll ?? 0, point?.Pitch ?? 0, point?.Yaw ?? 0);
        }
        character.BroadcastPacket(new SCUnitAttachedPacket(character.ObjId, attachPoint, bondKind, objId), true);
        if (attachPoint == AttachPointKind.Driver)
            character.BroadcastPacket(new SCSlaveBoundPacket(character.Id, objId), true);
        character.Buffs.TriggerRemoveOn(BuffRemoveOn.Mount);
    }

    /// <summary>
    /// Mounts a player on a vehicle
    /// </summary>
    /// <param name="connection"></param>
    /// <param name="tlId">Slave TlId</param>
    public void BindSlave(GameConnection connection, uint tlId)
    {
        var unit = connection.ActiveChar;
        if (unit == null)
            return;

        var slave = GetSlaveByTlId(tlId);
        if (slave == null || slave.IsDead)
            return;

        BindSlave(unit, slave.ObjId, AttachPointKind.Driver, AttachUnitReason.NewMaster);
    }

    internal static bool CanEnterPassengerSeat(Character character, Slave slave)
    {
        if (slave.Template?.HasPassengerSeat != true)
            return false;

        lock (character.AttachmentSyncRoot)
        lock (slave.AttachmentSyncRoot)
            return CanEnterSeat(character, slave, AttachPointKind.Passenger0, null, out _);
    }

    private static bool CanEnterSeat(Character character, Slave slave, AttachPointKind seat,
        Doodad interaction, out Vector3 position) =>
        TryGetSeatPosition(slave, seat, interaction, out position) &&
        !slave.AttachedCharacters.ContainsKey(seat) &&
        MountSeatAuthorization.CanEnter(character, slave, position, MountSeatAuthorization.SlaveRange,
            GetShipDeckSupport(character, slave, seat, interaction));

    private static Transform GetShipDeckSupport(Character character, Slave slave, AttachPointKind seat, Doodad wheel)
    {
        var support = character.Transform.Parent;
        if (support == null || character.Transform.StickyParent != null)
            return null;

        // A passenger standing on the vehicle chassis itself can board its Passenger0 seat.
        if (seat == AttachPointKind.Passenger0 && wheel == null &&
            ReferenceEquals(support, slave.Transform) &&
            slave.Template?.HasPassengerSeat == true &&
            !slave.IsDead && !slave.AttachmentsRetired)
            return support;

        if (seat != AttachPointKind.Driver)
            return null;

        // The operator can stand on the deck or on the installed cannon before taking its Driver seat.
        if (wheel == null)
        {
            const uint harpoonCannonTemplate = 48;
            if (slave.TemplateId != harpoonCannonTemplate || slave.ParentObj is not Slave hull ||
                (!ReferenceEquals(support, hull.Transform) && !ReferenceEquals(support, slave.Transform)) ||
                !ReferenceEquals(slave.Transform.Parent, hull.Transform) || hull.Template?.IsABoat() != true ||
                hull.IsDead || hull.AttachmentsRetired || !hull.AttachedSlaves.Contains(slave))
                return null;

            var attachment = (AttachPointKind)slave.AttachPointId;
            var deckSocket = SlaveGameData.Instance.GetAttachPointsForSlave(hull.ModelId)?.GetValueOrDefault(attachment);
            if (deckSocket == null || slave.Transform.Local.Position != deckSocket.AsPositionVector())
                return null;

            return hull.Template.SlaveBindings.Exists(binding => binding.SlaveId == slave.TemplateId &&
                binding.AttachPointId == attachment) ? support : null;
        }

        // Standing on a deck or its wheel sets Parent without assigning a seat.
        if (wheel.AttachPoint != AttachPointKind.Helms || !ReferenceEquals(wheel.Transform.Parent, slave.Transform) ||
            (!ReferenceEquals(support, slave.Transform) && !ReferenceEquals(support, wheel.Transform)))
            return null;

        var points = SlaveGameData.Instance.GetAttachPointsForSlave(slave.ModelId);
        if (points == null || !points.ContainsKey(AttachPointKind.Driver) || !points.TryGetValue(AttachPointKind.Helms, out var socket))
            return null;
        return wheel.Transform.Local.Position == socket.AsPositionVector() ? support : null;
    }

    internal static bool TryGetSeatPosition(Slave slave, AttachPointKind seat, Doodad interaction, out Vector3 position)
    {
        position = default;
        if (slave?.Template?.Mountable != true || seat == AttachPointKind.None ||
            seat == AttachPointKind.System || !Enum.IsDefined(seat))
            return false;
        if (interaction != null && (!slave.AttachedDoodads.Contains(interaction) ||
            interaction.ParentObjId != slave.ObjId || !ReferenceEquals(interaction.ParentWorld, slave.ParentWorld) ||
            interaction.Despawn > DateTime.MinValue))
            return false;

        var points = SlaveGameData.Instance.GetAttachPointsForSlave(slave.ModelId);
        var point = points?.GetValueOrDefault(seat);
        // A passenger can occupy an authored seat without receiving any mount skills.
        if (seat != AttachPointKind.Driver && interaction == null &&
            !(seat == AttachPointKind.Passenger0 && slave.Template.HasPassengerSeat) &&
            !MateGameData.Instance.HasAttachedSeat(SlaveGameData.Instance.GetSlaveMountSkillList(slave.TemplateId), seat))
            return false;
        if (point != null)
        {
            var world = slave.Transform.World;
            position = world.Position + Vector3.Transform(point.AsPositionVector() * slave.Scale, world.ToQuaternion());
        }
        else if (interaction != null)
            position = interaction.Transform.World.Position;
        else if (seat == AttachPointKind.Driver || (seat == AttachPointKind.Passenger0 && slave.Template.HasPassengerSeat))
            position = slave.Transform.World.Position;
        else
            return false;
        return true;
    }

    internal bool TryBeginAttachmentRemoval(Slave slave, out List<Character> passengers)
    {
        passengers = [];
        if (slave == null)
            return false;
        lock (slave.AttachmentSyncRoot)
        {
            if (slave.AttachmentsRetired || !ReferenceEquals(GetSlaveByObjId(slave.ObjId), slave))
                return false;
            slave.AttachmentsRetired = true;
            passengers = slave.AttachedCharacters.Values.ToList();
            return true;
        }
    }

    /// <summary>
    /// Handles a player's request to remove their vehicle.
    /// </summary>
    public bool Delete(Character owner, uint objId) =>
        RemoveSlave(owner, GetSlaveByObjId(objId), false, RemovalRequest.Player);

    // Logout, instance transfer, and scheduled cleanup must not depend on the
    // player's position or the vehicle's combat state. Keep the caller's cargo policy.
    private bool DeleteForCleanup(Character owner, uint objId, bool ignoreAttachedItemWarning) =>
        RemoveSlave(owner, GetSlaveByObjId(objId), ignoreAttachedItemWarning, RemovalRequest.Cleanup);

    private bool RemoveSlave(Character owner, Slave slaveInfo, bool ignoreAttachedItemWarning, RemovalRequest request,
        bool requireCurrentSummoner = false)
    {
        if (slaveInfo == null)
            return false;
        List<Character> passengers;
        lock (slaveInfo.AttachmentSyncRoot)
        {
            if (slaveInfo.AttachmentsRetired || !ReferenceEquals(GetSlaveByObjId(slaveInfo.ObjId), slaveInfo) ||
                (requireCurrentSummoner && slaveInfo.Id != 0 && slaveInfo.SummoningItem is SummonSlave &&
                    !ReferenceEquals(slaveInfo.Summoner, owner)))
                return false;
            if (request != RemovalRequest.Cleanup && !CanPlayerRemove(owner, slaveInfo, request))
                return false;
            if (!ignoreAttachedItemWarning && slaveInfo.AttachedDoodads.Any(doodad =>
                    doodad.ItemId != 0 || doodad.ItemTemplateId != 0))
            {
                owner?.SendErrorMessage(ErrorMessageType.SlaveEquipmentLoadedItem);
                return false;
            }
            // Player removal must retain a persistent vehicle if its save fails.
            // Internal cleanup keeps its existing save policy.
            var needsSuccessfulSave = request != RemovalRequest.Cleanup &&
                slaveInfo.Id > 0 && slaveInfo.SummoningItem != null;
            var saved = false;
            try
            {
                saved = SaveForRemoval(slaveInfo);
            }
            catch (Exception exception) when (needsSuccessfulSave)
            {
                Logger.Error(exception, "Vehicle removal could not save slave {0}", slaveInfo.Id);
            }
            if (needsSuccessfulSave && !saved)
            {
                owner?.SendErrorMessage(ErrorMessageType.InternalError);
                return false;
            }
            if (!TryBeginAttachmentRemoval(slaveInfo, out passengers))
                return false;
        }

        foreach (var character in passengers)
            UnbindSlave(character, slaveInfo.TlId, AttachUnitReason.SlaveBinding);
        foreach (var attachedSlave in slaveInfo.AttachedSlaves)
        {
            if (!TryBeginAttachmentRemoval(attachedSlave, out var childPassengers))
                continue;
            foreach (var character in childPassengers)
                UnbindSlave(character, attachedSlave.TlId, AttachUnitReason.SlaveBinding);
        }

        var despawnDelayedTime = DateTime.UtcNow.AddSeconds(slaveInfo.Template.PortalTime - 0.5f);

        slaveInfo.Transform.DetachAll();

        foreach (var doodad in slaveInfo.AttachedDoodads)
        {
            // Note, we un-check the persistent flag here, or else the doodad will delete itself from DB as well
            // This is not desired for player owned slaves
            if (owner != null)
                doodad.IsPersistent = false;
            doodad.Despawn = despawnDelayedTime;
            World.SpawnManager.AddDespawn(doodad);
            // doodad.Delete();
        }

        foreach (var attachedSlave in slaveInfo.AttachedSlaves)
        {
            lock (_slaveListLock)
                World.RemoveObject(attachedSlave);
            attachedSlave.Despawn = despawnDelayedTime;
            World.SpawnManager.AddDespawn(attachedSlave);
            //attachedSlave.Delete();
        }

        var world = WorldManager.Instance.GetWorld(slaveInfo.Transform.InstanceId);
        world.Physics.RemoveShip(slaveInfo);
        owner?.BroadcastPacket(new SCSlaveDespawnPacket(slaveInfo.ObjId), true);
        owner?.BroadcastPacket(new SCSlaveRemovedPacket(owner.ObjId, slaveInfo.TlId), true);
        // Item skill effects use this same lock even when their labor cost is zero.
        // Do not let a replacement publish a new location between removal and clear.
        lock (SaveManager.PersistenceSyncRoot)
        {
            lock (_slaveListLock)
                World.RemoveObject(slaveInfo);

            slaveInfo.Despawn = DateTime.UtcNow.AddSeconds(slaveInfo.Template.PortalTime + 0.5f);
            World.SpawnManager.AddDespawn(slaveInfo);
            if (slaveInfo.SummoningItem is SummonSlave summonItem)
            {
                // A rejected removal retains the active location. Accepted removal
                // clears it after the actor leaves the world, including delayed cleanup.
                summonItem.ClearSummonLocation();
                summonItem.IsDirty = true;
                owner?.SendPacket(new SCItemTaskSuccessPacket(ItemTaskType.UpdateSummonMateItem,
                    new ItemUpdate(summonItem), []));
            }
        }
        return true;
    }

    private bool CanPlayerRemove(Character owner, Slave slave, RemovalRequest request)
    {
        if (owner == null || !ReferenceEquals(slave.Summoner, owner) ||
            slave.ParentObj is Slave || slave.OwnerType == BaseUnitType.Slave)
            return false;
        if (slave.IsDead || slave.AttachmentsRetired)
            return false;
        if (!ReferenceEquals(owner.ParentWorld, World) || !ReferenceEquals(slave.ParentWorld, World) ||
            owner.Transform.InstanceId != World.Id || slave.Transform.InstanceId != World.Id)
        {
            owner.SendErrorMessage(ErrorMessageType.SlaveDespawnNearTheSlave);
            return false;
        }
        var visible = slave.IsVisible &&
            WorldManager.GetAround<Slave>(owner).Any(candidate => ReferenceEquals(candidate, slave));
        if (request == RemovalRequest.VisibilityTimeout
                ? visible || !slave.HasExpiredOwnerVisibility(DateTime.UtcNow)
                : !visible)
        {
            // r208022 rejects a missing loaded vehicle actor, rather than testing
            // a fixed distance. Use the same region membership as actor visibility.
            owner.SendErrorMessage(ErrorMessageType.SlaveDespawnNearTheSlave);
            return false;
        }
        if (slave.IsInBattle)
        {
            owner.SendErrorMessage(ErrorMessageType.SlaveCannotRemoveWhileInCombat);
            return false;
        }
        return true;
    }

    /// <summary>
    /// Slave created from spawn effect (e.g. test vehicle from Mirage)
    /// </summary>
    /// <param name="subType">TemplateId</param>
    /// <param name="hideSpawnEffect"></param>
    /// <param name="positionOverride"></param>
    public Slave Create(uint subType, bool hideSpawnEffect = false, Transform positionOverride = null)
    {
        var slave = Create(null, null, subType, null, hideSpawnEffect, positionOverride);

        return slave;
    }

    /// <summary>
    /// Slave created from spawn effect
    /// </summary>
    /// <param name="owner"></param>
    /// <param name="skillData"></param>
    /// <param name="hideSpawnEffect"></param>
    /// <param name="positionOverride"></param>
    public bool Create(Character owner, SkillItem skillData, bool hideSpawnEffect = false, Transform positionOverride = null)
    {
        var sourceItem = ZoneSkillRestrictions.GetSourceItem(owner, skillData);
        if (sourceItem?.Template is not SummonSlaveTemplate itemTemplate ||
            !ZoneSkillRestrictions.CanUseItem(owner, sourceItem, positionOverride?.World.Position))
            return false;
        var slaveTemplate = SlaveGameData.Instance.GetSlaveTemplate(itemTemplate.SlaveId);
        if (slaveTemplate == null || !ZoneSkillRestrictions.CanUseItem(owner, sourceItem,
                GetItemSpawnDestination(owner.Transform.World, null, positionOverride, slaveTemplate.SpawnYOffset)))
            return false;
        if (!CanSummonItem(owner, sourceItem, DateTime.UtcNow))
            return false;
        var activeSlaveInfo = GetActiveSlaveByOwnerObjId(owner.ObjId);
        if (activeSlaveInfo != null && !Delete(owner, activeSlaveInfo.ObjId))
            return false;

        return Create(owner, null, itemTemplate.SlaveId, sourceItem, hideSpawnEffect, positionOverride) != null;
    }

    internal static Vector3 GetItemSpawnDestination(PositionAndRotation ownerPosition,
        WorldSpawnPosition spawnerPosition, Transform positionOverride, float spawnYOffset)
    {
        if (positionOverride != null)
            return positionOverride.World.Position;
        var position = spawnerPosition == null ? ownerPosition.Clone() : new PositionAndRotation(
            spawnerPosition.X, spawnerPosition.Y, spawnerPosition.Z,
            spawnerPosition.Roll, spawnerPosition.Pitch, spawnerPosition.Yaw);
        position.AddDistanceToFront(Math.Clamp(spawnYOffset, 5f, 50f));
        return position.Position;
    }

    internal static void PlaceLegacyBoat(PositionAndRotation position, WorldTemplate terrain, WaterBodies water, ShipModelV1 model)
    {
        // Keep the initial waterline if no forward probe has sufficient measured depth.
        position.SetHeight(water.GetWaterSurface(position.Position, out _));
        var minimumDepth = model.MassBoxSizeZ - model.MassCenterZ + 1f;
        for (var distance = 0f; distance < 50f + model.MassBoxSizeX; distance += 1f)
        {
            var probe = position.Clone();
            probe.AddDistanceToFront(distance);
            var point = probe.Position;
            if (!terrain.TryGetHeight(point.X, point.Y, out var seabed))
                continue;

            var surface = water.GetWaterSurface(point, out _);
            if (surface - seabed > minimumDepth)
            {
                position.SetPosition(point.X, point.Y, surface);
                break;
            }
        }

        var keelOffset = (model.MassCenterZ < 0f ? model.MassCenterZ / 2f : 0f) - model.KeelHeight;
        position.SetHeight(position.Position.Z + keelOffset);
    }

    internal static void ApplyPortalBoatWaterline(PositionAndRotation position, WaterBodies water)
    {
        if (water == null)
            return;
        var surface = water.GetWaterSurface(position.Position, out _);
        var densityMultiplier = AAEmu.Game.Physics.Forces.Buoyancy.ShipWaterDensityMul;
        if (!float.IsFinite(surface) || densityMultiplier <= 0f)
            return;

        var targetZ = surface - 1f / (AAEmu.Game.Physics.Forces.Buoyancy.BaseWaterDensity * densityMultiplier);
        if (position.Position.Z < targetZ)
            position.SetHeight(targetZ);
    }

    internal static bool CanSummonItem(Character owner, Item item, DateTime now)
    {
        if (item is not SummonSlave summonItem)
            return true;
        var error = summonItem.GetSpawnError(now, out var secondsRemaining);
        if (error == ErrorMessageType.NoErrorMessage)
            return true;
        if (error == ErrorMessageType.SlaveSpawnErrorNeedRepairTime)
            owner?.SendErrorMessage(error, secondsRemaining);
        else
            owner?.SendErrorMessage(error);
        return false;
    }

    // added "/slave spawn <templateId>" to be called from the script command
    /// <summary>
    /// Slave created by player or spawn effect, use either useSpawner or templateId
    /// </summary>
    /// <param name="owner"></param>
    /// <param name="useSpawner"></param>
    /// <param name="templateId"></param>
    /// <param name="item"></param>
    /// <param name="hideSpawnEffect"></param>
    /// <param name="positionOverride"></param>
    /// <returns>Newly created Slave</returns>
    public Slave Create(Character owner, SlaveSpawner useSpawner, uint templateId, Item item = null, bool hideSpawnEffect = false, Transform positionOverride = null)
    {
        var slaveTemplate = SlaveGameData.Instance.GetSlaveTemplate(useSpawner?.UnitId ?? templateId);
        if (slaveTemplate == null) return null;
        if (!CanSummonItem(owner, item, DateTime.UtcNow))
            return null;

        if (owner != null && item != null)
        {
            var destination = GetItemSpawnDestination(owner.Transform.World, useSpawner?.Position,
                positionOverride, slaveTemplate.SpawnYOffset);
            if (!ZoneSkillRestrictions.CanUseItem(owner, item, destination))
                return null;
        }

        var tlId = (ushort)TlIdManager.Instance.GetNextId();
        var objId = ObjectIdManager.Instance.GetNextId();

        using var spawnPos = positionOverride?.CloneDetached() ?? new Transform(null);
        spawnPos.InstanceId = World.Id;

        var dbId = 0u;
        var slaveName = string.Empty;
        var slaveHp = 1;
        var slaveMp = 1;
        var isLoadedPlayerSlave = false;

        // Check if there's already a slave attached to the summon item (if any)
        #region load_saved_slave
        if (owner?.Id > 0 && item?.Id > 0)
        {
            using var connection = MySQL.CreateConnection();
            using var command = connection.CreateCommand();
            // Sorting required to make sure parenting doesn't produce invalid parents (normally)

            // owner_type 0 = BaseUnitType.Character
            command.CommandText = "SELECT * FROM slaves  WHERE (owner_type = 0) AND (owner_id = @playerId) AND (summoner = @playerId) AND (item_id = @itemId) LIMIT 1";
            command.Parameters.AddWithValue("@playerId", owner.Id);
            command.Parameters.AddWithValue("@itemId", item.Id);
            command.Prepare();
            using var reader = command.ExecuteReader();
            while (reader.Read())
            {
                dbId = reader.GetUInt32("id");
                // var slaveItemId = reader.GetUInt32("item_id");
                // var slaveOwnerId = reader.GetUInt32("owner");
                slaveName = reader.GetString("name");
                // var slaveCreatedAt = reader.GetDateTime("created_at");
                // var slaveUpdatedAt = reader.GetDateTime("updated_at");
                slaveHp = reader.GetInt32("hp");
                slaveMp = reader.GetInt32("mp");
                // Coords are saved, but not really used when summoning and are only required to show vehicle
                // location after a server restart (if it was still summoned)
                // var slaveX = reader.GetFloat("x");
                // var slaveY = reader.GetFloat("y");
                // var slaveZ = reader.GetFloat("z");
                isLoadedPlayerSlave = true;
                break;
            }
        }
        #endregion

        // Put it at the correct location
        if (positionOverride == null)
        {
            if (owner == null && useSpawner == null)
            {
                Logger.Warn($"Tried creating a slave without a defined position, either use a Owner, Spawner or PositionOverride");
                return null;
            }

            if (useSpawner != null)
            {
                spawnPos.ApplyWorldSpawnPosition(useSpawner.Position, WorldManager.DefaultInstanceId);
            }
            else
            {
                spawnPos.ApplyWorldTransformToLocalPosition(owner.Transform, owner.Transform.InstanceId);
            }

            // If no spawn position override has been provided, then handle normal spawning algorithm

            // owner.SendMessage("SlaveSpawnOffset: x:{0} y:{1}", slaveTemplate.SpawnXOffset, slaveTemplate.SpawnYOffset);
            if (owner != null)
            {
                spawnPos.Local.AddDistanceToFront(Math.Clamp(slaveTemplate.SpawnYOffset, 5f, 50f));
            }
            // INFO: Seems like X offset is defined as the size of the vehicle summoned, but visually it's nicer if we just ignore this 
            // spawnPos.Local.AddDistanceToRight(slaveTemplate.SpawnXOffset);
            if (slaveTemplate.IsABoat())
            {
                var world = WorldManager.Instance.GetWorld(spawnPos.InstanceId);
                if (world == null)
                {
                    Logger.Fatal($"Unable to find world to spawn in {spawnPos.WorldId}");
                    return null;
                }

                var shipModel = ModelManager.Instance.GetShipModel(slaveTemplate.ModelId);
                PlaceLegacyBoat(spawnPos.Local, world.Template, world.Water, shipModel);
            }
            else if (World.Template.GeoData?.TryGetGroundSurface(spawnPos.World.Position, out var ground) == true)
            {
                spawnPos.Local.SetHeight(ground.Height);
            }

            // Always spawn horizontal(level) and 90° CCW of the player
            spawnPos.Local.SetRotation(0f, 0f, owner?.Transform.World.Rotation.Z + MathF.PI / 2 ?? useSpawner.Position.Yaw);
        }

        // Get new Id to save if it has a player as owner
        if (owner?.Id > 0 && dbId <= 0)
            dbId = CharacterIdManager.Instance.GetNextId(); // CharacterIdManager uses both character and slave IDs to populate

        // Update the summoning item
        if (item is SummonSlave slaveSummonItem)
        {
            slaveSummonItem.SlaveType = 0x02;
            slaveSummonItem.SlaveDbId = dbId;
            slaveSummonItem.SummonLocation = spawnPos.World.Position;
            slaveSummonItem.RepairStartTime = DateTime.MinValue; // reset timer here
            slaveSummonItem.IsDirty = true;
            owner?.SendPacket(new SCItemTaskSuccessPacket(ItemTaskType.UpdateSummonMateItem, new ItemUpdate(item), []));
        }

        // Create the Slave (packet)
        #region spawn_base_slave
        owner?.BroadcastPacket(new SCSlaveCreatedPacket(owner.ObjId, tlId, objId, hideSpawnEffect, 0, owner.Name), true);
        var summonedSlave = new Slave
        {
            ParentWorld = World,
            TlId = tlId,
            ObjId = objId,
            TemplateId = slaveTemplate.Id,
            Name = string.IsNullOrWhiteSpace(slaveName) ? slaveTemplate.Name : slaveName,
            Level = (byte)slaveTemplate.Level,
            ModelId = slaveTemplate.ModelId,
            Template = slaveTemplate,
            Hp = slaveHp,
            Mp = slaveMp,
            Faction = owner?.Faction ?? FactionManager.Instance.GetFaction(slaveTemplate.FactionId),
            Id = dbId,
            Summoner = owner,
            SummoningItem = item,
            SpawnTime = DateTime.UtcNow,
            Spawner = useSpawner,
            OwnerType = owner != null ? BaseUnitType.Character : BaseUnitType.Invalid,
            OwnerId = owner?.Id ?? 0,
            OwnerObjId = owner?.ObjId ?? 0,
        };

        ApplySlaveBonuses(summonedSlave);

        // If it was loaded from DB, restore previous its HP/MP
        if (!isLoadedPlayerSlave)
        {
            summonedSlave.Hp = summonedSlave.MaxHp;
            summonedSlave.Mp = summonedSlave.MaxMp;
        }

        // Equip it's default items
        // TODO: Implement vehicle customization
        var itemPack = SlaveGameData.Instance.GetSlaveInitialItemPack(summonedSlave.Template.SlaveInitialItemPackId);
        if (itemPack != null)
        {
            foreach (var initialItem in itemPack)
            {
                // var newItem = new Item(WorldManager.DefaultWorldId,ItemManager.Instance.GetTemplate(initialItem.itemId),1);
                var newItem = ItemManager.Instance.Create(initialItem.itemId, 1, 0, false);
                summonedSlave.Equipment.AddOrMoveExistingItem(ItemTaskType.Invalid, newItem, initialItem.equipSlotId);
            }
        }

        // Camp HP/MP values as needed 
        summonedSlave.Hp = Math.Min(summonedSlave.Hp, summonedSlave.MaxHp);
        summonedSlave.Mp = Math.Min(summonedSlave.Mp, summonedSlave.MaxMp);

        // Reset HP on "dead" vehicles (can't summon with 0 HP)
        if (summonedSlave.Hp <= 0)
            summonedSlave.Hp = summonedSlave.MaxHp;

        // Move it to target location, and call spawn packet
        summonedSlave.Transform = spawnPos.CloneDetached(summonedSlave);

        if (summonedSlave.Template.IsABoat() && summonedSlave.Template.PortalTime > 0f)
        {
            var spawnWorld = WorldManager.Instance.GetWorld(summonedSlave.Transform.InstanceId);
            ApplyPortalBoatWaterline(summonedSlave.Transform.Local, spawnWorld?.Water);
        }

        summonedSlave.Spawn();
        #endregion

        // If this was a previously saved slave, load doodads from DB and spawn them
        if (isLoadedPlayerSlave)
        {
            var doodadSpawnCount = World.SpawnManager.SpawnPersistentDoodads(DoodadOwnerType.Slave, (int)summonedSlave.Id, summonedSlave, true);
            Logger.Debug($"Loaded {doodadSpawnCount} doodads from DB for Slave {summonedSlave.ObjId} (Db: {summonedSlave.Id}");
        }

        // Apply equipped gear (used for future parts customization)
        summonedSlave.UpdateGearBonuses(null, null);

        // Create all remaining doodads that where not previously loaded
        foreach (var doodadBinding in summonedSlave.Template.DoodadBindings)
        {
            // If this AttachPoint has already been spawned, skip its creation
            if (summonedSlave.AttachedDoodads.Any(d => d.AttachPoint == doodadBinding.AttachPointId))
                continue;

            // Create attached doodad
            var doodad = new Doodad
            {
                ObjId = ObjectIdManager.Instance.GetNextId(),
                TemplateId = doodadBinding.DoodadId,
                OwnerObjId = owner?.ObjId ?? 0,
                ParentObjId = summonedSlave.ObjId,
                AttachPoint = doodadBinding.AttachPointId,
                OwnerId = owner?.Id ?? 0,
                PlantTime = summonedSlave.SpawnTime,
                OwnerType = DoodadOwnerType.Slave,
                OwnerDbId = summonedSlave.Id,
                Template = DoodadManager.Instance.GetTemplate(doodadBinding.DoodadId),
                Data = (byte)doodadBinding.AttachPointId, // copy of AttachPointId
                ParentObj = summonedSlave,
                ParentWorld = summonedSlave.ParentWorld, // FIX: Spawn() throws "no owning parent world" without this
                Faction = summonedSlave.Faction,
                Type2 = 1u, // Flag: No idea why it's 1 for slave's doodads, seems to be 0 for everything else
                Spawner = null,
            };

            doodad.SetScale(doodadBinding.Scale);

            doodad.FuncGroupId = doodad.GetFuncGroupId();
            doodad.Transform = summonedSlave.Transform.CloneAttached(doodad);
            doodad.Transform.Parent = summonedSlave.Transform;

            // NOTE: In 1.2 we can't replace slave parts like sail, so just apply it to all the doodads on spawn
            // Should probably have a check somewhere if a doodad can have the UCC applied or not
            if (item != null && item.HasFlag(ItemFlag.HasUCC) && item.UccId > 0)
                doodad.UccId = item.UccId;

            ApplyAttachPointLocation(summonedSlave, doodad, doodadBinding.AttachPointId);

            summonedSlave.AttachedDoodads.Add(doodad);
            doodad.InitDoodad();
            doodad.Spawn();

            // Only set IsPersistent if the binding is defined as such
            if (owner?.Id > 0 && item?.Id > 0 && doodadBinding.Persist)
            {
                doodad.IsPersistent = true;
                doodad.Save();
            }
        }

        // Spawn Slave's slaves
        foreach (var slaveBinding in summonedSlave.Template.SlaveBindings)
        {
            if (slaveBinding.OwnerType != "Slave")
                continue;

            // TODO: When vehicle customization gets added this part needs addition of the related item Ids

            var childDbId = 0u;
            var childSlaveName = string.Empty;
            var childSlaveHp = 1;
            var childSlaveMp = 1;
            var childSlaveTemplateId = 0u;
            //var isLoadedPlayerChildSlave = false;

            // Only check if the parent was saved as well
            if (summonedSlave.Id > 0)
            {
                using var connection = MySQL.CreateConnection();
                using var command = connection.CreateCommand();

                // owner_type 2 = BaseUnitType.Slave
                command.CommandText = "SELECT * FROM slaves  WHERE (owner_type = 2) AND (owner_id = @ownerId) AND (summoner = @summoner) AND (attach_point = @attachPoint) LIMIT 1";
                command.Parameters.AddWithValue("@ownerId", summonedSlave.Id);
                command.Parameters.AddWithValue("@summoner", owner?.Id ?? 0);
                command.Parameters.AddWithValue("@attachPoint", slaveBinding.AttachPointId);
                command.Prepare();
                using var reader = command.ExecuteReader();
                while (reader.Read())
                {
                    childDbId = reader.GetUInt32("id");
                    childSlaveTemplateId = reader.GetUInt32("template_id");
                    childSlaveName = reader.GetString("name");
                    childSlaveHp = reader.GetInt32("hp");
                    childSlaveMp = reader.GetInt32("mp");
                    //isLoadedPlayerChildSlave = true;
                    break;
                }
            } // Parent Slave has DB Id

            if (summonedSlave.Id > 0 && childDbId <= 0)
                childDbId = CharacterIdManager.Instance.GetNextId(); // Slaves of Persistent Slaves are always persistent as well

            var childSlaveTemplate = SlaveGameData.Instance.GetSlaveTemplate(childSlaveTemplateId > 0 ? childSlaveTemplateId : slaveBinding.SlaveId);
            var childTlId = (ushort)TlIdManager.Instance.GetNextId();
            var childObjId = ObjectIdManager.Instance.GetNextId();
            var childSlave = new Slave
            {
                TlId = childTlId,
                ObjId = childObjId,
                ParentObj = summonedSlave,
                TemplateId = childSlaveTemplate.Id,
                Name = string.IsNullOrWhiteSpace(childSlaveName) ? childSlaveTemplate.Name : childSlaveName,
                Level = (byte)childSlaveTemplate.Level,
                ModelId = childSlaveTemplate.ModelId,
                Template = childSlaveTemplate,
                Hp = childSlaveHp,
                Mp = childSlaveMp,
                Faction = summonedSlave.Faction,
                Id = childDbId,
                Summoner = summonedSlave.Summoner,
                SpawnTime = DateTime.UtcNow,
                AttachPointId = (sbyte)slaveBinding.AttachPointId,
                OwnerObjId = summonedSlave.ObjId,
                OwnerType = BaseUnitType.Slave,
                OwnerId = summonedSlave.Id,
            };

            ApplySlaveBonuses(childSlave);

            // NOTE: Un-comment this if to enable persistent HP for child slaves (e.g. canons), give full HP otherwise
            // TODO: Re-enable this when vehicle customization is enabled
            // if (!isLoadedPlayerChildSlave)
            {
                childSlave.Hp = childSlave.MaxHp;
                childSlave.Mp = childSlave.MaxMp;
            }

            // Child Slaves will always have their location reset
            childSlave.Transform = summonedSlave.Transform.CloneDetached(childSlave);
            childSlave.Transform.Parent = summonedSlave.Transform;

            ApplyAttachPointLocation(summonedSlave, childSlave, slaveBinding.AttachPointId);

            summonedSlave.AttachedSlaves.Add(childSlave);
            childSlave.Spawn();
            childSlave.PostUpdateCurrentHp(childSlave, 0, childSlave.Hp, KillReason.Unknown);

            // NOTE: This Save is not needed, actual saving will be done by being forwarded from the parent below
            // if (childSlave.Id > 0)
            //     childSlave.Save();
        }

        // If it's a boat, add it to boat physics
        if (summonedSlave.Template.IsABoat())
        {
            var world = WorldManager.Instance.GetWorld(owner.Transform.InstanceId);
            world.Physics.AddShip(summonedSlave);
        }

        owner?.SendPacket(new SCMySlavePacket(summonedSlave.ObjId, summonedSlave.TlId, summonedSlave.Name,
            summonedSlave.TemplateId,
            summonedSlave.Hp, summonedSlave.MaxHp,
            summonedSlave.Transform.World.Position.X,
            summonedSlave.Transform.World.Position.Y,
            summonedSlave.Transform.World.Position.Z
        ));

        // Save to DB
        summonedSlave.Save();

        summonedSlave.PostUpdateCurrentHp(summonedSlave, 0, summonedSlave.Hp, KillReason.Unknown);
        UpdateSlaveRepairPoints(summonedSlave);

        return summonedSlave;
    }

    /// <summary>
    /// Use loaded attachPoint location and apply them depending on the slave and point
    /// </summary>
    /// <param name="slave">Owner</param>
    /// <param name="baseUnit">GameObject to apply to</param>
    /// <param name="attachPoint">Location to apply</param>
    private void ApplyAttachPointLocation(Slave slave, GameObject baseUnit, AttachPointKind attachPoint)
    {
        var attachPoints = SlaveGameData.Instance.GetAttachPointsForSlave(slave.ModelId);
        if (attachPoints != null)
        {
            if (attachPoints.TryGetValue(attachPoint, out var value))
            {
                // A hull updates the same child transform that it registered at spawn.
                if (!ReferenceEquals(baseUnit.Transform.Parent, slave.Transform))
                    baseUnit.Transform = slave.Transform.CloneAttached(baseUnit);
                baseUnit.Transform.Local.SetPosition(value.X, value.Y, value.Z, value.Roll, value.Pitch, value.Yaw);
                Logger.Debug($"Model id: {slave.ModelId} attachment {attachPoint} => pos {value} = {baseUnit.Transform}");
                return;
            }

            Logger.Warn($"Model id: {slave.ModelId} incomplete attach point information");
        }
        else
        {
            Logger.Warn($"Model id: {slave.ModelId} has no attach point information");
        }
    }

    internal static void RestoreSavedRackPosition(Slave vehicle, Doodad rack)
    {
        if (rack.TemplateId != 3446)
            return;

        var points = SlaveGameData.Instance.GetAttachPointsForSlave(vehicle.ModelId);
        if (points == null || !points.TryGetValue(rack.AttachPoint, out var socket))
            return;

        var local = rack.Transform.Local;
        // Both generations originally saved their two cargo racks at the origin with no rotation.
        if ((vehicle.TemplateId, vehicle.ModelId) is (106, 1323) or (112, 1371) or (116, 1406) or
                (126, 1460) or (127, 1461) or (128, 1462) &&
            rack.AttachPoint is AttachPointKind.Box0 or AttachPointKind.Box1 &&
            local.Position == Vector3.Zero && local.Rotation == Vector3.Zero)
            local.SetPosition(socket.X, socket.Y, socket.Z, socket.Roll, socket.Pitch, socket.Yaw);
        // Older saves placed the Merchant Schooner's second cargo rack at Box13.
        else if (vehicle.ModelId == 1205 && rack.AttachPoint == AttachPointKind.Box1 &&
                 points.TryGetValue(AttachPointKind.Box13, out var box13) &&
                 Vector3.DistanceSquared(local.Position, box13.AsPositionVector()) < 0.000001f)
            local.SetPosition(socket.AsPositionVector());
    }

    /// <summary>
    /// Applies buff and bonuses to Slave
    /// </summary>
    /// <param name="summonedSlave"></param>
    private static void ApplySlaveBonuses(Slave summonedSlave)
    {
        // Add Passive buffs
        foreach (var buff in summonedSlave.Template.PassiveBuffs)
        {
            var passive = SkillManager.Instance.GetPassiveBuffTemplate(buff.PassiveBuffId);
            summonedSlave.Buffs.AddBuff(passive.BuffId, summonedSlave);
        }

        // Add Normal initial buffs
        foreach (var buff in summonedSlave.Template.InitialBuffs)
            summonedSlave.Buffs.AddBuff(buff.BuffId, summonedSlave);

        // Apply bonuses
        foreach (var bonusTemplate in summonedSlave.Template.Bonuses)
        {
            var bonus = new Bonus
            {
                Template = bonusTemplate,
                Value = bonusTemplate.Value // TODO using LinearLevelBonus
            };
            summonedSlave.AddBonus(0, bonus);
        }
    }

    /// <summary>
    /// Starts task that sends the MySlave packets to players (updates markers on the map)
    /// </summary>
    public void Initialize()
    {
        _sendMySlaveTask = new SendMySlaveTask(World);
        TaskManager.Instance.Schedule(_sendMySlaveTask, TimeSpan.Zero, TimeSpan.FromSeconds(5));
    }

    internal void Stop()
    {
        if (_sendMySlaveTask != null)
            TaskManager.Instance.Cancel(_sendMySlaveTask);
    }

    /// <summary>
    /// Used by SendMySlaveTask
    /// </summary>
    public void SendMySlavePacketToAllOwners()
    {
        var slaves = World.GetAllSlaves();

        foreach (var slave in slaves)
        {
            if (slave.Summoner != null)
            {
                var owner = WorldManager.Instance.GetCharacterByObjId(slave.Summoner.ObjId);
                owner?.SendPacket(new SCMySlavePacket(slave.ObjId, slave.TlId, slave.Name, slave.TemplateId,
                    slave.Hp, slave.MaxHp,
                    slave.Transform.World.Position.X,
                    slave.Transform.World.Position.Y,
                    slave.Transform.World.Position.Z));
            }
        }
    }

    /// <summary>
    /// Checks if a specified object is mounted on a slave, and returns it's position
    /// </summary>
    /// <param name="objId"></param>
    /// <param name="attachPoint">Attach point the object is on</param>
    /// <returns>Slave the object is on or null of none</returns>
    public Slave GetIsMounted(uint objId, out AttachPointKind attachPoint)
    {
        var slaves = World.GetAllSlaves();
        attachPoint = AttachPointKind.None;
        lock (_slaveListLock)
        {
            foreach (var slave in slaves)
                foreach (var unit in slave.AttachedCharacters)
                {
                    if (unit.Value.ObjId == objId)
                    {
                        attachPoint = unit.Key;
                        return slave;
                    }
                }
        }

        return null;
    }

    /// <summary>
    /// Handles r208022's automatic removal after 300 seconds without the vehicle actor.
    /// </summary>
    /// <param name="character"></param>
    /// <param name="slaveTlId"></param>
    public bool RemoveActiveSlave(Character character, ushort slaveTlId)
    {
        var slave = GetSlaveByTlId(slaveTlId);
        return RemoveSlave(character, slave, false, RemovalRequest.VisibilityTimeout);
    }

    /// <summary>
    /// Performs the Rider's Escape action
    /// </summary>
    /// <param name="player"></param>
    /// <param name="skillCastPositionTarget"></param>
    public void RidersEscape(Character player, SkillCastPositionTarget skillCastPositionTarget)
    {
        var mySlave = GetActiveSlaveByOwnerObjId(player.ObjId);
        if (mySlave == null)
        {
            Logger.Warn($"{player.Name} using Rider's Escape with no slave active!");
            return;
        }

        // NOTE: ObjId and TlId gets retained during Rider's Escape

        // Despawn effect
        mySlave.BroadcastPacket(new SCSlaveDespawnPacket(mySlave.ObjId), true);
        mySlave.BroadcastPacket(new SCSlaveRemovedPacket(mySlave.ObjId, mySlave.TlId), true);
        mySlave.SendPacket(new SCUnitsRemovedPacket([mySlave.ObjId]));

        // Move location
        mySlave.SetPosition(skillCastPositionTarget.PosX, skillCastPositionTarget.PosY, skillCastPositionTarget.PosZ, 0f, 0f, skillCastPositionTarget.PosRot);
        // Without this offset, it just doesn't feel right
        mySlave.Transform.Local.AddDistanceToFront(mySlave.Template.SpawnXOffset / 2f);
        mySlave.Transform.Local.AddDistanceToRight(mySlave.Template.SpawnYOffset / 2f);

        // Respawn effect
        mySlave.Hide(); // Hide is needed for it's internals
        mySlave.Spawn();
        //mySlave.SendPacket(new SCUnitStatePacket(mySlave));
        //mySlave.SendPacket(new SCUnitPointsPacket(mySlave.ObjId, mySlave.Hp, mySlave.Mp));
        //mySlave.SendPacket(new SCSlaveStatePacket(mySlave.ObjId, mySlave.TlId, mySlave.Summoner.Name, mySlave.Summoner.ObjId, mySlave.Id));
    }

    /// <summary>
    /// Spawns or de-spawns repairs points on the vehicle based on it's HP
    /// </summary>
    /// <param name="slave"></param>
    public void UpdateSlaveRepairPoints(Slave slave)
    {
        var hpPercent = slave.Hp * 100 / slave.MaxHp;

        var repairPoints = 0;
        if (hpPercent is < 100 and >= 75)
            repairPoints = slave.Template.Hp75DoodadCount;
        else if (hpPercent is < 75 and >= 50)
            repairPoints = slave.Template.Hp50DoodadCount;
        else if (hpPercent is < 50 and >= 25)
            repairPoints = slave.Template.Hp25DoodadCount;
        else if (hpPercent < 25)
            repairPoints = slave.Template.HealingPointDoodads.Count; // Use max points or Hp 25% ?

        // Get Current Count
        var currentHealPoints = new List<Doodad>();
        var unUsedHealPoints = new List<AttachPointKind>();
        foreach (var healBinding in slave.Template.HealingPointDoodads)
            unUsedHealPoints.Add(healBinding.AttachPointId);

        foreach (var doodad in slave.AttachedDoodads)
        {
            if (doodad.AttachPoint < AttachPointKind.HealPoint0 || doodad.AttachPoint > AttachPointKind.HealPoint9)
                continue;
            currentHealPoints.Add(doodad);
            unUsedHealPoints.Remove(doodad.AttachPoint);
        }

        var pointsToAdd = repairPoints - currentHealPoints.Count;
        if (pointsToAdd < 0)
        {
            // We have too many points, remove some
            for (var iRemove = pointsToAdd; iRemove < 0; iRemove++)
            {
                var i = Random.Shared.Next(currentHealPoints.Count);
                var doodad = currentHealPoints[i];
                if (doodad == null)
                    continue;

                doodad.Hide();
                doodad.Despawn = DateTime.UtcNow;
                World.SpawnManager.AddDespawn(doodad);
                slave.AttachedDoodads.Remove(doodad);
                currentHealPoints.Remove(doodad);
                unUsedHealPoints.Add(doodad.AttachPoint);
                doodad.Delete();
            }
        }

        if (pointsToAdd > 0 && unUsedHealPoints.Count > 0)
        {
            // We don't have enough points, add some
            for (var iAdd = 0; iAdd < pointsToAdd && unUsedHealPoints.Count > 0; iAdd++)
            {
                // pick a random spot
                var wreckPointLocation = unUsedHealPoints[Random.Shared.Next(unUsedHealPoints.Count)];
                unUsedHealPoints.Remove(wreckPointLocation);
                var healBinding = slave.Template.HealingPointDoodads.FirstOrDefault(p => p.AttachPointId == wreckPointLocation);
                if (healBinding == null)
                {
                    Logger.Error($"Somehow failed to grab a healing point {wreckPointLocation} for {slave.TemplateId}");
                    return;
                }

                var wreckArea = new Doodad
                {
                    ObjId = ObjectIdManager.Instance.GetNextId(),
                    TemplateId = healBinding.DoodadId,
                    OwnerObjId = slave.OwnerObjId,
                    ParentObjId = slave.ObjId,
                    AttachPoint = wreckPointLocation,
                    OwnerId = slave.Summoner?.Id ?? 0,
                    PlantTime = DateTime.UtcNow,
                    OwnerType = DoodadOwnerType.Slave,
                    OwnerDbId = slave.Id,
                    Template = DoodadManager.Instance.GetTemplate(healBinding.DoodadId),
                    Data = (byte)wreckPointLocation, // copy of AttachPointId
                    ParentObj = slave,
                    ParentWorld = slave.ParentWorld, // FIX: Spawn() throws "no owning parent world" without this
                    Faction = slave.Faction, // FactionManager.Instance.GetFaction(FactionsEnum.Friendly),
                    Type2 = 1u, // Flag: No idea why it's 1 for slave's doodads, seems to be 0 for everything else
                    Spawner = null,
                    IsPersistent = false,
                };

                wreckArea.SetScale(1f);
                ApplyAttachPointLocation(slave, wreckArea, wreckPointLocation);

                wreckArea.FuncGroupId = wreckArea.GetFuncGroupId();

                slave.AttachedDoodads.Add(wreckArea);
                currentHealPoints.Add(wreckArea);
                wreckArea.Spawn();
            }
        }
    }

    /// <summary>
    /// De-spawns all vehicles owned by the specified player 
    /// </summary>
    /// <param name="owner"></param>
    public void RemoveAndDespawnAllActiveOwnedSlaves(Character owner)
    {
        RemoveAndDespawnAllActiveOwnedSlaves(owner, false);
    }

    /// <summary>
    /// De-spawns all vehicles owned by the specified player
    /// </summary>
    /// <param name="owner"></param>
    /// <param name="forceDelete">If true, will force delete attached items</param>
    public void RemoveAndDespawnAllActiveOwnedSlaves(Character owner, bool forceDelete)
    {
        var activeSlaveInfo = GetActiveSlaveByOwnerObjId(owner.ObjId);
        if (activeSlaveInfo != null)
        {
            // A delayed logout callback may still refer to the previous Character object.
            RemoveSlave(owner, activeSlaveInfo, forceDelete, RemovalRequest.Cleanup, requireCurrentSummoner: true);
        }

        ClearSlaveAttachmentState(owner);
    }

    private static void ClearSlaveAttachmentState(Character character)
    {
        character.Transform.Parent = null;
        character.Transform.StickyParent = null;
        character.IsRiding = false;
        character.AttachedPoint = AttachPointKind.None;
    }

    /// <summary>
    /// RemoveAndDespawnTestSlave - deleting Mirage's test transport
    /// </summary>
    /// <param name="owner"></param>
    /// <param name="slaveObjId"></param>
    /// <returns></returns>
    public void RemoveAndDespawnTestSlave(Character owner, uint slaveObjId)
    {
        DeleteForCleanup(owner, slaveObjId, false);
    }

    /// <summary>
    /// Deleted the slave attached to an Item, deletes it's stored doodads and slaves, and removed them from the DB 
    /// </summary>
    /// <param name="summonSlaveItem"></param>
    /// <returns></returns>
    public bool OnDeleteSlaveItem(SummonSlave summonSlaveItem)
    {
        if (summonSlaveItem.SlaveDbId <= 0)
            return false;

        if (!summonSlaveItem.CanDestroy())
            return false;

        var slaveIdToDelete = summonSlaveItem.SlaveDbId;

        // Despawn the slave if it's currently active
        var currentActiveSlave = GetSlaveByDbId(slaveIdToDelete);
        if (currentActiveSlave != null)
            DeleteForCleanup(currentActiveSlave.Summoner, currentActiveSlave.ObjId, true);

        // Remove the slave from DB
        using var connection = MySQL.CreateConnection();
        if (!DeleteSlaveById(connection, null, slaveIdToDelete))
            return false;

        return true;
    }

    /// <summary>
    /// Deletes a Vehicle from the DB (entry only) 
    /// </summary>
    /// <param name="connection">DB Connection</param>
    /// <param name="transaction">optional transaction</param>
    /// <param name="dbId">Slave DB Id</param>
    /// <returns></returns>
    private bool DeleteSlaveById(MySqlConnection connection, MySqlTransaction transaction, uint dbId)
    {
        using var command = connection.CreateCommand();
        command.Connection = connection;
        if (transaction != null)
            command.Transaction = transaction;
        var deleteCount = 0;

        using (var deleteCommand = connection.CreateCommand())
        {
            deleteCommand.CommandText = $"DELETE FROM slaves WHERE `id` = @removeId";
            deleteCommand.Parameters.AddWithValue("@removeId", dbId);
            deleteCommand.Prepare();
            deleteCount += deleteCommand.ExecuteNonQuery();
        }

        var childDoodadsToRemove = new List<uint>();
        var childSlavesToRemove = new List<uint>();

        // Get list of child doodads to remove
        command.CommandText = "SELECT * FROM doodads WHERE (owner_type = 2) AND (house_id = @ownerId)";
        command.Parameters.AddWithValue("@ownerId", dbId);
        command.Prepare();
        using (var reader = command.ExecuteReader())
        {
            while (reader.Read())
                childDoodadsToRemove.Add(reader.GetUInt32("id"));
        }

        // Get a list of child slaves to remove
        command.CommandText = "SELECT * FROM slaves  WHERE (owner_type = 2) AND (owner_id = @ownerId)";
        // command.Parameters.AddWithValue("@ownerId", dbId); // we're recycling the one above
        command.Prepare();
        using (var reader = command.ExecuteReader())
        {
            while (reader.Read())
                childSlavesToRemove.Add(reader.GetUInt32("id"));
        }

        // Actually call function to remove
        foreach (var childDoodad in childDoodadsToRemove)
            DoodadManager.Instance.DeleteDoodadById(connection, transaction, childDoodad);

        // Actually call function to remove
        foreach (var childSlaveId in childSlavesToRemove)
            DeleteSlaveById(connection, transaction, childSlaveId);

        if (deleteCount <= 0)
        {
            Logger.Error($"Slave could not be deleted or did not exist, Id {dbId}");
            return false;
        }
        CharacterIdManager.Instance.ReleaseId(dbId);

        return true;
    }
}
