using System.Reflection;
using System.Runtime.CompilerServices;
using SoundRent.Api.Application.DTOs;
using SoundRent.Api.Application.Services;
using SoundRent.Api.Domain.Entities;

namespace SoundRent.Api.Tests;

public class OrderReturnProcessedSemanticsTests
{
    [Fact]
    public void AreAllReturned_EmptyAccessoryList_IsTrue_ButMustNotDriveIsReturnProcessedOnUpdate()
    {
        // Documents the historical bug: empty lines ⇒ AreAll == true.
        // UpdateOrderAsync must no longer assign IsReturnProcessed from this helper.
        Assert.True(OrderService.AreAllLoanedEquipmentsReturnedForReturnState([]));
    }

    [Fact]
    public void HasReturnRegistrationEvidence_False_WhenNoInspectionOrReturns()
    {
        var order = new Order
        {
            IsReturnProcessed = true,
            LoanedEquipments =
            [
                new OrderLoanedEquipment
                {
                    Quantity = 2,
                    ReturnedQuantity = 0,
                    Notes =
                    [
                        new LoanedEquipmentNote { Ordinal = 0, Content = "A1", IsReturned = false },
                        new LoanedEquipmentNote { Ordinal = 1, Content = "A2", IsReturned = false }
                    ]
                }
            ]
        };

        Assert.False(OrderService.HasReturnRegistrationEvidence(order));
    }

    [Fact]
    public void HasReturnRegistrationEvidence_True_WhenNoteInspectedButNotReturned()
    {
        var stamp = DateTime.UtcNow;
        var order = new Order
        {
            LoanedEquipments =
            [
                new OrderLoanedEquipment
                {
                    Quantity = 1,
                    ReturnedQuantity = 0,
                    Notes =
                    [
                        new LoanedEquipmentNote
                        {
                            Ordinal = 0,
                            Content = "A1",
                            IsReturned = false,
                            ReturnInspectedAt = stamp
                        }
                    ]
                }
            ]
        };

        Assert.True(OrderService.HasReturnRegistrationEvidence(order));
    }

    [Fact]
    public void NormalizeQuickLoanReadModel_UsesRegistrationEvidence_NotAllCleared()
    {
        var stamp = DateTime.UtcNow;
        var order = new Order
        {
            IsReturnProcessed = false,
            LoanedEquipments =
            [
                new OrderLoanedEquipment
                {
                    Quantity = 1,
                    ReturnedQuantity = 0,
                    Notes =
                    [
                        new LoanedEquipmentNote
                        {
                            Ordinal = 0,
                            Content = "ACC-1",
                            IsReturned = false,
                            ReturnInspectedAt = stamp
                        }
                    ]
                }
            ]
        };

        OrderService.NormalizeQuickLoanReadModelForReturnState(order);

        Assert.True(order.IsReturnProcessed);
        Assert.Equal(0, order.LoanedEquipments.Single().ReturnedQuantity);
    }

    [Fact]
    public void NormalizeQuickLoanReadModel_ClearsFlag_WhenStaleTrueAndNoEvidence()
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
        Assert.False(order.IsReturnProcessed);
    }

    [Fact]
    public void SyncLoanedEquipments_PreservesReturnInspectedAt_WhenAutoSaveResendsNotes()
    {
        var stamp = DateTime.UtcNow.AddHours(-1);
        var order = new Order
        {
            IsReturnProcessed = true,
            LoanedEquipments =
            [
                new OrderLoanedEquipment
                {
                    Id = 10,
                    InventoryDefinitionId = 5,
                    Quantity = 1,
                    ReturnedQuantity = 1,
                    ExpectedNoteCount = 1,
                    ReturnInspectedAt = null,
                    Notes =
                    [
                        new LoanedEquipmentNote
                        {
                            Ordinal = 0,
                            Content = "S-1",
                            IsReturned = true,
                            ReturnedAt = stamp,
                            ReturnInspectedAt = stamp
                        }
                    ]
                }
            ]
        };

        // Simulate client auto-save payload that omits / falsifies return flags.
        var dto = new OrderLoanedEquipmentDto
        {
            Id = 10,
            InventoryDefinitionId = 5,
            Quantity = 1,
            ExpectedNoteCount = 1,
            Notes =
            [
                new LoanedEquipmentNoteDto
                {
                    Ordinal = 0,
                    Content = "S-1",
                    IsReturned = false
                }
            ]
        };

        InvokeSyncLoanedEquipments(order, [dto]);

        var note = Assert.Single(order.LoanedEquipments.Single().Notes);
        Assert.True(note.IsReturned);
        Assert.Equal(stamp, note.ReturnedAt);
        Assert.Equal(stamp, note.ReturnInspectedAt);
        Assert.Equal(1, order.LoanedEquipments.Single().ReturnedQuantity);
    }

    [Fact]
    public void SyncLoanedEquipments_NewSerialAfterReturn_StartsUninspected()
    {
        var stamp = DateTime.UtcNow.AddHours(-1);
        var order = new Order
        {
            IsReturnProcessed = true,
            LoanedEquipments =
            [
                new OrderLoanedEquipment
                {
                    Id = 10,
                    InventoryDefinitionId = 5,
                    Quantity = 1,
                    ReturnedQuantity = 1,
                    ExpectedNoteCount = 1,
                    Notes =
                    [
                        new LoanedEquipmentNote
                        {
                            Ordinal = 0,
                            Content = "S-1",
                            IsReturned = true,
                            ReturnedAt = stamp,
                            ReturnInspectedAt = stamp
                        }
                    ]
                }
            ]
        };

        var dto = new OrderLoanedEquipmentDto
        {
            Id = 10,
            InventoryDefinitionId = 5,
            Quantity = 2,
            ExpectedNoteCount = 2,
            Notes =
            [
                new LoanedEquipmentNoteDto { Ordinal = 0, Content = "S-1", IsReturned = true },
                new LoanedEquipmentNoteDto { Ordinal = 1, Content = "S-2", IsReturned = false }
            ]
        };

        InvokeSyncLoanedEquipments(order, [dto]);

        var notes = order.LoanedEquipments.Single().Notes.OrderBy(n => n.Ordinal).ToList();
        Assert.Equal(2, notes.Count);
        Assert.True(notes[0].IsReturned);
        Assert.Equal(stamp, notes[0].ReturnInspectedAt);
        Assert.False(notes[1].IsReturned);
        Assert.Null(notes[1].ReturnInspectedAt);
    }

    private static void InvokeSyncLoanedEquipments(
        Order order,
        IEnumerable<OrderLoanedEquipmentDto> incoming)
    {
        var priorReturns = order.LoanedEquipments.ToDictionary(le => le.Id, le => le.ReturnedQuantity);
        var sync = typeof(OrderService).GetMethod(
            "SyncLoanedEquipments",
            BindingFlags.Instance | BindingFlags.NonPublic);
        Assert.NotNull(sync);
        var service = RuntimeHelpers.GetUninitializedObject(typeof(OrderService));
        sync!.Invoke(service, [order, incoming, priorReturns]);
    }
}
