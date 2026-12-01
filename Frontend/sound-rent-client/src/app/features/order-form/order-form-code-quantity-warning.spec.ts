import { provideZonelessChangeDetection } from '@angular/core';
import { FormControl, FormGroup } from '@angular/forms';
import { ComponentFixture, TestBed } from '@angular/core/testing';
import { ActivatedRoute, convertToParamMap, provideRouter } from '@angular/router';
import { Observable, of } from 'rxjs';
import { describe, expect, it } from 'vitest';

import { DataService } from '../../core/services/data.service';
import { OrderFormComponent } from './order-form.component';

/** Enough of DataService for form construction. Unused calls return an empty list. */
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

describe('OrderFormComponent code-quantity warning on leave', () => {
  function setup(): ComponentFixture<OrderFormComponent> {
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
              queryParamMap: convertToParamMap({})
            }
          }
        },
        { provide: DataService, useValue: dataStub() }
      ]
    });

    const fixture = TestBed.createComponent(OrderFormComponent);
    fixture.detectChanges();
    return fixture;
  }

  function formProbe(component: OrderFormComponent): {
    addRow(quantity: number, codes: string[]): void;
    markPaid(): void;
  } {
    const probe = component as unknown as {
      equipmentList: { push: (group: FormGroup, options?: { emitEvent?: boolean }) => void };
      form: { get: (name: string) => FormControl | null };
    };
    return {
      addRow(quantity: number, codes: string[]) {
        probe.equipmentList.push(
          new FormGroup({
            label: new FormControl('מיקרופון'),
            quantity: new FormControl(quantity),
            selectedCodes: new FormControl(codes)
          }),
          { emitEvent: false }
        );
      },
      markPaid() {
        probe.form.get('paymentStatus')?.setValue('paid', { emitEvent: false });
      }
    };
  }

  it('shows the mismatch warning when leaving with fewer codes than the requested quantity', () => {
    const fixture = setup();
    const probe = formProbe(fixture.componentInstance);
    probe.markPaid();
    probe.addRow(2, ['15']);

    const result = fixture.componentInstance.canDeactivate();
    expect(result).toBeInstanceOf(Observable);

    let decision: boolean | undefined;
    (result as Observable<boolean>).subscribe((value) => {
      decision = value;
    });
    fixture.detectChanges();

    const root = fixture.nativeElement as HTMLElement;
    expect(root.querySelector('#soft-save-confirm-title')?.textContent).toContain('שים לב לפני המשך');
    expect(root.textContent).toContain('שים לב: מילאת 1 מתוך 2 עבור מיקרופון');
    expect(root.textContent).toContain('חזרה לטופס');
    expect(root.textContent).toContain('אישור והמשך בכל זאת');
    expect(decision).toBeUndefined();
  });

  it('does not show the mismatch warning when every required code is assigned', () => {
    const fixture = setup();
    const probe = formProbe(fixture.componentInstance);
    probe.markPaid();
    probe.addRow(2, ['15', '16']);

    expect(fixture.componentInstance.canDeactivate()).toBe(true);
    fixture.detectChanges();

    const root = fixture.nativeElement as HTMLElement;
    expect(root.querySelector('#soft-save-confirm-title')).toBeNull();
    expect(root.textContent).not.toContain('אי-התאמה בכמות קודים');
    expect(root.textContent).not.toContain('מילאת 2 מתוך 2');
  });
});
