namespace RealTimeTrans.STT;

/// <summary>
/// Result of assigning a voiceprint embedding to a session speaker ID.
/// </summary>
public readonly record struct SpeakerAssignment(int? SpeakerId, double BestSimilarity, string Note);

/// <summary>
/// Robust online speaker clusterer for real-time diarization.
/// Improvements over naive greedy clustering:
/// - Higher minimum duration (default 1.3s) before enrolling or adapting voiceprints.
/// - Tentative pending-candidate confirmation: a single off-distribution utterance (shout, laugh, noise)
///   never spawns a permanent ghost speaker ID; a new speaker must appear twice with consistent voiceprint.
/// - Overlap protection: overlapping speech never creates new IDs and never pollutes existing centroids.
/// - Automatic centroid merging: if two speakers converge above the merge threshold, the higher ID merges
///   back into the lower ID via an alias table so existing subtitle colors stay consistent.
/// </summary>
public sealed class OnlineSpeakerTracker
{
    public const int DefaultMaxSpeakers = 8;
    public const double DefaultSimilarityThreshold = 0.44;
    public const double DefaultMinEnrollDurationSeconds = 1.3;
    private const int MaxPendingCandidates = 6;

    private readonly List<SpeakerCentroid> _speakers = new();
    private readonly List<PendingCandidate> _pending = new();
    private readonly Dictionary<int, int> _aliases = new();
    private readonly double _threshold;
    private readonly double _mergeThreshold;
    private readonly int _maxSpeakers;
    private readonly double _minEnrollDurationSeconds;
    private int _nextSpeakerId = 1;
    private int? _lastSpeakerId;

    private sealed class SpeakerCentroid
    {
        public int Id { get; }
        public float[] Vector { get; set; }
        public int Count { get; set; }

        public SpeakerCentroid(int id, float[] normalizedVector, int count = 1)
        {
            Id = id;
            Vector = normalizedVector;
            Count = count;
        }
    }

    private sealed class PendingCandidate
    {
        public float[] Vector { get; }
        public PendingCandidate(float[] normalizedVector) => Vector = normalizedVector;
    }

    public int SpeakerCount => _speakers.Count;

    public OnlineSpeakerTracker(
        double similarityThreshold = DefaultSimilarityThreshold,
        int maxSpeakers = DefaultMaxSpeakers,
        double minEnrollDurationSeconds = DefaultMinEnrollDurationSeconds)
    {
        _threshold = Math.Clamp(similarityThreshold, 0.20, 0.90);
        _mergeThreshold = Math.Clamp(Math.Max(_threshold + 0.18, 0.62), 0.55, 0.92);
        _maxSpeakers = Math.Max(1, maxSpeakers);
        _minEnrollDurationSeconds = Math.Max(0.2, minEnrollDurationSeconds);
    }

    public int? Assign(ReadOnlySpan<float> embedding, double durationSeconds, bool isOverlapping = false) =>
        AssignDetailed(embedding, durationSeconds, isOverlapping).SpeakerId;

    /// <summary>
    /// Assigns a 1-based canonical speaker ID (e.g., 1 for S1, 2 for S2) with diagnostic similarity info.
    /// </summary>
    public SpeakerAssignment AssignDetailed(ReadOnlySpan<float> embedding, double durationSeconds, bool isOverlapping = false)
    {
        var normalized = NormalizeCopy(embedding);
        if (normalized == null)
            return new SpeakerAssignment(null, 0.0, "无效声纹");

        var canEnrollOrUpdate = !isOverlapping && durationSeconds >= _minEnrollDurationSeconds;

        if (_speakers.Count == 0)
        {
            if (!canEnrollOrUpdate)
                return new SpeakerAssignment(null, 0.0, isOverlapping ? "重叠跳过" : "过短跳过");

            var firstId = _nextSpeakerId++;
            _speakers.Add(new SpeakerCentroid(firstId, normalized));
            _lastSpeakerId = firstId;
            return new SpeakerAssignment(firstId, 1.0, "新建");
        }

        int bestIdx = 0;
        double bestSim = double.NegativeInfinity;
        for (int i = 0; i < _speakers.Count; i++)
        {
            var sim = Dot(_speakers[i].Vector, normalized);
            if (sim > bestSim)
            {
                bestSim = sim;
                bestIdx = i;
            }
        }

        var best = _speakers[bestIdx];

        if (bestSim >= _threshold)
        {
            if (canEnrollOrUpdate)
            {
                UpdateCentroid(best, normalized);
                TryMergeSimilarSpeakers();
            }

            var canonical = ResolveAlias(best.Id);
            _lastSpeakerId = canonical;
            return new SpeakerAssignment(canonical, bestSim, isOverlapping ? "重叠保护" : "匹配");
        }

        // Overlapping speech below threshold: never create new speaker or mutate centroids.
        if (isOverlapping)
        {
            var fallback = bestSim >= _threshold - 0.12 ? ResolveAlias(best.Id) : _lastSpeakerId ?? ResolveAlias(best.Id);
            _lastSpeakerId = fallback;
            return new SpeakerAssignment(fallback, bestSim, "重叠保护");
        }

        // Short utterance below threshold: follow best close match or previous speaker, never mint a new ID.
        if (!canEnrollOrUpdate)
        {
            var fallback = bestSim >= _threshold - 0.12 ? ResolveAlias(best.Id) : _lastSpeakerId ?? ResolveAlias(best.Id);
            _lastSpeakerId = fallback;
            return new SpeakerAssignment(fallback, bestSim, "短句沿用");
        }

        // Clean long utterance below threshold: require confirmation from a matching pending candidate
        // before minting a permanent new speaker ID.
        if (_speakers.Count < _maxSpeakers)
        {
            int bestPendingIdx = -1;
            double bestPendingSim = double.NegativeInfinity;
            for (int i = 0; i < _pending.Count; i++)
            {
                var pSim = Dot(_pending[i].Vector, normalized);
                if (pSim > bestPendingSim)
                {
                    bestPendingSim = pSim;
                    bestPendingIdx = i;
                }
            }

            if (bestPendingIdx >= 0 && bestPendingSim >= _threshold)
            {
                var seed = _pending[bestPendingIdx].Vector;
                _pending.RemoveAt(bestPendingIdx);

                var mergedVec = AverageNormalized(seed, 1, normalized, 1);
                var newId = _nextSpeakerId++;
                _speakers.Add(new SpeakerCentroid(newId, mergedVec, count: 2));
                _lastSpeakerId = newId;
                return new SpeakerAssignment(newId, bestPendingSim, "确认新建");
            }

            // Store as tentative candidate and keep the previous/closest speaker for this utterance.
            if (_pending.Count >= MaxPendingCandidates)
                _pending.RemoveAt(0);
            _pending.Add(new PendingCandidate(normalized));

            var tentativeFallback = _lastSpeakerId ?? ResolveAlias(best.Id);
            return new SpeakerAssignment(tentativeFallback, bestSim, "待确认");
        }

        // Cap reached: assign to the closest existing speaker.
        var capped = ResolveAlias(best.Id);
        _lastSpeakerId = capped;
        return new SpeakerAssignment(capped, bestSim, "上限归并");
    }

    public void Reset()
    {
        _speakers.Clear();
        _pending.Clear();
        _aliases.Clear();
        _nextSpeakerId = 1;
        _lastSpeakerId = null;
    }

    private int ResolveAlias(int id)
    {
        while (_aliases.TryGetValue(id, out var mapped) && mapped != id)
            id = mapped;
        return id;
    }

    private void TryMergeSimilarSpeakers()
    {
        var mergedAny = true;
        while (mergedAny && _speakers.Count >= 2)
        {
            mergedAny = false;
            for (int i = 0; i < _speakers.Count; i++)
            {
                for (int j = i + 1; j < _speakers.Count; j++)
                {
                    var sim = Dot(_speakers[i].Vector, _speakers[j].Vector);
                    if (sim < _mergeThreshold)
                        continue;

                    // Keep the lower ID canonical so labels stay intuitive.
                    var keep = _speakers[i].Id <= _speakers[j].Id ? _speakers[i] : _speakers[j];
                    var drop = ReferenceEquals(keep, _speakers[i]) ? _speakers[j] : _speakers[i];

                    keep.Vector = AverageNormalized(keep.Vector, keep.Count, drop.Vector, drop.Count);
                    keep.Count += drop.Count;
                    _aliases[drop.Id] = keep.Id;
                    if (_lastSpeakerId == drop.Id)
                        _lastSpeakerId = keep.Id;

                    _speakers.Remove(drop);
                    mergedAny = true;
                    break;
                }
                if (mergedAny)
                    break;
            }
        }
    }

    private static void UpdateCentroid(SpeakerCentroid centroid, float[] sample)
    {
        if (centroid.Vector.Length != sample.Length)
            return;

        // Faster adaptation early on, settling to a gentle EMA so the voiceprint stays anchored.
        centroid.Count++;
        float alpha = MathF.Max(0.12f, 1.0f / MathF.Min(centroid.Count, 8));
        float oneMinus = 1.0f - alpha;

        double normSq = 0;
        for (int i = 0; i < sample.Length; i++)
        {
            var v = centroid.Vector[i] * oneMinus + sample[i] * alpha;
            centroid.Vector[i] = v;
            normSq += v * v;
        }

        NormalizeInPlace(centroid.Vector, normSq);
    }

    private static float[] AverageNormalized(float[] a, int weightA, float[] b, int weightB)
    {
        var result = new float[a.Length];
        double normSq = 0;
        for (int i = 0; i < a.Length; i++)
        {
            var v = a[i] * weightA + b[i] * weightB;
            result[i] = v;
            normSq += v * v;
        }

        NormalizeInPlace(result, normSq);
        return result;
    }

    private static void NormalizeInPlace(float[] vector, double normSq)
    {
        if (normSq <= 1e-12)
            return;

        var invNorm = (float)(1.0 / Math.Sqrt(normSq));
        for (int i = 0; i < vector.Length; i++)
            vector[i] *= invNorm;
    }

    private static float[]? NormalizeCopy(ReadOnlySpan<float> embedding)
    {
        if (embedding.IsEmpty)
            return null;

        double normSq = 0;
        for (int i = 0; i < embedding.Length; i++)
        {
            var v = embedding[i];
            if (!float.IsFinite(v))
                return null;
            normSq += v * v;
        }

        if (normSq <= 1e-12)
            return null;

        var invNorm = (float)(1.0 / Math.Sqrt(normSq));
        var copy = new float[embedding.Length];
        for (int i = 0; i < embedding.Length; i++)
            copy[i] = embedding[i] * invNorm;

        return copy;
    }

    private static double Dot(float[] a, float[] b)
    {
        if (a.Length != b.Length)
            return -1.0;

        double sum = 0;
        for (int i = 0; i < a.Length; i++)
            sum += a[i] * b[i];
        return sum;
    }
}
