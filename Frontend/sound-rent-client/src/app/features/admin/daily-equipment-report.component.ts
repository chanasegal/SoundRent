import { CommonModule, DOCUMENT } from '@angular/common';
import {
  afterNextRender,
  ChangeDetectionStrategy,
  ChangeDetectorRef,
  Component,
  computed,
  DestroyRef,
  inject,
  Injector,
  OnInit,
  signal
} from '@angular/core';
import { takeUntilDestroyed } from '@angular/core/rxjs-interop';
import { FormBuilder, ReactiveFormsModule, Validators } from '@angular/forms';
import { Router, RouterLink } from '@angular/router';
import { catchError, finalize, of } from 'rxjs';

import {
  AccessorySerialAvailabilityGroupDto,
  AccessorySerialOptionDto
} from '../../core/models/accessory-inventory.model';
import { EquipmentDefaultAccessoryDto } from '../../core/models/equipment-default-accessory.model';
import { InventoryDefinitionDto } from '../../core/models/inventory-definition.model';
import {
  LOANED_EQUIPMENT_ORDER,
  LOANED_EQUIPMENT_LABELS,
  LoanedEquipmentType,
  ReturnTimeType
} from '../../core/models/enums';
import {
  LoanedEquipmentNoteDto,
  OrderCreateUpdateDto,
  OrderDto,
  OrderLoanedEquipmentDto,
  OrderShiftDto
} from '../../core/models/order.model';
import { DataService } from '../../core/services/data.service';
import {
  EQUIPMENT_REPORT_ORDER_SOURCE,
  EQUIPMENT_REPORT_RETURN_STATE_KEY,
  EquipmentReportNavigationService,
  EquipmentReportReturnContext
} from '../../core/services/equipment-report-navigation.service';
import { WorkspaceUiService } from '../../core/services/workspace-ui.service';
import { EquipmentDefinitionsStore } from '../../core/services/equipment-definitions.store';
import { InventoryDefinitionsStore } from '../../core/services/inventory-definitions.store';
import { ExportService } from '../../core/services/export.service';
import { HebrewDateParts, HebrewDateService } from '../../core/services/hebrew-date.service';
import { OrdersSyncService } from '../../core/services/orders-sync.service';
import { ToastService } from '../../core/services/toast.service';
import { CanComponentDeactivate } from '../../core/guards/can-deactivate.guard';
import {
  isQuantityCodeShortage,
  QuantityCodeShortage,
  quantityCodeShortageMessage
} from '../../core/utils/quantity-code-shortage';
import {
  computeKitMergeQuantity,
  groupMixerDefaultAccessories,
  isEnterKey,
  isSameSerialCode,
  sanitizeTypedCodesInput,
  shouldBlockTypedCodesKey,
  splitTypedCodes
} from '../../core/utils/mixer-default-accessory-merge';
import { HebrewCalendarPickerComponent } from '../../shared/hebrew-calendar-picker/hebrew-calendar-picker.component';
import { compareNumericCodes, sortNumericCodes } from '../../core/utils/numeric-code-sort';
import { TouchTooltipComponent } from '../../shared/components/touch-tooltip.component';
import { ClickOutsideDirective } from '../../shared/directives/click-outside.directive';

interface EquipmentLine {
  label: string;
  quantity: number;
  sortKey: number;
}

interface CustomerAccessoryLine {
  orderId: number;
  /** Persisted loaned-equipment line id when editing an existing row. */
  lineId: number | null;
  rowKey: string;
  label: string;
  quantity: number;
  sortKey: number;
  loanedEquipmentType: LoanedEquipmentType | null;
  inventoryDefinitionId: number | null;
  isCustomItem: boolean;
  serialCodes: string[];
  returnedSerialCodes: string[];
  hasRecordedReturns: boolean;
  shiftsOnDay: OrderShiftDto[];
}

interface CustomerBreakdown {
  customerName: string;
  phone: string;
  orderIds: number[];
  systemSlotIds: string[];
  accessoryRows: CustomerAccessoryLine[];
  hasLastNameDuplicate: boolean;
  /** Present on return-section groups — e.g. "ראשון בלילה" / "עד 14:00". */
  returnTimeLabel?: string;
}

interface ReportSection {
  summary: EquipmentLine[];
  customers: CustomerBreakdown[];
}

interface DailyEquipmentReport {
  selectedIso: string;
  outbound: ReportSection;
  returns: ReportSection;
}

const SAME_DAY_NAME_DUPLICATE_TOOLTIP = 'שים לב! יש עוד הזמנה על שם זהה היום';
const NO_LOANED_EQUIPMENT_LABEL = '(ללא ציוד מושאל)';
const EMPTY_OUTBOUND_SUMMARY_MSG = 'אין אביזרי ציוד להשאלה בתאריך זה';
const EMPTY_RETURNS_SUMMARY_MSG = 'אין אביזרי ציוד להחזרה בתאריך זה';
const EMPTY_OUTBOUND_CUSTOMERS_MSG = 'אין הזמנות להשאלה בתאריך זה';
const EMPTY_RETURNS_CUSTOMERS_MSG = 'אין הזמנות להחזרה בתאריך זה';

@Component({
  selector: 'app-daily-equipment-report',
  changeDetection: ChangeDetectionStrategy.OnPush,
  imports: [
    CommonModule,
    ReactiveFormsModule,
    RouterLink,
    HebrewCalendarPickerComponent,
    ClickOutsideDirective,
    TouchTooltipComponent
  ],
  templateUrl: './daily-equipment-report.component.html',
  styleUrl: './daily-equipment-report.component.scss'
})
export class DailyEquipmentReportComponent implements OnInit, CanComponentDeactivate {
  private readonly data = inject(DataService);
  private readonly router = inject(Router);
  private readonly reportNav = inject(EquipmentReportNavigationService);
  private readonly ordersSync = inject(OrdersSyncService);
  private readonly exportSvc = inject(ExportService);
  private readonly toast = inject(ToastService);
  private readonly hebrew = inject(HebrewDateService);
  private readonly equipmentSlots = inject(EquipmentDefinitionsStore);
  private readonly inventoryStore = inject(InventoryDefinitionsStore);
  protected readonly pageTitle = inject(WorkspaceUiService).title('דוח ציוד');
  private readonly fb = inject(FormBuilder);
  private readonly destroyRef = inject(DestroyRef);
  private readonly document = inject(DOCUMENT);
  private readonly cdr = inject(ChangeDetectorRef);
  private readonly injector = inject(Injector);

  /**
   * Set only when this visit is a return from an order opened on the report.
   * Cleared after the fresh orders and catalog have both been painted.
   */
  private returnScroll: EquipmentReportReturnContext | null = null;
  /** Date being restored. Same-date control echoes must not cancel the pending scroll. */
  private returnScrollIso: string | null = null;
  private returnScrollToken = 0;
  private ordersReadyForReturn = false;
  private inventoryReadyForReturn = false;

  /** Soft warning when codes < quantity; `null` when the modal is closed. */
  protected readonly quantityMismatchWarnings = signal<QuantityCodeShortage[] | null>(null);
  private quantityMismatchPendingAction: (() => void) | null = null;
  private quantityMismatchCancelAction: (() => void) | null = null;

  /** Pending accessory rowKey for the remove confirmation modal; `null` when closed. */
  protected readonly removeAccessoryConfirmRowKey = signal<string | null>(null);
  protected readonly removeAccessoryConfirmName = signal('');
  /** After empty-Enter advance, open this target once the current save finishes. */
  private pendingAdvanceTarget: {
    orderId: number;
    inventoryDefinitionId: number | null;
    type: LoanedEquipmentType | null;
    openAdd: boolean;
  } | null = null;

  private readonly initialHebrew = this.hebrew.toHebrewParts(new Date());
  private readonly extraYearsSig = signal<number[]>([]);

  protected readonly hebrewYearSig = signal(this.initialHebrew.year);
  protected readonly hebrewMonthSig = signal(this.initialHebrew.month);
  protected readonly hebrewDaySig = signal(this.initialHebrew.day);

  protected readonly orders = signal<OrderDto[]>([]);
  protected readonly loading = signal(false);
  protected readonly exportInProgress = signal(false);
  protected readonly sameDayNameDuplicateTooltip = SAME_DAY_NAME_DUPLICATE_TOOLTIP;

  private readonly accessoryAvailabilityByRow = signal<Map<string, AccessorySerialOptionDto[]>>(new Map());
  private readonly serialAvailabilityLoadingKeys = signal<Set<string>>(new Set());
  private readonly serialDraftByRowKey = signal<Map<string, string[]>>(new Map());
  private readonly quantityDraftByRowKey = signal<Map<string, number>>(new Map());
  protected readonly openSerialDropdownKey = signal<string | null>(null);
  protected readonly serialQuickEntry = signal('');
  protected readonly savingSerialRowKey = signal<string | null>(null);
  protected readonly openAddAccessoryCustomerKey = signal<string | null>(null);
  protected readonly addAccessoryTargetOrderId = signal<number | null>(null);
  protected readonly accessoryTypeQuery = signal('');
  private readonly pendingAccessoryRows = signal<CustomerAccessoryLine[]>([]);

  protected readonly dateForm = this.fb.group({
    hebrewYear: [this.initialHebrew.year, Validators.required],
    hebrewMonth: [this.initialHebrew.month, Validators.required],
    hebrewDay: [this.initialHebrew.day, Validators.required]
  });

  protected readonly yearOptions = computed(() => this.buildYearOptions());
  protected readonly monthOptions = computed(() => this.hebrew.monthsForYear(this.hebrewYearSig()));
  protected readonly dayOptions = computed(() => {
    const year = this.hebrewYearSig();
    const month = this.hebrewMonthSig();
    if (!year || !month) {
      return [];
    }
    const count = this.hebrew.daysInMonth(month, year);
    return Array.from({ length: count }, (_, i) => i + 1);
  });

  protected readonly selectedIso = computed(() => this.hebrewPartsToIso(this.hebrewYearSig(), this.hebrewMonthSig(), this.hebrewDaySig()));
  protected readonly orderFormLinkQuery = computed(() => ({
    from: EQUIPMENT_REPORT_ORDER_SOURCE,
    reportDate: this.selectedIso() ?? ''
  }));
  protected readonly selectedDateLabel = computed(() => {
    const iso = this.selectedIso();
    if (!iso) {
      return '';
    }
    const date = this.hebrew.parseIso(iso);
    return date ? this.hebrew.formatGregorianWithDayName(date) : iso;
  });
  protected readonly selectedHebrewLabel = computed(() => {
    const year = this.hebrewYearSig();
    const month = this.hebrewMonthSig();
    const day = this.hebrewDaySig();
    if (!year || !month || !day) {
      return '';
    }
    return this.hebrew.formatHebrewDate(day, month, year);
  });

  protected readonly report = computed((): DailyEquipmentReport | null => {
    const iso = this.selectedIso();
    if (!iso) {
      return null;
    }
    this.inventoryStore.definitions();
    return this.buildReport(iso, this.orders());
  });

  constructor() {
    if (!this.isEquipmentReportReturn()) {
      return;
    }
    const context = this.reportNav.take();
    if (!context) {
      return;
    }
    this.returnScroll = context;
    this.returnScrollIso = context.selectedIso;
    this.restoreReportDate(context.selectedIso);
  }

  ngOnInit(): void {
    this.destroyRef.onDestroy(() => {
      this.returnScrollToken++;
    });
    this.equipmentSlots.load().subscribe();
    this.inventoryStore.load({ force: true }).subscribe(() => this.onReturnDataReady('inventory'));
    this.wireDateForm();
    this.loadOrders();
    this.ordersSync.orderChanged$
      .pipe(takeUntilDestroyed(this.destroyRef))
      .subscribe((order) => this.mergeOrderUpdate(order));
  }

  protected systemSlotLabel(slotId: string): string {
    return this.equipmentSlots.displayLabel(slotId);
  }

  protected dayLabel(day: number): string {
    return this.hebrew.dayGematriya(day);
  }

  protected yearLabel(year: number): string {
    return this.hebrew.yearGematriya(year);
  }

  protected patchHebrewFromCalendar(
    part: Partial<Pick<HebrewDateParts, 'year' | 'month' | 'day'>>
  ): void {
    const patch: Record<string, number> = {};
    if (part.year !== undefined) {
      patch['hebrewYear'] = part.year;
      this.ensureYearInOptions(part.year);
    }
    if (part.month !== undefined) {
      patch['hebrewMonth'] = part.month;
    }
    if (part.day !== undefined) {
      patch['hebrewDay'] = part.day;
    }
    if (Object.keys(patch).length > 0) {
      this.dateForm.patchValue(patch);
    }
  }

  protected refresh(): void {
    this.loadOrders();
  }

  protected reportOrderAnchor(section: string, orderId: number, extra?: string): string {
    return extra ? `${section}-${orderId}-${extra}` : `${section}-${orderId}`;
  }

  /** Remember the report date and the clicked order's place on screen before leaving. */
  protected rememberReportOrderNavigation(event: Event, orderId: number): void {
    const iso = this.selectedIso();
    if (!iso || !Number.isFinite(orderId)) {
      return;
    }
    const el = event.currentTarget instanceof HTMLElement ? event.currentTarget : null;
    this.reportNav.remember({
      selectedIso: iso,
      orderId,
      anchorKey: el?.getAttribute('data-report-order-anchor') ?? '',
      scrollY: this.pageScrollTop(),
      anchorViewportTop: el?.getBoundingClientRect().top ?? 0
    });
  }

  protected formatPhone(phone: string): string {
    const digits = phone.replace(/\D/g, '');
    if (digits.length === 10) {
      return `${digits.slice(0, 3)}-${digits.slice(3, 6)}-${digits.slice(6)}`;
    }
    return phone;
  }

  protected serialSummary(row: CustomerAccessoryLine): string {
    if (row.serialCodes.length === 0) {
      return '';
    }
    return sortNumericCodes(row.serialCodes).join(', ');
  }

  protected isSerialReturned(row: CustomerAccessoryLine, code: string): boolean {
    return row.returnedSerialCodes.some(
      (c) => c.localeCompare(code, undefined, { sensitivity: 'accent' }) === 0
    );
  }

  protected isSerialEditLocked(row: CustomerAccessoryLine, code: string): boolean {
    return this.isSerialReturned(row, code);
  }

  protected rowHasRecordedReturns(row: CustomerAccessoryLine): boolean {
    return row.hasRecordedReturns;
  }

  protected allSerialsReturned(row: CustomerAccessoryLine): boolean {
    return row.serialCodes.length > 0 && row.returnedSerialCodes.length >= row.serialCodes.length;
  }

  protected canEditAccessorySerials(row: CustomerAccessoryLine): boolean {
    // Match order-form behavior: any accessory line stays editable until every
    // assigned serial has been returned (quantity-only rows remain editable).
    if (!row.hasRecordedReturns) {
      return true;
    }
    if (row.serialCodes.length === 0) {
      return true;
    }
    return !this.allSerialsReturned(row);
  }

  protected customerKey(customer: CustomerBreakdown): string {
    return `${customer.customerName}|${customer.phone}`;
  }

  protected displayAccessoryRows(customer: CustomerBreakdown): CustomerAccessoryLine[] {
    const pending = this.pendingAccessoryRows().filter((row) => customer.orderIds.includes(row.orderId));
    return this.sortAccessoryRows([...customer.accessoryRows, ...pending]);
  }

  protected displayAccessoryQuantity(row: CustomerAccessoryLine): number {
    // Prefer draft qty whenever a kit merge / open editor touched this row.
    if (this.quantityDraftByRowKey().has(row.rowKey) || this.isSerialDropdownOpen(row)) {
      return this.getDraftQuantity(row);
    }
    if (this.isPendingAccessoryRow(row)) {
      return Math.max(row.quantity, row.serialCodes.length, 1);
    }
    return row.quantity;
  }

  /** Filled serial-code count for the progress counter (draft while panel is open / kit-merged). */
  protected accessoryFilledCodesCount(row: CustomerAccessoryLine): number {
    if (this.serialDraftByRowKey().has(row.rowKey) || this.isSerialDropdownOpen(row)) {
      return this.getDraftCodes(row).length;
    }
    return row.serialCodes.map((c) => c.trim()).filter((c) => c.length > 0).length;
  }

  protected accessoryCodesShortage(row: CustomerAccessoryLine): boolean {
    return isQuantityCodeShortage(
      this.accessoryFilledCodesCount(row),
      this.displayAccessoryQuantity(row)
    );
  }

  protected quantityMismatchMessage(warning: QuantityCodeShortage): string {
    return quantityCodeShortageMessage(warning);
  }

  protected cancelQuantityMismatchWarning(): void {
    const cancel = this.quantityMismatchCancelAction;
    this.quantityMismatchWarnings.set(null);
    this.quantityMismatchPendingAction = null;
    this.quantityMismatchCancelAction = null;
    cancel?.();
  }

  protected proceedDespiteQuantityMismatch(): void {
    const action = this.quantityMismatchPendingAction;
    this.quantityMismatchWarnings.set(null);
    this.quantityMismatchPendingAction = null;
    this.quantityMismatchCancelAction = null;
    action?.();
  }

  private confirmRowQuantityOrProceed(
    row: CustomerAccessoryLine,
    codes: string[],
    quantity: number,
    onProceed: () => void,
    onCancel?: () => void
  ): void {
    if (!isQuantityCodeShortage(codes.length, quantity)) {
      onProceed();
      return;
    }
    const shortage: QuantityCodeShortage = {
      itemName: row.label.trim() || 'פריט',
      actualCount: codes.length,
      requestedCount: quantity
    };
    this.quantityMismatchPendingAction = onProceed;
    this.quantityMismatchCancelAction = onCancel ?? null;
    this.quantityMismatchWarnings.set([shortage]);
  }

  /**
   * Leaving this page never shows the code-quantity mismatch warning.
   * That warning stays on the order form save/exit flow only.
   */
  canDeactivate(): boolean {
    return true;
  }

  protected getDraftQuantity(row: CustomerAccessoryLine): number {
    const drafted = this.quantityDraftByRowKey().get(row.rowKey) ?? this.getSavedQuantity(row);
    return Math.max(drafted, this.getDraftCodes(row).length, 1);
  }

  protected onDraftQuantityInput(row: CustomerAccessoryLine, raw: string): void {
    if (this.isSavingSerialRow(row) || !this.canEditAccessorySerials(row)) {
      return;
    }
    const parsed = Number.parseInt(raw, 10);
    const minimum = Math.max(this.getDraftCodes(row).length, 1);
    this.setDraftQuantity(row.rowKey, Number.isFinite(parsed) ? Math.max(parsed, minimum) : minimum);
  }

  protected isPendingAccessoryRow(row: CustomerAccessoryLine): boolean {
    return row.rowKey.endsWith('|pending');
  }

  protected isAddAccessoryOpen(customer: CustomerBreakdown): boolean {
    return this.openAddAccessoryCustomerKey() === this.customerKey(customer);
  }

  protected addAccessoryOrderId(customer: CustomerBreakdown): number {
    if (customer.orderIds.length === 1) {
      return customer.orderIds[0]!;
    }
    return this.addAccessoryTargetOrderId() ?? customer.orderIds[0]!;
  }

  protected availableAccessoryDefsForOrder(orderId: number): InventoryDefinitionDto[] {
    const order = this.orders().find((o) => o.id === orderId);
    const usedDefIds = new Set<number>();
    const usedTypes = new Set<LoanedEquipmentType>();
    const usedCustomNames = new Set<string>();

    for (const le of order?.loanedEquipments ?? []) {
      if ((le.quantity ?? 0) <= 0) {
        continue;
      }
      // Resolve rematched catalog names so free-text custom rows still block re-adding.
      const resolved = this.resolveAccessoryLineIdentity(le);
      if (resolved.inventoryDefinitionId != null && resolved.inventoryDefinitionId > 0) {
        usedDefIds.add(resolved.inventoryDefinitionId);
      }
      if (resolved.loanedEquipmentType != null) {
        usedTypes.add(resolved.loanedEquipmentType);
      }
      if (resolved.isCustomItem) {
        usedCustomNames.add(resolved.label.trim().toLowerCase());
      }
    }

    const pending = this.pendingAccessoryRows().filter((row) => row.orderId === orderId);
    for (const row of pending) {
      if (row.inventoryDefinitionId != null && row.inventoryDefinitionId > 0) {
        usedDefIds.add(row.inventoryDefinitionId);
      }
      if (row.loanedEquipmentType != null) {
        usedTypes.add(row.loanedEquipmentType);
      }
      if (row.isCustomItem) {
        usedCustomNames.add(row.label.trim().toLowerCase());
      }
    }

    return this.inventoryStore.definitions().filter((def) => {
      if (usedDefIds.has(def.id)) {
        return false;
      }
      const linkedType = LOANED_EQUIPMENT_ORDER.find(
        (type) =>
          def.displayName.trim().localeCompare(LOANED_EQUIPMENT_LABELS[type], 'he', { sensitivity: 'accent' }) ===
          0
      );
      if (linkedType) {
        return !usedTypes.has(linkedType);
      }
      return !usedCustomNames.has(def.displayName.trim().toLowerCase());
    });
  }

  protected filteredAccessoryDefsForOrder(orderId: number): InventoryDefinitionDto[] {
    const query = this.accessoryTypeQuery().trim().toLowerCase();
    const available = this.availableAccessoryDefsForOrder(orderId);
    if (!query) {
      return available;
    }
    return available.filter((d) => d.displayName.toLowerCase().includes(query));
  }

  protected toggleAddAccessory(customer: CustomerBreakdown): void {
    const key = this.customerKey(customer);
    if (this.openAddAccessoryCustomerKey() === key) {
      this.closeAddAccessory();
      return;
    }

    this.openAddAccessoryCustomerKey.set(key);
    this.addAccessoryTargetOrderId.set(customer.orderIds.length === 1 ? customer.orderIds[0]! : null);
    this.accessoryTypeQuery.set('');
    this.openSerialDropdownKey.set(null);
    queueMicrotask(() => {
      const input = this.document.querySelector<HTMLInputElement>('.add-accessory__search');
      input?.focus();
    });
  }

  protected onAddAccessoryOrderChange(customer: CustomerBreakdown, orderId: number): void {
    if (!customer.orderIds.includes(orderId)) {
      return;
    }
    this.addAccessoryTargetOrderId.set(orderId);
    this.accessoryTypeQuery.set('');
  }

  protected onAccessoryTypeChosen(customer: CustomerBreakdown, def: InventoryDefinitionDto): void {
    const orderId = this.addAccessoryOrderId(customer);
    const available = this.availableAccessoryDefsForOrder(orderId);
    if (!available.some((d) => d.id === def.id)) {
      return;
    }

    const pendingRow = this.buildPendingAccessoryRow(orderId, def);
    this.pendingAccessoryRows.update((rows) => [...rows, pendingRow]);
    this.initSerialDraft(pendingRow);
    this.openSerialDropdownKey.set(pendingRow.rowKey);
    this.loadSerialAvailability(pendingRow);
    this.closeAddAccessoryPicker();
  }

  protected toggleSerialDropdown(row: CustomerAccessoryLine): void {
    if (this.isSavingSerialRow(row)) {
      return;
    }

    if (!this.canEditAccessorySerials(row)) {
      this.toast.warning('כל הפריטים הוחזרו למלאי — לא ניתן לערוך');
      return;
    }

    const key = row.rowKey;
    if (this.openSerialDropdownKey() === key) {
      this.closeSerialDropdown(row, { saveIfChanged: true });
      return;
    }

    if (this.openSerialDropdownKey()) {
      const openKey = this.openSerialDropdownKey()!;
      const openRow = this.findAccessoryRowByKey(openKey);
      if (openRow) {
        this.closeSerialDropdown(openRow, { saveIfChanged: true });
      } else {
        this.openSerialDropdownKey.set(null);
      }
    }

    this.initSerialDraft(row);
    this.serialQuickEntry.set('');
    this.openSerialDropdownKey.set(key);
    this.loadSerialAvailability(row);
    this.cdr.markForCheck();
    this.scheduleFocusSerialQuickInput(row.rowKey);
  }

  /** Digits + multi-code delimiters only for serial quick entry. */
  protected onSerialQuickInput(event: Event): void {
    const input = event.target as HTMLInputElement | null;
    if (!input) {
      return;
    }
    this.serialQuickEntry.set(this.applySanitizedCodesToInput(input));
  }

  /**
   * Existing-row codes Enter (desktop + tablet VK Done/Next):
   * - 1st Enter with typed code(s) → assign into draft, clear input, stay focused
   * - 2nd Enter (empty) → close/save and move focus to the next item (or "+ הוספת אביזר")
   */
  protected onSerialQuickEnter(row: CustomerAccessoryLine, event: Event): void {
    const keyEvent = event as KeyboardEvent;
    if (shouldBlockTypedCodesKey(keyEvent)) {
      keyEvent.preventDefault();
      return;
    }
    if (!isEnterKey(keyEvent)) {
      return;
    }

    event.preventDefault();
    event.stopPropagation();

    // Prefer DOM value: some tablet VKs fire Enter before the last (input) event flushes to the signal.
    const fromDom = (event.target as HTMLInputElement | null)?.value;
    const sanitizedDom = fromDom != null ? sanitizeTypedCodesInput(fromDom) : null;
    if (sanitizedDom != null && sanitizedDom !== this.serialQuickEntry()) {
      this.serialQuickEntry.set(sanitizedDom);
    }
    const typed = (sanitizedDom ?? this.serialQuickEntry()).trim();
    if (!typed) {
      this.advanceFromSerialEdit(row);
      return;
    }

    const tokens = splitTypedCodes(typed);
    const options = this.serialOptionsForRow(row);

    for (const token of tokens) {
      const match = options.find((opt) => isSameSerialCode(opt.serialCode, token));

      if (!match) {
        this.toast.warning(`קוד "${token}" לא קיים במלאי לפריט זה`);
        continue;
      }

      if (this.isSerialEditLocked(row, match.serialCode)) {
        this.toast.warning('פריט שהוחזר למלאי לא ניתן לביטול או שינוי');
        continue;
      }

      if (this.isSerialSelected(row, match.serialCode)) {
        // Already selected — keep it; Enter is for adding more codes, not toggling off.
        continue;
      }

      if (!match.isAvailable) {
        this.toast.warning(`קוד "${match.serialCode}" אינו זמין `);
        continue;
      }

      this.toggleSerialSelection(row, match.serialCode, true);
    }

    this.serialQuickEntry.set('');
    this.cdr.markForCheck();
    this.scheduleFocusSerialQuickInput(row.rowKey);
  }

  /** Exit the current row's serial editor and focus the next editable row, or "+ הוספת אביזר". */
  private advanceFromSerialEdit(row: CustomerAccessoryLine): void {
    const editable = this.editableAccessoryRowsForOrder(row.orderId);
    const index = editable.findIndex((r) => r.rowKey === row.rowKey);
    const next = index >= 0 ? editable[index + 1] : undefined;

    this.pendingAdvanceTarget = next
      ? {
          orderId: next.orderId,
          inventoryDefinitionId: next.inventoryDefinitionId,
          type: next.loanedEquipmentType,
          openAdd: false
        }
      : {
          orderId: row.orderId,
          inventoryDefinitionId: null,
          type: null,
          openAdd: true
        };

    this.closeSerialDropdown(row, { saveIfChanged: true });

    // No save was queued (unchanged / already closed) — advance immediately.
    if (this.savingSerialRowKey() !== row.rowKey && this.openSerialDropdownKey() !== row.rowKey) {
      this.finishPendingAdvance();
    }
  }

  private editableAccessoryRowsForOrder(orderId: number): CustomerAccessoryLine[] {
    const report = this.report();
    if (!report) {
      return [];
    }
    for (const customer of report.outbound.customers) {
      if (!customer.orderIds.includes(orderId)) {
        continue;
      }
      return this.displayAccessoryRows(customer).filter(
        (r) => r.orderId === orderId && this.canEditAccessorySerials(r)
      );
    }
    return [];
  }

  private finishPendingAdvance(): void {
    const target = this.pendingAdvanceTarget;
    this.pendingAdvanceTarget = null;
    if (!target) {
      return;
    }

    if (target.openAdd) {
      this.openAddAccessoryForOrder(target.orderId);
      return;
    }

    const nextRow = this.findOrderAccessoryRow(
      target.orderId,
      target.inventoryDefinitionId,
      target.type
    );
    if (nextRow && this.canEditAccessorySerials(nextRow)) {
      this.openSerialDropdownForRow(nextRow);
    }
  }

  private openSerialDropdownForRow(row: CustomerAccessoryLine): void {
    if (!this.canEditAccessorySerials(row) || this.isSavingSerialRow(row)) {
      return;
    }
    this.initSerialDraft(row);
    this.serialQuickEntry.set('');
    this.openSerialDropdownKey.set(row.rowKey);
    this.loadSerialAvailability(row);
    this.cdr.markForCheck();
    this.scheduleFocusSerialQuickInput(row.rowKey);
  }

  private openAddAccessoryForOrder(orderId: number): void {
    const report = this.report();
    const customer = report?.outbound.customers.find((c) => c.orderIds.includes(orderId));
    if (!customer) {
      return;
    }
    this.openAddAccessoryCustomerKey.set(this.customerKey(customer));
    this.addAccessoryTargetOrderId.set(orderId);
    this.accessoryTypeQuery.set('');
    this.cdr.markForCheck();
    afterNextRender(
      () => {
        const focus = (): void => {
          this.document.querySelector<HTMLInputElement>('.add-accessory__search')?.focus();
        };
        focus();
        setTimeout(focus, 60);
      },
      { injector: this.injector }
    );
  }

  /**
   * Focus the open serial quick-input after CD paints the panel.
   * Retries once: tablet virtual keyboards / viewport resize often steal focus right after Enter.
   */
  private scheduleFocusSerialQuickInput(rowKey?: string): void {
    const focus = (): boolean => {
      const inputs = [
        ...this.document.querySelectorAll<HTMLInputElement>('[data-report-serial-quick-input]')
      ];
      const input =
        rowKey == null ? inputs[0] : inputs.find((el) => el.getAttribute('data-row-key') === rowKey);
      if (!input) {
        return false;
      }
      input.scrollIntoView({ block: 'nearest' });
      input.focus({ preventScroll: true });
      input.select();
      return this.document.activeElement === input;
    };

    afterNextRender(
      () => {
        if (focus()) {
          setTimeout(() => focus(), 60);
          return;
        }
        setTimeout(() => focus(), 60);
      },
      { injector: this.injector }
    );
  }

  protected confirmSerialDropdown(row: CustomerAccessoryLine, event?: Event): void {
    event?.stopPropagation();
    this.closeSerialDropdown(row, { saveIfChanged: true });
  }

  protected cancelSerialDropdown(row: CustomerAccessoryLine, event?: Event): void {
    event?.stopPropagation();
    this.closeSerialDropdown(row, { saveIfChanged: false });
  }

  protected onSerialPanelClick(event: Event): void {
    event.stopPropagation();
  }

  protected isSerialDropdownOpen(row: CustomerAccessoryLine): boolean {
    return this.openSerialDropdownKey() === row.rowKey;
  }

  protected isSavingSerialRow(row: CustomerAccessoryLine): boolean {
    return this.savingSerialRowKey() === row.rowKey;
  }

  protected isSerialAvailabilityLoading(row: CustomerAccessoryLine): boolean {
    return this.serialAvailabilityLoadingKeys().has(row.rowKey);
  }

  protected serialPanelState(row: CustomerAccessoryLine): 'loading' | 'no-inventory' | 'all-booked' | 'options' {
    if (this.isSerialAvailabilityLoading(row)) {
      return 'loading';
    }

    const options = this.serialOptionsForRow(row);
    if (options.length === 0) {
      return 'no-inventory';
    }

    const hasSelectable = options.some(
      (opt) => opt.isAvailable || this.isSerialSelected(row, opt.serialCode)
    );
    if (!hasSelectable) {
      return 'all-booked';
    }

    return 'options';
  }

  protected serialPanelEmptyMessage(row: CustomerAccessoryLine): string {
    const state = this.serialPanelState(row);
    if (state === 'no-inventory') {
      return 'אין מלאי במערכת מפריט זה';
    }
    if (state === 'all-booked') {
      return 'כל הפריטים כרגע בחוץ (מושאלים)';
    }
    return '';
  }

  protected hasSerialDraftChanges(row: CustomerAccessoryLine): boolean {
    return (
      this.isPendingAccessoryRow(row) ||
      this.getDraftQuantity(row) !== this.getSavedQuantity(row) ||
      !this.serialCodesEqual(this.getDraftCodes(row), this.getSavedCodes(row))
    );
  }

  protected serialOptionsForRow(row: CustomerAccessoryLine): AccessorySerialOptionDto[] {
    const options = this.accessoryAvailabilityByRow().get(row.rowKey) ?? [];
    return [...options].sort((a, b) => compareNumericCodes(a.serialCode, b.serialCode));
  }

  protected isSerialSelected(row: CustomerAccessoryLine, code: string): boolean {
    return this.getDraftCodes(row).some(
      (c) => c.localeCompare(code, undefined, { sensitivity: 'accent' }) === 0
    );
  }

  protected toggleSerialSelection(row: CustomerAccessoryLine, code: string, checked: boolean): void {
    if (this.isSavingSerialRow(row) || !this.canEditAccessorySerials(row)) {
      return;
    }

    if (!checked && this.isSerialEditLocked(row, code)) {
      this.toast.warning('פריט שהוחזר למלאי לא ניתן לביטול או שינוי');
      return;
    }

    if (checked) {
      const match = this.serialOptionsForRow(row).find((opt) => isSameSerialCode(opt.serialCode, code));
      if (match && !match.isAvailable && !this.isSerialSelected(row, code)) {
        this.toast.warning(`קוד "${code}" כרגע תפוס ואינו זמין לבחירה`);
        return;
      }
    }

    let next = [...this.getDraftCodes(row)];
    if (checked) {
      if (!next.some((c) => isSameSerialCode(c, code))) {
        next.push(code);
      }
    } else {
      next = next.filter((c) => !isSameSerialCode(c, code));
    }

    const quantity = this.getDraftQuantity(row);
    this.setDraftCodes(row.rowKey, next);
    this.setDraftQuantity(row.rowKey, Math.max(quantity, next.length, 1));
    this.cdr.markForCheck();

    if (checked && row.loanedEquipmentType === LoanedEquipmentType.Mixer) {
      this.applyMixerDefaultAccessories(code, row.orderId);
    }
  }

  /** Opens the remove confirmation modal; the row is only deleted after the user confirms. */
  protected removeAccessoryRow(row: CustomerAccessoryLine): void {
    if (this.isSavingSerialRow(row)) {
      return;
    }
    if (!this.canEditAccessorySerials(row)) {
      this.toast.warning('לא ניתן להסיר שורה שנעולה לאחר רישום החזרה');
      return;
    }
    this.removeAccessoryConfirmRowKey.set(row.rowKey);
    this.removeAccessoryConfirmName.set(row.label.trim() || 'item');
  }

  protected cancelRemoveAccessoryRow(): void {
    this.removeAccessoryConfirmRowKey.set(null);
    this.removeAccessoryConfirmName.set('');
  }

  protected confirmRemoveAccessoryRow(): void {
    const rowKey = this.removeAccessoryConfirmRowKey();
    this.cancelRemoveAccessoryRow();
    if (!rowKey) {
      return;
    }
    const row = this.findAccessoryRowByKey(rowKey);
    if (!row) {
      return;
    }
    if (!this.canEditAccessorySerials(row)) {
      this.toast.warning('לא ניתן להסיר שורה שנעולה לאחר רישום החזרה');
      return;
    }

    if (this.isPendingAccessoryRow(row)) {
      this.removePendingRow(row);
      this.clearSerialDraft(row.rowKey);
      this.cdr.markForCheck();
      return;
    }

    const order = this.orders().find((o) => o.id === row.orderId);
    if (!order) {
      return;
    }

    this.savingSerialRowKey.set(row.rowKey);
    const loanedEquipments = (order.loanedEquipments ?? []).filter((le) => !this.lineMatchesRow(le, row));
    const payload = this.orderToUpdatePayload(order, loanedEquipments);

    this.data
      .updateOrder(row.orderId, payload)
      .pipe(finalize(() => this.savingSerialRowKey.set(null)))
      .subscribe((updated) => {
        if (!updated) {
          return;
        }
        this.orders.update((list) => list.map((o) => (o.id === updated.id ? updated : o)));
        this.ordersSync.notifyOrderUpdated(updated);
        this.clearSerialDraft(row.rowKey);
        if (this.openSerialDropdownKey() === row.rowKey) {
          this.openSerialDropdownKey.set(null);
          this.serialQuickEntry.set('');
        }
        this.inventoryStore.load({ force: true }).subscribe();
        this.cdr.markForCheck();
        this.toast.success('האביזר הוסר מההזמנה');
      });
  }

  protected exportToExcel(): void {
    const report = this.report();
    if (
      !report ||
      (report.outbound.summary.length === 0 &&
        report.outbound.customers.length === 0 &&
        report.returns.summary.length === 0 &&
        report.returns.customers.length === 0)
    ) {
      this.toast.show('אין נתונים לייצוא לתאריך הנבחר', 'info');
      return;
    }
    if (this.exportInProgress()) {
      return;
    }

    this.exportInProgress.set(true);
    const iso = report.selectedIso;

    const dateContext = this.exportDateContextLabel();
    void this.exportSvc
      .exportMultiSheetExcel(
        [
          {
            sheetName: 'השאלה - סיכום',
            rows: this.sectionSummaryRows(report.outbound, dateContext, EMPTY_OUTBOUND_SUMMARY_MSG)
          },
          {
            sheetName: 'השאלה - פירוט',
            rows: this.sectionBreakdownRows(report.outbound, false, dateContext, EMPTY_OUTBOUND_CUSTOMERS_MSG)
          },
          {
            sheetName: 'החזרה - סיכום',
            rows: this.sectionSummaryRows(report.returns, dateContext, EMPTY_RETURNS_SUMMARY_MSG)
          },
          {
            sheetName: 'החזרה - פירוט',
            rows: this.sectionBreakdownRows(report.returns, true, dateContext, EMPTY_RETURNS_CUSTOMERS_MSG)
          }
        ],
        `equipment_report_${iso.replace(/-/g, '')}.xlsx`
      )
      .then(() => this.toast.success('קובץ Excel הורד'))
      .finally(() => this.exportInProgress.set(false));
  }

  private exportDateContextLabel(): string {
    const gregorian = this.selectedDateLabel();
    const hebrew = this.selectedHebrewLabel();
    if (gregorian && hebrew) {
      return `${gregorian} (${hebrew})`;
    }
    return gregorian || hebrew || this.selectedIso() || '';
  }

  private exportCustomerDisplayName(customer: CustomerBreakdown): string {
    return customer.customerName.trim() || 'ללא שם';
  }

  private exportCustomerPhone(customer: CustomerBreakdown): string {
    return this.formatPhone(customer.phone);
  }

  private exportSystemSlotsLabel(customer: CustomerBreakdown): string {
    return customer.systemSlotIds.map((id) => this.systemSlotLabel(id)).join(', ');
  }

  private exportDuplicateNameWarning(customer: CustomerBreakdown): string {
    return customer.hasLastNameDuplicate ? SAME_DAY_NAME_DUPLICATE_TOOLTIP : '';
  }

  private exportSerialCodes(item: CustomerAccessoryLine): string {
    if (item.isCustomItem || item.serialCodes.length === 0) {
      return '';
    }
    return sortNumericCodes(item.serialCodes).join(', ');
  }

  private exportOrderIdsLabel(orderIds: number[]): string {
    return orderIds.join(', ');
  }

  /** Mirrors on-screen accessory rows (saved data only — excludes pending UI edits). */
  private exportAccessoryRows(customer: CustomerBreakdown): CustomerAccessoryLine[] {
    return this.sortAccessoryRows([...customer.accessoryRows]);
  }

  private sectionSummaryRows(
    section: ReportSection,
    dateContext: string,
    emptyMessage: string
  ): Record<string, unknown>[] {
    const rows: Record<string, unknown>[] = [
      { פריט: `תאריך הדוח: ${dateContext}`, כמות: '' }
    ];

    if (section.summary.length === 0) {
      rows.push({ פריט: emptyMessage, כמות: '' });
      return rows;
    }

    for (const line of section.summary) {
      rows.push({ פריט: line.label, כמות: line.quantity });
    }
    return rows;
  }

  private sectionBreakdownRows(
    section: ReportSection,
    includeReturnTime: boolean,
    dateContext: string,
    emptyCustomersMessage: string
  ): Record<string, unknown>[] {
    const rows: Record<string, unknown>[] = [
      this.buildDetailContextRow(dateContext, includeReturnTime)
    ];

    if (section.customers.length === 0) {
      rows.push(this.buildEmptySectionDetailRow(emptyCustomersMessage, includeReturnTime));
      return rows;
    }

    for (const customer of section.customers) {
      const accessoryRows = this.exportAccessoryRows(customer);
      if (accessoryRows.length === 0) {
        rows.push(this.buildEmptyAccessoryDetailRow(customer, includeReturnTime));
        continue;
      }

      for (const item of accessoryRows) {
        rows.push(this.buildAccessoryDetailRow(customer, item, includeReturnTime));
      }
    }
    return rows;
  }

  private buildDetailContextRow(
    dateContext: string,
    includeReturnTime: boolean
  ): Record<string, unknown> {
    return this.buildDetailRow(
      {
        לקוח: `תאריך הדוח: ${dateContext}`,
        טלפון: '',
        'מספר הזמנה': '',
        'מערכת ראשית': '',
        פריט: '',
        כמות: '',
        'קודי פריט': ''
      },
      includeReturnTime,
      { returnTime: '', duplicateWarning: '' }
    );
  }

  private buildEmptySectionDetailRow(
    message: string,
    includeReturnTime: boolean
  ): Record<string, unknown> {
    return this.buildDetailRow(
      {
        לקוח: message,
        טלפון: '',
        'מספר הזמנה': '',
        'מערכת ראשית': '',
        פריט: '',
        כמות: '',
        'קודי פריט': ''
      },
      includeReturnTime,
      { returnTime: '', duplicateWarning: '' }
    );
  }

  private buildEmptyAccessoryDetailRow(
    customer: CustomerBreakdown,
    includeReturnTime: boolean
  ): Record<string, unknown> {
    return this.buildDetailRow(
      {
        לקוח: this.exportCustomerDisplayName(customer),
        טלפון: this.exportCustomerPhone(customer),
        'מספר הזמנה': this.exportOrderIdsLabel(customer.orderIds),
        'מערכת ראשית': this.exportSystemSlotsLabel(customer),
        פריט: NO_LOANED_EQUIPMENT_LABEL,
        כמות: 0,
        'קודי פריט': ''
      },
      includeReturnTime,
      {
        returnTime: customer.returnTimeLabel ?? '',
        duplicateWarning: this.exportDuplicateNameWarning(customer)
      }
    );
  }

  private buildAccessoryDetailRow(
    customer: CustomerBreakdown,
    item: CustomerAccessoryLine,
    includeReturnTime: boolean
  ): Record<string, unknown> {
    return this.buildDetailRow(
      {
        לקוח: this.exportCustomerDisplayName(customer),
        טלפון: this.exportCustomerPhone(customer),
        'מספר הזמנה': item.orderId,
        'מערכת ראשית': this.exportSystemSlotsLabel(customer),
        פריט: item.label,
        כמות: item.quantity,
        'קודי פריט': this.exportSerialCodes(item)
      },
      includeReturnTime,
      {
        returnTime: customer.returnTimeLabel ?? '',
        duplicateWarning: this.exportDuplicateNameWarning(customer)
      }
    );
  }

  /** Keeps a stable column order aligned with the on-screen detail layout. */
  private buildDetailRow(
    core: Record<string, unknown>,
    includeReturnTime: boolean,
    extras: { returnTime: string; duplicateWarning: string }
  ): Record<string, unknown> {
    const row: Record<string, unknown> = {
      לקוח: core['לקוח'],
      טלפון: core['טלפון'],
      'מספר הזמנה': core['מספר הזמנה'],
      'מערכת ראשית': core['מערכת ראשית'],
      פריט: core['פריט'],
      כמות: core['כמות'],
      'קודי פריט': core['קודי פריט']
    };
    if (includeReturnTime) {
      row['שעת החזרה'] = extras.returnTime;
    }
    row['אזהרת שם משפחה'] = extras.duplicateWarning;
    return row;
  }

  private loadSerialAvailability(row: CustomerAccessoryLine): void {
    const defId = this.resolveRowInventoryDefinitionId(row);
    const reserved = new Set(
      (row.serialCodes ?? [])
        .map((c) => c.trim())
        .filter((c) => c.length > 0)
        .map((c) => c.toLowerCase())
    );

    if (defId == null) {
      this.accessoryAvailabilityByRow.update((map) => {
        const next = new Map(map);
        next.set(row.rowKey, []);
        return next;
      });
      return;
    }

    this.setSerialAvailabilityLoading(row.rowKey, true);
    this.data
      .getAccessorySerialAvailability({
        inventoryDefinitionIds: [defId],
        excludeOrderId: row.orderId
      })
      .pipe(
        catchError(() => of([] as AccessorySerialAvailabilityGroupDto[])),
        finalize(() => this.setSerialAvailabilityLoading(row.rowKey, false))
      )
      .subscribe((groups) => {
        const group = groups.find((g) => g.inventoryDefinitionId === defId);
        const baseOptions = group?.options?.length
          ? group.options
          : this.fallbackSerialOptions(defId, reserved);
        const options = baseOptions.map((opt) => ({
          serialCode: opt.serialCode,
          isAvailable: opt.isAvailable || reserved.has(opt.serialCode.trim().toLowerCase())
        }));
        this.accessoryAvailabilityByRow.update((map) => {
          const next = new Map(map);
          next.set(row.rowKey, options);
          return next;
        });
      });
  }

  private resolveRowInventoryDefinitionId(row: CustomerAccessoryLine): number | null {
    if (row.inventoryDefinitionId != null && row.inventoryDefinitionId > 0) {
      return row.inventoryDefinitionId;
    }
    if (row.loanedEquipmentType != null) {
      return this.inventoryStore.definitionIdForType(row.loanedEquipmentType);
    }
    const byName = this.inventoryStore
      .definitions()
      .find((d) => d.displayName.localeCompare(row.label, 'he', { sensitivity: 'accent' }) === 0);
    return byName?.id ?? null;
  }

  private fallbackSerialOptions(
    definitionId: number,
    reserved: Set<string>
  ): AccessorySerialOptionDto[] {
    const def = this.inventoryStore.byId(definitionId);
    if (!def) {
      return [];
    }
    const units = def.serialUnits ?? [];
    if (units.length > 0) {
      return units.map((unit) => {
        const serialCode = unit.serialCode.trim();
        const status = unit.physicalStatus;
        const occupied = status === 'LoanedOut' || status === 'Missing' || status === 'InRepair';
        return {
          serialCode,
          isAvailable: !occupied || reserved.has(serialCode.toLowerCase())
        };
      });
    }
    return (def.serialCodes ?? []).map((serialCode) => ({
      serialCode,
      isAvailable: reserved.has(serialCode.trim().toLowerCase())
    }));
  }

  protected onSerialDropdownOutside(row: CustomerAccessoryLine): void {
    this.closeSerialDropdown(row, { saveIfChanged: true });
  }

  private closeSerialDropdown(row: CustomerAccessoryLine, options: { saveIfChanged: boolean }): void {
    if (this.openSerialDropdownKey() !== row.rowKey) {
      return;
    }

    const draft = this.getDraftCodes(row);
    const quantity = this.getDraftQuantity(row);
    const hasChanges = this.hasSerialDraftChanges(row);

    const finishClose = (): void => {
      // Keep drafts that belong to sibling kit-merged rows; only clear this row when
      // we are discarding (cancel) or after a successful save replaces the source of truth.
      if (!options.saveIfChanged || !hasChanges) {
        this.clearSerialDraft(row.rowKey);
      }
      this.serialQuickEntry.set('');
      this.openSerialDropdownKey.set(null);
    };

    if (options.saveIfChanged && hasChanges) {
      this.confirmRowQuantityOrProceed(
        row,
        draft,
        quantity,
        () => {
          this.saveSerialCodes({ ...row, serialCodes: draft }, draft, quantity);
          finishClose();
        },
        () => {
          this.clearPendingAdvance();
        }
      );
      return;
    }

    if (!options.saveIfChanged && this.isPendingAccessoryRow(row)) {
      this.removePendingRow(row);
    }

    finishClose();
  }

  private clearPendingAdvance(): void {
    this.pendingAdvanceTarget = null;
  }

  /** Serial chips for a row — prefer kit-merge / editor drafts when present. */
  protected displaySerialCodes(row: CustomerAccessoryLine): string[] {
    if (this.serialDraftByRowKey().has(row.rowKey) || this.isSerialDropdownOpen(row)) {
      return this.getDraftCodes(row);
    }
    return row.serialCodes;
  }

  private initSerialDraft(row: CustomerAccessoryLine): void {
    this.setDraftCodes(row.rowKey, [...this.getSavedCodes(row)]);
    this.setDraftQuantity(row.rowKey, Math.max(this.getSavedQuantity(row), 1));
  }

  private findSavedLine(row: CustomerAccessoryLine): OrderLoanedEquipmentDto | undefined {
    const order = this.orders().find((o) => o.id === row.orderId);
    return (order?.loanedEquipments ?? []).find((le) => this.lineMatchesRow(le, row));
  }

  private lineMatchesRow(le: OrderLoanedEquipmentDto, row: CustomerAccessoryLine): boolean {
    if (row.lineId != null && row.lineId > 0 && le.id != null && le.id === row.lineId) {
      return true;
    }
    if (row.isCustomItem) {
      return (
        !!le.isCustomItem &&
        (le.customItemName ?? '').trim().localeCompare(row.label, 'he', { sensitivity: 'accent' }) === 0
      );
    }
    // Catalog UI row rematched from a free-text custom line with the same name.
    if (le.isCustomItem) {
      return (
        (le.customItemName ?? '').trim().localeCompare(row.label, 'he', { sensitivity: 'accent' }) === 0
      );
    }
    if (row.inventoryDefinitionId != null && row.inventoryDefinitionId > 0 && le.inventoryDefinitionId != null) {
      return le.inventoryDefinitionId === row.inventoryDefinitionId;
    }
    return row.loanedEquipmentType != null && le.loanedEquipmentType === row.loanedEquipmentType;
  }

  private getSavedCodes(row: CustomerAccessoryLine): string[] {
    if (this.isPendingAccessoryRow(row)) {
      return [...row.serialCodes];
    }

    const line = this.findSavedLine(row);
    if (!line) {
      return [...row.serialCodes];
    }

    return (line.notes ?? [])
      .slice()
      .sort((a, b) => a.ordinal - b.ordinal)
      .map((n) => (n.content ?? '').trim())
      .filter((c) => c.length > 0);
  }

  private getSavedQuantity(row: CustomerAccessoryLine): number {
    if (this.isPendingAccessoryRow(row)) {
      return Math.max(row.quantity, row.serialCodes.length, 1);
    }
    const line = this.findSavedLine(row);
    return Math.max(line?.quantity ?? row.quantity, 0);
  }

  private setDraftQuantity(rowKey: string, quantity: number): void {
    this.quantityDraftByRowKey.update((map) => {
      const next = new Map(map);
      next.set(rowKey, quantity);
      return next;
    });
  }

  private getDraftCodes(row: CustomerAccessoryLine): string[] {
    return this.serialDraftByRowKey().get(row.rowKey) ?? this.getSavedCodes(row);
  }

  private setDraftCodes(rowKey: string, codes: string[]): void {
    const unique: string[] = [];
    for (const code of codes) {
      if (!unique.some((c) => c.localeCompare(code, undefined, { sensitivity: 'accent' }) === 0)) {
        unique.push(code);
      }
    }

    this.serialDraftByRowKey.update((map) => {
      const next = new Map(map);
      next.set(rowKey, unique);
      return next;
    });
  }

  private clearSerialDraft(rowKey: string): void {
    this.serialDraftByRowKey.update((map) => {
      if (!map.has(rowKey)) {
        return map;
      }
      const next = new Map(map);
      next.delete(rowKey);
      return next;
    });
    this.quantityDraftByRowKey.update((map) => {
      if (!map.has(rowKey)) {
        return map;
      }
      const next = new Map(map);
      next.delete(rowKey);
      return next;
    });
  }

  private setSerialAvailabilityLoading(rowKey: string, loading: boolean): void {
    this.serialAvailabilityLoadingKeys.update((keys) => {
      const next = new Set(keys);
      if (loading) {
        next.add(rowKey);
      } else {
        next.delete(rowKey);
      }
      return next;
    });
  }

  private findAccessoryRowByKey(rowKey: string): CustomerAccessoryLine | null {
    for (const pending of this.pendingAccessoryRows()) {
      if (pending.rowKey === rowKey) {
        return pending;
      }
    }

    const iso = this.selectedIso();
    if (!iso) {
      return null;
    }

    for (const order of this.orders()) {
      for (const row of this.orderAccessoryLines(order, iso)) {
        if (row.rowKey === rowKey) {
          return row;
        }
      }
    }

    return null;
  }

  /** Sanitize code field value in-place and keep the caret when characters are stripped. */
  private applySanitizedCodesToInput(input: HTMLInputElement): string {
    const raw = input.value;
    const sanitized = sanitizeTypedCodesInput(raw);
    if (sanitized === raw) {
      return sanitized;
    }

    const selectionStart = input.selectionStart;
    input.value = sanitized;
    if (selectionStart != null && typeof input.setSelectionRange === 'function') {
      const removedBefore =
        raw.slice(0, selectionStart).length - sanitizeTypedCodesInput(raw.slice(0, selectionStart)).length;
      const caret = Math.max(0, selectionStart - removedBefore);
      try {
        input.setSelectionRange(caret, caret);
      } catch {
        // Some input types don't support selection ranges; ignore.
      }
    }
    return sanitized;
  }

  private serialCodesEqual(a: string[], b: string[]): boolean {
    if (a.length !== b.length) {
      return false;
    }

    const normalize = (codes: string[]) =>
      [...codes]
        .map((c) => c.trim())
        .filter((c) => c.length > 0)
        .sort((x, y) => x.localeCompare(y, undefined, { sensitivity: 'accent' }));

    const left = normalize(a);
    const right = normalize(b);
    return left.every((code, index) => code.localeCompare(right[index] ?? '', undefined, { sensitivity: 'accent' }) === 0);
  }

  private saveSerialCodes(row: CustomerAccessoryLine, codes: string[], quantity: number): void {
    const order = this.orders().find((o) => o.id === row.orderId);
    if (!order) {
      this.clearPendingAdvance();
      return;
    }

    this.savingSerialRowKey.set(row.rowKey);

    const taken = this.findTakenSerialInDraft(row, codes);
    if (taken) {
      this.savingSerialRowKey.set(null);
      this.clearPendingAdvance();
      this.toast.warning(`קוד "${taken}" כרגע תפוס ואינו זמין לבחירה`);
      return;
    }

    const lineQuantity = Math.max(quantity, codes.length, 1);
    let loanedEquipments = this.isPendingAccessoryRow(row)
      ? this.appendOrPatchAccessoryLine(order, row, codes, lineQuantity)
      : this.patchOrderLoanedSerials(order, row, codes, lineQuantity);

    // Fold mixer-kit pending rows + dirty sibling drafts into the same order save.
    const pendingForOrder = this.pendingAccessoryRows().filter(
      (pending) => pending.orderId === row.orderId && pending.rowKey !== row.rowKey
    );
    for (const pending of pendingForOrder) {
      const pendingCodes = this.serialDraftByRowKey().has(pending.rowKey)
        ? this.getDraftCodes(pending)
        : [...pending.serialCodes];
      const pendingQty = this.quantityDraftByRowKey().has(pending.rowKey)
        ? this.getDraftQuantity(pending)
        : Math.max(pending.quantity, pendingCodes.length, 1);
      loanedEquipments = this.appendOrPatchAccessoryLine(
        { ...order, loanedEquipments },
        pending,
        pendingCodes,
        pendingQty
      );
    }

    for (const sibling of this.editableAccessoryRowsForOrder(row.orderId)) {
      if (sibling.rowKey === row.rowKey || this.isPendingAccessoryRow(sibling)) {
        continue;
      }
      const hasDraft =
        this.serialDraftByRowKey().has(sibling.rowKey) ||
        this.quantityDraftByRowKey().has(sibling.rowKey);
      if (!hasDraft) {
        continue;
      }
      const siblingCodes = this.getDraftCodes(sibling);
      const siblingQty = this.getDraftQuantity(sibling);
      loanedEquipments = this.patchOrderLoanedSerials(
        { ...order, loanedEquipments },
        sibling,
        siblingCodes,
        siblingQty
      );
    }

    const payload = this.orderToUpdatePayload(order, loanedEquipments);
    const wasPending = this.isPendingAccessoryRow(row);
    const pendingKeysToClear = [
      row.rowKey,
      ...pendingForOrder.map((p) => p.rowKey),
      ...this.editableAccessoryRowsForOrder(row.orderId)
        .filter(
          (sibling) =>
            sibling.rowKey !== row.rowKey &&
            !this.isPendingAccessoryRow(sibling) &&
            (this.serialDraftByRowKey().has(sibling.rowKey) ||
              this.quantityDraftByRowKey().has(sibling.rowKey))
        )
        .map((sibling) => sibling.rowKey)
    ];

    this.data
      .updateOrder(row.orderId, payload)
      .pipe(finalize(() => this.savingSerialRowKey.set(null)))
      .subscribe((updated) => {
        if (!updated) {
          this.clearPendingAdvance();
          return;
        }
        this.orders.update((list) => list.map((o) => (o.id === updated.id ? updated : o)));
        this.ordersSync.notifyOrderUpdated(updated);
        if (wasPending) {
          this.removePendingRow(row);
        }
        for (const pending of pendingForOrder) {
          this.removePendingRow(pending);
        }
        for (const key of pendingKeysToClear) {
          this.clearSerialDraft(key);
        }
        this.inventoryStore.load({ force: true }).subscribe();
        this.cdr.markForCheck();
        this.toast.success(wasPending ? 'אביזר נוסף להזמנה' : 'האביזר עודכן');
        this.finishPendingAdvance();
      });
  }

  /**
   * When a Mixer serial is selected, fetch that unit's default accessories and
   * merge them into the order's equipment list (pending rows + drafts).
   */
  private applyMixerDefaultAccessories(mixerSerialCode: string, orderId: number): void {
    const parentSerial = mixerSerialCode.trim();
    if (!parentSerial) {
      return;
    }

    this.data
      .getEquipmentDefaultAccessories(LoanedEquipmentType.Mixer, parentSerial)
      .subscribe((defaults) => {
        if (!defaults?.length) {
          return;
        }
        const addedAny = this.mergeMixerDefaultAccessories(defaults, orderId);
        if (addedAny) {
          this.cdr.markForCheck();
          this.toast.success(`נוסף ציוד נלווה קבוע למיקסר #${parentSerial}`);
        }
      });
  }

  private mergeMixerDefaultAccessories(
    defaults: EquipmentDefaultAccessoryDto[],
    orderId: number
  ): boolean {
    const { byDefinition, byType } = groupMixerDefaultAccessories(defaults);
    let addedAny = false;

    for (const group of byDefinition) {
      if (group.inventoryDefinitionId == null) {
        continue;
      }
      if (
        this.mergeDefaultAccessoryCodesForDefinition(
          orderId,
          group.inventoryDefinitionId,
          group.type,
          group.codes,
          group.uncodedCount
        )
      ) {
        addedAny = true;
      }
    }

    for (const group of byType) {
      if (this.mergeDefaultAccessoryCodes(orderId, group.type, group.codes, group.uncodedCount)) {
        addedAny = true;
      }
    }

    return addedAny;
  }

  private mergeDefaultAccessoryCodesForDefinition(
    orderId: number,
    inventoryDefinitionId: number,
    type: LoanedEquipmentType | null,
    codes: string[],
    uncodedCount = 0
  ): boolean {
    if (codes.length === 0 && uncodedCount <= 0) {
      return false;
    }

    const existing = this.findOrderAccessoryRow(orderId, inventoryDefinitionId, type);
    if (!existing) {
      const def = this.inventoryStore.byId(inventoryDefinitionId);
      if (!def) {
        return type ? this.mergeDefaultAccessoryCodes(orderId, type, codes, uncodedCount) : false;
      }
      const filtered =
        codes.length > 0
          ? this.filterAvailableCodesForDefinition(inventoryDefinitionId, codes, [])
          : { available: [] as string[], skippedTaken: 0 };
      if (filtered.available.length === 0 && uncodedCount <= 0) {
        if (filtered.skippedTaken > 0) {
          this.toast.warning('ציוד הנלווה הקבוע תפוס ולא נוסף להשאלה');
        }
        return false;
      }

      const pendingRow = this.buildPendingAccessoryRow(orderId, def);
      pendingRow.serialCodes = [...filtered.available];
      pendingRow.quantity = Math.max(filtered.available.length + uncodedCount, 1);
      this.pendingAccessoryRows.update((rows) => [...rows, pendingRow]);
      this.setDraftCodes(pendingRow.rowKey, [...filtered.available]);
      this.setDraftQuantity(pendingRow.rowKey, pendingRow.quantity);
      if (filtered.skippedTaken > 0) {
        this.toast.warning('חלק מציוד הנלווה הקבוע תפוס ולא נוסף להשאלה');
      }
      return true;
    }

    return this.mergeCodesIntoAccessoryRow(existing, codes, uncodedCount, inventoryDefinitionId);
  }

  private mergeDefaultAccessoryCodes(
    orderId: number,
    type: LoanedEquipmentType,
    codes: string[],
    uncodedCount = 0
  ): boolean {
    if (codes.length === 0 && uncodedCount <= 0) {
      return false;
    }

    const defId = this.inventoryStore.definitionIdForType(type) ?? null;
    const existing = this.findOrderAccessoryRow(orderId, defId, type);
    if (!existing) {
      const def = this.inventoryStore.definitionForType(type);
      if (!def) {
        return false;
      }
      const filtered =
        codes.length > 0
          ? this.filterAvailableCodesForDefinition(def.id, codes, [])
          : { available: [] as string[], skippedTaken: 0 };
      if (filtered.available.length === 0 && uncodedCount <= 0) {
        if (filtered.skippedTaken > 0) {
          this.toast.warning('ציוד הנלווה הקבוע תפוס ולא נוסף להשאלה');
        }
        return false;
      }

      const pendingRow = this.buildPendingAccessoryRow(orderId, def);
      pendingRow.serialCodes = [...filtered.available];
      pendingRow.quantity = Math.max(filtered.available.length + uncodedCount, 1);
      this.pendingAccessoryRows.update((rows) => [...rows, pendingRow]);
      this.setDraftCodes(pendingRow.rowKey, [...filtered.available]);
      this.setDraftQuantity(pendingRow.rowKey, pendingRow.quantity);
      if (filtered.skippedTaken > 0) {
        this.toast.warning('חלק מציוד הנלווה הקבוע תפוס ולא נוסף להשאלה');
      }
      return true;
    }

    const resolvedDefId = existing.inventoryDefinitionId ?? defId;
    if (resolvedDefId == null) {
      return false;
    }
    return this.mergeCodesIntoAccessoryRow(existing, codes, uncodedCount, resolvedDefId);
  }

  private mergeCodesIntoAccessoryRow(
    row: CustomerAccessoryLine,
    codes: string[],
    uncodedCount: number,
    inventoryDefinitionId: number
  ): boolean {
    if (!this.canEditAccessorySerials(row)) {
      return false;
    }

    const current = this.serialDraftByRowKey().has(row.rowKey)
      ? [...this.getDraftCodes(row)]
      : [...this.getSavedCodes(row)];
    const filtered =
      codes.length > 0
        ? this.filterAvailableCodesForDefinition(inventoryDefinitionId, codes, current)
        : { available: [] as string[], skippedTaken: 0 };

    let changed = false;
    for (const code of filtered.available) {
      if (!current.some((c) => isSameSerialCode(c, code))) {
        current.push(code);
        changed = true;
      }
    }

    const existingQuantity = this.quantityDraftByRowKey().has(row.rowKey)
      ? this.getDraftQuantity(row)
      : Math.max(this.getSavedQuantity(row), 1);
    const nextQuantity = computeKitMergeQuantity(existingQuantity, current, codes, uncodedCount);
    if (nextQuantity > existingQuantity) {
      changed = true;
    }

    if (!changed) {
      if (filtered.skippedTaken > 0) {
        this.toast.warning('חלק מציוד הנלווה הקבוע תפוס ולא נוסף להשאלה');
      }
      return false;
    }

    this.setDraftCodes(row.rowKey, current);
    this.setDraftQuantity(row.rowKey, nextQuantity);

    if (this.isPendingAccessoryRow(row)) {
      this.pendingAccessoryRows.update((rows) =>
        rows.map((pending) =>
          pending.rowKey === row.rowKey
            ? { ...pending, serialCodes: current, quantity: nextQuantity }
            : pending
        )
      );
    }

    if (filtered.skippedTaken > 0) {
      this.toast.warning('חלק מציוד הנלווה הקבוע תפוס ולא נוסף להשאלה');
    }
    return true;
  }

  private findOrderAccessoryRow(
    orderId: number,
    inventoryDefinitionId: number | null,
    type: LoanedEquipmentType | null
  ): CustomerAccessoryLine | null {
    for (const pending of this.pendingAccessoryRows()) {
      if (pending.orderId !== orderId) {
        continue;
      }
      if (
        inventoryDefinitionId != null &&
        pending.inventoryDefinitionId === inventoryDefinitionId
      ) {
        return pending;
      }
      if (type != null && pending.loanedEquipmentType === type) {
        return pending;
      }
    }

    const report = this.report();
    if (!report) {
      return null;
    }
    for (const customer of report.outbound.customers) {
      if (!customer.orderIds.includes(orderId)) {
        continue;
      }
      for (const row of customer.accessoryRows) {
        if (row.orderId !== orderId) {
          continue;
        }
        if (
          inventoryDefinitionId != null &&
          row.inventoryDefinitionId === inventoryDefinitionId
        ) {
          return row;
        }
        if (type != null && row.loanedEquipmentType === type) {
          return row;
        }
      }
    }
    return null;
  }

  private filterAvailableCodesForDefinition(
    inventoryDefinitionId: number,
    codes: string[],
    alreadySelected: string[] = []
  ): { available: string[]; skippedTaken: number } {
    const selectedKeys = new Set(
      alreadySelected.map((c) => c.trim().toLowerCase()).filter((c) => c.length > 0)
    );
    const options = this.collectSerialOptionsForDefinition(inventoryDefinitionId, alreadySelected);
    const available: string[] = [];
    let skippedTaken = 0;

    for (const code of codes) {
      const trimmed = code.trim();
      if (!trimmed) {
        continue;
      }
      const key = trimmed.toLowerCase();
      if (selectedKeys.has(key)) {
        continue;
      }
      const match = options.find((opt) => isSameSerialCode(opt.serialCode, trimmed));
      if (match && !match.isAvailable) {
        skippedTaken++;
        continue;
      }
      // Reject unknown codes only when live options exist for this definition.
      if (!match && options.length > 0) {
        skippedTaken++;
        continue;
      }
      available.push(trimmed);
      selectedKeys.add(key);
    }

    return { available, skippedTaken };
  }

  private collectSerialOptionsForDefinition(
    inventoryDefinitionId: number,
    alreadySelected: string[] = []
  ): AccessorySerialOptionDto[] {
    for (const [rowKey, options] of this.accessoryAvailabilityByRow()) {
      const row = this.findAccessoryRowByKey(rowKey);
      if (row && this.resolveRowInventoryDefinitionId(row) === inventoryDefinitionId) {
        return options;
      }
    }

    const reserved = new Set(
      alreadySelected.map((c) => c.trim().toLowerCase()).filter((c) => c.length > 0)
    );
    return this.fallbackSerialOptions(inventoryDefinitionId, reserved);
  }

  private buildPendingAccessoryRow(orderId: number, def: InventoryDefinitionDto): CustomerAccessoryLine {
    const order = this.orders().find((o) => o.id === orderId);
    const iso = this.selectedIso() ?? '';
    const shiftsOnDay = (order?.shifts ?? []).filter((shift) => shift.orderDate === iso);
    const type = LOANED_EQUIPMENT_ORDER.find(
      (t) =>
        def.displayName.trim().localeCompare(LOANED_EQUIPMENT_LABELS[t], 'he', { sensitivity: 'accent' }) === 0
    ) ?? null;
    const typeIndex = type ? LOANED_EQUIPMENT_ORDER.indexOf(type) : -1;

    return {
      orderId,
      lineId: null,
      rowKey: type
        ? `${orderId}|${type}|pending`
        : `${orderId}|inv-${def.id}|pending`,
      label: def.displayName,
      quantity: 0,
      sortKey: type ? 1000 + (typeIndex >= 0 ? typeIndex : 99) : 2500,
      loanedEquipmentType: type,
      inventoryDefinitionId: def.id,
      isCustomItem: false,
      serialCodes: [],
      returnedSerialCodes: [],
      hasRecordedReturns: order?.isReturnProcessed === true,
      shiftsOnDay
    };
  }

  private findTakenSerialInDraft(row: CustomerAccessoryLine, codes: string[]): string | null {
    const reserved = new Set(
      this.getSavedCodes(row)
        .map((c) => c.trim().toLowerCase())
        .filter((c) => c.length > 0)
    );
    const options = this.serialOptionsForRow(row);
    for (const code of codes) {
      const key = code.trim().toLowerCase();
      if (reserved.has(key)) {
        continue;
      }
      const match = options.find(
        (opt) => opt.serialCode.localeCompare(code, undefined, { sensitivity: 'accent' }) === 0
      );
      if (match && !match.isAvailable) {
        return code;
      }
    }
    return null;
  }

  private appendOrPatchAccessoryLine(
    order: OrderDto,
    row: CustomerAccessoryLine,
    codes: string[],
    quantity: number
  ): OrderLoanedEquipmentDto[] {
    const definitionId = this.resolveRowInventoryDefinitionId(row);
    if (definitionId != null && definitionId > 0 && !row.isCustomItem) {
      return this.appendOrPatchCatalogAccessory(order, row, definitionId, codes, quantity);
    }
    return this.appendOrPatchCustomAccessory(order, row.label, codes, quantity);
  }

  private appendOrPatchCatalogAccessory(
    order: OrderDto,
    row: CustomerAccessoryLine,
    definitionId: number,
    codes: string[],
    quantity: number
  ): OrderLoanedEquipmentDto[] {
    const existing = order.loanedEquipments ?? [];
    const matchIndex = existing.findIndex(
      (le) =>
        !le.isCustomItem &&
        (le.inventoryDefinitionId === definitionId ||
          (row.loanedEquipmentType != null && le.loanedEquipmentType === row.loanedEquipmentType))
    );
    const existingLine = matchIndex >= 0 ? existing[matchIndex] : undefined;
    const notes = this.buildAccessoryNotes(codes, existingLine?.notes);
    const nextLine: OrderLoanedEquipmentDto = {
      ...(matchIndex >= 0 && existing[matchIndex]?.id ? { id: existing[matchIndex].id } : {}),
      isCustomItem: false,
      inventoryDefinitionId: definitionId,
      loanedEquipmentType: row.loanedEquipmentType,
      quantity,
      expectedNoteCount: quantity,
      notes
    };

    if (matchIndex >= 0) {
      return existing.map((le, index) => (index === matchIndex ? { ...le, ...nextLine } : le));
    }

    return [...existing, nextLine];
  }

  private appendOrPatchCustomAccessory(
    order: OrderDto,
    label: string,
    codes: string[],
    quantity: number
  ): OrderLoanedEquipmentDto[] {
    const existing = order.loanedEquipments ?? [];
    const name = label.trim();
    const matchIndex = existing.findIndex(
      (le) =>
        le.isCustomItem &&
        (le.customItemName ?? '').trim().localeCompare(name, 'he', { sensitivity: 'accent' }) === 0
    );
    const existingLine = matchIndex >= 0 ? existing[matchIndex] : undefined;
    const notes = this.buildAccessoryNotes(codes, existingLine?.notes);
    const nextLine: OrderLoanedEquipmentDto = {
      ...(matchIndex >= 0 && existing[matchIndex]?.id ? { id: existing[matchIndex].id } : {}),
      isCustomItem: true,
      customItemName: name || 'פריט נוסף',
      loanedEquipmentType: null,
      quantity,
      expectedNoteCount: quantity,
      notes
    };

    if (matchIndex >= 0) {
      return existing.map((le, index) => (index === matchIndex ? { ...le, ...nextLine } : le));
    }

    return [...existing, nextLine];
  }

  private removePendingRow(row: CustomerAccessoryLine): void {
    this.pendingAccessoryRows.update((rows) => rows.filter((pending) => pending.rowKey !== row.rowKey));
    if (this.openSerialDropdownKey() === row.rowKey) {
      this.openSerialDropdownKey.set(null);
    }
  }

  protected closeAddAccessory(): void {
    this.closeAddAccessoryPicker();
  }

  private closeAddAccessoryPicker(): void {
    this.openAddAccessoryCustomerKey.set(null);
    this.addAccessoryTargetOrderId.set(null);
    this.accessoryTypeQuery.set('');
  }

  private patchOrderLoanedSerials(
    order: OrderDto,
    row: CustomerAccessoryLine,
    codes: string[],
    quantity: number
  ): OrderLoanedEquipmentDto[] {
    // Match by identity (not object reference) so chained saves after an earlier
    // map/copy still update the correct line.
    return (order.loanedEquipments ?? []).map((le) => {
      if (!this.lineMatchesRow(le, row)) {
        return le;
      }

      const notes = this.buildAccessoryNotes(codes, le.notes);
      const definitionId = this.resolveRowInventoryDefinitionId(row);

      // Promote rematched catalog accessories out of free-text custom storage so
      // serial availability and later edits stay aligned with the order form.
      if (!row.isCustomItem && definitionId != null && definitionId > 0) {
        return {
          ...le,
          isCustomItem: false,
          inventoryDefinitionId: definitionId,
          loanedEquipmentType: row.loanedEquipmentType ?? le.loanedEquipmentType ?? null,
          customItemName: null,
          quantity,
          expectedNoteCount: quantity,
          notes
        };
      }

      if (row.isCustomItem) {
        return {
          ...le,
          isCustomItem: true,
          inventoryDefinitionId: null,
          loanedEquipmentType: null,
          customItemName: row.label.trim() || le.customItemName || 'פריט נוסף',
          quantity,
          expectedNoteCount: quantity,
          notes
        };
      }

      return {
        ...le,
        inventoryDefinitionId: definitionId ?? le.inventoryDefinitionId,
        quantity,
        expectedNoteCount: quantity,
        notes
      };
    });
  }

  private buildAccessoryNotes(
    codes: string[],
    existingNotes?: LoanedEquipmentNoteDto[]
  ): LoanedEquipmentNoteDto[] {
    const returnedByCode = new Map<string, boolean>();
    for (const note of existingNotes ?? []) {
      const content = (note.content ?? '').trim();
      if (content.length > 0 && note.isReturned) {
        returnedByCode.set(content.toLowerCase(), true);
      }
    }

    return codes.map((content, ordinal) => ({
      ordinal,
      content,
      ...(returnedByCode.get(content.toLowerCase()) ? { isReturned: true } : {})
    }));
  }

  private orderToUpdatePayload(
    order: OrderDto,
    loanedEquipments: OrderLoanedEquipmentDto[]
  ): OrderCreateUpdateDto {
    return {
      equipmentDefinitionIds: order.equipmentDefinitionIds,
      shifts: order.shifts,
      customerName: order.customerName,
      phone: order.phone,
      phone2: order.phone2,
      address: order.address,
      depositType: order.depositType,
      depositOnName: order.depositOnName,
      cashDepositAmount: order.cashDepositAmount,
      paymentAmount: order.paymentAmount,
      isPaid: order.isPaid ?? false,
      isUnpaid: order.isUnpaid,
      returnTimeType: order.returnTimeType,
      customReturnTime: order.customReturnTime,
      notes: order.notes,
      loanedEquipments
    };
  }

  private wireDateForm(): void {
    const { hebrewYear, hebrewMonth, hebrewDay } = this.dateForm.controls;
    this.ensureYearInOptions(Number(hebrewYear.value));
    this.syncHebrewSignals(
      Number(hebrewYear.value),
      Number(hebrewMonth.value),
      Number(hebrewDay.value)
    );

    hebrewYear.valueChanges.pipe(takeUntilDestroyed(this.destroyRef)).subscribe((year) => {
      this.clearReturnScrollIfDateChanged();
      this.syncHebrewSignals(Number(year), Number(hebrewMonth.value), Number(hebrewDay.value));
      this.ensureYearInOptions(Number(year));
      this.normalizeHebrewSelection();
      this.openSerialDropdownKey.set(null);
      this.closeAddAccessory();
      this.loadOrders();
    });

    hebrewMonth.valueChanges.pipe(takeUntilDestroyed(this.destroyRef)).subscribe((month) => {
      this.clearReturnScrollIfDateChanged();
      this.syncHebrewSignals(Number(hebrewYear.value), Number(month), Number(hebrewDay.value));
      this.normalizeHebrewSelection();
      this.openSerialDropdownKey.set(null);
      this.closeAddAccessory();
      this.loadOrders();
    });

    hebrewDay.valueChanges.pipe(takeUntilDestroyed(this.destroyRef)).subscribe((day) => {
      this.clearReturnScrollIfDateChanged();
      this.syncHebrewSignals(Number(hebrewYear.value), Number(hebrewMonth.value), Number(day));
      this.openSerialDropdownKey.set(null);
      this.closeAddAccessory();
      this.loadOrders();
    });
  }

  private syncHebrewSignals(year: number, month: number, day: number): void {
    this.hebrewYearSig.set(year);
    this.hebrewMonthSig.set(month);
    this.hebrewDaySig.set(day);
  }

  private normalizeHebrewSelection(): void {
    const year = Number(this.dateForm.controls.hebrewYear.value);
    let month = Number(this.dateForm.controls.hebrewMonth.value);
    let day = Number(this.dateForm.controls.hebrewDay.value);
    if (!year || !month || !day) {
      return;
    }

    if (!this.hebrew.isLeapYear(year) && month === 13) {
      month = 12;
      this.dateForm.controls.hebrewMonth.setValue(month, { emitEvent: false });
      this.hebrewMonthSig.set(month);
    }

    const maxDay = this.hebrew.daysInMonth(month, year);
    if (day > maxDay) {
      day = maxDay;
      this.dateForm.controls.hebrewDay.setValue(day, { emitEvent: false });
      this.hebrewDaySig.set(day);
    }
  }

  private mergeOrderUpdate(updated: OrderDto): void {
    const iso = this.selectedIso();
    if (!iso) {
      return;
    }

    // Keep orders relevant to either outbound (start day) or returns (effective return day).
    const relevantForDay =
      this.isOrderStartDate(updated, iso) || this.isOrderReturnDate(updated, iso);
    const alreadyListed = this.orders().some((order) => order.id === updated.id);

    if (!relevantForDay && !alreadyListed) {
      return;
    }

    this.orders.update((list) => {
      const index = list.findIndex((order) => order.id === updated.id);
      if (index >= 0) {
        if (!relevantForDay) {
          return list.filter((order) => order.id !== updated.id);
        }
        const next = [...list];
        next[index] = updated;
        return next;
      }
      return relevantForDay ? [...list, updated] : list;
    });

    this.accessoryAvailabilityByRow.update((map) => {
      const next = new Map(map);
      for (const key of next.keys()) {
        if (key.startsWith(`${updated.id}|`)) {
          next.delete(key);
        }
      }
      return next;
    });
    this.serialDraftByRowKey.set(new Map());
    this.openSerialDropdownKey.set(null);
  }

  private loadOrders(): void {
    const iso = this.hebrewPartsToIso(
      this.hebrewYearSig(),
      this.hebrewMonthSig(),
      this.hebrewDaySig()
    );
    if (!iso) {
      return;
    }

    // Include previous calendar day so LateNight / NextMorning returns (end+1) are available.
    const rangeStart = this.addDaysIso(iso, -1) ?? iso;

    this.loading.set(true);
    this.data
      .getWeeklyOrders(rangeStart, iso)
      .pipe(finalize(() => this.loading.set(false)))
      .subscribe({
        next: (list) => {
          this.orders.set(list ?? []);
          this.accessoryAvailabilityByRow.set(new Map());
          this.serialAvailabilityLoadingKeys.set(new Set());
          this.serialDraftByRowKey.set(new Map());
          this.pendingAccessoryRows.set([]);
          this.closeAddAccessory();
          this.openSerialDropdownKey.set(null);
          this.onReturnDataReady('orders');
        }
      });
  }

  private isEquipmentReportReturn(): boolean {
    const nav = this.router.getCurrentNavigation();
    if (!nav) {
      return false;
    }
    const state = nav.extras?.state as Record<string, unknown> | undefined;
    if (state?.[EQUIPMENT_REPORT_RETURN_STATE_KEY] === true) {
      return true;
    }
    if (nav.trigger !== 'popstate') {
      return false;
    }
    const from = nav.previousNavigation?.finalUrl?.queryParams['from'];
    const fromValue = Array.isArray(from) ? from[0] : from;
    return fromValue === EQUIPMENT_REPORT_ORDER_SOURCE;
  }

  private restoreReportDate(iso: string): void {
    const parts = this.hebrew.isoToHebrewParts(iso);
    if (!parts) {
      return;
    }
    this.ensureYearInOptions(parts.year);
    this.dateForm.patchValue(
      {
        hebrewYear: parts.year,
        hebrewMonth: parts.month,
        hebrewDay: parts.day
      },
      { emitEvent: false }
    );
    this.syncHebrewSignals(parts.year, parts.month, parts.day);
  }

  private clearReturnScrollIfDateChanged(): void {
    const { hebrewYear, hebrewMonth, hebrewDay } = this.dateForm.controls;
    const iso = this.hebrewPartsToIso(
      Number(hebrewYear.value),
      Number(hebrewMonth.value),
      Number(hebrewDay.value)
    );
    if (this.returnScrollIso !== null && iso === this.returnScrollIso) {
      return;
    }
    this.clearReturnScroll();
  }

  private clearReturnScroll(): void {
    this.returnScroll = null;
    this.returnScrollIso = null;
    this.returnScrollToken++;
    this.ordersReadyForReturn = false;
    this.inventoryReadyForReturn = false;
  }

  /**
   * Scroll only after the refreshed report is in the DOM.
   * Orders and the catalog can arrive separately; each one repositions once it has painted.
   */
  private onReturnDataReady(source: 'orders' | 'inventory'): void {
    const context = this.returnScroll;
    if (!context) {
      return;
    }
    if (source === 'orders') {
      this.ordersReadyForReturn = true;
    } else {
      this.inventoryReadyForReturn = true;
    }
    const token = this.returnScrollToken;
    if (source === 'orders' || this.ordersReadyForReturn) {
      this.scheduleReturnScroll(context, token);
    }
    if (this.ordersReadyForReturn && this.inventoryReadyForReturn) {
      this.returnScroll = null;
    }
  }

  private scheduleReturnScroll(
    context: EquipmentReportReturnContext,
    token: number,
    attempt = 0
  ): void {
    afterNextRender(
      () => {
        if (token !== this.returnScrollToken) {
          return;
        }
        if (this.loading()) {
          if (attempt < 20) {
            this.scheduleReturnScroll(context, token, attempt + 1);
          }
          return;
        }
        if (!this.findReturnAnchor(context) && attempt < 2) {
          this.scheduleReturnScroll(context, token, attempt + 1);
          return;
        }
        this.positionReturnScroll(context);
      },
      { injector: this.injector }
    );
  }

  private positionReturnScroll(context: EquipmentReportReturnContext): void {
    const target = this.findReturnAnchor(context);
    if (!target) {
      this.setPageScroll(context.scrollY);
      return;
    }
    const delta = target.getBoundingClientRect().top - context.anchorViewportTop;
    this.setPageScroll(this.pageScrollTop() + delta);
  }

  private findReturnAnchor(context: EquipmentReportReturnContext): HTMLElement | null {
    if (context.anchorKey) {
      const escaped =
        typeof CSS !== 'undefined' && typeof CSS.escape === 'function'
          ? CSS.escape(context.anchorKey)
          : context.anchorKey.replace(/["\\]/g, '\\$&');
      const byKey = this.document.querySelector<HTMLElement>(
        `[data-report-order-anchor="${escaped}"]`
      );
      if (byKey) {
        return byKey;
      }
    }
    if (context.orderId > 0) {
      return this.document.querySelector<HTMLElement>(
        `[data-report-order-id="${context.orderId}"]`
      );
    }
    return null;
  }

  private pageScrollTop(): number {
    const win = this.document.defaultView;
    const scrolling = this.document.scrollingElement;
    return Math.max(
      win?.scrollY ?? 0,
      scrolling?.scrollTop ?? 0,
      this.document.documentElement?.scrollTop ?? 0
    );
  }

  private setPageScroll(top: number): void {
    const y = Math.max(0, top);
    const win = this.document.defaultView;
    win?.scrollTo(0, y);
    const scrolling = this.document.scrollingElement;
    if (scrolling) {
      scrolling.scrollTop = y;
    }
  }

  private buildReport(iso: string, orders: OrderDto[]): DailyEquipmentReport {
    // Accessory-only loans (Quick Loan / cables-only) have no main equipment slots —
    // exclude them so the report only shows orders with at least one system booking.
    const withMain = orders.filter((order) => this.hasMainEquipment(order));
    const outboundOrders = withMain.filter((order) => this.isOrderStartDate(order, iso));
    const returnOrders = withMain.filter((order) => this.isOrderReturnDate(order, iso));

    return {
      selectedIso: iso,
      outbound: this.buildSection(outboundOrders, iso, false),
      returns: this.buildSection(returnOrders, iso, true)
    };
  }

  private buildSection(
    ordersOnDay: OrderDto[],
    iso: string,
    forReturns: boolean
  ): ReportSection {
    const duplicateOrderIds = this.buildSameDayLastNameDuplicateOrderIds(ordersOnDay, iso);

    const summaryMap = new Map<string, EquipmentLine>();
    const customerGroups = new Map<string, CustomerBreakdown>();

    for (const order of ordersOnDay) {
      const lines = this.orderLoanedAccessoryLines(order);
      for (const line of lines) {
        this.mergeEquipmentLine(summaryMap, line);
      }

      const customerKey = forReturns
        ? `${(order.customerName ?? '').trim()}|${order.phone}|${order.id}`
        : `${(order.customerName ?? '').trim()}|${order.phone}`;
      let group = customerGroups.get(customerKey);
      if (!group) {
        group = {
          customerName: (order.customerName ?? '').trim(),
          phone: order.phone,
          orderIds: [],
          systemSlotIds: [],
          accessoryRows: [],
          hasLastNameDuplicate: false,
          returnTimeLabel: forReturns ? this.returnTimeDisplayLabel(order) : undefined
        };
        customerGroups.set(customerKey, group);
      }
      group.orderIds.push(order.id);
      this.mergeSystemSlotIds(group, order);
      if (duplicateOrderIds.has(order.id)) {
        group.hasLastNameDuplicate = true;
      }

      const accessoryDayIso = forReturns ? (this.lastShiftDate(order) ?? iso) : iso;
      const accessoryRows = this.orderAccessoryLines(order, accessoryDayIso);
      group.accessoryRows.push(...accessoryRows);
      group.accessoryRows = this.sortAccessoryRows(group.accessoryRows);
    }

    for (const group of customerGroups.values()) {
      group.systemSlotIds = this.sortSystemSlotIds(group.systemSlotIds);
    }

    const customers = [...customerGroups.values()].sort((a, b) => {
      const nameCmp = a.customerName.localeCompare(b.customerName, 'he');
      if (nameCmp !== 0) {
        return nameCmp;
      }
      const phoneCmp = a.phone.localeCompare(b.phone, 'he');
      if (phoneCmp !== 0) {
        return phoneCmp;
      }
      return (a.orderIds[0] ?? 0) - (b.orderIds[0] ?? 0);
    });

    return {
      summary: this.sortEquipmentLines(summaryMap),
      customers
    };
  }

  private orderAccessoryLines(order: OrderDto, iso: string): CustomerAccessoryLine[] {
    const shiftsOnDay = (order.shifts ?? []).filter((shift) => shift.orderDate === iso);
    const lines: CustomerAccessoryLine[] = [];

    for (const le of order.loanedEquipments ?? []) {
      const qty = le.quantity ?? 0;
      if (qty <= 0) {
        continue;
      }

      const serialCodes = sortNumericCodes(
        (le.notes ?? [])
          .slice()
          .sort((a, b) => a.ordinal - b.ordinal)
          .map((n) => (n.content ?? '').trim())
          .filter((c) => c.length > 0)
      );
      const returnedSerialCodes = sortNumericCodes(
        (le.notes ?? [])
          .filter((n) => n.isReturned && (n.content ?? '').trim().length > 0)
          .map((n) => (n.content ?? '').trim())
      );

      const resolved = this.resolveAccessoryLineIdentity(le);
      const typeIndex =
        resolved.loanedEquipmentType != null
          ? LOANED_EQUIPMENT_ORDER.indexOf(resolved.loanedEquipmentType)
          : -1;
      const sortKey = resolved.isCustomItem ? 2500 : 1000 + (typeIndex >= 0 ? typeIndex : 99);
      const rowKey = resolved.isCustomItem
        ? `${order.id}|custom|${resolved.label}`
        : resolved.loanedEquipmentType != null
          ? `${order.id}|${resolved.loanedEquipmentType}`
          : `${order.id}|inv-${resolved.inventoryDefinitionId}`;

      lines.push({
        orderId: order.id,
        lineId: le.id != null && le.id > 0 ? le.id : null,
        rowKey,
        label: resolved.label,
        quantity: qty,
        sortKey,
        loanedEquipmentType: resolved.loanedEquipmentType,
        inventoryDefinitionId: resolved.inventoryDefinitionId,
        isCustomItem: resolved.isCustomItem,
        serialCodes,
        returnedSerialCodes,
        hasRecordedReturns: order.isReturnProcessed === true,
        shiftsOnDay
      });
    }

    return this.sortAccessoryRows(lines);
  }

  /**
   * Rematch free-text custom lines to the inventory catalog by display name
   * (same approach as quick-loan / order form) so serial editing stays available.
   */
  private resolveAccessoryLineIdentity(le: OrderLoanedEquipmentDto): {
    label: string;
    isCustomItem: boolean;
    inventoryDefinitionId: number | null;
    loanedEquipmentType: LoanedEquipmentType | null;
  } {
    const storedLabel = this.inventoryStore.displayLabelForLoanedLine(le);

    if (le.isCustomItem) {
      const catalogMatch = this.inventoryStore
        .definitions()
        .find(
          (d) =>
            d.displayName.trim().localeCompare(storedLabel, 'he', { sensitivity: 'accent' }) === 0
        );
      if (catalogMatch) {
        const linkedType =
          LOANED_EQUIPMENT_ORDER.find(
            (type) =>
              catalogMatch.displayName
                .trim()
                .localeCompare(LOANED_EQUIPMENT_LABELS[type], 'he', { sensitivity: 'accent' }) === 0
          ) ?? null;
        return {
          label: catalogMatch.displayName,
          isCustomItem: false,
          inventoryDefinitionId: catalogMatch.id,
          loanedEquipmentType: linkedType
        };
      }

      return {
        label: storedLabel,
        isCustomItem: true,
        inventoryDefinitionId: null,
        loanedEquipmentType: null
      };
    }

    const loanedEquipmentType = (le.loanedEquipmentType as LoanedEquipmentType) ?? null;
    const inventoryDefinitionId =
      le.inventoryDefinitionId != null && le.inventoryDefinitionId > 0
        ? le.inventoryDefinitionId
        : loanedEquipmentType != null
          ? this.inventoryStore.definitionIdForType(loanedEquipmentType)
          : null;

    return {
      label: storedLabel,
      isCustomItem: false,
      inventoryDefinitionId,
      loanedEquipmentType
    };
  }

  /** Aggregates `loanedEquipments` quantity counters only (accessories), not booking slots. */
  private orderLoanedAccessoryLines(order: OrderDto): EquipmentLine[] {
    const map = new Map<string, EquipmentLine>();

    for (const le of order.loanedEquipments ?? []) {
      const qty = le.quantity ?? 0;
      if (qty <= 0) {
        continue;
      }
      const label = this.inventoryStore.displayLabelForLoanedLine(le);
      const typeIndex = LOANED_EQUIPMENT_ORDER.indexOf(le.loanedEquipmentType as LoanedEquipmentType);
      const sortKey = le.isCustomItem ? 2500 : 1000 + (typeIndex >= 0 ? typeIndex : 99);
      this.mergeEquipmentLine(map, { label, quantity: qty, sortKey });
    }

    return this.sortEquipmentLines(map);
  }

  /** True when the order has at least one main equipment booking slot (not accessory-only). */
  private hasMainEquipment(order: OrderDto): boolean {
    return (order.equipmentDefinitionIds ?? []).some((id) => id.trim().length > 0);
  }

  /** Earliest shift date (yyyy-MM-dd), i.e. the loan start date. */
  private firstShiftDate(order: OrderDto): string | null {
    const shifts = [...(order.shifts ?? [])].sort((a, b) => a.orderDate.localeCompare(b.orderDate));
    return shifts[0]?.orderDate ?? null;
  }

  /** Latest shift date (yyyy-MM-dd), i.e. the loan end date. */
  private lastShiftDate(order: OrderDto): string | null {
    const shifts = [...(order.shifts ?? [])].sort((a, b) => a.orderDate.localeCompare(b.orderDate));
    return shifts.length > 0 ? shifts[shifts.length - 1]!.orderDate : null;
  }

  /** True when `iso` is the loan's start date (first day only — not mid-loan days). */
  private isOrderStartDate(order: OrderDto, iso: string): boolean {
    return this.firstShiftDate(order) === iso;
  }

  /**
   * Effective report date for returns:
   * - LateNight / NextMorning → end date + 1 day
   * - SpecificTime (custom "עד") → end date as-is
   */
  private effectiveReturnDate(order: OrderDto): string | null {
    const endDate = this.lastShiftDate(order);
    if (!endDate) {
      return null;
    }
    if (
      order.returnTimeType === ReturnTimeType.LateNight ||
      order.returnTimeType === ReturnTimeType.NextMorning
    ) {
      return this.addDaysIso(endDate, 1);
    }
    return endDate;
  }

  private isOrderReturnDate(order: OrderDto, iso: string): boolean {
    return this.effectiveReturnDate(order) === iso;
  }

  /**
   * Display text for the returns section.
   * LateNight / NextMorning use the loan end-day name (e.g. "ראשון בלילה").
   * SpecificTime shows the custom hour.
   */
  private returnTimeDisplayLabel(order: OrderDto): string {
    const endDate = this.lastShiftDate(order);
    const endDayName = endDate ? this.dayNameForIso(endDate) : '';

    switch (order.returnTimeType) {
      case ReturnTimeType.NextMorning:
        // Shown on end+1 report; label keeps the loan end-day name for clarity.
        return endDayName ? `${endDayName} עד 8:00` : 'עד 8:00';
      case ReturnTimeType.SpecificTime: {
        const custom = (order.customReturnTime ?? '').trim();
        return custom ? `עד ${custom}` : 'כל הבוקר';
      }
      case ReturnTimeType.LateNight:
      default:
        return endDayName ? `${endDayName} בלילה` : 'עד הלילה';
    }
  }

  private dayNameForIso(iso: string): string {
    const date = this.hebrew.parseIso(iso);
    return date ? this.hebrew.dayOfWeekHebrew(date) : '';
  }

  private addDaysIso(iso: string, days: number): string | null {
    const date = this.hebrew.parseIso(iso);
    if (!date) {
      return null;
    }
    date.setDate(date.getDate() + days);
    return this.hebrew.toIso(date);
  }

  private mergeSystemSlotIds(group: CustomerBreakdown, order: OrderDto): void {
    const known = new Set(group.systemSlotIds);
    for (const slotId of order.equipmentDefinitionIds ?? []) {
      const trimmed = slotId.trim();
      if (!trimmed || known.has(trimmed)) {
        continue;
      }
      group.systemSlotIds.push(trimmed);
      known.add(trimmed);
    }
  }

  private sortSystemSlotIds(slotIds: string[]): string[] {
    const orderById = new Map(
      this.equipmentSlots.definitions().map((def) => [def.id, def.sortOrder] as const)
    );
    return [...slotIds].sort((a, b) => {
      const orderA = orderById.get(a) ?? 9999;
      const orderB = orderById.get(b) ?? 9999;
      if (orderA !== orderB) {
        return orderA - orderB;
      }
      return a.localeCompare(b, 'he');
    });
  }

  private mergeEquipmentLine(map: Map<string, EquipmentLine>, line: EquipmentLine): void {
    const existing = map.get(line.label);
    if (!existing) {
      map.set(line.label, { ...line });
      return;
    }
    existing.quantity += line.quantity;
    existing.sortKey = Math.min(existing.sortKey, line.sortKey);
  }

  private sortEquipmentLines(map: Map<string, EquipmentLine>): EquipmentLine[] {
    return [...map.values()].sort((a, b) => {
      if (a.sortKey !== b.sortKey) {
        return a.sortKey - b.sortKey;
      }
      return a.label.localeCompare(b.label, 'he');
    });
  }

  private sortAccessoryRows(rows: CustomerAccessoryLine[]): CustomerAccessoryLine[] {
    return [...rows].sort((a, b) => {
      if (a.sortKey !== b.sortKey) {
        return a.sortKey - b.sortKey;
      }
      if (a.orderId !== b.orderId) {
        return a.orderId - b.orderId;
      }
      return a.label.localeCompare(b.label, 'he');
    });
  }

  private buildSameDayLastNameDuplicateOrderIds(orders: OrderDto[], _iso: string): Set<number> {
    // lastName → customerIdentity → orderIds
    // Flag only when 2+ distinct customers (name+phone) share a last name in this section.
    const buckets = new Map<string, Map<string, Set<number>>>();

    for (const order of orders) {
      const lastNameKey = this.customerLastNameKey(order.customerName);
      if (!lastNameKey) {
        continue;
      }
      const customerIdentity = `${(order.customerName ?? '').trim()}|${order.phone}`;
      let byCustomer = buckets.get(lastNameKey);
      if (!byCustomer) {
        byCustomer = new Map();
        buckets.set(lastNameKey, byCustomer);
      }
      let orderIds = byCustomer.get(customerIdentity);
      if (!orderIds) {
        orderIds = new Set();
        byCustomer.set(customerIdentity, orderIds);
      }
      orderIds.add(order.id);
    }

    const flagged = new Set<number>();
    for (const byCustomer of buckets.values()) {
      if (byCustomer.size < 2) {
        continue;
      }
      for (const orderIds of byCustomer.values()) {
        for (const id of orderIds) {
          flagged.add(id);
        }
      }
    }
    return flagged;
  }

  private customerLastNameKey(fullName: string | null | undefined): string {
    const normalized = (fullName ?? '').trim().replace(/\s+/g, ' ');
    if (!normalized) {
      return '';
    }
    const parts = normalized.split(' ');
    const lastName = parts[parts.length - 1] ?? '';
    return lastName.toLocaleLowerCase('he-IL');
  }

  private hebrewPartsToIso(year: number, month: number, day: number): string | null {
    if (!year || !month || !day) {
      return null;
    }
    return this.hebrew.toIso(this.hebrew.toGregorian(year, month, day));
  }

  private buildYearOptions(): number[] {
    const current = this.hebrew.toHebrewParts(new Date()).year;
    const base = Array.from({ length: 7 }, (_, i) => current - 3 + i);
    const extras = this.extraYearsSig();
    return [...new Set([...base, ...extras])].sort((a, b) => a - b);
  }

  private ensureYearInOptions(year: number): void {
    if (!year || this.yearOptions().includes(year)) {
      return;
    }
    this.extraYearsSig.update((years) => [...years, year]);
  }
}
