using System.Reflection;

using AAEmu.Commons.Utils;
using AAEmu.Game.Models;
using AAEmu.Game.Models.Game;
using AAEmu.Game.Core.Managers;
using AAEmu.Game.Core.Managers.World;
using AAEmu.Game.Core.Network.Game;
using AAEmu.Game.Core.Packets;
using AAEmu.Game.Core.Packets.G2C;
using AAEmu.Game.GameData;
using AAEmu.Game.Models.Game.AI.v2.AiCharacters;
using AAEmu.Game.Models.Game.AI.v2.Behaviors.Common;
using AAEmu.Game.Models.Game.Char;
using AAEmu.Game.Models.Game.Formulas;
using AAEmu.Game.Models.Game.NPChar;
using AAEmu.Game.Models.Game.Skills;
using AAEmu.Game.Models.Game.Skills.Buffs;
using AAEmu.Game.Models.Game.Skills.Effects;
using AAEmu.Game.Models.Game.Skills.Static;
using AAEmu.Game.Models.Game.Skills.Templates;
using AAEmu.Game.Models.Game.Units;
using AAEmu.Game.Models.Game.Units.Static;
using AAEmu.Game.Models.Game.World;
using AAEmu.Game.Models.StaticValues;
using AAEmu.UnitTests.Utils.Mocks;

namespace AAEmu.UnitTests.Game.Models.Game.Skills;

[NotInParallel]
public sealed class CombatEngagementAndBuffRemovalTests
{
    private readonly List<(FieldInfo Field, object Previous)> _singletons = [];
    private WorldConfig _previousWorldConfig;

    [Before(Test)]
    public void SetUp()
    {
        _previousWorldConfig = AppConfiguration.Instance.World;
        AppConfiguration.Instance.World = new WorldConfig { PvEDurabilityLossRate = 0f, PvPDurabilityLossRate = 0f };

        var tick = Mock.Of<ITickManager>();
        tick.OnTick.Returns(new TickManager.TickEventHandler());
        ReplaceSingleton(new TaskManager(tick.Object));
        ReplaceSingleton(new EffectTaskManager(TaskManager.Instance));
        ReplaceSingleton(new WorldManager(null, null, null, null, null));
        ReplaceSingleton(new DuelManager());
        ReplaceSingleton(new ZoneManager(null, null));
        ReplaceSingleton(new QuestManager(null, null));

        var buffData = new BuffGameData();
        SetField(buffData, "_buffModifiers", new Dictionary<uint, List<BuffModifier>>());
        SetField(buffData, "_buffTolerances", new Dictionary<uint, BuffTolerance>());
        SetField(buffData, "_buffTolerancesById", new Dictionary<uint, BuffTolerance>());
        ReplaceSingleton(buffData);

        var formulas = new FormulaManager();
        var engine = new Jace.CalculationEngine();
        engine.AddFunction("if_negative", (double value, double negative, double other) => value < 0 ? negative : other);
        typeof(FormulaManager).GetProperty("CalculationEngine")!.SetValue(formulas, engine);
        ReplaceSingleton(formulas);
        SetField(formulas, "_formulas", new Dictionary<uint, Formula>
        {
            [11] = new("if_negative(range - 1, 1, 1.05 + min(range, 100) / 100)"),
            [12] = new("if_negative(range - 8, 0.8, 1)"),
            [20] = new("if_negative(pc_level - npc_level, 1, 1 + (pc_level - npc_level) * 0.04)"),
            [21] = new("1"),
            [24] = new("bulls_eye * 105"),
            [25] = new("flexibility * 90"),
            [26] = new("flexibility / 10")
        });

        var skills = new SkillManager(null, null);
        SetField(skills, "_types", new Dictionary<uint, EffectType>());
        SetField(skills, "_effects", new Dictionary<string, Dictionary<uint, EffectTemplate>>());
        SetField(skills, "_buffs", new Dictionary<uint, BuffTemplate>());
        SetField(skills, "_buffTags", new Dictionary<uint, List<uint>>());
        SetField(skills, "_taggedBuffs", new Dictionary<uint, List<uint>>());
        SetField(skills, "_buffTriggers", new Dictionary<uint, List<BuffTriggerTemplate>>());
        SetField(skills, "_skillModifiers", new Dictionary<uint, List<SkillModifier>>());
        SetField(skills, "_combatBuffs", new Dictionary<uint, List<CombatBuffTemplate>>());
        SetField(skills, "_skillReagents", new Dictionary<uint, SkillReagent>());
        SetField(skills, "_skillProducts", new Dictionary<uint, SkillProduct>());
        ReplaceSingleton(skills);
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
    public async Task DamageEffect_WithEngageCombatFalse_DamagesWithoutCombatStateOrNpcAggroTransition()
    {
        var world = new WorldInstance(new WorldTemplate { Id = 1 }, 0, true, 1);
        SetField(WorldManager.Instance, "_worlds", new System.Collections.Concurrent.ConcurrentDictionary<uint, WorldInstance>(
            new Dictionary<uint, WorldInstance> { [world.Id] = world }));
        var attacker = new RecordingCharacter { Id = 10, ObjId = 100, Level = 50, Hp = 1000, ParentWorld = world };
        var npc = new RecordingNpc
        {
            ObjId = 200,
            Level = 50,
            Hp = 1000,
            ParentWorld = world,
            Template = new NpcTemplate { Id = 1 }
        };
        var ai = new DefaultAiCharacter { Owner = npc };
        npc.Ai = ai;
        ai.Start();
        ai.GoToIdle();
        world.AddObject(attacker);
        world.AddObject(npc);

        var nonEngaging = new DamageEffect
        {
            Id = 500,
            DamageType = DamageType.Magic,
            UseFixedDamage = true,
            FixedMin = 100,
            FixedMax = 100,
            EngageCombat = false
        };

        nonEngaging.Apply(attacker, new SkillCasterUnit(attacker.ObjId), npc, new SkillCastUnitTarget(npc.ObjId),
            new CastSkill(1, 1), new EffectSource(), null, DateTime.UtcNow);

        // Damage applies and threat is stored as pending, but neither unit enters combat.
        await Assert.That(npc.Hp).IsEqualTo(900);
        await Assert.That(npc.IsInBattle).IsFalse();
        await Assert.That(attacker.IsInBattle).IsFalse();
        await Assert.That(npc.HasEngagedAggro).IsFalse();
        await Assert.That(npc.AggroTable.ContainsKey(attacker.ObjId)).IsTrue();
        await Assert.That(ai.GetCurrentBehavior()).IsTypeOf<IdleBehavior>();
        await Assert.That(npc.Packets.OfType<SCAiAggroPacket>()).IsEmpty();
        await Assert.That(attacker.Packets.OfType<SCCombatFirstHitPacket>()).IsEmpty();

        // A later engaging hit promotes the pending aggro entry and enters combat.
        var engaging = new DamageEffect
        {
            Id = 501,
            DamageType = DamageType.Magic,
            UseFixedDamage = true,
            FixedMin = 50,
            FixedMax = 50,
            EngageCombat = true
        };
        engaging.Apply(attacker, new SkillCasterUnit(attacker.ObjId), npc, new SkillCastUnitTarget(npc.ObjId),
            new CastSkill(2, 2), new EffectSource(), null, DateTime.UtcNow);

        await Assert.That(npc.Hp).IsEqualTo(850);
        await Assert.That(npc.IsInBattle).IsTrue();
        await Assert.That(attacker.IsInBattle).IsTrue();
        await Assert.That(npc.HasEngagedAggro).IsTrue();
        await Assert.That(npc.Packets.OfType<SCAiAggroPacket>()).HasSingleItem();
        await Assert.That(attacker.Packets.OfType<SCCombatFirstHitPacket>()).HasSingleItem();
    }

    [Test]
    public async Task BuffRemoveOnSourceDead_RemovesOnlyBuffsFromTheDyingCaster()
    {
        var casterA = new RecordingUnit { ObjId = 10, Hp = 100 };
        var casterB = new RecordingUnit { ObjId = 11, Hp = 100 };
        var target = new RecordingUnit { ObjId = 12, Hp = 100 };

        var sourceDeadBuffA = RegisterBuff(new BuffTemplate { Id = 8001, Duration = 60_000, RemoveOnSourceDead = true });
        var sourceDeadBuffB = RegisterBuff(new BuffTemplate { Id = 8002, Duration = 60_000, RemoveOnSourceDead = true });

        target.Buffs.AddBuff(new Buff(target, casterA, new SkillCasterUnit(casterA.ObjId), sourceDeadBuffA, null, DateTime.UtcNow));
        target.Buffs.AddBuff(new Buff(target, casterB, new SkillCasterUnit(casterB.ObjId), sourceDeadBuffB, null, DateTime.UtcNow));

        await Assert.That(target.Buffs.CheckBuff(8001)).IsTrue();
        await Assert.That(target.Buffs.CheckBuff(8002)).IsTrue();

        casterA.Hp = 0;
        casterA.DoDie(casterB, KillReason.Damage);

        await Assert.That(target.Buffs.CheckBuff(8001)).IsFalse();
        await Assert.That(target.Buffs.CheckBuff(8002)).IsTrue();

        // A RemoveOnSourceDead buff from an already-dead caster must not remain active.
        target.Buffs.AddBuff(new Buff(target, casterA, new SkillCasterUnit(casterA.ObjId), sourceDeadBuffA, null, DateTime.UtcNow));
        await Assert.That(target.Buffs.CheckBuff(8001)).IsFalse();
    }

    [Test]
    public async Task BuffRemoveOnExempt_RemovesOtherMarkedBuffsWithoutDeletingIncomingGrant()
    {
        var unit = new RecordingCharacter { ObjId = 20, Hp = 100 };
        var removable = RegisterBuff(new BuffTemplate { Id = 8010, Duration = 60_000, RemoveOnExempt = true });
        var exemptGrant = RegisterBuff(new BuffTemplate { Id = 8011, Duration = 60_000, Exempt = true, RemoveOnExempt = true });

        unit.Buffs.AddBuff(new Buff(unit, unit, new SkillCasterUnit(unit.ObjId), removable, null, DateTime.UtcNow));
        await Assert.That(unit.Buffs.CheckBuff(8010)).IsTrue();

        unit.Buffs.AddBuff(new Buff(unit, unit, new SkillCasterUnit(unit.ObjId), exemptGrant, null, DateTime.UtcNow));

        await Assert.That(unit.Buffs.CheckBuff(8010)).IsFalse();
        await Assert.That(unit.Buffs.CheckBuff(8011)).IsTrue();
    }

    [Test]
    public async Task BuffRemoveOnAutoAttack_FiresForBasicAttacksOnly()
    {
        var unit = new RecordingCharacter { ObjId = 30, Hp = 100 };
        var autoBreak = RegisterBuff(new BuffTemplate { Id = 8020, Duration = 60_000, RemoveOnAutoAttack = true });
        unit.Buffs.AddBuff(new Buff(unit, unit, new SkillCasterUnit(unit.ObjId), autoBreak, null, DateTime.UtcNow));

        var nonBasic = new Skill(new SkillTemplate { Id = 10001, EffectDelay = 100 });
        nonBasic.ScheduleEffects(unit, new SkillCasterUnit(unit.ObjId), unit, new SkillCastUnitTarget(unit.ObjId), null);
        await Assert.That(unit.Buffs.CheckBuff(8020)).IsTrue();

        var basicAttack = new Skill(new SkillTemplate { Id = 2, EffectDelay = 100 });
        basicAttack.ScheduleEffects(unit, new SkillCasterUnit(unit.ObjId), unit, new SkillCastUnitTarget(unit.ObjId), null);
        await Assert.That(unit.Buffs.CheckBuff(8020)).IsFalse();
    }

    [Test]
    public async Task BuffTriggerDamage_TriggersBuffTriggerRemovalReasonsWithoutBreakingDirectOnlyBuffs()
    {
        var source = new RecordingUnit { ObjId = 40, Level = 50, Hp = 1000 };
        var target = new RecordingUnit { ObjId = 41, Level = 50, Hp = 1000 };

        var directOnly = RegisterBuff(new BuffTemplate { Id = 8030, Duration = 60_000, RemoveOnAttackEtc = true, RemoveOnDamageEtc = true });
        var triggerAttack = RegisterBuff(new BuffTemplate { Id = 8031, Duration = 60_000, RemoveOnAttackBuffTrigger = true });
        var triggerAttacked = RegisterBuff(new BuffTemplate { Id = 8032, Duration = 60_000, RemoveOnAttackedBuffTrigger = true });
        var triggerDamage = RegisterBuff(new BuffTemplate { Id = 8033, Duration = 60_000, RemoveOnDamageBuffTrigger = true });
        var triggerDamaged = RegisterBuff(new BuffTemplate { Id = 8034, Duration = 60_000, RemoveOnDamagedBuffTrigger = true });

        source.Buffs.AddBuff(new Buff(source, source, new SkillCasterUnit(source.ObjId), directOnly, null, DateTime.UtcNow));
        source.Buffs.AddBuff(new Buff(source, source, new SkillCasterUnit(source.ObjId), triggerAttack, null, DateTime.UtcNow));
        source.Buffs.AddBuff(new Buff(source, source, new SkillCasterUnit(source.ObjId), triggerDamage, null, DateTime.UtcNow));
        target.Buffs.AddBuff(new Buff(target, target, new SkillCasterUnit(target.ObjId), triggerAttacked, null, DateTime.UtcNow));
        target.Buffs.AddBuff(new Buff(target, target, new SkillCasterUnit(target.ObjId), triggerDamaged, null, DateTime.UtcNow));

        var triggeringBuff = new Buff(source, source, new SkillCasterUnit(source.ObjId), new BuffTemplate { Id = 8039 }, null, DateTime.UtcNow);
        var effect = new DamageEffect { Id = 502, DamageType = DamageType.Magic, UseFixedDamage = true, FixedMin = 25, FixedMax = 25 };

        effect.Apply(source, new SkillCasterUnit(source.ObjId), target, new SkillCastUnitTarget(target.ObjId),
            new CastBuff(triggeringBuff), new EffectSource { IsTrigger = true }, null, DateTime.UtcNow);

        await Assert.That(source.Buffs.CheckBuff(8030)).IsTrue();
        await Assert.That(source.Buffs.CheckBuff(8031)).IsFalse();
        await Assert.That(target.Buffs.CheckBuff(8032)).IsFalse();
        await Assert.That(source.Buffs.CheckBuff(8033)).IsFalse();
        await Assert.That(target.Buffs.CheckBuff(8034)).IsFalse();
    }

    [Test]
    public async Task BuffTickManaCost_DeductsManaWhenAffordableAndSkipsUnpaidTicks()
    {
        var unit = new RecordingCharacter { ObjId = 50, Hp = 100, Mp = 25 };
        var tickEffect = new CountingTickEffect { Id = 1 };
        RegisterEffect(tickEffect);
        var template = RegisterBuff(new BuffTemplate { Id = 8040, Duration = 0, Tick = 1000, TickManaCost = 19 });
        template.TickEffects.Add(new TickEffect { EffectId = 1 });

        var buff = new Buff(unit, unit, new SkillCasterUnit(unit.ObjId), template, null, DateTime.UtcNow);
        buff.ScheduleEffect(false); // Created -> Acting

        // First tick: 25 MP >= 19 MP -> pays 19 MP (6 left) and runs tick effect.
        buff.ScheduleEffect(false);
        await Assert.That(unit.Mp).IsEqualTo(6);
        await Assert.That(tickEffect.Count).IsEqualTo(1);
        await Assert.That(unit.Packets.OfType<SCUnitPointsPacket>()).HasSingleItem();

        // Second tick: 6 MP < 19 MP -> skips tick and keeps MP non-negative.
        buff.ScheduleEffect(false);
        await Assert.That(unit.Mp).IsEqualTo(6);
        await Assert.That(tickEffect.Count).IsEqualTo(1);
    }

    private static BuffTemplate RegisterBuff(BuffTemplate template)
    {
        var buffs = (Dictionary<uint, BuffTemplate>)typeof(SkillManager)
            .GetField("_buffs", BindingFlags.Instance | BindingFlags.NonPublic)!
            .GetValue(SkillManager.Instance)!;
        buffs[template.Id] = template;
        return template;
    }

    private static void RegisterEffect(EffectTemplate effect)
    {
        var types = (Dictionary<uint, EffectType>)typeof(SkillManager)
            .GetField("_types", BindingFlags.Instance | BindingFlags.NonPublic)!
            .GetValue(SkillManager.Instance)!;
        var effects = (Dictionary<string, Dictionary<uint, EffectTemplate>>)typeof(SkillManager)
            .GetField("_effects", BindingFlags.Instance | BindingFlags.NonPublic)!
            .GetValue(SkillManager.Instance)!;
        var typeName = effect.GetType().Name;
        types[effect.Id] = new EffectType { Id = effect.Id, ActualId = effect.Id, Type = typeName };
        if (!effects.TryGetValue(typeName, out var bucket))
        {
            bucket = [];
            effects[typeName] = bucket;
        }
        bucket[effect.Id] = effect;
    }

    private void ReplaceSingleton<T>(T instance) where T : class
    {
        var field = typeof(Singleton<T>).GetField("s_instance", BindingFlags.Static | BindingFlags.NonPublic)!;
        _singletons.Add((field, field.GetValue(null)));
        field.SetValue(null, instance);
    }

    private static void SetField(object target, string name, object value) =>
        target.GetType().GetField(name, BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(target, value);

    private sealed class CountingTickEffect : EffectTemplate
    {
        public int Count { get; private set; }
        public override bool OnActionTime => true;
        public override void Apply(BaseUnit caster, SkillCaster casterObj, BaseUnit target, SkillCastTarget targetObj,
            CastAction castObj, EffectSource source, SkillObject skillObject, DateTime time, CompressedGamePackets packetBuilder = null) =>
            Count++;
    }

    private sealed class RecordingUnit : Unit
    {
        public List<GamePacket> Packets { get; } = [];
        public override void BroadcastPacket(GamePacket packet, bool self) => Packets.Add(packet);
        public override void SendPacketToPlayers(IBaseUnit[] targets, GamePacket packet) => Packets.Add(packet);
    }

    private sealed class RecordingCharacter : CharacterMock
    {
        public List<GamePacket> Packets { get; } = [];
        public override int MDps => 0;
        public override int MDpsInc => 0;
        public override int Dps => 0;
        public override int DpsInc => 0;
        public override int OffhandDps => 0;
        public override int RangedDps => 0;
        public override int RangedDpsInc => 0;
        public override float SpellCritical => 0f;
        public override float MeleeCritical => 0f;
        public override float RangedCritical => 0f;
        public override int MagicResistance => 0;
        public override int Armor => 0;
        public override int Flexibility => 0;
        public override int Facets => 0;
        public override void BroadcastPacket(GamePacket packet, bool self) => Packets.Add(packet);
        public override void SendPacketToPlayers(IBaseUnit[] targets, GamePacket packet) => Packets.Add(packet);
    }

    private sealed class RecordingNpc : Npc
    {
        public List<GamePacket> Packets { get; } = [];
        public override int MaxHp => 1000;
        public override int MaxMp => 1000;
        public override int MagicResistance => 0;
        public override int Armor => 0;
        public override int Flexibility => 0;
        public override int Facets => 0;
        public override void BroadcastPacket(GamePacket packet, bool self) => Packets.Add(packet);
        public override void SendPacketToPlayers(IBaseUnit[] targets, GamePacket packet) => Packets.Add(packet);
    }
}
