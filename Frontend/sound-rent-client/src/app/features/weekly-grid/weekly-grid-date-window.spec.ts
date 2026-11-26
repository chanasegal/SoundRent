import { describe, expect, it } from 'vitest';

import {
  addLocalDays,
  appendWeek,
  createWeekWindow,
  loadedDateIsos,
  nextWeekStart,
  prependWeek,
  previousWeekStart,
  resolveBoardFocusDate,
  scrollTopAfterPrepend,
  startOfWeekSunday,
  toLocalIsoDate,
  weekStartIsos,
  windowEnd,
  windowStart
} from './weekly-grid-date-window';

const thursday = new Date(2026, 10, 26);
const monday = new Date(2026, 10, 23);
const sunday = new Date(2026, 10, 22);
const wednesday = new Date(2026, 10, 25);

describe('resolveBoardFocusDate', () => {
  it('uses local calendar parts so the iso date does not follow the UTC instant', () => {
    expect(thursday.getDay()).toBe(4);
    expect(monday.getDay()).toBe(1);
    expect(toLocalIsoDate(thursday)).toBe('2026-11-26');
    expect(toLocalIsoDate(monday)).toBe('2026-11-23');
    expect(toLocalIsoDate(new Date(2026, 10, 26, 0, 30))).toBe('2026-11-26');
  });

  it('opens the current week on today when the stored anchor is that week’s Sunday', () => {
    expect(toLocalIsoDate(resolveBoardFocusDate(sunday, thursday))).toBe('2026-11-26');
    expect(toLocalIsoDate(resolveBoardFocusDate(sunday, monday))).toBe('2026-11-23');
    expect(toLocalIsoDate(resolveBoardFocusDate(thursday, thursday))).toBe('2026-11-26');
  });

  it('keeps an explicit weekday and a Sunday in another week', () => {
    expect(toLocalIsoDate(resolveBoardFocusDate(wednesday, thursday))).toBe('2026-11-25');
    const nextSunday = new Date(2026, 10, 29);
    expect(toLocalIsoDate(resolveBoardFocusDate(nextSunday, thursday))).toBe('2026-11-29');
    expect(toLocalIsoDate(resolveBoardFocusDate(sunday, sunday))).toBe('2026-11-22');
  });
});

describe('week window', () => {
  const anchor = startOfWeekSunday(thursday);

  it('starts on the anchor Sunday and initially extends only forward', () => {
    const window = createWeekWindow(anchor);
    expect(toLocalIsoDate(windowStart(window))).toBe('2026-11-22');
    expect(toLocalIsoDate(windowEnd(window))).toBe('2026-12-05');
    expect(weekStartIsos(window)).toEqual(['2026-11-22', '2026-11-29']);
  });

  it('prepends and appends contiguous weeks without duplicates or gaps', () => {
    let window = createWeekWindow(anchor);
    window = prependWeek(window);
    window = prependWeek(window);
    window = appendWeek(window);
    window = prependWeek(window);

    const dates = loadedDateIsos(window);
    expect(new Set(dates).size).toBe(dates.length);
    expect(dates[0]).toBe('2026-11-01');
    expect(dates[dates.length - 1]).toBe('2026-12-12');
    expect(dates).toHaveLength(6 * 7);

    for (let i = 1; i < dates.length; i++) {
      const [year, month, day] = dates[i - 1]!.split('-').map(Number);
      const prev = new Date(year!, month! - 1, day);
      expect(toLocalIsoDate(addLocalDays(prev, 1))).toBe(dates[i]);
    }

    expect(toLocalIsoDate(previousWeekStart(window))).toBe('2026-10-25');
    expect(toLocalIsoDate(nextWeekStart(window))).toBe('2026-12-13');
    expect(weekStartIsos(window)).toEqual([
      '2026-11-01',
      '2026-11-08',
      '2026-11-15',
      '2026-11-22',
      '2026-11-29',
      '2026-12-06'
    ]);
  });

  it('keeps the viewport stable by the height inserted above it', () => {
    expect(scrollTopAfterPrepend(480, 2000, 2600)).toBe(1080);
    expect(scrollTopAfterPrepend(0, 2000, 2000)).toBe(0);
    expect(scrollTopAfterPrepend(40, 2000, 1800)).toBe(40);
  });
});
