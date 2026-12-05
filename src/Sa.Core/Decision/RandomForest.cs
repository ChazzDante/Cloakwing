using System.Text.Json;

namespace Cloakwing.Decision;

/// <summary>
/// A compact CART random forest for the decision layer, trained and evaluated entirely in-process
/// so the app can retrain itself automatically from user feedback with no external runtime.
/// Binary classification: label 0 = don't mask, label 1 = mask. Features are the 14-element
/// <see cref="DecisionFeatures"/> vector.
/// </summary>
public sealed class RandomForest
{
    public sealed class Node
    {
        public int Feature { get; set; } = -1;    // -1 => leaf
        public float Threshold { get; set; }
        public float[] Probabilities { get; set; } = new float[2]; // leaf class distribution
        public Node? Left { get; set; }
        public Node? Right { get; set; }
        public bool IsLeaf => Feature < 0;
    }

    private readonly Node[] _trees;

    private RandomForest(Node[] trees) => _trees = trees;

    public int TreeCount => _trees.Length;

    /// <summary>Train a forest on labeled examples. Deterministic given a seed.</summary>
    public static RandomForest Train(IReadOnlyList<float[]> x, IReadOnlyList<int> y,
        int nTrees = 30, int maxDepth = 8, int minSamplesLeaf = 1, int? maxFeatures = null, int seed = 42)
    {
        if (x.Count == 0 || x.Count != y.Count) throw new ArgumentException("Empty or mismatched training data");
        int d = x[0].Length;
        int mf = maxFeatures ?? Math.Max(1, (int)Math.Ceiling(Math.Sqrt(d)));
        var rng = new Random(seed);
        var trees = new Node[nTrees];
        for (int t = 0; t < nTrees; t++)
        {
            var (sx, sy) = Bootstrap(x, y, rng);
            trees[t] = Build(sx, sy, mf, maxDepth, minSamplesLeaf, rng, 0);
        }
        return new RandomForest(trees);
    }

    /// <summary>Soft vote across trees → [P(no-mask), P(mask)].</summary>
    public float[] PredictProbabilities(float[] features)
    {
        double c0 = 0, c1 = 0;
        foreach (var tree in _trees)
        {
            var p = Traverse(tree, features);
            c0 += p[0];
            c1 += p[1];
        }
        return new[] { (float)(c0 / _trees.Length), (float)(c1 / _trees.Length) };
    }

    public bool ShouldMask(float[] features) => PredictProbabilities(features)[1] >= 0.5f;

    // --- persistence ---

    public string ToJson() => JsonSerializer.Serialize(_trees.Select(ToDto).ToList());

    public static RandomForest FromJson(string json)
    {
        var dtos = JsonSerializer.Deserialize<List<NodeDto>>(json) ?? new List<NodeDto>();
        return new RandomForest(dtos.Select(FromDto).ToArray());
    }

    // --- internals ---

    private static (float[][], int[]) Bootstrap(IReadOnlyList<float[]> x, IReadOnlyList<int> y, Random rng)
    {
        int n = x.Count;
        var sx = new float[n][];
        var sy = new int[n];
        for (int i = 0; i < n; i++)
        {
            int j = rng.Next(n);
            sx[i] = x[j];
            sy[i] = y[j];
        }
        return (sx, sy);
    }

    private static Node Build(float[][] x, int[] y, int mf, int maxDepth, int minSamplesLeaf, Random rng, int depth)
    {
        var probs = ClassDistribution(y);
        if (depth >= maxDepth || x.Length < minSamplesLeaf * 2 || probs[0] == 0 || probs[1] == 0)
            return new Node { Probabilities = probs };

        int d = x[0].Length;
        var featurePool = Enumerable.Range(0, d).OrderBy(_ => rng.Next()).Take(mf).ToList();
        int bestFeature = -1;
        float bestThreshold = 0;
        double bestGini = double.MaxValue;

        foreach (var f in featurePool)
        {
            var values = x.Select(r => r[f]).Distinct().OrderBy(v => v).ToArray();
            for (int i = 0; i < values.Length - 1; i++)
            {
                float thr = (values[i] + values[i + 1]) / 2f;
                double gini = WeightedGini(x, y, f, thr);
                if (gini < bestGini)
                {
                    bestGini = gini;
                    bestFeature = f;
                    bestThreshold = thr;
                }
            }
        }

        if (bestFeature < 0)
            return new Node { Probabilities = probs };

        var leftX = new List<float[]>(); var leftY = new List<int>();
        var rightX = new List<float[]>(); var rightY = new List<int>();
        for (int i = 0; i < x.Length; i++)
        {
            if (x[i][bestFeature] <= bestThreshold) { leftX.Add(x[i]); leftY.Add(y[i]); }
            else { rightX.Add(x[i]); rightY.Add(y[i]); }
        }
        if (leftX.Count == 0 || rightX.Count == 0)
            return new Node { Probabilities = probs };

        return new Node
        {
            Feature = bestFeature,
            Threshold = bestThreshold,
            Left = Build(leftX.ToArray(), leftY.ToArray(), mf, maxDepth, minSamplesLeaf, rng, depth + 1),
            Right = Build(rightX.ToArray(), rightY.ToArray(), mf, maxDepth, minSamplesLeaf, rng, depth + 1),
        };
    }

    private static float[] ClassDistribution(int[] y)
    {
        int c0 = y.Count(v => v == 0);
        return new[] { (float)c0 / y.Length, (float)(y.Length - c0) / y.Length };
    }

    private static double WeightedGini(float[][] x, int[] y, int f, float thr)
    {
        int l0 = 0, l1 = 0, r0 = 0, r1 = 0;
        for (int i = 0; i < x.Length; i++)
        {
            if (x[i][f] <= thr) { if (y[i] == 0) l0++; else l1++; }
            else { if (y[i] == 0) r0++; else r1++; }
        }
        int ln = l0 + l1, rn = r0 + r1;
        if (ln == 0 || rn == 0) return double.MaxValue;
        double gl = 1.0 - Math.Pow((double)l0 / ln, 2) - Math.Pow((double)l1 / ln, 2);
        double gr = 1.0 - Math.Pow((double)r0 / rn, 2) - Math.Pow((double)r1 / rn, 2);
        return (ln * gl + rn * gr) / (ln + rn);
    }

    private static float[] Traverse(Node node, float[] features)
    {
        while (!node.IsLeaf)
            node = features[node.Feature] <= node.Threshold ? node.Left! : node.Right!;
        return node.Probabilities;
    }

    private sealed class NodeDto
    {
        public int Feature { get; set; } = -1;
        public float Threshold { get; set; }
        public float[] Probabilities { get; set; } = new float[2];
        public NodeDto? Left { get; set; }
        public NodeDto? Right { get; set; }
    }

    private static NodeDto ToDto(Node n) => new()
    {
        Feature = n.Feature,
        Threshold = n.Threshold,
        Probabilities = n.Probabilities,
        Left = n.Left is null ? null : ToDto(n.Left),
        Right = n.Right is null ? null : ToDto(n.Right),
    };

    private static Node FromDto(NodeDto d) => new()
    {
        Feature = d.Feature,
        Threshold = d.Threshold,
        Probabilities = d.Probabilities,
        Left = d.Left is null ? null : FromDto(d.Left),
        Right = d.Right is null ? null : FromDto(d.Right),
    };
}
