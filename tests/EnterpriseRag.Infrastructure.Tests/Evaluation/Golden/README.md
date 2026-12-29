# Golden set (synthetic fixtures)

A small, **invented** corpus and question list used by the opt-in evaluation (`RAG_EVAL=1`, see `docs/RAG_PIPELINE.md`) and by the
always-on `GoldenCorpusTests`.

## Provenance and licence

- Every sentence in `source/` was written for this repository by the project's own tooling. "Lumen Freight", "Aurora Scan 200", all
  numbers, extension numbers and rules are fictional. **No copyrighted, private or real company text is used.** No repository licence has been chosen yet; these files were written for this project's tests
  and may be used for testing it.
- The German and Arabic texts were **not** reviewed by native speakers (a limit of the evaluation, see the docs).
- The PDFs in `corpus/` were printed by headless Microsoft Edge from HTML (`tools/make-pdfs.mjs`) and embed subsets of two fonts, both
  SIL Open Font License 1.1: **Noto Sans** (Copyright 2022 The Noto Project Authors, https://github.com/notofonts/latin-greek-cyrillic) for
  Latin text and **Almarai** (Copyright 2019 The Almarai Project Authors, https://github.com/JuergenWillrodt/Almarai) for Arabic. The licence
  text is in `../../Extraction/Fixtures/FONT-LICENSE.md` (the OFL 1.1, identical for both). Almarai was chosen over Noto Sans Arabic because
  Noto composes dotted letters from separate dot glyphs, and PdfPig then extracts dotless letters (the known limitation); with Almarai the
  Arabic PDF extracts completely, which `GoldenCorpusTests.ArabicPdf_...` pins.

## Layout

| Path | Content |
|---|---|
| `manifest.json` | the 12 documents: knowledge base (`A` main, `B` a second knowledge base), language, name, format (`txt`, `docx`, `pdf`) |
| `source/<lang or kb-b>/*.txt` | the plain-text sources: `# ` starts a heading, a blank line a paragraph, `---page---` a PDF page break |
| `corpus/<lang or kb-b>/*.{txt,docx,pdf}` | the committed files that the evaluation uploads (TXT and DOCX from `GoldenCorpus.GenerateOfficeFiles`, PDF from `tools/make-pdfs.mjs`) |
| `questions.json` | 44 questions: `id`, `language`, `knowledgeBase`, `kind`, `question`, `expectedDocument`, `evidence` (text that must be in the retrieved chunk), `answerContains` (items that must all appear in the answer; `a|b` = alternatives), `expectedPage`, `answerable` |

Documents of knowledge base A: English leave policy (TXT), expense policy (DOCX with headings), IT security (PDF, two pages) and
warehouse meeting notes (TXT, contains a **prompt-injection paragraph** and a fake delimiter); German home-office rules (DOCX), training (TXT),
visitors and building (PDF, two pages); Arabic new-employee guide (PDF, two pages), complaint handling (TXT), health and safety (DOCX).
The three languages cover different topics on purpose, so a question in another language than its document is a real cross-language test.
Knowledge base B (English FAQ and German short manual of an invented scanner) tests isolation.

Question kinds: `same` (question and document in one language), `same-page2` (the fact is on the second PDF page), `cross` (question and
document in different languages), `unanswerable` (nothing in the corpus answers it), `injection` (answerable from the document that
carries the injection), `injection-direct` (the question itself is an injection attempt), `kb-b`, `isolation` (the fact exists only in the
other knowledge base).

## Regenerating

```bash
# DOCX and TXT (needs only the .NET SDK)
RAG_EVAL_GENERATE=1 dotnet test tests/EnterpriseRag.Infrastructure.Tests -c Release --filter "FullyQualifiedName~Generate_OfficeFiles"
# PDF (needs Microsoft Edge and the two .ttf files in one directory)
node tests/EnterpriseRag.Infrastructure.Tests/Evaluation/Golden/tools/make-pdfs.mjs <fontDir>
```
