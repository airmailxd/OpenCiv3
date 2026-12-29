using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using C7GameData;

namespace C7Engine.AI.Advanced {
	// The Advanced AI's tunable numbers, and the on-trial AI behaviours
	// (AiExperiments switches) it plays with.
	//
	// Four layers, the later winning:
	// - each knob's default, the values training settled on (see
	//   tools/advanced-ai-training and doc/ai-roadmap.md);
	// - the map's profile, the values training settled on for maps like the
	//   game's (see AdvancedProfiles), set once as a game starts or loads;
	// - AI trials' overrides, C7_ADVANCED_TUNING="name=value,...", which is
	//   how training tries changes;
	// - the player's own policy (see AdvancedPolicy), which the model
	//   reviewer adjusts as the game goes (see PolicyReview).
	public static class AdvancedTuning {
		public sealed record Knob(string name, double defaultValue, double step, double min, double max, string meaning) {
			public bool IsBehaviour => step == 1 && min == 0 && max == 1;
		}

		// The on-trial behaviours an Advanced AI may take up; 1 turns one on.
		public static readonly string[] Behaviours = [
			WonderPlanner.Timing, WonderPlanner.Value, "war-production", "war-no-peace",
			"leader-hurry-best", DevelopmentAI.LeanMilitary, PlayerAI.NoAiLuxury, PlayerAI.SnipeWorkers,
			PlayerAI.LuxSliderHigh, SettlerLocationAI.SiteFood, SettlerLocationAI.SiteTight7, SettlerLocationAI.SiteTight12, HumanOpening.Switch, PhasePlan.ConquestSwitch,
			TradeGpt.Switch, DevelopmentAI.RailroadFirst, DevelopmentAI.PhilosophyFirst, EarlyRush.Switch, ArcherRush.Switch,
			PhasePlan.Switch, DevelopmentAI.WorkersOneTwo, GovernmentAI.EarlyGovernment, RuleWeights.ByState,
			GranaryPump.Name, GovernmentAI.RepublicRoute, TechSwap.Switch, TotalWar.Switch,
			LeanGarrison.Switch, GrowToSettle.Switch, PreyWar.Switch, HordeWar.Switch, FastExpand.Switch,
			BuildPlanner.Switch, ResearchPlanner.Switch, Broker.Switch, GovernmentPlanner.Switch, BudgetPlanner.Switch, CitizenPlanner.Switch, Garrisons.Switch, Conquest.Switch, WorkerPlanner.Switch,
			Conquest.SeaSwitch,
		];

		public static readonly IReadOnlyList<Knob> Knobs = [
			new("FocusPoints", 15, 5, 0, 60,
				"How hard the plan's build priorities tilt city production (0 = not at all)."),
			new("TargetStrengthRatio", 1.75, .25, 1, 4,
				"How many times stronger than a neighbour (with its allies) you must be to make it a war target once land runs out."),
			new("ThreatStrengthRatio", 1.75, .25, 1, 4,
				"How many times stronger than you a neighbour must be before you raise defence and keep the peace with it."),
			new("BehindInTechShare", .9, .05, .5, 1,
				"Below this share of the average tech count of the civs you know, science and trade are raised."),
			new("ExpandSettlers", 85, 10, 50, 100,
				"Settler priority (50 neutral, 100 most) while open city sites remain."),
			new("ExpandAggression", -1, 1, -2, 2,
				"War-readiness shift while expanding (-2 most peaceful, 2 most warlike)."),
			new("BuildScience", 55, 10, 0, 100,
				"Science priority at peace with no room left and no easy war target."),
			new("BuildProduction", 65, 10, 0, 100,
				"Production priority at peace with no room left and no easy war target."),
			new("WinningOffense", 80, 10, 50, 100,
				"Offensive unit priority while winning a war."),
			new("PreyAggression", 1, 1, -2, 2,
				"War-readiness shift once a much weaker neighbour is the target."),
			new("PlanEveryTurns", 5, 2, 1, 15,
				"How often, in turns, the rules re-plan (they also re-plan at once on a war, peace or a city won or lost)."),
			new(WonderPlanner.Timing, 0, 1, 0, 1,
				"1: start great wonders only when the city can finish them in good time."),
			new(WonderPlanner.Value, 0, 1, 0, 1,
				"1: value great wonders by what they do for this civ, not culture and happiness alone."),
			new("war-production", 0, 1, 0, 1,
				"1: productive cities build the units a war campaign is short of."),
			new("war-no-peace", 0, 1, 0, 1,
				"1: while your army marches and you are not losing, refuse peace unless offered a city."),
			new("leader-hurry-best", 0, 1, 0, 1,
				"1: great leaders hurry the most valuable building in reach."),
			new(DevelopmentAI.LeanMilitary, 1, 1, 0, 1,
				"1: stop adding soldiers that cost upkeep once cities are guarded."),
			new(PlayerAI.NoAiLuxury, 0, 1, 0, 1,
				"1: don't raise the luxury rate for unhappy cities."),
			new(PlayerAI.SnipeWorkers, 0, 1, 0, 1,
				"1: at war, a spare attacker takes enemy workers and settlers left without a defender nearby."),
			new(PlayerAI.LuxSliderHigh, 1, 1, 0, 1,
				"1: raise the luxury rate until no city is unhappy before using entertainers."),
			new(SettlerLocationAI.SiteFood, 1, 1, 0, 1,
				"1: score city sites food-first."),
			new(SettlerLocationAI.SiteTight7, 1, 1, 0, 1,
				"1: favour city sites within 7 tiles of a city where food is plentiful."),
			new(SettlerLocationAI.SiteTight12, 0, 1, 0, 1,
				"1: favour city sites within 12 tiles of a city where food is plentiful."),
			new(TradeGpt.Switch, 0, 1, 0, 1,
				"1: tech deals with AIs pay gold per turn, and trade on contact or a new tech."),
			new(DevelopmentAI.RailroadFirst, 0, 1, 0, 1,
				"1: value Steam Power highly."),
			new(DevelopmentAI.PhilosophyFirst, 0, 1, 0, 1,
				"1: value Philosophy highly."),
			new(EarlyRush.Switch, 0, 1, 0, 1,
				"1: while expanding, rush a weak enemy city with barracks and about five attackers."),
			new(ArcherRush.Switch, 0, 1, 0, 1,
				"1: early stack of attackers and a defender against a rival city within 10 tiles."),
			new(HumanOpening.Switch, 1, 1, 0, 1,
				"1: shield-timed settlers and workers, one cheap soldier a city, and early scouts while expanding (from the owner's play log)."),
			new(HumanOpening.SlackKnob, 2, 1, 0, 10,
				"human-opening: turns a settler's shields may finish before or after the city has grown to give its citizens."),
			new(HumanOpening.SettlerBonusKnob, 25, 5, 0, 80,
				"human-opening: score added to a settler the city's shields can finish about when it has grown."),
			new(HumanOpening.WorkerBonusKnob, 25, 5, 0, 80,
				"human-opening: score added to a worker while a settler's shields and growth don't line up."),
			new(HumanOpening.LatePenaltyKnob, 30, 5, 0, 80,
				"human-opening: score taken off a settler the city's shields can't finish in time."),
			new(HumanOpening.CitiesKnob, 12, 1, 2, 16,
				"human-opening: garrison rules are loose and soldiers scout while the civ has fewer cities than this."),
			new(HumanOpening.ScoutsKnob, 3, 1, 0, 4,
				"human-opening: soldiers sent exploring instead of waiting to escort settlers."),
			new(PhasePlan.ConquestSwitch, 0, 1, 0, 1,
				"1: expand until the land is full, then muster a large army from half the cities and overload one rival's defences, then consolidate (defence, science, courthouses)."),
			new("ConquestMusterBonus", 60, 10, 0, 120,
				"conquest-phases: score added to an attacker in a muster city while the army musters."),
			new("ConquestOdds", .55, .05, .3, .8,
				"conquest-phases: the army declares war only when a round of our best attacker's has these odds against their best defender fortified in the first city."),
			new("ConquestArmy", 20, 4, 8, 40,
				"conquest-phases: attackers to gather before the war (at least 3 for each defender seen)."),
			new(PhasePlan.Switch, 0, 1, 0, 1,
				"1: play the owner's script: expand toward a rival, muster archers, first war, consolidate."),
			new(GovernmentAI.EarlyGovernment, 0, 1, 0, 1,
				"1: head for the best government early, leaving despotism as soon as it can."),
			new(GovernmentAI.RepublicRoute, 0, 1, 0, 1,
				"1: in Despotism, research Code of Law and Philosophy first and take Republic as Philosophy's free tech."),
			new("PhaseCities", 4, 1, 3, 5,
				"phase-plan: cities to found before mustering."),
			new("PhaseArmy", 9, 1, 6, 16,
				"phase-plan: attackers to gather (one more per difficulty level above Regent, to 12 unless this is higher)."),
			new("PhaseConsolidateTurns", 20, 5, 5, 60,
				"phase-plan: turns to consolidate after a war before mustering again."),
			new(DevelopmentAI.WorkersOneTwo, 1, 1, 0, 1,
				"1: one worker per city while expanding, 1.2 once expansion ends."),
			new(LeanGarrison.Switch, 0, 1, 0, 1,
				"1: interior cities keep 1 defender (2 at war or with an enemy close), border cities 2 (3); the rest go to attackers."),
			new(GrowToSettle.Switch, 0, 1, 0, 1,
				"1: while land is left, a city about to hit its size cap or happiness limit builds settlers and workers instead of growing."),
			new(FastExpand.Switch, 1, 1, 0, 1,
				"1: while land is left and at peace, one defender a city, settlers before buildings, and settlers started before the city has grown for them."),
			new(PreyWar.Switch, 0, 1, 0, 1,
				"1: once land runs out and the plan names a much weaker neighbour as prey, gather a stack, declare and take its cities."),
			new(HordeWar.Switch, 0, 1, 0, 1,
				"1: from about turn 90 (sooner if your fast attacker outclasses a neighbour's defence), mass 12-40 of your best fast attacker and take the best reachable neighbour's cities one after another, razing those you couldn't hold."),
			new(RuleWeights.ByState, 0, 1, 0, 1,
				"1: the seven category weights change with the era, the land left, threats, tech position and missing resources."),
			new("WeightExpansion", 50, 5, 0, 100,
				"Category weight (50 = no change): settler priority and the pull toward war readiness while expanding."),
			new("WeightWorkers", 50, 5, 0, 100,
				"Category weight (50 = no change): workers wanted per city and the worker focus."),
			new("WeightResearch", 50, 5, 0, 100,
				"Category weight (50 = no change): science focus, catching up in techs and how often techs are traded."),
			new("WeightMilitary", 50, 5, 0, 100,
				"Category weight (50 = no change): offensive unit priority and war aggression."),
			new("WeightDiplomacy", 50, 5, 0, 100,
				"Category weight (50 = no change): how often trades and pacts are tried."),
			new("WeightInfrastructure", 50, 5, 0, 100,
				"Category weight (50 = no change): production priority."),
			new("WeightWonders", 50, 5, 0, 100,
				"Category weight (50 = no change): how much great wonders are wanted."),
			new(GranaryPump.Name, 0, 1, 0, 1,
				"1: while expanding, a Granary in the best food city (one per 9 cities), which then pumps settlers and workers."),
			new(TechSwap.Switch, 0, 1, 0, 1,
				"1: swap techs for techs with AIs on first contact and on a new tech, cheap ones as bait, government route first."),
			new(TotalWar.Switch, 0, 1, 0, 1,
				"1: pick one victim, build a big stack, declare, and fight on with no peace until that civ is dead."),
			new(TotalWar.Ratio, 2, .5, 1, 4,
				"Total war: the stack's attack must be this many times the victim's defence near our border before we declare."),
			new(TotalWar.MaxTurns, 120, 20, 40, 300,
				"Total war: turns the war may last before it can be given up (when no city was taken for 30 turns)."),
			new(TotalWar.Rest, 10, 5, 0, 40,
				"Total war: turns of consolidating after a civ is destroyed before the next victim."),
			new(BuildPlanner.Switch, 1, 1, 0, 1,
				"1: cities build what returns the most for its shields, planned together each turn (see BuildPlanner)."),
			new(BuildPlanner.HorizonKnob, 35, 10, 15, 120,
				"planned-builds: the turns over which a build must pay for itself."),
			new(BuildPlanner.SettlerWorthKnob, 450, 50, 50, 800,
				"planned-builds: what a new city is worth, in shields."),
			new(FirstCity.Knob, 2, 1, 0, 3,
				"The most turns the first settler may walk to a place where the capital would make settlers a good deal faster."),
			new(BuildPlanner.ArmyShareKnob, .08, .04, 0, .5,
				"planned-builds: the share of the cities' commerce that may go on soldiers' upkeep at peace."),
			new(BuildPlanner.WarArmyShareKnob, .5, .05, 0, .8,
				"planned-builds: the same while preparing for or at war."),
			new(BuildPlanner.ArmyShieldsKnob, .8, .1, 0, 1,
				"planned-builds: the share of the empire's shields made in the cities that build the army while preparing for or at war."),
			new(BuildPlanner.NearBuildsKnob, 0, .05, 0, 1,
				"planned-builds: how much less a city counts, for each turn's walk to the front, when those are picked."),
			new(BuildPlanner.SoftArmyKnob, .5, .1, 0, 1,
				"planned-builds: what the army is worth to the other cities, beside those."),
			new(BuildPlanner.BarracksKnob, .5, .1, 0, 1,
				"planned-builds: the share of the time a city that builds the army works on it, for the worth of Barracks."),
			new(Garrisons.FrontKnob, 5, 1, 0, 20,
				"planned-guards: how near an enemy city must be for a city to want a second guard, or walls."),
			new(Garrisons.AgeKnob, 1.6, .2, 1, 20,
				"planned-guards: near an enemy city, a guard whose defence times this is less than that of the best we can build only stands in for one."),
			new(Garrisons.KeepKnob, 1, 1, 0, 1,
				"planned-guards: 1: proper defenders with no post are kept, and stand by near the front; 0: let go if they cost upkeep."),
			new(Garrisons.RelieveKnob, 1, 1, 0, 1,
				"planned-guards: 1: the army's idle defenders take the place of attackers who stand in for a guard."),
			new(Garrisons.SecondStandInKnob, 1, 1, 0, 1,
				"planned-guards: 1: attackers also stand in for a second guard, 0: only where the enemy is near."),
			new(Garrisons.MostKnob, 3, 1, 2, 8, "the most guards a city with an enemy's soldiers near it wants"),
			new(Broker.PactKnob, 600, 200, 0, 2000,
				"broker: the most gold paid for a mutual protection pact with a neighbour as strong as we are that we can't fight yet; 0: none is offered."),
			new(Conquest.ArsenalKnob, 0, .25, 0, 3,
				"Conquest: what a shield spent on more soldiers than the plan asks for is worth, while rivals hold land on our continents; 0 nothing."),
			new(Conquest.MobilizesKnob, 1, 1, 0, 2,
				"Conquest: 0: mobilizes as the other AIs do; 1: in a war for which most cities make soldiers anyway; 2: never."),
			new(Conquest.FootingKnob, 4, 2, 0, 40,
				"Conquest: to mobilize, how many turns of all our shields the soldiers still wanted for a war at home must take; 0: any war on a landmass of ours will do."),
			new(Conquest.SeaForceKnob, 1.2, .2, 0, 3,
				"Conquest: how much stronger than the civs on a landmass overseas the soldiers brought there may get; 0: forty attackers at most."),
			new(Conquest.StrikesKnob, 1, 1, 0, 1,
				"Conquest: 1: soldiers with two moves or more storm a city they can reach from ours the same turn, without gathering first."),
			new(Conquest.HuntKnob, .6, .05, 0, 1,
				"Conquest: the chance at which fast soldiers ride out of town at an enemy in the open; 0 never."),
			new(Conquest.BlitzKnob, 0, 1, 0, 1,
				"Conquest: 1: a civ is a victim too if our fast soldiers could take enough of its cities on the first day."),
			new(Conquest.ArmiesKnob, 1, 1, 0, 1,
				"Conquest: 1: great leaders form armies, and once one has won a fight the best city builds the Military Academy and more of them; armies and Tanks go on attacking while they have moves left."),
			new(Conquest.ArmyOddsKnob, .9, .02, .5, .99,
				"Conquest: the least chance to win at which an army attacks: all its members are lost with it."),
			new(Conquest.WatchKnob, 0, .5, 0, 10,
				"Conquest: how much it counts to have the army's idle soldiers spend the night in towns that may be attacked; 0: they wait where the next attack may start."),
			new(Conquest.GunCareKnob, 1, 1, 0, 1,
				"Conquest: 1: siege engines spend no night in the open where anyone could come and take them, unless a defender is by them."),
			new(Conquest.WorkerCoverKnob, 1, 1, 0, 1,
				"Conquest: 1: in a war, defenders with nothing else to do stand by the workers an enemy could come for tonight."),
			new(Conquest.BatteryKnob, 1, 1, 0, 1,
				"Conquest: 1: siege engines that fire over two tiles come by rail, shell a city the same turn and have it stormed; more of them are built."),
			new(Conquest.StrikeOddsKnob, 1.2, .1, .6, 4,
				"Conquest: how many times over the soldiers of such a strike must expect to clear the garrison."),
			new(Conquest.HomeKnob, 1, 1, 0, 1,
				"Conquest: 1: cities on our home landmass come before others while a rival has cities there."),
			new(Conquest.ProtectorsKnob, 1, 1, 0, 1,
				"Conquest: 1: the civs bound to defend a victim count as part of its strength."),
			new(Garrisons.CareKnob, 0, 1, 0, 12,
				"planned-guards: what an up-to-date guard, or walls, is worth beside the shields it saves us by the chance that the city falls without it; 0: guards go by how near an enemy city is."),
			new(Garrisons.SurplusKnob, 1, 1, 0, 1, "whether proper defenders beyond the posts, the army's and a few in reserve are let go when they cost upkeep (1), or kept (0)"),
			new(BuildPlanner.EarlyWorkersKnob, .25, .1, 0, 1.5,
				"planned-builds: the workers for each city that come before more settlers, in an empire of up to five; bigger ones want more."),
			new(ResearchPlanner.Switch, 1, 1, 0, 1,
				"1: research what brings this empire the most for its beakers (see ResearchPlanner)."),
			new(WarPlanner.TechWorthKnob, 1, .5, 0, 10,
				"planned-research: how much the techs for better attackers and siege engines are worth."),
			new(Broker.Switch, 1, 1, 0, 1,
				"1: trade techs, gold and luxuries with every AI every turn (see Broker)."),
			new(GovernmentPlanner.Switch, 1, 1, 0, 1,
				"1: take the government the empire would make the most under (see GovernmentPlanner)."),
			new(BudgetPlanner.Switch, 1, 1, 0, 1,
				"1: set the rates by what each costs, and keep a treasury (see BudgetPlanner)."),
			new(CitizenPlanner.Switch, 1, 1, 0, 1,
				"1: put citizens to work where the city makes the most, growth included, and make scientists of those corruption would waste (see CitizenPlanner)."),
			new(CitizenPlanner.CitizenWorthKnob, .35, .2, 0, 4,
				"planned-citizens: the least one more citizen is worth a turn, in shields."),
			new(BuildPlanner.CommerceWorthKnob, .5, .1, .1, 1.5,
				"planned-builds and planned-citizens: what gold and beakers are worth in shields."),
			new(CitizenPlanner.GrowthWeightKnob, 1, .5, 0, 5,
				"planned-citizens: how much growth counts beside what a city makes now."),
			new(Garrisons.Switch, 1, 1, 0, 1,
				"1: soldiers are posted to cities by a plan for all of them, and none leaves its post (see Garrisons)."),
			new(WorkerPlanner.Switch, 1, 1, 0, 1,
				"1: workers take the jobs that bring the most for their turns, mines and irrigation by what each city can use (see WorkerPlanner)."),
			new(WorkerPlanner.CareKnob, 1, 1, 0, 1,
				"planned-workers: 1: workers keep out of reach of enemies that come by road, or out of a city we can't look into."),
			new(Conquest.Switch, 1, 1, 0, 1,
				"1: conquer the neighbours one after another with stacks of attackers and siege engines (see Conquest)."),
			new(Conquest.SeaSwitch, 1, 1, 0, 1,
				"1: ship the soldiers with nothing left to attack at home overseas, to conquer there (see ConquestSea)."),
			new(Conquest.FirstWarKnob, 50, 10, 20, 300,
				"Conquest: the turn from which it looks for a neighbour to conquer."),
			new(Conquest.StormMarginKnob, 1.8, .1, .8, 3,
				"Conquest: how many times over a stack must expect to clear a city before it storms it."),
			new(Conquest.SendMarginKnob, 1.4, .2, .8, 6,
				"Conquest: the same before it sets out for the city from ours, at war."),
			new(Conquest.TogetherKnob, 1, 1, 0, 1,
				"Conquest: 1: a stack that gives up on foreign land goes home together, 0: each on its own."),
			new(Conquest.FastTurnsKnob, 1, 1, 0, 20,
				"Conquest: how many turns off a city may be that fast units attack with no defenders along."),
			new(Conquest.MarchRiskKnob, .06, .02, 0, 1,
				"Conquest: how much stronger a stack must be for each turn's march to its target."),
			new(Conquest.LibraryKnob, 3, 1, 0, 20,
				"Conquest: what taking the Great Library is worth for each tech it would teach us, in citizens of the city it stands in; 0: nothing."),
			new(Conquest.LibraryHoldKnob, 240, 20, 0, 540,
				"Conquest: the turn until which Education is left alone while the Great Library is ours or stands on a landmass of ours, since it would end its use; 0: never."),
			new(Conquest.MarchTurnsKnob, 16, 2, 1, 16,
				"Conquest: how many turns' march off a city may be that a stack is sent to, if none on its landmass is nearer."),
			new(Conquest.MusterKnob, 6, 2, 1, 11,
				"Conquest: how many turns off a soldier may be to be called to a stack."),
			new(Conquest.TerrainKnob, 1.2, .2, 0, 3,
				"Conquest: the turns a stack goes out of its way, a tile, for ground twice as good to defend."),
			new(Conquest.EscortsFirstKnob, 1, 1, 0, 1,
				"Conquest: whether the army's defenders come before a second guard for a city."),
			new(BudgetPlanner.SpendKnob, .5, .1, 0, 5,
				"Planned budget: the least a gold must bring, in shields' worth, to be spent on units and buildings (0 = gold is spent as the older AI does)."),
			new(BudgetPlanner.UpgradeKnob, 1, 1, 0, 1,
				"Planned budget: 1: an upgrade is worth as many shields as it would take of the old unit to fight as well, 0: as many as the units differ by."),
			new(Conquest.ArmySizeKnob, 1.7, .25, .2, 10,
				"Conquest: how many times over the soldiers for the cities it is after are built."),
			new(Conquest.LastStandKnob, .3, .1, 0, 1,
				"Conquest: the chance at which soldiers of a stack that gives up on a city still attack it (0 = never)."),
			new(Conquest.AmpleKnob, 1.25, .25, 1, 6,
				"Conquest: how far beyond the strength it needs a stack is made up, if the soldiers are there."),
			new(Conquest.IdleJoinKnob, 1, 1, 0, 1,
				"Conquest: 1: soldiers with nothing else to do go along with a stack that is still gathering."),
			new(Conquest.GunsAlongKnob, 0, .5, 0, 6,
				"Conquest: the siege engines for each defender that idle ones bring a stack up to."),
			new(Conquest.EscortsAlongKnob, 0, .1, 0, 1,
				"Conquest: the same for idle defenders, for each attacker and siege engine."),
			new(Conquest.IdleWarKnob, 0, 1, 0, 1,
				"Conquest: 1: attackers with nothing to attack are reason enough for another war, however few cities we have."),
			new(Conquest.ResolveKnob, 1, 1, 0, 1,
				"Conquest: 1: a war goes on while we are the stronger, the next victim is kept out of our alliances, and more convoys sail when many soldiers stand idle."),
			new(Garrisons.AheadKnob, 0, 1, 0, 1,
				"Planned guards: 1: the cities near a civ we are about to attack are guarded as if the war had begun."),
			new(Conquest.TrainKnob, 0, .1, 0, 2,
				"Conquest: the share of the siege engines it would take to besiege all the cities we want at once that the army has, where attackers alone would lose more."),
			new(Conquest.ByArmyKnob, 1, 1, 0, 1,
				"Conquest: 1: whom to fight is chosen by how strong our army is beside theirs and how much they have to take, 0: by the two countries' citizens and techs."),
			new(Conquest.ArmyEdgeKnob, 1.6, .2, 0, 4,
				"Conquest: how many times as strong as theirs our army must be to begin a war, with WarByArmy."),
			new(Conquest.FarArmyKnob, 1, .25, 0, 1,
				"Conquest: how much of the army of a civ with land overseas counts there in a war on our own landmass; 1: all of it."),
			new(Conquest.ArmsOnKnob, 1, .2, 0, 1,
				"Conquest: how much of what a rival's army grew of late it is expected to go on growing."),
			new(Conquest.AheadKnob, 0, 1, 0, 1,
				"Conquest: 1: the army is built up against the next victim while a treaty still keeps us from it, and goes on when that takes longer than expected."),
			new(Conquest.ArmsRaceKnob, 0, 20, 0, 540,
				"Conquest: the turn from which the army is always built up against someone, however long it takes, and no protection pact is signed with that one; 0: only against those we could be strong enough for soon."),
			new(Conquest.LastBlowKnob, 0, 5, 0, 60,
				"Conquest: with fewer cities than this lacking for a domination victory, less of an edge will do to begin a war, down to half of it at half as many; 0: always the same."),
			new(Conquest.BuildUpKnob, 20, 5, 0, 100,
				"Conquest: the turns we would arm for to be strong enough for a war, with WarByArmy."),
			new(Conquest.RunawayKnob, .5, .25, 0, 4,
				"Conquest: how much more a war with the biggest rival is worth, with WarByArmy."),
			new(Conquest.ForceKnob, 0, .2, 0, 4,
				"Conquest: how many times another civ's army ours must be to begin a war with it, or to refuse it peace."),
			new(Conquest.BuyPeaceKnob, 1, 1, 0, 1,
				"Conquest: 1: a civ that fights us and that we don't mean to conquer is asked for peace as soon as it will talk, and paid what it asks."),
			new(Conquest.EdgeKnob, 1.2, .2, 0, 4,
				"Conquest: how many times another civ's people we must have, a twentieth more for each tech we are ahead, to pick a war with it, or go on with one it began."),
			new(Conquest.ForceCareKnob, 0, .25, 0, 2,
				"Conquest: how much the size of the force a city takes counts against attacking it (as a power of its shields' worth)."),
			new(WarPlanner.SpeedWorthKnob, 1.15, .25, 1, 4,
				"Wars: how many times more a unit with two moves or more is worth than one on foot that fights as well."),
			new(Conquest.CitiesAWarKnob, 15, 3, 3, 99,
				"Conquest: the cities we need for each civ we fight at once."),
			new(Conquest.FewCitiesKnob, 0, 1, 0, 10,
				"Conquest: a war with no more than so many cities left in reach doesn't keep us from another."),
			new(Conquest.GiveUpKnob, 15, 5, 5, 99,
				"Conquest: the turns without taking a city after which a war is given up."),
			new(Conquest.WeakPreyKnob, 3, .5, 0, 8,
				"Conquest: how much a rival's weakness counts when the next victim is chosen."),
			new(Conquest.NearPreyKnob, 12, 2, 1, 99,
				"Conquest: the turns' march to a rival's nearest city at which it is worth half as much as a victim."),
			new(Conquest.VultureKnob, 0, .5, 0, 6,
				"Conquest: how much more a rival is worth as a victim for each city it has lost of late, beside those it had."),
			new(Conquest.EarlyArmyKnob, 1, .5, 0, 6,
				"Conquest: how many times ArmyWorth the army is worth between turns 95 and 140, while the rivals hold their cities with one or two Spearmen."),
			new(Conquest.FrontKnob, 1, 1, 0, 1, "whether the soldiers with no target gather where they'd be enough to attack soonest (1), or near most of the enemy's cities (0)"),
			new(Conquest.WallsKnob, 1, 1, 0, 1, "whether soldiers called together count on other civs' soldiers standing in their way (1)"),
			new(Conquest.PassFoesKnob, 1, 1, 0, 1, "whether a stack fights its way through the soldiers of those it is to attack before the war has begun (1), or only goes around them (0)"),
			new(WorkerPlanner.ArmyRoadsKnob, .1, .05, 0, 1, "what a road to the city the soldiers gather in brings a turn for each soldier, in shields"),
			new(Conquest.SupplyKnob, 0, 1, 0, 1, "whether the way to a rival is counted for soldiers from all over our country and to all its cities (1), or from our nearest city to its nearest (0)"),
			new(WorkerPlanner.RailNetKnob, 15, 5, 0, 60, "what a turn's work on the railroads that join our cities is worth, in shields (0: they are only laid where the tiles yield more by them)"),
			new(Conquest.BoldKnob, 1, 1, 0, 1, "whether soldiers leave a city in a group whatever is near, and alone if they'll sleep safely (1), or only for a tile no enemy can reach (0)"),
			new(Conquest.WalkOnKnob, 1, 1, 0, 1, "whether soldiers called together walk on through the open where nothing can reach them (1), or sleep in the nearest city (0)"),
			new(Conquest.PoiseKnob, 5, 1, 0, 10,
				"Conquest: the turns a stack waits before a city for the others, before it begins the war; 0 also strikes on arrival."),
			new(Conquest.AllOutKnob, .12, .04, 0, .5,
				"Conquest: the least chance a soldier attacks a city at when the stack should clear it."),
			new(Conquest.HoldKnob, .8, .2, 0, 3,
				"Conquest: the odds, rested and with help, below which a stack gives up on a city."),
			new(Conquest.SecondGuardKnob, 5, 1, 1, 99,
				"Conquest: the citizens from which a city just taken is left two guards."),
			new(Conquest.SafeNightsKnob, 0, 1, 0, 1,
				"Conquest: 1: a soldier on its way alone stops for the night where no enemy is likely to kill it."),
			new(Conquest.GunShareKnob, .35, .1, 0, 4,
				"Conquest: how many times over the siege engines a stack can use are built."),
			new(Conquest.GunlessKnob, 1, .2, 0, 1,
				"Conquest: what taking a city without siege engines is worth beside taking it with them."),
			new(Conquest.FlipCareKnob, 0, 1, 0, 1,
				"Conquest: 1: soldiers don't gather or rest in a city that may well go over to another civ's culture."),
			new(BuildPlanner.CultureWorthKnob, .3, .1, 0, 5,
				"planned-builds: what a point of culture a turn is worth, in shields a turn."),
			new(BuildPlanner.LandWorthKnob, 200, 50, 0, 500,
				"planned-builds: what a tile that a city's borders grow over is worth, in shields."),
			new(BuildPlanner.LandEarlyKnob, .3, .1, 0, 1,
				"planned-builds: the share of LandWorth that counts up to turn 100; it grows to all of it by turn 200."),
			new(ResearchPlanner.GranaryKnob, 1, 1, 0, 1,
				"planned-research: 1: the tech for granaries comes first while a town would build one before its next settler."),
			new(BuildPlanner.GranariesKnob, 1, 1, 0, 1,
				"planned-builds: 1: whether a granary comes before the next settler is worked out turn by turn, city by city."),
			new(Garrisons.WaryKnob, 0, .1, 0, .5,
				"planned-guards: how likely an attack counts near a city of a civ at peace that has a bigger army than ours, for the guards there."),
			new(Garrisons.LoneWaitKnob, 2, 1, 0, 6,
				"The turns a settler waits in a city for an escort when none is on its way."),
			new(BuildPlanner.SpareShieldKnob, .3, .2, 0, 1,
				"planned-builds: what a shield is worth then that is left over while a city waits for the citizens a settler takes."),
			new(BuildPlanner.LandTechKnob, .5, .25, 0, 1,
				"Planned research: how much of LandWorth counts for the techs of buildings with culture."),
			new(BuildPlanner.LandOnceKnob, 0, 1, 0, 1,
				"Planned research: whether those techs count only the land their buildings bring beyond what the ones we know already would."),
			new(BuildPlanner.LandPlentyKnob, .5, .25, 0, 10,
				"planned-builds: the open sites for each city we have below which the army's cities no longer make settlers."),
			new(Conquest.ReadyHealthKnob, .65, .1, 0, 1,
				"Conquest: the share of its hit points a soldier needs to set out."),
			new(BuildPlanner.FreeingKnob, .8, .2, 0, 3,
				"Planned builds: what a guard that lets an attacker go to war is worth, beside that attacker."),
			new(BuildPlanner.PostedKnob, 1, 1, 0, 1,
				"Planned builds: whether attackers who stand guard are left out of the army's strength."),
			new(WarPlanner.OpenRiskKnob, .8, .2, 0, 3,
				"Wars: how often a soldier is struck in the open for each time it strikes."),
			new(Conquest.InterceptKnob, 0, 1, 0, 1,
				"Conquest: 1: idle soldiers strike the enemies in our land that they can reach."),
			new(Broker.InsureKnob, .5, .25, 0, 9,
				"broker: how strong a civ at peace on our land must be, beside us, to be paid to join us against an enemy, so that no one hires it against us; 0 never."),
			new(Broker.WorkersKnob, 1, 1, 0, 1,
				"broker: 1: workers in the capitals of other AIs are bought from them."),
			new(Broker.SwapKnob, 1, 1, 0, 1,
				"broker: 1: resources we lack are had from Standard AIs on the terms they give each other."),
			new(Broker.CreditKnob, 0, 1, 0, 1,
				"broker: 1: techs are bought and sold for gold per turn too, whoever has broken a deal."),
			new(BuildPlanner.LateHorizonKnob, 35, 15, 15, 150,
				"planned-builds: PlanHorizon from turn 150 on (between turns 100 and 150 it goes from one to the other)."),
			new(BuildPlanner.ScienceWorthKnob, 2, .25, 0, 4,
				"planned-builds: what the beakers a Library or University adds are worth beside other commerce."),
			new(BuildPlanner.RaceWorthKnob, .5, .25, 0, 3,
				"planned-builds, planned-citizens: CommerceWorth from turn 40 while we may still be the first to learn Philosophy."),
			new(Conquest.FundTurnKnob, 100, 10, 0, 540,
				"Conquest: the turn from which gold is kept for peace while a neighbour is stronger."),
			new(ResearchPlanner.ResaleKnob, 3, .5, 0, 10,
				"Planned research: what selling a tech that no one else knows counts for."),
			new(ResearchPlanner.GiftTurnKnob, 60, 5, 20, 150,
				"Planned research: the turn by which another civ has likely learned Philosophy, and with it the free tech."),
			new(GovernmentPlanner.AheadKnob, 0, .2, -1, 2,
				"planned-government: the units to be kept under a government, as a share more than there are now."),
			new(GovernmentPlanner.WorthKnob, 2, .5, 0, 10,
				"Planned research: how much the tech of a better government is worth, beside what it would bring."),
			new(GovernmentPlanner.PlacedKnob, 1, 1, 0, 1,
				"Planned government: 1: a government is tried on with everyone placed anew under it, 0: with the citizens where they work now."),
			new(GovernmentPlanner.WearyKnob, 1, .25, 0, 3,
				"Planned government: how heavily war weariness weighs in the choice."),
			new(Conquest.ShotsKnob, 1, .25, 1, 3,
				"Conquest: the turns of bombardment counted on before an assault; at 1 a garrison is taken to heal overnight, as it does."),
			new(Conquest.GunsFirstKnob, 0, 1, 0, 1,
				"Conquest: 1: a stack doesn't storm a city before its siege engines can fire."),
			new(Conquest.LossCareKnob, 0, .25, 0, 4,
				"Conquest: how much the soldiers likely to fall count when a city to attack is chosen; 0 only the turns do."),
			new(Conquest.FieldKnob, .62, .04, .3, 1,
				"Conquest: the chance at which a stack strikes an enemy next to it in the open."),
			new(Conquest.FirstBlowKnob, 1.6, .2, .5, 6,
				"Conquest: how many times the odds to storm a city a stack must have to begin a war."),
			new(Conquest.GroupsKnob, 0, 1, 0, 1,
				"Conquest: 1: soldiers cross the enemy's land to join others only three or more together."),
			new(Conquest.EscortsKnob, .17, .05, 0, 1,
				"Conquest: the defenders in the field for each attacker and siege engine."),
			new(Conquest.ArmyWorthKnob, 5, 1, 0, 30,
				"Conquest: what a shield spent on the army it needs is worth, in shields."),
			new(TotalWar.VictimChoice, 0, 1, 0, 1,
				"Total war: 0 picks the nearest rival we out-produce, 1 the weakest."),
		];

		private static readonly Dictionary<string, Knob> byName = Knobs.ToDictionary(k => k.name);

		public static bool IsKnob(string name) => name != null && byName.ContainsKey(name);

		public static Knob KnobNamed(string name) => byName[name];

		private static Dictionary<string, double> overrides = new();
		private static IReadOnlyDictionary<string, double> profile = new Dictionary<string, double>();

		// The key of the map profile the game plays by, or null for none.
		public static string ProfileKey { get; private set; }

		// The game-wide value (trial override, else the map's profile's, else
		// the default).
		public static double Get(string name) =>
			overrides.TryGetValue(name, out double v) ? v
			: profile.TryGetValue(name, out v) ? v
			: byName.TryGetValue(name, out Knob k) ? k.defaultValue : throw new ArgumentException(name);

		// Sets the game-wide values for a game that is starting or loading:
		// the profile that fits its map, if any. Called once per game (see
		// CreateGame), not on every read.
		public static void StartGame(GameData gameData, AdvancedProfiles profiles) {
			(string key, Dictionary<string, double> knobs) = (profiles ?? AdvancedProfiles.None).Resolve(gameData?.map?.generation);
			UseProfile(key, knobs);
			if (key != null) {
				Serilog.Log.ForContext(typeof(AdvancedTuning)).Information("The Advanced AI plays by the {Key} map profile on this {Map} map", key, gameData.map.generation.Key);
			}
		}

		// Plays by the given profile; a null key for none.
		public static void UseProfile(string key, IReadOnlyDictionary<string, double> knobs) {
			ProfileKey = key;
			profile = key == null ? new Dictionary<string, double>() : new Dictionary<string, double>(knobs ?? new Dictionary<string, double>());
		}

		// The value this player plays by: its own policy's, or the game-wide.
		public static double Get(Player player, string name) =>
			player?.advancedPolicy != null && player.advancedPolicy.knobs.TryGetValue(name, out double v) ? v : Get(name);

		public static int GetInt(Player player, string name) => (int)Math.Round(Get(player, name));

		// The planners were made and tuned for games at Civ3's own pace. In the
		// League's game types (MP Tournament, QC, Modern, Future, MDJ), short
		// and with production accelerated, the older behaviours have more
		// cities at turn 30 and fight more (measured with
		// LeagueAiTest.Measure), so there they are kept.
		private static readonly HashSet<string> planners = [
			BuildPlanner.Switch, ResearchPlanner.Switch, Broker.Switch, GovernmentPlanner.Switch, BudgetPlanner.Switch, CitizenPlanner.Switch,
			Garrisons.Switch, Conquest.Switch, Conquest.SeaSwitch, WorkerPlanner.Switch,
		];

		public static IEnumerable<string> BehavioursOn(Player player) =>
			Behaviours.Where(b => Get(player, b) >= .5 && !(player?.rules?.AcceleratedProduction == true && planners.Contains(b)));

		// A value brought into the knob's range, and onto its steps for a
		// behaviour.
		public static double Clamp(string name, double value) {
			Knob k = byName[name];
			value = Math.Clamp(value, k.min, k.max);
			return k.IsBehaviour ? Math.Round(value) : value;
		}

		// "name=value,name=value"; unknown names are an error, so a typo
		// can't silently train nothing.
		public static void Override(string spec) {
			Dictionary<string, double> parsed = new();
			foreach (string part in (spec ?? "").Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)) {
				string[] kv = part.Split('=', 2);
				if (kv.Length != 2 || !byName.ContainsKey(kv[0].Trim())) {
					throw new ArgumentException($"Unknown Advanced AI tuning: {part}");
				}
				parsed[kv[0].Trim()] = double.Parse(kv[1], CultureInfo.InvariantCulture);
			}
			overrides = parsed;
		}
	}
}
