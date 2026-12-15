# Check-in models

The API publishes YuNet, MiniFASNetV2, SFace, OCR-B and the Italian and English Tesseract visual-zone models alongside their licenses. Each model is checked against its SHA-256 pin before use. SFace runs locally and takes RGB pixels in the range 0–255.

The [manifest](models.manifest.json) records the face and MRZ models’ sources and export details. The [model verification script](../../scripts/biometrics/fetch-models.mjs) documents the download and SHA-256 checks.

[Casazen.Web.csproj](../Casazen.Web.csproj) copies the packaged `.onnx`, `.traineddata` and license text files to build and publish output. AuraFace is an external alternative. The packaged recognition model is SFace.

Use Node.js 20 or later from the repository root to inspect model IDs, targets and configuration keys without downloading weights.

```bash
node scripts/biometrics/fetch-models.mjs --list
node scripts/biometrics/fetch-models.mjs --dry-run --only yunet,minifasnet,sface,ocrb
```

[CasaZen project documentation](../../docs/README.md)
