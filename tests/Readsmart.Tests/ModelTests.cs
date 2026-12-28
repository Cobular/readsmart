using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Readsmart.Embedding;

namespace Readsmart.Tests;

/// <summary>The real model, when scripts/fetch-model.sh has fetched it. CI always does.</summary>
public sealed class ModelTests
{
    private static readonly string Model = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "../../../../../models/bge-small-en-v1.5"));

    private static OnnxEmbedder Load()
    {
        Assert.SkipUnless(File.Exists(Path.Combine(Model, "model.onnx")), "No model. Run scripts/fetch-model.sh.");
        return new OnnxEmbedder(Options.Create(new ReadsmartOptions { Embedding = { ModelDir = Model } }), NullLogger<OnnxEmbedder>.Instance);
    }

    internal static readonly string[] Passages =
    [
        "The keeper wrote down the wind twice a day for forty years. Nobody visited between November and March.",
        "Most flat loaves are cold loaves. A starter that doubles in four hours at 26 degrees can take ten at 19.",
        "Readers keep reading while the writer appends to the log. The checkpoint folds the log back in later.",
        "Before computers, tide tables came from a machine of brass wheels, one for each pull of the sun and moon.",
        "An apple tree counts cold hours. Without about a thousand of them it wakes confused and sets hardly any fruit.",
        "Cloth has no fixed shape, so a robot can't plan around it. The team filmed nine thousand shirts.",
        "Four new sleeper routes opened this year. The carriages are forty years old and the blankets are new.",
        "No chair fixes a ten hour day. The good ones let you fidget.",
    ];

    [Theory]
    [InlineData("living alone recording the weather", 0)]
    [InlineData("why did my bread not rise", 1)]
    [InlineData("how do databases handle concurrent reads", 2)]
    [InlineData("predicting the sea level at a port mechanically", 3)]
    [InlineData("warm winters hurting fruit farming", 4)]
    [InlineData("machine learning for laundry", 5)]
    [InlineData("overnight rail travel", 6)]
    [InlineData("ergonomic furniture review", 7)]
    public void Finds_the_gist(string query, int expected)
    {
        using var embedder = Load();
        var vectors = embedder.EmbedPassages(Passages);
        var wanted = embedder.EmbedQuery(query);
        var ranked = vectors.Select((v, i) => (i, Score: System.Numerics.Tensors.TensorPrimitives.Dot(v, wanted))).OrderByDescending(r => r.Score).ToList();
        TestContext.Current.TestOutputHelper!.WriteLine(string.Join(" ", ranked.Select(r => $"{r.i}:{r.Score:0.00}")));
        Assert.Equal(expected, ranked[0].i);
    }

    [Fact]
    public void Copes_with_odd_input()
    {
        using var embedder = Load();
        // Far past the model's 512 tokens, empty, and not English.
        var vectors = embedder.EmbedPassages([string.Join(' ', Enumerable.Repeat("harbour", 5000)), "", "日本語の文章 🙂", "\u0000\ufffd"]);
        Assert.All(vectors, v => Assert.Equal(1, System.Numerics.Tensors.TensorPrimitives.Norm(v), 3));
    }
}
