using SoundRent.Api.Application.DTOs;
using SoundRent.Api.Domain.Entities;
using SoundRent.Api.Domain.Enums;

namespace SoundRent.Api.Infrastructure.Repositories;

public interface IOrderRepository
{
    Task<Order?> GetByIdAsync(int id, CancellationToken cancellationToken = default);

    /// <summary>Read-only order fetch with full graph (no change tracking).</summary>
    Task<Order?> GetByIdForReadAsync(int id, CancellationToken cancellationToken = default);

    Task<List<Order>> GetByDateRangeAsync(
        DateOnly startDate,
        DateOnly endDate,
        SystemType? systemType = null,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Live orders including cancelled (any date) whose customer name or phone matches <paramref name="query"/>.
    /// Digit-only queries match <c>Phone</c>/<c>Phone2</c> substrings; anything else matches the customer name.
    /// </summary>
    Task<List<Order>> SearchByCustomerAsync(
        string query,
        SystemType? systemType,
        int limit,
        CancellationToken cancellationToken = default);

    /// <summary>All orders with loaned-equipment graph (backup / full export).</summary>
    Task<List<Order>> GetAllForExportAsync(CancellationToken cancellationToken = default);

    Task<bool> ExistsForSlotAsync(string equipmentType, DateOnly orderDate, TimeSlot timeSlot, int? excludeOrderId = null, CancellationToken cancellationToken = default);

    /// <summary>
    /// Finds another non-cancelled order with the same institution name that has a shift on the given day.
    /// </summary>
    Task<Order?> FindInstitutionConflictAsync(
        string? institutionName,
        int? institutionId,
        DateOnly orderDate,
        int? excludeOrderId = null,
        CancellationToken cancellationToken = default);

    Task SyncInstitutionNameAsync(
        int institutionId,
        string name,
        CancellationToken cancellationToken = default);

    Task<List<Order>> GetOrdersForInstitutionAsync(
        int institutionId,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Equipment definition ids that are booked on at least one of the given shifts.
    /// </summary>
    Task<HashSet<string>> GetOccupiedEquipmentIdsForShiftsAsync(
        IReadOnlyCollection<OrderShiftDto> shifts,
        int? excludeOrderId = null,
        CancellationToken cancellationToken = default);

    Task<OrderSlotConflictDto?> FindSlotConflictAsync(
        IReadOnlyCollection<string> equipmentDefinitionIds,
        IReadOnlyCollection<OrderShiftDto> shifts,
        int? excludeOrderId = null,
        CancellationToken cancellationToken = default);

    Task<IReadOnlyList<EquipmentDefinitionDeleteFutureOrderDto>> GetFutureOrdersForEquipmentTypeAsync(
        string equipmentType,
        DateOnly todayInclusive,
        CancellationToken cancellationToken = default);

    Task AddAsync(Order order, CancellationToken cancellationToken = default);

    /// <summary>
    /// Soft-deletes the order so cash-deposit FKs stay valid. Prefer this over <see cref="Remove"/>.
    /// </summary>
    void SoftDelete(Order order);

    /// <summary>
    /// Hard-delete. Blocked by the cash-deposit FK when a ledger row still references the order —
    /// use <see cref="SoftDelete"/> instead for user-facing deletion.
    /// </summary>
    void Remove(Order order);

    void RemoveLoanedEquipmentNote(LoanedEquipmentNote note);

    void RemoveLoanedEquipment(OrderLoanedEquipment line);

    Task<int> SaveChangesAsync(CancellationToken cancellationToken = default);

    /// <summary>
    /// Drops tracked entities after a failed SaveChanges so a concurrency retry can reload cleanly.
    /// </summary>
    void ClearChangeTracker();

    /// <summary>Orders whose primary or secondary phone matches any of the given digit strings.</summary>
    Task<List<Order>> GetOrdersForCustomerPhonesAsync(
        IReadOnlyCollection<string> normalizedDigitPhones,
        CancellationToken cancellationToken = default);

    Task<bool> HasActiveOrFutureOrdersForCustomerPhonesAsync(
        IReadOnlyCollection<string> normalizedDigitPhones,
        DateOnly todayInclusive,
        CancellationToken cancellationToken = default);

    Task<List<Order>> GetCancelledOrdersAsync(CancellationToken cancellationToken = default);

    Task<List<Order>> GetUnpaidOrdersAsync(CancellationToken cancellationToken = default);

    /// <summary>
    /// Accessory-only unpaid orders (no booking-slot equipment), newest first.
    /// </summary>
    Task<List<Order>> GetQuickLoansAsync(
        SystemType? systemType = null,
        CancellationToken cancellationToken = default,
        bool requireOutstandingAssignedCode = false);

    Task<List<ActiveOneTimeAccessoryLoanDto>> GetActiveOneTimeAccessoryLoansAsync(
        CancellationToken cancellationToken = default);

    Task<List<UnreturnedItemDto>> GetUnreturnedItemsAsync(
        SystemType? systemType = null,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Returned accessories (standalone Tools/Sound loans + weekly-schedule Sound orders),
    /// newest event date first.
    /// Optional free-text <paramref name="search"/> matches item name, serial, customer, or phone.
    /// </summary>
    Task<List<ReturnedAccessoryHistoryDto>> GetReturnedAccessoriesAsync(
        string? search = null,
        CancellationToken cancellationToken = default);

    Task<UnreturnedItemDto> CreateManualUnreturnedItemAsync(
        CreateManualUnreturnedItemDto dto,
        CancellationToken cancellationToken = default);

    Task<ManualUnreturnedItem?> GetManualUnreturnedItemByIdAsync(
        int manualItemId,
        CancellationToken cancellationToken = default);

    Task ResolveManualUnreturnedItemAsync(int manualItemId, CancellationToken cancellationToken = default);

    Task UndoResolvedManualUnreturnedItemAsync(int manualItemId, CancellationToken cancellationToken = default);

    Task DeleteResolvedManualUnreturnedItemAsync(int manualItemId, CancellationToken cancellationToken = default);

    /// <summary>Permanently delete an active (unresolved) manual unreturned item.</summary>
    Task DeleteManualUnreturnedItemAsync(int manualItemId, CancellationToken cancellationToken = default);

    Task<List<ManualUnreturnedItem>> GetUnresolvedManualUnreturnedByOrderIdAsync(
        int orderId,
        CancellationToken cancellationToken = default);
}
