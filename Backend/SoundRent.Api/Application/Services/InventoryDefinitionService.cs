using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using SoundRent.Api.Application.DTOs;
using SoundRent.Api.Application.Exceptions;
using SoundRent.Api.Application.Mapping;
using SoundRent.Api.Domain.Entities;
using SoundRent.Api.Domain.Enums;
using SoundRent.Api.Infrastructure.Data;
using SoundRent.Api.Infrastructure.Repositories;

namespace SoundRent.Api.Application.Services;

/// <summary>
/// Unified permanent inventory catalog — all serial units live in <see cref="InventorySerialCode"/>.
/// </summary>
public class InventoryDefinitionService : IInventoryDefinitionService
{
    private readonly IInventoryDefinitionRepository _repository;
    private readonly AppDbContext _db;
    private readonly ILogger<InventoryDefinitionService> _logger;

    public InventoryDefinitionService(
        IInventoryDefinitionRepository repository,
        AppDbContext db,
        ILogger<InventoryDefinitionService> logger)
    {
        _repository = repository;
        _db = db;
        _logger = logger;
    }

    public Task<List<InventoryDefinitionDto>> GetAllAsync(CancellationToken cancellationToken = default) =>
        BuildAllDtosAsync(cancellationToken);

    public async Task<InventoryDefinitionDto> CreateAsync(
        InventoryDefinitionCreateDto dto,
        CancellationToken cancellationToken = default)
    {
        var displayName = ValidateDisplayName(dto.DisplayName, excludeId: null);

        if (await _repository.DisplayNameExistsAsync(displayName, excludeId: null, cancellationToken))
        {
            throw new ValidationException($"פריט בשם \"{displayName}\" כבר קיים במלאי");
        }

        var quantity = dto.Quantity is int q && q > 0 ? Math.Min(q, 200) : 0;
        var codes = ResolveSerialCodes(quantity, dto.SerialCodes);
        quantity = codes.Count;

        var inactive = await _db.InventoryDefinitions
            .Include(d => d.SerialCodes)
            .FirstOrDefaultAsync(
                d => !d.IsActive && d.DisplayName.ToLower() == displayName.ToLower(),
                cancellationToken);

        if (inactive is not null)
        {
            inactive.IsActive = true;
            inactive.Quantity = quantity;
            inactive.UpdatedAt = DateTime.UtcNow;
            ReplaceSerialCollection(inactive, codes);
            await _repository.SaveChangesAsync(cancellationToken);
            return await ToDtoAsync(inactive, cancellationToken);
        }

        var entity = new InventoryDefinition
        {
            DisplayName = displayName,
            SortOrder = await _repository.GetNextSortOrderAsync(cancellationToken),
            Quantity = quantity,
            IsActive = true,
            CreatedAt = DateTime.UtcNow,
            UpdatedAt = DateTime.UtcNow,
            SerialCodes = codes.Select(code => new InventorySerialCode
            {
                SerialCode = code,
                PhysicalStatus = AccessorySerialPhysicalStatus.InWarehouse
            }).ToList()
        };

        await _repository.AddAsync(entity, cancellationToken);
        await _repository.SaveChangesAsync(cancellationToken);
        return await ToDtoAsync(entity, cancellationToken);
    }

    public async Task<InventoryDefinitionDto> EnsureByDisplayNameAsync(
        string displayName,
        CancellationToken cancellationToken = default)
    {
        var trimmed = ValidateDisplayName(displayName, excludeId: null);
        var existing = await _repository.FindByDisplayNameAsync(trimmed, cancellationToken);
        if (existing is not null)
        {
            return await ToDtoAsync(existing, cancellationToken);
        }

        return await CreateAsync(new InventoryDefinitionCreateDto
        {
            DisplayName = trimmed,
            Quantity = 0
        }, cancellationToken);
    }

    public async Task<InventoryDefinitionDto> UpdateAsync(
        int id,
        InventoryDefinitionUpdateDto dto,
        CancellationToken cancellationToken = default)
    {
        var entity = await RequireActiveAsync(id, cancellationToken);
        var displayName = ValidateDisplayName(dto.DisplayName, excludeId: id);

        if (await _repository.DisplayNameExistsAsync(displayName, excludeId: id, cancellationToken))
        {
            throw new ValidationException($"פריט בשם \"{displayName}\" כבר קיים במלאי");
        }

        entity.DisplayName = displayName;
        entity.UpdatedAt = DateTime.UtcNow;
        await _repository.SaveChangesAsync(cancellationToken);
        return await ToDtoAsync(entity, cancellationToken);
    }

    public async Task<InventoryDefinitionDto> UpdateRowAsync(
        int id,
        InventoryDefinitionRowUpdateDto dto,
        CancellationToken cancellationToken = default)
    {
        var entity = await RequireActiveAsync(id, cancellationToken);
        var displayName = ValidateDisplayName(dto.DisplayName, excludeId: id);

        if (await _repository.DisplayNameExistsAsync(displayName, excludeId: id, cancellationToken))
        {
            throw new ValidationException($"פריט בשם \"{displayName}\" כבר קיים במלאי");
        }

        var quantity = dto.Quantity is int q ? Math.Max(0, Math.Min(200, q)) : entity.Quantity;
        var codes = ResolveSerialCodes(quantity, dto.SerialCodes);
        quantity = codes.Count;
        var sortOrder = Math.Clamp(dto.SortOrder, 0, 1_000_000);

        entity.DisplayName = displayName;
        entity.SortOrder = sortOrder;
        entity.Quantity = quantity;
        entity.UpdatedAt = DateTime.UtcNow;
        ReplaceSerialCollection(entity, codes);
        await _repository.SaveChangesAsync(cancellationToken);
        return await ToDtoAsync(entity, cancellationToken);
    }

    public async Task<InventoryDefinitionDto> ReplaceSerialsAsync(
        int id,
        InventoryDefinitionSerialsUpdateDto dto,
        CancellationToken cancellationToken = default)
    {
        var entity = await RequireActiveAsync(id, cancellationToken);
        var codes = NormalizeExplicitCodes(dto.SerialCodes);
        ReplaceSerialCollection(entity, codes);
        entity.Quantity = codes.Count;
        entity.UpdatedAt = DateTime.UtcNow;
        await _repository.SaveChangesAsync(cancellationToken);
        return await ToDtoAsync(entity, cancellationToken);
    }

    public async Task DeleteAsync(int id, CancellationToken cancellationToken = default)
    {
        var entity = await _db.InventoryDefinitions
            .Include(d => d.SerialCodes)
            .FirstOrDefaultAsync(d => d.Id == id, cancellationToken)
            ?? throw new NotFoundException("פריט המלאי לא נמצא");

        if (!entity.IsActive)
        {
            return;
        }

        entity.IsActive = false;
        entity.UpdatedAt = DateTime.UtcNow;

        var defaultAccessories = await _db.EquipmentDefaultAccessories
            .Where(a => a.InventoryDefinitionId == id)
            .ToListAsync(cancellationToken);
        if (defaultAccessories.Count > 0)
        {
            _db.EquipmentDefaultAccessories.RemoveRange(defaultAccessories);
        }

        await _repository.SaveChangesAsync(cancellationToken);
    }

    public async Task<InventoryDefinitionDto> SetSerialStatusAsync(
        int inventoryDefinitionId,
        string serialCode,
        AccessorySerialPhysicalStatus status,
        CancellationToken cancellationToken = default)
    {
        var code = (serialCode ?? string.Empty).Trim();
        if (inventoryDefinitionId <= 0 || code.Length == 0)
        {
            throw new ValidationException("יש להזין קוד פריט");
        }

        if (status is not AccessorySerialPhysicalStatus.InWarehouse
            and not AccessorySerialPhysicalStatus.InRepair)
        {
            throw new ValidationException("סטטוס לא נתמך לעדכון ידני");
        }

        var entity = await RequireActiveAsync(inventoryDefinitionId, cancellationToken);
        var existing = entity.SerialCodes.FirstOrDefault(s =>
            string.Equals(s.SerialCode, code, StringComparison.OrdinalIgnoreCase))
            ?? throw new ValidationException("קוד הפריט לא נמצא במלאי");

        existing.PhysicalStatus = status;
        entity.UpdatedAt = DateTime.UtcNow;
        await _repository.SaveChangesAsync(cancellationToken);

        var all = await BuildAllDtosAsync(cancellationToken);
        return all.First(d => d.Id == inventoryDefinitionId);
    }

    public async Task MarkSerialMissingAsync(
        int inventoryDefinitionId,
        string serialCode,
        CancellationToken cancellationToken = default)
    {
        var entity = await RequireActiveAsync(inventoryDefinitionId, cancellationToken);
        var code = (serialCode ?? string.Empty).Trim();
        if (code.Length == 0)
        {
            return;
        }

        var existing = entity.SerialCodes.FirstOrDefault(s =>
            string.Equals(s.SerialCode, code, StringComparison.OrdinalIgnoreCase));
        if (existing is null)
        {
            entity.SerialCodes.Add(new InventorySerialCode
            {
                SerialCode = code,
                PhysicalStatus = AccessorySerialPhysicalStatus.Missing
            });
        }
        else
        {
            existing.PhysicalStatus = AccessorySerialPhysicalStatus.Missing;
        }

        entity.UpdatedAt = DateTime.UtcNow;
        await _repository.SaveChangesAsync(cancellationToken);
    }

    public async Task RestoreSerialAsync(
        int inventoryDefinitionId,
        string serialCode,
        CancellationToken cancellationToken = default)
    {
        var entity = await _db.InventoryDefinitions
            .Include(d => d.SerialCodes)
            .FirstOrDefaultAsync(d => d.Id == inventoryDefinitionId && d.IsActive, cancellationToken);
        if (entity is null)
        {
            return;
        }

        var code = (serialCode ?? string.Empty).Trim();
        var existing = entity.SerialCodes.FirstOrDefault(s =>
            string.Equals(s.SerialCode, code, StringComparison.OrdinalIgnoreCase));
        if (existing is null)
        {
            return;
        }

        existing.PhysicalStatus = AccessorySerialPhysicalStatus.InWarehouse;
        entity.UpdatedAt = DateTime.UtcNow;
        await _repository.SaveChangesAsync(cancellationToken);
    }

    public async Task ValidateOrderInventorySerialsAsync(
        IReadOnlyCollection<OrderLoanedEquipmentDto> items,
        int? excludeOrderId,
        CancellationToken cancellationToken = default,
        IReadOnlySet<string>? knownSerialCodesOnExcludedOrder = null)
    {
        _logger.LogInformation(
            "[SerialAvailability] ValidateOrderInventorySerials START excludeOrderId={ExcludeOrderId} itemCount={ItemCount} items={Items}",
            excludeOrderId,
            items.Count,
            string.Join("; ", items.Select(i =>
                $"type={i.LoanedEquipmentType}/custom={i.CustomItemName}/defId={i.InventoryDefinitionId}/qty={i.Quantity}/notes=[{string.Join(",", (i.Notes ?? []).Select(n => $"{n.Content}{(n.IsReturned ? ":R" : "")}"))}]")));

        await HealStaleLoanedOutWithoutOrderNoteAsync(cancellationToken);

        var catalogLines = await ResolveCatalogLinesAsync(items, cancellationToken);
        if (catalogLines.Count == 0)
        {
            _logger.LogInformation(
                "[SerialAvailability] ValidateOrderInventorySerials SKIP — no catalog lines resolved (all custom/unmapped?)");
            return;
        }

        foreach (var (definitionId, item) in catalogLines)
        {
            if (item.InventoryDefinitionId is not int stamped || stamped <= 0)
            {
                item.InventoryDefinitionId = definitionId;
            }
        }

        var definitionIds = catalogLines.Select(x => x.DefinitionId).Distinct().ToList();
        var definitions = await LoadDefinitionsByIdsAsync(definitionIds, tracked: false, cancellationToken);
        var reservedByDef = excludeOrderId is int orderId
            ? await GetAssignedCodesForOrderAsync(orderId, cancellationToken)
            : new Dictionary<int, HashSet<string>>();
        // Flat set of every serial currently on the excluded order (DB + caller-provided entity).
        var codesOnExcludedOrder = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (knownSerialCodesOnExcludedOrder is { Count: > 0 })
        {
            foreach (var code in knownSerialCodesOnExcludedOrder)
            {
                var trimmed = (code ?? string.Empty).Trim();
                if (trimmed.Length > 0)
                {
                    codesOnExcludedOrder.Add(trimmed);
                }
            }
        }

        foreach (var set in reservedByDef.Values)
        {
            codesOnExcludedOrder.UnionWith(set);
        }

        if (excludeOrderId is int excludedOrderIdForFlat)
        {
            codesOnExcludedOrder.UnionWith(
                await GetAllSerialCodesOnOrderAsync(excludedOrderIdForFlat, cancellationToken));
        }

        var excludedIds = excludeOrderId is int excluded ? new HashSet<int> { excluded } : null;
        // Direct notes and mixer-inherited occupancy are separate. An accessory is not
        // taken merely because its MixerId points at a mixer serial in this payload that
        // is not itself loaned on another order. A direct note, or a link to a different
        // mixer that is loaned elsewhere, still rejects.
        var directByDef = await GetActiveAssignedCodesAsync(
            excludedIds,
            cancellationToken,
            includeMixerCascade: false);
        var inheritedByDef = await InheritedMixerOccupancyAsync(directByDef, cancellationToken);
        var claimedInRequest = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        _logger.LogInformation(
            "[SerialAvailability] ValidateOrderInventorySerials catalogLines={Lines} directTaken={Direct} inheritedTaken={Inherited} reservedOnOrder={Reserved} flatCodesOnOrder=[{Flat}]",
            string.Join("; ", catalogLines.Select(x => $"defId={x.DefinitionId}")),
            FormatTakenMap(directByDef),
            FormatTakenMap(inheritedByDef),
            FormatTakenMap(reservedByDef),
            string.Join(",", codesOnExcludedOrder.OrderBy(c => c)));

        foreach (var (definitionId, item) in catalogLines)
        {
            if (!definitions.TryGetValue(definitionId, out var def))
            {
                throw new ValidationException("פריט המלאי לא נמצא");
            }

            var label = def.DisplayName;
            var allowedCodes = def.SerialCodes
                .Select(s => s.SerialCode.Trim())
                .Where(c => c.Length > 0)
                .ToHashSet(StringComparer.OrdinalIgnoreCase);

            var statusByCode = def.SerialCodes
                .Where(s => s.SerialCode.Trim().Length > 0)
                .ToDictionary(s => s.SerialCode.Trim(), s => s.PhysicalStatus, StringComparer.OrdinalIgnoreCase);

            var selectedCodes = ExtractSelectedCodes(item);

            // Codes may be assigned later ("לקביעת קודים בהמשך"), so fewer codes than units is valid.
            if (selectedCodes.Count > item.Quantity)
            {
                throw new ValidationException($"נבחרו יותר קודים מהכמות עבור \"{label}\"");
            }

            if (selectedCodes.Select(n => n.Code).Distinct(StringComparer.OrdinalIgnoreCase).Count() != selectedCodes.Count)
            {
                throw new ValidationException($"לא ניתן לבחור את אותו קוד פעמיים עבור \"{label}\"");
            }

            reservedByDef.TryGetValue(definitionId, out var reserved);
            reserved ??= new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            directByDef.TryGetValue(definitionId, out var direct);
            direct ??= new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            inheritedByDef.TryGetValue(definitionId, out var inherited);
            inherited ??= new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            foreach (var entry in selectedCodes)
            {
                if (!allowedCodes.Contains(entry.Code))
                {
                    throw new ValidationException($"הקוד \"{entry.Code}\" אינו רשום במלאי עבור \"{label}\"");
                }

                if (entry.IsReturned)
                {
                    _logger.LogInformation(
                        "[SerialAvailability] Validate SKIP returned code defId={DefId} label={Label} code={Code}",
                        definitionId, label, entry.Code);
                    continue;
                }

                var claimKey = $"{definitionId}|{entry.Code}";
                if (!claimedInRequest.Add(claimKey))
                {
                    throw new ValidationException(
                        $"הקוד \"{entry.Code}\" נבחר יותר מפעם אחת בהשאלה זו ({label})");
                }

                // Already on this order (any def-id key / loaded entity / flat DB notes) —
                // including unreturned ("לא הוחזר") and returned ("הוחזר"). Never treat as occupied.
                var isOnExcludedOrder = excludeOrderId is not null
                    && (reserved.Contains(entry.Code)
                        || codesOnExcludedOrder.Contains(entry.Code));
                if (isOnExcludedOrder)
                {
                    _logger.LogInformation(
                        "[SerialAvailability] Validate SKIP already-on-order defId={DefId} label={Label} code={Code} excludeOrderId={ExcludeOrderId}",
                        definitionId, label, entry.Code, excludeOrderId);
                    continue;
                }

                var unavailableByStatus = statusByCode.TryGetValue(entry.Code, out var status)
                    && status is AccessorySerialPhysicalStatus.LoanedOut
                        or AccessorySerialPhysicalStatus.Missing
                        or AccessorySerialPhysicalStatus.InRepair;
                var unavailableByDirectLoan = direct.Contains(entry.Code);
                var unavailableByInheritedMixer = inherited.Contains(entry.Code);
                var unavailableByActiveLoan = unavailableByDirectLoan || unavailableByInheritedMixer;

                _logger.LogInformation(
                    "[SerialAvailability] Validate CHECK defId={DefId} label={Label} code={Code} status={Status} unavailableByStatus={ByStatus} directLoan={Direct} inheritedMixer={Inherited} isOnExcludedOrder={OnOrder} → {Decision}",
                    definitionId,
                    label,
                    entry.Code,
                    statusByCode.TryGetValue(entry.Code, out var st) ? st.ToString() : "(missing)",
                    unavailableByStatus,
                    unavailableByDirectLoan,
                    unavailableByInheritedMixer,
                    isOnExcludedOrder,
                    unavailableByStatus || unavailableByActiveLoan ? "REJECT taken" : "ALLOW");

                if (unavailableByStatus || unavailableByActiveLoan)
                {
                    throw new ValidationException(
                        $"הקוד \"{entry.Code}\" כרגע בחוץ (תפוס) ואינו זמין לבחירה ({label})");
                }
            }
        }

        _logger.LogInformation("[SerialAvailability] ValidateOrderInventorySerials PASS");
    }

    public async Task SyncInventorySerialStatusForOrderAsync(
        IReadOnlyDictionary<int, HashSet<string>> priorAssignedByDefinitionId,
        IReadOnlyCollection<OrderLoanedEquipmentDto> items,
        CancellationToken cancellationToken = default)
    {
        var nextAssigned = await ExtractAssignedCodesByDefinitionIdAsync(items, cancellationToken);
        var allIds = priorAssignedByDefinitionId.Keys.Concat(nextAssigned.Keys).Distinct().ToList();
        if (allIds.Count == 0)
        {
            return;
        }

        var definitions = await LoadDefinitionsByIdsAsync(allIds, tracked: true, cancellationToken);
        // Any loaned unit can be a mixer parent — cascade by InventorySerialCodes.MixerId, not by display name.
        var nextParentSerialIds = ResolveAssignedSerialIds(definitions, nextAssigned);
        var priorParentSerialIds = ResolveAssignedSerialIds(definitions, priorAssignedByDefinitionId);
        var changed = false;

        foreach (var definitionId in allIds)
        {
            if (!definitions.TryGetValue(definitionId, out var def))
            {
                continue;
            }

            priorAssignedByDefinitionId.TryGetValue(definitionId, out var prior);
            prior ??= new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            nextAssigned.TryGetValue(definitionId, out var next);
            next ??= new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            foreach (var code in prior.Except(next, StringComparer.OrdinalIgnoreCase))
            {
                if (SetSerialStatus(def, code, AccessorySerialPhysicalStatus.InWarehouse))
                {
                    changed = true;
                }
            }

            foreach (var code in next.Except(prior, StringComparer.OrdinalIgnoreCase))
            {
                var serial = FindSerial(def, code);
                if (serial is not null
                    && serial.MixerId is int attachedMixerId
                    && !nextParentSerialIds.Contains(attachedMixerId))
                {
                    // Direct accessory rental (parent mixer not on this order) disconnects only
                    // the live attachment; the permanent kit mapping to the mixer is preserved.
                    if (DetachAccessoryFromMixer(serial))
                    {
                        changed = true;
                    }
                }

                if (SetSerialStatus(def, code, AccessorySerialPhysicalStatus.LoanedOut))
                {
                    changed = true;
                }
            }
        }

        // Cascade to all accessories attached to any currently loaned parent on this order
        // (not only newly loaned — also heals accessories missed by earlier syncs).
        if (await CascadeMixerAttachedStatusAsync(
                nextParentSerialIds,
                AccessorySerialPhysicalStatus.LoanedOut,
                keepAssignedOnOrder: nextAssigned,
                cancellationToken))
        {
            changed = true;
        }

        var releasedParents = priorParentSerialIds.Except(nextParentSerialIds).ToHashSet();
        if (await CascadeMixerAttachedStatusAsync(
                releasedParents,
                AccessorySerialPhysicalStatus.InWarehouse,
                keepAssignedOnOrder: nextAssigned,
                cancellationToken))
        {
            changed = true;
        }

        if (changed)
        {
            await _repository.SaveChangesAsync(cancellationToken);
        }
    }

    public async Task ReleaseReturnedInventorySerialsAsync(
        IReadOnlyCollection<(int InventoryDefinitionId, string SerialCode)> returnedCodes,
        CancellationToken cancellationToken = default)
    {
        if (returnedCodes is null || returnedCodes.Count == 0)
        {
            return;
        }

        var byDef = returnedCodes
            .Select(r => (r.InventoryDefinitionId, Code: (r.SerialCode ?? string.Empty).Trim()))
            .Where(r => r.InventoryDefinitionId > 0 && r.Code.Length > 0)
            .GroupBy(r => r.InventoryDefinitionId)
            .ToDictionary(g => g.Key, g => g.Select(x => x.Code).ToHashSet(StringComparer.OrdinalIgnoreCase));

        if (byDef.Count == 0)
        {
            return;
        }

        var definitions = await LoadDefinitionsByIdsAsync(byDef.Keys.ToList(), tracked: true, cancellationToken);
        var releasedParentIds = ResolveAssignedSerialIds(definitions, byDef);
        var changed = false;
        foreach (var (definitionId, codes) in byDef)
        {
            if (!definitions.TryGetValue(definitionId, out var def))
            {
                continue;
            }

            foreach (var code in codes)
            {
                var serial = FindSerial(def, code);
                // Returning an accessory while its parent mixer stays out must break the live
                // attachment; otherwise cascade re-marks it LoanedOut and tracking invents a holder.
                // Keep the durable kit row so the accessory can auto-attach on a future mixer loan.
                if (serial is not null && serial.MixerId is not null)
                {
                    serial.MixerId = null;
                    changed = true;
                }

                if (SetSerialStatus(def, code, AccessorySerialPhysicalStatus.InWarehouse))
                {
                    changed = true;
                }
            }
        }

        if (await CascadeMixerAttachedStatusAsync(
                releasedParentIds,
                AccessorySerialPhysicalStatus.InWarehouse,
                keepAssignedOnOrder: null,
                cancellationToken))
        {
            changed = true;
        }

        if (changed)
        {
            await _repository.SaveChangesAsync(cancellationToken);
        }
    }

    public async Task MarkInventorySerialsLoanedOutAsync(
        IReadOnlyCollection<(int InventoryDefinitionId, string SerialCode)> codesToMark,
        int? excludeOrderId,
        CancellationToken cancellationToken = default)
    {
        if (codesToMark is null || codesToMark.Count == 0)
        {
            return;
        }

        var byDef = codesToMark
            .Select(r => (r.InventoryDefinitionId, Code: (r.SerialCode ?? string.Empty).Trim()))
            .Where(r => r.InventoryDefinitionId > 0 && r.Code.Length > 0)
            .GroupBy(r => r.InventoryDefinitionId)
            .ToDictionary(g => g.Key, g => g.Select(x => x.Code).ToHashSet(StringComparer.OrdinalIgnoreCase));

        var activeByDef = await GetActiveAssignedCodesAsync(
            excludeOrderId is int excluded ? new HashSet<int> { excluded } : null,
            cancellationToken);
        foreach (var (definitionId, codes) in byDef)
        {
            if (!activeByDef.TryGetValue(definitionId, out var active))
            {
                continue;
            }

            foreach (var code in codes)
            {
                if (active.Contains(code))
                {
                    throw new ValidationException($"לא ניתן לבטל החזרה — קוד {code} כבר מושאל בהשאלה אחרת");
                }
            }
        }

        var definitions = await LoadDefinitionsByIdsAsync(byDef.Keys.ToList(), tracked: true, cancellationToken);
        var markedParentIds = ResolveAssignedSerialIds(definitions, byDef);
        var changed = false;
        foreach (var (definitionId, codes) in byDef)
        {
            if (!definitions.TryGetValue(definitionId, out var def))
            {
                continue;
            }

            foreach (var code in codes)
            {
                var serial = FindSerial(def, code);
                if (serial is not null
                    && serial.MixerId is int attachedMixerId
                    && !markedParentIds.Contains(attachedMixerId))
                {
                    if (DetachAccessoryFromMixer(serial))
                    {
                        changed = true;
                    }
                }

                if (SetSerialStatus(def, code, AccessorySerialPhysicalStatus.LoanedOut))
                {
                    changed = true;
                }
            }
        }

        if (await CascadeMixerAttachedStatusAsync(
                markedParentIds,
                AccessorySerialPhysicalStatus.LoanedOut,
                keepAssignedOnOrder: null,
                cancellationToken))
        {
            changed = true;
        }

        if (changed)
        {
            await _repository.SaveChangesAsync(cancellationToken);
        }
    }

    public async Task ReleaseAllOrderInventorySerialsAsync(int orderId, CancellationToken cancellationToken = default)
    {
        var assigned = await GetAssignedCodesForOrderAsync(orderId, cancellationToken);
        var returned = assigned
            .SelectMany(kv => kv.Value.Select(code => (InventoryDefinitionId: kv.Key, SerialCode: code)))
            .ToList();
        await ReleaseReturnedInventorySerialsAsync(returned, cancellationToken);
    }

    public async Task<List<InventorySerialAvailabilityGroupDto>> GetAvailabilityAsync(
        InventorySerialAvailabilityRequestDto request,
        CancellationToken cancellationToken = default)
    {
        var idsFilter = request.InventoryDefinitionIds?.Count > 0
            ? request.InventoryDefinitionIds.Distinct().ToList()
            : null;
        var excludedOrderIds = request.ExcludeOrderIds?
            .Where(id => id > 0)
            .Distinct()
            .ToList() ?? [];
        if (request.ExcludeOrderId is int legacyExcludeId && legacyExcludeId > 0 && !excludedOrderIds.Contains(legacyExcludeId))
        {
            excludedOrderIds.Add(legacyExcludeId);
        }

        _logger.LogInformation(
            "[SerialAvailability] GetAvailability START excludeOrderIds=[{ExcludeOrderIds}] inventoryDefinitionIds=[{Ids}]",
            string.Join(",", excludedOrderIds),
            idsFilter is null ? "(all active)" : string.Join(",", idsFilter));

        // Soft-deleted / cancelled orders leave notes in place; heal stale LoanedOut before reading.
        await HealStaleLoanedOutWithoutOrderNoteAsync(cancellationToken);

        var query = _db.InventoryDefinitions.AsNoTracking()
            .Include(d => d.SerialCodes)
            .Where(d => d.IsActive);
        if (idsFilter is not null)
        {
            query = query.Where(d => idsFilter.Contains(d.Id));
        }

        var definitions = await query.OrderBy(d => d.SortOrder).ThenBy(d => d.Id).ToListAsync(cancellationToken);
        var excludedOrderIdSet = excludedOrderIds.ToHashSet();
        var loanedOutByDef = await GetActiveAssignedCodesAsync(excludedOrderIdSet, cancellationToken);
        var reservedByDef = excludedOrderIdSet.Count > 0
            ? await GetAssignedCodesForOrdersAsync(excludedOrderIdSet, cancellationToken)
            : new Dictionary<int, HashSet<string>>();

        _logger.LogInformation(
            "[SerialAvailability] GetAvailability takenFromActiveLoans={Taken} reservedOnExcludedOrders={Reserved} definitionCount={DefCount}",
            FormatTakenMap(loanedOutByDef),
            FormatTakenMap(reservedByDef),
            definitions.Count);

        // Codes on an excluded order stay selectable even if indexed under another def id.
        var reservedAnyDef = new HashSet<string>(
            reservedByDef.Values.SelectMany(v => v),
            StringComparer.OrdinalIgnoreCase);

        var result = definitions.Select(def =>
        {
            loanedOutByDef.TryGetValue(def.Id, out var loanedOut);
            loanedOut ??= new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            reservedByDef.TryGetValue(def.Id, out var reserved);
            reserved ??= new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            var options = def.SerialCodes
                .Select(s => new { Code = s.SerialCode.Trim(), s.PhysicalStatus })
                .Where(s => s.Code.Length > 0)
                .GroupBy(s => s.Code, StringComparer.OrdinalIgnoreCase)
                .Select(g => g.First())
                .OrderBy(s => s.Code, NumericStringComparer.Instance)
                .Select(s =>
                {
                    var unavailableByStatus = s.PhysicalStatus is AccessorySerialPhysicalStatus.LoanedOut
                        or AccessorySerialPhysicalStatus.Missing
                        or AccessorySerialPhysicalStatus.InRepair;
                    var unavailableByActiveLoan = loanedOut.Contains(s.Code);
                    var isReserved = reserved.Contains(s.Code) || reservedAnyDef.Contains(s.Code);
                    var isAvailable = isReserved || (!unavailableByStatus && !unavailableByActiveLoan);

                    if (!isAvailable || unavailableByStatus || unavailableByActiveLoan || isReserved)
                    {
                        _logger.LogInformation(
                            "[SerialAvailability] GetAvailability OPTION defId={DefId} label={Label} code={Code} status={Status} byStatus={ByStatus} byActiveLoan={ByLoan} reserved={Reserved} → isAvailable={Available}",
                            def.Id,
                            def.DisplayName,
                            s.Code,
                            s.PhysicalStatus,
                            unavailableByStatus,
                            unavailableByActiveLoan,
                            isReserved,
                            isAvailable);
                    }

                    return new AccessorySerialOptionDto
                    {
                        SerialCode = s.Code,
                        IsAvailable = isAvailable
                    };
                })
                .ToList();

            var takenCodes = options.Where(o => !o.IsAvailable).Select(o => o.SerialCode).ToList();
            _logger.LogInformation(
                "[SerialAvailability] GetAvailability GROUP defId={DefId} label={Label} totalOptions={Total} taken=[{Taken}]",
                def.Id,
                def.DisplayName,
                options.Count,
                string.Join(",", takenCodes));

            return new InventorySerialAvailabilityGroupDto
            {
                InventoryDefinitionId = def.Id,
                Label = def.DisplayName,
                Options = options
            };
        }).ToList();

        return result;
    }

    public async Task<InventorySerialLocationDto> GetSerialLocationAsync(
        int inventoryDefinitionId,
        string serialCode,
        CancellationToken cancellationToken = default)
    {
        var code = (serialCode ?? string.Empty).Trim();
        _logger.LogInformation(
            "[SerialLocation] START inventoryDefinitionId={InventoryDefinitionId} serialCode={SerialCode}",
            inventoryDefinitionId,
            code);

        if (inventoryDefinitionId <= 0 || code.Length == 0)
        {
            _logger.LogInformation(
                "[SerialLocation] REJECT invalid input inventoryDefinitionId={InventoryDefinitionId} serialCode={SerialCode}",
                inventoryDefinitionId,
                code);
            throw new ValidationException("יש להזין קוד סידורי לחיפוש");
        }

        var def = await _db.InventoryDefinitions.AsNoTracking()
            .Include(d => d.SerialCodes)
            .FirstOrDefaultAsync(d => d.Id == inventoryDefinitionId && d.IsActive, cancellationToken)
            ?? throw new NotFoundException("פריט המלאי לא נמצא");

        _logger.LogInformation(
            "[SerialLocation] Inventory definition FOUND id={DefinitionId} displayName={DisplayName} serialUnitCount={SerialUnitCount}",
            def.Id,
            def.DisplayName,
            def.SerialCodes.Count);

        var serial = def.SerialCodes.FirstOrDefault(s =>
            string.Equals(s.SerialCode, code, StringComparison.OrdinalIgnoreCase));

        if (serial is null)
        {
            _logger.LogInformation(
                "[SerialLocation] Serial code NOT REGISTERED for definition id={DefinitionId} displayName={DisplayName} requestedCode={SerialCode}",
                def.Id,
                def.DisplayName,
                code);

            var unregistered = new InventorySerialLocationDto
            {
                InventoryDefinitionId = def.Id,
                Label = def.DisplayName,
                SerialCode = code,
                IsRegistered = false,
                IsInWarehouse = true
            };
            LogSerialLocationDto("RETURN unregistered", unregistered);
            return unregistered;
        }

        _logger.LogInformation(
            "[SerialLocation] Serial unit FOUND code={SerialCode} physicalStatus={PhysicalStatus} mixerId={MixerId}",
            serial.SerialCode,
            serial.PhysicalStatus,
            serial.MixerId);

        var holder = await ResolveSerialHolderAsync(def, serial, code, cancellationToken);
        var missing = holder is null
            ? await FindMissingHolderAsync(def.Id, code, cancellationToken)
            : null;
        var snapshot = holder ?? missing;

        _logger.LogInformation(
            "[SerialLocation] Holder resolution activeLoan={ActiveLoanFound} missingRecord={MissingFound} holderOrderId={HolderOrderId} missingCustomer={MissingCustomer}",
            holder is not null,
            missing is not null,
            holder?.OrderId,
            missing?.CustomerName ?? "(null)");

        var response = new InventorySerialLocationDto
        {
            InventoryDefinitionId = def.Id,
            Label = def.DisplayName,
            SerialCode = serial.SerialCode,
            IsRegistered = true,
            IsInWarehouse = holder is null
                && missing is null
                && serial.PhysicalStatus == AccessorySerialPhysicalStatus.InWarehouse,
            IsMissing = holder is null
                && (missing is not null || serial.PhysicalStatus == AccessorySerialPhysicalStatus.Missing),
            OrderId = holder?.OrderId > 0 ? holder.OrderId : null,
            CustomerName = snapshot?.CustomerName,
            Phone = snapshot?.Phone,
            Phone2 = snapshot?.Phone2,
            Address = snapshot?.Address,
            Deposit = snapshot?.Deposit ?? holder?.Deposit,
            Notes = snapshot?.Notes ?? holder?.Notes,
            LoanDate = snapshot?.LoanDate
        };

        LogSerialLocationDto("RETURN", response);
        return response;
    }

    public async Task SetPhysicalStatusAsync(
        int inventoryDefinitionId,
        string serialCode,
        AccessorySerialPhysicalStatus status,
        CancellationToken cancellationToken = default)
    {
        var entity = await RequireActiveAsync(inventoryDefinitionId, cancellationToken);
        var code = (serialCode ?? string.Empty).Trim();
        if (!SetSerialStatus(entity, code, status))
        {
            throw new ValidationException("קוד הפריט לא נמצא במלאי");
        }

        await _repository.SaveChangesAsync(cancellationToken);
    }

    // --- helpers ---

    private async Task<List<InventoryDefinitionDto>> BuildAllDtosAsync(CancellationToken cancellationToken)
    {
        // Repair leftover MixerId after a kit row was removed without clearing the FK
        // (so admin UI no longer marks those accessories as תפוס).
        await HealOrphanedAccessoryMixerLinksAsync(cancellationToken);
        // Reset cascade-only LoanedOut units that are not on any active order line.
        await HealStaleLoanedOutWithoutOrderNoteAsync(cancellationToken);

        var rows = await _repository.GetAllWithSerialsOrderedAsync(cancellationToken);
        var missingByKey = await LoadUnresolvedMissingByKeyAsync(cancellationToken);
        var missingByDefinition = await LoadUnresolvedMissingByDefinitionAsync(cancellationToken);
        var loanHolders = await LoadActiveLoanHoldersByDefinitionAsync(cancellationToken);
        var mixerSerialCodes = await LoadMixerSerialCodesAsync(rows, cancellationToken);
        return rows.Select(r => ToDto(r, missingByKey, missingByDefinition, loanHolders, mixerSerialCodes)).ToList();
    }

    /// <summary>
    /// Clears <see cref="InventorySerialCode.MixerId"/> when no matching mixer kit row remains.
    /// </summary>
    private async Task HealOrphanedAccessoryMixerLinksAsync(CancellationToken cancellationToken)
    {
        var attachedSerials = await _db.InventorySerialCodes
            .Where(s => s.MixerId != null)
            .ToListAsync(cancellationToken);

        if (attachedSerials.Count == 0)
        {
            return;
        }

        var mixerIds = attachedSerials
            .Select(s => s.MixerId!.Value)
            .Distinct()
            .ToList();

        var mixerCodeById = await _db.InventorySerialCodes
            .AsNoTracking()
            .Where(s => mixerIds.Contains(s.Id))
            .Select(s => new { s.Id, Code = s.SerialCode.Trim() })
            .ToDictionaryAsync(s => s.Id, s => s.Code, cancellationToken);

        var kitKeys = await _db.EquipmentDefaultAccessories
            .AsNoTracking()
            .Where(e => e.ParentEquipmentType == LoanedEquipmentType.Mixer
                        && e.InventoryDefinitionId != null)
            .Select(e => new
            {
                DefinitionId = e.InventoryDefinitionId!.Value,
                AccessoryCode = e.AccessorySerialCode.Trim().ToLower(),
                ParentCode = e.ParentSerialCode.Trim().ToLower()
            })
            .ToListAsync(cancellationToken);

        var kitSet = new HashSet<string>(
            kitKeys.Select(k => $"{k.DefinitionId}|{k.AccessoryCode}|{k.ParentCode}"),
            StringComparer.Ordinal);

        var changed = false;
        foreach (var serial in attachedSerials)
        {
            if (!mixerCodeById.TryGetValue(serial.MixerId!.Value, out var parentCode)
                || parentCode.Length == 0)
            {
                serial.MixerId = null;
                changed = true;
                continue;
            }

            var key =
                $"{serial.InventoryDefinitionId}|{serial.SerialCode.Trim().ToLowerInvariant()}|{parentCode.ToLowerInvariant()}";
            if (!kitSet.Contains(key))
            {
                serial.MixerId = null;
                changed = true;
            }
        }

        if (changed)
        {
            await _db.SaveChangesAsync(cancellationToken);
        }
    }

    /// <summary>
    /// Clears <see cref="AccessorySerialPhysicalStatus.LoanedOut"/> (and live MixerId) when the
    /// serial has no unreturned note on a live (non-cancelled, non-deleted) order — fixes cascade
    /// ghosts and soft-deleted orders that otherwise keep inventory marked as taken.
    /// </summary>
    private async Task HealStaleLoanedOutWithoutOrderNoteAsync(CancellationToken cancellationToken)
    {
        var loanedSerials = await _db.InventorySerialCodes
            .Where(s => s.PhysicalStatus == AccessorySerialPhysicalStatus.LoanedOut)
            .ToListAsync(cancellationToken);

        if (loanedSerials.Count == 0)
        {
            return;
        }

        var lookup = await LoadCatalogDefinitionLookupAsync(cancellationToken);
        var activeNotes = await (
            from le in _db.OrderLoanedEquipments.AsNoTracking()
            join order in _db.Orders.AsNoTracking() on le.OrderId equals order.Id
            join note in _db.LoanedEquipmentNotes.AsNoTracking() on le.Id equals note.OrderLoanedEquipmentId
            where !order.IsCancelled
                  && !order.IsDeleted
                  && note.Content != null && note.Content != ""
                  && !note.IsReturned
            select new
            {
                le.InventoryDefinitionId,
                le.LoanedEquipmentType,
                le.CustomItemName,
                Code = note.Content!
            }).ToListAsync(cancellationToken);

        var activeKeys = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var row in activeNotes)
        {
            var definitionId = ResolveInventoryDefinitionId(
                row.InventoryDefinitionId,
                row.LoanedEquipmentType,
                row.CustomItemName,
                lookup);
            if (definitionId is not int defId)
            {
                continue;
            }

            var code = row.Code.Trim();
            if (code.Length > 0)
            {
                activeKeys.Add($"{defId}|{code}");
            }
        }

        var changed = false;
        foreach (var serial in loanedSerials)
        {
            var key = $"{serial.InventoryDefinitionId}|{serial.SerialCode.Trim()}";
            if (activeKeys.Contains(key))
            {
                continue;
            }

            serial.PhysicalStatus = AccessorySerialPhysicalStatus.InWarehouse;
            if (serial.MixerId is not null)
            {
                serial.MixerId = null;
            }

            changed = true;
        }

        if (changed)
        {
            await _db.SaveChangesAsync(cancellationToken);
        }
    }

    private async Task<InventoryDefinitionDto> ToDtoAsync(
        InventoryDefinition entity,
        CancellationToken cancellationToken)
    {
        var missingByKey = await LoadUnresolvedMissingByKeyAsync(cancellationToken);
        var missingByDefinition = await LoadUnresolvedMissingByDefinitionAsync(cancellationToken);
        var loanHolders = await LoadActiveLoanHoldersByDefinitionAsync(cancellationToken);
        var mixerSerialCodes = await LoadMixerSerialCodesAsync([entity], cancellationToken);
        return ToDto(entity, missingByKey, missingByDefinition, loanHolders, mixerSerialCodes);
    }

    private async Task<IReadOnlyDictionary<int, string>> LoadMixerSerialCodesAsync(
        IEnumerable<InventoryDefinition> definitions,
        CancellationToken cancellationToken)
    {
        var mixerIds = definitions
            .SelectMany(d => d.SerialCodes)
            .Where(s => s.MixerId != null)
            .Select(s => s.MixerId!.Value)
            .Distinct()
            .ToList();
        if (mixerIds.Count == 0)
        {
            return new Dictionary<int, string>();
        }

        return await _db.InventorySerialCodes.AsNoTracking()
            .Where(s => mixerIds.Contains(s.Id))
            .ToDictionaryAsync(s => s.Id, s => s.SerialCode, cancellationToken);
    }

    private async Task<InventoryDefinition> RequireActiveAsync(int id, CancellationToken cancellationToken) =>
        await _repository.GetByIdWithSerialsAsync(id, cancellationToken)
        ?? throw new NotFoundException("פריט המלאי לא נמצא");

    private static string ValidateDisplayName(string? raw, int? excludeId)
    {
        var displayName = (raw ?? string.Empty).Trim();
        if (string.IsNullOrEmpty(displayName))
        {
            throw new ValidationException("יש להזין שם פריט");
        }

        if (displayName.Length > 200)
        {
            throw new ValidationException("שם הפריט ארוך מדי");
        }

        return displayName;
    }

    internal static List<string> ResolveSerialCodes(int quantity, IEnumerable<string>? rawCodes)
    {
        if (quantity <= 0)
        {
            return NormalizeExplicitCodes(rawCodes);
        }

        return BuildSerialCodes(quantity, rawCodes);
    }

    internal static List<string> BuildSerialCodes(int quantity, IEnumerable<string>? rawCodes)
    {
        if (quantity <= 0)
        {
            return [];
        }

        var provided = (rawCodes ?? []).Take(quantity).Select(c => (c ?? string.Empty).Trim()).ToList();
        while (provided.Count < quantity)
        {
            provided.Add(string.Empty);
        }

        var used = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var result = new List<string>(quantity);
        var next = 1;

        foreach (var raw in provided)
        {
            string code;
            if (raw.Length > 0)
            {
                if (raw.Length > 100)
                {
                    throw new ValidationException($"קוד פריט ארוך מדי: {raw}");
                }

                if (!used.Add(raw))
                {
                    throw new ValidationException($"קוד פריט כפול: {raw}");
                }

                code = raw;
            }
            else
            {
                while (!used.Add(next.ToString()))
                {
                    next++;
                }

                code = next.ToString();
                next++;
            }

            result.Add(code);
        }

        return result;
    }

    private static List<string> NormalizeExplicitCodes(IEnumerable<string>? rawCodes)
    {
        var result = new List<string>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var raw in rawCodes ?? [])
        {
            var trimmed = (raw ?? string.Empty).Trim();
            if (trimmed.Length == 0)
            {
                continue;
            }

            if (trimmed.Length > 100)
            {
                throw new ValidationException($"קוד פריט ארוך מדי: {trimmed}");
            }

            if (!seen.Add(trimmed))
            {
                throw new ValidationException($"קוד פריט כפול: {trimmed}");
            }

            result.Add(trimmed);
        }

        return result;
    }

    private static void ReplaceSerialCollection(InventoryDefinition entity, List<string> codes)
    {
        var priorStatus = entity.SerialCodes
            .Where(s => s.SerialCode.Trim().Length > 0)
            .GroupBy(s => s.SerialCode.Trim(), StringComparer.OrdinalIgnoreCase)
            .ToDictionary(g => g.Key, g => g.First().PhysicalStatus, StringComparer.OrdinalIgnoreCase);

        entity.SerialCodes.Clear();
        foreach (var code in codes)
        {
            entity.SerialCodes.Add(new InventorySerialCode
            {
                SerialCode = code,
                PhysicalStatus = priorStatus.TryGetValue(code, out var status)
                    ? status
                    : AccessorySerialPhysicalStatus.InWarehouse
            });
        }
    }

    private async Task<List<(int DefinitionId, OrderLoanedEquipmentDto Item)>> ResolveCatalogLinesAsync(
        IReadOnlyCollection<OrderLoanedEquipmentDto> items,
        CancellationToken cancellationToken)
    {
        var result = new List<(int, OrderLoanedEquipmentDto)>();
        var namesToResolve = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var item in items ?? [])
        {
            if (item.Quantity <= 0)
            {
                continue;
            }

            // Prefer explicit catalog id even when a client wrongly flagged IsCustomItem.
            if (item.InventoryDefinitionId is int id and > 0)
            {
                result.Add((id, item));
                continue;
            }

            if (item.LoanedEquipmentType is LoanedEquipmentType type)
            {
                namesToResolve.Add(LoanedEquipmentTypeLabels.GetLabel(type));
            }

            if (!string.IsNullOrWhiteSpace(item.CustomItemName))
            {
                namesToResolve.Add(item.CustomItemName.Trim());
            }
        }

        if (namesToResolve.Count == 0)
        {
            return result;
        }

        var catalogRows = await _db.InventoryDefinitions.AsNoTracking()
            .Where(d => d.IsActive)
            .Select(d => new { d.Id, d.DisplayName })
            .ToListAsync(cancellationToken);

        var byName = catalogRows
            .GroupBy(d => d.DisplayName.Trim(), StringComparer.OrdinalIgnoreCase)
            .ToDictionary(g => g.Key, g => g.First().Id, StringComparer.OrdinalIgnoreCase);

        foreach (var item in items ?? [])
        {
            if (item.Quantity <= 0 || item.InventoryDefinitionId is int and > 0)
            {
                continue;
            }

            var candidates = new List<string>();
            if (item.LoanedEquipmentType is LoanedEquipmentType type)
            {
                candidates.Add(LoanedEquipmentTypeLabels.GetLabel(type));
            }

            var customName = (item.CustomItemName ?? string.Empty).Trim();
            if (customName.Length > 0)
            {
                candidates.Add(customName);
            }

            foreach (var name in candidates)
            {
                if (byName.TryGetValue(name, out var id))
                {
                    result.Add((id, item));
                    break;
                }
            }
        }

        return result;
    }

    private static List<(string Code, bool IsReturned)> ExtractSelectedCodes(OrderLoanedEquipmentDto item) =>
        (item.Notes ?? [])
            .OrderBy(n => n.Ordinal)
            .Select(n => ((n.Content ?? string.Empty).Trim(), n.IsReturned))
            .Where(n => n.Item1.Length > 0)
            .ToList();

    private async Task<Dictionary<int, InventoryDefinition>> LoadDefinitionsByIdsAsync(
        IReadOnlyCollection<int> ids,
        bool tracked,
        CancellationToken cancellationToken)
    {
        var idList = ids.Distinct().ToList();
        if (idList.Count == 0)
        {
            return new Dictionary<int, InventoryDefinition>();
        }

        IQueryable<InventoryDefinition> query = tracked
            ? _db.InventoryDefinitions.Include(d => d.SerialCodes)
            : _db.InventoryDefinitions.AsNoTracking().Include(d => d.SerialCodes);

        var rows = await query.Where(d => d.IsActive && idList.Contains(d.Id)).ToListAsync(cancellationToken);
        return rows.ToDictionary(d => d.Id);
    }

    private async Task<Dictionary<int, HashSet<string>>> GetAssignedCodesForOrderAsync(
        int orderId,
        CancellationToken cancellationToken)
    {
        // Include returned and unreturned notes: updating an order must never treat its own
        // existing codes (including "לא הוחזר" / "הוחזר") as occupied by another loan.
        // Include IsCustomItem rows: legacy quick-loan saved catalog accessories as custom
        // with CustomItemName = display name. ResolveInventoryDefinitionId maps those back.
        var rows = await (
            from le in _db.OrderLoanedEquipments.AsNoTracking()
            join note in _db.LoanedEquipmentNotes.AsNoTracking() on le.Id equals note.OrderLoanedEquipmentId
            where le.OrderId == orderId
                  && note.Content != null && note.Content != ""
            select new
            {
                le.InventoryDefinitionId,
                le.LoanedEquipmentType,
                le.CustomItemName,
                le.IsCustomItem,
                Code = note.Content!
            }
        ).ToListAsync(cancellationToken);

        var lookup = await LoadCatalogDefinitionLookupAsync(cancellationToken);
        var mappedPairs = new List<(int DefinitionId, string Code)>();
        foreach (var r in rows)
        {
            // Index under every plausible catalog id so DTO InventoryDefinitionId matches
            // even when the stored line resolves via type/name to a different key.
            foreach (var defId in CandidateInventoryDefinitionIds(
                         r.InventoryDefinitionId,
                         r.LoanedEquipmentType,
                         r.CustomItemName,
                         lookup))
            {
                mappedPairs.Add((defId, r.Code));
            }
        }

        // Notes actually stored on the order only. Kit links are not ownership:
        // an accessory is exempt on update only when this order has its own note,
        // or validation separately ignores occupancy inherited from a mixer in the payload.
        return GroupCodesByDefinitionId(mappedPairs);
    }

    /// <summary>Every non-empty serial note on the order (returned + unreturned), ignoring catalog id.</summary>
    private async Task<HashSet<string>> GetAllSerialCodesOnOrderAsync(
        int orderId,
        CancellationToken cancellationToken)
    {
        var raw = await (
            from le in _db.OrderLoanedEquipments.AsNoTracking()
            join note in _db.LoanedEquipmentNotes.AsNoTracking() on le.Id equals note.OrderLoanedEquipmentId
            where le.OrderId == orderId
                  && note.Content != null && note.Content != ""
            select note.Content!
        ).ToListAsync(cancellationToken);

        return raw
            .Select(c => c.Trim())
            .Where(c => c.Length > 0)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
    }

    /// <summary>
    /// All catalog ids that might identify this loaned line — stamped id, resolved id, type, and name.
    /// Used so same-order reserved codes match validation keyed by the client's InventoryDefinitionId.
    /// </summary>
    private static IEnumerable<int> CandidateInventoryDefinitionIds(
        int? inventoryDefinitionId,
        LoanedEquipmentType? loanedEquipmentType,
        string? customItemName,
        (
            Dictionary<int, int> ById,
            Dictionary<LoanedEquipmentType, int> ByType,
            Dictionary<string, int> ByName) lookup)
    {
        var seen = new HashSet<int>();
        void TryAdd(int? id)
        {
            if (id is int value && value > 0)
            {
                seen.Add(value);
            }
        }

        TryAdd(inventoryDefinitionId);
        TryAdd(ResolveInventoryDefinitionId(
            inventoryDefinitionId,
            loanedEquipmentType,
            customItemName,
            lookup));

        if (loanedEquipmentType is LoanedEquipmentType type
            && lookup.ByType.TryGetValue(type, out var byTypeId))
        {
            TryAdd(byTypeId);
        }

        var name = (customItemName ?? string.Empty).Trim();
        if (name.Length > 0 && lookup.ByName.TryGetValue(name, out var byNameId))
        {
            TryAdd(byNameId);
        }

        return seen;
    }

    private async Task<Dictionary<int, HashSet<string>>> GetAssignedCodesForOrdersAsync(
        IReadOnlyCollection<int> orderIds,
        CancellationToken cancellationToken)
    {
        var ids = orderIds.Where(id => id > 0).Distinct().ToList();
        if (ids.Count == 0)
        {
            return new Dictionary<int, HashSet<string>>();
        }

        var merged = new Dictionary<int, HashSet<string>>();
        foreach (var orderId in ids)
        {
            var forOrder = await GetAssignedCodesForOrderAsync(orderId, cancellationToken);
            foreach (var (definitionId, codes) in forOrder)
            {
                if (!merged.TryGetValue(definitionId, out var existing))
                {
                    existing = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                    merged[definitionId] = existing;
                }
                existing.UnionWith(codes);
            }
        }

        return merged;
    }

    private async Task<Dictionary<int, HashSet<string>>> GetActiveAssignedCodesAsync(
        IReadOnlySet<int>? excludeOrderIds,
        CancellationToken cancellationToken,
        bool includeMixerCascade = true)
    {
        // Do not filter IsCustomItem: quick-loan historically persisted catalog units
        // (e.g. Mixer #90) as custom lines with CustomItemName only.
        var query =
            from le in _db.OrderLoanedEquipments.AsNoTracking()
            join order in _db.Orders.AsNoTracking() on le.OrderId equals order.Id
            join note in _db.LoanedEquipmentNotes.AsNoTracking() on le.Id equals note.OrderLoanedEquipmentId
            where !order.IsCancelled
                  && !order.IsDeleted
                  && note.Content != null && note.Content != ""
                  && !note.IsReturned
            select new
            {
                le.OrderId,
                le.InventoryDefinitionId,
                le.LoanedEquipmentType,
                le.CustomItemName,
                le.IsCustomItem,
                Code = note.Content!
            };

        if (excludeOrderIds is { Count: > 0 })
        {
            query = query.Where(row => !excludeOrderIds.Contains(row.OrderId));
        }

        var rows = await query.ToListAsync(cancellationToken);
        var lookup = await LoadCatalogDefinitionLookupAsync(cancellationToken);

        _logger.LogInformation(
            "[SerialAvailability] GetActiveAssignedCodes rawUnreturnedNotes={Count} excludeOrderIds=[{ExcludeOrderIds}]",
            rows.Count,
            excludeOrderIds is null ? string.Empty : string.Join(",", excludeOrderIds));

        var mappedPairs = new List<(int DefinitionId, string Code)>();
        foreach (var r in rows)
        {
            var resolvedId = ResolveInventoryDefinitionId(
                r.InventoryDefinitionId,
                r.LoanedEquipmentType,
                r.CustomItemName,
                lookup);
            if (resolvedId is not int defId || defId <= 0)
            {
                _logger.LogWarning(
                    "[SerialAvailability] GetActiveAssignedCodes UNMAPPED → NOT in taken list. OrderId={OrderId} InventoryDefinitionId={RawDefId} Type={Type} CustomName={Custom} IsCustom={IsCustom} Code={Code}",
                    r.OrderId,
                    r.InventoryDefinitionId,
                    r.LoanedEquipmentType?.ToString() ?? "(null)",
                    r.CustomItemName ?? "(null)",
                    r.IsCustomItem,
                    r.Code);
                continue;
            }

            _logger.LogInformation(
                "[SerialAvailability] GetActiveAssignedCodes TAKEN OrderId={OrderId} DefinitionId={DefId} Code={Code} (rawDefId={RawDefId} type={Type} isCustom={IsCustom})",
                r.OrderId,
                defId,
                r.Code.Trim(),
                r.InventoryDefinitionId,
                r.LoanedEquipmentType?.ToString() ?? "(null)",
                r.IsCustomItem);
            mappedPairs.Add((defId, r.Code));
        }

        var result = GroupCodesByDefinitionId(mappedPairs);
        if (includeMixerCascade)
        {
            await EnrichActiveAssignedFromAttachedMixersAsync(result, cancellationToken);
        }

        _logger.LogInformation(
            "[SerialAvailability] GetActiveAssignedCodes FINAL taken map (after kit cascade)={Taken}",
            FormatTakenMap(result));
        return result;
    }

    private async Task<(
        Dictionary<int, int> ById,
        Dictionary<LoanedEquipmentType, int> ByType,
        Dictionary<string, int> ByName)> LoadCatalogDefinitionLookupAsync(
        CancellationToken cancellationToken)
    {
        var defs = await _db.InventoryDefinitions.AsNoTracking()
            .Where(d => d.IsActive)
            .Select(d => new { d.Id, d.DisplayName })
            .ToListAsync(cancellationToken);

        var byId = defs.ToDictionary(d => d.Id, d => d.Id);
        var byName = defs
            .GroupBy(d => d.DisplayName.Trim(), StringComparer.OrdinalIgnoreCase)
            .ToDictionary(g => g.Key, g => g.First().Id, StringComparer.OrdinalIgnoreCase);
        var byType = new Dictionary<LoanedEquipmentType, int>();
        foreach (LoanedEquipmentType type in Enum.GetValues<LoanedEquipmentType>())
        {
            var label = LoanedEquipmentTypeLabels.GetLabel(type);
            if (byName.TryGetValue(label, out var id))
            {
                byType[type] = id;
            }
        }

        return (byId, byType, byName);
    }

    private async Task<int?> ResolveMixerDefinitionIdAsync(CancellationToken cancellationToken)
    {
        var lookup = await LoadCatalogDefinitionLookupAsync(cancellationToken);
        return lookup.ByType.TryGetValue(LoanedEquipmentType.Mixer, out var id) ? id : null;
    }

    /// <summary>
    /// Accessory codes that are taken only because their <c>MixerId</c> points at a mixer
    /// serial loaned on some other live order. Direct notes are not included.
    /// </summary>
    private async Task<Dictionary<int, HashSet<string>>> InheritedMixerOccupancyAsync(
        Dictionary<int, HashSet<string>> directByDef,
        CancellationToken cancellationToken)
    {
        var seed = directByDef.ToDictionary(
            pair => pair.Key,
            pair => new HashSet<string>(pair.Value, StringComparer.OrdinalIgnoreCase));
        await EnrichActiveAssignedFromAttachedMixersAsync(seed, cancellationToken);

        var inherited = new Dictionary<int, HashSet<string>>();
        foreach (var (definitionId, codes) in seed)
        {
            directByDef.TryGetValue(definitionId, out var direct);
            foreach (var code in codes)
            {
                if (direct is not null && direct.Contains(code))
                {
                    continue;
                }

                AddActiveAssignedCode(inherited, definitionId, code);
            }
        }

        return inherited;
    }

    private async Task EnrichActiveAssignedFromAttachedMixersAsync(
        Dictionary<int, HashSet<string>> activeByDef,
        CancellationToken cancellationToken)
    {
        if (activeByDef.Count == 0)
        {
            _logger.LogInformation(
                "[SerialAvailability] KitCascade SKIP — no active assigned codes to cascade from");
            return;
        }

        var mixerDefinitionId = await ResolveMixerDefinitionIdAsync(cancellationToken);
        if (mixerDefinitionId is not int mixerDefId)
        {
            _logger.LogInformation(
                "[SerialAvailability] KitCascade SKIP — no mixer catalog definition");
            return;
        }

        var attached = await _db.InventorySerialCodes.AsNoTracking()
            .Where(s => s.MixerId != null)
            .Select(s => new
            {
                s.InventoryDefinitionId,
                s.SerialCode,
                MixerId = s.MixerId!.Value
            })
            .ToListAsync(cancellationToken);

        if (attached.Count > 0)
        {
            var mixerIds = attached.Select(a => a.MixerId).Distinct().ToList();
            var mixers = await _db.InventorySerialCodes.AsNoTracking()
                .Where(s => mixerIds.Contains(s.Id))
                .Select(s => new { s.Id, s.InventoryDefinitionId, s.SerialCode })
                .ToListAsync(cancellationToken);
            var mixerById = mixers.ToDictionary(m => m.Id);

            foreach (var row in attached)
            {
                if (!mixerById.TryGetValue(row.MixerId, out var mixer))
                {
                    continue;
                }

                if (mixer.InventoryDefinitionId != mixerDefId)
                {
                    continue;
                }

                if (!activeByDef.TryGetValue(mixer.InventoryDefinitionId, out var mixerCodes)
                    || !mixerCodes.Contains(mixer.SerialCode.Trim()))
                {
                    continue;
                }

                _logger.LogInformation(
                    "[SerialAvailability] KitCascade MixerId-link → TAKEN accessoryDefId={DefId} code={Code} because mixer defId={MixerDefId} code={MixerCode} is loaned",
                    row.InventoryDefinitionId,
                    row.SerialCode.Trim(),
                    mixer.InventoryDefinitionId,
                    mixer.SerialCode.Trim());
                AddActiveAssignedCode(activeByDef, row.InventoryDefinitionId, row.SerialCode);
            }
        }

        // Do not mark accessories taken from EquipmentDefaultAccessories alone — the kit is a
        // default template. Only a live MixerId means the unit is currently traveling with the mixer.
    }

    private static string FormatTakenMap(IReadOnlyDictionary<int, HashSet<string>> map)
    {
        if (map.Count == 0)
        {
            return "(empty)";
        }

        return string.Join(
            " | ",
            map.OrderBy(kv => kv.Key)
                .Select(kv => $"defId={kv.Key}:[{string.Join(",", kv.Value.OrderBy(c => c))}]"));
    }

    private static void AddActiveAssignedCode(
        Dictionary<int, HashSet<string>> activeByDef,
        int definitionId,
        string serialCode)
    {
        var code = (serialCode ?? string.Empty).Trim();
        if (definitionId <= 0 || code.Length == 0)
        {
            return;
        }

        if (!activeByDef.TryGetValue(definitionId, out var codes))
        {
            codes = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            activeByDef[definitionId] = codes;
        }

        codes.Add(code);
    }

    private async Task<Dictionary<int, Dictionary<string, InventoryHolderDto>>> LoadActiveLoanHoldersByDefinitionAsync(
        CancellationToken cancellationToken)
    {
        var lookup = await LoadCatalogDefinitionLookupAsync(cancellationToken);

        var rows = await (
            from le in _db.OrderLoanedEquipments.AsNoTracking()
            join order in _db.Orders.AsNoTracking() on le.OrderId equals order.Id
            join note in _db.LoanedEquipmentNotes.AsNoTracking() on le.Id equals note.OrderLoanedEquipmentId
            where !order.IsCancelled
                  && !order.IsDeleted
                  && note.Content != null && note.Content != ""
                  && !note.IsReturned
            select new
            {
                le.InventoryDefinitionId,
                le.LoanedEquipmentType,
                le.CustomItemName,
                Code = note.Content!,
                order.Id,
                order.CustomerName,
                order.Phone,
                order.Address,
                LoanDate = _db.OrderShifts.Where(s => s.OrderId == order.Id).OrderBy(s => s.OrderDate)
                    .Select(s => (DateOnly?)s.OrderDate).FirstOrDefault()
            }).ToListAsync(cancellationToken);

        var result = new Dictionary<int, Dictionary<string, InventoryHolderDto>>();
        foreach (var row in rows)
        {
            var code = row.Code.Trim();
            if (code.Length == 0)
            {
                continue;
            }

            var definitionId = ResolveInventoryDefinitionId(
                row.InventoryDefinitionId,
                row.LoanedEquipmentType,
                row.CustomItemName,
                lookup);
            if (definitionId is null)
            {
                continue;
            }

            if (!result.TryGetValue(definitionId.Value, out var byCode))
            {
                byCode = new Dictionary<string, InventoryHolderDto>(StringComparer.OrdinalIgnoreCase);
                result[definitionId.Value] = byCode;
            }

            byCode.TryAdd(code, new InventoryHolderDto
            {
                SerialCode = code,
                Status = AccessorySerialPhysicalStatus.LoanedOut,
                StatusLabel = AggregateStatusLabel(AccessorySerialPhysicalStatus.LoanedOut),
                CustomerName = row.CustomerName,
                Phone = row.Phone,
                Address = row.Address,
                EventDate = row.LoanDate,
                OrderId = row.Id
            });
        }

        // Holders come only from unreturned order notes — do not invent ghost holders from
        // MixerId / kit cascade (that made accessories look loaned to an order they are not on).
        return result;
    }

    private async Task<SerialHolderSnapshot?> ResolveSerialHolderAsync(
        InventoryDefinition def,
        InventorySerialCode serial,
        string code,
        CancellationToken cancellationToken)
    {
        _logger.LogInformation(
            "[SerialLocation.ResolveHolder] START definitionId={DefinitionId} displayName={DisplayName} serialCode={SerialCode} physicalStatus={PhysicalStatus}",
            def.Id,
            def.DisplayName,
            code,
            serial.PhysicalStatus);

        var holder = await FindActiveHolderAsync(def.Id, def.DisplayName, code, cancellationToken);
        _logger.LogInformation(
            "[SerialLocation.ResolveHolder] After FindActiveHolderAsync found={Found} orderId={OrderId}",
            holder is not null,
            holder?.OrderId);

        // Do not inherit the parent mixer's order holder — accessories only show as loaned to a
        // customer when they have an unreturned note on that order (same source as the order UI).

        if (holder is null)
        {
            holder = await FindActiveHolderFromLoanMapAsync(def.Id, serial.SerialCode, cancellationToken);
            _logger.LogInformation(
                "[SerialLocation.ResolveHolder] After FindActiveHolderFromLoanMapAsync found={Found} orderId={OrderId}",
                holder is not null,
                holder?.OrderId);
        }

        LogHolderSnapshot("[SerialLocation.ResolveHolder] FINAL", holder);
        return holder;
    }

    private async Task<SerialHolderSnapshot?> FindActiveHolderAsync(
        int inventoryDefinitionId,
        string inventoryDisplayName,
        string serialCode,
        CancellationToken cancellationToken)
    {
        var normalizedCode = (serialCode ?? string.Empty).Trim();
        var catalogName = (inventoryDisplayName ?? string.Empty).Trim();
        _logger.LogInformation(
            "[SerialLocation.FindActiveHolder] START inventoryDefinitionId={InventoryDefinitionId} displayName={DisplayName} serialCode={SerialCode}",
            inventoryDefinitionId,
            catalogName,
            normalizedCode);

        if (normalizedCode.Length == 0)
        {
            _logger.LogInformation("[SerialLocation.FindActiveHolder] SKIP empty serial code");
            return null;
        }

        var lookup = await LoadCatalogDefinitionLookupAsync(cancellationToken);

        var candidates = await (
            from le in _db.OrderLoanedEquipments.AsNoTracking()
            join order in _db.Orders.AsNoTracking() on le.OrderId equals order.Id
            join note in _db.LoanedEquipmentNotes.AsNoTracking() on le.Id equals note.OrderLoanedEquipmentId
            where !order.IsCancelled
                  && !order.IsDeleted
                  && note.Content != null && note.Content != ""
                  && !note.IsReturned
            select new
            {
                NoteContent = note.Content!,
                le.InventoryDefinitionId,
                le.LoanedEquipmentType,
                le.CustomItemName,
                le.IsCustomItem,
                order.Id
            }).ToListAsync(cancellationToken);

        _logger.LogInformation(
            "[SerialLocation.FindActiveHolder] Loaded {CandidateCount} active unreturned order notes (all definitions)",
            candidates.Count);

        var serialMatches = candidates
            .Where(candidate =>
                string.Equals(candidate.NoteContent.Trim(), normalizedCode, StringComparison.OrdinalIgnoreCase))
            .ToList();

        _logger.LogInformation(
            "[SerialLocation.FindActiveHolder] Serial code matches={SerialMatchCount} rows={Rows}",
            serialMatches.Count,
            serialMatches.Count == 0
                ? "(none)"
                : string.Join(
                    " | ",
                    serialMatches.Select(match =>
                        $"orderId={match.Id} lineDefId={match.InventoryDefinitionId?.ToString() ?? "null"} type={match.LoanedEquipmentType?.ToString() ?? "null"} customName={match.CustomItemName ?? "null"} isCustom={match.IsCustomItem} note={match.NoteContent.Trim()}")));

        var row = candidates.FirstOrDefault(candidate =>
            string.Equals(candidate.NoteContent.Trim(), normalizedCode, StringComparison.OrdinalIgnoreCase)
            && LineMatchesInventoryDefinition(
                candidate.InventoryDefinitionId,
                candidate.LoanedEquipmentType,
                candidate.CustomItemName,
                candidate.IsCustomItem,
                inventoryDefinitionId,
                catalogName,
                lookup));

        if (row is null)
        {
            _logger.LogInformation(
                "[SerialLocation.FindActiveHolder] NO MATCH for definition id={InventoryDefinitionId} displayName={DisplayName} serialCode={SerialCode} (serialMatches={SerialMatchCount} but none mapped to this definition)",
                inventoryDefinitionId,
                catalogName,
                normalizedCode,
                serialMatches.Count);
            return null;
        }

        _logger.LogInformation(
            "[SerialLocation.FindActiveHolder] MATCH orderId={OrderId} lineDefId={LineDefId} type={Type} customName={CustomName} isCustom={IsCustom}",
            row.Id,
            row.InventoryDefinitionId,
            row.LoanedEquipmentType,
            row.CustomItemName,
            row.IsCustomItem);

        var snapshot = await LoadOrderHolderSnapshotAsync(row.Id, cancellationToken);
        LogHolderSnapshot("[SerialLocation.FindActiveHolder] RETURN", snapshot);
        return snapshot;
    }

    private async Task<SerialHolderSnapshot?> FindActiveHolderFromLoanMapAsync(
        int inventoryDefinitionId,
        string serialCode,
        CancellationToken cancellationToken)
    {
        var normalizedCode = (serialCode ?? string.Empty).Trim();
        _logger.LogInformation(
            "[SerialLocation.FindActiveHolderFromLoanMap] START inventoryDefinitionId={InventoryDefinitionId} serialCode={SerialCode}",
            inventoryDefinitionId,
            normalizedCode);

        if (normalizedCode.Length == 0)
        {
            _logger.LogInformation("[SerialLocation.FindActiveHolderFromLoanMap] SKIP empty serial code");
            return null;
        }

        var holders = await LoadActiveLoanHoldersByDefinitionAsync(cancellationToken);
        if (!holders.TryGetValue(inventoryDefinitionId, out var byCode))
        {
            _logger.LogInformation(
                "[SerialLocation.FindActiveHolderFromLoanMap] NO holders for definition id={InventoryDefinitionId}",
                inventoryDefinitionId);
            return null;
        }

        _logger.LogInformation(
            "[SerialLocation.FindActiveHolderFromLoanMap] Definition has {HolderCount} active holder entries codes=[{Codes}]",
            byCode.Count,
            string.Join(",", byCode.Keys.OrderBy(c => c)));

        if (!byCode.TryGetValue(normalizedCode, out var loan))
        {
            loan = byCode.Values.FirstOrDefault(h =>
                string.Equals(h.SerialCode, normalizedCode, StringComparison.OrdinalIgnoreCase));
        }

        if (loan is null)
        {
            _logger.LogInformation(
                "[SerialLocation.FindActiveHolderFromLoanMap] Serial code NOT in loan map definitionId={InventoryDefinitionId} serialCode={SerialCode}",
                inventoryDefinitionId,
                normalizedCode);
            return null;
        }

        _logger.LogInformation(
            "[SerialLocation.FindActiveHolderFromLoanMap] Loan map entry serialCode={SerialCode} orderId={OrderId} customerName={CustomerName} phone={Phone}",
            loan.SerialCode,
            loan.OrderId,
            loan.CustomerName ?? "(null)",
            loan.Phone ?? "(null)");

        if (loan.OrderId is not int orderId || orderId <= 0)
        {
            _logger.LogInformation(
                "[SerialLocation.FindActiveHolderFromLoanMap] Loan map entry has no valid orderId (orderId={OrderId})",
                loan.OrderId);
            return null;
        }

        var snapshot = await LoadOrderHolderSnapshotAsync(orderId, cancellationToken);
        LogHolderSnapshot("[SerialLocation.FindActiveHolderFromLoanMap] RETURN", snapshot);
        return snapshot;
    }

    private async Task<SerialHolderSnapshot?> LoadOrderHolderSnapshotAsync(
        int orderId,
        CancellationToken cancellationToken)
    {
        _logger.LogInformation(
            "[SerialLocation.LoadOrderHolderSnapshot] START orderId={OrderId}",
            orderId);

        var row = await _db.Orders.AsNoTracking()
            .Where(o => o.Id == orderId && !o.IsCancelled && !o.IsDeleted)
            .Select(o => new
            {
                o.Id,
                o.CustomerName,
                o.Phone,
                o.Phone2,
                o.Address,
                o.DepositOnName,
                o.Notes,
                LoanDate = _db.OrderShifts.Where(s => s.OrderId == o.Id).OrderBy(s => s.OrderDate)
                    .Select(s => (DateOnly?)s.OrderDate).FirstOrDefault()
            })
            .FirstOrDefaultAsync(cancellationToken);

        if (row is null)
        {
            _logger.LogInformation(
                "[SerialLocation.LoadOrderHolderSnapshot] Order NOT FOUND, cancelled, or deleted orderId={OrderId}",
                orderId);
            return null;
        }

        var snapshot = new SerialHolderSnapshot
        {
            OrderId = row.Id,
            CustomerName = row.CustomerName,
            Phone = row.Phone,
            Phone2 = row.Phone2,
            Address = row.Address,
            Deposit = row.DepositOnName,
            Notes = row.Notes,
            LoanDate = row.LoanDate
        };

        LogHolderSnapshot("[SerialLocation.LoadOrderHolderSnapshot] RETURN", snapshot);
        return snapshot;
    }

    private async Task<SerialHolderSnapshot?> FindMissingHolderAsync(
        int inventoryDefinitionId,
        string serialCode,
        CancellationToken cancellationToken)
    {
        var normalizedCode = (serialCode ?? string.Empty).Trim();
        if (normalizedCode.Length == 0)
        {
            return null;
        }

        var rows = await _db.ManualUnreturnedItems.AsNoTracking()
            .Where(m =>
                !m.IsResolved
                && m.InventoryDefinitionId == inventoryDefinitionId
                && m.ItemCode != null
                && m.ItemCode != "")
            .OrderByDescending(m => m.CreatedAt)
            .ToListAsync(cancellationToken);

        var match = rows.FirstOrDefault(row =>
            string.Equals((row.ItemCode ?? string.Empty).Trim(), normalizedCode, StringComparison.OrdinalIgnoreCase));
        if (match is null)
        {
            return null;
        }

        return new SerialHolderSnapshot
        {
            CustomerName = match.CustomerName,
            Phone = match.Phone,
            Address = match.Address,
            LoanDate = DateOnly.FromDateTime(match.CreatedAt.ToUniversalTime())
        };
    }

    private static bool LineMatchesInventoryDefinition(
        int? lineInventoryDefinitionId,
        LoanedEquipmentType? loanedEquipmentType,
        string? customItemName,
        bool isCustomItem,
        int targetInventoryDefinitionId,
        string targetDisplayName,
        (
            Dictionary<int, int> ById,
            Dictionary<LoanedEquipmentType, int> ByType,
            Dictionary<string, int> ByName) lookup)
    {
        if (lineInventoryDefinitionId == targetInventoryDefinitionId)
        {
            return true;
        }

        var resolvedId = ResolveInventoryDefinitionId(
            lineInventoryDefinitionId,
            loanedEquipmentType,
            customItemName,
            lookup);
        if (resolvedId == targetInventoryDefinitionId)
        {
            return true;
        }

        var customName = (customItemName ?? string.Empty).Trim();
        if (customName.Length > 0
            && customName.Equals(targetDisplayName, StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        // Legacy rows: catalog accessories persisted as custom lines (quick-loan / enum-less catalog).
        return isCustomItem
               && customName.Length > 0
               && lookup.ByName.TryGetValue(customName, out var byNameId)
               && byNameId == targetInventoryDefinitionId;
    }

    private static int? ResolveInventoryDefinitionId(
        int? inventoryDefinitionId,
        LoanedEquipmentType? loanedEquipmentType,
        string? customItemName,
        (
            Dictionary<int, int> ById,
            Dictionary<LoanedEquipmentType, int> ByType,
            Dictionary<string, int> ByName) lookup)
    {
        if (inventoryDefinitionId is int id and > 0 && lookup.ById.ContainsKey(id))
        {
            return id;
        }

        if (loanedEquipmentType is LoanedEquipmentType type && lookup.ByType.TryGetValue(type, out var byTypeId))
        {
            return byTypeId;
        }

        var name = (customItemName ?? string.Empty).Trim();
        if (name.Length > 0 && lookup.ByName.TryGetValue(name, out var byNameId))
        {
            return byNameId;
        }

        return inventoryDefinitionId is int fallback and > 0 ? fallback : null;
    }

    private async Task<Dictionary<int, HashSet<string>>> ExtractAssignedCodesByDefinitionIdAsync(
        IReadOnlyCollection<OrderLoanedEquipmentDto> items,
        CancellationToken cancellationToken)
    {
        var resolved = await ResolveCatalogLinesAsync(items, cancellationToken);
        var result = new Dictionary<int, HashSet<string>>();
        foreach (var (definitionId, item) in resolved)
        {
            if (!result.TryGetValue(definitionId, out var codes))
            {
                codes = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                result[definitionId] = codes;
            }

            foreach (var (code, isReturned) in ExtractSelectedCodes(item))
            {
                if (!isReturned)
                {
                    codes.Add(code);
                }
            }
        }

        return result;
    }

    private async Task<bool> CascadeMixerAttachedStatusAsync(
        IReadOnlyCollection<int> parentSerialIds,
        AccessorySerialPhysicalStatus status,
        IReadOnlyDictionary<int, HashSet<string>>? keepAssignedOnOrder,
        CancellationToken cancellationToken)
    {
        if (parentSerialIds.Count == 0)
        {
            return false;
        }

        var parentIdList = parentSerialIds.Distinct().ToList();
        var parents = await _db.InventorySerialCodes
            .Where(s => parentIdList.Contains(s.Id))
            .Select(s => new { s.Id, s.InventoryDefinitionId, SerialCode = s.SerialCode.Trim() })
            .ToListAsync(cancellationToken);

        if (parents.Count == 0)
        {
            return false;
        }

        // Only a mixer-catalog serial is a kit parent. A microphone or cable that happens
        // to use the same serial text must not receive the mixer's default accessories.
        var mixerDefinitionId = await ResolveMixerDefinitionIdAsync(cancellationToken);
        var mixerParents = mixerDefinitionId is int mixerDefId
            ? parents.Where(p => p.InventoryDefinitionId == mixerDefId).ToList()
            : [];
        if (mixerParents.Count == 0)
        {
            return false;
        }

        var mixerParentIds = mixerParents.Select(p => p.Id).ToHashSet();
        var attachedById = new Dictionary<int, InventorySerialCode>();

        foreach (var serial in await _db.InventorySerialCodes
                     .Where(s => s.MixerId != null && mixerParentIds.Contains(s.MixerId.Value))
                     .ToListAsync(cancellationToken))
        {
            attachedById[serial.Id] = serial;
        }

        // Fallback: kit mappings may exist without MixerId (pre-migration / unsynced rows).
        // Match the exact mixer inventory row. Skip the code when more than one mixer row shares it.
        var parentCodes = mixerParents
            .Where(p => p.SerialCode.Length > 0)
            .Select(p => p.SerialCode)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();

        if (parentCodes.Count > 0)
        {
            var kitRows = await _db.EquipmentDefaultAccessories.AsNoTracking()
                .Where(e => e.ParentEquipmentType == LoanedEquipmentType.Mixer
                            && e.InventoryDefinitionId != null
                            && parentCodes.Contains(e.ParentSerialCode))
                .Select(e => new
                {
                    ParentSerialCode = e.ParentSerialCode.Trim(),
                    DefinitionId = e.InventoryDefinitionId!.Value,
                    AccessorySerialCode = e.AccessorySerialCode.Trim()
                })
                .ToListAsync(cancellationToken);

            if (kitRows.Count > 0)
            {
                var parentIdByCode = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
                foreach (var group in mixerParents
                             .Where(p => p.SerialCode.Length > 0)
                             .GroupBy(p => p.SerialCode, StringComparer.OrdinalIgnoreCase))
                {
                    var ids = group.Select(p => p.Id).Distinct().ToList();
                    if (ids.Count == 1)
                    {
                        parentIdByCode[group.Key] = ids[0];
                    }
                }

                var kitDefIds = kitRows.Select(k => k.DefinitionId).Distinct().ToList();
                var kitCodes = kitRows
                    .Where(k => k.AccessorySerialCode.Length > 0)
                    .Select(k => k.AccessorySerialCode)
                    .Distinct(StringComparer.OrdinalIgnoreCase)
                    .ToList();

                var kitSerials = await _db.InventorySerialCodes
                    .Where(s => kitDefIds.Contains(s.InventoryDefinitionId)
                                && kitCodes.Contains(s.SerialCode))
                    .ToListAsync(cancellationToken);

                var kitLookup = kitSerials
                    .GroupBy(
                        s => $"{s.InventoryDefinitionId}:{s.SerialCode.Trim()}",
                        StringComparer.OrdinalIgnoreCase)
                    .ToDictionary(g => g.Key, g => g.First(), StringComparer.OrdinalIgnoreCase);

                foreach (var kit in kitRows)
                {
                    if (kit.AccessorySerialCode.Length == 0
                        || !parentIdByCode.TryGetValue(kit.ParentSerialCode, out var parentId))
                    {
                        continue;
                    }

                    var key = $"{kit.DefinitionId}:{kit.AccessorySerialCode}";
                    if (!kitLookup.TryGetValue(key, out var accessory))
                    {
                        continue;
                    }

                    // Heal MixerId when unset; never steal an accessory already attached to another mixer.
                    if (accessory.MixerId is int existing && existing != parentId)
                    {
                        continue;
                    }

                    var onCurrentOrder = keepAssignedOnOrder is not null
                        && keepAssignedOnOrder.TryGetValue(accessory.InventoryDefinitionId, out var currentOrderCodes)
                        && currentOrderCodes.Contains(accessory.SerialCode);

                    // Kit rows survive a separate accessory loan. An unattached kit accessory that is
                    // busy elsewhere (loaned / missing / in repair) is skipped — neither re-linked nor
                    // re-statused — until it is returned to the warehouse.
                    if (accessory.MixerId is null
                        && !onCurrentOrder
                        && accessory.PhysicalStatus != AccessorySerialPhysicalStatus.InWarehouse)
                    {
                        continue;
                    }

                    // When cascading LoanedOut, only pull kit accessories that are actually on the
                    // order — otherwise ghosts appear as loaned without an equipment line.
                    if (status == AccessorySerialPhysicalStatus.LoanedOut
                        && keepAssignedOnOrder is not null
                        && (!keepAssignedOnOrder.TryGetValue(accessory.InventoryDefinitionId, out var onOrderCodes)
                            || !onOrderCodes.Contains(accessory.SerialCode)))
                    {
                        continue;
                    }

                    if (accessory.MixerId is null)
                    {
                        accessory.MixerId = parentId;
                    }

                    attachedById[accessory.Id] = accessory;
                }
            }
        }

        if (attachedById.Count == 0)
        {
            return false;
        }

        IReadOnlyDictionary<int, HashSet<string>>? stillAssigned = keepAssignedOnOrder;
        if (status == AccessorySerialPhysicalStatus.InWarehouse && stillAssigned is null)
        {
            stillAssigned = await GetActiveAssignedCodesAsync(excludeOrderIds: null, cancellationToken);
        }

        var changed = false;
        foreach (var serial in attachedById.Values)
        {
            if (status == AccessorySerialPhysicalStatus.InWarehouse
                && stillAssigned is not null
                && stillAssigned.TryGetValue(serial.InventoryDefinitionId, out var keepCodes)
                && keepCodes.Contains(serial.SerialCode))
            {
                continue;
            }

            // LoanedOut cascade: only mark accessories that are on the current order.
            // Attached-but-not-listed units must not look loaned in tracking without an order line.
            if (status == AccessorySerialPhysicalStatus.LoanedOut
                && keepAssignedOnOrder is not null
                && (!keepAssignedOnOrder.TryGetValue(serial.InventoryDefinitionId, out var assignedCodes)
                    || !assignedCodes.Contains(serial.SerialCode)))
            {
                continue;
            }

            var entry = _db.Entry(serial);
            if (entry.Property(s => s.MixerId).IsModified)
            {
                changed = true;
            }

            if (serial.PhysicalStatus == status)
            {
                continue;
            }

            serial.PhysicalStatus = status;
            changed = true;
        }

        return changed;
    }

    /// <summary>
    /// Breaks only the live <see cref="InventorySerialCode.MixerId"/> attachment. The permanent
    /// <see cref="EquipmentDefaultAccessory"/> kit row must never be touched here, so the accessory
    /// auto-attaches again on future mixer loans once it is back in the warehouse.
    /// </summary>
    private static bool DetachAccessoryFromMixer(InventorySerialCode serial)
    {
        if (serial.MixerId is null)
        {
            return false;
        }

        serial.MixerId = null;
        return true;
    }

    /// <summary>
    /// Resolves <see cref="InventorySerialCode.Id"/> values for all assigned codes on the order.
    /// Cascade uses these ids to find accessories where <c>MixerId</c> points at a loaned parent.
    /// </summary>
    private static HashSet<int> ResolveAssignedSerialIds(
        IReadOnlyDictionary<int, InventoryDefinition> definitions,
        IReadOnlyDictionary<int, HashSet<string>> assignedByDefinitionId)
    {
        var result = new HashSet<int>();

        foreach (var (definitionId, codes) in assignedByDefinitionId)
        {
            if (!definitions.TryGetValue(definitionId, out var def))
            {
                continue;
            }

            foreach (var code in codes)
            {
                var serial = FindSerial(def, code);
                if (serial is not null)
                {
                    result.Add(serial.Id);
                }
            }
        }

        return result;
    }

    private static InventorySerialCode? FindSerial(InventoryDefinition definition, string serialCode)
    {
        var code = serialCode.Trim();
        if (code.Length == 0)
        {
            return null;
        }

        return definition.SerialCodes.FirstOrDefault(s =>
            string.Equals(s.SerialCode, code, StringComparison.OrdinalIgnoreCase));
    }

    private static bool SetSerialStatus(
        InventoryDefinition definition,
        string serialCode,
        AccessorySerialPhysicalStatus status)
    {
        var existing = FindSerial(definition, serialCode);
        if (existing is null)
        {
            return false;
        }

        if (existing.PhysicalStatus == status)
        {
            return false;
        }

        existing.PhysicalStatus = status;
        definition.UpdatedAt = DateTime.UtcNow;
        return true;
    }

    private static Dictionary<int, HashSet<string>> GroupCodesByDefinitionId(
        IEnumerable<(int DefinitionId, string Code)> pairs)
    {
        var result = new Dictionary<int, HashSet<string>>();
        foreach (var (definitionId, rawCode) in pairs)
        {
            var code = rawCode.Trim();
            if (code.Length == 0)
            {
                continue;
            }

            if (!result.TryGetValue(definitionId, out var codes))
            {
                codes = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                result[definitionId] = codes;
            }

            codes.Add(code);
        }

        return result;
    }

    private async Task<Dictionary<string, ManualUnreturnedItem>> LoadUnresolvedMissingByKeyAsync(
        CancellationToken cancellationToken)
    {
        var rows = await _db.ManualUnreturnedItems.AsNoTracking()
            .Where(m => !m.IsResolved)
            .OrderByDescending(m => m.CreatedAt)
            .ToListAsync(cancellationToken);

        var result = new Dictionary<string, ManualUnreturnedItem>(StringComparer.OrdinalIgnoreCase);
        foreach (var row in rows)
        {
            var code = (row.ItemCode ?? string.Empty).Trim();
            if (code.Length == 0)
            {
                continue;
            }

            if (row.InventoryDefinitionId is int defId and > 0)
            {
                result.TryAdd($"def:{defId}:{code}", row);
            }

            result.TryAdd($"code:{code}", row);
        }

        return result;
    }

    private async Task<Dictionary<int, List<ManualUnreturnedItem>>> LoadUnresolvedMissingByDefinitionAsync(
        CancellationToken cancellationToken)
    {
        var rows = await _db.ManualUnreturnedItems.AsNoTracking()
            .Where(m => !m.IsResolved && m.InventoryDefinitionId != null)
            .OrderByDescending(m => m.CreatedAt)
            .ToListAsync(cancellationToken);

        return rows.GroupBy(m => m.InventoryDefinitionId!.Value).ToDictionary(g => g.Key, g => g.ToList());
    }

    private static InventoryDefinitionDto ToDto(
        InventoryDefinition entity,
        IReadOnlyDictionary<string, ManualUnreturnedItem>? missingByKey,
        IReadOnlyDictionary<int, List<ManualUnreturnedItem>>? missingByDefinition,
        IReadOnlyDictionary<int, Dictionary<string, InventoryHolderDto>>? loanHolders,
        IReadOnlyDictionary<int, string>? mixerSerialCodes = null)
    {
        var holders = new List<InventoryHolderDto>();
        Dictionary<string, InventoryHolderDto>? holdersByCode = null;
        loanHolders?.TryGetValue(entity.Id, out holdersByCode);
        holdersByCode ??= new Dictionary<string, InventoryHolderDto>(StringComparer.OrdinalIgnoreCase);

        var units = entity.SerialCodes
            .OrderBy(s => s.SerialCode, NumericStringComparer.Instance)
            .Select(s =>
            {
                var code = s.SerialCode;
                var status = s.PhysicalStatus;
                ManualUnreturnedItem? missing = null;
                InventoryHolderDto? loan = null;
                holdersByCode.TryGetValue(code, out loan);

                if (status == AccessorySerialPhysicalStatus.Missing && missingByKey is not null)
                {
                    missingByKey.TryGetValue($"def:{entity.Id}:{code}", out missing);
                    missing ??= missingByKey.GetValueOrDefault($"code:{code}");
                }
                else if (missingByKey is not null
                         && missingByKey.TryGetValue($"def:{entity.Id}:{code}", out var byDef))
                {
                    status = AccessorySerialPhysicalStatus.Missing;
                    missing = byDef;
                    loan = null;
                }
                else if (loan is not null)
                {
                    status = AccessorySerialPhysicalStatus.LoanedOut;
                }
                else if (status == AccessorySerialPhysicalStatus.LoanedOut)
                {
                    // Stale DB flag (soft-deleted order / cascade) with no live holder — treat as free.
                    status = AccessorySerialPhysicalStatus.InWarehouse;
                }

                var mixerId = s.MixerId;
                string? mixerSerialCode = null;
                if (mixerId is int mid
                    && mixerSerialCodes is not null
                    && mixerSerialCodes.TryGetValue(mid, out var mixerCode))
                {
                    mixerSerialCode = mixerCode;
                }

                var unit = BuildSerialUnit(code, status, missing, loan, mixerId, mixerSerialCode);
                // ActiveHolders must match order equipment (notes / missing reports) — do not list
                // cascade-only LoanedOut units that have no customer/order attribution.
                if (status == AccessorySerialPhysicalStatus.Missing
                    || (status == AccessorySerialPhysicalStatus.LoanedOut && loan is not null))
                {
                    holders.Add(ToHolder(unit, loan?.OrderId));
                }

                return unit;
            }).ToList();

        if (missingByDefinition is not null
            && missingByDefinition.TryGetValue(entity.Id, out var defMissing))
        {
            foreach (var missing in defMissing)
            {
                var code = (missing.ItemCode ?? string.Empty).Trim();
                if (code.Length > 0 && holders.Any(h => string.Equals(h.SerialCode, code, StringComparison.OrdinalIgnoreCase)))
                {
                    continue;
                }

                holders.Add(new InventoryHolderDto
                {
                    SerialCode = code.Length > 0 ? code : null,
                    Status = AccessorySerialPhysicalStatus.Missing,
                    StatusLabel = AggregateStatusLabel(AccessorySerialPhysicalStatus.Missing),
                    CustomerName = missing.CustomerName,
                    Phone = missing.Phone,
                    Address = missing.Address,
                    EventDate = DateOnly.FromDateTime(missing.CreatedAt.ToUniversalTime())
                });
            }
        }

        var codes = units.Select(u => u.SerialCode).ToList();
        var aggregate = ResolveAggregateStatus(units, holders);

        return new InventoryDefinitionDto
        {
            Id = entity.Id,
            DisplayName = entity.DisplayName,
            SortOrder = entity.SortOrder,
            TotalQuantity = Math.Max(entity.Quantity, codes.Count),
            SerialCodes = codes,
            SerialUnits = units,
            AggregateStatus = aggregate,
            AggregateStatusLabel = AggregateStatusLabel(aggregate),
            ActiveHolders = holders
        };
    }

    private static AccessorySerialPhysicalStatus ResolveAggregateStatus(
        IReadOnlyCollection<InventorySerialUnitDto> units,
        IReadOnlyCollection<InventoryHolderDto> holders)
    {
        if (holders.Any(h => h.Status == AccessorySerialPhysicalStatus.Missing)
            || units.Any(u => u.PhysicalStatus == AccessorySerialPhysicalStatus.Missing))
        {
            return AccessorySerialPhysicalStatus.Missing;
        }

        if (holders.Any(h => h.Status == AccessorySerialPhysicalStatus.InRepair)
            || units.Any(u => u.PhysicalStatus == AccessorySerialPhysicalStatus.InRepair))
        {
            return AccessorySerialPhysicalStatus.InRepair;
        }

        if (holders.Any(h => h.Status == AccessorySerialPhysicalStatus.LoanedOut)
            || units.Any(u => u.PhysicalStatus == AccessorySerialPhysicalStatus.LoanedOut))
        {
            return AccessorySerialPhysicalStatus.LoanedOut;
        }

        return AccessorySerialPhysicalStatus.InWarehouse;
    }

    private static InventoryHolderDto ToHolder(InventorySerialUnitDto unit, int? orderId) => new()
    {
        SerialCode = unit.SerialCode,
        Status = unit.PhysicalStatus,
        StatusLabel = AggregateStatusLabel(unit.PhysicalStatus),
        CustomerName = unit.HolderCustomerName,
        Phone = unit.HolderPhone,
        Address = unit.HolderAddress,
        EventDate = unit.MarkedMissingAt,
        OrderId = orderId
    };

    private static InventorySerialUnitDto BuildSerialUnit(
        string code,
        AccessorySerialPhysicalStatus status,
        ManualUnreturnedItem? missing,
        InventoryHolderDto? loan,
        int? mixerId = null,
        string? mixerSerialCode = null) => new()
    {
        SerialCode = code,
        PhysicalStatus = status,
        StatusLabel = StatusLabel(status),
        HolderCustomerName = missing?.CustomerName ?? loan?.CustomerName,
        HolderPhone = missing?.Phone ?? loan?.Phone,
        HolderAddress = missing?.Address ?? loan?.Address,
        MarkedMissingAt = missing is not null
            ? DateOnly.FromDateTime(missing.CreatedAt.ToUniversalTime())
            : loan?.EventDate,
        MixerId = mixerId,
        MixerSerialCode = mixerSerialCode
    };

    private static string StatusLabel(AccessorySerialPhysicalStatus status) => status switch
    {
        AccessorySerialPhysicalStatus.LoanedOut => "מושאל",
        AccessorySerialPhysicalStatus.Missing => "מושאל",
        AccessorySerialPhysicalStatus.InRepair => "בתיקון",
        _ => "במלאי"
    };

    private static string AggregateStatusLabel(AccessorySerialPhysicalStatus status) => status switch
    {
        AccessorySerialPhysicalStatus.LoanedOut => "בהשאלה",
        AccessorySerialPhysicalStatus.Missing => "בהשאלה",
        AccessorySerialPhysicalStatus.InRepair => "בתיקון",
        _ => "זמין"
    };

    private void LogHolderSnapshot(string stage, SerialHolderSnapshot? snapshot)
    {
        if (snapshot is null)
        {
            _logger.LogInformation("{Stage} holder=(null)", stage);
            return;
        }

        _logger.LogInformation(
            "{Stage} orderId={OrderId} customerName={CustomerName} phone={Phone} phone2={Phone2} address={Address} deposit={Deposit} notes={Notes} loanDate={LoanDate}",
            stage,
            snapshot.OrderId,
            snapshot.CustomerName ?? "(null)",
            snapshot.Phone ?? "(null)",
            snapshot.Phone2 ?? "(null)",
            snapshot.Address ?? "(null)",
            snapshot.Deposit ?? "(null)",
            snapshot.Notes ?? "(null)",
            snapshot.LoanDate?.ToString("yyyy-MM-dd") ?? "(null)");
    }

    private void LogSerialLocationDto(string stage, InventorySerialLocationDto dto)
    {
        _logger.LogInformation(
            "{Stage} inventoryDefinitionId={InventoryDefinitionId} label={Label} serialCode={SerialCode} isRegistered={IsRegistered} isInWarehouse={IsInWarehouse} isMissing={IsMissing} orderId={OrderId} customerName={CustomerName} phone={Phone} phone2={Phone2} address={Address} deposit={Deposit} notes={Notes} loanDate={LoanDate}",
            stage,
            dto.InventoryDefinitionId,
            dto.Label,
            dto.SerialCode,
            dto.IsRegistered,
            dto.IsInWarehouse,
            dto.IsMissing,
            dto.OrderId?.ToString() ?? "(null)",
            dto.CustomerName ?? "(null)",
            dto.Phone ?? "(null)",
            dto.Phone2 ?? "(null)",
            dto.Address ?? "(null)",
            dto.Deposit ?? "(null)",
            dto.Notes ?? "(null)",
            dto.LoanDate?.ToString("yyyy-MM-dd") ?? "(null)");
    }

    private sealed class SerialHolderSnapshot
    {
        public int OrderId { get; init; }
        public string? CustomerName { get; init; }
        public string? Phone { get; init; }
        public string? Phone2 { get; init; }
        public string? Address { get; init; }
        public string? Deposit { get; init; }
        public string? Notes { get; init; }
        public DateOnly? LoanDate { get; init; }
    }
}
