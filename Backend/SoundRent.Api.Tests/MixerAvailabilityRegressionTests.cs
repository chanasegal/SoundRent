using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using SoundRent.Api.Application.DTOs;
using SoundRent.Api.Application.Exceptions;
using SoundRent.Api.Application.Services;
using SoundRent.Api.Domain.Entities;
using SoundRent.Api.Domain.Enums;
using SoundRent.Api.Infrastructure.Data;
using SoundRent.Api.Infrastructure.Repositories;

namespace SoundRent.Api.Tests;

/// <summary>
/// Mixer kit occupancy must follow the mixer inventory row, not a shared serial-code string.
/// </summary>
public class MixerAvailabilityRegressionTests
{
    [Fact]
    public async Task Sync_MicrophoneWithSameSerialText_DoesNotAttachMixerKit()
    {
        await using var harness = await CreateHarnessAsync();
        var db = harness.Db;
        var ids = await SeedCatalogAsync(db);

        var service = CreateService(db);
        await service.SyncInventorySerialStatusForOrderAsync(
            new Dictionary<int, HashSet<string>>(),
            [
                Line(ids.MicrophoneId, LoanedEquipmentType.Microphone, "10")
            ]);

        var cable = await db.InventorySerialCodes.SingleAsync(s => s.InventoryDefinitionId == ids.CableId && s.SerialCode == "7");
        var microphone = await db.InventorySerialCodes.SingleAsync(s => s.InventoryDefinitionId == ids.MicrophoneId);
        Assert.Null(cable.MixerId);
        Assert.Equal(AccessorySerialPhysicalStatus.InWarehouse, cable.PhysicalStatus);
        Assert.Equal(AccessorySerialPhysicalStatus.LoanedOut, microphone.PhysicalStatus);
    }

    [Fact]
    public async Task Sync_MixerAndKitCable_SetsMixerIdToTheMixerInventoryRow()
    {
        await using var harness = await CreateHarnessAsync();
        var db = harness.Db;
        var ids = await SeedCatalogAsync(db);

        var service = CreateService(db);
        await service.SyncInventorySerialStatusForOrderAsync(
            new Dictionary<int, HashSet<string>>(),
            [
                Line(ids.MixerId, LoanedEquipmentType.Mixer, "10"),
                Line(ids.CableId, LoanedEquipmentType.ExtensionCable, "7")
            ]);

        var mixer = await db.InventorySerialCodes.SingleAsync(s => s.InventoryDefinitionId == ids.MixerId && s.SerialCode == "10");
        var cable = await db.InventorySerialCodes.SingleAsync(s => s.InventoryDefinitionId == ids.CableId && s.SerialCode == "7");
        Assert.Equal(mixer.Id, cable.MixerId);
        Assert.Equal(AccessorySerialPhysicalStatus.LoanedOut, cable.PhysicalStatus);
    }

    [Fact]
    public async Task Validate_Create_AllowsKitCableAttachedToFreeMixerInThePayload()
    {
        await using var harness = await CreateHarnessAsync();
        var db = harness.Db;
        var ids = await SeedCatalogAsync(db);
        var mixerRow = await db.InventorySerialCodes.SingleAsync(s => s.InventoryDefinitionId == ids.MixerId && s.SerialCode == "10");
        var cable = await db.InventorySerialCodes.SingleAsync(s => s.InventoryDefinitionId == ids.CableId && s.SerialCode == "7");
        cable.MixerId = mixerRow.Id;
        await db.SaveChangesAsync();

        var service = CreateService(db);
        await service.ValidateOrderInventorySerialsAsync(
            [
                Line(ids.MixerId, LoanedEquipmentType.Mixer, "10"),
                Line(ids.CableId, LoanedEquipmentType.ExtensionCable, "7")
            ],
            excludeOrderId: null);
    }

    [Fact]
    public async Task Validate_RejectsCableAttachedToAMixerLoanedOnAnotherOrder()
    {
        await using var harness = await CreateHarnessAsync();
        var db = harness.Db;
        var ids = await SeedCatalogAsync(db);
        var mixer11 = await db.InventorySerialCodes.SingleAsync(s => s.SerialCode == "11" && s.InventoryDefinitionId == ids.MixerId);
        var cable = await db.InventorySerialCodes.SingleAsync(s => s.SerialCode == "7" && s.InventoryDefinitionId == ids.CableId);
        cable.MixerId = mixer11.Id;
        db.Orders.Add(OrderWith(ids.MixerId, LoanedEquipmentType.Mixer, "11", orderId: 40));
        await db.SaveChangesAsync();

        var service = CreateService(db);
        var ex = await Assert.ThrowsAsync<ValidationException>(() =>
            service.ValidateOrderInventorySerialsAsync(
                [
                    Line(ids.MixerId, LoanedEquipmentType.Mixer, "10"),
                    Line(ids.CableId, LoanedEquipmentType.ExtensionCable, "7")
                ],
                excludeOrderId: null));

        Assert.Contains("7", ex.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Validate_RejectsCableDirectlyAssignedToAnotherOrder()
    {
        await using var harness = await CreateHarnessAsync();
        var db = harness.Db;
        var ids = await SeedCatalogAsync(db);
        var mixer10 = await db.InventorySerialCodes.SingleAsync(s => s.SerialCode == "10" && s.InventoryDefinitionId == ids.MixerId);
        var cable = await db.InventorySerialCodes.SingleAsync(s => s.SerialCode == "7" && s.InventoryDefinitionId == ids.CableId);
        cable.MixerId = mixer10.Id;
        cable.PhysicalStatus = AccessorySerialPhysicalStatus.LoanedOut;
        db.Orders.Add(OrderWith(ids.MixerId, LoanedEquipmentType.Mixer, "10", orderId: 50));
        db.Orders.Add(OrderWith(ids.CableId, LoanedEquipmentType.ExtensionCable, "7", orderId: 51));
        await db.SaveChangesAsync();

        var service = CreateService(db);
        var ex = await Assert.ThrowsAsync<ValidationException>(() =>
            service.ValidateOrderInventorySerialsAsync(
                [
                    Line(ids.MixerId, LoanedEquipmentType.Mixer, "10"),
                    Line(ids.CableId, LoanedEquipmentType.ExtensionCable, "7")
                ],
                excludeOrderId: 50));

        Assert.Contains("7", ex.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Validate_Update_AllowsCableWhoseOnlyLinkIsTheMixerOnTheExcludedOrder()
    {
        await using var harness = await CreateHarnessAsync();
        var db = harness.Db;
        var ids = await SeedCatalogAsync(db);
        var mixer10 = await db.InventorySerialCodes.SingleAsync(s => s.SerialCode == "10" && s.InventoryDefinitionId == ids.MixerId);
        var cable = await db.InventorySerialCodes.SingleAsync(s => s.SerialCode == "7" && s.InventoryDefinitionId == ids.CableId);
        cable.MixerId = mixer10.Id;
        db.Orders.Add(OrderWith(ids.MixerId, LoanedEquipmentType.Mixer, "10", orderId: 60));
        await db.SaveChangesAsync();

        var service = CreateService(db);
        await service.ValidateOrderInventorySerialsAsync(
            [
                Line(ids.MixerId, LoanedEquipmentType.Mixer, "10"),
                Line(ids.CableId, LoanedEquipmentType.ExtensionCable, "7")
            ],
            excludeOrderId: 60);
    }

    [Fact]
    public async Task Validate_Create_DoesNotTreatAnUnrelatedCableLoanAsThisCable()
    {
        await using var harness = await CreateHarnessAsync();
        var db = harness.Db;
        var ids = await SeedCatalogAsync(db);
        db.Orders.Add(OrderWith(ids.CableId, LoanedEquipmentType.ExtensionCable, "8", orderId: 70));
        await db.SaveChangesAsync();

        var service = CreateService(db);
        await service.ValidateOrderInventorySerialsAsync(
            [
                Line(ids.MixerId, LoanedEquipmentType.Mixer, "10"),
                Line(ids.CableId, LoanedEquipmentType.ExtensionCable, "7")
            ],
            excludeOrderId: null);
    }

    private static InventoryDefinitionService CreateService(AppDbContext db) =>
        new(new InventoryDefinitionRepository(db), db, NullLogger<InventoryDefinitionService>.Instance);

    private static OrderLoanedEquipmentDto Line(int definitionId, LoanedEquipmentType type, string code) =>
        new()
        {
            InventoryDefinitionId = definitionId,
            LoanedEquipmentType = type,
            Quantity = 1,
            ExpectedNoteCount = 1,
            Notes = [new LoanedEquipmentNoteDto { Ordinal = 0, Content = code }]
        };

    private static Order OrderWith(int definitionId, LoanedEquipmentType type, string code, int orderId) =>
        new()
        {
            Id = orderId,
            Phone = "0500000000",
            IsCancelled = false,
            IsDeleted = false,
            SystemType = SystemType.Sound,
            LoanedEquipments =
            [
                new OrderLoanedEquipment
                {
                    InventoryDefinitionId = definitionId,
                    LoanedEquipmentType = type,
                    Quantity = 1,
                    ExpectedNoteCount = 1,
                    Notes = [new LoanedEquipmentNote { Ordinal = 0, Content = code, IsReturned = false }]
                }
            ]
        };

    private static async Task<CatalogIds> SeedCatalogAsync(AppDbContext db)
    {
        var mixer = new InventoryDefinition
        {
            Id = 1,
            DisplayName = "מיקסר",
            IsActive = true,
            Quantity = 2,
            SerialCodes =
            [
                new InventorySerialCode { SerialCode = "10", PhysicalStatus = AccessorySerialPhysicalStatus.InWarehouse },
                new InventorySerialCode { SerialCode = "11", PhysicalStatus = AccessorySerialPhysicalStatus.InWarehouse }
            ]
        };
        var microphone = new InventoryDefinition
        {
            Id = 2,
            DisplayName = "מיקרופון",
            IsActive = true,
            Quantity = 1,
            SerialCodes =
            [
                new InventorySerialCode { SerialCode = "10", PhysicalStatus = AccessorySerialPhysicalStatus.InWarehouse }
            ]
        };
        var cable = new InventoryDefinition
        {
            Id = 3,
            DisplayName = "כבל מאריך",
            IsActive = true,
            Quantity = 2,
            SerialCodes =
            [
                new InventorySerialCode { SerialCode = "7", PhysicalStatus = AccessorySerialPhysicalStatus.InWarehouse },
                new InventorySerialCode { SerialCode = "8", PhysicalStatus = AccessorySerialPhysicalStatus.InWarehouse }
            ]
        };
        db.InventoryDefinitions.AddRange(mixer, microphone, cable);
        db.EquipmentDefaultAccessories.Add(new EquipmentDefaultAccessory
        {
            ParentEquipmentType = LoanedEquipmentType.Mixer,
            ParentSerialCode = "10",
            InventoryDefinitionId = 3,
            AccessoryEquipmentType = LoanedEquipmentType.ExtensionCable,
            AccessorySerialCode = "7"
        });
        await db.SaveChangesAsync();
        return new CatalogIds(1, 2, 3);
    }

    private static async Task<SqliteHarness> CreateHarnessAsync()
    {
        var connection = new SqliteConnection("Data Source=:memory:");
        await connection.OpenAsync();
        var db = new AppDbContext(new DbContextOptionsBuilder<AppDbContext>().UseSqlite(connection).Options);
        await db.Database.EnsureCreatedAsync();
        return new SqliteHarness(db, connection);
    }

    private sealed record CatalogIds(int MixerId, int MicrophoneId, int CableId);

    private sealed class SqliteHarness(AppDbContext db, SqliteConnection connection) : IAsyncDisposable
    {
        public AppDbContext Db { get; } = db;

        public async ValueTask DisposeAsync()
        {
            await Db.DisposeAsync();
            await connection.DisposeAsync();
        }
    }
}
