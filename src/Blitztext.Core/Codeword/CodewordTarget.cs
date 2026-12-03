using System.Globalization;
using System.Text;

namespace Blitztext.Core.Codeword;

// NEIF-Anpassung: which Claude Code session a codeword dictation goes to. The session name after
// "Computer" is optional and is matched loosely against the sessions that run: the recognizer
// heard "Computer Fau Sieben" as "versieben", "vier sieben" or "ver7en". Without a name that fits
// one running session, everything after "Computer" is dictation for the target session the user
// activated by hand (voice-target.json, set from Claude Code); without one nothing is sent.

/// <summary>Why a session was chosen.</summary>
public enum CodewordTargetReason
{
    /// <summary>The name after "Computer" fits this running session.</summary>
    Name,
    /// <summary>No name: the target session activated by hand.</summary>
    ActiveTarget,
    /// <summary>No codeword: the user talked into the speech output of this session.</summary>
    BargeIn,
    /// <summary>No codeword: the user answered within the follow-up window after the speech output.</summary>
    FollowUp,
}

/// <summary>The chosen session, or none (<see cref="Session"/> null) with the reason in <see cref="Detail"/>.</summary>
/// <param name="Text">The dictation that came with the codeword segment: without the name when one was taken.</param>
/// <param name="Detail">For the log: what was heard and why this session (or none).</param>
public sealed record CodewordTarget(string? Session, CodewordTargetReason Reason, string Text, string Detail);

public static partial class CodewordParser
{
    /// <summary>A letter part this far (see <see cref="LetterScore"/>) from every letter name is no letter.</summary>
    public const double MaxLetterScore = 2.0;

    /// <summary>The best session must beat the second best by this much.</summary>
    public const double MinLetterMargin = 1.0;

    /// <summary>A heard letter part longer than this is a word, not a letter name.</summary>
    private const int MaxLetterPartLength = 6;

    /// <summary>
    /// The session for a segment that starts with the codeword; null when it does not start with
    /// it. <paramref name="running"/> are the names of the sessions that run, e.g. "V7";
    /// <paramref name="activeTarget"/> the running session activated by hand as target, null for none.
    /// </summary>
    public static CodewordTarget? ChooseTarget(string? text, IReadOnlyList<string> running, string? activeTarget)
    {
        text = CanonicalizeCodeword(text);
        var words = Tokenize(text);
        if (words.Count == 0 || !CodewordForms.Contains(words[0].Word)) return null;
        var afterCodeword = words.Count > 1 ? TrimLeadingSeparators(text![words[0].End..]) : "";

        var name = ResolveName(words, running);
        if (name.Session is { } named)
        {
            return new CodewordTarget(named, CodewordTargetReason.Name, TrimLeadingSeparators(text![words[name.LastUsed].End..]), name.Detail);
        }
        if (!string.IsNullOrWhiteSpace(activeTarget))
        {
            return new CodewordTarget(activeTarget, CodewordTargetReason.ActiveTarget, afterCodeword, $"{name.Detail}; the activated target session");
        }
        var list = running.Count == 0 ? "none" : string.Join(", ", running);
        return new CodewordTarget(null, CodewordTargetReason.Name, afterCodeword,
            $"{name.Detail}; no target session activated (or it does not run; running: {list})");
    }

    private readonly record struct NameMatch(string? Session, int LastUsed, string Detail);

    // Reads "letter part + number" right after the codeword and matches it against the running
    // sessions: the number must be equal, the letter may be heard loosely.
    private static NameMatch ResolveName(List<Token> words, IReadOnlyList<string> running)
    {
        var heard = string.Join(' ', words.Skip(1).Take(2).Select(w => w.Original));
        if (!TrySplitName(words, out var letterPart, out var number, out var lastUsed))
        {
            return new NameMatch(null, 0, $"no session name after the codeword (heard \"{heard}\")");
        }
        var spoken = $"\"{letterPart} {number}\" (heard \"{heard}\")";
        if (letterPart.Length == 0 || letterPart.Length > MaxLetterPartLength)
        {
            return new NameMatch(null, 0, $"no session name in {spoken}");
        }
        var candidates = running
            .Select(session => (Session: session, Parsed: ParseSession(session)))
            .Where(c => c.Parsed is { } parsed && parsed.Number == number)
            .Select(c => (c.Session, Score: LetterScore(letterPart, c.Parsed!.Value.Letter)))
            .OrderBy(c => c.Score)
            .ToList();
        if (candidates.Count == 0)
        {
            return new NameMatch(null, 0, $"no running session with number {number} for {spoken}");
        }
        var scores = string.Join(", ", candidates.Select(c => $"{c.Session} {c.Score:F1}"));
        var best = candidates[0];
        if (best.Score > MaxLetterScore)
        {
            return new NameMatch(null, 0, $"{spoken} is no letter name of a running session ({scores})");
        }
        if (candidates.Count > 1 && candidates[1].Score - best.Score < MinLetterMargin)
        {
            return new NameMatch(null, 0, $"{spoken} fits several sessions ({scores})");
        }
        return new NameMatch(best.Session, lastUsed, $"name {spoken} fits {best.Session} ({scores})");
    }

    /// <summary>
    /// Splits the words after the codeword into a letter part and a number: "fau sieben",
    /// "vier sieben" (a number word heard for the letter), "versieben" (glued), "ver7en", "v7".
    /// </summary>
    private static bool TrySplitName(List<Token> words, out string letterPart, out int number, out int lastUsed)
    {
        letterPart = "";
        number = 0;
        lastUsed = 0;
        if (words.Count < 2) return false;
        var first = words[1].Word;
        var second = words.Count > 2 ? words[2].Word : null;

        // Two words, the second a number: the first is the letter, even when it sounds like a number.
        if (second is not null && TryReadNumber(second, out number))
        {
            letterPart = first;
            lastUsed = 2;
            return true;
        }
        // Digits inside one word: "v7", "ver7en".
        var digitsStart = first.IndexOf(first.FirstOrDefault(char.IsAsciiDigit));
        if (first.Any(char.IsAsciiDigit) && digitsStart > 0)
        {
            var digitsEnd = digitsStart;
            while (digitsEnd < first.Length && char.IsAsciiDigit(first[digitsEnd])) digitsEnd++;
            if (digitsEnd - digitsStart <= 3)
            {
                letterPart = first[..digitsStart];
                number = int.Parse(first[digitsStart..digitsEnd], CultureInfo.InvariantCulture);
                lastUsed = 1;
                return true;
            }
        }
        // A number word glued to the letter: "versieben", "fausieben".
        foreach (var (word, value) in NumberWords.Where(n => n.Key.Length >= 4).OrderByDescending(n => n.Key.Length))
        {
            if (first.Length > word.Length && first.EndsWith(word, StringComparison.Ordinal))
            {
                letterPart = first[..^word.Length];
                number = value;
                lastUsed = 1;
                return true;
            }
        }
        return false;
    }

    private static (char Letter, int Number)? ParseSession(string session)
    {
        var trimmed = session.Trim();
        if (trimmed.Length < 2 || !char.IsAsciiLetter(trimmed[0])) return null;
        return int.TryParse(trimmed[1..], NumberStyles.None, CultureInfo.InvariantCulture, out var number)
            ? (char.ToUpperInvariant(trimmed[0]), number)
            : null;
    }

    /// <summary>
    /// How far a heard letter part is from the spoken names of <paramref name="letter"/>: the edit
    /// distance of their Cologne phonetics codes plus half the edit distance of the spellings,
    /// taken over the closest name. 0 for an exact name.
    /// </summary>
    public static double LetterScore(string heard, char letter)
    {
        var lower = heard.ToLowerInvariant();
        var code = ColognePhonetics.Encode(lower);
        return LetterNames
            .Where(n => n.Value == char.ToUpperInvariant(letter))
            .Select(n => Levenshtein(code, ColognePhonetics.Encode(n.Key)) + 0.5 * Levenshtein(lower, n.Key))
            .DefaultIfEmpty(double.MaxValue)
            .Min();
    }

    internal static int Levenshtein(string a, string b)
    {
        var previous = new int[b.Length + 1];
        var current = new int[b.Length + 1];
        for (var j = 0; j <= b.Length; j++) previous[j] = j;
        for (var i = 1; i <= a.Length; i++)
        {
            current[0] = i;
            for (var j = 1; j <= b.Length; j++)
            {
                var cost = a[i - 1] == b[j - 1] ? 0 : 1;
                current[j] = Math.Min(Math.Min(current[j - 1] + 1, previous[j] + 1), previous[j - 1] + cost);
            }
            (previous, current) = (current, previous);
        }
        return previous[b.Length];
    }
}

/// <summary>
/// NEIF-Anpassung: Cologne phonetics ("Kölner Phonetik"), a code for how a German word sounds:
/// "fau", "vau" and "pfau" get similar codes, so a misheard letter name still comes close.
/// </summary>
public static class ColognePhonetics
{
    public static string Encode(string word)
    {
        var letters = word.ToLowerInvariant()
            .Replace("ä", "a").Replace("ö", "o").Replace("ü", "u").Replace("ß", "s")
            .Where(char.IsAsciiLetter)
            .ToArray();
        var raw = new StringBuilder();
        for (var i = 0; i < letters.Length; i++)
        {
            var c = letters[i];
            var previous = i > 0 ? letters[i - 1] : '\0';
            var next = i + 1 < letters.Length ? letters[i + 1] : '\0';
            raw.Append(c switch
            {
                'a' or 'e' or 'i' or 'j' or 'o' or 'u' or 'y' => "0",
                'h' => "",
                'b' => "1",
                'p' => next == 'h' ? "3" : "1",
                'd' or 't' => next is 'c' or 's' or 'z' ? "8" : "2",
                'f' or 'v' or 'w' => "3",
                'g' or 'k' or 'q' => "4",
                'c' when i == 0 => next is 'a' or 'h' or 'k' or 'l' or 'o' or 'q' or 'r' or 'u' or 'x' ? "4" : "8",
                'c' => next is 'a' or 'h' or 'k' or 'o' or 'q' or 'u' or 'x' && previous is not ('s' or 'z') ? "4" : "8",
                'x' => previous is 'c' or 'k' or 'q' ? "8" : "48",
                'l' => "5",
                'm' or 'n' => "6",
                'r' => "7",
                's' or 'z' => "8",
                _ => "",
            });
        }
        // Repeated codes count once; vowels only at the start.
        var code = new StringBuilder();
        foreach (var digit in raw.ToString())
        {
            if (code.Length > 0 && code[^1] == digit) continue;
            code.Append(digit);
        }
        var result = new StringBuilder();
        for (var i = 0; i < code.Length; i++)
        {
            if (code[i] != '0' || i == 0) result.Append(code[i]);
        }
        return result.ToString();
    }
}
