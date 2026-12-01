using AAEmu.Game.Core.Managers;
using AAEmu.Game.Core.Network.Game;
using AAEmu.Game.Models.Game.AI.v2.AiCharacters;
using AAEmu.Game.Models.Game.NPChar;
using AAEmu.Game.Models.Game.Skills;
using AAEmu.Game.Models.Game.Skills.Plots;
using AAEmu.Game.Models.Game.Skills.Plots.Tree;
using AAEmu.Game.Models.Game.Skills.Static;
using AAEmu.Game.Models.Game.Skills.Templates;
using AAEmu.Game.Models.Game.TowerDefs;
using AAEmu.Game.Models.Game.Units;
using AAEmu.Commons.Utils;
using AAEmu.Game.Core.Managers.World;
using System.Reflection;

namespace AAEmu.UnitTests.Game.Models.Game.Skills;

[NotInParallel]
public sealed class RiftPlotTests
{
    private static readonly FieldInfo WorldInstanceField = typeof(Singleton<WorldManager>)
        .GetField("s_instance", BindingFlags.NonPublic | BindingFlags.Static)!;
    private object _previousWorldManager;

    [Before(Test)]
    public void SetUp()
    {
        _previousWorldManager = WorldInstanceField.GetValue(null);
        WorldInstanceField.SetValue(null, new WorldManager(null, null, null, null, null));
    }

    [After(Test)]
    public void TearDown() => WorldInstanceField.SetValue(null, _previousWorldManager);

    [Test]
    [Arguments(true, false, true)]
    [Arguments(false, false, true)]
    [Arguments(true, true, false)]
    [Arguments(false, true, false)]
    public async Task FlytrapIdleTransitions_CancelOnlyAiChosenSkillsAndPreserveAuthoredPlots(
        bool eventOwned, bool isAiChosen, bool keepPlot)
    {
        var npc = new WaveController { ObjId = 100, TemplateId = 8052, Template = new NpcTemplate() };
        npc.Template.BindSkills([new NpcSkill { SkillId = 15298, SkillUseCondition = SkillUseConditionKind.OnSpawn }]);
        var ai = new FlytrapAiCharacter { Owner = npc };
        npc.Ai = ai;
        ai.Start();
        if (eventOwned)
            npc.TowerDefenseSpawnToken = new("occurrence", "rift.crimson.ynystere", "ynystere-1", 1, 1, "wave");
        var skill = new Skill(new SkillTemplate { Id = 15298, PlotOnly = true }) { IsAiChosen = isAiChosen };

        // The controller enters idle, then holds position.
        // Authored/scripted plots (IsAiChosen=false) survive both transitions; AI-chosen skills are cancelled.
        var idle = Plot.PrepareRun(npc, null, npc, null, null, skill);
        ai.GoToIdle();
        await Assert.That(idle.CancellationRequested()).IsEqualTo(!keepPlot);
        var hold = Plot.PrepareRun(npc, null, npc, null, null, skill);
        ai.GoToDefaultBehavior();
        await Assert.That(hold.CancellationRequested()).IsEqualTo(!keepPlot);

        // Explicit full InterruptSkills() still cancels authored plots (e.g. stun/death/despawn).
        npc.InterruptSkills();
        await Assert.That(hold.CancellationRequested()).IsTrue();
    }

    [Test]
    [Arguments(SkillUseConditionKind.InCombat, true)]
    [Arguments(SkillUseConditionKind.InAlert, true)]
    [Arguments(SkillUseConditionKind.OnSpawn, false)]
    [Arguments(SkillUseConditionKind.InIdle, false)]
    [Arguments(SkillUseConditionKind.OnDeath, false)]
    [Arguments(SkillUseConditionKind.OnDespawn, false)]
    public async Task GetNpSkillTemplate_MarksOnlyInCombatAndInAlertAsAiChosen(
        SkillUseConditionKind condition, bool expectedAiChosen)
    {
        var manager = new SkillManager(null, null);
        typeof(SkillManager).GetField("_skills", BindingFlags.Instance | BindingFlags.NonPublic)!
            .SetValue(manager, new Dictionary<uint, SkillTemplate>
            {
                [15298] = new() { Id = 15298, IgnoreGlobalCooldown = true }
            });

        var skill = manager.GetNpSkillTemplate(new NpcSkill { SkillId = 15298, SkillUseCondition = condition });

        await Assert.That(skill).IsNotNull();
        await Assert.That(skill.IsAiChosen).IsEqualTo(expectedAiChosen);
    }

    [Test]
    public async Task UpdateTargetInfo_RetailCrimsonLaunchImpactSummon_PreservesSkyfallAndLanding()
    {
        // compact plot 143: 1241 -> 1249 -> 1242. The sibling branch uses the same selectors.
        var caster = new Npc { ObjId = 8052 };
        caster.Transform.Local.SetPosition(21382f, 12611f, 300f);
        var skill = new Skill(new SkillTemplate { Id = 15298, TargetRelation = SkillTargetRelation.Any });
        var state = new PlotState(caster, null, caster, null, null, skill);
        var launch = Node(caster, caster);
        launch.UpdateTargetInfo(new PlotEventTemplate
        {
            Id = 1241, SourceUpdateMethodId = 3, TargetUpdateMethodId = 7,
            TargetUpdateMethodParam3 = 15000
        }, state);
        var impact = Node(launch.Source, launch.Target);
        impact.UpdateTargetInfo(new PlotEventTemplate
        {
            Id = 1249, SourceUpdateMethodId = 4, TargetUpdateMethodId = 7,
            TargetUpdateMethodParam4 = 500000
        }, state);
        var summon = Node(impact.Source, impact.Target);
        summon.UpdateTargetInfo(new PlotEventTemplate
        {
            Id = 1242, SourceUpdateMethodId = 3, TargetUpdateMethodId = 4
        }, state);

        await Assert.That(launch.Target.Transform.World.Position.Z).IsEqualTo(300f);
        await Assert.That(impact.Source).IsSameReferenceAs(launch.Target);
        await Assert.That(impact.Target.Transform.World.Position.Z).IsEqualTo(223f);
        await Assert.That(impact.Target.Transform.World.Position.X).IsEqualTo(launch.Target.Transform.World.Position.X);
        await Assert.That(impact.Target.Transform.World.Position.Y).IsEqualTo(launch.Target.Transform.World.Position.Y);
        await Assert.That(summon.Target).IsSameReferenceAs(impact.Target);
        await Assert.That(summon.EffectedTargets.Single()).IsSameReferenceAs(impact.Target);
    }

    [Test]
    [Arguments(100000, 400f)]
    [Arguments(-100000, 200f)]
    public async Task ResolvePlotLandHeight_UnrelatedLargeOffset_IsNotAnImpact(int parameter, float expected)
    {
        await Assert.That(PlotTargetInfo.ResolvePlotLandHeight(300f, parameter, 100f)).IsEqualTo(expected);
    }

    private sealed class WaveController : Npc
    {
        public override void BroadcastPacket(GamePacket packet, bool self) { }
    }

    private static PlotTargetInfo Node(BaseUnit source, BaseUnit target) => new(source, target, _ => 223f);
}
