using C7Engine;
using C7Engine.AI;
using C7GameData;
using Godot;
using System;
using System.Collections.Generic;
using ConvertCiv3Media;

public partial class TalkScreen : TextureRect {
	private ID humanPlayerId;
	private ID opponentPlayerId;

	// The things we can say, which go once the AI has answered a demand.
	private readonly List<Button> choices = new();

	private DiplomacyTextBox textBox;

	Theme fontTheme = new();
	FontFile font;

	public TalkScreen(ID humanPlayer, ID opponentPlayer) {
		this.humanPlayerId = humanPlayer;
		this.opponentPlayerId = opponentPlayer;
	}

	public override void _Ready() {
		this.CreateUI();
	}

	private void CreateUI() {
		// Load the font we'll use, at a fixed size that doesn't affect other
		// code using the same font.
		font = FixedSizeFonts.Get("res://Fonts/NotoSans-Regular.ttf", 14);
		fontTheme.DefaultFont = font;

		this.Texture = TextureLoader.Load("diplomacy.offer");

		string leaderName = "";
		EngineStorage.ReadGameData((GameData gD) => {
			Player opponentPlayer = gD.players.Find(x => x.id == opponentPlayerId);
			GetParent<Diplomacy>().AddLeaderHeadAndLabel(this, gD, opponentPlayer, gD.GetPlayer(humanPlayerId), fontTheme);
			leaderName = opponentPlayer.civilization.leader;
		});

		textBox = new();
		AddChild(textBox);

		Button proposeDeal = textBox.AddAnswer("We would like to propose a deal...", () => {
			GetParent<Diplomacy>().ShowDealScreenForPlayer(humanPlayerId, opponentPlayerId);
		});
		choices.Add(proposeDeal);

		// As in Civ3, an AI with units in our territory can be told to take
		// them out or face war, in Civ3's words (diplomacy.txt,
		// #USERBORDERWAR).
		EngineStorage.ReadGameData((GameData gD) => {
			Player human = gD.GetPlayer(humanPlayerId);
			Player opponent = gD.GetPlayer(opponentPlayerId);
			if (!opponent.isHuman && TerritoryDemands.UnitsToWithdraw(human, opponent, gD).Count > 0) {
				Button demandWithdrawal = textBox.AddAnswer("Remove your forces from our territory or declare WAR!", () => { new MsgDemandWithdrawal(opponent).send(); });
				choices.Add(demandWithdrawal);
			}
		});

		EngineStorage.ReadGameData((GameData gD) => {
			if (!gD.AreInLockedPeace(gD.GetPlayer(humanPlayerId), gD.GetPlayer(opponentPlayerId))) {
				Button declareWar = textBox.AddAnswer("That's it! Prepare for WAR!", DeclareWar);
				choices.Add(declareWar);
			} else {
				Button tradeWorldMaps = textBox.AddAnswer("Care to trade World Maps?", TradeWorldMaps);
				choices.Add(tradeWorldMaps);
			}
		});

		textBox.AddAnswer($"That's it. Goodbye, {leaderName}", () => { GetParent<Diplomacy>().Hide(); });
	}

	public bool IsFor(ID opponent) => opponent == opponentPlayerId;

	// The AI answers our demand that it leave our territory. Having
	// answered, it has nothing more to say, so all that's left is goodbye.
	public void OnWithdrawalDemandResult(ID opponent, bool withdrew) {
		if (opponent != opponentPlayerId) {
			return;
		}
		foreach (Button choice in choices) {
			textBox.RemoveChild(choice);
			choice.QueueFree();
		}
		choices.Clear();

		string adjective = "";
		EngineStorage.ReadGameData((GameData gD) => {
			adjective = gD.GetPlayer(opponentPlayerId).civilization.adjective;
		});
		textBox.Say(withdrew
			// Civ3's #AIWILLRETURNHOME.
			? "We will withdraw immediately. My apologies."
			: $"You dare threaten us? The {adjective} forces go where they please. Prepare for war!");
	}

	private void DeclareWar() {
		Diplomacy diplomacy = GetParent<Diplomacy>();
		EngineStorage.ReadGameData((GameData gD) => {
			Player opponentPlayer = gD.players.Find(x => x.id == opponentPlayerId);
			diplomacy.ShowScreenPopup(new WarConfirmation(opponentPlayer,
				() => {
					// The talk screen may have been replaced while the
					// popup was up.
					if (!IsInstanceValid(this) || !IsInsideTree()) {
						return;
					}
					new MsgDeclareWar(opponentPlayer).send();
					diplomacy.Hide();
				}));
		});
	}

	private void TradeWorldMaps() {
		var weGive = new TradeOffer();
		var theyGive = new TradeOffer();
		// TODO: make maps tradeable, and (pre)add them to this deal/ call the method that adds them
		GetParent<Diplomacy>().ShowDealScreenForPlayer(humanPlayerId, opponentPlayerId, weGive, theyGive);
	}
}
