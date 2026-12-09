using System.Security.Cryptography;
using System.Text.Json;
using System.Xml;
using Microsoft.AspNetCore.Http;
using Microsoft.EntityFrameworkCore;
using Npgsql;
using Pervaxis.Vpa.Vending.Data;
using Pervaxis.Vpa.Vending.Modules.AdminModules.Billing.Models;

namespace Pervaxis.Vpa.Vending.Modules.AdminModules.Billing.Services;

public sealed class BillingImportService(
    VendingDbContext dbContext,
    PosWorkbookReader workbookReader,
    BillingProductReviewService productReviewService)
{
    public const long MaximumUploadBytes = 15 * 1024 * 1024;
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);

    public async Task<BillingImportResponse> UploadAsync(
        IFormFile? file,
        string? requestedDisplayName,
        CancellationToken cancellationToken)
    {
        if (file is null || file.Length == 0)
            throw InvalidFile("Select a non-empty .xlsx workbook to upload.");
        if (file.Length > MaximumUploadBytes)
            throw InvalidFile("The workbook exceeds the 15 MB upload limit.");
        if (!string.Equals(Path.GetExtension(file.FileName), ".xlsx", StringComparison.OrdinalIgnoreCase))
            throw InvalidFile("Only .xlsx workbooks are supported.");

        var safeFileName = Path.GetFileName(file.FileName.Replace('\\', '/'));
        if (safeFileName.Length > 255)
            throw InvalidFile("The workbook filename must be 255 characters or fewer.");
        var displayName = string.IsNullOrWhiteSpace(requestedDisplayName)
            ? Path.GetFileNameWithoutExtension(safeFileName)
            : requestedDisplayName.Trim();
        if (displayName.Length > 255)
            throw InvalidFile("The import display name must be 255 characters or fewer.");

        await using var memory = new MemoryStream((int)file.Length);
        await file.CopyToAsync(memory, cancellationToken);
        var bytes = memory.ToArray();
        if (bytes.Length < 4 || bytes[0] != 0x50 || bytes[1] != 0x4B)
            throw InvalidFile("The uploaded file is not a valid .xlsx workbook.");
        var contentSha256 = Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant();
        var existingImport = await dbContext.BillingImports
            .AsNoTracking()
            .FirstOrDefaultAsync(item => item.ContentSha256 == contentSha256, cancellationToken);
        if (existingImport is not null)
        {
            memory.Position = 0;
            var duplicateWorkbook = workbookReader.Read(memory);
            throw Duplicate(existingImport, duplicateWorkbook.IgnoredRows);
        }

        memory.Position = 0;
        PosWorkbookResult parsed;
        try
        {
            parsed = workbookReader.Read(memory);
        }
        catch (InvalidPosWorkbookException)
        {
            throw;
        }
        catch (InvalidDataException)
        {
            throw InvalidFile("The uploaded file is not a valid .xlsx workbook.");
        }
        catch (XmlException)
        {
            throw InvalidFile("The uploaded file contains an invalid workbook document.");
        }

        if (parsed.Issues.Count > 0)
            throw new InvalidPosWorkbookException(parsed.Issues, parsed.IgnoredRows);

        var now = DateTimeOffset.UtcNow;
        var importId = Guid.NewGuid();
        var products = await productReviewService.GetProductsAsync(cancellationToken);
        var pricingReview = BillingProductReviewService.Analyze(importId, parsed.Transactions, products);
        var import = new BillingImport
        {
            Id = importId,
            OriginalFileName = safeFileName,
            DisplayName = displayName,
            ContentSha256 = contentSha256,
            Status = pricingReview.RowsNeedingReview > 0 ? "NeedsReview" : "Validated",
            TransactionCount = parsed.Transactions.Count,
            RowsWithoutProductName = parsed.RowsWithoutProductName,
            IgnoredRowsJson = JsonSerializer.Serialize(parsed.IgnoredRows, JsonOptions),
            CreatedAt = now,
            OriginalFile = bytes,
            Transactions = parsed.Transactions.ToList(),
        };

        dbContext.BillingImports.Add(import);
        try
        {
            await dbContext.SaveChangesAsync(cancellationToken);
        }
        catch (DbUpdateException exception) when (IsUniqueViolation(exception))
        {
            dbContext.ChangeTracker.Clear();
            var concurrentImport = await dbContext.BillingImports
                .AsNoTracking()
                .FirstOrDefaultAsync(item => item.ContentSha256 == contentSha256, cancellationToken);
            if (concurrentImport is null)
                throw;

            throw Duplicate(concurrentImport, parsed.IgnoredRows);
        }

        return new BillingImportResponse(
            import.Id,
            import.OriginalFileName,
            import.DisplayName,
            import.Status,
            import.TransactionCount,
            parsed.RowsWithoutProductName,
            import.CreatedAt,
            pricingReview,
            parsed.IgnoredRows);
    }

    /// <summary>
    /// Stores the original workbook for an import uploaded before files were kept. The file must be byte-identical
    /// to the import it is attached to. No transactions or calculations are changed.
    /// </summary>
    public async Task<AttachSourceFileResult> AttachSourceFileAsync(
        Guid importId,
        IFormFile? file,
        CancellationToken cancellationToken)
    {
        if (file is null || file.Length == 0)
            throw InvalidFile("Select a non-empty .xlsx workbook to attach.");
        if (file.Length > MaximumUploadBytes)
            throw InvalidFile("The workbook exceeds the 15 MB upload limit.");

        await using var memory = new MemoryStream((int)file.Length);
        await file.CopyToAsync(memory, cancellationToken);
        var bytes = memory.ToArray();
        if (bytes.Length < 4 || bytes[0] != 0x50 || bytes[1] != 0x4B)
            throw InvalidFile("The uploaded file is not a valid .xlsx workbook.");

        var import = await dbContext.BillingImports
            .FirstOrDefaultAsync(item => item.Id == importId, cancellationToken);
        if (import is null)
            return AttachSourceFileResult.NotFound;

        var contentSha256 = Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant();
        if (contentSha256 != import.ContentSha256)
            return AttachSourceFileResult.DoesNotMatchImport;
        if (import.OriginalFile is not null)
            return AttachSourceFileResult.AlreadyAttached;

        import.OriginalFile = bytes;
        await dbContext.SaveChangesAsync(cancellationToken);
        return AttachSourceFileResult.Attached;
    }

    private static InvalidPosWorkbookException InvalidFile(string message) =>
        new([new BillingImportValidationIssue(null, "File", message)]);

    private static DuplicateBillingImportException Duplicate(
        BillingImport import,
        IReadOnlyList<BillingImportIgnoredRow> ignoredRows) =>
        new(new BillingImportDuplicateResponse(
            "This exact workbook has already been imported.",
            import.Id,
            import.OriginalFileName,
            import.DisplayName,
            import.Status,
            import.CreatedAt,
            ignoredRows));

    private static bool IsUniqueViolation(DbUpdateException exception) =>
        exception.GetBaseException() is PostgresException
        {
            SqlState: PostgresErrorCodes.UniqueViolation,
        };
}

public enum AttachSourceFileResult
{
    Attached,
    AlreadyAttached,
    NotFound,
    DoesNotMatchImport,
}

public sealed class DuplicateBillingImportException(BillingImportDuplicateResponse response)
    : Exception("This exact workbook has already been imported.")
{
    public BillingImportDuplicateResponse Response { get; } = response;
}
