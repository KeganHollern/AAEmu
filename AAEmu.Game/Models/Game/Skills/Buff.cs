using AAEmu.Commons.Network;
using AAEmu.Game.Core.Managers;
using AAEmu.Game.Core.Packets.G2C;
using AAEmu.Game.Models.Game.Char;
using AAEmu.Game.Models.Game.Skills.Buffs;
using AAEmu.Game.Models.Game.Skills.Templates;
using AAEmu.Game.Models.Game.Units;
using AAEmu.Game.Models.StaticValues;
using AAEmu.Game.Models.Tasks.Skills;
using NLog;

namespace AAEmu.Game.Models.Game.Skills;

public enum EffectState
{
    Created,
    Acting,
    Finishing,
    Finished
}

public class Buff
{
    protected static Logger Logger = LogManager.GetCurrentClassLogger();

    private readonly object _lock = new();
    private int _count;
    private bool _closedByGliderLanding;

    public uint Index { get; set; }
    public Skill Skill { get; set; }
    internal bool IsItemProc { get; set; }
    internal byte ItemProcLevel { get; set; }
    internal AAEmu.Game.Models.Game.Duels.Duel DuelContext { get; private set; }
    // public EffectTemplate Template { get; set; }
    public BuffTemplate Template { get; set; }
    public Unit Caster { get; set; }
    public SkillCaster SkillCaster { get; set; }
    public BaseUnit Owner { get; set; }
    public EffectState State { get; set; }
    private bool _inUse;
    public bool InUse
    {
        get => _inUse;
        set
        {
            if (_inUse != value && Template is { } template &&
                (template.FallDamageImmune || template.Gliding) && Owner is Unit unit)
                unit.FallMovement.Reset();
            if (value && !_inUse && Template?.Gliding == true && Owner is Character player)
            {
                _closedByGliderLanding = false;
                player.CancelGliderLanding();
            }
            _inUse = value;
        }
    }
    public int Duration { get; set; }
    public double Tick { get; set; }
    public DateTime StartTime { get; set; }
    public DateTime EndTime { get; set; }
    public int Charge { get; set; }
    public bool Passive { get; set; }
    public uint AbLevel { get; set; }
    public BuffEvents Events { get; }
    public BuffTriggersHandler Triggers { get; }
    public Dictionary<uint, FactionsEnum> saveFactions { get; set; }

    public Buff(IBaseUnit owner, IBaseUnit caster, SkillCaster skillCaster, BuffTemplate template, Skill skill, DateTime time)
    {
        Owner = (BaseUnit)owner;
        Caster = caster as Unit;
        SkillCaster = skillCaster;
        Template = template;
        Skill = skill;
        IsItemProc = skill?.IsItemProc == true;
        ItemProcLevel = IsItemProc ? skill.Level : (byte)0;
        DuelContext = skill?.DuelContext ?? DuelManager.Instance.GetActiveDuel(Caster);
        StartTime = time;
        EndTime = DateTime.MinValue;
        AbLevel = 1;
        Events = new BuffEvents();
        Triggers = new BuffTriggersHandler(this);
        saveFactions = [];
    }

    public void UpdateEffect()
    {
        Template.Start(Caster, Owner, this);
        if (Duration == 0)
            Duration = Template.GetDuration(AbLevel);
        if (StartTime == DateTime.MinValue)
        {
            StartTime = DateTime.UtcNow;
            EndTime = StartTime.AddMilliseconds(Duration);
        }

        Tick = Template.GetTick();

        if (Tick > 0)
        {
            var time = GetTimeLeft();
            if (time > 0)
                _count = (int)(time / Tick + 0.5f + 1);
            else
                _count = -1;
            EffectTaskManager.Instance.AddDispelTask(this, GetNextEffectDelay());
        }
        else
            EffectTaskManager.Instance.AddDispelTask(this, GetNextEffectDelay());
    }

    public void ScheduleEffect(bool replace)
    {
        switch (State)
        {
            case EffectState.Created:
                {
                    State = EffectState.Acting;

                    Template.Start(Caster, Owner, this);

                    if (Duration == 0)
                        Duration = Template.GetDuration(AbLevel);
                    if (StartTime == DateTime.MinValue)
                    {
                        StartTime = DateTime.UtcNow;
                        EndTime = StartTime.AddMilliseconds(Duration);
                    }

                    Tick = Template.GetTick();

                    if (Tick > 0)
                    {
                        var time = GetTimeLeft();
                        if (time > 0)
                            _count = (int)(time / Tick + 0.5f + 1);
                        else
                            _count = -1;
                        EffectTaskManager.Instance.AddDispelTask(this, GetNextEffectDelay());
                    }
                    else
                        EffectTaskManager.Instance.AddDispelTask(this, GetNextEffectDelay());

                    if (Template.FactionId > 0 && Owner is Unit owner)
                    {
                        Logger.Info($"Buff: buff={Template.BuffId}:{Index}, owner={owner.TemplateId}:{owner.ObjId}");
                        owner.SetFaction(Template.FactionId);
                    }
                    return;
                }
            case EffectState.Acting:
                {
                    // A shortened final delay only expires the buff. It must not add
                    // a periodic effect unless the duration ends on a full tick.
                    var tickDue = Duration == 0 || GetTimeLeft() > 0 || (Tick > 0 && Duration % Tick == 0);
                    if (_count == -1)
                    {
                        if (Template.OnActionTime && tickDue)
                        {
                            if (TryPayTickManaCost())
                                Template.TimeToTimeApply(Caster, Owner, this);
                            if (Duration == 0 || GetTimeLeft() > 0)
                                return;
                        }
                    }
                    else if (_count > 0)
                    {
                        _count--;
                        if (Template.OnActionTime && _count > 0 && tickDue)
                        {
                            if (TryPayTickManaCost())
                                Template.TimeToTimeApply(Caster, Owner, this);
                            if (Duration == 0 || GetTimeLeft() > 0)
                                return;
                        }
                    }

                    //Buff seems to come to natural expiration here
                    //Events.OnTimeout(this, new OnTimeoutArgs());
                    State = EffectState.Finishing;
                    break;
                }
        }

        if (State == EffectState.Finishing)
        {
            State = EffectState.Finished;
            InUse = false;
            StopEffectTask(replace);
        }
    }

    internal bool TryFinishGliderLanding() => StopEffectTask(false, gliderLanding: true);

    internal void ApplyRefreshState(Buff newBuff, DateTime now)
    {
        var remaining = GetTimeLeft();
        Charge = newBuff.Charge;
        AbLevel = newBuff.AbLevel;
        Caster = newBuff.Caster;
        SkillCaster = newBuff.SkillCaster;
        Skill = newBuff.Skill;
        IsItemProc = newBuff.IsItemProc;
        ItemProcLevel = newBuff.ItemProcLevel;
        DuelContext = newBuff.DuelContext;
        StartTime = now;
        Duration = Template.StackRule == BuffStackRule.Extend
            ? newBuff.Duration + (int)remaining : newBuff.Duration;
        EndTime = StartTime.AddMilliseconds(Duration);
    }

    private bool TryPayTickManaCost()
    {
        var cost = Template.TickManaCost;
        if (cost <= 0)
            return true;
        if (Owner is not Unit unit || unit.IsDead || unit.Mp < cost)
            return false;

        unit.Mp -= cost;
        unit.BroadcastPacket(new SCUnitPointsPacket(unit.ObjId, unit.Hp, unit.Mp), true);
        return true;
    }

    public void OverwriteWith(Buff newBuff)
    {
        lock (_lock)
        {
            var previousCaster = Caster;
            ApplyRefreshState(newBuff, DateTime.UtcNow);
            if (Template.RemoveOnSourceDead && !ReferenceEquals(previousCaster, Caster))
            {
                (previousCaster as Unit)?.UnregisterSourceDeathBuff(this);
                if (Caster is Unit newSource && !newSource.RegisterSourceDeathBuff(this))
                {
                    Exit(false);
                    return;
                }
            }

            // Remove any tasks associated with this buff using a predicate.
            TaskManager.Instance.RemoveTasks(task =>
            {
                if (task is DispelTask dt && dt.Effect.Target is Buff buff)
                {
                    // Remove tasks if they are for this buff.
                    return buff == this;
                }
                return false;
            });
            SetInUse(true, true);
        }
    }
    public void Exit(bool replace = false)
    {
        if (State == EffectState.Finished)
            return;
        if (State != EffectState.Created)
        {
            State = EffectState.Finishing;
            ScheduleEffect(replace);
        }
        else
            State = EffectState.Finishing;
    }

    private bool StopEffectTask(bool replace, bool gliderLanding = false)
    {
        lock (_lock)
        {
            // A normal exit can already be waiting on this lock when the landing closes the flight.
            if (_closedByGliderLanding)
                return false;
            if (gliderLanding)
            {
                if (!InUse || State != EffectState.Acting)
                    return false;
                State = EffectState.Finished;
                InUse = false;
                _closedByGliderLanding = true;
            }
            else
                Events.OnTimeout(this, new OnTimeoutArgs());
            Triggers.UnsubscribeEvents(!gliderLanding);
            if (Template.RemoveOnSourceDead)
                (Caster as Unit)?.UnregisterSourceDeathBuff(this);
            Owner.Buffs.RemoveEffect(this);
            Template.Dispel(Caster, Owner, this, replace);

            if (Template.FactionId > 0 && Owner is NPChar.Npc npc)
            {
                npc.SetFaction(npc.Template.FactionId);
            }
            else if (Template.FactionId > 0 && Owner is Unit owner)
            {
                owner.SetFaction(saveFactions[owner.Id]);
                saveFactions.Remove(owner.Id);
            }
            return true;
        }
    }

    public void SetInUse(bool inUse, bool update)
    {
        InUse = inUse;
        if (update)
            UpdateEffect();
        else if (inUse)
            ScheduleEffect(false);
        else if (State != EffectState.Finished)
        {
            State = EffectState.Finishing;
            StopEffectTask(false);
        }
    }

    public bool IsEnded()
    {
        return State == EffectState.Finished || State == EffectState.Finishing;
    }

    public double GetTimeLeft()
    {
        if (Duration == 0)
            return -1;
        var time = (long)(StartTime.AddMilliseconds(Duration) - DateTime.UtcNow).TotalMilliseconds;
        return time > 0 ? time : 0;
    }

    internal double GetNextEffectDelay() => GetNextEffectDelay(DateTime.UtcNow);

    internal double GetNextEffectDelay(DateTime now)
    {
        if (Duration == 0)
            return Tick > 0 ? Tick : -1;

        // For example, a 30-second buff with a 25-second tick needs its last
        // callback after 5 seconds, not after another complete 25-second tick.
        var remaining = Math.Max(0, (long)(StartTime.AddMilliseconds(Duration) - now).TotalMilliseconds);
        return Tick > 0 ? Math.Min(Tick, remaining) : remaining;
    }

    public uint GetTimeElapsed()
    {
        var time = (uint)(DateTime.UtcNow - StartTime).TotalMilliseconds;
        return time > 0 ? time : 0;
    }

    public void WriteData(PacketStream stream)
    {
        stream.WritePisc(Charge, Duration / 10, 0, (long)(Template.Tick / 10));
    }

    /// <summary>
    /// Consumes as much charge as possible. Remainder is returned
    /// </summary>
    /// <param name="value"></param>
    /// <returns></returns>
    public int ConsumeCharge(int value)
    {
        var newCharge = Math.Max(0, Charge - value);
        value = Math.Max(0, value - Charge);
        Charge = newCharge;

        if (Charge <= 0)
        {
            Exit(false);
        }

        return value;
    }
}
