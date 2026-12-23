namespace OpenCap.Core.Meetings;

/// <summary>Conservative model-specific matching; scores are not identity probabilities.</summary>
public static class SpeakerVoiceprintMath
{
    public static bool Normalize(float[] vector)
    {
        if (vector is null || vector.Length is < 1 or > 4096 || vector.Any(value => !float.IsFinite(value))) return false;
        double sum = 0;
        foreach (float value in vector) sum += (double)value * value;
        double norm = Math.Sqrt(sum);
        if (!double.IsFinite(norm) || norm < 1e-6) return false;
        for (int i = 0; i < vector.Length; i++) vector[i] = (float)(vector[i] / norm);
        return true;
    }

    public static double? Similarity(SpeakerVoiceprint left, SpeakerVoiceprint right)
    {
        if (left is null || right is null || string.IsNullOrWhiteSpace(left.Model) || left.Model != right.Model
            || left.VoicedMs < 3000 || right.VoicedMs < 3000 || left.Vector is null || right.Vector is null
            || left.Vector.Length != right.Vector.Length || left.Vector.Length is < 1 or > 4096) return null;
        double dot = 0, aa = 0, bb = 0;
        for (int i = 0; i < left.Vector.Length; i++)
        {
            float a = left.Vector[i], b = right.Vector[i];
            if (!float.IsFinite(a) || !float.IsFinite(b)) return null;
            dot += (double)a * b; aa += (double)a * a; bb += (double)b * b;
        }
        double denominator = Math.Sqrt(aa) * Math.Sqrt(bb);
        return double.IsFinite(denominator) && denominator >= 1e-12 ? dot / denominator : null;
    }

    public static IReadOnlyDictionary<uint, SpeakerVoiceProfile> Match(
        IReadOnlyDictionary<uint, SpeakerVoiceprint> prints, IReadOnlyList<SpeakerVoiceProfile> profiles,
        IReadOnlySet<uint> alreadyNamed, IReadOnlySet<string> reservedProfiles, CancellationToken token = default)
    {
        var proposals = new Dictionary<uint, SpeakerVoiceProfile>();
        long comparisons = 0, vectorValues = 0;
        var profileIds = new HashSet<string>(StringComparer.Ordinal);
        foreach (SpeakerVoiceProfile profile in profiles)
        {
            token.ThrowIfCancellationRequested();
            if (profile is null || string.IsNullOrWhiteSpace(profile.Id) || profile.Id.Length > 256
                || string.IsNullOrWhiteSpace(profile.Name) || profile.Name.Length > 256
                || profile.Name.Any(char.IsControl) || profile.Id.Any(char.IsControl)
                || profile.Samples is null || !profileIds.Add(profile.Id))
                throw new InvalidDataException("声纹档案身份无效或重复，已跳过自动匹配。");
        }
        foreach ((uint id, SpeakerVoiceprint print) in prints)
        {
            token.ThrowIfCancellationRequested();
            var ranked = new List<(SpeakerVoiceProfile Profile, double Score)>();
            foreach (SpeakerVoiceProfile profile in profiles)
            {
                token.ThrowIfCancellationRequested();
                if (++comparisons > 1_000_000) throw new InvalidDataException("声纹比较数量过多，已跳过自动匹配。");
                double best = double.NegativeInfinity;
                foreach (SpeakerVoiceprint sample in profile.Samples)
                {
                    token.ThrowIfCancellationRequested();
                    if (++comparisons > 1_000_000 || (vectorValues += sample.Vector?.Length ?? 0) > 100_000_000)
                        throw new InvalidDataException("声纹比较数量过多，已跳过自动匹配。");
                    double? score = Similarity(print, sample);
                    if (score is { } value) best = Math.Max(best, value);
                }
                if (double.IsFinite(best)) ranked.Add((profile, best));
            }
            var scores = ranked.OrderByDescending(candidate => candidate.Score)
                .ThenBy(candidate => candidate.Profile.Id, StringComparer.Ordinal).ToArray();
            if (scores.Length > 0 && scores[0].Score >= 0.72 && (scores.Length == 1 || scores[0].Score - scores[1].Score >= 0.10))
                proposals[id] = scores[0].Profile;
        }
        var counts = proposals.Values.GroupBy(profile => profile.Id, StringComparer.Ordinal)
            .ToDictionary(group => group.Key, group => group.Count(), StringComparer.Ordinal);
        return proposals.Where(pair => counts[pair.Value.Id] == 1 && !alreadyNamed.Contains(pair.Key)
            && !reservedProfiles.Contains(pair.Value.Id)).ToDictionary(pair => pair.Key, pair => pair.Value);
    }
}
