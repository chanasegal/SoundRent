import { describe, expect, it } from 'vitest';

import {
  DuplicateShiftConfirmationSession,
  DuplicateShiftPayloadRef,
  ShiftConflictDialogLock,
  shiftSetSignature
} from './duplicate-shift-confirmation';

const morning = (date: string) => ({ orderDate: date, timeSlot: 'Morning' as const });
const evening = (date: string) => ({ orderDate: date, timeSlot: 'Evening' as const });

function payload(shifts: DuplicateShiftPayloadRef['shifts']): DuplicateShiftPayloadRef {
  return { shifts };
}

describe('shiftSetSignature', () => {
  it('sorts date and slot pairs and ignores input order', () => {
    const unsorted = [evening('2026-05-02'), morning('2026-05-01'), morning('2026-05-02')];
    const sorted = [morning('2026-05-01'), morning('2026-05-02'), evening('2026-05-02')];
    expect(shiftSetSignature(unsorted)).toBe(shiftSetSignature(sorted));
    expect(shiftSetSignature(unsorted)).toBe(
      '2026-05-01|Morning,2026-05-02|Morning,2026-05-02|Evening'
    );
  });

  it('normalizes numeric and string slots and collapses duplicate pairs', () => {
    const a = shiftSetSignature([
      { orderDate: '2026-05-01T00:00:00', timeSlot: 1 },
      { orderDate: '2026-05-01', timeSlot: 'Morning' }
    ]);
    const b = shiftSetSignature([{ orderDate: '2026-05-01', timeSlot: 'morning' }]);
    expect(a).toBe(b);
    expect(a).toBe('2026-05-01|Morning');
  });
});

describe('duplicate-shift confirmation session', () => {
  const shiftA = [morning('2026-05-01')];
  const shiftB = [evening('2026-05-01')];

  it('asks once for a new duplicate booking and then allows the create', () => {
    const session = new DuplicateShiftConfirmationSession();
    const payloads = [payload(shiftA)];

    const first = session.decide({
      orderId: null,
      payloads,
      conflictFlags: [true],
      repromptIfDeclined: false
    });
    expect(first.action).toBe('prompt');
    expect(first.prompted).toEqual([{ bookingIndex: 0, signature: shiftSetSignature(shiftA) }]);

    session.accept(null, first.prompted[0]!.bookingIndex, first.prompted[0]!.signature);
    const create = session.decide({
      orderId: null,
      payloads,
      conflictFlags: [true],
      repromptIfDeclined: false
    });
    expect(create.action).toBe('save');
    expect(create.allowDoubleBooking).toEqual([true]);
  });

  it('does not ask again on subsequent autosaves of the same order and shift', () => {
    const session = new DuplicateShiftConfirmationSession();
    const signature = shiftSetSignature(shiftA);
    session.accept(null, 0, signature);
    session.reassociateCreatedOrder(0, 42);

    for (let i = 0; i < 3; i++) {
      const decision = session.decide({
        orderId: 42,
        payloads: [payload(shiftA)],
        conflictFlags: [true],
        repromptIfDeclined: false
      });
      expect(decision.action).toBe('save');
      expect(decision.allowDoubleBooking).toEqual([true]);
    }
  });

  it('keeps the confirmation when other fields change but the shift set does not', () => {
    const session = new DuplicateShiftConfirmationSession();
    session.accept(null, 0, shiftSetSignature(shiftA));
    session.reassociateCreatedOrder(0, 7);

    const decision = session.decide({
      orderId: 7,
      payloads: [payload(shiftA)],
      conflictFlags: [true],
      repromptIfDeclined: false
    });
    expect(decision.action).toBe('save');
    expect(decision.allowDoubleBooking).toEqual([true]);
  });

  it('asks again when the order moves to a different conflicting shift', () => {
    const session = new DuplicateShiftConfirmationSession();
    session.accept(null, 0, shiftSetSignature(shiftA));
    session.reassociateCreatedOrder(0, 7);

    const decision = session.decide({
      orderId: 7,
      payloads: [payload(shiftB)],
      conflictFlags: [true],
      repromptIfDeclined: false
    });
    expect(decision.action).toBe('prompt');
    expect(decision.prompted[0]?.signature).toBe(shiftSetSignature(shiftB));
  });

  it('does not save a cancelled shift and does not ask again for ordinary edits of that shift', () => {
    const session = new DuplicateShiftConfirmationSession();
    const prompted = session.decide({
      orderId: null,
      payloads: [payload(shiftA)],
      conflictFlags: [true],
      repromptIfDeclined: false
    });
    expect(prompted.action).toBe('prompt');
    session.decline(null, 0, prompted.prompted[0]!.signature);

    const afterEdit = session.decide({
      orderId: null,
      payloads: [payload(shiftA)],
      conflictFlags: [true],
      repromptIfDeclined: false
    });
    expect(afterEdit.action).toBe('block');
    expect(afterEdit.allowDoubleBooking).toEqual([]);

    const otherShift = session.decide({
      orderId: null,
      payloads: [payload(shiftB)],
      conflictFlags: [true],
      repromptIfDeclined: false
    });
    expect(otherShift.action).toBe('prompt');
  });

  it('allows an explicit force-save after cancellation and remembers that shift', () => {
    const session = new DuplicateShiftConfirmationSession();
    session.decline(null, 0, shiftSetSignature(shiftA));

    session.acceptPayloads(null, [payload(shiftA)]);
    const forced = session.decide({
      orderId: null,
      payloads: [payload(shiftA)],
      conflictFlags: [true],
      repromptIfDeclined: false
    });
    expect(forced.action).toBe('save');
    expect(forced.allowDoubleBooking).toEqual([true]);

    const laterAutosave = session.decide({
      orderId: null,
      payloads: [payload(shiftA)],
      conflictFlags: [true],
      repromptIfDeclined: false
    });
    expect(laterAutosave.action).toBe('save');
  });

  it('does not ask for an existing order on the shift that was loaded with it', () => {
    const session = new DuplicateShiftConfirmationSession();
    session.seedLoadedOrder(15, shiftA);

    const decision = session.decide({
      orderId: 15,
      payloads: [payload(shiftA)],
      conflictFlags: [true],
      repromptIfDeclined: false
    });
    expect(decision.action).toBe('save');
    expect(decision.allowDoubleBooking).toEqual([true]);
  });

  it('asks when an existing order is moved onto a different conflicting shift', () => {
    const session = new DuplicateShiftConfirmationSession();
    session.seedLoadedOrder(15, shiftA);

    const decision = session.decide({
      orderId: 15,
      payloads: [payload(shiftB)],
      conflictFlags: [true],
      repromptIfDeclined: false
    });
    expect(decision.action).toBe('prompt');
    expect(decision.prompted[0]?.signature).toBe(shiftSetSignature(shiftB));
  });

  it('opens only one dialog when more saves arrive while the first dialog is open', () => {
    const session = new DuplicateShiftConfirmationSession();
    const lock = new ShiftConflictDialogLock();
    const payloads = [payload(shiftA)];
    let dialogs = 0;
    let saveInFlight = false;
    let pending = false;

    const request = (): void => {
      if (saveInFlight) {
        pending = true;
        return;
      }
      saveInFlight = true;
      const decision = session.decide({
        orderId: null,
        payloads,
        conflictFlags: [true],
        repromptIfDeclined: false
      });
      if (decision.action === 'prompt' && lock.tryAcquire()) {
        dialogs++;
      }
    };

    request();
    request();
    request();

    expect(dialogs).toBe(1);
    expect(lock.isOpen).toBe(true);
    expect(pending).toBe(true);
    expect(lock.tryAcquire()).toBe(false);
  });

  it('keeps the accepted signature on the new order id before a queued autosave', () => {
    const session = new DuplicateShiftConfirmationSession();
    const signature = shiftSetSignature(shiftA);
    session.accept(null, 0, signature);

    const beforeId = session.decide({
      orderId: 99,
      payloads: [payload(shiftA)],
      conflictFlags: [true],
      repromptIfDeclined: false
    });
    expect(beforeId.action).toBe('prompt');

    session.reassociateCreatedOrder(0, 99);
    const queued = session.decide({
      orderId: 99,
      payloads: [payload(shiftA)],
      conflictFlags: [true],
      repromptIfDeclined: false
    });
    expect(queued.action).toBe('save');
    expect(queued.allowDoubleBooking).toEqual([true]);
  });

  it('does not ask again on leave or minimize after the shift was already accepted', () => {
    const session = new DuplicateShiftConfirmationSession();
    session.accept(null, 0, shiftSetSignature(shiftA));
    session.reassociateCreatedOrder(0, 5);

    const leave = session.decide({
      orderId: 5,
      payloads: [payload(shiftA)],
      conflictFlags: [true],
      repromptIfDeclined: true
    });
    expect(leave.action).toBe('save');
    expect(leave.allowDoubleBooking).toEqual([true]);
  });

  it('does not carry confirmations into a completely new order', () => {
    const previous = new DuplicateShiftConfirmationSession();
    previous.accept(null, 0, shiftSetSignature(shiftA));
    previous.reassociateCreatedOrder(0, 5);

    const fresh = new DuplicateShiftConfirmationSession();
    const decision = fresh.decide({
      orderId: null,
      payloads: [payload(shiftA)],
      conflictFlags: [true],
      repromptIfDeclined: false
    });
    expect(decision.action).toBe('prompt');

    previous.clear();
    const cleared = previous.decide({
      orderId: 5,
      payloads: [payload(shiftA)],
      conflictFlags: [true],
      repromptIfDeclined: false
    });
    expect(cleared.action).toBe('prompt');
  });

  it('tracks each booking section on its own and only rekeys the created booking', () => {
    const session = new DuplicateShiftConfirmationSession();
    session.accept(null, 0, shiftSetSignature(shiftA));
    session.accept(null, 1, shiftSetSignature(shiftB));
    session.reassociateCreatedOrder(0, 20);

    const primary = session.decide({
      orderId: 20,
      payloads: [payload(shiftA)],
      conflictFlags: [true],
      repromptIfDeclined: false
    });
    expect(primary.action).toBe('save');

    const otherBooking = session.decide({
      orderId: 20,
      payloads: [payload(shiftB)],
      conflictFlags: [true],
      repromptIfDeclined: false
    });
    expect(otherBooking.action).toBe('prompt');

    const stillNew = session.decide({
      orderId: null,
      payloads: [payload(shiftA), payload(shiftB)],
      conflictFlags: [true, true],
      repromptIfDeclined: false
    });
    expect(stillNew.action).toBe('prompt');
    expect(stillNew.prompted.map((item) => item.bookingIndex)).toEqual([0]);
  });

  it('saves without the double-booking flag when the selected shift is free', () => {
    const session = new DuplicateShiftConfirmationSession();
    const decision = session.decide({
      orderId: null,
      payloads: [payload(shiftA)],
      conflictFlags: [false],
      repromptIfDeclined: false
    });
    expect(decision.action).toBe('save');
    expect(decision.allowDoubleBooking).toEqual([false]);
  });
});
