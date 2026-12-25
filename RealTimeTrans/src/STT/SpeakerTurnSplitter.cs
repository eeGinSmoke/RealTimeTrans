namespace RealTimeTrans.STT;

/// <summary>
/// Pure helper that turns raw speaker-diarization segments (e.g. from pyannote 3.0)
/// into clean, non-fragmented turn ranges for slicing long audio chunks.
/// Intentionally conservative: overlapping crosstalk is kept intact so sentences are never chopped mid-meaning.
/// </summary>
public static class SpeakerTurnSplitter
{
    public readonly record struct RawTurn(double StartSeconds, double EndSeconds, int LocalSpeaker);

    public readonly record struct SampleRange(int StartSample, int EndSample, int LocalSpeaker)
    {
        public int Length => EndSample - StartSample;
    }

    public readonly record struct SplitResult(List<SampleRange> Ranges, bool HasSignificantOverlap, double OverlapSeconds);

    public const double DefaultMinTurnSeconds = 1.50;
    public const double DefaultMaxOverlapRatio = 0.08;
    public const double DefaultMaxOverlapSeconds = 0.35;

    /// <summary>
    /// Computes how many seconds of the audio have >= 2 distinct local speakers talking simultaneously.
    /// </summary>
    public static double ComputeOverlapSeconds(IReadOnlyList<RawTurn> rawTurns, double totalDuration)
    {
        if (rawTurns.Count < 2 || totalDuration <= 0)
            return 0.0;

        var events = new List<(double Time, int Delta, int Speaker)>(rawTurns.Count * 2);
        foreach (var t in rawTurns)
        {
            var s = Math.Clamp(t.StartSeconds, 0.0, totalDuration);
            var e = Math.Clamp(t.EndSeconds, 0.0, totalDuration);
            if (e <= s) continue;
            events.Add((s, 1, t.LocalSpeaker));
            events.Add((e, -1, t.LocalSpeaker));
        }

        if (events.Count < 4)
            return 0.0;

        events.Sort((a, b) => a.Time != b.Time ? a.Time.CompareTo(b.Time) : a.Delta.CompareTo(b.Delta));

        var activeCounts = new Dictionary<int, int>();
        double overlap = 0.0;
        double prevTime = events[0].Time;

        foreach (var (time, delta, speaker) in events)
        {
            if (time > prevTime && activeCounts.Count >= 2)
                overlap += time - prevTime;

            if (delta > 0)
            {
                activeCounts[speaker] = activeCounts.GetValueOrDefault(speaker) + 1;
            }
            else if (activeCounts.TryGetValue(speaker, out var c))
            {
                if (c <= 1) activeCounts.Remove(speaker);
                else activeCounts[speaker] = c - 1;
            }

            prevTime = time;
        }

        return overlap;
    }

    /// <summary>
    /// Evaluates whether a chunk contains overlapping speech or a clean, long-enough speaker turn switch.
    /// Returns an empty <see cref="SplitResult.Ranges"/> when overlap is detected or turns are too short,
    /// telling the caller to preserve the entire sentence intact.
    /// </summary>
    public static SplitResult AnalyzeAndBuildTurnRanges(
        IReadOnlyList<RawTurn> rawTurns,
        int totalSamples,
        int sampleRate,
        double minTurnSeconds = DefaultMinTurnSeconds,
        int padSamples = 0,
        double maxOverlapRatio = DefaultMaxOverlapRatio,
        double maxOverlapSeconds = DefaultMaxOverlapSeconds)
    {
        if (rawTurns.Count < 2 || totalSamples <= 0 || sampleRate <= 0)
            return new SplitResult(new List<SampleRange>(), HasSignificantOverlap: false, OverlapSeconds: 0.0);

        var totalDuration = (double)totalSamples / sampleRate;
        var overlapSeconds = ComputeOverlapSeconds(rawTurns, totalDuration);
        var hasOverlap = overlapSeconds >= maxOverlapSeconds ||
                         (totalDuration > 0 && overlapSeconds / totalDuration > maxOverlapRatio);

        // Never slice mid-sentence during overlapping crosstalk.
        if (hasOverlap)
            return new SplitResult(new List<SampleRange>(), HasSignificantOverlap: true, OverlapSeconds: overlapSeconds);

        var turns = rawTurns
            .Select(t => new RawTurn(
                Math.Clamp(t.StartSeconds, 0.0, totalDuration),
                Math.Clamp(t.EndSeconds, 0.0, totalDuration),
                t.LocalSpeaker))
            .Where(t => t.EndSeconds - t.StartSeconds > 0.05)
            .OrderBy(t => t.StartSeconds)
            .ToList();

        turns = MergeConsecutiveSameSpeaker(turns);
        if (turns.Count < 2)
            return new SplitResult(new List<SampleRange>(), HasSignificantOverlap: false, OverlapSeconds: overlapSeconds);

        // Absorb micro-fragments into the neighbor with the smaller gap so words are never chopped into tiny blips.
        var changed = true;
        while (changed && turns.Count >= 2)
        {
            changed = false;
            for (int i = 0; i < turns.Count; i++)
            {
                if (turns[i].EndSeconds - turns[i].StartSeconds >= minTurnSeconds)
                    continue;

                if (turns.Count == 1)
                    break;

                int mergeTarget;
                if (i == 0)
                {
                    mergeTarget = 1;
                }
                else if (i == turns.Count - 1)
                {
                    mergeTarget = i - 1;
                }
                else
                {
                    var leftGap = turns[i].StartSeconds - turns[i - 1].EndSeconds;
                    var rightGap = turns[i + 1].StartSeconds - turns[i].EndSeconds;
                    mergeTarget = leftGap <= rightGap ? i - 1 : i + 1;
                }

                var a = turns[i];
                var b = turns[mergeTarget];
                var merged = new RawTurn(
                    Math.Min(a.StartSeconds, b.StartSeconds),
                    Math.Max(a.EndSeconds, b.EndSeconds),
                    b.LocalSpeaker);

                turns[mergeTarget] = merged;
                turns.RemoveAt(i);
                turns = MergeConsecutiveSameSpeaker(turns);
                changed = true;
                break;
            }
        }

        // Verify we genuinely have >= 2 distinct speaker turns left.
        if (turns.Count < 2 || turns.Select(t => t.LocalSpeaker).Distinct().Count() < 2)
            return new SplitResult(new List<SampleRange>(), HasSignificantOverlap: false, OverlapSeconds: overlapSeconds);

        // Split midpoint of gaps using shared integer sample boundaries so slices align cleanly.
        var boundaries = new int[turns.Count + 1];
        boundaries[0] = 0;
        boundaries[turns.Count] = totalSamples;
        for (int i = 1; i < turns.Count; i++)
        {
            double midSec = (turns[i - 1].EndSeconds + turns[i].StartSeconds) * 0.5;
            boundaries[i] = Math.Clamp((int)Math.Round(midSec * sampleRate), boundaries[i - 1], totalSamples);
        }

        var ranges = new List<SampleRange>(turns.Count);
        for (int i = 0; i < turns.Count; i++)
        {
            int start = Math.Clamp(boundaries[i] - padSamples, 0, totalSamples);
            int end = Math.Clamp(boundaries[i + 1] + padSamples, start, totalSamples);

            if (end > start)
                ranges.Add(new SampleRange(start, end, turns[i].LocalSpeaker));
        }

        var validRanges = ranges.Count >= 2 ? ranges : new List<SampleRange>();
        return new SplitResult(validRanges, HasSignificantOverlap: false, OverlapSeconds: overlapSeconds);
    }

    public static List<SampleRange> BuildTurnRanges(
        IReadOnlyList<RawTurn> rawTurns,
        int totalSamples,
        int sampleRate,
        double minTurnSeconds = DefaultMinTurnSeconds,
        int padSamples = 0) =>
        AnalyzeAndBuildTurnRanges(rawTurns, totalSamples, sampleRate, minTurnSeconds, padSamples).Ranges;

    private static List<RawTurn> MergeConsecutiveSameSpeaker(List<RawTurn> input)
    {
        if (input.Count <= 1)
            return input;

        var merged = new List<RawTurn>(input.Count) { input[0] };
        for (int i = 1; i < input.Count; i++)
        {
            var last = merged[^1];
            var cur = input[i];
            if (cur.LocalSpeaker == last.LocalSpeaker)
            {
                merged[^1] = new RawTurn(
                    Math.Min(last.StartSeconds, cur.StartSeconds),
                    Math.Max(last.EndSeconds, cur.EndSeconds),
                    last.LocalSpeaker);
            }
            else
            {
                merged.Add(cur);
            }
        }

        return merged;
    }
}
