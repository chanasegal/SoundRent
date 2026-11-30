using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using SoundRent.Api.Application;
using SoundRent.Api.Application.Services;
using SoundRent.Api.Domain.Entities;
using SoundRent.Api.Domain.Enums;
using SoundRent.Api.Infrastructure.Data;
using SoundRent.Api.Infrastructure.Repositories;

namespace SoundRent.Api.Tests;

public class OrderQuickLoansRegressionTests
{
    [Fact]
    public async Task GetQuickLoansAsync_IncludesSerializedMultiDayLoan_WhenAggregateReturnStateIsStale()
    {
        await using var harness = await CreateSqliteHarnessAsync();
        var db = harness.Db;

        db.InventoryDefinitions.Add(new InventoryDefinition
        {
            Id = 101,
            DisplayName = "Adapter",
            IsActive = true
        });

        db.Orders.Add(new Order
        {
            Id = 501,
            CustomerName = "Serialized Borrower",
            Phone = "0501234567",
            Address = "Jerusalem",
            SystemType = SystemType.Tools,
            IsCancelled = false,
            // Deliberately stale to reproduce the orphan mismatch:
            // the serial note is still active, but the aggregate flags say "returned".
            IsReturnProcessed = true,
            Shifts =
            [
                new OrderShift { OrderDate = new DateOnly(2026, 9, 5), TimeSlot = TimeSlot.Morning },
                new OrderShift { OrderDate = new DateOnly(2026, 9, 6), TimeSlot = TimeSlot.Evening },
                new OrderShift { OrderDate = new DateOnly(2026, 9, 7), TimeSlot = TimeSlot.Morning }
            ],
            LoanedEquipments =
            [
                new OrderLoanedEquipment
                {
                    Id = 9001,
                    InventoryDefinitionId = 101,
                    Quantity = 1,
                    ReturnedQuantity = 1,
                    ExpectedNoteCount = 1,
                    Notes =
                    [
                        new LoanedEquipmentNote
                        {
                            Ordinal = 0,
                            Content = "ACC-42",
                            IsReturned = false
                        }
                    ]
                }
            ]
        });

        await db.SaveChangesAsync();

        var repository = new OrderRepository(db);
        var quickLoans = await repository.GetQuickLoansAsync(SystemType.Tools);

        var match = Assert.Single(quickLoans);
        Assert.Equal(501, match.Id);
        var line = Assert.Single(match.LoanedEquipments);
        var note = Assert.Single(line.Notes);
        Assert.Equal("ACC-42", note.Content);
        Assert.False(note.IsReturned);
    }

    [Fact]
    public async Task GetQuickLoansAsync_ForSound_IncludesToolsAccessoryOnlyLoans()
    {
        await using var harness = await CreateSqliteHarnessAsync();
        var db = harness.Db;

        db.EquipmentDefinitions.Add(new EquipmentDefinition
        {
            Id = "tools-board",
            DisplayName = "Tools Board",
            Category = "Tools",
            SystemType = SystemType.Tools
        });

        db.Orders.AddRange(
            CreateOutstandingLoan(601, SystemType.Sound),
            CreateOutstandingLoan(602, SystemType.Tools),
            CreateOutstandingLoan(603, SystemType.Tools, equipmentDefinitionId: "tools-board"),
            CreateOutstandingLoan(604, SystemType.Library));

        await db.SaveChangesAsync();

        var repository = new OrderRepository(db);

        var soundIds = (await repository.GetQuickLoansAsync(SystemType.Sound)).Select(o => o.Id).Order();
        Assert.Equal([601, 602], soundIds);

        var toolsIds = (await repository.GetQuickLoansAsync(SystemType.Tools)).Select(o => o.Id).Order();
        Assert.Equal([602, 603], toolsIds);
    }

    [Fact]
    public void ReturnStateRule_TreatsSerializedLineWithUnreturnedNoteAsStillActive()
    {
        var serializedLineWithStaleCounters = new OrderLoanedEquipment
        {
            Quantity = 1,
            ReturnedQuantity = 1,
            Notes =
            [
                new LoanedEquipmentNote
                {
                    Ordinal = 0,
                    Content = "ACC-42",
                    IsReturned = false
                }
            ]
        };

        var fullyReturnedSerializedLine = new OrderLoanedEquipment
        {
            Quantity = 1,
            ReturnedQuantity = 1,
            Notes =
            [
                new LoanedEquipmentNote
                {
                    Ordinal = 0,
                    Content = "ACC-99",
                    IsReturned = true
                }
            ]
        };

        Assert.True(OrderService.IsLoanedEquipmentActiveForReturnState(serializedLineWithStaleCounters));
        Assert.False(OrderService.AreAllLoanedEquipmentsReturnedForReturnState([serializedLineWithStaleCounters]));

        Assert.False(OrderService.IsLoanedEquipmentActiveForReturnState(fullyReturnedSerializedLine));
        Assert.True(OrderService.AreAllLoanedEquipmentsReturnedForReturnState([fullyReturnedSerializedLine]));
    }

    [Fact]
    public void ReturnStateRule_IgnoresOrderedQuantityShortfallWhenAllIssuedCodesReturned()
    {
        // Ordered 5, issued 3 codes, all 3 returned — must not count the 2 unordered codes as missing.
        var line = new OrderLoanedEquipment
        {
            Quantity = 5,
            ReturnedQuantity = 3,
            Notes =
            [
                new LoanedEquipmentNote { Ordinal = 0, Content = "A1", IsReturned = true },
                new LoanedEquipmentNote { Ordinal = 1, Content = "A2", IsReturned = true },
                new LoanedEquipmentNote { Ordinal = 2, Content = "A3", IsReturned = true },
                new LoanedEquipmentNote { Ordinal = 3, Content = null, IsReturned = false },
                new LoanedEquipmentNote { Ordinal = 4, Content = null, IsReturned = false }
            ]
        };

        Assert.Equal(3, OrderService.GetIssuedQuantity(line));
        Assert.False(OrderService.IsLoanedEquipmentActiveForReturnState(line));
        Assert.True(OrderService.AreAllLoanedEquipmentsReturnedForReturnState([line]));
    }

    [Fact]
    public void NormalizeQuickLoanReadModel_RecomputesLineAndOrderReturnStateFromNotes()
    {
        var order = new Order
        {
            IsReturnProcessed = true,
            LoanedEquipments =
            [
                new OrderLoanedEquipment
                {
                    Quantity = 1,
                    ReturnedQuantity = 1,
                    Notes =
                    [
                        new LoanedEquipmentNote
                        {
                            Ordinal = 0,
                            Content = "ACC-42",
                            IsReturned = false
                        }
                    ]
                }
            ]
        };

        OrderService.NormalizeQuickLoanReadModelForReturnState(order);

        var line = Assert.Single(order.LoanedEquipments);
        Assert.Equal(0, line.ReturnedQuantity);
        // No return-registration evidence remains after note-backed qty normalize.
        Assert.False(order.IsReturnProcessed);
    }

    [Fact]
    public async Task GetUnreturnedItemsAsync_MissingQuantityUsesIssuedCodes_NotOrderedQuantity()
    {
        await using var harness = await CreateSqliteHarnessAsync();
        var db = harness.Db;

        db.InventoryDefinitions.Add(new InventoryDefinition
        {
            Id = 101,
            DisplayName = "Adapter",
            IsActive = true
        });

        db.InventorySerialCodes.AddRange(
            new InventorySerialCode { InventoryDefinitionId = 101, SerialCode = "ACC-1" },
            new InventorySerialCode { InventoryDefinitionId = 101, SerialCode = "ACC-2" },
            new InventorySerialCode { InventoryDefinitionId = 101, SerialCode = "ACC-3" });

        // Ordered 5, issued 3 codes; 1 returned → missing must be 2 (issued), not 4 (ordered).
        db.Orders.Add(new Order
        {
            Id = 777,
            CustomerName = "Partial Return",
            Phone = "0507654321",
            SystemType = SystemType.Tools,
            IsCancelled = false,
            IsReturnProcessed = false,
            Shifts =
            [
                new OrderShift { OrderDate = new DateOnly(2026, 9, 7), TimeSlot = TimeSlot.Morning }
            ],
            LoanedEquipments =
            [
                new OrderLoanedEquipment
                {
                    Id = 7001,
                    InventoryDefinitionId = 101,
                    Quantity = 5,
                    ReturnedQuantity = 1,
                    ExpectedNoteCount = 5,
                    Notes =
                    [
                        new LoanedEquipmentNote { Ordinal = 0, Content = "ACC-1", IsReturned = true },
                        new LoanedEquipmentNote { Ordinal = 1, Content = "ACC-2", IsReturned = false },
                        new LoanedEquipmentNote { Ordinal = 2, Content = "ACC-3", IsReturned = false },
                        new LoanedEquipmentNote { Ordinal = 3, Content = null, IsReturned = false },
                        new LoanedEquipmentNote { Ordinal = 4, Content = null, IsReturned = false }
                    ]
                }
            ]
        });

        await db.SaveChangesAsync();

        var repository = new OrderRepository(db);
        var items = await repository.GetUnreturnedItemsAsync();

        var match = Assert.Single(items);
        Assert.Equal(777, match.OrderId);
        Assert.Equal(7001, match.LoanedEquipmentId);
        Assert.Equal(3, match.QuantityLoaned);
        Assert.Equal(2, match.MissingQuantity);
        Assert.Contains("ACC-2", match.MissingSerialCodes);
        Assert.Contains("ACC-3", match.MissingSerialCodes);
        Assert.DoesNotContain("ACC-1", match.MissingSerialCodes);
    }

    [Theory]
    [InlineData(null, false)]
    [InlineData("", false)]
    [InlineData("   ", false)]
    [InlineData("0", true)]
    [InlineData(" MX-1 ", true)]
    public void IsAssigned_CountsOnlyNonEmptySerialCodes(string? content, bool expected)
    {
        Assert.Equal(expected, AssignedEquipmentCode.IsAssigned(content));
    }

    [Fact]
    public async Task GetQuickLoansAsync_ExcludesOrdersWithoutAnAssignedCode()
    {
        await using var harness = await CreateSqliteHarnessAsync();
        var db = harness.Db;

        db.EquipmentDefinitions.Add(new EquipmentDefinition
        {
            Id = "mixer-col",
            DisplayName = "Mixer",
            Category = "Sound",
            SystemType = SystemType.Sound
        });

        var equipmentRowsNoCodes = CreateLoanOrder(
            801,
            QuantityLine(8011, "Speaker", 2, notes:
            [
                new LoanedEquipmentNote { Ordinal = 0, Content = "" },
                new LoanedEquipmentNote { Ordinal = 1, Content = null },
                new LoanedEquipmentNote { Ordinal = 2, Content = "   " }
            ]));
        equipmentRowsNoCodes.Equipments.Add(new OrderEquipment { EquipmentDefinitionId = "mixer-col" });

        db.Orders.AddRange(
            equipmentRowsNoCodes,
            CreateLoanOrder(802, QuantityLine(8021, "Cable", 4)),
            CreateLoanOrder(803),
            CreateLoanOrder(804, QuantityLine(8041, "Stand", 1, "   ")));

        await db.SaveChangesAsync();

        var repository = new OrderRepository(db);
        var activeLoanIds = (await ActiveLoans(repository)).Select(o => o.Id).Order();
        Assert.Empty(activeLoanIds);

        // Shared endpoint default: quantity-only and whitespace-only loans stay visible
        // for the tools list, recent quick loans, and the equipment-slot merge.
        var sharedIds = (await repository.GetQuickLoansAsync(SystemType.Sound)).Select(o => o.Id).Order();
        Assert.Equal([801, 802, 804], sharedIds);
    }

    [Fact]
    public async Task GetQuickLoansAsync_IncludesOrder_WhenOneCodeIsAssigned()
    {
        await using var harness = await CreateSqliteHarnessAsync();
        var db = harness.Db;

        db.Orders.Add(CreateLoanOrder(811, QuantityLine(8111, "Mixer", 1, "MX-7")));
        await db.SaveChangesAsync();

        var repository = new OrderRepository(db);
        var match = Assert.Single(await ActiveLoans(repository));
        Assert.Equal(811, match.Id);
        Assert.Equal(811, Assert.Single(await repository.GetQuickLoansAsync(SystemType.Sound)).Id);
        var line = Assert.Single(match.LoanedEquipments);
        Assert.Equal("MX-7", Assert.Single(line.Notes).Content);
    }

    [Fact]
    public async Task GetQuickLoansAsync_IncludesWholeOrder_WhenOnlyOneRowHasACode()
    {
        await using var harness = await CreateSqliteHarnessAsync();
        var db = harness.Db;

        db.Orders.Add(CreateLoanOrder(
            821,
            QuantityLine(8211, "Mixer", 1, "MX-7"),
            QuantityLine(8212, "Speaker", 3),
            QuantityLine(8213, "Cable", 2, notes:
            [
                new LoanedEquipmentNote { Ordinal = 0, Content = "" }
            ])));
        await db.SaveChangesAsync();

        var repository = new OrderRepository(db);
        var match = Assert.Single(await ActiveLoans(repository));
        Assert.Equal(821, match.Id);
        var shared = Assert.Single(await repository.GetQuickLoansAsync(SystemType.Sound));
        Assert.Equal([8211, 8212, 8213], shared.LoanedEquipments.Select(le => le.Id).Order());
        Assert.Equal([8211, 8212, 8213], match.LoanedEquipments.Select(le => le.Id).Order());
        Assert.Contains(match.LoanedEquipments, le => le.Id == 8212 && le.Quantity == 3 && !le.Notes.Any());
        Assert.Contains(match.LoanedEquipments, le => le.Notes.Any(n => n.Content == "MX-7"));
    }

    [Fact]
    public async Task GetQuickLoansAsync_ExcludesOrder_WhenAllAssignedCodesAreRemoved()
    {
        await using var harness = await CreateSqliteHarnessAsync();
        var db = harness.Db;

        var coded = QuantityLine(8311, "Mixer", 1, "MX-7");
        db.Orders.Add(CreateLoanOrder(831, coded, QuantityLine(8312, "Speaker", 2)));
        await db.SaveChangesAsync();

        var repository = new OrderRepository(db);
        Assert.Equal(831, Assert.Single(await ActiveLoans(repository)).Id);

        coded.Notes.Single().Content = "";
        await db.SaveChangesAsync();

        Assert.Empty(await ActiveLoans(repository));
        // The quantity-only line remains, so the shared endpoint still returns the order.
        Assert.Equal(831, Assert.Single(await repository.GetQuickLoansAsync(SystemType.Sound)).Id);
    }

    [Fact]
    public async Task GetQuickLoansAsync_ExcludesOrder_WhenEveryAssignedCodeIsReturned()
    {
        await using var harness = await CreateSqliteHarnessAsync();
        var db = harness.Db;

        db.Orders.Add(CreateLoanOrder(
            841,
            QuantityLine(8411, "Mixer", 1, "MX-7", returned: true),
            QuantityLine(8412, "Speaker", 2)));
        await db.SaveChangesAsync();

        var repository = new OrderRepository(db);
        Assert.Empty(await ActiveLoans(repository));
        Assert.Equal(841, Assert.Single(await repository.GetQuickLoansAsync(SystemType.Sound)).Id);
    }

    private static Task<List<Order>> ActiveLoans(OrderRepository repository) =>
        repository.GetQuickLoansAsync(SystemType.Sound, requireOutstandingAssignedCode: true);

    private static Order CreateLoanOrder(int id, params OrderLoanedEquipment[] lines)
    {
        return new Order
        {
            Id = id,
            CustomerName = $"Borrower {id}",
            Phone = "0501111111",
            SystemType = SystemType.Sound,
            Shifts =
            [
                new OrderShift { OrderDate = new DateOnly(2026, 11, 1), TimeSlot = TimeSlot.Morning }
            ],
            LoanedEquipments = lines.ToList()
        };
    }

    private static OrderLoanedEquipment QuantityLine(
        int id,
        string name,
        int quantity,
        string? code = null,
        bool returned = false,
        LoanedEquipmentNote[]? notes = null)
    {
        var line = new OrderLoanedEquipment
        {
            Id = id,
            IsCustomItem = true,
            CustomItemName = name,
            Quantity = quantity,
            ReturnedQuantity = 0
        };

        if (notes != null)
        {
            foreach (var note in notes)
            {
                line.Notes.Add(note);
            }
        }
        else if (code != null)
        {
            line.Notes.Add(new LoanedEquipmentNote
            {
                Ordinal = 0,
                Content = code,
                IsReturned = returned
            });
        }

        return line;
    }

    private static Order CreateOutstandingLoan(
        int id,
        SystemType systemType,
        string? equipmentDefinitionId = null)
    {
        var order = new Order
        {
            Id = id,
            CustomerName = $"Borrower {id}",
            Phone = "0501111111",
            SystemType = systemType,
            Shifts =
            [
                new OrderShift { OrderDate = new DateOnly(2026, 10, 12), TimeSlot = TimeSlot.Morning }
            ],
            LoanedEquipments =
            [
                new OrderLoanedEquipment
                {
                    Id = id * 10,
                    IsCustomItem = true,
                    CustomItemName = "Cable",
                    Quantity = 1,
                    ReturnedQuantity = 0,
                    Notes =
                    [
                        new LoanedEquipmentNote
                        {
                            Ordinal = 0,
                            Content = $"CABLE-{id}",
                            IsReturned = false
                        }
                    ]
                }
            ]
        };

        if (equipmentDefinitionId != null)
        {
            order.Equipments.Add(new OrderEquipment { EquipmentDefinitionId = equipmentDefinitionId });
        }

        return order;
    }

    private static async Task<SqliteHarness> CreateSqliteHarnessAsync()
    {
        var connection = new SqliteConnection("Data Source=:memory:");
        await connection.OpenAsync();

        var options = new DbContextOptionsBuilder<AppDbContext>()
            .UseSqlite(connection)
            .Options;

        var db = new AppDbContext(options);
        await db.Database.EnsureCreatedAsync();
        return new SqliteHarness(db, connection);
    }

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
