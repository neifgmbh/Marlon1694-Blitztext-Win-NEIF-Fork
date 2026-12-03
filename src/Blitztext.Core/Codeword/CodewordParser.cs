using System.Globalization;
using System.Text;

namespace Blitztext.Core.Codeword;

// NEIF-Anpassung: codeword mode. "Computer <session>" starts a hands-free dictation for a Claude
// Code session, "Over" sends it, "Abbrechen" throws it away. This file only reads text; the
// listener feeds it the transcripts of single speech segments.

/// <summary>The word that ends a codeword dictation, when it is the last word of a segment.</summary>
public enum ClosingWord
{
    None,
    /// <summary>"Over": the dictation goes to the session.</summary>
    Send,
    /// <summary>"Abbrechen", "Abbruch" or "Cancel": the dictation is thrown away.</summary>
    Cancel,
}

/// <summary>
/// A segment that starts with the codeword. <see cref="Session"/> is the session name such as
/// "V7", or null when the words after the codeword are no session name.
/// </summary>
/// <param name="SpokenName">The (up to two) words after the codeword as recognized, for the log.</param>
/// <param name="Remainder">The text after the session name: already the start of the dictation.</param>
public sealed record CodewordTrigger(string? Session, string SpokenName, string Remainder);

/// <summary>
/// Reads codeword, session name and closing word from recognized text. Session names are one
/// letter and a number ("V7", "E1"), spoken the German way ("Fau Sieben", "E Eins"), which the
/// recognizer may also write as "V7", "V 7" or "Vau sieben".
/// </summary>
public static partial class CodewordParser
{
    /// <summary>Spellings of the codeword the recognizer may write.</summary>
    private static readonly HashSet<string> CodewordForms = new(StringComparer.Ordinal) { "computer", "komputer", "kompjuter" };

    /// <summary>German letter names (and the bare letter) to the letter.</summary>
    private static readonly Dictionary<string, char> LetterNames = BuildLetterNames();

    private static readonly Dictionary<string, int> NumberWords = new(StringComparer.Ordinal)
    {
        ["null"] = 0,
        ["eins"] = 1, ["ein"] = 1, ["eine"] = 1, ["one"] = 1,
        ["zwei"] = 2, ["zwo"] = 2, ["two"] = 2,
        ["drei"] = 3, ["three"] = 3,
        ["vier"] = 4, ["four"] = 4,
        ["fünf"] = 5, ["fuenf"] = 5, ["five"] = 5,
        ["sechs"] = 6, ["six"] = 6,
        ["sieben"] = 7, ["seven"] = 7,
        ["acht"] = 8, ["eight"] = 8,
        ["neun"] = 9, ["nine"] = 9,
        ["zehn"] = 10, ["elf"] = 11, ["zwölf"] = 12,
    };

    // "Ova" and "Ofer": how the recognizer wrote a lone "Over" in the tests.
    private static readonly HashSet<string> SendWords = new(StringComparer.Ordinal) { "over", "ova", "ofer" };

    /// <summary>Words for the recognizer's vocabulary, so it writes them the way this parser reads them.</summary>
    public static readonly IReadOnlyList<string> Vocabulary = ["Computer", "Over", "Ab damit", "Abbrechen"];

    private static readonly HashSet<string> CancelWords = new(StringComparer.Ordinal) { "abbrechen", "abbruch", "cancel" };

    private static Dictionary<string, char> BuildLetterNames()
    {
        var names = new Dictionary<string, char>(StringComparer.Ordinal);
        void Add(char letter, params string[] spoken)
        {
            names[letter.ToString().ToLowerInvariant()] = letter;
            foreach (var name in spoken) names[name] = letter;
        }
        Add('A', "ah");
        Add('B', "be", "beh", "bee");
        Add('C', "ce", "ze", "zeh", "cee", "tse");
        Add('D', "de", "deh", "dee");
        Add('E', "eh");
        Add('F', "eff", "ef");
        Add('G', "ge", "geh");
        Add('H', "ha", "hah");
        Add('I', "ih");
        Add('J', "jott", "jot", "yot");
        Add('K', "ka", "kah");
        Add('L', "ell", "el");
        Add('M', "emm", "em");
        Add('N', "enn", "en");
        Add('O', "oh");
        Add('P', "pe", "peh");
        Add('Q', "ku", "kuh", "qu");
        Add('R', "er", "err");
        Add('S', "ess", "es");
        Add('T', "te", "teh");
        Add('U', "uh");
        // "Frau" and "Pfau": how the recognizer tends to hear "Fau" on its own.
        Add('V', "fau", "vau", "pfau", "frau");
        Add('W', "we", "weh");
        Add('X', "ix", "iks");
        Add('Y', "ypsilon", "üpsilon", "upsilon");
        Add('Z', "zett", "zet", "tsett");
        return names;
    }

    /// <summary>True when the first word of <paramref name="text"/> is the codeword, heard loosely (see <see cref="CanonicalizeCodeword"/>).</summary>
    public static bool StartsWithCodeword(string? text)
    {
        var words = Tokenize(CanonicalizeCodeword(text));
        return words.Count > 0 && CodewordForms.Contains(words[0].Word);
    }

    /// <summary>The codeword at the start of <paramref name="text"/> and what follows; null without it.</summary>
    public static CodewordTrigger? ParseTrigger(string? text)
    {
        text = CanonicalizeCodeword(text);
        var words = Tokenize(text);
        if (words.Count == 0 || !CodewordForms.Contains(words[0].Word)) return null;
        var spoken = string.Join(' ', words.Skip(1).Take(2).Select(w => w.Original));
        if (TryReadSessionName(words, 1, out var session, out var used))
        {
            var end = words[used].End;
            return new CodewordTrigger(session, spoken, TrimLeadingSeparators(text![end..]));
        }
        return new CodewordTrigger(null, spoken, "");
    }

    /// <summary>
    /// The closing word when it is the last word of <paramref name="text"/>, and the text without
    /// it (separators before it removed, a sentence end kept).
    /// </summary>
    public static (ClosingWord Word, string Before) SplitClosingWord(string? text)
    {
        var words = Tokenize(text);
        if (words.Count == 0) return (ClosingWord.None, text ?? "");
        var kind = ClassifyClosing(words, text!, out var cut);
        if (kind == ClosingWord.None) return (ClosingWord.None, text!);
        return (kind, text![..cut].TrimEnd(' ', ',', ';', ':', '-', '–', '\t', '\r', '\n'));
    }

    /// <summary>The closing word when <paramref name="text"/> holds nothing else; else <see cref="ClosingWord.None"/>.</summary>
    public static ClosingWord OnlyClosingWord(string? text)
    {
        var (word, before) = SplitClosingWord(text);
        return word != ClosingWord.None && Tokenize(before).Count == 0 ? word : ClosingWord.None;
    }

    /// <summary>A spoken session name such as "Fau Sieben" or "V 7" as "V7"; null when it is none.</summary>
    public static string? NormalizeSessionName(string? spoken)
    {
        var words = Tokenize(spoken);
        return TryReadSessionName(words, 0, out var session, out var used) && used == words.Count - 1 ? session : null;
    }

    // Reads "letter number" from words[start...]: as one word ("v7", "fau7") or as two ("fau", "sieben").
    private static bool TryReadSessionName(List<Token> words, int start, out string session, out int lastUsed)
    {
        session = "";
        lastUsed = -1;
        if (start >= words.Count) return false;
        var first = words[start].Word;

        var digitsAt = first.Length;
        while (digitsAt > 0 && char.IsAsciiDigit(first[digitsAt - 1])) digitsAt--;
        if (digitsAt > 0 && digitsAt < first.Length && LetterNames.TryGetValue(first[..digitsAt], out var glued))
        {
            session = glued + int.Parse(first[digitsAt..], CultureInfo.InvariantCulture).ToString(CultureInfo.InvariantCulture);
            lastUsed = start;
            return true;
        }

        if (!LetterNames.TryGetValue(first, out var letter) || start + 1 >= words.Count) return false;
        if (!TryReadNumber(words[start + 1].Word, out var number)) return false;
        session = letter + number.ToString(CultureInfo.InvariantCulture);
        lastUsed = start + 1;
        return true;
    }

    private static bool TryReadNumber(string word, out int number)
    {
        if (word.Length is > 0 and <= 3 && word.All(char.IsAsciiDigit))
        {
            number = int.Parse(word, CultureInfo.InvariantCulture);
            return true;
        }
        return NumberWords.TryGetValue(word, out number);
    }

    private static string TrimLeadingSeparators(string text) =>
        text.TrimStart(' ', ',', '.', ';', ':', '!', '?', '-', '–', '\t', '\r', '\n');

    private readonly record struct Token(string Word, string Original, int Start, int End);

    /// <summary>Lower-case words (letters and digits) with their place in the text.</summary>
    private static List<Token> Tokenize(string? text)
    {
        var tokens = new List<Token>();
        if (string.IsNullOrEmpty(text)) return tokens;
        var start = -1;
        for (var i = 0; i <= text.Length; i++)
        {
            var inWord = i < text.Length && char.IsLetterOrDigit(text[i]);
            if (inWord && start < 0) start = i;
            else if (!inWord && start >= 0)
            {
                var original = text[start..i];
                tokens.Add(new Token(original.Normalize(NormalizationForm.FormC).ToLower(CultureInfo.InvariantCulture), original, start, i));
                start = -1;
            }
        }
        return tokens;
    }
}
