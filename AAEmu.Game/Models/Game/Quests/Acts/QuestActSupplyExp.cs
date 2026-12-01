using AAEmu.Game.Models.Game.Char;
using AAEmu.Game.Models.Game.Quests.Static;
using AAEmu.Game.Models.Game.Quests.Templates;

namespace AAEmu.Game.Models.Game.Quests.Acts;

public class QuestActSupplyExp(QuestComponentTemplate parentComponent) : QuestActTemplate(parentComponent)
{
    public override bool HasSideEffects => true;

    public int Exp { get; set; }

    /// <summary>
    /// Adds Xp
    /// </summary>
    /// <param name="quest"></param>
    /// <param name="questAct"></param>
    /// <param name="currentObjectiveCount"></param>
    /// <returns></returns>
    public override bool RunAct(Quest quest, QuestAct questAct, int currentObjectiveCount)
    {
        // r208022 0x4b1370 returns from the first Reward SupplyExp act (including zero),
        // so quests with duplicate reward exp acts (e.g. quest 6315) only pay once.
        if (questAct?.QuestComponent?.Parent?.ThisStep == QuestComponentKind.Reward)
        {
            var rewardActs = quest?.Template?.GetComponents(QuestComponentKind.Reward)
                .OrderBy(component => component.Id)
                .SelectMany(component => component.ActTemplates)
                ?? questAct.QuestComponent.Template?.ActTemplates
                ?? [];
            var firstRewardExp = rewardActs.OfType<QuestActSupplyExp>().FirstOrDefault();
            if (firstRewardExp != null && !ReferenceEquals(firstRewardExp, this))
                return true;
        }

        Logger.Debug($"{QuestActTemplateName}({DetailId}).RunAct: Quest: {quest.TemplateId}, Owner {quest.Owner.Name} ({quest.Owner.Id}), Exp {Exp}");
        quest.Owner?.AddExp(Exp, true);
        return true;
    }
}
