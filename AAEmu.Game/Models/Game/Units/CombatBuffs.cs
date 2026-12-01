using AAEmu.Game.Core.Managers;
using AAEmu.Game.Models.Game.Skills;
using AAEmu.Game.Models.Game.Skills.Buffs;
using NLog;

namespace AAEmu.Game.Models.Game.Units;

public class CombatBuffs(BaseUnit owner)
{
    private static Logger Logger { get; } = LogManager.GetCurrentClassLogger();
    private readonly object _lock = new();
    private readonly Dictionary<SkillHitType, List<CombatBuffTemplate>> _cbuffsByHitType = [];

    public void AddCombatBuffs(uint buffId)
    {
        var buffsToAdd = SkillManager.Instance.GetCombatBuffs(buffId);
        if (buffsToAdd.Count == 0)
            return;

        lock (_lock)
        {
            foreach (var buffToAdd in buffsToAdd)
            {
                if (!_cbuffsByHitType.TryGetValue(buffToAdd.HitType, out var list))
                {
                    list = [];
                    _cbuffsByHitType.Add(buffToAdd.HitType, list);
                }
                list.Add(buffToAdd);
            }
        }
    }

    public void RemoveCombatBuff(uint buffId)
    {
        var buffsToRemove = SkillManager.Instance.GetCombatBuffs(buffId);
        if (buffsToRemove.Count == 0)
            return;

        lock (_lock)
        {
            foreach (var buffToRemove in buffsToRemove)
            {
                if (_cbuffsByHitType.TryGetValue(buffToRemove.HitType, out var value))
                {
                    value.Remove(buffToRemove);
                    if (value.Count == 0)
                        _cbuffsByHitType.Remove(buffToRemove.HitType);
                }
            }
        }
    }

    public void TriggerCombatBuffs(BaseUnit attacker, BaseUnit receiver, SkillHitType type, bool isHeal)
    {
        if (owner is not Unit unit)
            return;

        CombatBuffTemplate[] snapshot;
        lock (_lock)
        {
            if (!_cbuffsByHitType.TryGetValue(type, out var buffs) || buffs.Count == 0)
                return;
            snapshot = [.. buffs];
        }

        // Iterate outside _lock: AddBuff can re-enter AddCombatBuffs/RemoveCombatBuff
        // while holding Buffs._lock (e.g., buff 4626 triggering 4629 which removes 4626).
        foreach (var cb in snapshot)
        {
            // // var caster = unit;
            // // var target = attacker;
            // // if (cb.BuffFromSource)
            // //     caster = attacker;
            // // if (cb.BuffToSource)
            // //     target = unit;
            //
            // // TODO: Gotta figure out how to tell if it should be applied on getting hit, or on hitting
            // var source = (Unit)_owner;
            // var target = (Unit)_owner;
            // if (IsDefendedAttack)
            // {
            //    if (cb.BuffToSource)
            //        target = attacker;
            //    if (cb.BuffFromSource)
            //        source = attacker;
            // }
            // else
            // {
            //     if (cb.BuffToSource)
            //         target = (Unit)_owner;
            //     if (cb.BuffFromSource)
            //         source = (Unit)_owner;
            // }

            if (cb.IsHealSpell != isHeal)
                continue;

            // If BTS and we're not attacking, doesn't apply
            if (cb.BuffToSource && owner != attacker)
                continue;
            // If not BTS and we're attacking, doesn't apply
            if (!cb.BuffToSource && owner == attacker)
                continue;

            var target = unit;
            var source = unit;

            Logger.Warn("[{0}, Req:{1}] BTS: {2} BFS: {3} HT: {4}", cb.BuffId, cb.ReqBuffId, cb.BuffToSource, cb.BuffFromSource, cb.HitType);

            var buffTempl = SkillManager.Instance.GetBuffTemplate(cb.BuffId);
            if (buffTempl == null)
                continue;
            //if (cb.BuffToSource)
            if (!owner.Buffs.CheckBuffImmune(cb.BuffId))
                owner.Buffs.AddBuff(new Buff(target, source, new SkillCasterUnit(source.ObjId), buffTempl, null, DateTime.UtcNow));
        }
    }
}
