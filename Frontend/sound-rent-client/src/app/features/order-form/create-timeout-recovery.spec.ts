import { describe, expect, it } from 'vitest';

import { ReturnTimeType, TimeSlot } from '../../core/models/enums';
import { OrderDto } from '../../core/models/order.model';
import {
  findRecoverableCreatedOrder,
  isOrderTransportFailure
} from './create-timeout-recovery';

function order(overrides: Partial<OrderDto> = {}): OrderDto {
  return {
    id: 40,
    equipmentDefinitionIds: [],
    shifts: [{ orderDate: '2026-11-28', timeSlot: TimeSlot.Morning }],
    phone: '0501234567',
    isUnpaid: false,
    isCancelled: false,
    isReturnProcessed: false,
    returnTimeType: ReturnTimeType.LateNight,
    createdAt: '2026-11-28T20:00:00.000Z',
    loanedEquipments: [
      {
        inventoryDefinitionId: 5,
        quantity: 1,
        expectedNoteCount: 1,
        notes: [{ ordinal: 0, content: '10' }]
      }
    ],
    ...overrides
  };
}

const payload = {
  phone: '050-123-4567',
  shifts: [{ orderDate: '2026-11-28', timeSlot: TimeSlot.Morning }],
  loanedEquipments: [
    {
      inventoryDefinitionId: 5,
      quantity: 1,
      expectedNoteCount: 1,
      notes: [{ ordinal: 0, content: '10' }]
    }
  ]
};

describe('create timeout recovery', () => {
  const now = Date.parse('2026-11-28T20:00:30.000Z');

  it('treats gateway timeout and network failure as transport errors', () => {
    expect(isOrderTransportFailure({ status: 504 })).toBe(true);
    expect(isOrderTransportFailure({ status: 0 })).toBe(true);
    expect(isOrderTransportFailure({ status: 408 })).toBe(true);
    expect(isOrderTransportFailure({ status: 400 })).toBe(false);
  });

  it('adopts the single recent order with the same phone, shifts, and serials', () => {
    const match = findRecoverableCreatedOrder([order(), order({ id: 9, phone: '0500000000' })], payload, now);
    expect(match?.id).toBe(40);
  });

  it('does not adopt when two recent orders share the same signature', () => {
    expect(findRecoverableCreatedOrder([order({ id: 1 }), order({ id: 2 })], payload, now)).toBeNull();
  });

  it('does not adopt an older order or one with a different serial', () => {
    expect(
      findRecoverableCreatedOrder(
        [order({ createdAt: '2026-11-28T19:00:00.000Z' })],
        payload,
        now
      )
    ).toBeNull();
    expect(
      findRecoverableCreatedOrder(
        [
          order({
            loanedEquipments: [
              {
                inventoryDefinitionId: 5,
                quantity: 1,
                expectedNoteCount: 1,
                notes: [{ ordinal: 0, content: '99' }]
              }
            ]
          })
        ],
        payload,
        now
      )
    ).toBeNull();
  });
});
