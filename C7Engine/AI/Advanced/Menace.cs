using System;
using System.Collections.Generic;
using System.Linq;
using C7GameData;
using C7GameData.Save;
using static C7GameData.PlayerRelationship;

namespace C7Engine.AI.Advanced {
	// Whom the Standard AIs are likely to attack next. They choose by Civ3's
	// rules (see StockWarPlotting): a few rolls that must all come up, and then
	// the civ with the best score of those that aren't left out by chance. Among
	// civs of about the same strength the scores lie close together, so what
	// makes ours a little lower sends them to someone else.
	internal sealed class Menace {
		// What the civ makes of another as a victim: its score, and that it is
		// left in only one time in so many.
		private sealed record Target(double score, double odds);

		private sealed record Rival(Player player, double plots, double plotsAtWar, float harm, Dictionary<Player, Target> targets);

		private readonly List<Rival> rivals = new();
		private readonly GameData gameData;
		private readonly Player us;
		// Those who count half as much as victims for a treaty with somebody.
		private readonly HashSet<Player> covered = new();
		private readonly bool coveredForLong;

		public Menace(Player us, GameData gameData) {
			(this.us, this.gameData) = (us, gameData);
			List<Player> civs = gameData.players.Where(p => !p.IsIndependent && !p.defeated && p.cities.Count > 0).ToList();
			covered.UnionWith(civs.Where(p => TreatyTurns(gameData, p) > 0));
			coveredForLong = TreatyTurns(gameData, us) > RenewTurns;
			foreach (Player p in civs) {
				if (p == us || !Civ3War.On(p) || AtWar(p, us) || StockWarPlotting.ChanceToPlot(gameData, p, atWar: false) is not (> 0 and double plots)) {
					continue;
				}
				Dictionary<Player, Target> targets = new();
				foreach (Player t in civs) {
					if (t != p && WarCampaign.CanDeclareWarOn(p, t) && !Pacts.HasDeal(p, t, DealSubType.MutualProtectionPact)) {
						targets[t] = new Target(StockWarPlotting.TargetScore(gameData, p, t), StockWarPlotting.OddsAgainst(gameData, p, t));
					}
				}
				double atWar = StockWarPlotting.ChanceToPlot(gameData, p, atWar: true);
				rivals.Add(new Rival(p, IsInAnyWar(p, civs) ? PeaceSoon * plots + (1 - PeaceSoon) * atWar : plots, atWar, Harm(us, p), targets));
			}
		}

		// Of the next twenty turns, the share for which a civ at war with others
		// has made peace again.
		private const double PeaceSoon = .3;

		// The turns a treaty or pact has left when we look for the next one.
		internal const int RenewTurns = 2;

		// For how many more turns the civ has a peace treaty or a protection
		// pact with somebody.
		internal static int TreatyTurns(GameData gameData, Player player) {
			int most = 0;
			foreach (Player p in gameData.players) {
				if (p == player || p.IsIndependent || p.defeated || !StockWarPlotting.HasPeaceOrPact(gameData, player, p) || !TryGetRelationship(player, p, out PlayerRelationship r)) {
					continue;
				}
				foreach (MultiTurnDeal d in r.multiTurnDeals) {
					most = Math.Max(most, d.dealSubType == DealSubType.Peace && d.turnStartDeal > 0 ? d.turnStartDeal + gameData.rules.DefaultDealDuration - gameData.turn
						: d.dealSubType != DealSubType.MutualProtectionPact ? 0 : gameData.AreInLockedPeace(player, p) ? int.MaxValue : d.TurnsRemaining(gameData.turn));
				}
			}
			return most;
		}

		// How many towns it takes from us when it does attack: of 169 that
		// picked us in the ladder's games on Demigod and Deity, those next to us
		// took four to seven by their strength, and those from overseas hardly
		// any.
		private static float Harm(Player us, Player them) {
			int distance = them.cities.SelectMany(c => us.cities.Where(o => o.location.continent == c.location.continent).Select(o => o.location.DistanceTo(c.location))).DefaultIfEmpty(int.MaxValue).Min();
			return distance > NearDistance ? .4f : Math.Clamp(5 * MathF.Sqrt(them.CalculateMilitaryStrength() / Math.Max(1f, us.CalculateMilitaryStrength())), 1, 7);
		}

		private const int NearDistance = 20;

		// The scores change from turn to turn: one that is this much behind may
		// well be ahead the next.
		private const double Spread = 2;

		private static double Ahead(double lead) => 1 / (1 + Math.Exp(-lead / Spread));

		// The chance that the civ picks the target, once it plots a war.
		private static double Picks(Rival n, Player target, Func<Player, double> score) {
			if (!n.targets.TryGetValue(target, out Target t) || score(target) is not (>= 1 and double ours)) {
				return 0;
			}
			double chance = 1 / t.odds;
			foreach ((Player p, Target other) in n.targets) {
				if (p != target && score(p) is >= 1 and double theirs) {
					chance *= 1 - Ahead(theirs - ours) / other.odds;
				}
			}
			return chance;
		}

		// The towns we stand to lose in a turn to those who may pick us, or, with
		// a protection pact with the partner, to them and to those who may pick
		// the partner, and so have us against them too.
		public double Loss(Player partner = null) {
			double loss = 0;
			foreach (Rival n in rivals) {
				if (n.player == partner) {
					continue;
				}
				double Score(Player p) {
					double score = n.targets[p].score;
					return p == us && covered.Contains(us) && !coveredForLong ? (partner == null ? 2 * score : score)
						: partner != null && (p == us || p == partner) && !covered.Contains(p) ? score / 2 : score;
				}
				loss += n.plots * n.harm * (Picks(n, us, Score) + (partner == null ? 0 : DraggedIn * Picks(n, partner, Score)));
			}
			return loss;
		}

		// How much of the harm it does us when it attacks our partner instead.
		private const double DraggedIn = .5;

		// The towns we stand to lose to the civ in a turn; or, as our ally in a war
		// on somebody, when it plots less, and leaves us out more often (see
		// StockWarPlotting).
		public double LossTo(Player them, bool allied = false) {
			if (rivals.Find(r => r.player == them) is not Rival n || !n.targets.TryGetValue(us, out Target ours)) {
				return 0;
			}
			double bare = covered.Contains(us) && !coveredForLong ? 2 : 1;
			if (!allied) {
				return n.plots * n.harm * Picks(n, us, p => p == us ? bare * ours.score : n.targets[p].score);
			}
			return n.plotsAtWar * n.harm * Picks(n, us, p => p == us ? bare * ours.score * 2 / 3 / 2 : n.targets[p].score) * ours.odds / (ours.odds + 4);
		}

		// For the logs: the chance in a turn that the civ picks us.
		internal static double ToPick(GameData gameData, Player them, Player us) {
			Menace m = new(us, gameData);
			return m.rivals.Find(r => r.player == them) is Rival n ? n.plots * Picks(n, us, p => n.targets[p].score) : 0;
		}
	}
}
