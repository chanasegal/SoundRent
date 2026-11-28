import { describe, expect, it } from 'vitest';

import { LoanedEquipmentType } from '../models/enums';
import {
  accessoryRowKey,
  createMixerKitLedger,
  planMixerKitRemoval,
  recordMixerKitInsertion,
  recordUserAccessoryCode,
  recordUserAccessoryQuantity
} from './mixer-kit-tracking';

describe('mixer kit tracking', () => {
  it('removes only the codes inserted by the mixer that was dropped', () => {
    const ledger = createMixerKitLedger();
    const rowKey = accessoryRowKey(20, LoanedEquipmentType.Xlr);
    recordMixerKitInsertion(ledger, '10', {
      rowKey,
      inventoryDefinitionId: 20,
      loanedEquipmentType: LoanedEquipmentType.Xlr,
      codes: ['7'],
      uncodedCount: 0,
      createdRow: true,
      quantityBefore: null
    });
    recordUserAccessoryCode(ledger, 20, LoanedEquipmentType.Xlr, '8');

    const removals = planMixerKitRemoval(
      ledger,
      '10',
      new Map([[rowKey, ['7', '8']]])
    );

    expect(removals).toHaveLength(1);
    expect(removals[0]?.codesToRemove).toEqual(['7']);
    expect(removals[0]?.removeRow).toBe(false);
  });

  it('keeps a shared kit code until the last mixer that inserted it is removed', () => {
    const ledger = createMixerKitLedger();
    const rowKey = accessoryRowKey(20, LoanedEquipmentType.Xlr);
    const slot = {
      rowKey,
      inventoryDefinitionId: 20,
      loanedEquipmentType: LoanedEquipmentType.Xlr,
      codes: ['7'],
      uncodedCount: 0,
      createdRow: true,
      quantityBefore: null
    };
    recordMixerKitInsertion(ledger, '10', slot);
    recordMixerKitInsertion(ledger, '11', { ...slot, createdRow: false });

    const first = planMixerKitRemoval(ledger, '10', new Map([[rowKey, ['7']]]));
    expect(first[0]?.codesToRemove).toEqual([]);
    expect(first[0]?.removeRow).toBe(false);

    const second = planMixerKitRemoval(ledger, '11', new Map([[rowKey, ['7']]]));
    expect(second[0]?.codesToRemove).toEqual(['7']);
    expect(second[0]?.removeRow).toBe(true);
  });

  it('does not record a code the user already selected as a kit insertion', () => {
    const ledger = createMixerKitLedger();
    const rowKey = accessoryRowKey(20, LoanedEquipmentType.Microphone);
    recordUserAccessoryCode(ledger, 20, LoanedEquipmentType.Microphone, '3');
    recordMixerKitInsertion(ledger, '10', {
      rowKey,
      inventoryDefinitionId: 20,
      loanedEquipmentType: LoanedEquipmentType.Microphone,
      codes: ['3'],
      uncodedCount: 0,
      createdRow: false,
      quantityBefore: 1
    });

    const removals = planMixerKitRemoval(ledger, '10', new Map([[rowKey, ['3']]]));
    expect(removals).toEqual([]);
  });

  it('keeps a kit-created row when the user set a quantity', () => {
    const ledger = createMixerKitLedger();
    const rowKey = accessoryRowKey(20, LoanedEquipmentType.Xlr);
    recordMixerKitInsertion(ledger, '10', {
      rowKey,
      inventoryDefinitionId: 20,
      loanedEquipmentType: LoanedEquipmentType.Xlr,
      codes: ['7'],
      uncodedCount: 0,
      createdRow: true,
      quantityBefore: null
    });
    recordUserAccessoryQuantity(ledger, 20, LoanedEquipmentType.Xlr, 4);

    const removals = planMixerKitRemoval(ledger, '10', new Map([[rowKey, ['7']]]));
    expect(removals[0]?.removeRow).toBe(false);
    expect(removals[0]?.codesToRemove).toEqual(['7']);
    expect(removals[0]?.quantity).toBe(4);
  });
});
