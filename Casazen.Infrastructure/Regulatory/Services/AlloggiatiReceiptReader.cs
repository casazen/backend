using System.Security.Cryptography;
using Casazen.Core.Entities;
using Casazen.Core.Regulatory;
using Casazen.Core.Services;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Logging;
using UglyToad.PdfPig;

namespace Casazen.Infrastructure.Regulatory.Services;

/// <summary>How many records an archived receipt declares. The file never changes, so what was read of it is kept in memory by its fingerprint.</summary>
public sealed class AlloggiatiReceiptReader(IFileStorage storage, IMemoryCache cache, ILogger<AlloggiatiReceiptReader> logger)
{
    private const int MaxBytes = 5_000_000;
    private const int MaxPages = 10;
    private static readonly TimeSpan Kept = TimeSpan.FromHours(12);

    public async Task<AlloggiatiReceiptReading> ReadAsync(AlloggiatiReceipt receipt, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(receipt);

        var day = DateOnly.FromDateTime(receipt.ReceiptDate);
        var key = (nameof(AlloggiatiReceiptReader), receipt.ContentHash, day);
        if (cache.TryGetValue(key, out AlloggiatiReceiptReading known))
            return known;

        var pdf = await BytesAsync(receipt, ct);
        if (pdf is null)
            return AlloggiatiReceiptReading.Unreadable;

        var reading = Read(pdf, day);
        if (reading.State != AlloggiatiReceiptState.Read)
            logger.LogWarning("The Alloggiati receipt {ReceiptId} of org {OrgId} cannot be read for certain: a person has to look at it", receipt.Id, receipt.OrgId);
        return cache.Set(key, reading, Kept);
    }

    public static AlloggiatiReceiptReading Read(byte[] pdf, DateOnly day)
    {
        ArgumentNullException.ThrowIfNull(pdf);
        try
        {
            using var document = PdfDocument.Open(pdf);
            var words = document.GetPages().Take(MaxPages)
                .SelectMany(page => page.GetWords().Select(word =>
                    new ReceiptWord(word.Text, page.Number, word.BoundingBox.Left, word.BoundingBox.Bottom, word.BoundingBox.Height)))
                .ToList();
            return AlloggiatiReceiptText.Read(words, day);
        }
        catch (Exception error) when (error is not OperationCanceledException)
        {
            // The file comes from outside: whatever is wrong with it, it proves nothing.
            return AlloggiatiReceiptReading.Unreadable;
        }
    }

    /// <summary>The archived file; null when it is gone, too large, or no longer the one that was downloaded.</summary>
    public async Task<byte[]?> BytesAsync(AlloggiatiReceipt receipt, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(receipt);
        if (receipt.SizeBytes > MaxBytes)
            return null;

        await using var content = await storage.OpenReadAsync(StorageBucket.Private, receipt.StorageKey, ct);
        if (content is null)
            return null;

        using var buffer = new MemoryStream();
        await content.CopyToAsync(buffer, ct);
        var bytes = buffer.ToArray();
        return string.Equals(Convert.ToHexString(SHA256.HashData(bytes)), receipt.ContentHash, StringComparison.OrdinalIgnoreCase) ? bytes : null;
    }
}
