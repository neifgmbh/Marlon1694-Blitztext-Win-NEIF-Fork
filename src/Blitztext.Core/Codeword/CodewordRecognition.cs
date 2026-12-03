namespace Blitztext.Core.Codeword;

// NEIF-Anpassung: the codeword heard loosely. Said in passing, "Computer" came out as "Komputer",
// "Kompjuta", "Computa" or glued to the session name ("Computerfau"); a short filler may come
// first ("äh Computer"). Like the session name, it is compared by Cologne phonetics and edit
// distance; ordinary words that start the same ("kommt", "Komponente", "Kompost") stay below.

public static partial class CodewordParser
{
    /// <summary>A first word up to this far from the codeword (see <see cref="CodewordScore"/>) is the codeword.</summary>
    // 2.5: the misheard forms scored up to 2.5 ("Kompjuta"), "Kommentar" 3.0, "kommt" and "Kompost" 4.0.
    public const double MaxCodewordScore = 2.5;

    /// <summary>Up to this far a first word is logged as a near miss, for tuning; beyond it no text is logged.</summary>
    public const double DiagnosticCodewordScore = 5.0;

    private const string CanonicalCodeword = "Computer";
    private static readonly string CodewordCode = ColognePhonetics.Encode("computer");
    private static readonly string[] CodewordSpellings = ["computer", "komputer"];

    /// <summary>Short fillers that may come before the codeword.</summary>
    private static readonly HashSet<string> Fillers = new(StringComparer.Ordinal) { "äh", "ähm", "eh", "ehm", "hm", "hmm", "ok", "okay", "hey", "na" };

    /// <summary>
    /// How far <paramref name="word"/> is from "Computer": the edit distance of the Cologne
    /// phonetics codes plus half the edit distance to the closer spelling. 0 for "computer".
    /// </summary>
    public static double CodewordScore(string word)
    {
        var lower = word.ToLowerInvariant();
        return Levenshtein(ColognePhonetics.Encode(lower), CodewordCode)
            + 0.5 * CodewordSpellings.Min(spelling => Levenshtein(lower, spelling));
    }

    /// <summary>
    /// <paramref name="text"/> with a loosely heard codeword at its start written as "Computer"
    /// (and separated from a glued session name, a filler before it dropped); unchanged otherwise.
    /// </summary>
    public static string CanonicalizeCodeword(string? text)
    {
        if (string.IsNullOrEmpty(text)) return text ?? "";
        var match = FindCodeword(text);
        // A filler before the codeword is dropped with it.
        if (match is null) return text;
        var (_, end) = match.Value;
        var rest = text[end..];
        // A glued session name ("Computerfau") gets its space back.
        if (rest.Length > 0 && char.IsLetterOrDigit(rest[0])) rest = " " + rest;
        return CanonicalCodeword + rest;
    }

    /// <summary>
    /// For the log, when <paramref name="text"/> does not start with the codeword: its first word
    /// and how far it is, but only when it comes close (otherwise null, so no dictation is logged).
    /// </summary>
    public static string? DescribeNearMiss(string? text)
    {
        var words = Tokenize(text);
        if (words.Count == 0) return null;
        var first = words.Count > 1 && Fillers.Contains(words[0].Word) ? words[1] : words[0];
        var score = CodewordScore(first.Word);
        if (score <= MaxCodewordScore || score > DiagnosticCodewordScore) return null;
        return $"first word \"{first.Original}\" is {score:F1} from the codeword (needs {MaxCodewordScore:F1} or less)";
    }

    // Start and end (character index) of the codeword in text, or null when the text does not
    // start with it (after an optional filler).
    private static (int Start, int End)? FindCodeword(string text)
    {
        var words = Tokenize(text);
        if (words.Count == 0) return null;
        var candidates = words.Count > 1 && Fillers.Contains(words[0].Word) ? new[] { words[0], words[1] } : [words[0]];
        foreach (var token in candidates)
        {
            // The whole word, or the word split into codeword and a glued session name
            // ("computerfau", "komputerv7"): the closest wins, the whole word on a tie. As a whole
            // "computerfau" still comes close and would swallow the name; split, "computer" would
            // lose its "er" to the letter R.
            var bestEnd = -1;
            var bestScore = double.MaxValue;
            if (token.Word.Length >= 5)
            {
                bestScore = CodewordScore(token.Word);
                bestEnd = token.End;
            }
            for (var length = Math.Min(token.Word.Length - 1, 10); length >= 6; length--)
            {
                if (!LooksLikeSessionName(token.Word[length..])) continue;
                var score = CodewordScore(token.Word[..length]);
                if (score < bestScore)
                {
                    bestScore = score;
                    bestEnd = token.Start + length;
                }
            }
            if (bestEnd >= 0 && bestScore <= MaxCodewordScore) return (token.Start, bestEnd);
        }
        return null;
    }

    // "fau", "v7", "fausieben": a letter name, possibly with its number.
    private static bool LooksLikeSessionName(string part)
    {
        if (LetterNames.ContainsKey(part) && part.Length >= 2) return true;
        var digits = part.IndexOfAny("0123456789".ToCharArray());
        if (digits > 0 && LetterNames.ContainsKey(part[..digits]) && part[digits..].All(char.IsAsciiDigit)) return true;
        return NumberWords.Keys.Where(word => word.Length >= 4).Any(word =>
            part.Length > word.Length && part.EndsWith(word, StringComparison.Ordinal) && LetterNames.ContainsKey(part[..^word.Length]));
    }
}
