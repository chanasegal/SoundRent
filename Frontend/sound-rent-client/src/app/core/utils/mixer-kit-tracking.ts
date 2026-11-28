import { LoanedEquipmentType } from '../models/enums';
import { isSameSerialCode } from './mixer-default-accessory-merge';

/** Stable key for one accessory row (catalog id preferred, otherwise system type). */
export function accessoryRowKey(
  inventoryDefinitionId: number | null,
  loanedEquipmentType: LoanedEquipmentType | null
): string {
  if (inventoryDefinitionId != null && inventoryDefinitionId > 0) {
    return `def:${inventoryDefinitionId}`;
  }
  if (loanedEquipmentType != null) {
    return `type:${String(loanedEquipmentType)}`;
  }
  return 'unknown';
}

export function mixerSerialKey(code: string): string {
  return code.trim().toLocaleLowerCase();
}

/** One accessory row touched by a single mixer serial's default kit. */
export interface MixerKitSlotRecord {
  rowKey: string;
  inventoryDefinitionId: number | null;
  loanedEquipmentType: LoanedEquipmentType | null;
  /** Serials this mixer inserted. User-selected codes are never stored here. */
  codes: string[];
  uncodedCount: number;
  createdRow: boolean;
  /** Quantity of a pre-existing row before this kit raised it. Null when the kit created the row. */
  quantityBefore: number | null;
}

export interface MixerKitLedger {
  byMixer: Map<string, MixerKitSlotRecord[]>;
  /** rowKey → serials the user selected themselves. */
  userCodes: Map<string, string[]>;
  /** rowKey → quantity the user typed. Absent when they never edited quantity. */
  userQuantity: Map<string, number>;
  /** Rows inserted by a kit rather than by the user. Survives until the last kit contributor is removed. */
  rowsCreatedByKit: Set<string>;
}

export function createMixerKitLedger(): MixerKitLedger {
  return {
    byMixer: new Map(),
    userCodes: new Map(),
    userQuantity: new Map(),
    rowsCreatedByKit: new Set()
  };
}

export function recordUserAccessoryCode(
  ledger: MixerKitLedger,
  inventoryDefinitionId: number | null,
  loanedEquipmentType: LoanedEquipmentType | null,
  code: string
): void {
  const trimmed = code.trim();
  if (!trimmed) {
    return;
  }
  const key = accessoryRowKey(inventoryDefinitionId, loanedEquipmentType);
  const list = ledger.userCodes.get(key) ?? [];
  if (!list.some((existing) => isSameSerialCode(existing, trimmed))) {
    list.push(trimmed);
  }
  ledger.userCodes.set(key, list);
}

export function recordUserAccessoryQuantity(
  ledger: MixerKitLedger,
  inventoryDefinitionId: number | null,
  loanedEquipmentType: LoanedEquipmentType | null,
  quantity: number
): void {
  if (!Number.isFinite(quantity) || quantity < 1) {
    return;
  }
  ledger.userQuantity.set(accessoryRowKey(inventoryDefinitionId, loanedEquipmentType), quantity);
}

/**
 * Remember serials and uncoded slots a mixer kit actually inserted.
 * Codes the user already owns are ignored so removal cannot take them away.
 */
export function recordMixerKitInsertion(
  ledger: MixerKitLedger,
  mixerSerial: string,
  slot: MixerKitSlotRecord
): void {
  const mixerKey = mixerSerialKey(mixerSerial);
  if (!mixerKey) {
    return;
  }
  const userOwned = new Set(
    (ledger.userCodes.get(slot.rowKey) ?? []).map((code) => code.trim().toLocaleLowerCase())
  );
  const codes = slot.codes
    .map((code) => code.trim())
    .filter((code) => code.length > 0 && !userOwned.has(code.toLocaleLowerCase()));

  const slots = ledger.byMixer.get(mixerKey) ?? [];
  const prior = slots.find((existing) => existing.rowKey === slot.rowKey);
  if (prior) {
    for (const code of codes) {
      if (!prior.codes.some((existing) => isSameSerialCode(existing, code))) {
        prior.codes.push(code);
      }
    }
    prior.uncodedCount += slot.uncodedCount;
    prior.createdRow = prior.createdRow || slot.createdRow;
    if (prior.quantityBefore == null && slot.quantityBefore != null) {
      prior.quantityBefore = slot.quantityBefore;
    }
  } else if (codes.length > 0 || slot.uncodedCount > 0 || slot.createdRow) {
    slots.push({
      ...slot,
      codes: [...codes],
      uncodedCount: slot.uncodedCount
    });
  }
  if (slot.createdRow) {
    ledger.rowsCreatedByKit.add(slot.rowKey);
  }
  ledger.byMixer.set(mixerKey, slots);
}

export interface MixerKitRemoval {
  rowKey: string;
  inventoryDefinitionId: number | null;
  loanedEquipmentType: LoanedEquipmentType | null;
  codesToRemove: string[];
  removeRow: boolean;
  quantity: number;
}

/**
 * Drop one mixer serial's automatic kit insertions.
 * A code stays when another remaining mixer still inserted it, or the user selected it.
 * The ledger entry for `mixerSerial` is consumed.
 */
export function planMixerKitRemoval(
  ledger: MixerKitLedger,
  mixerSerial: string,
  currentCodesByRow: Map<string, string[]>
): MixerKitRemoval[] {
  const mixerKey = mixerSerialKey(mixerSerial);
  const mine = ledger.byMixer.get(mixerKey) ?? [];
  ledger.byMixer.delete(mixerKey);
  if (mine.length === 0) {
    return [];
  }

  const keptCodes = new Map<string, string[]>();
  const keptUncoded = new Map<string, number>();
  const keptCreated = new Set<string>();
  for (const [other, slots] of ledger.byMixer) {
    if (other === mixerKey) {
      continue;
    }
    for (const slot of slots) {
      const codes = keptCodes.get(slot.rowKey) ?? [];
      for (const code of slot.codes) {
        if (!codes.some((existing) => isSameSerialCode(existing, code))) {
          codes.push(code);
        }
      }
      keptCodes.set(slot.rowKey, codes);
      keptUncoded.set(slot.rowKey, (keptUncoded.get(slot.rowKey) ?? 0) + slot.uncodedCount);
      if (slot.createdRow) {
        keptCreated.add(slot.rowKey);
      }
    }
  }

  const removals: MixerKitRemoval[] = [];
  for (const slot of mine) {
    const user = ledger.userCodes.get(slot.rowKey) ?? [];
    const stillRequired = keptCodes.get(slot.rowKey) ?? [];
    const codesToRemove = slot.codes.filter(
      (code) =>
        !user.some((owned) => isSameSerialCode(owned, code)) &&
        !stillRequired.some((required) => isSameSerialCode(required, code))
    );
    const currentCodes = currentCodesByRow.get(slot.rowKey) ?? [];
    const remaining = currentCodes.filter(
      (code) => !codesToRemove.some((removed) => isSameSerialCode(removed, code))
    );
    const uncodedLeft = keptUncoded.get(slot.rowKey) ?? 0;
    const userLeft = user.filter((code) => remaining.some((kept) => isSameSerialCode(kept, code)));
    const otherStillNeedsRow =
      keptCreated.has(slot.rowKey) || stillRequired.length > 0 || uncodedLeft > 0;
    const userSetQuantity = ledger.userQuantity.has(slot.rowKey);
    const removeRow =
      ledger.rowsCreatedByKit.has(slot.rowKey) &&
      !otherStillNeedsRow &&
      userLeft.length === 0 &&
      remaining.length === 0 &&
      !userSetQuantity;
    if (removeRow) {
      ledger.rowsCreatedByKit.delete(slot.rowKey);
    }

    const quantityFloor = userSetQuantity
      ? (ledger.userQuantity.get(slot.rowKey) ?? 1)
      : slot.createdRow
        ? 1
        : (slot.quantityBefore ?? 1);
    const quantity = Math.max(quantityFloor, remaining.length, uncodedLeft, 1);

    removals.push({
      rowKey: slot.rowKey,
      inventoryDefinitionId: slot.inventoryDefinitionId,
      loanedEquipmentType: slot.loanedEquipmentType,
      codesToRemove,
      removeRow,
      quantity
    });
  }

  return removals;
}
