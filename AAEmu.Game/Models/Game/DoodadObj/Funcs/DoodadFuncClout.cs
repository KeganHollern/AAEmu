using AAEmu.Game.Core.Managers;
using AAEmu.Game.Core.Managers.World;
using AAEmu.Game.Models.Game.Char;
using AAEmu.Game.Models.Game.DoodadObj.Templates;
using AAEmu.Game.Models.Game.NPChar;
using AAEmu.Game.Models.Game.Skills;
using AAEmu.Game.Models.Game.Skills.Effects;
using AAEmu.Game.Models.Game.Skills.Static;
using AAEmu.Game.Models.Game.Skills.Templates;
using AAEmu.Game.Models.Game.Units;
using AAEmu.Game.Models.Game.World;
using AAEmu.Game.Models.Tasks.Doodads;

namespace AAEmu.Game.Models.Game.DoodadObj.Funcs;

public class DoodadFuncClout : DoodadPhaseFuncTemplate
{
    // doodad_phase_funcs
    public int Duration { get; set; }
    public int Tick { get; set; }
    public SkillTargetRelation TargetRelation { get; set; }
    public uint BuffId { get; set; }
    public uint ProjectileId { get; set; }
    public bool ShowToFriendlyOnly { get; set; }
    public int NextPhase { get; set; }
    public uint AoeShapeId { get; set; }
    public uint TargetBuffTagId { get; set; }
    public uint TargetNoBuffTagId { get; set; }
    public bool UseOriginSource { get; set; }
    public List<uint> Effects { get; set; }

    public override bool Use(BaseUnit caster, Doodad owner)
    {
        if (SkillLaborBatch.Current is { } batch)
        {
            batch.AfterCommit(() => Use(caster, owner));
            return false;
        }
        if (caster is Character)
            Logger.Debug("DoodadFuncClout : Duration {0}, Tick {1}, TargetRelationId {2}, BuffId {3}, ProjectileId {4}, ShowToFriendlyOnly {5}, NextPhase {6}, AoeShapeId {7}, TargetBuffTagId {8}, TargetNoBuffTagId {9}, UseOriginSource {10}", Duration, Tick, TargetRelation, BuffId, ProjectileId, ShowToFriendlyOnly, NextPhase, AoeShapeId, TargetBuffTagId, TargetNoBuffTagId, UseOriginSource);
        else
            Logger.Trace("DoodadFuncClout : Duration {0}, Tick {1}, TargetRelationId {2}, BuffId {3}, ProjectileId {4}, ShowToFriendlyOnly {5}, NextPhase {6}, AoeShapeId {7}, TargetBuffTagId {8}, TargetNoBuffTagId {9}, UseOriginSource {10}", Duration, Tick, TargetRelation, BuffId, ProjectileId, ShowToFriendlyOnly, NextPhase, AoeShapeId, TargetBuffTagId, TargetNoBuffTagId, UseOriginSource);

        var areaTrigger = new AreaTrigger { Shape = WorldManager.Instance.GetAreaShapeById(AoeShapeId) };

        // Gust and Squall each expire their own temporary doodad. The original player remains the caster.
        var windPhase = (owner.TemplateId, owner.FuncGroupId, Id) is (679, 456, 26) or (1203, 1817, 105);
        if (UseOriginSource && !windPhase)
        {
            // будем проверять на дистанции 4 м от персонажа
            var doodads = WorldManager.GetAround<Doodad>(caster, 4f);
            foreach (var d in doodads)
            {
                areaTrigger.Owner = d; // нам главное, чтобы рядом был doodad от которого будет искаться на кого наложить бафф
                break;
            }
            areaTrigger.Owner ??= owner;
        }
        else
        {
            areaTrigger.Owner = owner;
        }

        areaTrigger.Caster = caster is Character || (caster is Npc && owner.OwnerObjId == caster.ObjId) ? caster : owner;

        areaTrigger.InsideBuffTemplate = SkillManager.Instance.GetBuffTemplate(BuffId);
        areaTrigger.TargetRelation = TargetRelation;
        areaTrigger.TargetBuffTagId = TargetBuffTagId;
        areaTrigger.TargetNoBuffTagId = TargetNoBuffTagId;
        areaTrigger.TickRate = Tick;
        areaTrigger.IsGroundGust = windPhase && Id == 26 && UseOriginSource && BuffId == 0 &&
            caster is Character && caster.ObjId == owner.OwnerObjId;

        var resolvedEffects = Effects
            .Select(eid => SkillManager.Instance.GetEffectTemplate(eid))
            .Where(effect => effect != null)
            .ToList();
        if (areaTrigger.InsideBuffTemplate == null && !areaTrigger.IsGroundGust)
        {
            // Clouts without an inside buff deliver their full effect payload for placed
            // environmental hazards or unit-owned clouts whose owning unit is the caster with a
            // sided Friendly/Hostile relation and faction. Other unit-owned / lost-source clouts
            // only deliver beneficial buffs so an Any-relation hazard cannot hit allies.
            var usesOwnerRelation = owner.OwnerObjId != 0 &&
                areaTrigger.Caster.ObjId == owner.OwnerObjId &&
                TargetRelation is SkillTargetRelation.Friendly or SkillTargetRelation.Hostile &&
                areaTrigger.Caster.Faction != null;
            var lostUnitSource = caster is Unit && areaTrigger.Caster.ObjId != caster.ObjId;
            if ((owner.OwnerObjId != 0 && !usesOwnerRelation) || lostUnitSource)
            {
                resolvedEffects = resolvedEffects
                    .Where(effect => effect is BuffEffect { Buff.Kind: BuffKind.Good })
                    .ToList();
            }
        }
        var effectKey = areaTrigger.InsideBuffTemplate?.BuffId ?? 0u;
        areaTrigger.EffectsPerBuff = new Dictionary<uint, List<EffectTemplate>> { { effectKey, resolvedEffects } };

        AreaTriggerManager.Instance.AddAreaTrigger(areaTrigger);

        if (Duration > 0)
        {
            // TODO : Add a proper delay in here
            // Отменяем текущую задачу, если она существует
            // Cancel the current task if it exists
            if (owner.FuncTask != null)
            {
                try
                {
                    TaskManager.Instance.Cancel(owner.FuncTask);
                }
                catch (Exception ex)
                {
                    Logger.Error("Failed to cancel existing FuncTask: {0}", ex.Message);
                }
            }

            // Создаем и назначаем новую задачу
            // Create and assign a new task
            owner.FuncTask = new DoodadFuncCloutTask(areaTrigger.Caster, areaTrigger.Owner, 0, NextPhase, areaTrigger, owner);
            TaskManager.Instance.Schedule(owner.FuncTask, TimeSpan.FromMilliseconds(Duration));
        }
        //owner.OverridePhase = NextPhase; // Since phases trigger all at once let the doodad know its okay to stop here if the roll succeeded

        return false;
    }
}
