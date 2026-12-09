using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Pervaxis.Vpa.Vending.Data;
using Pervaxis.Vpa.Vending.Modules.AdminModules.Billing.Models;
using Pervaxis.Vpa.Vending.Modules.AdminModules.Billing.Services;

namespace Pervaxis.Vpa.Vending.Modules.AdminModules.Billing.Controllers;

/// <summary>Receives and validates administrator-uploaded POS workbooks.</summary>
[ApiController]
[Authorize(Policy = "AdminOnly")]
[Route("/api/v1/admin/billing/imports")]
public sealed class BillingImportsController(
    BillingImportService importService,
    BillingProductReviewService productReviewService,
    BillingCalculationService calculationService,
    VendingDbContext dbContext) : ControllerBase
{
    /// <summary>Lists imported workbook metadata, newest first.</summary>
    [HttpGet]
    [ProducesResponseType(typeof(BillingImportHistoryResponse), StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    public async Task<ActionResult<BillingImportHistoryResponse>> GetHistoryAsync(
        [FromQuery] int page = 1,
        [FromQuery] int pageSize = 20,
        CancellationToken cancellationToken = default)
    {
        if (page < 1 || pageSize < 1 || pageSize > 100)
            return BadRequest(new { message = "Page must be at least 1 and pageSize must be between 1 and 100." });

        var imports = dbContext.BillingImports.AsNoTracking();
        var totalCount = await imports.CountAsync(cancellationToken);
        var items = await imports
            .OrderByDescending(item => item.CreatedAt)
            .ThenByDescending(item => item.Id)
            .Skip((page - 1) * pageSize)
            .Take(pageSize)
            .Select(item => new BillingImportHistoryItem(
                item.Id,
                item.OriginalFileName,
                item.DisplayName,
                item.Status,
                item.TransactionCount,
                item.RowsWithoutProductName,
                item.CreatedAt,
                item.CalculatedAt))
            .ToListAsync(cancellationToken);

        return Ok(new BillingImportHistoryResponse(page, pageSize, totalCount, items));
    }

    /// <summary>Rechecks an imported workbook against the current POS product aliases and prices.</summary>
    [HttpGet("{id:guid}/pricing-review")]
    [ProducesResponseType(typeof(BillingImportProductReviewResponse), StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public async Task<ActionResult<BillingImportProductReviewResponse>> GetPricingReviewAsync(
        Guid id,
        CancellationToken cancellationToken)
    {
        var review = await productReviewService.GetImportReviewAsync(id, cancellationToken);
        return review is null ? NotFound() : Ok(review);
    }

    /// <summary>Restores the saved processing state for an import without creating a calculation.</summary>
    [HttpGet("{id:guid}/processing")]
    [ProducesResponseType(typeof(BillingImportProcessingResponse), StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public async Task<ActionResult<BillingImportProcessingResponse>> GetProcessingAsync(
        Guid id,
        CancellationToken cancellationToken)
    {
        var import = await dbContext.BillingImports
            .AsNoTracking()
            .SingleOrDefaultAsync(item => item.Id == id, cancellationToken);
        if (import is null)
            return NotFound();

        var pricingReview = await productReviewService.GetImportReviewAsync(id, cancellationToken);
        if (pricingReview is null)
            return NotFound();

        var ignoredRows = import.IgnoredRowsJson is null
            ? null
            : System.Text.Json.JsonSerializer.Deserialize<IReadOnlyList<BillingImportIgnoredRow>>(
                import.IgnoredRowsJson,
                new System.Text.Json.JsonSerializerOptions(System.Text.Json.JsonSerializerDefaults.Web));
        var calculations = await calculationService.GetImportCalculationSnapshotsAsync(id, cancellationToken);
        var importedRows = await dbContext.BillingImportTransactions
            .AsNoTracking()
            .Where(item => item.BillingImportId == id)
            .OrderBy(item => item.SourceRowNumber)
            .Select(item => new BillingImportTransactionRow(
                item.SourceRowNumber,
                item.TransactionId,
                item.SiteId,
                item.Currency,
                item.MachineName,
                item.MachineSettlementTime,
                item.ProductSelectionInfo,
                item.SettlementValue))
            .ToListAsync(cancellationToken);
        var response = new BillingImportProcessingResponse(
            new BillingImportHistoryItem(
                import.Id,
                import.OriginalFileName,
                import.DisplayName,
                import.Status,
                import.TransactionCount,
                import.RowsWithoutProductName,
                import.CreatedAt,
                import.CalculatedAt),
            importedRows,
            ignoredRows,
            pricingReview,
            calculations.LatestCalculation,
            calculations.Items);

        return Ok(response);
    }

    /// <summary>Permanently deletes an import that has not been used by a billing calculation.</summary>
    [HttpDelete("{id:guid}")]
    [ProducesResponseType(StatusCodes.Status204NoContent)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    [ProducesResponseType(typeof(BillingImportDeleteConflictResponse), StatusCodes.Status409Conflict)]
    public async Task<IActionResult> DeleteAsync(Guid id, CancellationToken cancellationToken)
    {
        await using var transaction = await dbContext.Database.BeginTransactionAsync(cancellationToken);
        var import = await dbContext.BillingImports
            .FromSqlInterpolated($"SELECT * FROM public.billing_imports WHERE id = {id} FOR UPDATE")
            .SingleOrDefaultAsync(cancellationToken);

        if (import is null)
            return NotFound();

        if (import.CalculatedAt is not null)
        {
            return Conflict(new BillingImportDeleteConflictResponse(
                "This import cannot be deleted because a billing calculation has used it.",
                import.Id,
                import.CalculatedAt.Value));
        }

        dbContext.BillingImports.Remove(import);
        await dbContext.SaveChangesAsync(cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        return NoContent();
    }

    /// <summary>Uploads a POS workbook, validates it, and stages the non-sensitive fields in PostgreSQL.</summary>
    [HttpPost]
    [Consumes("multipart/form-data")]
    [RequestSizeLimit(BillingImportService.MaximumUploadBytes)]
    [RequestFormLimits(MultipartBodyLengthLimit = BillingImportService.MaximumUploadBytes)]
    [ProducesResponseType(typeof(BillingImportResponse), StatusCodes.Status201Created)]
    [ProducesResponseType(typeof(BillingImportValidationResponse), StatusCodes.Status400BadRequest)]
    [ProducesResponseType(typeof(BillingImportDuplicateResponse), StatusCodes.Status409Conflict)]
    [ProducesResponseType(StatusCodes.Status413PayloadTooLarge)]
    public async Task<ActionResult<BillingImportResponse>> UploadAsync(
        [FromForm] UploadBillingWorkbookRequest request,
        CancellationToken cancellationToken)
    {
        try
        {
            var response = await importService.UploadAsync(request.File, request.DisplayName, cancellationToken);
            return StatusCode(StatusCodes.Status201Created, response);
        }
        catch (DuplicateBillingImportException exception)
        {
            return Conflict(exception.Response);
        }
        catch (InvalidPosWorkbookException exception)
        {
            return BadRequest(new BillingImportValidationResponse(
                "The POS workbook could not be imported.",
                exception.Issues,
                exception.IgnoredRows));
        }
    }

    /// <summary>Attaches the original workbook to an import uploaded before files were stored. The file must match the import exactly.</summary>
    [HttpPut("{id:guid}/source-file")]
    [Consumes("multipart/form-data")]
    [RequestSizeLimit(BillingImportService.MaximumUploadBytes)]
    [RequestFormLimits(MultipartBodyLengthLimit = BillingImportService.MaximumUploadBytes)]
    [ProducesResponseType(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public async Task<IActionResult> AttachSourceFileAsync(
        Guid id,
        [FromForm] UploadBillingWorkbookRequest request,
        CancellationToken cancellationToken)
    {
        try
        {
            return await importService.AttachSourceFileAsync(id, request.File, cancellationToken) switch
            {
                AttachSourceFileResult.Attached => Ok(new { message = "The original workbook was attached to this import." }),
                AttachSourceFileResult.AlreadyAttached => Ok(new { message = "This import already has its original workbook attached." }),
                AttachSourceFileResult.DoesNotMatchImport => BadRequest(new { message = "This file does not match the stored import. Attach the same workbook that was imported." }),
                _ => NotFound(),
            };
        }
        catch (InvalidPosWorkbookException exception)
        {
            return BadRequest(new BillingImportValidationResponse(
                "The POS workbook could not be attached.",
                exception.Issues,
                exception.IgnoredRows));
        }
    }
}
