namespace Blitztext.Speech.Tests;

// NEIF-Anpassung: prompt for the Whisper models on the graphics card.
public class SpeechHintsTests
{
    [Fact]
    public void PromptHasContextFirstThenTerms()
    {
        var hints = new SpeechHints(["PyTorch", "NxResult"], "Diktat an Claude Code.");
        Assert.Equal("Diktat an Claude Code. Fachbegriffe: PyTorch, NxResult.", hints.WhisperPrompt());
    }

    [Fact]
    public void EmptyHintsGiveNoPrompt()
    {
        Assert.Equal("", SpeechHints.None.WhisperPrompt());
        Assert.Equal("", new SpeechHints(["  ", ""], "   ").WhisperPrompt());
    }

    [Fact]
    public void TermsAreTrimmedAndDeduplicatedIgnoringCase()
    {
        var hints = new SpeechHints([" PyTorch ", "pytorch", "Redis"]);
        Assert.Equal("Fachbegriffe: PyTorch, Redis.", hints.WhisperPrompt());
    }

    [Fact]
    public void ContextOnlyWithoutTerms()
    {
        Assert.Equal("Programmierung in C#.", new SpeechHints([], " Programmierung in C#. ").WhisperPrompt());
    }

    [Fact]
    public void TheModelContextAppendsTheConversation()
    {
        Assert.Equal("Fester Kontext.", new SpeechHints([], " Fester Kontext. ").ModelContext());
        Assert.Equal("Fester Kontext.\n\nAktuelles Gespräch (Hintergrund, nicht Teil des Diktats):\nNutzer: Hallo",
            new SpeechHints([], "Fester Kontext.", Conversation: " Nutzer: Hallo ").ModelContext());
    }

    [Fact]
    public void TermsWinOverContextWhenSpaceRunsShort()
    {
        var terms = Enumerable.Range(0, 40).Select(i => $"Begriff{i:D2}").ToList();
        var context = string.Join(' ', Enumerable.Repeat("Kontextwort", 40));
        var prompt = new SpeechHints(terms, context).WhisperPrompt();

        Assert.True(prompt.Length <= SpeechHints.MaxPromptCharacters, $"{prompt.Length} characters");
        Assert.StartsWith("Kontextwort", prompt);
        Assert.Contains("Begriff00", prompt);
        Assert.Contains("Begriff39", prompt);
        Assert.EndsWith(".", prompt);
    }

    [Fact]
    public void LaterTermsAreDroppedWhenTheyDoNotFit()
    {
        var terms = Enumerable.Range(0, 100).Select(i => $"Fachbegriff{i:D3}").ToList();
        var prompt = new SpeechHints(terms, "Ein Kontext, der nicht mehr passt.").WhisperPrompt();

        Assert.True(prompt.Length <= SpeechHints.MaxPromptCharacters, $"{prompt.Length} characters");
        Assert.StartsWith("Fachbegriffe: Fachbegriff000, ", prompt);
        Assert.DoesNotContain("Fachbegriff099", prompt);
        Assert.DoesNotContain("Kontext", prompt);
    }

    [Fact]
    public void GpuModelsAreCheckedDownloads()
    {
        var gpu = LocalModelCatalog.All.Where(m => m.Engine == SpeechEngineKind.WhisperGpu).ToList();
        Assert.Equal([LocalModelCatalog.WhisperTurboGpu, LocalModelCatalog.WhisperLargeGpu], gpu);
        foreach (var model in gpu)
        {
            Assert.StartsWith("sha256:", model.DownloadChecksum);
            Assert.Equal(64 + "sha256:".Length, model.DownloadChecksum.Length);
            Assert.Null(model.ArchiveFolder);
            Assert.Single(model.Files);
            Assert.Equal(model.DownloadSize, model.Files[0].Size);
        }
        Assert.Equal(LocalModelCatalog.All.Count, LocalModelCatalog.All.Select(m => m.Id).Distinct().Count());
        // The CPU entries keep their ids, so existing settings still point at them.
        Assert.Same(LocalModelCatalog.WhisperTurbo, LocalModelCatalog.Find("whisper-large-v3-turbo"));
    }
}
