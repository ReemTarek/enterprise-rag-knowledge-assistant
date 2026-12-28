# ADR 0007: PDF text extraction with PdfPig

Status: Accepted (2026-12-28)

## Context
Phase 4 extracts text from PDF, DOCX and TXT inside the Worker. PDF needs a parser; shelling out to a native tool would add a
binary to the image and a second sandbox problem. DOCX and TXT use `System.IO.Compression` and `XmlReader` only.

## Decision
Use the NuGet package `PdfPig` 0.1.16 (namespace `UglyToad.PdfPig`), Infrastructure project only (Application and Domain stay
free of it; an architecture test enforces that).

- **Why it is trusted**: not through a NuGet reserved prefix (the id `PdfPig` is not under one). The evidence is the owners
  shown on nuget.org (PdfPig, EliotJones, BobLd), the upstream repository `UglyToad/PdfPig` with matching source and an
  Apache-2.0 licence expression, a long download history, no published advisory, and a pinned version in
  `Directory.Packages.props` audited on every build (`TreatWarningsAsErrors`). The id `UglyToad.PdfPig` on nuget.org is an
  unrelated third-party "custom" build and must not be used. Re-check owners and advisories on every version bump.
- **Known limits**: a malicious deeply nested PDF can overflow the stack, which kills the Worker process and cannot be caught;
  the mitigation (restart policy, attempt counter persisted before parsing, `MaxAttempts`) is in `docs/SECURITY.md`. PdfPig
  returns right-to-left text in visual order, so `ArabicVisualOrder` restores logical order heuristically; dotted letters can be
  lost for some producers.

## Consequences
- No new native dependency; the Worker container remains the process-level sandbox.
- Arabic PDF quality depends on the producer; DOCX and TXT are exact.
