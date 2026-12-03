namespace Blitztext.Speech;

// NEIF-Anpassung: the user's terms and a short context text go into Whisper's initial prompt,
// so names like "PyTorch" or "NxResult" come out spelled right instead of "P Touch".

/// <summary>
/// What a dictation is probably about: the user's own terms and a short description of the
/// situation ("Dictation to Claude Code, a C# developer ..."). Engines that cannot take a
/// prompt ignore it.
/// </summary>
/// <param name="Language">"auto" or a language code such as "de".</param>
public sealed record SpeechHints(IReadOnlyList<string> Terms, string Context = "", string Language = "auto")
{
    /// <summary>
    /// Whisper reads at most 224 prompt tokens and keeps only the last ones of a longer prompt.
    /// Technical terms average about three characters per token, so this many characters stay
    /// within that limit.
    /// </summary>
    public const int MaxPromptCharacters = 600;

    public static readonly SpeechHints None = new([]);

    /// <summary>
    /// The initial prompt: the context first, then the terms. Terms win when space runs short:
    /// the context is shortened at a word boundary or dropped, and only terms that no longer fit
    /// at all are left out, later ones first.
    /// </summary>
    public string WhisperPrompt()
    {
        var terms = DistinctTerms();

        var termsPart = "";
        if (terms.Count > 0)
        {
            const string prefix = "Fachbegriffe: ";
            var included = new List<string>();
            foreach (var term in terms)
            {
                var candidate = prefix + string.Join(", ", included.Append(term)) + ".";
                if (candidate.Length > MaxPromptCharacters) break;
                included.Add(term);
            }
            if (included.Count > 0) termsPart = prefix + string.Join(", ", included) + ".";
        }

        var context = Context.Trim();
        var room = MaxPromptCharacters - termsPart.Length - (termsPart.Length > 0 ? 1 : 0);
        if (context.Length > room) context = ShortenAtWord(context, room);
        if (context.Length == 0) return termsPart;
        return termsPart.Length == 0 ? context : context + " " + termsPart;
    }

    /// <summary>The terms trimmed, without empty ones and repeats, in the user's order.</summary>
    public IReadOnlyList<string> DistinctTerms()
    {
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        return Terms
            .Select(t => t.Trim())
            .Where(t => t.Length > 0 && seen.Add(t))
            .ToList();
    }

    private static string ShortenAtWord(string text, int maxLength)
    {
        // Too little room for a useful context: leave it out rather than send a fragment.
        if (maxLength < 20) return "";
        var cut = text.LastIndexOf(' ', Math.Min(maxLength, text.Length - 1));
        return cut <= 0 ? "" : text[..cut].TrimEnd(',', ';', ':', ' ');
    }
}
