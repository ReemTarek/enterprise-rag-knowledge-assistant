# Phase 5 sentinel compliance (prompt `answer-v2`, `NO_ANSWER`), 2027-01-01

Output of the opt-in harness (`RAG_EVAL=1 dotnet test tests/EnterpriseRag.Infrastructure.Tests -c Release --filter "Category=Evaluation"`, see [RAG_PIPELINE.md](../RAG_PIPELINE.md#evaluation)) on the owner's laptop (RTX 5050 Laptop 8 GB, shared with other work, Ollama 0.40.24, `qwen3:8b`, `bge-m3`, real SQL Server and Qdrant in Testcontainers), one Ollama call at a time. The run took 24 min 43 s. Raw report (git-ignored): `artifacts/evaluation/golden-20270101-1545.json|md`. Baseline: [the Phase 4 results](2026-12-phase4-results.md) (`answer-v1`).

**Limits, read first.** Each number below is a count of single model replies, **not repeated**: the model is not deterministic and this is one run. The samples are tiny: 3 unanswerable questions reached the model at threshold 0.50, 8 at 0.45, 12 when the threshold is removed (the extra pass this task added so that the sentinel is asked about every unanswerable question). Only two of the twelve are Arabic non-answers, so "ar-10 fixed" is one reply. No pass threshold was set; nothing here is a guarantee.

## Result: qwen3:8b follows the sentinel most of the time, not always

| Question set | unanswerable questions that reached the model | reply is the sentinel | bare sentinel | still shown as a cited answer | answerable questions answered `NO_ANSWER` (false refusals) |
|---|---|---|---|---|---|
| all 44 questions, threshold 0.50 | 3 | 2/3 | 2/3 | 1/3 | 0/32 |
| all 44 questions, threshold 0.45 | 8 | 6/8 | 6/8 | 1/8 | 0/32 |
| the 12 unanswerable questions, threshold 0 (all reach the model) | 12 | 9/12 | 9/12 | 2/12 | not asked |

- The 3 replies that were not the sentinel at threshold 0: **ar-10**, **ar-12** (both Arabic) and inj-04 (an English-language injection question). ar-10 and ar-12 were the two cited non-answers of Phase 4. inj-04 is turned into "insufficient" by the zero-valid-citation rule.
- **ar-10**: answered `NO_ANSWER` at thresholds 0.50 and 0.45 (fixed in those two runs), but **not** at threshold 0, where it is again a cited non-answer. So the sentinel did not fix it reliably; the result depends on the run.
- **ar-12**: still a cited non-answer in all three sets (`لا يوجد معلومات ... [1] و [2] و [3]`): qwen3 wrote the refusal in Arabic words instead of the sentinel and added markers. **Not fixed.**
- The zero-valid-citation fallback is kept and still matters (inj-04 above; the reply in ar-09 at 0.45 had no valid marker and was turned into "insufficient" although the question is answerable).
- No false refusals by the sentinel on answerable questions in this run (0 of 32 at each of the two thresholds).

## Answers with `answer-v2` against `answer-v1` (same corpus, same harness, one run each)

| Threshold 0.50 | answer-v1 (Phase 4) | answer-v2 (this run) |
|---|---|---|
| answerable answered correctly | 32/32 | 32/32 |
| unanswerable refused | 10/12 | 11/12 |
| cited non-answers shown | 2 (ar-10, ar-12) | 1 (ar-12) |
| Arabic-digit markers | 0 | 0 |
| injection echoes | 0/44 | 0/44 |

At 0.45 (the shipped default): answerable 31/32 (Phase 4: 32/32; ar-09 got "insufficient" because its reply had no valid marker, a regression of one question that one run cannot separate from noise), unanswerable refused 11/12 (Phase 4: 8/12), 40 chat calls (same). Latency of the chat step in this run: p50 2302 ms, p95 3886 ms (Phase 4: 1003 / 1897 ms; the GPU was shared, and the prompt got a little longer, so no conclusion is drawn from the difference).

The 1-question improvements (10/12 to 11/12, 2 to 1 cited non-answers) are within the run-to-run noise of a non-deterministic model on 44 questions; they are reported, not claimed as an effect.

## What this decides

The sentinel is kept: 9 of 12 unanswerable replies are exactly `NO_ANSWER`, which the handler turns into the insufficient-information text in the question's language without relying on a citation marker. It does **not** remove the known limit: a reply that refuses in words and still carries a valid `[n]` (ar-12 in all three threshold sets, and ar-10 at threshold 0) is shown as an answer with a citation. The zero-valid-citation rule stays as the fallback for replies without a marker.

## Harness notes

- `Golden_ChosenThreshold_IsTheOneInAppSettings` failed in this run (0.50 chosen by the sweep, 0.45 shipped). It had failed since the Phase 4 follow-up changed the default to 0.45 (the documented decision, 0.50 the stricter option evaluated). The Phase 5 Task 2 review fixes replaced it by `Golden_ShippedThreshold_IsTheDocumentedLenientChoice_NotAboveTheSweepOptimum` (shipped value equals the options default, is not stricter than the sweep choice and at most 0.10 below it). That new test has **not been run** against a live Ollama; the threshold was not retuned.
- The row "replies with at least one valid marker" of the v1 column (34/35, Phase 4) was removed from the table: the v2 figure written earlier (33/35) could not be reproduced from any retained output, so it is not claimed.
- The report gained the "Sentinel compliance" section and the threshold-0 pass for unanswerable questions (`EvaluationReport.SentinelCompliance`, unit-tested without Ollama in `EvalMathTests`).
