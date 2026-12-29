namespace EnterpriseRag.Application.Rag;

/// <summary>A run of extracted text: one PDF page, or the paragraphs under one DOCX heading, or a whole TXT file.</summary>
public sealed record ExtractedSection(string Text, int? Page, string? Heading);

/// <summary>Normalized text sections of one document version, in reading order. Never empty (no text throws instead).</summary>
public sealed record ExtractedDocument(IReadOnlyList<ExtractedSection> Sections);
