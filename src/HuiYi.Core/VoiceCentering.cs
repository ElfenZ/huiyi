using System.Text.Json;

namespace HuiYi;

public static class VoiceCentering
{
    // The caller supplies stable centroids only. Each voice contributes one vote.
    public static Dictionary<string, float[]> Center(IReadOnlyDictionary<string, float[]> stable)
    {
        var result = new Dictionary<string, float[]>();
        foreach (var group in stable.Where(kv => kv.Value is { Length: > 0 }).GroupBy(kv => kv.Value.Length))
        {
            var voices = group.ToArray();
            if (voices.Length < 3) continue;
            var mean = new double[group.Key];
            foreach (var (_, v) in voices)
                for (var i = 0; i < mean.Length; i++) mean[i] += (double)v[i] / voices.Length;
            foreach (var (key, v) in voices)
            {
                var residual = new float[v.Length];
                for (var i = 0; i < v.Length; i++) residual[i] = (float)(v[i] - mean[i]);
                if (VoiceLibrary.Normalize(residual) is { } centered) result[key] = centered;
            }
        }
        return result;
    }

    public static Dictionary<string, float[]> StableFrom(Session? session)
    {
        if (session?.VoiceVectors == null) return new();
        return session.Lines.Where(l => l.Speaker == "them" && l.Voice != null)
            .GroupBy(l => l.Voice!.Value.ToString()).Where(g => g.Skip(1).Any() && session.VoiceVectors.ContainsKey(g.Key))
            .ToDictionary(g => g.Key, g => session.VoiceVectors[g.Key]);
    }

    // Historical files did not store utterance counts alongside the vectors. Migration and
    // evaluation use the saved centroids as the proxy rather than opening transcript data.
    public static (Dictionary<string, float[]> Vectors, Dictionary<string, string> Names) ReadHistory(string file)
    {
        var bytes = File.ReadAllBytes(file).AsSpan();
        if (bytes.StartsWith(new byte[] { 0xef, 0xbb, 0xbf })) bytes = bytes[3..];
        var reader = new Utf8JsonReader(bytes);
        if (!reader.Read() || reader.TokenType != JsonTokenType.StartObject) throw new JsonException();
        Dictionary<string, float[]>? vectors = null;
        Dictionary<string, string>? names = null;
        while (reader.Read() && reader.TokenType == JsonTokenType.PropertyName)
        {
            var isVectors = reader.ValueTextEquals("voiceVectors"u8);
            var isNames = reader.ValueTextEquals("voiceNames"u8);
            if (!reader.Read()) throw new JsonException();
            if (isVectors) vectors = JsonSerializer.Deserialize<Dictionary<string, float[]>>(ref reader, Json.Options);
            else if (isNames) names = JsonSerializer.Deserialize<Dictionary<string, string>>(ref reader, Json.Options);
            else reader.Skip(); // Do not decode or materialize transcript, notes or other fields.
        }
        return (vectors ?? new(), names ?? new());
    }
}
