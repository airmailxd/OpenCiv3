using System;
using System.Collections.Generic;
using System.Linq;
using C7GameData;
using Serilog;
using Serilog.Events;

namespace C7Engine.AI.Advanced {
	// Where the Advanced AI's citizens work: of all the ways a city could
	// divide them between its tiles and specialists, the one that makes the
	// most, its growth included, without a riot.
	//
	// So a city with room to grow works its food, one making settlers balances
	// food against shields, one that is full feeds itself and no more, and
	// where corruption takes nearly all a tile makes, whoever the fields can
	// feed is a scientist: corruption doesn't touch what specialists make.
	//
	// UNVERIFIED: the weights are the AI's judgement, not Civ3's rules.
	internal static class CitizenPlanner {
		public const string Switch = "planned-citizens";
		public const string CitizenWorthKnob = "CitizenWorth";
		public const string GrowthWeightKnob = "GrowthWeight";
		public const string ExactKnob = "ExactPlaces";
		// Whether nobody idles in a town that could grow and wouldn't. (Far towns of
		// one or two citizens kept their only one as a scientist and stayed as they
		// were for good: one town in fourteen on turns 80 to 100, one in six after
		// that. Without it there were ten citizens more of 218 on turn 200, give or
		// take six, over 253 games on the project owner's maps; measured with
		// tools/ai-ladder --like.)
		public const string GrowFirstKnob = "GrowFirst";
		// Whether the luxury rate is chosen for the citizens to come too. (The project
		// owner spends a sixth to a quarter of the trade on luxuries in Despotism, and
		// this one spent a twelfth. In the same games it brought a town more on turn
		// 100, give or take .4, for a tech less.)
		public const string LuxuryAheadKnob = "LuxuryAhead";

		public static bool On(Player player) => player != null && !player.isHuman && !player.IsIndependent && player.IsAdvancedAi
			&& AiExperiments.Has(player, Switch);

		// Whether the citizens are placed for the very turn: the shields its
		// item still takes and the food its box still holds, and no more.
		public static bool IsExact(Player player) => AdvancedTuning.Get(player, ExactKnob) >= .5;

		// Places all of the city's citizens afresh.
		public static void Place(GameData gameData, City city) {
			if (city.residents.Count > 0) {
				new CityModel(gameData, city).Place(IsExact(city.owner));
			}
		}

		// Finds work for a citizen new to its city. The others stay where they
		// are, unless the city would riot.
		public static void PlaceNewcomer(GameData gameData, CityResident newcomer) {
			// When several stop resisting at once, placing the first may have
			// found work for the others too.
			if (newcomer.tileWorked != null && newcomer.tileWorked != Tile.NONE) {
				return;
			}
			CityModel model = new(gameData, newcomer.city);
			if (!IsExact(newcomer.city.owner) || !model.PlaceNewcomer(newcomer)) {
				model.Place(IsExact(newcomer.city.owner));
			}
		}

		// Places everyone. Cities share tiles, so those that keep the most of
		// what they make choose first.
		public static void PlaceAll(GameData gameData, Player player) {
			foreach (City city in player.cities) {
				CityModel.TakeOffTiles(city);
			}
			foreach (City city in player.cities.OrderBy(c => c.corruption).ThenBy(c => c.id.ToString())) {
				Place(gameData, city);
			}
		}

		// The luxury rate under which the cities would make the most.
		public static int BestLuxuryRate(GameData gameData, Player player, int most) {
			List<CityModel> cities = player.cities.Where(c => c.residents.Count > 0).Select(c => new CityModel(gameData, c)).ToList();
			bool ahead = AdvancedTuning.Get(player, LuxuryAheadKnob) >= .5;
			int best = 0;
			float highest = float.MinValue;
			for (int rate = 0; rate <= most; ++rate) {
				float made = cities.Sum(c => ahead && c.HasRoom ? (c.Best(rate, 0).worth + c.Best(rate, 0, 1).worth) / 2 : c.Best(rate, 0).worth);
				if (made > highest + .01f) {
					(best, highest) = (rate, made);
				}
			}
			return best;
		}
	}

	// What a city would make in a turn with its citizens working this way or
	// that.
	internal sealed class CityModel {
		private static ILogger log = Log.ForContext<CityModel>();

		private readonly record struct Field(Tile tile, int food, int shields, int commerce);

		// The tiles in the order one set of weights would take them, and what
		// the first so many make.
		private sealed class Order {
			public Field[] fields;
			public int[] food, shields, commerce;
		}

		internal readonly record struct Work(int order, int labourers, int entertainers, int specialists, float worth);

		// HEURISTIC: what a food is worth to a city that can't put it to
		// better use: with two it feeds a specialist.
		private const float SpareFood = .9f;
		// And what a food too few costs: the city shrinks.
		private const float Hunger = 6;
		// What it takes to please one more citizen.
		private const float Discontent = .6f;

		private readonly GameData gameData;
		private readonly City city;
		private readonly Player owner;
		private readonly Rules rules;
		private readonly List<CityResident> citizens;
		private readonly float commerceWorth;
		private readonly CitizenType entertainer, specialist;
		private readonly float specialistWorth;
		private readonly List<Order> orders = new();
		private readonly int fields;

		// The city's own tile, and what its people eat.
		private readonly int food, shields, commerce;
		private readonly bool anarchy;
		private readonly float kept, commerceBoost, luxuryBoost, shieldWorth;
		private readonly int shieldBonus;
		private readonly int contentFaces, unhappyFaces, happyFaces, bornContent, unhappyPercent;

		// The citizens it is thought to have, and what they eat; how many
		// more it has room for; and content faces it hasn't got yet.
		private int count, eaten, room, extraFaces;
		private readonly int most;
		// What the next citizen would be worth a turn.
		private float next;
		// The shields and food this turn still has a use for, what the city
		// makes of both the usual way, and what one more is worth to it.
		private int shieldsLeft, foodLeft;
		private float usualShields, usualFood, shieldValue, foodValue;
		private int usualSpecialists;
		// The food each new citizen takes, the food in store, and the least
		// each is worth a turn.
		private readonly float box;
		private readonly int stored;
		private readonly float horizon, leastCitizen, growthWeight;
		private readonly bool growFirst;

		// The settlers or workers it is making: the food and shields each
		// takes, what it has of both, and what one is worth.
		private readonly bool makesUnit;
		private readonly float unitFood, unitShields, foodHad, shieldsHad, unitWorth, mostUnits, unitTurns;

		public CityModel(GameData gameData, City city) {
			this.gameData = gameData;
			this.city = city;
			owner = city.owner;
			rules = gameData.rules;
			citizens = city.WorkingResidents().ToList();
			horizon = (float)AdvancedTuning.Get(owner, BuildPlanner.HorizonKnob);

			food = city.location.FoodYield(city).yield;
			shields = city.location.ProductionYield(city).yield;
			commerce = city.location.CommerceYield(city).yield;
			commerceWorth = BuildPlanner.CommerceWorth(owner);
			anarchy = owner.government?.transitionType ?? false;
			kept = anarchy ? 0 : 1 - city.corruption;

			List<CityBuilding> buildings = city.EffectiveBuildings();
			float research = 0, taxes = 0, luxury = 0;
			foreach (CityBuilding cb in buildings) {
				research += (cb.building.increasesResearch ? .5f : 0) + (cb.building.doublesResearch ? 1 : 0);
				taxes += cb.building.increasesTax ? .5f : 0;
				luxury += cb.building.increasesLuxury ? .5f : 0;
			}
			commerceBoost = 1 + .55f * research + .35f * taxes;
			luxuryBoost = 1 + luxury;
			shieldBonus = City.ProductionBonusPercent(buildings);
			shieldWorth = city.itemBeingProduced is Inflow ? commerceWorth / Math.Max(1, rules.ShieldCostPerGold) : 1;

			(contentFaces, unhappyFaces, happyFaces) = city.FacesBesidesCommerce(gameData);
			bornContent = gameData.DifficultyFor(owner).NumberOfCitizensBornContent + AiHouseRules.ExtraContentCitizens(owner);
			unhappyPercent = Math.Clamp(rules?.BornUnhappyPercent ?? 100, 0, 100);

			most = city.CanGrowPopulationByOne(gameData) ? Math.Max(city.residents.Count + 1, CityFacts.SizeCap(city, rules)) : city.residents.Count;
			box = city.FoodNeededToGrow() * (city.HasGranary() ? .5f : 1);
			stored = city.foodStored;

			// While there is land, two citizens are a settler.
			float sites = BuildPlanner.SitesPerCity(owner, city.location.continent);
			leastCitizen = Math.Max((float)AdvancedTuning.Get(owner, CitizenPlanner.CitizenWorthKnob),
				Math.Min(1, sites) * (float)AdvancedTuning.Get(owner, BuildPlanner.SettlerWorthKnob) * .4f / horizon);
			growthWeight = (float)AdvancedTuning.Get(owner, CitizenPlanner.GrowthWeightKnob);
			growFirst = AdvancedTuning.Get(owner, CitizenPlanner.GrowFirstKnob) >= .5;

			if (BuildPlanner.IsMaking(city, out UnitPrototype unit, out float worth)) {
				makesUnit = true;
				unitFood = Math.Max(1, unit.populationCost * box);
				unitShields = Math.Max(1, owner.ShieldCost(unit));
				foodHad = stored * box / Math.Max(1, city.FoodNeededToGrow());
				shieldsHad = city.shieldsStored;
				unitWorth = worth;
				mostUnits = unit.isSettler ? Math.Max(1, sites) : 1;
				unitTurns = unit.isSettler ? 30 : 15;
			}

			List<CitizenType> specialists = owner.GetKnownSpecialists(gameData);
			if (specialists.Count > 0) {
				entertainer = specialists.MaxBy(t => t.Luxuries);
				bool idleScience = PlayerAI.NothingToResearch(owner);
				float Worth(CitizenType t) => commerceWorth * (t.Taxes + (idleScience ? 0 : t.Research))
					+ (city.itemBeingProduced is Building && !anarchy ? t.Construction : 0)
					+ (anarchy ? 0 : Math.Min(t.Corruption, city.TotalCommerce() * city.corruption) * (1 + commerceWorth));
				specialist = specialists.MaxBy(Worth);
				specialistWorth = Worth(specialist);
			}

			List<Field> found = new();
			foreach (Tile t in city.GetWorkableTiles()) {
				if (t.personWorkingTile == null || t.personWorkingTile.city == city) {
					found.Add(new Field(t, t.FoodYield(city).yield, t.ProductionYield(city).yield, t.CommerceYield(city).yield));
				}
			}
			fields = found.Count;
			foreach ((float foodWeight, float shieldWeight) in weights) {
				orders.Add(Arrange(found, foodWeight, shieldWeight));
			}
		}

		// What a food and a shield count for beside each other and commerce.
		private const int SteadyOrder = 2;
		private static readonly (float food, float shield)[] weights = [
			(0, 1), (.4f, 1), (.9f, 1), (1.5f, 1), (2.5f, 1), (5, 1), (20, 1), (1, 3), (2.5f, 3), (6, 3), (0, 10), (3, 10),
		];

		private Order Arrange(List<Field> found, float foodWeight, float shieldWeight) {
			// Even where almost nothing is kept, a shield is better than none.
			float shield = shieldWeight * Math.Max(.05f, kept) * (1 + shieldBonus / 100f);
			float trade = commerceWorth * Math.Max(.05f, kept) * commerceBoost;
			Order o = new() {
				fields = found.OrderByDescending(f => foodWeight * f.food + shield * f.shields + trade * f.commerce)
					.ThenBy(f => f.tile.XCoordinate).ThenBy(f => f.tile.YCoordinate).ToArray(),
				food = new int[found.Count + 1],
				shields = new int[found.Count + 1],
				commerce = new int[found.Count + 1],
			};
			for (int i = 0; i < o.fields.Length; ++i) {
				o.food[i + 1] = o.food[i] + o.fields[i].food;
				o.shields[i + 1] = o.shields[i] + o.fields[i].shields;
				o.commerce[i + 1] = o.commerce[i] + o.fields[i].commerce;
			}
			return o;
		}

		// Whether it can have more citizens than it has.
		public bool HasRoom => most > city.residents.Count;

		private int Keep(int made) => anarchy ? 0 : new CorruptableValue(made, city.corruption, city.corruptionCapTenths).useful;

		private int Luxuries(int useful, int luxuryRate, int scienceRate) {
			int spent = Math.Min((useful * luxuryRate + 5) / 10, useful - Math.Min(useful, (useful * scienceRate + 5) / 10));
			return (int)(spent * luxuryBoost);
		}

		// How many more of so many labourers could turn unhappy before the
		// city riots, with so many happy faces from its commerce and
		// entertainers (see City.RecalculateCitizenMoods).
		private int Slack(int labourers, int faces) {
			int content = labourers - (labourers - Math.Min(bornContent, labourers)) * unhappyPercent / 100;
			int unhappy = labourers - content;
			int faced = contentFaces + extraFaces;
			int turned = faced >= 0 ? Math.Min(faced, unhappy) : -Math.Min(-faced, content);
			content += turned;
			unhappy -= turned;
			turned = Math.Min(unhappyFaces, content);
			content -= turned;
			unhappy += turned;
			int left = happyFaces + faces;
			int happy = Math.Min(left, content);
			left -= happy;
			turned = Math.Min(left / 2, unhappy);
			happy += turned;
			unhappy -= turned;
			left -= 2 * turned;
			unhappy -= Math.Min(left, unhappy);
			return happy - unhappy;
		}

		// How the citizens' present work looks to the model: the unhappy the
		// city could still bear, and what it is worth. For tests and logs.
		public (int slack, float worth) AsPlaced() {
			Best(owner.luxuryRate, owner.scienceRate);
			Field[] worked = citizens.Where(r => r.tileWorked != Tile.NONE && r.tileWorked != null)
				.Select(r => new Field(r.tileWorked, r.tileWorked.FoodYield(city).yield, r.tileWorked.ProductionYield(city).yield, r.tileWorked.CommerceYield(city).yield)).ToArray();
			Order order = new() {
				fields = [.. worked, .. orders[0].fields.Where(f => !Array.Exists(worked, w => w.tile == f.tile))],
				food = Enumerable.Repeat(worked.Sum(f => f.food), fields + 1).ToArray(),
				shields = Enumerable.Repeat(worked.Sum(f => f.shields), fields + 1).ToArray(),
				commerce = Enumerable.Repeat(worked.Sum(f => f.commerce), fields + 1).ToArray(),
			};
			int entertained = citizens.Sum(r => r.citizenType.Luxuries);
			int made = Keep(commerce + order.commerce[0]);
			int spent = Math.Min(made, (made * owner.luxuryRate + 5) / 10);
			int idle = citizens.Count(r => r.citizenType == specialist);
			return (Slack(worked.Length, Luxuries(made, owner.luxuryRate, owner.scienceRate) + entertained),
				Worth(order, worked.Length, made - spent) + idle * specialistWorth);
		}

		// What so many more content citizens would bring the city a turn, or
		// so many more citizens in it with them.
		public float WorthOfFaces(int faces, int more) =>
			Best(owner.luxuryRate, owner.scienceRate, more, faces).worth - Best(owner.luxuryRate, owner.scienceRate, more).worth;

		// The food to spare and the shields a turn of a city of this size, its
		// citizens placed to gather soonest the food and shields a settler
		// takes.
		public (int food, int shields) Settling(int size, float unitFood, float unitShields) {
			extraFaces = 0;
			int labourers = Math.Min(size, fields), eats = size * City.FoodPerCitizen(rules);
			while (labourers > 1 && Slack(labourers, (size - labourers) * (entertainer?.Luxuries ?? 0)) < 0) {
				--labourers;
			}
			(int food, int shields) best = (0, 0);
			float highest = float.MinValue;
			foreach (Order o in orders) {
				int surplus = food + o.food[labourers] - eats, made = Built(o.shields[labourers]);
				float fed = surplus / unitFood, built = made / unitShields, score = Math.Min(fed, built) + .1f * (fed + built);
				if (score > highest) {
					(best, highest) = ((surplus, made), score);
				}
			}
			return best;
		}

		// The best way to work at these rates, with so many more citizens (or
		// fewer) and content faces than it has.
		public Work Best(int luxuryRate, int scienceRate, int more = 0, int moreFaces = 0) {
			more = Math.Max(more, -citizens.Count);
			count = citizens.Count + more;
			eaten = (city.residents.Count + more) * City.FoodPerCitizen(rules);
			room = Math.Max(0, most - city.residents.Count - more);
			extraFaces = moreFaces;
			next = NextCitizen();
			Work best = new(0, 0, count, 0, float.MinValue);
			int faces = entertainer?.Luxuries ?? 0;
			for (int o = 0; o < orders.Count; ++o) {
				Order order = orders[o];
				for (int idle = Math.Max(0, specialist == null ? 0 : count - fields); idle >= 0 && idle <= count; ++idle) {
					// As few entertainers as keep the peace.
					for (int e = 0; e + idle <= count; ++e) {
						int labourers = count - idle - e;
						if (labourers > fields) {
							continue;
						}
						int made = Keep(commerce + order.commerce[labourers]);
						int luxuries = Luxuries(made, luxuryRate, scienceRate);
						if (Slack(labourers, luxuries + e * faces) < 0) {
							continue;
						}
						if (growFirst && room > 0 && idle > Math.Max(0, count - fields) && food + order.food[labourers] - eaten < 1) {
							break;
						}
						int spent = (made * luxuryRate + 5) / 10;
						float worth = Worth(order, labourers, made - Math.Min(spent, made)) + idle * specialistWorth;
						if (worth > best.worth) {
							best = new(o, labourers, e, idle, worth);
						}
						break;
					}
					if (specialist == null) {
						break;
					}
				}
			}
			return best;
		}

		// What the city would keep of a turn's work with everyone placed the
		// best way: shields, commerce, the food to spare, and what its
		// specialists bring, in gold.
		public (int shields, int commerce, int food, float specialists) Makes(int luxuryRate, int scienceRate) {
			Work work = Best(luxuryRate, scienceRate);
			Order order = orders[work.order];
			return (Built(order.shields[work.labourers]), Keep(commerce + order.commerce[work.labourers]), food + order.food[work.labourers] - eaten,
				work.specialists * specialistWorth / Math.Max(.1f, commerceWorth));
		}

		// What it makes a turn with so many more citizens (or fewer), placed the
		// best way, but for what its growth is worth; and its food to spare.
		public (float worth, int food) Turn(int luxuryRate, int scienceRate, int more) {
			Work work = Best(luxuryRate, scienceRate, more);
			Order order = orders[work.order];
			int made = Keep(commerce + order.commerce[work.labourers]), surplus = food + order.food[work.labourers] - eaten;
			int spent = Math.Min(made, (made * luxuryRate + 5) / 10);
			return ((made - spent) * commerceWorth * commerceBoost + Built(order.shields[work.labourers]) * shieldWorth + work.specialists * specialistWorth
				+ Hunger * Math.Min(0, surplus), surplus);
		}

		// What the city makes a turn with the first so many of the tiles
		// worked, in shields.
		private float Worth(Order order, int labourers, int trade) =>
			trade * commerceWorth * commerceBoost + Worth(food + order.food[labourers] - eaten, Built(order.shields[labourers]));

		// The shields the city makes with so many from the tiles worked.
		private int Built(int fromTiles) {
			int made = Keep(shields + fromTiles);
			return made + made * shieldBonus / 100;
		}

		// What so much food to spare and so many shields a turn are worth.
		private float Worth(float surplus, float made) {
			float worth = 0;
			if (surplus < 0) {
				worth += Hunger * surplus;
			}
			if (makesUnit) {
				// Settlers and workers take citizens and shields together: over
				// the coming turns, as many as there is enough of both for.
				float had = foodHad + (count - 1) * box;
				float fed = had + surplus * unitTurns, built = shieldsHad + made * unitTurns;
				float units = Math.Clamp(Math.Min(fed / unitFood, built / unitShields), 0, mostUnits);
				worth += (units * unitWorth + (built - units * unitShields) * .7f) / unitTurns;
				// The food they leave goes into growth.
				return worth + Growth(Math.Max(0, surplus - Math.Max(0, units * unitFood - had) / unitTurns));
			}
			return worth + made * shieldWorth + Growth(surplus);
		}

		// What the food to spare is worth: the citizens it brings, each for
		// as long as the city has room for more.
		private float Growth(float surplus) => surplus <= 0 ? 0 : room == 0 ? .02f * surplus : growthWeight * next * Citizens(surplus, room);

		// What one more citizen would bring: the best tile the others, all at
		// work, would leave it. The same however they work now, or idling some
		// would seem to make room for it.
		private float NextCitizen() {
			float worth = 0;
			if (count < fields) {
				Field f = orders[SteadyOrder].fields[count];
				worth = f.shields * kept * (1 + shieldBonus / 100f) + f.commerce * commerceWorth * kept * commerceBoost + (f.food - City.FoodPerCitizen(rules)) * SpareFood;
				// Keeping one more content will cost something.
				if (Slack(count + 1, 0) < 0) {
					worth -= Discontent;
				}
			}
			// (That only as many should count as settlers as the town has the shields
			// for brought nothing.)
			return Math.Max(leastCitizen, worth);
		}

		// The citizens this much food a turn is worth over the horizon, when
		// there is room for so many more: past what brings them all in time,
		// more food only brings them sooner.
		private float Citizens(float surplus, int most) {
			float needed = Math.Max(1, most * box - stored * Math.Min(1, box / Math.Max(1, city.FoodNeededToGrow())));
			float x = surplus * horizon / needed;
			return most * (x <= 1 ? x : 1 + MathF.Log(x));
		}

		////////////////////////////////////////////////////////////////////

		public static void TakeOffTiles(City city) {
			foreach (CityResident r in city.residents) {
				if (r.tileWorked != Tile.NONE && r.tileWorked != null) {
					if (r.tileWorked.personWorkingTile == r) {
						r.tileWorked.personWorkingTile = null;
					}
					r.tileWorked = Tile.NONE;
				}
			}
		}

		// Sets the citizens to work the best way, or the best way for this very
		// turn (see ForThisTurn).
		public void Place(bool exact = false) {
			Work work = Best(owner.luxuryRate, owner.scienceRate);
			CitizenType labourer = gameData.citizenTypes.Find(x => x.IsDefaultCitizen);
			TakeOffTiles(city);
			Field[] worked = orders[work.order].fields[..work.labourers];
			int entertainers = work.entertainers;
			if (exact) {
				(worked, entertainers) = ForThisTurn(work);
			}
			for (int i = 0; i < citizens.Count; ++i) {
				CityResident r = citizens[i];
				if (i < worked.Length) {
					r.citizenType = labourer;
					r.tileWorked = worked[i].tile;
					r.tileWorked.personWorkingTile = r;
				} else {
					r.citizenType = (i < worked.Length + entertainers ? entertainer : specialist) ?? labourer;
				}
			}
			// The rules have the last word on moods.
			for (int i = citizens.Count - 1; city.RecalculateCitizenMoods(gameData) == City.Mood.Unhappy && i >= 0 && entertainer != null; --i) {
				CityResident r = citizens[i];
				if (r.tileWorked != Tile.NONE) {
					r.tileWorked.personWorkingTile = null;
					r.tileWorked = Tile.NONE;
				}
				r.citizenType = entertainer;
			}
		}

		////////////////////////////////////////////////////////////////////
		// This turn, to the last shield

		// Shields beyond what the item takes are thrown away, and so is food
		// beyond the box; and corruption takes whole shields, so that one more
		// may bring nothing. So once the best way to work has been found, the
		// citizens change places for as long as the turn makes more of it.

		// HEURISTIC: what is lost of a shield or a food when the city must make
		// something else instead.
		private const float Diverted = .4f;
		// What an item done a turn sooner is worth, for each shield in it.
		private const float Sooner = .015f;
		// (More than any city makes in a turn.)
		private const int NoEnd = 1 << 20;
		private const int MostChanges = 24;

		// What the city can use this turn, when it usually works like this.
		private void CountThisTurn(Work usual) {
			Order order = orders[usual.order];
			usualShields = Built(order.shields[usual.labourers]);
			usualFood = Math.Max(0, food + order.food[usual.labourers] - eaten);
			usualSpecialists = usual.specialists;
			float less = Math.Min(2, usualShields);
			shieldValue = (Worth(usualFood, usualShields + 2) - Worth(usualFood, usualShields - less)) / (2 + less);
			less = Math.Min(1, usualFood);
			foodValue = (Worth(usualFood + 1, usualShields) - Worth(usualFood - less, usualShields)) / (1 + less);
			IProducible item = city.itemBeingProduced;
			shieldsLeft = item == null || item is Inflow ? NoEnd : Math.Max(0, owner.ShieldCost(item) - city.shieldsStored);
			foodLeft = room > 0 ? Math.Max(0, city.FoodNeededToGrow() - city.foodStored) : NoEnd;
		}

		// How much of what is made this turn is put to use. What isn't finished
		// now takes some of the next turn, and the rest of that turn's work has
		// to go into something else.
		private static float Used(float made, int left, float usual, float sooner) =>
			made >= left ? left : made - Diverted * Math.Max(0, usual - (left - made)) - sooner;

		// What the turn is worth with so much made on the tiles, or nothing at
		// all if the city would riot.
		private float ThisTurn(int f, int s, int c, int labourers, int entertainers, int specialists) {
			int made = Keep(commerce + c);
			if (Slack(labourers, Luxuries(made, owner.luxuryRate, owner.scienceRate) + entertainers * (entertainer?.Luxuries ?? 0)) < 0) {
				return float.MinValue;
			}
			int trade = made - Math.Min(made, (made * owner.luxuryRate + 5) / 10);
			float worth = trade * commerceWorth * commerceBoost + specialists * specialistWorth;
			worth += shieldValue * Used(Built(s), shieldsLeft, usualShields, shieldsLeft == NoEnd ? 0 : Sooner * owner.ShieldCost(city.itemBeingProduced));
			int surplus = food + f - eaten;
			if (growFirst && room > 0 && specialists > usualSpecialists && surplus < 1) {
				return float.MinValue;
			}
			return worth + (surplus < 0 ? Hunger * surplus - next
				: foodValue * Used(surplus, foodLeft, usualFood, foodLeft == NoEnd ? 0 : next / Math.Max(.1f, foodValue)));
		}

		// The best places for this turn, beginning with the usual ones: one
		// citizen changes places at a time.
		private (Field[] worked, int entertainers) ForThisTurn(Work usual) {
			CountThisTurn(usual);
			Field[] all = orders[usual.order].fields;
			List<Field> worked = [.. all[..usual.labourers]], free = [.. all[usual.labourers..]];
			int entertainers = usual.entertainers, specialists = usual.specialists;
			int f = worked.Sum(w => w.food), s = worked.Sum(w => w.shields), c = worked.Sum(w => w.commerce);
			float now = ThisTurn(f, s, c, worked.Count, entertainers, specialists);
			for (int change = 0; change < MostChanges; ++change) {
				float best = now + .01f;
				// Who leaves a tile (or an entertainer, -1, or a specialist, -2)
				// for which (or to be one).
				(int from, int to) = (0, 0);
				for (int i = -2; i < worked.Count; ++i) {
					if ((i == -1 && entertainers == 0) || (i == -2 && specialists == 0)) {
						continue;
					}
					Field left = i >= 0 ? worked[i] : default;
					int labourers = worked.Count - (i >= 0 ? 1 : 0), e = entertainers - (i == -1 ? 1 : 0), idle = specialists - (i == -2 ? 1 : 0);
					for (int j = -2; j < free.Count; ++j) {
						if ((j < 0 && i == j) || (j == -1 && entertainer == null) || (j == -2 && specialist == null)) {
							continue;
						}
						Field taken = j >= 0 ? free[j] : default;
						float then = ThisTurn(f - left.food + taken.food, s - left.shields + taken.shields, c - left.commerce + taken.commerce,
							labourers + (j >= 0 ? 1 : 0), e + (j == -1 ? 1 : 0), idle + (j == -2 ? 1 : 0));
						if (then > best) {
							(best, from, to) = (then, i, j);
						}
					}
				}
				if (best <= now + .01f) {
					break;
				}
				now = best;
				Field gone = from >= 0 ? worked[from] : default, come = to >= 0 ? free[to] : default;
				(f, s, c) = (f - gone.food + come.food, s - gone.shields + come.shields, c - gone.commerce + come.commerce);
				entertainers += (to == -1 ? 1 : 0) - (from == -1 ? 1 : 0);
				specialists += (to == -2 ? 1 : 0) - (from == -2 ? 1 : 0);
				if (from >= 0) {
					worked.RemoveAt(from);
					free.Add(gone);
				}
				if (to >= 0) {
					free.RemoveAt(to);
					worked.Add(come);
				}
			}
			if (log.IsEnabled(LogEventLevel.Debug)) {
				log.Debug("{City} ({Size}) makes {Shields} shields of {ShieldsLeft} for {Item} (usually {Usual}), {Food} food of {FoodLeft} ({UsualFood}), {Trade} trade; worth {ShieldValue:0.00} and {FoodValue:0.00}",
					city.name, city.residents.Count, Built(s), shieldsLeft, city.itemBeingProduced?.name, usualShields, food + f - eaten, foodLeft, usualFood, Keep(commerce + c), shieldValue, foodValue);
			}
			return ([.. worked], entertainers);
		}

		// Sets a citizen new to the city to work, beside the others. It is born
		// before the city's turn of production and after its food and trade are
		// counted, and all have new places by the next, so what counts are its
		// shields. False if the city would riot.
		public bool PlaceNewcomer(CityResident newcomer) {
			CountThisTurn(Best(owner.luxuryRate, owner.scienceRate));
			List<CityResident> others = citizens.Where(r => r != newcomer).ToList();
			List<Tile> worked = others.Where(r => r.tileWorked != null && r.tileWorked != Tile.NONE).Select(r => r.tileWorked).ToList();
			int entertainers = others.Count(r => !r.citizenType.IsDefaultCitizen && r.citizenType.Luxuries > 0);
			int specialists = others.Count - worked.Count - entertainers;
			Field[] all = orders[SteadyOrder].fields;
			int f = 0, s = 0, c = 0;
			foreach (Field w in all.Where(w => worked.Contains(w.tile))) {
				(f, s, c) = (f + w.food, s + w.shields, c + w.commerce);
			}
			Field? place = null;
			float best = float.MinValue;
			foreach (Field w in all.Where(w => !worked.Contains(w.tile))) {
				float whole = ThisTurn(f + w.food, s + w.shields, c + w.commerce, worked.Count + 1, entertainers, specialists);
				if (whole == float.MinValue) {
					continue;
				}
				float worth = Math.Min(Built(s + w.shields), shieldsLeft) + .01f * whole;
				if (worth > best) {
					(place, best) = (w, worth);
				}
			}
			if (place == null || !citizens.Contains(newcomer)) {
				return false;
			}
			newcomer.citizenType = gameData.citizenTypes.Find(x => x.IsDefaultCitizen);
			newcomer.tileWorked = place.Value.tile;
			place.Value.tile.personWorkingTile = newcomer;
			return city.RecalculateCitizenMoods(gameData) != City.Mood.Unhappy;
		}
	}
}
