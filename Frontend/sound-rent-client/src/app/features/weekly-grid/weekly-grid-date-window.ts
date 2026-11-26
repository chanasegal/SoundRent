/**
 * Local-calendar window for the weekly board.
 * Dates are built from year/month/day components so a UTC conversion cannot
 * shift the displayed day.
 */

/** Weeks rendered before the navigation anchor (Sunday) on first load. */
export const INITIAL_WEEKS_BEFORE = 0;
/** Weeks rendered from the anchor Sunday forward, including that week. */
export const INITIAL_WEEKS_FORWARD = 2;

export interface WeekWindow {
  /** Sunday of the week the user navigated to. */
  anchorWeekStart: Date;
  /** Whole weeks loaded strictly before `anchorWeekStart`. */
  weeksBefore: number;
  /** Whole weeks loaded from `anchorWeekStart` forward, including it. */
  weeksForward: number;
}

export function startOfLocalDay(date: Date): Date {
  return new Date(date.getFullYear(), date.getMonth(), date.getDate());
}

export function toLocalIsoDate(date: Date): string {
  const y = date.getFullYear();
  const m = String(date.getMonth() + 1).padStart(2, '0');
  const d = String(date.getDate()).padStart(2, '0');
  return `${y}-${m}-${d}`;
}

export function addLocalDays(date: Date, days: number): Date {
  const result = startOfLocalDay(date);
  result.setDate(result.getDate() + days);
  return result;
}

/** Sunday-start week, using the local weekday (`getDay()`, 0 = Sunday). */
export function startOfWeekSunday(date: Date): Date {
  const result = startOfLocalDay(date);
  result.setDate(result.getDate() - result.getDay());
  return result;
}

export function isSameLocalWeek(a: Date, b: Date): boolean {
  return toLocalIsoDate(startOfWeekSunday(a)) === toLocalIsoDate(startOfWeekSunday(b));
}

/**
 * Day to pin to the top of the board.
 *
 * The stored anchor is often the Sunday of a week (URL and scroll tracking
 * persist the week start). Opening that Sunday when it belongs to the current
 * local week would hide today, so the board opens on today instead.
 * Any other anchor — a specific weekday, or a Sunday in another week — is used as-is.
 */
export function resolveBoardFocusDate(anchor: Date, today: Date): Date {
  const anchorDay = startOfLocalDay(anchor);
  const todayDay = startOfLocalDay(today);
  const anchorIsWeekStart = anchorDay.getDay() === 0;
  if (anchorIsWeekStart && isSameLocalWeek(anchorDay, todayDay)) {
    return todayDay;
  }
  return anchorDay;
}

export function createWeekWindow(anchorWeekStart: Date, weeksBefore = INITIAL_WEEKS_BEFORE, weeksForward = INITIAL_WEEKS_FORWARD): WeekWindow {
  return {
    anchorWeekStart: startOfWeekSunday(anchorWeekStart),
    weeksBefore,
    weeksForward
  };
}

export function windowStart(window: WeekWindow): Date {
  return addLocalDays(window.anchorWeekStart, -window.weeksBefore * 7);
}

export function windowEnd(window: WeekWindow): Date {
  return addLocalDays(window.anchorWeekStart, window.weeksForward * 7 - 1);
}

export function weekStartIsos(window: WeekWindow): string[] {
  const total = window.weeksBefore + window.weeksForward;
  const start = windowStart(window);
  const isos: string[] = [];
  for (let i = 0; i < total; i++) {
    isos.push(toLocalIsoDate(addLocalDays(start, i * 7)));
  }
  return isos;
}

/** Every local calendar day in the window, oldest first, with no gaps. */
export function loadedDateIsos(window: WeekWindow): string[] {
  const totalDays = (window.weeksBefore + window.weeksForward) * 7;
  const start = windowStart(window);
  const dates: string[] = [];
  for (let i = 0; i < totalDays; i++) {
    dates.push(toLocalIsoDate(addLocalDays(start, i)));
  }
  return dates;
}

export function prependWeek(window: WeekWindow): WeekWindow {
  return { ...window, weeksBefore: window.weeksBefore + 1 };
}

export function appendWeek(window: WeekWindow): WeekWindow {
  return { ...window, weeksForward: window.weeksForward + 1 };
}

/** Sunday of the week that would be fetched when scrolling toward the past. */
export function previousWeekStart(window: WeekWindow): Date {
  return addLocalDays(window.anchorWeekStart, -(window.weeksBefore + 1) * 7);
}

/** Sunday of the week that would be fetched when scrolling toward the future. */
export function nextWeekStart(window: WeekWindow): Date {
  return addLocalDays(window.anchorWeekStart, window.weeksForward * 7);
}

/**
 * Keep the same content under the viewport after rows are inserted above it.
 * `overflow-anchor` is disabled on the scroller, so this delta is the only adjustment.
 */
export function scrollTopAfterPrepend(
  previousScrollTop: number,
  previousScrollHeight: number,
  nextScrollHeight: number
): number {
  const delta = nextScrollHeight - previousScrollHeight;
  return previousScrollTop + Math.max(0, delta);
}
