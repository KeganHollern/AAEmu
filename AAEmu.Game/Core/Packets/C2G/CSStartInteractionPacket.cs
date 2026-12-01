using AAEmu.Commons.Network;
using AAEmu.Game.Core.Network.Game;
using AAEmu.Game.Core.Packets.G2C;
using AAEmu.Game.Models.Game.Char;
using AAEmu.Game.Models.Game.DoodadObj.Static;
using AAEmu.Game.Models.Game.Housing;
using AAEmu.Game.Models.Game.Skills;
using AAEmu.Game.Models.Game.Units;
using AAEmu.Game.Models.StaticValues;

namespace AAEmu.Game.Core.Packets.C2G;

public class CSStartInteractionPacket() : GamePacket(CSOffsets.CSStartInteractionPacket, 1)
{
    public override void Read(PacketStream stream)
    {
        var npcObjId = stream.ReadBc();
        var objId = stream.ReadBc();
        var extraInfo = stream.ReadInt32();
        var pickId = stream.ReadInt32();
        var mouseButton = stream.ReadByte();
        var modifierKeys = stream.ReadInt32();

        Logger.Warn("StartInteraction, NpcObjId: {0}, objId: {1}, extraInfo: {2}, pickId: {3}, mouse: {4}, mods: {5}",
            npcObjId, objId, extraInfo, pickId, mouseButton, modifierKeys);

        var npc = Connection.ActiveChar?.ParentWorld?.GetNpc(npcObjId);
        // r208022 requests the action list before its approach/range check.
        // This discovery response grants no interaction: CSInteractNPC,
        // skill execution, purchases, and mounting validate their own range.
        if (npc != null)
        {
            // The returned skillsList is supposed to be a list of what actions you can take, and the client will
            // use the first one regardless of what you put in there.
            // Also noted is that even when you send a zero (0) skill list back (one skill of 0),
            // it will still use the first action that is prompted to the user. This effectively makes quest NPCS
            // right-clickable as intended
            // This could later be used to implement some of the anti-cheating
            // 0 is the intended default or else quests go wonky

            uint option = 0;
            if (npc.Template.Banker)
                option = SkillsEnum.UseWarehouse; // Open warehouse
            // TODO: fill in the skills and maybe change the order to what it would show in-game
            else if (npc.Template.AbilityChanger)
                option = SkillsEnum.ChangeSkillsets; // Open Skill-Trainer
            else if (npc.Template.Auctioneer)
                option = SkillsEnum.UseAuctioneer; // Open Auctioneer
            else if (npc.Template.Priest)
                option = SkillsEnum.Blessing; // Open Recover-Exp dialog ?
            else if (npc.Template.Repairman)
                option = SkillsEnum.Repair; // Open Repair dialog ?
            else if (npc.Template.Merchant)
                option = SkillsEnum.UseStore; // Open Shop dialog ?
            else if (npc.Template.Stabler)
                option = SkillsEnum.HealPetSWounds; // Open Pet Recovery dialog ?
            else if (npc.Template.Expedition)
                option = SkillsEnum.FormGuild; // Open Repair dialog ?
            else if (npc.Template.RecrutingBattlefieldId > 0)
                option = SkillsEnum.WarSupport; // Open Arena dialog ?
            else if (npc.Template.Blacksmith)
                option = SkillsEnum.ItemFusion; // Open Item Fuse dialog ?

            Connection.ActiveChar.SendPacket(new SCNpcInteractionSkillListPacket(npcObjId, objId, extraInfo,
                pickId, mouseButton, modifierKeys, [option]));
        }

        var character = Connection.ActiveChar;
        var unit = character?.ParentWorld?.GetUnit(npcObjId);
        if (unit is Mate mate)
        {
            // r208022 sends mouse button 3 for a world right-click on the horse itself.
            if (mouseButton == 3 && modifierKeys == 0 && character.ParentWorld.MateManager.TryDismountOwnedDriver(character, mate))
                return;

            character.SendPacket(new SCNpcInteractionSkillListPacket(npcObjId, objId, extraInfo, pickId, mouseButton, modifierKeys, [SkillsEnum.SlaveMounting]));
        }
        else if (unit is House house)
        {
            // r208022 sends CSStartInteraction on house right-click without gating by distance.
            // Enforce the server reach check including garden_radius * scale before answering.
            if (!ServiceInteraction.CanReachHouse(character, house))
                return;

            var skills = GetHouseInteractionSkills(character, house);
            if (skills.Length > 0)
            {
                character.SendPacket(new SCNpcInteractionSkillListPacket(npcObjId, objId, extraInfo,
                    pickId, mouseButton, modifierKeys, skills));
            }
        }
    }

    /// <summary>
    /// Builds the ascending interaction skill list matching r208022 Housing::GetInteractionSkills (0x33d3a0).
    /// The client acts on skill_list[0], so ordering 11001 (Construction Info) before any build-step skill
    /// (11026..18553) opens the construction info window on right-click.
    /// </summary>
    internal static uint[] GetHouseInteractionSkills(Character character, House house)
    {
        var template = house?.Template;
        if (template == null)
            return [];

        if ((house.MaxHp > 0 && house.Hp <= 0) || house.Buffs?.CheckBuff((uint)BuffConstants.RemovalDebuff) == true)
            return [];

        var unfinished = house.CurrentStep >= 0 && (house.AllAction <= 0 || house.CurrentAction < house.AllAction);
        if (template.GuardTowerSettingId != 0)
        {
            // Guard towers never offer 11001/12106. Unfinished towers offer their claim step skill
            // to non-pirate expedition members; finished siege engraving (20866) requires active siege state.
            if (unfinished && character?.Expedition != null && character.Faction?.Id != FactionsEnum.Pirate &&
                template.BuildSteps.TryGetValue(house.CurrentStep, out var towerStep) && towerStep.SkillId != 0)
            {
                return [towerStep.SkillId];
            }

            return [];
        }

        // Demolished ordinary house (OwnerId == 0): no interaction skills.
        if (house.OwnerId == 0)
            return [];

        var skills = new SortedSet<uint>();

        if (unfinished)
        {
            if (template.BuildSteps.TryGetValue(house.CurrentStep, out var step) && step.SkillId != 0)
                skills.Add(step.SkillId);
            skills.Add(SkillsEnum.HouseBuildInfo);
            return [.. skills];
        }

        // Finished ordinary house: offer Details (12106) only when the house does not declare
        // attach point 57 (NamePlate01), whose attached plaque doodad owns the interaction instead.
        var hasNamePlate = template.HasNamePlateAttachPoint ||
                           template.HousingBindingDoodad?.Any(b => b.AttachPointId == AttachPointKind.NamePlate01) == true;
        if (!hasNamePlate)
            skills.Add(SkillsEnum.HouseViewInfo);

        return [.. skills];
    }
}
