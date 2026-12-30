using System;
using System.Collections.Generic;
using System.Linq;
using C7GameData;
using C7GameData.Save;
using Serilog;
using static C7GameData.PlayerRelationship;

namespace C7Engine.AI {
	// How the Standard AIs trade among themselves, by Civ3's own rules
	// (FUN_004411a0, which every AI runs every turn with every AI it has met
	// and isn't at war with). They swap whatever each lacks and the other
	// can spare until there is no deal left: first resources one for one,
	// then techs, contacts and maps, with gold to even it out. It is why
	// Civ3's AIs keep up with one another in techs.
	//
	// Trades with humans and the other AIs go the usual way (see
	// PlayerAI.AttemptTrading), as do pacts and peace (see Civ3Talks).
	public static class Civ3Trades {
		private static readonly ILogger log = Log.ForContext(typeof(Civ3Trades));

		// Turns it off, for trials against it.
		public const string Off = "no-civ3-trades";

		// A gold per turn counts for its 20 turns.
		private const int GoldPerTurnWorth = 20;

		// A guard against trading for ever.
		private const int MostDeals = 100;

		public static bool Between(Player a, Player b) {
			return Trades(a) && Trades(b);
		}

		private static bool Trades(Player player) {
			return Civ3Style.On(player) && !AiExperiments.Has(player, Off);
		}

		public static void PlayTurn(Player us, GameData gameData) {
			if (!Trades(us) || us.cities.Count == 0) {
				return;
			}
			// Contacts gained on the way are traded with next turn. The first
			// asked changes from turn to turn, as in Civ3.
			List<Player> others = gameData.players.Where(p => p != us && !p.defeated && p.cities.Count > 0 && Between(us, p)
				&& TryGetRelationship(us, p, out _) && TryGetRelationship(p, us, out _)).ToList();
			for (int i = 0; i < others.Count; ++i) {
				Player them = others[(i + gameData.turn) % others.Count];
				if (!AtWar(us, them)) {
					Trade(gameData, us, them);
				}
			}
		}

		internal static void Trade(GameData gameData, Player us, Player them) {
			for (int i = 0; i < MostDeals && SwapResources(gameData, us, them); ++i) { }
			for (int i = 0; i < MostDeals && SwapTechs(gameData, us, them); ++i) { }
			if (EitherKnows(us, them, SaveTech.Flag.EnablesMapTrading)) {
				TradeOffer.GiveMap(us, them, territoryOnly: true);
				TradeOffer.GiveMap(them, us, territoryOnly: true);
			}
		}

		private static bool EitherKnows(Player a, Player b, SaveTech.Flag flag) {
			return a.HasTechEnabling(flag) || b.HasTechEnabling(flag);
		}

		////////////////////////////////////////////////////////////////////
		// Resources

		// The resource each wants most of those only the other has, one for
		// one. A civ with nothing to give for it pays a gold per turn, if it
		// already sends the other some resource.
		private static bool SwapResources(GameData gameData, Player us, Player them) {
			Resource weGive = MostWanted(gameData, us, them);
			Resource theyGive = MostWanted(gameData, them, us);
			if (weGive == null && theyGive == null) {
				return false;
			}
			TradeOffer ours = new(), theirs = new();
			if (!Fill(gameData, us, them, ours, weGive) || !Fill(gameData, them, us, theirs, theyGive)) {
				return false;
			}
			return Execute(gameData, us, them, ours, theirs);
		}

		private static bool Fill(GameData gameData, Player giver, Player receiver, TradeOffer offer, Resource resource) {
			if (resource != null) {
				offer.resources.Add(resource.Key);
				return true;
			}
			offer.goldPerTurn = 1;
			return TradeReport.ResourceDeals(gameData, giver, DealDetails.Outbound).Any(d => d.partner == receiver);
		}

		// Whether we'd take an Advanced AI's offer of a resource, or of a gold
		// per turn if it sends us some already, for one of ours: what we'd
		// settle with a Standard AI. Null if the deal isn't one of these.
		internal static bool? WouldSwap(GameData gameData, Player us, Player them, TradeOffer theirOffer, TradeOffer ourOffer) {
			if (!Trades(us) || ourOffer.resources?.Count != 1 || theirOffer.resources?.Count > 1) {
				return null;
			}
			TradeOffer ourRest = ourOffer.Copy(), theirRest = theirOffer.Copy();
			ourRest.resources.Clear();
			theirRest.resources.Clear();
			theirRest.goldPerTurn = 0;
			if (!ourRest.IsEmpty() || !theirRest.IsEmpty() || !Lacks(gameData, us, them, ourOffer.resources[0])) {
				return null;
			}
			if (theirOffer.resources.Count == 1) {
				return Lacks(gameData, them, us, theirOffer.resources[0]) ? true : null;
			}
			return theirOffer.goldPerTurn > 0 && TradeReport.ResourceDeals(gameData, them, DealDetails.Outbound).Any(d => d.partner == us) ? true : null;
		}

		private static bool Lacks(GameData gameData, Player giver, Player receiver, string resource) {
			Dictionary<Resource, int> has = TradeReport.CapitalResources(gameData, receiver);
			return Wanted(gameData, giver, receiver, has).Any(r => r.Key == resource
				&& (r.Category == ResourceCategory.LUXURY || StrategicValue(gameData, receiver, r) > 0));
		}

		private static Resource MostWanted(GameData gameData, Player giver, Player receiver) {
			Dictionary<Resource, int> has = TradeReport.CapitalResources(gameData, receiver);
			return Wanted(gameData, giver, receiver, has)
				.Select(r => (r, worth: r.Category == ResourceCategory.LUXURY ? LuxuryValue(receiver, has) : StrategicValue(gameData, receiver, r)))
				.Where(x => x.worth > 0)
				.OrderByDescending(x => x.worth).Select(x => x.r).FirstOrDefault();
		}

		// What the giver can spare that the receiver hasn't.
		internal static IEnumerable<Resource> Wanted(GameData gameData, Player giver, Player receiver, Dictionary<Resource, int> receiverHas) {
			return TradeOffer.TradableResources(gameData, giver, receiver).Where(r => !receiverHas.ContainsKey(r));
		}

		// Civ3's Leader_ai_eval_luxury_resource (0x43d360) and _strategic_
		// (0x43d150), without what they add for how few civs have it.
		internal static int LuxuryValue(Player player, Dictionary<Resource, int> has) {
			int luxuries = has.Keys.Count(r => r.Category == ResourceCategory.LUXURY) + 1;
			// With a marketplace the third and fourth please 2, and so on.
			int extra = (luxuries + 1) / 2 - 1;
			int markets = player.cities.Count(c => c.constructed_buildings.Any(b => b.building.increasesLuxuryTrade));
			return (extra * markets + player.cities.Count + 1) / 2 * 20;
		}

		internal static int StrategicValue(GameData gameData, Player player, Resource resource) {
			int uses = gameData.Terraforms.Count(t => t.RequiredResources.Contains(resource)
				&& (t.RequiredTech == null || player.knownTechs.Contains(t.RequiredTech)));
			uses += gameData.unitPrototypes.Count(u => u.requiredResources.Contains(resource) && !u.unproducible
				&& u.IsProducibleBy(player.civilization) && player.HasRequiredTechnology(u));
			uses += gameData.Buildings.Count(b => b.requiredResources.Contains(resource) && player.HasRequiredTechnology(b));
			return (player.cities.Count / 3 + 1) * uses * 20;
		}

		////////////////////////////////////////////////////////////////////
		// Techs, contacts and maps

		// The cheapest tech each can teach the other, every introduction
		// either can make, the owing side's world map, its gold, and gold per
		// turn, in that order, until the two sides are within the
		// difficulty's AI-to-AI trade rate of each other.
		private static bool SwapTechs(GameData gameData, Player us, Player them) {
			TradeOffer ours = new(), theirs = new();
			int weGive = OfferTech(gameData, us, them, ours) + OfferContacts(gameData, us, them, ours);
			int theyGive = OfferTech(gameData, them, us, theirs) + OfferContacts(gameData, them, us, theirs);

			if (weGive > theyGive) {
				theyGive = Even(gameData, them, us, theirs, theyGive, weGive);
			} else if (theyGive > weGive) {
				weGive = Even(gameData, us, them, ours, weGive, theyGive);
			}

			long rate = gameData.gameDifficulty.AIToAITradeRate;
			if (rate * weGive / 100 <= theyGive || rate * theyGive / 100 <= weGive) {
				return false;
			}
			return Execute(gameData, us, them, ours, theirs);
		}

		private static int OfferTech(GameData gameData, Player giver, Player receiver, TradeOffer offer) {
			Tech cheapest = null;
			int least = 0;
			foreach (Tech tech in giver.GetTechsTradableTo(receiver, gameData.techs)) {
				int value = Civ3Techs.TradeValue(gameData, receiver, tech);
				if (cheapest == null || value < least) {
					(cheapest, least) = (tech, value);
				}
			}
			if (cheapest != null) {
				offer.techs.Add(cheapest);
			}
			return least;
		}

		private static int OfferContacts(GameData gameData, Player giver, Player receiver, TradeOffer offer) {
			int value = 0;
			foreach (Player third in TradeOffer.TradableContacts(gameData, giver, receiver)) {
				offer.contacts.Add(third.id);
				value += ContactValue(gameData, receiver, third);
			}
			return value;
		}

		// 0x43a130: more for a civ with more cities or techs, less for one
		// that others we both know could introduce.
		internal static int ContactValue(GameData gameData, Player player, Player third) {
			int value = 20 * (third.cities.Count + 2) + 20 * Math.Max(0, third.knownTechs.Count - player.knownTechs.Count);
			int between = gameData.players.Count(p => !p.IsIndependent && !p.defeated
				&& player.playerRelationships.ContainsKey(p.id) && third.playerRelationships.ContainsKey(p.id));
			return value / Math.Max(1, between);
		}

		// What the giver's map is worth to the receiver (0x44b4b0). Land few
		// have seen is worth more to a human.
		internal static int MapValue(GameData gameData, Player giver, Player receiver, bool territoryOnly) {
			int value = TradeOffer.MapTiles(giver, receiver, territoryOnly).Sum(t => t.IsWater() ? 1
				: receiver.isHuman && gameData.players.Count(p => !p.IsIndependent && !p.defeated && p.tileKnowledge.isTileKnown(t)) < 2 ? 12 : 4);
			return value == 0 ? 0 : Math.Max(1, value / 16);
		}

		// Adds what the owing side has to make its offer worth the other's,
		// and returns what it is then worth.
		private static int Even(GameData gameData, Player payer, Player other, TradeOffer offer, int value, int wanted) {
			if (EitherKnows(payer, other, SaveTech.Flag.EnablesMapTrading)) {
				int map = MapValue(gameData, payer, other, territoryOnly: false);
				if (map > 0) {
					offer.worldMap = true;
					value += map;
				}
				if (value >= wanted) {
					return wanted;
				}
			}
			int gold = Math.Min(wanted - value, Math.Max(0, payer.gold));
			if (gold > 0) {
				offer.gold = gold;
				value += gold;
			}
			int owed = wanted - value;
			int perTurn = Math.Min(owed / GoldPerTurnWorth, payer.CalculateGoldPerTurn() - 1);
			if (perTurn > 0 && !Pacts.Embargoes(payer, other) && !Pacts.Embargoes(other, payer)) {
				offer.goldPerTurn = perTurn;
				value += Math.Min(owed, perTurn * GoldPerTurnWorth);
			}
			return value;
		}

		private static bool Execute(GameData gameData, Player us, Player them, TradeOffer ours, TradeOffer theirs) {
			if (TradeOffer.ProblemWithDeal(gameData, us, them, ours, theirs) is string problem) {
				log.Debug("{Us} and {Them} can't trade: {Problem}", us, them, problem);
				return false;
			}
			return us.ExecuteDeal(gameData, them, theirs, ours);
		}
	}
}
