/*
 ************************************************************************
 * Copyright (C) 2026 Clarivex Technologies Private Limited
 * All Rights Reserved.
 *
 * NOTICE: All intellectual and technical concepts contained
 * herein are proprietary to Clarivex Technologies Private Limited
 * and may be covered by Indian and Foreign Patents,
 * patents in process, and are protected by trade secret or
 * copyright law. Dissemination of this information or reproduction
 * of this material is strictly forbidden unless prior written
 * permission is obtained from Clarivex Technologies Private Limited.
 *
 * Product:   Pervaxis Platform
 * Website:   https://clarivex.tech
 ************************************************************************
 */
using System.Globalization;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.ModelBinding;
using Microsoft.EntityFrameworkCore;
using Pervaxis.Vpa.Vending.Data;
using Pervaxis.Vpa.Vending.Modules.AdminModules.Billing.Models;
using Pervaxis.Vpa.Vending.Modules.AdminModules.Billing.Services;

namespace Pervaxis.Vpa.Vending.Modules.AdminModules.Billing.Controllers;

/// <summary>Creates and retrieves immutable billing calculation previews.</summary>
[ApiController]
[Authorize(Policy = "AdminOnly")]
[Route("/api/v1/admin/billing/calculations")]
public sealed class BillingCalculationsController(
    BillingCalculationService calculationService,
    PosWorkbookReader workbookReader,
    VendingDbContext dbContext) : ControllerBase
{
    /// <summary>Lists calculation snapshots for the overview selector, newest first.</summary>
    [HttpGet]
    [ProducesResponseType(typeof(BillingCalculationHistoryResponse), StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    public async Task<ActionResult<BillingCalculationHistoryResponse>> GetHistoryAsync(
        [FromQuery] int page = 1,
        [FromQuery] int pageSize = 20,
        CancellationToken cancellationToken = default)
    {
        if (page < 1 || pageSize < 1 || pageSize > 100)
            return BadRequest(new { message = "Page must be at least 1 and pageSize must be between 1 and 100." });

        return Ok(await calculationService.GetHistoryAsync(page, pageSize, cancellationToken));
    }

    /// <summary>Calculates the uploaded workbook's actual transaction-date period and stores a new snapshot.</summary>
    [HttpPost("/api/v1/admin/billing/imports/{importId:guid}/calculations")]
    [ProducesResponseType(typeof(BillingCalculationResponse), StatusCodes.Status201Created)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    [ProducesResponseType(typeof(BillingCalculationResolutionRequiredResponse), StatusCodes.Status422UnprocessableEntity)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public async Task<ActionResult<BillingCalculationResponse>> CreateImportPreviewAsync(
        Guid importId,
        [FromBody(EmptyBodyBehavior = EmptyBodyBehavior.Allow)] BillingImportCalculationRequest? request,
        CancellationToken cancellationToken)
    {
        if (request?.CalculationName?.Trim().Length > 255)
            return BadRequest(new { message = "Calculation name must be 255 characters or fewer." });

        BillingCalculationResponse? response;
        try
        {
            response = await calculationService.CreateImportPreviewAsync(
                importId,
                request?.CalculationName,
                request?.Resolutions,
                cancellationToken);
        }
        catch (BillingCalculationResolutionException exception)
        {
            return StatusCode(exception.StatusCode, exception.Response);
        }

        if (response is null)
            return NotFound(new { message = "No imported transactions were found for this import." });

        return Created($"/api/v1/admin/billing/calculations/{response.Id}", response);
    }

    /// <summary>Calculates a monthly preview for an employer and stores the immutable result snapshot.</summary>
    [HttpPost]
    [ProducesResponseType(typeof(BillingCalculationResponse), StatusCodes.Status201Created)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    [ProducesResponseType(typeof(BillingCalculationResolutionRequiredResponse), StatusCodes.Status422UnprocessableEntity)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public async Task<ActionResult<BillingCalculationResponse>> CreatePreviewAsync(
        [FromQuery] string month,
        [FromQuery] string employer,
        [FromBody(EmptyBodyBehavior = EmptyBodyBehavior.Allow)] BillingCalculationRequest? request,
        CancellationToken cancellationToken)
    {
        if (!DateOnly.TryParseExact(month, "yyyy-MM", CultureInfo.InvariantCulture, DateTimeStyles.None, out var monthDate))
            return BadRequest(new { message = "Month must use yyyy-MM format." });
        if (string.IsNullOrWhiteSpace(employer) || employer.Trim().Length > 255)
            return BadRequest(new { message = "Employer is required and must be 255 characters or fewer." });
        if (request?.CalculationName?.Trim().Length > 255)
            return BadRequest(new { message = "Calculation name must be 255 characters or fewer." });

        BillingCalculationResponse? response;
        try
        {
            response = await calculationService.CreatePreviewAsync(
                monthDate.Year,
                monthDate.Month,
                employer,
                request?.CalculationName,
                request?.Resolutions,
                cancellationToken);
        }
        catch (BillingCalculationResolutionException exception)
        {
            return StatusCode(exception.StatusCode, exception.Response);
        }
        if (response is null)
            return NotFound(new { message = "No imported transactions were found for this employer and month." });

        return Created($"/api/v1/admin/billing/calculations/{response.Id}", response);
    }

    /// <summary>Downloads a saved snapshot as a weekly workbook. Columns A–G are read from each original POS workbook.</summary>
    [HttpGet("{id:guid}/workbook")]
    [ProducesResponseType(typeof(FileContentResult), StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    [ProducesResponseType(StatusCodes.Status409Conflict)]
    public async Task<IActionResult> DownloadWorkbookAsync(Guid id, CancellationToken cancellationToken)
    {
        var snapshot = await calculationService.GetAsync(id, cancellationToken);
        if (snapshot is null) return NotFound();

        var importIds = snapshot.Result.Weeks
            .SelectMany(week => week.Rows)
            .Select(row => row.SourceImportId)
            .Distinct()
            .ToList();
        if (importIds.Any(importId => importId is null))
            return Conflict(new { message = "This calculation has rows without a source workbook reference. Recalculate it from the imported workbooks." });

        var ids = importIds.Select(importId => importId!.Value).ToArray();
        var files = await dbContext.BillingImports
            .AsNoTracking()
            .Where(item => ids.Contains(item.Id))
            .Select(item => new { item.Id, item.OriginalFileName, item.OriginalFile })
            .ToListAsync(cancellationToken);

        var sourceWorkbooks = new Dictionary<Guid, IReadOnlyDictionary<int, IReadOnlyList<PosSourceCell?>>>();
        foreach (var importId in ids)
        {
            var file = files.FirstOrDefault(item => item.Id == importId);
            if (file is null || file.OriginalFile is null)
                return Conflict(new { message = $"The original workbook for '{file?.OriginalFileName ?? importId.ToString()}' is not attached. Attach it to this import, then download again." });

            using var stream = new MemoryStream(file.OriginalFile);
            sourceWorkbooks[importId] = workbookReader.ReadSourceCells(stream, BillingCalculationWorkbook.SourceColumnHeaders);
        }

        try
        {
            return File(BillingCalculationWorkbook.Create(snapshot, sourceWorkbooks), BillingCalculationWorkbook.ContentType,
                $"weekly-billing-{id}.xlsx");
        }
        catch (InvalidOperationException exception)
        {
            return Conflict(new { message = exception.Message });
        }
    }

    /// <summary>Retrieves a previously stored calculation snapshot.</summary>
    [HttpGet("{id:guid}")]
    [ProducesResponseType(typeof(BillingCalculationResponse), StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public async Task<ActionResult<BillingCalculationResponse>> GetAsync(
        Guid id,
        CancellationToken cancellationToken)
    {
        var response = await calculationService.GetAsync(id, cancellationToken);
        return response is null ? NotFound() : Ok(response);
    }
}
