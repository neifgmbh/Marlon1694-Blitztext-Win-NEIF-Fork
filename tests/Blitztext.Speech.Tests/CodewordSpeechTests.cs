namespace Blitztext.Speech.Tests;

// NEIF-Anpassung: codeword mode.
public class CodewordSpeechTests
{
    [Fact]
    public void TheVoiceFilterModelIsACheckedDownloadWithTheSpeechCheckAndNoDictationModel()
    {
        var model = LocalModelCatalog.SpeakerEmbedding;
        Assert.Equal(SpeechEngineKind.SpeakerEmbedding, model.Engine);
        Assert.DoesNotContain(model, LocalModelCatalog.All);
        Assert.Null(LocalModelCatalog.Find(model.Id));
        Assert.Equal(26_485_264, model.DownloadSize);
        Assert.Equal(model.DownloadSize, model.Files[0].Size);
        Assert.Equal("sha256:c4947caf150b8502fdd75bbe4089b971ab1ec42e90ee3ba547faca2cde44d9ee", model.DownloadChecksum);
        Assert.Equal("sha256:" + model.Files[0].Sha256, model.DownloadChecksum);
        Assert.Null(model.ArchiveFolder);
        Assert.Equal([LocalModelCatalog.SileroVad], model.Companions);
    }

    [Fact]
    public void AVoiceProfileSurvivesSavingAndLoading()
    {
        var path = Path.Combine(Path.GetTempPath(), $"blitztext-voice-{Guid.NewGuid()}.json");
        try
        {
            Assert.Null(VoiceProfile.Load(path));
            var profile = new VoiceProfile("speaker-eres2net-voxceleb", [0.25F, -1.5F, 3F], 28.5, new DateTime(2026, 12, 3, 10, 0, 0, DateTimeKind.Utc));
            profile.Save(path);
            var loaded = VoiceProfile.Load(path)!;
            Assert.Equal(profile.ModelId, loaded.ModelId);
            Assert.Equal(profile.Embedding, loaded.Embedding);
            Assert.Equal(profile.SpeechSeconds, loaded.SpeechSeconds);
            Assert.Equal(profile.CreatedUtc, loaded.CreatedUtc);
            Assert.False(File.Exists(path + ".tmp"));
        }
        finally
        {
            File.Delete(path);
        }
    }

    [Theory]
    [InlineData("{ not json")]
    [InlineData("{\"modelId\":\"x\",\"embedding\":[],\"speechSeconds\":1,\"createdUtc\":\"2026-12-03T10:00:00Z\"}")]
    [InlineData("null")]
    public void ABrokenVoiceProfileIsAnErrorNotNothing(string content)
    {
        var path = Path.Combine(Path.GetTempPath(), $"blitztext-voice-{Guid.NewGuid()}.json");
        try
        {
            File.WriteAllText(path, content);
            Assert.Throws<InvalidDataException>(() => VoiceProfile.Load(path));
        }
        finally
        {
            File.Delete(path);
        }
    }

    [Fact]
    public void TheStreamResamplerKeepsTheRateAcrossPieces()
    {
        var resampler = new StreamResampler(48_000);
        var total = 0;
        // Two seconds of a 440 Hz tone in pieces of 10 ms, like the microphone delivers them.
        for (var piece = 0; piece < 200; piece++)
        {
            var input = new float[480];
            for (var i = 0; i < input.Length; i++) input[i] = (float)Math.Sin(2 * Math.PI * 440 * (piece * 480 + i) / 48_000);
            total += resampler.Process(input).Length;
        }
        // The filter holds back a few samples; nothing is lost or invented beyond that.
        Assert.InRange(total, 32_000 - 200, 32_000);
        Assert.Empty(new StreamResampler(16_000).Process([]));
        Assert.Equal([0.5F, -0.5F], new StreamResampler(16_000).Process([0.5F, -0.5F]));
    }
}
