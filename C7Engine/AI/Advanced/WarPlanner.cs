using System;
using System.Collections.Generic;
using System.Linq;
using C7Engine.AI.UnitAI;
using C7GameData;

namespace C7Engine.AI.Advanced {
	// The Advanced AI's wars: how big an army it wants, and of what.
	internal static class WarPlanner {
		public enum Urgency { Peace, Preparing, War }

		// What the war needs of the cities: the attackers, siege engines and
		// defenders in the field to have, and what a shield spent on them is
		// worth (see BuildPlanner).
		public sealed record Needs(Urgency urgency, int attackers, int siege, int escorts, float worth);

		public static Needs NeedsOf(Empire empire) {
			Player player = empire.player;
			if (Conquest.On(player)) {
				return Conquest.NeedsOf(empire);
			}
			bool gathering = WarCampaign.CampaignStagingCity(player) != null;
			Urgency urgency = empire.atWar ? Urgency.War : gathering ? Urgency.Preparing : Urgency.Peace;
			int cities = empire.cities.Count;
			int attackers = urgency == Urgency.Peace ? cities / 2 : Math.Max(16, cities);
			return new Needs(urgency, attackers, attackers / 5, 1, urgency == Urgency.Peace ? .9f : 1.8f);
		}

		// Whether we are at war with anyone who matters: not one far off whom we
		// only have others fight (see Broker.PickFoe).
		public static bool IsAtWar(Player player) => PlayerRelationship.IsInAnyWar(player, EngineStorage.gameData.players)
			&& (!Broker.FeudsFarOff(player) || EngineStorage.gameData.players.Exists(p => p != player && !p.IsIndependent && !p.defeated && PlayerRelationship.AtWar(player, p) && !Broker.IsFarFoe(player, p)));

		// Whether a war is on or being prepared.
		public static bool IsPlanningWar(Player player) => IsAtWar(player)
			|| WarCampaign.CampaignStagingCity(player) != null || Conquest.Victim(player) != null;

		// Whether we may come to fight the civ: it has cities on a landmass
		// of ours.
		public static bool MayFight(Player us, Player them) => them.cities.Exists(c => us.cities.Exists(o => o.location.continent == c.location.continent));

		public const string TechWorthKnob = "WarTechWorth";
		public const string OpenRiskKnob = "OpenRisk";
		public const string SpeedWorthKnob = "SpeedWorth";

		// What the army we want is worth, in gold: a tech for a unit that does
		// twice as much for its shields is worth as much.
		public static float ArmyWorth(Empire empire) => (300 + 40 * empire.cities.Count) * (float)AdvancedTuning.Get(empire.player, TechWorthKnob);

		// Whether an enemy could reach the city: it is near the border with a
		// civ we fight.
		public static bool Exposed(Empire empire, City city) {
			foreach (Player rival in empire.Rivals) {
				if (PlayerRelationship.AtWar(empire.player, rival)
						&& rival.cities.Exists(c => c.location.continent == city.location.continent && c.location.DistanceTo(city.location) <= 10)) {
					return true;
				}
			}
			return false;
		}

		// How good an attacker is for its shields against the defenders of
		// the day: kills for the shields it loses. Fast units get away from
		// half the fights they lose, and are at the next city sooner. On the way
		// each is struck about as often as it strikes (measured in the
		// ladder's games), and one that can't defend itself is lost.
		public static float AttackerWorth(Empire empire, UnitPrototype unit) {
			float win = Empire.ChanceToWin(unit.attack, 3 + unit.hpBonus, empire.EnemyDefence, 3);
			float struck = Empire.ChanceToWin(empire.EnemyAttack, 3, unit.defense * 1.1f, 3 + unit.hpBonus) * (float)AdvancedTuning.Get(empire.player, OpenRiskKnob);
			float lost = (1 - win + struck) * (unit.movement > 1 ? .6f : 1);
			return win / ((lost + .15f) * Math.Max(1, unit.shieldCost)) * (unit.movement > 1 ? (float)AdvancedTuning.Get(empire.player, SpeedWorthKnob) : 1);
		}

		// What a transport is worth to the city; `more` is whether the army wants more than are being built.
		public static float TransportWorth(Empire empire, City city, UnitPrototype ship, bool more) {
			if (!city.location.NeighborsOcean()) {
				return 0;
			}
			// A settler waiting here to sail.
			foreach (MapUnit u in empire.player.units) {
				if (u.currentAI is SettlerAI s && s.data.port == city && !FerryAI.HasLiveFerry(s.data, empire.player)
						&& !SeaRoutes.TransportsReaching(empire.player, city.location).Any()) {
					return 400;
				}
			}
			return more ? Conquest.ShipWorth(empire.player, city, ship) : 0;
		}
	}
}
