using System;
using System.Collections.Generic;
using System.Linq;
using C7GameData;
using Serilog;
using static C7GameData.PlayerRelationship;

namespace C7Engine.AI {
	// What the Standard AIs settle among themselves, by Civ3's own rules
	// (Civ3 FUN_004401d0, "ai_negotiate_with_other_ai"): peace when at war,
	// and otherwise rights of passage, mutual protection pacts, and embargoes
	// and military alliances against the civs they fight. Alliances are how
	// Civ3's wars spread. See Civ3Trades for techs and
	// resources, and Civ3Offers for talk with humans.
	//
	// Each formula below is Civ3's, on the engine's own figures. UNVERIFIED:
	// - the losses of a war (Civ3's "war damage memory") are
	//   PeaceAI.WarLosses;
	// - Civ3's war cooldown is refuseContactUntilTurn at war, and
	//   StockWarPlotting.InPeaceCooldown at peace.
	public static class Civ3Talks {
		private static readonly ILogger log = Log.ForContext(typeof(Civ3Talks));

		// Civ3's values count in twentieths.
		private const int Gold = 20;

		// Whether the two settle their affairs here.
		public static bool Between(Player a, Player b) {
			return a != null && b != null && !a.isHuman && !b.isHuman && Civ3War.On(a) && Civ3War.On(b);
		}

		public static void PlayTurn(Player us, GameData gameData) {
			if (us.isHuman || us.IsIndependent || us.cities.Count == 0 || !Civ3War.On(us)) {
				return;
			}
			foreach (Player them in gameData.players.ToList()) {
				if (them == us || them.IsIndependent || them.defeated || them.cities.Count == 0 || !Between(us, them)
						|| !TryGetRelationship(us, them, out _) || !TryGetRelationship(them, us, out _)
						|| !OneIn(4)) {
					continue;
				}
				if (AtWar(us, them)) {
					TalkPeace(gameData, us, them);
				} else {
					TalkPacts(gameData, us, them);
				}
			}
		}

		private static bool OneIn(int n) => n <= 1 || GameData.rng.Next(n) == 0;

		private static void TalkPeace(GameData gameData, Player us, Player them) {
			if (gameData.AreInLockedWar(us, them) || TotalWar.RefusesPeace(us, them) || TotalWar.RefusesPeace(them, us)
					|| !us.WillAcceptCommunicationFrom(them, gameData.turn) || !them.WillAcceptCommunicationFrom(us, gameData.turn)
					|| !OneIn(PeaceOdds(gameData, us, them))) {
				return;
			}
			// The side that wants it more pays the difference.
			int gold = WantsPeace(gameData, us, them) - WantsPeace(gameData, them, us);
			TradeOffer weGive = new() { partOfPeaceTreaty = true };
			TradeOffer weWant = new() { partOfPeaceTreaty = true };
			if (gold > 0) {
				Pay(weGive, us, gold);
			} else {
				Pay(weWant, them, -gold);
			}
			us.ExecuteDeal(gameData, them, weWant, weGive);
		}

		private static void Pay(TradeOffer offer, Player payer, int gold) {
			gold = Math.Min(gold, payer.gold);
			if (gold > 0) {
				offer.gold = gold;
			}
		}

		// The two make peace on one in this many tries.
		internal static int PeaceOdds(GameData gameData, Player us, Player them) {
			int n = 4 * AlliesAgainst(gameData, us, them) + 4 * AlliesAgainst(gameData, them, us);
			int players = Players(gameData);
			foreach ((Player a, Player b) in new[] { (us, them), (them, us) }) {
				if (a.cities.Count < 2 * a.GetAdjustedOptimalCityNumber(gameData)) {
					++n;
				}
				if (Wars(gameData, a) < 2) {
					++n;
				}
				if (32 - StockWarPlotting.PowerRank(gameData, a) <= (players - 1) / 2) {
					++n;
				}
				// "War weariness points": how far the war on them has tired
				// a's people.
				if ((a.government?.warWeariness ?? 0) == 0 || a.playerRelationships[b.id].warWearinessPoints < 60) {
					n += 2;
				}
				if (GoesForCityOf(a, b)) {
					n += 2;
				}
				n += StockWarPlotting.EffectiveAggressionLevel(gameData, a);
			}
			int ours = PeaceAI.WarLosses(us, them), theirs = PeaceAI.WarLosses(them, us);
			if (theirs / 2 <= ours && ours / 2 <= theirs) {
				++n;
			}
			if (ShareLand(us, them)) {
				n += 2;
			}
			if (gameData.victoryConditions is VictoryConditions v && (v.CityElimination || v.Regicide || v.MassRegicide)) {
				--n;
			}
			return Math.Max(1, n - 1);
		}

		private static bool GoesForCityOf(Player a, Player b) {
			return a.cities.Find(c => c.IsCapital()) is City capital
				&& Civ3War.TargetCity(a, capital.location.continent)?.owner == b;
		}

		// What peace with them is worth to the player, in gold (Civ3
		// FUN_0043ac30).
		internal static int WantsPeace(GameData gameData, Player player, Player them) {
			int cities = player.cities.Count, theirCities = them.cities.Count;
			int x = 32 - StockWarPlotting.PowerRank(gameData, player);
			x += 8 * PeaceAI.WarLosses(player, them) / Math.Max(1, cities + theirCities);
			x += Wars(gameData, player);
			x += Math.Min(4, theirCities / Math.Max(1, cities));
			// Civ3's levels of war weariness: none, low and high.
			x += Math.Clamp(player.government?.warWeariness ?? 0, 0, 2);
			bool bareNextToThem = false, bareNearThem = false;
			// Civ3 looks round the city they go for on each landmass.
			foreach (int land in player.cities.Select(c => c.location.continent).Distinct().ToList()) {
				if (Civ3War.TargetCity(them, land) is not City city || city.owner != player) {
					continue;
				}
				int nearest = int.MaxValue;
				foreach (Tile t in city.location.GetTilesWithinRankDistance(2)) {
					if (t != city.location && t.continent == land && t.unitsOnTile.Any(u => u.owner == them && u.unitType.attack + u.unitType.defense > 0)) {
						nearest = Math.Min(nearest, Math.Max(1, city.location.RankDistanceTo(t)));
					}
				}
				if (nearest == int.MaxValue) {
					if (them.cities.Any(c => c.location.continent == land)) {
						++x;
					}
					continue;
				}
				x += nearest == 1 ? 2 : 1;
				if (!city.location.unitsOnTile.Any(u => u.CanDefendOnLand())) {
					bareNextToThem |= nearest == 1;
					bareNearThem |= nearest != 1;
				}
			}
			if (bareNextToThem) {
				x *= 2;
			} else if (bareNearThem) {
				x = x * 3 / 2;
			}
			if (AlliesAgainst(gameData, player, them) > 0) {
				x /= 2;
			}
			if (Treaties(gameData, player) > 0) {
				x /= 2;
			}
			return x * Gold;
		}

		private static void TalkPacts(GameData gameData, Player us, Player them) {
			if (Attitudes.Level(gameData, us, them) == AttitudeLevel.Furious) {
				return;
			}
			if (RightOfPassage.CanSign(gameData, us, them) && OneIn(4)) {
				Sign(gameData, us, them, new TradeOffer { rightOfPassage = true }, 0);
			}
			if (Pacts.ProblemSigningMutualProtectionPact(gameData, us, them) == null
					&& Treaties(gameData, us) < MostTreaties && Treaties(gameData, them) < MostTreaties && OneIn(16)) {
				int price = PactValue(gameData, us, them) - PactValue(gameData, them, us);
				if (price >= 0 && price <= 2 * us.gold) {
					Sign(gameData, us, them, new TradeOffer { mutualProtectionPact = true }, price);
				}
			}
			foreach (Player enemy in Living(gameData).ToList()) {
				if (enemy == us || enemy == them || !AtWar(us, enemy) || AtWar(us, them) || AtWar(them, enemy)
						|| !TryGetRelationship(them, enemy, out _)) {
					continue;
				}
				bool embargo = OneIn(2);
				if (!OneIn(2) || Attitudes.Level(gameData, us, enemy) == AttitudeLevel.Gracious
						|| Attitudes.Level(gameData, them, enemy) == AttitudeLevel.Gracious) {
					continue;
				}
				if (embargo) {
					if (Pacts.ProblemSigningTradeEmbargo(gameData, us, them, enemy) == null) {
						int price = EmbargoValue(gameData, them, enemy);
						if (price <= us.gold) {
							Sign(gameData, us, them, new TradeOffer { tradeEmbargoAgainst = enemy.id }, price);
						}
					}
				} else if (CanAsk(gameData, us, them, enemy)) {
					int price = WarValue(gameData, us, them, enemy) - WarValue(gameData, them, us, enemy);
					if (price >= 0 && price <= 2 * us.gold) {
						Sign(gameData, us, them, new TradeOffer { militaryAllianceAgainst = enemy.id }, price);
					}
				}
			}
		}

		// Whether they may join our war on the enemy (Civ3 FUN_0050b6f0).
		internal static bool CanAsk(GameData gameData, Player us, Player them, Player enemy, bool foretold = false) {
			return Pacts.ProblemSigningMilitaryAlliance(gameData, us, them, enemy, foretold) == null
				&& WarCampaign.CanDeclareWarOn(them, enemy)
				&& !Pacts.HasDeal(us, them, DealSubType.MilitaryAlliance, enemy.id)
				&& !StockWarPlotting.HasPeaceOrPact(gameData, them, enemy) && !StockWarPlotting.HasPeaceOrPact(gameData, us, enemy)
				&& !Pacts.HasDeal(enemy, them, DealSubType.MilitaryAlliance);
		}

		// Signs it, us paying the price as far as our gold goes. With a pact
		// or an alliance comes a right of passage, if they have none.
		private static void Sign(GameData gameData, Player us, Player them, TradeOffer weGive, int price) {
			if (!weGive.rightOfPassage && weGive.tradeEmbargoAgainst == null) {
				weGive.rightOfPassage = RightOfPassage.CanSign(gameData, us, them);
			}
			Pay(weGive, us, price);
			TradeOffer weWant = new() {
				rightOfPassage = weGive.rightOfPassage,
				mutualProtectionPact = weGive.mutualProtectionPact,
				militaryAllianceAgainst = weGive.militaryAllianceAgainst,
				tradeEmbargoAgainst = weGive.tradeEmbargoAgainst,
			};
			us.ExecuteDeal(gameData, them, weWant, weGive);
		}

		////////////////////////////////////////////////////////////////////
		// Offers of an AI that isn't a Standard one

		// Whether a Standard AI answers another AI: Civ3's AIs don't hold
		// broken deals against each other (see Civ3Trades), only against
		// humans.
		public static bool IsAmongAis(Player us, Player them) => !us.isHuman && !them.isHuman && Civ3War.On(us);

		// How a Standard AI answers an Advanced AI that offers it a military
		// alliance, a protection pact or a resource for a resource: as it would
		// another Standard AI (see TalkPacts, and Civ3Trades). Civ3's rules for its AIs among
		// themselves ask neither whether the other ever broke its word nor for
		// the markup a human pays. Null if the deal isn't one of these, or a
		// human has a part in it.
		public static bool? Answer(GameData gameData, Player us, Player them, TradeOffer theirOffer, TradeOffer ourOffer) {
			if (!IsAmongAis(us, them) || Civ3War.On(them)) {
				return null;
			}
			ID target = TradeOffer.AllianceTarget(theirOffer, ourOffer);
			bool pact = TradeOffer.IncludesMutualProtectionPact(theirOffer, ourOffer);
			if (target == null && !pact) {
				return Civ3Trades.WouldSwap(gameData, us, them, theirOffer, ourOffer);
			}
			TradeOffer rest = ourOffer.Copy();
			rest.militaryAllianceAgainst = null;
			rest.mutualProtectionPact = false;
			if (!rest.IsEmpty() || theirOffer.GivesOverTime() || (target != null && pact)) {
				return null;
			}
			if (pact) {
				return PriceOfPact(gameData, them, us) is int cost && Pays(gameData, us, them, theirOffer, cost);
			}
			Player enemy = gameData.GetPlayer(target);
			if (AtWar(us, enemy)) {
				return true;
			}
			if (PriceToJoin(gameData, them, us, enemy) is not int price) {
				return false;
			}
			return Pays(gameData, us, them, theirOffer, price);
		}

		// Whether they offer us the price, or all their gold if it is half of it.
		private static bool Pays(GameData gameData, Player us, Player them, TradeOffer theirOffer, int price) {
			int value = theirOffer.GoldEquivalentFor(gameData, us, counterpart: them);
			return value >= price || (price <= 2 * them.gold && value >= them.gold);
		}

		// What we pay them for a mutual protection pact, or null if they won't
		// sign one (see TalkPacts). As in PriceToJoin, one they gain more by
		// than we do costs nothing.
		internal static int? PriceOfPact(GameData gameData, Player us, Player them) {
			if (Pacts.ProblemSigningMutualProtectionPact(gameData, us, them) != null || Attitudes.Level(gameData, them, us) == AttitudeLevel.Furious
					|| Treaties(gameData, us) >= MostTreaties || Treaties(gameData, them) >= MostTreaties) {
				return null;
			}
			return CostOfPact(gameData, us, them);
		}

		// The same, whether they would sign one now or not.
		internal static int CostOfPact(GameData gameData, Player us, Player them) => Math.Max(0, PactValue(gameData, us, them) - PactValue(gameData, them, us));

		// The peace treaties and pacts from which a civ signs no other pact.
		private const int MostTreaties = 2;

		// What we pay them to join our war on the enemy, or null if they won't
		// or needn't. (Where they gain more by it than we do, Civ3's AI signs
		// nothing; we count that as a price of nothing, as in the alliances
		// Civ3's AI offers a human, see Civ3Offers.Alliance.) As in Sign, all
		// our gold does if it is half the price. (With foretold, what it would be
		// once we have gone to war.)
		internal static int? PriceToJoin(GameData gameData, Player us, Player them, Player enemy, bool foretold = false) {
			if (!foretold && !AtWar(us, enemy) || AtWar(us, them) || AtWar(them, enemy) || !TryGetRelationship(them, enemy, out _)
					|| Attitudes.Level(gameData, them, enemy) == AttitudeLevel.Gracious || !CanAsk(gameData, us, them, enemy, foretold)) {
				return null;
			}
			return Math.Max(0, WarValue(gameData, us, them, enemy, foretold) - WarValue(gameData, them, us, enemy));
		}

		// What the player gains by fighting the enemy at the partner's side,
		// in gold (Civ3 FUN_0043a540).
		internal static int WarValue(GameData gameData, Player player, Player partner, Player enemy, bool foretold = false) {
			int x = 2 * (Players(gameData) + StockWarPlotting.PowerRank(gameData, partner)) - 63;
			if (player.cities.Find(c => c.IsCapital()) is City capital) {
				int distance = enemy.cities.Where(c => c.location.continent == capital.location.continent)
					.Select(c => capital.location.DistanceTo(c.location)).DefaultIfEmpty(int.MaxValue).Min();
				x += 64 / Math.Max(1, distance);
			}
			x += Attitudes.Level(gameData, player, enemy) switch {
				AttitudeLevel.Furious => 8,
				AttitudeLevel.Annoyed => 4,
				AttitudeLevel.Cautious => 2,
				AttitudeLevel.Polite => 1,
				_ => 0,
			};
			int damage = Math.Max(0, PeaceAI.WarLosses(player, enemy) - PeaceAI.WarLosses(enemy, player)) / Math.Max(1, player.cities.Count);
			if (foretold || AtWar(player, enemy)) {
				return (x + damage) * Gold;
			}
			x /= 2;
			if (Pacts.TradesWith(player, enemy)) {
				x /= 2;
			}
			foreach (Player p in Living(gameData)) {
				if (p != player && p != enemy && AtWar(player, p) && AtWar(enemy, p)) {
					x /= 2;
				}
			}
			if (!ShareLand(player, enemy)) {
				x /= 2;
			}
			if (Treaties(gameData, enemy) > 0) {
				x /= 2;
			}
			if (StockWarPlotting.HasPeaceOrPact(gameData, player, enemy)) {
				x /= 2;
			}
			x /= StockWarPlotting.MilitaryAlliances(player, enemy) + 1;
			return x / (damage + 1) * Gold;
		}

		// What a mutual protection pact is worth to the player, in gold
		// (Civ3 FUN_0043a1e0). The liking for the partner counts as a
		// percentage; UNVERIFIED: at Civ3's normal AI aggression.
		internal static int PactValue(GameData gameData, Player player, Player partner) {
			int x = Players(gameData) - 31 + StockWarPlotting.PowerRank(gameData, partner);
			x *= Wars(gameData, player) * Wars(gameData, partner) + 1;
			x *= Treaties(gameData, player) * Treaties(gameData, partner) + 1;
			int liking = 100 - (Attitudes.Points(gameData, player, partner) ?? 0);
			return x * liking / 100 * Gold;
		}

		// What the player gives up by an embargo of the target: a quarter of
		// what the resources it could sell us are worth (Civ3 FUN_0043a840).
		internal static int EmbargoValue(GameData gameData, Player player, Player target) {
			return TradeOffer.TradableResources(gameData, target, player)
				.Sum(r => TradeOffer.ResourceWorth(gameData, player, r, given: false)) * TradeOffer.DealDuration(gameData) / 4;
		}

		private static IEnumerable<Player> Living(GameData gameData) {
			return gameData.players.Where(p => !p.IsIndependent && !p.defeated);
		}

		// Civ3 counts the barbarians too.
		private static int Players(GameData gameData) => Living(gameData).Count() + 1;

		private static int Wars(GameData gameData, Player player) {
			return Living(gameData).Count(p => p != player && AtWar(player, p));
		}

		// The civs allied with the player against the other.
		private static int AlliesAgainst(GameData gameData, Player player, Player other) {
			return Living(gameData).Count(p => p != player && p != other && Pacts.HasDeal(player, p, DealSubType.MilitaryAlliance, other.id));
		}

		// The civs the player has a peace treaty or a mutual protection pact
		// with (Civ3 FUN_0050ac10).
		private static int Treaties(GameData gameData, Player player) {
			return Living(gameData).Count(p => p != player && StockWarPlotting.HasPeaceOrPact(gameData, player, p));
		}

		private static bool ShareLand(Player a, Player b) {
			HashSet<int> land = a.cities.Select(c => c.location.continent).ToHashSet();
			return b.cities.Any(c => land.Contains(c.location.continent));
		}
	}
}
