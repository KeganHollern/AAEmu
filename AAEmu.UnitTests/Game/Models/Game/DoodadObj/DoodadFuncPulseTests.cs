using System.Collections.Concurrent;
using System.Reflection;

using AAEmu.Commons.Utils;
using AAEmu.Game.Core.Managers;
using AAEmu.Game.Core.Managers.UnitManagers;
using AAEmu.Game.Core.Managers.World;
using AAEmu.Game.Core.Network.Game;
using AAEmu.Game.Core.Packets;
using AAEmu.Game.Models;
using AAEmu.Game.Models.Game;
using AAEmu.Game.Models.Game.DoodadObj;
using AAEmu.Game.Models.Game.DoodadObj.Funcs;
using AAEmu.Game.Models.Game.DoodadObj.Templates;
using AAEmu.Game.Models.Game.World;
using AAEmu.Game.Models.Game.World.Xml;
using AAEmu.UnitTests.Utils.Mocks;

namespace AAEmu.UnitTests.Game.Models.Game.DoodadObj;

[NotInParallel]
public sealed class DoodadFuncPulseTests
{
    private readonly List<(FieldInfo Field, object Previous)> _singletons = [];
    private WorldConfig _previousWorldConfig;

    [Before(Test)]
    public void SetUp()
    {
        _previousWorldConfig = AppConfiguration.Instance.World;
        AppConfiguration.Instance.World = new WorldConfig();

        var tick = Mock.Of<ITickManager>();
        tick.OnTick.Returns(new TickManager.TickEventHandler());
        ReplaceSingleton(new TaskManager(tick.Object));
        ReplaceSingleton(new WorldManager(null, null, null, null, null));
        ReplaceSingleton(new ZoneManager(null, null));

        var doodads = new DoodadManager(null, null, null, null, null);
        SetField(doodads, "_funcsByGroups", new Dictionary<uint, List<DoodadFunc>>());
        SetField(doodads, "_funcTemplates", new Dictionary<string, Dictionary<uint, DoodadFuncTemplate>>());
        SetField(doodads, "_allFuncGroups", new Dictionary<uint, DoodadFuncGroups>());
        SetField(doodads, "_templates", new Dictionary<uint, DoodadTemplate>());
        SetField(doodads, "_phaseFuncs", new Dictionary<uint, List<DoodadPhaseFunc>>());
        SetField(doodads, "_phaseFuncTemplates", new Dictionary<string, Dictionary<uint, DoodadPhaseFuncTemplate>>
        {
            [nameof(DoodadFuncPulse)] = new(),
            [nameof(DoodadFuncPulseTrigger)] = new()
        });
        ReplaceSingleton(doodads);
    }

    [After(Test)]
    public void TearDown()
    {
        AppConfiguration.Instance.World = _previousWorldConfig;
        TaskManager.Instance.Stop();
        for (var i = _singletons.Count - 1; i >= 0; i--)
            _singletons[i].Field.SetValue(null, _singletons[i].Previous);
        _singletons.Clear();
    }

    [Test]
    public async Task HowlingAbyssLionStatuePulse_OpensHowlingRanchExitAndIsolatesInstances()
    {
        // Exact r208022 Howling Abyss (aaemu-cluster#127) phase graph:
        // 5731 (Lion Statue): 14703/14708 pulse false, 14704/14705 pulse true.
        // 5730 (Howling Ranch Exit): 14700 PulseTrigger(flag=true -> 14701), 14701 open anim, 14702 open.
        RegisterPulse(groupId: 14703, funcId: 329, flag: false);
        RegisterPulse(groupId: 14708, funcId: 334, flag: false);
        RegisterPulse(groupId: 14704, funcId: 330, flag: true);
        RegisterPulse(groupId: 14705, funcId: 331, flag: true);
        RegisterPulseTrigger(groupId: 14700, funcId: 308, flag: true, nextPhase: 14701);

        var worldA = CreateInstanceWorld(worldId: 1, out var regionA);
        var worldB = CreateInstanceWorld(worldId: 2, out var regionB);
        RegisterWorlds(worldA, worldB);

        var playerA = new CharacterMock { ObjId = 10, ParentWorld = worldA, Region = regionA };
        var statueA = CreateDoodad(objId: 100, templateId: 5731, phase: 17564, world: worldA, region: regionA,
            x: 660.8f, y: 572.8f, z: 198.6f, relatedIds: [5730]);
        var exitA = CreateDoodad(objId: 101, templateId: 5730, phase: 14700, world: worldA, region: regionA,
            x: 664.6f, y: 571.1f, z: 197.0f);

        var exitB = CreateDoodad(objId: 201, templateId: 5730, phase: 14700, world: worldB, region: regionB,
            x: 664.6f, y: 571.1f, z: 197.0f);

        // False pulses (14703 after Viboros dies, 14708 after inserting eyeball) keep the gate closed.
        statueA.DoChangePhase(playerA, 14703);
        await Assert.That(exitA.FuncGroupId).IsEqualTo(14700u);

        statueA.DoChangePhase(playerA, 14708);
        await Assert.That(exitA.FuncGroupId).IsEqualTo(14700u);

        // Pulling the chain transitions Lion Statue to 14704 (Pulse true) -> Howling Ranch Exit advances to 14701.
        statueA.DoChangePhase(playerA, 14704);
        await Assert.That(exitA.FuncGroupId).IsEqualTo(14701u);

        // Another instance's exit gate remains untouched (no shared template state leakage).
        await Assert.That(exitB.FuncGroupId).IsEqualTo(14700u);

        // Follow-up true pulse phase on Lion Statue does not disturb an already-opened exit gate.
        exitA.DoChangePhase(playerA, 14702);
        statueA.DoChangePhase(playerA, 14705);
        await Assert.That(exitA.FuncGroupId).IsEqualTo(14702u);
    }

    [Test]
    public async Task InstanceLongRangeRelatedPulse_ResolvesTargetsBeyondVisibilityRadius()
    {
        // Models Howling Abyss Hidden Device 5745 -> Teleportation 5601 (~325m apart).
        RegisterPulse(groupId: 14738, funcId: 400, flag: true);
        RegisterPulseTrigger(groupId: 14419, funcId: 401, flag: true, nextPhase: 14418);

        var world = CreateInstanceWorld(worldId: 1, out var region);
        var farRegion = new Region(world, 0, 5, 0);
        world.Regions[5, 0] = farRegion;
        RegisterWorlds(world);

        var player = new CharacterMock { ObjId = 11, ParentWorld = world, Region = region };
        var hiddenDevice = CreateDoodad(objId: 110, templateId: 5745, phase: 14736, world: world, region: region,
            x: 100f, y: 100f, z: 100f, relatedIds: [5601]);
        var teleporter = CreateDoodad(objId: 111, templateId: 5601, phase: 14419, world: world, region: farRegion,
            x: 425f, y: 100f, z: 100f);

        // Confirm GetAround does not reach across non-adjacent regions, so the instance fallback is exercised.
        await Assert.That(WorldManager.GetAround<Doodad>(hiddenDevice)).IsEmpty();

        hiddenDevice.DoChangePhase(player, 14738);

        await Assert.That(teleporter.FuncGroupId).IsEqualTo(14418u);
    }

    [Test]
    public async Task FalsePulseResetsMatchingFalsePulseTriggerAndNullCasterDoesNotEmit()
    {
        // Models Sal Temple / Pirate Prison doors that open on true pulse and close on false pulse.
        RegisterPulse(groupId: 7920, funcId: 500, flag: false);
        RegisterPulse(groupId: 7921, funcId: 501, flag: true);
        RegisterPulseTrigger(groupId: 7836, funcId: 502, flag: true, nextPhase: 7837);
        RegisterPulseTrigger(groupId: 7837, funcId: 503, flag: false, nextPhase: 7838);

        var world = CreateInstanceWorld(worldId: 1, out var region);
        RegisterWorlds(world);

        var player = new CharacterMock { ObjId = 12, ParentWorld = world, Region = region };
        var lever = CreateDoodad(objId: 120, templateId: 3391, phase: 7920, world: world, region: region,
            x: 100f, y: 100f, z: 100f, relatedIds: [3378]);
        var door = CreateDoodad(objId: 121, templateId: 3378, phase: 7836, world: world, region: region,
            x: 105f, y: 100f, z: 100f);

        // Null caster (world init) must not emit pulses.
        lever.DoChangePhase(null, 7921);
        await Assert.That(door.FuncGroupId).IsEqualTo(7836u);

        // Player opens door via true pulse, then timer carrying caster resets door via false pulse.
        lever.DoChangePhase(player, 7921);
        await Assert.That(door.FuncGroupId).IsEqualTo(7837u);

        lever.DoChangePhase(player, 7920);
        await Assert.That(door.FuncGroupId).IsEqualTo(7838u);
    }

    [Test]
    public async Task PulseTriggerDirectPhaseEntryRemainsInertAndCycleGuardTerminates()
    {
        // Direct entry into a PulseTrigger phase must still abort the chain and not auto-advance (#40/#41).
        RegisterPulseTrigger(groupId: 9000, funcId: 600, flag: true, nextPhase: 9001);

        // Circular RelatedIds pulse chain A -> B -> A must terminate cleanly.
        RegisterPulse(groupId: 9101, funcId: 601, flag: true);
        RegisterPulseTrigger(groupId: 9200, funcId: 602, flag: true, nextPhase: 9201);
        RegisterPulse(groupId: 9201, funcId: 603, flag: true);
        RegisterPulseTrigger(groupId: 9101, funcId: 604, flag: true, nextPhase: 9100);

        var world = CreateInstanceWorld(worldId: 1, out var region);
        RegisterWorlds(world);

        var player = new CharacterMock { ObjId = 13, ParentWorld = world, Region = region };
        var standalone = CreateDoodad(objId: 130, templateId: 6002, phase: 9000, world: world, region: region,
            x: 100f, y: 100f, z: 100f);
        var stopped = standalone.DoChangePhase(player, 9000);
        await Assert.That(stopped).IsTrue();
        await Assert.That(standalone.FuncGroupId).IsEqualTo(9000u);

        var nodeA = CreateDoodad(objId: 131, templateId: 9100, phase: 9100, world: world, region: region,
            x: 100f, y: 100f, z: 100f, relatedIds: [9200]);
        var nodeB = CreateDoodad(objId: 132, templateId: 9200, phase: 9200, world: world, region: region,
            x: 102f, y: 100f, z: 100f, relatedIds: [9100]);

        nodeA.DoChangePhase(player, 9101);
        await Assert.That(nodeA.FuncGroupId).IsEqualTo(9101u);
        await Assert.That(nodeB.FuncGroupId).IsEqualTo(9201u);
    }

    private static void RegisterPulse(uint groupId, uint funcId, bool flag)
    {
        var templates = (Dictionary<string, Dictionary<uint, DoodadPhaseFuncTemplate>>)typeof(DoodadManager)
            .GetField("_phaseFuncTemplates", BindingFlags.Instance | BindingFlags.NonPublic)!
            .GetValue(DoodadManager.Instance)!;
        templates[nameof(DoodadFuncPulse)][funcId] = new DoodadFuncPulse { Id = funcId, Flag = flag };
        AddPhaseFunc(groupId, funcId, nameof(DoodadFuncPulse));
    }

    private static void RegisterPulseTrigger(uint groupId, uint funcId, bool flag, int nextPhase)
    {
        var templates = (Dictionary<string, Dictionary<uint, DoodadPhaseFuncTemplate>>)typeof(DoodadManager)
            .GetField("_phaseFuncTemplates", BindingFlags.Instance | BindingFlags.NonPublic)!
            .GetValue(DoodadManager.Instance)!;
        templates[nameof(DoodadFuncPulseTrigger)][funcId] = new DoodadFuncPulseTrigger
        {
            Id = funcId,
            Flag = flag,
            NextPhase = nextPhase
        };
        AddPhaseFunc(groupId, funcId, nameof(DoodadFuncPulseTrigger));
    }

    private static void AddPhaseFunc(uint groupId, uint funcId, string funcType)
    {
        var phaseFuncs = (Dictionary<uint, List<DoodadPhaseFunc>>)typeof(DoodadManager)
            .GetField("_phaseFuncs", BindingFlags.Instance | BindingFlags.NonPublic)!
            .GetValue(DoodadManager.Instance)!;
        if (!phaseFuncs.TryGetValue(groupId, out var list))
        {
            list = [];
            phaseFuncs[groupId] = list;
        }
        list.Add(new DoodadPhaseFunc { GroupId = groupId, FuncId = funcId, FuncType = funcType });
    }

    private static WorldInstance CreateInstanceWorld(uint worldId, out Region region)
    {
        var size = WorldManager.SECTORS_PER_CELL;
        var template = new WorldTemplate
        {
            Id = worldId,
            CellX = 1,
            CellY = 1,
            ZoneKeyByRegions = new uint[size, size],
            XmlWorld = new XmlWorld { IsInstance = 1 }
        };
        var world = new WorldInstance(template, 0, true, worldId) { Regions = new Region[size, size] };
        region = new Region(world, 0, 0, 0);
        world.Regions[0, 0] = region;
        return world;
    }

    private static void RegisterWorlds(params WorldInstance[] worlds)
    {
        var map = new Dictionary<uint, WorldInstance>();
        foreach (var w in worlds)
            map[w.Id] = w;
        SetField(WorldManager.Instance, "_worlds", new ConcurrentDictionary<uint, WorldInstance>(map));
    }

    private static RecordingDoodad CreateDoodad(uint objId, uint templateId, uint phase, WorldInstance world,
        Region region, float x, float y, float z, List<uint> relatedIds = null)
    {
        var doodad = new RecordingDoodad
        {
            ObjId = objId,
            TemplateId = templateId,
            FuncGroupId = phase,
            ParentWorld = world,
            Region = region,
            IsVisible = true,
            Spawner = relatedIds != null ? new DoodadSpawner { UnitId = templateId, RelatedIds = relatedIds } : null
        };
        doodad.Transform.Local.SetPosition(x, y, z);
        world.AddObject(doodad);
        region.AddObject(doodad);
        return doodad;
    }

    private void ReplaceSingleton<T>(T instance) where T : class
    {
        var field = typeof(Singleton<T>).GetField("s_instance", BindingFlags.Static | BindingFlags.NonPublic)!;
        _singletons.Add((field, field.GetValue(null)));
        field.SetValue(null, instance);
    }

    private static void SetField(object target, string name, object value) =>
        target.GetType().GetField(name, BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(target, value);

    private sealed class RecordingDoodad : Doodad
    {
        public override void BroadcastPacket(GamePacket packet, bool self) { }
    }
}
