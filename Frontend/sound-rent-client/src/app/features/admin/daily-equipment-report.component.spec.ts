import { provideZonelessChangeDetection } from '@angular/core';
import { TestBed } from '@angular/core/testing';
import { provideRouter, Router } from '@angular/router';
import { Observable, of, Subject } from 'rxjs';
import { afterEach, describe, expect, it, vi } from 'vitest';

import { LoanedEquipmentType, ReturnTimeType, TimeSlot } from '../../core/models/enums';
import { OrderDto } from '../../core/models/order.model';
import { DataService } from '../../core/services/data.service';
import {
  EquipmentReportNavigationService,
  EquipmentReportReturnContext
} from '../../core/services/equipment-report-navigation.service';
import { HebrewDateService } from '../../core/services/hebrew-date.service';
import { DailyEquipmentReportComponent } from './daily-equipment-report.component';

function todayIso(hebrew: HebrewDateService): string {
  const parts = hebrew.toHebrewParts(new Date());
  return hebrew.toIso(hebrew.toGregorian(parts.year, parts.month, parts.day));
}

/** Outbound order whose microphone row has one code for a quantity of two. */
function orderWithCodeShortage(iso: string): OrderDto {
  return {
    id: 42,
    equipmentDefinitionIds: ['715-A'],
    shifts: [{ orderDate: iso, timeSlot: TimeSlot.Morning }],
    customerName: 'ישראל ישראלי',
    phone: '0501234567',
    isUnpaid: false,
    isCancelled: false,
    isReturnProcessed: false,
    returnTimeType: ReturnTimeType.SpecificTime,
    createdAt: '2026-01-01T00:00:00Z',
    loanedEquipments: [
      {
        id: 7,
        loanedEquipmentType: LoanedEquipmentType.Microphone,
        quantity: 2,
        expectedNoteCount: 2,
        notes: [{ ordinal: 1, content: '15' }]
      }
    ]
  };
}

describe('DailyEquipmentReportComponent leave page', () => {
  it('does not show the code-quantity mismatch warning when a row is short on codes', async () => {
    const hebrew = new HebrewDateService();
    const iso = todayIso(hebrew);
    const data = {
      getEquipmentDefinitions: () => of([]),
      getInventoryDefinitions: () => of([]),
      getWeeklyOrders: () => of([orderWithCodeShortage(iso)])
    };

    TestBed.configureTestingModule({
      imports: [DailyEquipmentReportComponent],
      providers: [
        provideZonelessChangeDetection(),
        provideRouter([]),
        { provide: DataService, useValue: data }
      ]
    });

    const fixture = TestBed.createComponent(DailyEquipmentReportComponent);
    fixture.detectChanges();
    await fixture.whenStable();
    fixture.detectChanges();

    const root = fixture.nativeElement as HTMLElement;
    expect(root.querySelector('.customer-breakdown-card__qty--mismatch')).not.toBeNull();
    expect(root.querySelector('#quantity-mismatch-confirm-title')).toBeNull();

    expect(fixture.componentInstance.canDeactivate()).toBe(true);

    fixture.detectChanges();
    expect(root.querySelector('#quantity-mismatch-confirm-title')).toBeNull();
  });
});

function orderOnDate(iso: string, code: string): OrderDto {
  return {
    id: 42,
    equipmentDefinitionIds: ['715-A'],
    shifts: [{ orderDate: iso, timeSlot: TimeSlot.Morning }],
    customerName: 'ישראל ישראלי',
    phone: '0501234567',
    isUnpaid: false,
    isCancelled: false,
    isReturnProcessed: false,
    returnTimeType: ReturnTimeType.SpecificTime,
    createdAt: '2026-01-01T00:00:00Z',
    loanedEquipments: [
      {
        id: 7,
        loanedEquipmentType: LoanedEquipmentType.Microphone,
        quantity: 1,
        expectedNoteCount: 1,
        notes: [{ ordinal: 1, content: code }]
      }
    ]
  };
}

describe('DailyEquipmentReportComponent return from order form', () => {
  afterEach(() => {
    vi.restoreAllMocks();
    TestBed.inject(EquipmentReportNavigationService).clear();
  });

  function setup(options?: {
    navigation?: unknown;
    orders?: Observable<OrderDto[]>;
    context?: EquipmentReportReturnContext | null;
  }): {
    fixture: ReturnType<typeof TestBed.createComponent<DailyEquipmentReportComponent>>;
    calls: Array<{ start: string; end: string }>;
    nav: EquipmentReportNavigationService;
  } {
    const calls: Array<{ start: string; end: string }> = [];
    const data = {
      getEquipmentDefinitions: () => of([]),
      getInventoryDefinitions: () => of([]),
      getWeeklyOrders: (start: string, end: string) => {
        calls.push({ start, end });
        return options?.orders ?? of([]);
      }
    };

    TestBed.configureTestingModule({
      imports: [DailyEquipmentReportComponent],
      providers: [
        provideZonelessChangeDetection(),
        provideRouter([]),
        { provide: DataService, useValue: data }
      ]
    });

    const router = TestBed.inject(Router);
    vi.spyOn(router, 'getCurrentNavigation').mockReturnValue(
      (options?.navigation ?? null) as ReturnType<Router['getCurrentNavigation']>
    );
    const nav = TestBed.inject(EquipmentReportNavigationService);
    nav.clear();
    if (options?.context) {
      nav.remember(options.context);
    }

    const fixture = TestBed.createComponent(DailyEquipmentReportComponent);
    return { fixture, calls, nav };
  }

  it('opens order links with the equipment-report return flag and remembers the scroll anchor', async () => {
    const iso = todayIso(new HebrewDateService());
    const { fixture, nav } = setup({
      orders: of([orderOnDate(iso, '15')])
    });
    fixture.detectChanges();
    await fixture.whenStable();
    fixture.detectChanges();

    const link = fixture.nativeElement.querySelector(
      'a.customer-breakdown-card__order-link'
    ) as HTMLAnchorElement;
    expect(link.getAttribute('href')).toContain('from=equipment-report');
    expect(link.getAttribute('href')).toContain(`reportDate=${iso}`);
    expect(link.getAttribute('data-report-order-anchor')).toBe('outbound-header-42');

    vi.spyOn(link, 'getBoundingClientRect').mockReturnValue({
      top: 240,
      left: 0,
      bottom: 260,
      right: 80,
      width: 80,
      height: 20,
      x: 0,
      y: 240,
      toJSON: () => ({})
    });
    link.dispatchEvent(new MouseEvent('click', { bubbles: true, cancelable: true, ctrlKey: true }));

    expect(nav.peek()).toMatchObject({
      selectedIso: iso,
      orderId: 42,
      anchorKey: 'outbound-header-42',
      anchorViewportTop: 240
    });
  });

  it('does not restore a stored report date when the report is opened from anywhere else', async () => {
    const { fixture, calls, nav } = setup({
      context: {
        selectedIso: '2024-03-15',
        orderId: 42,
        anchorKey: 'outbound-header-42',
        scrollY: 400,
        anchorViewportTop: 80
      }
    });
    fixture.detectChanges();
    await fixture.whenStable();

    const hebrew = new HebrewDateService();
    const today = hebrew.parseIso(todayIso(hebrew));
    const text = (fixture.nativeElement as HTMLElement).textContent ?? '';
    expect(calls).toHaveLength(1);
    expect(calls[0]?.end).toBe(todayIso(hebrew));
    expect(today ? text : '').toContain(today ? hebrew.formatGregorianWithDayName(today) : '');
    expect(text).not.toContain('15/03/2024');
    expect(nav.peek()?.selectedIso).toBe('2024-03-15');
  });

  it('reloads the saved date from the server and scrolls only after the new rows render', async () => {
    const orders = new Subject<OrderDto[]>();
    const scrollTo = vi.spyOn(window, 'scrollTo').mockImplementation(() => undefined);
    const { fixture, calls } = setup({
      navigation: {
        trigger: 'imperative',
        extras: { state: { equipmentReportReturn: true } },
        previousNavigation: null
      },
      context: {
        selectedIso: '2024-03-15',
        orderId: 42,
        anchorKey: 'outbound-header-42',
        scrollY: 900,
        anchorViewportTop: 80
      },
      orders: orders.asObservable()
    });

    vi.spyOn(HTMLElement.prototype, 'getBoundingClientRect').mockImplementation(function (
      this: HTMLElement
    ) {
      const top = this.getAttribute('data-report-order-anchor') === 'outbound-header-42' ? 400 : 0;
      return {
        top,
        left: 0,
        bottom: top + 20,
        right: 80,
        width: 80,
        height: 20,
        x: 0,
        y: top,
        toJSON: () => ({})
      } as DOMRect;
    });

    fixture.detectChanges();
    await fixture.whenStable();

    expect(calls).toEqual([{ start: '2024-03-14', end: '2024-03-15' }]);
    expect(fixture.nativeElement.textContent).not.toContain('88');
    expect(scrollTo).not.toHaveBeenCalled();

    const day = fixture.nativeElement.querySelector(
      'select[formcontrolname="hebrewDay"]'
    ) as HTMLSelectElement | null;
    day?.dispatchEvent(new Event('change'));
    fixture.detectChanges();

    orders.next([orderOnDate('2024-03-15', '88')]);
    orders.complete();
    fixture.detectChanges();
    await fixture.whenStable();
    fixture.detectChanges();

    const text = (fixture.nativeElement as HTMLElement).textContent ?? '';
    expect(text).toContain('88');
    expect(text).toContain('15/03/2024');
    expect(scrollTo).toHaveBeenCalledWith(0, 320);
    expect(calls.every((call) => call.end === '2024-03-15')).toBe(true);
  });

  it('restores the report date on browser back from an order opened on the report', async () => {
    const { fixture, calls } = setup({
      navigation: {
        trigger: 'popstate',
        extras: {},
        previousNavigation: {
          finalUrl: { queryParams: { from: 'equipment-report' } }
        }
      },
      context: {
        selectedIso: '2024-06-02',
        orderId: 7,
        anchorKey: 'returns-header-7',
        scrollY: 10,
        anchorViewportTop: 10
      },
      orders: of([])
    });
    fixture.detectChanges();
    await fixture.whenStable();

    const text = (fixture.nativeElement as HTMLElement).textContent ?? '';
    expect(calls[0]?.end).toBe('2024-06-02');
    expect(text).toContain('02/06/2024');
  });
});
