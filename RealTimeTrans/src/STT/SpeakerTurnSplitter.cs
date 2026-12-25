namespace RealTimeTrans.STT;

/// <summary>
/// Pure helper that turns raw speaker-diarization segments (e.g. from pyannote 3.0)
/// into clean, non-fragmented turn ranges for slicing long audio chunks.
/// </summary>
public static class SpeakerTurnSplitter
{
    public readonly record struct RawTurn(double StartSeconds, double EndSeconds, int LocalSpeaker);

    public readonly record struct SampleRange(int StartSample, int EndSample, int LocalSpeaker)
    {
        public int Length => EndSample - StartSample;
    }

    /// <summary>
    /// Cleans, merges adjacent same-speaker turns, and absorbs tiny fragments below <paramref name="minTurnSeconds"/>.
    /// Returns at least 2 ranges only when a genuine mid-segment speaker switch exists; otherwise returns an empty list
    /// so the caller keeps the whole segment intact without unnecessary slicing.
    /// </summary>
    public static List<SampleRange> BuildTurnRanges(
        IReadOnlyList<RawTurn> rawTurns,
        int totalSamples,
        int sampleRate,
        double minTurnSeconds = 0.65,
        int padSamples = 0)
    {
        if (rawTurns.Count < 2 || totalSamples <= 0 || sampleRate <= 0)
            return new List<SampleRange>();

        var totalDuration = (double)totalSamples / sampleRate;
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
            return new List<SampleRange>();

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
            return new List<SampleRange>();

        // Split midpoint of gaps so nothing spoken in the boundary transition is lost.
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

        return ranges.Count >= 2 ? ranges : new List<SampleRange>();
    }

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
