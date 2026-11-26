/**
 * Identity of an order payload for autosave dirty-checking.
 * `allowDoubleBooking` is a per-request permission flag, not form data, so it is omitted.
 * Every other field stays in the key.
 */
export function orderPayloadDirtyKey(
  payloads: readonly { allowDoubleBooking?: boolean }[]
): string {
  return JSON.stringify(
    payloads.map((payload) => {
      const { allowDoubleBooking: _allowDoubleBooking, ...rest } = payload;
      return rest;
    })
  );
}
