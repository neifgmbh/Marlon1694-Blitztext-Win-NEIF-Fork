using Blitztext.Core.Paste;
using Blitztext.Core.Settings;

namespace Blitztext.Core.Tests;

// NEIF-Anpassung: automatic Enter after a dictation, only in Claude Code.

public class AutoEnterTests
{
    [Theory]
    [InlineData("✳ Claude Code")]
    [InlineData("✻ Fix the build")]
    [InlineData("✽ x")]
    [InlineData("✶ x")]
    [InlineData("✢ x")]
    [InlineData("· x")]
    [InlineData("◐ Working")]
    [InlineData("◓ Working")]
    [InlineData("◑ Working")]
    [InlineData("◒ Working")]
    [InlineData("\u2802 Thinking")]
    [InlineData("\u28FF Thinking")]
    public void RecognisesClaudeCodeStatusTitles(string title)
    {
        Assert.True(AutoEnter.IsClaudeCodeTerminal("windowsterminal.exe", title));
        Assert.True(AutoEnter.IsClaudeCodeTerminal("WindowsTerminal", title));
    }

    [Theory]
    [InlineData("Windows PowerShell")]
    [InlineData("✳Claude Code")]
    [InlineData(" ✳ Claude Code")]
    [InlineData("* Claude Code")]
    [InlineData("C:\\git ✳ x")]
    [InlineData("")]
    [InlineData(null)]
    public void IgnoresOtherTerminalTitles(string? title)
    {
        Assert.False(AutoEnter.IsClaudeCodeTerminal("windowsterminal.exe", title));
    }

    [Theory]
    [InlineData("code.exe")]
    [InlineData("notepad.exe")]
    [InlineData("windowsterminalx.exe")]
    [InlineData("")]
    [InlineData(null)]
    public void OnlyWindowsTerminalCounts(string? processName)
    {
        Assert.False(AutoEnter.IsClaudeCodeTerminal(processName, "✳ Claude Code"));
    }

    [Fact]
    public void PressesEnterWhenThePasteLandedUndisturbed()
    {
        var decision = AutoEnter.AfterPaste(tracked: true, readCount: 1, settledEarly: false, userActedSince: false, sameWindowInFront: true, stillClaudeCode: true);
        Assert.True(decision.PressEnter);
    }

    [Theory]
    [InlineData(false, 1, false, false, true, true)]
    [InlineData(true, 0, false, false, true, true)]
    [InlineData(true, 1, true, false, true, true)]
    [InlineData(true, 1, false, true, true, true)]
    [InlineData(true, 1, false, false, false, true)]
    [InlineData(true, 1, false, false, true, false)]
    public void AnyDoubtMeansNoEnter(bool tracked, int readCount, bool settledEarly, bool userActedSince, bool sameWindowInFront, bool stillClaudeCode)
    {
        var decision = AutoEnter.AfterPaste(tracked, readCount, settledEarly, userActedSince, sameWindowInFront, stillClaudeCode);
        Assert.False(decision.PressEnter);
        Assert.False(string.IsNullOrWhiteSpace(decision.Reason));
    }
}

public class NeifSettingsTests
{
    [Fact]
    public void NewSettingsDefaultOn()
    {
        var settings = new AppSettings();
        Assert.True(settings.CancelGestureEnabled);
        Assert.Equal(1000, settings.CancelGestureMilliseconds);
        Assert.Equal(1000, settings.ValidCancelGestureMilliseconds);
        Assert.True(settings.AutoEnterInClaudeCode);
        Assert.True(settings.StopClaudeSpeakWhileRecording);
    }

    [Fact]
    public void OlderSettingsFilesGetTheDefaults()
    {
        var loaded = SettingsSerializer.Deserialize("""{ "app": { "muteOutputWhileRecording": false } }""");
        Assert.False(loaded.App.MuteOutputWhileRecording);
        Assert.True(loaded.App.CancelGestureEnabled);
        Assert.Equal(1000, loaded.App.CancelGestureMilliseconds);
        Assert.True(loaded.App.AutoEnterInClaudeCode);
        Assert.True(loaded.App.StopClaudeSpeakWhileRecording);
    }

    [Fact]
    public void RoundTripsTheNewSettings()
    {
        var container = new SettingsContainer();
        container.App.CancelGestureEnabled = false;
        container.App.CancelGestureMilliseconds = 1500;
        container.App.AutoEnterInClaudeCode = false;
        container.App.StopClaudeSpeakWhileRecording = false;
        var json = SettingsSerializer.Serialize(container);
        Assert.Contains("\"cancelGestureMilliseconds\": 1500", json);
        Assert.DoesNotContain("validCancelGestureMilliseconds", json);

        var loaded = SettingsSerializer.Deserialize(json).App;
        Assert.False(loaded.CancelGestureEnabled);
        Assert.Equal(1500, loaded.CancelGestureMilliseconds);
        Assert.False(loaded.AutoEnterInClaudeCode);
        Assert.False(loaded.StopClaudeSpeakWhileRecording);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(199)]
    [InlineData(10001)]
    public void OutOfRangeDurationIsNotUsed(int milliseconds)
    {
        Assert.Null(new AppSettings { CancelGestureMilliseconds = milliseconds }.ValidCancelGestureMilliseconds);
    }
}
