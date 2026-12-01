import { provideZonelessChangeDetection } from '@angular/core';
import { ComponentFixture, TestBed } from '@angular/core/testing';
import { ActivatedRoute, convertToParamMap, provideRouter, Router } from '@angular/router';
import { of } from 'rxjs';
import { describe, expect, it, vi } from 'vitest';

import { DataService } from '../../core/services/data.service';
import { EquipmentReportNavigationService } from '../../core/services/equipment-report-navigation.service';
import { OrderFormComponent } from './order-form.component';

function dataStub(): DataService {
  return new Proxy({} as DataService, {
    get: (_target, prop) => {
      if (prop === 'getNextReferenceNumber') {
        return () => of(100);
      }
      return () => of([]);
    }
  });
}

describe('OrderFormComponent equipment report return', () => {
  function setup(query: Record<string, string>): ComponentFixture<OrderFormComponent> {
    TestBed.configureTestingModule({
      imports: [OrderFormComponent],
      providers: [
        provideZonelessChangeDetection(),
        provideRouter([]),
        {
          provide: ActivatedRoute,
          useValue: {
            snapshot: {
              paramMap: convertToParamMap({}),
              queryParamMap: convertToParamMap(query)
            }
          }
        },
        { provide: DataService, useValue: dataStub() }
      ]
    });

    TestBed.inject(EquipmentReportNavigationService).clear();
    const fixture = TestBed.createComponent(OrderFormComponent);
    fixture.detectChanges();
    return fixture;
  }

  it('shows the report back button only when the order was opened from the equipment report', () => {
    const fromReport = setup({ from: 'equipment-report', reportDate: '2024-03-15' });
    const reportText = (fromReport.nativeElement as HTMLElement).textContent ?? '';
    expect(reportText).toContain('חזרה לדוח ציוד');
    expect(reportText).toContain('חזרה ללוח');

    TestBed.resetTestingModule();

    const fromBoard = setup({});
    const boardText = (fromBoard.nativeElement as HTMLElement).textContent ?? '';
    expect(boardText).not.toContain('חזרה לדוח ציוד');
    expect(boardText).toContain('חזרה ללוח');
  });

  it('returns to the equipment report with the saved date and does not replace the board button', () => {
    const fixture = setup({ from: 'equipment-report', reportDate: '2024-03-15' });
    const router = TestBed.inject(Router);
    const navigate = vi.spyOn(router, 'navigate').mockResolvedValue(true);
    const phone = (fixture.nativeElement as HTMLElement).querySelector(
      'input[formcontrolname="phone"]'
    ) as HTMLInputElement | null;
    if (phone) {
      phone.value = '12';
      phone.dispatchEvent(new Event('input'));
    }

    const button = [...(fixture.nativeElement as HTMLElement).querySelectorAll('button')].find((el) =>
      el.textContent?.includes('חזרה לדוח ציוד')
    );
    button?.click();
    fixture.detectChanges();

    expect(navigate).toHaveBeenCalledWith(['/admin/equipment-report'], {
      state: { equipmentReportReturn: true }
    });
    expect(TestBed.inject(EquipmentReportNavigationService).peek()).toMatchObject({
      selectedIso: '2024-03-15',
      orderId: 0
    });
    expect((fixture.nativeElement as HTMLElement).textContent).toContain('חזרה ללוח');
  });
});
