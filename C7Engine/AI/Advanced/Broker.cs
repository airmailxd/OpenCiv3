using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.CompilerServices;
using C7GameData;
using C7GameData.Save;
using Serilog;
using static C7GameData.PlayerRelationship;

namespace C7Engine.AI.Advanced {
	// The Advanced AI trades like a strong player: every turn, with every AI
	// it knows, it swaps techs until nobody has one it lacks that it can pay
	// for, sells what they lack for the gold they have, and trades its spare
	// luxuries. A tech learned from one civ is sold to the others the same
	// turn. The AIs trade among themselves each turn too (see Civ3Trades), so
	// keeping a tech back mostly just loses its price.
	//
	// It keeps to the AIs' own prices (see AiTechPricing): each takes a deal
	// only if it is worth what it gives, at what the tech costs its buyer.
	// Humans are dealt with as before (see PlayerAI.AttemptTrading).
	internal static class Broker {
		private static readonly ILogger log = Log.ForContext(typeof(Broker));

		public const string Switch = "broker";
		public const string InsureKnob = "Insure";
		public const string SwapKnob = "SwapResources";
		public const string WorkersKnob = "BuyWorkers";

		public static bool On(Player player) => player != null && player.IsAdvancedAi && AiExperiments.Has(player, Switch);

		// Whether the broker sees to all trade between the two.
		public static bool Handles(Player us, Player them) => On(us) && !them.isHuman && !them.IsIndependent;

		private const int MostDeals = 60;

		// The least a tech is sold for: this share of its price, when the
		// buyer has no more.
		private const float LeastShare = .2f;
		private const int LeastPrice = 8;

		public static void PlayTurn(Player us, GameData gameData) {
			if (!On(us) || us.cities.Count == 0) {
				return;
			}
			List<Player> partners = Partners(us, gameData);
			if (partners.Count == 0) {
				return;
			}
			Insure(gameData, us, partners);
			SignPacts(gameData, us, partners);
			SignSafePact(gameData, us, partners);
			BuyWorkers(gameData, us, partners);
			credit = CreditOf(us);
			TakeLuxuries(gameData, us, partners);
			ResearchPlanner.Values values = new(us, gameData);
			int deals = 0;
			bool more = true;
			while (more && deals < MostDeals) {
				more = false;
				foreach (Player them in partners) {
					while (deals < MostDeals && Buy(gameData, us, them, partners, values)) {
						++deals;
						more = true;
						values = new(us, gameData);
					}
				}
			}
			foreach (Player them in partners.Where(p => SellsLuxuriesTo(us, p)).OrderByDescending(p => p.gold).ThenBy(p => p.id.ToString())) {
				while (SellLuxury(gameData, us, them)) { }
			}
			foreach (Player them in partners.OrderByDescending(p => p.gold)) {
				while (deals < MostDeals && Sell(gameData, us, them)) {
					++deals;
				}
			}
			foreach (Player them in partners) {
				for (int i = 0; i < 4 && TradeResource(gameData, us, them); ++i) { }
			}
			if (gameData.turn % MapTurns == 0) {
				foreach (Player them in partners) {
					BuyContacts(gameData, us, them);
					BuyMap(gameData, us, them);
				}
			}
		}

		private static List<Player> Partners(Player us, GameData gameData) {
			return gameData.players.Where(p => p != us && Handles(us, p) && !p.defeated && p.cities.Count > 0
				&& TryGetRelationship(us, p, out _) && TryGetRelationship(p, us, out _) && !AtWar(us, p)
				&& p.WillAcceptCommunicationFrom(us, gameData.turn)).ToList();
		}

		// What they ask to join our war on the enemy, in gold: nothing if they
		// fight it already. Null if they won't. (An Advanced AI still answers
		// by PactAI.)
		// With foretold, what they would ask once we have gone to war.
		internal static int? PriceOf(GameData gameData, Player us, Player them, Player enemy, bool foretold = false) {
			if (AtWar(us, them) || Pacts.ProblemSigningMilitaryAlliance(gameData, us, them, enemy, foretold) != null) {
				return null;
			}
			return AtWar(them, enemy) ? 0 : Civ3War.On(them) ? Civ3Talks.PriceToJoin(gameData, us, them, enemy, foretold)
				: PactAI.JoinWarGold + PactAI.JoinWarGoldPerCity * enemy.cities.Count;
		}

		// Why they won't join our war on the enemy, for the log.
		private static string WhyNot(GameData gameData, Player us, Player them, Player enemy, bool foretold = false) {
			return Pacts.ProblemSigningMilitaryAlliance(gameData, us, them, enemy, foretold)
				?? (!TryGetRelationship(them, enemy, out _) ? "they haven't met"
				: Attitudes.Level(gameData, them, enemy) == AttitudeLevel.Gracious ? "gracious toward it"
				: !WarCampaign.CanDeclareWarOn(them, enemy) ? "can't declare war on it"
				: StockWarPlotting.HasPeaceOrPact(gameData, them, enemy) ? "a treaty or pact with it"
				: StockWarPlotting.HasPeaceOrPact(gameData, us, enemy) ? "our treaty or pact with it"
				: Pacts.HasDeal(enemy, them, DealSubType.MilitaryAlliance) ? "allied with it" : "unknown");
		}

		// Whether they'd join us against it for a price, once we have an embassy
		// with them.
		internal static bool CanHire(GameData gameData, Player us, Player them, Player enemy) {
			if (!Pacts.HasEmbassyEitherWay(us, them)) {
				OpenEmbassy(gameData, us, them, purses.GetOrCreateValue(us));
			}
			return PriceOf(gameData, us, them, enemy) != null;
		}

		internal static bool Hire(GameData gameData, Player us, Player them, Player enemy) {
			return PriceOf(gameData, us, them, enemy) is int price && Hire(gameData, us, them, enemy, price);
		}

		private static bool Hire(GameData gameData, Player us, Player them, Player enemy, int price) {
			TradeOffer weGive = Fee(gameData, us, them, price), weWant = new() { militaryAllianceAgainst = enemy.id };
			if (weGive == null) {
				return false;
			}
			weGive.militaryAllianceAgainst = enemy.id;
			if (!Make(gameData, us, them, weGive, weWant)) {
				return false;
			}
			log.Information("{Player} hires {Ally} against {Enemy} for {Gold} gold and {Techs} techs", us, them, enemy, weGive.gold ?? 0, weGive.techs.Count);
			return true;
		}

		// How we'd pay it: in gold, of which a Standard AI takes all we have if it
		// is half the price, or in techs. Null if we can't.
		private static TradeOffer Fee(GameData gameData, Player us, Player them, int price) {
			TradeOffer fee = new();
			int purse = Math.Max(0, us.gold);
			if (price <= 0) {
				return fee;
			}
			if (purse >= price || (Civ3War.On(them) && 2 * purse >= price)) {
				fee.gold = Math.Min(purse, price);
				return fee;
			}
			List<(Tech tech, int price)> techs = ToSell(gameData, us, them).Select(t => (t, gameData.TechCostFor(t, them))).Where(x => x.Item2 > 0).ToList();
			if (Payment(techs, price, purse) is not (List<Tech> give, int gold)) {
				return null;
			}
			fee.techs.AddRange(give);
			if (gold > 0) {
				fee.gold = gold;
			}
			return fee;
		}

		// How near a civ's cities are for it to be worth paying to keep it off.
		private const int NearDistance = 20;
		// The most a civ as strong as we are may ask (half of it in hand does).
		private const int MostForAlly = 1200;
		// The most paid for the embassy an alliance needs.
		private const int MostForEmbassy = 150;
		// What an ally against the civ we are conquering costs besides: it
		// takes some of its cities before us.
		private const int SharedVictim = 100;
		// The turns of income, science included, that we save up for an ally we
		// can't pay yet.
		private const int SavingTurns = 3;
		// The turns before an alliance runs out that we look for the next: a
		// strong neighbour struck the very turn after one did, and took ten of
		// our cities at once.
		private const int RenewTurns = 2;

		private sealed class Purse {
			public int saving;
			public HashSet<ID> enemies = new();
		}

		private static readonly ConditionalWeakTable<Player, Purse> purses = new();

		// The gold being saved up for an ally.
		public static int Saving(Player us) => purses.TryGetValue(us, out Purse purse) ? purse.saving : 0;

		// A civ at war with us hires the others: it asks each about one turn in
		// sixteen (see Civ3Talks.TalkPacts), so a war with one becomes a war
		// with all, which has cost more of our cities than any single enemy
		// (measured with tools/ai-ladder). None can hire one allied with us
		// (Civ3Talks.CanAsk), and an ally rarely turns on us itself: it is at
		// war already, so plots one turn in sixteen, and leaves us out four
		// times in five (see StockWarPlotting). So the others on our land are
		// hired first, the strongest and nearest before the rest, against
		// whichever of our enemies costs least; those that fight one already
		// sign for nothing, and against each enemy we share, as every alliance
		// more makes them less likely to pick us. We leave out those we mean to
		// fight.
		private static void Insure(GameData gameData, Player us, List<Player> partners) {
			double least = AdvancedTuning.Get(us, InsureKnob);
			Purse purse = purses.GetOrCreateValue(us);
			purse.saving = 0;
			if (least <= 0) {
				return;
			}
			List<Player> enemies = gameData.players.Where(p => p != us && !p.IsIndependent && !p.defeated && p.cities.Count > 0 && AtWar(us, p))
				.OrderByDescending(p => p.CalculateMilitaryStrength()).ThenBy(p => p.id.ToString()).ToList();
			purse.enemies = enemies.Select(p => p.id).ToHashSet();
			bool byRisk = AdvancedTuning.Get(us, ByRiskKnob) >= .5, feuds = FeudsFarOff(us);
			if (enemies.Count == 0 && !feuds) {
				return;
			}
			float ours = Math.Max(1, us.CalculateMilitaryStrength());
			List<(Player them, float strength, int distance)> others = partners.Where(p => !AtWar(us, p) && !Conquest.KeepsFree(us, p))
				.Select(p => (p, p.CalculateMilitaryStrength() / ours, Distance(us, p))).Where(x => x.Item3 < int.MaxValue).ToList();
			Menace menace = byRisk || feuds ? new(us, gameData) : null;
			// What having it at our side is worth, by the towns it may take from us
			// in the turns an alliance lasts.
			int Saves(Player p) => TurnsAllied(gameData, us, p) > RenewTurns ? 0 : (int)((menace.LossTo(p) - menace.LossTo(p, allied: true)) * TradeOffer.DealDuration(gameData) * TownWorth);
			if (feuds && enemies.Count < MostEnemies) {
				List<(Player them, int worth)> wanted = others.Where(x => Civ3War.On(x.them)).Select(x => (x.them, Saves(x.them)))
					.Where(x => x.Item2 > CostOfFeud && !enemies.Exists(e => PriceOf(gameData, us, x.them, e) is int price && price < x.Item2)).OrderByDescending(x => x.Item2).ToList();
				if (wanted.Count > 0 && PickFoe(gameData, us, wanted, purse) is Player foe) {
					Civ3War.Declare(us, foe);
					enemies.Add(foe);
				}
			}
			if (enemies.Count == 0) {
				return;
			}
			// What we could take in with no science.
			int income = Math.Max(20, us.CalculateGoldPerTurn() + Empire.Of(us).cities.Sum(c => c.commerce) * us.scienceRate / 10);
			foreach ((Player them, float strength, int distance) in others.OrderByDescending(x => byRisk && Civ3War.On(x.them) ? Saves(x.them) : 0).ThenByDescending(x => x.strength / (10 + x.distance)).ThenBy(x => x.them.id.ToString())) {
				bool covered = TurnsAllied(gameData, us, them) > RenewTurns;
				int most = covered || strength < least && !byRisk ? 0 : byRisk && Civ3War.On(them) ? Saves(them) + (int)(HiredAway * Math.Min(1, strength))
					: (int)(MostForAlly * Math.Min(1, strength) * Math.Min(1f, NearDistance / (float)Math.Max(1, distance)));
				if (most > 0 && !Pacts.HasEmbassyEitherWay(us, them)) {
					OpenEmbassy(gameData, us, them, purse);
				}
				List<(Player enemy, int price, int cost)> choices = new();
				foreach (Player enemy in enemies) {
					if (PriceOf(gameData, us, them, enemy) is int price) {
						int cost = price + (Conquest.IsVictim(us, enemy) && !AtWar(them, enemy) ? SharedVictim : 0);
						if (cost <= most || AtWar(them, enemy)) {
							choices.Add((enemy, price, cost));
						}
					}
				}
				if (choices.Count == 0) {
					if (covered) {
						continue;
					}
					log.Debug("{Player} finds no enemy that {Other} would join against for up to {Most} gold: {Why}", us, them, most, string.Join("; ", enemies.Select(e =>
						$"{e.civilization?.name}: {(PriceOf(gameData, us, them, e) is int p ? $"asks {p}" : WhyNot(gameData, us, them, e))}")));
					continue;
				}
				bool signed = covered;
				foreach ((Player enemy, int price, int _) in choices.OrderBy(c => c.cost)) {
					// One that is paid for will do.
					if (signed && price > 0) {
						break;
					}
					signed |= Hire(gameData, us, them, enemy, price);
				}
				if (!signed) {
					int price = choices.Min(c => c.price);
					if (purse.saving == 0 && price <= 2 * (Math.Max(0, us.gold) + SavingTurns * income)) {
						purse.saving = (price + 1) / 2;
					}
					log.Debug("{Player} can't pay {Other} the {Price} gold it asks, with {Gold}", us, them, price, us.gold);
				}
			}
		}

		public const string ByRiskKnob = "HireByRisk", FarFoeKnob = "FarFoe";
		// What it is worth that an enemy can't hire a civ against us, in gold: of
		// 124 that were, 36 towns were lost to them (measured with
		// tools/ai-ladder).
		private const float HiredAway = 50;
		// What a war with a civ far away costs us, in gold, beside what they ask
		// who join us in it: the trade with it, and what those it hires take.
		private const int CostOfFeud = 300;
		// The most civs we are at war with when we pick one more.
		private const int MostEnemies = 3;
		// How strong a neighbour may be, beside us, to be the one.
		private const float WeakFoe = .6f;

		internal static bool FeudsFarOff(Player us) => On(us) && AdvancedTuning.Get(us, FarFoeKnob) >= .5;

		// Whether the war with them is one of those: nothing for the army, and no
		// reason to have more of it.
		internal static bool IsFarFoe(Player us, Player them) => FeudsFarOff(us) && AtWar(us, them) && !them.isHuman && !Conquest.IsVictim(us, them)
			&& Distance(us, them) > NearDistance && PeaceAI.WarLosses(us, them) <= MostFeudLosses;

		// The losses in units (a town counts for more, see PeaceAI.WarLosses) from
		// which such a war is one in earnest.
		private const int MostFeudLosses = 6;

		// A neighbour that may well attack us can only be hired against somebody we
		// fight, and those hired attack us once the alliance runs out: in 96 of the
		// ladder's games two thirds of the towns we lost to attackers went to
		// former allies, most of them when we had no enemy left. So we pick a
		// quarrel with a civ far away, or a weak one, that nobody is bound to
		// protect, if the neighbours we can hire against it are worth that:
		// rather one that they can't get at either.
		private static Player PickFoe(GameData gameData, Player us, List<(Player them, int worth)> wanted, Purse purse) {
			foreach ((Player them, int _) in wanted) {
				if (!Pacts.HasEmbassyEitherWay(us, them)) {
					OpenEmbassy(gameData, us, them, purse);
				}
			}
			float ours = Math.Max(1, us.CalculateMilitaryStrength());
			float Strength(Player p) => p.CalculateMilitaryStrength() / ours;
			bool MayFallOut(Player p) => p != us && !p.isHuman && !p.IsIndependent && !p.defeated && p.cities.Count > 0 && WarCampaign.CanDeclareWarOn(us, p)
				&& (Distance(us, p) > NearDistance || Strength(p) <= WeakFoe) && !Allied(gameData, us, p) && !Owes(us, p)
				&& !gameData.players.Exists(q => q != p && !q.defeated && Pacts.HasDeal(p, q, DealSubType.MutualProtectionPact));
			// Overseas we know civs that our neighbours have never met.
			Player likeliest = wanted[0].them;
			if (!gameData.players.Exists(p => MayFallOut(p) && p != likeliest && TryGetRelationship(likeliest, p, out _))
					&& TradeOffer.TradableContacts(gameData, us, likeliest).Where(MayFallOut).OrderBy(Strength).ThenBy(p => p.id.ToString()).FirstOrDefault() is Player stranger
					&& Introduce(gameData, us, likeliest, stranger)) {
				log.Information("{Player} introduces {Other} to {Stranger}", us, likeliest, stranger);
			}
			Player best = null;
			double most = 0;
			foreach (Player foe in gameData.players) {
				if (!MayFallOut(foe)) {
					continue;
				}
				double gain = -CostOfFeud * Math.Clamp(Strength(foe), .5, 2) * (Distance(us, foe) > NearDistance ? 1 : 2) - TechsAhead * foe.knownTechs.Count(t => !us.knownTechs.Contains(t)) - SentBy(gameData, us, foe);
				foreach ((Player them, int worth) in wanted) {
					if (them != foe && PriceOf(gameData, us, them, foe, foretold: true) is int price && price < worth) {
						gain += Math.Max(0, worth - price - Fattens(them, foe));
					}
				}
				if (gain > most) {
					(best, most) = (foe, gain);
				}
			}
			if (best == null) {
				log.Debug("{Player} finds nobody far off to hire {Others} against: {Why}", us, string.Join(", ", wanted.Select(x => $"{x.them.civilization?.name} ({x.worth} gold)")),
					string.Join("; ", gameData.players.Where(p => p != us && !p.IsIndependent && !p.defeated && p.cities.Count > 0 && p != wanted[0].them).Select(p => $"{p.civilization?.name}: "
						+ (!WarCampaign.CanDeclareWarOn(us, p) ? "at war with it, or peace made lately" : Distance(us, p) <= NearDistance && Strength(p) > WeakFoe ? "near" : Allied(gameData, us, p) ? "our ally" : Owes(us, p) ? "we owe it"
							: !MayFallOut(p) ? "has a pact" : PriceOf(gameData, us, wanted[0].them, p, foretold: true) is int price ? $"asks {price}, sends us {SentBy(gameData, us, p):0}" : WhyNot(gameData, us, wanted[0].them, p, foretold: true)))));
				return null;
			}
			// The first of them at least we must be able to pay.
			(Player first, int asks) = wanted.Where(x => x.them != best).Select(x => (x.them, x.worth, price: PriceOf(gameData, us, x.them, best, foretold: true) ?? int.MaxValue))
				.Where(x => x.price < x.worth - Fattens(x.them, best)).Select(x => (x.them, x.price)).First();
			if (Fee(gameData, us, first, asks) == null) {
				purse.saving = Math.Max(purse.saving, (asks + 1) / 2);
				log.Debug("{Player} would go to war with {Foe} to hire {Other}, but can't pay it {Price} gold, with {Gold}", us, best, first, asks, us.gold);
				return null;
			}
			log.Information("{Player} goes to war with {Foe} far away, to hire {Others} against it: worth {Gain:0} gold", us, best, string.Join(", ", wanted.Select(x => $"{x.them.civilization?.name} ({x.worth} gold)")), most);
			return best;
		}

		// How many towns a civ may take from one far weaker beside it while an
		// alliance lasts, and what each costs us, in gold: it'll be the stronger
		// when it turns on us.
		private const float TownsToTake = 3, RivalsTown = 200;

		// What it costs us that the one we hire gets towns of the other's. (In
		// 96 of the ladder's games the biggest of our rivals weren't held up by
		// their wars: with every enemy more they had .9 towns more twenty turns
		// later. Overseas they take next to nothing.)
		private static double Fattens(Player them, Player foe) => Distance(them, foe) is int distance and < FarFrom
			? TownsToTake * RivalsTown * Math.Clamp(1 - foe.CalculateMilitaryStrength() / Math.Max(1.0, them.CalculateMilitaryStrength()), 0, 1) * (1 - distance / (double)FarFrom) : 0;

		// How far off it is out of its reach.
		private const int FarFrom = 30;

		// For gold, if they have any.
		private static bool Introduce(GameData gameData, Player us, Player them, Player third) => new[] { 2 * TradeOffer.ContactGold, TradeOffer.ContactGold, 0 }
			.Any(gold => gold <= them.gold && Make(gameData, us, them, new TradeOffer { contacts = { third.id } }, gold > 0 ? new TradeOffer { gold = gold } : new TradeOffer()));

		// What each tech that a civ knows and we don't makes it dearer to fall out
		// with, in gold.
		private const double TechsAhead = 30;
		// What a shield is worth in gold.
		private const float GoldAShield = 2;

		// What it still has to send us under our deals, in gold.
		private static double SentBy(GameData gameData, Player us, Player them) => !TryGetRelationship(us, them, out PlayerRelationship r) ? 0
			: r.multiTurnDeals.Where(d => d.dealDetails == DealDetails.Inbound).Sum(d => d.TurnsRemaining(gameData.turn) * (d.dealSubType == DealSubType.GoldPerTurn ? d.goldPerTurn
				: d.dealSubType is DealSubType.ResourcePerTurn or DealSubType.LuxuryPerTurn && gameData.Resources.Find(x => x.Key == d.resourcePerTurn) is Resource goods ? GoldAShield * WorkerPlanner.WorthOfSource(goods, us.cities.Count) : 0));

		public const string PactKnob = "PactPay", PactFromKnob = "PactFrom";
		// How strong a neighbour must be beside us for a pact to be worth having.
		private const float LeastPartner = .6f;

		// The most dangerous neighbour too strong for us to fight signs a mutual
		// protection pact for the difference between what it is worth to us and to
		// it, a few hundred gold at most. For twenty turns it can't pick us as its
		// next victim then, whoever attacks us has it to fight too, and others
		// want us half as much (see StockWarPlotting). But we go to war with
		// whoever attacks it: with two such pacts we were at war with one partner
		// for the other's sake, so one must do.
		private static void SignPacts(GameData gameData, Player us, List<Player> partners) {
			double most = AdvancedTuning.Get(us, PactKnob);
			if (most <= 0 || gameData.turn < AdvancedTuning.Get(us, PactFromKnob) || gameData.players.Exists(p => p != us && !p.defeated && Pacts.HasDeal(us, p, DealSubType.MutualProtectionPact))) {
				return;
			}
			float ours = Math.Max(1, us.CalculateMilitaryStrength());
			foreach ((Player them, float strength, int distance) in partners.Where(p => Civ3War.On(p) && !AtWar(us, p) && !Conquest.IsVictim(us, p) && !Conquest.IsNext(us, p) && Conquest.IsTooStrong(us, p))
					.Select(p => (p, p.CalculateMilitaryStrength() / ours, Distance(us, p))).Where(x => x.Item2 >= LeastPartner && x.Item3 <= NearDistance)
					.OrderByDescending(x => x.Item2 / (10 + x.Item3)).ThenBy(x => x.p.id.ToString()).ToList()) {
				if (!Pacts.HasEmbassyEitherWay(us, them) && (Pacts.KnowsTech(gameData, us, SaveTech.Flag.EnablesMutualProtection) || Pacts.KnowsTech(gameData, them, SaveTech.Flag.EnablesMutualProtection))) {
					OpenEmbassy(gameData, us, them, purses.GetOrCreateValue(us));
				}
				if (Civ3Talks.PriceOfPact(gameData, us, them) is not int price) {
					log.Debug("{Player} can't sign a protection pact with {Other}: {Why}", us, them, Pacts.ProblemSigningMutualProtectionPact(gameData, us, them) ?? "it won't, or one of us has too many treaties");
					continue;
				}
				int gold = Math.Min(price, Math.Max(0, us.gold));
				if (price > most * Math.Min(1.5f, strength) || price > 2 * gold && price > 0) {
					log.Debug("{Player} finds {Price} gold too much for a protection pact with {Other}, with {Gold}", us, price, them, us.gold);
					continue;
				}
				TradeOffer weGive = new() { mutualProtectionPact = true }, weWant = new() { mutualProtectionPact = true };
				if (gold > 0) {
					weGive.gold = gold;
				}
				if (Make(gameData, us, them, weGive, weWant)) {
					log.Information("{Player} signs a mutual protection pact with {Other} for {Gold} gold", us, them, gold);
					return;
				}
			}
		}

		public const string SafePactKnob = "SafePact";
		// What a town that isn't lost is worth, in gold.
		private const float TownWorth = 600;
		// The least that a pact must save us beyond its price.
		private const float LeastSaved = 40;

		// A Standard AI finds a civ with a peace treaty or a protection pact,
		// whoever it is with, half as good a victim (see
		// StockWarPlotting.TargetScore), and they all sign pacts among
		// themselves: without one we are the odd one out. On most of the
		// ladder's saved positions one neighbour was likely to pick us, and
		// with a pact it would have picked another. We sign with the civ that
		// brings us the least trouble for its price: one nobody wants to attack, far
		// off, asks nothing.
		private static void SignSafePact(GameData gameData, Player us, List<Player> partners) {
			if (AdvancedTuning.Get(us, SafePactKnob) < .5) {
				return;
			}
			bool Knows(Player p) => Pacts.KnowsTech(gameData, p, SaveTech.Flag.EnablesMutualProtection);
			List<Player> willing = partners.Where(p => Civ3War.On(p) && (Knows(us) || Knows(p)) && !Pacts.HasDeal(us, p, DealSubType.MutualProtectionPact)
				&& !Conquest.IsVictim(us, p) && !Conquest.IsNext(us, p) && (Conquest.IsTooStrong(us, p) || !Conquest.MayTurnOn(us, p))).ToList();
			if (willing.Count == 0) {
				return;
			}
			Menace menace = new(us, gameData);
			double now = menace.Loss(), towns = TradeOffer.DealDuration(gameData) * TownWorth;
			int Embassy(Player p) => Pacts.HasEmbassyEitherWay(us, p) ? 0 : Espionage.Cost(gameData, us, EspionageMission.EstablishEmbassy, p, null);
			foreach ((Player them, double saved, double worth) in willing.Select(p => (p, saved: (now - menace.Loss(p)) * towns))
					.Select(x => (x.p, x.saved, x.saved - Civ3Talks.CostOfPact(gameData, us, x.p) - Embassy(x.p))).Where(x => x.Item3 >= LeastSaved)
					.OrderByDescending(x => x.Item3).ThenBy(x => x.p.id.ToString()).ToList()) {
				Purse purse = purses.GetOrCreateValue(us);
				if (!Pacts.HasEmbassyEitherWay(us, them)) {
					OpenEmbassy(gameData, us, them, purse);
				}
				if (Civ3Talks.PriceOfPact(gameData, us, them) is not int price) {
					log.Debug("{Player} can't have a protection pact with {Other}, worth {Worth:0} gold: {Why}", us, them, worth, Pacts.ProblemSigningMutualProtectionPact(gameData, us, them) ?? "it won't, or one of us has too many treaties");
					continue;
				}
				int gold = Math.Min(price, Math.Max(0, us.gold));
				TradeOffer weGive = new() { mutualProtectionPact = true }, weWant = new() { mutualProtectionPact = true };
				if (gold > 0) {
					weGive.gold = gold;
				}
				if (price > 2 * gold) {
					purse.saving = Math.Max(purse.saving, (price + 1) / 2);
					log.Debug("{Player} can't pay {Other} the {Price} gold it asks for a protection pact worth {Worth:0}, with {Gold}", us, them, price, worth, us.gold);
				} else if (Make(gameData, us, them, weGive, weWant)) {
					log.Information("{Player} signs a mutual protection pact with {Other} for {Gold} gold: {Now:0.00} towns to lose in twenty turns, {Then:0.00} with it", us, them, gold,
						now * TradeOffer.DealDuration(gameData), menace.Loss(them) * TradeOffer.DealDuration(gameData));
				} else {
					continue;
				}
				return;
			}
		}

		private static void OpenEmbassy(GameData gameData, Player us, Player them, Purse purse) {
			if (Espionage.Unavailable(gameData, us, EspionageMission.EstablishEmbassy, them, null) != null) {
				return;
			}
			int cost = Espionage.Cost(gameData, us, EspionageMission.EstablishEmbassy, them, null);
			if (cost > MostForEmbassy) {
				return;
			}
			if (us.gold < cost) {
				purse.saving = Math.Max(purse.saving, cost);
				return;
			}
			log.Information("{Player} opens an embassy with {Other} for {Gold} gold", us, them, cost);
			Espionage.Perform(gameData, us, EspionageMission.EstablishEmbassy, them, null);
		}

		// Once we have gone to war this turn, the others are hired before the
		// new enemy does.
		public static void AfterBlows(Player us, GameData gameData) {
			if (!On(us) || us.cities.Count == 0 || AdvancedTuning.Get(us, InsureKnob) <= 0) {
				return;
			}
			HashSet<ID> known = purses.GetOrCreateValue(us).enemies;
			if (gameData.players.Exists(p => p != us && !p.IsIndependent && !p.defeated && p.cities.Count > 0 && AtWar(us, p) && !known.Contains(p.id))) {
				Insure(gameData, us, Partners(us, gameData));
			}
		}

		// Whether they fight one of our enemies at our side under an alliance.
		public static bool Allied(GameData gameData, Player us, Player them) => TurnsAllied(gameData, us, them) > 0;

		// For how many more turns they do.
		private static int TurnsAllied(GameData gameData, Player us, Player them) {
			return !TryGetRelationship(us, them, out PlayerRelationship r) ? 0 : r.multiTurnDeals.Where(d => d.dealSubType == DealSubType.MilitaryAlliance
				&& gameData.GetPlayer(d.againstPlayer) is Player enemy && !enemy.defeated && enemy.cities.Count > 0).Select(d => Math.Max(1, d.TurnsRemaining(gameData.turn))).DefaultIfEmpty(0).Max();
		}

		// Between the nearest of their cities and ours on one landmass.
		private static int Distance(Player us, Player them) {
			int best = int.MaxValue;
			foreach (City c in them.cities) {
				foreach (City o in us.cities) {
					if (o.location.continent == c.location.continent) {
						best = Math.Min(best, o.location.DistanceTo(c.location));
					}
				}
			}
			return best;
		}

		// The turns between two offers for maps and introductions.
		private const int MapTurns = 4;
		// The least worth of a map worth asking for, in gold.
		private const int LeastMap = 5;

		// The world map of a civ that has seen much that we haven't: it shows
		// where to settle and whom to attack, for little. Ours is part of the
		// price.
		private static void BuyMap(GameData gameData, Player us, Player them) {
			if (TradeOffer.ProblemTradingMaps(gameData, them, us) != null) {
				return;
			}
			int price = TradeOffer.MapWorth(gameData, them, us, territoryOnly: false);
			if (price < LeastMap) {
				return;
			}
			int ours = TradeOffer.MapWorth(gameData, us, them, territoryOnly: false), purse = Math.Max(0, us.gold - BudgetPlanner.KeepFor(us, gameData));
			foreach (int gold in new[] { Math.Max(0, price - ours), price, price * 3 / 2 }.Distinct()) {
				if (gold > purse) {
					return;
				}
				TradeOffer weGive = new() { worldMap = ours > 0 };
				if (gold > 0) {
					weGive.gold = gold;
				}
				if (Make(gameData, us, them, weGive, new TradeOffer { worldMap = true })) {
					return;
				}
			}
		}

		// The most workers for each city that we buy more with.
		private const float MostWorkers = 1.5f;

		// The workers who stand in their capitals (see TradeOffer.workers). To us
		// a foreigner does half the work of one of our own, but it takes no
		// citizen to make and no upkeep, and before we have a government whose
		// people work for pay there is little else to spend gold on.
		private static void BuyWorkers(GameData gameData, Player us, List<Player> partners) {
			if (AdvancedTuning.Get(us, WorkersKnob) < .5 || !us.cities.Exists(c => c.IsCapital())) {
				return;
			}
			int room = (int)(MostWorkers * us.cities.Count) - us.units.Count(u => u.unitType.isWorker);
			foreach (Player them in partners) {
				foreach (MapUnit worker in TradeOffer.TradableWorkers(them)) {
					int price = Math.Max(1, TradeOffer.WorkerWorth(worker, them));
					if (room <= 0 || us.gold - price < BudgetPlanner.KeepFor(us, gameData)) {
						return;
					}
					if (Make(gameData, us, them, new TradeOffer { gold = price }, new TradeOffer { workers = { worker } })) {
						--room;
						log.Information("{Player} buys a worker from {Other} for {Gold} gold", us, them, price);
					}
				}
			}
		}

		// An introduction to each civ they know and we don't: one more to trade
		// with.
		private static void BuyContacts(GameData gameData, Player us, Player them) {
			foreach (Player third in TradeOffer.TradableContacts(gameData, them, us)) {
				foreach (int gold in new[] { TradeOffer.ContactGivenGold, TradeOffer.ContactGold, 2 * TradeOffer.ContactGold }) {
					if (gold > us.gold) {
						return;
					}
					if (Make(gameData, us, them, new TradeOffer { gold = gold }, new TradeOffer { contacts = { third.id } })) {
						break;
					}
				}
			}
		}

		// Whether we'd rather a civ didn't learn the tech from us: one that
		// arms its cities against us, while we may fight it.
		private static bool KeepsFrom(GameData gameData, Player us, Player them, Tech tech) {
			if (!WarPlanner.MayFight(us, them)) {
				return false;
			}
			int now = Empire.BestDefence(gameData, them);
			foreach (UnitPrototype u in gameData.unitPrototypes) {
				if (u.requiredTech == tech && Empire.IsSoldier(u) && !u.unproducible && u.IsProducibleBy(them.civilization) && u.defense > now && u.defense > 2) {
					return true;
				}
			}
			return false;
		}

		private static List<Tech> ToSell(GameData gameData, Player us, Player them) {
			// While we are after the free tech for the first to learn Philosophy,
			// nor what leads to it.
			Tech gift = ResearchPlanner.On(us) ? ResearchPlanner.Gift(us, gameData) : null;
			return us.GetTechsTradableTo(them, gameData.techs).Where(t => !KeepsFrom(gameData, us, them, t)
				&& (gift == null || !gift.Prerequisites.Contains(t))).ToList();
		}

		public const string CreditKnob = "Credit";
		public const string RuleCreditKnob = "RuleCredit";
		// The most of what we could take in, with no science, that goes to
		// pay for techs over time.
		private const float MostCredit = .4f;

		// The gold per turn we can still promise this turn.
		private static int credit;

		private static int CreditOf(Player us) {
			if (AdvancedTuning.Get(us, CreditKnob) < .5 || us.government.transitionType) {
				return 0;
			}
			(int science, int tax) = (us.scienceRate, us.taxRate);
			us.scienceRate = 0;
			us.taxRate = science + tax;
			int income = us.CalculateGoldPerTurn();
			(us.scienceRate, us.taxRate) = (science, tax);
			int owed = us.playerRelationships.Values.Sum(r => r.multiTurnDeals.Where(d => d.dealSubType == DealSubType.GoldPerTurn && d.dealDetails == DealDetails.Outbound).Sum(d => d.goldPerTurn));
			return Math.Max(0, (int)(MostCredit * (income + owed)) - owed);
		}

		// Whether they gave us something that we still pay for, with gold by the
		// turn or a luxury: we don't get out of a debt by going to war. (A luxury
		// for a luxury or for gold by the turn, agreed on the same turn, ends for
		// both.)
		public static bool Owes(Player us, Player them) {
			if (!TryGetRelationship(us, them, out PlayerRelationship r)) {
				return false;
			}
			static bool IsGoods(MultiTurnDeal d) => d.dealSubType is DealSubType.ResourcePerTurn or DealSubType.LuxuryPerTurn;
			HashSet<int> given = r.multiTurnDeals.Where(d => d.dealDetails == DealDetails.Inbound && (IsGoods(d) || d.dealSubType == DealSubType.GoldPerTurn))
				.Select(d => d.turnStartDeal).ToHashSet();
			return r.multiTurnDeals.Any(d => d.dealDetails == DealDetails.Outbound && (IsGoods(d) || d.dealSubType == DealSubType.GoldPerTurn) && !given.Contains(d.turnStartDeal));
		}

		// Deals with all we take in going to taxes: what we can promise to pay
		// by the turn is reckoned so, as the rates are set again after it.
		internal static bool WithoutScience(Player us, Func<bool> deal) {
			(int science, int tax) = (us.scienceRate, us.taxRate);
			us.scienceRate = 0;
			us.taxRate = science + tax;
			try {
				return deal();
			} finally {
				(us.scienceRate, us.taxRate) = (science, tax);
			}
		}

		// Makes a deal in which we pay by the turn.
		private static bool MakeOnCredit(GameData gameData, Player us, Player them, TradeOffer weGive, TradeOffer weWant) {
			if (!WithoutScience(us, () => Make(gameData, us, them, weGive, weWant))) {
				return false;
			}
			credit -= weGive.goldPerTurn;
			log.Information("{Player} buys {Tech} from {Other} for {Turns} gold a turn, {Gold} gold and {Techs} techs", us, weWant.techs[0].Name, them, weGive.goldPerTurn, weGive.gold ?? 0, weGive.techs.Count);
			return true;
		}

		// Buys the tech of theirs that is worth most to us for its price: for
		// techs of ours first, the ones the fewest shields would be sold for,
		// with gold to make up the rest, or change in gold for us.
		private static bool Buy(GameData gameData, Player us, Player them, List<Player> partners, ResearchPlanner.Values values) {
			List<Tech> wanted = them.GetTechsTradableTo(us, gameData.techs).Where(t => !Conquest.HoldsOff(us, t)).ToList();
			if (wanted.Count == 0) {
				return false;
			}
			List<(Tech tech, int price)> ours = ToSell(gameData, us, them).Select(t => (t, gameData.TechCostFor(t, them))).Where(x => x.Item2 > 0).ToList();
			// The luxuries we have to spare cost us nothing.
			List<(string key, int price)> luxuries = SellsLuxuriesTo(us, them) && !Conquest.MayTurnOn(us, them) ? Spares(gameData, us, them).Select(r => (r.Key, PriceOf(gameData, them, r))).ToList() : [];
			int purse = Math.Max(0, us.gold - BudgetPlanner.KeepFor(us, gameData));
			// On the way to the first better government what we take in goes to
			// science.
			bool thrifty = AdvancedTuning.Get(us, RuleCreditKnob) >= .5 && ResearchPlanner.RacesToRule(us);
			foreach (Tech ask in wanted.OrderByDescending(t => values.ToBuy(t) / values.Cost(t))) {
				int price = gameData.TechCostFor(ask, us), full = price;
				TradeOffer weWant = new() { techs = { ask } };
				List<string> along = new();
				foreach ((string key, int worth) in luxuries) {
					if (price >= worth * LeastForLuxury) {
						along.Add(key);
						price -= worth;
					}
				}
				if (Payment(ours, price, purse) is not (List<Tech> techs, int gold)) {
					// The rest over time.
					int paid = ours.Sum(o => o.price) + purse, turns = TradeOffer.DealDuration(gameData), perTurn = (price - paid + turns - 1) / turns;
					if (perTurn > 0 && perTurn <= credit && !Conquest.MayTurnOn(us, them) && (!thrifty || values.IsOnTheWay(ask))) {
						int resale = partners.Count(p => p != them && !p.knownTechs.Contains(ask.id));
						if (values.ToBuy(ask) + resale * full * .15f >= (purse + perTurn * turns) * .8f) {
							TradeOffer all = new() { goldPerTurn = perTurn };
							all.techs.AddRange(ours.Select(o => o.tech));
							all.resources.AddRange(along);
							if (purse > 0) {
								all.gold = purse;
							}
							if (MakeOnCredit(gameData, us, them, all, weWant)) {
								return true;
							}
						}
					}
					continue;
				}
				// Gold is only spent on what is worth it to us, or can be
				// sold on.
				if (gold > 0) {
					int buyers = partners.Count(p => p != them && !p.knownTechs.Contains(ask.id));
					if (values.ToBuy(ask) + buyers * full * .15f < gold * .8f) {
						continue;
					}
				}
				TradeOffer weGive = new();
				weGive.techs.AddRange(techs);
				weGive.resources.AddRange(along);
				if (gold > 0) {
					weGive.gold = gold;
				}
				int change = Math.Min(them.gold, techs.Sum(t => gameData.TechCostFor(t, them)) + gold - price);
				if (change > 0) {
					weWant.gold = change;
				}
				if (Make(gameData, us, them, weGive, weWant)) {
					if (along.Count > 0) {
						log.Information("{Player} gets {Tech}, worth {Price}, from {Other} for {Resources}, {Techs} techs and {Gold} gold, with {Change} gold back", us, ask.Name, full, them, string.Join(", ", along), techs.Count, gold, weWant.gold ?? 0);
					}
					return true;
				}
			}
			return false;
		}

		// What pays the price: the cheapest tech that does alone, or the
		// dearest together, with gold up to the purse.
		private static (List<Tech> techs, int gold)? Payment(List<(Tech tech, int price)> ours, int price, int purse) {
			if (price <= 0) {
				return ([], 0);
			}
			foreach ((Tech tech, int worth) in ours.OrderBy(o => o.price)) {
				if (worth >= price) {
					return ([tech], 0);
				}
			}
			List<Tech> techs = new();
			int sum = 0;
			foreach ((Tech tech, int worth) in ours.OrderByDescending(o => o.price)) {
				if (sum >= price) {
					break;
				}
				techs.Add(tech);
				sum += worth;
			}
			int gold = Math.Max(0, price - sum);
			return gold <= purse ? (techs, gold) : null;
		}

		// How we could pay a civ so much for peace, the ways that cost us least
		// first: in gold, in techs with gold to make up the rest, by the turn, or
		// with nothing else left, with the city that is worth least to it.
		internal static IEnumerable<TradeOffer> WaysToPay(GameData gameData, Player us, Player them, int price) {
			int purse = Math.Max(0, us.gold);
			if (price <= purse) {
				TradeOffer gold = new();
				if (price > 0) {
					gold.gold = price;
				}
				yield return gold;
			}
			List<(Tech tech, int price)> techs = us.GetTechsTradableTo(them, gameData.techs).Where(t => !KeepsFrom(gameData, us, them, t))
				.Select(t => (t, gameData.TechCostFor(t, them))).Where(x => x.Item2 > 0).ToList();
			if (price > 0 && Payment(techs, price, purse) is (List<Tech> give, int rest)) {
				TradeOffer offer = new();
				offer.techs.AddRange(give);
				if (rest > 0) {
					offer.gold = rest;
				}
				yield return offer;
			}
			int turns = TradeOffer.DealDuration(gameData), perTurn = (price - purse + turns - 1) / turns;
			if (perTurn > 0 && TradeOffer.AffordsGoldPerTurn(us, perTurn)) {
				TradeOffer offer = new() { goldPerTurn = perTurn };
				if (purse > 0) {
					offer.gold = purse;
				}
				yield return offer;
			}
			if (price > 0 && Civ3War.On(them) && TradeOffer.TradableCities(us).Select(c => (city: c, worth: PeaceAI.Civ3CityWorth(gameData, them, c)))
					.Where(x => x.worth >= price).OrderBy(x => x.worth).ThenBy(x => x.city.id.ToString()).FirstOrDefault().city is City city) {
				yield return new TradeOffer { cities = { city } };
			}
		}

		// What a civ could give us for a peace that is worth so much gold to it,
		// the most first: towns we could hold, then techs, and gold for the rest.
		// (A Standard AI puts a town of one citizen at 80 gold and one of three at
		// 720, see PeaceAI.Civ3CityWorth.)
		internal static IEnumerable<TradeOffer> WaysToCharge(GameData gameData, Player us, Player them, int worth) {
			List<(City city, Tech tech, int price, float gain)> goods = new();
			if (Civ3War.On(them)) {
				foreach (City c in TradeOffer.TradableCities(them)) {
					goods.Add((c, null, Math.Max(1, PeaceAI.Civ3CityWorth(gameData, them, c)), Conquest.WorthInGold(us, c)));
				}
			}
			foreach (Tech t in them.GetTechsTradableTo(us, gameData.techs)) {
				int price = gameData.TechCostFor(t, us);
				goods.Add((null, t, Math.Max(1, price), price));
			}
			List<(City city, Tech tech, int price, float gain)> taken = new();
			int left = worth, towns = 0;
			foreach ((City city, Tech tech, int price, float gain) in goods.Where(g => g.price <= worth && g.gain >= g.price).OrderByDescending(g => g.gain / g.price)
					.ThenBy(g => g.city?.id.ToString() ?? g.tech.id.ToString())) {
				if (price <= left && (city == null || ++towns < them.cities.Count)) {
					taken.Add((city, tech, price, gain));
					left -= price;
				}
			}
			for (int n = taken.Count; n >= 0; --n) {
				TradeOffer offer = new();
				offer.cities.AddRange(taken.Take(n).Where(g => g.city != null).Select(g => g.city));
				offer.techs.AddRange(taken.Take(n).Where(g => g.tech != null).Select(g => g.tech));
				int rest = Math.Min(Math.Max(0, them.gold), worth - taken.Take(n).Sum(g => g.price));
				if (rest > 0) {
					offer.gold = rest;
				}
				if (!offer.IsEmpty()) {
					yield return offer;
				}
			}
		}

		// Sells them the tech they'd pay most for.
		private static bool Sell(GameData gameData, Player us, Player them) {
			foreach (Tech tech in ToSell(gameData, us, them).OrderByDescending(t => gameData.TechCostFor(t, them))) {
				int price = gameData.TechCostFor(tech, them);
				int turns = TradeOffer.DealDuration(gameData);
				int gold = Math.Min(Math.Max(0, them.gold), price);
				int perTurn = TradingReputationBroken(us, them, gameData.players) && AdvancedTuning.Get(us, CreditKnob) < .5 ? 0 : Math.Min((price - gold) / turns, TradeOffer.MostAiGoldPerTurn(them));
				if (gold + perTurn * turns < Math.Max(LeastPrice, price * LeastShare)) {
					continue;
				}
				TradeOffer weWant = new();
				if (gold > 0) {
					weWant.gold = gold;
				}
				if (perTurn > 0) {
					weWant.goldPerTurn = perTurn;
				}
				if (Make(gameData, us, them, new TradeOffer { techs = { tech } }, weWant)) {
					return true;
				}
			}
			return false;
		}

		// A luxury of theirs for one of ours, or for gold; and our spares for
		// gold (see DealProposalAI).
		private static bool TradeResource(GameData gameData, Player us, Player them) {
			if (Civ3War.On(them) && AdvancedTuning.Get(us, SwapKnob) >= .5) {
				return SwapResource(gameData, us, them);
			}
			if (TradingReputationBroken(us, them, gameData.players) || TradingReputationBroken(them, us, gameData.players)) {
				return false;
			}
			// One we lack for one they lack.
			Resource theirs = Spare(gameData, them, us), ours = Spare(gameData, us, them);
			if (theirs != null && ours != null) {
				TradeOffer weGive = new() { resources = { ours.Key } }, weWant = new() { resources = { theirs.Key } };
				int asks = TradeOffer.ResourceWorth(gameData, them, theirs, given: true, counterpart: us);
				int gets = TradeOffer.ResourceWorth(gameData, them, ours, given: false);
				if (asks > gets) {
					weGive.goldPerTurn = asks - gets;
				}
				if ((weGive.goldPerTurn == 0 || TradeOffer.AffordsGoldPerTurn(us, weGive.goldPerTurn)) && Make(gameData, us, them, weGive, weWant)) {
					return true;
				}
			}
			return DealProposalAI.ResourceDeal(gameData, us, them) is (TradeOffer give, TradeOffer want)
				&& Make(gameData, us, them, give, want);
		}

		// What we can use most of all they can spare, for a luxury of ours that
		// they lack or, once we send them one, for a gold per turn: a Standard
		// AI's terms for another AI (see Civ3Trades). Iron, horses and the like
		// it sells to anyone else too, for the few gold a turn that it values
		// a spare one at (see TradeOffer.ResourceWorth). We send none of those.
		private static bool SwapResource(GameData gameData, Player us, Player them) {
			Dictionary<Resource, int> has = TradeReport.CapitalResources(gameData, us);
			Resource ours = Spare(gameData, us, them);
			foreach (Resource wanted in TradeOffer.TradableResources(gameData, them, us).Where(r => !has.ContainsKey(r))
					.Select(r => (r, worth: r.Category == ResourceCategory.LUXURY ? Civ3Trades.LuxuryValue(us, has) : 3 * Civ3Trades.StrategicValue(gameData, us, r)))
					.Where(x => x.worth > 0).OrderByDescending(x => x.worth).Select(x => x.r)) {
				TradeOffer weWant = new() { resources = { wanted.Key } };
				if ((ours != null && Make(gameData, us, them, new TradeOffer { resources = { ours.Key } }, weWant))
						|| WithoutScience(us, () => Make(gameData, us, them, new TradeOffer { goldPerTurn = 1 }, weWant))
						|| (wanted.Category == ResourceCategory.STRATEGIC && AdvancedTuning.Get(us, SwapKnob) >= 1.5
							&& TradeOffer.ResourceWorth(gameData, them, wanted, given: true, counterpart: us) is int price
							&& WithoutScience(us, () => Make(gameData, us, them, new TradeOffer { goldPerTurn = price }, weWant)))) {
					log.Information("{Player} gets {Resource} from {Other} for {Ours}", us, wanted.Name, them, ours?.Name ?? "gold");
					return true;
				}
				if (log.IsEnabled(Serilog.Events.LogEventLevel.Debug)) {
					TradeOffer weGive = new() { goldPerTurn = TradeOffer.ResourceWorth(gameData, them, wanted, given: true, counterpart: us) };
					WithoutScience(us, () => {
						log.Debug("{Player} can't have {Resource} from {Other}: {Problem}; income {Income}", us, wanted.Name, them,
							TradeOffer.ProblemWithDeal(gameData, us, them, weGive, weWant) ?? (them.WouldAcceptDealFrom(gameData, us, weGive, weWant) ? "too dear" : "refused"), us.CalculateGoldPerTurn());
						return true;
					});
				}
			}
			return false;
		}

		// What a road or a harbor that joins us to them would bring a turn, by the
		// resources they would send us.
		internal static float WorthOfRoute(GameData gameData, Player us, Player them) => WouldSend(gameData, us, them).Sum(r => WorkerPlanner.WorthOfSource(r, us.cities.Count));

		// The iron, horses and the like that they would sell us, that we have none
		// of and could use, and the luxuries they'd swap for one of ours. None if
		// we mean to fight them.
		internal static List<Resource> WouldSend(GameData gameData, Player us, Player them) {
			if (them == us || !Handles(us, them) || them.defeated || !Civ3War.On(them) || AdvancedTuning.Get(us, SwapKnob) < 1.5 || !TryGetRelationship(us, them, out _) || AtWar(us, them)
					|| Conquest.IsVictim(us, them) || Conquest.IsNext(us, them)) {
				return [];
			}
			Dictionary<Resource, int> has = TradeReport.CapitalResources(gameData, us);
			return TradeOffer.TradableResources(gameData, them, us).Where(r => r.Category == ResourceCategory.STRATEGIC && !has.ContainsKey(r) && Civ3Trades.StrategicValue(gameData, us, r) > 0)
				.Concat(Spares(gameData, them, us).Take(Spares(gameData, us, them).Count)).ToList();
		}

		public const string SellLuxuriesKnob = "SellLuxuries";
		public const string BuyLuxuriesKnob = "BuyLuxuries";

		// The least a luxury is sold for, of what it is worth to the buyer.
		private const float LeastForLuxury = .4f;

		// The luxuries we have to spare go to those who lack them: for one of
		// theirs, for techs, or for the gold they have and some more a turn. A
		// Standard AI would pay a gold a turn for each of its cities, and we
		// never asked (on turn 140 there were three such sales open in a game;
		// measured with tools/ai-ladder). None to those we are about to fight,
		// and nothing in advance from those we may turn on next.
		private static bool SellsLuxuriesTo(Player us, Player them) => AdvancedTuning.Get(us, SellLuxuriesKnob) >= .5 && Civ3War.On(them)
			&& !Conquest.IsVictim(us, them) && !Conquest.IsNext(us, them);

		// What the luxury is worth to them for as long as a deal lasts.
		private static int PriceOf(GameData gameData, Player them, Resource luxury) => TradeOffer.ResourceWorth(gameData, them, luxury, given: false) * TradeOffer.DealDuration(gameData);

		private static void TakeLuxuries(GameData gameData, Player us, List<Player> partners) {
			float buys = (float)AdvancedTuning.Get(us, BuyLuxuriesKnob);
			// Swaps come first: they bring us as much as a sale and please our
			// own.
			if (buys > 0 || AdvancedTuning.Get(us, SellLuxuriesKnob) >= .5) {
				foreach (Player them in partners) {
					for (int i = 0; i < 4 && TradeResource(gameData, us, them); ++i) { }
				}
			}
			if (buys > 0) {
				BuyLuxuries(gameData, us, partners, buys);
			}
		}

		private static bool SellLuxury(GameData gameData, Player us, Player them) {
			if (Spare(gameData, us, them) is not Resource luxury) {
				return false;
			}
			int turns = TradeOffer.DealDuration(gameData), price = PriceOf(gameData, them, luxury);
			int gold = Conquest.MayTurnOn(us, them) ? 0 : Math.Min(Math.Max(0, them.gold), price);
			int perTurn = Math.Clamp((price - gold) / turns, 0, TradeOffer.MostAiGoldPerTurn(them));
			if (gold + perTurn * turns < price * LeastForLuxury) {
				return false;
			}
			TradeOffer weWant = new() { goldPerTurn = perTurn };
			if (gold > 0) {
				weWant.gold = gold;
			}
			if (!Make(gameData, us, them, new TradeOffer { resources = { luxury.Key } }, weWant)) {
				return false;
			}
			log.Information("{Player} sells {Resource} to {Other} for {Gold} gold and {PerTurn} a turn, worth {Price} to it", us, luxury.Name, them, gold, perTurn, price);
			return true;
		}

		// Buys those that save us more trade and entertainers than they cost.
		private static void BuyLuxuries(GameData gameData, Player us, List<Player> partners, float least) {
			float? worth = null;
			foreach (Player them in partners.Where(p => Civ3War.On(p) && !Conquest.IsVictim(us, p) && !Conquest.IsNext(us, p))) {
				while (Spare(gameData, them, us) is Resource luxury) {
					int price = TradeOffer.ResourceWorth(gameData, them, luxury, given: true, counterpart: us);
					worth ??= CitizenPlanner.WorthOfLuxury(gameData, us);
					if (price > credit || worth < price * least
							|| !WithoutScience(us, () => Make(gameData, us, them, new TradeOffer { goldPerTurn = price }, new TradeOffer { resources = { luxury.Key } }))) {
						break;
					}
					credit -= price;
					log.Information("{Player} buys {Resource} from {Other} for {PerTurn} a turn, worth {Worth:0.0} to us", us, luxury.Name, them, price, worth);
					worth = null;
				}
			}
		}

		private static Resource Spare(GameData gameData, Player giver, Player receiver) => Spares(gameData, giver, receiver).FirstOrDefault();

		private static List<Resource> Spares(GameData gameData, Player giver, Player receiver) {
			Dictionary<Resource, int> has = TradeReport.CapitalResources(gameData, receiver);
			return TradeOffer.TradableResources(gameData, giver, receiver).FindAll(r => r.Category == ResourceCategory.LUXURY && !has.ContainsKey(r));
		}

		private static bool Make(GameData gameData, Player us, Player them, TradeOffer weGive, TradeOffer weWant) {
			return TradeOffer.ProblemWithDeal(gameData, us, them, weGive, weWant) == null
				&& them.WouldAcceptDealFrom(gameData, us, weGive, weWant)
				&& us.ExecuteDeal(gameData, them, weWant, weGive);
		}
	}
}
