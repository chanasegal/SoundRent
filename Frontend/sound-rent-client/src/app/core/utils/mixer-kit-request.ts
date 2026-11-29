/**
 * Decides whether a mixer-kit load should start, join an in-flight load, or reuse
 * a result from the current order and reservation. This is not a timed cache:
 * any change of mixer generation, order, or reservation is a new check.
 */

export interface MixerKitRequestContext {
  serialKey: string;
  session: number;
  epoch: number;
  excludeOrderId: number | null;
  reservationKey: string;
}

export type MixerKitRequestPlan = 'start' | 'join' | 'reuse';

export function mixerKitRequestKey(context: MixerKitRequestContext): string {
  return [
    context.serialKey,
    context.session,
    context.epoch,
    context.excludeOrderId ?? '',
    context.reservationKey
  ].join('|');
}

export function availabilityContextKey(
  session: number,
  excludeOrderId: number | null,
  reservationKey: string
): string {
  return `${session}|${excludeOrderId ?? ''}|${reservationKey}`;
}

/**
 * `join` while the same mixer, generation, order, and reservation are already loading.
 * `reuse` when that load already finished for the same context.
 */
export function planMixerKitRequest(
  requestKey: string,
  inFlightKey: string | null,
  appliedKey: string | null
): MixerKitRequestPlan {
  if (inFlightKey != null && inFlightKey === requestKey) {
    return 'join';
  }
  if (appliedKey != null && appliedKey === requestKey) {
    return 'reuse';
  }
  return 'start';
}

/** A kit response may update the form only for the context that started it. */
export function shouldApplyMixerKitResult(args: {
  started: MixerKitRequestContext;
  current: MixerKitRequestContext;
  mixerStillSelected: boolean;
  availabilityConfirmed: boolean;
}): boolean {
  if (!args.availabilityConfirmed || !args.mixerStillSelected) {
    return false;
  }
  return mixerKitRequestKey(args.started) === mixerKitRequestKey(args.current);
}

/**
 * Form-wide refresh should not repeat definitions confirmed for this exact
 * order and reservation. A different context fetches every requested id again.
 */
export function definitionIdsMissingAvailability(
  requestedIds: number[],
  confirmedIds: ReadonlySet<number>,
  confirmedContextKey: string | null,
  currentContextKey: string
): number[] {
  if (confirmedContextKey == null || confirmedContextKey !== currentContextKey) {
    return [...requestedIds];
  }
  return requestedIds.filter((id) => !confirmedIds.has(id));
}

/** Pending checks are only those whose mixer is still selected. */
export function selectedMixerKitSerials(
  inFlightSerials: readonly string[],
  isSelected: (serial: string) => boolean
): string[] {
  return inFlightSerials.filter((serial) => isSelected(serial));
}

/** Background kit checks never lock the order form. */
export const MIXER_KIT_CHECK_BLOCKS_FORM = false;
