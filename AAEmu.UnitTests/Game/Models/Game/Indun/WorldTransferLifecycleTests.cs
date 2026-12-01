using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
using System.Reflection;

using AAEmu.Commons.Network;
using AAEmu.Commons.Network.Core;
using AAEmu.Commons.Utils;
using AAEmu.Game.Core.Managers;
using AAEmu.Game.Core.Managers.Id;
using AAEmu.Game.Core.Managers.World;
using AAEmu.Game.Core.Network.Connections;
using AAEmu.Game.Core.Network.Game;
using AAEmu.Game.Core.Packets.G2C;
using AAEmu.Game.GameData;
using AAEmu.Game.Models;
using AAEmu.Game.Models.Game;
using AAEmu.Game.Models.Game.Char;
using AAEmu.Game.Models.Game.Indun;
using AAEmu.Game.Models.Game.Skills.Effects.SpecialEffects;
using AAEmu.Game.Models.Game.Teleport;
using AAEmu.Game.Models.Game.World;
using AAEmu.Game.Models.Game.World.Transform;
using AAEmu.Game.Models.Game.World.Zones;
using AAEmu.Game.Models.StaticValues;
using AAEmu.UnitTests.Utils.Mocks;

using Microsoft.Extensions.Options;

namespace AAEmu.UnitTests.Game.Models.Game.Indun;

[NotInParallel]
public sealed class WorldTransferLifecycleTests
{
    private readonly List<(FieldInfo Field, object Previous)> _singletons = [];
    private WorldManager _worldManager;
    private WorldInstance _mainWorld;
    private WorldInstance _libraryWorld;
    private WorldInstance _mirageWorld;
    private IndunManager _indunManager;

    [Before(Test)]
    public void SetUp()
    {
        var tick = new TickManager();
        var zoneManager = Mock.Of<IZoneManager>();
        zoneManager.GetZoneByKey(1001).Returns(new Zone { ZoneKey = 1001, GroupId = 80 });
        zoneManager.GetZoneByKey(2001).Returns(new Zone { ZoneKey = 2001, GroupId = 90 });

        _worldManager = new WorldManager(tick, Mock.Of<IWorldIdManager>().Object,
            new Lazy<IZoneManager>(() => zoneManager.Object),
            new Lazy<IIndunManager>(() => _indunManager),
            new Lazy<IFamilyManager>(() => Mock.Of<IFamilyManager>().Object));

        _mainWorld = new WorldInstance(new WorldTemplate { Id = 0, Name = "main_world", ZoneKeys = [1] }, 0, true, 0);
        _libraryWorld = new WorldInstance(new WorldTemplate
        {
            Id = 10, Name = "instance_library", ZoneKeys = [1001],
            SpawnPosition = new WorldSpawnPosition { ZoneId = 1001, X = 100, Y = 200, Z = 30 }
        }, 1, true, 100);
        _mirageWorld = new WorldInstance(new WorldTemplate
        {
            Id = 11, Name = "mirage_isle", ZoneKeys = [2001],
            SpawnPosition = new WorldSpawnPosition { ZoneId = 2001, X = 50, Y = 60, Z = 10 }
        }, 1, true, 200);

        SetField(_worldManager, "_worlds", new ConcurrentDictionary<uint, WorldInstance>(
            new Dictionary<uint, WorldInstance>
            {
                [0] = _mainWorld,
                [100] = _libraryWorld,
                [200] = _mirageWorld
            }));
        SetField(_worldManager, "_characters", new ConcurrentDictionary<uint, Character>());

        var skills = new SkillManager(null, null);
        SetField(skills, "_taggedBuffs", new Dictionary<uint, List<uint>>());
        Install(skills);
        var zones = new ZoneManager(_worldManager, Mock.Of<ITaskManager>().Object);
        SetField(zones, "_zones", new Dictionary<uint, Zone>());
        Install(zones);
        Install(tick);
        Install(_worldManager);
        Install(new SusManager(_worldManager));
        Install(new TrialManager());
        Install(new PermissionManager(null));

        var indunData = new IndunGameData();
        SetField(indunData, "_indunZones", new Dictionary<uint, IndunZone>
        {
            [80] = new() { ZoneGroupId = 80, MaxPlayers = 50 },
            [90] = new() { ZoneGroupId = 90, MaxPlayers = 50 }
        });
        Install(indunData);

        _indunManager = new IndunManager(tick, _worldManager, zoneManager.Object,
            Mock.Of<ITeamManager>().Object, TimeProvider.System, Options.Create(new AppConfiguration()));
        Install(_indunManager);
    }

    [After(Test)]
    public void TearDown()
    {
        foreach (var world in new[] { _mainWorld, _libraryWorld, _mirageWorld })
            GC.SuppressFinalize(world);
        foreach (var (field, previous) in _singletons.AsEnumerable().Reverse())
            field.SetValue(null, previous);
        _singletons.Clear();
    }

    [Test]
    public async Task MirageEntryAndCharacterSelectReturn_LeavesNoStaleCharacterInMainOrSystemWorld()
    {
        var mirage = CreateReadySystemDungeon(90, _mirageWorld);
        var oldCharacter = CreatePlayer(18, 4001, _mainWorld);
        _mainWorld.AddObject(oldCharacter);
        await Assert.That(_mainWorld.HasCharacter(oldCharacter.Id)).IsTrue();

        // Enter Mirage Isle: character must be evicted from main_world and placed in mirageWorld.
        mirage.AddPlayer(oldCharacter);
        await Assert.That(_mainWorld.HasCharacter(oldCharacter.Id)).IsFalse();
        await Assert.That(_mainWorld.GetUnit(oldCharacter.ObjId)).IsNull();
        await Assert.That(_mirageWorld.HasCharacter(oldCharacter.Id)).IsTrue();
        await Assert.That(oldCharacter.ParentWorld).IsSameReferenceAs(_mirageWorld);

        // Simulate Select Character / return-to-lobby cleanup: OnDisconnect + Delete.
        oldCharacter.Events.OnDisconnect(this, new OnDisconnectArgs { Player = oldCharacter });
        oldCharacter.Delete();
        _worldManager.TryRemoveCharacter(oldCharacter);

        await Assert.That(_mirageWorld.HasCharacter(oldCharacter.Id)).IsFalse();
        await Assert.That(_mainWorld.HasCharacter(oldCharacter.Id)).IsFalse();

        // Re-entering main_world with a new Character instance reusing the same Id & ObjId succeeds cleanly.
        var freshCharacter = CreatePlayer(18, 4001, _mainWorld);
        _mainWorld.AddObject(freshCharacter);
        await Assert.That(_mainWorld.GetUnit(freshCharacter.ObjId)).IsSameReferenceAs(freshCharacter);
        await Assert.That(_mainWorld.GetCharacterByObjId(freshCharacter.ObjId)).IsSameReferenceAs(freshCharacter);
    }

    [Test]
    public async Task LibraryExitViaReturnSpecialEffect_RemovesFromLibraryAndAllowsImmediateReentry()
    {
        var library = CreateReadySystemDungeon(80, _libraryWorld);
        var portals = new PortalManager(null, null, null, null, null, null);
        SetField(portals, "_worldGates", new Dictionary<uint, Portal>
        {
            [7450] = new() { Id = 7450, ZoneId = 1, X = 10, Y = 20, Z = 5, Yaw = 90 }
        });
        Install(portals);

        var player = CreatePlayer(25, 5001, _mainWorld);
        player.MainWorldPosition = player.Transform.CloneDetached(player);
        _mainWorld.AddObject(player);

        // 1. Enter Ayanad Library F1.
        library.AddPlayer(player);
        await Assert.That(_mainWorld.HasCharacter(player.Id)).IsFalse();
        await Assert.That(_libraryWorld.HasCharacter(player.Id)).IsTrue();
        await Assert.That(player.ParentWorld).IsSameReferenceAs(_libraryWorld);

        // 2. Exit via Door 7450 (Return special effect -> WorldGate 7450).
        new Return().Execute(player, null, null, null, null, null, null, DateTime.UtcNow, 7450, 0, 0, 0);

        await Assert.That(_libraryWorld.HasCharacter(player.Id)).IsFalse();
        await Assert.That(_libraryWorld.GetCharacterByObjId(player.ObjId)).IsNull();
        await Assert.That(player.ParentWorld).IsSameReferenceAs(_mainWorld);
        await Assert.That(_mainWorld.HasCharacter(player.Id)).IsTrue();
        await Assert.That(_mainWorld.GetUnit(player.ObjId)).IsSameReferenceAs(player);

        // 3. Immediately re-enter Ayanad Library F1 via CreateSystemInstance: must actually queue & enter again!
        var loadInstanceBefore = player.Session.LoadInstanceCount;
        var reentered = _indunManager.CreateSystemInstance(player, 1001, 1);
        await Assert.That(reentered).IsSameReferenceAs(library);
        await Assert.That(_libraryWorld.HasCharacter(player.Id)).IsTrue();
        await Assert.That(_mainWorld.HasCharacter(player.Id)).IsFalse();
        await Assert.That(player.ParentWorld).IsSameReferenceAs(_libraryWorld);
        await Assert.That(player.Session.LoadInstanceCount).IsGreaterThan(loadInstanceBefore);
    }

    [Test]
    public async Task RequestLeaveInstance_RemovesFromSystemInstanceAndReaddsToMainWorld()
    {
        var mirage = CreateReadySystemDungeon(90, _mirageWorld);
        var player = CreatePlayer(30, 6001, _mainWorld);
        player.MainWorldPosition = player.Transform.CloneDetached(player);
        _mainWorld.AddObject(player);

        mirage.AddPlayer(player);
        await Assert.That(_mirageWorld.HasCharacter(player.Id)).IsTrue();
        await Assert.That(_mainWorld.HasCharacter(player.Id)).IsFalse();

        await Assert.That(_indunManager.RequestLeaveInstance(player)).IsTrue();
        await Assert.That(_mirageWorld.HasCharacter(player.Id)).IsFalse();
        await Assert.That(player.ParentWorld).IsSameReferenceAs(_mainWorld);
        await Assert.That(_mainWorld.HasCharacter(player.Id)).IsTrue();
        await Assert.That(_mainWorld.GetUnit(player.ObjId)).IsSameReferenceAs(player);
    }

    [Test]
    public async Task WorldInstance_AddAndRemoveObject_ReplacesStaleCharacterAndIsReferenceSafe()
    {
        var stale = CreatePlayer(40, 7001, _mainWorld);
        var fresh = CreatePlayer(40, 7001, _mainWorld);

        _mainWorld.AddObject(stale);
        _mainWorld.AddObject(fresh);

        await Assert.That(_mainWorld.GetUnit(fresh.ObjId)).IsSameReferenceAs(fresh);
        await Assert.That(_mainWorld.GetCharacterByObjId(fresh.ObjId)).IsSameReferenceAs(fresh);

        // Late removal of the stale instance must NOT remove the fresh active instance.
        await Assert.That(_mainWorld.RemoveObject(stale)).IsFalse();
        await Assert.That(_mainWorld.GetUnit(fresh.ObjId)).IsSameReferenceAs(fresh);
        await Assert.That(_mainWorld.GetCharacterByObjId(fresh.ObjId)).IsSameReferenceAs(fresh);
    }

    private static Dungeon CreateReadySystemDungeon(uint zoneGroupId, WorldInstance world)
    {
        var dungeon = new Dungeon(new IndunZone { ZoneGroupId = zoneGroupId, MaxPlayers = 50 }, world)
        {
            IsSystem = true
        };
        typeof(Dungeon).GetProperty(nameof(Dungeon.FinishedLoading))!.SetValue(dungeon, true);
        return dungeon;
    }

    private static ProbeCharacter CreatePlayer(uint id, uint objId, WorldInstance world)
    {
        var session = new RecordingSession(objId);
        var player = new ProbeCharacter(session)
        {
            Id = id, ObjId = objId, Name = $"Player{id}", Level = 50, Hp = 100, ParentWorld = world
        };
        player.Connection = new GameConnection(session) { ActiveChar = player };
        typeof(Character).GetField("<IsOnline>k__BackingField", BindingFlags.Instance | BindingFlags.NonPublic)!
            .SetValue(player, true);
        return player;
    }

    private void Install<T>(T value) where T : class
    {
        var field = typeof(Singleton<T>).GetField("s_instance", BindingFlags.Static | BindingFlags.NonPublic)!;
        _singletons.Add((field, field.GetValue(null)));
        field.SetValue(null, value);
    }

    private static void SetField<T>(T instance, string name, object value)
    {
        typeof(T).GetField(name, BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(instance, value);
    }

    private sealed class ProbeCharacter(RecordingSession session) : CharacterMock
    {
        public RecordingSession Session { get; } = session;
        public override void BroadcastPacket(GamePacket packet, bool self) { }
    }

    private sealed class RecordingSession(uint sessionId) : ISession
    {
        public int LoadInstanceCount { get; private set; }
        public IPAddress Ip => IPAddress.Loopback;
        public uint SessionId => sessionId;
        public Socket Socket => null;

        public void SendPacket(byte[] packet)
        {
            var body = new PacketStream(packet) { Pos = 6 };
            if (body.ReadUInt16() == SCOffsets.SCLoadInstancePacket)
                LoadInstanceCount++;
        }

        public void AddAttribute(string name, object attribute) { }
        public object GetAttribute(string name) => null;
        public void ClearAttribute(string name) { }
        public void Close() { }
    }
}
