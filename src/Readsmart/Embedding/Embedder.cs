using System.Numerics.Tensors;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using Microsoft.Extensions.Options;
using Microsoft.ML.OnnxRuntime;
using Microsoft.ML.Tokenizers;
using SessionOptions = Microsoft.ML.OnnxRuntime.SessionOptions;

namespace Readsmart.Embedding;

public interface IEmbedder
{
    /// <summary>False when no model is installed; search then runs on keywords alone.</summary>
    bool Available { get; }

    /// <summary>Identifies the model file and pooling. Vectors made under another name don't compare.</summary>
    string ModelName { get; }

    /// <summary>For the backfill, on its own capped threads.</summary>
    float[][] EmbedPassages(IReadOnlyList<string> texts);

    /// <summary>For a search. Never waits behind <see cref="EmbedPassages"/>.</summary>
    float[] EmbedQuery(string text);
}

/// <summary>bge-small-en-v1.5 through ONNX Runtime, in this process, on CPU.</summary>
public sealed class OnnxEmbedder : IEmbedder, IDisposable
{
    public const int Dimensions = 384;
    private const int MaxTokens = 512;

    /// <summary>The instruction bge was trained to see on queries, and only on queries.</summary>
    private const string QueryPrefix = "Represent this sentence for searching relevant passages: ";

    private readonly InferenceSession? _passages;
    private readonly InferenceSession? _queries;
    private readonly BertTokenizer? _tokenizer;

    public bool Available => _passages is not null;
    public string ModelName { get; } = "none";

    public OnnxEmbedder(IOptions<ReadsmartOptions> options, ILogger<OnnxEmbedder> logger)
    {
        var settings = options.Value.Embedding;
        var model = Path.Combine(settings.ModelDir, "model.onnx");
        var vocab = Path.Combine(settings.ModelDir, "vocab.txt");
        if (!File.Exists(model) || !File.Exists(vocab))
        {
            logger.LogWarning("No embedding model in {Dir}; search is keyword-only. scripts/fetch-model.sh installs one", settings.ModelDir);
            return;
        }

        using (var file = File.OpenRead(model))
        {
            ModelName = "bge-small-en-v1.5/cls/" + Convert.ToHexStringLower(SHA256.HashData(file))[..12];
        }

        _tokenizer = BertTokenizer.Create(vocab);
        // Two sessions, so a query has its own thread and doesn't wait for a backfill batch.
        _passages = new InferenceSession(model, Threads(Math.Max(1, settings.Threads)));
        _queries = new InferenceSession(model, Threads(1));
        logger.LogInformation("Embedding with {Model} on {Threads} threads", ModelName, settings.Threads);
    }

    private static SessionOptions Threads(int count)
    {
        var options = new SessionOptions
        {
            IntraOpNumThreads = count,
            InterOpNumThreads = 1,
            ExecutionMode = ExecutionMode.ORT_SEQUENTIAL,
            GraphOptimizationLevel = GraphOptimizationLevel.ORT_ENABLE_ALL,
        };
        // Spinning threads would burn the pod's CPU limit while they wait for work.
        options.AddSessionConfigEntry("session.intra_op.allow_spinning", "0");
        return options;
    }

    public float[][] EmbedPassages(IReadOnlyList<string> texts) => Run(_passages, texts);

    public float[] EmbedQuery(string text) => Run(_queries, [QueryPrefix + text])[0];

    private float[][] Run(InferenceSession? session, IReadOnlyList<string> texts)
    {
        if (session is null || _tokenizer is null) throw new InvalidOperationException("No embedding model is installed.");
        if (texts.Count == 0) return [];

        var tokens = texts.Select(t => _tokenizer.EncodeToIds(t, MaxTokens, out _, out _)).ToArray();
        var width = tokens.Max(t => t.Count);
        long[] shape = [texts.Count, width];

        var ids = new long[texts.Count * width];
        var mask = new long[texts.Count * width];
        for (var row = 0; row < tokens.Length; row++)
        {
            for (var i = 0; i < tokens[row].Count; i++)
            {
                ids[row * width + i] = tokens[row][i];
                mask[row * width + i] = 1;
            }
        }

        using var idsValue = OrtValue.CreateTensorValueFromMemory(ids, shape);
        using var maskValue = OrtValue.CreateTensorValueFromMemory(mask, shape);
        using var typesValue = OrtValue.CreateTensorValueFromMemory(new long[ids.Length], shape);
        using var run = new RunOptions();
        using var outputs = session.Run(run, new Dictionary<string, OrtValue>
        {
            ["input_ids"] = idsValue,
            ["attention_mask"] = maskValue,
            ["token_type_ids"] = typesValue,
        }, ["last_hidden_state"]);

        // bge pools on the first token, [CLS].
        var hidden = outputs[0].GetTensorDataAsSpan<float>();
        var vectors = new float[texts.Count][];
        for (var row = 0; row < vectors.Length; row++)
        {
            vectors[row] = Normalize(hidden.Slice(row * width * Dimensions, Dimensions));
        }

        return vectors;
    }

    public static float[] Normalize(ReadOnlySpan<float> vector)
    {
        var unit = new float[vector.Length];
        var norm = TensorPrimitives.Norm(vector);
        if (norm > 0) TensorPrimitives.Divide(vector, norm, unit);
        return unit;
    }

    public static byte[] ToBytes(ReadOnlySpan<float> vector) => MemoryMarshal.AsBytes(vector).ToArray();

    public void Dispose()
    {
        _passages?.Dispose();
        _queries?.Dispose();
    }
}
