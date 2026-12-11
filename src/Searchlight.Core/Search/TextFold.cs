using System.Globalization;
using System.Text;

namespace Searchlight.Core.Search;

/// <summary>
/// Case- and diacritics-insensitive comparison for autocomplete ("zlut" matches "Žlutý").
/// Folding is char by char (lowercase + the base letter of the char's decomposition), so a folded
/// string has exactly the input's length and positions line up with the original text.
/// </summary>
public static class TextFold
{
    public static string Fold(string s)
    {
        var chars = new char[s.Length];
        for (var i = 0; i < s.Length; i++)
        {
            chars[i] = FoldChar(s[i]);
        }
        return new string(chars);
    }

    public static bool StartsWithFolded(string text, string prefix)
    {
        if (prefix.Length > text.Length)
        {
            return false;
        }
        for (var i = 0; i < prefix.Length; i++)
        {
            if (FoldChar(text[i]) != FoldChar(prefix[i]))
            {
                return false;
            }
        }
        return true;
    }

    private static char FoldChar(char c)
    {
        if (c < 0x80)
        {
            return char.ToLowerInvariant(c);
        }
        if (char.IsSurrogate(c))
        {
            return c; // half of an emoji etc.: Normalize would throw on a lone surrogate
        }
        var decomposed = c.ToString().Normalize(NormalizationForm.FormD);
        var baseChar = decomposed.Length > 0 && CharUnicodeInfo.GetUnicodeCategory(decomposed[0]) != UnicodeCategory.NonSpacingMark
            ? decomposed[0]
            : c;
        return char.ToLowerInvariant(baseChar);
    }
}
