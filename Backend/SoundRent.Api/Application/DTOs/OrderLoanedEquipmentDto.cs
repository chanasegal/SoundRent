using System.ComponentModel.DataAnnotations;
using SoundRent.Api.Domain.Enums;

namespace SoundRent.Api.Application.DTOs;

public class OrderLoanedEquipmentDto
{
    public int Id { get; set; }

    /// <summary>Permanent catalog row id — preferred link for warehouse accessories.</summary>
    public int? InventoryDefinitionId { get; set; }

    /// <summary>True for free-text one-time items only (not in permanent catalog).</summary>
    public bool IsCustomItem { get; set; }

    public LoanedEquipmentType? LoanedEquipmentType { get; set; }

    [MaxLength(200)]
    public string? CustomItemName { get; set; }

    public int Quantity { get; set; }

    [Range(0, int.MaxValue)]
    public int ReturnedQuantity { get; set; }

    [Range(0, int.MaxValue)]
    public int ExpectedNoteCount { get; set; }

    /// <summary>Server-assigned; ignored on create/update requests.</summary>
    public DateTime? AddedAt { get; set; }

    /// <summary>Server-assigned latest quantity-only return stamp; ignored on create/update requests.</summary>
    public DateTime? ReturnedAt { get; set; }

    /// <summary>
    /// Server-assigned: when this quantity-only line was included in a return registration.
    /// Ignored on create/update requests.
    /// </summary>
    public DateTime? ReturnInspectedAt { get; set; }

    public List<LoanedEquipmentNoteDto> Notes { get; set; } = new();
}
