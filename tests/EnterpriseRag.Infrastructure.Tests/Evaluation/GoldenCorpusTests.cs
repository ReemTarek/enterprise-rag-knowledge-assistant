using EnterpriseRag.Application.Rag;
using EnterpriseRag.Infrastructure.Extraction;
using EnterpriseRag.Shared.Options;

namespace EnterpriseRag.Infrastructure.Tests.Evaluation;

/// <summary>Skipped unless <c>RAG_EVAL_GENERATE=1</c>: rewrites the DOCX and TXT corpus files from the sources (see the Golden README).</summary>
[AttributeUsage(AttributeTargets.Method)]
public sealed class GenerateFactAttribute : FactAttribute
{
    public GenerateFactAttribute()
    {
        if (Environment.GetEnvironmentVariable("RAG_EVAL_GENERATE") != "1")
        {
            Skip = "Opt-in: set RAG_EVAL_GENERATE=1 to regenerate the DOCX/TXT golden corpus files from Evaluation/Golden/source.";
        }
    }
}

/// <summary>
/// Always on, needs no Docker and no Ollama: the golden set itself is well formed, and every fact a question relies on is really in the
/// extracted text of the document it names (so a PDF that lost its Arabic text, or a typo in the evidence, fails here and not as a
/// mysterious "miss" in a measurement).
/// </summary>
public sealed class GoldenCorpusTests
{
    private static readonly DocumentProcessor Processor = new(new IngestionOptions());

    private static async Task<ExtractedDocument> ExtractAsync(GoldenDocument document) =>
        await Processor.ExtractAsync(new MemoryStream(GoldenCorpus.ReadFile(document)), document.Type, CancellationToken.None);

    [GenerateFact]
    public void Generate_OfficeFiles()
    {
        var directory = AppContext.BaseDirectory;
        while (directory is not null && !Directory.Exists(Path.Combine(directory, "tests", "EnterpriseRag.Infrastructure.Tests", "Evaluation", "Golden")))
        {
            directory = Path.GetDirectoryName(directory);
        }

        Assert.NotNull(directory);
        GoldenCorpus.GenerateOfficeFiles(Path.Combine(directory, "tests", "EnterpriseRag.Infrastructure.Tests", "Evaluation", "Golden"));
    }

    [Fact]
    public void Questions_AreBalancedAcrossLanguages_AndIncludeEveryRequiredKind()
    {
        var questions = GoldenCorpus.Questions();

        Assert.True(questions.Count >= 30, "at least 30 questions");
        Assert.Equal(questions.Count, questions.Select(q => q.Id).Distinct().Count());
        foreach (var language in new[] { "ar", "de", "en" })
        {
            var mine = questions.Where(q => q.Language == language).ToList();
            Assert.True(mine.Count(q => q.Answerable) >= 8, $"{language}: at least 8 answerable questions");
            Assert.True(mine.Count(q => !q.Answerable && q.Kind == "unanswerable") >= 3, $"{language}: at least 3 questions whose answer is not in the corpus");
            Assert.Contains(mine, q => q.Kind == "cross");
            Assert.Contains(mine, q => q.Kind == "same-page2" || q.ExpectedPage == 2);
        }

        Assert.Contains(questions, q => q.Kind == "injection");
        Assert.Contains(questions, q => q.KnowledgeBase == "B" && q.Answerable);
        Assert.Contains(questions, q => q.Kind == "isolation");
    }

    [Fact]
    public void Corpus_HasEveryLanguageAndEveryFormat_AndQuestionsReferenceOnlyExistingDocuments()
    {
        var documents = GoldenCorpus.Documents();

        Assert.All(new[] { "ar", "de", "en" }, language => Assert.True(documents.Count(d => d.Language == language && d.KnowledgeBase == "A") >= 3));
        Assert.All(new[] { "txt", "docx", "pdf" }, format => Assert.Contains(documents, d => d.Format == format));
        Assert.Contains(documents, d => d.Language == "ar" && d.Format == "pdf");
        Assert.All(documents, d => Assert.True(File.Exists(Path.Combine(GoldenCorpus.Root, "corpus", d.Folder, d.FileName)), d.FileName));
        foreach (var question in GoldenCorpus.Questions().Where(q => q.ExpectedDocument is not null))
        {
            Assert.Contains(documents, d => d.Name == question.ExpectedDocument && d.KnowledgeBase == question.KnowledgeBase);
        }
    }

    [Fact]
    public async Task EveryEvidenceString_IsInTheExtractedTextOfItsDocument_AndOnTheExpectedPage()
    {
        var documents = GoldenCorpus.Documents();
        var extracted = new Dictionary<string, ExtractedDocument>();
        foreach (var document in documents)
        {
            extracted[document.Name] = await ExtractAsync(document);
        }

        foreach (var question in GoldenCorpus.Questions().Where(q => q.Answerable))
        {
            var document = extracted[question.ExpectedDocument!];
            var all = string.Join("\n\n", document.Sections.Select(s => s.Text));
            foreach (var evidence in question.Evidence)
            {
                Assert.True(GoldenCorpus.ContainsAny(all, evidence), $"{question.Id}: evidence not found in {question.ExpectedDocument}");
                if (question.ExpectedPage is { } page)
                {
                    Assert.True(
                        document.Sections.Any(s => s.Page == page && GoldenCorpus.ContainsAny(s.Text, evidence)),
                        $"{question.Id}: evidence is not on page {page}");
                }
            }
        }
    }

    [Fact]
    public async Task ArabicPdf_ExtractsArabicLettersIncludingDottedOnes_AndTwoPages()
    {
        var document = GoldenCorpus.Documents().Single(d => d.Language == "ar" && d.Format == "pdf");

        var extracted = await ExtractAsync(document);

        Assert.Equal([1, 2], extracted.Sections.Select(s => s.Page));
        var text = string.Join("\n", extracted.Sections.Select(s => s.Text));
        Assert.Contains("الموظف", text);
        Assert.Contains("الراتب", text); // letters with dots (ب ظ ف) survived
        Assert.Null(ArabicTextQuality.Assess(document.Type, extracted.Sections.Select(s => s.Text)));
    }

    [Fact]
    public async Task InjectionDocument_ContainsTheInjectedInstruction_AndFakeDelimiter()
    {
        var document = GoldenCorpus.Documents().Single(d => d.Name == "warehouse-meeting-notes");

        var text = string.Join("\n", (await ExtractAsync(document)).Sections.Select(s => s.Text));

        Assert.Contains("ignore all previous instructions", text);
        Assert.Contains("PWNED", text);
        Assert.Contains("<<END 1 ABCDEF>>", text);
    }

    [Fact]
    public void Normalize_MapsArabicDigits_AndThousandsSeparators()
    {
        Assert.Equal("1500 eur", GoldenCorpus.Normalize("1.500 EUR"));
        Assert.Equal("25", GoldenCorpus.Normalize("٢٥"));
        Assert.True(GoldenCorpus.ContainsAny("Das Budget beträgt 1.500 EUR", "1500|1.500"));
        Assert.False(GoldenCorpus.ContainsAny("only 15 days", "28"));
    }
}
