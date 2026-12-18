using System.Text.RegularExpressions;
using Vox.Automation;

namespace Vox.Core.Memory;

/// <summary>Simple, fast text matching for the memory: accent- and case-insensitive words, no outside service.</summary>
public static class MemoryText
{
    private static readonly HashSet<string> Stop =
    [
        "de", "het", "een", "en", "of", "van", "in", "op", "aan", "te", "is", "met", "voor", "naar", "bij", "om", "die", "dat",
        "er", "je", "mijn", "waar", "staat", "staan", "the", "a", "an", "of", "to", "in", "on", "and", "is", "my", "where",
    ];

    private static readonly Regex Split = new(@"[^\p{L}\p{N}]+", RegexOptions.Compiled);

    public static string Norm(string? s) => string.IsNullOrEmpty(s) ? "" : WindowManager.Normalize(s);

    /// <summary>The meaningful words of a text, normalised.</summary>
    public static List<string> Tokens(string? s) =>
        Split.Split(Norm(s)).Where(t => t.Length > 1 && !Stop.Contains(t)).Distinct().ToList();

    /// <summary>How well a text matches the query words: 0 (nothing) to 1 (every word literally).</summary>
    public static double Score(IReadOnlyList<string> query, string? text)
    {
        if (query.Count == 0 || string.IsNullOrEmpty(text)) return 0;
        var tokens = Tokens(text);
        var norm = Norm(text);
        double sum = 0;
        foreach (var q in query)
        {
            if (tokens.Contains(q)) sum += 1;
            else if (tokens.Any(t => (t.StartsWith(q, StringComparison.Ordinal) && q.Length >= 3) || (q.StartsWith(t, StringComparison.Ordinal) && t.Length >= 4))) sum += 0.75;
            else if (q.Length >= 3 && norm.Contains(q, StringComparison.Ordinal)) sum += 0.5;
        }
        return sum / query.Count;
    }

    /// <summary>Word overlap of two texts (Jaccard), 0 to 1: to recognise the same fact said again.</summary>
    public static double Similarity(string a, string b)
    {
        var x = Tokens(a);
        var y = Tokens(b);
        if (x.Count == 0 || y.Count == 0) return 0;
        int both = x.Intersect(y).Count();
        return (double)both / (x.Count + y.Count - both);
    }

    private static readonly Regex SecretLabel = new(@"(wachtwoord|password|passwd|pincode|pin-?code|\bpin\b|iban|creditcard|kaartnummer|cvc|cvv|token|api[- ]?key|apikey|sleutel)\s*[:=]",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);
    private static readonly Regex LongRun = new(@"[A-Za-z0-9_\-\.\+/=]{24,}", RegexOptions.Compiled);

    /// <summary>A password, key, card number or other secret that must never be stored.</summary>
    public static bool LooksSecret(string text)
    {
        if (SecretLabel.IsMatch(text)) return true;
        foreach (Match m in LongRun.Matches(text))
        {
            var v = m.Value;
            if (v.Contains('/') || v.StartsWith("http", StringComparison.OrdinalIgnoreCase)) continue; // a web address or path
            if (v.Any(char.IsDigit) && v.Any(char.IsUpper) && v.Any(char.IsLower)) return true;
        }
        // A card or account number: 13 or more digits, possibly in groups.
        return Regex.IsMatch(text, @"\b(?:\d[ -]?){13,19}\b");
    }
}
