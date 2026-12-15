# APE test fixtures

Synthetic APE facsimiles for OCR tests, containing no real personal or property data. Page 1 alone lacks certifier and dates; the combined PDF contains them on page 2. Dates: 2025–2035. Generated using Pillow/DejaVu Sans and ReportLab. Not a valid official certificate.

[Upload_RunsRealOcrAcrossAllPages](../../Unit/Leases/Services/ApeComplianceServiceTests.cs) reads these files from `Fixtures/ape` in the test output. It expects `complete.jpg` and `scanned-two-pages.pdf` to pass. For `page-1.jpg` it checks that both `Certifier` and `ExpiryDate` are unread. The PDF includes `page-2.jpg` to exercise multi-page OCR.

From the repository root run `dotnet test Casazen.Tests --filter FullyQualifiedName~Upload_RunsRealOcrAcrossAllPages`.

[CasaZen project documentation](../../../docs/README.md)
