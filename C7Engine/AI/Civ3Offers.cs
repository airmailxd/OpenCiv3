using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using C7GameData;
using C7GameData.Save;
using Serilog;
using static C7GameData.PlayerRelationship;

namespace C7Engine.AI {
	// What the Standard AI says to humans of its own accord, by Civ3's own
	// rules (the last part of Leader_begin_turn, 0x448650, and what it calls).
	//
	// One turn in eight, a civ goes over the humans it has met. To one it is
	// at war with it offers peace. Of the others it demands something
	// (0x43d4b0) if it is strong enough and the rolls allow. Failing that, it
	// offers half the time a luxury for a luxury, a tech, a swap of maps or
	// an introduction (0x43b5a0), and otherwise a mutual protection pact, a
	// military alliance or an embargo. Whatever it says, it then leaves that
	// human alone for 32 turns. On first meeting a human it offers a trade at
	// once, if it has one to make.
	//
	// It prices everything as it does for other AIs (see Civ3Trades and
	// Civ3Talks), plus a markup for the difficulty and its attitude, and
	// never pays to even a deal out: if the human can't, there is no offer.
	//
	// This replaces, for humans, TributeDemands' timing and wants,
	// PlayerAI.AttemptTrading, PeaceAI.ProposePeace and RightOfPassageAI's
	// requests: Civ3's AI doesn't ask a human for a right of passage alone.
	// Deals that run out are still renewed (see DealRenewal).
	//
	// Not Civ3's: it skips the wait of 32 turns in online games; here it
	// holds in every game. Captured workers aren't asked back for peace, and
	// techs aren't held back for being unlike the civ's own flavours.
	public static class Civ3Offers {
		private static readonly ILogger log = Log.ForContext(typeof(Civ3Offers));

		// Turns it off, for trials against it.
		public const string Off = "no-civ3-offers";

		public const int TurnsBetweenTalks = 32;
		private const int GoldPerTurnWorth = 20;

		// A demand is for about this much, in gold, and never for more gold
		// than MostGoldDemanded.
		private const int DemandWorth = 20;
		private const int MostGoldDemanded = 100;

		public static bool On(Player player) {
			return Civ3Style.On(player) && !AiExperiments.Has(player, Off);
		}

		// Whether the AI's talk with the other is settled here.
		public static bool Between(Player ai, Player human) {
			return human != null && human.isHuman && On(ai);
		}

		private static bool OneIn(int n) => n <= 1 || GameData.rng.Next(n) == 0;

		// Playing by email, the AIs have their say at the start of the
		// human's turn, onlyWith them (see PlayByEmail.HearFromAIs).
		public static async Task PlayTurn(Player us, GameData gameData, Player onlyWith = null) {
			if (!On(us) || us.defeated || us.cities.Count == 0) {
				return;
			}
			bool? talks = null;
			foreach (Player them in gameData.players.ToList()) {
				if (them == us || !them.isHuman || them.defeated || !them.isIncludedInGame
						|| (onlyWith != null && them != onlyWith)
						|| !TryGetRelationship(us, them, out PlayerRelationship view) || !TryGetRelationship(them, us, out _)
						|| !EngineStorage.IsPlayerReachable(them.id)) {
					continue;
				}
				bool justMet = view.firstContactTurn >= 0 && gameData.turn - view.firstContactTurn <= 1 && LastTalk(view) < 0;
				if (justMet && !view.AtWar()) {
					if (Trade(gameData, us, them, justMet: true) is Deal first) {
						await Offer(gameData, us, them, first);
					}
					continue;
				}
				talks ??= OneIn(8);
				if (talks == true && MayTalk(gameData, us, them, view)) {
					await Talk(gameData, us, them);
				}
			}
		}

		// The turn we last said something to them, or -1.
		private static int LastTalk(PlayerRelationship view) {
			return Math.Max(view.lastPeaceProposalTurn, Math.Max(view.lastDealOfferTurn, view.lastTributeDemandTurn));
		}

		internal static bool MayTalk(GameData gameData, Player us, Player them, PlayerRelationship view) {
			int last = LastTalk(view);
			return (last < 0 || gameData.turn - last >= TurnsBetweenTalks)
				// Not in the same breath as telling them to leave our land.
				&& view.lastWithdrawalDemandTurn != gameData.turn
				&& us.WillAcceptCommunicationFrom(them, gameData.turn);
		}

		internal static async Task Talk(GameData gameData, Player us, Player them) {
			if (AtWar(us, them)) {
				if (Peace(gameData, us, them) is Deal peace) {
					await Offer(gameData, us, them, peace);
				}
				return;
			}
			if (Demand(gameData, us, them) is TradeOffer tribute && RollsToDemand(gameData, us, them)) {
				await TributeDemands.DemandFrom(us, them, tribute, gameData);
				return;
			}
			Deal? deal = OneIn(2) ? null : Trade(gameData, us, them, justMet: false);
			deal ??= Pact(gameData, us, them);
			if (deal is Deal offer) {
				await Offer(gameData, us, them, offer);
			}
		}

		internal readonly record struct Deal(TradeOffer WeGive, TradeOffer WeWant);

		private static async Task Offer(GameData gameData, Player us, Player them, Deal deal) {
			us.playerRelationships[them.id].lastDealOfferTurn = gameData.turn;
			log.Information("{Us} offers {Them} {Give} for {Want}", us, them, deal.WeGive.ToString(), deal.WeWant.ToString());
			// The human receiving the offer takes the UI to respond.
			if (EngineStorage.uiFollowsActivePlayer) {
				EngineStorage.uiControllerID = them.id;
			}
			EngineStorage.diplomacyPlayerID = them.id;
			EngineStorage.diplomacyAIPlayerID = us.id;
			EngineStorage.standingOffer = (deal.WeGive.Copy(), deal.WeWant.Copy());
			new MsgShowTradeOffer(us, them, deal.WeWant, deal.WeGive, DealProposalAI.Greeting(gameData, deal.WeGive, deal.WeWant)).send();
			await EngineStorage.WaitForDiplomacyCompleted(them.id);
			EngineStorage.diplomacyPlayerID = null;
			EngineStorage.diplomacyAIPlayerID = null;
			EngineStorage.standingOffer = null;
		}

		// The deal, if the rules allow it.
		private static Deal? Checked(GameData gameData, Player us, Player them, TradeOffer weGive, TradeOffer weWant) {
			if (TradeOffer.ProblemWithDeal(gameData, us, them, weGive, weWant) is string problem) {
				log.Debug("{Us} can't offer {Them} a deal: {Problem}", us, them, problem);
				return null;
			}
			return new Deal(weGive, weWant);
		}

		////////////////////////////////////////////////////////////////////
		// Prices

		private static int Difficulty(GameData gameData) {
			string name = gameData.gameDifficulty?.Name;
			return Math.Max(0, gameData.difficulties.FindIndex(d => d.Name == name));
		}

		// What we ask for something worth this much to them (0x43a000).
		internal static int Asking(GameData gameData, Player us, Player them, int worth, bool haggle = true) {
			int difficulty = Difficulty(gameData);
			if (haggle && difficulty > 0) {
				worth = (100 + GameData.rng.Next(2 * difficulty)) * worth / 100;
			}
			// A higher attitude is a worse one.
			int attitude = Attitudes.Points(gameData, us, them) ?? 0;
			int markup = (StockWarPlotting.EffectiveAggressionLevel(gameData, us) + 2) * difficulty;
			int size = Math.Max(1, (gameData.map.numTilesWide + gameData.map.numTilesTall) / 2);
			return (markup * attitude * (attitude > 0 ? 2 : 1) / size + 100 + markup) * worth / 100;
		}

		// The tech of theirs we want to make up what is owed (0x43c070): the
		// one worth most to us within it, or else a dearer one.
		private static int AddTech(GameData gameData, Player us, Player them, TradeOffer weWant, int worth, int asked) {
			if (worth >= asked) {
				return worth;
			}
			Tech best = null;
			int bestValue = 0;
			foreach (Tech tech in them.GetTechsTradableTo(us, gameData.techs)) {
				int value = Civ3Techs.TradeValue(gameData, us, tech);
				if (value > asked - worth ? best == null || value < bestValue : value > bestValue) {
					(best, bestValue) = (tech, value);
				}
			}
			if (best != null) {
				weWant.techs.Add(best);
			}
			return worth + bestValue;
		}

		// And their gold for the rest (0x43c180), rounded up to a ten.
		private static int AddGold(Player them, TradeOffer weWant, int worth, int asked) {
			int owed = asked - worth;
			if (owed <= 0 || them.gold <= 0) {
				return worth;
			}
			int gold = Math.Min(owed, them.gold);
			if (gold > 25 && gold % 10 != 0) {
				gold = Math.Min(them.gold, gold + 10 - gold % 10);
			}
			weWant.gold = gold;
			return worth + gold;
		}

		// Or their gold per turn, of which we count nine tenths.
		private static int AddGoldPerTurn(Player us, Player them, TradeOffer weWant, int worth, int asked) {
			int owed = asked - worth;
			int most = them.CalculateGoldPerTurn() * GoldPerTurnWorth;
			if (owed <= 0 || most <= 0 || Pacts.Embargoes(us, them) || Pacts.Embargoes(them, us)) {
				return worth;
			}
			int gold = Math.Min(most, (owed * 10 + 8) / 9);
			if (gold > 25 && gold % 10 != 0) {
				gold = Math.Min(most, gold + 10 - gold % 10);
			}
			int perTurn = (gold + GoldPerTurnWorth - 1) / GoldPerTurnWorth;
			weWant.goldPerTurn = perTurn;
			return worth + gold * 9 / 10;
		}

		////////////////////////////////////////////////////////////////////
		// Trades (0x43b5a0)

		internal static Deal? Trade(GameData gameData, Player us, Player them, bool justMet) {
			bool haggle = !justMet;
			if (LuxuryForLuxury(gameData, us, them, haggle) is Deal luxury && (justMet || OneIn(2))) {
				return luxury;
			}
			if (TechOffer(gameData, us, them, haggle) is Deal tech && (justMet || OneIn(4))) {
				return tech;
			}
			if (Maps(gameData, us, them, haggle, territoryOnly: true) is Deal territory && (justMet || OneIn(3))) {
				return territory;
			}
			if (Maps(gameData, us, them, haggle, territoryOnly: false) is Deal world && (justMet || OneIn(2))) {
				return world;
			}
			return Introduction(gameData, us, them, haggle);
		}

		// The spare luxury they want least, for one of theirs, and gold per
		// turn if ours is worth more (0x43e380).
		internal static Deal? LuxuryForLuxury(GameData gameData, Player us, Player them, bool haggle = true) {
			(Resource ours, int worth) = LeastLuxury(gameData, us, them, 0);
			if (ours == null) {
				return null;
			}
			int asked = Asking(gameData, us, them, worth, haggle);
			(Resource theirs, int got) = LeastLuxury(gameData, them, us, asked - them.gold);
			if (theirs == null) {
				return null;
			}
			TradeOffer weWant = new() { resources = { theirs.Key } };
			return AddGoldPerTurn(us, them, weWant, got, asked) < asked ? null
				: Checked(gameData, us, them, new TradeOffer { resources = { ours.Key } }, weWant);
		}

		private static (Resource, int) LeastLuxury(GameData gameData, Player giver, Player receiver, int above) {
			Dictionary<Resource, int> has = TradeReport.CapitalResources(gameData, receiver);
			return Civ3Trades.Wanted(gameData, giver, receiver, has).Where(r => r.Category == ResourceCategory.LUXURY)
				.Select(r => (r, worth: Civ3Trades.LuxuryValue(receiver, has)))
				.Where(x => x.worth > Math.Max(0, above)).OrderBy(x => x.worth).FirstOrDefault();
		}

		// The tech worth least to them, but not the one they are researching
		// if there is another, for a tech and gold (0x43e0f0).
		internal static Deal? TechOffer(GameData gameData, Player us, Player them, bool haggle = true) {
			Tech tech = us.GetTechsTradableTo(them, gameData.techs)
				.OrderBy(t => t.id == them.currentlyResearchedTech).ThenBy(t => Civ3Techs.TradeValue(gameData, them, t)).FirstOrDefault();
			if (tech == null) {
				return null;
			}
			return ForTechAndGold(gameData, us, them, new TradeOffer { techs = { tech } }, new TradeOffer(),
				Civ3Techs.TradeValue(gameData, them, tech), 0, haggle);
		}

		// Each other's maps, and a tech and gold (0x43e9b0, 0x43e7f0).
		internal static Deal? Maps(GameData gameData, Player us, Player them, bool haggle, bool territoryOnly) {
			if (TradeOffer.ProblemTradingMaps(gameData, us, them) != null) {
				return null;
			}
			int ours = Civ3Trades.MapValue(gameData, us, them, territoryOnly), theirs = Civ3Trades.MapValue(gameData, them, us, territoryOnly);
			if (ours == 0 || theirs == 0) {
				return null;
			}
			return ForTechAndGold(gameData, us, them, Map(territoryOnly), Map(territoryOnly), ours, theirs, haggle);
		}

		private static TradeOffer Map(bool territoryOnly) => new() { territoryMap = territoryOnly, worldMap = !territoryOnly };

		// The first civ they haven't met, for the first we haven't, and a
		// tech and gold (0x43eb70).
		internal static Deal? Introduction(GameData gameData, Player us, Player them, bool haggle = true) {
			if (TradeOffer.TradableContacts(gameData, us, them).FirstOrDefault() is not Player ours) {
				return null;
			}
			TradeOffer weWant = new();
			int got = 0;
			if (TradeOffer.TradableContacts(gameData, them, us).FirstOrDefault() is Player theirs) {
				weWant.contacts.Add(theirs.id);
				got = Civ3Trades.ContactValue(gameData, us, theirs);
			}
			return ForTechAndGold(gameData, us, them, new TradeOffer { contacts = { ours.id } }, weWant,
				Civ3Trades.ContactValue(gameData, them, ours), got, haggle);
		}

		private static Deal? ForTechAndGold(GameData gameData, Player us, Player them, TradeOffer weGive, TradeOffer weWant, int worth, int got, bool haggle) {
			int asked = Asking(gameData, us, them, worth, haggle);
			got = AddTech(gameData, us, them, weWant, got, asked);
			got = AddGold(them, weWant, got, asked);
			return got < asked ? null : Checked(gameData, us, them, weGive, weWant);
		}

		////////////////////////////////////////////////////////////////////
		// Pacts

		internal static Deal? Pact(GameData gameData, Player us, Player them) {
			if (ProtectionPact(gameData, us, them) is Deal pact && OneIn(3)) {
				return pact;
			}
			if (Alliance(gameData, us, them) is Deal alliance && OneIn(2)) {
				return alliance;
			}
			return Embargo(gameData, us, them);
		}

		// If it is worth more to them, they pay us by the turn (0x43f5d0).
		internal static Deal? ProtectionPact(GameData gameData, Player us, Player them) {
			if (Pacts.ProblemSigningMutualProtectionPact(gameData, us, them) != null) {
				return null;
			}
			int got = Civ3Talks.PactValue(gameData, us, them);
			int asked = Asking(gameData, us, them, Civ3Talks.PactValue(gameData, them, us));
			bool passage = RightOfPassage.CanSign(gameData, us, them);
			TradeOffer weWant = new() { mutualProtectionPact = true, rightOfPassage = passage };
			return AddGoldPerTurn(us, them, weWant, got, asked) < asked ? null
				: Checked(gameData, us, them, new TradeOffer { mutualProtectionPact = true, rightOfPassage = passage }, weWant);
		}

		// Against the enemy where it is worth more to us than to them, by the
		// least (0x43f900). Nobody pays.
		internal static Deal? Alliance(GameData gameData, Player us, Player them) {
			if (Pacts.HasDeal(us, them, DealSubType.MutualProtectionPact)) {
				return null;
			}
			Player enemy = LeastGain(gameData, us, them, e => Civ3Talks.CanAsk(gameData, us, them, e),
				e => (Civ3Talks.WarValue(gameData, us, them, e), Civ3Talks.WarValue(gameData, them, us, e)));
			if (enemy == null) {
				return null;
			}
			bool passage = RightOfPassage.CanSign(gameData, us, them);
			return Checked(gameData, us, them, new TradeOffer { militaryAllianceAgainst = enemy.id, rightOfPassage = passage },
				new TradeOffer { militaryAllianceAgainst = enemy.id, rightOfPassage = passage });
		}

		// The same for an embargo (0x43fb60).
		internal static Deal? Embargo(GameData gameData, Player us, Player them) {
			Player enemy = LeastGain(gameData, us, them, e => Pacts.ProblemSigningTradeEmbargo(gameData, us, them, e) == null,
				e => (Civ3Talks.EmbargoValue(gameData, us, e), Civ3Talks.EmbargoValue(gameData, them, e)));
			return enemy == null ? null : Checked(gameData, us, them, new TradeOffer { tradeEmbargoAgainst = enemy.id },
				new TradeOffer { tradeEmbargoAgainst = enemy.id });
		}

		private static Player LeastGain(GameData gameData, Player us, Player them, Func<Player, bool> possible, Func<Player, (int ours, int theirs)> worth) {
			Player best = null;
			int least = int.MaxValue;
			foreach (Player enemy in gameData.players) {
				if (enemy == us || enemy == them || enemy.IsIndependent || enemy.defeated || !AtWar(us, enemy) || AtWar(them, enemy)
						|| !TryGetRelationship(them, enemy, out _) || !possible(enemy)) {
					continue;
				}
				(int ours, int theirs) = worth(enemy);
				int gain = ours - Asking(gameData, us, them, theirs);
				if (gain > 0 && gain < least) {
					(best, least) = (enemy, gain);
				}
			}
			return best;
		}

		////////////////////////////////////////////////////////////////////
		// Peace (0x43ee40)

		// They pay the difference if they want it more, with a tech, gold and
		// gold per turn. If we do, we offer peace and nothing more.
		internal static Deal? Peace(GameData gameData, Player us, Player them) {
			if (gameData.AreInLockedWar(us, them) || TotalWar.RefusesPeace(us, them) || TotalWar.RefusesPeace(them, us)) {
				return null;
			}
			int got = Civ3Talks.WantsPeace(gameData, us, them), asked = Civ3Talks.WantsPeace(gameData, them, us);
			TradeOffer weWant = new() { partOfPeaceTreaty = true };
			got = AddTech(gameData, us, them, weWant, got, asked);
			got = AddGold(them, weWant, got, asked);
			got = AddGoldPerTurn(us, them, weWant, got, asked);
			return got < asked ? null : Checked(gameData, us, them, new TradeOffer { partOfPeaceTreaty = true }, weWant);
		}

		////////////////////////////////////////////////////////////////////
		// Demands

		// What we would demand of them (Leader_demand_items, 0x43d4b0), or
		// null: an introduction, a strategic resource, a luxury, a tech, a
		// map or gold, in that order, until it comes to 20 gold's worth.
		internal static TradeOffer Demand(GameData gameData, Player us, Player them) {
			TradeOffer tribute = new();
			int worth = 0;
			Player third = TradeOffer.TradableContacts(gameData, them, us).OrderByDescending(p => Civ3Trades.ContactValue(gameData, us, p)).FirstOrDefault();
			if (third != null) {
				tribute.contacts.Add(third.id);
				worth += Civ3Trades.ContactValue(gameData, us, third);
			}
			Dictionary<Resource, int> has = TradeReport.CapitalResources(gameData, us);
			foreach (ResourceCategory category in new[] { ResourceCategory.STRATEGIC, ResourceCategory.LUXURY }) {
				if (worth >= DemandWorth) {
					break;
				}
				(Resource resource, int value) = Civ3Trades.Wanted(gameData, them, us, has).Where(r => r.Category == category)
					.Select(r => (r, value: category == ResourceCategory.LUXURY ? Civ3Trades.LuxuryValue(us, has) : Civ3Trades.StrategicValue(gameData, us, r)))
					.Where(x => x.value > 0).OrderByDescending(x => x.value).FirstOrDefault();
				if (resource != null) {
					tribute.resources.Add(resource.Key);
					worth += value;
				}
			}
			worth = AddTech(gameData, us, them, tribute, worth, DemandWorth);
			if (worth < DemandWorth && TradeOffer.ProblemTradingMaps(gameData, them, us) == null) {
				int territory = Civ3Trades.MapValue(gameData, them, us, territoryOnly: true);
				int world = territory > 0 ? 0 : Civ3Trades.MapValue(gameData, them, us, territoryOnly: false);
				tribute.territoryMap = territory > 0;
				tribute.worldMap = world > 0;
				worth += territory + world;
			}
			if (worth < DemandWorth && them.gold > 0) {
				int owed = DemandWorth - worth;
				int gold = Math.Min(MostGoldDemanded, owed < them.gold ? owed + (them.gold - owed) / 20 : them.gold);
				tribute.gold = gold;
				worth += gold;
			}
			return worth > 0 && TradeOffer.ProblemWithDeal(gameData, them, us, tribute, new TradeOffer()) == null ? tribute : null;
		}

		// Whether we demand it now. The ranks and rolls are TributeDemands';
		// a civ that has lost more to them than they to it doesn't dare.
		internal static bool RollsToDemand(GameData gameData, Player us, Player them) {
			return TributeDemands.PowerPlaceAllows(gameData, us, them) && PeaceAI.WarLosses(us, them) <= PeaceAI.WarLosses(them, us)
				&& TributeDemands.RollsToDemand(us, them, gameData);
		}

		// Whether we go to war over a refusal
		// (Leader_ai_roll_to_declare_after_provocation, 0x442940).
		internal static bool RollsForWar(GameData gameData, Player us, Player them) {
			int x = StockWarPlotting.EffectiveAggressionLevel(gameData, us) - Math.Clamp(us.government?.warWeariness ?? 0, 0, 2);
			// Civ3 counts the barbarians too.
			int players = gameData.players.Count(p => !p.IsIndependent && !p.defeated) + 1;
			x += Attitudes.Level(gameData, us, them) switch {
				AttitudeLevel.Gracious => 1 - players,
				AttitudeLevel.Polite => -1,
				AttitudeLevel.Annoyed => 1,
				AttitudeLevel.Furious => players - 1,
				_ => 0,
			};
			x -= Math.Max(0, PeaceAI.WarLosses(us, them) - PeaceAI.WarLosses(them, us)) / Math.Max(1, us.cities.Count);
			return TributeDemands.PowerPlace(gameData, us) <= x + GameData.rng.Next(TributeDemands.PowerPlace(gameData, them));
		}
	}
}
