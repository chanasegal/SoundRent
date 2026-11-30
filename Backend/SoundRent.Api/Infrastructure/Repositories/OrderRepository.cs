using Microsoft.EntityFrameworkCore;
using SoundRent.Api.Application;
using SoundRent.Api.Application.DTOs;
using SoundRent.Api.Application.Exceptions;
using SoundRent.Api.Application.Mapping;
using SoundRent.Api.Application.PhoneNumbers;
using SoundRent.Api.Application.Validation;
using SoundRent.Api.Domain.Entities;
using SoundRent.Api.Domain.Enums;
using SoundRent.Api.Infrastructure.Data;

namespace SoundRent.Api.Infrastructure.Repositories;

public class OrderRepository : IOrderRepository
{
    private readonly AppDbContext _db;

    public OrderRepository(AppDbContext db)
    {
        _db = db;
    }

    /// <summary>Live orders only — soft-deleted rows stay in the DB for cash-deposit FKs.</summary>
    private IQueryable<Order> LiveOrders => _db.Orders.Where(o => !o.IsDeleted);

    public Task<Order?> GetByIdAsync(int id, CancellationToken cancellationToken = default)
    {
        return WithOrderGraph(LiveOrders)
            .AsSingleQuery()
            .FirstOrDefaultAsync(o => o.Id == id, cancellationToken);
    }

    public Task<Order?> GetByIdForReadAsync(int id, CancellationToken cancellationToken = default)
    {
        return WithOrderGraph(LiveOrders)
            .AsSplitQuery()
            .AsNoTracking()
            .FirstOrDefaultAsync(o => o.Id == id, cancellationToken);
    }

    public Task<List<Order>> GetByDateRangeAsync(
        DateOnly startDate,
        DateOnly endDate,
        SystemType? systemType = null,
        CancellationToken cancellationToken = default)
    {
        var query = WithOrderGraph(LiveOrders)
            .AsSplitQuery()
            .Where(o => !o.IsCancelled && o.Shifts.Any(s => s.OrderDate >= startDate && s.OrderDate <= endDate));

        if (systemType.HasValue)
        {
            query = query.Where(o => o.SystemType == systemType.Value);
        }

        return query
            .OrderBy(o => o.Shifts.Min(s => s.OrderDate))
            .ThenBy(o => o.Id)
            .AsNoTracking()
            .ToListAsync(cancellationToken);
    }

    public async Task<List<Order>> SearchByCustomerAsync(
        string query,
        SystemType? systemType,
        int limit,
        CancellationToken cancellationToken = default)
    {
        var q = (query ?? string.Empty).Trim();
        if (q.Length == 0 || limit <= 0)
        {
            return [];
        }

        // Include cancelled orders so customer history (and debt cues) remain searchable.
        var filtered = LiveOrders.AsNoTracking();

        if (systemType.HasValue)
        {
            filtered = filtered.Where(o => o.SystemType == systemType.Value);
        }

        if (IsPhoneLikeQuery(q))
        {
            var digits = PhoneNumberNormalizer.DigitsOnly(q);
            filtered = filtered.Where(o =>
                o.Phone.Contains(digits) || (o.Phone2 != null && o.Phone2.Contains(digits)));
        }
        else
        {
            var needle = q.ToLower();
            filtered = filtered.Where(o => o.CustomerName != null && o.CustomerName.ToLower().Contains(needle));
        }

        // Phase 1: ids only, so the limit is applied before loading the wide order graph.
        var ids = await filtered
            .OrderByDescending(o => o.Shifts.Max(s => (DateOnly?)s.OrderDate))
            .ThenByDescending(o => o.Id)
            .Select(o => o.Id)
            .Take(limit)
            .ToListAsync(cancellationToken);

        if (ids.Count == 0)
        {
            return [];
        }

        var loaded = await WithOrderGraph(LiveOrders)
            .AsNoTracking()
            .AsSplitQuery()
            .Where(o => ids.Contains(o.Id))
            .ToListAsync(cancellationToken);

        var byId = loaded.ToDictionary(o => o.Id);
        return ids.Where(byId.ContainsKey).Select(id => byId[id]).ToList();
    }

    private static bool IsPhoneLikeQuery(string q)
    {
        var hasDigit = false;
        foreach (var c in q)
        {
            if (char.IsDigit(c))
            {
                hasDigit = true;
                continue;
            }

            if (c is ' ' or '-' or '(' or ')' or '+')
            {
                continue;
            }

            return false;
        }

        return hasDigit;
    }

    public Task<List<Order>> GetAllForExportAsync(CancellationToken cancellationToken = default)
    {
        return WithOrderGraph(LiveOrders)
            .AsSplitQuery()
            .OrderBy(o => o.Shifts.Min(s => s.OrderDate))
            .ThenBy(o => o.Id)
            .AsNoTracking()
            .ToListAsync(cancellationToken);
    }

    public Task<bool> ExistsForSlotAsync(
        string equipmentType,
        DateOnly orderDate,
        TimeSlot timeSlot,
        int? excludeOrderId = null,
        CancellationToken cancellationToken = default)
    {
        var trimmed = equipmentType.Trim();
        var query = LiveOrders.AsNoTracking().Where(o =>
            !o.IsCancelled &&
            o.Equipments.Any(e => e.EquipmentDefinitionId == trimmed) &&
            o.Shifts.Any(s => s.OrderDate == orderDate && s.TimeSlot == timeSlot));

        if (excludeOrderId.HasValue)
        {
            query = query.Where(o => o.Id != excludeOrderId.Value);
        }

        return query.AnyAsync(cancellationToken);
    }

    public Task<Order?> FindInstitutionConflictAsync(
        string? institutionName,
        int? institutionId,
        DateOnly orderDate,
        int? excludeOrderId = null,
        CancellationToken cancellationToken = default)
    {
        var trimmedName = institutionName?.Trim() ?? string.Empty;
        if (!institutionId.HasValue && trimmedName.Length == 0)
        {
            return Task.FromResult<Order?>(null);
        }

        var normalized = trimmedName.ToLowerInvariant();
        var query = LiveOrders.AsNoTracking()
            .Include(o => o.Institution)
            .Where(o =>
                !o.IsCancelled &&
                o.Shifts.Any(s => s.OrderDate == orderDate));

        if (institutionId.HasValue)
        {
            query = query.Where(o => o.InstitutionId == institutionId.Value);
        }
        else
        {
            query = query.Where(o =>
                o.InstitutionName != null &&
                o.InstitutionName.ToLower() == normalized);
        }

        if (excludeOrderId.HasValue)
        {
            query = query.Where(o => o.Id != excludeOrderId.Value);
        }

        return query
            .OrderBy(o => o.Id)
            .FirstOrDefaultAsync(cancellationToken);
    }

    public async Task SyncInstitutionNameAsync(
        int institutionId,
        string name,
        CancellationToken cancellationToken = default)
    {
        await _db.Orders
            .Where(o => o.InstitutionId == institutionId)
            .ExecuteUpdateAsync(
                setters => setters.SetProperty(o => o.InstitutionName, name),
                cancellationToken);

        await _db.ToolLoans
            .Where(l => l.InstitutionId == institutionId)
            .ExecuteUpdateAsync(
                setters => setters.SetProperty(l => l.InstitutionName, name),
                cancellationToken);
    }

    public Task<List<Order>> GetOrdersForInstitutionAsync(
        int institutionId,
        CancellationToken cancellationToken = default)
    {
        return WithOrderGraph(LiveOrders)
            .AsSplitQuery()
            .AsNoTracking()
            .Where(o => o.InstitutionId == institutionId)
            .OrderByDescending(o => o.Shifts.Min(s => s.OrderDate))
            .ThenByDescending(o => o.Id)
            .ToListAsync(cancellationToken);
    }

    public async Task<HashSet<string>> GetOccupiedEquipmentIdsForShiftsAsync(
        IReadOnlyCollection<OrderShiftDto> shifts,
        int? excludeOrderId = null,
        CancellationToken cancellationToken = default)
    {
        if (shifts.Count == 0)
        {
            return new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        }

        var shiftSet = shifts
            .Select(s => (s.OrderDate, s.TimeSlot))
            .ToHashSet();
        var dates = shiftSet.Select(s => s.OrderDate).Distinct().ToList();
        var timeSlots = shiftSet.Select(s => s.TimeSlot).Distinct().ToList();

        var matches = await (
            from oe in _db.OrderEquipments.AsNoTracking()
            join o in LiveOrders.AsNoTracking() on oe.OrderId equals o.Id
            join os in _db.OrderShifts.AsNoTracking() on o.Id equals os.OrderId
            where !o.IsCancelled
                && (!excludeOrderId.HasValue || o.Id != excludeOrderId.Value)
                && dates.Contains(os.OrderDate)
                && timeSlots.Contains(os.TimeSlot)
            select new { oe.EquipmentDefinitionId, os.OrderDate, os.TimeSlot }
        ).ToListAsync(cancellationToken);

        return matches
            .Where(m => shiftSet.Contains((m.OrderDate, m.TimeSlot)))
            .Select(m => m.EquipmentDefinitionId)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
    }

    public async Task<OrderSlotConflictDto?> FindSlotConflictAsync(
        IReadOnlyCollection<string> equipmentDefinitionIds,
        IReadOnlyCollection<OrderShiftDto> shifts,
        int? excludeOrderId = null,
        CancellationToken cancellationToken = default)
    {
        if (equipmentDefinitionIds.Count == 0 || shifts.Count == 0)
        {
            return null;
        }

        var equipmentSet = equipmentDefinitionIds
            .Select(e => e.Trim())
            .Where(e => e.Length > 0)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        var dates = shifts.Select(s => s.OrderDate).Distinct().ToList();
        var timeSlots = shifts.Select(s => s.TimeSlot).Distinct().ToList();
        var shiftSet = shifts
            .Select(s => (s.OrderDate, s.TimeSlot))
            .ToHashSet();

        var query = LiveOrders.AsNoTracking()
            .Include(o => o.Equipments)
            .ThenInclude(e => e.EquipmentDefinition)
            .Include(o => o.Shifts)
            .AsSplitQuery()
            .Where(o =>
                !o.IsCancelled &&
                o.Equipments.Any(e => equipmentSet.Contains(e.EquipmentDefinitionId)) &&
                o.Shifts.Any(s => dates.Contains(s.OrderDate) && timeSlots.Contains(s.TimeSlot)));

        if (excludeOrderId.HasValue)
        {
            query = query.Where(o => o.Id != excludeOrderId.Value);
        }

        var candidates = await query.ToListAsync(cancellationToken);
        foreach (var order in candidates)
        {
            var equipment = order.Equipments
                .OrderBy(e => e.EquipmentDefinition?.SortOrder ?? int.MaxValue)
                .ThenBy(e => e.EquipmentDefinitionId)
                .FirstOrDefault(e => equipmentSet.Contains(e.EquipmentDefinitionId));
            var shift = order.Shifts
                .OrderBy(s => s.OrderDate)
                .ThenBy(s => s.TimeSlot)
                .FirstOrDefault(s => shiftSet.Contains((s.OrderDate, s.TimeSlot)));

            if (equipment is null || shift is null)
            {
                continue;
            }

            return new OrderSlotConflictDto
            {
                OrderId = order.Id,
                EquipmentDefinitionId = equipment.EquipmentDefinitionId,
                EquipmentDisplayName = equipment.EquipmentDefinition?.DisplayName,
                OrderDate = shift.OrderDate,
                TimeSlot = shift.TimeSlot
            };
        }

        return null;
    }

    public async Task<IReadOnlyList<EquipmentDefinitionDeleteFutureOrderDto>> GetFutureOrdersForEquipmentTypeAsync(
        string equipmentType,
        DateOnly todayInclusive,
        CancellationToken cancellationToken = default)
    {
        var trimmed = equipmentType.Trim();
        return await LiveOrders.AsNoTracking()
            .Where(o =>
                !o.IsCancelled &&
                o.Equipments.Any(e => e.EquipmentDefinitionId == trimmed) &&
                o.Shifts.Any(s => s.OrderDate >= todayInclusive))
            .OrderBy(o => o.Shifts.Where(s => s.OrderDate >= todayInclusive).Min(s => s.OrderDate))
            .ThenBy(o => o.Id)
            .Select(o => new EquipmentDefinitionDeleteFutureOrderDto
            {
                OrderId = o.Id,
                CustomerName = o.CustomerName,
                OrderDate = o.Shifts.Where(s => s.OrderDate >= todayInclusive).Min(s => s.OrderDate)
            })
            .ToListAsync(cancellationToken);
    }

    public async Task AddAsync(Order order, CancellationToken cancellationToken = default)
    {
        await _db.Orders.AddAsync(order, cancellationToken);
    }

    public void SoftDelete(Order order)
    {
        order.IsDeleted = true;
        order.DeletedAt = DateTime.UtcNow;
    }

    public void Remove(Order order)
    {
        _db.Orders.Remove(order);
    }

    public void RemoveLoanedEquipmentNote(LoanedEquipmentNote note)
    {
        _db.LoanedEquipmentNotes.Remove(note);
    }

    public void RemoveLoanedEquipment(OrderLoanedEquipment line)
    {
        _db.OrderLoanedEquipments.Remove(line);
    }

    public Task<int> SaveChangesAsync(CancellationToken cancellationToken = default)
    {
        return _db.SaveChangesAsync(cancellationToken);
    }

    public void ClearChangeTracker() => _db.ChangeTracker.Clear();

    public async Task<List<Order>> GetOrdersForCustomerPhonesAsync(
        IReadOnlyCollection<string> normalizedDigitPhones,
        CancellationToken cancellationToken = default)
    {
        if (normalizedDigitPhones.Count == 0)
        {
            return new List<Order>();
        }

        var phones = normalizedDigitPhones.Where(p => p.Length > 0).Distinct().ToList();

        return await WithOrderGraph(LiveOrders)
            .AsNoTracking()
            .AsSplitQuery()
            .Where(o => phones.Contains(o.Phone) || (o.Phone2 != null && phones.Contains(o.Phone2)))
            .OrderByDescending(o => o.Shifts.Max(s => s.OrderDate))
            .ThenByDescending(o => o.Id)
            .ToListAsync(cancellationToken);
    }

    public async Task<bool> HasActiveOrFutureOrdersForCustomerPhonesAsync(
        IReadOnlyCollection<string> normalizedDigitPhones,
        DateOnly todayInclusive,
        CancellationToken cancellationToken = default)
    {
        var set = normalizedDigitPhones
            .Where(p => p.Length > 0)
            .ToHashSet();
        if (set.Count == 0)
        {
            return false;
        }

        return await LiveOrders.AsNoTracking()
            .Where(o =>
                !o.IsCancelled &&
                o.Shifts.Any(s => s.OrderDate >= todayInclusive) &&
                (set.Contains(o.Phone) || (o.Phone2 != null && set.Contains(o.Phone2))))
            .AnyAsync(cancellationToken);
    }

    public Task<List<Order>> GetCancelledOrdersAsync(CancellationToken cancellationToken = default)
    {
        return WithOrderGraph(LiveOrders)
            .AsSplitQuery()
            .Where(o => o.IsCancelled)
            .OrderByDescending(o => o.Shifts.Max(s => s.OrderDate))
            .ThenByDescending(o => o.Id)
            .AsNoTracking()
            .ToListAsync(cancellationToken);
    }

    public Task<List<Order>> GetUnpaidOrdersAsync(CancellationToken cancellationToken = default)
    {
        return WithOrderGraph(LiveOrders)
            .AsSplitQuery()
            .Where(o => o.IsUnpaid)
            .OrderByDescending(o => o.Shifts.Max(s => s.OrderDate))
            .ThenByDescending(o => o.Id)
            .AsNoTracking()
            .ToListAsync(cancellationToken);
    }

    /// <summary>
    /// Outstanding accessory loans: standalone (no board equipment) and weekly bookings
    /// that still have outstanding <see cref="OrderLoanedEquipment"/> lines.
    /// Outstanding = unreturned assigned codes, or a quantity-only shortfall.
    /// Ordered qty above issued codes must not keep the loan active.
    /// When <paramref name="requireOutstandingAssignedCode"/> is set (Active Loans only),
    /// an order qualifies only if it still has a real assigned serial out. The order is
    /// still returned with every loaned line.
    /// Callers that need accessory-only rows filter with <c>!Equipments.Any()</c> / empty equipment ids.
    /// For <see cref="SystemType.Sound"/>, accessory-only loans (saved under <see cref="SystemType.Tools"/>
    /// by השאלת אביזרים) are included as well, so the weekly-system loans list shows them.
    /// </summary>
    public async Task<List<Order>> GetQuickLoansAsync(
        SystemType? systemType = null,
        CancellationToken cancellationToken = default,
        bool requireOutstandingAssignedCode = false)
    {
        // Phase 1: ids only — avoids holding a wide split-query stream open while filtering.
        var query = LiveOrders.AsNoTracking()
            .Where(o =>
                !o.IsCancelled
                && o.LoanedEquipments.Any(le =>
                    le.Quantity > 0
                    && (le.Notes.Any(n => !n.IsReturned && n.Content != null && n.Content != "")
                        || (!le.Notes.Any(n => n.Content != null && n.Content != "")
                            && le.ReturnedQuantity < le.Quantity))));

        if (requireOutstandingAssignedCode)
        {
            query = query.Where(AssignedEquipmentCode.HasOutstandingAssignedCode);
        }

        if (systemType == SystemType.Sound)
        {
            query = query.Where(o =>
                o.SystemType == SystemType.Sound
                || (o.SystemType == SystemType.Tools && !o.Equipments.Any()));
        }
        else if (systemType.HasValue)
        {
            query = query.Where(o => o.SystemType == systemType.Value);
        }

        var ids = await query
            .OrderByDescending(o => o.CreatedAt)
            .ThenByDescending(o => o.Id)
            .Select(o => o.Id)
            .ToListAsync(cancellationToken);

        if (ids.Count == 0)
        {
            return [];
        }

        // Phase 2: slim graph (no Institution / EquipmentDefinition / serial catalogs).
        var loaded = await LiveOrders.AsNoTracking()
            .Where(o => ids.Contains(o.Id))
            .Include(o => o.Equipments)
            .Include(o => o.Shifts)
            .Include(o => o.LoanedEquipments)
                .ThenInclude(le => le.Notes)
            .Include(o => o.LoanedEquipments)
                .ThenInclude(le => le.InventoryDefinition)
            .AsSplitQuery()
            .ToListAsync(cancellationToken);

        var byId = loaded.ToDictionary(o => o.Id);
        var ordered = new List<Order>(ids.Count);
        foreach (var id in ids)
        {
            if (byId.TryGetValue(id, out var order))
            {
                ordered.Add(order);
            }
        }

        return ordered;
    }

    public async Task<List<ActiveOneTimeAccessoryLoanDto>> GetActiveOneTimeAccessoryLoansAsync(
        CancellationToken cancellationToken = default)
    {
        var catalogNameList = await _db.InventoryDefinitions
            .AsNoTracking()
            .Where(d => d.IsActive)
            .Select(d => d.DisplayName)
            .ToListAsync(cancellationToken);
        var catalogNames = new HashSet<string>(
            catalogNameList
                .Select(n => (n ?? string.Empty).Trim())
                .Where(n => n.Length > 0),
            StringComparer.OrdinalIgnoreCase);

        var orderRows = await LiveOrders.AsNoTracking()
            .Where(o => !o.IsCancelled)
            .SelectMany(o => o.LoanedEquipments
                .Where(le =>
                    le.IsCustomItem
                    && le.Quantity > 0
                    && (le.Notes.Any(n => !n.IsReturned && n.Content != null && n.Content != "")
                        || (!le.Notes.Any(n => n.Content != null && n.Content != "")
                            && le.ReturnedQuantity < le.Quantity)))
                .Select(le => new
                {
                    OrderId = o.Id,
                    LoanedEquipmentId = le.Id,
                    CustomItemName = le.CustomItemName,
                    Quantity = le.Quantity,
                    ReturnedQuantity = le.ReturnedQuantity,
                    CustomerName = o.CustomerName,
                    Phone = o.Phone,
                    Address = o.Address,
                    LoanDate = o.Shifts.Min(s => (DateOnly?)s.OrderDate),
                    Notes = le.Notes
                        .Select(n => new { n.Content, n.IsReturned })
                        .ToList()
                }))
            .OrderByDescending(r => r.LoanDate ?? DateOnly.MinValue)
            .ThenByDescending(r => r.OrderId)
            .ToListAsync(cancellationToken);

        var fromOrders = orderRows
            // One row per loaned-equipment line (guards against accidental EF fan-out).
            .DistinctBy(r => r.LoanedEquipmentId)
            .Select(r =>
            {
                var itemName = string.IsNullOrWhiteSpace(r.CustomItemName)
                    ? "פריט נוסף"
                    : r.CustomItemName.Trim();
                var assignedCodes = r.Notes
                    .Select(n => (n.Content ?? string.Empty).Trim())
                    .Where(c => c.Length > 0)
                    .Distinct(StringComparer.OrdinalIgnoreCase)
                    .ToList();
                var codes = r.Notes
                    .Where(n => !n.IsReturned)
                    .Select(n => (n.Content ?? string.Empty).Trim())
                    .Where(c => c.Length > 0)
                    .Distinct(StringComparer.OrdinalIgnoreCase)
                    .OrderBy(c => c, NumericStringComparer.Instance)
                    .ToList();
                var issuedQuantity = assignedCodes.Count > 0 ? assignedCodes.Count : r.Quantity;
                var outstandingQuantity = assignedCodes.Count > 0
                    ? codes.Count
                    : Math.Max(0, r.Quantity - r.ReturnedQuantity);

                return new ActiveOneTimeAccessoryLoanDto
                {
                    OrderId = r.OrderId,
                    LoanedEquipmentId = r.LoanedEquipmentId,
                    ManualItemId = null,
                    ItemName = itemName,
                    Quantity = issuedQuantity,
                    OutstandingQuantity = outstandingQuantity,
                    CustomerName = r.CustomerName,
                    Phone = r.Phone,
                    Address = r.Address,
                    LoanDate = r.LoanDate,
                    SerialCodes = codes
                };
            })
            .Where(dto => !catalogNames.Contains(dto.ItemName))
            .ToList();

        // Custom one-time reports from "דווח על ציוד שלא חזר" (no catalog link).
        var manualRows = await _db.ManualUnreturnedItems
            .AsNoTracking()
            .Where(m => !m.IsResolved && m.InventoryDefinitionId == null)
            .OrderByDescending(m => m.CreatedAt)
            .ThenByDescending(m => m.Id)
            .ToListAsync(cancellationToken);

        // Manual rows always have LoanedEquipmentId=0, so match by order+name / order+serial
        // instead of order+line-id to avoid showing the same outstanding custom item twice.
        var coveredByOrderKeys = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var o in fromOrders.Where(o => o.OrderId > 0))
        {
            coveredByOrderKeys.Add(BuildOneTimeCoverageNameKey(o.OrderId, o.ItemName));
            foreach (var code in o.SerialCodes)
            {
                coveredByOrderKeys.Add(BuildOneTimeCoverageCodeKey(o.OrderId, code));
            }
        }

        var fromManual = manualRows
            .DistinctBy(m => m.Id)
            .Select(m =>
            {
                var itemName = string.IsNullOrWhiteSpace(m.ItemName)
                    ? "פריט נוסף"
                    : m.ItemName.Trim();
                var code = (m.ItemCode ?? string.Empty).Trim();
                return new ActiveOneTimeAccessoryLoanDto
                {
                    OrderId = m.OrderId ?? 0,
                    LoanedEquipmentId = 0,
                    ManualItemId = m.Id,
                    ItemName = itemName,
                    Quantity = 1,
                    OutstandingQuantity = 1,
                    CustomerName = m.CustomerName,
                    Phone = m.Phone ?? string.Empty,
                    Address = m.Address,
                    LoanDate = IsraelDateHelper.ToIsraelDateOnly(m.CreatedAt),
                    SerialCodes = code.Length > 0 ? [code] : []
                };
            })
            .Where(dto => !catalogNames.Contains(dto.ItemName))
            .Where(dto => !IsOneTimeManualCoveredByOrder(dto, coveredByOrderKeys))
            .ToList();

        return fromManual
            .Concat(fromOrders)
            .DistinctBy(BuildOneTimeDisplayKey)
            .ToList();
    }

    public async Task<List<UnreturnedItemDto>> GetUnreturnedItemsAsync(
        SystemType? systemType = null,
        CancellationToken cancellationToken = default)
    {
        // Phase 1: order ids only. This keeps the SQL predicate aligned with quick returns
        // and avoids APPLY-heavy projections that are harder to reason about and inspect.
        var orderQuery = LiveOrders.AsNoTracking()
            .Where(o => !o.IsCancelled)
            .Where(o => o.LoanedEquipments.Any(le => le.ReturnedQuantity > 0 || le.Notes.Any(n => n.IsReturned)))
            .Where(o => o.LoanedEquipments.Any(le =>
                le.Quantity > 0
                && (le.Notes.Any(n => !n.IsReturned && n.Content != null && n.Content != "")
                    || (!le.Notes.Any(n => n.Content != null && n.Content != "")
                        && le.ReturnedQuantity < le.Quantity))));
        if (systemType.HasValue)
        {
            orderQuery = orderQuery.Where(o => o.SystemType == systemType.Value);
        }

        var orderIds = await orderQuery
            .OrderByDescending(o => o.Shifts.Max(s => s.OrderDate))
            .ThenByDescending(o => o.Id)
            .Select(o => o.Id)
            .ToListAsync(cancellationToken);

        var loadedOrders = orderIds.Count == 0
            ? []
            : await LiveOrders.AsNoTracking()
                .Where(o => orderIds.Contains(o.Id))
                .Include(o => o.Shifts)
                .Include(o => o.LoanedEquipments)
                    .ThenInclude(le => le.Notes)
                .AsSplitQuery()
                .ToListAsync(cancellationToken);

        var loadedById = loadedOrders.ToDictionary(o => o.Id);
        var orderedOrders = orderIds
            .Where(id => loadedById.ContainsKey(id))
            .Select(id => loadedById[id])
            .ToList();

        var catalogRows = await _db.InventoryDefinitions
            .AsNoTracking()
            .Select(d => new { d.Id, d.DisplayName, d.IsActive })
            .ToListAsync(cancellationToken);
        var catalogById = catalogRows.ToDictionary(d => d.Id, d => (d.DisplayName ?? string.Empty).Trim());
        var catalogNameSet = new HashSet<string>(
            catalogRows
                .Where(d => d.IsActive)
                .Select(d => (d.DisplayName ?? string.Empty).Trim())
                .Where(n => n.Length > 0),
            StringComparer.OrdinalIgnoreCase);
        var uniqueSerialToDefinitionId = await LoadUniqueSerialToDefinitionIdAsync(cancellationToken);

        var fromOrders = orderedOrders
            .SelectMany(order => order.LoanedEquipments
                .Where(le =>
                    le.Quantity > 0
                    && (le.Notes.Any(n => !n.IsReturned && !string.IsNullOrWhiteSpace(n.Content))
                        || (!le.Notes.Any(n => !string.IsNullOrWhiteSpace(n.Content))
                            && le.ReturnedQuantity < le.Quantity)))
                .Select(le => new
                {
                    Order = order,
                    Line = le,
                    ReturnDate = order.Shifts.Max(s => (DateOnly?)s.OrderDate)
                }))
            .Select(r =>
        {
            var assignedSerialCodes = r.Line.Notes
                .Select(n => (n.Content ?? string.Empty).Trim())
                .Where(c => c.Length > 0)
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .OrderBy(c => c, NumericStringComparer.Instance)
                .ToList();

            var missingSerialCodes = r.Line.Notes
                .Where(n => !n.IsReturned)
                .Select(n => (n.Content ?? string.Empty).Trim())
                .Where(c => c.Length > 0)
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .OrderBy(c => c, NumericStringComparer.Instance)
                .ToList();

            var resolved = ResolveCatalogIdentity(
                r.Line.InventoryDefinitionId,
                r.Line.IsCustomItem,
                r.Line.CustomItemName,
                r.Line.LoanedEquipmentType,
                missingSerialCodes.Concat(assignedSerialCodes),
                catalogById,
                uniqueSerialToDefinitionId);

            var isOneTimeCustom =
                r.Line.IsCustomItem
                && resolved.DefinitionId is null
                && !catalogNameSet.Contains(resolved.DisplayName);

            // Missing vs actual issued units — not vs original ordered quantity.
            var quantityLoaned = assignedSerialCodes.Count > 0
                ? assignedSerialCodes.Count
                : r.Line.Quantity;
            var missingQuantity = assignedSerialCodes.Count > 0
                ? missingSerialCodes.Count
                : Math.Max(0, r.Line.Quantity - r.Line.ReturnedQuantity);

            return new UnreturnedItemDto
            {
                ManualItemId = null,
                InventoryDefinitionId = resolved.DefinitionId,
                OrderId = r.Order.Id,
                CustomerName = r.Order.CustomerName,
                Phone = r.Order.Phone,
                Address = r.Order.Address,
                LoanedEquipmentId = r.Line.Id,
                IsCustomItem = isOneTimeCustom,
                LoanedEquipmentType = r.Line.LoanedEquipmentType,
                EquipmentName = resolved.DisplayName,
                ReturnDate = r.ReturnDate ?? DateOnly.MinValue,
                QuantityLoaned = quantityLoaned,
                MissingQuantity = missingQuantity,
                MissingSerialCodes = missingSerialCodes,
                AssignedSerialCodes = assignedSerialCodes
            };
        }).ToList();

        var manualQuery = _db.ManualUnreturnedItems
            .AsNoTracking()
            .Where(m => !m.IsResolved);
        if (systemType.HasValue)
        {
            manualQuery = manualQuery.Where(m => m.OrderId == null || (m.Order != null && m.Order.SystemType == systemType.Value));
        }

        var manual = await manualQuery
            .OrderByDescending(m => m.CreatedAt)
            .ThenBy(m => m.Id)
            .ToListAsync(cancellationToken);

        var coveredManualKeys = BuildCoveredManualUnreturnedKeys(fromOrders);

        var fromManual = manual.Select(m =>
        {
            var dto = ToManualUnreturnedDto(m);
            var codes = dto.MissingSerialCodes.Concat(dto.AssignedSerialCodes);
            var resolved = ResolveCatalogIdentity(
                m.InventoryDefinitionId,
                dto.IsCustomItem,
                m.ItemName,
                m.LoanedEquipmentType,
                codes,
                catalogById,
                uniqueSerialToDefinitionId);
            dto.InventoryDefinitionId = resolved.DefinitionId;
            dto.EquipmentName = resolved.DisplayName;
            dto.IsCustomItem = resolved.DefinitionId is null && dto.IsCustomItem;
            return dto;
        })
            .Where(dto => !coveredManualKeys.Contains(BuildManualUnreturnedKey(dto)))
            .ToList();

        return fromManual.Concat(fromOrders)
            .OrderByDescending(dto => dto.ReturnDate)
            .ThenByDescending(dto => dto.OrderId)
            .ThenByDescending(dto => dto.ManualItemId ?? 0)
            .ThenByDescending(dto => dto.LoanedEquipmentId)
            .ToList();
    }

    public async Task<List<ReturnedAccessoryHistoryDto>> GetReturnedAccessoriesAsync(
        string? search = null,
        CancellationToken cancellationToken = default)
    {
        var needle = (search ?? string.Empty).Trim();

        var rows = await LiveOrders.AsNoTracking()
            .Where(o =>
                !o.IsCancelled
                && (o.SystemType == SystemType.Sound || o.SystemType == SystemType.Tools))
            .Where(o => o.LoanedEquipments.Any(le =>
                le.ReturnedQuantity > 0 || le.Notes.Any(n => n.IsReturned)))
            .SelectMany(o => o.LoanedEquipments
                .Where(le => le.ReturnedQuantity > 0 || le.Notes.Any(n => n.IsReturned))
                .Select(le => new
                {
                    OrderId = o.Id,
                    CustomerName = o.CustomerName,
                    Phone = o.Phone,
                    Address = o.Address,
                    HasEquipment = o.Equipments.Any(),
                    o.DepositType,
                    o.DepositOnName,
                    o.CashDepositAmount,
                    o.DepositReturned,
                    OrderNotes = o.Notes,
                    LoanDate = o.Shifts.Min(s => (DateOnly?)s.OrderDate),
                    ReturnDate = o.Shifts.Max(s => (DateOnly?)s.OrderDate),
                    OrderCreatedAt = o.CreatedAt,
                    LineId = le.Id,
                    le.IsCustomItem,
                    le.CustomItemName,
                    le.InventoryDefinitionId,
                    InventoryDisplayName = le.InventoryDefinition != null
                        ? le.InventoryDefinition.DisplayName
                        : null,
                    le.LoanedEquipmentType,
                    le.ReturnedQuantity,
                    LineAddedAt = le.AddedAt,
                    LineReturnedAt = le.ReturnedAt,
                    Notes = le.Notes
                        .Select(n => new { n.Content, n.IsReturned, n.Ordinal, n.ReturnedAt })
                        .ToList()
                }))
            .ToListAsync(cancellationToken);

        var catalogRows = await _db.InventoryDefinitions
            .AsNoTracking()
            .Select(d => new { d.Id, d.DisplayName, d.IsActive })
            .ToListAsync(cancellationToken);
        var catalogById = catalogRows.ToDictionary(d => d.Id, d => (d.DisplayName ?? string.Empty).Trim());
        var catalogNames = new HashSet<string>(
            catalogRows
                .Where(d => d.IsActive)
                .Select(d => (d.DisplayName ?? string.Empty).Trim())
                .Where(n => n.Length > 0),
            StringComparer.OrdinalIgnoreCase);
        var uniqueSerialToDefinitionId = await LoadUniqueSerialToDefinitionIdAsync(cancellationToken);

        var results = new List<ReturnedAccessoryHistoryDto>();

        foreach (var r in rows)
        {
            var fromCatalog = !string.IsNullOrWhiteSpace(r.InventoryDisplayName)
                ? r.InventoryDisplayName
                : r.InventoryDefinitionId is int defId && catalogById.TryGetValue(defId, out var mapped)
                    ? mapped
                    : null;
            var itemName = OrderMapper.ResolveLoanedItemDisplayName(
                r.IsCustomItem,
                r.CustomItemName,
                fromCatalog,
                r.LoanedEquipmentType);

            // Catalog accessories (בחירת אביזרים) are permanent — never "חד־פעמי",
            // even when stored with IsCustomItem=true because they lack a linked enum type.
            var isOneTimeCustom = r.IsCustomItem && !catalogNames.Contains(itemName);

            var lentAt = r.LineAddedAt != default ? r.LineAddedAt : r.OrderCreatedAt;

            var returnedNotes = r.Notes
                .Where(n => n.IsReturned)
                .Select(n => new
                {
                    Code = (n.Content ?? string.Empty).Trim(),
                    n.Ordinal,
                    n.ReturnedAt
                })
                .Where(n => n.Code.Length > 0)
                .GroupBy(n => n.Code, StringComparer.OrdinalIgnoreCase)
                .Select(g => g.OrderBy(x => x.Ordinal).First())
                .OrderBy(n => n.Ordinal)
                .ToList();

            if (returnedNotes.Count > 0)
            {
                foreach (var note in returnedNotes)
                {
                    var returnedAt = note.ReturnedAt
                        ?? ResolveAccessoryReturnStamp(r.ReturnDate, lentAt);
                    results.Add(new ReturnedAccessoryHistoryDto
                    {
                        OrderId = r.OrderId,
                        LoanedEquipmentId = r.LineId,
                        ItemName = itemName,
                        SerialCode = note.Code,
                        Quantity = 1,
                        CustomerName = r.CustomerName,
                        Phone = r.Phone,
                        Address = r.Address,
                        LoanDate = r.LoanDate ?? IsraelDateHelper.ToIsraelDateOnly(lentAt),
                        ReturnDate = r.ReturnDate
                            ?? (returnedAt is { } ra
                                ? IsraelDateHelper.ToIsraelDateOnly(ra)
                                : null),
                        LentAt = IsraelDateHelper.ToUtc(lentAt),
                        ReturnedAt = returnedAt is { } stamp
                            ? IsraelDateHelper.ToUtc(stamp)
                            : null,
                        IsCustomItem = isOneTimeCustom,
                        IsOrderBased = r.HasEquipment,
                        DepositType = r.DepositType,
                        DepositOnName = r.DepositOnName,
                        CashDepositAmount = r.CashDepositAmount,
                        DepositReturned = r.DepositReturned,
                        Notes = r.OrderNotes
                    });
                }
            }
            else if (r.ReturnedQuantity > 0)
            {
                var returnedAt = r.LineReturnedAt
                    ?? ResolveAccessoryReturnStamp(r.ReturnDate, lentAt);
                results.Add(new ReturnedAccessoryHistoryDto
                {
                    OrderId = r.OrderId,
                    LoanedEquipmentId = r.LineId,
                    ItemName = itemName,
                    SerialCode = null,
                    Quantity = r.ReturnedQuantity,
                    CustomerName = r.CustomerName,
                    Phone = r.Phone,
                    Address = r.Address,
                    LoanDate = r.LoanDate ?? IsraelDateHelper.ToIsraelDateOnly(lentAt),
                    ReturnDate = r.ReturnDate
                        ?? (returnedAt is { } ra
                            ? IsraelDateHelper.ToIsraelDateOnly(ra)
                            : null),
                    LentAt = IsraelDateHelper.ToUtc(lentAt),
                    ReturnedAt = returnedAt is { } stamp
                        ? IsraelDateHelper.ToUtc(stamp)
                        : null,
                    IsCustomItem = isOneTimeCustom,
                    IsOrderBased = r.HasEquipment,
                    DepositType = r.DepositType,
                    DepositOnName = r.DepositOnName,
                    CashDepositAmount = r.CashDepositAmount,
                    DepositReturned = r.DepositReturned,
                    Notes = r.OrderNotes
                });
            }
        }

        if (needle.Length > 0)
        {
            results = results
                .Where(dto => MatchesReturnedAccessorySearch(dto, needle))
                .ToList();
        }

        var resolvedManualRows = await _db.ManualUnreturnedItems
            .AsNoTracking()
            .Include(m => m.Order)
            .Where(m => m.IsResolved && m.ResolvedAt != null)
            .OrderByDescending(m => m.ResolvedAt)
            .ThenByDescending(m => m.Id)
            .ToListAsync(cancellationToken);

        var manualResults = resolvedManualRows
            .Select(m =>
            {
                var code = (m.ItemCode ?? string.Empty).Trim();
                var serialCodes = code.Length > 0 ? new[] { code } : Array.Empty<string>();
                var resolved = ResolveCatalogIdentity(
                    m.InventoryDefinitionId,
                    !m.InventoryDefinitionId.HasValue,
                    m.ItemName,
                    m.LoanedEquipmentType,
                    serialCodes,
                    catalogById,
                    uniqueSerialToDefinitionId);
                var lentAt = IsraelDateHelper.ToUtc(m.CreatedAt);
                var returnedAt = IsraelDateHelper.ToUtc(m.ResolvedAt!.Value);
                return new ReturnedAccessoryHistoryDto
                {
                    ManualItemId = m.Id,
                    OrderId = m.OrderId ?? 0,
                    LoanedEquipmentId = 0,
                    ItemName = resolved.DisplayName,
                    SerialCode = code.Length > 0 ? code : null,
                    Quantity = 1,
                    CustomerName = m.CustomerName,
                    Phone = m.Phone ?? string.Empty,
                    Address = m.Address,
                    LoanDate = IsraelDateHelper.ToIsraelDateOnly(lentAt),
                    ReturnDate = IsraelDateHelper.ToIsraelDateOnly(returnedAt),
                    LentAt = lentAt,
                    ReturnedAt = returnedAt,
                    IsCustomItem = resolved.DefinitionId is null,
                    IsOrderBased = m.OrderId is > 0,
                    DepositType = m.Order?.DepositType,
                    DepositOnName = m.Order?.DepositOnName,
                    CashDepositAmount = m.Order?.CashDepositAmount,
                    DepositReturned = m.Order?.DepositReturned ?? false,
                    Notes = m.Order?.Notes
                };
            })
            .Where(dto => needle.Length == 0 || MatchesReturnedAccessorySearch(dto, needle))
            .ToList();

        return results
            .Concat(manualResults)
            .OrderByDescending(dto => dto.ReturnDate ?? DateOnly.MinValue)
            .ThenByDescending(dto => dto.OrderId)
            .ThenBy(dto => dto.ItemName, StringComparer.OrdinalIgnoreCase)
            .ThenBy(dto => dto.SerialCode ?? string.Empty, StringComparer.OrdinalIgnoreCase)
            .ToList();
    }

    private static bool MatchesReturnedAccessorySearch(ReturnedAccessoryHistoryDto dto, string needle)
    {
        static bool Contains(string? haystack, string n) =>
            !string.IsNullOrEmpty(haystack)
            && haystack.Contains(n, StringComparison.OrdinalIgnoreCase);

        return Contains(dto.ItemName, needle)
            || Contains(dto.SerialCode, needle)
            || Contains(dto.CustomerName, needle)
            || Contains(dto.Phone, needle)
            || Contains(dto.Address, needle)
            || dto.OrderId.ToString().Contains(needle, StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    /// Historical accessory rows predate per-return timestamps. Multi-day spans can use the
    /// Israel calendar return day; same-day unknowns reuse the lend stamp (UI avoids "0 דקות"
    /// from invented midnight) instead of forcing <c>T00:00:00</c> on the loan day.
    /// Day comparisons use Asia/Jerusalem so late-night local borrows are not shifted by UTC.
    /// </summary>
    private static DateTime? ResolveAccessoryReturnStamp(DateOnly? returnDate, DateTime lentAt)
    {
        var loanUtc = IsraelDateHelper.ToUtc(lentAt);
        if (returnDate is null)
        {
            return loanUtc;
        }

        var loanDay = IsraelDateHelper.ToIsraelDateOnly(loanUtc);
        if (returnDate.Value <= loanDay)
        {
            return loanUtc;
        }

        return IsraelDateHelper.IsraelCalendarDayStartUtc(returnDate.Value);
    }

    public Task<ManualUnreturnedItem?> GetManualUnreturnedItemByIdAsync(
        int manualItemId,
        CancellationToken cancellationToken = default)
    {
        return _db.ManualUnreturnedItems
            .FirstOrDefaultAsync(m => m.Id == manualItemId, cancellationToken);
    }

    public async Task<UnreturnedItemDto> CreateManualUnreturnedItemAsync(
        CreateManualUnreturnedItemDto dto,
        CancellationToken cancellationToken = default)
    {
        if (!IsraeliPhoneValidator.TryNormalizeOptional(dto.Phone, out var phone))
        {
            throw new ValidationException(IsraeliPhoneValidator.InvalidPhoneMessage);
        }

        var code = (dto.ItemCode ?? string.Empty).Trim();
        var normalizedCode = code.Length == 0 ? null : code;

        string itemName = (dto.ItemName ?? string.Empty).Trim();
        LoanedEquipmentType? linkedType = dto.LoanedEquipmentType;
        int? inventoryDefinitionId = dto.InventoryDefinitionId is > 0 ? dto.InventoryDefinitionId : null;

        if (inventoryDefinitionId.HasValue)
        {
            var def = await _db.InventoryDefinitions
                .AsNoTracking()
                .FirstOrDefaultAsync(d => d.Id == inventoryDefinitionId.Value && d.IsActive, cancellationToken)
                ?? throw new ValidationException("סוג הפריט לא נמצא");

            if (itemName.Length == 0)
            {
                itemName = def.DisplayName.Trim();
            }
        }

        if (itemName.Length == 0 && linkedType.HasValue)
        {
            itemName = LoanedEquipmentTypeLabels.GetLabel(linkedType.Value);
        }

        if (itemName.Length == 0)
        {
            throw new ValidationException("יש לבחור פריט מהרשימה או להזין תיאור פריט מותאם");
        }

        int? orderId = dto.OrderId is > 0 ? dto.OrderId : null;
        if (orderId.HasValue)
        {
            var orderExists = await _db.Orders.AnyAsync(o => o.Id == orderId.Value, cancellationToken);
            if (!orderExists)
            {
                throw new ValidationException("ההזמנה לא נמצאה");
            }
        }

        if (normalizedCode != null)
        {
            // Uniqueness is (item + code): the same code may appear on different catalog /
            // custom items. Only the same unresolved item+code pair is rejected.
            bool duplicate;
            if (inventoryDefinitionId.HasValue)
            {
                var definitionId = inventoryDefinitionId.Value;
                duplicate = await _db.ManualUnreturnedItems.AnyAsync(
                    m => !m.IsResolved
                        && m.ItemCode == normalizedCode
                        && m.InventoryDefinitionId == definitionId,
                    cancellationToken);
            }
            else
            {
                duplicate = await _db.ManualUnreturnedItems.AnyAsync(
                    m => !m.IsResolved
                        && m.ItemCode == normalizedCode
                        && m.InventoryDefinitionId == null
                        && m.ItemName == itemName,
                    cancellationToken);
            }

            if (duplicate)
            {
                throw new ValidationException("שילוב זה של פריט וקוד כבר רשום כפריט שלא חזר");
            }
        }

        var entity = new ManualUnreturnedItem
        {
            OrderId = orderId,
            InventoryDefinitionId = inventoryDefinitionId,
            LoanedEquipmentType = linkedType,
            CustomerName = TrimOrNull(dto.CustomerName),
            Phone = phone,
            Address = TrimOrNull(dto.Address),
            ItemName = itemName,
            ItemCode = normalizedCode,
            IsResolved = false,
            CreatedAt = DateTime.UtcNow
        };

        _db.ManualUnreturnedItems.Add(entity);
        await _db.SaveChangesAsync(cancellationToken);
        return ToManualUnreturnedDto(entity);
    }

    public async Task ResolveManualUnreturnedItemAsync(int manualItemId, CancellationToken cancellationToken = default)
    {
        if (manualItemId <= 0)
        {
            throw new ValidationException("מזהה פריט לא תקין");
        }

        var entity = await _db.ManualUnreturnedItems
            .FirstOrDefaultAsync(m => m.Id == manualItemId, cancellationToken)
            ?? throw new NotFoundException("הפריט לא נמצא");

        if (entity.IsResolved)
        {
            return;
        }

        entity.IsResolved = true;
        entity.ResolvedAt = DateTime.UtcNow;
        await _db.SaveChangesAsync(cancellationToken);
    }

    public async Task UndoResolvedManualUnreturnedItemAsync(int manualItemId, CancellationToken cancellationToken = default)
    {
        if (manualItemId <= 0)
        {
            throw new ValidationException("מזהה פריט לא תקין");
        }

        var entity = await _db.ManualUnreturnedItems
            .FirstOrDefaultAsync(m => m.Id == manualItemId, cancellationToken)
            ?? throw new NotFoundException("הפריט לא נמצא");

        if (!entity.IsResolved)
        {
            return;
        }

        entity.IsResolved = false;
        entity.ResolvedAt = null;
        await _db.SaveChangesAsync(cancellationToken);
    }

    public async Task DeleteResolvedManualUnreturnedItemAsync(int manualItemId, CancellationToken cancellationToken = default)
    {
        if (manualItemId <= 0)
        {
            throw new ValidationException("מזהה פריט לא תקין");
        }

        var entity = await _db.ManualUnreturnedItems
            .FirstOrDefaultAsync(m => m.Id == manualItemId, cancellationToken)
            ?? throw new NotFoundException("הפריט לא נמצא");

        if (!entity.IsResolved)
        {
            throw new ValidationException("ניתן למחוק רק רשומת החזרה שכבר הושלמה");
        }

        _db.ManualUnreturnedItems.Remove(entity);
        await _db.SaveChangesAsync(cancellationToken);
    }

    public async Task DeleteManualUnreturnedItemAsync(int manualItemId, CancellationToken cancellationToken = default)
    {
        if (manualItemId <= 0)
        {
            throw new ValidationException("מזהה פריט לא תקין");
        }

        var entity = await _db.ManualUnreturnedItems
            .FirstOrDefaultAsync(m => m.Id == manualItemId, cancellationToken)
            ?? throw new NotFoundException("הפריט לא נמצא");

        if (entity.IsResolved)
        {
            throw new ValidationException("פריט שהוחזר נמחק ממסך היסטוריית החזרות בלבד");
        }

        _db.ManualUnreturnedItems.Remove(entity);
        await _db.SaveChangesAsync(cancellationToken);
    }

    public Task<List<ManualUnreturnedItem>> GetUnresolvedManualUnreturnedByOrderIdAsync(
        int orderId,
        CancellationToken cancellationToken = default)
    {
        if (orderId <= 0)
        {
            return Task.FromResult(new List<ManualUnreturnedItem>());
        }

        return _db.ManualUnreturnedItems
            .Where(m => !m.IsResolved && m.OrderId == orderId)
            .OrderByDescending(m => m.CreatedAt)
            .ThenBy(m => m.Id)
            .ToListAsync(cancellationToken);
    }

    private static UnreturnedItemDto ToManualUnreturnedDto(ManualUnreturnedItem m)
    {
        var code = (m.ItemCode ?? string.Empty).Trim();
        return new UnreturnedItemDto
        {
            ManualItemId = m.Id,
            InventoryDefinitionId = m.InventoryDefinitionId,
            OrderId = m.OrderId ?? 0,
            CustomerName = m.CustomerName,
            Phone = m.Phone ?? string.Empty,
            Address = m.Address,
            LoanedEquipmentId = 0,
            IsCustomItem = !m.InventoryDefinitionId.HasValue,
            LoanedEquipmentType = m.LoanedEquipmentType,
            EquipmentName = m.ItemName,
            ReturnDate = DateOnly.FromDateTime(m.CreatedAt.ToUniversalTime()),
            QuantityLoaned = 1,
            MissingQuantity = 1,
            MissingSerialCodes = code.Length > 0 ? [code] : [],
            AssignedSerialCodes = code.Length > 0 ? [code] : []
        };
    }

    private static string BuildOneTimeDisplayKey(ActiveOneTimeAccessoryLoanDto dto)
    {
        if (dto.ManualItemId is > 0)
        {
            return $"m:{dto.ManualItemId.Value}";
        }

        return $"o:{dto.OrderId}:{dto.LoanedEquipmentId}";
    }

    private static string BuildOneTimeCoverageNameKey(int orderId, string itemName)
        => $"name:{orderId}:{(itemName ?? string.Empty).Trim()}";

    private static string BuildOneTimeCoverageCodeKey(int orderId, string code)
        => $"code:{orderId}:{(code ?? string.Empty).Trim()}";

    private static bool IsOneTimeManualCoveredByOrder(
        ActiveOneTimeAccessoryLoanDto dto,
        HashSet<string> coveredByOrderKeys)
    {
        if (dto.OrderId <= 0)
        {
            return false;
        }

        if (coveredByOrderKeys.Contains(BuildOneTimeCoverageNameKey(dto.OrderId, dto.ItemName)))
        {
            return true;
        }

        return dto.SerialCodes.Any(code =>
            coveredByOrderKeys.Contains(BuildOneTimeCoverageCodeKey(dto.OrderId, code)));
    }

    private static HashSet<string> BuildCoveredManualUnreturnedKeys(IEnumerable<UnreturnedItemDto> rows)
    {
        var keys = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var row in rows)
        {
            foreach (var code in row.MissingSerialCodes.Concat(row.AssignedSerialCodes))
            {
                var key = BuildManualUnreturnedKey(row, code);
                if (key.Length > 0)
                {
                    keys.Add(key);
                }
            }
        }

        return keys;
    }

    private static string BuildManualUnreturnedKey(UnreturnedItemDto row)
    {
        var codes = row.MissingSerialCodes.Concat(row.AssignedSerialCodes)
            .Select(c => (c ?? string.Empty).Trim())
            .Where(c => c.Length > 0)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();
        if (codes.Count == 0)
        {
            return string.Empty;
        }

        return BuildManualUnreturnedKey(row, codes[0]);
    }

    private static string BuildManualUnreturnedKey(UnreturnedItemDto row, string rawCode)
    {
        var code = (rawCode ?? string.Empty).Trim();
        if (row.OrderId <= 0 || code.Length == 0)
        {
            return string.Empty;
        }

        var definitionId = row.InventoryDefinitionId is > 0 ? row.InventoryDefinitionId.Value.ToString() : "-";
        var type = row.LoanedEquipmentType?.ToString() ?? "-";
        var name = (row.EquipmentName ?? string.Empty).Trim();
        return $"{row.OrderId}|{definitionId}|{type}|{name}|{code}";
    }

    private async Task<Dictionary<string, int>> LoadUniqueSerialToDefinitionIdAsync(
        CancellationToken cancellationToken)
    {
        var serialRows = await _db.InventorySerialCodes
            .AsNoTracking()
            .Select(s => new { s.SerialCode, s.InventoryDefinitionId })
            .ToListAsync(cancellationToken);

        var map = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        foreach (var group in serialRows
                     .Select(s => new
                     {
                         Code = (s.SerialCode ?? string.Empty).Trim(),
                         s.InventoryDefinitionId
                     })
                     .Where(s => s.Code.Length > 0)
                     .GroupBy(s => s.Code, StringComparer.OrdinalIgnoreCase))
        {
            var definitionIds = group.Select(x => x.InventoryDefinitionId).Distinct().ToList();
            if (definitionIds.Count == 1)
            {
                map[group.Key] = definitionIds[0];
            }
        }

        return map;
    }

    private static (int? DefinitionId, string DisplayName) ResolveCatalogIdentity(
        int? inventoryDefinitionId,
        bool isCustomItem,
        string? customItemName,
        LoanedEquipmentType? loanedEquipmentType,
        IEnumerable<string> serialCodes,
        IReadOnlyDictionary<int, string> catalogById,
        IReadOnlyDictionary<string, int> uniqueSerialToDefinitionId)
    {
        var definitionId = inventoryDefinitionId is > 0 ? inventoryDefinitionId : null;
        if (definitionId is null)
        {
            var fromSerials = serialCodes
                .Select(c => (c ?? string.Empty).Trim())
                .Where(c => c.Length > 0)
                .Select(c => uniqueSerialToDefinitionId.TryGetValue(c, out var id) ? (int?)id : null)
                .OfType<int>()
                .Distinct()
                .ToList();
            if (fromSerials.Count == 1)
            {
                definitionId = fromSerials[0];
            }
        }

        string? catalogName = null;
        if (definitionId is int defId && catalogById.TryGetValue(defId, out var mapped) && mapped.Length > 0)
        {
            catalogName = mapped;
        }

        var displayName = OrderMapper.ResolveLoanedItemDisplayName(
            isCustomItem && definitionId is null,
            customItemName,
            catalogName,
            loanedEquipmentType);

        if (OrderMapper.IsPlaceholderItemName(displayName) && !string.IsNullOrWhiteSpace(catalogName))
        {
            displayName = catalogName;
        }

        return (definitionId, displayName);
    }

    private static string? TrimOrNull(string? value)
    {
        var trimmed = (value ?? string.Empty).Trim();
        return trimmed.Length == 0 ? null : trimmed;
    }

    private static IQueryable<Order> WithOrderGraph(IQueryable<Order> query)
    {
        return query
            .Include(o => o.Institution)
            .Include(o => o.Equipments)
            .ThenInclude(e => e.EquipmentDefinition)
            .Include(o => o.Shifts)
            .Include(o => o.LoanedEquipments)
            .ThenInclude(le => le.Notes)
            .Include(o => o.LoanedEquipments)
            .ThenInclude(le => le.InventoryDefinition);
    }
}
