namespace Blitztext.Core.Codeword;

// NEIF-Anpassung: the closing word heard loosely. In the live test the recognizer wrote a spoken
// "Over" often enough as something else that the user had to repeat it. Three tiers:
// - its usual spellings ("over", "ova", "ofer", "ouver") and forms up to MaxCloseClosingScore ("Ufer")
//   end the dictation as the last word – "Wir gehen ans Ufer" ending a segment sends, the price of
//   a "Over" that the recognizer wrote as "Ufer" in the live test;
// - words that sound close ("Auva", "Ofa", "Ober", "Opa", "oha"; see ClosingScore) and "senden" /
//   "absenden" only when set apart: alone in the segment or after a comma, full stop or dash,
//   and not as a question – "Herr Ober" or "das senden" in a sentence stays text;
// - "oder", "aber" and "über" end it only when they are the whole segment: they close or carry
//   countless ordinary sentences (", oder?"; "über" was taken as "Over" in a live test);
// - "Uhu" (3.5 from "Over", heard for it in a live test) likewise only as the whole segment;
// - "Ab damit" as a closing phrase of its own (user's choice): only set apart or as the whole
//   segment, not as a question – "Weg ab damit" or "Soll ich ab damit?" stays text.
// Glued to the word before ("fertigover") is not read: "Pullover" and "Hangover" are words.
// The user tends to add a few words: "…, Over, ich bin fertig." (heard as "Ufer, ich bin fertig"). A closing
// word set apart and followed by a phrase from a short list ends the dictation too, and both go;
// "Ich bin fertig." or "Fertig." as a segment of its own closes as well, "Ich bin fertig mit dem Code" not.

public static partial class CodewordParser
{
    /// <summary>A set-apart last word up to this far from "Over" (see <see cref="ClosingScore"/>) ends the dictation.</summary>
    // 2.5 takes in "Opa" and "oha" (2.5), "Auva", "Ober", "Ofa" (1.5); "oben" (3.0) stays out.
    public const double MaxClosingScore = 2.5;

    /// <summary>Up to this far a last word counts without being set apart ("Ufer" 0.5); beyond it ("Uwe", "Opa") it must be.</summary>
    public const double MaxCloseClosingScore = 1.0;

    /// <summary>Up to this far a last word is logged as a near miss, for tuning; beyond it no text is logged.</summary>
    public const double DiagnosticClosingScore = 3.5;

    private static readonly string[] SendSpellings = ["over", "ova", "ofer", "ouver"];
    private static readonly string SendCode = ColognePhonetics.Encode("over");

    /// <summary>"Send" spoken as a word: only set apart, see the file comment.</summary>
    private static readonly HashSet<string> SendVerbs = new(StringComparer.Ordinal) { "senden", "absenden" };

    /// <summary>Close to "Over", but ordinary sentence ends: only as the whole segment.</summary>
    private static readonly HashSet<string> CommonWords = new(StringComparer.Ordinal) { "oder", "aber", "über", "ueber", "uber" };

    /// <summary>Heard for "Over" but too far for <see cref="ClosingScore"/>: only as the whole segment.</summary>
    private static readonly HashSet<string> AloneSendWords = new(StringComparer.Ordinal) { "uhu" };

    /// <summary>How far <paramref name="word"/> sounds from "Over": phonetics distance plus half the closest spelling distance.</summary>
    public static double ClosingScore(string word)
    {
        var lower = word.ToLowerInvariant();
        return Levenshtein(ColognePhonetics.Encode(lower), SendCode) + 0.5 * SendSpellings.Min(spelling => Levenshtein(lower, spelling));
    }

    // The cancel word, heard as loosely: "abrechen", "Abbruch", "Kanzel" for "cancel"; split as
    // "ab brechen" / "aber brechen". "abrechnen" and "Abrechnung" are everyday words at a company
    // and sound close (1.5): words starting with "abrechn" / "abgerechn" never cancel.
    private static readonly string[] CancelSpellings = ["abbrechen", "abbruch", "cancel"];
    private static readonly string[] CancelCodes = CancelSpellings.Select(ColognePhonetics.Encode).ToArray();
    private static readonly string[] NeverCancelPrefixes = ["abrechn", "abgerechn", "verrechn"];
    private static readonly HashSet<string> SplitCancelFirst = new(StringComparer.Ordinal) { "ab", "abb", "aber", "app", "ap" };

    /// <summary>How far <paramref name="word"/> sounds from a cancel word (see <see cref="ClosingScore"/>); infinite for words that never cancel.</summary>
    public static double CancelScore(string word)
    {
        var lower = word.ToLowerInvariant();
        if (lower.Length < 4 || lower.Length > 12 || NeverCancelPrefixes.Any(p => lower.StartsWith(p, StringComparison.Ordinal))) return double.PositiveInfinity;
        var code = ColognePhonetics.Encode(lower);
        return CancelSpellings.Select((spelling, i) => Levenshtein(code, CancelCodes[i]) + 0.5 * Levenshtein(lower, spelling)).Min();
    }

    // The closing kind a single word sounds like, and how far it is; None when neither comes within MaxClosingScore.
    private static (ClosingWord Kind, double Score) NearestClosing(string word)
    {
        var send = word.Length is >= 2 and <= 6 && !CommonWords.Contains(word) ? ClosingScore(word) : double.PositiveInfinity;
        var cancel = CancelScore(word);
        if (Math.Min(send, cancel) > MaxClosingScore) return (ClosingWord.None, Math.Min(send, cancel));
        return cancel < send ? (ClosingWord.Cancel, cancel) : (ClosingWord.Send, send);
    }

    /// <summary>
    /// Short phrases that may follow the closing word – the user says "Over, ich bin fertig." – and,
    /// as a segment of their own after a pause, close by themselves ("Ich bin fertig.").
    /// </summary>
    private static readonly string[][] Tails =
    [
        ["ich", "bin", "fertig"],
        ["bin", "fertig"],
        ["fertig"],
        ["ja"],
        ["danke"],
        ["ende", "text"],
        ["ende"],
    ];

    /// <summary>A finished phrase alone in a segment: only these, "ja" or "danke" alone answer something.</summary>
    private static readonly string[][] AloneTails = [["ich", "bin", "fertig"], ["bin", "fertig"], ["fertig"], ["ende", "text"]];

    // cut: where the closing starts in text; everything before it is the dictation.
    private static ClosingWord ClassifyClosing(List<Token> words, string text, out int cut)
    {
        var last = words[^1];
        cut = last.Start;
        // "Ich bin fertig." alone after a pause; "Ich bin fertig mit dem Code" is a sentence, not an end.
        if (AloneTails.Any(tail => Matches(words, 0, tail) && tail.Length == words.Count))
        {
            cut = 0;
            return ClosingWord.Send;
        }
        // "…, Over, ich bin fertig." – the closing word (also as heard: "Ufer", "Uwe") set apart,
        // then a phrase from the list. Both go; a question ("Over, ja?") does not count.
        foreach (var tail in Tails)
        {
            var at = words.Count - tail.Length - 1;
            if (at < 0 || !Matches(words, at + 1, tail)) continue;
            var closing = words[at];
            var kind = CancelWords.Contains(closing.Word) ? ClosingWord.Cancel : NearestClosing(closing.Word).Kind;
            if (kind == ClosingWord.None) continue;
            if (!SetApart(text, closing) || IsQuestion(text, last)) continue;
            cut = closing.Start;
            return kind;
        }
        // "Ab damit" (also written as one word): set apart or alone, see the file comment.
        if (last.Word == "abdamit" && (words.Count == 1 || SetApart(text, last)) && !IsQuestion(text, last))
        {
            cut = last.Start;
            return ClosingWord.Send;
        }
        if (words.Count >= 2 && last.Word == "damit" && words[^2].Word == "ab"
            && (words.Count == 2 || SetApart(text, words[^2])) && !IsQuestion(text, last))
        {
            cut = words[^2].Start;
            return ClosingWord.Send;
        }
        // "ab brechen", "aber brechen": the cancel word in two pieces.
        if (words.Count >= 2 && last.Word == "brechen" && SplitCancelFirst.Contains(words[^2].Word) && !IsQuestion(text, last))
        {
            cut = words[^2].Start;
            return ClosingWord.Cancel;
        }
        return ClassifyLastWord(words, text);
    }

    private static bool Matches(List<Token> words, int start, string[] tail)
    {
        if (start < 0 || start + tail.Length > words.Count) return false;
        for (var i = 0; i < tail.Length; i++)
        {
            if (words[start + i].Word != tail[i]) return false;
        }
        return true;
    }

    private static ClosingWord ClassifyLastWord(List<Token> words, string text)
    {
        var last = words[^1];
        // A question ("Soll ich abbrechen?") asks, it does not end anything.
        if (IsQuestion(text, last)) return ClosingWord.None;
        if (CancelWords.Contains(last.Word)) return ClosingWord.Cancel;
        if (SendWords.Contains(last.Word) || SendSpellings.Contains(last.Word)) return ClosingWord.Send;

        var alone = words.Count == 1;
        if (CommonWords.Contains(last.Word) || AloneSendWords.Contains(last.Word)) return alone ? ClosingWord.Send : ClosingWord.None;
        // Very close forms ("Ufer", "Ofer", "Ova"; "abrechen", "Kanzel") count as the last word even
        // without a comma before them: the recognizer sets punctuation unreliably, and the segment
        // ends in a pause anyway. Farther ones ("Uwe", "Opa"; "Abruf") only set apart.
        var (nearest, score) = NearestClosing(last.Word);
        if (nearest != ClosingWord.None && score <= MaxCloseClosingScore) return nearest;
        if (!alone && !SetApart(text, last)) return ClosingWord.None;
        if (SendVerbs.Contains(last.Word)) return ClosingWord.Send;
        return nearest;
    }

    // A comma, full stop, colon, semicolon or dash (a pause in the recognizer's writing) before the word.
    private static bool SetApart(string text, Token word)
    {
        for (var i = word.Start - 1; i >= 0; i--)
        {
            var character = text[i];
            if (char.IsWhiteSpace(character)) continue;
            return character is ',' or '.' or ';' or ':' or '-' or '–' or '—' or '!' or '…';
        }
        return true;
    }

    private static bool IsQuestion(string text, Token word) => text[word.End..].TrimStart().StartsWith('?');

    /// <summary>
    /// For the log, when <paramref name="text"/> does not end with a closing word: its last word and
    /// how far it is from "Over", but only when it comes close (otherwise null, so no dictation is logged).
    /// </summary>
    public static string? DescribeClosingNearMiss(string? text)
    {
        var words = Tokenize(text);
        if (words.Count == 0 || SplitClosingWord(text).Word != ClosingWord.None) return null;
        var last = words[^1];
        var send = ClosingScore(last.Word);
        var cancel = CancelScore(last.Word);
        var (score, target) = cancel < send ? (cancel, "Abbrechen") : (send, "Over");
        if (score > DiagnosticClosingScore) return null;
        var place = words.Count == 1 ? "alone" : SetApart(text!, last) ? "set apart" : "inside the sentence";
        return $"last word \"{last.Original}\" is {score:F1} from \"{target}\" ({place}{(IsQuestion(text!, last) ? ", question" : "")})";
    }
}
