namespace CrptWorkbench.Application;

public static class MarkingCodeInput
{
    public static string? TryAddApplicationIdentifiers(string value)
    {
        if (value.Length is < 18 or > 34 || value.AsSpan(0, 14).IndexOfAnyExceptInRange('0', '9') >= 0)
            return null;
        if (value.StartsWith("01", StringComparison.Ordinal) &&
            value.AsSpan(2, 14).IndexOfAnyExceptInRange('0', '9') < 0 &&
            value.AsSpan(16).StartsWith("21", StringComparison.Ordinal)) return null;
        var serial = value.AsSpan(14);
        if (serial.StartsWith("(21)", StringComparison.Ordinal)) return null;
        foreach (var c in serial)
            if (!char.IsAsciiLetterOrDigit(c) && !"%&'\"()*+,_./:;<=>?!-".Contains(c)) return null;
        return "01" + value[..14] + "21" + value[14..];
    }

    private const char GroupSeparator = '\u001D';

    public static string TrimAfterGroupSeparator(string value)
    {
        var separator = value.IndexOf(GroupSeparator);
        return separator < 0 ? value : value[..separator];
    }
}
