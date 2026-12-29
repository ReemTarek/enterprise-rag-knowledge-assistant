using EnterpriseRag.Application.Answers;

namespace EnterpriseRag.Application.Tests.Answers;

public sealed class QuestionLanguageTests
{
    [Theory]
    [InlineData("ما هي سياسة الإجازات؟", "ar")]
    [InlineData("Wie viele Urlaubstage habe ich?", "de")]
    [InlineData("Straße", "de")]
    [InlineData("Übergrößenträger", "de")]
    [InlineData("How many vacation days do I have?", "en")]
    [InlineData("Combien de jours ?", "en")]
    [InlineData("What was the decision?", "en")] // "was" is an English word, not evidence of German
    [InlineData("Kann ich die Regeln sehen und ändern?", "de")]
    [InlineData("كم يوماً من الإجازة لدي in 2026?", "ar")] // Arabic letters dominate a mixed question
    [InlineData("How do I read the policy كتاب", "en")] // one Arabic word in an English question
    [InlineData("12345 ???", "en")]
    [InlineData("", "en")]
    public void Detect(string question, string expected) => Assert.Equal(expected, QuestionLanguage.Detect(question));

    [Fact]
    public void Detect_Null_IsEnglish() => Assert.Equal("en", QuestionLanguage.Detect(null!));
}
