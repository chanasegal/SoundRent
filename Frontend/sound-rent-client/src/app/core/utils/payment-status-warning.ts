import { isAssignedEquipmentCode } from './order-active-loans';

/**
 * Unset payment is warned only after at least one real equipment serial/code
 * is assigned. Each group is one row's selected codes (committed rows and
 * in-progress drafts, including mixer units and kit accessories).
 * Requested quantities, equipment definitions, and empty placeholders are not codes.
 */
export function shouldWarnUnsetPaymentStatus(
  paymentStatus: string | null | undefined,
  assignedCodeGroups: readonly (readonly (string | null | undefined)[] | null | undefined)[]
): boolean {
  if (paymentStatus !== 'none') {
    return false;
  }

  return assignedCodeGroups.some((group) =>
    (group ?? []).some((code) => isAssignedEquipmentCode(code))
  );
}
