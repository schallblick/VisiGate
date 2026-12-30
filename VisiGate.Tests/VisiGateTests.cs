using VisiGate.Models;
using VisiGate.Services;
using Xunit;

namespace VisiGate.Tests;

public sealed class VisiGateTests
{
    [Fact]
    public void UpgradeReadinessSimulator_Computes2HAverageIlvlAndSimulatesMinimumUpgrades()
    {
        // WAR (2-handed axe): Weapon counts twice (12 slots total)
        // 10 armor/acc slots at 760 + 2*Weapon(780) = 9160 / 12 = 763
        var slots = new Dictionary<string, uint>
        {
            ["Weapon"] = 780,
            ["Head"] = 760,
            ["Body"] = 760,
            ["Hands"] = 760,
            ["Legs"] = 760,
            ["Feet"] = 760,
            ["Ears"] = 760,
            ["Neck"] = 760,
            ["Wrists"] = 760,
            ["RingLeft"] = 760,
            ["RingRight"] = 760,
        };

        var avg = UpgradeReadinessSimulator.ComputeAverageItemLevel(slots, weaponIsTwoHanded: true);
        Assert.Equal(763, avg);

        var snapshot = new VisiBiSUpgradeSnapshot(
            JobAbbreviation: "WAR",
            SetName: "7.5 WAR BiS",
            Upgrades:
            [
                new(1, "Body", 101, "BiS Body", 760, 790, 30, IsLongTermRelic: false, CanAffordNow: true, "Tomes"),
                new(2, "Legs", 102, "BiS Legs", 760, 790, 30, IsLongTermRelic: false, CanAffordNow: false, "Raid"),
                new(3, "Head", 103, "BiS Head", 760, 790, 30, IsLongTermRelic: false, CanAffordNow: false, "Tomes"),
                new(4, "Weapon", 104, "Relic Axe", 780, 795, 15, IsLongTermRelic: true, CanAffordNow: false, "Relic"),
            ]);

        // Need iLvl 770 -> +30 + +30 + +30 = +90 total -> (9160+90)/12 = 770 (3 non-relic upgrades, skipping Relic!)
        var sim = UpgradeReadinessSimulator.SimulateToReachItemLevel(slots, weaponIsTwoHanded: true, targetItemLevel: 770, snapshot);

        Assert.NotNull(sim);
        Assert.True(sim.CanReachTarget);
        Assert.Equal(763, sim.CurrentAverageItemLevel);
        Assert.Equal(770, sim.ProjectedAverageItemLevel);
        Assert.Equal(3, sim.RequiredUpgrades.Count);
        Assert.DoesNotContain(sim.RequiredUpgrades, u => u.IsLongTermRelic);
    }

    [Fact]
    public void UpgradeReadinessSimulator_Computes1HPlusShieldAverageIlvl()
    {
        // PLD (1H sword + shield): all 12 slots counted individually
        var slots = new Dictionary<string, uint>
        {
            ["Weapon"] = 795,
            ["OffHand"] = 795,
            ["Head"] = 790,
            ["Body"] = 790,
            ["Hands"] = 790,
            ["Legs"] = 790,
            ["Feet"] = 790,
            ["Ears"] = 790,
            ["Neck"] = 790,
            ["Wrists"] = 790,
            ["RingLeft"] = 790,
            ["RingRight"] = 790,
        };

        var avg = UpgradeReadinessSimulator.ComputeAverageItemLevel(slots, weaponIsTwoHanded: false);
        Assert.Equal(790, avg);
    }

    [Fact]
    public void LearningIlvlCalculator_ExtractsOnlineBaselineAndComputesRecommendations()
    {
        const string indexJson = """
            {
              "fileName": "work",
              "type": "dir",
              "children": [
                {
                  "fileName": "dnc",
                  "type": "dir",
                  "children": [
                    {
                      "fileName": "baseline",
                      "type": "dir",
                      "children": [
                        { "fileName": "770.json", "type": "file", "contentName": "DNC Baseline 770" }
                      ]
                    }
                  ]
                }
              ]
            }
            """;

        var extracted = LearningIlvlCalculator.ExtractHighestBaselineIlvl(indexJson);
        Assert.Equal(770, extracted);

        var savageDuty = new DutyCatalogEntry(
            1, 1, "AAC Heavyweight M1 (Savage)", DutyCategory.Savage,
            RouletteFlags.None, 5, "Dawntrail", 100, 760, 0, true, true, null, null, null, []);

        var rec = LearningIlvlCalculator.ComputeRecommendation(savageDuty, latestExpansionId: 5, extracted, "XIVGear Baseline");
        Assert.Equal(760, rec.MinEntryItemLevel);
        Assert.Equal(770, rec.RecommendedLearningItemLevel);

        var ultDuty = new DutyCatalogEntry(
            2, 2, "Futures Rewritten (Ultimate)", DutyCategory.Ultimate,
            RouletteFlags.None, 5, "Dawntrail", 100, 730, 735, true, true, null, null, null, []);

        var ultRec = LearningIlvlCalculator.ComputeRecommendation(ultDuty, latestExpansionId: 5, extracted, "XIVGear Baseline");
        Assert.Equal(735, ultRec.RecommendedLearningItemLevel);
    }

    [Fact]
    public void WikiUnlockParser_ParsesReqQuestReqOtherAndRedirects()
    {
        const string mediaWikiJson = """
            {
              "query": {
                "normalized": [
                  { "from": "the Gilded Araya", "to": "The Gilded Araya" }
                ],
                "redirects": [
                  { "from": "The Gilded Araya", "to": "The Gilded Araya" }
                ],
                "pages": {
                  "1001": {
                    "title": "AAC Cruiserweight M1",
                    "revisions": [
                      {
                        "slots": {
                          "main": {
                            "*": "{{Duty infobox\n| name = AAC Cruiserweight M1\n| req-quest = The Dancing King\n}}"
                          }
                        }
                      }
                    ]
                  },
                  "1002": {
                    "title": "AAC Cruiserweight M1 (Savage)",
                    "revisions": [
                      {
                        "slots": {
                          "main": {
                            "*": "{{Duty infobox\n| name = AAC Cruiserweight M1 (Savage)\n| req-other = Talk to [[Gabbro]] after completing {{i|The Lone Wolf}}\n}}"
                          }
                        }
                      }
                    ]
                  },
                  "1003": {
                    "title": "The Gilded Araya",
                    "revisions": [
                      {
                        "slots": {
                          "main": {
                            "*": "{{Duty infobox\n| req-quest = [[Gentlemen at Heart (quest)|Gentlemen at Heart]]\n}}"
                          }
                        }
                      }
                    ]
                  }
                }
              }
            }
            """;

        var now = DateTimeOffset.UtcNow;
        var parsed = WikiUnlockParser.ParseMediaWikiBatchResponse(
            mediaWikiJson,
            ["AAC Cruiserweight M1", "AAC Cruiserweight M1 (Savage)", "the Gilded Araya"],
            now);

        Assert.Equal(3, parsed.Count);

        Assert.Equal("The Dancing King", parsed["AAC Cruiserweight M1"].QuestName);
        Assert.Equal("Complete quest: The Dancing King", parsed["AAC Cruiserweight M1"].UnlockRequirementText);

        var savage = parsed["AAC Cruiserweight M1 (Savage)"];
        Assert.Equal("The Lone Wolf", savage.QuestName);
        Assert.Equal("Gabbro", savage.NpcHint);
        Assert.Equal("Talk to Gabbro after completing The Lone Wolf", savage.UnlockRequirementText);

        Assert.Equal("Gentlemen at Heart", parsed["the Gilded Araya"].QuestName);
    }

    [Fact]
    public void WikiUnlockParser_IgnoresNamedTemplateParamsLikeWrapTrue()
    {
        var now = DateTimeOffset.UtcNow;

        var dancingMad = WikiUnlockParser.ParseDutyWikitext(
            "Dancing Mad (Ultimate)",
            "{{Duty infobox\n| req-other = Talk to the [[Wandering Minstrel]] in [[Tuliyollal]] after completing {{i|AAC Heavyweight M4 (Savage)|wrap=true}}\n}}",
            now);

        Assert.Equal("Talk to the Wandering Minstrel in Tuliyollal after completing AAC Heavyweight M4 (Savage)", dancingMad.UnlockRequirementText);
        Assert.DoesNotContain("wrap=true", dancingMad.UnlockRequirementText, StringComparison.OrdinalIgnoreCase);

        var sphene = WikiUnlockParser.ParseDutyWikitext(
            "The Minstrel's Ballad: Sphene's Burden",
            "{{Duty infobox\n| req-other = Talk to the [[Wandering Minstrel]] in [[Tuliyollal]] after completing {{i|Dawntrail (Quest)}}\n}}",
            now);

        Assert.Equal("Dawntrail", sphene.QuestName);
        Assert.Equal("Talk to the Wandering Minstrel in Tuliyollal after completing Dawntrail", sphene.UnlockRequirementText);
    }

    [Fact]
    public void EvaluatedDuty_NavigationTargetPrefersActiveQuestObjectiveOverIssuerAndUnlockNpc()
    {
        var issuerLoc = new QuestLocationInfo(1, "Yaana", "Solution Nine", 1186, 859, default, 10.0f, 10.0f, [new(217, "Solution Nine", null, null)]);
        var objectiveLoc = new QuestLocationInfo(2, "Arcadion Attendant", "Solution Nine", 1186, 859, default, 20.5f, 15.2f, [new(217, "Solution Nine", null, null)]);
        var npcLoc = new QuestLocationInfo(3, "Gabbro", "Solution Nine", 1186, 859, default, 22.3f, 17.1f, [new(217, "Solution Nine", null, null)]);

        var step = new QuestChainStep(70826, "The Dancing King", 100, false, issuerLoc);
        var activeStep = new EvaluatedQuestStep(step, QuestStepState.Accepted, CurrentSequence: 255, ActiveObjectiveText: "Speak with Yaana.", ActiveObjectiveLocation: objectiveLoc);

        Assert.True(activeStep.IsReadyToTurnIn);
        Assert.Equal(objectiveLoc, activeStep.BestLocation);

        var duty = new DutyCatalogEntry(
            1019, 30145, "AAC Cruiserweight M1", DutyCategory.NormalRaid,
            RouletteFlags.NormalRaids, 5, "Dawntrail", 100, 715, 0, false, true,
            null, null, 70826, [step], UnlockNpcLocation: npcLoc, UnlockSource: UnlockSourceKind.LuminaQuest);

        var rec = new LearningItemLevelRecommendation(715, 715, "Min Entry", "");
        var eval = new EvaluatedDuty(
            duty, IsUnlocked: true, IsCleared: false, PrerequisiteCleared: true,
            CurrentJobLevel: 100, CurrentAverageItemLevel: 740, ItemLevelShortfall: 0,
            LearningRecommendation: rec, LearningItemLevelShortfall: 0,
            Readiness: DutyReadinessStatus.ReadyNow,
            EntryUpgradeSimulation: null, LearningUpgradeSimulation: null,
            QuestChain: [activeStep], NextQuestToPickUp: activeStep, ActiveQuestInLog: activeStep);

        var nav = eval.GetActionableNavigationTarget();
        Assert.NotNull(nav);
        Assert.Equal(objectiveLoc, nav.Value.Location);
        Assert.Equal("The Dancing King", nav.Value.Label);

        // When locked with no quest chain, falls back to CustomTalk UnlockNpcLocation (e.g. Gabbro / Wandering Minstrel)
        var savageDuty = duty with { Name = "AAC Cruiserweight M1 (Savage)", UnlockQuestChain = [], DirectUnlockQuestId = null };
        var savageEval = eval with { Duty = savageDuty, IsUnlocked = false, QuestChain = [], NextQuestToPickUp = null, ActiveQuestInLog = null };
        var savageNav = savageEval.GetActionableNavigationTarget();
        Assert.NotNull(savageNav);
        Assert.Equal(npcLoc, savageNav.Value.Location);
    }

    [Fact]
    public void LearningIlvlCalculator_SupportsEvercoldAndFourDigitItemLevels()
    {
        const string evercoldIndexJson = """
            {
              "fileName": "work",
              "type": "dir",
              "children": [
                {
                  "fileName": "bst",
                  "type": "dir",
                  "children": [
                    {
                      "fileName": "baseline",
                      "type": "dir",
                      "children": [
                        { "fileName": "910.json", "type": "file", "contentName": "Bastion Baseline 910" },
                        { "fileName": "1020.json", "type": "file", "contentName": "Zephyr Prog iLvl 1020" }
                      ]
                    }
                  ]
                }
              ]
            }
            """;

        var extracted = LearningIlvlCalculator.ExtractHighestBaselineIlvl(evercoldIndexJson);
        Assert.Equal(1020, extracted);

        var evercoldSavage = new DutyCatalogEntry(
            2001, 30200, "Evercold Tier 1 (Savage)", DutyCategory.Savage,
            RouletteFlags.None, 6, "Evercold", 110, 1010, 0, true, true, null, null, null, []);

        var rec = LearningIlvlCalculator.ComputeRecommendation(evercoldSavage, latestExpansionId: 6, extracted, "XIVGear Baseline");
        Assert.Equal(1010, rec.MinEntryItemLevel);
        Assert.Equal(1020, rec.RecommendedLearningItemLevel);
        Assert.Contains("seasonal", rec.AdviceNote, StringComparison.OrdinalIgnoreCase);
    }

    [Theory]
    [InlineData("\n")]
    [InlineData("\r\n")]
    public void WikiUnlockParser_EmptyReqQuestDoesNotCaptureNextLine(string newline)
    {
        var now = DateTimeOffset.UtcNow;

        var withoutOther = WikiUnlockParser.ParseDutyWikitext(
            "The Wreath of Snakes (Extreme)",
            string.Join(newline, "{{Duty infobox", "| req-quest = ", "| patch = 4.5", "}}"),
            now);

        Assert.Null(withoutOther.QuestName);
        Assert.Null(withoutOther.UnlockRequirementText);
        Assert.False(withoutOther.HasUsefulData);

        var withOther = WikiUnlockParser.ParseDutyWikitext(
            "AAC Cruiserweight M1 (Savage)",
            string.Join(newline, "{{Duty infobox", "| req-quest =", "| req-other = Talk to [[Gabbro]] after completing {{i|The Lone Wolf}}", "| patch = 7.2", "}}"),
            now);

        Assert.Equal("The Lone Wolf", withOther.QuestName);
        Assert.Equal("Talk to Gabbro after completing The Lone Wolf", withOther.UnlockRequirementText);
    }

    [Fact]
    public void AetheryteLocator_OrdersByDistanceWithUnknownPositionsLast()
    {
        AetherytePoint far = new(1, "Far", 1000f, 0f);
        AetherytePoint near = new(2, "Near", 40f, 30f);
        AetherytePoint unknownA = new(3, "Unknown A", null, null);
        AetherytePoint unknownB = new(4, "Unknown B", null, null);

        Assert.Equal([near, far, unknownA, unknownB], AetheryteLocator.OrderByDistance([unknownA, far, unknownB, near], 0f, 0f));
        Assert.Equal([far, near], AetheryteLocator.OrderByDistance([near, far], 990f, 0f));

        // Without any positions the original order is kept
        Assert.Equal([unknownB, unknownA], AetheryteLocator.OrderByDistance([unknownB, unknownA], 0f, 0f));
        Assert.Equal([far], AetheryteLocator.OrderByDistance([far], 0f, 0f));
        Assert.Empty(AetheryteLocator.OrderByDistance([], 0f, 0f));
    }

    [Fact]
    public void AetheryteLocator_FallsBackToAssignedAetheryteOnlyWhenZoneHasNone()
    {
        AetherytePoint near = new(1, "Near", 10f, 10f);
        AetherytePoint far = new(2, "Far", 1000f, 10f);
        AetherytePoint assigned = new(3, "Assigned", 500f, 0f);
        AetherytePoint second = new(4, "Second", 400f, 0f);
        AetherytePoint third = new(5, "Third", 0f, 0f);
        var zones = new Dictionary<uint, List<AetherytePoint>> { [100] = [far, near], [200] = [third, second, assigned] };

        var own = AetheryteLocator.FindForTarget(zones, 100, 0f, 0f, 3, 200);
        Assert.Equal([near, far], own.Aetherytes);
        Assert.False(own.OutsideZone);

        // The target's own coordinates are from another map, so they must not affect the order
        var fallback = AetheryteLocator.FindForTarget(zones, 300, 0f, 0f, 3, 200);
        Assert.Equal([assigned, second, third], fallback.Aetherytes);
        Assert.True(fallback.OutsideZone);

        Assert.Empty(AetheryteLocator.FindForTarget(zones, 300, 0f, 0f, 0, 0).Aetherytes);
        Assert.Empty(AetheryteLocator.FindForTarget(zones, 300, 0f, 0f, 99, 200).Aetherytes);
    }

    [Theory]
    [InlineData(1024, 100, 0, 0f)]
    [InlineData(1224, 200, 0, 100f)]
    [InlineData(824, 100, 50, -250f)]
    [InlineData(1124, 0, 0, 100f)]
    public void AetheryteLocator_ConvertsMarkerToWorld(short marker, ushort sizeFactor, short offset, float expected) =>
        Assert.Equal(expected, AetheryteLocator.MarkerToWorld(marker, sizeFactor, offset), 3);
}
