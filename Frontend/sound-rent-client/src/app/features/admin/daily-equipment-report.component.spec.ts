import { provideZonelessChangeDetection } from '@angular/core';
import { TestBed } from '@angular/core/testing';
import { provideRouter } from '@angular/router';
import { of } from 'rxjs';
import { describe, expect, it } from 'vitest';

import { LoanedEquipmentType, ReturnTimeType, TimeSlot } from '../../core/models/enums';
import { OrderDto } from '../../core/models/order.model';
import { DataService } from '../../core/services/data.service';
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
