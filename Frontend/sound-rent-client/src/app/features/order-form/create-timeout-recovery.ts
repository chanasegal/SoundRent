import { OrderCreateUpdateDto, OrderDto, OrderLoanedEquipmentDto, OrderShiftDto } from '../../core/models/order.model';

/** Gateway / browser failures where the server may already have committed the create. */
export function isOrderTransportFailure(error: unknown): boolean {
  if (typeof error !== 'object' || error === null || !('status' in error)) {
    return false;
  }
  const status = (error as { status?: unknown }).status;
  return status === 0 || status === 408 || status === 504;
}

const RECOVERY_WINDOW_MS = 3 * 60 * 1000;

function digitsOnly(value: string | null | undefined): string {
  return (value ?? '').replace(/\D/g, '');
}

function serialSignature(lines: OrderLoanedEquipmentDto[] | null | undefined): string {
  const parts: string[] = [];
  for (const line of lines ?? []) {
    const definitionId = line.inventoryDefinitionId ?? 0;
    for (const note of line.notes ?? []) {
      const code = (note.content ?? '').trim().toLowerCase();
      if (!code || note.isReturned === true) {
        continue;
      }
      parts.push(`${definitionId}|${code}`);
    }
  }
  parts.sort();
  return parts.join(',');
}

function shiftSignature(shifts: OrderShiftDto[] | null | undefined): string {
  return [...(shifts ?? [])]
    .map((shift) => `${shift.orderDate}|${String(shift.timeSlot)}`)
    .sort()
    .join(',');
}

/**
 * After a create request times out, adopt the order only when one recent row
 * matches this payload's phone, shifts, and serials. Any other result stays unsaved
 * so an unrelated order is never treated as the create that just failed.
 */
export function findRecoverableCreatedOrder(
  candidates: OrderDto[],
  payload: Pick<OrderCreateUpdateDto, 'phone' | 'shifts' | 'loanedEquipments'>,
  nowMs: number
): OrderDto | null {
  const phone = digitsOnly(payload.phone);
  if (!phone) {
    return null;
  }
  const serials = serialSignature(payload.loanedEquipments);
  const shifts = shiftSignature(payload.shifts);
  const matches = candidates.filter((order) => {
    if (order.isCancelled) {
      return false;
    }
    if (digitsOnly(order.phone) !== phone) {
      return false;
    }
    const createdMs = Date.parse(order.createdAt);
    if (!Number.isFinite(createdMs) || nowMs - createdMs > RECOVERY_WINDOW_MS || createdMs > nowMs + 5_000) {
      return false;
    }
    return serialSignature(order.loanedEquipments) === serials && shiftSignature(order.shifts) === shifts;
  });
  return matches.length === 1 ? matches[0]! : null;
}
