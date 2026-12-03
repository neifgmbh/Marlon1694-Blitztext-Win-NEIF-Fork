using Blitztext.Core.Codeword;
using Blitztext.Core.Settings;
using Blitztext.Speech;
using Blitztext.Windows.Services;
using CommunityToolkit.Mvvm.ComponentModel;

namespace Blitztext.Windows.App;

// NEIF-Anpassung: codeword mode ("Computer <session>" ... "Over") and voice enrollment, see
// CodewordListener. The listener runs only with the setting on, an enrolled voice and the models.

public sealed partial class AppState
{
    private CodewordListener? _codeword;
    // Starts and stops of the listener run one after another, never side by side.
    private readonly SemaphoreSlim _codewordGate = new(1, 1);

    /// <summary>What the codeword mode does right now; null while it is off.</summary>
    [ObservableProperty] private string? _codewordStatus;

    [ObservableProperty] private bool _isEnrollingVoice;

    /// <summary>On the UI thread: what the recording pill should show for the codeword mode.</summary>
    public event Action<CodewordIndicatorState>? CodewordIndicated;

    /// <summary>Progress or result of the voice enrollment; null before one.</summary>
    [ObservableProperty] private string? _voiceEnrollmentStatus;

    /// <summary>Input level 0…1 of the codeword listener, for the pill's bars; 0 while it is off.</summary>
    public float CodewordLevel => _codeword?.Level ?? 0;

    /// <summary>Colour of the pill's bars in the codeword mode.</summary>
    public CodewordVoiceTone CodewordVoiceTone => _codeword?.VoiceTone ?? CodewordVoiceTone.Quiet;

    /// <summary>The enrolled voice, next to the settings.</summary>
    public static string VoiceProfilePath => Path.Combine(AppPaths.RoamingDirectory, "voice-profile.json");

    public bool HasVoiceProfile => File.Exists(VoiceProfilePath);

    private ClaudeInjectClient CodewordInject => new(string.IsNullOrWhiteSpace(Settings.CodewordInjectToolPath)
        ? ClaudeInjectClient.DefaultToolPath
        : Environment.ExpandEnvironmentVariables(Settings.CodewordInjectToolPath.Trim()))
    {
        DryRun = Settings.CodewordDryRun,
    };

    /// <summary>Restarts the listener when a setting it depends on changed.</summary>
    private void OnCodewordSettingsChanged(AppSettings before, AppSettings after)
    {
        if (before.CodewordModeEnabled == after.CodewordModeEnabled
            && before.CodewordVoiceThreshold.Equals(after.CodewordVoiceThreshold)
            && before.CodewordInjectToolPath == after.CodewordInjectToolPath
            && before.CodewordDryRun == after.CodewordDryRun
            && before.CodewordFollowUpSeconds == after.CodewordFollowUpSeconds
            && before.MicrophoneDeviceId == after.MicrophoneDeviceId
            && before.SelectedLocalTranscriptionModelName == after.SelectedLocalTranscriptionModelName)
        {
            return;
        }
        _ = RestartCodewordAsync();
    }

    /// <summary>Stops a running listener and starts it again when the mode is on.</summary>
    private async Task RestartCodewordAsync()
    {
        await _codewordGate.WaitAsync();
        try
        {
            await StopCodewordCoreAsync();
            if (!Settings.CodewordModeEnabled)
            {
                CodewordStatus = null;
                return;
            }
            if (IsEnrollingVoice) return;
            var setup = CodewordSetup(out var missing);
            if (setup is null)
            {
                Log.Error("Codeword: not started: " + missing);
                CodewordStatus = "Nicht aktiv: " + missing;
                return;
            }
            CodewordStatus = "Startet …";
            try
            {
                var listener = await Task.Run(() => CodewordListener.Start(setup));
                listener.StatusChanged += status => _ui.Post(_ => CodewordStatus = status, null);
                listener.Indicated += state => _ui.Post(_ => CodewordIndicated?.Invoke(state), null);
                _codeword = listener;
                CodewordStatus = listener.Status;
            }
            catch (Exception ex)
            {
                Log.Error($"Codeword: could not start: {ex.GetType().Name}: {ex.Message}");
                CodewordStatus = "Nicht aktiv: " + ex.Message;
            }
        }
        finally
        {
            _codewordGate.Release();
        }
    }

    private async Task StopCodewordCoreAsync()
    {
        if (_codeword is not { } listener) return;
        _codeword = null;
        await Task.Run(listener.Dispose);
        CodewordIndicated?.Invoke(CodewordIndicatorState.Hidden);
    }

    /// <summary>Everything the listener needs, or null with the reason in <paramref name="missing"/>.</summary>
    private CodewordListenerSetup? CodewordSetup(out string missing)
    {
        missing = "";
        if (!SelectedModelIsInstalled)
        {
            missing = $"Das Sprachmodell {SelectedModel.DisplayName} ist nicht installiert.";
            return null;
        }
        var speaker = LocalModelCatalog.SpeakerEmbedding;
        var vad = LocalModelCatalog.SileroVad;
        if (!Models.IsInstalled(speaker))
        {
            missing = "Das Modell für den Stimmfilter fehlt. Bitte die Stimme (neu) einlernen, das lädt es.";
            return null;
        }
        VoiceProfile? voice;
        try
        {
            voice = VoiceProfile.Load(VoiceProfilePath);
        }
        catch (Exception ex) when (ex is InvalidDataException or IOException or UnauthorizedAccessException)
        {
            missing = ex.Message;
            return null;
        }
        if (voice is null)
        {
            missing = "Noch keine Stimme eingelernt.";
            return null;
        }
        if (voice.ModelId != speaker.Id)
        {
            missing = "Die Stimme wurde mit einem anderen Modell eingelernt. Bitte neu einlernen.";
            return null;
        }
        var modelId = SelectedModel.Id;
        return new CodewordListenerSetup
        {
            MicrophoneDeviceId = Settings.MicrophoneDeviceId,
            VadModelPath = Models.PathOf(vad, vad.Files[0].Name),
            SpeakerModelPath = Models.PathOf(speaker, speaker.Files[0].Name),
            Voice = voice,
            VoiceThreshold = Settings.CodewordVoiceThreshold,
            FollowUpWindow = Conversation.FollowUpWindow(Settings.CodewordFollowUpSeconds),
            Inject = CodewordInject,
            Transcribe = (samples, isDictation, session) => TranscribeForCodeword(samples, modelId, isDictation, session),
            IsDictating = () => ActiveWorkflow is { IsRecording: true },
        };
    }

    // Runs on the listener's thread and waits there; the model serializes its calls anyway.
    private string TranscribeForCodeword(float[] samples, string modelId, bool isDictation, string? session)
    {
        var context = string.IsNullOrWhiteSpace(Settings.SpeechContextClaudeCode) ? TextImprovementSettings.Context : Settings.SpeechContextClaudeCode;
        // NEIF-Anpassung: the running conversation of the target session (written by the ClaudeVoice hook voice-context.ps1).
        var conversation = session is null ? null : ConversationContext(session, isDictation);
        var language = string.IsNullOrWhiteSpace(TranscriptionSettings.Language) ? "auto" : TranscriptionSettings.Language;
        // The codeword and closing words as vocabulary, so they come out spelled the way the parser reads them.
        var hints = new SpeechHints([.. TextImprovementSettings.ProtectedTerms, .. CodewordParser.Vocabulary], context, language, conversation ?? "");
        // NEIF-Anpassung: set here too — otherwise only a hotkey dictation sets it, and after a start codeword dictations were not kept.
        Transcription.KeepRecordingsDirectory = KeepRecordingsDirectory();
        try
        {
            return Transcription.TranscribeAsync(samples, modelId, hints: hints, keepRecording: isDictation).GetAwaiter().GetResult();
        }
        catch (LocalTranscriptionException ex) when (ex.Message == LocalTranscriptionService.NoTextMessage)
        {
            // No text is an answer here (noise, a cough), not a failure.
            return "";
        }
    }

    // NEIF-Anpassung: hooks\voice-context\<session>.txt, the last exchanges of that Claude Code session; null when there is
    // none. A file that cannot be read is logged and left out: the dictation still works with the fixed context.
    private string? ConversationContext(string session, bool logSize)
    {
        // Session names are short (letter + digit); anything else must not become part of a path.
        if (!System.Text.RegularExpressions.Regex.IsMatch(session, "^[A-Z][0-9]$")) return null;
        var path = Path.Combine(ClaudeSessionDirectory.HooksDirectory, "voice-context", session + ".txt");
        try
        {
            if (!File.Exists(path)) return null;
            var text = File.ReadAllText(path).Trim();
            if (text.Length == 0) return null;
            if (logSize) Log.Info($"Codeword: conversation context of {session} for the recognition: {text.Length} characters.");
            return text;
        }
        catch (IOException ex)
        {
            Log.Error($"Codeword: conversation context {path} not readable ({ex.Message}), recognizing without it.");
            return null;
        }
        catch (UnauthorizedAccessException ex)
        {
            Log.Error($"Codeword: conversation context {path} not readable ({ex.Message}), recognizing without it.");
            return null;
        }
    }

    /// <summary>
    /// Records <see cref="VoiceEnrollment.RecordingLength"/> of the user and stores the voice. Loads
    /// the voice filter's model first if needed. The listener pauses meanwhile.
    /// </summary>
    public async Task EnrollVoiceAsync()
    {
        if (IsEnrollingVoice) return;
        IsEnrollingVoice = true;
        await _codewordGate.WaitAsync();
        try
        {
            await StopCodewordCoreAsync();
            CodewordStatus = Settings.CodewordModeEnabled ? "Pausiert, während die Stimme eingelernt wird." : null;

            var speaker = LocalModelCatalog.SpeakerEmbedding;
            if (!Models.IsInstalled(speaker))
            {
                VoiceEnrollmentStatus = $"Lade das Modell für den Stimmfilter ({speaker.Rating.SizeLabel}) …";
                await Installer.InstallAsync(speaker);
            }

            var samples = await RecordForEnrollmentAsync();
            VoiceEnrollmentStatus = "Stimme wird ausgewertet …";
            var vad = LocalModelCatalog.SileroVad;
            var profile = await Task.Run(() =>
            {
                using var embedder = new SpeakerEmbedder(Models.PathOf(speaker, speaker.Files[0].Name));
                return VoiceEnrollment.CreateProfile(samples, Models.PathOf(vad, vad.Files[0].Name), embedder);
            });
            profile.Save(VoiceProfilePath);
            Log.Info($"Codeword: voice enrolled from {profile.SpeechSeconds:F1} s of speech ({profile.Embedding.Length} values).");
            VoiceEnrollmentStatus = $"Stimme eingelernt ({profile.SpeechSeconds:F0} s Sprache).";
        }
        catch (Exception ex)
        {
            Log.Error($"Codeword: voice enrollment failed: {ex.GetType().Name}: {ex.Message}");
            VoiceEnrollmentStatus = "Einlernen fehlgeschlagen: " + ex.Message;
        }
        finally
        {
            IsEnrollingVoice = false;
            _codewordGate.Release();
            OnPropertyChanged(nameof(HasVoiceProfile));
        }
        await RestartCodewordAsync();
    }

    private async Task<float[]> RecordForEnrollmentAsync()
    {
        var samples = new List<float>();
        var failed = new TaskCompletionSource<Exception>(TaskCreationOptions.RunContinuationsAsynchronously);
        using (SharedCapture.Start(
            Settings.MicrophoneDeviceId,
            chunk => { lock (samples) samples.AddRange(chunk); },
            error => { if (error is not null) failed.TrySetResult(error); }))
        {
            var length = (int)VoiceEnrollment.RecordingLength.TotalSeconds;
            for (var left = length; left > 0; left--)
            {
                VoiceEnrollmentStatus = $"Bitte jetzt normal sprechen, z. B. etwas vorlesen … noch {left} s";
                var tick = Task.Delay(1000);
                if (await Task.WhenAny(tick, failed.Task) == failed.Task)
                {
                    var error = failed.Task.Result;
                    throw new InvalidOperationException("Das Mikrofon ist ausgefallen: " + error.Message, error);
                }
            }
        }
        lock (samples) return samples.ToArray();
    }

    private void StopCodewordOnShutdown()
    {
        var listener = _codeword;
        _codeword = null;
        listener?.Dispose();
    }
}
