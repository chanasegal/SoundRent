import { TimeSlot } from '../../core/models/enums';

/** One date + slot pair from an order payload or a loaded booking. */
export interface ShiftRef {
  orderDate?: string | null;
  timeSlot?: TimeSlot | number | string | null;
}

export interface DuplicateShiftPayloadRef {
  shifts?: readonly ShiftRef[] | null;
}

/** A conflicting booking the dialog is asking the user to allow. */
export interface PromptedShiftSignature {
  bookingIndex: number;
  signature: string;
}

export interface DuplicateShiftDecision {
  /** `prompt` asks once; `block` skips the write after a decline; `save` may proceed. */
  action: 'save' | 'prompt' | 'block';
  /** Parallel to the payloads passed into `decide`. Ignored unless `action` is `save`. */
  allowDoubleBooking: boolean[];
  /** Signatures to record when the user accepts the dialog. */
  prompted: PromptedShiftSignature[];
}

/**
 * Remembers duplicate-shift answers for one order-form instance.
 * Keys are `new:{bookingIndex}` until the create response returns an id, then `order:{id}`.
 * Nothing here is stored on a service, in localStorage, or across form instances.
 */
export class DuplicateShiftConfirmationSession {
  private readonly accepted = new Set<string>();
  private readonly declined = new Set<string>();

  clear(): void {
    this.accepted.clear();
    this.declined.clear();
  }

  /** Remember the shifts that were on an order when it was loaded. Does not accept any other shift. */
  seedLoadedOrder(orderId: number, shifts: readonly ShiftRef[] | null | undefined): void {
    this.accept(orderId, 0, shiftSetSignature(shifts));
  }

  accept(orderId: number | null, bookingIndex: number, signature: string): void {
    if (!signature) {
      return;
    }
    const key = this.storageKey(orderId, bookingIndex, signature);
    this.declined.delete(key);
    this.accepted.add(key);
  }

  decline(orderId: number | null, bookingIndex: number, signature: string): void {
    if (!signature) {
      return;
    }
    const key = this.storageKey(orderId, bookingIndex, signature);
    this.accepted.delete(key);
    this.declined.add(key);
  }

  /** Explicit confirm / force-save: the current payload shift sets are allowed for this order. */
  acceptPayloads(
    orderId: number | null,
    payloads: readonly DuplicateShiftPayloadRef[]
  ): void {
    payloads.forEach((payload, index) => {
      this.accept(orderId, index, shiftSetSignature(payload.shifts));
    });
  }

  /**
   * The first autosave create stored answers under `new:{bookingIndex}`.
   * Move that booking's answers onto the id the server just assigned.
   * Other new-booking indexes belong to separate creates and stay put.
   */
  reassociateCreatedOrder(bookingIndex: number, newOrderId: number): void {
    const fromPrefix = `new:${bookingIndex}::`;
    const toPrefix = `order:${newOrderId}::`;
    for (const bucket of [this.accepted, this.declined]) {
      const moves: string[] = [];
      for (const key of bucket) {
        if (key.startsWith(fromPrefix)) {
          moves.push(key);
        }
      }
      for (const key of moves) {
        bucket.delete(key);
        bucket.add(toPrefix + key.slice(fromPrefix.length));
      }
    }
  }

  decide(args: {
    orderId: number | null;
    payloads: readonly DuplicateShiftPayloadRef[];
    conflictFlags: readonly boolean[];
    /**
     * Autosave stays quiet after Cancel. An explicit save or leave asks again
     * so the user can still proceed without the badge button.
     */
    repromptIfDeclined: boolean;
  }): DuplicateShiftDecision {
    const prompted: PromptedShiftSignature[] = [];
    let blocked = false;
    const allowDoubleBooking = args.payloads.map((payload, index) => {
      if (args.conflictFlags[index] !== true) {
        return false;
      }
      const signature = shiftSetSignature(payload.shifts);
      if (!signature) {
        return false;
      }
      if (this.isAccepted(args.orderId, index, signature)) {
        return true;
      }
      if (this.isDeclined(args.orderId, index, signature) && !args.repromptIfDeclined) {
        blocked = true;
        return false;
      }
      prompted.push({ bookingIndex: index, signature });
      return false;
    });

    if (prompted.length > 0) {
      return { action: 'prompt', allowDoubleBooking: [], prompted };
    }
    if (blocked) {
      return { action: 'block', allowDoubleBooking: [], prompted: [] };
    }
    return { action: 'save', allowDoubleBooking, prompted: [] };
  }

  private isAccepted(orderId: number | null, bookingIndex: number, signature: string): boolean {
    return this.accepted.has(this.storageKey(orderId, bookingIndex, signature));
  }

  private isDeclined(orderId: number | null, bookingIndex: number, signature: string): boolean {
    return this.declined.has(this.storageKey(orderId, bookingIndex, signature));
  }

  private storageKey(orderId: number | null, bookingIndex: number, signature: string): string {
    const owner = orderId != null ? `order:${orderId}` : `new:${bookingIndex}`;
    return `${owner}::${signature}`;
  }
}

/**
 * One confirmation at a time. A second acquire fails so an overlapping probe
 * cannot open another dialog while the first is still up.
 */
export class ShiftConflictDialogLock {
  private open = false;

  get isOpen(): boolean {
    return this.open;
  }

  tryAcquire(): boolean {
    if (this.open) {
      return false;
    }
    this.open = true;
    return true;
  }

  release(): void {
    this.open = false;
  }
}

/**
 * Stable signature for a booking's shift set.
 * Pairs are normalized and sorted by date, then morning before evening.
 */
export function shiftSetSignature(shifts: readonly ShiftRef[] | null | undefined): string {
  if (!shifts || shifts.length === 0) {
    return '';
  }

  const parts = new Set<string>();
  for (const shift of shifts) {
    const date = normalizeShiftDate(shift?.orderDate);
    const slot = normalizeTimeSlot(shift?.timeSlot);
    if (!date || !slot) {
      continue;
    }
    parts.add(`${date}|${slot}`);
  }

  if (parts.size === 0) {
    return [...shifts]
      .map((shift) => `${String(shift?.orderDate ?? '').trim()}|${String(shift?.timeSlot ?? '').trim()}`)
      .sort()
      .join(',');
  }

  return [...parts].sort(compareShiftParts).join(',');
}

function compareShiftParts(left: string, right: string): number {
  const [leftDate, leftSlot] = left.split('|');
  const [rightDate, rightSlot] = right.split('|');
  const dateCmp = (leftDate ?? '').localeCompare(rightDate ?? '');
  if (dateCmp !== 0) {
    return dateCmp;
  }
  return slotRank(leftSlot ?? '') - slotRank(rightSlot ?? '');
}

function slotRank(slot: string): number {
  if (slot === TimeSlot.Morning) {
    return 0;
  }
  if (slot === TimeSlot.Evening) {
    return 1;
  }
  return 2;
}

function normalizeShiftDate(value: string | null | undefined): string {
  if (typeof value !== 'string') {
    return '';
  }
  const trimmed = value.trim();
  if (!trimmed) {
    return '';
  }
  const datePart = trimmed.length >= 10 ? trimmed.slice(0, 10) : trimmed;
  return /^\d{4}-\d{2}-\d{2}$/.test(datePart) ? datePart : '';
}

function normalizeTimeSlot(value: ShiftRef['timeSlot']): string {
  if (value === TimeSlot.Morning || value === 'Morning' || value === 'morning' || value === 1 || value === '1') {
    return TimeSlot.Morning;
  }
  if (value === TimeSlot.Evening || value === 'Evening' || value === 'evening' || value === 2 || value === '2') {
    return TimeSlot.Evening;
  }
  return '';
}
