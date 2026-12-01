using System.Collections.Concurrent;
using AAEmu.Game.Core.Managers;
using AAEmu.Game.Core.Managers.Id;
using AAEmu.Game.Core.Managers.World;
using AAEmu.Game.Core.Packets.G2C;
using AAEmu.Game.GameData;
using AAEmu.Game.Models.Game.Char;
using AAEmu.Game.Models.Game.Crime;
using AAEmu.Game.Models.Game.Indun.Events;
using AAEmu.Game.Models.Game.NPChar;
using AAEmu.Game.Models.Game.World;
using AAEmu.Game.Models.Game.World.Transform;
using AAEmu.Game.Utils;

using NLog;

namespace AAEmu.Game.Models.Game.Indun;

public class Dungeon
{
    // ReSharper disable once InconsistentNaming
    private static readonly Logger Logger = LogManager.GetCurrentClassLogger();

    /// <summary>
    /// List of players who have been granted access to this dungeon (and did not reset it yet)
    /// </summary>
    public HashSet<uint> PlayersWithAccess { get; init; } = [];

    /// <summary>
    /// The actual linked world instance
    /// </summary>
    public WorldInstance World { get; set; }
    private readonly ZoneInstanceId _zoneInstanceId;
    public readonly IndunZone _indunZone;
    // unused private List<Character> _teleportList;
    private readonly ConcurrentDictionary<uint, DateTime> _leaveRequests;
    private Character _characterOwner;
    private Team.Team _ownerTeam;
    /// <summary>
    /// Holds the list of players that wants to enter this dungeon while it's being created
    /// </summary>
    public HashSet<Character> EnterRequests { get; } = [];
    private bool _isTeamOwned;
    private readonly Dictionary<uint, bool> _rooms;
    private readonly List<IndunEvent> _registeredIndunEvents = [];
    private WorldInstance _eventWorld;

    // ReSharper disable once ChangeFieldTypeToSystemThreadingLock
    private readonly object _lock = new();

    public bool IsTeamOwned { get => _isTeamOwned; }
    public Character GetCharacterOwner { get => _characterOwner; }
    public Team.Team GetOwnerTeam { get => _ownerTeam; }
    public uint GetZoneGroupId { get => _indunZone.ZoneGroupId; }
    public bool IsSystem { get; init; }
    public bool FinishedLoading { get; private set; }
    private readonly DateTime _createTime = DateTime.UtcNow;

    /// <summary>
    /// Time at which the instance was last seen without any players inside, null while occupied.
    /// Initialized at creation time so instances that never get entered (e.g. the creating player
    /// logs off during loading) also qualify for the empty-instance sweep. (aaemu-cluster#92, #102)
    /// </summary>
    private DateTime? _emptySince = DateTime.UtcNow;

    /// <summary>
    /// How long a dungeon may stay empty before the periodic sweep in IndunManager destroys it.
    /// 10 minutes is long enough for a wiped party to repair and walk back in, but short enough
    /// that abandoned instances no longer linger until the 24h expiry. (aaemu-cluster#92, #102)
    /// </summary>
    private static readonly TimeSpan EmptyInstanceGracePeriod = TimeSpan.FromMinutes(10);

    /// <summary>
    /// Initializes dungeon state for an already-created world, without scheduling loading.
    /// </summary>
    internal Dungeon(IndunZone indunZone, WorldInstance world)
    {
        _indunZone = indunZone;
        _leaveRequests = new ConcurrentDictionary<uint, DateTime>();
        _rooms = [];
        World = world;
        if (world != null)
        {
            _zoneInstanceId = new ZoneInstanceId(world.Template.ZoneKeys.First(), world.Id);
            world.DungeonInstance = this;
        }
    }

    /// <summary>
    /// Creates a dungeon world and schedules its loading.
    /// </summary>
    public Dungeon(IndunZone indunZone, Character character, uint channelId, Team.Team team, bool overrideInstanceId = false, uint fixedInstanceId = 0)
        : this(indunZone, null)
    {
        _isTeamOwned = team != null;
        _ownerTeam = team;
        _characterOwner = character;

        var zoneKeys = ZoneManager.Instance.GetZoneKeysInZoneGroupById(_indunZone.ZoneGroupId);
        switch (zoneKeys.Count)
        {
            case > 1:
                {
                    Logger.Info("There are more than one zone keys for this dungeon?!");
                    break;
                }
            case 0:
                {
                    Logger.Error("No Zone Keys found for this zone group id.");
                    return;
                }
        }
        var worldTemplate = WorldManager.Instance.GetWorldTemplateByZoneKey(zoneKeys[0]);

        Logger.Info($"[Dungeon] Create system dungeon {worldTemplate?.Name} - channel {channelId}...");
        // aaemu-cluster#92 (#102): don't pass the character as notifyPlayer here; QueuePlayer below
        // already sends SCProcessingInstancePacket while loading, passing it twice showed the
        // "creating dungeon" popup twice for the instance creator.
        World = WorldManager.Instance.CreateWorldInstance(worldTemplate, channelId, overrideInstanceId, fixedInstanceId);
        World.DungeonInstance = this;
        _zoneInstanceId = new ZoneInstanceId(zoneKeys.First(), World.Id);

        // If started by a character, enter them into queue
        if (character != null)
        {
            PlayersWithAccess.Add(character.Id);
            QueuePlayer(character);
            // EnterRequests.Add(character);
        }
        // Add team members to allow access
        if (team != null)
        {
            foreach (var teamMember in team.Members)
            {
                if (teamMember?.Character == null)
                    continue;
                PlayersWithAccess.Add(teamMember.Character.Id);
            }
        }

        TickManager.Instance.OnTick.Subscribe(AreaClearTick, TimeSpan.FromSeconds(1), true);

        // Create a loading task to run the loading async
        var loadTask = new DungeonLoaderTask(this);
        TaskManager.Instance.Schedule(loadTask, TimeSpan.FromMilliseconds(100), null, 1);
        TickManager.Instance.OnTick.Subscribe(LeaveDungeonTick, TimeSpan.FromSeconds(5), true);
    }

    /// <summary>
    /// Returns true if the dungeon is full capacity, false if not.
    /// </summary>
    public bool IsFull => (World?.GetCharacterCount() ?? 0) >= _indunZone.MaxPlayers;

    /// <summary>
    /// Returns true if the dungeon has players inside, false if not.
    /// </summary>
    private bool HasPlayers => (World?.GetCharacterCount() ?? 0) > 0;

    public bool IsExpired { get => !IsSystem && _createTime.AddDays(1) < DateTime.UtcNow; }

    /// <summary>
    /// Returns true if the dungeon has no players inside.
    /// </summary>
    public bool IsEmpty => !HasPlayers;

    /// <summary>
    /// True when a non-system dungeon has been empty (and without pending enter requests) for longer
    /// than the grace period, meaning the periodic sweep may destroy it. (aaemu-cluster#92, #102)
    /// </summary>
    public bool IsAbandoned => !IsSystem && !HasPlayers && EnterRequests.Count == 0 && IsPastEmptyGrace(_emptySince, DateTime.UtcNow);

    /// <summary>
    /// Latched once destruction starts so entry paths can refuse and the sweep cannot race a
    /// re-entering player into a world that is tearing down. (aaemu-cluster#92, #102)
    /// </summary>
    public bool IsDestroyed { get; private set; }

    /// <summary>
    /// Atomically re-checks abandonment under the dungeon lock and latches destruction before
    /// tearing the world down, so a QueuePlayer racing the periodic sweep either lands before the
    /// latch (and the dungeon is no longer abandoned) or is refused. (aaemu-cluster#92, #102)
    /// </summary>
    public bool TryDestroyAbandoned()
    {
        lock (_lock)
        {
            if (IsDestroyed || !IsAbandoned)
                return false;
            IsDestroyed = true;
        }

        return DestroyDungeon();
    }

    /// <summary>
    /// Returns true when the given empty-since timestamp is older than the empty-instance grace
    /// period. Kept static/pure so it can be unit tested. (aaemu-cluster#92, #102)
    /// </summary>
    public static bool IsPastEmptyGrace(DateTime? emptySince, DateTime now)
    {
        return emptySince != null && emptySince.Value + EmptyInstanceGracePeriod <= now;
    }

    /// <summary>
    /// Stamps the empty-since timestamp if nobody is inside (keeps the earliest stamp).
    /// Used after a player exits via a doodad so the grace sweep can reclaim the instance later;
    /// the instance is intentionally NOT destroyed right away because players may re-enter after
    /// a wipe/repair trip. (aaemu-cluster#92, #102)
    /// </summary>
    public void MarkEmptyIfNoPlayers()
    {
        lock (_lock)
        {
            if (!HasPlayers)
                _emptySince ??= DateTime.UtcNow;
        }
    }

    /// <summary>
    /// Converts an active solo dungeon owned by the party leader into that party's dungeon.
    /// The IndunManager request lock must surround this call. (aaemu-cluster#102)
    /// </summary>
    internal bool TryPromoteActiveSoloToTeam(Team.Team team)
    {
        if (team == null)
            return false;

        lock (_lock)
        {
            if (!CanPromoteActiveSoloToTeam(
                    IsDestroyed,
                    IsSystem,
                    _isTeamOwned,
                    _characterOwner?.Id,
                    team.OwnerId,
                    HasPlayers,
                    EnterRequests.Count > 0))
            {
                return false;
            }

            _ownerTeam = team;
            _isTeamOwned = true;
            _characterOwner = null;
            Logger.Info($"[Dungeon] instanceId: {_zoneInstanceId.InstanceId}, zoneId: {_zoneInstanceId.ZoneId}. Converting active solo instance into a party instance.");
            return true;
        }
    }

    internal static bool CanPromoteActiveSoloToTeam(
        bool isDestroyed,
        bool isSystem,
        bool isTeamOwned,
        uint? characterOwnerId,
        uint teamOwnerId,
        bool hasPlayers,
        bool hasEnterRequests)
    {
        return !isDestroyed && !isSystem && !isTeamOwned && characterOwnerId == teamOwnerId &&
               (hasPlayers || hasEnterRequests);
    }

    /// <summary>
    /// Adds a player to the queue while the dungeon is still loading
    /// </summary>
    /// <param name="character"></param>
    public bool QueuePlayer(Character character)
    {
        return QueuePlayer(character, null);
    }

    /// <summary>
    /// Adds a player after atomically confirming the dungeon is still alive and, when supplied,
    /// satisfying a consuming entry requirement.
    /// </summary>
    /// <remarks>
    /// The requirement callback runs under the same lock as the abandoned-instance check. This
    /// prevents the cleanup sweep from destroying the dungeon after an entry item is consumed but
    /// before the player is queued.
    /// </remarks>
    internal bool QueuePlayer(Character character, Func<bool> consumeEntryRequirement)
    {
        lock (SaveManager.PersistenceSyncRoot)
        {
            var addImmediately = false;
            lock (_lock)
            {
                // aaemu-cluster#92 (#102): refuse entry into a dungeon that is being destroyed by the
                // abandoned-instance sweep; the caller falls through to creating a fresh instance.
                if (IsDestroyed)
                    return false;

                if (!PrisonerAccess.CanEnter(character))
                    return false;

                if (EnterRequests.Contains(character))
                    return true;

                // Block players who are part of a court case
                if (TrialManager.Instance.IsPlayerInCourt(character.Id))
                {
                    character.SendErrorMessage(ErrorMessageType.CannotUsePortalInTrial);
                    return false;
                }

                if (consumeEntryRequirement != null && !consumeEntryRequirement())
                    return false;

                // aaemu-cluster#92 (#102, review): disarm the abandoned sweep only once the player has
                // actually passed every refusal check. Clearing the stamp earlier let a refused
                // attempt pin a never-entered instance until the 24h expiry.
                _emptySince = null;

                PlayersWithAccess.Add(character.Id);
                addImmediately = FinishedLoading;
                if (!addImmediately)
                    EnterRequests.Add(character);
            }

            if (addImmediately)
            {
                AddPlayer(character);
            }
            else
            {
                character.SendPacket(new SCProcessingInstancePacket((int)_zoneInstanceId.ZoneId));
            }
            return true;
        }
    }

    /// <summary>
    /// Add player to Dungeon
    /// </summary>
    /// <param name="character"></param>
    public void AddPlayer(Character character)
    {
        lock (SaveManager.PersistenceSyncRoot)
        {
            if (!PrisonerAccess.CanEnter(character))
                return;

            WorldSpawnPosition spawnPosition;
            lock (_lock)
            {
                if (IsDestroyed || World == null)
                    return;

                spawnPosition = ResolveSpawnPosition();
                if (spawnPosition == null)
                {
                    Logger.Info($"World #{World.Id}, does not have default spawn position.");
                    character.SendErrorMessage(ErrorMessageType.NoServerInstanceResource);
                    return;
                }
            }

            Logger.Info($"[Dungeon] Adding player {character.Name} to dungeon {_zoneInstanceId.InstanceId}, {_zoneInstanceId.ZoneId}");

            // Force despawn all mates/slaves of the player in the old world and detach from the old instance first.
            if (!ReferenceEquals(character.ParentWorld, World))
            {
                character.ParentWorld?.MateManager?.RemoveAndDespawnAllActiveOwnedMates(character);
                character.ParentWorld?.SlaveManager?.RemoveAndDespawnAllActiveOwnedSlaves(character);
                WorldManager.LeaveWorldForTransfer(character);
            }

            lock (_lock)
            {
                if (IsDestroyed || World == null)
                    return;

                // aaemu-cluster#92 (#102): someone is (re)entering, so the instance is no longer
                // eligible for the empty-instance sweep.
                _emptySince = null;

                World.AddObject(character);
            }

            if (IsSystem)
            {
                MoveCharacterToSystemInstance(character, spawnPosition);
            }
            else
            {
                MoveCharacterToDungeon(character, spawnPosition);
            }
        }
    }

    private WorldSpawnPosition ResolveSpawnPosition()
    {
        foreach (var wz in World.Template.XmlWorldZones.Values)
        {
            if (wz.ZoneKey == _zoneInstanceId.ZoneId)
            {
                World.Template.SpawnPosition = wz.SpawnPosition;
                break;
            }
        }

        return World.Template.SpawnPosition;
    }

    internal void CancelAdmission(Character character)
    {
        lock (_lock)
        {
            EnterRequests.Remove(character);
            _leaveRequests.TryRemove(character.Id, out _);
            if (World != null)
            {
                var existingById = World.GetCharacterById(character.Id);
                if (existingById != null && !ReferenceEquals(existingById, character))
                    _ = RemovePlayer(existingById);
                if (World.HasCharacter(character.Id) || ReferenceEquals(World.GetCharacterByObjId(character.ObjId), character))
                    _ = RemovePlayer(character);
            }
            character.Events.OnTeamJoin -= OnTeamJoin;
            character.Events.OnTeamKick -= OnTeamLeave;
            character.Events.OnTeamLeave -= OnTeamLeave;
            character.Events.OnDungeonLeave -= OnDungeonLeave;
            character.Events.OnDisconnect -= OnDisconnect;
        }
    }

    /// <summary>
    /// Remove player from Dungeon
    /// </summary>
    /// <param name="character"></param>
    private bool RemovePlayer(Character character)
    {
        if (character == null) { return false; }
        lock (_lock)
        {
            var removed = World.RemoveObject(character);
            // aaemu-cluster#92 (#102): stamp when the last player leaves so the empty-instance
            // sweep can reclaim this dungeon after the grace period instead of after 24 hours.
            if (World.GetCharacterCount() == 0)
                _emptySince ??= DateTime.UtcNow;
            return removed;
        }
    }

    /// <summary>
    /// Destroys dungeon instance for teams
    /// </summary>
    private async Task DestroyTeamDungeon()
    {
        await Task.Delay(5000);

        Logger.Info($"[Dungeon] instanceId={_zoneInstanceId.InstanceId}, zoneId={_zoneInstanceId.ZoneId}: Destroying team dungeon...");

        if (World == null)
        {
            return;
        }

        UnregisterIndunEvents();

        // Unregister events attached to Npcs
        var npcList = new List<Npc>();
        foreach (var region in World.Regions)
        {
            region?.GetList(npcList, 0);
        }
        foreach (var npc in npcList)
        {
            if (npc == null) { continue; }

            npc.UnregisterNpcEvents();
            //npc.Delete();
            //ObjectIdManager.Instance.ReleaseId(npc.ObjId);
        }

        // Despawn everything
        World.SpawnManager.DeSpawnAll();

        WorldManager.Instance.RemoveWorld(World.Id);
        WorldIdManager.Instance.ReleaseId(World.Id);

        World = null;
    }

    /// <summary>
    /// Destroys dungeon instance
    /// </summary>
    public bool DestroyDungeon()
    {
        lock (_lock)
        {
            IsDestroyed = true;
            FinishedLoading = false;
        }

        Logger.Info($"[Dungeon] instanceId={_zoneInstanceId?.InstanceId}, zoneId={_zoneInstanceId?.ZoneId}: Destroying dungeon...");

        TickManager.Instance.OnTick.UnSubscribe(AreaClearTick);
        TickManager.Instance.OnTick.UnSubscribe(LeaveDungeonTick);
        UnregisterIndunEvents();

        // aaemu-cluster#92 (#102): check World before touching it; the empty-instance sweep and the
        // stale-solo-instance cleanup can race the other destroy paths, so this must be safe to
        // call on an already destroyed (or never entered) dungeon.
        if (World == null)
        {
            return true;
        }

        foreach (var player in World.GetAllCharacters())
        {
            _ = RemovePlayer(player);
        }

        //if (!IsOwner(character) || HasPlayers)
        //{
        //    return false;
        //}

        World.CleanupInstance();

        WorldManager.Instance.RemoveWorld(World.Id);
        WorldIdManager.Instance.ReleaseId(World.Id);

        World.DungeonInstance = null;
        World = null;
        return true;
    }

    /// <summary>
    /// Moves character to instanced dungeon world
    /// </summary>
    /// <param name="character"></param>
    /// <param name="spawnPosition"></param>
    private void MoveCharacterToSystemInstance(Character character, WorldSpawnPosition spawnPosition)
    {
        character.DisabledSetPosition = true;
        character.Transform.ApplyWorldSpawnPosition(spawnPosition, World.Id);
        character.SendPacket(
            new SCLoadInstancePacket(
                World.Id,
                _zoneInstanceId.ZoneId,
                spawnPosition.X,
                spawnPosition.Y,
                spawnPosition.Z,
                spawnPosition.Roll.DegToRad(),
                spawnPosition.Pitch.DegToRad(),
                spawnPosition.Yaw.DegToRad()));

        character.Events.OnDungeonLeave -= OnDungeonLeave;
        character.Events.OnDisconnect -= OnDisconnect;
        character.Events.OnDungeonLeave += OnDungeonLeave;
        character.Events.OnDisconnect += OnDisconnect;
    }

    /// <summary>
    /// Moves character to instanced dungeon world
    /// </summary>
    /// <param name="character"></param>
    /// <param name="spawnPosition"></param>
    private void MoveCharacterToDungeon(Character character, WorldSpawnPosition spawnPosition)
    {
        character.DisabledSetPosition = true;
        character.Transform.ApplyWorldSpawnPosition(spawnPosition, World.Id);
        character.SendPacket(
            new SCLoadInstancePacket(
                World.Id,
                _zoneInstanceId.ZoneId,
                spawnPosition.X,
                spawnPosition.Y,
                spawnPosition.Z,
                spawnPosition.Roll.DegToRad(),
                spawnPosition.Pitch.DegToRad(),
                spawnPosition.Yaw.DegToRad()));

        character.Events.OnTeamJoin -= OnTeamJoin;
        character.Events.OnTeamKick -= OnTeamLeave;
        character.Events.OnTeamLeave -= OnTeamLeave;
        character.Events.OnDungeonLeave -= OnDungeonLeave;
        character.Events.OnDisconnect -= OnDisconnect;
        character.Events.OnTeamJoin += OnTeamJoin;
        character.Events.OnTeamKick += OnTeamLeave;
        character.Events.OnTeamLeave += OnTeamLeave;
        character.Events.OnDungeonLeave += OnDungeonLeave;
        character.Events.OnDisconnect += OnDisconnect;
    }

    /// <summary>
    /// Moves player out of the instanced dungeon world.
    /// </summary>
    /// <param name="character"></param>
    private void LeaveDungeonInstance(Character character)
    {
        World?.MateManager?.RemoveAndDespawnAllActiveOwnedMates(character);
        World?.SlaveManager?.RemoveAndDespawnAllActiveOwnedSlaves(character);
        WorldManager.LeaveWorldForTransfer(character);

        if (character.MainWorldPosition == null)
        {
            Logger.Info($"World #.{World.Id}, does not have Main World spawn position.");
            return;
        }

        character.DisabledSetPosition = true;
        character.Transform = character.MainWorldPosition.Clone(character);
        character.Transform.InstanceId = WorldManager.DefaultInstanceId;
        character.ParentWorld?.AddObject(character);
        character.SendPacket(
            new SCLoadInstancePacket(
                character.MainWorldPosition.WorldId,
                character.MainWorldPosition.ZoneId,
                character.MainWorldPosition.World.Position.X,
                character.MainWorldPosition.World.Position.Y,
                character.MainWorldPosition.World.Position.Z,
                character.MainWorldPosition.World.Rotation.X.DegToRad(),
                character.MainWorldPosition.World.Rotation.Y.DegToRad(),
                character.MainWorldPosition.World.Rotation.Z.DegToRad()
            )
        );
    }

    /// <summary>
    /// Moves player out of a system instance
    /// </summary>
    /// <param name="character"></param>
    private void LeaveSystemInstance(Character character)
    {
        World?.MateManager?.RemoveAndDespawnAllActiveOwnedMates(character);
        World?.SlaveManager?.RemoveAndDespawnAllActiveOwnedSlaves(character);
        WorldManager.LeaveWorldForTransfer(character);

        if (character.MainWorldPosition == null)
        {
            Logger.Info($"World #.{World.Id}, did not have a return point set in main world for {character.Name} ({character.Id}) !");
            return;
        }

        character.DisabledSetPosition = true;
        character.Transform = character.MainWorldPosition.Clone(character);
        character.Transform.InstanceId = WorldManager.DefaultInstanceId;
        character.ParentWorld?.AddObject(character);
        character.SendPacket(
            new SCLoadInstancePacket(
                character.MainWorldPosition.WorldId,
                character.MainWorldPosition.ZoneId,
                character.MainWorldPosition.World.Position.X,
                character.MainWorldPosition.World.Position.Y,
                character.MainWorldPosition.World.Position.Z,
                character.MainWorldPosition.World.Rotation.X.DegToRad(),
                character.MainWorldPosition.World.Rotation.Y.DegToRad(),
                character.MainWorldPosition.World.Rotation.Z.DegToRad()
            )
        );
    }

    private void OnTeamJoin(object sender, OnTeamJoinArgs args)
    {
        lock (SaveManager.PersistenceSyncRoot)
        {
            var character = args.Player;
            var team = args.Team;
            var ownerId = team.OwnerId;
            if (character == null || character.IsPrisoner) { return; }

            Logger.Info($"Player {character.Name} has joined a party!");

            if (_isTeamOwned == false)
            {
                if (ownerId != _characterOwner?.Id) { return; }
                _ = IndunManager.Instance.TryPromoteDungeonToTeam(this, team);
                return;
            }

            if (PlayerInSameTeam(character) && ReferenceEquals(character.ParentWorld, World) && !World.HasCharacter(character.Id))
            {
                World.AddObject(character);
            }
        }
    }

    private void OnTeamLeave(object sender, OnTeamLeaveArgs args)
    {
        var teamId = args.Id;
        //var team = args.Team;
        var character = args.Player;

        if (character == null) { return; }

        Logger.Info($"Player {character.Name} has left the party {teamId}!");
        character.SendErrorMessage(ErrorMessageType.InstanceLeaveParty);
        if (World.HasCharacter(character.Id) && character.Transform.InstanceId == _zoneInstanceId.InstanceId)
        {
            PlayersWithAccess.Remove(character.Id);
            _leaveRequests.TryAdd(character.Id, DateTime.UtcNow.AddSeconds(AppConfiguration.Instance.Dungeons.AutoTeamDisbandKickTime));
        }
    }

    private void OnDungeonLeave(object sender, OnDungeonLeaveArgs args)
    {
        lock (SaveManager.PersistenceSyncRoot)
        {
            var character = args.Player;
            if (character == null)
            {
                return;
            }
            if (character.IsPrisoner || character.ParentWorld?.DungeonInstance != this)
                return;

            Logger.Info($"Player {character.Name} ({character.Id}) has exited from dungeon {World}!");

            if (character.ParentWorld.DungeonInstance != null)
            {
                if (character.ParentWorld.DungeonInstance.IsSystem)
                {
                    LeaveSystemInstance(character);
                }
                else
                {
                    LeaveDungeonInstance(character);
                }
            }
        }
    }

    private void OnDisconnect(object sender, OnDisconnectArgs args)
    {
        Logger.Info($"[Dungeon] instanceId={_zoneInstanceId.InstanceId}, zoneId={_zoneInstanceId.ZoneId} player={args.Player.Name} disconnected!");

        if (IsSystem)
        {
            _ = RemovePlayer(args.Player);
            args.Player.Events.OnDungeonLeave -= OnDungeonLeave;
            args.Player.Events.OnDisconnect -= OnDisconnect;
            return;
        }

        if (!args.Player.InParty)
        {
            var zone = ZoneManager.Instance.GetZoneByKey(World.Template.ZoneKeys.First());
            IndunManager.Instance.RequestDeletion(args.Player, zone);
        }

        _ = RemovePlayer(args.Player);
        args.Player.Events.OnTeamJoin -= OnTeamJoin;
        args.Player.Events.OnTeamKick -= OnTeamLeave;
        args.Player.Events.OnTeamLeave -= OnTeamLeave;
        args.Player.Events.OnDungeonLeave -= OnDungeonLeave;
        args.Player.Events.OnDisconnect -= OnDisconnect;
    }

    /// <summary>
    /// Return true if the team Id matches to the team that owns the dungeon instance, false if not.
    /// </summary>
    /// <param name="player"></param>
    /// <returns></returns>
    public bool PlayerInSameTeam(Character player)
    {
        if (_isTeamOwned == false) { return false; }

        return _ownerTeam.Id == TeamManager.Instance.GetTeamByObjId(player.ObjId).Id;
    }

    private bool IsOwner(Character character)
    {
        return _isTeamOwned == false && _characterOwner?.Id == character?.Id;
    }

    /// <summary>
    /// Deletes a dungeon when all players in the team are offline
    /// </summary>
    /// <param name="delta"></param>
    private void LeaveDungeonTick(TimeSpan delta)
    {
        if (_ownerTeam != null)
        {
            if (_ownerTeam.MembersOnlineCount() == 0 && _leaveRequests.IsEmpty)
            {
                _ = DestroyDungeon();
            }
            else if (_leaveRequests.IsEmpty)
            {
                return;
            }
        }
        else if (_leaveRequests.IsEmpty)
        {
            return;
        }

        foreach (var (playerId, leaveRequestTime) in _leaveRequests.ToList())
        {
            if (DateTime.UtcNow <= leaveRequestTime) { continue; }

            var character = WorldManager.Instance.GetCharacterById(playerId);
            if (character == null)
            {
                Logger.Warn($"[{World}] zoneId={_zoneInstanceId.ZoneId}: Player Id {playerId} not found. Removing request.");
                _leaveRequests.TryRemove(playerId, out _);
                return;
            }

            if (character.InParty)
            {
                if (PlayerInSameTeam(character))
                {
                    Logger.Info($"[{World}] zoneId={_zoneInstanceId.ZoneId}: {character.Name} ({character.Id}) rejoined party, aborting.");
                    _leaveRequests.TryRemove(playerId, out _);
                    return;
                }
            }

            Logger.Info($"[{World}] zoneId={_zoneInstanceId.ZoneId}: Removing {character.Name} ({character.Id}) from instance.");
            character.Events.OnDungeonLeave(World, new OnDungeonLeaveArgs { Player = character });
            // LeaveDungeonInstance(character); // Called in OnDungeonLeave

            // QoL update that's different from retail
            // If a person got kicked and there are no more people left in the dungeon, destroy it (if it isn't a system dungeon)
            if (AppConfiguration.Instance.Dungeons.AutoCleanupAfterKick && World.GetCharacterCount() <= 0 && !IsSystem)
            {
                if (!DestroyDungeon())
                {
                    Logger.Warn($"[{World}] Failed to removed empty dungeon with no players after kick from dungeon, zoneId={_zoneInstanceId.ZoneId}");
                }
            }
        }
    }

    internal void CompleteLoading(WorldInstance loadedWorld)
    {
        lock (SaveManager.PersistenceSyncRoot)
        {
            lock (_lock)
            {
                if (IsDestroyed || FinishedLoading || World != loadedWorld)
                    return;

                // Room events resolve their doodads here, after every spawn task has completed.
                RegisterIndunEvents();
                FinishedLoading = true;
                Logger.Info($"[{World}] Dungeon instance ready!");

                // QueuePlayer uses the same lock, so no request can be lost between publishing
                // readiness and draining the queue, or modify it during enumeration.
                foreach (var player in EnterRequests)
                {
                    if (player?.IsOnline == true)
                        AddPlayer(player);
                }
                EnterRequests.Clear();
            }
        }
    }

    public void RegisterIndunEvents()
    {
        lock (_lock)
        {
            if (_eventWorld != null || IsDestroyed || World == null)
                return;

            Logger.Info("Registering Indun Events...");
            _eventWorld = World;
            try
            {
                foreach (var ev in IndunGameData.Instance.GetIndunEvents(_indunZone.ZoneGroupId))
                {
                    if (ev == null)
                        continue;
                    ev.Subscribe(_eventWorld);
                    _registeredIndunEvents.Add(ev);
                }
            }
            catch
            {
                UnregisterIndunEvents();
                throw;
            }
        }
    }

    internal void UnregisterIndunEvents()
    {
        lock (_lock)
        {
            if (_eventWorld == null)
                return;

            Logger.Info("Unregistering Indun Events...");
            foreach (var ev in _registeredIndunEvents)
                ev.UnSubscribe(_eventWorld);
            _registeredIndunEvents.Clear();
            _eventWorld = null;
        }
    }

    private bool IsRoomCleared(uint roomId)
    {
        return _rooms.TryGetValue(roomId, out var cleared) && cleared;
    }

    public void SetRoomCleared(uint roomId)
    {
        _rooms[roomId] = true;
    }

    public uint GetDungeonWorldId()
    {
        return World.Id;
    }

    public uint GetDungeonTemplateId()
    {
        return World.Template.Id;
    }

    private void AreaClearTick(TimeSpan delta)
    {
        // Room actions can change doodad phases. Keep the same lock order as justice admission cancellation.
        lock (SaveManager.PersistenceSyncRoot)
        {
            lock (_lock)
            {
                if (!FinishedLoading || IsDestroyed || World == null)
                    return;

                foreach (var ev in _registeredIndunEvents)
                {
                    if (ev is not IndunEventNoAliveChInRooms room) { continue; }

                    if (IsRoomCleared(room.RoomId)) { continue; }

                    var indunRoom = IndunGameData.Instance.GetRoom(room.RoomId);
                    var doodad = room.GetRoomDoodad(World.Id);

                    if (doodad == null) { continue; }

                    var radiusCount = WorldManager.GetAround<Character>(doodad, indunRoom.Radius)
                        .Where(o => o.GetDistanceTo(doodad) <= indunRoom.Radius).ToList().Count;

                    Logger.Info($"Character:{radiusCount} in room:{room.RoomId}");

                    if (radiusCount == 0 && room.GetRoomPlayerCount(World.Id) != 0)
                    {
                        IndunManager.Instance.DoIndunActions(ev.StartActionId, World);
                    }

                    room.SetRoomPlayerCount(World.Id, (uint)radiusCount);
                }
            }
        }
    }
}
