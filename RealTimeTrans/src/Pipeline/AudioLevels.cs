using System.Text.RegularExpressions;

namespace RealTimeTrans.Pipeline;

/// <summary>
/// Level decisions for captured audio. Loopback audio often follows the system volume, so how loud
/// a chunk is says little about whether it holds speech: only near-digital silence can be skipped.
/// </summary>
public static partial class AudioLevels
{
    /// <summary>Peak below this (about -66 dBFS) counts as nothing playing.</summary>
    public const float SilencePeak = 0.0005f;

    private const float NormalizedPeak = 0.7f;
    private const float MaxGain = 200f;

    /// <summary>Peak of 16-bit little-endian PCM, from 0 to 1.</summary>
    public static float Peak(byte[] pcm16)
    {
        var peak = 0;
        for (var i = 0; i + 1 < pcm16.Length; i += 2)
        {
            int sample = (short)(pcm16[i] | pcm16[i + 1] << 8);
            peak = Math.Max(peak, Math.Abs(sample));
        }
        return peak / 32768f;
    }

    /// <summary>
    /// Scales quiet audio up to a normal level, so recognition doesn't depend on the volume setting.
    /// Audio that is already loud enough comes back as it is.
    /// </summary>
    public static byte[] Normalize(byte[] pcm16)
    {
        var peak = Peak(pcm16);
        if (peak <= 0 || peak >= NormalizedPeak)
            return pcm16;

        var gain = Math.Min(NormalizedPeak / peak, MaxGain);
        var output = new byte[pcm16.Length];
        for (var i = 0; i + 1 < pcm16.Length; i += 2)
        {
            int sample = (short)(pcm16[i] | pcm16[i + 1] << 8);
            var scaled = (short)Math.Clamp(sample * gain, short.MinValue, short.MaxValue);
            output[i] = (byte)(scaled & 0xFF);
            output[i + 1] = (byte)(scaled >> 8 & 0xFF);
        }
        return output;
    }

    /// <summary>
    /// Whisper labels audio without speech, as in "[BLANK_AUDIO]" or "(upbeat music)".
    /// A result holding nothing else isn't a sentence.
    /// </summary>
    public static bool IsOnlyNonSpeechLabels(string text) =>
        !NonSpeechLabel().Replace(text, string.Empty).Any(char.IsLetterOrDigit);

    [GeneratedRegex(@"\[[^\]]*\]|\([^)]*\)|（[^）]*）")]
    private static partial Regex NonSpeechLabel();
}
