import { TestBed } from '@angular/core/testing';
import { describe, expect, it } from 'vitest';

import {
  EquipmentReportNavigationService,
  EquipmentReportReturnContext
} from './equipment-report-navigation.service';

function forgetMemory(service: EquipmentReportNavigationService): void {
  (service as unknown as { context: EquipmentReportReturnContext | null }).context = null;
}

const context: EquipmentReportReturnContext = {
  selectedIso: '2024-03-15',
  orderId: 42,
  anchorKey: 'outbound-header-42',
  scrollY: 640,
  anchorViewportTop: 180
};

describe('EquipmentReportNavigationService', () => {
  it('remembers a return context until it is taken', () => {
    TestBed.configureTestingModule({});
    const service = TestBed.inject(EquipmentReportNavigationService);
    service.clear();

    service.remember(context);

    expect(service.peek()).toEqual(context);
    expect(service.take()).toEqual(context);
    expect(service.peek()).toBeNull();
  });

  it('restores the context from session storage after the in-memory copy is gone', () => {
    TestBed.configureTestingModule({});
    const service = TestBed.inject(EquipmentReportNavigationService);
    service.clear();
    service.remember(context);
    forgetMemory(service);

    expect(service.peek()).toEqual(context);
    service.clear();
  });

  it('ignores a corrupt stored payload', () => {
    TestBed.configureTestingModule({});
    sessionStorage.setItem('soundrent.equipmentReport.return', '{"selectedIso":"tomorrow"}');
    const service = TestBed.inject(EquipmentReportNavigationService);
    forgetMemory(service);

    expect(service.peek()).toBeNull();
    service.clear();
  });
});
