using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
using System.Reflection;

using AAEmu.Commons.Exceptions;
using AAEmu.Commons.Network;
using AAEmu.Commons.Network.Core;
using AAEmu.Commons.Utils;
using AAEmu.Game.Core.Managers;
using AAEmu.Game.Core.Managers.World;
using AAEmu.Game.Core.Network.Connections;
using AAEmu.Game.Core.Packets.C2G;
using AAEmu.Game.Core.Packets.G2C;
using AAEmu.Game.GameData;
using AAEmu.Game.Models.Game;
using AAEmu.Game.Models.Game.DoodadObj.Static;
using AAEmu.Game.Models.Game.Expeditions;
using AAEmu.Game.Models.Game.Faction;
using AAEmu.Game.Models.Game.Housing;
using AAEmu.Game.Models.Game.NPChar;
using AAEmu.Game.Models.Game.Skills;
using AAEmu.Game.Models.Game.Skills.Buffs;
using AAEmu.Game.Models.Game.Skills.Templates;
using AAEmu.Game.Models.Game.World;
using AAEmu.Game.Models.StaticValues;
using AAEmu.UnitTests.Utils.Mocks;

namespace AAEmu.UnitTests.Game.Core.Packets.C2G;

[NotInParallel]
public sealed class CSStartInteractionPacketTests
{
    private static readonly FieldInfo s_worldInstance = typeof(Singleton<WorldManager>)
        .GetField("s_instance", BindingFlags.Static | BindingFlags.NonPublic)!;
    private static readonly FieldInfo s_skillInstance = typeof(Singleton<SkillManager>)
        .GetField("s_instance", BindingFlags.Static | BindingFlags.NonPublic)!;
    private static readonly FieldInfo s_buffDataInstance = typeof(Singleton<BuffGameData>)
        .GetField("s_instance", BindingFlags.Static | BindingFlags.NonPublic)!;
    private object _previous;
    private object _previousSkills;
    private object _previousBuffData;
    private CharacterMock _character;
    private Npc _npc;
    private RecordingSession _session;

    [Before(Test)]
    public void SetUp()
    {
        _previous = s_worldInstance.GetValue(null);
        _previousSkills = s_skillInstance.GetValue(null);
        _previousBuffData = s_buffDataInstance.GetValue(null);
        var buffData = new BuffGameData();
        typeof(BuffGameData).GetField("_buffModifiers", BindingFlags.Instance | BindingFlags.NonPublic)!
            .SetValue(buffData, new Dictionary<uint, List<BuffModifier>>());
        typeof(BuffGameData).GetField("_buffTolerances", BindingFlags.Instance | BindingFlags.NonPublic)!
            .SetValue(buffData, new Dictionary<uint, BuffTolerance>());
        typeof(BuffGameData).GetField("_buffTolerancesById", BindingFlags.Instance | BindingFlags.NonPublic)!
            .SetValue(buffData, new Dictionary<uint, BuffTolerance>());
        s_buffDataInstance.SetValue(null, buffData);
        var skills = new SkillManager(null, null);
        var removalDebuff = new BuffTemplate { Id = (uint)BuffConstants.RemovalDebuff };
        typeof(SkillManager).GetField("_buffs", BindingFlags.Instance | BindingFlags.NonPublic)!
            .SetValue(skills, new Dictionary<uint, BuffTemplate> { [removalDebuff.Id] = removalDebuff });
        typeof(SkillManager).GetField("_buffTags", BindingFlags.Instance | BindingFlags.NonPublic)!
            .SetValue(skills, new Dictionary<uint, List<uint>>());
        typeof(SkillManager).GetField("_buffTriggers", BindingFlags.Instance | BindingFlags.NonPublic)!
            .SetValue(skills, new Dictionary<uint, List<BuffTriggerTemplate>>());
        typeof(SkillManager).GetField("_skillModifiers", BindingFlags.Instance | BindingFlags.NonPublic)!
            .SetValue(skills, new Dictionary<uint, List<SkillModifier>>());
        typeof(SkillManager).GetField("_combatBuffs", BindingFlags.Instance | BindingFlags.NonPublic)!
            .SetValue(skills, new Dictionary<uint, List<CombatBuffTemplate>>());
        s_skillInstance.SetValue(null, skills);
        var manager = new WorldManager(null, null, null, null, null);
        s_worldInstance.SetValue(null, manager);
        var world = new WorldInstance(new WorldTemplate { Id = 1 }, 0, true, 1);
        ((ConcurrentDictionary<uint, WorldInstance>)typeof(WorldManager)
            .GetField("_worlds", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(manager)!)[1] = world;
        _session = new RecordingSession();
        var connection = new GameConnection(_session);
        _character = new CharacterMock
        {
            Id = 7, ObjId = 70, Level = 50, ParentWorld = world,
            Money = 100, Money2 = 100, Connection = connection
        };
        connection.ActiveChar = _character;
        _npc = new Npc
        {
            ObjId = 80, ParentWorld = world,
            Template = new NpcTemplate { Banker = true }
        };
        world.AddObject(_npc);
    }

    [After(Test)]
    public void TearDown()
    {
        s_worldInstance.SetValue(null, _previous);
        s_skillInstance.SetValue(null, _previousSkills);
        s_buffDataInstance.SetValue(null, _previousBuffData);
    }

    [Test]
    [Arguments(0f)]
    [Arguments(5f)]
    [Arguments(1000f)]
    public async Task Discovery_BeforeApproach_OnlyReturnsTheActionAndEchoedContext(float distance)
    {
        _npc.Transform.Local.SetPosition(distance, 0, 0);
        var request = Request();
        new CSStartInteractionPacket { Connection = _character.Connection }.Read(request);

        await Assert.That(request.LeftBytes).IsEqualTo(0);
        await Assert.That(_session.Packets).HasSingleItem();
        await Assert.That(BitConverter.ToUInt16(_session.Packets[0], 6))
            .IsEqualTo(SCOffsets.SCNpcInteractionSkillListPacket);
        var response = new PacketStream(_session.Packets[0], 8, _session.Packets[0].Length - 8);
        await Assert.That(response.ReadBc()).IsEqualTo(_npc.ObjId);
        await Assert.That(response.ReadBc()).IsEqualTo(_character.ObjId);
        await Assert.That(response.ReadInt32()).IsEqualTo(17);
        await Assert.That(response.ReadInt32()).IsEqualTo(29);
        await Assert.That(response.ReadByte()).IsEqualTo((byte)1);
        await Assert.That(response.ReadInt32()).IsEqualTo(1);
        await Assert.That(response.ReadUInt32()).IsEqualTo((uint)SkillsEnum.UseWarehouse);
        await Assert.That(response.ReadByte()).IsEqualTo((byte)1);
        await Assert.That(response.ReadInt32()).IsEqualTo(3);
        await Assert.That(response.LeftBytes).IsEqualTo(0);
        await Assert.That(_character.CurrentInteractionObject).IsNull();
        await Assert.That(_character.CurrentTarget).IsNull();
        await Assert.That(_character.Money).IsEqualTo(100L);
        await Assert.That(_character.Money2).IsEqualTo(100L);
    }

    [Test]
    [Arguments(1000f, 0f)]
    [Arguments(0f, 5.01f)]
    public async Task Discovery_DistantNpc_CannotOpenAnInteractionOrTransferMoney(float x, float z)
    {
        _npc.Transform.Local.SetPosition(x, 0, z);
        new CSStartInteractionPacket { Connection = _character.Connection }.Read(Request());
        new CSInteractNPCPacket { Connection = _character.Connection }
            .Read(new PacketStream().WriteBc(_npc.ObjId).Write(true));
        await Assert.That(_session.Packets).HasSingleItem();
        new CSDepositMoneyPacket { Connection = _character.Connection }
            .Read(new PacketStream().Write(100).Write(0));
        new CSWithdrawMoneyPacket { Connection = _character.Connection }
            .Read(new PacketStream().Write(100).Write(0));

        await Assert.That(_session.Packets.Count).IsEqualTo(3);
        foreach (var packet in _session.Packets.Skip(1))
        {
            await Assert.That(BitConverter.ToUInt16(packet, 6)).IsEqualTo(SCOffsets.SCErrorMsgPacket);
            await Assert.That(BitConverter.ToInt16(packet, 8)).IsEqualTo((short)ErrorMessageType.NoInteractionAvailable);
        }
        await Assert.That(_character.CurrentInteractionObject).IsNull();
        await Assert.That(_character.CurrentTarget).IsNull();
        await Assert.That(_character.Money).IsEqualTo(100L);
        await Assert.That(_character.Money2).IsEqualTo(100L);
    }

    [Test]
    public async Task Discovery_ThenApproach_OpensTheSameNpcAndAllowsNormalBankUse()
    {
        _npc.Transform.Local.SetPosition(1000, 0, 0);
        new CSStartInteractionPacket { Connection = _character.Connection }.Read(Request());
        _npc.Transform.Local.SetPosition(3, 4, 0);
        new CSInteractNPCPacket { Connection = _character.Connection }
            .Read(new PacketStream().WriteBc(_npc.ObjId).Write(true));
        new CSDepositMoneyPacket { Connection = _character.Connection }
            .Read(new PacketStream().Write(100).Write(0));

        await Assert.That(_character.CurrentInteractionObject).IsSameReferenceAs(_npc);
        await Assert.That(_character.CurrentTarget).IsSameReferenceAs(_npc);
        await Assert.That(_character.Money).IsEqualTo(0L);
        await Assert.That(_character.Money2).IsEqualTo(200L);
    }

    [Test]
    public async Task Discovery_UnknownNpc_DoesNotReturnAnAction()
    {
        new CSStartInteractionPacket { Connection = _character.Connection }.Read(Request(999));
        await Assert.That(_session.Packets).IsEmpty();
        await Assert.That(_character.CurrentInteractionObject).IsNull();
    }

    [Test]
    public async Task Discovery_TruncatedRequest_DoesNotSendAResponseOrChangeState()
    {
        var bytes = Request().GetBytes();
        await Assert.That(bytes.Length).IsEqualTo(19);
        for (var length = 0; length < bytes.Length; length++)
        {
            var packet = new CSStartInteractionPacket { Connection = _character.Connection };
            Assert.Throws<MarshalException>(() => packet.Read(new PacketStream(bytes, 0, length)));
            await Assert.That(_session.Packets).IsEmpty();
            await Assert.That(_character.CurrentInteractionObject).IsNull();
            await Assert.That(_character.Money).IsEqualTo(100L);
        }
    }

    [Test]
    public async Task Discovery_House_UnfinishedFinishedAndDemolished_ReturnsExpectedSkillLists()
    {
        var template = CreateCottageTemplate(hasModelNamePlate: false);
        var house = CreateHouse(120, ownerId: _character.Id, template, currentStep: 0);
        house.Transform.Local.SetPosition(100, 100, 100);
        _character.ParentWorld.AddObject(house);

        // Stand 9m from center (inside 8m garden radius + 5m reach).
        _character.Transform.Local.SetPosition(109, 100, 100);

        // Unfinished step 0 (Stone Pack 14575): [11001, 14575] for owner...
        new CSStartInteractionPacket { Connection = _character.Connection }.Read(Request(house.ObjId));
        await AssertSkillListPacket(house.ObjId, [SkillsEnum.HouseBuildInfo, 14575u]);

        // ...and for a visitor as well.
        var visitorSession = new RecordingSession();
        var visitorConn = new GameConnection(visitorSession);
        var visitor = new CharacterMock
        {
            Id = 8, ObjId = 71, Level = 50, ParentWorld = _character.ParentWorld, Connection = visitorConn
        };
        visitorConn.ActiveChar = visitor;
        visitor.Transform.Local.SetPosition(109, 100, 100);
        new CSStartInteractionPacket { Connection = visitorConn }.Read(Request(house.ObjId, visitor.ObjId));
        await AssertSkillListPacket(visitorSession, house.ObjId, visitor.ObjId, [SkillsEnum.HouseBuildInfo, 14575u]);

        // Advance to step 2 (Lumber Pack 14574): [11001, 14574].
        _session.Packets.Clear();
        house.CurrentStep = 2;
        new CSStartInteractionPacket { Connection = _character.Connection }.Read(Request(house.ObjId));
        await AssertSkillListPacket(house.ObjId, [SkillsEnum.HouseBuildInfo, 14574u]);

        // Finished house without attach point 57: [12106].
        _session.Packets.Clear();
        house.CurrentStep = -1;
        new CSStartInteractionPacket { Connection = _character.Connection }.Read(Request(house.ObjId));
        await AssertSkillListPacket(house.ObjId, [SkillsEnum.HouseViewInfo]);

        // Finished house whose model declares attach point 57 (NamePlate01): no reply.
        _session.Packets.Clear();
        template.HasNamePlateAttachPoint = true;
        new CSStartInteractionPacket { Connection = _character.Connection }.Read(Request(house.ObjId));
        await Assert.That(_session.Packets).IsEmpty();

        // Finished house whose HousingBindingDoodad declares NamePlate01: no reply.
        template.HasNamePlateAttachPoint = false;
        template.HousingBindingDoodad = [new HousingBindingDoodad { AttachPointId = AttachPointKind.NamePlate01, DoodadId = 1 }];
        new CSStartInteractionPacket { Connection = _character.Connection }.Read(Request(house.ObjId));
        await Assert.That(_session.Packets).IsEmpty();
        template.HousingBindingDoodad = [];

        // Demolished house (OwnerId == 0): no reply.
        house.OwnerId = 0;
        new CSStartInteractionPacket { Connection = _character.Connection }.Read(Request(house.ObjId));
        await Assert.That(_session.Packets).IsEmpty();

        // RemovalDebuff (2250): no reply even when OwnerId != 0.
        house.OwnerId = _character.Id;
        house.Buffs.AddBuff(new Buff(house, house, new SkillCasterUnit(house.ObjId),
            new BuffTemplate { Id = (uint)BuffConstants.RemovalDebuff }, null, DateTime.UtcNow));
        new CSStartInteractionPacket { Connection = _character.Connection }.Read(Request(house.ObjId));
        await Assert.That(_session.Packets).IsEmpty();

        // Dead house (Hp == 0): no reply.
        house.Buffs.RemoveBuff((uint)BuffConstants.RemovalDebuff);
        house.Hp = 0;
        new CSStartInteractionPacket { Connection = _character.Connection }.Read(Request(house.ObjId));
        await Assert.That(_session.Packets).IsEmpty();
    }

    [Test]
    public async Task Discovery_House_EnforcesReachIncludingGardenRadius()
    {
        var template = CreateCottageTemplate(hasModelNamePlate: false);
        var house = CreateHouse(121, ownerId: _character.Id, template, currentStep: 0);
        house.Transform.Local.SetPosition(100, 100, 100);
        _character.ParentWorld.AddObject(house);

        // GardenRadius = 8m, reach = 5m -> 13m from center.
        foreach (var (x, accepted) in new[] { (112f, true), (112.9f, true), (113.1f, false), (120f, false) })
        {
            _session.Packets.Clear();
            _character.Transform.Local.SetPosition(x, 100, 100);

            new CSStartInteractionPacket { Connection = _character.Connection }.Read(Request(house.ObjId));
            await Assert.That(_session.Packets.Count).IsEqualTo(accepted ? 1 : 0);
        }
    }

    [Test]
    public async Task Discovery_GuardTower_OffersClaimSkillOnlyToNonPirateExpeditionMembers()
    {
        var template = new HousingTemplate
        {
            Id = 139,
            MainModelId = 894,
            Hp = 10_000,
            GardenRadius = 8f,
            GuardTowerSettingId = 1,
            HousingBindingDoodad = []
        };
        template.BuildSteps[0] = new HousingBuildStep { Id = 1, HousingId = 139, Step = 0, ModelId = 894, SkillId = 13661, NumActions = 1 };

        var tower = CreateHouse(122, ownerId: 0, template, currentStep: 0);
        tower.Transform.Local.SetPosition(100, 100, 100);
        _character.ParentWorld.AddObject(tower);
        _character.Transform.Local.SetPosition(105, 100, 100);

        // No expedition -> no reply.
        new CSStartInteractionPacket { Connection = _character.Connection }.Read(Request(tower.ObjId));
        await Assert.That(_session.Packets).IsEmpty();

        // Pirate with expedition -> no reply.
        _character.Expedition = new Expedition { Id = (FactionsEnum)5 };
        _character.Faction = new SystemFaction { Id = FactionsEnum.Pirate };
        new CSStartInteractionPacket { Connection = _character.Connection }.Read(Request(tower.ObjId));
        await Assert.That(_session.Packets).IsEmpty();

        // Non-pirate expedition member -> [13661] (never 11001).
        _character.Faction = new SystemFaction { Id = FactionsEnum.Nuian };
        new CSStartInteractionPacket { Connection = _character.Connection }.Read(Request(tower.ObjId));
        await AssertSkillListPacket(tower.ObjId, [13661u]);

        // Finished guard tower -> no 12106.
        _session.Packets.Clear();
        tower.CurrentStep = -1;
        new CSStartInteractionPacket { Connection = _character.Connection }.Read(Request(tower.ObjId));
        await Assert.That(_session.Packets).IsEmpty();
    }

    private static HousingTemplate CreateCottageTemplate(bool hasModelNamePlate)
    {
        var template = new HousingTemplate
        {
            Id = 172,
            MainModelId = 1116,
            Hp = 10_000,
            GardenRadius = 8f,
            HasNamePlateAttachPoint = hasModelNamePlate,
            HousingBindingDoodad = []
        };
        template.BuildSteps[0] = new HousingBuildStep { Id = 540, HousingId = 172, Step = 0, ModelId = 1083, SkillId = 14575, NumActions = 1 };
        template.BuildSteps[1] = new HousingBuildStep { Id = 541, HousingId = 172, Step = 1, ModelId = 1084, SkillId = 14575, NumActions = 1 };
        template.BuildSteps[2] = new HousingBuildStep { Id = 542, HousingId = 172, Step = 2, ModelId = 1085, SkillId = 14574, NumActions = 1 };
        return template;
    }

    private House CreateHouse(uint objId, uint ownerId, HousingTemplate template, int currentStep)
    {
        var house = new House
        {
            Id = objId,
            ObjId = objId,
            OwnerId = ownerId,
            ParentWorld = _character.ParentWorld,
            Template = template,
            Hp = template.Hp,
            IsBeingLoadedFromDb = true
        };
        house.CurrentStep = currentStep;
        return house;
    }

    private Task AssertSkillListPacket(uint targetObjId, uint[] expectedSkills) =>
        AssertSkillListPacket(_session, targetObjId, _character.ObjId, expectedSkills);

    private static async Task AssertSkillListPacket(RecordingSession session, uint targetObjId, uint requesterObjId, uint[] expectedSkills)
    {
        await Assert.That(session.Packets).HasSingleItem();
        await Assert.That(BitConverter.ToUInt16(session.Packets[0], 6))
            .IsEqualTo(SCOffsets.SCNpcInteractionSkillListPacket);
        var response = new PacketStream(session.Packets[0], 8, session.Packets[0].Length - 8);
        await Assert.That(response.ReadBc()).IsEqualTo(targetObjId);
        await Assert.That(response.ReadBc()).IsEqualTo(requesterObjId);
        await Assert.That(response.ReadInt32()).IsEqualTo(17);
        await Assert.That(response.ReadInt32()).IsEqualTo(29);
        await Assert.That(response.ReadByte()).IsEqualTo((byte)1);
        await Assert.That(response.ReadInt32()).IsEqualTo(expectedSkills.Length);
        foreach (var expected in expectedSkills)
            await Assert.That(response.ReadUInt32()).IsEqualTo(expected);
        await Assert.That(response.ReadByte()).IsEqualTo((byte)1);
        await Assert.That(response.ReadInt32()).IsEqualTo(3);
        await Assert.That(response.LeftBytes).IsEqualTo(0);
    }

    private PacketStream Request(uint npcId = 80, uint? requesterId = null) => new PacketStream()
        .WriteBc(npcId).WriteBc(requesterId ?? _character.ObjId).Write(17).Write(29).Write((byte)1).Write(3);

    private sealed class RecordingSession : ISession
    {
        private readonly Dictionary<string, object> _attributes = [];
        public List<byte[]> Packets { get; } = [];
        public IPAddress Ip => IPAddress.Loopback;
        public uint SessionId => 1;
        public Socket Socket => null;
        public void SendPacket(byte[] packet) => Packets.Add(packet.ToArray());
        public void AddAttribute(string name, object attribute) => _attributes.Add(name, attribute);
        public object GetAttribute(string name) => _attributes.GetValueOrDefault(name);
        public void ClearAttribute(string name) => _attributes.Remove(name);
        public void Close() { }
    }
}
