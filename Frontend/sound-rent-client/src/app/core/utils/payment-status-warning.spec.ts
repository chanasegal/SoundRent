import { describe, expect, it } from 'vitest';

import { shouldWarnUnsetPaymentStatus } from './payment-status-warning';

describe('shouldWarnUnsetPaymentStatus', () => {
  it('does not warn when there are no equipment codes and payment is missing', () => {
    expect(shouldWarnUnsetPaymentStatus('none', [])).toBe(false);
    expect(shouldWarnUnsetPaymentStatus('none', [[]])).toBe(false);
  });

  it('does not warn for equipment quantities and empty code placeholders', () => {
    expect(
      shouldWarnUnsetPaymentStatus('none', [
        ['', '   ', null],
        []
      ])
    ).toBe(false);
  });

  it('warns when one code is assigned and payment is missing', () => {
    expect(shouldWarnUnsetPaymentStatus('none', [['MX-1']])).toBe(true);
  });

  it('does not warn when a code is assigned and payment status is filled', () => {
    expect(shouldWarnUnsetPaymentStatus('paid', [['MX-1']])).toBe(false);
    expect(shouldWarnUnsetPaymentStatus('unpaid', [['MX-1']])).toBe(false);
  });

  it('warns when only one of several rows has a code and payment is missing', () => {
    expect(
      shouldWarnUnsetPaymentStatus('none', [
        [],
        ['', '  '],
        ['  ACC-4  ']
      ])
    ).toBe(true);
  });
});
