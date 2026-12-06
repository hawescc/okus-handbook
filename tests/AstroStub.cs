using System.Text.RegularExpressions;

namespace AstrosHandbookLoadingFix;

public static class HandbookEmptySearchPatch
{
    public static bool Prefix(string text, Regex regex, ref int __result)
    {
        if (regex.ToString() != "()") return true;
        __result = text.Length + 1;
        return false;
    }
}
