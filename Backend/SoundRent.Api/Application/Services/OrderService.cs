using Microsoft.EntityFrameworkCore;
using SoundRent.Api.Application;
using SoundRent.Api.Application.DTOs;
using SoundRent.Api.Application.Exceptions;
using SoundRent.Api.Application.Mapping;
using SoundRent.Api.Application.PhoneNumbers;
using SoundRent.Api.Application.Validation;
using SoundRent.Api.Domain.Entities;
using SoundRent.Api.Domain.Enums;
using SoundRent.Api.Infrastructure.Repositories;

namespace SoundRent.Api.Application.Services;

public class OrderService : IOrderService
{
    private const int CustomerSearchMinLength = 2;
    private const int CustomerSearchResultLimit = 100;
    /// <summary>Retries when overlapping saves DELETE the same child rows (shifts/notes).</summary>
    private const int MaxOrderUpdateAttempts = 3;

    private readonly IOrderRepository _orderRepository;
    private readonly IEquipmentDefinitionRepository _equipmentDefinitions;
    private readonly IInventoryDefinitionService _inventoryDefinitions;
    private readonly ICustomerService _customerService;
    private readonly IBlockedDateRepository _blockedDates;
    private readonly IInstitutionRepository _institutions;
    private readonly ICashDepositService _cashDeposits;

    public OrderService(
        IOrderRepository orderRepository,
        IEquipmentDefinitionRepository equipmentDefinitions,
        IInventoryDefinitionService inventoryDefinitions,
        ICustomerService customerService,
        IBlockedDateRepository blockedDates,
        IInstitutionRepository institutions,
        ICashDepositService cashDeposits)
    {
        _orderRepository = orderRepository;
        _equipmentDefinitions = equipmentDefinitions;
        _inventoryDefinitions = inventoryDefinitions;
        _customerService = customerService;
        _blockedDates = blockedDates;
        _institutions = institutions;
        _cashDeposits = cashDeposits;
    }

    public async Task<OrderDto?> GetByIdAsync(int id, CancellationToken cancellationToken = default)
    {
        var order = await _orderRepository.GetByIdForReadAsync(id, cancellationToken);
        return order is null ? null : OrderMapper.ToDto(order);
    }

    public async Task<List<OrderDto>> GetWeeklyOrdersAsync(
        DateOnly startDate,
        DateOnly endDate,
        SystemType? systemType = null,
        CancellationToken cancellationToken = default)
    {
        if (endDate < startDate)
        {
            throw new ValidationException("תאריך הסיום חייב להיות באותו יום או אחרי תאריך ההתחלה");
        }

        var orders = await _orderRepository.GetByDateRangeAsync(
            startDate,
            endDate,
            systemType,
            cancellationToken);
        return orders.Select(OrderMapper.ToDto).ToList();
    }

    public async Task<List<OrderDto>> SearchOrdersByCustomerAsync(
        string? query,
        SystemType? systemType = null,
        CancellationToken cancellationToken = default)
    {
        var q = (query ?? string.Empty).Trim();
        if (q.Length < CustomerSearchMinLength)
        {
            return [];
        }

        var orders = await _orderRepository.SearchByCustomerAsync(
            q,
            systemType,
            CustomerSearchResultLimit,
            cancellationToken);
        return orders.Select(OrderMapper.ToDto).ToList();
    }

    public async Task<List<OrderDto>> GetAllOrdersForExportAsync(CancellationToken cancellationToken = default)
    {
        var orders = await _orderRepository.GetAllForExportAsync(cancellationToken);
        return orders.Select(OrderMapper.ToDto).ToList();
    }

    public async Task<OrderDto> CreateOrderAsync(OrderCreateUpdateDto dto, CancellationToken cancellationToken = default)
    {
        CashDepositService.EnsureOrderCashDepositAmount(dto, existing: null);
        NormalizeAndValidateOrderPhones(dto);
        await ResolveInstitutionAsync(dto, cancellationToken);
        var accessoryOnly = IsAccessoryOnlyOrder(dto);
        if (!accessoryOnly)
        {
            ExtendMorningEndShiftForLateReturn(dto);
            ValidateFridayMorningReturnTime(dto);
        }

        ValidateLoanedEquipments(dto.LoanedEquipments);
        var equipmentIds = OrderMapper.NormalizeEquipmentDefinitionIds(dto.EquipmentDefinitionIds);
        var shifts = OrderMapper.NormalizeShifts(dto.Shifts);
        await _inventoryDefinitions.ValidateOrderInventorySerialsAsync(
            dto.LoanedEquipments,
            excludeOrderId: null,
            cancellationToken);
        var allowAccessoryOnly =
            (dto.LoanedEquipments ?? []).Any(le => le.Quantity > 0);
        await ValidateReservationRequestAsync(
            equipmentIds,
            shifts,
            excludeOrderId: null,
            allowDoubleBooking: dto.AllowDoubleBooking,
            priorEquipmentIds: null,
            validateBlockedDates: true,
            allowAccessoryOnlyLoan: allowAccessoryOnly,
            systemType: dto.SystemType,
            cancellationToken);

        var entity = OrderMapper.ToEntity(dto);
        await _orderRepository.AddAsync(entity, cancellationToken);
        await _inventoryDefinitions.SyncInventorySerialStatusForOrderAsync(
            new Dictionary<int, HashSet<string>>(),
            dto.LoanedEquipments,
            cancellationToken);
        await _orderRepository.SaveChangesAsync(cancellationToken);
        await _cashDeposits.SyncForOrderAsync(entity, cancellationToken);
        await _cashDeposits.ApplyOrderDepositReturnedAsync(entity, dto.DepositReturned, cancellationToken);
        await _customerService.SyncFromOrderAsync(dto, cancellationToken);

        return OrderMapper.ToDto(entity);
    }

    public Task<OrderDto> UpdateOrderAsync(
        int id,
        OrderCreateUpdateDto dto,
        CancellationToken cancellationToken = default) =>
        UpdateOrderAsync(id, dto, cancellationToken, attempt: 1);

    private async Task<OrderDto> UpdateOrderAsync(
        int id,
        OrderCreateUpdateDto dto,
        CancellationToken cancellationToken,
        int attempt)
    {
        var existing = await _orderRepository.GetByIdAsync(id, cancellationToken)
            ?? throw new NotFoundException("ההזמנה לא נמצאה");

        CashDepositService.EnsureOrderCashDepositAmount(dto, existing);
        NormalizeAndValidateOrderPhones(dto);
        await ResolveInstitutionAsync(dto, cancellationToken);
        var accessoryOnly = IsAccessoryOnlyOrder(dto);
        if (!accessoryOnly)
        {
            ExtendMorningEndShiftForLateReturn(dto);
            ValidateFridayMorningReturnTime(dto);
        }

        ValidateLoanedEquipments(dto.LoanedEquipments);
        var equipmentIds = OrderMapper.NormalizeEquipmentDefinitionIds(dto.EquipmentDefinitionIds);
        var shifts = OrderMapper.NormalizeShifts(dto.Shifts);
        MergeReturnedSerialStateFromExisting(existing, dto.LoanedEquipments);
        await _inventoryDefinitions.ValidateOrderInventorySerialsAsync(
            dto.LoanedEquipments,
            excludeOrderId: id,
            cancellationToken,
            knownSerialCodesOnExcludedOrder: CollectSerialCodesOnOrder(existing));
        var priorEquipmentIds = OrderMapper
            .NormalizeEquipmentDefinitionIds(existing.Equipments.Select(e => e.EquipmentDefinitionId))
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        var allowAccessoryOnly =
            (dto.LoanedEquipments ?? []).Any(le => le.Quantity > 0)
            || existing.LoanedEquipments.Any(le => le.Quantity > 0);
        await ValidateReservationRequestAsync(
            equipmentIds,
            shifts,
            excludeOrderId: id,
            allowDoubleBooking: dto.AllowDoubleBooking,
            priorEquipmentIds,
            validateBlockedDates: false,
            allowAccessoryOnlyLoan: allowAccessoryOnly,
            systemType: dto.SystemType,
            cancellationToken);

        var priorAssignedSerials = ExtractAssignedSerialCodesByDefinitionId(existing);

        OrderMapper.ApplyTo(dto, existing);
        existing.SystemType = dto.SystemType;

        OrderMapper.SyncEquipments(existing, equipmentIds);
        OrderMapper.SyncShifts(existing, shifts);

        var priorReturns = existing.LoanedEquipments
            .ToDictionary(le => le.Id, le => le.ReturnedQuantity);
        // Preserve IsReturnProcessed — only RecordReturn / MarkUnreturned / undo paths own it.
        // Recalculating from "no outstanding lines" falsely marks empty-accessory auto-saves as returned.
        SyncLoanedEquipments(existing, dto.LoanedEquipments, priorReturns);

        try
        {
            // Serial sync may SaveChanges on the shared DbContext and therefore also flush order
            // child-row mutations — catch concurrency from either save and retry with a fresh load.
            await _inventoryDefinitions.SyncInventorySerialStatusForOrderAsync(
                priorAssignedSerials,
                dto.LoanedEquipments,
                cancellationToken);
            await _orderRepository.SaveChangesAsync(cancellationToken);
        }
        catch (DbUpdateConcurrencyException) when (attempt < MaxOrderUpdateAttempts)
        {
            // Overlapping auto-saves / child-row DELETEs — reload and re-apply the client payload.
            _orderRepository.ClearChangeTracker();
            return await UpdateOrderAsync(id, dto, cancellationToken, attempt + 1);
        }

        await _cashDeposits.SyncForOrderAsync(existing, cancellationToken);
        await _cashDeposits.ApplyOrderDepositReturnedAsync(existing, dto.DepositReturned, cancellationToken);
        await _customerService.SyncFromOrderAsync(dto, cancellationToken);
        return OrderMapper.ToDto(existing);
    }

    public async Task DeleteOrderAsync(int id, CancellationToken cancellationToken = default)
    {
        var existing = await _orderRepository.GetByIdAsync(id, cancellationToken)
            ?? throw new NotFoundException("ההזמנה לא נמצאה");

        await _inventoryDefinitions.ReleaseAllOrderInventorySerialsAsync(id, cancellationToken);
        // Soft-delete keeps the row for cash-deposit FKs; deposit Open/Returned is unchanged.
        _orderRepository.SoftDelete(existing);
        await _orderRepository.SaveChangesAsync(cancellationToken);
    }

    public async Task<bool> IsSlotTakenAsync(
        string equipmentType,
        DateOnly orderDate,
        TimeSlot timeSlot,
        int? excludeOrderId,
        CancellationToken cancellationToken = default)
    {
        if (!await _equipmentDefinitions.ExistsAsync(equipmentType, cancellationToken))
        {
            return false;
        }

        return await _orderRepository.ExistsForSlotAsync(
            equipmentType.Trim(), orderDate, timeSlot, excludeOrderId, cancellationToken);
    }

    public async Task<InstitutionConflictDto> CheckInstitutionConflictAsync(
        string? institutionName,
        int? institutionId,
        DateOnly orderDate,
        int? excludeOrderId,
        CancellationToken cancellationToken = default)
    {
        if (!institutionId.HasValue && string.IsNullOrWhiteSpace(institutionName))
        {
            return new InstitutionConflictDto { HasConflict = false };
        }

        string? defaultNote = null;
        if (institutionId.HasValue)
        {
            var institution = await _institutions.GetByIdAsync(institutionId.Value, cancellationToken);
            if (institution is null)
            {
                return new InstitutionConflictDto { HasConflict = false };
            }

            institutionName = institution.Name;
            defaultNote = string.IsNullOrWhiteSpace(institution.DefaultNote)
                ? null
                : institution.DefaultNote.Trim();
        }

        var conflict = await _orderRepository.FindInstitutionConflictAsync(
            institutionName,
            institutionId,
            orderDate,
            excludeOrderId,
            cancellationToken);

        if (conflict is null)
        {
            return new InstitutionConflictDto { HasConflict = false };
        }

        if (defaultNote is null)
        {
            defaultNote = string.IsNullOrWhiteSpace(conflict.Institution?.DefaultNote)
                ? (string.IsNullOrWhiteSpace(conflict.Notes) ? null : conflict.Notes.Trim())
                : conflict.Institution!.DefaultNote!.Trim();
        }

        return new InstitutionConflictDto
        {
            HasConflict = true,
            ConflictingOrderId = conflict.Id,
            ConflictingCustomerName = string.IsNullOrWhiteSpace(conflict.CustomerName)
                ? null
                : conflict.CustomerName.Trim(),
            InstitutionNote = defaultNote,
            ConflictDate = orderDate
        };
    }

    private async Task ResolveInstitutionAsync(OrderCreateUpdateDto dto, CancellationToken cancellationToken)
    {
        var systemType = dto.SystemType;

        if (dto.InstitutionId is int institutionId)
        {
            var institution = await _institutions.GetByIdAsync(institutionId, cancellationToken)
                ?? throw new ValidationException("המוסד שנבחר לא נמצא");
            await _institutions.EnsureSystemLinkAsync(institution.Id, systemType, cancellationToken);
            await _institutions.SaveChangesAsync(cancellationToken);
            dto.InstitutionId = institution.Id;
            dto.InstitutionName = institution.Name;
            return;
        }

        if (!string.IsNullOrWhiteSpace(dto.InstitutionName))
        {
            var name = dto.InstitutionName.Trim();
            var match = await _institutions.FindByNameAsync(name, systemType, cancellationToken)
                ?? await _institutions.FindByNameAsync(name, systemType: null, cancellationToken);
            if (match is not null)
            {
                await _institutions.EnsureSystemLinkAsync(match.Id, systemType, cancellationToken);
                await _institutions.SaveChangesAsync(cancellationToken);
                dto.InstitutionId = match.Id;
                dto.InstitutionName = match.Name;
                return;
            }

            // Auto-persist new institution names so they appear in future typeaheads.
            var created = new Institution { Name = name };
            try
            {
                await _institutions.AddAsync(created, cancellationToken);
                await _institutions.SaveChangesAsync(cancellationToken);
                await _institutions.EnsureSystemLinkAsync(created.Id, systemType, cancellationToken);
                await _institutions.SaveChangesAsync(cancellationToken);
                dto.InstitutionId = created.Id;
                dto.InstitutionName = created.Name;
            }
            catch (DbUpdateException)
            {
                // Concurrent create of the same name — link to the row that won.
                var raced = await _institutions.FindByNameAsync(name, systemType: null, cancellationToken)
                    ?? throw new ValidationException("לא ניתן לשמור את שם המוסד");
                await _institutions.EnsureSystemLinkAsync(raced.Id, systemType, cancellationToken);
                await _institutions.SaveChangesAsync(cancellationToken);
                dto.InstitutionId = raced.Id;
                dto.InstitutionName = raced.Name;
            }
            return;
        }

        dto.InstitutionId = null;
        dto.InstitutionName = null;
    }

    public async Task<List<OrderDto>> GetCancelledOrdersAsync(CancellationToken cancellationToken = default)
    {
        var orders = await _orderRepository.GetCancelledOrdersAsync(cancellationToken);
        return orders.Select(OrderMapper.ToDto).ToList();
    }

    public async Task<List<OrderDto>> GetUnpaidOrdersAsync(CancellationToken cancellationToken = default)
    {
        var orders = await _orderRepository.GetUnpaidOrdersAsync(cancellationToken);
        return orders.Select(OrderMapper.ToDto).ToList();
    }

    public async Task<List<OrderDto>> GetQuickLoansAsync(
        SystemType? systemType = null,
        bool requireOutstandingAssignedCode = false,
        CancellationToken cancellationToken = default)
    {
        var orders = await _orderRepository.GetQuickLoansAsync(
            systemType,
            cancellationToken,
            requireOutstandingAssignedCode);
        foreach (var order in orders)
        {
            NormalizeQuickLoanReadModelForReturnState(order);
        }
        return orders.Select(OrderMapper.ToDto).ToList();
    }

    public Task<List<ActiveOneTimeAccessoryLoanDto>> GetActiveOneTimeAccessoryLoansAsync(
        CancellationToken cancellationToken = default)
    {
        return _orderRepository.GetActiveOneTimeAccessoryLoansAsync(cancellationToken);
    }

    public async Task<OrderDto> CancelOrderAsync(int id, CancellationToken cancellationToken = default)
    {
        var existing = await _orderRepository.GetByIdAsync(id, cancellationToken)
            ?? throw new NotFoundException("ההזמנה לא נמצאה");

        if (existing.IsCancelled)
        {
            throw new ValidationException("ההזמנה כבר בוטלה");
        }

        // Cancellation does not mark or remove the cash deposit — it stays Open until returned explicitly.
        existing.IsCancelled = true;
        await _inventoryDefinitions.ReleaseAllOrderInventorySerialsAsync(id, cancellationToken);
        await _orderRepository.SaveChangesAsync(cancellationToken);
        return OrderMapper.ToDto(existing);
    }

    public async Task<OrderDto> CreateManualCancelledOrderAsync(
        CreateManualCancelledOrderDto dto,
        CancellationToken cancellationToken = default)
    {
        if (!IsraeliPhoneValidator.TryNormalizeRequired(dto.Phone, out var phone))
        {
            throw new ValidationException(IsraeliPhoneValidator.InvalidPhoneMessage);
        }

        var equipmentIds = OrderMapper.NormalizeEquipmentDefinitionIds(dto.EquipmentDefinitionIds);
        if (equipmentIds.Count == 0)
        {
            throw new ValidationException("יש לבחור לפחות ציוד אחד");
        }

        foreach (var equipmentId in equipmentIds)
        {
            if (!await _equipmentDefinitions.ExistsAsync(equipmentId, cancellationToken))
            {
                throw new ValidationException($"ציוד '{equipmentId}' לא נמצא");
            }
        }

        if (dto.EndDate < dto.StartDate)
        {
            throw new ValidationException("תאריך הסיום חייב להיות אחרי או שווה לתאריך ההתחלה");
        }

        var shifts = GenerateContinuousShifts(
            dto.StartDate,
            TimeSlot.Morning,
            dto.EndDate,
            dto.EndDate == dto.StartDate ? TimeSlot.Morning : TimeSlot.Evening);

        var entity = new Order
        {
            CustomerName = TrimOrNull(dto.CustomerName),
            Phone = phone,
            Address = TrimOrNull(dto.Address),
            PaymentAmount = dto.TotalAmount,
            DepositOnName = TrimOrNull(dto.Deposit),
            Notes = TrimOrNull(dto.Notes),
            IsUnpaid = false,
            IsCancelled = true,
            ReturnTimeType = ReturnTimeType.LateNight,
            SystemType = dto.SystemType,
            Equipments = equipmentIds.Select(OrderMapper.ToEntity).ToList(),
            Shifts = shifts.Select(OrderMapper.ToEntity).ToList()
        };

        await _orderRepository.AddAsync(entity, cancellationToken);
        await _orderRepository.SaveChangesAsync(cancellationToken);

        var syncDto = new OrderCreateUpdateDto
        {
            CustomerName = entity.CustomerName,
            Phone = entity.Phone,
            Address = entity.Address,
            EquipmentDefinitionIds = equipmentIds.ToList(),
            Shifts = shifts,
            PaymentAmount = entity.PaymentAmount,
            IsUnpaid = false,
            SystemType = entity.SystemType
        };
        await _customerService.SyncFromOrderAsync(syncDto, cancellationToken);

        return OrderMapper.ToDto(entity);
    }

    public async Task<OrderDto> UpdateManualCancelledOrderAsync(
        int id,
        CreateManualCancelledOrderDto dto,
        CancellationToken cancellationToken = default)
    {
        var existing = await _orderRepository.GetByIdAsync(id, cancellationToken)
            ?? throw new NotFoundException("ההזמנה לא נמצאה");

        if (!existing.IsCancelled)
        {
            throw new ValidationException("ניתן לערוך רק הזמנות מבוטלות");
        }

        if (!IsraeliPhoneValidator.TryNormalizeRequired(dto.Phone, out var phone))
        {
            throw new ValidationException(IsraeliPhoneValidator.InvalidPhoneMessage);
        }

        var equipmentIds = OrderMapper.NormalizeEquipmentDefinitionIds(dto.EquipmentDefinitionIds);
        if (equipmentIds.Count == 0)
        {
            throw new ValidationException("יש לבחור לפחות ציוד אחד");
        }

        foreach (var equipmentId in equipmentIds)
        {
            if (!await _equipmentDefinitions.ExistsAsync(equipmentId, cancellationToken))
            {
                throw new ValidationException($"ציוד '{equipmentId}' לא נמצא");
            }
        }

        if (dto.EndDate < dto.StartDate)
        {
            throw new ValidationException("תאריך הסיום חייב להיות אחרי או שווה לתאריך ההתחלה");
        }

        var shifts = GenerateContinuousShifts(
            dto.StartDate,
            TimeSlot.Morning,
            dto.EndDate,
            dto.EndDate == dto.StartDate ? TimeSlot.Morning : TimeSlot.Evening);

        existing.CustomerName = TrimOrNull(dto.CustomerName);
        existing.Phone = phone;
        existing.Address = TrimOrNull(dto.Address);
        existing.PaymentAmount = dto.TotalAmount;
        existing.DepositOnName = TrimOrNull(dto.Deposit);
        existing.Notes = TrimOrNull(dto.Notes);
        existing.IsUnpaid = false;
        existing.IsCancelled = true;
        existing.SystemType = dto.SystemType;

        OrderMapper.SyncEquipments(existing, equipmentIds);
        OrderMapper.SyncShifts(existing, shifts);

        await _orderRepository.SaveChangesAsync(cancellationToken);

        var syncDto = new OrderCreateUpdateDto
        {
            CustomerName = existing.CustomerName,
            Phone = existing.Phone,
            Address = existing.Address,
            EquipmentDefinitionIds = equipmentIds.ToList(),
            Shifts = shifts,
            PaymentAmount = existing.PaymentAmount,
            IsUnpaid = false,
            SystemType = existing.SystemType
        };
        await _customerService.SyncFromOrderAsync(syncDto, cancellationToken);

        return OrderMapper.ToDto(existing);
    }

    public async Task<OrderDto> MarkOrderAsPaidAsync(int id, CancellationToken cancellationToken = default)
    {
        var existing = await _orderRepository.GetByIdAsync(id, cancellationToken)
            ?? throw new NotFoundException("ההזמנה לא נמצאה");

        existing.IsUnpaid = false;
        existing.IsPaid = true;
        await _orderRepository.SaveChangesAsync(cancellationToken);
        return OrderMapper.ToDto(existing);
    }

    public async Task<OrderDto> UpdateUrgentBoardNoteAsync(
        int id,
        string? urgentBoardNote,
        CancellationToken cancellationToken = default)
    {
        var existing = await _orderRepository.GetByIdAsync(id, cancellationToken)
            ?? throw new NotFoundException("ההזמנה לא נמצאה");

        var trimmed = urgentBoardNote?.Trim();
        existing.UrgentBoardNote = string.IsNullOrEmpty(trimmed) ? null : trimmed;
        await _orderRepository.SaveChangesAsync(cancellationToken);
        return OrderMapper.ToDto(existing);
    }

    public async Task<OrderDto> RecordReturnAsync(
        int id,
        OrderReturnRequestDto request,
        CancellationToken cancellationToken = default)
    {
        var items = request.Items ?? [];
        if (items.Count == 0)
        {
            throw new ValidationException("יש לספק לפחות פריט אחד להחזרה");
        }

        var existing = await _orderRepository.GetByIdAsync(id, cancellationToken)
            ?? throw new NotFoundException("ההזמנה לא נמצאה");

        if (existing.IsCancelled)
        {
            throw new ValidationException("לא ניתן לרשום החזרה להזמנה מבוטלת");
        }

        var byLineId = existing.LoanedEquipments.ToDictionary(le => le.Id);
        var returnedInventorySerials = new List<(int InventoryDefinitionId, string SerialCode)>();
        var stamp = DateTime.UtcNow;

        foreach (var item in items)
        {
            if (!byLineId.TryGetValue(item.LoanedEquipmentId, out var line))
            {
                throw new ValidationException("פריט מושאל לא נמצא בהזמנה");
            }

            var label = OrderMapper.GetLoanedEquipmentDisplayName(line);
            var assignedCodes = GetAssignedSerialCodes(line);

            if (assignedCodes.Count > 0)
            {
                var returnedCodes = NormalizeReturnedSerialCodes(item.ReturnedSerialCodes, assignedCodes);
                if (returnedCodes.Count != item.QuantityReturned)
                {
                    throw new ValidationException(
                        $"כמות הקודים שהוחזרו עבור {label} חייבת להתאים לכמות שהוחזרה");
                }

                var previouslyReturned = GetReturnedSerialCodes(line);

                // Partial returns are additive: newly returned codes merge with codes already marked returned.
                // This keeps sibling codes (e.g. 12) active when only code 13 is returned in this request.
                var mergedReturned = previouslyReturned
                    .Concat(returnedCodes)
                    .Distinct(StringComparer.OrdinalIgnoreCase)
                    .ToList();

                // Cap against actual issued codes, not the original ordered quantity.
                if (mergedReturned.Count > assignedCodes.Count)
                {
                    throw new ValidationException(
                        $"כמות ההחזרה עבור {label} חייבת להיות בין 0 ל-{assignedCodes.Count}");
                }

                ApplyReturnedSerialCodes(line, assignedCodes, mergedReturned, stamp);
                line.ReturnedQuantity = mergedReturned.Count;
                if (line.InventoryDefinitionId is int definitionId and > 0)
                {
                    foreach (var code in returnedCodes)
                    {
                        if (!previouslyReturned.Contains(code))
                        {
                            returnedInventorySerials.Add((definitionId, code));
                        }
                    }
                }

                continue;
            }

            if (item.QuantityReturned < 0 || item.QuantityReturned > line.Quantity)
            {
                throw new ValidationException(
                    $"כמות ההחזרה עבור {label} חייבת להיות בין 0 ל-{line.Quantity}");
            }

            var previousReturnedQty = line.ReturnedQuantity;
            line.ReturnedQuantity = item.QuantityReturned;
            line.ReturnInspectedAt = stamp;
            if (item.QuantityReturned > previousReturnedQty)
            {
                line.ReturnedAt = stamp;
            }
            else if (item.QuantityReturned <= 0)
            {
                line.ReturnedAt = null;
            }
        }

        // A return check-in was explicitly registered — never derive this from empty/outstanding lines.
        existing.IsReturnProcessed = true;
        await _inventoryDefinitions.ReleaseReturnedInventorySerialsAsync(returnedInventorySerials, cancellationToken);
        await _orderRepository.SaveChangesAsync(cancellationToken);
        return OrderMapper.ToDto(existing);
    }

    public async Task<OrderDto> MarkUnreturnedAsync(
        int id,
        MarkUnreturnedRequestDto request,
        CancellationToken cancellationToken = default)
    {
        var items = request.Items ?? [];
        if (items.Count == 0)
        {
            throw new ValidationException("יש לבחור לפחות פריט אחד שלא חזר");
        }

        var existing = await _orderRepository.GetByIdAsync(id, cancellationToken)
            ?? throw new NotFoundException("ההזמנה לא נמצאה");

        if (existing.IsCancelled)
        {
            throw new ValidationException("לא ניתן לסמן פריטים שלא חזרו בהזמנה מבוטלת");
        }

        var byLineId = existing.LoanedEquipments.ToDictionary(le => le.Id);
        var returnItems = new List<OrderReturnItemDto>();

        foreach (var item in items)
        {
            if (!byLineId.TryGetValue(item.LoanedEquipmentId, out var line))
            {
                throw new ValidationException("פריט מושאל לא נמצא בהזמנה");
            }

            var label = OrderMapper.GetLoanedEquipmentDisplayName(line);
            var assignedCodes = GetAssignedSerialCodes(line);
            var issuedQuantity = GetIssuedQuantity(line);
            if (item.MissingQuantity < 1 || item.MissingQuantity > issuedQuantity)
            {
                throw new ValidationException(
                    $"כמות שלא חזרה עבור {label} חייבת להיות בין 1 ל-{issuedQuantity}");
            }

            if (assignedCodes.Count > 0)
            {
                var missingCodes = NormalizeReturnedSerialCodes(item.MissingSerialCodes, assignedCodes);
                if (missingCodes.Count == 0)
                {
                    // No explicit codes — take the last N assigned codes as missing.
                    missingCodes = assignedCodes
                        .OrderBy(c => c, NumericStringComparer.Instance)
                        .TakeLast(item.MissingQuantity)
                        .ToList();
                }

                if (missingCodes.Count != item.MissingQuantity)
                {
                    throw new ValidationException(
                        $"יש לבחור {item.MissingQuantity} קודי פריט שלא חזרו עבור {label}");
                }

                var missingSet = missingCodes.ToHashSet(StringComparer.OrdinalIgnoreCase);
                var returnedCodes = assignedCodes
                    .Where(c => !missingSet.Contains(c))
                    .ToList();

                returnItems.Add(new OrderReturnItemDto
                {
                    LoanedEquipmentId = line.Id,
                    QuantityReturned = returnedCodes.Count,
                    ReturnedSerialCodes = returnedCodes
                });
                continue;
            }

            returnItems.Add(new OrderReturnItemDto
            {
                LoanedEquipmentId = line.Id,
                QuantityReturned = issuedQuantity - item.MissingQuantity
            });
        }

        // Include other lines that already have return state so we don't wipe them,
        // and seed full-return for untouched lines when first processing a return.
        var touchedIds = returnItems.Select(i => i.LoanedEquipmentId).ToHashSet();
        foreach (var line in existing.LoanedEquipments)
        {
            if (touchedIds.Contains(line.Id))
            {
                continue;
            }

            if (!AreAllLoanedEquipmentsReturnedForReturnState(existing.LoanedEquipments))
            {
                var assigned = GetAssignedSerialCodes(line);
                if (assigned.Count > 0)
                {
                    returnItems.Add(new OrderReturnItemDto
                    {
                        LoanedEquipmentId = line.Id,
                        QuantityReturned = assigned.Count,
                        ReturnedSerialCodes = assigned.ToList()
                    });
                }
                else
                {
                    returnItems.Add(new OrderReturnItemDto
                    {
                        LoanedEquipmentId = line.Id,
                        QuantityReturned = line.Quantity
                    });
                }
            }
            else
            {
                var assigned = GetAssignedSerialCodes(line);
                if (assigned.Count > 0)
                {
                    var alreadyReturned = GetReturnedSerialCodes(line).ToList();
                    returnItems.Add(new OrderReturnItemDto
                    {
                        LoanedEquipmentId = line.Id,
                        QuantityReturned = alreadyReturned.Count,
                        ReturnedSerialCodes = alreadyReturned
                    });
                }
                else
                {
                    returnItems.Add(new OrderReturnItemDto
                    {
                        LoanedEquipmentId = line.Id,
                        QuantityReturned = line.ReturnedQuantity
                    });
                }
            }
        }

        return await RecordReturnAsync(
            id,
            new OrderReturnRequestDto { Items = returnItems },
            cancellationToken);
    }

    public Task<List<UnreturnedItemDto>> GetUnreturnedItemsAsync(
        SystemType? systemType = null,
        CancellationToken cancellationToken = default)
    {
        return _orderRepository.GetUnreturnedItemsAsync(systemType, cancellationToken);
    }

    public Task<List<ReturnedAccessoryHistoryDto>> GetReturnedAccessoriesAsync(
        string? search = null,
        CancellationToken cancellationToken = default)
    {
        return _orderRepository.GetReturnedAccessoriesAsync(search, cancellationToken);
    }

    public async Task<OrderDto> UndoReturnAsync(
        int id,
        UndoOrderReturnRequestDto request,
        CancellationToken cancellationToken = default)
    {
        if (request.LoanedEquipmentId <= 0)
        {
            throw new ValidationException("יש לציין פריט מושאל לביטול החזרה");
        }

        var existing = await _orderRepository.GetByIdAsync(id, cancellationToken)
            ?? throw new NotFoundException("ההזמנה לא נמצאה");

        if (existing.IsCancelled)
        {
            throw new ValidationException("לא ניתן לבטל החזרה להזמנה מבוטלת");
        }

        var line = existing.LoanedEquipments.FirstOrDefault(le => le.Id == request.LoanedEquipmentId)
            ?? throw new NotFoundException("פריט מושאל לא נמצא בהזמנה");

        var label = OrderMapper.GetLoanedEquipmentDisplayName(line);
        var assignedCodes = GetAssignedSerialCodes(line);
        var serialCode = (request.SerialCode ?? string.Empty).Trim();
        var reloanInventory = new List<(int InventoryDefinitionId, string SerialCode)>();

        if (assignedCodes.Count > 0)
        {
            if (serialCode.Length == 0)
            {
                throw new ValidationException($"יש לציין קוד פריט לביטול החזרה עבור {label}");
            }

            if (!assignedCodes.Contains(serialCode))
            {
                throw new ValidationException($"הקוד \"{serialCode}\" אינו משויך לפריט {label}");
            }

            var note = line.Notes.FirstOrDefault(n =>
                string.Equals((n.Content ?? string.Empty).Trim(), serialCode, StringComparison.OrdinalIgnoreCase));
            if (note is null || !note.IsReturned)
            {
                throw new ValidationException($"הקוד \"{serialCode}\" אינו מסומן כהוחזר");
            }

            note.IsReturned = false;
            note.ReturnedAt = null;
            line.ReturnedQuantity = Math.Max(0, line.ReturnedQuantity - 1);

            if (line.InventoryDefinitionId is int definitionId and > 0)
            {
                reloanInventory.Add((definitionId, serialCode));
            }
        }
        else
        {
            if (line.ReturnedQuantity <= 0)
            {
                throw new ValidationException($"הפריט {label} אינו מסומן כהוחזר");
            }

            var undoQty = request.Quantity is > 0
                ? Math.Min(request.Quantity.Value, line.ReturnedQuantity)
                : line.ReturnedQuantity;
            line.ReturnedQuantity = Math.Max(0, line.ReturnedQuantity - undoQty);
            if (line.ReturnedQuantity <= 0)
            {
                line.ReturnedAt = null;
            }
        }

        existing.IsReturnProcessed = HasReturnRegistrationEvidence(existing);

        if (reloanInventory.Count > 0)
        {
            await _inventoryDefinitions.MarkInventorySerialsLoanedOutAsync(
                reloanInventory,
                excludeOrderId: id,
                cancellationToken);
        }

        await _orderRepository.SaveChangesAsync(cancellationToken);
        return OrderMapper.ToDto(existing);
    }

    public async Task DeleteReturnedAccessoryAsync(
        int id,
        DeleteReturnedAccessoryRequestDto request,
        CancellationToken cancellationToken = default)
    {
        if (request.LoanedEquipmentId <= 0)
        {
            throw new ValidationException("יש לציין פריט מושאל למחיקת רשומת החזרה");
        }

        var existing = await _orderRepository.GetByIdAsync(id, cancellationToken)
            ?? throw new NotFoundException("ההזמנה לא נמצאה");

        if (existing.IsCancelled)
        {
            throw new ValidationException("לא ניתן למחוק רשומת החזרה מהזמנה מבוטלת");
        }

        var line = existing.LoanedEquipments.FirstOrDefault(le => le.Id == request.LoanedEquipmentId)
            ?? throw new NotFoundException("פריט מושאל לא נמצא בהזמנה");

        var label = OrderMapper.GetLoanedEquipmentDisplayName(line);
        var assignedCodes = GetAssignedSerialCodes(line);
        var serialCode = (request.SerialCode ?? string.Empty).Trim();

        if (assignedCodes.Count > 0)
        {
            if (serialCode.Length == 0)
            {
                throw new ValidationException($"יש לציין קוד פריט למחיקת רשומת החזרה עבור {label}");
            }

            var note = line.Notes.FirstOrDefault(n =>
                string.Equals((n.Content ?? string.Empty).Trim(), serialCode, StringComparison.OrdinalIgnoreCase));
            if (note is null || !note.IsReturned)
            {
                throw new ValidationException($"הקוד \"{serialCode}\" אינו מסומן כהוחזר");
            }

            line.Notes.Remove(note);
            _orderRepository.RemoveLoanedEquipmentNote(note);
            line.Quantity = Math.Max(0, line.Quantity - 1);
            line.ReturnedQuantity = Math.Max(0, Math.Min(line.ReturnedQuantity - 1, line.Quantity));
            line.ExpectedNoteCount = Math.Max(0, line.ExpectedNoteCount - 1);

            // Re-pack ordinals so remaining notes stay contiguous.
            var ordinal = 0;
            foreach (var remaining in line.Notes.OrderBy(n => n.Ordinal))
            {
                remaining.Ordinal = ordinal++;
            }
        }
        else
        {
            if (line.ReturnedQuantity <= 0)
            {
                throw new ValidationException($"הפריט {label} אינו מסומן כהוחזר");
            }

            var deleteQty = request.Quantity is > 0
                ? Math.Min(request.Quantity.Value, line.ReturnedQuantity)
                : line.ReturnedQuantity;

            line.Quantity = Math.Max(0, line.Quantity - deleteQty);
            line.ReturnedQuantity = Math.Max(0, line.ReturnedQuantity - deleteQty);
            line.ExpectedNoteCount = Math.Max(0, Math.Min(line.ExpectedNoteCount, line.Quantity));
        }

        if (line.Quantity <= 0)
        {
            foreach (var leftover in line.Notes.ToList())
            {
                line.Notes.Remove(leftover);
                _orderRepository.RemoveLoanedEquipmentNote(leftover);
            }

            existing.LoanedEquipments.Remove(line);
            _orderRepository.RemoveLoanedEquipment(line);
        }

        var hasMainEquipment = existing.Equipments.Any();
        var hasRemainingAccessories = existing.LoanedEquipments.Any(IsLoanedEquipmentActiveForReturnState);

        if (!hasMainEquipment && !hasRemainingAccessories)
        {
            // Soft-delete so an open cash deposit on this order stays linked and Open.
            _orderRepository.SoftDelete(existing);
            await _orderRepository.SaveChangesAsync(cancellationToken);
            return;
        }

        existing.IsReturnProcessed = HasReturnRegistrationEvidence(existing);

        // Inventory stays InWarehouse — do not re-loan.
        await _orderRepository.SaveChangesAsync(cancellationToken);
    }

    public async Task<UnreturnedItemDto> CreateManualUnreturnedItemAsync(
        CreateManualUnreturnedItemDto dto,
        CancellationToken cancellationToken = default)
    {
        // One-time / free-text names stay off the permanent inventory catalog.
        // Only an explicit InventoryDefinitionId (catalog pick) links to managed stock.
        var created = await _orderRepository.CreateManualUnreturnedItemAsync(dto, cancellationToken);

        if (!string.IsNullOrWhiteSpace(dto.Phone))
        {
            await _customerService.SyncFromWaitlistAsync(
                dto.Phone,
                dto.CustomerName,
                dto.Address,
                SystemType.Sound,
                cancellationToken);
        }

        var code = (dto.ItemCode ?? string.Empty).Trim();
        if (code.Length > 0 && dto.InventoryDefinitionId is > 0)
        {
            await _inventoryDefinitions.MarkSerialMissingAsync(
                dto.InventoryDefinitionId.Value,
                code,
                cancellationToken);
        }

        return created;
    }

    public async Task ResolveManualUnreturnedItemAsync(int manualItemId, CancellationToken cancellationToken = default)
    {
        var entity = await _orderRepository.GetManualUnreturnedItemByIdAsync(manualItemId, cancellationToken)
            ?? throw new NotFoundException("הפריט לא נמצא");

        await _orderRepository.ResolveManualUnreturnedItemAsync(manualItemId, cancellationToken);

        var code = (entity.ItemCode ?? string.Empty).Trim();
        if (code.Length == 0)
        {
            return;
        }

        if (entity.InventoryDefinitionId is > 0)
        {
            await _inventoryDefinitions.RestoreSerialAsync(
                entity.InventoryDefinitionId.Value,
                code,
                cancellationToken);
        }
    }

    public async Task UndoResolvedManualUnreturnedItemAsync(
        int manualItemId,
        CancellationToken cancellationToken = default)
    {
        var entity = await _orderRepository.GetManualUnreturnedItemByIdAsync(manualItemId, cancellationToken)
            ?? throw new NotFoundException("הפריט לא נמצא");

        await _orderRepository.UndoResolvedManualUnreturnedItemAsync(manualItemId, cancellationToken);

        var code = (entity.ItemCode ?? string.Empty).Trim();
        if (code.Length == 0 || entity.InventoryDefinitionId is not > 0)
        {
            return;
        }

        await _inventoryDefinitions.MarkSerialMissingAsync(
            entity.InventoryDefinitionId.Value,
            code,
            cancellationToken);
    }

    public Task DeleteResolvedManualUnreturnedItemAsync(
        int manualItemId,
        CancellationToken cancellationToken = default)
    {
        return _orderRepository.DeleteResolvedManualUnreturnedItemAsync(manualItemId, cancellationToken);
    }

    public async Task DeleteManualUnreturnedItemAsync(
        int manualItemId,
        CancellationToken cancellationToken = default)
    {
        var entity = await _orderRepository.GetManualUnreturnedItemByIdAsync(manualItemId, cancellationToken)
            ?? throw new NotFoundException("הפריט לא נמצא");

        var code = (entity.ItemCode ?? string.Empty).Trim();
        if (code.Length > 0 && entity.InventoryDefinitionId is > 0 && !entity.IsResolved)
        {
            await _inventoryDefinitions.RestoreSerialAsync(
                entity.InventoryDefinitionId.Value,
                code,
                cancellationToken);
        }

        await _orderRepository.DeleteManualUnreturnedItemAsync(manualItemId, cancellationToken);
    }

    public async Task DeleteOrderUnreturnedItemAsync(
        int orderId,
        int loanedEquipmentId,
        CancellationToken cancellationToken = default)
    {
        if (orderId <= 0 || loanedEquipmentId <= 0)
        {
            throw new ValidationException("מזהה הזמנה או פריט לא תקין");
        }

        var existing = await _orderRepository.GetByIdAsync(orderId, cancellationToken)
            ?? throw new NotFoundException("ההזמנה לא נמצאה");

        if (existing.IsCancelled)
        {
            throw new ValidationException("לא ניתן למחוק פריט מהזמנה מבוטלת");
        }

        var line = existing.LoanedEquipments.FirstOrDefault(le => le.Id == loanedEquipmentId)
            ?? throw new NotFoundException("פריט מושאל לא נמצא בהזמנה");

        var label = OrderMapper.GetLoanedEquipmentDisplayName(line);
        var missingNotes = (line.Notes ?? [])
            .Where(n => !n.IsReturned && !string.IsNullOrWhiteSpace(n.Content))
            .ToList();
        var missingCodes = missingNotes
            .Select(n => (n.Content ?? string.Empty).Trim())
            .Where(c => c.Length > 0)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();

        if (missingNotes.Count > 0)
        {
            foreach (var note in missingNotes)
            {
                var code = (note.Content ?? string.Empty).Trim();
                if (code.Length > 0 && line.InventoryDefinitionId is > 0)
                {
                    await _inventoryDefinitions.RestoreSerialAsync(
                        line.InventoryDefinitionId.Value,
                        code,
                        cancellationToken);
                }

                line.Notes.Remove(note);
                _orderRepository.RemoveLoanedEquipmentNote(note);
                line.Quantity = Math.Max(0, line.Quantity - 1);
                line.ExpectedNoteCount = Math.Max(0, line.ExpectedNoteCount - 1);
            }

            var ordinal = 0;
            foreach (var remaining in line.Notes.OrderBy(n => n.Ordinal))
            {
                remaining.Ordinal = ordinal++;
            }

            NormalizeLoanedEquipmentReturnState(line);
        }
        else
        {
            var missingQty = Math.Max(0, line.Quantity - line.ReturnedQuantity);
            if (missingQty <= 0)
            {
                throw new ValidationException($"הפריט {label} אינו מופיע כפריט שלא חזר");
            }

            line.Quantity = Math.Max(0, line.Quantity - missingQty);
            line.ReturnedQuantity = Math.Min(line.ReturnedQuantity, line.Quantity);
            line.ExpectedNoteCount = Math.Max(0, Math.Min(line.ExpectedNoteCount, line.Quantity));
        }

        if (line.Quantity <= 0)
        {
            foreach (var leftover in line.Notes.ToList())
            {
                line.Notes.Remove(leftover);
                _orderRepository.RemoveLoanedEquipmentNote(leftover);
            }

            existing.LoanedEquipments.Remove(line);
            _orderRepository.RemoveLoanedEquipment(line);
        }

        await DeleteMatchingManualUnreturnedForOrderLineAsync(
            orderId,
            line.InventoryDefinitionId,
            label,
            missingCodes,
            cancellationToken);

        var hasMainEquipment = existing.Equipments.Any();
        var hasRemainingAccessories = existing.LoanedEquipments.Any(IsLoanedEquipmentActiveForReturnState);

        if (!hasMainEquipment && !hasRemainingAccessories && existing.LoanedEquipments.Count == 0)
        {
            // Soft-delete so an open cash deposit on this order stays linked and Open.
            _orderRepository.SoftDelete(existing);
            await _orderRepository.SaveChangesAsync(cancellationToken);
            return;
        }

        existing.IsReturnProcessed = HasReturnRegistrationEvidence(existing);
        await _orderRepository.SaveChangesAsync(cancellationToken);
    }

    private async Task DeleteMatchingManualUnreturnedForOrderLineAsync(
        int orderId,
        int? inventoryDefinitionId,
        string itemName,
        IReadOnlyCollection<string> missingCodes,
        CancellationToken cancellationToken)
    {
        var manuals = await _orderRepository.GetUnresolvedManualUnreturnedByOrderIdAsync(
            orderId,
            cancellationToken);
        if (manuals.Count == 0)
        {
            return;
        }

        var name = (itemName ?? string.Empty).Trim();
        var codeSet = missingCodes.Count > 0
            ? new HashSet<string>(missingCodes, StringComparer.OrdinalIgnoreCase)
            : null;

        foreach (var manual in manuals)
        {
            var manualCode = (manual.ItemCode ?? string.Empty).Trim();
            var manualName = (manual.ItemName ?? string.Empty).Trim();
            var definitionMatch =
                inventoryDefinitionId is > 0
                && manual.InventoryDefinitionId == inventoryDefinitionId;
            var nameMatch =
                name.Length > 0
                && manualName.Length > 0
                && string.Equals(name, manualName, StringComparison.OrdinalIgnoreCase);
            var codeMatch =
                codeSet is not null
                && manualCode.Length > 0
                && codeSet.Contains(manualCode);

            if (!definitionMatch && !nameMatch && !codeMatch)
            {
                continue;
            }

            await DeleteManualUnreturnedItemAsync(manual.Id, cancellationToken);
        }
    }

    private static Dictionary<int, HashSet<string>> ExtractAssignedSerialCodesByDefinitionId(Order order)
    {
        var result = new Dictionary<int, HashSet<string>>();
        foreach (var line in order.LoanedEquipments)
        {
            if (line.InventoryDefinitionId is not int definitionId || definitionId <= 0)
            {
                continue;
            }

            if (!result.TryGetValue(definitionId, out var codes))
            {
                codes = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                result[definitionId] = codes;
            }

            foreach (var note in line.Notes)
            {
                if (note.IsReturned)
                {
                    continue;
                }

                var code = (note.Content ?? string.Empty).Trim();
                if (code.Length > 0)
                {
                    codes.Add(code);
                }
            }
        }

        return result;
    }

    /// <summary>
    /// All serial codes currently on the order (returned and unreturned), regardless of catalog id.
    /// Used so update validation never blocks the order's own codes as "occupied".
    /// </summary>
    private static HashSet<string> CollectSerialCodesOnOrder(Order order)
    {
        var codes = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var line in order.LoanedEquipments)
        {
            foreach (var note in line.Notes ?? [])
            {
                var code = (note.Content ?? string.Empty).Trim();
                if (code.Length > 0)
                {
                    codes.Add(code);
                }
            }
        }

        return codes;
    }

    private static void MergeReturnedSerialStateFromExisting(
        Order existing,
        ICollection<OrderLoanedEquipmentDto> incomingItems)
    {
        var existingLinesById = existing.LoanedEquipments
            .Where(le => le.Id > 0)
            .ToDictionary(le => le.Id);
        var existingLinesByType = existing.LoanedEquipments
            .Where(le => !le.IsCustomItem && le.LoanedEquipmentType is not null)
            .GroupBy(le => le.LoanedEquipmentType!.Value)
            .ToDictionary(g => g.Key, g => g.First());

        foreach (var item in incomingItems)
        {
            OrderLoanedEquipment? existingLine = null;
            if (item.Id > 0)
            {
                existingLinesById.TryGetValue(item.Id, out existingLine);
            }

            // Prefer line-id match for all line kinds (catalog, custom, definition-only).
            // Fall back to typed catalog matching only when the incoming DTO has no id.
            if (existingLine is null
                && item.Id <= 0
                && !item.IsCustomItem
                && item.LoanedEquipmentType is LoanedEquipmentType type)
            {
                existingLine = existingLinesByType.GetValueOrDefault(type);
            }

            if (existingLine is null)
            {
                continue;
            }

            var returnedOnLine = existingLine.Notes
                .Where(n => n.IsReturned)
                .Select(n => (n.Content ?? string.Empty).Trim())
                .Where(c => c.Length > 0)
                .ToHashSet(StringComparer.OrdinalIgnoreCase);

            if (returnedOnLine.Count == 0)
            {
                continue;
            }

            item.Notes ??= [];
            var notesList = item.Notes.ToList();
            var notesByCode = notesList
                .Select(n => ((n.Content ?? string.Empty).Trim(), n))
                .Where(pair => pair.Item1.Length > 0)
                .GroupBy(pair => pair.Item1, StringComparer.OrdinalIgnoreCase)
                .ToDictionary(g => g.Key, g => g.First().n, StringComparer.OrdinalIgnoreCase);

            foreach (var code in returnedOnLine)
            {
                var priorStamp = existingLine.Notes
                    .FirstOrDefault(n =>
                        string.Equals(
                            (n.Content ?? string.Empty).Trim(),
                            code,
                            StringComparison.OrdinalIgnoreCase))
                    ?.ReturnedAt;

                if (notesByCode.TryGetValue(code, out var note))
                {
                    note.IsReturned = true;
                    note.Content = code;
                    note.ReturnedAt ??= priorStamp;
                    continue;
                }

                var ordinal = notesList.Count == 0 ? 0 : notesList.Max(n => n.Ordinal) + 1;
                var restored = new LoanedEquipmentNoteDto
                {
                    Ordinal = ordinal,
                    Content = code,
                    IsReturned = true,
                    ReturnedAt = priorStamp
                };
                notesList.Add(restored);
                notesByCode[code] = restored;
            }

            item.Notes = notesList;
            var distinctCodes = notesList
                .Select(n => (n.Content ?? string.Empty).Trim())
                .Where(c => c.Length > 0)
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .Count();
            item.Quantity = Math.Max(item.Quantity, distinctCodes);
            item.ExpectedNoteCount = Math.Max(item.ExpectedNoteCount, item.Quantity);
        }
    }

    private static Dictionary<LoanedEquipmentType, HashSet<string>> ExtractReturnedSerialCodesByType(Order order)
    {
        var result = new Dictionary<LoanedEquipmentType, HashSet<string>>();
        foreach (var line in order.LoanedEquipments)
        {
            if (line.IsCustomItem || line.LoanedEquipmentType is not LoanedEquipmentType type)
            {
                continue;
            }

            if (!result.TryGetValue(type, out var codes))
            {
                codes = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                result[type] = codes;
            }

            foreach (var note in line.Notes)
            {
                if (!note.IsReturned)
                {
                    continue;
                }

                var code = (note.Content ?? string.Empty).Trim();
                if (code.Length > 0)
                {
                    codes.Add(code);
                }
            }
        }

        return result;
    }

    private static HashSet<string> GetReturnedSerialCodes(OrderLoanedEquipment line)
    {
        return (line.Notes ?? [])
            .Where(n => n.IsReturned)
            .Select(n => (n.Content ?? string.Empty).Trim())
            .Where(c => c.Length > 0)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
    }

    private static HashSet<string> GetAssignedSerialCodes(OrderLoanedEquipment line)
    {
        return (line.Notes ?? [])
            .Select(n => (n.Content ?? string.Empty).Trim())
            .Where(AssignedEquipmentCode.IsAssigned)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
    }

    private static List<string> NormalizeReturnedSerialCodes(
        IEnumerable<string>? rawCodes,
        HashSet<string> assignedCodes)
    {
        var result = new List<string>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var raw in rawCodes ?? [])
        {
            var code = (raw ?? string.Empty).Trim();
            if (code.Length == 0 || !assignedCodes.Contains(code) || !seen.Add(code))
            {
                continue;
            }

            result.Add(code);
        }

        return result;
    }

    private static void ApplyReturnedSerialCodes(
        OrderLoanedEquipment line,
        HashSet<string> assignedCodes,
        IReadOnlyCollection<string> returnedCodes,
        DateTime stamp)
    {
        var returned = returnedCodes.ToHashSet(StringComparer.OrdinalIgnoreCase);
        foreach (var note in line.Notes)
        {
            var code = (note.Content ?? string.Empty).Trim();
            var isAssigned = code.Length > 0 && assignedCodes.Contains(code);
            if (isAssigned)
            {
                // Mark every assigned code present at registration time — returned or still out.
                note.ReturnInspectedAt = stamp;
            }

            var shouldBeReturned = isAssigned && returned.Contains(code);
            if (shouldBeReturned)
            {
                if (!note.IsReturned || note.ReturnedAt == null)
                {
                    note.ReturnedAt = stamp;
                }

                note.IsReturned = true;
            }
            else
            {
                note.IsReturned = false;
                note.ReturnedAt = null;
            }
        }
    }

    internal static bool AreAllLoanedEquipmentsReturnedForReturnState(IEnumerable<OrderLoanedEquipment> lines) =>
        !lines.Any(IsLoanedEquipmentActiveForReturnState);

    /// <summary>
    /// True when a return check-in left durable evidence on the order
    /// (inspected notes/lines, returned quantities, or returned serials).
    /// </summary>
    internal static bool HasReturnRegistrationEvidence(Order order) =>
        order.LoanedEquipments.Any(line =>
            line.ReturnInspectedAt != null
            || line.ReturnedQuantity > 0
            || (line.Notes ?? []).Any(n => n.IsReturned || n.ReturnInspectedAt != null));

    internal static void NormalizeQuickLoanReadModelForReturnState(Order order)
    {
        foreach (var line in order.LoanedEquipments)
        {
            NormalizeLoanedEquipmentReturnState(line);
        }

        // Keep "return was registered" semantics; do not equate with "nothing outstanding".
        order.IsReturnProcessed = HasReturnRegistrationEvidence(order);
    }

    internal static void NormalizeLoanedEquipmentReturnState(OrderLoanedEquipment line)
    {
        if (line.Quantity <= 0)
        {
            line.ReturnedQuantity = 0;
            return;
        }

        var noteBackedStates = (line.Notes ?? [])
            .Where(n => !string.IsNullOrWhiteSpace(n.Content))
            .ToList();

        if (noteBackedStates.Count == 0)
        {
            line.ReturnedQuantity = Math.Clamp(line.ReturnedQuantity, 0, line.Quantity);
            return;
        }

        // Returned qty tracks issued (assigned) codes — do not inflate to ordered quantity.
        line.ReturnedQuantity = noteBackedStates.Count(n => n.IsReturned);
    }

    /// <summary>
    /// Actual units taken/issued. Serialized lines use assigned serial codes;
    /// quantity-only lines use <see cref="OrderLoanedEquipment.Quantity"/> (ordered = issued).
    /// </summary>
    internal static int GetIssuedQuantity(OrderLoanedEquipment line)
    {
        var assignedCount = (line.Notes ?? [])
            .Count(n => !string.IsNullOrWhiteSpace(n.Content));
        return assignedCount > 0 ? assignedCount : Math.Max(line.Quantity, 0);
    }

    internal static bool IsLoanedEquipmentActiveForReturnState(OrderLoanedEquipment line)
    {
        if (line.Quantity <= 0)
        {
            return false;
        }

        var assignedNotes = (line.Notes ?? [])
            .Where(n => !string.IsNullOrWhiteSpace(n.Content))
            .ToList();

        // Serialized: outstanding = any assigned code not yet returned.
        // Ordered qty without codes must not keep the line active as "missing".
        if (assignedNotes.Count > 0)
        {
            return assignedNotes.Any(n => !n.IsReturned);
        }

        return line.ReturnedQuantity < line.Quantity;
    }

    private static void ValidateLoanedEquipments(IReadOnlyCollection<OrderLoanedEquipmentDto> items)
    {
        foreach (var item in items)
        {
            if (item.IsCustomItem)
            {
                if (string.IsNullOrWhiteSpace(item.CustomItemName))
                {
                    throw new ValidationException("יש להזין שם לפריט חופשי");
                }

                if (item.Quantity < 1)
                {
                    throw new ValidationException($"כמות עבור \"{item.CustomItemName.Trim()}\" חייבת להיות לפחות 1");
                }

                continue;
            }

            // Catalog lines need either a permanent inventory definition id or a legacy enum type.
            // Accessories added from the catalog often have InventoryDefinitionId only.
            if (item.InventoryDefinitionId is int defId and > 0)
            {
                if (item.Quantity < 1)
                {
                    throw new ValidationException("כמות ציוד מושאל חייבת להיות לפחות 1");
                }

                continue;
            }

            if (item.LoanedEquipmentType is null)
            {
                throw new ValidationException("סוג ציוד מושאל חסר");
            }

            if (item.Quantity < 1)
            {
                throw new ValidationException("כמות ציוד מושאל חייבת להיות לפחות 1");
            }
        }
    }

    private void SyncLoanedEquipments(
        Order order,
        IEnumerable<OrderLoanedEquipmentDto> incomingDtos,
        IReadOnlyDictionary<int, int>? priorReturnsById)
    {
        var incoming = incomingDtos.ToList();
        var matched = new HashSet<OrderLoanedEquipment>();

        foreach (var dto in incoming)
        {
            if (dto.IsCustomItem)
            {
                if (dto.Quantity < 1)
                {
                    continue;
                }
            }
            else if (dto.Quantity <= 0)
            {
                continue;
            }

            OrderLoanedEquipment? line = null;
            if (dto.Id > 0)
            {
                line = order.LoanedEquipments.FirstOrDefault(l => l.Id == dto.Id);
            }

            if (line is null && !dto.IsCustomItem && dto.InventoryDefinitionId is int defId and > 0)
            {
                line = order.LoanedEquipments.FirstOrDefault(l =>
                    !l.IsCustomItem && l.InventoryDefinitionId == defId);
            }

            if (line is null && !dto.IsCustomItem && dto.LoanedEquipmentType is LoanedEquipmentType type)
            {
                line = order.LoanedEquipments.FirstOrDefault(l => !l.IsCustomItem && l.LoanedEquipmentType == type);
            }

            if (line is null && dto.IsCustomItem && !string.IsNullOrWhiteSpace(dto.CustomItemName))
            {
                var customName = dto.CustomItemName.Trim();
                line = order.LoanedEquipments.FirstOrDefault(l =>
                    l.IsCustomItem
                    && string.Equals(l.CustomItemName?.Trim(), customName, StringComparison.OrdinalIgnoreCase));
            }

            if (line is not null)
            {
                var returned = line.ReturnedQuantity;
                var priorLineReturnedAt = line.ReturnedAt;
                var priorLineReturnInspectedAt = line.ReturnInspectedAt;
                ApplyLoanedEquipmentScalars(line, dto);
                ApplyLoanedEquipmentNotesToLine(line, dto);

                if (priorReturnsById is not null && priorReturnsById.TryGetValue(line.Id, out var priorReturned))
                {
                    returned = priorReturned;
                }

                line.ReturnedQuantity = Math.Min(returned, line.Quantity);
                // Keep quantity-only return / inspection stamps across edits (DTO does not own them).
                line.ReturnedAt = line.ReturnedQuantity > 0 ? priorLineReturnedAt : null;
                line.ReturnInspectedAt = priorLineReturnInspectedAt;
                matched.Add(line);
                continue;
            }

            var created = OrderMapper.ToEntity(dto);
            order.LoanedEquipments.Add(created);
            matched.Add(created);
        }

        foreach (var stale in order.LoanedEquipments.Where(l => !matched.Contains(l)).ToList())
        {
            order.LoanedEquipments.Remove(stale);
        }
    }

    private static void ApplyLoanedEquipmentScalars(OrderLoanedEquipment line, OrderLoanedEquipmentDto dto)
    {
        if (dto.IsCustomItem)
        {
            line.IsCustomItem = true;
            line.InventoryDefinitionId = null;
            line.CustomItemName = dto.CustomItemName?.Trim();
            line.LoanedEquipmentType = null;
            line.Quantity = dto.Quantity;
            line.ExpectedNoteCount = Math.Max(0, dto.ExpectedNoteCount);
            if (line.ExpectedNoteCount == 0 && dto.Notes is { Count: > 0 })
            {
                line.ExpectedNoteCount = dto.Notes.Count;
            }

            return;
        }

        line.IsCustomItem = false;
        line.InventoryDefinitionId = dto.InventoryDefinitionId;
        line.CustomItemName = dto.CustomItemName?.Trim();
        line.LoanedEquipmentType = dto.LoanedEquipmentType;
        line.Quantity = dto.Quantity;
        line.ExpectedNoteCount = Math.Max(0, dto.ExpectedNoteCount);
    }

    private static void ApplyLoanedEquipmentNotesToLine(OrderLoanedEquipment line, OrderLoanedEquipmentDto dto)
    {
        var replacementNotes = BuildLoanedEquipmentNotes(dto);
        var desiredOrdinals = replacementNotes.Select(n => n.Ordinal).ToHashSet();

        // Preserve return/inspection state by serial code so auto-save / reorder cannot wipe it.
        var priorByCode = (line.Notes ?? [])
            .Select(n => (Code: (n.Content ?? string.Empty).Trim(), Note: n))
            .Where(x => x.Code.Length > 0)
            .GroupBy(x => x.Code, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(
                g => g.Key,
                g => g.First().Note,
                StringComparer.OrdinalIgnoreCase);

        foreach (var stale in line.Notes.Where(n => !desiredOrdinals.Contains(n.Ordinal)).ToList())
        {
            line.Notes.Remove(stale);
        }

        var existingByOrdinal = line.Notes.ToDictionary(n => n.Ordinal);
        foreach (var note in replacementNotes)
        {
            var code = (note.Content ?? string.Empty).Trim();
            priorByCode.TryGetValue(code, out var prior);

            if (existingByOrdinal.TryGetValue(note.Ordinal, out var existing))
            {
                existing.Content = note.Content;
                if (prior is not null)
                {
                    existing.IsReturned = prior.IsReturned;
                    existing.ReturnedAt = prior.ReturnedAt;
                    existing.ReturnInspectedAt = prior.ReturnInspectedAt;
                }
                else
                {
                    existing.IsReturned = false;
                    existing.ReturnedAt = null;
                    existing.ReturnInspectedAt = null;
                }

                continue;
            }

            if (prior is not null)
            {
                note.IsReturned = prior.IsReturned;
                note.ReturnedAt = prior.ReturnedAt;
                note.ReturnInspectedAt = prior.ReturnInspectedAt;
            }

            line.Notes.Add(note);
        }
    }

    private static List<LoanedEquipmentNote> BuildLoanedEquipmentNotes(OrderLoanedEquipmentDto dto)
    {
        var expected = Math.Max(0, dto.ExpectedNoteCount);
        if (expected == 0 && dto.Notes is { Count: > 0 })
        {
            expected = dto.Notes.Count;
        }

        var byOrdinal = (dto.Notes ?? [])
            .GroupBy(n => n.Ordinal)
            .ToDictionary(g => g.Key, g => g.First());

        var notes = new List<LoanedEquipmentNote>(expected);
        for (var i = 0; i < expected; i++)
        {
            byOrdinal.TryGetValue(i, out var noteDto);
            // New note slots start uninspected; return APIs stamp ReturnInspectedAt / IsReturned.
            notes.Add(new LoanedEquipmentNote
            {
                Ordinal = i,
                Content = string.IsNullOrWhiteSpace(noteDto?.Content) ? null : noteDto.Content.Trim(),
                IsReturned = false,
                ReturnedAt = null,
                ReturnInspectedAt = null
            });
        }

        return notes;
    }

    private static void NormalizeAndValidateOrderPhones(OrderCreateUpdateDto dto)
    {
        if (!IsraeliPhoneValidator.TryNormalizeRequired(dto.Phone, out var p1))
        {
            throw new ValidationException(IsraeliPhoneValidator.InvalidPhoneMessage);
        }

        if (!IsraeliPhoneValidator.TryNormalizeOptional(dto.Phone2, out var p2))
        {
            throw new ValidationException(IsraeliPhoneValidator.InvalidPhoneMessage);
        }

        dto.Phone = p1;
        dto.Phone2 = p2;
    }

    private static void ValidateDayAndSlotRules(DateOnly orderDate, TimeSlot timeSlot)
    {
        if (orderDate == default)
        {
            throw new ValidationException("יש להזין תאריך הזמנה");
        }

        // Friday → Morning only.
        if (orderDate.DayOfWeek == DayOfWeek.Friday && timeSlot != TimeSlot.Morning)
        {
            throw new ValidationException("ביום שישי ניתן להזמין רק במשמרת בוקר");
        }

        // Saturday (Saturday Night) → Evening only.
        if (orderDate.DayOfWeek == DayOfWeek.Saturday && timeSlot != TimeSlot.Evening)
        {
            throw new ValidationException("במוצאי שבת ניתן להזמין רק במשמרת ערב");
        }
    }

    private async Task ValidateReservationRequestAsync(
        IReadOnlyList<string> equipmentIds,
        IReadOnlyList<OrderShiftDto> shifts,
        int? excludeOrderId,
        bool allowDoubleBooking,
        IReadOnlySet<string>? priorEquipmentIds,
        bool validateBlockedDates,
        bool allowAccessoryOnlyLoan,
        SystemType systemType,
        CancellationToken cancellationToken)
    {
        if (equipmentIds.Count == 0)
        {
            if (!allowAccessoryOnlyLoan)
            {
                throw new ValidationException("יש לבחור לפחות ציוד אחד");
            }
        }

        if (shifts.Count == 0)
        {
            throw new ValidationException("יש לבחור לפחות מועד אחד");
        }

        var accessoryOnlyLoan = allowAccessoryOnlyLoan && equipmentIds.Count == 0;

        // Accessory-only loans use a date placeholder shift; they are not bound to
        // Morning/Evening or Friday/Saturday slot rules (unlike equipment bookings).
        if (!accessoryOnlyLoan)
        {
            if (!AreShiftsStrictlyConsecutive(shifts))
            {
                throw new ValidationException("הזמנה בודדת חייבת להכיל מועדים רצופים בלבד");
            }

            foreach (var shift in shifts)
            {
                ValidateDayAndSlotRules(shift.OrderDate, shift.TimeSlot);
            }
        }

        await ValidateShiftsNotBlockedAsync(shifts, validateBlockedDates, systemType, cancellationToken);

        if (equipmentIds.Count == 0)
        {
            return;
        }

        var definitions = await _equipmentDefinitions.GetByIdsAsync(equipmentIds, cancellationToken);
        var definitionsById = definitions.ToDictionary(d => d.Id, StringComparer.OrdinalIgnoreCase);

        foreach (var equipmentId in equipmentIds)
        {
            var trimmed = equipmentId.Trim();
            if (!definitionsById.TryGetValue(trimmed, out var def))
            {
                throw new ValidationException("יש לבחור ערך ציוד תקין מהרשימה");
            }

            if (def.SystemType != systemType)
            {
                throw new ValidationException("לא ניתן לשריין ציוד ממערכת אחרת");
            }

            if (priorEquipmentIds?.Contains(equipmentId) == true)
            {
                continue;
            }

            if (!def.IsActive)
            {
                throw new ValidationException("הציוד הוסר מהמלאי - לא ניתן להוסיף הזמנה חדשה");
            }

            if (def.IsMaintenanceMode)
            {
                throw new ValidationException("הציוד בתיקון - לא ניתן להוסיף הזמנה חדשה");
            }
        }

        if (allowDoubleBooking)
        {
            return;
        }

        var conflict = await _orderRepository.FindSlotConflictAsync(
            equipmentIds, shifts, excludeOrderId, cancellationToken);
        if (conflict is not null)
        {
            var equipmentLabel = string.IsNullOrWhiteSpace(conflict.EquipmentDisplayName)
                ? conflict.EquipmentDefinitionId
                : conflict.EquipmentDisplayName;
            throw new ValidationException(
                $"הציוד {equipmentLabel} כבר תפוס בתאריך {conflict.OrderDate:yyyy-MM-dd} במשמרת {ShiftLabel(conflict.TimeSlot)}");
        }
    }

    private async Task ValidateShiftsNotBlockedAsync(
        IReadOnlyList<OrderShiftDto> shifts,
        bool validateBlockedDates,
        SystemType systemType,
        CancellationToken cancellationToken)
    {
        if (!validateBlockedDates)
        {
            return;
        }

        var uniqueDates = shifts.Select(s => s.OrderDate).Distinct().ToList();
        foreach (var date in uniqueDates)
        {
            if (await _blockedDates.AnyBlockCoversDateAsync(date, systemType, cancellationToken))
            {
                throw new ValidationException(
                    $"התאריך {date:yyyy-MM-dd} חסום להזמנות חדשות");
            }
        }
    }

    private static string ShiftLabel(TimeSlot timeSlot) => timeSlot switch
    {
        TimeSlot.Morning => "בוקר",
        TimeSlot.Evening => "ערב",
        _ => timeSlot.ToString()
    };

    /// <summary>
    /// Standalone accessory loan: no board equipment, only loaned accessories.
    /// These are date-based and not subject to shift / Fri–Sat slot rules.
    /// </summary>
    private static bool IsAccessoryOnlyOrder(OrderCreateUpdateDto dto)
    {
        var hasEquipment = OrderMapper.NormalizeEquipmentDefinitionIds(dto.EquipmentDefinitionIds).Count > 0;
        var hasAccessories = (dto.LoanedEquipments ?? []).Any(le => le.Quantity > 0);
        return !hasEquipment && hasAccessories;
    }

    private static void ExtendMorningEndShiftForLateReturn(OrderCreateUpdateDto dto)
    {
        if (dto.ReturnTimeType is not (ReturnTimeType.LateNight or ReturnTimeType.NextMorning))
        {
            return;
        }

        var shifts = OrderMapper.NormalizeShifts(dto.Shifts);
        var lastShift = shifts.LastOrDefault();
        if (lastShift is null || lastShift.TimeSlot != TimeSlot.Morning)
        {
            return;
        }

        // Friday has morning only — never invent a Friday evening shift for late/overnight returns.
        if (lastShift.OrderDate.DayOfWeek == DayOfWeek.Friday)
        {
            return;
        }

        dto.Shifts = OrderMapper.NormalizeShifts(shifts.Append(new OrderShiftDto
        {
            OrderDate = lastShift.OrderDate,
            TimeSlot = TimeSlot.Evening
        })).ToList();
    }

    /// <summary>
    /// Friday ends at morning shift only. LateNight / NextMorning imply evening or overnight
    /// hold and are not allowed — clients must use SpecificTime (clock optional = end of morning).
    /// </summary>
    private static void ValidateFridayMorningReturnTime(OrderCreateUpdateDto dto)
    {
        var shifts = OrderMapper.NormalizeShifts(dto.Shifts);
        var lastShift = shifts.LastOrDefault();
        if (lastShift is null)
        {
            return;
        }

        if (lastShift.OrderDate.DayOfWeek != DayOfWeek.Friday || lastShift.TimeSlot != TimeSlot.Morning)
        {
            return;
        }

        if (dto.ReturnTimeType is ReturnTimeType.LateNight or ReturnTimeType.NextMorning)
        {
            throw new ValidationException(
                "ביום שישי ניתן לבחור רק החזרה מסוג \"עד\"");
        }
    }

    private static bool AreShiftsStrictlyConsecutive(IReadOnlyList<OrderShiftDto> shifts)
    {
        if (shifts.Count <= 1)
        {
            return true;
        }

        var ordered = shifts
            .OrderBy(s => s.OrderDate)
            .ThenBy(s => ShiftOrder(s.TimeSlot))
            .ToList();
        var expected = GenerateContinuousShifts(
            ordered[0].OrderDate,
            ordered[0].TimeSlot,
            ordered[^1].OrderDate,
            ordered[^1].TimeSlot);

        if (expected.Count != ordered.Count)
        {
            return false;
        }

        for (var i = 0; i < expected.Count; i++)
        {
            if (expected[i].OrderDate != ordered[i].OrderDate ||
                expected[i].TimeSlot != ordered[i].TimeSlot)
            {
                return false;
            }
        }

        return true;
    }

    private static List<OrderShiftDto> GenerateContinuousShifts(
        DateOnly startDate,
        TimeSlot startShift,
        DateOnly endDate,
        TimeSlot endShift)
    {
        var result = new List<OrderShiftDto>();
        for (var date = startDate; date <= endDate; date = date.AddDays(1))
        {
            foreach (var shift in ValidShiftsForDate(date))
            {
                if (CompareShift(date, shift, startDate, startShift) >= 0 &&
                    CompareShift(date, shift, endDate, endShift) <= 0)
                {
                    result.Add(new OrderShiftDto { OrderDate = date, TimeSlot = shift });
                }
            }
        }

        return result;
    }

    private static IReadOnlyList<TimeSlot> ValidShiftsForDate(DateOnly date)
    {
        return date.DayOfWeek switch
        {
            DayOfWeek.Friday => [TimeSlot.Morning],
            DayOfWeek.Saturday => [TimeSlot.Evening],
            _ => [TimeSlot.Morning, TimeSlot.Evening]
        };
    }

    private static int CompareShift(DateOnly aDate, TimeSlot aShift, DateOnly bDate, TimeSlot bShift)
    {
        var dateCompare = aDate.CompareTo(bDate);
        return dateCompare != 0 ? dateCompare : ShiftOrder(aShift).CompareTo(ShiftOrder(bShift));
    }

    private static int ShiftOrder(TimeSlot shift)
    {
        return shift == TimeSlot.Morning ? 1 : 2;
    }

    private static string? TrimOrNull(string? value)
    {
        var trimmed = (value ?? string.Empty).Trim();
        return trimmed.Length == 0 ? null : trimmed;
    }
}
