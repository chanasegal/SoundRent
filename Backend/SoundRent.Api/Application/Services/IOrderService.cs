using SoundRent.Api.Application.DTOs;
using SoundRent.Api.Domain.Enums;

namespace SoundRent.Api.Application.Services;

public interface IOrderService
{
    Task<OrderDto?> GetByIdAsync(int id, CancellationToken cancellationToken = default);

    Task<List<OrderDto>> GetWeeklyOrdersAsync(
        DateOnly startDate,
        DateOnly endDate,
        SystemType? systemType = null,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Active orders (any date) for a client, matched by customer name or phone.
    /// Queries shorter than 2 characters return an empty list.
    /// </summary>
    Task<List<OrderDto>> SearchOrdersByCustomerAsync(
        string? query,
        SystemType? systemType = null,
        CancellationToken cancellationToken = default);

    /// <summary>Every order in the database (any date), for full Excel backup.</summary>
    Task<List<OrderDto>> GetAllOrdersForExportAsync(CancellationToken cancellationToken = default);

    Task<OrderDto> CreateOrderAsync(OrderCreateUpdateDto dto, CancellationToken cancellationToken = default);

    Task<OrderDto> UpdateOrderAsync(int id, OrderCreateUpdateDto dto, CancellationToken cancellationToken = default);

    Task DeleteOrderAsync(int id, CancellationToken cancellationToken = default);

    /// <summary>
    /// Returns <c>true</c> when an order already exists for the given
    /// equipment/date/timeSlot triple. Optionally excludes a specific order id
    /// (used in edit mode so the order being edited doesn't conflict with itself).
    /// </summary>
    Task<bool> IsSlotTakenAsync(
        string equipmentType,
        DateOnly orderDate,
        TimeSlot timeSlot,
        int? excludeOrderId,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Soft conflict probe: another active order for the same institution on the same calendar day.
    /// </summary>
    Task<InstitutionConflictDto> CheckInstitutionConflictAsync(
        string? institutionName,
        int? institutionId,
        DateOnly orderDate,
        int? excludeOrderId,
        CancellationToken cancellationToken = default);

    Task<List<OrderDto>> GetCancelledOrdersAsync(CancellationToken cancellationToken = default);

    Task<List<OrderDto>> GetUnpaidOrdersAsync(CancellationToken cancellationToken = default);

    Task<List<OrderDto>> GetQuickLoansAsync(
        SystemType? systemType = null,
        bool requireOutstandingAssignedCode = false,
        CancellationToken cancellationToken = default);

    Task<List<ActiveOneTimeAccessoryLoanDto>> GetActiveOneTimeAccessoryLoansAsync(
        CancellationToken cancellationToken = default);

    Task<OrderDto> CancelOrderAsync(int id, CancellationToken cancellationToken = default);

    Task<OrderDto> CreateManualCancelledOrderAsync(
        CreateManualCancelledOrderDto dto,
        CancellationToken cancellationToken = default);

    Task<OrderDto> UpdateManualCancelledOrderAsync(
        int id,
        CreateManualCancelledOrderDto dto,
        CancellationToken cancellationToken = default);

    Task<OrderDto> MarkOrderAsPaidAsync(int id, CancellationToken cancellationToken = default);

    Task<OrderDto> UpdateUrgentBoardNoteAsync(
        int id,
        string? urgentBoardNote,
        CancellationToken cancellationToken = default);

    Task<OrderDto> RecordReturnAsync(
        int id,
        OrderReturnRequestDto request,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Undoes a prior accessory return (serial or quantity-only), restoring the active loan
    /// and re-marking inventory as loaned out when needed.
    /// </summary>
    Task<OrderDto> UndoReturnAsync(
        int id,
        UndoOrderReturnRequestDto request,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Permanently deletes a returned-accessory history entry without restoring
    /// the item as an active loan (inventory stays in warehouse).
    /// </summary>
    Task DeleteReturnedAccessoryAsync(
        int id,
        DeleteReturnedAccessoryRequestDto request,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Marks loaned lines as partially/not returned, updating ReturnedQuantity / IsReturned
    /// so the order and unreturned-items report stay synchronized.
    /// </summary>
    Task<OrderDto> MarkUnreturnedAsync(
        int id,
        MarkUnreturnedRequestDto request,
        CancellationToken cancellationToken = default);

    Task<List<UnreturnedItemDto>> GetUnreturnedItemsAsync(
        SystemType? systemType = null,
        CancellationToken cancellationToken = default);

    Task<List<ReturnedAccessoryHistoryDto>> GetReturnedAccessoriesAsync(
        string? search = null,
        CancellationToken cancellationToken = default);

    Task<UnreturnedItemDto> CreateManualUnreturnedItemAsync(
        CreateManualUnreturnedItemDto dto,
        CancellationToken cancellationToken = default);

    Task ResolveManualUnreturnedItemAsync(int manualItemId, CancellationToken cancellationToken = default);

    Task UndoResolvedManualUnreturnedItemAsync(int manualItemId, CancellationToken cancellationToken = default);

    Task DeleteResolvedManualUnreturnedItemAsync(int manualItemId, CancellationToken cancellationToken = default);

    Task DeleteManualUnreturnedItemAsync(int manualItemId, CancellationToken cancellationToken = default);

    /// <summary>
    /// Remove an order loan line from the unreturned list by deleting its outstanding
    /// (not-yet-returned) portion — without recording it as a completed return.
    /// </summary>
    Task DeleteOrderUnreturnedItemAsync(
        int orderId,
        int loanedEquipmentId,
        CancellationToken cancellationToken = default);
}
