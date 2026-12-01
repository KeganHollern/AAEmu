using System.Numerics;
using System.Runtime.CompilerServices;

using AAEmu.Commons.Utils;
using AAEmu.Game.Core.Managers;
using AAEmu.Game.Core.Managers.Id;
using AAEmu.Game.Core.Managers.UnitManagers;
using AAEmu.Game.Core.Managers.World;
using AAEmu.Game.Core.Packets;
using AAEmu.Game.Core.Packets.G2C;
using AAEmu.Game.GameData;
using AAEmu.Game.Models.Account;
using AAEmu.Game.Models.Game.Achievement.Enums;
using AAEmu.Game.Models.Game.Char;
using AAEmu.Game.Models.Game.DoodadObj;
using AAEmu.Game.Models.Game.DoodadObj.Static;
using AAEmu.Game.Models.Game.Faction;
using AAEmu.Game.Models.Game.Formulas;
using AAEmu.Game.Models.Game.Housing;
using AAEmu.Game.Models.Game.Items;
using AAEmu.Game.Models.Game.Items.Actions;
using AAEmu.Game.Models.Game.Items.Templates;
using AAEmu.Game.Models.Game.Names;
using AAEmu.Game.Models.Game.NPChar;
using AAEmu.Game.Models.Game.Skills.Effects;
using AAEmu.Game.Models.Game.Skills.Effects.Enums;
using AAEmu.Game.Models.Game.Skills.Effects.SpecialEffects;
using AAEmu.Game.Models.Game.Skills.Plots.Tree;
using AAEmu.Game.Models.Game.Skills.SkillControllers;
using AAEmu.Game.Models.Game.Skills.Static;
using AAEmu.Game.Models.Game.Skills.Templates;
using AAEmu.Game.Models.Game.Skills.Utils;
using AAEmu.Game.Models.Game.Units;
using AAEmu.Game.Models.Game.World.Zones;
using AAEmu.Game.Models.StaticValues;
using AAEmu.Game.Physics;
using AAEmu.Game.Models.Tasks.Skills;
using AAEmu.Game.Utils;

using NLog;

#pragma warning disable IDE0079 // Remove unnecessary suppression

namespace AAEmu.Game.Models.Game.Skills;

public partial class Skill
{
    private const uint CharacterSlotScroll = 8000002;
    internal bool IsItemProc { get; init; }
    internal bool IsAiChosen { get; init; }
    private static readonly Dictionary<Character, int> s_executingCharacters = [];

    /// <summary>True while a character skill is entering, applying effects, or running a plot.</summary>
    public static bool IsExecuting(Character character)
    {
        lock (SaveManager.PersistenceSyncRoot)
            return character != null && s_executingCharacters.ContainsKey(character);
    }

    private static bool TryEnterExecution(Character character, out ExecutionLease execution)
    {
        execution = null;
        if (character == null)
            return true;
        lock (SaveManager.PersistenceSyncRoot)
        {
            if (TradeReservation.HasReservations(character))
                return false;
            s_executingCharacters[character] = s_executingCharacters.GetValueOrDefault(character) + 1;
            execution = new ExecutionLease(character);
            return true;
        }
    }

    private sealed class ExecutionLease(Character character) : IDisposable
    {
        private bool _disposed;

        public void Dispose()
        {
            lock (SaveManager.PersistenceSyncRoot)
            {
                if (_disposed)
                    return;
                _disposed = true;
                if (s_executingCharacters[character] == 1)
                    s_executingCharacters.Remove(character);
                else
                    s_executingCharacters[character]--;
            }
        }
    }

    private static Logger Logger { get; } = LogManager.GetCurrentClassLogger();

    public uint Id { get; set; }
    public SkillTemplate Template { get; set; }
    public byte Level { get; set; }
    public ushort TlId { get; set; }
    public PlotState ActivePlotState { get; set; }
    public Dictionary<uint, SkillHitType> HitTypes { get; set; }
    public BaseUnit InitialTarget { get; set; }//Temp Hack Fix. Replace this with UnitsEffected
    internal BaseUnit OriginalCaster { get; private set; }
    // Keep the authorized operator with the cast until its delayed effects finish.
    internal Character VehicleOperator { get; set; }
    internal AAEmu.Game.Models.Game.Duels.Duel DuelContext { get; set; }
    internal uint SourceItemTemplateId { get; private set; }
    internal Slave EscapeVehicle { get; private set; }
    internal EquipItem ExpiredCostume { get; private set; }
    private bool _bypassGcd;
    private int _achievementUseRecorded;
    private int _stopRequested;
    private readonly object _timelineLock = new();
    private int _timelinePaths;
    private int _completedTimelinePaths;
    public bool Cancelled { get; set; } = false;
    public Action Callback { get; set; }

    /// <summary>
    /// Multiplier that can be added as an additional modifier to casting times
    /// </summary>
    public float CastTimeMultiplier { get; set; } = 1f;
    internal int? BaseCastingTime { get; set; }

    /// <summary>Counter for auto-attack animation cycling (incremented each attack)</summary>
    public int AutoAttackIndex { get; set; }

    public Skill()
    {
        HitTypes = [];
    }

    public Skill(SkillTemplate template, Unit owner = null)
    {
        if (template == null)
            return;
        HitTypes = [];
        Id = template.Id;
        Template = template;
        if (owner != null)
            Level = template.LevelStep > 0 ? (byte)((owner.GetAbLevel(template.AbilityId) - template.AbilityLevel) / template.LevelStep + 1) : (byte)1;
        else
            Level = 1;
    }

    /// <summary>
    /// Runs the skill and returns it's error code if any
    /// </summary>
    /// <param name="caster"></param>
    /// <param name="casterCaster"></param>
    /// <param name="targetCaster"></param>
    /// <param name="skillObject">null by default</param>
    /// <param name="bypassGcd">false by default</param>
    /// <param name="skillResultValueUInt">Additional skill error data</param>
    /// <returns></returns>
    public SkillResult Use(BaseUnit caster, SkillCaster casterCaster, SkillCastTarget targetCaster, SkillObject skillObject, bool bypassGcd, out uint skillResultValueUInt)
    {
        return Use(caster, casterCaster, targetCaster, skillObject, bypassGcd, out _, out skillResultValueUInt);
    }

    public SkillResult Use(BaseUnit caster, SkillCaster casterCaster, SkillCastTarget targetCaster, SkillObject skillObject,
        bool bypassGcd, out ushort skillResultValueUShort, out uint skillResultValueUInt)
    {
        if (_interactionStage == InteractionStage.Finished)
            _interactionStage = InteractionStage.None;
        skillResultValueUShort = 0;
        if (!TryEnterExecution(caster as Character, out var execution))
        {
            ReleaseDoodadCast();
            Cancelled = true;
            skillResultValueUInt = 0;
            return SkillResult.ItemLocked;
        }
        using (execution)
        {
            var result = SkillResult.Failure;
            try
            {
                result = UseCore(caster, casterCaster, targetCaster, skillObject, bypassGcd, out skillResultValueUShort, out skillResultValueUInt);
                return result;
            }
            finally
            {
                if (result != SkillResult.Success)
                    ReleaseDoodadCast();
            }
        }
    }

    private SkillResult UseCore(BaseUnit caster, SkillCaster casterCaster, SkillCastTarget targetCaster, SkillObject skillObject,
        bool bypassGcd, out ushort skillResultValueUShort, out uint skillResultValueUInt)
    {
        skillResultValueUShort = 0;
        skillResultValueUInt = 0;
        // Check if the source is an actual Unit
        if (caster is not Unit unit)
        {
            return SkillResult.InvalidSource;
        }

        var casterStateResult = SkillCasterStates.Check(unit, Template, out skillResultValueUInt);
        if (casterStateResult != SkillResult.Success)
        {
            Cancelled = true;
            return casterStateResult;
        }

        Cancelled = false;
        Interlocked.Exchange(ref _stopRequested, 0);
        _timelinePaths = Template.Plot == null ? 1 : Template.PlotOnly ? 2 : 3;
        _completedTimelinePaths = 0;
        LaborSettled = false;
        LaborVocationSettled = false;
        _normalLaborEffectsCompleted = false;
        _laborCaster = casterCaster;
        _laborTarget = targetCaster;
        _laborObject = skillObject;
        OriginalCaster = caster;
        DuelContext = DuelManager.Instance.GetActiveDuel(caster);
        var sourceItem = ZoneSkillRestrictions.GetSourceItem(caster, casterCaster);
        SourceItemTemplateId = sourceItem?.TemplateId ?? 0;
        if (casterCaster is SkillItem itemSource &&
            !SkillItemSource.CanUse(sourceItem, caster.ObjId, itemSource, Template, targetCaster, skillObject))
        {
            Cancelled = true;
            return SkillResult.InvalidSource;
        }
        EscapeVehicle = null;
        if (Id == EscapeMySlave.OwnerSkill && caster is Character vehicleOwner)
        {
            var vehicles = vehicleOwner.ParentWorld?.SlaveManager;
            var vehicle = vehicles?.GetActiveSlaveByOwnerObjId(vehicleOwner.ObjId);
            if (vehicle == null)
            {
                Cancelled = true;
                return SkillResult.InvalidTarget;
            }
            if (!vehicles.TryEscapePlacement(vehicleOwner, vehicle, targetCaster, out _))
            {
                Cancelled = true;
                return SkillResult.Failure;
            }
            EscapeVehicle = vehicle;
        }
        ExpiredCostume = null;
        if (Id == RechargeItemBuff.WashSkill && sourceItem?.TemplateId == RechargeItemBuff.Cleaner &&
            caster is Character owner && targetCaster is SkillCastItemTarget itemTarget &&
            owner.Inventory.GetItemById(itemTarget.Id) is EquipItem { TemplateId: 31888 or 31889 } costume)
        {
            if (!RechargeItemBuff.CanWash(owner, costume, DateTime.UtcNow))
            {
                Cancelled = true;
                return SkillResult.InvalidTarget;
            }
            ExpiredCostume = costume;
        }
        // Origins includes all six character slots. Refuse before the item skill spends its scroll.
        if (sourceItem?.TemplateId == CharacterSlotScroll && caster is Character slotOwner)
        {
            Cancelled = true;
            slotOwner.SendErrorMessage(ErrorMessageType.AddCharacterSlotFail);
            return SkillResult.Failure;
        }
        // Save and rename share this payload, including when a plot runs SavePortal.
        // Reject the name before GCD, buff removal, or any skill cost.
        if (skillObject is SkillObjectSavePortalInfo portal &&
            NameRules.Validate(portal.Name, NameType.Portal) != NameValidationResult.Valid)
        {
            Cancelled = true;
            return SkillResult.InvalidTarget;
        }
        if (caster is Character laborOwner && laborOwner.LaborPower < GetLaborCost(laborOwner))
        {
            Cancelled = true;
            return SkillResult.NeedLaborPower;
        }
        Interlocked.Exchange(ref _achievementUseRecorded, 0);

        // Cast character for future reference
        var character = caster as Character;
        if (character != null)
            character.SkillCancelled = false;

        unit.ConditionChance = true;

        var requirementResult = UnitRequirementsGameData.Instance.CanUseSkill(Template, caster, casterCaster);
        if (requirementResult.ResultKey != SkillResultKeys.ok)
        {
            if (character != null)
                Logger.Warn($"{character.Name} ({character.Id}) failed requirements to use skill {Template?.Id} - {requirementResult.ResultKey}");
            Cancelled = true;
            skillResultValueUShort = requirementResult.ResultUShort;
            skillResultValueUInt = requirementResult.ResultUInt;
            return SkillResultHelper.SkillResultErrorKeyToId(requirementResult.ResultKey);
        }

        if (!ItemSocketing.ValidateSkill(caster, casterCaster, targetCaster, this))
            return SkillResult.InvalidTarget;

        // Resolve once, before GCD, buff removal, plots, or costs. Do not use CurrentTarget
        // for authored target requirements: the packet can name a different target.
        var target = GetInitialTarget(caster, casterCaster, targetCaster);
        InitialTarget = target;
        if (target == null)
        {
            if (caster is Npc npc)
                npc.Ai?.OnNoAggroTarget();
            return SkillResult.NoTarget;
        }

        if (character != null && target is House or Shipyard.Shipyard && Template.TargetType == SkillTargetType.Building &&
            Template.Effects.Find(effect => effect.Template is CraftEffect &&
                effect.ConsumeItemId != 0 && effect.ConsumeItemCount > 0) is { } materialEffect &&
            GetConstructionMaterial(character, materialEffect) == null)
        {
            Cancelled = true;
            return SkillResult.NeedReagent;
        }

        if (Id == SkillsEnum.ThreatenRedDragonEgg)
        {
            var eggResult = CheckRedDragonEgg(character, target, out _);
            if (eggResult != SkillResult.Success)
            {
                Cancelled = true;
                if (eggResult is SkillResult.NeedReagent or SkillResult.ItemLocked)
                    skillResultValueUInt = DancingGoddessHunt;
                return eggResult;
            }
        }

        var mateRecoveryResult = MateRecovery.Check(caster, casterCaster, targetCaster, this);
        if (mateRecoveryResult != SkillResult.Success)
        {
            Cancelled = true;
            return mateRecoveryResult;
        }

        if (!CanSettleLaborEffects(caster, target))
            return SkillResult.InvalidSkill;

        var failedRequirement = SkillRequirementsGameData.Instance.GetFailedRequirement(Template, caster,
            MateRecovery.RequirementTarget(Template, caster, target));
        if (failedRequirement != 0)
        {
            Cancelled = true;
            skillResultValueUInt = failedRequirement;
            return SkillResult.SkillReqFail;
        }

        var zoneBan = ZoneSkillRestrictions.GetSkillBan(caster, Template.Id, casterCaster);
        if (zoneBan != null)
        {
            Cancelled = true;
            skillResultValueUInt = zoneBan.Id;
            return SkillResult.ZoneBanned;
        }

        _bypassGcd = bypassGcd;
        var cooldownResult = SkillCooldowns.Check(unit, Template, bypassGcd, DateTime.UtcNow);
        if (cooldownResult != SkillResult.Success)
            return cooldownResult;

        skillObject ??= new SkillObject();

        // Check initial mana cost
        if (ManaCost(unit) > unit.Mp)
            return SkillResult.LackMana;

        // Get a TlId for this skill
        TlId = SkillTlIdManager.GetNextId(caster);
        // if (caster is Character)
        Logger.Debug($"Created SkillTlId {TlId} for Skill {Template.Id}, Caster {caster.Name} ({caster.TemplateId}:{caster.ObjId}) with target {target.Name} ({target.TemplateId}:{target.ObjId})");

        var targetResult = SkillRange.Check(this, unit, target);
        if (targetResult == SkillResult.Success && IsOversizeJarUnavailable(caster, target))
        {
            Cancelled = true;
            targetResult = SkillResult.NotNow;
        }
        if (targetResult != SkillResult.Success)
        {
            SkillTlIdManager.ReleaseId(TlId);
            TlId = 0;
            return targetResult;
        }

        if (character != null && !PermissionManager.Instance.CanUse(character, GamePermission.UseRestrictedPortals))
        {
            Portal trp = null;
            // copy Return.cs
            if (Template.Effects.Count > 0 && Template.Effects.First()?.Template is SpecialEffect specialEffect)
            {
                if (specialEffect.SpecialEffectTypeId == SpecialType.Return)
                {
                    if (specialEffect.Value1 > 0)
                    {
                        // Worldgates
                        trp = PortalManager.Instance.GetWorldGatesById((uint)specialEffect.Value1);
                    }
                    else
                    {
                        var returnPointId =
                            PortalManager.Instance.GetDistrictReturnPoint(character.ReturnDistrictId,
                                character.Faction.Id);
                        trp = PortalManager.Instance.GetRecallById(returnPointId);
                    }
                }
            }

            if (Template.Effects.Count > 0 && Template.Effects.First()?.Template is OpenPortalEffect)
            {
                if (WorldManager.DefaultInstanceId != caster.Transform.InstanceId)
                {
                    return SkillResult.InvalidLocation;
                }

                // copy OpenPortalEffect.cs
                var portalInfo = (SkillObjectPortalInfo)skillObject;
                trp = character.Portals.GetPortalInfo((uint)portalInfo.Id);
            }

            if (trp != null)
            {
                var zone = ZoneManager.Instance.GetZoneByKey(trp.ZoneId);
                if (zone is null or { Closed: true })
                {
                    // No more appropriate error type has been found yet
                    return SkillResult.NoPerm;
                }
            }
        }

        if (character != null && target is Doodad doodad && (doodad.Template?.OnceOneMan == true || _interactionDoodad != null))
        {
            // Publish a timed cast or complete an instant seat action before another user can claim it.
            lock (SaveManager.PersistenceSyncRoot)
            {
                var attachment = doodad.GetBondedSeatAction(Id);
                if ((attachment != null && RejectFullSeat(character, doodad, attachment.Space)) ||
                    !TryStartDoodadCast(character, doodad))
                {
                    Cancelled = true;
                    SkillTlIdManager.ReleaseId(TlId);
                    TlId = 0;
                    return SkillResult.Failure;
                }
                if (attachment != null || _interactionDoodad != null)
                    return StartValidatedCast(unit, character, casterCaster, target, targetCaster, skillObject);
            }
        }
        return StartValidatedCast(unit, character, casterCaster, target, targetCaster, skillObject);
    }

    private bool RejectFullSeat(Character character, Doodad seat, int space)
    {
        if (seat.Seat.GetFreeSeat(seat.ObjId, space) >= 0)
            return false;

        Cancelled = true;
        character.SendErrorMessage(ErrorMessageType.AlreadyInteractingSomeoneElse);
        return true;
    }

    private SkillResult StartValidatedCast(Unit unit, Character character, SkillCaster casterCaster,
        BaseUnit target, SkillCastTarget targetCaster, SkillObject skillObject)
    {
        if (!SkillCooldowns.TryStartGlobalCooldown(unit, Template, _bypassGcd, DateTime.UtcNow))
        {
            SkillTlIdManager.ReleaseId(TlId);
            TlId = 0;
            return SkillResult.CooldownTime;
        }

        // Failed admission leaves the current cast intact. A successful replacement
        // must close its old timeline before the new cast is published.
        if (!IsItemProc)
        {
            var previousTask = unit.SkillTask;
            if (previousTask?.CastWindow?.Active == true && previousTask.Skill != this)
                previousTask.Skill.Stop(unit, (previousTask as EndChannelingTask)?._channelDoodad);
            var previousPlot = unit.ActivePlotState;
            if (previousPlot != null && previousPlot.ActiveSkill != this)
                previousPlot.CancelCastWaits(includePending: true);
        }

        // Cancel buffs if Template asks for it
        if (Template.CancelOngoingBuffs)
        {
            if (unit is Units.Mate)
                unit.Buffs.TriggerRemoveOn(Buffs.BuffRemoveOn.UseSkill, Template.CancelOngoingBuffExceptionTagId);
            unit.Buffs.TriggerRemoveOn(Buffs.BuffRemoveOn.StartSkill, Template.CancelOngoingBuffExceptionTagId);
        }

        // Unmount character if skill asks for it
        if (character is { IsRiding: true } && Template.Unmount)
        {
            var mateList = character.ParentWorld.MateManager.GetActiveMates(character.Id);
            foreach (var mate in mateList)
            {
                // TODO: Handle this better so it works for passengers as well
                if (mate.Passengers.GetValueOrDefault(AttachPointKind.Driver)?._objId == character.ObjId)
                    character.ParentWorld.MateManager.UnMountMate(character, mate.TlId, AttachPointKind.Driver, AttachUnitReason.None);
            }
        }

        // Plots must pass the same cooldown admission before their effects can run.
        if (Template.Plot != null)
        {
            _ = SchedulePlot(unit, casterCaster, target, targetCaster, skillObject);
            if (Template.PlotOnly)
                return SkillResult.Success;
        }

        // Calculate casting time if needed
        var castTime = GetCastTime(unit);

        /*
        // TODO: Replace Old code
        else if (character != null && (Id == 2 || Id == 3 || Id == 4) && !caster.IsAutoAttack)
        {
            character.IsAutoAttack = true; // enable auto attack
            character.SkillId = Id;
            character.TlId = TlId;
            character.BroadcastPacket(new SCSkillStartedPacket(Id, 0, casterCaster, targetCaster, this, skillObject)
            {
                CastTime = Template.CastingTime
            }, true);
            character.AutoAttackTask = new MeleeCastTask(this, character, casterCaster, target, targetCaster, skillObject);
            TaskManager.Instance.Schedule(character.AutoAttackTask, TimeSpan.FromMilliseconds(300), TimeSpan.FromMilliseconds(1300));
        }
        */

        if (castTime > 0)
        {
            // Has casting time, schedule a task for it
            var castTimeDiv10 = (ushort)Math.Clamp(castTime / 10, 0, ushort.MaxValue);
            unit.BroadcastPacket(new SCSkillStartedPacket(Id, TlId, casterCaster, targetCaster, this, skillObject)
            {
                BaseCastTimeDiv10 = castTimeDiv10,
                RealCastTimeDiv10 = castTimeDiv10, // calculate with adjustments
            }, true);

            var castTask = new CastTask(this, unit, casterCaster, target, targetCaster, skillObject)
            {
                CastWindow = new CastWindow(DateTime.UtcNow.AddMilliseconds(castTime), true, false, Template.CastingDelayable)
            };
            if (!IsItemProc)
                unit.SkillTask = castTask;
            if (_interactionDoodad != null)
                _interactionStage = InteractionStage.Casting;
            if (!TaskManager.Instance.Schedule(castTask, TimeSpan.FromMilliseconds(castTime)) && _interactionDoodad != null)
            {
                Stop(unit);
                return SkillResult.Failure;
            }
        }
        else
        {
            // Immediate skill
            Cast(unit, casterCaster, target, targetCaster, skillObject);
        }

        return SkillResult.Success;
    }

    private Task SchedulePlot(BaseUnit caster, SkillCaster casterCaster, BaseUnit target, SkillCastTarget targetCaster, SkillObject skillObject)
    {
        // Reserve execution before queueing: a trade must not enter in the Task.Run gap.
        if (!TryEnterExecution(caster as Character, out var execution))
        {
            Cancelled = true;
            ReleaseTimeline(plot: true);
            return Task.CompletedTask;
        }
        if (Cancelled)
        {
            execution?.Dispose();
            ReleaseTimeline(plot: true);
            return Task.CompletedTask;
        }
        var state = Plots.Plot.PrepareRun(caster, casterCaster, target, targetCaster, skillObject, this);
        try
        {
            return Task.Run(async () =>
            {
                using (execution)
                {
                    if (Cancelled)
                    {
                        state.RequestCancellation();
                        state.CompleteInitialPhase();
                        if (state.Caster.ActivePlotState == state)
                            state.Caster.ActivePlotState = null;
                        if (ActivePlotState == state)
                            ActivePlotState = null;
                        ReleaseTimeline(plot: true);
                        return;
                    }
                    await Template.Plot.RunAsync(state);
                }
            });
        }
        catch
        {
            execution?.Dispose();
            state.RequestCancellation();
            state.CompleteInitialPhase();
            if (state.Caster.ActivePlotState == state)
                state.Caster.ActivePlotState = null;
            ReleaseTimeline(plot: true);
            throw;
        }
    }

    private BaseUnit GetInitialTarget(BaseUnit caster, SkillCaster skillCaster, SkillCastTarget targetCaster)
    {
        if (caster is not Unit)
            return null;

        // r208022 Get Up sends an owned Mate as its explicit unit target despite
        // the compact's Self target type. Preserve that target for range and effects.
        if (MateRecovery.IsGetUpSkill(Template))
            return MateRecovery.GetOwnedTarget(caster as Character, targetCaster);

        var target = caster;
        if (targetCaster == null || skillCaster == null) // проверяем, так как иногда бывает null
            return null;

        // HACKFIX : Mounts and Turbulence
        if (skillCaster.Type == SkillCasterType.Mount || skillCaster.Type == SkillCasterType.Unit)
            target = caster.ParentWorld.GetUnit(skillCaster.ObjId);

        switch (Template.TargetType)
        {
            case SkillTargetType.Self:
                {
                    if (targetCaster.Type is SkillCastTargetType.Unit or SkillCastTargetType.Doodad)
                    {
                        if (target != null)
                        {
                            targetCaster.ObjId = target.ObjId;
                        }
                    }

                    break;
                }
            case SkillTargetType.Friendly:
                {
                    if (targetCaster.Type is SkillCastTargetType.Unit or SkillCastTargetType.Doodad)
                    {
                        target = targetCaster.ObjId > 0 ? caster.ParentWorld.GetBaseUnit(targetCaster.ObjId) : caster;
                        if (target != null)
                        {
                            targetCaster.ObjId = target.ObjId;
                        }
                    }

                    if (target != null)
                    {
                        var relation = caster.GetRelationStateTo(target);
                        if (relation != RelationState.Friendly && relation != RelationState.Neutral)
                            return null; // Target isn't friendly
                    }

                    break;
                }
            case SkillTargetType.Hostile:
                {
                    if (targetCaster.Type is SkillCastTargetType.Unit or SkillCastTargetType.Doodad)
                    {
                        target = targetCaster.ObjId > 0 ? caster.ParentWorld.GetBaseUnit(targetCaster.ObjId) : caster;
                        if (target != null)
                        {
                            targetCaster.ObjId = target.ObjId;
                        }
                    }

                    if (target != null)
                    {
                        if (PeaceProtection.PreventsAttack(caster, target))
                            return null;

                        var relation = caster.GetRelationStateTo(target);
                        if (relation != RelationState.Hostile && relation != RelationState.Neutral)
                            if (!caster.CanAttack(target))
                            {
                                return null; // Target isn't hostile
                            }
                    }

                    break;
                }
            case SkillTargetType.AnyUnit:
                {
                    if (targetCaster.Type is SkillCastTargetType.Unit or SkillCastTargetType.Doodad)
                    {
                        target = targetCaster.ObjId > 0 ? caster.ParentWorld.GetBaseUnit(targetCaster.ObjId) : caster;
                        if (target != null)
                        {
                            targetCaster.ObjId = target.ObjId;
                        }
                    }

                    break;
                }
            case SkillTargetType.Doodad:
                {
                    if (targetCaster.Type is SkillCastTargetType.Unit or SkillCastTargetType.Doodad)
                    {
                        target = targetCaster.ObjId > 0 ? caster.ParentWorld.GetBaseUnit(targetCaster.ObjId) : caster;
                        if (target != null)
                        {
                            targetCaster.ObjId = target.ObjId;
                        }
                    }

                    break;
                }
            case SkillTargetType.Item:
                // TODO ...
                break;
            case SkillTargetType.Others:
                {
                    if (targetCaster.Type is SkillCastTargetType.Unit or SkillCastTargetType.Doodad)
                    {
                        target = targetCaster.ObjId > 0 ? caster.ParentWorld.GetBaseUnit(targetCaster.ObjId) : caster;
                        if (target != null)
                        {
                            targetCaster.ObjId = target.ObjId;
                        }
                    }

                    if (target != null && caster.ObjId == target.ObjId)
                    {
                        return null; //TODO отправлять ошибку?
                    }

                    break;
                }
            case SkillTargetType.FriendlyOthers:
                {
                    if (targetCaster.Type is SkillCastTargetType.Unit or SkillCastTargetType.Doodad)
                    {
                        target = targetCaster.ObjId > 0 ? caster.ParentWorld.GetBaseUnit(targetCaster.ObjId) : caster;
                        if (target != null)
                        {
                            targetCaster.ObjId = target.ObjId;
                        }
                    }

                    if (target != null && caster.ObjId == target.ObjId)
                    {
                        return null; // Not allowed on self
                    }

                    var relation2 = caster.GetRelationStateTo(target);
                    if (relation2 != RelationState.Friendly && relation2 != RelationState.Neutral)
                        return null; // Target isn't friendly

                    break;
                }
            case SkillTargetType.Building:
                {
                    if (targetCaster.Type is SkillCastTargetType.Unit or SkillCastTargetType.Doodad)
                    {
                        target = targetCaster.ObjId > 0 ? caster.ParentWorld.GetBaseUnit(targetCaster.ObjId) : caster;
                        if (target != null)
                        {
                            targetCaster.ObjId = target.ObjId;
                        }
                    }

                    if (target != null && caster.ObjId == target.ObjId)
                    {
                        return null; //TODO отправлять ошибку?
                    }

                    break;
                }
            case SkillTargetType.Pos:
                {
                    target = SetInitialTarget(caster, targetCaster);
                    if (caster.ObjId == target.ObjId)
                        return null; //TODO отправлять ошибку?
                    break;
                }
            case SkillTargetType.BallisticPos:
                {
                    target = SetInitialTarget(caster, targetCaster);
                    if (caster.ObjId == target.ObjId)
                        return null; //TODO отправлять ошибку?
                    break;
                }
            case SkillTargetType.Party:
                break;
            case SkillTargetType.Raid:
                break;
            case SkillTargetType.Line:
                break;
            case SkillTargetType.Pet:
                break;
            case SkillTargetType.SummonPos:
                break;
            // Ship harpoon Launch Harpoon (13749) uses target_type_id 13 = RelativePos with a world Position from the client.
            case SkillTargetType.RelativePos:
                {
                    if (targetCaster is SkillCastPositionTarget or SkillCastPosition2Target or SkillCastPosition3Target)
                    {
                        target = SetInitialTarget(caster, targetCaster);
                        if (caster.ObjId == target.ObjId)
                            return null;
                    }

                    break;
                }
            case SkillTargetType.SourcePos:
                break;
            case SkillTargetType.ArtilleryPos:
                {
                    target = SetInitialTarget(caster, targetCaster);
                    if (caster.ObjId == target.ObjId)
                        return null; //TODO отправлять ошибку?
                    break;
                }
            case SkillTargetType.CursorPos:
                break;
            default:
                throw new NotSupportedException($"SkillTargetType not supported {Template.TargetType}");
        }

        return target;
    }

    private static BaseUnit SetInitialTarget(BaseUnit caster, SkillCastTarget targetCaster)
    {
        var positionUnit = new BaseUnit { ObjId = uint.MaxValue };
        positionUnit.Transform = caster.Transform.CloneDetached(positionUnit);
        switch (targetCaster)
        {
            case SkillCastDoodadTarget doodadTarget:
                break;
            case SkillCastItemTarget itemTarget:
                break;
            case SkillCastUnitTarget unitTarget:
                break;
            case SkillCastPositionTarget positionTarget:
                {
                    if (caster is Npc { CurrentTarget: not null } npc)
                        positionUnit.Transform.Local.SetPosition(npc.CurrentTarget.Transform.Local.Position.X, npc.CurrentTarget.Transform.Local.Position.Y, npc.CurrentTarget.Transform.Local.Position.Z);
                    else if (positionTarget.ObjId1 != 0)
                    {
                        var worldInst = caster.ParentWorld ?? WorldManager.Instance.GetWorld(caster.Transform.InstanceId);
                        if (worldInst?.GetBaseUnit(positionTarget.ObjId1) is BaseUnit basisUnit)
                        {
                            // Hit in basis unit's local frame (e.g. harpoon on hull); Pos* are not world meters.
                            var basisRot = basisUnit.Transform.World.ToQuaternion();
                            var basisScale = basisUnit.Scale;
                            var localHit = new Vector3(positionTarget.PosX, positionTarget.PosY, positionTarget.PosZ);
                            var worldHit = Vector3.Transform(localHit * basisScale, basisRot) + basisUnit.Transform.World.Position;
                            positionUnit.Transform.Local.SetPosition(worldHit.X, worldHit.Y, worldHit.Z);
                        }
                        else
                            positionUnit.Transform.Local.SetPosition(caster.Transform.World.Position.X, caster.Transform.World.Position.Y, caster.Transform.World.Position.Z);
                    }
                    else
                        positionUnit.Transform.Local.SetPosition(positionTarget.PosX, positionTarget.PosY, positionTarget.PosZ);
                    break;
                }
            case SkillCastPosition2Target position2Target:
                {
                    positionUnit.Transform.Local.SetPosition(position2Target.PosX, position2Target.PosY, position2Target.PosZ);
                    break;
                }
            case SkillCastPosition3Target position3Target:
                {
                    positionUnit.Transform.Local.SetPosition(position3Target.PosX, position3Target.PosY, position3Target.PosZ);
                    break;
                }
        }

        positionUnit.Region = WorldManager.Instance.GetRegion(positionUnit);

        return positionUnit;
    }

    public void Cast(BaseUnit caster, SkillCaster casterCaster, BaseUnit target, SkillCastTarget targetCaster, SkillObject skillObject)
    {
        if (_interactionStage != InteractionStage.None)
        {
            lock (SaveManager.PersistenceSyncRoot)
            {
                if (_interactionStage == InteractionStage.Finished)
                    return;
                if (!CanFinishDoodadCast())
                {
                    Stop(caster);
                    return;
                }
                _interactionStage = InteractionStage.Firing;
                try
                {
                    CastCore(caster, casterCaster, target, targetCaster, skillObject);
                }
                finally
                {
                    if (_interactionStage != InteractionStage.WaitingForEffects)
                        ReleaseDoodadCast();
                }
                return;
            }
        }
        // Socket casts can finish after the initial entry lease ends. Exclude trades
        // through validation, mana use, and immediate effect/source consumption.
        if (!ItemSocketing.IsSocketingSkill(this))
        {
            CastCore(caster, casterCaster, target, targetCaster, skillObject);
            return;
        }
        if (Cancelled)
            return;
        lock (SaveManager.PersistenceSyncRoot)
        {
            ExecutionLease execution = null;
            try
            {
                if (!TryEnterExecution(caster as Character, out execution))
                {
                    Stop(caster);
                    return;
                }
                CastCore(caster, casterCaster, target, targetCaster, skillObject);
            }
            finally
            {
                execution?.Dispose();
            }
        }
    }

    private void CastCore(BaseUnit caster, SkillCaster casterCaster, BaseUnit target, SkillCastTarget targetCaster, SkillObject skillObject)
    {
        if (caster is not Unit unit) { return; }

        // The vehicle can leave or the landing spot can become occupied during the 10-second cast.
        // Stop before the fired notification and the 30-minute cooldown.
        if (EscapeVehicle != null && caster is Character owner &&
            owner.ParentWorld?.SlaveManager.TryEscapePlacement(owner, EscapeVehicle, targetCaster, out _) != true)
        {
            Stop(caster);
            return;
        }

        if (!MateRecovery.Validate(caster, casterCaster, targetCaster, this))
        {
            Stop(caster);
            return;
        }

        if (!ItemSocketing.ValidateSkill(caster, casterCaster, targetCaster, this))
        {
            Stop(caster);
            return;
        }

        if (!ZoneSkillRestrictions.CanApply(caster, this, casterCaster))
        {
            Cancelled = true;
            if (unit.SkillTask?.Skill == this)
                unit.SkillTask = null;
            EndSkill(caster);
            return;
        }

        if (caster is Npc && Template.SkillControllerId != 0)
        {
            var scTemplate = SkillManager.Instance.GetEffectTemplate(Template.SkillControllerId, "SkillController") as SkillControllerTemplate;

            // Get a random number (from 0 to n)
            var value = Random.Shared.Next(0, 1);
            // для skillId = 2 - for skillId = 2
            // 87 (35) - удар наотмаш, chr - overhead swing, chr
            // 2 (00) - удар сбоку, NPC - side strike, NPC
            // 3 (46) - удар сбоку, chr - side strike, chr
            // 1 (00) - удар похож на 2 удар сбоку, NPC - strike similar to 2, side strike, NPC
            // 91 - удар сверху (немного справа) - strike from above (slightly from the right)
            // 92 - удар наотмашь слева вниз направо - swing from left to right downwards
            // 0 - удар не наносится (расстояние большое и надо подойти поближе), no strike is made (distance is too great and need to get closer) f=1, c=15 
            var effectDelay = new Dictionary<int, short> { { 0, 46 }, { 1, 35 } };
            var fireAnimId = new Dictionary<int, int> { { 0, 3 }, { 1, 87 } };
            var effectDelay2 = new Dictionary<int, short> { { 0, 0 }, { 1, 0 } };
            var fireAnimId2 = new Dictionary<int, int> { { 0, 1 }, { 1, 2 } };

            //var targetUnit = (Unit)target; // unnecessary type cast
            var dist = MathUtil.CalculateDistance(caster.Transform.World.Position, target.Transform.World.Position, true);
            if (dist >= SkillManager.Instance.GetSkillTemplate(Id).MinRange && dist <= SkillManager.Instance.GetSkillTemplate(Id).MaxRange)
            {
                var sc = SkillController.CreateSkillController(scTemplate, caster, target);
#pragma warning disable CA1508 // Avoid dead conditional code
                if (sc != null)
                {
                    if (unit.ActiveSkillController != null)
                        unit.ActiveSkillController.End(force: true);
                    unit.ActiveSkillController = sc;
                    sc.Execute();
                }
#pragma warning restore CA1508 // Avoid dead conditional code
            }
        }
        if (unit.SkillTask?.Skill == this)
            unit.SkillTask = null;

        ConsumeMana(caster);
        SkillCooldowns.StartCooldown(unit, this, caster.ApplySkillModifiers(this, SkillAttribute.Cooldown, Template.CooldownTime));

        // if (Id == 2 || Id == 3 || Id == 4)
        // {
        //     if (caster is Character && caster.CurrentTarget == null)
        //     {
        //         StopSkill(caster);
        //         return;
        //     }
        //
        //     // Get a random number (from 0 to n)
        //     var value = Rand.Next(0, 1);
        //     // для skillId = 2
        //     // 87 (35) - удар наотмаш, chr
        //     //  2 (00) - удар сбоку, NPC
        //     //  3 (46) - удар сбоку, chr
        //     //  1 (00) - удар похож на 2 удар сбоку, NPC
        //     // 91 - удар сверху (немного справа)
        //     // 92 - удар наотмашь слева вниз направо
        //     //  0 - удар не наносится (расстояние большое и надо подойти поближе), f=1, c=15
        //     var effectDelay = new Dictionary<int, short> { { 0, 46 }, { 1, 35 } };
        //     var fireAnimId = new Dictionary<int, int> { { 0, 3 }, { 1, 87 } };
        //     var effectDelay2 = new Dictionary<int, short> { { 0, 0 }, { 1, 0 } };
        //     var fireAnimId2 = new Dictionary<int, int> { { 0, 1 }, { 1, 2 } };
        //
        //     var trg = (Unit)target;
        //     var dist = MathUtil.CalculateDistance(caster.Position, trg.Position, true);
        //     if (dist >= SkillManager.Instance.GetSkillTemplate(Id).MinRange && dist <= SkillManager.Instance.GetSkillTemplate(Id).MaxRange)
        //     {
        //         caster.BroadcastPacket(caster is Character
        //                 ? new SCSkillFiredPacket(Id, TlId, casterCaster, targetCaster, this, skillObject, effectDelay[value], fireAnimId[value])
        //                 : new SCSkillFiredPacket(Id, TlId, casterCaster, targetCaster, this, skillObject, effectDelay2[value], fireAnimId2[value]),
        //             true);
        //     }
        //     else
        //     {
        //         caster.BroadcastPacket(caster is Character
        //                 ? new SCSkillFiredPacket(Id, TlId, casterCaster, targetCaster, this, skillObject, effectDelay[value], fireAnimId[value], false)
        //                 : new SCSkillFiredPacket(Id, TlId, casterCaster, targetCaster, this, skillObject, effectDelay2[value], fireAnimId2[value], false),
        //             true);
        //
        //         if (caster is Character chr)
        //         {
        //             chr.SendMessage("Target is too far ...");
        //         }
        //         return;
        //     }
        // }

        // Validate cast Item
        if (caster is Character player && casterCaster is SkillItem castItem)
        {
            var castItemTemplate = ItemManager.Instance.GetTemplate(castItem.ItemTemplateId);
            if (castItemTemplate?.UseSkillAsReagent == true)
            {
                var useItem = player.Inventory.GetItemById(castItem.ItemId);
                if (useItem == null)
                {
                    Logger.Warn("SkillItem does not exists {0} (templateId: {1})", castItem.ItemId, castItem.ItemTemplateId);
                    return; // Item does not exists
                }

                if (useItem._holdingContainer.OwnerId != player.Id)
                {
                    Logger.Warn("SkillItem {0} (itemId:{1}) is not owned by player {2} ({3})", useItem.Template.Name, useItem.Id, player.Name, player.Id);
                    return; // Item is not in the player's possessions
                }

                var itemCount = player.Inventory.GetItemsCount(useItem.TemplateId);
                var itemsRequired = 1; // TODO: This probably needs a check if it doesn't require multiple of source item to use, instead of just 1
                if (itemCount < itemsRequired)
                {
                    Logger.Warn("SkillItem, player does not own enough of {0} (count: {1}/{2}, templateId: {3})", useItem.Id, itemCount, itemsRequired, castItem.ItemTemplateId);
                    return; // not enough of item
                }
            }
        }

        if (Template.ChannelingTime > 0)
        {
            StartChanneling(caster, casterCaster, target, targetCaster, skillObject);
        }
        else
        {
            ScheduleEffects(caster, casterCaster, target, targetCaster, skillObject);
        }
    }

    /// <summary>
    /// Only used to stop/cancel base melee/ranged skills
    /// </summary>
    /// <param name="caster"></param>
    public void StopSkill(BaseUnit caster)
    {
        if (caster is not Unit unit) { return; }

        unit.StopAutoSkill(unit);
        caster.BroadcastPacket(new SCSkillEndedPacket(TlId), true);
        caster.BroadcastPacket(new SCSkillStoppedPacket(unit.ObjId, Id), true);
        SkillTlIdManager.ReleaseId(TlId);
        TlId = 0;
    }

    public void StartChanneling(BaseUnit caster, SkillCaster casterCaster, BaseUnit target, SkillCastTarget targetCaster, SkillObject skillObject)
    {
        if (caster is not Unit unit) { return; }
        if (!ZoneSkillRestrictions.CanApply(caster, this, casterCaster))
        {
            Cancelled = true;
            EndSkill(caster);
            return;
        }
        if (Template.ChannelingBuffId != 0)
        {
            var buff = SkillManager.Instance.GetBuffTemplate(Template.ChannelingBuffId);
            buff.Apply(caster, casterCaster, target, targetCaster, new CastSkill(Template.Id, TlId), new EffectSource(this), skillObject, DateTime.UtcNow);
        }

        if (Template.ChannelingTargetBuffId != 0)
        {
            var buff = SkillManager.Instance.GetBuffTemplate(Template.ChannelingTargetBuffId);
            buff.Apply(caster, casterCaster, target, targetCaster, new CastSkill(Template.Id, TlId), new EffectSource(this), skillObject, DateTime.UtcNow);
        }

        Doodad doodad = null;
        if (Template.ChannelingDoodadId > 0)
        {
            doodad = DoodadManager.Instance.Create(unit.ParentWorld, 0, Template.ChannelingDoodadId, caster, true);
            doodad.Transform = caster.Transform.CloneDetached(doodad);
            doodad.InitDoodad();
            doodad.Spawn();
        }

        caster.BroadcastPacket(new SCSkillFiredPacket(Id, TlId, casterCaster, targetCaster, this, skillObject), true);
        unit.SkillTask = new EndChannelingTask(this, caster, casterCaster, target, targetCaster, skillObject, doodad)
        {
            CastWindow = new CastWindow(DateTime.UtcNow.AddMilliseconds(Template.ChannelingTime), false, true, false)
        };
        TaskManager.Instance.Schedule(unit.SkillTask, TimeSpan.FromMilliseconds(Template.ChannelingTime));
    }

    public void EndChanneling(BaseUnit caster, Doodad channelDoodad, SkillCaster casterCaster)
    {
        if (caster is not Unit unit) { return; }
        if (!ZoneSkillRestrictions.CanApply(caster, this, casterCaster))
            Cancelled = true;
        if (unit.SkillTask?.Skill == this)
            unit.SkillTask = null;
        if (Template.ChannelingBuffId != 0)
        {
            caster.Buffs.RemoveEffect(Template.ChannelingBuffId, Template.Id);
        }
        if (Template.ChannelingTargetBuffId != 0)
        {
            InitialTarget.Buffs.RemoveEffect(Template.ChannelingTargetBuffId, Template.Id);
        }

        channelDoodad?.Delete();

        EndSkill(caster);

        // TODO: добавил, так как для квеста 3469 нет события OnItemUse
        // TODO: added since there is no OnItemUse event for quest 3469 and other quests that require the use on non-consuming items
        if (Cancelled == false && casterCaster is SkillItem { ItemTemplateId: > 0 } item && caster is Character player)
        {
            player.ItemUse(item.ItemId);
        }

        unit.Events.OnChannelingCancel(this, new OnChannelingCancelArgs());
    }

    public void ScheduleEffects(BaseUnit caster, SkillCaster casterCaster, BaseUnit target, SkillCastTarget targetCaster, SkillObject skillObject)
    {
        if (caster is not Unit unit) { return; }
        if (Template.ToggleBuffId != 0)
        {
            var buff = SkillManager.Instance.GetBuffTemplate(Template.ToggleBuffId);
            buff.Apply(caster, casterCaster, target, targetCaster, new CastSkill(Template.Id, TlId), new EffectSource(this), skillObject, DateTime.UtcNow);
        }

        var totalDelay = 0;
        if (Template.EffectDelay > 0)
            totalDelay += Template.EffectDelay;
        if (Template.EffectSpeed > 0)
            totalDelay += (int)(unit.GetDistanceTo(target) / Template.EffectSpeed * 1000.0f);
        if (Template.FireAnim != null && Template.UseAnimTime)
            totalDelay += AttackTiming.ScaleAnimationTime(unit, Template.FireAnim.CombatSyncTime);

        // Determine weapon-based animation for auto-attacks (skill 2/3/4).
        // 0 means "no override" — packet keeps its default (skill template's FireAnim).
        if (Id is 2 or 3 or 4)
            unit.Buffs.TriggerRemoveOn(Buffs.BuffRemoveOn.AutoAttack);
        var weaponAnimId = GetWeaponAttackAnimId(caster);
        var firedPacket = new SCSkillFiredPacket(Id, TlId, casterCaster, targetCaster, this, skillObject)
        {
            ComputedDelay = totalDelay
        };
        if (weaponAnimId > 0)
            firedPacket.FireAnimId = weaponAnimId;
        caster.BroadcastPacket(firedPacket, true);

        if (totalDelay > 0)
        {
            var thisSkillTask = new ApplySkillTask(this, caster, casterCaster, target, targetCaster, skillObject);
            var scheduled = TaskManager.Instance.Schedule(thisSkillTask, TimeSpan.FromMilliseconds(totalDelay));
            if (_interactionDoodad != null)
            {
                if (scheduled)
                    _interactionStage = InteractionStage.WaitingForEffects;
                else
                    Stop(caster);
            }
        }
        else
        {
            ApplyEffects(caster, casterCaster, target, targetCaster, skillObject);
            EndSkill(caster);
        }
    }

    /// <summary>
    /// Get the weapon-based attack animation ID for auto-attack skills (2/3/4).
    /// Returns 0 for non-auto-attack skills (packet will use FireAnim from template).
    /// NPCs cycle between melee animation IDs 1 and 2 so AI mobs always have a visible swing.
    /// </summary>
    private uint GetWeaponAttackAnimId(BaseUnit caster)
    {
        if (Template.Id is not (2 or 3 or 4))
            return 0;

        if (caster is NPChar.Npc)
        {
            // NPCs cycle between two melee attack animations (side strikes).
            // Without this, NPC auto-attacks would inherit the skill template's
            // FireAnim — often null or wrong, causing the "AI feels broken" symptom.
            var npcAnim = (uint)((AutoAttackIndex % 2) + 1); // animation IDs 1 and 2
            AutoAttackIndex++;
            return npcAnim;
        }

        if (caster is not Character character)
            return 0;

        var slot = Template.Id switch
        {
            3 => EquipmentItemSlot.Offhand,
            4 => EquipmentItemSlot.Ranged,
            _ => EquipmentItemSlot.Mainhand
        };

        var weapon = character.Equipment?.GetItemBySlot((int)slot);
        if (weapon?.Template is WeaponTemplate wt && wt.HoldableTemplate != null)
        {
            var leftHand = Template.Id == 3; // Offhand = left hand
            var animId = wt.HoldableTemplate.GetAttackAnimId(AutoAttackIndex, leftHand);
            AutoAttackIndex++;
            return animId;
        }

        // No weapon equipped — fist animations (cycle between 1 and 2)
        var fistAnim = (AutoAttackIndex % 2 == 0) ? 1u : 2u;
        AutoAttackIndex++;
        return fistAnim;
    }

    private IEnumerable<BaseUnit> FilterAoeUnits(BaseUnit caster, IEnumerable<BaseUnit> units)
    {
        units = SkillTargetingUtil.FilterWithRelation(Template.TargetRelation, caster, units);
        return units;
    }

    public void ApplyEffects(BaseUnit caster, SkillCaster casterCaster, BaseUnit targetSelf, SkillCastTarget targetCaster, SkillObject skillObject)
    {
        if (Cancelled)
            return;
        if (!TryEnterExecution(caster as Character, out var execution))
        {
            Cancelled = true;
            (caster as Character)?.Craft?.CancelFromSkill(Template.Id);
            return;
        }
        // SkillTask can already be null here, including during delayed/projectile effects.
        // The execution lease excludes new trade offers through final material consumption.
        using (execution)
        {
            if (_triggeredLaborBatch != null && ReferenceEquals(_triggeredLaborBatch, SkillLaborBatch.Current))
                ApplyEffectsCore(caster, casterCaster, targetSelf, targetCaster, skillObject);
            else if (caster is Character laborOwner && (Template.ConsumeLaborPower > 0 ||
                     Template.Effects.Any(effect => effect.Template is RecoverExpEffect or RepairSlaveEffect) ||
                     ExpiredCostume != null || Dyeing.IsDyeingSkill(this) || MateRecovery.IsRecoverySkill(Template)))
            {
                lock (SaveManager.PersistenceSyncRoot)
                {
                    if (_normalLaborEffectsCompleted)
                        return;
                    _laborCaster = casterCaster;
                    _laborTarget = targetCaster;
                    _laborObject = skillObject;
                    _normalLaborEffectsCompleted = true;
                    SkillLaborBatch.Run(laborOwner, this, true,
                        () =>
                        {
                            ApplyEffectsCore(caster, casterCaster, targetSelf, targetCaster, skillObject);
                            if (Template.ConsumeLaborPower > 0 && targetSelf is Doodad && Template.Plot == null && !Template.PlotOnly &&
                                laborOwner.Achievements?.TracksRecord(CharRecordKind.UseSkill, Template.Id) == true)
                                RecordUseSkillAchievement(laborOwner, SkillLaborBatch.Current);
                        },
                        ExpiredCostume != null ? ItemTaskType.RechargeBuff :
                        Dyeing.IsDyeingSkill(this) ? ItemTaskType.Dyeing : ItemTaskType.SkillEffectGainItem);
                }
            }
            else if (casterCaster is SkillItem || ItemSocketing.IsSocketingSkill(this) || Id == SkillsEnum.ThreatenRedDragonEgg ||
                     caster is Character && targetSelf is Doodad seat && seat.GetBondedSeatAction(Id) != null)
            {
                // Keep inventory consumption and seat capacity checks atomic through their effects.
                lock (SaveManager.PersistenceSyncRoot)
                    ApplyEffectsCore(caster, casterCaster, targetSelf, targetCaster, skillObject);
            }
            else
                ApplyEffectsCore(caster, casterCaster, targetSelf, targetCaster, skillObject);
        }
    }

    private void ApplyEffectsCore(BaseUnit caster, SkillCaster casterCaster, BaseUnit targetSelf, SkillCastTarget targetCaster, SkillObject skillObject)
    {
        if (caster is not Unit unit)
            return;
        if (!MateRecovery.Validate(caster, casterCaster, targetCaster, this))
            return;
        if (!CanSettleLaborEffects(caster, targetSelf) || !ItemSocketing.ValidateSkill(caster, casterCaster, targetCaster, this))
            return;
        if (!ZoneSkillRestrictions.CanApply(caster, this, casterCaster))
        {
            Cancelled = true;
            return;
        }
        var player = caster as Character;
        if (IsOversizeJarUnavailable(caster, targetSelf))
        {
            Cancelled = true;
            player.SendPacket(new SCSkillStartedPacket(Id, 0, casterCaster, targetCaster, this, skillObject)
                .SetSkillResult(SkillResult.NotNow));
            return;
        }
        if (player != null && targetSelf is Doodad seat && seat.GetBondedSeatAction(Id) is { } attachment &&
            RejectFullSeat(player, seat, attachment.Space))
            return;
        Item eggBow = null;
        if (Id == SkillsEnum.ThreatenRedDragonEgg && CheckRedDragonEgg(player, targetSelf, out eggBow) != SkillResult.Success)
        {
            Cancelled = true;
            return;
        }
        var usedItemTemplateId = casterCaster is SkillItem usedItemSource
            ? player?.Inventory.GetItemById(usedItemSource.ItemId)?.TemplateId ?? 0
            : 0;
        if (_triggeredLaborBatch == null && casterCaster is SkillItem itemSource &&
            !SkillItemSource.CanUse(ZoneSkillRestrictions.GetSourceItem(caster, casterCaster), caster.ObjId,
                itemSource, Template, targetCaster, skillObject))
        {
            Cancelled = true;
            return;
        }
        var possibleTargets = new List<BaseUnit>(); // TODO crutches
        // Get a list of all possible targets
        if (Template.TargetSiege && Template.TargetSelection == SkillTargetSelection.Source && caster is Slave)
        {
            // Hack for ship skills, only TargetSiege or possibly CombatDice seem to be different from other AoE skills
            possibleTargets.Add(targetSelf);
        }
        else
        if (Template.TargetAreaRadius > 0)
        {
            var units = WorldManager.GetAround<BaseUnit>(targetSelf, Template.TargetAreaRadius, true);
            // GetAround excludes the centre object by ObjId, so the primary target
            // must be re-added: an area centred on a target always includes that
            // target. Source kept its historical re-add; Target-selection used to
            // drop it, which silently skipped every doodad-targeted effect — e.g.
            // Set Explosives (12403) never applied its InteractionEffect to the
            // Explosives Pit, so quest 922 "Work Smarter, Not Harder" stayed 0/3.
            // The relation filter below still applies to the re-added target.
            if (Template.TargetSelection is SkillTargetSelection.Source or SkillTargetSelection.Target)
                units.Add(targetSelf); // Add main target as well
            units = FilterAoeUnits(caster, units).ToList();

            possibleTargets.AddRange(units);
            // TODO : Need to check if this is needed
            //if (targetSelf is Unit) targets.Add(targetSelf);
        }
        else
        {
            possibleTargets.Add(targetSelf);
        }

        ShipSiegeAoEHit.AppendHostileShipsHitBySiegeHullAoE(caster, Template, targetSelf, targetCaster, possibleTargets);

        // Filter out duplicate entries and non-existing
        possibleTargets = possibleTargets.Distinct().ToList();
        // Add origin in case of no targets and using a target position cast
        if (possibleTargets.Count <= 0 && targetCaster is SkillCastPositionTarget)
        {
            possibleTargets.Add(caster);
        }

        if (Template.TargetAreaCount > 0 && possibleTargets.Count > Template.TargetAreaCount)
        {
            possibleTargets = possibleTargets
                .OrderBy(t => t.GetDistanceTo(targetSelf))
                .Take(Template.TargetAreaCount)
                .ToList();
        }

        foreach (var target in possibleTargets)
        {
            if (target is Unit targetUnit && Template.TargetType == SkillTargetType.Hostile)
            {
                var diceResult = RollCombatDice(caster, targetUnit);
                if (Template.LevelRuleNoConsideration)
                {
                    var damageType = (DamageType)Template.DamageTypeId;
                    switch (damageType)
                    {
                        case DamageType.Melee:
                            diceResult = SkillHitType.MeleeHit;
                            break;
                        case DamageType.Magic:
                            diceResult = SkillHitType.SpellHit;
                            break;
                        case DamageType.Siege:
                            diceResult = SkillHitType.RangedHit; // no siege version?
                            break;
                        case DamageType.Ranged:
                            diceResult = SkillHitType.RangedHit;
                            break;
                        case DamageType.Heal:
                            diceResult = SkillHitType.SpellHit;
                            break;
                        default:
                            diceResult = SkillHitType.Invalid;
                            break;
                    }
                }
                HitTypes.TryAdd(targetUnit.ObjId, diceResult);
                
                // There's probably a better place to handle parry/block durability, but let's put it here for now
                if (targetUnit is Character targetPlayer)
                {
                    var durabilityLossRate = caster is Character
                        ? AppConfiguration.Instance.World.PvPDurabilityLossRate
                        : AppConfiguration.Instance.World.PvEDurabilityLossRate;
                    durabilityLossRate *= ItemManager.Instance.GetDurabilityDecrementChance();
                    if (durabilityLossRate > 0)
                    {
                        switch (diceResult)
                        {
                            case SkillHitType.MeleeBlock:
                            case SkillHitType.RangedBlock:
                                targetPlayer.ApplyDurabilityLossToEquipment(1, DurabilityLossTargets.Shield, durabilityLossRate);
                                break;
                            case SkillHitType.RangedParry:
                            case SkillHitType.MeleeParry:
                                targetPlayer.ApplyDurabilityLossToEquipment(1, DurabilityLossTargets.AllMainWeapons, durabilityLossRate);
                                break;
                        }
                    }
                }
            }
            else if (target is Doodad doodad)
            {
                doodad.OnSkillHit(caster, Id);
            }
        }

        var packets = new CompressedGamePackets();
        var consumedItems = new List<(Item, int)>();
        var consumedItemTemplates = new List<(uint, int)>(); // itemTemplateId, amount

        var effectsToApply = new List<(BaseUnit target, SkillEffect effect)>(possibleTargets.Count * Template.Effects.Count);
        SkillEffect lastAppliedEffect = null;

        // Loop Skill Effects
        foreach (var effect in Template.Effects)
        {
            // Get targets for this effect
            var effectedTargets = new List<BaseUnit>();
            switch (effect.ApplicationMethod)
            {
                case SkillEffectApplicationMethod.Target:
                    effectedTargets = possibleTargets;//keep target
                    break;
                case SkillEffectApplicationMethod.Source:
                    effectedTargets.Add(caster);//Diff between Source and SourceOnce?
                    break;
                case SkillEffectApplicationMethod.SourceOnce:
                    // TODO: HACKFIX for owner's mark
                    if (casterCaster.Type == SkillCasterType.Mount && targetSelf is Units.Mate || targetSelf is Slave)
                        effectedTargets = possibleTargets;
                    else
                        effectedTargets.Add(caster);//idk
                    break;
                case SkillEffectApplicationMethod.SourceToPos:
                    effectedTargets = possibleTargets;
                    break;
            }

            // Spawn effects are anchored to the cast, not to bystanders: a
            // target-centred area application would summon one NPC per unit
            // standing in the blast (Set Explosives popped an extra elemental
            // for every nearby player). Keep only the primary target, falling
            // back to the closest one when the primary was filtered out.
            if (effect.Template is SpawnEffect && effectedTargets.Count > 1)
            {
                var anchor = effectedTargets.FirstOrDefault(t => t == targetSelf) ?? effectedTargets[0];
                effectedTargets = [anchor];
            }

            // Loop targets for this effect
            foreach (var target in effectedTargets)
            {
                if (!effect.Friendly && effect.NonFriendly && PeaceProtection.PreventsAttack(caster, target))
                    continue;

                var targetNpc = target as Npc;
                var relationState = caster.GetRelationStateTo(target);
                // Level range check
                if (effect.StartLevel > unit.Level || effect.EndLevel < unit.Level)
                {
                    continue;
                }

                // Relations checks
                if (effect.Friendly && !effect.NonFriendly && relationState != RelationState.Friendly)
                {
                    continue;
                }

                if (!effect.Friendly && effect.NonFriendly && relationState != RelationState.Hostile)
                {
                    if (relationState == RelationState.Friendly && !unit.ForceAttack || caster.ObjId == target.ObjId)
                    {
                        continue;
                    }
                }

                // Position check
                if (effect.Front && !effect.Back && !MathUtil.IsFront(caster, target))
                {
                    continue;
                }

                if (!effect.Front && effect.Back && MathUtil.IsFront(caster, target))
                {
                    continue;
                }

                // Blocking buffs and tags checks 
                if (effect.SourceBuffTagId > 0 && !caster.Buffs.CheckBuffs(SkillManager.Instance.GetBuffsByTagId(effect.SourceBuffTagId)))
                {
                    // TODO Commented out the code for the Id=2255 quest to work. Restore after finding a solution to the lack of a debuff.
                    continue;
                }

                if (effect.SourceNoBuffTagId > 0 && caster.Buffs.CheckBuffs(SkillManager.Instance.GetBuffsByTagId(effect.SourceNoBuffTagId)))
                {
                    continue;
                }

                if (effect.TargetBuffTagId > 0 && !target.Buffs.CheckBuffs(SkillManager.Instance.GetBuffsByTagId(effect.TargetBuffTagId)))
                {
                    continue;
                }

                if (effect.TargetNoBuffTagId > 0 && target.Buffs.CheckBuffs(SkillManager.Instance.GetBuffsByTagId(effect.TargetNoBuffTagId)))
                {
                    continue;
                }

                if (effect.TargetNpcTagId > 0)
                {
                    if (targetNpc == null || !TagsGameData.Instance
                            .GetIdsByTagId(TagsGameData.TagType.Npcs, effect.TargetNpcTagId)
                            .Contains(targetNpc.TemplateId))
                        continue;
                }

                // Dice
                if (effect.Chance < 100 && Random.Shared.Next(100) > effect.Chance)
                {
                    continue;
                }

                // prevents an NPC Spawn Skill to be duplicated 
                if (lastAppliedEffect != null &&
                    effect.Template is NpcSpawnerSpawnEffect &&
                    effect.EffectId == lastAppliedEffect.EffectId &&
                    (effect.Template as NpcSpawnerSpawnEffect).SpawnerId == (lastAppliedEffect.Template as NpcSpawnerSpawnEffect).SpawnerId)
                {
                    continue;
                }

                // Apply the effect
                effectsToApply.Add((target, effect));
                lastAppliedEffect = effect;
                //effect.Template?.Apply(caster, casterCaster, target, targetCaster, new CastSkill(Template.Id, TlId), new EffectSource(this), skillObject, DateTime.UtcNow, packets);
            }
        }

        if (eggBow != null)
        {
            // The egg interaction carries the bow cost. Its separate spawn effect has no cost.
            var bowCost = effectsToApply.Find(entry => entry.effect.Template is InteractionEffect &&
                entry.effect.ConsumeItemId == DancingGoddessHunt).effect;
            if (bowCost == null || bowCost.ConsumeItemCount != 1 ||
                !effectsToApply.Exists(entry => entry.effect.Template is NpcSpawnerSpawnEffect))
            {
                Cancelled = true;
                return;
            }
            consumedItems.Add((eggBow, bowCost.ConsumeItemCount));
        }

        // Handle consumption of items from effects
        // Placed outside the loop to prevent multiple uses
        if (lastAppliedEffect != null)
        {
            // Consume the item
            if (_triggeredLaborBatch == null && casterCaster is SkillItem castItem && player != null)
            {
                var useItem = player.Inventory.GetItemById(castItem.ItemId);
                if (lastAppliedEffect.ConsumeSourceItem)
                    consumedItems.Add((useItem, lastAppliedEffect.ConsumeItemCount));
                else
                {
                    var castItemTemplate = ItemManager.Instance.GetTemplate(castItem.ItemTemplateId);
                    if (castItemTemplate?.UseSkillAsReagent == true)
                        consumedItems.Add((useItem, lastAppliedEffect.ConsumeItemCount));
                }
            }

            if (eggBow == null && player != null && lastAppliedEffect.ConsumeItemId != 0 && lastAppliedEffect.ConsumeItemCount > 0)
            {
                if (targetSelf is House or Shipyard.Shipyard && Template.TargetType == SkillTargetType.Building &&
                    lastAppliedEffect.Template is CraftEffect)
                {
                    var material = GetConstructionMaterial(player, lastAppliedEffect);
                    if (material == null)
                    {
                        Cancelled = true;
                        return;
                    }

                    consumedItems.Add((material, lastAppliedEffect.ConsumeItemCount));
                }
                else if (lastAppliedEffect.ConsumeSourceItem)
                {
                    consumedItemTemplates.Add((lastAppliedEffect.ConsumeItemId, lastAppliedEffect.ConsumeItemCount));
                }
                else
                {
                    var inventory = player.Inventory.CheckItems(SlotType.Inventory, lastAppliedEffect.ConsumeItemId,
                        lastAppliedEffect.ConsumeItemCount);
                    var equipment = player.Inventory.CheckItems(SlotType.Equipment, lastAppliedEffect.ConsumeItemId,
                        lastAppliedEffect.ConsumeItemCount);
                    if (inventory || equipment)
                    {
                        consumedItemTemplates.Add((lastAppliedEffect.ConsumeItemId, lastAppliedEffect.ConsumeItemCount));
                    }
                }
            }
        }

        // This will handle all items with a reagent/product
        var reagents = SkillManager.Instance.GetSkillReagentsBySkillId(Template.Id);
        var skillProducts = SkillManager.Instance.GetSkillProductsBySkillId(Template.Id);
        if (reagents.Count > 0 || skillProducts.Count > 0)
        {
            if (player != null)
            {
                if (reagents.Count > 0)
                {
                    var foundValidReagents = false;
                    foreach (var reagent in reagents)
                    {
                        player.Inventory.Bag.GetAllItemsByTemplate(reagent.ItemId, -1, out _, out var totalCount);
                        if (totalCount >= reagent.Amount)
                        {
                            consumedItemTemplates.Add((reagent.ItemId, reagent.Amount));
                            foundValidReagents = true;
                            if (Template.FirstReagentOnly)
                                break;
                        }
                        else
                        if (!Template.FirstReagentOnly)
                        {
                            // Not enough reagent items
                            Cancelled = true;
                            return;
                        }
                    }

                    if (!foundValidReagents)
                    {
                        // Not enough reagent items
                        Cancelled = true;
                        return;
                    }
                }
            }
        }

        // Check if any of the effects use Weight, and pick a random value
        var weightedTotal = 0;
        var selectedWeight = -1;
        foreach (var (_, effect) in effectsToApply)
            weightedTotal += effect.Weight;
        if (weightedTotal > 0)
            selectedWeight = Random.Shared.Next(weightedTotal);
        var currentWeight = 0;
        // (caster as Character)?.SendMessage($"Effect Random {selectedWeight+1}/{weightedTotal}");

        // Hold any active duel lease across the effect loop and packet flush so
        // SCUnitDamagedPacket always precedes SCDuelEndedPacket/SCCombatClearedPacket (#1100).
        using (DuelManager.Instance.EnterBatch(caster, DuelContext))
        {
            try
            {
                // Apply the effects that need to happen
                foreach (var (target, effect) in effectsToApply)
                {
                    if (Cancelled)
                        break;
                    // If this item uses Weight, handle the random selector
                    // For example NPC /useskill 13834 has multiple bubble chat effects that need to be picked from
                    // Probably used for some combat and loot skills as well
                    if (effect.Weight > 0)
                    {
                        // Check if we already have a result
                        if (selectedWeight == -1)
                            continue;

                        // If selection is outside the current range, then skip this effect
                        currentWeight += effect.Weight;
                        if (selectedWeight >= currentWeight)
                        {
                            continue;
                        }

                        // (caster as Character)?.SendMessage($"Selected Effect {effect.EffectId} ({currentWeight}) using {selectedWeight} / {weightedTotal} - Buff {effect.Template.BuffId}");
                        selectedWeight = -1;
                    }

                    // Template can be null for some reason.
                    if (effect.Template != null)
                    {
                        // Summon and escape both use the position selected by the normal client action.
                        var preserveSlavePosition = Template.TargetType == SkillTargetType.SummonPos &&
                            (effect.Template is SpecialEffect { SpecialEffectTypeId: SpecialType.SpawnSlave } ||
                             EscapeVehicle != null && effect.Template is SpecialEffect { SpecialEffectTypeId: SpecialType.EscapeMySlave });
                        var thisTargetCaster = preserveSlavePosition || ExpiredCostume != null || target.ObjId == targetCaster.ObjId
                            ? targetCaster
                            : new SkillCastUnitTarget(target.ObjId);

                        if (SkillLaborBatch.Current is { } worldBatch && effect.Template is SpawnEffect or SpawnFishEffect or
                            NpcSpawnerSpawnEffect or NpcSpawnerDespawnEffect or KillNpcWithoutCorpseEffect)
                        {
                            worldBatch.AfterCommit(() => effect.Template.Apply(caster, casterCaster, target, thisTargetCaster,
                                new CastSkill(Template.Id, TlId), new EffectSource(this), skillObject, DateTime.UtcNow));
                        }
                        else if (effect.Template is KillNpcWithoutCorpseEffect nsse)
                        {
                            // для квеста 3478, требуется чтобы caster был Npc
                            // для квеста 3993 должен выполняться эффект, а он прерывался из-за неправильного сравнения!
                            var npc = caster.ParentWorld.GetNpcByTemplateId(nsse.NpcId);
                            var effectiveNpc = npc ?? target as Npc;

                            // If we have an effective NPC and it is dead, skip the effect - KillNPCWithoutCorpse happens before death
                            if (effectiveNpc != null && effectiveNpc.IsDead)
                            {
                                // Logger.Warn("Effective NPC is dead, skipping KillNpcWithoutCorpseEffect.");
                            }
                            else
                            {
                                effect.Template.Apply(npc ?? caster, casterCaster, target, thisTargetCaster, new CastSkill(Template.Id, TlId),
                                    new EffectSource(this), skillObject, DateTime.UtcNow, packets);
                            }
                        }
                        else
                        {
                            effect.Template.Apply(caster, casterCaster, target, thisTargetCaster, new CastSkill(Template.Id, TlId), new EffectSource(this), skillObject, DateTime.UtcNow, packets);

                            if (player is { SkillCancelled: true }) { Cancelled = true; }
                        }

                        // Destination checks run inside their effect, after the shared source check.
                        // Do not run later effects or grant completion rewards after that rejection.
                        if (Cancelled)
                            break;

                        // Implement consumption of item sets
                        if (effect.ItemSetId > 0)
                        {
                            // TODO: Check what KindId does (only 1 used in 1.2)
                            // TODO: Verify items before validating skill
                            var itemSet = ItemManager.Instance.GetItemSet(effect.ItemSetId);
                            if (itemSet != null)
                            {
                                foreach (var itemSetItem in itemSet.Items)
                                {
                                    consumedItemTemplates.Add((itemSetItem.Value.ItemId, itemSetItem.Value.Count));
                                    // player.Inventory.ConsumeItem(null, ItemTaskType.SkillEffectConsumption, itemSetItem.Value.ItemId, itemSetItem.Value.Count, null);
                                }
                            }
                        }
                    }
                    else
                        Logger.Error($"Template not found for Skill[{Template.Id}] Effect[{effect.EffectId}]");
                }
            }
            finally
            {
                if (packets.Packets.Count > 0)
                    caster.BroadcastPacket(packets, true);
            }
        }

        if (!Cancelled && player != null)
        {
            foreach (var product in skillProducts)
                player.Inventory.Bag.AcquireDefaultItem(ItemTaskType.SkillEffectGainItem, product.ItemId, product.Amount);
        }

        // TODO Call OnItemUse() moved to the ApplyEffects() method from the effects and add trigger ConditionChance;
        // If the probability of passing the effect is greater than the chance, then run the check on the use of the item for the quest
        if (!Cancelled && _triggeredLaborBatch == null && casterCaster is SkillItem skillItem && unit.ConditionChance)
        {
            if (player == null)
                return;
            if (SkillLaborBatch.For(player) is { } batch)
                batch.StageItemUse(usedItemTemplateId);
            else
                player.ItemUse(skillItem.ItemId);

            // This fixes the issue where "dropping" a Portable Harpoon Cannon (item 23836) would not consume the cannon
            // Related skill Discard Portable Harpoon Cannon (skill 17735) has no reagents attached
            // The item however is marked with use_skill_as_reagent, so if it requires reagent according to the item
            // but has none attached, consume 1 of the source item instead
            // 2026-07-15 - Added an additional check if the skill has no effects of it's own. This fixed the bug with Wrapped Sugerplum Fairy Music Box (27627) unwrapping
            // TODO: Check if this is intended behaviour, or if this is a bug in the compact.sqlite3 file
            var item = player.Inventory.GetItemById(skillItem.ItemId);
            if (item?.Template.UseSkillAsReagent == true && reagents.Count <= 0 && skillProducts.Count <= 0 && consumedItems.Count <= 0 && Template.Effects.Count == 0)
            {
                consumedItems.Add((item, 1));
                Logger.Debug($"Consumed item template 1 x {item.TemplateId} ({item.Id}) because of missing reagent information with skill {Template.Id}");
            }
        }

        // Hack to consume TreasureMap items (don't know how else to add this)
        if (player != null && Template.Id == SkillsEnum.DigUpTreasureChestMarkedOnMap)
        {
            var treasureMapToUse = UnitRequirementsGameData.Instance.GetTreasureMapWithCoordinatesNearbyItem(player, 5.0);
            if (treasureMapToUse != null)
            {
                consumedItems.Add((treasureMapToUse, 1));
            }
            else
            {
                Logger.Error($"Unable to find a treasure map to take from user {player.Name} ({player.Id}) when digging up treasure");
            }
        }

        if (!Cancelled)
        {
            if (player != null)
            {
                // Actually consume the to be consumed items
                // Specific Items
                foreach (var (item, amount) in consumedItems)
                    if (item._holdingContainer != null)
                    {
                        item._holdingContainer.ConsumeItem(ItemTaskType.SkillReagents, item.TemplateId, amount, item);
                    }

                // Doesn't matter, but by Template
                foreach (var (templateId, amount) in consumedItemTemplates)
                    player.Inventory.ConsumeItem(null, ItemTaskType.SkillEffectConsumption, templateId,
                        amount, null);
            }
        }
    }

    private const uint DancingGoddessHunt = 29301;

    private bool IsOversizeJarUnavailable(BaseUnit caster, BaseUnit target)
    {
        if (Id != SkillsEnum.ExamineUselessLargeJar || caster is not Character || target is not Doodad { TemplateId: 4285 } jar)
            return false;

        // The interaction removes this jar before its paired spawn effect runs.
        // Check the same instance binding the effect uses, including pinned spawners.
        var world = caster.ParentWorld;
        return jar.FuncGroupId != 10535 || world?.GetDoodad(jar.ObjId) != jar || world.SpawnManager == null ||
            !Template.Effects.Exists(effect => effect.Template is NpcSpawnerSpawnEffect { Id: 298, SpawnerId: 61949 } spawn &&
                world.SpawnManager.GetNpcSpawnersBySpawnerTemplateId(spawn.SpawnerId).Count > 0);
    }

    private static SkillResult CheckRedDragonEgg(Character player, BaseUnit target, out Item bow)
    {
        bow = null;
        if (player?.ParentWorld == null || target is not Doodad { TemplateId: 7056, FuncGroupId: 18936 } egg ||
            player.ParentWorld.GetDoodad(egg.ObjId) != egg)
            return SkillResult.InvalidTarget;

        var placements = player.ParentWorld.SpawnManager.GetNpcSpawnersBySpawnerTemplateId(120194);
        if (placements is not [{ UnitId: 12411, CurrentSpawnCount: 0 }])
            return SkillResult.InvalidTarget;

        player.Inventory.GetAllItemsByTemplate([SlotType.Inventory, SlotType.Equipment], DancingGoddessHunt, -1,
            out var bows, out _);
        bow = bows.Find(item => item.Count > TradeReservation.GetReservedCount(item));
        if (bow != null)
            return SkillResult.Success;
        return bows.Count == 0 ? SkillResult.NeedReagent : SkillResult.ItemLocked;
    }

    private static Item GetConstructionMaterial(Character character, SkillEffect effect)
    {
        bool Available(Item item) => item?.TemplateId == effect.ConsumeItemId &&
            item.Count - TradeReservation.GetReservedCount(item) >= effect.ConsumeItemCount;

        var pack = character.Inventory?.GetEquippedBySlot(EquipmentItemSlot.Backpack);
        if (Available(pack))
            return pack;

        // The Scarecrow Garden uses loose Lumber. Construction packs must be worn.
        return character.Inventory?.Bag.Items.FirstOrDefault(item => item.Template is not BackpackTemplate && Available(item));
    }

    /// <summary>
    /// End skill in a normal way
    /// </summary>
    /// <param name="caster"></param>
    public void EndSkill(BaseUnit caster)
    {
        if (caster is not Unit unit)
            return;

        if (caster is Character character)
        {
            if (Template.ConsumeLaborPower > 0 && !Cancelled && !LaborSettled &&
                !SkillLaborBatch.Run(character, this, true, () => { }))
                Cancelled = true;

            // Add vocation where needed
            if (Template.GainLifePoint > 0 && !Cancelled && !LaborVocationSettled)
            {
                // We multiply the BASE value for server settings, not the total (although I don't think this would affect anything since we don't really have a +1 badge/action buff)
                character.ChangeGamePoints(GamePointKind.Vocation, (int)Math.Ceiling(AppConfiguration.Instance.World.VocationRate * Template.GainLifePoint));
            }
        }

        RecordUseSkillAchievement(caster);

        Callback?.Invoke();
        unit.OnSkillEnd(this);
        caster.BroadcastPacket(new SCSkillEndedPacket(TlId), true);
        ReleaseTimeline(plot: false);

        if (caster.GetOwnerCharacter() is { } cooldownOwner && CanIgnoreCooldowns(cooldownOwner))
        {
            cooldownOwner.ResetSkillCooldown(Template.Id, (uint)Math.Max(0, Template.CooldownTagId), false);
            unit.Cooldowns.RemoveCooldown(Template);
        }
    }

    internal void ReleaseTimeline(bool plot)
    {
        lock (_timelineLock)
        {
            _completedTimelinePaths |= plot ? 2 : 1;
            if (_timelinePaths != 0 && (_completedTimelinePaths & _timelinePaths) != _timelinePaths)
                return;
            SkillTlIdManager.ReleaseId(TlId);
            TlId = 0;
        }
        ReleaseDoodadCast();
    }

    /// <summary>
    /// Used for interrupting skills
    /// </summary>
    /// <param name="caster"></param>
    /// <param name="channelDoodad"></param>
    public void Stop(BaseUnit caster, Doodad channelDoodad = null, SkillCaster casterCaster = null,
        [CallerMemberName] string stoppedBy = null)
    {
        if (_interactionStage == InteractionStage.None)
        {
            StopCore(caster, channelDoodad, casterCaster, stoppedBy);
            return;
        }
        lock (SaveManager.PersistenceSyncRoot)
        {
            if (_interactionStage == InteractionStage.Finished)
                return;
            try
            {
                StopCore(caster, channelDoodad, casterCaster, stoppedBy);
            }
            finally
            {
                ReleaseDoodadCast();
            }
        }
    }

    private void StopCore(BaseUnit caster, Doodad channelDoodad, SkillCaster casterCaster, string stoppedBy)
    {
        if (caster is not Unit unit) { return; }
        if (Interlocked.Exchange(ref _stopRequested, 1) != 0)
            return;
        if (InitialTarget is Doodad { ParentObj: Slave ship,
                AttachPoint: >= AttachPointKind.HealPoint0 and <= AttachPointKind.HealPoint9 } point)
        {
            Logger.Info("Cast at ship repair point stopped by {StopSource}: skill {SkillId}, caster {CasterId}, hull {HullId}, point {PointId}, caster parent {ParentId}, local position {Position}",
                stoppedBy, Id, unit.ObjId, ship.ObjId, point.ObjId, unit.Transform.Parent?.GameObject?.ObjId, unit.Transform.Local.Position);
        }
        Cancelled = true;
        if (unit.SkillTask?.Skill == this)
            unit.SkillTask.CastWindow?.TryCancel();
        (caster as Character)?.Craft?.CancelFromSkill(Template.Id);
        if (Template.ToggleBuffId != 0)
            caster.Buffs.RemoveEffect(Template.ToggleBuffId, Template.Id);
        caster.BroadcastPacket(new SCCastingStoppedPacket(TlId, 0), true);
        if (unit.SkillTask?.Skill == this)
            unit.SkillTask = null;
        if (Template.ChannelingTime > 0)
            EndChanneling(caster, channelDoodad, casterCaster);
        else
            EndSkill(caster);
    }

    internal static bool CanIgnoreCooldowns(Character character)
    {
        return character is { IgnoreSkillCooldowns: true } &&
            PermissionManager.Instance.CanUse(character, GamePermission.IgnoreSkillCooldowns);
    }

    internal void RecordUseSkillAchievement(BaseUnit caster, SkillLaborBatch batch = null)
    {
        if (Cancelled)
            return;

        var owner = caster.GetOwnerCharacter();
        if (owner == null || Interlocked.Exchange(ref _achievementUseRecorded, 1) != 0)
            return;

        if (batch != null)
            batch.StageAchievementProgress([new AchievementProgressEvent(CharRecordKind.UseSkill, Template.Id, 0, 1)]);
        else
            owner.Achievements.Increment(CharRecordKind.UseSkill, Template.Id, 0);
    }

    public SkillHitType RollCombatDice(BaseUnit attacker, BaseUnit target)
    {
        var Attacker = attacker as Unit;
        var Target = target as Unit;
        // TODO
        //  -Calculate Hit/Miss Rates
        //  -Check for AlwaysHit?
        //  -Only Parry if sword equipped?
        var damageType = (DamageType)Template.DamageTypeId;
        if (Attacker != null)
        {
            var bullsEye = Attacker.BullsEye;
            var bullsEyeMod = bullsEye > 0
                ? CombatFormulas.GetBullsEyeReduction(bullsEye, Attacker.Facets)
                : 0f;

            //TODO Check immunity a better way!!!
            //if (target.Buffs.CheckBuffs(SkillManager.Instance.GetBuffsByTagId(361)))
            //return SkillHitType.Immune;

            //Idk if this is right. Double check it
            if (!MathUtil.IsFront(attacker, target))
                goto AlwaysHit;

            if (Target != null && Random.Shared.Next(0f, 100f) < Math.Clamp(Target.DodgeRate - bullsEyeMod, 0f, 100f))
            {
                if (damageType == DamageType.Melee)
                    return SkillHitType.MeleeDodge;
                if (damageType == DamageType.Ranged)
                    return SkillHitType.RangedDodge;
            }
            if (Target != null && Random.Shared.Next(0f, 100f) < Math.Clamp(Target.BlockRate - bullsEyeMod, 0f, 100f))
            {
                if (damageType == DamageType.Melee)
                    return SkillHitType.MeleeBlock;
                if (damageType == DamageType.Ranged)
                    return SkillHitType.RangedBlock;
            }
            if (Target != null && Random.Shared.Next(0f, 100f) < Math.Clamp(Target.MeleeParryRate - bullsEyeMod, 0f, 100f))
            {
                if (damageType == DamageType.Melee)
                    return SkillHitType.MeleeParry;
                if (damageType == DamageType.Ranged
                    && target.Buffs.CheckBuff((uint)BuffConstants.EquipDualwield)
                    && target.Buffs.CheckBuff((uint)BuffConstants.DualwieldProficiency))
                {
                    return SkillHitType.MeleeParry;
                }
            }
            if (Target != null && Random.Shared.Next(0f, 100f) < Math.Clamp(Target.RangedParryRate - bullsEyeMod, 0f, 100f))
            {
                if (damageType == DamageType.Ranged)
                    return SkillHitType.RangedParry;
            }
        }

AlwaysHit:
        switch (damageType)
        {
            case DamageType.Melee:
                if (Attacker != null && Random.Shared.Next(0f, 100f) < Attacker.MeleeAccuracy)
                    return SkillHitType.MeleeHit;
                return SkillHitType.MeleeMiss;
            case DamageType.Magic:
                if (Attacker != null && Random.Shared.Next(0f, 100f) < Attacker.SpellAccuracy)
                    return SkillHitType.SpellHit;
                return SkillHitType.SpellMiss;
            case DamageType.Ranged:
                if (Attacker != null && Random.Shared.Next(0f, 100f) < Attacker.RangedAccuracy)
                    return SkillHitType.RangedHit;
                return SkillHitType.RangedMiss;
            case DamageType.Siege:
                return SkillHitType.RangedHit;//No siege type?
            default:
                return SkillHitType.Invalid;
        }
    }

    public bool SkillMissed(uint objId)
    {
        if (HitTypes.TryGetValue(objId, out var hitType))
        {
            return hitType == SkillHitType.MeleeDodge
                || hitType == SkillHitType.MeleeParry
                || hitType == SkillHitType.MeleeBlock
                || hitType == SkillHitType.MeleeMiss
                || hitType == SkillHitType.RangedDodge
                || hitType == SkillHitType.RangedParry
                || hitType == SkillHitType.RangedBlock
                || hitType == SkillHitType.RangedMiss
                || hitType == SkillHitType.SpellMiss
                || hitType == SkillHitType.SpellResist
                || hitType == SkillHitType.Immune;
        }
        Logger.Error($"Unit[{objId}] was not found in the CbtDiceRolls.");
        return true;
    }

    /// <summary>
    /// Gets the amount of a Mana a skill would use with the caster's modifiers applied
    /// </summary>
    /// <param name="caster"></param>
    /// <returns></returns>
    public int ManaCost(Unit caster)
    {
        var baseCost = ((caster.GetAbLevel(Template.AbilityId) - 1) * 1.6 + 8) * 3 / 3.65;
        var cost2 = baseCost * Template.ManaLevelMd + Template.ManaCost;
        var manaCost = (int)caster.SkillModifiersCache.ApplyModifiers(this, SkillAttribute.ManaCost, cost2);
        return manaCost;
    }

    public void ConsumeMana(BaseUnit caster)
    {
        if (caster is not Unit unit)
            return;

        var manaCost = ManaCost(unit);
        unit.ReduceCurrentMp(null, manaCost);

        if (caster is not Character character)
            return;

        character.LastCast = DateTime.UtcNow;
        character.IsInPostCast = true;
    }
}
