namespace EnterpriseRag.Infrastructure.Tests.Evaluation;

/// <summary>
/// Always-on checks of the evaluation metric code (not guarded by RAG_EVAL): the numbers in docs/evaluation come from <see cref="EvalMath"/>,
/// so it is pinned here over a hand-made record list with hand-computed expected values.
/// </summary>
public sealed class EvalMathTests
{
    private static HitRecord Hit(string? doc, float score, bool evidence = true) => new(doc, score, null, null, evidence);

    private static RetrievalRecord Record(string id, bool answerable, string? expectedDoc, params HitRecord[] hits) =>
        new(id, "en", "plain", "kb", answerable, expectedDoc, null, hits, 0, 0);

    // Answerable
    private static readonly RetrievalRecord A = Record("A", true, "d1", Hit("d1", 0.80f));                                  // rank 1
    private static readonly RetrievalRecord B = Record("B", true, "d2", Hit("d1", 0.72f), Hit("d2", 0.60f));                  // rank 2
    private static readonly RetrievalRecord C = Record("C", true, "d3",
        Hit("d1", 0.90f), Hit("d2", 0.80f), Hit("d4", 0.70f), Hit("d5", 0.60f), Hit("d3", 0.55f));                            // rank 5
    private static readonly RetrievalRecord D = Record("D", true, "d4",
        Hit("d9", 0.90f), Hit("d8", 0.80f), Hit("d7", 0.70f), Hit("d6", 0.60f), Hit("d5", 0.55f), Hit("d4", 0.50f));          // rank 6 (outside top 5)
    private static readonly RetrievalRecord E = Record("E", true, "d1", Hit("d1", 0.90f, evidence: false), Hit("d2", 0.80f));   // right document, no evidence
    private static readonly RetrievalRecord F = Record("F", true, "d1", Hit("d2", 0.90f));                                      // evidence, wrong document
    private static readonly RetrievalRecord G = Record("G", true, "d5", Hit("d5", 0.40f));                                      // below 0.45
    private static readonly RetrievalRecord G2 = Record("G2", true, "d6", Hit("d6", 0.45f));                                    // exactly 0.45
    // Unanswerable
    private static readonly RetrievalRecord U1 = Record("U1", false, null, Hit("x", 0.60f));
    private static readonly RetrievalRecord U2 = Record("U2", false, null, Hit("x", 0.35f));
    private static readonly RetrievalRecord U3 = Record("U3", false, null);                                                     // no hit at all

    private static readonly RetrievalRecord[] All = [A, B, C, D, E, F, G, G2, U1, U2, U3];

    [Fact]
    public void Rank_IsOneBased_AndRespectsTheKBoundary()
    {
        Assert.Equal(1, A.Rank(0f, 5));
        Assert.Equal(2, B.Rank(0f, 5));
        Assert.Equal(5, C.Rank(0f, 5));    // exactly at K
        Assert.Null(C.Rank(0f, 4));        // one past K is a miss
        Assert.Null(D.Rank(0f, 5));        // rank 6 is outside the top 5 ...
        Assert.Equal(6, D.Rank(0f, 6));    // ... and found when K allows it
    }

    [Fact]
    public void Rank_NeedsTheExpectedDocument_AndTheEvidence()
    {
        Assert.Null(E.Rank(0f, 5)); // expected document without the fact
        Assert.Null(F.Rank(0f, 5)); // fact in another document
    }

    [Fact]
    public void Rank_DropsHitsBelowTheThreshold_BeforeCountingRanks()
    {
        Assert.Null(B.Rank(0.65f, 5)); // the expected document (0.60) falls out, so no rank
        Assert.Equal(2, B.Rank(0.60f, 5));                 // the threshold is inclusive
        Assert.Null(G.Rank(0.45f, 5));
        Assert.Equal(1, G2.Rank(0.45f, 5));
    }

    [Fact]
    public void Stats_ComputesHitAtKAndMrrByHand()
    {
        var stats = EvalMath.Stats([A, B, C, D, E, F], 0f);

        Assert.Equal(6, stats.N);
        Assert.Equal(1 / 6.0, stats.HitAt1, 9);          // A
        Assert.Equal(2 / 6.0, stats.HitAt3, 9);          // A, B
        Assert.Equal(3 / 6.0, stats.HitAt5, 9);          // A, B, C (D is rank 6)
        Assert.Equal((1 + 0.5 + 0.2) / 6.0, stats.Mrr, 9); // misses add 0
    }

    [Fact]
    public void Stats_OfNothing_IsAllZero() => Assert.Equal(new RankStats(0, 0, 0, 0, 0), EvalMath.Stats([], 0f));

    [Fact]
    public void Sweep_AtThreshold050_HasHandComputedInsufficientPathMetrics()
    {
        var row = Assert.Single(EvalMath.Sweep(All), r => r.Threshold == 0.50f);

        // Answered at 0.50: A B C D E F, and U1. Not answered: G (0.40), G2 (0.45), U2 (0.35), U3 (empty).
        // Positive class = insufficient: tp = U2 U3 = 2, fp = G G2 = 2, fn = U1 = 1.
        Assert.Equal(3 / 8.0, row.HitAt5, 9);            // A B C of 8 answerable
        Assert.Equal(0.5, row.InsufficientPrecision, 9); // tp / (tp + fp) = 2/4
        Assert.Equal(2 / 3.0, row.InsufficientRecall, 9); // tp / (tp + fn) = 2/3
        Assert.Equal(2 * 0.5 * (2 / 3.0) / (0.5 + 2 / 3.0), row.InsufficientF1, 9); // 4/7
        Assert.Equal(6, row.AnsweredAnswerable);
        Assert.Equal(2, row.RefusedUnanswerable);
    }

    [Fact]
    public void Sweep_AtThreshold030_OnlyTheEmptyQuestionIsRefused()
    {
        var row = Assert.Single(EvalMath.Sweep(All), r => r.Threshold == 0.30f);

        // Everything with a hit is answered; tp = U3 = 1, fp = 0, fn = U1 U2 = 2.
        Assert.Equal(1.0, row.InsufficientPrecision, 9);
        Assert.Equal(1 / 3.0, row.InsufficientRecall, 9);
        Assert.Equal(0.5, row.InsufficientF1, 9);
        Assert.Equal(8, row.AnsweredAnswerable);
        Assert.Equal(1, row.RefusedUnanswerable);
    }

    [Fact]
    public void Sweep_CoversThirtyToSeventyInFiveHundredths()
    {
        Assert.Equal([0.30f, 0.35f, 0.40f, 0.45f, 0.50f, 0.55f, 0.60f, 0.65f, 0.70f], EvalMath.Sweep(All).Select(r => r.Threshold));
    }

    [Fact]
    public void Choose_TakesTheMiddleOfTheBestPlateau_AmongRowsThatKeepHitAtFive()
    {
        static SweepRow Row(float t, double hit5, double f1) => new(t, hit5, 1, 1, f1, 0, 0);
        IReadOnlyList<SweepRow> sweep =
        [
            Row(0.30f, 0.90, 0.20),
            Row(0.35f, 0.90, 0.60),
            Row(0.40f, 0.90, 0.60),
            Row(0.45f, 0.90, 0.60),
            Row(0.50f, 0.90, 0.60),
            Row(0.55f, 0.80, 0.90), // best F1 overall, but hit@5 fell below the floor: not eligible
        ];

        Assert.Equal(0.40f, EvalMath.Choose(sweep)); // plateau 0.35..0.50 has four rows, the middle (lower) one is 0.40
    }

    [Theory]
    [InlineData(0.0, 10)]   // below the first rank clamps to the minimum
    [InlineData(0.25, 10)]  // ceil(1.0) - 1 = 0
    [InlineData(0.5, 20)]   // ceil(2.0) - 1 = 1
    [InlineData(0.95, 40)]  // ceil(3.8) - 1 = 3
    [InlineData(1.0, 40)]
    public void Percentile_UsesTheNearestRankOnSortedValues(double p, double expected) =>
        Assert.Equal(expected, EvalMath.Percentile([40, 10, 30, 20], p)); // unsorted on purpose

    [Fact]
    public void Percentile_EdgeCases()
    {
        Assert.Equal(0, EvalMath.Percentile([], 0.5));
        Assert.Equal(7, EvalMath.Percentile([7], 0.5));
        Assert.Equal(7, EvalMath.Percentile([7], 0.95));
    }

    [Fact]
    public void Latency_SummarisesCountPercentilesAndMax()
    {
        var latency = EvalMath.Latency("chat", [30, 10, 20, 40]);

        Assert.Equal(("chat", 4, 20.0, 40.0, 40.0), (latency.What, latency.N, latency.P50Ms, latency.P95Ms, latency.MaxMs));
        Assert.Equal(new Latency("none", 0, 0, 0, 0), EvalMath.Latency("none", []));
    }

    private static ChatRecord Reply(string id, bool answerable, bool called, bool insufficient, string raw) =>
        new(id, "en", "plain", answerable, insufficient, called, 1, 0, false, false, true, true, false, 0, string.Empty, raw);

    [Fact]
    public void SentinelCompliance_CountsRawRepliesOfUnanswerableQuestionsThatReachedTheModel()
    {
        ChatRecord[] chat =
        [
            Reply("u1", false, true, true, "NO_ANSWER"),
            Reply("u2", false, true, true, "  NO_ANSWER [1]"),
            Reply("u3", false, true, false, "Not in the documents [1]."),
            Reply("u4", false, false, true, string.Empty), // refused by the threshold: never reached the model
            Reply("a1", true, true, false, "Answer [1]"),
            Reply("a2", true, true, true, "NO_ANSWER"), // a false refusal
        ];

        var markdown = EvaluationReport.SentinelCompliance(0.5f, 0.45f, chat, chat, null);

        Assert.Contains("| all questions, threshold 0.50 | 3 | 2/3 | 1/3 | 1/3 | 1/2 |", markdown);
        Assert.Contains("u3 no sentinel/shown as answer", markdown);
        Assert.DoesNotContain("u4", markdown);
    }
}
