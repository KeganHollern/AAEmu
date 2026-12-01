using AAEmu.Game.Core.Managers.UnitManagers;
using AAEmu.Game.Core.Managers.World;
using AAEmu.Game.Models.Game.DoodadObj.Templates;
using AAEmu.Game.Models.Game.Units;

namespace AAEmu.Game.Models.Game.DoodadObj.Funcs;

public class DoodadFuncPulse : DoodadPhaseFuncTemplate
{
    [ThreadStatic]
    private static HashSet<uint> _activePulsePath;

    public bool Flag { get; set; }

    public override bool Use(BaseUnit caster, Doodad owner)
    {
        Logger.Trace($"DoodadFuncPulse: Flag {Flag}");

        if (caster is null || owner?.Spawner?.RelatedIds is not { Count: > 0 } relatedIds)
            return false;

        var activePath = _activePulsePath ??= [];
        var isRoot = activePath.Count == 0;
        if (!activePath.Add(owner.ObjId))
            return false;

        try
        {
            foreach (var doodad in ResolveRelatedDoodads(owner, relatedIds))
            {
                if (doodad == null || doodad.ObjId == owner.ObjId || activePath.Contains(doodad.ObjId))
                    continue;

                var funcGroup = DoodadManager.Instance.GetPhaseFunc(doodad.FuncGroupId);
                if (funcGroup == null)
                    continue;

                foreach (var func in funcGroup)
                {
                    if (func.FuncType != nameof(DoodadFuncPulseTrigger))
                        continue;

                    if (DoodadManager.Instance.GetPhaseFuncTemplate(func.FuncId, func.FuncType)
                        is not DoodadFuncPulseTrigger trigger)
                        continue;

                    if (trigger.Flag != Flag || trigger.NextPhase <= 0 || doodad.FuncGroupId == (uint)trigger.NextPhase)
                        continue;

                    doodad.DoChangePhase(caster, trigger.NextPhase);
                    break;
                }
            }
        }
        finally
        {
            activePath.Remove(owner.ObjId);
            if (isRoot)
                activePath.Clear();
        }

        return false;
    }

    private static List<Doodad> ResolveRelatedDoodads(Doodad owner, List<uint> relatedIds)
    {
        var result = new List<Doodad>();
        var seenObjIds = new HashSet<uint>();
        var aroundDoodads = WorldManager.GetAround<Doodad>(owner);
        var instanceDoodads = owner.ParentWorld?.Template?.XmlWorld?.IsInstance > 0
            ? owner.ParentWorld.GetAllDoodads()
            : null;

        foreach (var relatedId in relatedIds)
        {
            var matched = false;
            if (aroundDoodads != null)
            {
                foreach (var doodad in aroundDoodads)
                {
                    if (doodad.TemplateId == relatedId && seenObjIds.Add(doodad.ObjId))
                    {
                        result.Add(doodad);
                        matched = true;
                    }
                }
            }

            if (!matched && instanceDoodads != null)
            {
                foreach (var doodad in instanceDoodads)
                {
                    if (doodad.TemplateId == relatedId && seenObjIds.Add(doodad.ObjId))
                        result.Add(doodad);
                }
            }
        }

        return result;
    }
}
