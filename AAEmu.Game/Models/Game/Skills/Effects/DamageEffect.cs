using AAEmu.Commons.Utils;
using AAEmu.Game.Core.Managers;
using AAEmu.Game.Core.Packets;
using AAEmu.Game.Core.Packets.G2C;
using AAEmu.Game.Models.Game.Char;
using AAEmu.Game.Models.Game.Faction;
using AAEmu.Game.Models.Game.Formulas;
using AAEmu.Game.Models.Game.Housing;
using AAEmu.Game.Models.Game.Items.Templates;
using AAEmu.Game.Models.Game.NPChar;
using AAEmu.Game.Models.Game.Skills.Static;
using AAEmu.Game.Models.Game.Skills.Templates;
using AAEmu.Game.Models.Game.Units;
using AAEmu.Game.Models.Game.World.Zones;

namespace AAEmu.Game.Models.Game.Skills.Effects;

public class DamageEffect : EffectTemplate
{
    public DamageType DamageType { get; set; }
    public int FixedMin { get; set; }
    public int FixedMax { get; set; }
    public float Multiplier { get; set; }
    public bool UseMainhandWeapon { get; set; }
    public bool UseOffhandWeapon { get; set; }
    public bool UseRangedWeapon { get; set; }
    public int CriticalBonus { get; set; }
    public uint TargetBuffTagId { get; set; }
    public int TargetBuffBonus { get; set; }
    public bool UseFixedDamage { get; set; }
    public bool UseLevelDamage { get; set; }
    public float LevelMd { get; set; }
    public int LevelVaStart { get; set; }
    public int LevelVaEnd { get; set; }
    public float TargetBuffBonusMul { get; set; }
    public bool UseChargedBuff { get; set; }
    public uint ChargedBuffId { get; set; }
    public float ChargedMul { get; set; }
    public float AggroMultiplier { get; set; }
    public int HealthStealRatio { get; set; }
    public int ManaStealRatio { get; set; }
    public float DpsMultiplier { get; set; }
    public int WeaponSlotId { get; set; }
    public bool CheckCrime { get; set; }
    public uint HitAnimTimingId { get; set; }
    public bool UseTargetChargedBuff { get; set; }
    public uint TargetChargedBuffId { get; set; }
    public float TargetChargedMul { get; set; }
    public float DpsIncMultiplier { get; set; }
    public bool EngageCombat { get; set; } = true;
    public bool Synergy { get; set; }
    public uint ActabilityGroupId { get; set; }
    public int ActabilityStep { get; set; }
    public float ActabilityMul { get; set; }
    public float ActabilityAdd { get; set; }
    public float ChargedLevelMul { get; set; }
    public bool AdjustDamageByHeight { get; set; }
    public bool UsePercentDamage { get; set; }
    public int PercentMin { get; set; }
    public int PercentMax { get; set; }
    public bool UseCurrentHealth { get; set; }
    public int TargetHealthMin { get; set; }
    public int TargetHealthMax { get; set; }
    public float TargetHealthMul { get; set; }
    public int TargetHealthAdd { get; set; }
    public bool FireProc { get; set; }
    public List<BonusTemplate> Bonuses { get; set; } = [];

    public override bool OnActionTime => false;

    public override void Apply(BaseUnit caster, SkillCaster casterObj, BaseUnit target, SkillCastTarget targetObj,
        CastAction castObj, EffectSource source, SkillObject skillObject, DateTime time,
        CompressedGamePackets packetBuilder = null)
    {
        var trg = target as Unit;
        if (trg == null || trg.Hp <= 0)
        {
            return;
        }

        // Null check here as for some reason, in rare occasions we get null as the caster here
        if (caster == null)
        {
            Logger.Warn($"No caster defined for DamageEffect {Id}, with targetObjId {target.ObjId} ({target})");
            return;
        }

        var houseDecay = false;
        if (trg is House house && ReferenceEquals(caster, house) && castObj is CastBuff tick &&
            ReferenceEquals(tick.Buff.Owner, house) && ReferenceEquals(tick.Buff.Caster, house) &&
            ReferenceEquals(tick.Buff.Template, source?.Buff) &&
            (tick.Buff.Template.Id, Id) is ((uint)BuffConstants.BurningHouse, 106) or ((uint)BuffConstants.RemovalDebuff, 1876))
        {
            if (!house.DemolitionReturnsCommitted || house.OwnerId != 0 || house.AccountId != 0)
                return;
            houseDecay = true;
        }

        using var duelEffect = DuelManager.Instance.EnterEffect(caster, target, source);
        if (!duelEffect.Allowed)
            return;

        if (PeaceProtection.PreventsAttack(caster, target))
            return;

        if (Bonuses != null)
        {
            foreach (var bonus in Bonuses)
            {
                caster.AddBonus(uint.MaxValue, new Bonus { Template = bonus, Value = bonus.Value });
            }
        }

        var provenance = ClassifyProvenance(castObj, source);
        TriggerAttackRemovals(caster, trg, provenance);

        if (target.Buffs.CheckDamageImmune(DamageType))
        {
            target.BroadcastPacket(new SCUnitDamagedPacket(castObj, casterObj, caster.ObjId, target.ObjId, 1, 0)
            {
                HitType = SkillHitType.Immune
            }, false);
            return;
        }

        var periodicDamage = source.Buff?.TickEffects.Count > 0;
        // Full immunity already returned. A zero amount now finds only matching thresholds.
        var deferPeriodicRemovals = periodicDamage && target.Buffs.CheckDamageImmune(DamageType, 0);

        var weapon = ((Unit)caster).Equipment.GetItemBySlot(WeaponSlotId);
        var holdable = (WeaponTemplate)weapon?.Template;

        var hitType = SkillHitType.Invalid;
        if ((source?.Skill?.HitTypes.TryGetValue(trg.ObjId, out hitType) ?? false)
            && (source?.Skill.SkillMissed(trg.ObjId) ?? false))
        {
            var missPacket = new SCUnitDamagedPacket(castObj, casterObj, caster.ObjId, target.ObjId, 0, 0)
            {
                HoldableId = (byte)(holdable?.HoldableTemplate?.Id ?? 0),
                HitType = hitType
            };
            // TODO: Gotta figure out how to tell if it should be applied on getting hit, or on hitting
            trg.CombatBuffs.TriggerCombatBuffs(caster, trg, hitType, false);
            caster.CombatBuffs.TriggerCombatBuffs(caster, trg, hitType, false);
            caster.BroadcastPacket(missPacket, true);
            return;
        }

        var flexibility = trg.Flexibility;
        var flexibilityRateMod = flexibility > 0
            ? CombatFormulas.GetCriticalChanceReduction(flexibility, trg.Facets)
            : 0f;
        switch (DamageType)
        {
            case DamageType.Melee:
                if (Random.Shared.Next(0f, 100f) < Math.Clamp(((Unit)caster).MeleeCritical - flexibilityRateMod, 0f, 100f))
                    hitType = SkillHitType.MeleeCritical;
                else
                    hitType = SkillHitType.MeleeHit;
                break;
            case DamageType.Magic:
                if (Random.Shared.Next(0f, 100f) < Math.Clamp(((Unit)caster).SpellCritical - flexibilityRateMod, 0f, 100f))
                    hitType = SkillHitType.SpellCritical;
                else
                    hitType = SkillHitType.SpellHit;
                break;
            case DamageType.Ranged:
                if (Random.Shared.Next(0f, 100f) < Math.Clamp(((Unit)caster).RangedCritical - flexibilityRateMod, 0f, 100f))
                    hitType = SkillHitType.RangedCritical;
                else
                    hitType = SkillHitType.RangedHit;
                break;
            case DamageType.Siege:
                hitType = SkillHitType.RangedHit;//No siege type?
                break;
            default:
                hitType = SkillHitType.Invalid;
                break;
        }

        var min = 0.0f;
        var max = 0.0f;

        // Used for NPCs, I think
        var levelMin = 0.0f;
        var levelMax = 0.0f;
        if (UseLevelDamage)
        {
            var lvlMd = ((Unit)caster).LevelDps * LevelMd;
            // Hack null-check on skill
            var levelModifier = source.GetLevelModifier(LevelVaStart, LevelVaEnd);

            levelMin += lvlMd - levelModifier * lvlMd + 0.5f;
            levelMax += (levelModifier + 1) * lvlMd + 0.5f;
        }

        // Stats/Weapon DPS
        var dpsInc = 0;
        switch (DamageType)
        {
            case DamageType.Melee:
                dpsInc = ((Unit)caster).DpsInc;
                break;
            case DamageType.Magic:
                dpsInc = ((Unit)caster).MDps + ((Unit)caster).MDpsInc;
                break;
            case DamageType.Ranged:
                dpsInc = ((Unit)caster).RangedDpsInc;
                break;
        }

        max += dpsInc * 0.001f * DpsIncMultiplier;
        var weaponDamage = 0.0f;

        if (UseMainhandWeapon)
            weaponDamage = ((Unit)caster).Dps * 0.001f; // TODO : Use only weapon value!
        if (UseOffhandWeapon)
            weaponDamage = ((Unit)caster).OffhandDps * 0.001f + weaponDamage;
        if (UseRangedWeapon)
            weaponDamage = ((Unit)caster).RangedDps * 0.001f + weaponDamage; // TODO : Use only weapon value!

        max = DpsMultiplier * weaponDamage + max;

        var minCastBonus = 1000f;
        // Hack null-check on skill
        var castTimeMod = source.Skill?.Template.CastingTime ?? 0; // This mod depends on casting_inc too!
        if (castTimeMod <= 1000)
            minCastBonus = min > 0 ? min : minCastBonus;
        else
            minCastBonus = castTimeMod;

        var variableDamage = max * minCastBonus * 0.001f;
        // TODO : Handle NPC
        if (WeaponSlotId < 0)
        {
            min = variableDamage + levelMin;
            max = variableDamage + levelMax;
        }
        else
        {
            if (weapon != null)
            {
                var scaledDamage = holdable.HoldableTemplate.DamageScale * variableDamage * 0.01f;
                min = levelMin + (variableDamage - scaledDamage);
                max = levelMax + (variableDamage + scaledDamage);
            }
        }

        min *= Multiplier;
        max *= Multiplier;

        var damageMultiplier = DamageType switch
        {
            DamageType.Melee => ((Unit)caster).MeleeDamageMul,
            DamageType.Magic => ((Unit)caster).SpellDamageMul,
            DamageType.Ranged => ((Unit)caster).RangedDamageMul,
            DamageType.Siege => 1.0f, // TODO
            _ => 1f
        };

        min = MathF.Floor(min * damageMultiplier);
        max = MathF.Ceiling(max * damageMultiplier);

        if (source.Skill != null)
        {
            min = (float)caster.SkillModifiersCache.ApplyModifiers(source.Skill, SkillAttribute.Damage, min);
            max = (float)caster.SkillModifiersCache.ApplyModifiers(source.Skill, SkillAttribute.Damage, max);
        }

        if (periodicDamage)
        {
            if (source.Buff.Duration != 0)
            {
                min = (float)(min * (source.Buff.Tick / source.Buff.Duration));
                max = (float)(max * (source.Buff.Tick / source.Buff.Duration));
            }
            if (!deferPeriodicRemovals)
                RemovePeriodicDamageBuffs(caster, trg);
        }

        if (UseChargedBuff && source.Skill != null)
        {
            var effect = caster.Buffs.GetEffectFromBuffId(ChargedBuffId);
            var charges = effect?.Charge ?? 0;

            min += charges * (ChargedMul + source.Skill.Level * ChargedLevelMul);
            max += charges * (ChargedMul + source.Skill.Level * ChargedLevelMul);
            effect?.Exit();
        }

        if (UseTargetChargedBuff && source.Skill != null)
        {
            var effect = target.Buffs.GetEffectFromBuffId(ChargedBuffId);
            var charges = effect?.Charge ?? 0;

            min += charges * (ChargedMul + source.Skill.Level * ChargedLevelMul);
            max += charges * (ChargedMul + source.Skill.Level * ChargedLevelMul);
            effect?.Exit();
        }

        if (UseFixedDamage)
        {
            min = FixedMin;
            max = FixedMax;
        }

        var finalDamage = Random.Shared.Next(min, max);

        // Buff tag increase (Hellspear's impale combo, for ex)
        if (TargetBuffTagId > 0 && target.Buffs.CheckBuffTag(TargetBuffTagId))
        {
            // TODO TargetBuffBonus ? (used in 3 DamageEffects)
            finalDamage *= TargetBuffBonusMul;
        }

        // Toughness reduction (PVP Only)
        if (caster is Character && trg is Character)
            finalDamage *= 1 - trg.BattleResist / (8000f + trg.BattleResist);

        // Do Critical Dmgs
        var criticalBonusReduction = CombatFormulas.GetCriticalBonusReduction(flexibility);
        switch (hitType)
        {
            case SkillHitType.MeleeCritical:
                finalDamage *= 1 + Math.Max(0f, ((Unit)caster).MeleeCriticalBonus - criticalBonusReduction) / 100f;
                break;
            case SkillHitType.RangedCritical:
                finalDamage *= 1 + Math.Max(0f, ((Unit)caster).RangedCriticalBonus - criticalBonusReduction) / 100f;
                break;
            case SkillHitType.SpellCritical:
                finalDamage *= 1 + Math.Max(0f, ((Unit)caster).SpellCriticalBonus - criticalBonusReduction) / 100f;
                break;
            default:
                break;
        }

        finalDamage *= CombatFormulas.GetDamageMultiplier((Unit)caster, trg, DamageType, AdjustDamageByHeight);

        // Reduction
        var reductionMul = 1.0f;

        if (target is Unit targetUnit)
        {
            float armor;
            switch (DamageType)
            {
                case DamageType.Melee:
                    armor = Math.Max(0f, targetUnit.Armor - ((Unit)caster).DefensePenetration);
                    reductionMul = 1.0f - armor / (armor + 5300.0f);
                    finalDamage = finalDamage * targetUnit.IncomingMeleeDamageMul;
                    break;
                case DamageType.Ranged:
                    armor = Math.Max(0f, targetUnit.Armor - ((Unit)caster).DefensePenetration);
                    reductionMul = 1.0f - armor / (armor + 5300.0f);
                    finalDamage = finalDamage * targetUnit.IncomingRangedDamageMul;
                    break;
                case DamageType.Magic:
                    armor = Math.Max(0f, targetUnit.MagicResistance - ((Unit)caster).MagicPenetration);
                    reductionMul = 1.0f - armor / (armor + 5300.0f);
                    finalDamage = finalDamage * targetUnit.IncomingSpellDamageMul;
                    break;
                default:
                    finalDamage = finalDamage * targetUnit.IncomingDamageMul;
                    break;
            }
        }
        finalDamage *= source.AoeDamageMultiplier;
        var value = (int)(finalDamage * reductionMul);
        var absorbed = (int)(finalDamage * (1.0f - reductionMul));
        var healthStolen = (int)(value * (HealthStealRatio / 100.0f));
        var manaStolen = (int)(value * (ManaStealRatio / 100.0f));

        // The test vehicle and a settled, abandoned house take damage from their own authored buffs.
        var testDrive = castObj is CastBuff { Buff.Template.Id: 6151 };
        if (!houseDecay && !testDrive && !caster.CanAttack(trg))
            return;

        if (target.Buffs.CheckDamageImmune(DamageType, value))
        {
            if (Bonuses != null)
                ((Unit)caster).Bonuses[uint.MaxValue] = [];
            target.BroadcastPacket(new SCUnitDamagedPacket(castObj, casterObj, caster.ObjId, target.ObjId, 0, 0)
            {
                HitType = SkillHitType.Immune
            }, false);
            return;
        }

        // Only conditional immunity delays these removals; ordinary DOT keeps its old calculation order.
        if (deferPeriodicRemovals)
            RemovePeriodicDamageBuffs(caster, trg);

        // TODO: Set proper kill reason
        var hpBeforeDamage = trg.Hp;
        var vehicleOperator = caster is Slave && ReferenceEquals(source.Skill?.OriginalCaster, caster)
            ? source.Skill.VehicleOperator
            : null;
        var damageToHealth = 0;
        if (trg is Npc damagedNpc && caster is Unit attackerUnit)
            damageToHealth = damagedNpc.ApplySkillDamage(attackerUnit, value, vehicleOperator);
        else
            trg.ReduceCurrentHp(caster, value);
        ((Unit)caster).SummarizeDamage += value;

        if (healthStolen > 0 || manaStolen > 0)
        {
            ((Unit)caster).Hp = Math.Min(((Unit)caster).MaxHp, ((Unit)caster).Hp + healthStolen);
            ((Unit)caster).Mp = Math.Min(((Unit)caster).MaxMp, ((Unit)caster).Mp + manaStolen);
            caster.BroadcastPacket(new SCUnitPointsPacket(caster.ObjId, ((Unit)caster).Hp, ((Unit)caster).Mp), true);
        }

        if (Bonuses != null)
        {
            ((Unit)caster).Bonuses[uint.MaxValue] = [];
        }

        var trgCharacter = trg as Character;
        var attacker = caster as Unit;
        
        if (CheckCrime && !houseDecay && caster.GetRelationStateTo(trg) == RelationState.Friendly)
        {
            // Set Purple state
            if (!trg.Buffs.CheckBuff((uint)BuffConstants.Retribution))
            {
                ((Unit)caster).SetCriminalState(true, trg);
            }

            // Mark the owner of this unit as being assaulted
            var targetOwner = trg.GetOwnerCharacter();
            var sourceOwner = caster.GetOwnerCharacter();
            if (targetOwner != null && sourceOwner != null)
            {
                // If both players haven't interacted with each other yet, then generate evidence for the initiator 
                if ((!sourceOwner.AssaultedBy.Contains(targetOwner.Id)) && (!targetOwner.AssaultedBy.Contains(sourceOwner.Id)))
                {
                    // Update assault list
                    targetOwner.AssaultedBy.Add(sourceOwner.Id);
                    sourceOwner.AssaultOn.Add(targetOwner.Id);
                    // Generate evidence
                    _ = CrimeManager.Instance.GenerateEvidenceFromDamage(caster, trg);
                }
            }
        }

        // set for all combatants, for RegenTick
        if (trg.Hp <= 0)
            trg.IsInBattle = false;
        else if (EngageCombat)
            trg.RecordCombatActivity(duelEffect.IsDuelEffect);

        if (trgCharacter != null && EngageCombat)
        {
            trgCharacter.SetHostileActivity(caster);
            if (value > 0 && caster is Character aggressor && !duelEffect.IsDuelEffect)
                NpcAggroLink.RequestGuardHelp(trgCharacter, aggressor);
        }

        if (EngageCombat && attacker != null && (trg.Hp > 0 || attacker.IsInBattle))
            attacker.RecordCombatActivity(duelEffect.IsDuelEffect);

        if (value > 0 && attacker != null)
            UnitProcs.OnDamage(attacker, trg, DamageType,
                hitType is SkillHitType.MeleeCritical or SkillHitType.SpellCritical or SkillHitType.RangedCritical,
                hpBeforeDamage > 0 && trg.Hp <= 0, FireProc, source.IsItemProc);

        // TODO: Gotta figure out how to tell if it should be applied on getting hit, or on hitting
        caster.CombatBuffs.TriggerCombatBuffs((Unit)caster, target as Unit, hitType, false);
        target.CombatBuffs.TriggerCombatBuffs((Unit)caster, target as Unit, hitType, false);
        var packet = new SCUnitDamagedPacket(castObj, casterObj, caster.ObjId, target.ObjId, value, absorbed)
        {
            HoldableId = (byte)(holdable?.HoldableTemplate?.Id ?? 0),
            HitType = hitType
        };

        if (packetBuilder != null && !duelEffect.WillCompleteDuel)
            packetBuilder.AddPacket(packet);
        else
            trg.BroadcastPacket(packet, true);

        if (trg is Npc npc)
        {
            if (EngageCombat)
                trg.SendPacketToPlayers([trg, caster], new SCAiAggroPacket(trg.ObjId, 1, caster.ObjId, ((Unit)caster).SummarizeDamage, 0, 0));
            npc.OnDamageReceived((Unit)caster, value, damageToHealth, vehicleOperator, EngageCombat);
        }

        //Invoke even if damage is 0
        ((Unit)caster).Events.OnAttack(this, new OnAttackArgs
        {
            Attacker = (Unit)caster
        });
        trg.Events.OnAttacked(this, new OnAttackedArgs { });

        if (value > 0)
        {
            ((Unit)caster).Events.OnDamage(this, new OnDamageArgs
            {
                Attacker = (Unit)caster,
                Amount = value
            });
            if (!periodicDamage)
                TriggerCasterDamageRemovals(caster, provenance);
            trg.Events.OnDamaged(this, new OnDamagedArgs
            {
                Attacker = (Unit)caster,
                Amount = value
            });

            switch (DamageType)
            {
                case DamageType.Melee:
                    trg.Events.OnDamagedMelee(this, new OnDamagedArgs
                    {
                        Attacker = (Unit)caster,
                        Amount = value
                    });
                    break;
                case DamageType.Ranged:
                    trg.Events.OnDamagedRanged(this, new OnDamagedArgs
                    {
                        Attacker = (Unit)caster,
                        Amount = value
                    });
                    break;
                case DamageType.Magic:
                    trg.Events.OnDamagedSpell(this, new OnDamagedArgs
                    {
                        Attacker = (Unit)caster,
                        Amount = value
                    });
                    break;
                case DamageType.Siege:
                    trg.Events.OnDamagedSiege(this, new OnDamagedArgs
                    {
                        Attacker = (Unit)caster,
                        Amount = value
                    });
                    break;
            }

            if (!periodicDamage)
                TriggerTargetDamageRemovals(trg, provenance);
        }

        // Handle weapon durability
        if (caster is Character player)
        {
            var durabilityLossTarget = DurabilityLossTargets.AllWeapons;
            if (UseMainhandWeapon)
                durabilityLossTarget = DurabilityLossTargets.PrimaryWeapon;
            if (UseOffhandWeapon)
                durabilityLossTarget = DurabilityLossTargets.SecondaryWeapon;
            if (UseRangedWeapon)
                durabilityLossTarget = DurabilityLossTargets.RangedWeapon;
            
            var durabilityRate = trg is Character ?
                AppConfiguration.Instance.World.PvPDurabilityLossRate :
                AppConfiguration.Instance.World.PvEDurabilityLossRate;

            if (durabilityRate > 0f)
            {
                durabilityRate *= ItemManager.Instance.GetDurabilityDecrementChance();
                // Take durability damage
                player.ApplyDurabilityLossToEquipment(1, durabilityLossTarget, durabilityRate);
            }
        }
    }

    private enum DamageProvenance
    {
        Direct,
        BuffTrigger,
        SpellDot,
        EtcDot
    }

    private DamageProvenance ClassifyProvenance(CastAction castObj, EffectSource source)
    {
        // Generic buff triggers keep the original skill in EffectSource while carrying CastBuff;
        // damaged buff triggers set IsTrigger = true. Periodic ticks set source.Buff.
        if (source?.IsTrigger == true || (castObj is CastBuff && source?.Buff == null))
            return DamageProvenance.BuffTrigger;
        if (source?.Buff != null)
            return DamageType == DamageType.Magic ? DamageProvenance.SpellDot : DamageProvenance.EtcDot;
        return DamageProvenance.Direct;
    }

    private static void TriggerAttackRemovals(BaseUnit caster, Unit target, DamageProvenance provenance)
    {
        var (attack, attacked) = provenance switch
        {
            DamageProvenance.BuffTrigger => (Buffs.BuffRemoveOn.AttackBuffTrigger, Buffs.BuffRemoveOn.AttackedBuffTrigger),
            DamageProvenance.SpellDot => (Buffs.BuffRemoveOn.AttackSpellDot, Buffs.BuffRemoveOn.AttackedSpellDot),
            DamageProvenance.EtcDot => (Buffs.BuffRemoveOn.AttackEtcDot, Buffs.BuffRemoveOn.AttackedEtcDot),
            _ => (Buffs.BuffRemoveOn.AttackEtc, Buffs.BuffRemoveOn.AttackedEtc)
        };
        target.Buffs.TriggerRemoveOn(attacked);
        caster.Buffs.TriggerRemoveOn(attack);
    }

    private static void TriggerCasterDamageRemovals(BaseUnit caster, DamageProvenance provenance)
    {
        var reason = provenance switch
        {
            DamageProvenance.BuffTrigger => Buffs.BuffRemoveOn.DamageBuffTrigger,
            DamageProvenance.SpellDot => Buffs.BuffRemoveOn.DamageSpellDot,
            DamageProvenance.EtcDot => Buffs.BuffRemoveOn.DamageEtcDot,
            _ => Buffs.BuffRemoveOn.DamageEtc
        };
        caster.Buffs.TriggerRemoveOn(reason);
    }

    private static void TriggerTargetDamageRemovals(Unit target, DamageProvenance provenance)
    {
        var reason = provenance switch
        {
            DamageProvenance.BuffTrigger => Buffs.BuffRemoveOn.DamagedBuffTrigger,
            DamageProvenance.SpellDot => Buffs.BuffRemoveOn.DamagedSpellDot,
            DamageProvenance.EtcDot => Buffs.BuffRemoveOn.DamagedEtcDot,
            _ => Buffs.BuffRemoveOn.DamagedEtc
        };
        target.Buffs.TriggerRemoveOn(reason);
    }

    private void RemovePeriodicDamageBuffs(BaseUnit caster, Unit target)
    {
        if (DamageType == DamageType.Magic)
        {
            caster.Buffs.TriggerRemoveOn(Buffs.BuffRemoveOn.DamageSpellDot);
            target.Buffs.TriggerRemoveOn(Buffs.BuffRemoveOn.DamagedSpellDot);
        }
        else
        {
            caster.Buffs.TriggerRemoveOn(Buffs.BuffRemoveOn.DamageEtcDot);
            target.Buffs.TriggerRemoveOn(Buffs.BuffRemoveOn.DamagedEtcDot);
        }
    }
}
