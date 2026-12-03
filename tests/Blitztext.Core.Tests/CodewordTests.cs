using Blitztext.Core.Codeword;
using Blitztext.Core.Settings;

namespace Blitztext.Core.Tests;

// NEIF-Anpassung: codeword mode.
public class CodewordParserTests
{
    [Theory]
    [InlineData("Computer Fau Sieben.", "V7")]
    [InlineData("Computer, V7, bitte", "V7")]
    [InlineData("Computer V 7", "V7")]
    [InlineData("Computer Vau sieben", "V7")]
    [InlineData("Computer V sieben.", "V7")]
    [InlineData("computer frau sieben", "V7")]
    [InlineData("Computer E Eins.", "E1")]
    [InlineData("Computer E eins.", "E1")]
    [InlineData("Computer Be Zwei", "B2")]
    [InlineData("Computer Zett neun", "Z9")]
    [InlineData("Computer Z neun.", "Z9")]
    [InlineData("Computer Jott zwo", "J2")]
    [InlineData("Computer Ypsilon 3", "Y3")]
    [InlineData("Computer Ix 12", "X12")]
    [InlineData("Komputer Ka acht", "K8")]
    public void ReadsCodewordAndSessionName(string text, string session)
    {
        var trigger = CodewordParser.ParseTrigger(text);
        Assert.NotNull(trigger);
        Assert.Equal(session, trigger.Session);
    }

    [Fact]
    public void TheRestOfTheSegmentIsAlreadyDictation()
    {
        var trigger = CodewordParser.ParseTrigger("Computer Fau Sieben, bitte prüfe den Build.");
        Assert.Equal("V7", trigger!.Session);
        Assert.Equal("bitte prüfe den Build.", trigger.Remainder);
        Assert.Equal("", CodewordParser.ParseTrigger("Computer V7.")!.Remainder);
    }

    [Theory]
    [InlineData("Der Computer ist kaputt.")]
    [InlineData("Computerfassaden bauen bitte")]
    [InlineData("")]
    [InlineData(null)]
    public void WithoutTheCodewordFirstThereIsNoTrigger(string? text)
    {
        Assert.Null(CodewordParser.ParseTrigger(text));
        Assert.False(CodewordParser.StartsWithCodeword(text));
    }

    [Theory]
    [InlineData("Computer, es ist kalt.", "es ist")]
    [InlineData("Computer!", "")]
    [InlineData("Computer Fau", "Fau")]
    public void TheCodewordWithoutASessionNameIsReportedWithWhatWasHeard(string text, string spoken)
    {
        var trigger = CodewordParser.ParseTrigger(text);
        Assert.NotNull(trigger);
        Assert.Null(trigger.Session);
        Assert.Equal(spoken, trigger.SpokenName);
    }

    [Theory]
    [InlineData("Bitte prüfe das. Over.", ClosingWord.Send, "Bitte prüfe das.")]
    [InlineData("Bitte prüfe das, over", ClosingWord.Send, "Bitte prüfe das")]
    [InlineData("Over.", ClosingWord.Send, "")]
    [InlineData("Ova.", ClosingWord.Send, "")]
    [InlineData("Das war nichts. Abbrechen!", ClosingWord.Cancel, "Das war nichts.")]
    [InlineData("Abbruch", ClosingWord.Cancel, "")]
    [InlineData("cancel.", ClosingWord.Cancel, "")]
    [InlineData("Game over ist vorbei.", ClosingWord.None, "Game over ist vorbei.")]
    [InlineData("Overall gut", ClosingWord.None, "Overall gut")]
    public void TheClosingWordCountsOnlyAsTheLastWord(string text, ClosingWord word, string before)
    {
        var (found, rest) = CodewordParser.SplitClosingWord(text);
        Assert.Equal(word, found);
        Assert.Equal(before, rest);
    }

    [Theory]
    [InlineData("Over.", ClosingWord.Send)]
    [InlineData(" abbrechen ", ClosingWord.Cancel)]
    [InlineData("Also over.", ClosingWord.None)]
    [InlineData("", ClosingWord.None)]
    public void OnlyClosingWordMeansNothingElse(string text, ClosingWord word) =>
        Assert.Equal(word, CodewordParser.OnlyClosingWord(text));

    [Theory]
    [InlineData("Fau Sieben", "V7")]
    [InlineData("V7", "V7")]
    [InlineData("v 7", "V7")]
    [InlineData("Eff vier", "F4")]
    [InlineData("Ell null", "L0")]
    [InlineData("Fau Sieben Acht", null)]
    [InlineData("Hallo", null)]
    public void NormalizesSpokenSessionNames(string spoken, string? session) =>
        Assert.Equal(session, CodewordParser.NormalizeSessionName(spoken));
}

public class VoiceMatchTests
{
    [Fact]
    public void CosineOfEqualDirectionsIsOneAndOfOppositeIsMinusOne()
    {
        Assert.Equal(1, VoiceMatch.Cosine([1, 2, 3], [2, 4, 6]), 6);
        Assert.Equal(-1, VoiceMatch.Cosine([1, 0], [-3, 0]), 6);
        Assert.Equal(0, VoiceMatch.Cosine([1, 0], [0, 5]), 6);
        Assert.Equal(0, VoiceMatch.Cosine([0, 0], [1, 1]), 6);
        Assert.Throws<ArgumentException>(() => VoiceMatch.Cosine([1, 2], [1, 2, 3]));
    }

    [Fact]
    public void ShortSegmentsGetALowerBar()
    {
        const double threshold = 0.45;
        Assert.True(VoiceMatch.IsOwnVoice(0.46, 2.0, threshold));
        Assert.False(VoiceMatch.IsOwnVoice(0.44, 2.0, threshold));
        Assert.True(VoiceMatch.IsOwnVoice(0.36, 0.8, threshold));
        Assert.False(VoiceMatch.IsOwnVoice(0.34, 0.8, threshold));
        Assert.Equal(threshold, VoiceMatch.RequiredSimilarity(threshold, VoiceMatch.ShortSegmentSeconds));
    }

    [Fact]
    public void WhileRecordingTheBarIsLower()
    {
        const double threshold = 0.45;
        Assert.Equal(0.35, VoiceMatch.RequiredWhileRecording(threshold, 2.0), 6);
        Assert.Equal(0.25, VoiceMatch.RequiredWhileRecording(threshold, 0.8), 6);
        // The live test's sentence (2.6 s, 0.33) stays out, a sentence at 0.36 counts.
        Assert.Equal(RecordingSegmentUse.Drop, VoiceMatch.ForRecording(0.33, 2.6, threshold, "Und das noch dazu."));
        Assert.Equal(RecordingSegmentUse.Whole, VoiceMatch.ForRecording(0.36, 2.6, threshold, "Und das noch dazu."));
    }

    [Theory]
    // From the first live test: "Over" alone, 0.9 s at 0.23, and a sentence ending in "over", 2.6 s at 0.33.
    [InlineData(0.23, 0.9, "Over.", RecordingSegmentUse.ClosingWordOnly)]
    [InlineData(0.26, 0.9, "Over.", RecordingSegmentUse.Whole)]
    [InlineData(0.33, 2.6, "Das war es, over.", RecordingSegmentUse.ClosingWordOnly)]
    [InlineData(0.33, 2.6, "Das war es.", RecordingSegmentUse.Drop)]
    [InlineData(0.15, 1.5, "Bitte abbrechen", RecordingSegmentUse.ClosingWordOnly)]
    [InlineData(0.05, 0.9, "Over.", RecordingSegmentUse.Drop)]
    [InlineData(0.50, 2.0, "Over.", RecordingSegmentUse.Whole)]
    public void WhileRecordingAClosingWordCountsEvenWhenTheVoiceIsUnsure(double similarity, double seconds, string text, RecordingSegmentUse use)
    {
        Assert.Equal(use, VoiceMatch.ForRecording(similarity, seconds, VoiceMatch.DefaultThreshold, text));
        Assert.True(VoiceMatch.NeedsRecognitionWhileRecording(similarity) || use == RecordingSegmentUse.Drop);
    }
    [Theory]
    [InlineData(0.45, 0.45)]
    [InlineData(0.6, 0.6)]
    [InlineData(0.05, VoiceMatch.DefaultThreshold)]
    [InlineData(1.5, VoiceMatch.DefaultThreshold)]
    [InlineData(double.NaN, VoiceMatch.DefaultThreshold)]
    public void UnusableThresholdsFallBackToTheDefault(double configured, double used) =>
        Assert.Equal(used, VoiceMatch.ValidThreshold(configured));
}

public class CodewordStateMachineTests
{
    private static readonly string[] Running = ["V7", "E1"];

    private static CodewordStateMachine Recording(string trigger = "Computer Fau Sieben.")
    {
        var machine = new CodewordStateMachine();
        Assert.IsType<CodewordAction.Started>(machine.OnIdleSegment(1, 2, trigger, Running, null));
        return machine;
    }

    [Fact]
    public void IdleSegmentsWithoutCodewordChangeNothing()
    {
        var machine = new CodewordStateMachine();
        Assert.IsType<CodewordAction.NoCodeword>(machine.OnIdleSegment(0, 2, "Ich gehe jetzt essen.", Running, null));
        Assert.Equal(CodewordPhase.Idle, machine.Phase);
    }

    [Fact]
    public void WithoutAFittingNameAndWithoutActivatedTargetNothingStarts()
    {
        var machine = new CodewordStateMachine();
        Assert.IsType<CodewordAction.NoTarget>(machine.OnIdleSegment(0, 2, "Computer Zett Neun", Running, null));
        Assert.IsType<CodewordAction.NoTarget>(machine.OnIdleSegment(0, 2, "Computer, es ist kalt", Running, null));
        Assert.Equal(CodewordPhase.Idle, machine.Phase);
    }

    [Fact]
    public void WithoutANameTheWholeRestGoesToTheActivatedTarget()
    {
        var machine = new CodewordStateMachine();
        var started = Assert.IsType<CodewordAction.Started>(machine.OnIdleSegment(0, 2, "Computer, es ist kalt. Over.", Running, "E1"));
        Assert.Equal(("E1", CodewordTargetReason.ActiveTarget), (started.Session, started.Reason));
        Assert.Equal(new CodewordAction.Send("E1", "es ist kalt."), machine.OnTick(3, false));
    }

    [Fact]
    public void PausesNeverSendOnlyOverWithSilenceAfterIt()
    {
        var machine = Recording();
        Assert.Equal("V7", machine.Session);
        Assert.IsType<CodewordAction.SegmentTaken>(machine.OnRecordingSegment(3, 6, true, "Bitte prüfe den Build."));
        // A long pause without closing word: nothing happens.
        Assert.Equal(CodewordAction.None, machine.OnTick(60, speechOngoing: false));
        Assert.IsType<CodewordAction.SegmentDropped>(machine.OnRecordingSegment(61, 64, false, null));
        Assert.Equal(new CodewordAction.SegmentTaken(ClosingWord.Send), machine.OnRecordingSegment(65, 68, true, "Und dann den Test. Over."));
        Assert.Equal(CodewordAction.None, machine.OnTick(68.9, speechOngoing: false));
        Assert.Equal(new CodewordAction.Send("V7", "Bitte prüfe den Build. Und dann den Test."), machine.OnTick(69.0, speechOngoing: false));
        Assert.Equal(CodewordPhase.Idle, machine.Phase);
        Assert.Null(machine.Session);
    }

    [Fact]
    public void SpeechAfterTheClosingWordWaitsAndAnOwnSegmentDecidesAnew()
    {
        var machine = Recording();
        machine.OnRecordingSegment(3, 5, true, "Das Spiel ist over");
        // Speech goes on within the second: no decision yet.
        Assert.Equal(CodewordAction.None, machine.OnTick(6.5, speechOngoing: true));
        machine.OnRecordingSegment(5.6, 8, true, "und dann weiter.");
        Assert.Equal(ClosingWord.None, machine.PendingClosingWord);
        Assert.Equal(CodewordAction.None, machine.OnTick(20, speechOngoing: false));
        machine.OnRecordingSegment(21, 21.6, true, "Over.");
        // The earlier "over" stays in the text; only the last one is the closing word.
        Assert.Equal(new CodewordAction.Send("V7", "Das Spiel ist over und dann weiter."), machine.OnTick(23, false));
    }

    [Fact]
    public void AnotherVoiceAfterTheClosingWordDoesNotTakeItBack()
    {
        var machine = Recording();
        machine.OnRecordingSegment(3, 5, true, "Mach das. Over.");
        Assert.IsType<CodewordAction.SegmentDropped>(machine.OnRecordingSegment(5.3, 5.9, false, null));
        Assert.Equal(new CodewordAction.Send("V7", "Mach das."), machine.OnTick(6.2, false));
    }

    [Fact]
    public void TheTriggerSegmentMayHoldTheWholeDictation()
    {
        var machine = new CodewordStateMachine();
        Assert.IsType<CodewordAction.Started>(machine.OnIdleSegment(1, 5, "Computer V7, schreib die Tests. Over.", Running, null));
        Assert.Equal(ClosingWord.Send, machine.PendingClosingWord);
        Assert.Equal(new CodewordAction.Send("V7", "schreib die Tests."), machine.OnTick(6, false));
    }

    [Fact]
    public void CancelWordThrowsTheRecordingAway()
    {
        var machine = Recording("Computer E Eins");
        machine.OnRecordingSegment(3, 5, true, "Mach das.");
        machine.OnRecordingSegment(6, 6.6, true, "Abbrechen.");
        Assert.Equal(new CodewordAction.Cancelled("E1", CodewordCancelReason.ClosingWord), machine.OnTick(7.6, false));
        Assert.Equal(CodewordPhase.Idle, machine.Phase);
    }

    [Fact]
    public void OverWithoutDictationSendsNothing()
    {
        var machine = Recording();
        machine.OnRecordingSegment(3, 3.5, true, "Over.");
        Assert.Equal(new CodewordAction.Cancelled("V7", CodewordCancelReason.Empty), machine.OnTick(5, false));
    }

    [Fact]
    public void TwoMinutesWithoutOwnSpeechThrowTheRecordingAway()
    {
        var machine = Recording();
        machine.OnRecordingSegment(3, 6, true, "Erster Teil.");
        // Other voices do not keep it alive.
        machine.OnRecordingSegment(50, 60, false, null);
        Assert.Equal(CodewordAction.None, machine.OnTick(125.9, true));
        Assert.Equal(new CodewordAction.Cancelled("V7", CodewordCancelReason.Timeout), machine.OnTick(126, true));
    }

    [Fact]
    public void AbortEndsARecordingAndDoesNothingWhileIdle()
    {
        var machine = new CodewordStateMachine();
        Assert.Equal(CodewordAction.None, machine.Abort());
        machine.OnIdleSegment(1, 2, "Computer V7", Running, null);
        Assert.Equal(new CodewordAction.Cancelled("V7", CodewordCancelReason.Aborted), machine.Abort());
        Assert.Equal(CodewordPhase.Idle, machine.Phase);
    }

    [Fact]
    public void WrongCallsForThePhaseThrow()
    {
        var machine = new CodewordStateMachine();
        Assert.Throws<InvalidOperationException>(() => machine.OnRecordingSegment(0, 1, true, "x"));
        machine.OnIdleSegment(1, 2, "Computer V7", Running, null);
        Assert.Throws<InvalidOperationException>(() => machine.OnIdleSegment(3, 4, "Computer E1", Running, null));
    }

    [Fact]
    public void TheJointTranscriptWinsWhenItHasCodewordAndOver()
    {
        Assert.Equal(("Bitte prüfe, ob der Build durchläuft und schreib mir.", true),
            CodewordStateMachine.ChooseText("V7", "Computer V sieben, bitte prüfe, ob der Build durchläuft und schreib mir. Over.", "Bitte prüfe. Ob der Build durchläuft und schreib mir."));
        // Another session, no "Over" or nothing at all: the segment text stays.
        Assert.Equal(("Segmente.", false), CodewordStateMachine.ChooseText("V7", "Computer E1, etwas. Over.", "Segmente."));
        Assert.Equal(("Segmente.", false), CodewordStateMachine.ChooseText("V7", "Computer V7, etwas ohne Ende", "Segmente."));
        Assert.Equal(("Segmente.", false), CodewordStateMachine.ChooseText("V7", null, "Segmente."));
        Assert.Equal(("Segmente.", false), CodewordStateMachine.ChooseText("V7", "Computer V7. Over.", "Segmente."));
        Assert.Equal(("Klein geschrieben.", false), CodewordStateMachine.ChooseText("V7", "", "klein geschrieben."));
        // Without a name (activated target), the whole rest after "Computer".
        Assert.Equal(("Mach die Tests fertig.", true), CodewordStateMachine.ChooseText("E1", "Computer, mach die Tests fertig. Over.", "Mach die Tests. Fertig."));
        // A name misheard in one of both: the starts differ, the segments win.
        Assert.Equal(("Mach weiter.", false), CodewordStateMachine.ChooseText("V7", "Computer Pfeil sieben, mach weiter. Over.", "Mach weiter."));
    }

    [Fact]
    public void AnOverFromAnUnsureSegmentIsNotInTheJointTranscript()
    {
        Assert.Equal(("Bitte prüfe den Build.", true),
            CodewordStateMachine.ChooseText("V7", "Computer V7, bitte prüfe den Build.", "Bitte prüfe. Den Build.", jointHasClosingWord: false));
        Assert.Equal(("Segmente.", false),
            CodewordStateMachine.ChooseText("V7", "Computer V7, bitte. Over.", "Segmente.", jointHasClosingWord: false));
    }

    [Fact]
    public void TimingsCanBeChanged()
    {
        var machine = new CodewordStateMachine(new CodewordTimings { ClosingSilenceSeconds = 2, SilenceTimeoutSeconds = 10 });
        machine.OnIdleSegment(0, 1, "Computer V7", Running, null);
        machine.OnRecordingSegment(2, 3, true, "Text over");
        Assert.Equal(CodewordAction.None, machine.OnTick(4.5, false));
        Assert.IsType<CodewordAction.Send>(machine.OnTick(5, false));
    }
}

public class CodewordSettingsTests
{
    [Fact]
    public void TheModeIsOffByDefaultAndItsSettingsSurviveSaving()
    {
        var settings = new AppSettings();
        Assert.False(settings.CodewordModeEnabled);
        Assert.False(settings.CodewordDryRun);
        Assert.Equal(VoiceMatch.DefaultThreshold, settings.CodewordVoiceThreshold);
        Assert.Equal("", settings.CodewordInjectToolPath);

        settings.CodewordModeEnabled = true;
        settings.CodewordVoiceThreshold = 0.55;
        settings.CodewordInjectToolPath = @"%USERPROFILE%\tools\claude-inject.exe";
        settings.CodewordDryRun = true;
        var copy = settings.Clone();
        Assert.True(copy.CodewordModeEnabled);
        Assert.Equal(0.55, copy.CodewordVoiceThreshold);
        Assert.Equal(@"%USERPROFILE%\tools\claude-inject.exe", copy.CodewordInjectToolPath);
        Assert.True(copy.CodewordDryRun);
    }
}
public class CodewordTargetTests
{
    [Theory]
    // Exactly what the recognizer wrote for "Computer Fau Sieben" in the first live test.
    [InlineData("Computer versieben.")]
    [InlineData("Computer vier sieben.")]
    [InlineData("Computer, vier sieben, bitte")]
    [InlineData("Computer ver7en")]
    [InlineData("Computer Fau Sieben.")]
    [InlineData("Computer Frau sieben")]
    [InlineData("Computer V sieben")]
    [InlineData("Computer V7.")]
    [InlineData("Computer Vau 7")]
    public void MisheardNamesFindTheRunningSession(string text)
    {
        foreach (var running in new[] { new[] { "V7" }, ["V7", "E1"], ["E7", "V7", "B1"], ["V7", "B7", "E7"] })
        {
            var target = CodewordParser.ChooseTarget(text, running, activeTarget: null);
            Assert.NotNull(target);
            Assert.Equal("V7", target.Session);
            Assert.Equal(CodewordTargetReason.Name, target.Reason);
        }
    }

    [Fact]
    public void TheNameIsTakenOutOfTheText()
    {
        Assert.Equal("bitte prüfe den Build.", CodewordParser.ChooseTarget("Computer vier sieben, bitte prüfe den Build.", ["V7"], null)!.Text);
        Assert.Equal("bitte", CodewordParser.ChooseTarget("Computer ver7en bitte", ["V7"], null)!.Text);
        Assert.Equal("", CodewordParser.ChooseTarget("Computer versieben.", ["V7"], null)!.Text);
    }

    [Fact]
    public void TheNumberMustFit()
    {
        // "Sieben" is no "Eins": without an activated target nothing is chosen.
        Assert.Null(CodewordParser.ChooseTarget("Computer Fau Sieben", ["V1", "E1"], null)!.Session);
        // With one, the whole rest is dictation for it.
        var target = CodewordParser.ChooseTarget("Computer Fau Sieben, mach weiter", ["V1", "E1"], "E1")!;
        Assert.Equal(("E1", CodewordTargetReason.ActiveTarget, "Fau Sieben, mach weiter"), (target.Session, target.Reason, target.Text));
    }

    [Fact]
    public void ALetterThatFitsSeveralSessionsAboutEquallyIsNoName()
    {
        var target = CodewordParser.ChooseTarget("Computer ver sieben", ["V7", "W7"], null)!;
        Assert.Null(target.Session);
        Assert.Contains("several", target.Detail);
        Assert.Equal("V7", CodewordParser.ChooseTarget("Computer Fau sieben", ["V7", "W7"], null)!.Session);
    }

    [Theory]
    [InlineData("Computer, mach sieben Tests.")]
    [InlineData("Computer, bitte zwei Beispiele.")]
    [InlineData("Computer sieben Beispiele")]
    [InlineData("Computer, wie geht es dir?")]
    public void OrdinaryWordsAreNoName(string text)
    {
        var target = CodewordParser.ChooseTarget(text, ["V7", "B2"], "V7")!;
        Assert.Equal(CodewordTargetReason.ActiveTarget, target.Reason);
        Assert.Equal(text[(text.IndexOf(' ') + 1)..].TrimStart(), target.Text);
    }

    [Fact]
    public void TheActivatedTargetIsOnlyTheFallback()
    {
        var named = CodewordParser.ChooseTarget("Computer E Eins, los", ["V7", "E1"], "V7")!;
        Assert.Equal(("E1", CodewordTargetReason.Name, "los"), (named.Session, named.Reason, named.Text));
        Assert.Null(CodewordParser.ChooseTarget("Kein Codewort", ["V7"], "V7"));
        var none = CodewordParser.ChooseTarget("Computer, los", ["V7", "E1"], null)!;
        Assert.Null(none.Session);
        Assert.Contains("no target session activated", none.Detail);
    }

    [Theory]
    [InlineData("fau", "3")]
    [InlineData("vier", "37")]
    [InlineData("Müller", "657")]
    [InlineData("Breschnew", "17863")]
    [InlineData("Wikipedia", "3412")]
    public void ColognePhoneticsCodes(string word, string code) => Assert.Equal(code, ColognePhonetics.Encode(word));
}
public class CodewordRecognitionTests
{
    [Theory]
    [InlineData("Computer Fau Sieben")]
    [InlineData("Kompjuter, Fau Sieben")]
    [InlineData("Komputer Fau Sieben.")]
    [InlineData("Computa Fau Sieben")]
    [InlineData("Kompjuta, Fau sieben")]
    [InlineData("Computer, Fau Sieben!")]
    [InlineData("Computerfau Sieben")]
    [InlineData("Computerfausieben")]
    [InlineData("Komputerv7, los")]
    [InlineData("Äh, Computer Fau Sieben")]
    [InlineData("Okay Kompjuter Fau Sieben")]
    [InlineData("computers fau sieben")]
    public void TheCodewordIsHeardLoosely(string text)
    {
        Assert.True(CodewordParser.StartsWithCodeword(text));
        Assert.Equal("V7", CodewordParser.ChooseTarget(text, ["V7", "E1"], null)!.Session);
    }

    [Theory]
    [InlineData("Kommt er heute noch?")]
    [InlineData("Komponente fehlt noch.")]
    [InlineData("Kompost gehört in die braune Tonne.")]
    [InlineData("Kommentar dazu: passt.")]
    [InlineData("Kompetenz ist gefragt.")]
    [InlineData("Computerspiele sind toll.")]
    [InlineData("Computerfassaden bauen bitte")]
    [InlineData("Der Computer ist kaputt.")]
    [InlineData("Und Computer Fau Sieben")]
    [InlineData("Kompliziert, aber gut.")]
    [InlineData("Komma setzen.")]
    public void OrdinaryWordsAreNoCodeword(string text) => Assert.False(CodewordParser.StartsWithCodeword(text));

    [Fact]
    public void TheCanonicalFormSeparatesAGluedNameAndDropsTheFiller()
    {
        Assert.Equal("Computer fau Sieben, los", CodewordParser.CanonicalizeCodeword("Computerfau Sieben, los"));
        Assert.Equal("Computer, Fau Sieben", CodewordParser.CanonicalizeCodeword("Äh, Kompjuta, Fau Sieben"));
        Assert.Equal("Kommt er?", CodewordParser.CanonicalizeCodeword("Kommt er?"));
        Assert.Equal("los", CodewordParser.ChooseTarget("Kompjuta Fau Sieben, los", ["V7"], null)!.Text);
    }

    [Fact]
    public void OnlyNearMissesAreDescribedForTheLog()
    {
        Assert.Contains("Kommentar", CodewordParser.DescribeNearMiss("Kommentar dazu: passt.")!);
        Assert.Null(CodewordParser.DescribeNearMiss("Heute regnet es."));
        Assert.Null(CodewordParser.DescribeNearMiss("Computer Fau Sieben"));
        Assert.Null(CodewordParser.DescribeNearMiss(""));
    }

    [Theory]
    [InlineData("computer", 0)]
    [InlineData("komputer", 0)]
    public void ExactSpellingsScoreZero(string word, double score) => Assert.Equal(score, CodewordParser.CodewordScore(word));
}
public class CodewordIndicatorTests
{
    [Fact]
    public void RecordingShowsTheSession()
    {
        var state = CodewordIndicator.WhileRecording("V7", ClosingWord.None, null, speechOngoing: false);
        Assert.Equal(CodewordIndicatorKind.Recording, state.Kind);
        Assert.Contains("V7", state.Text);
        Assert.Null(state.HideAfter);
    }

    [Fact]
    public void AClosingWordFillsTheBarDuringTheRemainingSilence()
    {
        var state = CodewordIndicator.WhileRecording("V7", ClosingWord.Send, TimeSpan.FromSeconds(0.6), speechOngoing: false);
        Assert.Equal(CodewordIndicatorKind.Closing, state.Kind);
        Assert.Equal(TimeSpan.FromSeconds(0.6), state.Countdown);
        Assert.True(state.CloseSends);
        Assert.False(CodewordIndicator.WhileRecording("V7", ClosingWord.Cancel, TimeSpan.FromSeconds(1), false).CloseSends);
        Assert.Equal(TimeSpan.Zero, CodewordIndicator.Closing("V7", ClosingWord.Send, TimeSpan.FromSeconds(-1)).Countdown);
    }

    [Fact]
    public void SpeakingOnResetsTheBar() =>
        Assert.Equal(CodewordIndicatorKind.Recording, CodewordIndicator.WhileRecording("V7", ClosingWord.Send, TimeSpan.FromSeconds(0.4), speechOngoing: true).Kind);

    [Fact]
    public void ResultsFlashAndGo()
    {
        Assert.Equal((CodewordIndicatorKind.Sent, CodewordIndicator.FlashTime), (CodewordIndicator.Sent("V7").Kind, CodewordIndicator.Sent("V7").HideAfter!.Value));
        Assert.Equal(CodewordIndicatorKind.Cancelled, CodewordIndicator.Cancelled(CodewordCancelReason.Timeout).Kind);
        Assert.Equal(CodewordIndicatorKind.Cancelled, CodewordIndicator.Cancelled(CodewordCancelReason.ClosingWord).Kind);
        // A dictation with the shortcut took over: the pill is its own then.
        Assert.Equal(CodewordIndicatorState.Hidden, CodewordIndicator.Cancelled(CodewordCancelReason.Aborted));
        var error = CodewordIndicator.Error("Keine Ziel-Session");
        Assert.Equal((CodewordIndicatorKind.Error, "Keine Ziel-Session", CodewordIndicator.ErrorTime), (error.Kind, error.Text, error.HideAfter!.Value));
    }

    [Fact]
    public void TheMachineTellsHowMuchSilenceIsLeft()
    {
        var machine = new CodewordStateMachine();
        machine.OnIdleSegment(0, 1, "Computer V7", ["V7"], null);
        Assert.Null(machine.ClosingRemaining(2));
        machine.OnRecordingSegment(2, 3, true, "Fertig. Over.");
        Assert.Equal(1.0, machine.ClosingRemaining(3)!.Value.TotalSeconds, 3);
        Assert.Equal(0.4, machine.ClosingRemaining(3.6)!.Value.TotalSeconds, 3);
        Assert.Equal(0, machine.ClosingRemaining(5)!.Value.TotalSeconds, 3);
    }
}
public class ConversationTests
{
    private static readonly DateTime Now = new(2026, 12, 3, 18, 0, 0, DateTimeKind.Utc);
    private static readonly TimeSpan Window = TimeSpan.FromSeconds(30);

    private static ConversationOpening? At(SpeakState state, double secondsAgo, DateTime? consumed = null) =>
        Conversation.Evaluate(new SpeakStatus("V7", state, Now.AddSeconds(-secondsAgo)), Now, Window, consumed ?? DateTime.MinValue);

    [Fact]
    public void WhileClaudeSpeaksOwnSpeechIsABargeIn()
    {
        Assert.Equal(ConversationKind.BargeIn, At(SpeakState.Speaking, 5)!.Kind);
        Assert.Equal("V7", At(SpeakState.Speaking, 5)!.Session);
        // A "speaking" left over for minutes is no speech.
        Assert.Null(At(SpeakState.Speaking, 121));
    }

    [Theory]
    [InlineData(SpeakState.Finished)]
    [InlineData(SpeakState.Interrupted)]
    public void AfterTheSpeechTheFollowUpWindowIsOpenForItsTime(SpeakState state)
    {
        var opening = At(state, 10)!;
        Assert.Equal(ConversationKind.FollowUp, opening.Kind);
        Assert.Equal(TimeSpan.FromSeconds(20), opening.Remaining);
        Assert.NotNull(At(state, 29.9));
        Assert.Null(At(state, 30));
    }

    [Fact]
    public void AStatusFromBeforeTheLastRecordingOpensNothing()
    {
        Assert.Null(At(SpeakState.Finished, 10, consumed: Now.AddSeconds(-5)));
        Assert.NotNull(At(SpeakState.Finished, 10, consumed: Now.AddSeconds(-15)));
    }

    [Fact]
    public void NothingWithoutStatusSessionOrKnownState()
    {
        Assert.Null(Conversation.Evaluate(null, Now, Window, DateTime.MinValue));
        Assert.Null(Conversation.Evaluate(new SpeakStatus("", SpeakState.Finished, Now), Now, Window, DateTime.MinValue));
        Assert.Null(At(SpeakState.Unknown, 1));
        // A window of 0 turns the follow-up off; barge-in stays.
        Assert.Null(Conversation.Evaluate(new SpeakStatus("V7", SpeakState.Finished, Now), Now, TimeSpan.Zero, DateTime.MinValue));
    }

    [Fact]
    public void AClockAheadCountsAsJustNow() =>
        Assert.Equal(Window, Conversation.Evaluate(new SpeakStatus("V7", SpeakState.Finished, Now.AddSeconds(2)), Now, Window, DateTime.MinValue)!.Remaining);

    [Theory]
    [InlineData(30, 30)]
    [InlineData(0, 0)]
    [InlineData(-5, Conversation.DefaultFollowUpSeconds)]
    [InlineData(100_000, Conversation.DefaultFollowUpSeconds)]
    public void TheWindowSettingIsChecked(int configured, int seconds) =>
        Assert.Equal(TimeSpan.FromSeconds(seconds), Conversation.FollowUpWindow(configured));

    [Fact]
    public void ARecordingStartsWithoutCodewordAndEndsAsUsual()
    {
        var machine = new CodewordStateMachine();
        var started = machine.StartWithoutCodeword(1, 3, "V7", "Ja, mach das so.", CodewordTargetReason.FollowUp, "answer");
        Assert.Equal(("V7", CodewordTargetReason.FollowUp), (started.Session, started.Reason));
        Assert.Throws<InvalidOperationException>(() => machine.StartWithoutCodeword(4, 5, "V7", "x", CodewordTargetReason.BargeIn, ""));
        machine.OnRecordingSegment(4, 4.6, true, "Over.");
        Assert.Equal(new CodewordAction.Send("V7", "Ja, mach das so."), machine.OnTick(5.6, false));
    }

    [Fact]
    public void AConversationRecordingTakesItsJointTranscriptWithoutCodeword()
    {
        Assert.Equal(("Ja, und dann die Tests.", true),
            CodewordStateMachine.ChooseText("V7", "Ja, und dann die Tests. Over.", "Ja. Und dann die Tests.", startedWithCodeword: false));
        Assert.Equal(("Ja. Und dann.", false),
            CodewordStateMachine.ChooseText("V7", "Computer V7, ja und dann. Over.", "Ja. Und dann.", startedWithCodeword: false));
    }

    [Fact]    public void ThePillCountsTheWindowDown()
    {
        var state = CodewordIndicator.Listening("V7", TimeSpan.FromSeconds(15), Window);
        Assert.Equal((CodewordIndicatorKind.Listening, "V7 hört zu", 0.5), (state.Kind, state.Text, state.CountdownStart));
        Assert.Equal(TimeSpan.FromSeconds(15), state.Countdown);
    }
}
public class CodewordClosingTests
{
    [Theory]
    // Usual spellings: always, as the last word.
    [InlineData("Ich bin fertig. Over.", ClosingWord.Send)]
    [InlineData("Ich bin fertig over", ClosingWord.Send)]
    [InlineData("Ich bin fertig, OVER!", ClosingWord.Send)]
    [InlineData("Ich bin fertig, ova.", ClosingWord.Send)]
    [InlineData("Ich bin fertig ouver", ClosingWord.Send)]
    // Sounding close, set apart by a comma, full stop or dash, or alone.
    [InlineData("Ich bin fertig, Auva.", ClosingWord.Send)]
    [InlineData("Ich bin fertig. Ober.", ClosingWord.Send)]
    [InlineData("Ich bin fertig – Opa", ClosingWord.Send)]
    [InlineData("Ich bin fertig, Ofa.", ClosingWord.Send)]
    [InlineData("Ober.", ClosingWord.Send)]
    [InlineData("Ich bin fertig. Senden.", ClosingWord.Send)]
    [InlineData("Absenden", ClosingWord.Send)]
    // In the sentence or as a question they stay text.
    [InlineData("Ruf bitte den Ober", ClosingWord.None)]
    [InlineData("Grüß deinen Opa", ClosingWord.None)]
    [InlineData("Kannst du mir das senden", ClosingWord.None)]
    [InlineData("Das ist doch gut, Ober?", ClosingWord.None)]
    [InlineData("Ich habe fertig gemacht", ClosingWord.None)]
    [InlineData("Ich bin jetzt fertig.", ClosingWord.None)]
    [InlineData("Ich trage einen Pullover", ClosingWord.None)]
    [InlineData("Das ist gemein, oha.", ClosingWord.Send)]
    [InlineData("Oha, das ist gemein.", ClosingWord.None)]
    [InlineData("Das steht weiter oben.", ClosingWord.None)]
    [InlineData("Das steht da, oben.", ClosingWord.None)]
    // "oder" and "aber" close ordinary sentences: only the whole segment counts.
    [InlineData("Das passt so, oder?", ClosingWord.None)]
    [InlineData("Das passt so, oder.", ClosingWord.None)]
    [InlineData("Ja, aber.", ClosingWord.None)]
    [InlineData("Oder.", ClosingWord.Send)]
    [InlineData("Lass uns darüber reden, über.", ClosingWord.None)]
    [InlineData("Ich denke drüber nach. Über", ClosingWord.None)]
    [InlineData("Über.", ClosingWord.Send)]
    [InlineData("Das war nichts, abbrechen.", ClosingWord.Cancel)]
    public void TheClosingWordIsHeardLooselyButNotInsideSentences(string text, ClosingWord word) =>
        Assert.Equal(word, CodewordParser.SplitClosingWord(text).Word);

    [Fact]
    public void TheTextBeforeALooseClosingWordStays() =>
        Assert.Equal("Ich bin fertig.", CodewordParser.SplitClosingWord("Ich bin fertig. Auva.").Before);

    [Fact]
    public void OnlyNearMissesOfTheClosingWordAreLogged()
    {
        Assert.Contains("\"Ober\"", CodewordParser.DescribeClosingNearMiss("Ruf bitte den Ober")!);
        Assert.Contains("inside the sentence", CodewordParser.DescribeClosingNearMiss("Ruf bitte den Ober")!);
        Assert.Null(CodewordParser.DescribeClosingNearMiss("Ich bin fertig."));
        Assert.Null(CodewordParser.DescribeClosingNearMiss("Ich bin fertig. Over."));
    }
}

public class CodewordVoiceTests
{
    [Theory]
    [InlineData(true, null, CodewordVoiceTone.Speaking)]
    [InlineData(true, false, CodewordVoiceTone.Other)]
    [InlineData(true, true, CodewordVoiceTone.Own)]
    [InlineData(false, true, CodewordVoiceTone.Own)]
    [InlineData(false, false, CodewordVoiceTone.Other)]
    [InlineData(false, null, CodewordVoiceTone.Quiet)]
    public void TheBarsShowSpeechAndTheVerdict(bool speaking, bool? own, CodewordVoiceTone tone) =>
        Assert.Equal(tone, CodewordVoice.Tone(speaking, own));

    [Fact]
    public void LevelFollowsLoudness()
    {
        Assert.Equal(0, CodewordVoice.Level([]));
        Assert.Equal(0, CodewordVoice.Level(new float[160]));
        Assert.Equal(1, CodewordVoice.Level(Enumerable.Repeat(1F, 160).ToArray()), 3);
        Assert.InRange(CodewordVoice.Level(Enumerable.Repeat(0.03F, 160).ToArray()), 0.3, 0.5);
    }
}
public class VoiceRegionsTests
{
    [Fact]
    public void WindowsCoverTheSegmentEndToo()
    {
        Assert.Equal([0, 0.5, 1.0, 1.5, 2.0, 2.5], VoiceRegions.WindowStarts(4.0));
        Assert.Equal([0, 0.5, 1.0, 1.2], VoiceRegions.WindowStarts(2.7).Select(s => Math.Round(s, 6)));
        Assert.Empty(VoiceRegions.WindowStarts(1.0));
    }

    [Fact]
    public void AVideoThenTheUserGivesTwoStretches()
    {
        // Segment 10–14 s: video until about 12 s, then the user.
        (double, double, double)[] windows = [(10, 11.5, 0.12), (10.5, 12, 0.18), (11, 12.5, 0.33), (11.5, 13, 0.55), (12, 13.5, 0.62), (12.5, 14, 0.66)];
        var regions = VoiceRegions.Split(10, 14, windows, required: 0.45);
        Assert.Equal(2, regions.Count);
        Assert.Equal(new VoiceRegion(10, 11.25, false, 0.33), regions[0]);
        Assert.Equal(new VoiceRegion(11.25, 14, true, 0.66), regions[1]);
    }

    [Fact]
    public void TheUserInTheMiddleOfAVideo()
    {
        (double, double, double)[] windows = [(0, 1.5, 0.1), (0.5, 2, 0.5), (1, 2.5, 0.2), (1.5, 3, 0.1), (2, 3.5, 0.1), (2.5, 4, 0.05)];
        var regions = VoiceRegions.Split(0, 4, windows, 0.45);
        Assert.Equal([false, true, false], regions.Select(r => r.Own));
        Assert.Equal((0.25, 2.25), (regions[1].Start, regions[1].End));
    }

    [Fact]
    public void NoOwnWindowIsOneStretchOfAnotherVoice()
    {
        var regions = VoiceRegions.Split(0, 4, [(0, 1.5, 0.1), (2.5, 4, 0.2)], 0.45);
        Assert.Equal([new VoiceRegion(0, 4, false, 0.2)], regions);
    }
}
public class CodewordClosingFormulaTests
{
    [Theory]
    // From the log of 19:06: the closing word, then a short phrase; Qwen heard "Over" as "Ufer" or "Uwe".
    [InlineData("Und schreib mir danach, ob alles grün ist, Over, ich bin fertig.", "Und schreib mir danach, ob alles grün ist")]
    [InlineData("Und schreib mir danach, ob alles grün ist, Ufer, ich bin fertig.", "Und schreib mir danach, ob alles grün ist")]
    [InlineData("Over, fertig.", "")]
    [InlineData("Ufer, fertig.", "")]
    [InlineData("Over, ja.", "")]
    [InlineData("Uwe, ja.", "")]
    [InlineData("Das ist alles. Uwe, danke.", "Das ist alles.")]
    [InlineData("Mach das so, over, bin fertig", "Mach das so")]
    [InlineData("Mach das so. Over. Ende Text.", "Mach das so.")]
    [InlineData("Mach das so, Ova, Ende.", "Mach das so")]
    // A finished phrase as a segment of its own.
    [InlineData("Ich bin fertig.", "")]
    [InlineData("Fertig.", "")]
    [InlineData("Ende Text", "")]
    // A close form as the last word counts without a comma: Qwen sets punctuation unreliably.
    [InlineData("Dann musst du den Code anpassen Ufer", "Dann musst du den Code anpassen")]
    [InlineData("Dann musst du den Code anpassen Ofer.", "Dann musst du den Code anpassen")]
    [InlineData("Dann musst du den Code anpassen ova", "Dann musst du den Code anpassen")]
    // From the log of 20:10: "Over" heard as "Ufo" and "Uhu"; "Ab damit" as a closing phrase of its own.
    [InlineData("Ufo.", "")]
    [InlineData("Mach das so, Ufo.", "Mach das so")]
    [InlineData("Uhu.", "")]
    [InlineData("Ab damit.", "")]
    [InlineData("Abdamit", "")]
    [InlineData("Mach das so. Ab damit.", "Mach das so.")]
    [InlineData("Mach das so, ab damit", "Mach das so")]
    [InlineData("Absenden.", "")]
    [InlineData("Mach das so. Absenden.", "Mach das so.")]
    public void TheClosingFormulaSendsAndLeavesOnlyTheDictation(string text, string before)
    {
        var (word, rest) = CodewordParser.SplitClosingWord(text);
        Assert.Equal(ClosingWord.Send, word);
        Assert.Equal(before, rest);
    }

    [Theory]
    [InlineData("Wir waren am Ufer, ja.")]
    [InlineData("Wir gehen am Ufer spazieren")]
    [InlineData("Das ist der Ober")]
    [InlineData("Sag es Uwe")]
    [InlineData("Wir müssen ans Ufer?")]
    [InlineData("Ich bin fertig mit dem Code.")]
    [InlineData("Dann bin ich fertig mit allem")]
    [InlineData("Ja.")]
    [InlineData("Danke.")]
    [InlineData("Over, ja?")]
    [InlineData("Das passt so, oder, ja.")]
    [InlineData("Das ist das Ende.")]
    [InlineData("Sag Uwe danke")]
    [InlineData("Wir haben einen Uhu")]
    [InlineData("Ich sah ein Ufo am Himmel")]
    [InlineData("Die alten Akten, weg ab damit")]
    [InlineData("Soll ich ab damit?")]
    [InlineData("Soll ich die Mail absenden")]
    [InlineData("Du kannst die Mail absenden?")]
    public void OrdinarySentencesStayText(string text) =>
        Assert.Equal(ClosingWord.None, CodewordParser.SplitClosingWord(text).Word);

    [Fact]
    public void AFormulaEndsTheRecording()
    {
        var machine = new CodewordStateMachine();
        machine.OnIdleSegment(0, 1, "Computer V7", ["V7"], null);
        machine.OnRecordingSegment(2, 5, true, "Bitte prüfe den Build.");
        machine.OnRecordingSegment(6, 7.5, true, "Ufer, ich bin fertig.");
        Assert.Equal(new CodewordAction.Send("V7", "Bitte prüfe den Build."), machine.OnTick(8.5, false));
    }
}
public class CodewordStartSegmentTests
{
    [Theory]
    [InlineData("Ja, mach das so, Ufer", "Ja, mach das so")]
    [InlineData("Ja, mach das so. Over.", "Ja, mach das so.")]
    [InlineData("Ja, mach das so, Over, ich bin fertig.", "Ja, mach das so")]
    public void AConversationStartSegmentMayAlreadyEndTheDictation(string text, string sent)
    {
        var machine = new CodewordStateMachine();
        machine.StartWithoutCodeword(1, 4, "V7", text, CodewordTargetReason.FollowUp, "");
        Assert.Equal(ClosingWord.Send, machine.PendingClosingWord);
        Assert.Equal(CodewordAction.None, machine.OnTick(4.5, false));
        Assert.Equal(new CodewordAction.Send("V7", sent), machine.OnTick(5, false));
    }

    [Fact]
    public void ACodewordStartSegmentMayAlreadyEndTheDictation()
    {
        var machine = new CodewordStateMachine();
        Assert.IsType<CodewordAction.Started>(machine.OnIdleSegment(1, 4, "Computer Fau Sieben, schreib die Tests Ufer", ["V7"], null));
        Assert.Equal(new CodewordAction.Send("V7", "schreib die Tests"), machine.OnTick(5, false));
    }
}
public class BargeInTests
{
    [Theory]
    [InlineData(0.45, null, true)]
    [InlineData(0.40, null, true)]
    [InlineData(0.30, null, false)]
    [InlineData(0.30, 0.29, true)]
    [InlineData(0.30, 0.20, false)]
    [InlineData(0.18, 0.18, false)]
    [InlineData(0.27, 0.27, false)]
    public void BargeInNeedsOneSureOrTwoLikelyWindows(double similarity, double? previous, bool bargeIn) =>
        Assert.Equal(bargeIn, Conversation.IsBargeIn(similarity, previous));
}
public class CodewordCancelTests
{
    [Theory]
    [InlineData("Das war Quatsch abbrechen", "Das war Quatsch")]
    [InlineData("Das war Quatsch abrechen", "Das war Quatsch")]
    [InlineData("Das war Quatsch. Abbruch.", "Das war Quatsch.")]
    [InlineData("Das war Quatsch, ab brechen.", "Das war Quatsch")]
    [InlineData("Das war Quatsch aber brechen", "Das war Quatsch")]
    [InlineData("Das war Quatsch cancel", "Das war Quatsch")]
    [InlineData("Das war Quatsch Kanzel", "Das war Quatsch")]
    [InlineData("Das war Quatsch. Abruf.", "Das war Quatsch.")]
    [InlineData("Abrechen.", "")]
    [InlineData("Das war Quatsch, abbrechen, ich bin fertig.", "Das war Quatsch")]
    [InlineData("Abbruch, fertig.", "")]
    public void TheCancelWordIsHeardLoosely(string text, string before)
    {
        var (word, rest) = CodewordParser.SplitClosingWord(text);
        Assert.Equal(ClosingWord.Cancel, word);
        Assert.Equal(before, rest);
    }

    [Theory]
    [InlineData("Bitte die Spesen abrechnen")]
    [InlineData("Wo ist die Abrechnung")]
    [InlineData("Das wird später abgerechnet.")]
    [InlineData("Das muss ich noch verrechnen.")]
    [InlineData("Ich warte auf den Abruf")]
    [InlineData("Das war ein Umbruch")]
    [InlineData("Soll ich abbrechen?")]
    public void EverydayWordsDoNotCancel(string text) =>
        Assert.NotEqual(ClosingWord.Cancel, CodewordParser.SplitClosingWord(text).Word);

    [Fact]
    public void ANearMissOfTheCancelWordIsLogged() =>
        Assert.Contains("\"Abbrechen\"", CodewordParser.DescribeClosingNearMiss("Ich warte auf den Abruf")!);
}
public class ClosingClockTests
{
    private static readonly DateTime T0 = new(2026, 12, 3, 19, 0, 0, DateTimeKind.Utc);

    [Fact]
    public void TheSecondRunsFromTheRecognitionOn()
    {
        var clock = new ClosingClock(TimeSpan.FromSeconds(1));
        Assert.Equal(TimeSpan.Zero, clock.Remaining(T0));
        clock.Update((3, ClosingWord.Cancel), false, T0);
        // Fed in a burst: the same pending word again does not restart it.
        clock.Update((3, ClosingWord.Cancel), false, T0.AddSeconds(0.4));
        Assert.Equal(TimeSpan.FromSeconds(0.6), clock.Remaining(T0.AddSeconds(0.4)));
        Assert.Equal(TimeSpan.Zero, clock.Remaining(T0.AddSeconds(1.2)));
    }

    [Fact]
    public void SpeakingOnOrANewClosingWordRestartsIt()
    {
        var clock = new ClosingClock(TimeSpan.FromSeconds(1));
        clock.Update((3, ClosingWord.Cancel), false, T0);
        clock.Update((3, ClosingWord.Cancel), true, T0.AddSeconds(0.5));
        Assert.Equal(TimeSpan.FromSeconds(1), clock.Remaining(T0.AddSeconds(0.5)));
        clock.Update((4, ClosingWord.Send), false, T0.AddSeconds(2));
        Assert.Equal(TimeSpan.FromSeconds(0.5), clock.Remaining(T0.AddSeconds(2.5)));
        clock.Update(null, false, T0.AddSeconds(3));
        Assert.Equal(TimeSpan.Zero, clock.Remaining(T0.AddSeconds(3)));
    }

    [Fact]
    public void ACancelShowsARedBarThenAbgebrochen()
    {
        var closing = CodewordIndicator.WhileRecording("V7", ClosingWord.Cancel, TimeSpan.FromSeconds(1), speechOngoing: false);
        Assert.Equal((CodewordIndicatorKind.Closing, false, TimeSpan.FromSeconds(1)), (closing.Kind, closing.CloseSends, closing.Countdown!.Value));
        Assert.Equal(CodewordIndicatorKind.Recording, CodewordIndicator.WhileRecording("V7", ClosingWord.Cancel, TimeSpan.FromSeconds(1), speechOngoing: true).Kind);
        Assert.Equal("Abgebrochen", CodewordIndicator.Cancelled(CodewordCancelReason.ClosingWord).Text);
    }

    [Fact]
    public void CancelWaitsForItsSilenceLikeOver()
    {
        var machine = new CodewordStateMachine();
        machine.OnIdleSegment(0, 1, "Computer V7", ["V7"], null);
        machine.OnRecordingSegment(2, 4, true, "Das war nichts, abbrechen.");
        Assert.Equal(ClosingWord.Cancel, machine.PendingClosingWord);
        Assert.Equal(CodewordAction.None, machine.OnTick(4.9, false));
        Assert.Equal(CodewordAction.None, machine.OnTick(5.5, true));
        machine.OnRecordingSegment(5.2, 6, true, "doch nicht, weiter");
        Assert.Equal(ClosingWord.None, machine.PendingClosingWord);
        Assert.Equal(CodewordPhase.Recording, machine.Phase);
    }
}