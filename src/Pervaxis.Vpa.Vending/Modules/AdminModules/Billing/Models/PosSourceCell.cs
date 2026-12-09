namespace Pervaxis.Vpa.Vending.Modules.AdminModules.Billing.Models;

/// <summary>A cell copied from an uploaded POS workbook: either text or a number (dates are stored as Excel serial numbers).</summary>
/// <param name="Text">The text value, or null when the cell holds a number.</param>
/// <param name="Number">The numeric value, or null when the cell holds text.</param>
public sealed record PosSourceCell(string? Text, double? Number);
