using System.Net;
using System.Security.Cryptography;

namespace Blitztext.Speech.Tests;

// NEIF-Anpassung: guards against text invented on silence, and the Qwen3-ASR catalog entry.
public class HintEchoGuardTests
{
    private static readonly string[] Terms =
    [
        "PyTorch", "TensorFlow", "Blazor", "ASP.NET Core", "MongoDB", "Redis", "NuGet", "Claude Code",
        "Pull-Request", "Kubernetes", "Docker", "async", "await", "Git-Subtree", "Commit", "NxResult",
    ];

    private const string Context =
        "Diktat an Claude Code, ein KI-Programmierassistent. Firma NEIF GmbH (E-Commerce). "
        + "Gesprächspartner ist ein C#-/.NET-Entwickler; Themen: Blazor, MongoDB, Git, Amazon, eBay.";

    private static readonly SpeechHints Hints = new(Terms, Context, "de");

    [Fact]
    public void TheWholeTermListIsAnEcho()
    {
        // What Qwen3-ASR wrote for 10 s of silence and of noise.
        Assert.True(HintEchoGuard.IsEcho(
            "PyTorch TensorFlow Blazor ASP.NET Core MongoDB Redis NuGet Claude Code Pull-Request Kubernetes Docker async await Git-Subtree Commit NxResult",
            Hints));
    }

    [Fact]
    public void PartOfTheTermListWithCommasIsAnEcho()
    {
        Assert.True(HintEchoGuard.IsEcho("Blazor, ASP.NET Core, MongoDB, Redis.", Hints));
    }

    [Fact]
    public void TheContextReadBackIsAnEcho()
    {
        Assert.True(HintEchoGuard.IsEcho("Diktat an Claude Code, ein KI-Programmierassistent. Firma NEIF GmbH.", Hints));
    }

    [Fact]
    public void ContextAndTermsTogetherAreAnEcho()
    {
        Assert.True(HintEchoGuard.IsEcho(
            "Diktat an Claude Code, ein KI-Programmierassistent. PyTorch, TensorFlow, Blazor, ASP.NET Core, MongoDB.",
            Hints));
    }

    [Fact]
    public void TermsInAnotherOrderAreAnEcho()
    {
        Assert.True(HintEchoGuard.IsEcho("Redis, Docker, PyTorch, NuGet, Kubernetes", Hints));
    }

    [Theory]
    [InlineData("Wir trainieren das neue Modell jetzt mit PyTorch statt mit TensorFlow.")]
    [InlineData("Die Bestellungen liegen in MongoDB, die Nachrichten laufen über Redis.")]
    [InlineData("Claude Code soll den Pull-Request prüfen, bevor wir ihn mergen.")]
    [InlineData("Die Methode ist async, und wir warten mit await auf das Ergebnis.")]
    [InlineData("Ich habe heute Morgen den Pull-Request für die MongoDB-Migration geprüft, die Tests mit PyTorch laufen grün, und Claude Code hat die Blazor-Komponente schon angepasst.")]
    [InlineData("Die NEIF GmbH ist im E-Commerce tätig, unsere Themen sind Blazor und MongoDB.")]
    [InlineData("Pushe das bitte auf GitHub.")]
    [InlineData("Blazor")]
    [InlineData("MongoDB und Redis")]
    public void RealDictationPasses(string text)
    {
        Assert.False(HintEchoGuard.IsEcho(text, Hints));
    }

    [Fact]
    public void ThreeTermsInAnotherOrderStillPass()
    {
        // Below MinimumListedTerms: a short list may well be meant.
        Assert.False(HintEchoGuard.IsEcho("Docker, Redis, PyTorch", Hints));
    }

    [Fact]
    public void WithoutHintsNothingIsAnEcho()
    {
        Assert.False(HintEchoGuard.IsEcho("PyTorch TensorFlow Blazor ASP.NET Core", null));
        Assert.False(HintEchoGuard.IsEcho("PyTorch TensorFlow Blazor ASP.NET Core", SpeechHints.None));
        Assert.False(HintEchoGuard.IsEcho("", Hints));
        Assert.False(HintEchoGuard.IsEcho(" ... ", Hints));
    }

    [Fact]
    public void WordsAreLowerCaseLettersAndDigits()
    {
        Assert.Equal(["asp", "net", "core", "c", "net", "entwickler", "über"], HintEchoGuard.Words("ASP.NET Core, C#-/.NET-Entwickler; ÜBER"));
    }

    [Fact]
    public void AShortAnswerFromTheConversationIsNoEcho()
    {
        // NEIF-Anpassung: answers reuse the words of the conversation; only terms and the fixed context count.
        var hints = Hints with { Conversation = "Nutzer: Das Over kommt nicht an. Assistent: Ich prüfe, warum das Over nicht ankommt." };
        Assert.False(HintEchoGuard.IsEcho("Das Over kommt nicht an.", hints));
        Assert.True(HintEchoGuard.IsEcho("Diktat an Claude Code, ein KI-Programmierassistent. Firma NEIF GmbH.", hints));
    }

    [Fact]
    public void AReadOutSentenceOfTheConversationIsAnEcho()
    {
        var hints = Hints with { Conversation = "Assistent: Ich habe im Log etwas gefunden: Seit dem Neustart speichert Blitztext die Aufnahmen nicht mehr." };
        Assert.True(HintEchoGuard.IsEcho("Seit dem Neustart speichert Blitztext die Aufnahmen nicht mehr.", hints));
    }
}

public class SpeechCheckCatalogTests
{
    [Fact]
    public void QwenIsACheckedDownloadWithTheSpeechCheck()
    {
        var qwen = LocalModelCatalog.QwenAsrGpu;
        Assert.Same(qwen, LocalModelCatalog.Find("qwen3-asr-1.7b-gpu"));
        Assert.Equal(SpeechEngineKind.QwenAsrGpu, qwen.Engine);
        Assert.Equal("sha256:034c557fe92ff8fcd9a9c041cbdaad347be0a86a58d3a348f63cf3f0180879d0", qwen.DownloadChecksum);
        Assert.Equal(1_517_290_464, qwen.DownloadSize);
        Assert.Equal(qwen.DownloadSize, qwen.Files[0].Size);
        Assert.Null(qwen.ArchiveFolder);
        Assert.Equal([LocalModelCatalog.SileroVad], qwen.Companions);
        Assert.Equal([LocalModelCatalog.SileroVad], LocalModelCatalog.WhisperTurboGpu.Companions);
        Assert.Equal([LocalModelCatalog.SileroVad], LocalModelCatalog.WhisperLargeGpu.Companions);
        Assert.Empty(LocalModelCatalog.Parakeet.Companions);
    }

    [Fact]
    public void TheSpeechCheckIsNoDictationModel()
    {
        var vad = LocalModelCatalog.SileroVad;
        Assert.DoesNotContain(vad, LocalModelCatalog.All);
        Assert.Equal(643_854, vad.DownloadSize);
        Assert.Equal(vad.DownloadSize, vad.Files[0].Size);
        Assert.Equal("sha256:" + vad.Files[0].Sha256, vad.DownloadChecksum);
    }

    [Fact]
    public async Task InstallingAModelBringsItsCompanionAndMissingCompanionsMeanNotInstalled()
    {
        var root = Path.Combine(Path.GetTempPath(), $"blitztext-models-{Guid.NewGuid()}");
        Directory.CreateDirectory(root);
        try
        {
            var companionData = Enumerable.Range(0, 1_200_000).Select(i => (byte)(i % 13)).ToArray();
            var modelData = Enumerable.Range(0, 1_500_000).Select(i => (byte)(i % 17)).ToArray();
            var companion = Single("test-vad", "https://example.invalid/vad.onnx", "vad.onnx", companionData);
            var model = Single("test-asr", "https://example.invalid/asr.gguf", "asr.gguf", modelData) with { Companions = [companion] };
            var handler = new UrlHandler(new()
            {
                [companion.DownloadUrl] = companionData,
                [model.DownloadUrl] = modelData,
            });
            var store = new ModelStore(Path.Combine(root, "store"));
            var installer = new ModelInstaller(store, new HttpClient(handler));

            await installer.InstallAsync(model);
            Assert.True(store.IsInstalled(model));
            Assert.True(store.IsInstalled(companion));
            Assert.Equal(2, handler.Requests.Count);

            // Without its companion the model is not installed; installing again fetches only that.
            store.Remove(companion);
            Assert.True(store.HasOwnFiles(model));
            Assert.False(store.IsInstalled(model));
            await installer.InstallAsync(model);
            Assert.True(store.IsInstalled(model));
            Assert.Equal([companion.DownloadUrl, model.DownloadUrl, companion.DownloadUrl], handler.Requests);
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    private static LocalModelInfo Single(string id, string url, string fileName, byte[] data)
    {
        var sha = Convert.ToHexString(SHA256.HashData(data)).ToLowerInvariant();
        return LocalModelCatalog.SileroVad with
        {
            Id = id,
            DownloadUrl = url,
            DownloadSize = data.Length,
            DownloadChecksum = "sha256:" + sha,
            Files = [new ModelFile(fileName, data.Length, sha)],
            Companions = [],
        };
    }

    private sealed class UrlHandler(Dictionary<string, byte[]> files) : HttpMessageHandler
    {
        public List<string> Requests { get; } = [];

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var url = request.RequestUri!.ToString();
            Requests.Add(url);
            var response = new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(files[url]) };
            return Task.FromResult(response);
        }
    }
}

/// <summary>
/// Silero VAD on real audio, when BLITZTEXT_TEST_MODELS holds silero-vad/silero_vad.onnx and
/// BLITZTEXT_TEST_AUDIO a de.wav (16 kHz mono); without them only silence and noise are skipped.
/// </summary>
public class SileroSpeechDetectorTests
{
    private static string? VadPath
    {
        get
        {
            var root = Environment.GetEnvironmentVariable("BLITZTEXT_TEST_MODELS");
            var path = root is null ? null : Path.Combine(root, "silero-vad", "silero_vad.onnx");
            return path is not null && File.Exists(path) ? path : null;
        }
    }

    [Fact]
    public void SilenceAndNoiseHoldNoSpeech()
    {
        if (VadPath is not { } path) return;
        using var detector = new SileroSpeechDetector(path);
        var random = new Random(1);
        var noise = Enumerable.Range(0, 160_000).Select(_ => (float)(random.NextDouble() - 0.5) * 0.1f).ToArray();
        Assert.True(detector.SpeechSeconds(new float[160_000]) < SileroSpeechDetector.MinimumSpeechSeconds);
        Assert.True(detector.SpeechSeconds(noise) < SileroSpeechDetector.MinimumSpeechSeconds);
    }

    [Fact]
    public void SpeechIsFound()
    {
        var audio = Environment.GetEnvironmentVariable("BLITZTEXT_TEST_AUDIO");
        var wav = audio is null ? null : Path.Combine(audio, "de.wav");
        if (VadPath is not { } path || wav is null || !File.Exists(wav)) return;
        using var detector = new SileroSpeechDetector(path);
        var samples = AudioConversion.ReadWav(wav).Samples;
        Assert.True(detector.SpeechSeconds(samples) >= SileroSpeechDetector.MinimumSpeechSeconds);
    }

    [Fact]
    public void AMissingModelFileSaysSo()
    {
        var error = Assert.Throws<FileNotFoundException>(() => new SileroSpeechDetector(Path.Combine(Path.GetTempPath(), $"missing-{Guid.NewGuid()}.onnx")));
        Assert.Contains("Silero VAD", error.Message);
    }
}
