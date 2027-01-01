using System;
using System.Collections.Generic;
using System.Threading.Tasks;
using C7GameData;
using Serilog;

namespace C7Engine.AI {
	// What the AIs say to humans of their own accord: offers, demands for
	// tribute, and demands to leave their land.
	//
	// At one computer the game waits for the answer, as in Civ3. On a network
	// that held up everyone else while one player read an offer, so there the
	// talk waits instead: the AI plays on, and the human hears it as their
	// next turn begins, when nobody waits for them but for the turn itself
	// (owner's ruling, 2027-01-01). One at a time, and only those that still
	// stand by then. What they haven't heard or answered by the end of that
	// turn is dropped, with no harm to either side. Talks aren't saved.
	public static class HumanTalks {
		private static readonly ILogger log = Log.ForContext(typeof(HumanTalks));

		private sealed class Talk {
			public Player ai;
			public Player human;
			public Func<MessageToUI> question;
			public Func<bool> stands;
			public Action<bool?> closed;
			public (TradeOffer gives, TradeOffer wants)? offer;
			public bool? answer;
		}

		// The talks each human has yet to hear, and the one they're hearing.
		private static readonly Dictionary<ID, Queue<Talk>> waiting = new();
		private static readonly Dictionary<ID, Talk> open = new();

		// Whether talks wait for the human's turn, rather than the game for
		// the human.
		private static bool Wait => !EngineStorage.uiFollowsActivePlayer;

		internal static void Reset() {
			waiting.Clear();
			open.Clear();
		}

		// Offers a human a deal, in which the AI gives weGive for weWant. If
		// it stands by it, the human can have it as it is, whatever the AI
		// thinks of it by its usual reckoning.
		internal static Task Offer(GameData gameData, Player ai, Player human, TradeOffer weGive, TradeOffer weWant,
				string greeting = null, bool standsByIt = false) {
			(TradeOffer, TradeOffer)? offer = standsByIt || Wait ? (weGive.Copy(), weWant.Copy()) : null;
			return Ask(ai, human,
				() => new MsgShowTradeOffer(ai, human, weWant, weGive, greeting),
				() => TradeOffer.ProblemWithDeal(gameData, ai, human, weGive, weWant) == null,
				_ => { }, offer);
		}

		// Asks the human, and hands on their answer: true or false to a
		// demand, or null if they closed the screen without one. The question
		// is put together when it's asked, if it still stands then.
		internal static async Task Ask(Player ai, Player human, Func<MessageToUI> question, Func<bool> stands, Action<bool?> closed,
				(TradeOffer, TradeOffer)? offer = null) {
			Talk talk = new() { ai = ai, human = human, question = question, stands = stands, closed = closed, offer = offer };
			if (Wait) {
				if (!waiting.TryGetValue(human.id, out Queue<Talk> talks)) {
					waiting[human.id] = talks = new();
				}
				talks.Enqueue(talk);
				return;
			}
			// The human answering takes the UI. In a hotseat game they may not
			// be the player at the screen.
			EngineStorage.uiControllerID = human.id;
			EngineStorage.diplomacyPlayerID = human.id;
			EngineStorage.diplomacyAIPlayerID = ai.id;
			open[human.id] = talk;
			question().send();
			await EngineStorage.WaitForDiplomacyCompleted(human.id);
			EngineStorage.diplomacyPlayerID = null;
			EngineStorage.diplomacyAIPlayerID = null;
			open.Remove(human.id);
			closed(talk.answer);
		}

		// The human's turn has begun: they hear what the AIs had to say.
		internal static void OnTurnStarted(Player human) {
			if (Wait && human.isHuman) {
				open.Remove(human.id);
				OpenNext(human);
			}
		}

		private static void OpenNext(Player human) {
			while (waiting.TryGetValue(human.id, out Queue<Talk> talks) && talks.TryDequeue(out Talk talk)) {
				if (!talk.human.isHuman || talk.human.defeated || talk.ai.isHuman || talk.ai.defeated
						|| !EngineStorage.IsPlayerReachable(human.id) || !talk.stands()) {
					log.Information("What {Ai} had to say to {Human} no longer stands", talk.ai, human);
					continue;
				}
				open[human.id] = talk;
				talk.question().send();
				return;
			}
		}

		// The human answers the demand they're hearing. On a network they say
		// whose, as it may be one of an earlier turn's.
		internal static void Answer(ID human, ID ai, bool answer) {
			if (Hearing(human, ai) is Talk talk) {
				talk.answer = answer;
			}
		}

		// Whether the human is being asked something by the AI.
		internal static bool IsHearing(ID human, ID ai) => Hearing(human, ai) != null;

		private static Talk Hearing(ID human, ID ai) {
			return human != null && open.TryGetValue(human, out Talk talk) && (!Wait || talk.ai.id == ai) ? talk : null;
		}

		// The human has closed the screen an AI's talk opened. Where the game
		// waits for them, Ask goes on by itself.
		internal static void OnClosed(Player human, ID ai) {
			if (!Wait || Hearing(human?.id, ai) is not Talk talk) {
				return;
			}
			open.Remove(human.id);
			if (!talk.ai.defeated && talk.stands()) {
				talk.closed(talk.answer);
			}
			OpenNext(human);
		}

		// Forgets what the AIs had to say to the human: their turn is over,
		// or they've left.
		internal static void Drop(ID human) {
			if (Wait && human != null) {
				waiting.Remove(human);
				open.Remove(human);
			}
		}

		// Whether the AI stands by this deal, as the one it offers the human.
		internal static bool StandsBy(Player ai, Player human, TradeOffer aiGives, TradeOffer aiWants) {
			return open.TryGetValue(human.id, out Talk talk) && talk.ai == ai
				&& talk.offer is (TradeOffer, TradeOffer) offer && TradeOffer.SameDeal(offer, (aiGives, aiWants));
		}
	}
}
