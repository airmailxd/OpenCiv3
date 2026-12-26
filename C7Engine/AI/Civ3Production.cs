using System;
using System.Collections.Generic;
using System.Linq;
using C7Engine.AI.UnitAI;
using C7GameData;
using C7GameData.Save;
using Strategy = C7GameData.Save.SaveUnitPrototype.Flag;

namespace C7Engine.AI {
	// What Civ3's AI builds in a city: City_ai_choose_production (Civ3
	// FUN_0042e430), which gives every unit and improvement the city can
	// build a value and takes the highest.
	//
	// A unit is worth how many more the city needs of its AI strategy (the
	// BIQ's: offence, defence, settling...), times how good it is at it among
	// the units on offer. An improvement is worth the sum of what its effects
	// do here, culture foremost. Both then get two dice of 1 to 9, lose half
	// a point for each turn they would take, and are adjusted for the city:
	// an empty city builds a defender before any improvement, a civ favours
	// the kinds it builds "often" (the BIQ's), and so on.
	//
	// The engine's own part, where it differs from Civ3:
	// - armies are built as in ArmyAI;
	// - ships, but those Civ3's own needs ask for, are built when NavalAI,
	//   the explorers or a waiting settler have a use for them, since the
	//   engine's units would otherwise sit in port;
	// - a unit has all of its type's strategies, where in Civ3 each copy of
	//   the type has one. It counts as the best of them.
	internal static class Civ3Production {
		private const float Never = int.MinValue;

		// "Large" landmasses and seas, by their number of tiles.
		private const int LargeArea = 75;

		// What the values of one decision share.
		internal sealed class Context {
			public readonly ChooseProducible.ProducibleStats stats;
			public readonly City city;
			public readonly Player player;
			public readonly GameData gameData;
			public readonly bool atWar;
			public readonly int cities;
			public readonly int size;
			// 0 for a town, 1 for a city, 2 for a metropolis.
			public readonly int sizeClass;
			public readonly int shields;
			public readonly int foodSurplus;

			// Units in the city, on its landmass, and all of them with those
			// being built, by strategy.
			public readonly Dictionary<Strategy, int> inCity = new(), onContinent = new(), everywhere = new(), underWay = new();
			public readonly int citiesOnContinent;
			public readonly bool rivalsOnContinent;
			// An enemy's troops are in our land here; a city we mean to take
			// is here.
			public readonly bool invaded, warTarget;
			public readonly bool enemyNear;
			public readonly bool openSites, openSitesOnContinent;
			public readonly int contacts;
			// The largest sea by the city, -1 for none, and the other civs'
			// cities by it.
			public readonly int sea, foreignCitiesBySea;
			private readonly bool canBuildWarships;
			public readonly int optimalCities;
			public readonly int wantedDefenders, defenders, shortfall;
			public readonly int surplusDefenders;
			public readonly UnitPrototype bestDefender;
			public readonly Dictionary<Strategy, int> needs = new();
			// The best stats on offer, for land, sea and air.
			public readonly Dictionary<string, Best> best = new();
			public readonly bool researchHeld;
			public readonly int income;

			public Context(ChooseProducible.ProducibleStats stats, City city, Player player, List<IProducible> options) {
				this.stats = stats;
				this.city = city;
				this.player = player;
				gameData = EngineStorage.gameData;
				atWar = gameData.players.Any(p => p != player && !p.IsIndependent && !p.defeated && PlayerRelationship.AtWar(player, p));
				cities = player.cities.Count;
				size = city.residents.Count;
				sizeClass = SizeClass(player, city);
				shields = stats.CurrentProductionYield.useful;
				foodSurplus = stats.FoodGrowthPerTurn;
				optimalCities = player.GetAdjustedOptimalCityNumber(gameData);
				income = stats.GoldPerTurn;
				// Whether the civ puts more into taxes than into a tech it
				// could learn faster (0x439950).
				researchHeld = player.taxRate > player.scienceRate && player.currentlyResearchedTech is ID id
					&& gameData.techs.Find(t => t.id == id) is Tech tech
					&& player.EstimateTurnsToResearch(gameData, tech) > gameData.rules.MinimumResearchTime;

				int continent = city.location.continent;
				foreach (MapUnit u in player.units) {
					if (u.location == null || u.location == Tile.NONE) {
						continue;
					}
					foreach (Strategy s in StrategiesOf(u.unitType)) {
						Add(everywhere, s);
						if (u.location.continent == continent) {
							Add(onContinent, s);
						}
						if (u.location == city.location) {
							Add(inCity, s);
						}
					}
				}
				foreach (City c in player.cities) {
					if (c != city && c.itemBeingProduced is UnitPrototype building) {
						foreach (Strategy s in StrategiesOf(building)) {
							Add(underWay, s);
							Add(everywhere, s);
							if (c.location.continent == continent) {
								Add(onContinent, s);
							}
						}
					}
				}

				citiesOnContinent = player.cities.Count(c => c.location.continent == continent);
				sea = SeaBy(city);
				foreignCitiesBySea = sea < 0 ? 0 : gameData.players.Where(p => p != player).Sum(p => p.cities.Count(BySea));
				canBuildWarships = options.OfType<UnitPrototype>().Any(u => u.flags.Contains(Strategy.AINavalPower));
				AIFogOfWar.Refresh(player);
				foreach (Player other in gameData.players) {
					if (other == player || other.defeated) {
						continue;
					}
					bool war = PlayerRelationship.AtWar(player, other);
					if (!other.IsIndependent) {
						if (PlayerRelationship.TryGetRelationship(player, other, out _)) {
							++contacts;
						}
						foreach (City c in other.cities) {
							if (c.location.continent == continent && AIFogOfWar.KnowsTile(player, c.location)) {
								rivalsOnContinent = true;
								if (war || WarCampaign.IsPlannedTarget(player, other)) {
									warTarget = true;
								}
							}
						}
					}
					if (!war) {
						continue;
					}
					foreach (MapUnit u in other.units) {
						Tile t = u.location;
						if (t == null || t == Tile.NONE || !u.IsLandUnit() || u.unitType.attack + u.unitType.defense <= 0 || t.continent != continent) {
							continue;
						}
						bool near = t.DistanceTo(city.location) <= 3;
						bool inside = !other.IsIndependent && t.OwningPlayer() == player;
						if ((near || inside) && AIFogOfWar.SeesUnitsOn(player, t)) {
							enemyNear |= near;
							invaded |= inside;
						}
					}
				}

				int sites = stats.NumberOfReachableOpenCitySpots;
				openSites = sites > 0;
				openSitesOnContinent = openSites && SettlerLocationAI.GetScoredSettlerCandidates(city.location, player)
					.Keys.Any(t => t.continent == continent);

				foreach (IProducible option in options) {
					if (option is UnitPrototype unit) {
						string group = Group(unit);
						if (!best.TryGetValue(group, out Best b)) {
							best[group] = b = new Best();
						}
						b.Count(unit);
						if (unit.IsLandUnit() && unit.flags.Contains(Strategy.AIDefense)
								&& (bestDefender == null || unit.defense > bestDefender.defense
									|| (unit.defense == bestDefender.defense && unit.shieldCost < bestDefender.shieldCost))) {
							bestDefender = unit;
						}
					}
				}

				wantedDefenders = WantedDefenders(city, player);
				defenders = Of(inCity, Strategy.AIDefense);
				// Only defenders as good as the best on offer fill the
				// garrison: Civ3 replaces the old ones.
				int upToDate = city.location.unitsOnTile.Count(u => u.owner == player && StockWarPlotting.IsDefensive(u)
					&& (bestDefender == null || u.unitType.defense >= bestDefender.defense));
				shortfall = Math.Max(0, wantedDefenders - upToDate);
				foreach (City c in player.cities) {
					if (c.location.continent == continent) {
						int have = c.location.unitsOnTile.Count(u => u.owner == player && StockWarPlotting.IsDefensive(u));
						surplusDefenders += Math.Max(0, have - WantedDefenders(c, player));
					}
				}
				surplusDefenders += player.units.Count(u => StockWarPlotting.IsDefensive(u) && u.location.continent == continent
					&& u.location.cityAtTile?.owner != player);
				WorkOutNeeds();
			}

			private static void Add(Dictionary<Strategy, int> counts, Strategy s) => counts[s] = counts.GetValueOrDefault(s) + 1;
			public static int Of(Dictionary<Strategy, int> counts, Strategy s) => counts.GetValueOrDefault(s);

			// How many more units of each strategy the city wants.
			private void WorkOutNeeds() {
				int continentSize = gameData.map.ContinentSize(city.location.continent);
				int settlers = Of(everywhere, Strategy.AISettle);
				int offenceInCity = Of(inCity, Strategy.AIOffense);
				int offence = Of(onContinent, Strategy.AIOffense);
				int defence = Of(onContinent, Strategy.AIDefense);
				bool barracks = city.Barracks() != null;
				int one(bool b) => b ? 1 : 0;

				// Civ3 sends some offensive units against the barbarians.
				bool campNear = gameData.map.tiles.Any(t => t.hasBarbarianCamp && t.continent == city.location.continent
					&& t.RankDistanceTo(city.location) < 10 && AIFogOfWar.KnowsTile(player, t));
				int want = one(barracks) + citiesOnContinent / (rivalsOnContinent ? 1 : 2) + one(campNear)
					+ (bestDefender == null ? cities + 1 + settlers : 0)
					+ (invaded ? citiesOnContinent : 0) + (warTarget ? citiesOnContinent : 0)
					+ one(enemyNear);
				needs[Strategy.AIOffense] = want - offence;

				int unescorted = one(stats.HasUnescortedSettler);
				int settlersOnContinent = Of(onContinent, Strategy.AISettle);
				bool explorers = Of(onContinent, Strategy.AIExplore) > 0;
				int garrison = Math.Min(2, shortfall) - defenders + wantedDefenders;
				if (defenders >= wantedDefenders) {
					// Up to date ones to replace the old.
					garrison = Math.Min(2, shortfall);
				}
				int field = one(barracks) - surplusDefenders
					+ one(!explorers && continentSize >= LargeArea && citiesOnContinent >= 2)
					+ (invaded ? citiesOnContinent / 2 : 0) + (warTarget ? citiesOnContinent / 2 : 0)
					+ settlersOnContinent + unescorted + one(enemyNear);
				needs[Strategy.AIDefense] = Math.Max(garrison, field);

				if (defenders > 1) {
					int artilleryHere = Of(inCity, Strategy.AIArtillery);
					int siege = (rivalsOnContinent ? citiesOnContinent / 3 : 0) + (warTarget ? citiesOnContinent / 3 : 0)
						- Of(onContinent, Strategy.AIArtillery);
					needs[Strategy.AIArtillery] = Math.Max(siege, one(sizeClass >= 2) - artilleryHere);
					if (rivalsOnContinent && offence > citiesOnContinent && defence > citiesOnContinent) {
						needs[Strategy.AIArmy] = 2;
					}
					bool airfield = city.Airport() != null;
					needs[Strategy.AIAirBombard] = cities / 2 + one(airfield) - Of(everywhere, Strategy.AIAirBombard);
					needs[Strategy.AIAirDefense] = Math.Max(one(airfield) - Of(onContinent, Strategy.AIAirDefense),
						one(sizeClass >= 1) - Of(inCity, Strategy.AIAirDefense));
					needs[Strategy.AIAirTransport] = cities / 16 + one(airfield) - Of(everywhere, Strategy.AIAirTransport);
					if (sizeClass == 2) {
						needs[Strategy.AICruiseMissile] = one(city.IsCapital()) + 1 + one(foreignCitiesBySea > 0) - Of(inCity, Strategy.AICruiseMissile);
					}
					int nukes = Of(everywhere, Strategy.AIICBM);
					if (cities * Of(inCity, Strategy.AIICBM) <= 2 * nukes) {
						needs[Strategy.AIICBM] = Math.Min(cities, Math.Max(nukes, cities / 8) + 1) - nukes;
					}
				}
				if (defenders > (atWar ? 1 : 0) && Civ3TransportAI.On(player)) {
					needs[Strategy.AINavalTransport] = TransportsNeeded();
				}
				WorkOutWarships(canBuildWarships);
				// Some scouts for a civ with a large land to see. Once it has
				// more cities than this they are no use.
				if (!rivalsOnContinent && continentSize >= LargeArea) {
					needs[Strategy.AIExplore] = one(citiesOnContinent > 2) - Of(onContinent, Strategy.AIExplore);
				}

				needs[Strategy.AITerraform] = WorkersNeeded(defenders + (atWar ? 0 : offenceInCity));
				needs[Strategy.AISettle] = SettlersNeeded(defenders, offenceInCity, offence, defence, settlers, settlersOnContinent, unescorted, continentSize);

				int fighters = Math.Max(needs[Strategy.AIOffense], needs[Strategy.AIDefense]);
				if (fighters < 1) {
					// Never nothing at all: one or the other, by chance.
					needs[GameData.rng.Next(2) == 0 ? Strategy.AIOffense : Strategy.AIDefense] = 1;
				} else {
					foreach (Strategy s in needs.Keys.ToList()) {
						if (s is not (Strategy.AIOffense or Strategy.AIDefense or Strategy.AITerraform or Strategy.AISettle or Strategy.AINavalTransport)) {
							needs[s] = Math.Min(needs[s], fighters);
						}
					}
				}
			}

			// Warships for the sea by the city, one for every two of the
			// civ's cities, or for each at war, if it is a large one with
			// foreign cities by it (an eighth as many for a small one), and
			// one more for each transport and carrier there, two for each
			// without an escort. Carriers for a civ with four aircraft for
			// each, and nuclear submarines for its tactical nukes. Until it
			// can build warships it has the fewer transports. (Civ3
			// 0x42e430.)
			private void WorkOutWarships(bool canBuildWarships) {
				int mainSea = Civ3Hurry.MainSea(gameData.map);
				bool large = gameData.map.ContinentSize(sea) >= LargeArea;
				bool main = sea == mainSea;
				if (sea >= 0 && defenders > 1 && foreignCitiesBySea > 0) {
					if (city.Harbor() != null) {
						int ships = cities / ((large ? 1 : 8) * (atWar ? 1 : 2)) + 1 - OnSea(Strategy.AINavalPower);
						if (canBuildWarships) {
							ships += OnSea(Strategy.AINavalTransport) + OnSea(Strategy.AINavalCarrier) + Civ3Hurry.Unescorted(player, sea);
						}
						needs[Strategy.AINavalPower] = ships;
						if (large && Of(everywhere, Strategy.AINavalCarrier) * 4 < Of(everywhere, Strategy.AIAirBombard) + Of(everywhere, Strategy.AIAirDefense)) {
							needs[Strategy.AINavalCarrier] = cities / (main ? 8 : 16) + (main ? 1 : 0) - OnSea(Strategy.AINavalCarrier);
						}
					}
					int nukes = Of(everywhere, Strategy.AITacticalNuke);
					if (large && Of(inCity, Strategy.AITacticalNuke) == 0) {
						needs[Strategy.AITacticalNuke] = (main ? Math.Min(cities, Math.Max(nukes, cities / 8) + 1) : nukes > 0 ? 1 : 0)
							- OnSea(Strategy.AITacticalNuke);
					}
				}
				if (sea >= 0 && defenders > 1 && city.Harbor() != null) {
					needs[Strategy.AINavalMissileTransport] = OnSea(Strategy.AITacticalNuke) - OnSea(Strategy.AINavalMissileTransport);
				}
				if (!canBuildWarships) {
					Strategy[] others = { Strategy.AINavalMissileTransport, Strategy.AINavalCarrier, Strategy.AINavalTransport };
					int fewer = needs.GetValueOrDefault(Strategy.AINavalPower) / 4 + others.Sum(s => Math.Min(0, needs.GetValueOrDefault(s)));
					foreach (Strategy s in others) {
						needs[s] = needs.GetValueOrDefault(s) + fewer;
					}
				}
			}

			// The civ's units of a strategy on the sea by the city, in its
			// ports there, and being built in them.
			private int OnSea(Strategy s) {
				return player.units.Count(u => u.unitType.flags.Contains(s) && (u.location.continent == sea
						|| (u.location.cityAtTile?.owner == player && u.location.neighbors.Values.Any(t => t.IsWater() && t.continent == sea))))
					+ player.cities.Count(c => c != city && c.itemBeingProduced is UnitPrototype type && type.flags.Contains(s) && BySea(c));
			}

			private bool BySea(City c) => c.location.neighbors.Values.Any(t => t != Tile.NONE && t.IsWater() && t.continent == sea);

			private int SeaBy(City c) => c.location.neighbors.Values.Where(t => t != Tile.NONE && t.IsWater()).Select(t => t.continent)
				.OrderByDescending(gameData.map.ContinentSize).FirstOrDefault(-1);

			// Transports for the sea by the city, if it is a large one: on the
			// civ's main sea as many as it has cities while none is in port,
			// and then one, or with a Harbor here one and another for every
			// four cities, and two more while there is land to settle; on
			// another sea one, with a Harbor. (Civ3 FUN_0042e430; that its
			// main sea is the map's largest, 0x5e8515.)
			private int TransportsNeeded() {
				if (sea < 0 || gameData.map.ContinentSize(sea) < LargeArea) {
					return 0;
				}
				bool harbor = city.Harbor() != null;
				int inPort = Of(underWay, Strategy.AINavalTransport) + player.cities.Where(c => SeaBy(c) == sea)
					.Sum(c => c.location.unitsOnTile.Count(u => u.owner == player && SeaRoutes.IsTransport(u)));
				if (sea != Civ3Hurry.MainSea(gameData.map)) {
					return (harbor ? 1 : 0) - inPort;
				}
				return (inPort == 0 ? cities : 0) - inPort + (openSites && cities < 2 * optimalCities ? 2 : 0) + (harbor ? cities / 4 + 1 : 1);
			}

			private int WorkersNeeded(int guards) {
				if (guards <= 0 || enemyNear || Of(inCity, Strategy.AITerraform) > 0) {
					return 0;
				}
				if (cities <= 1 && Of(everywhere, Strategy.AITerraform) > 0) {
					return 0;
				}
				if (Of(underWay, Strategy.AITerraform) > cities / 8) {
					return 0;
				}
				if (WorkerAI.Civ3TileForAWorker(city) is not Tile tile) {
					return 0;
				}
				int have = Of(onContinent, Strategy.AITerraform);
				return (tile.personWorkingTile != null ? 1 : 0) + 5 * citiesOnContinent / 4 + (have > 0 ? 0 : 2) - have + (citiesOnContinent > 1 && !stats.ConnectedToCapital ? 1 : 0);
			}

			private int SettlersNeeded(int guards, int offenceInCity, int offence, int defence, int settlers, int settlersOnContinent,
					int unescorted, int continentSize) {
				bool peace = !atWar;
				if (!openSites || cities + settlers >= 2 * optimalCities || continentSize <= 10) {
					return 0;
				}
				if (guards + (peace ? offenceInCity : 0) <= 0) {
					return 0;
				}
				if (settlersOnContinent >= citiesOnContinent + 1
						|| citiesOnContinent + settlersOnContinent - (peace ? 1 : 0) > offence + defence
						|| Of(underWay, Strategy.AISettle) >= Math.Max(cities / 2, peace ? 3 : 1)
						|| Of(inCity, Strategy.AISettle) > (peace ? 1 : 0)
						|| (!peace && unescorted >= 2)) {
					return 0;
				}
				if (enemyNear && (guards < wantedDefenders || offence <= cities)) {
					return 0;
				}
				// As many settlers as there are places for, so the last
				// gaps aren't each sent several.
				if (stats.NumberOfReachableOpenCitySpots <= stats.SettlersUnderConstruction) {
					return 0;
				}
				int open = OpenTiles();
				return (open > 27 ? 1 : 0) + (open > 6 ? 1 : 0) - settlersOnContinent + (openSitesOnContinent ? peace ? 6 : 3 : 1);
			}

			// The land around the city, outside its radius, in no city's.
			private int OpenTiles() {
				HashSet<Tile> worked = new();
				foreach (Player p in gameData.players) {
					foreach (City c in p.cities) {
						if (c.location.continent == city.location.continent && c.location.DistanceTo(city.location) <= 8) {
							worked.UnionWith(c.location.GetTilesWithinRankDistance(2));
						}
					}
				}
				return city.location.GetTilesWithinTileSquare(4).Count(t => t.IsLand() && t.continent == city.location.continent
					&& t.DistanceTo(city.location) > 2 && !worked.Contains(t));
			}
		}

		// The best of each stat among the units on offer of one group, at
		// least 1.
		internal sealed class Best {
			public int attack = 1, defence = 1, bombard = 1, airDefence = 1;
			public void Count(UnitPrototype unit) {
				attack = Math.Max(attack, unit.attack);
				defence = Math.Max(defence, unit.defense);
				bombard = Math.Max(bombard, unit.bombard);
				airDefence = Math.Max(airDefence, unit.airDefense);
			}
		}

		private static string Group(UnitPrototype unit) => unit.IsLandUnit() ? "Land" : unit.IsSeaUnit() ? "Sea" : "Air";

		internal static int SizeClass(Player player, City city) {
			int size = city.residents.Count;
			return size <= player.rules.MaximumLevel1CitySize ? 0 : size <= player.rules.MaximumLevel2CitySize ? 1 : 2;
		}

		private static readonly Strategy[] OtherStrategies = {
			Strategy.AIArtillery, Strategy.AIExplore, Strategy.AIArmy, Strategy.AICruiseMissile, Strategy.AIAirBombard, Strategy.AIAirDefense,
			Strategy.AINavalPower, Strategy.AIAirTransport, Strategy.AINavalTransport, Strategy.AINavalCarrier, Strategy.AITerraform,
			Strategy.AISettle, Strategy.AITacticalNuke, Strategy.AIICBM, Strategy.AINavalMissileTransport,
		};

		private static IEnumerable<Strategy> StrategiesOf(UnitPrototype type) {
			// A land unit with both counts as the one it is better at, as
			// for war plotting.
			if (StockWarPlotting.IsOffensive(type)) {
				yield return Strategy.AIOffense;
			}
			if (StockWarPlotting.IsDefensive(type)) {
				yield return Strategy.AIDefense;
			}
			foreach (Strategy s in OtherStrategies) {
				if (type.flags.Contains(s)) {
					yield return s;
				}
			}
		}

		// The garrison Civ3's AI wants (City 0x438d60): 2 for a town, 3 for a
		// city, 4 for a metropolis, 1 more for each great wonder, and half as
		// many again in the capital of a civ of 3 cities. Once the city's
		// culture has spread, at least one for each tile of its radius that
		// is another civ's.
		internal static int WantedDefenders(City city, Player player) {
			int wanted = 2 + SizeClass(player, city);
			wanted += city.constructed_buildings.Count(b => b.building.IsGreatWonder() && !b.building.IsObsoleteFor(player));
			if (city.IsCapital() && player.cities.Count >= 3) {
				wanted = wanted * 3 / 2;
			}
			if (city.GetBorderExpansionLevel() > 1) {
				wanted = Math.Max(wanted, ForeignTiles(city));
			}
			return wanted;
		}

		private static int ForeignTiles(City city) {
			return city.location.GetTilesWithinRankDistance(2).Count(t => t.OwningPlayer() is Player owner && owner != city.owner);
		}

		public static List<(IProducible option, float score)> ScoreAll(Context context, List<IProducible> options) {
			List<(IProducible option, float score)> scored = options.Select(o => (o, Score(context, o))).ToList();
			// With nothing worth building, a soldier: any other option might
			// be a settler with nowhere to go.
			if (scored.All(s => s.score <= 0)) {
				UnitPrototype soldier = context.bestDefender ?? options.OfType<UnitPrototype>()
					.Where(StockWarPlotting.IsOffensive).OrderByDescending(u => u.attack).FirstOrDefault();
				int index = scored.FindIndex(s => s.option == soldier);
				if (index >= 0) {
					scored[index] = (soldier, 1);
				}
			}
			return scored;
		}

		// The value of an option, or Never.
		internal static float Score(Context context, IProducible option) {
			float value = option switch {
				UnitPrototype unit => ScoreUnit(context, unit),
				Building building => ScoreBuilding(context, building),
				Inflow => ScoreWealth(context),
				_ => Never,
			};
			if (value <= Never) {
				return Never;
			}
			return Preferred(context, option, value);
		}

		// Wealth is hardly worth anything, unless the civ is losing gold and
		// has already held its research back for it, and fewer than a quarter
		// of its cities are on it (0x42e430, flag 0x80000).
		private static float ScoreWealth(Context c) {
			if (c.defenders == 0) {
				return 0;
			}
			int onIt = c.player.cities.Count(o => o != c.city && o.itemBeingProduced is Inflow);
			float value = (c.income < 0 && c.researchHeld && onIt + 1 < c.cities / 4 ? 32 : 1) + Luck();
			return c.defenders == 1 ? value / 2 : value;
		}

		// Two dice of 1 to 9 less one, for anything worth something.
		private static int Luck() => GameData.rng.Next(9) + GameData.rng.Next(9) + 1;

		private static float TurnsPenalty(Context c, IProducible option) {
			int remaining = Math.Max(0, c.player.ShieldCost(option) - c.city.shieldsStored);
			return remaining / (2 * Math.Max(1, c.shields));
		}

		private static float ScoreUnit(Context c, UnitPrototype unit) {
			Player player = c.player;
			if (unit.isArmy && ArmyAI.ScoreArmy(c.city, player, unit, c.atWar) == null) {
				return Never;
			}
			bool sea = unit.IsSeaUnit();
			float worth = 0;
			if (sea) {
				// Transports, and every ship without Civ3's warships, are
				// the engine's to allow.
				bool warship = Civ3WarAI.ShipsOn(player) && !SeaRoutes.IsTransport(unit);
				float engine = warship ? 0 : ChooseProducible.ScoreUnit(c.stats, c.city, player, unit);
				if (engine <= Never) {
					return Never;
				}
				if (c.stats.NeedsTransport && SeaRoutes.IsTransport(unit) && unit == SeaRoutes.BuildableTransport(player)) {
					return engine;
				}
				if (!warship && c.stats.WouldExplore(unit)) {
					worth = Quality(c, unit, Strategy.AIExplore);
				}
			}

			Best best = c.best[Group(unit)];
			bool fighter = unit.flags.Contains(Strategy.AIOffense) || unit.flags.Contains(Strategy.AIDefense);
			foreach (Strategy s in unit.flags) {
				if (c.needs.TryGetValue(s, out int need) && need > 0) {
					worth = Math.Max(worth, need * Quality(c, unit, s));
				}
			}
			if (worth <= 0) {
				return 0;
			}
			worth += Luck();
			worth = Math.Max(0, worth - TurnsPenalty(c, unit));

			bool crowded = c.contacts > 0 && c.cities > 2;
			if (unit == c.bestDefender) {
				if (c.defenders == 0) {
					worth *= crowded ? 4 : 2;
				} else if (c.defenders == 1) {
					worth *= !crowded ? 1.5f : c.city.IsCapital() ? 3 : 2;
				} else if (c.shortfall == c.wantedDefenders) {
					worth *= crowded ? 1.5f : 1.25f;
				}
			}
			bool settles = unit.isSettler;
			if (settles && c.openSites) {
				int total = c.cities + Context.Of(c.everywhere, Strategy.AISettle);
				if (total <= (c.cities == 1 ? 2 : 3) || c.defenders > 0) {
					worth *= 2;
				}
			}
			if (unit.startsGoldenAge && !player.hadGoldenAge && c.cities > 2
					&& player.units.Count(u => u.unitType == unit) < (c.cities + 1) / 2) {
				worth = worth * 5 / 4;
			}
			if (unit.populationCost > 0) {
				if (c.size < unit.populationCost && c.size + c.foodSurplus <= 0) {
					return Never;
				}
				if (c.size <= unit.populationCost) {
					int enough = c.city.HasGranary() || c.city.GetBorderExpansionLevel() == 1 ? 1 : 2;
					if (c.foodSurplus < enough) {
						return 0;
					}
					worth *= c.size < unit.populationCost ? .75f : .875f;
				}
			}
			if (!fighter && !settles && c.income < 0 && c.researchHeld) {
				return 0;
			}
			return worth;
		}

		// How good the unit is at a strategy, beside the best on offer, in
		// whole numbers.
		private static int Quality(Context c, UnitPrototype unit, Strategy strategy) {
			Best best = c.best[Group(unit)];
			int attack = unit.attack, defence = unit.defense, bombard = unit.bombard;
			int moves = unit.movement, range = unit.operationalRange;
			int extras = Math.Sign(unit.hpBonus) + (unit.hasBlitz ? 1 : 0);
			switch (strategy) {
				case Strategy.AIOffense:
					return 3 * defence / best.defence + 7 * attack / best.attack + moves + range / 3 + 5 + extras;
				case Strategy.AIDefense:
					return 7 * defence / best.defence + 3 * attack / best.attack + moves + 6 + extras;
				case Strategy.AIArtillery:
				case Strategy.AICruiseMissile:
					return 7 * bombard / best.bombard + 3 * defence / best.defence + moves + unit.bombardRange + unit.rateOfFire + 6;
				case Strategy.AITerraform:
				case Strategy.AISettle:
					return moves + 20;
				case Strategy.AIArmy:
					return moves + 19;
				case Strategy.AINavalPower:
					return 3 * bombard / best.bombard + 3 * defence / best.defence + 4 * attack / best.attack + moves + unit.bombardRange + unit.rateOfFire + 6;
				case Strategy.AINavalTransport:
				case Strategy.AINavalCarrier:
				case Strategy.AINavalMissileTransport:
					return 7 * defence / best.defence + 2 * attack / best.attack + bombard / best.bombard + moves + 7;
				case Strategy.AIAirBombard:
					return 7 * bombard / best.bombard + 3 * defence / best.defence + moves + range + unit.rateOfFire + 5;
				case Strategy.AIAirDefense:
					return 2 * defence / best.defence + 7 * attack / best.attack + bombard / best.bombard + moves + range + unit.rateOfFire + 6;
				default:
					return moves + 10;
			}
		}

		// Whether anything of ours of this kind is built already or being
		// built elsewhere.
		private static bool WonderIsLost(Context c, Building wonder) {
			// "Skipped if its obsoleting tech is at hand", as Civ3 does.
			if (wonder.renderedObsoleteBy is Tech tech && tech.Prerequisites.All(p => c.player.knownTechs.Contains(p.id))) {
				return true;
			}
			return c.player.cities.Any(o => o != c.city && o.itemBeingProduced == wonder);
		}

		private static float ScoreBuilding(Context c, Building building) {
			Player player = c.player;
			City city = c.city;
			bool great = building.IsGreatWonder();
			bool wonder = great || building.isSmallWonder;
			if (building.isCenterOfEmpire && !building.isForbiddenPalace) {
				return Never;
			}
			if (great && WonderIsLost(c, building)) {
				return Never;
			}
			if ((building.allowsBuildArmy || building.allowsLargerArmies) && ArmyAI.ScoreArmyWonder(player, building, c.atWar) == null) {
				return Never;
			}
			if (building.IsObsoleteFor(player) || (!wonder && city.IsProvidedByWonders(building))) {
				return Never;
			}

			// A wonder that puts a building in our cities is worth what the
			// building is, for all of them.
			Building everywhere = building.greatWonderProperties?.buildingGainedInEveryCity;
			Building continental = building.greatWonderProperties?.buildingGainedInEveryCityOnContinent;
			Building given = everywhere ?? continental;
			Building effects = given ?? building;

			bool quiet = !c.invaded && !c.warTarget;
			float value = Effects(c, building, effects, quiet);
			if (value <= 0) {
				return 0;
			}
			value += Luck();
			if (everywhere != null) {
				value = value * c.cities / 2;
			} else if (continental != null) {
				value *= Math.Max(1, c.citiesOnContinent / 2);
			}

			// The first building to give the city culture, so its borders
			// grow.
			if (!wonder && building.culturePerTurn > 0 && c.stats.CulturePerTurn == 0 && c.defenders > 0) {
				value += c.rivalsOnContinent && c.atWar ? 8 : 64;
			}

			if (great && city.IsCapital() && c.cities >= 3 && c.defenders >= 2 && quiet) {
				if (!c.atWar) {
					value *= 2;
				}
			} else {
				value = Math.Max(0, value - TurnsPenalty(c, building));
			}
			if (great && quiet) {
				if (given != null && (given.providesVeteranGroundUnits || given.doublesCityGrowthRate)) {
					value *= 2;
				}
				if (building.renderedObsoleteBy == null) {
					value *= 1.5f;
				}
				if (!player.hadGoldenAge && c.cities >= 3 && c.defenders >= 2) {
					foreach (Civilization.Trait trait in player.civilization.traits) {
						if (building.traits.Contains(trait)) {
							value *= 1.5f;
						}
					}
				}
			}
			if (building.providesVeteranGroundUnits && c.shortfall > 0 && c.defenders >= c.wantedDefenders) {
				value *= 2;
			}

			// Defenders come first.
			if (c.defenders == 0) {
				return 0;
			}
			if (c.defenders == 1) {
				value /= 2;
			}
			if (wonder && (c.shortfall == c.wantedDefenders || c.shields < 2 || (c.size == 1 && c.foodSurplus < 2))) {
				return 0;
			}
			// A lone city builds settlers and their escorts, and nothing else
			// but a granary to make them faster.
			if (c.cities == 1 && Context.Of(c.everywhere, Strategy.AISettle) == 0 && c.openSites
					&& !(building.doublesCityGrowthRate && c.foodSurplus <= 1)) {
				return 0;
			}
			return value;
		}

		private static float Effects(Context c, Building building, Building effects, bool quiet) {
			Player player = c.player;
			City city = c.city;
			CommerceBreakdown commerce = c.stats.Commerce;
			int net = commerce.taxes + commerce.beakers + commerce.happiness + commerce.wealth;
			int seaTiles = 0;
			foreach (Tile t in city.location.GetTilesWithinRankDistance(2)) {
				if (t.IsWater()) {
					++seaTiles;
				}
			}
			int military = player.units.Count(u => u.unitType.attack + u.unitType.defense > 0);
			int fighters = Context.Of(c.everywhere, Strategy.AIOffense) + Context.Of(c.everywhere, Strategy.AIDefense);
			float v = 0;

			// Improvements.
			if (effects.providesVeteranGroundUnits) {
				v += (c.rivalsOnContinent ? c.size + 8 : 1) + (c.atWar ? c.size + 8 : 1) + (c.size + 8) * c.shortfall
					+ c.size * (2 + c.sizeClass);
			}
			if (effects.increasesResearch && player.scienceRate > 0) {
				v += c.stats.ResearchIsSlow ? net * 2 : net / 2;
			}
			if (effects.increasesLuxury) {
				v += (player.luxuryRate * net + 5) / 10;
			}
			if (effects.increasesTax && player.taxRate > 0) {
				v += net * (c.researchHeld ? 4 : 1);
			}
			if (effects.removesPopulationPollution || effects.reducesBuildingPollution) {
				int icons = city.PollutionIcons(player.rules);
				v += icons > 1 ? icons : 0;
			}
			if (effects.HasFlag(SaveBuilding.Flag.ResistantToBribery)) {
				v += c.size / 4;
			}
			if (effects.reducesCorruption && !city.IsCapital()) {
				v += 2 * (c.stats.CurrentProductionYield.corrupt + commerce.corrupted);
			}
			if (effects.doublesCityGrowthRate && c.foodSurplus > 0 && city.CanGrowPopulationByOne(c.gameData)) {
				v += c.foodSurplus == 1 ? 16 : 4;
			}
			if (effects.increasesLuxuryTrade) {
				v += 4 * MarketFaces(c.stats.LuxuryCount);
			}
			if (effects.allowsCitySize2 && ChooseProducible.NeedsRoomToGrow(city, player.rules.GrowthLimitWithoutAqueduct, c.stats)) {
				v += 128;
			}
			if (effects.allowsCitySize3 && ChooseProducible.NeedsRoomToGrow(city, player.rules.GrowthLimitWithoutHospital, c.stats)) {
				v += 128;
			}
			if (effects.canMeltdown) {
				v -= c.size / 2;
			}
			if (effects.providesVeteranSeaUnits && c.foreignCitiesBySea > 0) {
				v += 2;
			}
			if (effects.providesVeteranAirUnits) {
				v += 2;
			}
			if (effects.allowsWaterTrade) {
				bool first = !c.stats.ConnectedToCapital || city.IsCapital()
					|| !player.cities.Any(o => o.location.continent == city.location.continent
						&& o.GetBuildings().Any(b => b.building.allowsWaterTrade));
				v += first ? 32 : 8;
			}
			if (effects.allowsAirTrade) {
				v += c.stats.ConnectedToCapital ? 8 : 32;
			}
			if (effects.reducesWarWeariness && player.government?.warWeariness > 0) {
				v += c.size / 4 * 4;
			}
			if (effects.HasFlag(SaveBuilding.Flag.IncreasesFoodInWater) && city.CanGrowPopulationByOne(c.gameData)) {
				v += 2 * seaTiles;
			}
			if (effects.HasFlag(SaveBuilding.Flag.IncreasesShieldsInWater)) {
				v += seaTiles;
			}
			if (effects.HasFlag(SaveBuilding.Flag.IncreasesTradeInWater)) {
				v += seaTiles;
			}

			// Great wonders.
			if (building.safeSeaTravel) {
				v += 16 + Context.Of(c.everywhere, Strategy.AINavalPower) + (c.openSites && !c.openSitesOnContinent ? 32 : 0);
			}
			if (building.gainAnyTechKnownByTwoCivs) {
				v += c.contacts * (c.researchHeld ? 32 : 16);
			}
			if (building.doubleCombatVsBarbarians) {
				v += 1;
			}
			if (building.increasedShipMovement || building.plusTwoShipMovement) {
				v += (building.plusTwoShipMovement ? 2 : 1) + Context.Of(c.everywhere, Strategy.AINavalPower);
			}
			if (building.doublesResearch) {
				v += (player.scienceRate * net + 5) / 10;
			}
			if (building.HasFlag(SaveBuilding.Flag.IncreasedTrade)) {
				v += c.size;
			}
			if (building.cheaperUpgrades) {
				v += military / 2;
			}
			if (building.paysTradeMaintenance) {
				v += player.cities.Sum(o => o.constructed_buildings.Where(b => b.building.traits.Contains(Civilization.Trait.Commercial))
					.Sum(b => b.building.maintenanceCost)) / 2;
			}
			if (building.allowsNuclearWeapons) {
				v += 1;
			}
			if (building.doublesCityGrowthEverywhere) {
				v += 4;
			}
			if (building.twoFreeAdvances) {
				v += 2;
			}
			if (building.reducesWarWearinessEverywhere) {
				v += 8 + c.cities;
			}
			if (building.HasFlag(SaveBuilding.Flag.DoubleCityDefenses)) {
				v += 1;
			}
			if (building.allowDiplomaticVictory) {
				v += !c.atWar && c.defenders >= 2 ? 256 : 128;
			}

			// Small wonders.
			if (building.increasesLeaderChance) {
				v += fighters / 8;
			}
			if (building.allowsBuildArmy) {
				v += 8;
			}
			if (building.allowsLargerArmies) {
				v += 4;
			}
			if (building.treasuryEarnsInterest) {
				v += 50 + Math.Min(player.gold / 20, 50);
			}
			if (building.buildSpaceshipParts && SpaceRace.SpaceRaceAllowed(c.gameData)) {
				v += c.atWar ? 64 : 128;
			}
			if (building.IsSpaceshipPart && SpaceRace.SpaceRaceAllowed(c.gameData)) {
				v += c.atWar ? 64 : 128;
			}
			if (building.isForbiddenPalace) {
				v += ForbiddenPalace(c);
			}
			if (building.decreasesMissileSuccess) {
				v += 16 * Math.Max(1, c.cities / 4);
			}
			if (building.allowsSpyMissions) {
				v += 2;
			}
			if (building.allowsEnemyTerritoryHealing) {
				v += fighters / 2;
			}

			// Defences, for a city with its garrison.
			if (c.defenders >= 2) {
				int capital = city.IsCapital() ? 2 : 1;
				if (effects.bombardDefense > 0) {
					v += 2 * capital;
				}
				if ((effects.combatDefenseBonus != null || effects.providesWalls) && !(effects.onlyUsefulInTowns && c.sizeClass > 0)) {
					v += 16 * capital;
				}
			}
			if (effects.navalPower > 0) {
				v += 4;
			}
			if (effects.airPower > 0) {
				v += 8;
			}

			// Culture.
			if (effects.culturePerTurn + building.culturePerTurn > 0) {
				int culture = given(building, effects);
				float worth = 4 * culture * (quiet ? 2 : 1);
				if (player.civilization.buildOften.Contains(PlanFocus.Culture)) {
					worth *= 2;
				}
				if (c.defenders > 1) {
					worth *= 2;
				}
				if (!c.rivalsOnContinent || !c.atWar) {
					worth *= 2;
				}
				v += worth + ForeignTiles(city);
			}

			if (effects.productionBonusPercent > 0) {
				v += 2 * c.shields * (effects.productionBonusPercent / 25);
			}

			// Contentment, for a city with entertainers.
			bool restless = c.stats.UnhappyAndEntertainers.entertainers > 0 || city.isInCivilDisorder;
			if (restless && effects.contentFacesInCity > 0) {
				v += 8 * effects.contentFacesInCity;
			}
			if (building.contentFacesAllCities > 0) {
				v += 8 * building.contentFacesAllCities * (building.continentalMoodEffects ? c.citiesOnContinent : c.cities);
			}
			if (building.doublesHappinessOf is Building doubled) {
				v += 8 * doubled.contentFacesInCity * player.cities.Count(o => o.HasEffectiveBuilding(doubled));
			}
			v -= 8 * effects.unhappyFacesInCity;
			return v;

			static int given(Building building, Building effects) => effects.culturePerTurn > 0 ? effects.culturePerTurn : building.culturePerTurn;
		}

		// The faces a marketplace adds: with 3 luxuries or more each counts
		// for more, 1 more for the third and fourth, 2 for the fifth and
		// sixth, 3 for the last two.
		private static int MarketFaces(int luxuries) {
			int faces = 0;
			for (int i = 3; i <= Math.Min(8, luxuries); ++i) {
				faces += (i - 1) / 2;
			}
			return faces;
		}

		// Worth it 1/40 of the map's height and width or more from the
		// capital, with a city of ours near.
		private static float ForbiddenPalace(Context c) {
			City capital = c.player.cities.Find(o => o.IsCapital());
			if (capital == null || !c.player.cities.Any(o => o != c.city && o.location.RankDistanceTo(c.city.location) < 8)) {
				return 0;
			}
			GameMap map = c.gameData.map;
			int distance = capital.location.RankDistanceTo(c.city.location) - (map.numTilesWide + map.numTilesTall) / 4 / 10;
			if (distance >= 1) {
				return 32 + 8 * distance;
			}
			return c.cities >= 2 * c.optimalCities ? 32 : Math.Max(0, 4 * distance);
		}

		// The civ's "build often" and "build never" of the BIQ, as Civ3
		// applies a city's (see GovernorProduction): twice as much for
		// anything of a kind it builds often (5/4 with fewer than 3 cities),
		// and nothing that is all of kinds it never builds.
		private static float Preferred(Context c, IProducible option, float value) {
			Civilization civ = c.player.civilization;
			ProductionKind never = Kinds(civ.buildNever);
			if (never != ProductionKind.None) {
				ProductionKind kinds = GovernorProduction.KindsOf(option, often: false);
				// Never so far as to leave a city without its defender, a
				// settler or a worker: the civ's flags are hints.
				if (kinds != ProductionKind.None && (kinds & never) == kinds) {
					return Never;
				}
			}
			ProductionKind often = Kinds(civ.buildOften);
			if (often != ProductionKind.None && (often & GovernorProduction.KindsOf(option, often: true)) != 0) {
				value *= c.cities < 3 ? 1.25f : 2f;
			}
			return value;
		}

		internal static ProductionKind Kinds(HashSet<PlanFocus> focuses) {
			ProductionKind kinds = ProductionKind.None;
			foreach (PlanFocus f in focuses) {
				kinds |= f switch {
					PlanFocus.Offense => ProductionKind.OffensiveGroundUnits,
					PlanFocus.Defense => ProductionKind.DefensiveGroundUnits,
					PlanFocus.Artillery => ProductionKind.Artillery,
					PlanFocus.Settlers => ProductionKind.Settlers,
					PlanFocus.Workers => ProductionKind.Workers,
					PlanFocus.Naval => ProductionKind.NavalUnits,
					PlanFocus.Air => ProductionKind.AirUnits,
					PlanFocus.Growth => ProductionKind.Growth,
					PlanFocus.Production => ProductionKind.Production,
					PlanFocus.Happiness => ProductionKind.Happiness,
					PlanFocus.Science => ProductionKind.Science,
					PlanFocus.Wealth => ProductionKind.Wealth,
					PlanFocus.Trade => ProductionKind.Trade,
					PlanFocus.Culture => ProductionKind.Culture,
					_ => ProductionKind.None,
				};
			}
			return kinds;
		}
	}
}
