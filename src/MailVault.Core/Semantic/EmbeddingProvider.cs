using System.Numerics;
using System.Collections.Concurrent;
using Microsoft.ML.OnnxRuntime;
using Microsoft.ML.OnnxRuntime.Tensors;

namespace MailVault.Core.Semantic;

/// <summary>Turns texts into L2-normalised vectors. Runs locally: no text ever leaves the computer.</summary>
public interface IEmbeddingProvider
{
    /// <summary>Identifies the model; vectors of different models are never compared.</summary>
    string ModelId { get; }
    int Dimensions { get; }
    /// <param name="query">true for a search question, false for a stored document (e5 models use "query: "/"passage: " prefixes).</param>
    float[][] Embed(IReadOnlyList<string> texts, bool query);
}

/// <summary>
/// A sentence-embedding model in ONNX format with its <c>tokenizer.json</c> (e.g. multilingual-e5-small from Hugging Face,
/// converted to ONNX): mean pooling over the last hidden state, then L2 normalisation.
/// </summary>
public sealed class OnnxEmbeddingProvider : IEmbeddingProvider, IDisposable
{
    public const int MaxTokens = 512;
    private readonly InferenceSession _session;
    private readonly UnigramTokenizer _tokenizer;
    private readonly bool _tokenTypes;
    private readonly bool _e5;
    private readonly object _gate = new();

    public string ModelId { get; }
    public int Dimensions { get; }

    private OnnxEmbeddingProvider(string modelFile, string tokenizerFile, string modelId)
    {
        _tokenizer = UnigramTokenizer.Load(tokenizerFile);
        var options = new SessionOptions
        {
            GraphOptimizationLevel = GraphOptimizationLevel.ORT_ENABLE_ALL,
            IntraOpNumThreads = Math.Max(1, Environment.ProcessorCount - 1),
        };
        _session = new InferenceSession(modelFile, options);
        _tokenTypes = _session.InputMetadata.ContainsKey("token_type_ids");
        ModelId = modelId;
        _e5 = modelId.Contains("e5", StringComparison.OrdinalIgnoreCase);
        Dimensions = Embed(["dimension probe"], query: false)[0].Length;
    }

    private static readonly ConcurrentDictionary<string, Lazy<OnnxEmbeddingProvider>> Cache = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>Opens (once per process) the model in <paramref name="folder"/>; throws <see cref="ArgumentException"/> with a readable reason.</summary>
    public static OnnxEmbeddingProvider Open(string folder)
    {
        var (model, tokenizer) = Locate(folder);
        return Cache.GetOrAdd(Path.GetFullPath(folder), _ => new Lazy<OnnxEmbeddingProvider>(() =>
            new OnnxEmbeddingProvider(model, tokenizer, IdFor(folder, model)))).Value;
    }

    /// <summary>The model label stored with each vector: model folder name / model file name.</summary>
    public static string IdFor(string folder, string model) => new DirectoryInfo(folder).Name + "/" + Path.GetFileNameWithoutExtension(model);

    /// <summary>The .onnx file (quantized preferred) and tokenizer.json of a model folder.</summary>
    public static (string Model, string Tokenizer) Locate(string folder)
    {
        if (string.IsNullOrWhiteSpace(folder) || !Directory.Exists(folder)) throw new ArgumentException($"Model folder not found: '{folder}'.");
        var tokenizer = new[] { "tokenizer.json", Path.Combine("onnx", "tokenizer.json") }.Select(f => Path.Combine(folder, f)).FirstOrDefault(File.Exists)
                        ?? throw new ArgumentException($"No tokenizer.json in '{folder}'.");
        var model = new[] { "onnx/model_quantized.onnx", "model_quantized.onnx", "onnx/model.onnx", "model.onnx" }
                        .Select(f => Path.Combine(folder, f.Replace('/', Path.DirectorySeparatorChar))).FirstOrDefault(File.Exists)
                    ?? Directory.GetFiles(folder, "*.onnx", SearchOption.AllDirectories).FirstOrDefault()
                    ?? throw new ArgumentException($"No .onnx model in '{folder}'.");
        return (model, tokenizer);
    }

    public float[][] Embed(IReadOnlyList<string> texts, bool query)
    {
        if (texts.Count == 0) return [];
        var encoded = texts.Select(t => _tokenizer.Encode((_e5 ? (query ? "query: " : "passage: ") : "") + t, MaxTokens)).ToList();
        var len = encoded.Max(e => e.Length);
        var b = encoded.Count;
        var ids = new DenseTensor<long>([b, len]);
        var mask = new DenseTensor<long>([b, len]);
        var types = new DenseTensor<long>([b, len]);
        for (int i = 0; i < b; i++)
            for (int j = 0; j < len; j++)
            {
                var has = j < encoded[i].Length;
                ids[i, j] = has ? encoded[i][j] : _tokenizer.PadId;
                mask[i, j] = has ? 1 : 0;
            }
        var inputs = new List<NamedOnnxValue>
        {
            NamedOnnxValue.CreateFromTensor("input_ids", ids),
            NamedOnnxValue.CreateFromTensor("attention_mask", mask),
        };
        if (_tokenTypes) inputs.Add(NamedOnnxValue.CreateFromTensor("token_type_ids", types));
        lock (_gate)
        {
            using var results = _session.Run(inputs);
            var hidden = results.First().AsTensor<float>();   // [batch, tokens, dim]
            var dim = hidden.Dimensions[2];
            var output = new float[b][];
            for (int i = 0; i < b; i++)
            {
                var v = new float[dim];
                var n = encoded[i].Length;
                for (int j = 0; j < n; j++)
                    for (int d = 0; d < dim; d++) v[d] += hidden[i, j, d];
                output[i] = VectorMath.Normalize(v);
            }
            return output;
        }
    }

    public void Dispose() => _session.Dispose();
}

public static class VectorMath
{
    public static float[] Normalize(float[] v)
    {
        double sum = 0;
        foreach (var x in v) sum += x * x;
        var norm = (float)Math.Sqrt(sum);
        if (norm > 0) for (int i = 0; i < v.Length; i++) v[i] /= norm;
        return v;
    }

    /// <summary>8-bit quantisation (one scale per vector): 4× smaller, cosine stays within ~1%.</summary>
    public static (sbyte[] Values, float Scale) Quantize(float[] v)
    {
        var max = v.Max(Math.Abs);
        var scale = max > 0 ? max / 127f : 1f;
        var q = new sbyte[v.Length];
        for (int i = 0; i < v.Length; i++) q[i] = (sbyte)Math.Clamp(Math.Round(v[i] / scale), -127, 127);
        return (q, scale);
    }

    public static float Dot(float[] q, ReadOnlySpan<sbyte> v, float scale)
    {
        float s = 0;
        var i = 0;
        // one register of bytes at a time, widened to four of floats; the rest one by one
        if (Vector.IsHardwareAccelerated && v.Length >= q.Length)
        {
            var sum = Vector<float>.Zero;
            int step = Vector<sbyte>.Count, lane = Vector<float>.Count;
            for (; i <= q.Length - step; i += step)
            {
                Vector.Widen(new Vector<sbyte>(v[i..]), out var lo, out var hi);
                Vector.Widen(lo, out var a, out var b);
                Vector.Widen(hi, out var c, out var d);
                sum += new Vector<float>(q, i) * Vector.ConvertToSingle(a) + new Vector<float>(q, i + lane) * Vector.ConvertToSingle(b)
                       + new Vector<float>(q, i + 2 * lane) * Vector.ConvertToSingle(c) + new Vector<float>(q, i + 3 * lane) * Vector.ConvertToSingle(d);
            }
            s = Vector.Sum(sum);
        }
        for (; i < q.Length; i++) s += q[i] * v[i];
        return s * scale;
    }
}
