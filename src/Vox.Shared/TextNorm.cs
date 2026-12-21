using System.Globalization;
using System.Text;

namespace Vox.Shared;

/// <summary>Text comparison that ignores case, accents and invisible formatting characters.</summary>
public static class TextNorm
{
    /// <summary>Lower case, no accents, no apostrophes and no invisible formatting characters (such as a zero-width space).</summary>
    public static string Normalize(string s)
    {
        var d = s.Trim().ToLowerInvariant().Normalize(NormalizationForm.FormD);
        var sb = new StringBuilder(d.Length);
        foreach (var c in d)
            if (CharUnicodeInfo.GetUnicodeCategory(c) is not (UnicodeCategory.NonSpacingMark or UnicodeCategory.Format) && c is not ('\'' or '’' or '‘'))
                sb.Append(c);
        return sb.ToString().Normalize(NormalizationForm.FormC);
    }

    /// <summary>The words (runs of letters) of an already normalized text.</summary>
    public static List<string> Words(string normalized)
    {
        var list = new List<string>();
        var sb = new StringBuilder();
        foreach (var c in normalized)
        {
            if (char.IsLetter(c)) sb.Append(c);
            else if (sb.Length > 0) { list.Add(sb.ToString()); sb.Clear(); }
        }
        if (sb.Length > 0) list.Add(sb.ToString());
        return list;
    }
}
