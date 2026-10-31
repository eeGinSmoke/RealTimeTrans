namespace RealTimeTrans.Pipeline;

/// <summary>
/// Splits a partial STT result into the part that held still since the last update and the
/// part still changing, so the UI can show which words have settled.
/// </summary>
public static class InterimText
{
    public static int StablePrefixLength(string previous, string current)
    {
        var limit = Math.Min(previous.Length, current.Length);
        var length = 0;
        while (length < limit && previous[length] == current[length])
            length++;

        // Don't call half a word stable. Languages without spaces (Chinese, Japanese) are unaffected.
        var next = length < current.Length ? current[length]
            : length < previous.Length ? previous[length]
            : ' ';
        if (IsWordChar(next))
        {
            while (length > 0 && IsWordChar(current[length - 1]))
                length--;
        }

        return length;
    }

    private static bool IsWordChar(char c) => char.IsAsciiLetterOrDigit(c) || c == '\'';
}
