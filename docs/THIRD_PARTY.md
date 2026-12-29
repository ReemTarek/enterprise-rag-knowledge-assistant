# Third-party notices

This is a short pointer list, not a complete bill of materials. Authoritative lists: `Directory.Packages.props` (NuGet), `frontend/enterprise-rag-web/package.json` and its lock file (npm), and the generated `3rdpartylicenses.txt` of the frontend build.

- **PdfPig** (NuGet id `PdfPig`, version pinned in `Directory.Packages.props`): Apache License 2.0, Copyright the PdfPig authors, https://github.com/UglyToad/PdfPig. It extracts text from uploaded PDFs in the Worker. Why it is trusted and how it is limited: [SECURITY.md](SECURITY.md).
- **Fonts** (SIL Open Font License 1.1): the frontend self-hosts its fonts, whose licences are shipped as `/third-party-font-licenses.txt` ([FRONTEND.md](FRONTEND.md)); test PDFs embed subsets of Noto Sans / Noto Sans Arabic (Copyright 2022 The Noto Project Authors) and Almarai (Copyright 2019 The Almarai Project Authors), see `tests/EnterpriseRag.Infrastructure.Tests/Extraction/Fixtures/FONT-LICENSE.md`.
- **Golden-set test corpus**: invented text written for this project, no repository licence chosen yet; see `tests/EnterpriseRag.Infrastructure.Tests/Evaluation/Golden/README.md`.
- **Models** (`bge-m3`, `nomic-embed-text`, `qwen3:8b`) are pulled by the operator through Ollama and are not distributed with this repository; check each model's own licence before use.
