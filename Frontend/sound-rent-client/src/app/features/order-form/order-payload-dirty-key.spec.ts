import { describe, expect, it } from 'vitest';

import { DuplicateShiftConfirmationSession } from './duplicate-shift-confirmation';
import { orderPayloadDirtyKey } from './order-payload-dirty-key';

interface SamplePayload {
  allowDoubleBooking?: boolean;
  customerName: string;
  phone: string;
  shifts: { orderDate: string; timeSlot: string }[];
  equipmentDefinitionIds: string[];
  loanedEquipments: { quantity: number; notes: { content: string }[]; lineId?: number | null }[];
  notes: string;
  depositReturned: boolean;
}

function sample(overrides: Partial<SamplePayload> = {}): SamplePayload {
  return {
    customerName: 'דני',
    phone: '0501234567',
    shifts: [{ orderDate: '2026-05-01', timeSlot: 'Morning' }],
    equipmentDefinitionIds: ['715-A'],
    loanedEquipments: [{ quantity: 1, notes: [{ content: '12' }], lineId: null }],
    notes: '',
    depositReturned: false,
    allowDoubleBooking: false,
    ...overrides
  };
}

describe('orderPayloadDirtyKey', () => {
  it('treats otherwise identical payloads with different allowDoubleBooking values as the same', () => {
    const confirmed = sample({ allowDoubleBooking: true });
    const live = sample({ allowDoubleBooking: false });

    expect(orderPayloadDirtyKey([confirmed])).toBe(orderPayloadDirtyKey([live]));
    expect(confirmed.allowDoubleBooking).toBe(true);
  });

  it('changes when a customer detail changes', () => {
    const before = orderPayloadDirtyKey([sample()]);
    const after = orderPayloadDirtyKey([sample({ customerName: 'רותי', phone: '0527654321' })]);
    expect(after).not.toBe(before);
  });

  it('changes when equipment, quantity, or a serial number changes', () => {
    const before = orderPayloadDirtyKey([sample()]);
    expect(orderPayloadDirtyKey([sample({ equipmentDefinitionIds: ['910NX-B'] })])).not.toBe(before);
    expect(
      orderPayloadDirtyKey([
        sample({
          loanedEquipments: [{ quantity: 2, notes: [{ content: '12' }], lineId: null }]
        })
      ])
    ).not.toBe(before);
    expect(
      orderPayloadDirtyKey([
        sample({
          loanedEquipments: [{ quantity: 1, notes: [{ content: '44' }], lineId: null }]
        })
      ])
    ).not.toBe(before);
  });

  it('does not queue another autosave after a confirmed duplicate booking when the form is unchanged', () => {
    const session = new DuplicateShiftConfirmationSession();
    const shifts = [{ orderDate: '2026-05-01', timeSlot: 'Morning' as const }];
    const prompted = session.decide({
      orderId: null,
      payloads: [{ shifts }],
      conflictFlags: [true],
      repromptIfDeclined: false
    });
    expect(prompted.action).toBe('prompt');
    session.accept(null, 0, prompted.prompted[0]!.signature);
    session.reassociateCreatedOrder(0, 42);

    const followUp = session.decide({
      orderId: 42,
      payloads: [{ shifts }],
      conflictFlags: [true],
      repromptIfDeclined: false
    });
    expect(followUp.action).toBe('save');
    expect(followUp.allowDoubleBooking).toEqual([true]);

    const saved = [sample({ allowDoubleBooking: true })];
    const live = [sample({ allowDoubleBooking: false })];
    expect(orderPayloadDirtyKey(saved)).toBe(orderPayloadDirtyKey(live));
  });

  it('does not queue another autosave for an existing order that already shares its shift', () => {
    const session = new DuplicateShiftConfirmationSession();
    const shifts = [{ orderDate: '2026-05-01', timeSlot: 'Morning' as const }];
    session.seedLoadedOrder(15, shifts);

    const decision = session.decide({
      orderId: 15,
      payloads: [{ shifts }],
      conflictFlags: [true],
      repromptIfDeclined: false
    });
    expect(decision.action).toBe('save');
    expect(decision.allowDoubleBooking).toEqual([true]);

    const saved = [sample({ allowDoubleBooking: true })];
    const live = [sample({ allowDoubleBooking: false })];
    expect(orderPayloadDirtyKey(saved)).toBe(orderPayloadDirtyKey(live));
  });

  it('allows one follow-up after server line ids are merged, then settles', () => {
    const created = [sample({ allowDoubleBooking: true, loanedEquipments: [{ quantity: 1, notes: [{ content: '12' }], lineId: null }] })];
    const withServerId = [
      sample({
        allowDoubleBooking: false,
        loanedEquipments: [{ quantity: 1, notes: [{ content: '12' }], lineId: 88 }]
      })
    ];
    expect(orderPayloadDirtyKey(created)).not.toBe(orderPayloadDirtyKey(withServerId));

    const savedFollowUp = [
      sample({
        allowDoubleBooking: true,
        loanedEquipments: [{ quantity: 1, notes: [{ content: '12' }], lineId: 88 }]
      })
    ];
    expect(orderPayloadDirtyKey(savedFollowUp)).toBe(orderPayloadDirtyKey(withServerId));
  });

  it('still notices a shift change after a duplicate booking was confirmed', () => {
    const confirmed = orderPayloadDirtyKey([sample({ allowDoubleBooking: true })]);
    const moved = orderPayloadDirtyKey([
      sample({
        allowDoubleBooking: false,
        shifts: [{ orderDate: '2026-05-01', timeSlot: 'Evening' }]
      })
    ]);
    expect(moved).not.toBe(confirmed);
  });
});
