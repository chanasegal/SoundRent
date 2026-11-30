using System.Linq.Expressions;
using SoundRent.Api.Domain.Entities;

namespace SoundRent.Api.Application;

/// <summary>
/// A real assigned equipment serial/code is the text stored on a loaned-equipment note.
/// Requested quantities, equipment definitions, and empty code placeholders do not count.
/// </summary>
public static class AssignedEquipmentCode
{
    /// <summary>True when <paramref name="content"/> is non-empty after trim.</summary>
    public static bool IsAssigned(string? content) => !string.IsNullOrWhiteSpace(content);

    /// <summary>
    /// The order currently has at least one assigned code that is still out.
    /// Returned codes and quantity-only lines do not qualify the order.
    /// Translates to SQL; the qualifying order is still loaded with every line.
    /// </summary>
    public static readonly Expression<Func<Order, bool>> HasOutstandingAssignedCode =
        order => order.LoanedEquipments.Any(line =>
            line.Notes.Any(note => !note.IsReturned && !string.IsNullOrWhiteSpace(note.Content)));
}
