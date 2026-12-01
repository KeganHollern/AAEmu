using System.Collections.Concurrent;
using System.Reflection;

using AAEmu.Commons.Utils;
using AAEmu.Game.Core.Managers;
using AAEmu.Game.Core.Managers.World;
using AAEmu.Game.Core.Packets;
using AAEmu.Game.GameData;
using AAEmu.Game.Models.Game.DoodadObj;
using AAEmu.Game.Models.Game.DoodadObj.Funcs;
using AAEmu.Game.Models.Game.Faction;
using AAEmu.Game.Models.Game.Models;
using AAEmu.Game.Models.Game.Skills;
using AAEmu.Game.Models.Game.Skills.Buffs;
using AAEmu.Game.Models.Game.Skills.Effects;
using AAEmu.Game.Models.Game.Skills.Static;
using AAEmu.Game.Models.Game.Skills.Templates;
using AAEmu.Game.Models.Game.Units;
using AAEmu.Game.Models.Game.World;
using AAEmu.Game.Models.StaticValues;
using AAEmu.UnitTests.Utils.Mocks;

namespace AAEmu.UnitTests.Game.Models.Game.DoodadObj;

[NotInParallel]
public sealed class DoodadCloutPayloadTests
{
    private readonly List<(FieldInfo Field, object Previous)> _singletons = [];

    [Before(Test)]
    public void SetUp()
    {
        var tick = Mock.Of<ITickManager>();
        tick.OnTick.Returns(new TickManager.TickEventHandler());
        ReplaceSingleton(new TaskManager(tick.Object));
        ReplaceSingleton(new AreaTriggerManager());
        ReplaceSingleton(new WorldManager(null, null, null, null, null));
        ReplaceSingleton(new DuelManager());
        ReplaceSingleton(new ZoneManager(null, null));

        var buffData = new BuffGameData();
        SetField(buffData, "_buffModifiers", new Dictionary<uint, List<BuffModifier>>());
        SetField(buffData, "_buffTolerances", new Dictionary<uint, BuffTolerance>());
        SetField(buffData, "_buffTolerancesById", new Dictionary<uint, BuffTolerance>());
        ReplaceSingleton(buffData);

        var models = new ModelManager();
        SetField(models, "_modelTypes", new Dictionary<uint, ModelType>());
        SetField(models, "_models", new Dictionary<string, Dictionary<uint, Model>>());
        ReplaceSingleton(models);
    }

    [After(Test)]
    public void TearDown()
    {
        TaskManager.Instance.Stop();
        for (var i = _singletons.Count - 1; i >= 0; i--)
            _singletons[i].Field.SetValue(null, _singletons[i].Previous);
        _singletons.Clear();
    }

    [Test]
    public async Task DamageOnlyCloutWithoutInsideBuff_AppliesPayloadAndRespectsBuffTagFilters()
    {
        var recordingEffect = new RecordingEffect { Id = 9001 };
        var requiredBuff = new BuffTemplate { Id = 7001 };
        var forbiddenBuff = new BuffTemplate { Id = 7002 };

        var skills = CreateSkillManager(
            effects: new Dictionary<uint, EffectTemplate> { [9001] = recordingEffect },
            buffs: new Dictionary<uint, BuffTemplate> { [7001] = requiredBuff, [7002] = forbiddenBuff },
            taggedBuffs: new Dictionary<uint, List<uint>> { [10] = [7001], [20] = [7002] });
        ReplaceSingleton(skills);

        var world = CreateSingleRegionWorld(out var region);
        RegisterShape(100, radius: 10f);

        var doodad = new Doodad { ObjId = 50, OwnerObjId = 0, ParentWorld = world, Region = region, IsVisible = true };
        doodad.Transform.Local.SetPosition(100f, 100f, 100f);

        var eligible = new CharacterMock { ObjId = 60, Hp = 100, ParentWorld = world, Region = region };
        eligible.Transform.Local.SetPosition(101f, 100f, 100f);
        eligible.Buffs.AddBuff(new Buff(eligible, eligible, new SkillCasterUnit(eligible.ObjId), requiredBuff, null, DateTime.UtcNow));

        var missingTag = new CharacterMock { ObjId = 61, Hp = 100, ParentWorld = world, Region = region };
        missingTag.Transform.Local.SetPosition(101f, 100f, 100f);

        var blockedTag = new CharacterMock { ObjId = 62, Hp = 100, ParentWorld = world, Region = region };
        blockedTag.Transform.Local.SetPosition(101f, 100f, 100f);
        blockedTag.Buffs.AddBuff(new Buff(blockedTag, blockedTag, new SkillCasterUnit(blockedTag.ObjId), requiredBuff, null, DateTime.UtcNow));
        blockedTag.Buffs.AddBuff(new Buff(blockedTag, blockedTag, new SkillCasterUnit(blockedTag.ObjId), forbiddenBuff, null, DateTime.UtcNow));

        region.AddObject(doodad);
        region.AddObject(eligible);
        region.AddObject(missingTag);
        region.AddObject(blockedTag);

        var clout = new DoodadFuncClout
        {
            Id = 500,
            Duration = 0,
            Tick = 100,
            BuffId = 0,
            TargetRelation = SkillTargetRelation.Any,
            TargetBuffTagId = 10,
            TargetNoBuffTagId = 20,
            AoeShapeId = 100,
            Effects = [9001]
        };

        clout.Use(doodad, doodad);

        await Assert.That(doodad.AttachAreaTriggers).HasSingleItem();
        doodad.AttachAreaTriggers[0].Tick(TimeSpan.FromMilliseconds(200));

        await Assert.That(recordingEffect.HitTargets).HasSingleItem();
        await Assert.That(recordingEffect.HitTargets[0]).IsEqualTo(eligible.ObjId);
    }

    [Test]
    public async Task UnitOwnedCloutWithoutInsideBuff_GuardsAnyRelationAndAllowsHostileFactionedOwner()
    {
        var damageEffect = new RecordingEffect { Id = 9002 };
        var goodBuff = new BuffTemplate { Id = 7003, Kind = BuffKind.Good };
        var goodBuffEffect = new BuffEffect { Id = 9003, Buff = goodBuff, Chance = 100 };

        var skills = CreateSkillManager(
            effects: new Dictionary<uint, EffectTemplate> { [9002] = damageEffect, [9003] = goodBuffEffect },
            buffs: new Dictionary<uint, BuffTemplate> { [7003] = goodBuff },
            taggedBuffs: new Dictionary<uint, List<uint>>());
        ReplaceSingleton(skills);

        var world = CreateSingleRegionWorld(out var region);
        RegisterShape(101, radius: 10f);

        var ownerUnit = new CharacterMock
        {
            ObjId = 70,
            Hp = 100,
            ParentWorld = world,
            Region = region,
            Faction = new SystemFaction { Id = FactionsEnum.Nuian }
        };
        var doodad = new Doodad { ObjId = 71, OwnerObjId = ownerUnit.ObjId, ParentWorld = world, Region = region, IsVisible = true };

        // Unit-owned + Any relation without inside buff: damage stripped, only Good buff kept.
        var anyClout = new DoodadFuncClout
        {
            Id = 501,
            Tick = 100,
            BuffId = 0,
            TargetRelation = SkillTargetRelation.Any,
            AoeShapeId = 101,
            Effects = [9002, 9003]
        };
        anyClout.Use(ownerUnit, doodad);
        var anyTrigger = doodad.AttachAreaTriggers[^1];
        await Assert.That(anyTrigger.EffectsPerBuff[0]).HasSingleItem();
        await Assert.That(anyTrigger.EffectsPerBuff[0][0]).IsSameReferenceAs(goodBuffEffect);

        // Unit-owned + Hostile relation with factioned owner: full payload preserved.
        var hostileClout = new DoodadFuncClout
        {
            Id = 502,
            Tick = 100,
            BuffId = 0,
            TargetRelation = SkillTargetRelation.Hostile,
            AoeShapeId = 101,
            Effects = [9002, 9003]
        };
        hostileClout.Use(ownerUnit, doodad);
        var hostileTrigger = doodad.AttachAreaTriggers[^1];
        await Assert.That(hostileTrigger.EffectsPerBuff[0].Count).IsEqualTo(2);
    }

    private static SkillManager CreateSkillManager(
        Dictionary<uint, EffectTemplate> effects,
        Dictionary<uint, BuffTemplate> buffs,
        Dictionary<uint, List<uint>> taggedBuffs)
    {
        var skills = new SkillManager(null, null);
        var types = new Dictionary<uint, EffectType>();
        var byName = new Dictionary<string, Dictionary<uint, EffectTemplate>>();
        foreach (var (id, effect) in effects)
        {
            var typeName = effect.GetType().Name;
            types[id] = new EffectType { Id = id, ActualId = id, Type = typeName };
            if (!byName.TryGetValue(typeName, out var bucket))
            {
                bucket = [];
                byName[typeName] = bucket;
            }
            bucket[id] = effect;
        }
        SetField(skills, "_types", types);
        SetField(skills, "_effects", byName);
        SetField(skills, "_buffs", buffs);
        SetField(skills, "_buffTags", new Dictionary<uint, List<uint>>());
        SetField(skills, "_taggedBuffs", taggedBuffs);
        SetField(skills, "_buffTriggers", new Dictionary<uint, List<BuffTriggerTemplate>>());
        SetField(skills, "_skillModifiers", new Dictionary<uint, List<SkillModifier>>());
        SetField(skills, "_combatBuffs", new Dictionary<uint, List<CombatBuffTemplate>>());
        return skills;
    }

    private static WorldInstance CreateSingleRegionWorld(out Region region)
    {
        var size = WorldManager.SECTORS_PER_CELL;
        var template = new WorldTemplate { Id = 1, CellX = 1, CellY = 1, ZoneKeyByRegions = new uint[size, size] };
        var world = new WorldInstance(template, 0, true, 1) { Regions = new Region[size, size] };
        region = new Region(world, 0, 0, 0);
        world.Regions[0, 0] = region;
        SetField(WorldManager.Instance, "_worlds", new ConcurrentDictionary<uint, WorldInstance>(
            new Dictionary<uint, WorldInstance> { [world.Id] = world }));
        return world;
    }

    private static void RegisterShape(uint shapeId, float radius)
    {
        var shapes = (ConcurrentDictionary<uint, AreaShape>)typeof(WorldManager)
            .GetField("_areaShapes", BindingFlags.Instance | BindingFlags.NonPublic)!
            .GetValue(WorldManager.Instance)!;
        shapes[shapeId] = new AreaShape { Id = shapeId, Type = AreaShapeType.Sphere, Value1 = radius, Value2 = radius * 1000f };
    }

    private static List<AreaTrigger> GetActiveTriggers()
    {
        var list = (List<AreaTrigger>)typeof(AreaTriggerManager)
            .GetField("_areaTriggers", BindingFlags.Instance | BindingFlags.NonPublic)!
            .GetValue(AreaTriggerManager.Instance)!;
        return [.. list];
    }

    private void ReplaceSingleton<T>(T instance) where T : class
    {
        var field = typeof(Singleton<T>).GetField("s_instance", BindingFlags.Static | BindingFlags.NonPublic)!;
        _singletons.Add((field, field.GetValue(null)));
        field.SetValue(null, instance);
    }

    private static void SetField(object target, string name, object value) =>
        target.GetType().GetField(name, BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(target, value);

    private sealed class RecordingEffect : EffectTemplate
    {
        public List<uint> HitTargets { get; } = [];
        public override bool OnActionTime => false;
        public override void Apply(BaseUnit caster, SkillCaster casterObj, BaseUnit target, SkillCastTarget targetObj,
            CastAction castObj, EffectSource source, SkillObject skillObject, DateTime time, CompressedGamePackets packetBuilder = null)
        {
            HitTargets.Add(target.ObjId);
        }
    }
}
