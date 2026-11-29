import { describe, expect, it } from 'vitest';

import {
  MIXER_KIT_CHECK_BLOCKS_FORM,
  MixerKitRequestContext,
  availabilityContextKey,
  definitionIdsMissingAvailability,
  mixerKitRequestKey,
  planMixerKitRequest,
  selectedMixerKitSerials,
  shouldApplyMixerKitResult
} from './mixer-kit-request';

const context: MixerKitRequestContext = {
  serialKey: '10',
  session: 1,
  epoch: 0,
  excludeOrderId: null,
  reservationKey: '2026-11-29|Morning'
};

describe('mixer kit request deduplication', () => {
  const key = mixerKitRequestKey(context);

  it('starts once, then joins the in-flight load and reuses the finished one', () => {
    expect(planMixerKitRequest(key, null, null)).toBe('start');
    expect(planMixerKitRequest(key, key, null)).toBe('join');
    expect(planMixerKitRequest(key, null, key)).toBe('reuse');
  });

  it('starts again when the reservation or the mixer generation changes', () => {
    const nextDates = mixerKitRequestKey({ ...context, reservationKey: '2026-11-30|Morning' });
    const removed = mixerKitRequestKey({ ...context, epoch: 1 });
    expect(planMixerKitRequest(nextDates, null, key)).toBe('start');
    expect(planMixerKitRequest(removed, key, key)).toBe('start');
  });

  it('does not request a form-wide refresh for definitions just confirmed', () => {
    const current = availabilityContextKey(1, null, context.reservationKey);
    const missing = definitionIdsMissingAvailability([2, 7, 8], new Set([7, 8]), current, current);
    expect(missing).toEqual([2]);
    expect(
      definitionIdsMissingAvailability([2, 7, 8], new Set([2, 7, 8]), current, current)
    ).toEqual([]);
  });

  it('fetches every definition again when the reservation context changes', () => {
    const previous = availabilityContextKey(1, null, context.reservationKey);
    const current = availabilityContextKey(1, null, '2026-11-30|Morning');
    expect(definitionIdsMissingAvailability([7, 8], new Set([7, 8]), previous, current)).toEqual([
      7, 8
    ]);
  });

  it('applies a confirmed result only while the same mixer is still selected', () => {
    expect(
      shouldApplyMixerKitResult({
        started: context,
        current: context,
        mixerStillSelected: true,
        availabilityConfirmed: true
      })
    ).toBe(true);
    expect(
      shouldApplyMixerKitResult({
        started: context,
        current: context,
        mixerStillSelected: true,
        availabilityConfirmed: false
      })
    ).toBe(false);
    expect(
      shouldApplyMixerKitResult({
        started: context,
        current: { ...context, epoch: 1 },
        mixerStillSelected: false,
        availabilityConfirmed: true
      })
    ).toBe(false);
    expect(
      shouldApplyMixerKitResult({
        started: context,
        current: { ...context, reservationKey: '2026-11-30|Evening' },
        mixerStillSelected: true,
        availabilityConfirmed: true
      })
    ).toBe(false);
  });

  it('selecting and committing one mixer counts one defaults read and one availability read', () => {
    const key = mixerKitRequestKey(context);
    const scope = availabilityContextKey(1, null, context.reservationKey);
    const kitIds = [2, 7, 8];
    let defaultsGets = 0;
    let availabilityPosts = 0;
    let inFlight: string | null = null;
    let applied: string | null = null;

    const begin = (): void => {
      const plan = planMixerKitRequest(key, inFlight, applied);
      if (plan === 'start') {
        defaultsGets += 1;
        availabilityPosts += 1;
        inFlight = key;
      }
    };

    begin();
    begin();
    inFlight = null;
    applied = key;
    begin();

    const formIds = kitIds;
    const confirmed = new Set(kitIds);
    const followUp = definitionIdsMissingAvailability(formIds, confirmed, scope, scope);

    expect(defaultsGets).toBe(1);
    expect(availabilityPosts).toBe(1);
    expect(followUp).toEqual([]);
  });

  it('ignores an in-flight check whose mixer was removed and does not lock the form', () => {
    expect(selectedMixerKitSerials(['10', '11'], (serial) => serial === '11')).toEqual(['11']);
    expect(selectedMixerKitSerials(['10'], () => false)).toEqual([]);
    expect(MIXER_KIT_CHECK_BLOCKS_FORM).toBe(false);
  });
});
