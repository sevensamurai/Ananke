using System.Security.Cryptography;
using System.Text;
using Ananke.Abstractions.Agents;

namespace Ananke.Benchmarks.Knowledge;

/// <summary>
/// Keeps every vector the inner embedder makes, by the SHA-256 of its text, in one file per model, so a rerun embeds
/// only what changed. The file holds vectors only.
/// </summary>
internal sealed class CachedEmbedder(IEmbeddingModel inner, string file) : IEmbeddingModel
{
    private readonly Dictionary<string, float[]> _vectors = Load(file);
    private readonly Lock _lock = new();
    private int _added;

    public EmbeddingModelIdentity? Identity => inner.Identity;

    public int Hits { get; private set; }

    public async Task<ReadOnlyMemory<float>> EmbedAsync(string text, CancellationToken ct = default) =>
        (await EmbedBatchAsync([text], ct))[0];

    public async Task<IReadOnlyList<ReadOnlyMemory<float>>> EmbedBatchAsync(IReadOnlyList<string> texts, CancellationToken ct = default)
    {
        var keys = texts.Select(Key).ToArray();
        List<int> missing;
        lock (_lock)
        {
            missing = [.. Enumerable.Range(0, texts.Count).Where(i => !_vectors.ContainsKey(keys[i]))];
            Hits += texts.Count - missing.Count;
        }
        if (missing.Count > 0)
        {
            var made = await inner.EmbedBatchAsync([.. missing.Select(i => texts[i])], ct);
            lock (_lock)
            {
                for (var j = 0; j < missing.Count; j++)
                    _vectors[keys[missing[j]]] = made[j].ToArray();
                _added += missing.Count;
            }
        }
        lock (_lock)
            return [.. keys.Select(k => (ReadOnlyMemory<float>)_vectors[k])];
    }

    /// <summary>Writes the cache when anything was added.</summary>
    public void Save()
    {
        lock (_lock)
        {
            if (_added == 0)
                return;
            Directory.CreateDirectory(Path.GetDirectoryName(file)!);
            using var writer = new BinaryWriter(File.Create(file + ".tmp"));
            writer.Write(_vectors.Count);
            foreach (var (key, vector) in _vectors)
            {
                writer.Write(key);
                writer.Write(vector.Length);
                foreach (var value in vector)
                    writer.Write(value);
            }
            writer.Close();
            File.Move(file + ".tmp", file, overwrite: true);
            _added = 0;
        }
    }

    private static string Key(string text) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(text)));

    private static Dictionary<string, float[]> Load(string file)
    {
        var vectors = new Dictionary<string, float[]>(StringComparer.Ordinal);
        if (!File.Exists(file))
            return vectors;
        using var reader = new BinaryReader(File.OpenRead(file));
        var count = reader.ReadInt32();
        for (var i = 0; i < count; i++)
        {
            var key = reader.ReadString();
            var length = reader.ReadInt32();
            if (length is < 1 or > 4096)
                throw new InvalidDataException($"{file}: a vector of {length} values");
            var vector = new float[length];
            for (var j = 0; j < length; j++)
                vector[j] = reader.ReadSingle();
            vectors[key] = vector;
        }
        return vectors;
    }
}
