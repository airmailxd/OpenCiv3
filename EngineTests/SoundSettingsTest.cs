using System;
using System.IO;
using C7Engine;
using IniParser.Model;
using Xunit;

namespace EngineTests;

// The sound settings are the player's, whatever version of the game they
// play (see SoundSettings).
public class SoundSettingsTest : IDisposable {
	private readonly string folder = Path.Combine(Path.GetTempPath(), "c3-sound-" + Guid.NewGuid().ToString("N"));
	private readonly string folderBefore = SoundSettings.Folder;
	private readonly IniData settingsBefore = C7Settings.settings;

	public SoundSettingsTest() {
		SoundSettings.Folder = folder;
		C7Settings.settings = new IniData();
	}

	public void Dispose() {
		SoundSettings.Folder = folderBefore;
		C7Settings.settings = settingsBefore;
		if (Directory.Exists(folder)) {
			Directory.Delete(folder, true);
		}
	}

	// Another version, unpacked elsewhere: a new C7.ini, the same player.
	private void StartAnotherVersion() {
		C7Settings.settings = new IniData();
		SoundSettings.Folder = folder;
	}

	[Fact]
	public void VolumesStartAt30AndNothingIsWrittenUntilOneIsSet() {
		Assert.Equal(30, SoundSettings.GetVolume("musicVolume"));
		Assert.False(Directory.Exists(folder));
	}

	[Theory]
	[InlineData(0)]
	[InlineData(30)]
	[InlineData(65)]
	[InlineData(100)]
	public void AVolumeSetIsRememberedByTheNextVersion(int volume) {
		SoundSettings.SetVolume("musicVolume", volume);
		StartAnotherVersion();
		Assert.Equal(volume, SoundSettings.GetVolume("musicVolume"));
		Assert.Equal(30, SoundSettings.GetVolume("sfxAudioVolume"));
	}

	[Theory]
	[InlineData("100", 30)]
	[InlineData("30", 30)]
	[InlineData("loud", 30)]
	[InlineData("55", 55)]
	[InlineData("0", 0)]
	public void AVolumeInC7IniIsTakenOverUnlessTheGameWroteItItself(string old, int expected) {
		C7Settings.settings["audio"]["musicVolume"] = old;
		Assert.Equal(expected, SoundSettings.GetVolume("musicVolume"));
		StartAnotherVersion();
		Assert.Equal(expected, SoundSettings.GetVolume("musicVolume"));
	}

	[Fact]
	public void SoundsTurnedOffStayOff() {
		Assert.True(SoundSettings.IsOn("MusicOn", "preferences", true));
		SoundSettings.SetOn("MusicOn", false);
		C7Settings.settings["preferences"]["SoundFxOn"] = "false";
		Assert.False(SoundSettings.IsOn("SoundFxOn", "preferences", true));
		StartAnotherVersion();
		Assert.False(SoundSettings.IsOn("MusicOn", "preferences", true));
		Assert.False(SoundSettings.IsOn("SoundFxOn", "preferences", true));
		Assert.True(SoundSettings.IsOn("AllSoundsOn", "preferences", true));
	}

	[Fact]
	public void ADamagedFileGivesTheDefaultsAndCanBeSetAgain() {
		Directory.CreateDirectory(folder);
		File.WriteAllText(Path.Combine(folder, "sound.ini"), "[audio\n%%%");
		StartAnotherVersion();
		Assert.Equal(30, SoundSettings.GetVolume("musicVolume"));
		SoundSettings.SetVolume("musicVolume", 45);
		StartAnotherVersion();
		Assert.Equal(45, SoundSettings.GetVolume("musicVolume"));
	}
}
