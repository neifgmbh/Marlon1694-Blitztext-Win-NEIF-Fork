using System.ComponentModel;
using System.Diagnostics;
using System.Windows;
using Blitztext.Core.AI;
using Blitztext.Core.History;
using Blitztext.Core.Paste;
using Blitztext.Core.Settings;
using Blitztext.Core.Text;
using Blitztext.Core.Workflows;
using Blitztext.Speech;
using Blitztext.Windows.Services;
using CommunityToolkit.Mvvm.ComponentModel;

namespace Blitztext.Windows.App;

public enum PopoverPage
{
    Main,
    Onboarding,
    Settings,
    Workflow,
    History,
    AudioFile,
    WhatsNew,
}

/// <summary>What the tray icon and the recording pill show.</summary>
public abstract record TrayStatus
{
    public sealed record Idle : TrayStatus;
    public sealed record Recording(WorkflowType Type) : TrayStatus;
    public sealed record Processing(WorkflowType Type) : TrayStatus;
    public sealed record Success(WorkflowType? Type) : TrayStatus;
    public sealed record Failure(WorkflowType? Type) : TrayStatus;

    public static readonly TrayStatus IdleStatus = new Idle();
}

/// <summary>
/// The app's state and behaviour: settings, the running dictation, shortcuts, pasting and
/// model downloads. The windows bind to it; it knows nothing about them.
/// </summary>
public sealed partial class AppState : ObservableObject
{
    private const int PasteRetryInitialAttempts = 22;

    private readonly SettingsStore _settingsStore;
    private readonly SettingsContainer _settings;
    private readonly SystemAudioMuter _audioMuter = new();
    private readonly SynchronizationContext _ui;
    private TargetApp? _activePasteTarget;
    private TargetApp? _lastPopoverPasteTarget;
    private WorkflowLaunchSource _activeLaunchSource = WorkflowLaunchSource.Manual;
    private FocusedField? _activeField;
    private CancellationTokenSource? _fieldRead;
    /// <summary>
    /// The last dictation Blitztext pasted, into which window and the user input count by then (keys,
    /// clicks); for fields UI Automation cannot read (e.g. Outlook).
    /// </summary>
    private (IntPtr Window, string Text, DateTime At, long UserInput)? _lastPaste;
    private static readonly TimeSpan LastPasteMemory = TimeSpan.FromMinutes(2);
    private CancellationTokenSource? _statusReset;
    private CancellationTokenSource? _workflowCleanup;
    private CancellationTokenSource? _whatsNew;
    private CancellationTokenSource? _mute;
    /// <summary>Mode chosen at key down per shortcut, so key up (hold mode) stops the same dictation.</summary>
    private readonly Dictionary<WorkflowType, WorkflowType> _shortcutModes = [];
    // NEIF-Anpassung: cancel gesture in hold mode, see HoldCancelGesture.
    private HoldCancelGesture? _cancelGesture;
    private DictationWorkflow? _cancelGestureWorkflow;
    private long _cancelGesturePress;
    /// <summary>The finished text of a dictation whose cancel gesture is still undecided.</summary>
    private string? _heldOutput;
    private CancellationTokenSource? _cancelGestureClock;

    public HotkeyService Hotkeys { get; } = new();
    public Microphone Microphone { get; } = new();
    public ClipboardPasteService Clipboard { get; }
    public ModelStore Models { get; } = new(AppPaths.ModelsDirectory);
    public ModelInstaller Installer { get; }
    public LocalTranscriptionService Transcription { get; }
    public IApiKeyStore ApiKeys { get; } = new CredentialApiKeyStore();
    public AIClient AiClient { get; }
    public TextRewriter Rewriter { get; }
    public TranscriptHistoryStore History { get; }
    public UpdateService Updates { get; } = new();
    public AudioFileController AudioFile { get; }

    [ObservableProperty] private PopoverPage _page = PopoverPage.Main;
    [ObservableProperty] private bool _isPopoverShown;
    [ObservableProperty] private TrayStatus _status = TrayStatus.IdleStatus;
    [ObservableProperty] private DictationWorkflow? _activeWorkflow;
    [ObservableProperty] private double? _localModelDownloadProgress;
    [ObservableProperty] private string? _localModelDownloadStatusText;
    [ObservableProperty] private string? _localModelDownloadErrorText;
    /// <summary>Bumped when a key is saved or removed; the Credential Manager is not observable.</summary>
    [ObservableProperty] private int _aiKeyRevision;
    /// <summary>Bumped on every settings change, so bindings to computed values refresh.</summary>
    [ObservableProperty] private int _settingsRevision;
    [ObservableProperty] private string? _pasteHint;

    public event Action? ShowPopoverRequested;
    public event Action? DismissPopoverRequested;
    public event Action? ChooseAudioFileRequested;
    // NEIF-Anpassung: the recording pill shows the cancel gesture.
    /// <summary>The first key of the shortcut went up; holding the rest for this long cancels.</summary>
    public event Action<TimeSpan>? CancelGestureStarted;
    /// <summary>The cancel gesture is decided: true when the dictation was thrown away.</summary>
    public event Action<bool>? CancelGestureEnded;

    public AppState(SettingsStore settingsStore)
    {
        _ui = SynchronizationContext.Current ?? new SynchronizationContext();
        _settingsStore = settingsStore;
        _settings = settingsStore.Load();
        Clipboard = new ClipboardPasteService();
        Installer = new ModelInstaller(Models);
        // NEIF-Anpassung: the GPU engine logs which runtime it got, or why it fell back to the CPU.
        Transcription = new LocalTranscriptionService(Models) { Log = Log.Info };
        AiClient = new AIClient(ApiKeys);
        Rewriter = new TextRewriter(AiClient, ApiKeys, () => _settings.AiProvider);
        History = new TranscriptHistoryStore(AppPaths.HistoryFile, new DpapiProtector(), _settings.App.HistoryRetention);
        AudioFile = new AudioFileController(this);

        if (string.IsNullOrWhiteSpace(_settings.App.SelectedLocalTranscriptionModelName)
            || LocalModelCatalog.Find(_settings.App.SelectedLocalTranscriptionModelName) is null)
        {
            // An installed model wins; otherwise the recommended one.
            _settings.App.SelectedLocalTranscriptionModelName =
                Models.InstalledModels().FirstOrDefault()?.Id ?? LocalModelCatalog.RecommendedModelId;
        }
        Hotkeys.UpdateHotkeys(_settings.App.ResolvedHotkeys());
        Hotkeys.HotkeyPressed += (_, e) => HandleHotkey(e);
        Microphone.Prepare(_settings.App.MicrophoneDeviceId);
        Microphone.Standby = _settings.App.MicrophoneStandby;
        Microsoft.Win32.SystemEvents.PowerModeChanged += OnPowerModeChanged;
        Microsoft.Win32.SystemEvents.SessionSwitch += OnSessionSwitch;
        History.Changed += (_, _) => OnPropertyChanged(nameof(LastHistoryEntry));
        PrewarmLocalTranscriptionIfNeeded();
        // NEIF-Anpassung
        if (_settings.App.CodewordModeEnabled) _ = RestartCodewordAsync();
    }

    // MARK: - Settings

    public AppSettings Settings => _settings.App;

    // NEIF-Anpassung: where dictations are kept (WAV + transcript), or null when the setting is off.
    private string? KeepRecordingsDirectory() => Settings.KeepLastRecording
        ? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Blitztext", "recordings")
        : null;
    public TranscriptionSettings TranscriptionSettings => _settings.Transcription;
    public TextImprovementSettings TextImprovementSettings => _settings.TextImprovement;
    public DampfAblassenSettings DampfAblassenSettings => _settings.DampfAblassen;
    public EmojiTextSettings EmojiTextSettings => _settings.EmojiText;

    /// <summary>The provider connected with the user's own API key or a local server; null for none.</summary>
    public AIProviderConfig? AiProvider
    {
        get => _settings.AiProvider;
        set
        {
            if (_settings.AiProvider == value) return;
            _settings.AiProvider = value;
            SaveSettings();
            OnPropertyChanged();
            RaiseComputed();
        }
    }

    /// <summary>Applies a change to the settings, saves them and reacts to what changed.</summary>
    public void UpdateSettings(Action<SettingsContainer> change)
    {
        var before = _settings.App.Clone();
        change(_settings);
        var after = _settings.App;
        SaveSettings();

        if (!before.CustomHotkeys.OrderBy(k => k.Key).SequenceEqual(after.CustomHotkeys.OrderBy(k => k.Key)))
        {
            Hotkeys.UpdateHotkeys(after.ResolvedHotkeys());
        }
        if (before.MicrophoneDeviceId != after.MicrophoneDeviceId)
        {
            Microphone.Prepare(after.MicrophoneDeviceId);
        }
        if (before.MicrophoneStandby != after.MicrophoneStandby)
        {
            Microphone.Standby = after.MicrophoneStandby;
        }
        if (before.HistoryRetention != after.HistoryRetention)
        {
            History.UpdateRetention(after.HistoryRetention);
            OnPropertyChanged(nameof(LastHistoryEntry));
        }
        if (before.SelectedLocalTranscriptionModelName != after.SelectedLocalTranscriptionModelName)
        {
            PrewarmLocalTranscriptionIfNeeded();
        }
        OnCodewordSettingsChanged(before, after); // NEIF-Anpassung
        RaiseComputed();
    }

    private void SaveSettings() => _settingsStore.Save(_settings);

    private void RaiseComputed()
    {
        SettingsRevision++;
        OnPropertyChanged(nameof(Settings));
        OnPropertyChanged(nameof(TextImprovementSettings));
        OnPropertyChanged(nameof(DampfAblassenSettings));
        OnPropertyChanged(nameof(EmojiTextSettings));
        OnPropertyChanged(nameof(IsConfigured));
        OnPropertyChanged(nameof(SelectedModel));
        OnPropertyChanged(nameof(SelectedModelIsInstalled));
        OnPropertyChanged(nameof(CanRewrite));
        OnPropertyChanged(nameof(IsAiProviderReady));
        OnPropertyChanged(nameof(ProviderInUse));
    }

    partial void OnAiKeyRevisionChanged(int value) => RaiseComputed();

    // MARK: - Computed

    /// <summary>Ready once a local speech model is installed; transcription always runs on this PC.</summary>
    public bool IsConfigured => Models.InstalledModels().Count > 0;

    public LocalModelInfo SelectedModel => LocalModelCatalog.Resolve(Settings.SelectedLocalTranscriptionModelName);

    public bool SelectedModelIsInstalled => Models.IsInstalled(SelectedModel);

    public bool IsDownloadingLocalModel => LocalModelDownloadProgress is not null;

    partial void OnLocalModelDownloadProgressChanged(double? value) => OnPropertyChanged(nameof(IsDownloadingLocalModel));

    public bool IsAiProviderReady => ApiKeys.IsConfigured(AiProvider);

    /// <summary>Blitztext+, $%&amp;! and :) can run.</summary>
    public bool CanRewrite => IsAiProviderReady;

    /// <summary>Name of the provider the AI modes use, null when none is set up.</summary>
    public string? ProviderInUse => IsAiProviderReady ? AiProvider?.Provider.DisplayName() : null;

    public bool ProviderIsLocal => AiProvider is { Provider: AIProvider.Custom } config
        && Uri.TryCreate(config.EffectiveBaseUrl, UriKind.Absolute, out var url) && url.IsLoopback;

    public bool ShouldShowOnboarding => !IsConfigured && !Settings.HasSeenOnboarding;

    public TranscriptHistoryEntry? LastHistoryEntry => History.Entries.FirstOrDefault();

    public WorkflowPhase CurrentPhase => ActiveWorkflow?.Phase ?? WorkflowPhase.IdlePhase;

    public string DisplayName(WorkflowType type)
    {
        var custom = type switch
        {
            WorkflowType.TextImprover => TextImprovementSettings.CustomName,
            WorkflowType.DampfAblassen => DampfAblassenSettings.CustomName,
            WorkflowType.EmojiText => EmojiTextSettings.CustomName,
            _ => "",
        };
        return string.IsNullOrWhiteSpace(custom) ? type.DisplayName() : custom.Trim();
    }

    public string WorkflowSubtitle(WorkflowType type)
    {
        if (type == WorkflowType.TapTalk)
        {
            return SelectedModelIsInstalled ? $"Lokal: {SelectedModel.DisplayName}." : "Lokales Sprachmodell fehlt.";
        }
        return CanRewrite ? type.Subtitle() : "Braucht einen Modell-Anbieter (API-Key oder Ollama).";
    }

    public KeyCombo Hotkey(WorkflowType type) => Settings.Hotkey(type);

    public void SetCustomHotkey(KeyCombo? combo, WorkflowType type)
    {
        UpdateSettings(settings =>
        {
            var hotkeys = settings.App.CustomHotkeys;
            if (combo is not null)
            {
                // One shortcut can only start one mode: others with the same keys go back to their default.
                foreach (var key in hotkeys.Where(h => h.Value.SameKeys(combo) && h.Key != type.Key()).Select(h => h.Key).ToList())
                {
                    hotkeys.Remove(key);
                }
                if (combo.SameKeys(KeyCombo.Default(type))) hotkeys.Remove(type.Key());
                else hotkeys[type.Key()] = combo;
            }
            else
            {
                hotkeys.Remove(type.Key());
            }
        });
    }

    /// <summary>Modes whose built-in shortcut equals another mode's own shortcut lose it.</summary>
    public bool HotkeyConflicts(WorkflowType type) =>
        WorkflowTypes.All.Any(other => other != type && Hotkey(other).SameKeys(Hotkey(type)));

    public TranscriptPostProcessor PostProcessor => new()
    {
        CustomTerms = TextImprovementSettings.CustomTerms.ToList(),
        Replacements = TextImprovementSettings.Replacements.ToList(),
        CorrectCustomTerms = Settings.CorrectCustomTermsEnabled,
        RemoveFillerWords = Settings.RemoveFillerWordsEnabled,
        Language = TranscriptionSettings.Language,
        IsDictionaryWord = DictionaryWordChecker.Shared.IsKnownWord,
    };

    /// <summary>
    /// NEIF-Anpassung: terms and context for the speech model. In Claude Code the own Claude Code
    /// context applies when set; everywhere else the context of the text improvement.
    /// </summary>
    public SpeechHints SpeechHintsFor(TargetApp? target)
    {
        var context = TextImprovementSettings.Context;
        if (!string.IsNullOrWhiteSpace(Settings.SpeechContextClaudeCode) && target is not null
            && AutoEnter.IsClaudeCodeTerminal(target.ProcessName, Interop.NativeMethods.WindowTitle(target.Window)))
        {
            context = Settings.SpeechContextClaudeCode;
        }
        var language = Settings.GpuWhisperUsesDictationLanguage && !string.IsNullOrWhiteSpace(TranscriptionSettings.Language)
            ? TranscriptionSettings.Language
            : "auto";
        return new SpeechHints(TextImprovementSettings.ProtectedTerms, context, language);
    }

    public string Instruction(WorkflowType type) => type switch
    {
        WorkflowType.TextImprover => ModePrompts.TextImprovement(TextImprovementSettings),
        WorkflowType.DampfAblassen => ModePrompts.DampfAblassen(DampfAblassenSettings),
        WorkflowType.EmojiText => ModePrompts.Emoji(EmojiTextSettings),
        _ => "",
    };

    public bool IsWorkflowAvailable(WorkflowType type) =>
        type == WorkflowType.TapTalk ? SelectedModelIsInstalled : SelectedModelIsInstalled && CanRewrite;

    // MARK: - Workflows

    public void StartWorkflow(WorkflowType type, WorkflowLaunchSource source = WorkflowLaunchSource.Manual, long press = 0, long requestedAt = 0)
    {
        if (!IsWorkflowAvailable(type))
        {
            if (source == WorkflowLaunchSource.Manual) Page = PopoverPage.Settings;
            return;
        }

        // NEIF-Anpassung: a new dictation ends a cancel gesture still waiting for its keys.
        AbandonCancelGesture("a new dictation started");
        ActiveWorkflow?.Reset();
        _statusReset?.Cancel();
        _workflowCleanup?.Cancel();
        _activeLaunchSource = source;
        _activePasteTarget = source == WorkflowLaunchSource.HotkeyBackground ? TargetApp.CaptureForeground() : _lastPopoverPasteTarget;
        PasteHint = null;

        // NEIF-Anpassung
        Transcription.KeepRecordingsDirectory = KeepRecordingsDirectory();

        var workflow = new DictationWorkflow(type, new DictationContext(
            SelectedModel.Id,
            Microphone,
            Settings.MicrophoneDeviceId,
            PostProcessor,
            Transcription,
            Rewriter,
            Instruction,
            () => Settings.AiSeesFieldContext ? _activeField?.AiContext : null,
            // NEIF-Anpassung
            SpeechHintsFor(_activePasteTarget)))
        {
            StartedByPress = press,
            EndsOnRelease = source == WorkflowLaunchSource.HotkeyBackground && Settings.HotkeyMode == HotkeyMode.Hold,
        };
        workflow.Output += text => HandleWorkflowOutput(workflow, text);
        workflow.PhaseChanged += phase => HandleWorkflowPhaseChange(phase, workflow);
        workflow.CaptureEnded += () =>
        {
            // Sound comes back once the microphone is done, not after the transcription.
            if (ActiveWorkflow is { IsRecording: true } && ActiveWorkflow != workflow) return;
            _mute?.Cancel();
            _audioMuter.RestoreIfNeeded();
            // NEIF-Anpassung
            ClaudeSpeakHold.Release();
        };
        ActiveWorkflow = workflow;
        workflow.Start(requestedAt == 0 ? Stopwatch.GetTimestamp() : requestedAt);
        ReadActiveField();

        // NEIF-Anpassung: pausing claude-speak costs nothing if the recording is cancelled right away
        // (it just goes on), so unlike muting it starts at once – no speech reaches the microphone.
        if (Settings.StopClaudeSpeakWhileRecording && workflow.IsRecording) ClaudeSpeakHold.Hold();

        if (Settings.MuteOutputWhileRecording && workflow.IsRecording)
        {
            // A short delay: Strg+Win+→ (desktops) cancels within a moment and should not cut the sound.
            _mute?.Cancel();
            var mute = new CancellationTokenSource();
            _mute = mute;
            _ = Task.Delay(220, mute.Token).ContinueWith(t =>
            {
                if (t.IsCanceled || ActiveWorkflow != workflow || !workflow.IsRecording) return;
                _audioMuter.Mute();
            }, TaskScheduler.FromCurrentSynchronizationContext());
        }
        Page = source == WorkflowLaunchSource.Manual ? PopoverPage.Workflow : PopoverPage.Main;
    }

    /// <summary>
    /// The mode a shortcut starts in the app in front. Only the Blitztext shortcut follows
    /// "Modus je App"; the other shortcuts stay explicit. A rule whose AI mode cannot run
    /// falls back to plain dictation. Website rules are looked up afterwards, see <see cref="ApplyWebsiteRuleAsync"/>.
    /// </summary>
    public WorkflowType ModeForShortcut(WorkflowType type, TargetApp? app)
    {
        if (type != WorkflowType.TapTalk || app is null) return type;
        var rule = Settings.AppModeRules.FirstOrDefault(r =>
            string.Equals(r.ProcessName, app.ProcessName, StringComparison.OrdinalIgnoreCase));
        return rule is not null && IsWorkflowAvailable(rule.Mode) ? rule.Mode : type;
    }

    /// <summary>
    /// Website rules need the browser's address, which takes a moment to read. The dictation
    /// starts right away and switches mode once the address is known; a website rule wins
    /// over the rule for its browser.
    /// </summary>
    private async Task ApplyWebsiteRuleAsync(DictationWorkflow workflow, TargetApp app)
    {
        if (Settings.WebsiteModeRules.Count == 0 || !FocusedFieldReader.IsBrowser(app.ProcessName)) return;
        var host = await FocusedFieldReader.WebHostAsync(app.Window, app.ProcessId, TimeSpan.FromMilliseconds(600));
        if (host is null || ActiveWorkflow != workflow) return;
        var rule = Settings.WebsiteModeRules
            .Where(r => WebsiteHost.Matches(host, r.Host))
            .OrderByDescending(r => r.Host.Length)
            .FirstOrDefault();
        if (rule is not null && IsWorkflowAvailable(rule.Mode))
        {
            workflow.Retarget(rule.Mode, explicitChoice: false);
        }
    }

    public void StopCurrentWorkflow() => ActiveWorkflow?.Stop();

    public void ResetCurrentWorkflow()
    {
        // NEIF-Anpassung
        AbandonCancelGesture("the dictation was reset");
        ActiveWorkflow?.Reset();
        _audioMuter.RestoreIfNeeded();
        ClaudeSpeakHold.Release(); // NEIF-Anpassung
        ActiveWorkflow = null;
        _activePasteTarget = null;
        _activeLaunchSource = WorkflowLaunchSource.Manual;
        _statusReset?.Cancel();
        _workflowCleanup?.Cancel();
        Status = TrayStatus.IdleStatus;
        Page = PopoverPage.Main;
    }

    // Sleep, a locked screen or a remote session can invalidate the waiting microphone stream.
    private void OnPowerModeChanged(object? sender, Microsoft.Win32.PowerModeChangedEventArgs e)
    {
        if (e.Mode == Microsoft.Win32.PowerModes.Resume) Microphone.Prepare(Settings.MicrophoneDeviceId);
    }

    private void OnSessionSwitch(object? sender, Microsoft.Win32.SessionSwitchEventArgs e)
    {
        if (e.Reason is Microsoft.Win32.SessionSwitchReason.SessionUnlock or Microsoft.Win32.SessionSwitchReason.ConsoleConnect
            or Microsoft.Win32.SessionSwitchReason.RemoteConnect)
        {
            Microphone.Prepare(Settings.MicrophoneDeviceId);
        }
    }

    /// <summary>Gives the PC its sound and clipboard back, e.g. when Blitztext quits mid-recording.</summary>
    public void Shutdown()
    {
        Microsoft.Win32.SystemEvents.PowerModeChanged -= OnPowerModeChanged;
        Microsoft.Win32.SystemEvents.SessionSwitch -= OnSessionSwitch;
        _mute?.Cancel();
        _audioMuter.RestoreIfNeeded();
        ClaudeSpeakHold.Release(); // NEIF-Anpassung
        // NEIF-Anpassung
        AbandonCancelGesture("Blitztext quits");
        ActiveWorkflow?.Reset();
        Clipboard.SettleNow();
        _settingsStore.Flush();
        Hotkeys.Dispose();
        StopCodewordOnShutdown(); // NEIF-Anpassung
        Microphone.Dispose();
        Transcription.Dispose();
    }

    private void HandleWorkflowOutput(DictationWorkflow workflow, string dictated)
    {
        if (ActiveWorkflow != workflow) return;
        // NEIF-Anpassung: transcription started at the first key release; the paste waits for the gesture.
        if (_cancelGesture is { IsDecided: false } && _cancelGestureWorkflow == workflow)
        {
            _heldOutput = dictated;
            return;
        }
        var text = dictated;
        // The AI modes shape their own paragraphs; word-for-word dictation gets them here.
        if (Settings.AutomaticParagraphs && workflow.Type == WorkflowType.TapTalk)
        {
            text = TranscriptParagraphService.Format(text, TranscriptionSettings.Language);
        }
        History.Add(text, workflow.Type);
        OnPropertyChanged(nameof(LastHistoryEntry));
        var output = text;
        if (Settings.FitToSurroundingText)
        {
            if (_activeField is { } field)
            {
                output = InsertionFitter.Fit(text, field.TextBefore, field.TextAfter);
            }
            else if (_lastPaste is { } last && _activePasteTarget?.Window == last.Window
                && DateTime.UtcNow - last.At < LastPasteMemory && Hotkeys.IsRunning && Hotkeys.CountsClicks && Hotkeys.UserInput == last.UserInput)
            {
                // The field could not be read and nothing was typed or clicked since: the cursor most likely
                // still sits behind the last dictation. Only the space and a capital, no lowercasing on a guess.
                var fitted = InsertionFitter.Fit(text, last.Text, "");
                var start = fitted.Length - fitted.TrimStart().Length;
                var original = text.TrimStart();
                output = start < fitted.Length && original.Length > 0 && char.IsLower(fitted[start]) && char.IsUpper(original[0])
                    ? fitted[..start] + original[0] + fitted[(start + 1)..]
                    : fitted;
            }
        }
        _lastPaste = null;
        // NEIF-Anpassung: dictations may get an automatic Enter in Claude Code.
        _ = PasteAtCursorAsync(output, _activePasteTarget, isDictation: true);
        ScheduleWhatsNewAfterDictation();
        if (_activeLaunchSource == WorkflowLaunchSource.HotkeyBackground) Page = PopoverPage.Main;
        ScheduleWorkflowCleanup(workflow, TimeSpan.FromSeconds(1.05));
    }

    private void HandleWorkflowPhaseChange(WorkflowPhase phase, DictationWorkflow workflow)
    {
        if (ActiveWorkflow != workflow) return;
        _statusReset?.Cancel();
        // An ended or failed dictation gives the sound back; a finished one already did in CaptureEnded.
        if (phase is not WorkflowPhase.Running)
        {
            _mute?.Cancel();
            _audioMuter.RestoreIfNeeded();
            ClaudeSpeakHold.Release(); // NEIF-Anpassung
        }
        OnPropertyChanged(nameof(CurrentPhase));

        switch (phase)
        {
            case WorkflowPhase.Idle:
                Status = TrayStatus.IdleStatus;
                break;
            case WorkflowPhase.Running running:
                Status = running.Message switch
                {
                    DictationWorkflow.MicrophoneLostWaiting => new TrayStatus.Failure(workflow.Type),
                    _ when workflow.IsRecording => new TrayStatus.Recording(workflow.Type),
                    _ => new TrayStatus.Processing(workflow.Type),
                };
                // Shortcut users never see the window; a long model load would look like a hang.
                if (running.Message == LocalTranscriptionService.SlowPreparationMessage && !IsPopoverShown)
                {
                    Page = PopoverPage.Workflow;
                    ShowPopoverRequested?.Invoke();
                }
                break;
            case WorkflowPhase.Done:
                Status = new TrayStatus.Success(workflow.Type);
                break;
            case WorkflowPhase.Error error:
                Status = new TrayStatus.Failure(workflow.Type);
                Log.Info($"Dictation ended with an error: {error.Message}");
                if (_activeLaunchSource == WorkflowLaunchSource.HotkeyBackground)
                {
                    // Errors other than an empty recording get a visible explanation.
                    if (error.Message != DictationWorkflow.NothingRecognized && !IsPopoverShown)
                    {
                        Page = PopoverPage.Workflow;
                        ShowPopoverRequested?.Invoke();
                    }
                    else
                    {
                        ActiveWorkflow = null;
                        _activePasteTarget = null;
                        Page = PopoverPage.Main;
                    }
                }
                ScheduleStatusReset(TimeSpan.FromSeconds(1.6));
                break;
        }
    }

    private void ScheduleWorkflowCleanup(DictationWorkflow workflow, TimeSpan delay)
    {
        _workflowCleanup?.Cancel();
        var cancel = new CancellationTokenSource();
        _workflowCleanup = cancel;
        _ = Task.Delay(delay, cancel.Token).ContinueWith(t =>
        {
            if (t.IsCanceled || ActiveWorkflow != workflow) return;
            workflow.Reset();
            ActiveWorkflow = null;
            _activePasteTarget = null;
            _activeLaunchSource = WorkflowLaunchSource.Manual;
            if (!IsPopoverShown) Page = PopoverPage.Main;
            Status = TrayStatus.IdleStatus;
        }, TaskScheduler.FromCurrentSynchronizationContext());
    }

    private void ScheduleStatusReset(TimeSpan delay)
    {
        var cancel = new CancellationTokenSource();
        _statusReset = cancel;
        _ = Task.Delay(delay, cancel.Token).ContinueWith(t =>
        {
            if (t.IsCanceled) return;
            if (ActiveWorkflow is null || !(ActiveWorkflow.Phase is WorkflowPhase.Running)) Status = TrayStatus.IdleStatus;
        }, TaskScheduler.FromCurrentSynchronizationContext());
    }

    /// <summary>Reads the target field in the background while recording starts; nothing is read when no setting needs it.</summary>
    private void ReadActiveField()
    {
        _fieldRead?.Cancel();
        _activeField = null;
        if (!(Settings.FitToSurroundingText || Settings.AiSeesFieldContext) || _activePasteTarget is not { } target) return;
        var cancel = new CancellationTokenSource();
        _fieldRead = cancel;
        _ = FocusedFieldReader.ReadAsync(target.ProcessId, TimeSpan.FromMilliseconds(800)).ContinueWith(t =>
        {
            if (cancel.IsCancellationRequested || !t.IsCompletedSuccessfully) return;
            _activeField = t.Result;
            if (t.Result is null) Log.Info($"Text around the cursor not readable in {target.ProcessName}");
        }, TaskScheduler.FromCurrentSynchronizationContext());
    }

    // MARK: - Shortcuts

    private void HandleHotkey(HotkeyEvent hotkeyEvent)
    {
        switch (hotkeyEvent.Kind)
        {
            case HotkeyEventKind.Down:
                HotkeyDown(hotkeyEvent);
                break;
            case HotkeyEventKind.Up:
                if (Settings.HotkeyMode != HotkeyMode.Hold) return;
                if (ActiveWorkflow is { } active && active.StartedByPress == hotkeyEvent.Press && active.IsRecording)
                {
                    // NEIF-Anpassung: the transcription starts right away; the paste waits for the cancel gesture.
                    if (Settings.CancelGestureEnabled && hotkeyEvent.ReleaseFollows) BeginCancelGesture(active, hotkeyEvent);
                    active.Stop();
                }
                break;
            // NEIF-Anpassung: the remaining keys of the shortcut went up.
            case HotkeyEventKind.Released:
                if (_cancelGesture is { IsDecided: false } gesture && _cancelGesturePress == hotkeyEvent.Press)
                {
                    gesture.AllKeysReleased(Seconds(hotkeyEvent.Timestamp));
                    FinishCancelGesture(gesture);
                }
                break;
            case HotkeyEventKind.Upgrade:
                if (ActiveWorkflow is { } upgraded && upgraded.StartedByPress == hotkeyEvent.Press && upgraded.IsRecording
                    && IsWorkflowAvailable(hotkeyEvent.Type))
                {
                    upgraded.Retarget(hotkeyEvent.Type, explicitChoice: true);
                }
                break;
            case HotkeyEventKind.Cancel:
                if (ActiveWorkflow is { } cancelled && cancelled.StartedByPress == hotkeyEvent.Press && cancelled.IsRecording)
                {
                    // Not a dictation but another shortcut, e.g. Strg+Win+→.
                    cancelled.Reset();
                    ResetCurrentWorkflow();
                }
                break;
            case HotkeyEventKind.Escape:
                if (ActiveWorkflow is { IsRecording: true } recording && Settings.HotkeyMode == HotkeyMode.Toggle)
                {
                    recording.Stop();
                }
                break;
        }
    }

    private void HotkeyDown(HotkeyEvent hotkeyEvent)
    {
        // In toggle mode, any mode's shortcut finishes the current recording.
        if (Settings.HotkeyMode == HotkeyMode.Toggle && ActiveWorkflow is { } active && active.Phase is WorkflowPhase.Running)
        {
            // A second stop during transcription would cancel its result.
            if (active.IsRecording) active.Stop();
            return;
        }

        var target = TargetApp.CaptureForeground();
        var mode = ModeForShortcut(hotkeyEvent.Type, target);
        _shortcutModes[hotkeyEvent.Type] = mode;

        if (!IsWorkflowAvailable(mode))
        {
            // Missing model or AI setup: say so instead of silently ignoring the shortcut.
            if (IsPopoverShown) return;
            PreparePopoverPresentation();
            if (Page != PopoverPage.WhatsNew) Page = PopoverPage.Main;
            ShowPopoverRequested?.Invoke();
            return;
        }

        StartWorkflow(mode, WorkflowLaunchSource.HotkeyBackground, hotkeyEvent.Press, hotkeyEvent.Timestamp);
        if (hotkeyEvent.Type == WorkflowType.TapTalk && ActiveWorkflow is { } started && target is not null)
        {
            _ = ApplyWebsiteRuleAsync(started, target);
        }
    }

    // MARK: - Cancel gesture

    // NEIF-Anpassung: cancel gesture in hold mode.

    private static double Seconds(long timestamp) => timestamp / (double)Stopwatch.Frequency;

    private static double Now => Seconds(Stopwatch.GetTimestamp());

    private void BeginCancelGesture(DictationWorkflow workflow, HotkeyEvent up)
    {
        AbandonCancelGesture("a new key release started another one");
        if (Settings.ValidCancelGestureMilliseconds is not { } milliseconds)
        {
            Log.Error($"Cancel gesture off for this dictation: cancelGestureMilliseconds {Settings.CancelGestureMilliseconds} "
                + $"is outside {AppSettings.MinCancelGestureMilliseconds}..{AppSettings.MaxCancelGestureMilliseconds}");
            return;
        }
        var gesture = new HoldCancelGesture(Seconds(up.Timestamp), milliseconds / 1000.0);
        _cancelGesture = gesture;
        _cancelGestureWorkflow = workflow;
        _cancelGesturePress = up.Press;
        _heldOutput = null;
        var clock = new CancellationTokenSource();
        _cancelGestureClock = clock;
        CancelGestureStarted?.Invoke(TimeSpan.FromSeconds(Math.Max(0, gesture.CancelAt - Now)));
        RunCancelGestureClock(gesture, clock.Token);
    }

    /// <summary>Cancels once the time runs out with keys still held; a release decides first through <see cref="HotkeyEventKind.Released"/>.</summary>
    private async void RunCancelGestureClock(HoldCancelGesture gesture, CancellationToken token)
    {
        try
        {
            while (_cancelGesture == gesture && !gesture.IsDecided)
            {
                var wait = gesture.CancelAt - Now;
                // Timers may wake a little early; check again rather than cancel too soon.
                if (wait > 0) await Task.Delay(TimeSpan.FromSeconds(wait) + TimeSpan.FromMilliseconds(5), token);
                if (_cancelGesture != gesture || gesture.IsDecided) return;
                if (gesture.Update(Now) == HoldCancelGesture.State.Cancelled)
                {
                    FinishCancelGesture(gesture);
                    return;
                }
            }
        }
        catch (OperationCanceledException)
        {
            // Abandoned or decided by the release; nothing left to do.
        }
    }

    private void FinishCancelGesture(HoldCancelGesture gesture)
    {
        if (_cancelGesture != gesture) return;
        var workflow = _cancelGestureWorkflow;
        var held = _heldOutput;
        ClearCancelGesture();
        var cancelled = gesture.Current == HoldCancelGesture.State.Cancelled;
        CancelGestureEnded?.Invoke(cancelled);
        if (cancelled)
        {
            Log.Info("Dictation cancelled by key gesture");
            if (workflow is not null && ActiveWorkflow == workflow) ResetCurrentWorkflow();
            return;
        }
        Log.Info($"Cancel gesture: all keys up after {(Now - gesture.FirstReleaseAt) * 1000:F0} ms, the dictation goes ahead");
        if (held is not null && workflow is not null) HandleWorkflowOutput(workflow, held);
    }

    /// <summary>Ends an undecided gesture without a decision; a held text is dropped and that is logged.</summary>
    private void AbandonCancelGesture(string reason)
    {
        if (_cancelGesture is null) return;
        var held = _heldOutput is not null;
        ClearCancelGesture();
        CancelGestureEnded?.Invoke(false);
        Log.Info($"Cancel gesture abandoned: {reason}" + (held ? "; the finished dictation is not pasted" : ""));
    }

    private void ClearCancelGesture()
    {
        _cancelGestureClock?.Cancel();
        _cancelGestureClock = null;
        _cancelGesture = null;
        _cancelGestureWorkflow = null;
        _heldOutput = null;
    }

    // MARK: - Model download

    public async void InstallSelectedLocalModel()
    {
        if (IsDownloadingLocalModel) return;
        var model = SelectedModel;
        LocalModelDownloadProgress = 0;
        LocalModelDownloadStatusText = "Download startet ...";
        LocalModelDownloadErrorText = null;
        try
        {
            var progress = new Progress<double>(value =>
            {
                var clamped = Math.Clamp(value, 0, 1);
                LocalModelDownloadProgress = clamped;
                LocalModelDownloadStatusText = clamped >= 0.95 && model.ArchiveFolder is not null
                    ? "Wird entpackt und geprüft ..."
                    : $"Download {(int)(clamped * 100)} %";
            });
            await Installer.InstallAsync(model, progress);
            LocalModelDownloadProgress = null;
            LocalModelDownloadStatusText = $"{model.DisplayName} ist installiert.";
            LocalModelDownloadErrorText = null;
            UpdateSettings(s => s.App.SelectedLocalTranscriptionModelName = model.Id);
            _ = Transcription.PrepareAsync(model.Id).ContinueWith(_ => { }, TaskScheduler.Default);
        }
        catch (ModelInstallException ex)
        {
            LocalModelDownloadProgress = null;
            LocalModelDownloadStatusText = null;
            LocalModelDownloadErrorText = ex.Message;
        }
        catch (Exception ex)
        {
            Log.Error("Model install failed: " + ex);
            LocalModelDownloadProgress = null;
            LocalModelDownloadStatusText = null;
            LocalModelDownloadErrorText = "Download fehlgeschlagen: " + ex.Message;
        }
        RaiseComputed();
    }

    public void RemoveModel(LocalModelInfo model)
    {
        Transcription.Unload();
        try
        {
            Models.Remove(model);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            LocalModelDownloadErrorText = "Modell konnte nicht gelöscht werden: " + ex.Message;
        }
        RaiseComputed();
    }

    private void PrewarmLocalTranscriptionIfNeeded()
    {
        if (!SelectedModelIsInstalled) return;
        var id = SelectedModel.Id;
        _ = Task.Run(async () =>
        {
            try { await Transcription.PrepareAsync(id); }
            catch (Exception ex) { Log.Error("Prewarm failed: " + ex.Message); }
        });
    }

    // MARK: - Clipboard and paste

    public void CopyToClipboard(string text) => Clipboard.Copy(text);

    public void PasteFromHistory(TranscriptHistoryEntry entry) => _ = PasteAtCursorAsync(entry.Text, _lastPopoverPasteTarget);

    /// <summary>
    /// Brings the target back when needed, then pastes with Ctrl+V. With
    /// <see cref="AppSettings.RestoreClipboardAfterPaste"/> the previous clipboard comes back once the
    /// target app has read the text. When pasting is impossible, the text stays on the clipboard.
    /// </summary>
    /// <param name="isDictation">NEIF-Anpassung: a dictation may get an automatic Enter in Claude Code.</param>
    internal async Task PasteAtCursorAsync(string text, TargetApp? target, bool isDictation = false)
    {
        if (IsPopoverShown)
        {
            // Still the foreground process: allowed to hand the focus back.
            target?.Activate();
            DismissPopoverRequested?.Invoke();
        }

        if (target is not null && ElevationCheck.IsElevated(target.ProcessId) && !ElevationCheck.IsCurrentProcessElevated)
        {
            // Windows blocks input into apps that run as administrator.
            CopyToClipboard(text);
            PasteHint = $"{target.AppName} läuft als Administrator. Der Text liegt in der Zwischenablage (Strg+V).";
            Status = new TrayStatus.Failure(ActiveWorkflow?.Type);
            return;
        }

        for (var attempts = PasteRetryInitialAttempts; attempts >= 0; attempts--)
        {
            var foreground = TargetApp.ForegroundProcessId();
            if (target is not null)
            {
                if (foreground == target.ProcessId)
                {
                    await PerformPasteAsync(text, isDictation);
                    return;
                }
                target.Activate();
            }
            else if (foreground != 0 && foreground != (uint)Environment.ProcessId)
            {
                await PerformPasteAsync(text, isDictation);
                return;
            }
            var delay = attempts switch { >= 16 => 15, >= 8 => 25, _ => 40 };
            await Task.Delay(delay);
        }
        // The target never came to the front: keep the text available for a manual paste.
        CopyToClipboard(text);
        PasteHint = "Der Text liegt in der Zwischenablage (Strg+V).";
    }

    private async Task PerformPasteAsync(string text, bool isDictation)
    {
        // Win or Alt of the shortcut may still be down; Win+Strg+V would open the sound panel.
        await InputSender.WaitForModifiersReleasedAsync(TimeSpan.FromSeconds(1.5));
        var foreground = TargetApp.CaptureForeground();
        _lastPaste = foreground is null ? null : (foreground.Window, text, DateTime.UtcNow, Hotkeys.UserInput);
        // NEIF-Anpassung: Enter after the paste, only in Claude Code.
        var enterTarget = isDictation && Settings.AutoEnterInClaudeCode ? AutoEnterTarget(foreground) : null;
        if (Settings.RestoreClipboardAfterPaste)
        {
            Clipboard.Paste(text, InputSender.SendPaste,
                enterTarget is { } claude ? outcome => PressEnterAfterPaste(claude.Window, claude.UserInput, outcome) : null);
        }
        else
        {
            Clipboard.Copy(text);
            InputSender.SendPaste();
            if (enterTarget is not null)
            {
                // Only the delayed clipboard rendering tells when the terminal has read the text.
                Log.Info("Auto-Enter skipped: with \"Zwischenablage danach wiederherstellen\" off the paste cannot be confirmed");
            }
        }
    }

    // MARK: - Auto-Enter

    // NEIF-Anpassung: automatic Enter after a dictation, only in Claude Code (see AutoEnter).

    /// <summary>The window pasted into when it is Claude Code, with the user input count at the paste; else null.</summary>
    private (IntPtr Window, long UserInput)? AutoEnterTarget(TargetApp? foreground)
    {
        if (foreground is null)
        {
            Log.Info("Auto-Enter: no window in front at the paste, no Enter");
            return null;
        }
        if (!string.Equals(foreground.ProcessName, "windowsterminal.exe", StringComparison.OrdinalIgnoreCase))
        {
            Log.Info($"Auto-Enter: target is {foreground.ProcessName}, not Windows Terminal, no Enter");
            return null;
        }
        var title = Interop.NativeMethods.WindowTitle(foreground.Window);
        if (!AutoEnter.IsClaudeCodeTerminal(foreground.ProcessName, title))
        {
            Log.Info($"Auto-Enter: Windows Terminal without Claude Code status in the title '{title}', no Enter");
            return null;
        }
        Log.Info($"Auto-Enter: armed for Claude Code '{title}', Enter follows once the paste has settled");
        return (foreground.Window, Hotkeys.UserInput);
    }

    /// <summary>Runs once the clipboard service saw the terminal read the text and the reads went quiet.</summary>
    private void PressEnterAfterPaste(IntPtr window, long userInputAtPaste, ClipboardPasteService.PasteOutcome outcome)
    {
        var foreground = TargetApp.CaptureForeground();
        var sameWindow = foreground is not null && foreground.Window == window;
        var title = sameWindow ? Interop.NativeMethods.WindowTitle(window) : "";
        var decision = AutoEnter.AfterPaste(
            outcome.Tracked,
            outcome.ReadCount,
            outcome.SettledEarly,
            userActedSince: Hotkeys.UserInput != userInputAtPaste,
            sameWindowInFront: sameWindow,
            stillClaudeCode: sameWindow && AutoEnter.IsClaudeCodeTerminal(foreground!.ProcessName, title));
        if (!decision.PressEnter)
        {
            Log.Info($"Auto-Enter: no Enter, {decision.Reason}");
            return;
        }
        if (!InputSender.SendEnter())
        {
            Log.Error($"Auto-Enter: Windows did not accept the Enter key for '{title}'");
            return;
        }
        Log.Info($"Auto-Enter: pressed Enter in '{title}' ({outcome.ReadCount} reads)");
    }

    // MARK: - Popover

    public void PreparePopoverPresentation()
    {
        _lastPopoverPasteTarget = TargetApp.CaptureForeground() ?? _lastPopoverPasteTarget;
        History.Prune();
        OnPropertyChanged(nameof(LastHistoryEntry));
        RaiseComputed();
        if (ActiveWorkflow is { } workflow && workflow.Phase.IsActive)
        {
            Page = PopoverPage.Workflow;
        }
        else if (ShouldShowOnboarding)
        {
            Page = PopoverPage.Onboarding;
            MarkOnboardingSeen();
        }
        else if (HasUnseenWhatsNew)
        {
            Page = PopoverPage.WhatsNew;
        }
        else if (Page is PopoverPage.Workflow or PopoverPage.Onboarding)
        {
            Page = PopoverPage.Main;
        }
    }

    public void PopoverClosed()
    {
        IsPopoverShown = false;
        switch (CurrentPhase)
        {
            case WorkflowPhase.Done or WorkflowPhase.Error:
                ResetCurrentWorkflow();
                break;
            default:
                // Keep a running file transcription visible for the next opening.
                if (Page == PopoverPage.AudioFile && AudioFile.IsWorking) break;
                if (ActiveWorkflow?.Phase.IsActive == true) break;
                Page = PopoverPage.Main;
                break;
        }
    }

    public void RequestChooseAudioFile() => ChooseAudioFileRequested?.Invoke();

    public void MarkOnboardingSeen()
    {
        if (Settings.HasSeenOnboarding) return;
        UpdateSettings(s => s.App.HasSeenOnboarding = true);
        // New installs get the onboarding, not the release note on top.
        MarkWhatsNewSeen();
    }

    // MARK: - What's new

    public bool HasUnseenWhatsNew => Settings.HasSeenOnboarding && Settings.LastSeenWhatsNewVersion != WhatsNew.Version;

    public void MarkWhatsNewSeen()
    {
        _whatsNew?.Cancel();
        if (Settings.LastSeenWhatsNewVersion == WhatsNew.Version) return;
        UpdateSettings(s => s.App.LastSeenWhatsNewVersion = WhatsNew.Version);
        OnPropertyChanged(nameof(HasUnseenWhatsNew));
    }

    /// <summary>
    /// People who only dictate via shortcut never open the window. Show the note once, after
    /// the first dictation has been pasted, unless the next one already started.
    /// </summary>
    private void ScheduleWhatsNewAfterDictation()
    {
        if (!HasUnseenWhatsNew || _activeLaunchSource != WorkflowLaunchSource.HotkeyBackground || _whatsNew is not null) return;
        var cancel = new CancellationTokenSource();
        _whatsNew = cancel;
        _ = Task.Delay(2500, cancel.Token).ContinueWith(t =>
        {
            _whatsNew = null;
            if (t.IsCanceled || !HasUnseenWhatsNew || IsPopoverShown || ActiveWorkflow?.Phase.IsActive == true) return;
            Page = PopoverPage.WhatsNew;
            ShowPopoverRequested?.Invoke();
        }, TaskScheduler.FromCurrentSynchronizationContext());
    }

    // MARK: - Data removal

    /// <summary>Deletes settings, history, API keys and models; used before uninstalling.</summary>
    public string? DeleteAllLocalData()
    {
        try
        {
            foreach (var provider in AIProviders.All) ApiKeys.Delete(provider);
            History.Clear();
            StopCodewordOnShutdown(); // NEIF-Anpassung: frees the models before they are deleted
            Transcription.Unload();
            LaunchAtLoginService.SetEnabled(false);
            if (Directory.Exists(AppPaths.ModelsDirectory)) Directory.Delete(AppPaths.ModelsDirectory, recursive: true);
            if (File.Exists(AppPaths.SettingsFile)) File.Delete(AppPaths.SettingsFile);
            // NEIF-Anpassung: the enrolled voice is personal data too.
            if (File.Exists(VoiceProfilePath)) File.Delete(VoiceProfilePath);
            AiKeyRevision++;
            return null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return "Nicht alles konnte gelöscht werden: " + ex.Message;
        }
    }

    protected override void OnPropertyChanged(PropertyChangedEventArgs e)
    {
        base.OnPropertyChanged(e);
        if (e.PropertyName == nameof(ActiveWorkflow)) OnPropertyChanged(nameof(CurrentPhase));
    }
}

/// <summary>What changed in this release. Shown once per <see cref="Version"/>.</summary>
public static class WhatsNew
{
    public const string Version = "1.0";

    public sealed record Item(string Glyph, string Title, string Detail);

    public static readonly Item[] Items =
    [
        new("", "Blitztext Windows",
            "Strg + Win halten, sprechen, loslassen. Die Spracherkennung läuft auf diesem PC, der Text landet direkt am Cursor."),
        new("", "Aufnahme sichtbar",
            "Unten am Bildschirm zeigt eine kleine lila Anzeige, dass Blitztext zuhört. Sie bewegt sich mit deiner Stimme, ein Klick stoppt die Aufnahme."),
    ];
}
