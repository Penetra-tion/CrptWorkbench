using CrptWorkbench.Domain;

namespace CrptWorkbench.Clients;

internal static class CodeHistoryRequestUri
{
    public static bool IsAllowed(string url, string baseAddress)
    {
        var prefix = baseAddress + "cises/history?cis=";
        if (!url.StartsWith(prefix, StringComparison.Ordinal)) return false;
        var encoded = url[prefix.Length..];
        if (encoded.Length == 0 || encoded.Contains('#')) return false;
        var code = Uri.UnescapeDataString(encoded);
        return code.Length is >= 18 and <= 74 && !code.Any(char.IsControl) &&
            !MarkingCodeFormat.HasBracketedApplicationIdentifiers(code) &&
            Uri.EscapeDataString(code) == encoded;
    }
}
