namespace RealTimeTrans.STT;

/// <summary>
/// Lightweight online speaker clusterer for real-time diarization.
/// Maintains L2-normalized centroid embeddings for up to <see cref="MaxSpeakers"/> speakers
/// and assigns incoming speech segments via cosine similarity.
///
/// Short interjections below <see cref="MinEnrollDurationSeconds"/> never create new speaker IDs
/// and never perturb existing centroids, preventing noisy label churn on brief fillers like "yeah".
/// </summary>
public sealed class OnlineSpeakerTracker
{
    public const int DefaultMaxSpeakers = 8;
    public const double DefaultSimilarityThreshold = 0.50;
    public const double DefaultMinEnrollDurationSeconds = 0.6;

    private readonly List<SpeakerCentroid> _speakers = new();
    private readonly double _threshold;
    private readonly int _maxSpeakers;
    private readonly double _minEnrollDurationSeconds;
    private int? _lastSpeakerId;

    private sealed class SpeakerCentroid
    {
        public int Id { get; }
        public float[] Vector { get; set; }
        public int Count { get; set; }

        public SpeakerCentroid(int id, float[] normalizedVector)
        {
            Id = id;
            Vector = normalizedVector;
            Count = 1;
        }
    }

    public int SpeakerCount => _speakers.Count;

    public OnlineSpeakerTracker(
        double similarityThreshold = DefaultSimilarityThreshold,
        int maxSpeakers = DefaultMaxSpeakers,
        double minEnrollDurationSeconds = DefaultMinEnrollDurationSeconds)
    {
        _threshold = Math.Clamp(similarityThreshold, 0.20, 0.90);
        _maxSpeakers = Math.Max(1, maxSpeakers);
        _minEnrollDurationSeconds = Math.Max(0.1, minEnrollDurationSeconds);
    }

    /// <summary>
    /// Assigns a 1-based speaker ID (e.g., 1 for S1, 2 for S2) to the given voiceprint embedding.
    /// Returns null when the embedding is invalid or the very first utterance is too short to enroll.
    /// </summary>
    public int? Assign(ReadOnlySpan<float> embedding, double durationSeconds)
    {
        var normalized = NormalizeCopy(embedding);
        if (normalized == null)
            return null;

        var canEnrollOrUpdate = durationSeconds >= _minEnrollDurationSeconds;

        if (_speakers.Count == 0)
        {
            if (!canEnrollOrUpdate)
                return null;

            _speakers.Add(new SpeakerCentroid(1, normalized));
            _lastSpeakerId = 1;
            return 1;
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
                UpdateCentroid(best, normalized);
            _lastSpeakerId = best.Id;
            return best.Id;
        }

        // Short utterance below threshold: avoid minting a noisy new speaker.
        if (!canEnrollOrUpdate)
        {
            var fallback = bestSim >= _threshold - 0.12 ? best.Id : _lastSpeakerId ?? best.Id;
            _lastSpeakerId = fallback;
            return fallback;
        }

        if (_speakers.Count < _maxSpeakers)
        {
            var newId = _speakers.Count + 1;
            _speakers.Add(new SpeakerCentroid(newId, normalized));
            _lastSpeakerId = newId;
            return newId;
        }

        // Cap reached: assign to the closest speaker without mutating its centroid sharply.
        _lastSpeakerId = best.Id;
        return best.Id;
    }

    public void Reset()
    {
        _speakers.Clear();
        _lastSpeakerId = null;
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

        if (normSq > 1e-12)
        {
            var invNorm = (float)(1.0 / Math.Sqrt(normSq));
            for (int i = 0; i < centroid.Vector.Length; i++)
                centroid.Vector[i] *= invNorm;
        }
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
