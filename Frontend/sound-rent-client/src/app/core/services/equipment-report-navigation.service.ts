import { Injectable } from '@angular/core';

/** Query flag on `/orders/:id` when that order was opened from the equipment report. */
export const EQUIPMENT_REPORT_ORDER_SOURCE = 'equipment-report';

/** `Router.navigate` state key for the report-return button and browser back. */
export const EQUIPMENT_REPORT_RETURN_STATE_KEY = 'equipmentReportReturn';

const STORAGE_KEY = 'soundrent.equipmentReport.return';
const ISO_DATE_RE = /^\d{4}-\d{2}-\d{2}$/;

/**
 * Date and scroll anchor captured when an order is opened from the equipment report.
 * The report applies this only on the return trip, then loads fresh orders for that date.
 */
export interface EquipmentReportReturnContext {
  selectedIso: string;
  orderId: number;
  /** `data-report-order-anchor` of the link that was clicked. */
  anchorKey: string;
  scrollY: number;
  /** Viewport Y of that link, so it can be placed back in the same spot. */
  anchorViewportTop: number;
}

@Injectable({ providedIn: 'root' })
export class EquipmentReportNavigationService {
  private context: EquipmentReportReturnContext | null = null;

  remember(context: EquipmentReportReturnContext): void {
    if (!isEquipmentReportReturnContext(context)) {
      return;
    }
    this.context = context;
    try {
      sessionStorage.setItem(STORAGE_KEY, JSON.stringify(context));
    } catch {
      // Private mode or a full quota: the in-memory copy still covers this tab.
    }
  }

  peek(): EquipmentReportReturnContext | null {
    if (this.context) {
      return this.context;
    }
    const stored = this.readStorage();
    this.context = stored;
    return stored;
  }

  /** Read and clear. The report does this once, when it is actually returning. */
  take(): EquipmentReportReturnContext | null {
    const context = this.peek();
    this.clear();
    return context;
  }

  clear(): void {
    this.context = null;
    try {
      sessionStorage.removeItem(STORAGE_KEY);
    } catch {
      // Ignore storage failures; the in-memory copy is already cleared.
    }
  }

  private readStorage(): EquipmentReportReturnContext | null {
    try {
      const raw = sessionStorage.getItem(STORAGE_KEY);
      if (!raw) {
        return null;
      }
      const parsed: unknown = JSON.parse(raw);
      return isEquipmentReportReturnContext(parsed) ? parsed : null;
    } catch {
      return null;
    }
  }
}

function isEquipmentReportReturnContext(value: unknown): value is EquipmentReportReturnContext {
  if (!value || typeof value !== 'object') {
    return false;
  }
  const candidate = value as EquipmentReportReturnContext;
  return (
    typeof candidate.selectedIso === 'string' &&
    ISO_DATE_RE.test(candidate.selectedIso) &&
    typeof candidate.orderId === 'number' &&
    Number.isFinite(candidate.orderId) &&
    typeof candidate.anchorKey === 'string' &&
    typeof candidate.scrollY === 'number' &&
    Number.isFinite(candidate.scrollY) &&
    typeof candidate.anchorViewportTop === 'number' &&
    Number.isFinite(candidate.anchorViewportTop)
  );
}
