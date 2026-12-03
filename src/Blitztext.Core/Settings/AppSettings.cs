using System.Text.Json.Serialization;
using Blitztext.Core.AI;
using Blitztext.Core.Codeword;
using Blitztext.Core.Text;
using Blitztext.Core.Workflows;

namespace Blitztext.Core.Settings;

[JsonConverter(typeof(TolerantEnumConverter<HotkeyMode>))]
public enum HotkeyMode
{
    /// <summary>Tasten halten = aufnehmen, loslassen = stoppen.</summary>
    Hold,
    /// <summary>Einmal drücken = starten, nochmal oder Escape = stoppen.</summary>
    Toggle,
}

/// <summary>How long the microphone keeps running between dictations.</summary>
[JsonConverter(typeof(TolerantEnumConverter<MicrophoneStandby>))]
public enum MicrophoneStandby
{
    // First, so unknown values in the settings file fall back to it.
    /// <summary>Runs on for a minute after a dictation, so the next one starts at once with the moment before.</summary>
    AfterDictation,
    /// <summary>Stops after each dictation; the next one starts it again.</summary>
    Off,
    /// <summary>Runs all the time: every dictation starts at once, also for microphones slow to wake up.</summary>
    Always,
}

[JsonConverter(typeof(TolerantEnumConverter<HistoryRetention>))]
public enum HistoryRetention
{
    Day,
    Off,
    Week,
}

public static class SettingsDisplay
{
    public static string DisplayName(this HotkeyMode mode) => mode == HotkeyMode.Hold ? "Halten" : "Drücken";

    public static string Description(this HotkeyMode mode) => mode == HotkeyMode.Hold
        ? "Tasten halten zum Aufnehmen, loslassen zum Stoppen"
        : "Einmal drücken zum Starten, nochmal oder Escape zum Stoppen";

    public static string DisplayName(this HistoryRetention retention) => retention switch
    {
        HistoryRetention.Off => "Aus",
        HistoryRetention.Day => "24 Std.",
        HistoryRetention.Week => "7 Tage",
        _ => "",
    };

    public static TimeSpan? MaxAge(this HistoryRetention retention) => retention switch
    {
        HistoryRetention.Day => TimeSpan.FromHours(24),
        HistoryRetention.Week => TimeSpan.FromDays(7),
        _ => null,
    };
}

/// <summary>One rule: dictating with the Blitztext shortcut in this app uses <see cref="Mode"/> instead.</summary>
public sealed record AppModeRule
{
    /// <summary>Executable name, lowercased, e.g. "outlook.exe".</summary>
    public string ProcessName { get; init; } = "";
    public string AppName { get; init; } = "";
    public WorkflowType Mode { get; set; } = WorkflowType.TextImprover;
}

/// <summary>The same for a website in a browser, e.g. Gmail. <see cref="Host"/> matches subdomains too.</summary>
public sealed record WebsiteModeRule
{
    public string Host { get; init; } = "";
    public WorkflowType Mode { get; set; } = WorkflowType.TextImprover;
}

public sealed class AppSettings
{
    public HotkeyMode HotkeyMode { get; set; } = HotkeyMode.Hold;
    public bool HasSeenOnboarding { get; set; }
    public string SelectedLocalTranscriptionModelName { get; set; } = "";
    /// <summary>Optional own shortcuts per mode (keyed by <see cref="WorkflowTypes.Key"/>); they replace the built-in one.</summary>
    public Dictionary<string, KeyCombo> CustomHotkeys { get; set; } = [];
    public bool RestoreClipboardAfterPaste { get; set; } = true;
    public bool CorrectCustomTermsEnabled { get; set; } = true;
    public bool RemoveFillerWordsEnabled { get; set; } = true;
    public HistoryRetention HistoryRetention { get; set; } = HistoryRetention.Day;
    /// <summary><c>WhatsNew.Version</c> the user already confirmed; null before the first note.</summary>
    public string? LastSeenWhatsNewVersion { get; set; }
    /// <summary>"Modus je App": the Blitztext shortcut uses another mode in these apps.</summary>
    public List<AppModeRule> AppModeRules { get; set; } = [];
    /// <summary>The same for websites in a browser, e.g. Gmail. Wins over a rule for the browser.</summary>
    public List<WebsiteModeRule> WebsiteModeRules { get; set; } = [];
    /// <summary>Spaces and capitals of a dictation follow the text around the cursor.</summary>
    public bool FitToSurroundingText { get; set; } = true;
    /// <summary>The AI modes get the text around the cursor as context.</summary>
    public bool AiSeesFieldContext { get; set; }
    /// <summary>The sound output is muted while Blitztext records.</summary>
    public bool MuteOutputWhileRecording { get; set; } = true;
    /// <summary>Long word-for-word dictation gets paragraph breaks at sentence ends.</summary>
    public bool AutomaticParagraphs { get; set; }
    /// <summary>A small lilac pill at the bottom of the screen while recording and processing.</summary>
    public bool ShowsRecordingIndicator { get; set; } = true;
    /// <summary>Microphone endpoint ID; empty for the Windows default.</summary>
    public string MicrophoneDeviceId { get; set; } = "";
    /// <summary>How long the microphone keeps running between dictations.</summary>
    public MicrophoneStandby MicrophoneStandby { get; set; } = MicrophoneStandby.AfterDictation;
    /// <summary>Look for new versions on the GitHub releases page.</summary>
    public bool CheckForUpdates { get; set; } = true;

    // NEIF-Anpassung: cancel gesture, auto-Enter in Claude Code, stop claude-speak.
    /// <summary>
    /// Hold mode: letting go of only one key of a modifier shortcut and holding the rest for
    /// <see cref="CancelGestureMilliseconds"/> throws the dictation away.
    /// </summary>
    public bool CancelGestureEnabled { get; set; } = true;
    /// <summary>How long the remaining keys must be held to cancel.</summary>
    public int CancelGestureMilliseconds { get; set; } = DefaultCancelGestureMilliseconds;
    /// <summary>Enter follows a pasted dictation, but only in Claude Code in Windows Terminal.</summary>
    public bool AutoEnterInClaudeCode { get; set; } = true;
    /// <summary>A recording pauses running "claude-speak" output, so speech output is not dictated along.</summary>
    public bool StopClaudeSpeakWhileRecording { get; set; } = true;
    /// <summary>NEIF-Anpassung: keeps every dictation (WAV + transcript) in %LOCALAPPDATA%\Blitztext\recordings, as test data for speech models.</summary>
    public bool KeepLastRecording { get; set; }

    // NEIF-Anpassung: prompt for the Whisper models on the graphics card.
    /// <summary>
    /// Context for the speech model when dictating into Claude Code; elsewhere the context of the
    /// text improvement applies. Only the Whisper models on the graphics card use it.
    /// </summary>
    public string SpeechContextClaudeCode { get; set; } = "";
    /// <summary>
    /// The Whisper models on the graphics card listen for the dictation language instead of
    /// detecting it (faster, but English speech then comes out German).
    /// </summary>
    public bool GpuWhisperUsesDictationLanguage { get; set; } = true;

    // NEIF-Anpassung: codeword mode, see Blitztext.Core.Codeword.
    /// <summary>
    /// The microphone stays open and Blitztext listens locally for "Computer &lt;session&gt;";
    /// the dictation up to "Over" goes to that Claude Code session. Needs an enrolled voice.
    /// </summary>
    public bool CodewordModeEnabled { get; set; }
    /// <summary>Voice filter: similarity a speech segment needs to count as the user, see <see cref="VoiceMatch"/>.</summary>
    public double CodewordVoiceThreshold { get; set; } = VoiceMatch.DefaultThreshold;
    /// <summary>Path of claude-inject, which types the dictation into the session; empty for the usual place.</summary>
    public string CodewordInjectToolPath { get; set; } = "";
    /// <summary>Only logs the planned call of claude-inject instead of delivering, for trying the mode out.</summary>
    public bool CodewordDryRun { get; set; }
    /// <summary>After claude-speak finished or was interrupted, own speech records for its session without the codeword for this many seconds; 0 turns it off.</summary>
    public int CodewordFollowUpSeconds { get; set; } = Conversation.DefaultFollowUpSeconds;

    public const int DefaultCancelGestureMilliseconds = 1000;
    public const int MinCancelGestureMilliseconds = 200;
    public const int MaxCancelGestureMilliseconds = 10000;

    /// <summary><see cref="CancelGestureMilliseconds"/> when it lies in a usable range, else null.</summary>
    [JsonIgnore]
    public int? ValidCancelGestureMilliseconds =>
        CancelGestureMilliseconds is >= MinCancelGestureMilliseconds and <= MaxCancelGestureMilliseconds ? CancelGestureMilliseconds : null;

    public KeyCombo? CustomHotkey(WorkflowType type) =>
        CustomHotkeys.TryGetValue(type.Key(), out var combo) ? combo : null;

    /// <summary>The shortcut a mode listens to: the own one when set, else the built-in one.</summary>
    public KeyCombo Hotkey(WorkflowType type) => CustomHotkey(type) ?? KeyCombo.Default(type);

    public Dictionary<WorkflowType, KeyCombo> ResolvedHotkeys() =>
        WorkflowTypes.All.ToDictionary(t => t, Hotkey);

    public AppSettings Clone() => SettingsSerializer.Clone(this);
}

public sealed class TranscriptionSettings
{
    public string Language { get; set; } = "de";
}

[JsonConverter(typeof(TolerantEnumConverter<TextTone>))]
public enum TextTone
{
    Neutral,
    Formal,
    Casual,
}

[JsonConverter(typeof(TolerantEnumConverter<EmojiDensity>))]
public enum EmojiDensity
{
    Mittel,
    Wenig,
    Viel,
}

public static class ModeSettingsDisplay
{
    public static string DisplayName(this TextTone tone) => tone switch
    {
        TextTone.Formal => "Formell",
        TextTone.Neutral => "Neutral",
        TextTone.Casual => "Locker",
        _ => "",
    };

    public static string DisplayName(this EmojiDensity density) => density switch
    {
        EmojiDensity.Wenig => "Wenig",
        EmojiDensity.Mittel => "Mittel",
        EmojiDensity.Viel => "Viel",
        _ => "",
    };

    public static readonly TextTone[] Tones = [TextTone.Formal, TextTone.Neutral, TextTone.Casual];
    public static readonly EmojiDensity[] Densities = [EmojiDensity.Wenig, EmojiDensity.Mittel, EmojiDensity.Viel];
}

public sealed class TextImprovementSettings
{
    public string SystemPrompt { get; set; } = "";
    public List<string> CustomTerms { get; set; } = [];
    /// <summary>Fixed rules for words that do not sound like their spelling ("n acht n" -> "n8n").</summary>
    public List<TermReplacement> Replacements { get; set; } = [];
    public string Context { get; set; } = "";
    public TextTone Tone { get; set; } = TextTone.Neutral;
    public string CustomName { get; set; } = "";

    /// <summary>
    /// Everything the language model must keep spelled exactly: custom terms and the
    /// written side of the replacements.
    /// </summary>
    [JsonIgnore]
    public IReadOnlyList<string> ProtectedTerms
    {
        get
        {
            var seen = new HashSet<string>();
            return CustomTerms.Concat(Replacements.Select(r => r.Written))
                .Where(term => seen.Add(term.ToLowerInvariant()))
                .ToList();
        }
    }
}

public sealed class DampfAblassenSettings
{
    public string SystemPrompt { get; set; } = ModePrompts.DampfAblassenDefault;
    public string CustomName { get; set; } = "";
}

public sealed class EmojiTextSettings
{
    public EmojiDensity EmojiDensity { get; set; } = EmojiDensity.Mittel;
    public string CustomName { get; set; } = "";
}
