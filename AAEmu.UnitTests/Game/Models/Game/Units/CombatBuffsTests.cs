using System.Reflection;
using AAEmu.Commons.Network;
using AAEmu.Commons.Utils;
using AAEmu.Game.Core.Managers;
using AAEmu.Game.Core.Network.Game;
using AAEmu.Game.Core.Packets;
using AAEmu.Game.Core.Packets.G2C;
using AAEmu.Game.Models.Game.Skills;
using AAEmu.Game.Models.Game.Skills.Buffs;
using AAEmu.Game.Models.Game.Skills.Effects;
using AAEmu.Game.Models.Game.Skills.Templates;
using AAEmu.Game.Models.Game.Units;
using AAEmu.UnitTests.Utils.Mocks;

namespace AAEmu.UnitTests.Game.Models.Game.Units;

[NotInParallel]
public sealed class CombatBuffsTests
{
    private readonly List<Action> _restore = [];

    [After(Test)]
    public void TearDown()
    {
        for (var i = _restore.Count - 1; i >= 0; i--)
            _restore[i]();
        _restore.Clear();
    }

    [Test]
    public async Task TriggerCombatBuffs_WhenTriggeredBuffMutatesSameHitTypeList_DoesNotThrow()
    {
        // Reproduces #1103: buff 4626 registers MeleeBlock -> buff 4629, whose
        // OnBuffStarted trigger removes buff 4626 (mutating _cbuffsByHitType[MeleeBlock]).
        const uint sourceBuffId = 4626;
        const uint triggeredBuffId = 4629;
        const uint secondBuffId = 4630;

        var removeEffect = new MutatingEffect(target => target.Buffs.RemoveBuff(sourceBuffId));
        var sourceTemplate = new BuffTemplate { Id = sourceBuffId, Duration = 60_000, Kind = BuffKind.Good };
        var triggeredTemplate = new BuffTemplate { Id = triggeredBuffId, Duration = 5_000, Kind = BuffKind.Good };
        var secondTemplate = new BuffTemplate { Id = secondBuffId, Duration = 5_000, Kind = BuffKind.Good };

        var buffTriggers = new Dictionary<uint, List<BuffTriggerTemplate>>
        {
            [triggeredBuffId] =
            [
                new BuffTriggerTemplate
                {
                    Id = 1,
                    Kind = BuffEventTriggerKind.Started,
                    Effect = removeEffect
                }
            ]
        };

        var combatBuffsByReq = new Dictionary<uint, List<CombatBuffTemplate>>
        {
            [sourceBuffId] =
            [
                new CombatBuffTemplate
                {
                    Id = 36,
                    ReqBuffId = sourceBuffId,
                    BuffId = triggeredBuffId,
                    HitType = SkillHitType.MeleeBlock,
                    BuffToSource = false,
                    IsHealSpell = false
                },
                new CombatBuffTemplate
                {
                    Id = 37,
                    ReqBuffId = sourceBuffId,
                    BuffId = secondBuffId,
                    HitType = SkillHitType.MeleeBlock,
                    BuffToSource = false,
                    IsHealSpell = false
                }
            ]
        };

        InstallSkillManager(
            new Dictionary<uint, BuffTemplate>
            {
                [sourceBuffId] = sourceTemplate,
                [triggeredBuffId] = triggeredTemplate,
                [secondBuffId] = secondTemplate
            },
            combatBuffsByReq,
            buffTriggers);

        var attacker = new CharacterMock { Id = 1, ObjId = 101 };
        var defender = new CharacterMock { Id = 2, ObjId = 102 };
        defender.Buffs.AddBuff(new Buff(defender, defender, new SkillCasterUnit(defender.ObjId), sourceTemplate, null, DateTime.UtcNow));

        defender.CombatBuffs.TriggerCombatBuffs(attacker, defender, SkillHitType.MeleeBlock, false);

        await Assert.That(defender.Buffs.CheckBuff(sourceBuffId)).IsFalse();
        await Assert.That(defender.Buffs.CheckBuff(triggeredBuffId)).IsTrue();
        await Assert.That(defender.Buffs.CheckBuff(secondBuffId)).IsTrue();
    }

    [Test]
    public async Task TriggerCombatBuffs_ConcurrentAddRemoveAndTrigger_DoesNotThrow()
    {
        const uint reqBuffId = 9001;
        const uint grantedBuffId = 9002;
        var grantedTemplate = new BuffTemplate { Id = grantedBuffId, Duration = 5_000, Kind = BuffKind.Good };
        InstallSkillManager(
            new Dictionary<uint, BuffTemplate> { [grantedBuffId] = grantedTemplate },
            new Dictionary<uint, List<CombatBuffTemplate>>
            {
                [reqBuffId] =
                [
                    new CombatBuffTemplate
                    {
                        Id = 1,
                        ReqBuffId = reqBuffId,
                        BuffId = grantedBuffId,
                        HitType = SkillHitType.MeleeHit,
                        BuffToSource = false,
                        IsHealSpell = false
                    }
                ]
            });

        var attacker = new CharacterMock { Id = 1, ObjId = 201 };
        var defender = new CharacterMock { Id = 2, ObjId = 202 };

        var mutator = Task.Run(() =>
        {
            for (var i = 0; i < 400; i++)
            {
                defender.CombatBuffs.AddCombatBuffs(reqBuffId);
                defender.CombatBuffs.RemoveCombatBuff(reqBuffId);
            }
        });
        var trigger = Task.Run(() =>
        {
            for (var i = 0; i < 400; i++)
                defender.CombatBuffs.TriggerCombatBuffs(attacker, defender, SkillHitType.MeleeHit, false);
        });

        await Task.WhenAll(mutator, trigger);
    }

    private void InstallSkillManager(
        Dictionary<uint, BuffTemplate> buffTemplates,
        Dictionary<uint, List<CombatBuffTemplate>> combatBuffs,
        Dictionary<uint, List<BuffTriggerTemplate>> buffTriggers = null)
    {
        var skills = new SkillManager(null, null);
        typeof(SkillManager).GetField("_buffs", BindingFlags.Instance | BindingFlags.NonPublic)!
            .SetValue(skills, buffTemplates);
        typeof(SkillManager).GetField("_combatBuffs", BindingFlags.Instance | BindingFlags.NonPublic)!
            .SetValue(skills, combatBuffs);
        typeof(SkillManager).GetField("_buffTriggers", BindingFlags.Instance | BindingFlags.NonPublic)!
            .SetValue(skills, buffTriggers ?? []);
        typeof(SkillManager).GetField("_taggedBuffs", BindingFlags.Instance | BindingFlags.NonPublic)!
            .SetValue(skills, new Dictionary<uint, List<uint>>());
        typeof(SkillManager).GetField("_buffTags", BindingFlags.Instance | BindingFlags.NonPublic)!
            .SetValue(skills, new Dictionary<uint, List<uint>>());
        typeof(SkillManager).GetField("_skillModifiers", BindingFlags.Instance | BindingFlags.NonPublic)!
            .SetValue(skills, new Dictionary<uint, List<SkillModifier>>());
        var mateData = new AAEmu.Game.GameData.MateGameData();
        typeof(AAEmu.Game.GameData.MateGameData).GetField("_buffMountSkills", BindingFlags.Instance | BindingFlags.NonPublic)!
            .SetValue(mateData, new Dictionary<uint, HashSet<uint>>());
        var mateField = typeof(Singleton<AAEmu.Game.GameData.MateGameData>).GetField("s_instance", BindingFlags.Static | BindingFlags.NonPublic)!;
        var prevMate = mateField.GetValue(null);
        _restore.Add(() => mateField.SetValue(null, prevMate));
        mateField.SetValue(null, mateData);
        var buffData = new AAEmu.Game.GameData.BuffGameData();
        typeof(AAEmu.Game.GameData.BuffGameData).GetField("_buffModifiers", BindingFlags.Instance | BindingFlags.NonPublic)!
            .SetValue(buffData, new Dictionary<uint, List<BuffModifier>>());
        var buffField = typeof(Singleton<AAEmu.Game.GameData.BuffGameData>).GetField("s_instance", BindingFlags.Static | BindingFlags.NonPublic)!;
        var prevBuff = buffField.GetValue(null);
        _restore.Add(() => buffField.SetValue(null, prevBuff));
        buffField.SetValue(null, buffData);
        var effectTasks = new EffectTaskManager(Mock.Of<ITaskManager>().Object);
        var effectTaskField = typeof(Singleton<EffectTaskManager>).GetField("s_instance", BindingFlags.Static | BindingFlags.NonPublic)!;
        var prevEffectTasks = effectTaskField.GetValue(null);
        _restore.Add(() => effectTaskField.SetValue(null, prevEffectTasks));
        effectTaskField.SetValue(null, effectTasks);
        var field = typeof(Singleton<SkillManager>).GetField("s_instance", BindingFlags.Static | BindingFlags.NonPublic)!;
        var previous = field.GetValue(null);
        _restore.Add(() => field.SetValue(null, previous));
        field.SetValue(null, skills);
    }

    private sealed class MutatingEffect(Action<BaseUnit> onApply) : EffectTemplate
    {
        public override bool OnActionTime => false;

        public override void Apply(BaseUnit caster, SkillCaster casterObj, BaseUnit target, SkillCastTarget targetObj,
            CastAction castObj, EffectSource source, SkillObject skillObject, DateTime time, CompressedGamePackets packetBuilder = null)
        {
            onApply(target);
        }
    }
}
