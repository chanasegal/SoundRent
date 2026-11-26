import { CommonModule } from '@angular/common';
import {
  afterNextRender,
  ChangeDetectionStrategy,
  Component,
  computed,
  DestroyRef,
  effect,
  ElementRef,
  inject,
  Injector,
  runInInjectionContext,
  signal,
  untracked,
  viewChild,
  viewChildren
} from '@angular/core';
import { takeUntilDestroyed, toObservable } from '@angular/core/rxjs-interop';
import { FormBuilder, FormsModule, ReactiveFormsModule, Validators } from '@angular/forms';
import { Router, ActivatedRoute, RouterLink } from '@angular/router';
import { HDate, months } from '@hebcal/core';
import { forkJoin, finalize, Subscription, EMPTY, merge, of } from 'rxjs';
import { debounceTime, distinctUntilChanged, map, switchMap } from 'rxjs/operators';

import {
  DEPOSIT_TYPE_LABELS,
  DepositType,
  EQUIPMENT_TYPE_LABELS,
  EquipmentType,
  LOANED_EQUIPMENT_LABELS,
  ReturnTimeType,
  TIME_SLOT_LABELS,
  TimeSlot,
  workspacePageTitle
} from '../../core/models/enums';
import { OrderDto, OrderShiftDto } from '../../core/models/order.model';
import { LostEquipmentDto } from '../../core/models/lost-equipment.model';
import { OpenDebtGroupDto } from '../../core/models/open-debt.model';
import { UnreturnedItemDto } from '../../core/models/equipment-return.model';
import {
  bookingSlotToBaseEquipment,
  defaultBookingSlotForEquipmentType
} from '../../core/models/booking-slots';
import { CustomerSuggestDto } from '../../core/models/customer.model';
import { EquipmentDefinitionDto } from '../../core/models/equipment-definition.model';
import { WaitlistEntryDto } from '../../core/models/waitlist.model';
import {
  blockedDateCellLabel,
  BlockedDateDto,
  findBlockedDateForIso
} from '../../core/models/blocked-date.model';
import { CalendarViewStateService } from '../../core/services/calendar-view-state.service';
import { DataService } from '../../core/services/data.service';
import { CustomersStore } from '../../core/services/customers.store';
import { EquipmentDefinitionsStore } from '../../core/services/equipment-definitions.store';
import { EquipmentMaintenanceSyncService } from '../../core/services/equipment-maintenance-sync.service';
import { ExportService } from '../../core/services/export.service';
import { HebrewDateService } from '../../core/services/hebrew-date.service';
import { InventoryDefinitionsStore } from '../../core/services/inventory-definitions.store';
import { OrdersSyncService } from '../../core/services/orders-sync.service';
import { ScheduleHubService } from '../../core/services/schedule-hub.service';
import { SystemContextService } from '../../core/services/system-context.service';
import { ToastService } from '../../core/services/toast.service';
import { CashDepositDto } from '../../core/models/cash-deposit.model';
import { CashDepositsStore } from '../../core/services/cash-deposits.store';
import { formatCashAmount } from '../../core/utils/cash-deposit';
import { customerColorKey, customerOrderColors } from '../../core/utils/customer-order-colors';
import {
  buildClientSearchStatusTooltips,
  type ClientSearchStatusTooltips
} from '../../core/utils/customer-risk-alerts';
import {
  ISRAELI_PHONE_INVALID_MESSAGE,
  israeliPhoneValidator
} from '../../core/validators/israeli-phone.validator';
import { IntegerOnlyDirective } from '../../shared/directives/integer-only.directive';
import { IsraeliPhoneInputDirective } from '../../shared/directives/israeli-phone-input.directive';
import { TouchTooltipComponent } from '../../shared/components/touch-tooltip.component';
import { ClickOutsideDirective } from '../../shared/directives/click-outside.directive';
import {
  addLocalDays,
  INITIAL_WEEKS_FORWARD,
  nextWeekStart,
  previousWeekStart,
  resolveBoardFocusDate,
  scrollTopAfterPrepend,
  startOfLocalDay,
  startOfWeekSunday,
  toLocalIsoDate,
  windowEnd,
  windowStart,
  type WeekWindow
} from './weekly-grid-date-window';

interface WeeklyGridColumnDef {
  id: string;
  headerLabel: string;
  /** Booking slot id (matches `Order.equipmentType`). */
  bookingSlot: string;
  /** Coarse type (extras columns). */
  baseEquipment: EquipmentType | null;
  /** Per-slot maintenance from catalog API. */
  isUnderMaintenance: boolean;
}

function gridColIdForSlot(slotId: string): string {
  return 'slot-' + slotId.replace(/[^a-zA-Z0-9-]/g, '_');
}

function gridHeaderShort(def: EquipmentDefinitionDto): string {
  const name = def.displayName.trim();
  return name.length <= 12 ? name : def.id;
}

interface GridCell {
  columnId: string;
  columnHeaderLabel: string;
  orders: OrderDto[];
  disabled: boolean;
  isMaintenance: boolean;
  isBlocked: boolean;
  blockedReason: string | null;
  bookingSlot: string;
  date: Date;
  timeSlot: TimeSlot;
}

interface GridSlotSegment {
  key: string;
  cell: GridCell;
  colspan: number;
  orders: OrderDto[];
  merged: boolean;
  verticalPosition: 'single' | 'top' | 'middle' | 'bottom';
  renderDetails: boolean;
  renderAddAnother: boolean;
}

interface GridRow {
  date: Date;
  iso: string;
  dayLabel: string;
  hebrewDate: string;
  gregorian: string;
  isShabbat: boolean;
  isBlockedDay: boolean;
  blockedDayLabel: string | null;
  morning: GridSlotSegment[] | null;
  evening: GridSlotSegment[] | null;
  waitlist: WaitlistEntryDto[];
  /** Order ids on this day that share a last name with another distinct order. */
  sameDayLastNameDuplicateOrderIds: ReadonlySet<number>;
}

interface WeekDayHeader {
  iso: string;
  dayLabel: string;
  dayShort: string;
  gregorian: string;
  hebrewDate: string;
  isShabbat: boolean;
}

interface WeekBlock {
  startIso: string;
  weekStart: Date;
  weekEnd: Date;
  gregorianRange: string;
  hebrewRange: string;
  rows: GridRow[];
}

const DAY_NAMES_HE = ['ראשון', 'שני', 'שלישי', 'רביעי', 'חמישי', 'שישי', 'מוצא"ש'];
const DAY_NAMES_SHORT_HE = ['א׳', 'ב׳', 'ג׳', 'ד׳', 'ה׳', 'ו׳', 'ש׳'];
const EMPTY_ORDER_ID_SET: ReadonlySet<number> = new Set();
const SAME_DAY_NAME_DUPLICATE_TOOLTIP = 'שים לב! יש עוד הזמנה על שם זהה היום';
const INITIAL_WEEKS_LOADED = INITIAL_WEEKS_FORWARD;
const GREGORIAN_MONTH_OPTIONS = [
  { value: 0, label: 'ינואר' },
  { value: 1, label: 'פברואר' },
  { value: 2, label: 'מרץ' },
  { value: 3, label: 'אפריל' },
  { value: 4, label: 'מאי' },
  { value: 5, label: 'יוני' },
  { value: 6, label: 'יולי' },
  { value: 7, label: 'אוגוסט' },
  { value: 8, label: 'ספטמבר' },
  { value: 9, label: 'אוקטובר' },
  { value: 10, label: 'נובמבר' },
  { value: 11, label: 'דצמבר' }
] as const;

const COMMON_HEBREW_MONTH_OPTIONS = [
  { value: months.NISAN, label: 'ניסן (Nisan)' },
  { value: months.IYYAR, label: 'אייר (Iyar)' },
  { value: months.SIVAN, label: 'סיוון (Sivan)' },
  { value: months.TAMUZ, label: 'תמוז (Tamuz)' },
  { value: months.AV, label: 'אב (Av)' },
  { value: months.ELUL, label: 'אלול (Elul)' },
  { value: months.TISHREI, label: 'תשרי (Tishrei)' },
  { value: months.CHESHVAN, label: 'חשוון (Cheshvan)' },
  { value: months.KISLEV, label: 'כסלו (Kislev)' },
  { value: months.TEVET, label: 'טבת (Tevet)' },
  { value: months.SHVAT, label: 'שבט (Shvat)' },
  { value: months.ADAR_I, label: 'אדר (Adar)' }
] as const;

const LEAP_HEBREW_MONTH_OPTIONS = [
  ...COMMON_HEBREW_MONTH_OPTIONS.slice(0, 11),
  { value: months.ADAR_I, label: "אדר א׳ (Adar I)" },
  { value: months.ADAR_II, label: "אדר ב׳ (Adar II)" }
] as const;

interface DashboardDateFilterState {
  weekStart: Date;
  /** Local day pinned to the top of the visible board on open. */
  focusDate: Date;
  gregorianMonth: number;
  gregorianYear: number;
  hebrewMonth: number;
  hebrewYear: number;
}

interface OrderContextMenuState {
  orderId: number;
  customerName: string | null | undefined;
  phone: string;
  urgentBoardNote: string | null | undefined;
  x: number;
  y: number;
}

interface UrgentNoteDialogState {
  orderId: number;
  customerName: string | null | undefined;
  phone: string;
}

interface ClientSearchRiskData {
  cancelled: OrderDto[];
  openDebts: OpenDebtGroupDto[];
  unreturned: UnreturnedItemDto[];
  lostEquipment: LostEquipmentDto[];
  openCashDeposits: CashDepositDto[];
}

interface ClientSearchResultItem {
  order: OrderDto;
  isPast: boolean;
  gregorianRange: string;
  hebrewStart: string;
  shiftsLabel: string;
  equipmentLabel: string;
  returnTimeLabel: string;
  /** Full deposit line (type, cash amount, check/credit/cash notes); empty when none. */
  depositLabel: string;
  hasCashDeposit: boolean;
  depositReturned: boolean;
  /** True only when the order is fully paid (`isPaid`). */
  isPaid: boolean;
  /** Date to jump to on the board; null for accessory-only orders that are not on the grid. */
  boardDate: Date | null;
  /** Enriched customer/order status badge tooltips (debt, missing gear, cancelled). */
  status: ClientSearchStatusTooltips;
}

const CLIENT_SEARCH_MIN_LENGTH = 2;
/** Must match the server-side cap in `OrderService.CustomerSearchResultLimit`. */
const CLIENT_SEARCH_RESULT_LIMIT = 100;

/** Deposit type + cash amount + on-name / check / credit notes for search cards. */
function formatClientSearchDepositLabel(order: OrderDto): string {
  const typeLabel =
    order.depositType != null ? (DEPOSIT_TYPE_LABELS[order.depositType as DepositType] ?? null) : null;
  const notes = (order.depositOnName ?? '').trim();
  const cashAmount =
    order.depositType === DepositType.Cash &&
    order.cashDepositAmount != null &&
    Number(order.cashDepositAmount) > 0
      ? formatCashAmount(Number(order.cashDepositAmount))
      : null;

  if (!typeLabel && !notes && !cashAmount) {
    return '';
  }

  const head = typeLabel
    ? cashAmount
      ? `${typeLabel} ${cashAmount}`
      : typeLabel
    : (cashAmount ?? '');
  if (head && notes) {
    return `${head} — ${notes}`;
  }
  return head || notes;
}

function createInitialDashboardDateState(): DashboardDateFilterState {
  const hebrewSvc = inject(HebrewDateService);
  const route = inject(ActivatedRoute);
  const calendarView = inject(CalendarViewStateService);
  // Prefer URL (?date=), then remembered board date, then today.
  // The focus day stays on the local calendar date. A remembered Sunday of the
  // current week is the old week-start anchor, so the board opens on today.
  const raw =
    route.snapshot.queryParamMap.get('date')?.trim() ||
    calendarView.selectedDateIso() ||
    null;
  const anchor = raw ? hebrewSvc.parseIso(raw) ?? new Date() : new Date();
  const focusDate = resolveBoardFocusDate(anchor, new Date());
  const weekStart = startOfWeekSunday(focusDate);
  const monthAnchor = new Date(focusDate.getFullYear(), focusDate.getMonth(), 1);
  const hebrew = hebrewSvc.toHebrewParts(monthAnchor);
  calendarView.setSelectedDate(toLocalIsoDate(focusDate));
  return {
    weekStart,
    focusDate,
    gregorianMonth: focusDate.getMonth(),
    gregorianYear: focusDate.getFullYear(),
    hebrewMonth: hebrew.month,
    hebrewYear: hebrew.year
  };
}

@Component({
  selector: 'app-weekly-grid',
  changeDetection: ChangeDetectionStrategy.OnPush,
  imports: [
    CommonModule,
    FormsModule,
    ReactiveFormsModule,
    RouterLink,
    IntegerOnlyDirective,
    IsraeliPhoneInputDirective,
    ClickOutsideDirective,
    TouchTooltipComponent
  ],
  templateUrl: './weekly-grid.component.html',
  styleUrls: ['./weekly-grid.component.scss', './weekly-grid-client-search.scss']
})
export class WeeklyGridComponent {
  private readonly initialDateState = createInitialDashboardDateState();
  private readonly data = inject(DataService);
  private readonly customers = inject(CustomersStore);
  private readonly cashDeposits = inject(CashDepositsStore);
  private readonly exportSvc = inject(ExportService);
  private readonly equipmentSlots = inject(EquipmentDefinitionsStore);
  private readonly inventoryStore = inject(InventoryDefinitionsStore);
  private readonly ordersSync = inject(OrdersSyncService);
  private readonly maintenanceSync = inject(EquipmentMaintenanceSyncService);
  private readonly hebrew = inject(HebrewDateService);
  private readonly calendarView = inject(CalendarViewStateService);
  private readonly systemContext = inject(SystemContextService);
  private readonly toast = inject(ToastService);
  private readonly router = inject(Router);
  private readonly route = inject(ActivatedRoute);
  private readonly fb = inject(FormBuilder);
  private readonly destroyRef = inject(DestroyRef);
  private readonly scheduleHub = inject(ScheduleHubService);
  private readonly injector = inject(Injector);

  private static readonly CUSTOMER_SUGGEST_LIMIT = 8;
  private static readonly SCHEDULE_HUB_DEBOUNCE_MS = 300;

  private weekLoadSub: Subscription | null = null;
  private appendLoadSub: Subscription | null = null;
  private prependLoadSub: Subscription | null = null;
  private weekLoadInFlightKey = '';
  /** In-flight past/future page, so a sentinel cannot request the same week twice. */
  private pastExtensionKey = '';
  private futureExtensionKey = '';
  /** Set only for the initial open and explicit date navigation. Never while scrolling. */
  private pendingScrollDate: Date | null = this.initialDateState.focusDate;
  private autoPositionTarget: Date | null = this.initialDateState.focusDate;
  private positionGeneration = 0;
  private autoPositionActive = false;
  /** True until the week request for this positioning pass has been applied, unless the user scrolls. */
  private awaitingLoadAlign = true;
  private userInterruptedAutoPosition = false;
  /** Blocks edge loading until the navigation scroll has been applied. */
  private initialPositionPending = true;
  /** True while prepended rows have not yet been compensated in scrollTop. */
  private prependScrollFixPending = false;
  private suppressScrollHandling = false;
  private lastScrollTop = 0;
  private hubRefreshSub: Subscription | null = null;
  private hubClientSearchSub: Subscription | null = null;
  private hubClientSearchRiskSub: Subscription | null = null;
  /** A hub signal arrived while a week load / append was in flight; refetch once it lands. */
  private hubRefreshQueued = false;
  private destroyed = false;
  private weekIntersectionObserver: IntersectionObserver | null = null;
  private loadMoreObserver: IntersectionObserver | null = null;
  private loadPreviousObserver: IntersectionObserver | null = null;
  private headerResizeObserver: ResizeObserver | null = null;
  private syncingUrlFromScroll = false;

  private readonly gridScroll = viewChild<ElementRef<HTMLElement>>('gridScroll');
  private readonly equipmentHeaderRow = viewChild<ElementRef<HTMLTableRowElement>>('equipmentHeaderRow');
  private readonly daysHeaderRow = viewChild<ElementRef<HTMLTableRowElement>>('daysHeaderRow');
  private readonly weekMarkers = viewChildren<ElementRef<HTMLElement>>('weekMarker');
  private readonly loadMoreSentinel = viewChild<ElementRef<HTMLElement>>('loadMoreSentinel');
  private readonly loadPreviousSentinel = viewChild<ElementRef<HTMLElement>>('loadPreviousSentinel');

  protected readonly equipmentLabels = EQUIPMENT_TYPE_LABELS;
  protected readonly timeSlotLabels = TIME_SLOT_LABELS;
  protected readonly israeliPhoneInvalidMessage = ISRAELI_PHONE_INVALID_MESSAGE;
  protected readonly pageTitle = computed(() =>
    workspacePageTitle('לוח הזמנות שבועי', this.systemContext.currentSystemType())
  );

  protected readonly customerSuggestions = signal<CustomerSuggestDto[]>([]);
  protected readonly customerSuggestOpen = signal(false);
  protected readonly customerSuggestField = signal<'name' | 'phone' | null>(null);
  protected readonly customerSuggestIndex = signal(-1);

  /** Live booking slots from the equipment catalog (same source as order forms). */
  protected readonly waitlistSpeakerOptions = computed(() => this.equipmentSlots.boardSlotDefinitions());

  protected readonly gridColumns = computed<WeeklyGridColumnDef[]>(() => {
    const defs = this.equipmentSlots.boardSlotDefinitions();
    return defs.map((d) => ({
      id: gridColIdForSlot(d.id),
      headerLabel: gridHeaderShort(d),
      bookingSlot: d.id,
      baseEquipment: bookingSlotToBaseEquipment(d.id),
      isUnderMaintenance: d.isUnderMaintenance === true
    }));
  });

  protected readonly gridDataColumnCount = computed(() => this.gridColumns().length);

  /** Sunday of the week the user navigated to. Past weeks sit before it; future weeks after it. */
  protected readonly weekStart = signal<Date>(this.initialDateState.weekStart);
  /** Whole weeks loaded strictly before `weekStart`. */
  private readonly weeksBefore = signal(0);
  /** How many consecutive weeks are loaded from `weekStart`, including that week. */
  protected readonly weeksCount = signal(INITIAL_WEEKS_LOADED);
  /** Week currently most visible while scrolling (drives toolbar + URL). */
  protected readonly activeWeekStart = signal<Date>(this.initialDateState.weekStart);
  protected readonly orders = signal<OrderDto[]>([]);
  protected readonly waitlistEntries = signal<WaitlistEntryDto[]>([]);
  protected readonly blockedDates = signal<BlockedDateDto[]>([]);
  protected readonly waitlistSaving = signal(false);
  /** `entry` is set when editing an existing waitlist row; absent when adding a new one. */
  protected readonly waitlistModalContext = signal<{ date: Date; entry?: WaitlistEntryDto } | null>(null);
  protected readonly exportBackupInProgress = signal(false);
  protected readonly dashboardRefreshing = signal(false);
  protected readonly loadingMoreWeeks = signal(false);
  protected readonly loadingPreviousWeeks = signal(false);
  protected readonly hoveredOrderId = signal<number | null>(null);
  protected readonly orderContextMenu = signal<OrderContextMenuState | null>(null);
  protected readonly urgentNoteDialog = signal<UrgentNoteDialogState | null>(null);
  protected readonly urgentNoteDraft = signal('');
  protected readonly urgentNoteSaving = signal(false);

  protected readonly clientSearchMinLength = CLIENT_SEARCH_MIN_LENGTH;
  protected readonly clientSearchResultLimit = CLIENT_SEARCH_RESULT_LIMIT;
  protected readonly clientSearchTerm = this.calendarView.clientSearchTerm;
  protected readonly clientSearchPanelOpen = signal(this.clientSearchTerm().trim().length >= CLIENT_SEARCH_MIN_LENGTH);
  protected readonly clientSearchLoading = signal(false);
  /** Results plus the query they were fetched for, so stale results are never shown for a new term. */
  private readonly clientSearchResponse = signal<{ query: string; orders: OrderDto[] } | null>(null);
  /** Shared debt / unreturned / cancelled lookup used to enrich search cards. */
  private readonly clientSearchRiskData = signal<ClientSearchRiskData | null>(null);

  protected readonly clientSearchActive = computed(
    () => this.clientSearchTerm().trim().length >= CLIENT_SEARCH_MIN_LENGTH
  );

  private readonly clientSearchOrders = computed<OrderDto[] | null>(() => {
    const response = this.clientSearchResponse();
    if (!response || !this.clientSearchActive() || response.query !== this.clientSearchTerm().trim()) {
      return null;
    }
    return response.orders;
  });

  protected readonly clientSearchMatchIds = computed<ReadonlySet<number>>(
    () => new Set((this.clientSearchOrders() ?? []).map((o) => o.id))
  );

  /** Upcoming/current orders first (soonest first), then past orders (most recent first). */
  protected readonly clientSearchItems = computed<ClientSearchResultItem[] | null>(() => {
    const orders = this.clientSearchOrders();
    if (!orders) {
      return null;
    }
    const todayIso = this.toIsoDate(new Date());
    const risk = this.clientSearchRiskData();
    const items = orders.map((o) => this.toClientSearchItem(o, todayIso, risk));
    return items.sort((a, b) => {
      if (a.isPast !== b.isPast) {
        return a.isPast ? 1 : -1;
      }
      const aFirst = this.orderFirstShift(a.order)?.orderDate ?? '';
      const bFirst = this.orderFirstShift(b.order)?.orderDate ?? '';
      const byDate = a.isPast ? bFirst.localeCompare(aFirst) : aFirst.localeCompare(bFirst);
      return byDate !== 0 ? byDate : b.order.id - a.order.id;
    });
  });

  protected readonly waitlistModalForm = this.fb.group({
    bookingSlot: this.fb.nonNullable.control('', Validators.required),
    customerName: ['', Validators.maxLength(100)],
    phone: ['', [Validators.required, Validators.maxLength(10), israeliPhoneValidator()]],
    address: ['', Validators.maxLength(500)],
    notes: ['', Validators.maxLength(1000)]
  });
  protected readonly gregorianMonths = GREGORIAN_MONTH_OPTIONS;
  protected readonly selectedGregorianMonth = signal(this.initialDateState.gregorianMonth);
  protected readonly selectedGregorianYear = signal(this.initialDateState.gregorianYear);
  protected readonly selectedHebrewMonth = signal(this.initialDateState.hebrewMonth);
  protected readonly selectedHebrewYear = signal(this.initialDateState.hebrewYear);

  protected readonly hebrewMonthOptions = computed(() =>
    this.isHebrewLeapYear(this.selectedHebrewYear())
      ? LEAP_HEBREW_MONTH_OPTIONS
      : COMMON_HEBREW_MONTH_OPTIONS
  );

  protected readonly hebrewYearOptions = computed(() =>
    this.buildHebrewYearOptions(this.selectedHebrewYear())
  );

  protected readonly weekEnd = computed(() => this.addDays(this.activeWeekStart(), 6));

  protected readonly rangeStart = computed(() => windowStart(this.currentWindow()));

  protected readonly rangeEnd = computed(() => windowEnd(this.currentWindow()));

  protected readonly gregorianRange = computed(() => {
    const fmt = (d: Date) => this.formatDate(d);
    return `${fmt(this.activeWeekStart())} – ${fmt(this.weekEnd())}`;
  });

  protected readonly hebrewRange = computed(() =>
    this.hebrew.toHebrewRange(this.activeWeekStart(), this.weekEnd())
  );

  /** Sticky Sun–Sat strip under the equipment models header. */
  protected readonly activeWeekDays = computed<WeekDayHeader[]>(() => {
    const start = this.activeWeekStart();
    const days: WeekDayHeader[] = [];
    for (let i = 0; i < 7; i++) {
      const date = this.addDays(start, i);
      const day = date.getDay();
      days.push({
        iso: this.toIsoDate(date),
        dayLabel: DAY_NAMES_HE[day]!,
        dayShort: DAY_NAMES_SHORT_HE[day]!,
        gregorian: this.formatDate(date),
        hebrewDate: this.hebrew.toHebrew(date),
        isShabbat: day === 5 || day === 6
      });
    }
    return days;
  });

  protected readonly weeks = computed<WeekBlock[]>(() => {
    const window = this.currentWindow();
    const start = windowStart(window);
    const count = window.weeksBefore + window.weeksForward;
    const blocks: WeekBlock[] = [];
    for (let w = 0; w < count; w++) {
      const weekStart = this.addDays(start, w * 7);
      const weekEnd = this.addDays(weekStart, 6);
      blocks.push({
        startIso: this.toIsoDate(weekStart),
        weekStart,
        weekEnd,
        gregorianRange: `${this.formatDate(weekStart)} – ${this.formatDate(weekEnd)}`,
        hebrewRange: this.hebrew.toHebrewRange(weekStart, weekEnd),
        rows: this.buildRowsForWeek(weekStart)
      });
    }
    return blocks;
  });

  constructor() {
    // Keep ?date= in the URL so refresh / shared links restore the focused day.
    this.persistViewedDate(this.initialDateState.focusDate, { replaceUrl: true });

    effect(() => {
      const v = this.maintenanceSync.version();
      if (v === 0) {
        return;
      }
      untracked(() => {
        this.equipmentSlots.load({ force: true }).subscribe();
      });
    });

    effect(() => {
      const start = this.weekStart();
      const systemType = this.systemContext.currentSystemType();
      untracked(() => {
        void systemType;
        this.equipmentSlots.invalidate();
        this.weeksBefore.set(0);
        this.weeksCount.set(INITIAL_WEEKS_LOADED);
        this.activeWeekStart.set(start);
        const end = this.addDays(start, INITIAL_WEEKS_LOADED * 7 - 1);
        const scrollTo =
          this.pendingScrollDate ??
          (this.autoPositionActive ? this.autoPositionTarget : null) ??
          start;
        this.beginAutoPosition(scrollTo);
        this.pendingScrollDate = null;
        this.loadWeekData(this.toIsoDate(start), this.toIsoDate(end), { replace: true });
      });
    });

    this.cashDeposits.refresh();
    this.wireWaitlistCustomerAutocomplete();
    this.wireClientSearch();
    this.wireClientSearchRiskData();
    this.wireLocalOrderSync();
    this.wireScheduleHub();

    afterNextRender(() => {
      this.setupScrollObservers();
      this.setupStickyHeaderOffsets();
    });

    effect(() => {
      // Re-bind week markers whenever the continuous week list changes.
      this.weeks();
      untracked(() => queueMicrotask(() => this.setupWeekIntersectionObserver()));
    });

    this.destroyRef.onDestroy(() => {
      this.destroyed = true;
      this.weekIntersectionObserver?.disconnect();
      this.loadMoreObserver?.disconnect();
      this.loadPreviousObserver?.disconnect();
      this.headerResizeObserver?.disconnect();
    });
  }

  protected refreshDashboard(): void {
    const start = this.toIsoDate(this.rangeStart());
    const end = this.toIsoDate(this.rangeEnd());
    this.loadWeekData(start, end, { replace: true });
  }

  protected onBoardScroll(): void {
    const el = this.gridScroll()?.nativeElement;
    if (!el) {
      return;
    }
    const top = el.scrollTop;
    const vertical = top !== this.lastScrollTop;
    this.lastScrollTop = top;
    if (!vertical || this.suppressScrollHandling || this.prependScrollFixPending) {
      return;
    }
    if (this.autoPositionActive) {
      this.userInterruptedAutoPosition = true;
    }
  }

  protected onGregorianMonthModelChange(value: number): void {
    this.selectedGregorianMonth.set(value);
    this.applyGregorianSelection();
  }

  protected onHebrewMonthModelChange(value: number): void {
    this.selectedHebrewMonth.set(value);
    this.applyHebrewSelection();
  }

  protected onHebrewYearModelChange(value: number): void {
    this.selectedHebrewYear.set(value);
    const monthOptions = this.hebrewMonthOptions();
    const monthStillValid = monthOptions.some((m) => m.value === this.selectedHebrewMonth());
    if (!monthStillValid) {
      this.selectedHebrewMonth.set(monthOptions[monthOptions.length - 1].value);
    }
    this.applyHebrewSelection();
  }

  protected previousWeek(): void {
    this.navigateToDate(this.addDays(this.activeWeekStart(), -7));
  }

  protected nextWeek(): void {
    this.navigateToDate(this.addDays(this.activeWeekStart(), 7));
  }

  protected goToday(): void {
    this.navigateToDate(new Date());
  }

  protected exportAllOrdersBackupToExcel(): void {
    if (this.exportBackupInProgress()) {
      return;
    }
    this.exportBackupInProgress.set(true);
    forkJoin({
      orders: this.data.getOrdersExportAll(),
      waitlist: this.data.getWaitlistExportAll()
    })
      .pipe(finalize(() => this.exportBackupInProgress.set(false)))
      .subscribe({
        next: ({ orders, waitlist }) => {
          if (orders.length === 0 && waitlist.length === 0) {
            this.toast.show('אין הזמנות או רשומות המתנה לייצוא', 'info');
            return;
          }
          const sortedOrders = [...orders].sort((a, b) => {
            const byDate = this.primaryOrderDate(a).localeCompare(this.primaryOrderDate(b));
            return byDate !== 0 ? byDate : a.id - b.id;
          });
          const sortedWaitlist = [...waitlist].sort((a, b) => {
            const byDate = a.date.localeCompare(b.date);
            if (byDate !== 0) {
              return byDate;
            }
            const byCreated = a.createdAt.localeCompare(b.createdAt);
            return byCreated !== 0 ? byCreated : a.id - b.id;
          });
          const orderRows = sortedOrders.map((o) => this.orderToBackupExcelRow(o));
          const waitlistRows = sortedWaitlist.map((e) => this.waitlistToBackupExcelRow(e));
          const stamp = new Date().toLocaleDateString('sv-SE', { timeZone: 'Asia/Jerusalem' });
          void this.exportSvc
            .exportMultiSheetExcel(
              [
                { sheetName: 'הזמנות', rows: orderRows },
                { sheetName: 'רשימת המתנה', rows: waitlistRows }
              ],
              `גיבוי_מלא_${stamp}`
            )
            .then(() => this.toast.success('קובץ Excel הורד (הזמנות + רשימת המתנה)'));
        }
      });
  }

  private orderToBackupExcelRow(o: OrderDto): Record<string, unknown> {
    return {
      מזהה: o.id,
      'מפתח ציוד': o.equipmentDefinitionIds.join(', '),
      'תיאור ציוד': o.equipmentDefinitionIds.map((id) => this.equipmentSlots.displayLabel(id)).join(', '),
      תאריך: o.shifts.map((s) => s.orderDate).join(', '),
      משמרת: o.shifts.map((s) => this.timeSlotLabels[s.timeSlot]).join(', '),
      'שעת החזרה': this.returnTimeLabel(o),
      'שם לקוח': o.customerName ?? '',
      טלפון: o.phone,
      'טלפון 2': o.phone2 ?? '',
      כתובת: o.address ?? '',
      פיקדון: o.depositType != null ? DEPOSIT_TYPE_LABELS[o.depositType] : '',
      'שם על הפיקדון': o.depositOnName ?? '',
      'סכום תשלום': o.paymentAmount ?? '',
      שולם: o.isUnpaid ? 'לא (חוב)' : o.isPaid ? 'כן' : '',
      הערות: o.notes ?? '',
      'ציוד מושאל (פירוט)': this.formatLoanedEquipmentsForBackupExport(o),
      'נוצר בתאריך': o.createdAt
    };
  }

  private waitlistToBackupExcelRow(e: WaitlistEntryDto): Record<string, unknown> {
    const eqLabel = EQUIPMENT_TYPE_LABELS[e.equipmentType] ?? String(e.equipmentType);
    return {
      מזהה: e.id,
      'שם לקוח': e.customerName ?? '',
      טלפון: e.phone,
      'תאריך מבוקש': e.date,
      'סוג ציוד': eqLabel,
      הערות: e.notes ?? '',
      'נוסף בתאריך': e.createdAt
    };
  }

  private formatLoanedEquipmentsForBackupExport(o: OrderDto): string {
    const items = o.loanedEquipments ?? [];
    if (items.length === 0) {
      return '';
    }
    const parts: string[] = [];
    for (const le of items) {
      const label = le.isCustomItem
        ? (le.customItemName?.trim() || 'פריט נוסף')
        : LOANED_EQUIPMENT_LABELS[le.loanedEquipmentType!] ?? String(le.loanedEquipmentType);
      const noteTexts = (le.notes ?? [])
        .filter((n) => (n.content ?? '').trim().length > 0)
        .sort((a, b) => a.ordinal - b.ordinal)
        .map((n) => `#${n.ordinal + 1}: ${(n.content ?? '').trim()}`);
      const noteSuffix = noteTexts.length > 0 ? ` (${noteTexts.join('; ')})` : '';
      parts.push(`${label} ×${le.quantity}${noteSuffix}`);
    }
    return parts.join(' | ');
  }

  protected onGregorianYearChange(event: Event): void {
    const value = Number((event.target as HTMLInputElement).value);
    if (Number.isNaN(value)) {
      return;
    }
    this.selectedGregorianYear.set(value);
    this.applyGregorianSelection();
  }

  protected showGregorianDate(): void {
    this.applyGregorianSelection();
  }

  protected showHebrewDate(): void {
    this.applyHebrewSelection();
  }

  protected onEmptyCellClick(cell: GridCell): void {
    if (cell.orders.length > 0) {
      return;
    }

    if (cell.isMaintenance) {
      this.toast.error('הציוד בתיקון - לא ניתן להוסיף הזמנה חדשה');
      return;
    }

    if (cell.isBlocked) {
      this.toast.error(cell.blockedReason ? `התאריך חסום: ${cell.blockedReason}` : 'התאריך חסום להזמנות חדשות');
      return;
    }

    if (cell.disabled) {
      return;
    }

    const params: Record<string, string> = {
      date: this.toIsoDate(cell.date),
      slot: cell.timeSlot
    };
    if (cell.bookingSlot) {
      params['equipment'] = cell.bookingSlot;
    }
    this.router.navigate(['/orders', 'new'], { queryParams: params });
  }

  protected openOrder(orderId: number): void {
    this.closeOrderContextMenu();
    this.router.navigate(['/orders', orderId]);
  }

  protected onClientSearchInput(value: string): void {
    this.clientSearchTerm.set(value);
    this.clientSearchPanelOpen.set(value.trim().length >= CLIENT_SEARCH_MIN_LENGTH);
  }

  protected onClientSearchFocus(): void {
    if (this.clientSearchActive()) {
      this.clientSearchPanelOpen.set(true);
    }
  }

  protected onClientSearchKeydown(event: KeyboardEvent): void {
    if (event.key === 'Escape') {
      event.preventDefault();
      if (this.clientSearchPanelOpen()) {
        this.closeClientSearchPanel();
      } else {
        this.clearClientSearch();
      }
    }
  }

  protected closeClientSearchPanel(): void {
    this.clientSearchPanelOpen.set(false);
  }

  protected clearClientSearch(): void {
    this.clientSearchTerm.set('');
    this.clientSearchPanelOpen.set(false);
    this.clientSearchResponse.set(null);
  }

  protected isClientSearchMatch(orderId: number): boolean {
    return this.clientSearchMatchIds().has(orderId);
  }

  protected showClientSearchResultOnBoard(item: ClientSearchResultItem): void {
    if (!item.boardDate) {
      return;
    }
    this.closeClientSearchPanel();
    this.navigateToDate(item.boardDate);
  }

  private wireClientSearch(): void {
    const request = computed(() => ({
      query: this.clientSearchTerm().trim(),
      systemType: this.systemContext.currentSystemType()
    }));
    toObservable(request)
      .pipe(
        debounceTime(300),
        distinctUntilChanged((a, b) => a.query === b.query && a.systemType === b.systemType),
        switchMap(({ query }) => {
          if (query.length < CLIENT_SEARCH_MIN_LENGTH) {
            this.clientSearchLoading.set(false);
            return of(null);
          }
          this.clientSearchLoading.set(true);
          return this.data.searchOrdersByCustomer(query).pipe(
            map((orders) => ({ query, orders })),
            finalize(() => this.clientSearchLoading.set(false))
          );
        }),
        takeUntilDestroyed(this.destroyRef)
      )
      .subscribe((response) => this.clientSearchResponse.set(response));
  }

  private toClientSearchItem(
    order: OrderDto,
    todayIso: string,
    risk: ClientSearchRiskData | null
  ): ClientSearchResultItem {
    const first = this.orderFirstShift(order);
    const last = this.orderLastShift(order);
    const firstDate = first ? this.hebrew.parseIso(first.orderDate) : null;
    const lastDate = last ? this.hebrew.parseIso(last.orderDate) : null;

    let gregorianRange = '';
    if (firstDate && lastDate) {
      gregorianRange =
        this.toIsoDate(firstDate) === this.toIsoDate(lastDate)
          ? this.formatDate(firstDate)
          : `${this.formatDate(firstDate)} – ${this.formatDate(lastDate)}`;
    }

    const shiftCount = order.shifts?.length ?? 0;
    let shiftsLabel = '';
    if (shiftCount === 1 && first && firstDate) {
      shiftsLabel = `יום ${this.hebrew.dayOfWeekHebrew(firstDate)}, ${this.timeSlotLabels[first.timeSlot]}`;
    } else if (shiftCount > 1) {
      shiftsLabel = `${shiftCount} משמרות`;
    }

    const upcomingShiftIso = (order.shifts ?? [])
      .map((s) => s.orderDate)
      .filter((iso) => iso >= todayIso)
      .sort()[0];
    const boardIso = upcomingShiftIso ?? first?.orderDate ?? null;
    const boardDate =
      boardIso !== null && order.equipmentDefinitionIds.length > 0 ? this.hebrew.parseIso(boardIso) : null;

    const status = risk
      ? buildClientSearchStatusTooltips(
          risk.cancelled,
          risk.openDebts,
          risk.unreturned,
          order,
          risk.lostEquipment,
          risk.openCashDeposits
        )
      : buildClientSearchStatusTooltips(
          [],
          [],
          [],
          order,
          [],
          this.cashDeposits.openDeposits()
        );

    return {
      order,
      isPast: !last || last.orderDate < todayIso,
      gregorianRange,
      hebrewStart: firstDate ? this.hebrew.toHebrew(firstDate) : '',
      shiftsLabel,
      equipmentLabel: order.equipmentDefinitionIds
        .map((id) => this.equipmentSlots.displayLabel(id))
        .join(', '),
      returnTimeLabel: shiftCount > 0 ? this.finalReturnTimeLabel(order) : '',
      depositLabel: formatClientSearchDepositLabel(order),
      hasCashDeposit:
        order.depositType === DepositType.Cash &&
        order.cashDepositAmount != null &&
        Number(order.cashDepositAmount) > 0,
      depositReturned: order.depositReturned === true,
      isPaid: order.isPaid === true,
      boardDate,
      status
    };
  }

  protected readonly depositReturnedTogglingId = signal<number | null>(null);

  protected toggleClientSearchDepositReturned(item: ClientSearchResultItem, returned: boolean): void {
    const orderId = item.order.id;
    if (orderId <= 0 || this.depositReturnedTogglingId() != null) {
      return;
    }
    this.depositReturnedTogglingId.set(orderId);
    this.data.setDepositReturned({ orderId, returned }).subscribe((result) => {
      this.depositReturnedTogglingId.set(null);
      if (!result) {
        return;
      }
      this.clientSearchResponse.update((current) => {
        if (!current) {
          return current;
        }
        return {
          ...current,
          orders: current.orders.map((o) =>
            o.id === orderId ? { ...o, depositReturned: result.depositReturned } : o
          )
        };
      });
      this.ordersSync.notifyOrderUpdated({ ...item.order, depositReturned: result.depositReturned });
      this.toast.success(
        result.depositReturned ? 'הפיקדון סומן כהוחזר' : 'סימון החזרת הפיקדון בוטל'
      );
    });
  }

  private wireClientSearchRiskData(): void {
    toObservable(this.clientSearchActive)
      .pipe(
        distinctUntilChanged(),
        switchMap((active) => {
          if (!active) {
            this.clientSearchRiskData.set(null);
            return EMPTY;
          }
          return this.loadClientSearchRiskData$();
        }),
        takeUntilDestroyed(this.destroyRef)
      )
      .subscribe((data) => this.clientSearchRiskData.set(data));

    merge(
      this.ordersSync.debtChanged$,
      this.ordersSync.unreturnedChanged$,
      this.ordersSync.lostEquipmentChanged$,
      this.ordersSync.orderChanged$,
      this.ordersSync.loanChanged$
    )
      .pipe(
        debounceTime(300),
        switchMap(() => (this.clientSearchActive() ? this.loadClientSearchRiskData$() : EMPTY)),
        takeUntilDestroyed(this.destroyRef)
      )
      .subscribe((data) => this.clientSearchRiskData.set(data));
  }

  private loadClientSearchRiskData$() {
    return forkJoin({
      cancelled: this.data.getCancelledOrdersReport(),
      openDebts: this.data.getOpenDebtGroupsReport(),
      unreturned: this.data.getUnreturnedItems(),
      lostEquipment: this.data.getLostEquipment(),
      openCashDeposits: this.data.getCashDeposits('Open', { background: true })
    }).pipe(
      map(({ cancelled, openDebts, unreturned, lostEquipment, openCashDeposits }) => {
        this.cashDeposits.seedOpen(openCashDeposits);
        return {
          cancelled,
          openDebts,
          unreturned: unreturned.map((row) => this.inventoryStore.enrichUnreturnedItem(row)),
          lostEquipment,
          openCashDeposits
        };
      })
    );
  }

  /** Board-cell tooltip for an open cash deposit held for this customer (exact ledger amount). */
  protected openCashDepositTooltipForOrder(order: OrderDto): string | null {
    // Touch the store signal so OnPush re-renders when open deposits refresh.
    void this.cashDeposits.openDeposits();
    return this.cashDeposits.openAlertMessageForPhone(order.phone);
  }

  private refreshClientSearchRiskInBackground(): void {
    if (!this.clientSearchActive()) {
      return;
    }
    this.hubClientSearchRiskSub?.unsubscribe();
    this.hubClientSearchRiskSub = this.loadClientSearchRiskData$()
      .pipe(takeUntilDestroyed(this.destroyRef))
      .subscribe({
        next: (data) => this.clientSearchRiskData.set(data),
        error: () => undefined
      });
  }

  protected onOrderContextMenu(event: MouseEvent, order: OrderDto): void {
    event.preventDefault();
    event.stopPropagation();
    const pad = 8;
    const menuW = 220;
    const menuH = 44;
    const x = Math.min(event.clientX, window.innerWidth - menuW - pad);
    const y = Math.min(event.clientY, window.innerHeight - menuH - pad);
    this.orderContextMenu.set({
      orderId: order.id,
      customerName: order.customerName,
      phone: order.phone,
      urgentBoardNote: order.urgentBoardNote,
      x: Math.max(pad, x),
      y: Math.max(pad, y)
    });
  }

  protected closeOrderContextMenu(): void {
    this.orderContextMenu.set(null);
  }

  protected openUrgentBoardNoteDialog(): void {
    const menu = this.orderContextMenu();
    if (!menu) {
      return;
    }
    this.urgentNoteDraft.set((menu.urgentBoardNote ?? '').trim());
    this.urgentNoteDialog.set({
      orderId: menu.orderId,
      customerName: menu.customerName,
      phone: menu.phone
    });
    this.closeOrderContextMenu();
  }

  protected closeUrgentBoardNoteDialog(): void {
    if (this.urgentNoteSaving()) {
      return;
    }
    this.urgentNoteDialog.set(null);
    this.urgentNoteDraft.set('');
  }

  protected saveUrgentBoardNote(): void {
    const dialog = this.urgentNoteDialog();
    if (!dialog || this.urgentNoteSaving()) {
      return;
    }
    const note = this.urgentNoteDraft().trim();
    this.urgentNoteSaving.set(true);
    this.data
      .updateUrgentBoardNote(dialog.orderId, note.length > 0 ? note : null)
      .pipe(finalize(() => this.urgentNoteSaving.set(false)))
      .subscribe((updated) => {
        if (!updated) {
          return;
        }
        this.orders.update((list) =>
          list.map((o) => (o.id === updated.id ? { ...o, urgentBoardNote: updated.urgentBoardNote } : o))
        );
        this.urgentNoteDialog.set(null);
        this.urgentNoteDraft.set('');
        this.toast.success('ההערה הדחופה נשמרה');
      });
  }

  protected addAnotherOrder(cell: GridCell): void {
    if (!cell.bookingSlot) {
      return;
    }
    if (cell.isMaintenance) {
      this.toast.error('הציוד בתיקון - לא ניתן להוסיף הזמנה חדשה');
      return;
    }
    if (cell.isBlocked) {
      this.toast.error(cell.blockedReason ? `התאריך חסום: ${cell.blockedReason}` : 'התאריך חסום להזמנות חדשות');
      return;
    }

    this.router.navigate(['/orders', 'new'], {
      queryParams: {
        equipment: cell.bookingSlot,
        date: this.toIsoDate(cell.date),
        slot: cell.timeSlot,
        addAnother: '1'
      }
    });
  }

  protected cellTrackKey(cell: GridCell): string {
    return `${cell.columnId}-${cell.date.getTime()}-${cell.timeSlot}`;
  }

  /** Label for bookings / ARIA (Hebrew display for slot keys). */
  protected cellBookingLabel(cell: GridCell): string {
    return this.equipmentSlots.displayLabel(cell.bookingSlot);
  }

  protected segmentBookingLabel(segment: GridSlotSegment): string {
    if (segment.colspan <= 1) {
      return this.cellBookingLabel(segment.cell);
    }
    return `${this.cellBookingLabel(segment.cell)} ועוד ${segment.colspan - 1}`;
  }

  protected setHoveredOrder(orderId: number | null): void {
    this.hoveredOrderId.set(orderId);
  }

  protected isOrderHovered(orderId: number): boolean {
    return this.hoveredOrderId() === orderId;
  }

  protected orderBlockStyle(order: OrderDto): Record<string, string> {
    const color = customerOrderColors(customerColorKey(order));
    return {
      '--order-bg': color.bg,
      '--order-border': color.border
    };
  }

  protected hasOrderNotes(order: OrderDto): boolean {
    return (order.notes ?? '').trim().length > 0;
  }

  protected hasUrgentBoardNote(order: OrderDto): boolean {
    return (order.urgentBoardNote ?? '').trim().length > 0;
  }

  protected urgentBoardNoteText(order: OrderDto): string {
    return (order.urgentBoardNote ?? '').trim();
  }

  protected hasNameDuplicateOnSameDay(order: OrderDto, row: GridRow): boolean {
    return row.sameDayLastNameDuplicateOrderIds.has(order.id);
  }

  protected readonly sameDayNameDuplicateTooltip = SAME_DAY_NAME_DUPLICATE_TOOLTIP;

  protected orderNotesTooltip(order: OrderDto): string {
    return (order.notes ?? '').trim();
  }

  protected returnTimeLabel(order: OrderDto): string {
    return this.finalReturnTimeLabel(order);
  }

  protected returnTimeLabelForCell(order: OrderDto, cellDate: Date): string {
    const lastShift = this.orderLastShift(order);
    if (!lastShift) {
      return this.finalReturnTimeLabel(order);
    }

    const returnDate = this.hebrew.parseIso(lastShift.orderDate);
    if (!returnDate) {
      return this.finalReturnTimeLabel(order);
    }

    if (this.toIsoDate(cellDate) !== this.toIsoDate(returnDate)) {
      return `מחזיר ${this.dayReferencePrefix(returnDate)}`;
    }

    return this.finalReturnTimeLabel(order);
  }

  private finalReturnTimeLabel(order: OrderDto): string {
    switch (order.returnTimeType) {
      case ReturnTimeType.NextMorning:
        return 'עד 08:00';
      case ReturnTimeType.SpecificTime: {
        const custom = (order.customReturnTime ?? '').trim();
        return custom ? `עד ${custom}` : 'כל הבוקר';
      }
      case ReturnTimeType.LateNight:
      default:
        return 'עד הלילה';
    }
  }

  private dayReferencePrefix(date: Date): string {
    const dayName = this.hebrew.dayOfWeekHebrew(date);
    return dayName === 'ראשון' ? 'בראשון' : `ב${dayName}`;
  }

  private orderLastShift(order: OrderDto): OrderShiftDto | null {
    const shifts = this.sortedShifts(order);
    return shifts.length > 0 ? shifts[shifts.length - 1]! : null;
  }

  private orderFirstShift(order: OrderDto): OrderShiftDto | null {
    return this.sortedShifts(order)[0] ?? null;
  }

  private sortedShifts(order: OrderDto): OrderShiftDto[] {
    return [...(order.shifts ?? [])].sort(
      (a, b) =>
        a.orderDate.localeCompare(b.orderDate) || this.shiftOrder(a.timeSlot) - this.shiftOrder(b.timeSlot)
    );
  }

  protected isVerticalContinuation(segment: GridSlotSegment): boolean {
    return segment.verticalPosition === 'middle' || segment.verticalPosition === 'bottom';
  }

  protected dayFirstColumnRowSpan(row: GridRow): number {
    let n = 1;
    if (row.morning) {
      n++;
    }
    if (row.evening) {
      n++;
    }
    return n;
  }

  protected waitlistBadgeTitle(entry: WaitlistEntryDto): string {
    const parts = [this.waitlistEquipmentLabel(entry)];
    if (entry.notes?.trim()) {
      parts.push(entry.notes.trim());
    }
    return parts.join(' — ');
  }

  protected waitlistEquipmentLabel(entry: WaitlistEntryDto): string {
    return this.equipmentLabels[entry.equipmentType] ?? String(entry.equipmentType);
  }

  protected openAddWaitlistModal(date: Date): void {
    this.waitlistModalContext.set({ date });
    this.closeWaitlistCustomerSuggestions();
    const applyDefaults = (): void => {
      const defaultSlot = this.equipmentSlots.firstAvailableSpeakerSlotId();
      this.waitlistModalForm.reset({
        bookingSlot: defaultSlot,
        customerName: '',
        phone: '',
        address: '',
        notes: ''
      });
    };
    if (this.waitlistSpeakerOptions().length === 0) {
      this.equipmentSlots.load({ force: true }).subscribe({
        next: () => applyDefaults(),
        error: () => applyDefaults()
      });
      return;
    }
    applyDefaults();
  }

  protected openEditWaitlistModal(entry: WaitlistEntryDto, date: Date, event: Event): void {
    event.stopPropagation();
    this.waitlistModalContext.set({ date, entry });
    this.closeWaitlistCustomerSuggestions();
    const applyValues = (): void => {
      const slot =
        this.waitlistSpeakerOptions().find((o) => bookingSlotToBaseEquipment(o.id) === entry.equipmentType)?.id ??
        defaultBookingSlotForEquipmentType(entry.equipmentType);
      this.waitlistModalForm.reset(
        {
          bookingSlot: slot,
          customerName: entry.customerName ?? '',
          phone: entry.phone,
          address: '',
          notes: entry.notes ?? ''
        },
        { emitEvent: false }
      );
      this.prefillWaitlistAddress(entry);
    };
    if (this.waitlistSpeakerOptions().length === 0) {
      this.equipmentSlots.load({ force: true }).subscribe({
        next: () => applyValues(),
        error: () => applyValues()
      });
      return;
    }
    applyValues();
  }

  /** Address lives on the customer profile, not the waitlist row — look it up by phone. */
  private prefillWaitlistAddress(entry: WaitlistEntryDto): void {
    const phone = WeeklyGridComponent.digitsOnly(entry.phone);
    if (!phone) {
      return;
    }
    this.customers.searchSuggest(phone).subscribe({
      next: (list) => {
        if (this.waitlistModalContext()?.entry?.id !== entry.id) {
          return;
        }
        const address = list.find((c) => WeeklyGridComponent.digitsOnly(c.phone1) === phone)?.address?.trim();
        const addressCtrl = this.waitlistModalForm.controls.address;
        if (address && !String(addressCtrl.value ?? '').trim()) {
          addressCtrl.setValue(address, { emitEvent: false });
        }
      }
    });
  }

  protected closeWaitlistModal(): void {
    this.closeWaitlistCustomerSuggestions();
    this.waitlistModalContext.set(null);
  }

  protected waitlistCustomerSuggestLabel(c: CustomerSuggestDto): string {
    const name = (c.fullName ?? '').trim() || 'ללא שם';
    return `${name} - ${c.phone1}`;
  }

  protected onWaitlistCustomerSuggestFocus(field: 'name' | 'phone'): void {
    this.customerSuggestField.set(field);
    if (this.customerSuggestions().length > 0) {
      this.customerSuggestOpen.set(true);
    }
  }

  protected onWaitlistCustomerSuggestBlur(): void {
    setTimeout(() => this.closeWaitlistCustomerSuggestions(), 150);
  }

  protected onWaitlistCustomerSuggestKeydown(event: KeyboardEvent, field: 'name' | 'phone'): void {
    if (!this.customerSuggestOpen() || this.customerSuggestField() !== field) {
      if (event.key === 'ArrowDown' && this.customerSuggestions().length > 0) {
        this.customerSuggestField.set(field);
        this.customerSuggestOpen.set(true);
        this.customerSuggestIndex.set(0);
        event.preventDefault();
      }
      return;
    }

    const list = this.customerSuggestions();
    if (list.length === 0) {
      return;
    }

    if (event.key === 'ArrowDown') {
      event.preventDefault();
      this.customerSuggestIndex.update((i) => (i + 1) % list.length);
      return;
    }
    if (event.key === 'ArrowUp') {
      event.preventDefault();
      this.customerSuggestIndex.update((i) => (i <= 0 ? list.length - 1 : i - 1));
      return;
    }
    if (event.key === 'Enter') {
      const idx = this.customerSuggestIndex();
      const pick = idx >= 0 ? list[idx] : null;
      if (pick) {
        event.preventDefault();
        this.selectWaitlistCustomerSuggestion(pick);
      }
      return;
    }
    if (event.key === 'Escape') {
      event.preventDefault();
      this.closeWaitlistCustomerSuggestions();
    }
  }

  protected selectWaitlistCustomerSuggestion(c: CustomerSuggestDto, event?: Event): void {
    event?.preventDefault();
    this.waitlistModalForm.patchValue(
      {
        customerName: c.fullName ?? '',
        phone: c.phone1 ?? '',
        address: c.address ?? ''
      },
      { emitEvent: false }
    );
    this.closeWaitlistCustomerSuggestions();
    this.toast.show('פרטי הלקוח מולאו מהרשימה', 'info');
  }

  protected closeWaitlistCustomerSuggestions(): void {
    this.customerSuggestOpen.set(false);
    this.customerSuggestIndex.set(-1);
    this.customerSuggestions.set([]);
    this.customerSuggestField.set(null);
  }

  private wireWaitlistCustomerAutocomplete(): void {
    const name$ = this.waitlistModalForm.controls.customerName.valueChanges.pipe(
      map((v) => ({ field: 'name' as const, q: String(v ?? '').trim() }))
    );
    const phone$ = this.waitlistModalForm.controls.phone.valueChanges.pipe(
      map((v) => ({ field: 'phone' as const, q: String(v ?? '').trim() }))
    );

    merge(name$, phone$)
      .pipe(
        debounceTime(300),
        switchMap(({ field, q }) => {
          if (q.length < 2 || !this.waitlistModalContext()) {
            this.closeWaitlistCustomerSuggestions();
            return EMPTY;
          }
          return this.customers.searchSuggest(q).pipe(
            map((list) => ({
              field,
              q,
              list: list.slice(0, WeeklyGridComponent.CUSTOMER_SUGGEST_LIMIT)
            }))
          );
        }),
        takeUntilDestroyed(this.destroyRef)
      )
      .subscribe(({ field, q, list }) => {
        if (!this.waitlistModalContext()) {
          return;
        }
        const current =
          field === 'name'
            ? String(this.waitlistModalForm.controls.customerName.value ?? '').trim()
            : String(this.waitlistModalForm.controls.phone.value ?? '').trim();
        if (current !== q) {
          return;
        }
        if (list.length === 0) {
          this.closeWaitlistCustomerSuggestions();
          return;
        }
        this.customerSuggestField.set(field);
        this.customerSuggestions.set(list);
        this.customerSuggestIndex.set(0);
        this.customerSuggestOpen.set(true);
      });
  }

  protected submitWaitlistModal(): void {
    const ctx = this.waitlistModalContext();
    if (!ctx) {
      return;
    }
    if (this.waitlistModalForm.invalid) {
      this.waitlistModalForm.markAllAsTouched();
      this.toast.error('אנא מלאו את השדות הנדרשים');
      return;
    }

    const v = this.waitlistModalForm.getRawValue();
    const equipmentType = bookingSlotToBaseEquipment(v.bookingSlot);
    if (equipmentType === null) {
      this.toast.error('סוג הציוד שנבחר אינו תקין');
      return;
    }

    const phone = WeeklyGridComponent.digitsOnly((v.phone ?? '').trim());
    const customerName = ((v.customerName as string) || '').trim() || null;
    const address = ((v.address as string) || '').trim() || null;

    const payload = {
      customerName,
      phone,
      equipmentType,
      date: ctx.entry?.date ?? this.toIsoDate(ctx.date),
      notes: ((v.notes as string) || '').trim() || null,
      address
    };
    const request$ = ctx.entry
      ? this.data.updateWaitlistEntry(ctx.entry.id, payload)
      : this.data.createWaitlistEntry(payload);

    this.waitlistSaving.set(true);
    request$
      .pipe(finalize(() => this.waitlistSaving.set(false)))
      .subscribe({
        next: (saved) => {
          if (saved === null) {
            return;
          }
          this.customers.upsertFromPayload({
            phone1: phone,
            fullName: customerName,
            address
          });
          this.toast.success(ctx.entry ? 'רשומת ההמתנה עודכנה' : 'נוסף לרשימת ההמתנה');
          this.closeWaitlistModal();
          this.reloadCurrentWeek();
        }
      });
  }

  protected deleteWaitlistEntry(entry: WaitlistEntryDto, event: Event): void {
    event.stopPropagation();
    if (!confirm(`להסיר את ${entry.phone} מהרשימה?`)) {
      return;
    }
    this.data.deleteWaitlistEntry(entry.id).subscribe({
      next: (ok) => {
        if (!ok) {
          return;
        }
        this.toast.success('הוסר מרשימת ההמתנה');
        this.reloadCurrentWeek();
      }
    });
  }

  protected convertWaitlistEntry(entry: WaitlistEntryDto): void {
    this.router.navigate(['/orders', 'new'], {
      queryParams: {
        equipment: defaultBookingSlotForEquipmentType(entry.equipmentType),
        date: entry.date,
        slot: TimeSlot.Morning,
        phone: entry.phone,
        customerName: entry.customerName?.trim() ? entry.customerName : undefined,
        notes: entry.notes?.trim() ? entry.notes : undefined
      }
    });
  }

  protected blockedCellLabel(cell: GridCell): string {
    return blockedDateCellLabel({
      id: 0,
      startDate: '',
      endDate: '',
      reason: cell.blockedReason,
      createdAt: '',
      updatedAt: ''
    });
  }

  protected isColumnMaintenance(col: WeeklyGridColumnDef): boolean {
    return col.isUnderMaintenance;
  }

  private blockForIso(iso: string): BlockedDateDto | null {
    return findBlockedDateForIso(iso, this.blockedDates());
  }

  private reloadCurrentWeek(): void {
    this.loadWeekData(this.toIsoDate(this.rangeStart()), this.toIsoDate(this.rangeEnd()), {
      replace: true
    });
  }

  /**
   * Same-tab order create/update (form save / auto-save): patch the board immediately
   * so returning from the form does not require a manual browser refresh.
   */
  private wireLocalOrderSync(): void {
    this.ordersSync.orderChanged$
      .pipe(takeUntilDestroyed(this.destroyRef))
      .subscribe((order) => {
        this.mergeOrderIntoBoard(order);
        // If a week GET is in flight, keep the pending patch so the replace
        // result can re-apply it and not wipe a save that landed mid-fetch.
        if (!this.weekLoadInFlightKey && !this.rangeExtensionInFlight()) {
          this.ordersSync.clearPendingBoardOrder(order.id);
        }
        this.refreshClientSearchInBackground();
        this.refreshClientSearchRiskInBackground();
      });
  }

  /** Apply saves that finished while the board was unmounted or a week fetch was in flight. */
  private applyPendingBoardOrders(): void {
    for (const order of this.ordersSync.takePendingBoardOrders()) {
      this.mergeOrderIntoBoard(order);
    }
  }

  private mergeOrderIntoBoard(order: OrderDto): void {
    const relevant = this.orderRelevantToLoadedBoard(order);
    this.orders.update((list) => {
      const index = list.findIndex((o) => o.id === order.id);
      if (index >= 0) {
        if (!relevant) {
          return list.filter((o) => o.id !== order.id);
        }
        const next = [...list];
        next[index] = order;
        return next;
      }
      return relevant ? [...list, order] : list;
    });
  }

  private orderRelevantToLoadedBoard(order: OrderDto): boolean {
    if (order.isCancelled) {
      return false;
    }
    const currentSystem = this.systemContext.currentSystemType();
    if (order.systemType != null && order.systemType !== currentSystem) {
      return false;
    }
    const start = this.toIsoDate(this.rangeStart());
    const end = this.toIsoDate(this.rangeEnd());
    return (order.shifts ?? []).some((s) => s.orderDate >= start && s.orderDate <= end);
  }

  /** Another client changed orders / waitlist / blocked dates: refetch what is on screen. */
  private wireScheduleHub(): void {
    this.scheduleHub.signals$
      .pipe(
        debounceTime(WeeklyGridComponent.SCHEDULE_HUB_DEBOUNCE_MS),
        takeUntilDestroyed(this.destroyRef)
      )
      .subscribe(() => {
        this.refreshLoadedRangeInBackground();
        this.refreshClientSearchInBackground();
        this.refreshClientSearchRiskInBackground();
      });
  }

  private loadedRangeKey(): string {
    return `${this.toIsoDate(this.rangeStart())}|${this.toIsoDate(this.rangeEnd())}|${this.weeksBefore()}|${this.weeksCount()}|${this.systemContext.currentSystemType()}`;
  }

  private rangeExtensionInFlight(): boolean {
    return this.loadingMoreWeeks() || this.loadingPreviousWeeks();
  }

  private currentWindow(): WeekWindow {
    return {
      anchorWeekStart: this.weekStart(),
      weeksBefore: this.weeksBefore(),
      weeksForward: this.weeksCount()
    };
  }

  /**
   * Silent refetch of every loaded week (no global overlay, no toast). On failure the
   * current board stays as-is; the next hub signal or reconnect resync retries.
   */
  private refreshLoadedRangeInBackground(): void {
    if (this.weekLoadInFlightKey || this.rangeExtensionInFlight()) {
      this.hubRefreshQueued = true;
      return;
    }
    this.hubRefreshQueued = false;

    const rangeKey = this.loadedRangeKey();
    const start = this.toIsoDate(this.rangeStart());
    const end = this.toIsoDate(this.rangeEnd());

    this.hubRefreshSub?.unsubscribe();
    this.hubRefreshSub = forkJoin({
      orders: this.data.getWeeklyOrders(start, end, { background: true }),
      waitlist: this.data.getWeeklyWaitlist(start, end, { background: true }),
      blockedDates: this.data.getBlockedDates(start, end, { background: true })
    })
      .pipe(takeUntilDestroyed(this.destroyRef))
      .subscribe({
        next: ({ orders, waitlist, blockedDates }) => {
          if (rangeKey !== this.loadedRangeKey() || this.weekLoadInFlightKey || this.rangeExtensionInFlight()) {
            // The board scrolled / appended while fetching, so this snapshot no longer covers it.
            this.hubRefreshQueued = true;
            this.flushQueuedHubRefresh();
            return;
          }
          this.orders.set(orders);
          this.waitlistEntries.set(waitlist);
          this.blockedDates.set(blockedDates);
        },
        error: () => undefined
      });
  }

  private flushQueuedHubRefresh(): void {
    if (this.destroyed) {
      return;
    }
    if (this.hubRefreshQueued && !this.weekLoadInFlightKey && !this.rangeExtensionInFlight()) {
      this.refreshLoadedRangeInBackground();
    }
  }

  private refreshClientSearchInBackground(): void {
    const query = this.clientSearchTerm().trim();
    if (query.length < CLIENT_SEARCH_MIN_LENGTH) {
      return;
    }
    this.hubClientSearchSub?.unsubscribe();
    this.hubClientSearchSub = this.data
      .searchOrdersByCustomer(query, { background: true })
      .pipe(takeUntilDestroyed(this.destroyRef))
      .subscribe({
        next: (orders) => {
          if (this.clientSearchTerm().trim() === query) {
            this.clientSearchResponse.set({ query, orders });
          }
        },
        error: () => undefined
      });
  }

  private loadWeekData(
    start: string,
    end: string,
    options: { replace: boolean }
  ): void {
    const key = `${start}|${end}|${options.replace ? 'r' : 'm'}|${this.systemContext.currentSystemType()}`;

    this.weekLoadSub?.unsubscribe();
    this.weekLoadInFlightKey = key;
    if (options.replace) {
      // A full replace load is at least as fresh as any pending background refresh.
      this.hubRefreshSub?.unsubscribe();
      this.hubRefreshQueued = false;
      this.cancelRangeExtension();
    }
    this.equipmentSlots.load({ force: true }).subscribe();

    this.dashboardRefreshing.set(true);
    this.weekLoadSub = forkJoin({
      orders: this.data.getWeeklyOrders(start, end),
      waitlist: this.data.getWeeklyWaitlist(start, end),
      blockedDates: this.data.getBlockedDates(start, end)
    })
      .pipe(
        finalize(() => this.dashboardRefreshing.set(false)),
        takeUntilDestroyed(this.destroyRef)
      )
      .subscribe({
        next: ({ orders, waitlist, blockedDates }) => {
          if (this.weekLoadInFlightKey !== key) {
            return;
          }
          this.weekLoadInFlightKey = '';
          if (options.replace) {
            this.orders.set(orders);
            this.waitlistEntries.set(waitlist);
            this.blockedDates.set(blockedDates);
          } else {
            this.orders.update((prev) => this.mergeById(prev, orders));
            this.waitlistEntries.update((prev) => this.mergeById(prev, waitlist));
            this.blockedDates.update((prev) => this.mergeBlockedDates(prev, blockedDates));
          }
          // Re-apply same-tab saves that may have landed while this GET was in flight.
          this.applyPendingBoardOrders();
          this.flushQueuedHubRefresh();
          if (options.replace) {
            this.onWeekLoadSettled();
          }
        },
        error: () => {
          if (this.weekLoadInFlightKey === key) {
            this.weekLoadInFlightKey = '';
            this.flushQueuedHubRefresh();
            if (options.replace) {
              this.onWeekLoadSettled();
            }
          }
        }
      });
  }

  private cancelRangeExtension(): void {
    this.prependLoadSub?.unsubscribe();
    this.appendLoadSub?.unsubscribe();
    this.prependLoadSub = null;
    this.appendLoadSub = null;
    this.loadingPreviousWeeks.set(false);
    this.loadingMoreWeeks.set(false);
    this.pastExtensionKey = '';
    this.futureExtensionKey = '';
    this.prependScrollFixPending = false;
  }

  private extendLoadedRange(direction: 'past' | 'future'): void {
    if (this.destroyed || this.initialPositionPending || this.weekLoadInFlightKey) {
      return;
    }
    if (direction === 'past' ? this.loadingPreviousWeeks() : this.loadingMoreWeeks()) {
      return;
    }

    const window = this.currentWindow();
    const anchorIso = this.toIsoDate(window.anchorWeekStart);
    const weeksBefore = window.weeksBefore;
    const weeksForward = window.weeksForward;
    const weekStart = direction === 'past' ? previousWeekStart(window) : nextWeekStart(window);
    const weekEnd = this.addDays(weekStart, 6);
    const start = this.toIsoDate(weekStart);
    const end = this.toIsoDate(weekEnd);
    const requestKey = start;
    const activeKey = direction === 'past' ? this.pastExtensionKey : this.futureExtensionKey;
    if (activeKey === requestKey) {
      return;
    }

    const previousSub = direction === 'past' ? this.prependLoadSub : this.appendLoadSub;
    if (direction === 'past') {
      this.pastExtensionKey = requestKey;
      this.loadingPreviousWeeks.set(true);
    } else {
      this.futureExtensionKey = requestKey;
      this.loadingMoreWeeks.set(true);
    }
    previousSub?.unsubscribe();

    const generation = this.positionGeneration;
    const sub = forkJoin({
      orders: this.data.getWeeklyOrders(start, end),
      waitlist: this.data.getWeeklyWaitlist(start, end),
      blockedDates: this.data.getBlockedDates(start, end)
    })
      .pipe(
        finalize(() => {
          if (direction === 'past') {
            if (this.pastExtensionKey === requestKey) {
              this.pastExtensionKey = '';
              this.loadingPreviousWeeks.set(false);
            }
          } else if (this.futureExtensionKey === requestKey) {
            this.futureExtensionKey = '';
            this.loadingMoreWeeks.set(false);
          }
          this.flushQueuedHubRefresh();
        }),
        takeUntilDestroyed(this.destroyRef)
      )
      .subscribe({
        next: ({ orders, waitlist, blockedDates }) => {
          if (this.toIsoDate(this.weekStart()) !== anchorIso) {
            return;
          }
          if (direction === 'past' && this.weeksBefore() !== weeksBefore) {
            return;
          }
          if (direction === 'future' && this.weeksCount() !== weeksForward) {
            return;
          }
          const el = this.gridScroll()?.nativeElement ?? null;
          const prevHeight = el?.scrollHeight ?? 0;
          const prevTop = el?.scrollTop ?? 0;
          const marker = el?.querySelector<HTMLElement>('[data-week-start]') ?? null;
          const markerIso = marker?.getAttribute('data-week-start') ?? '';
          const markerTop = marker?.getBoundingClientRect().top ?? 0;
          this.orders.update((prev) => this.mergeById(prev, orders));
          this.waitlistEntries.update((prev) => this.mergeById(prev, waitlist));
          this.blockedDates.update((prev) => this.mergeBlockedDates(prev, blockedDates));
          if (direction === 'past') {
            this.prependScrollFixPending = true;
            this.weeksBefore.update((count) => count + 1);
            if (el) {
              this.preserveScrollAfterPrepend(el, prevHeight, prevTop, markerIso, markerTop, generation);
            } else {
              this.prependScrollFixPending = false;
            }
          } else {
            this.weeksCount.update((count) => count + 1);
          }
          this.applyPendingBoardOrders();
        }
      });

    if (direction === 'past') {
      this.prependLoadSub = sub;
    } else {
      this.appendLoadSub = sub;
    }
  }

  private mergeById<T extends { id: number }>(prev: T[], incoming: T[]): T[] {
    if (incoming.length === 0) {
      return prev;
    }
    const map = new Map<number, T>();
    for (const item of prev) {
      map.set(item.id, item);
    }
    for (const item of incoming) {
      map.set(item.id, item);
    }
    return [...map.values()];
  }

  private mergeBlockedDates(prev: BlockedDateDto[], incoming: BlockedDateDto[]): BlockedDateDto[] {
    if (incoming.length === 0) {
      return prev;
    }
    const map = new Map<number, BlockedDateDto>();
    for (const item of prev) {
      map.set(item.id, item);
    }
    for (const item of incoming) {
      map.set(item.id, item);
    }
    return [...map.values()];
  }

  private navigateToDate(date: Date): void {
    const focus = this.startOfDay(date);
    const weekStart = this.startOfWeek(focus);
    this.syncFiltersFromDate(focus);
    this.persistViewedDate(focus);
    this.pendingScrollDate = focus;
    this.activeWeekStart.set(weekStart);
    if (this.toIsoDate(weekStart) === this.toIsoDate(this.weekStart())) {
      this.beginAutoPosition(focus);
      this.pendingScrollDate = null;
      return;
    }
    this.weekStart.set(weekStart);
  }

  /** Persist viewed date in shared state and `?date=` so leaving the board does not reset to today. */
  private persistViewedDate(date: Date, options?: { replaceUrl?: boolean }): void {
    const iso = this.toIsoDate(date);
    this.calendarView.setSelectedDate(iso);
    const current = this.route.snapshot.queryParamMap.get('date');
    if (current === iso) {
      return;
    }
    this.syncingUrlFromScroll = true;
    void this.router
      .navigate([], {
        relativeTo: this.route,
        queryParams: { date: iso },
        queryParamsHandling: 'merge',
        replaceUrl: options?.replaceUrl ?? true
      })
      .finally(() => {
        this.syncingUrlFromScroll = false;
      });
  }

  private setActiveWeekFromScroll(weekStartIso: string): void {
    if (this.syncingUrlFromScroll || this.prependScrollFixPending || this.suppressScrollHandling) {
      return;
    }
    const parsed = this.hebrew.parseIso(weekStartIso);
    if (!parsed) {
      return;
    }
    const weekStart = this.startOfWeek(parsed);
    const currentIso = this.toIsoDate(this.activeWeekStart());
    const nextIso = this.toIsoDate(weekStart);
    if (currentIso === nextIso) {
      return;
    }
    this.activeWeekStart.set(weekStart);
    this.syncFiltersFromDate(weekStart);
    this.persistViewedDate(weekStart, { replaceUrl: true });
  }

  private setupScrollObservers(): void {
    this.setupWeekIntersectionObserver();
    this.setupLoadPreviousObserver();
    this.setupLoadMoreObserver();
  }

  private setupWeekIntersectionObserver(): void {
    const root = this.gridScroll()?.nativeElement;
    if (!root) {
      return;
    }

    this.weekIntersectionObserver?.disconnect();
    const markers = this.weekMarkers();
    if (markers.length === 0) {
      return;
    }

    // Prefer the week whose marker sits just under the sticky headers.
    this.weekIntersectionObserver = new IntersectionObserver(
      (entries) => {
        const visible = entries
          .filter((e) => e.isIntersecting)
          .sort((a, b) => a.boundingClientRect.top - b.boundingClientRect.top);
        const top = visible[0];
        const weekStart = top?.target.getAttribute('data-week-start');
        if (weekStart) {
          this.setActiveWeekFromScroll(weekStart);
        }
      },
      {
        root,
        // Offset for sticky equipment + day headers so the "active" week is the one under them.
        rootMargin: '-120px 0px -55% 0px',
        threshold: [0, 0.1, 0.25, 0.5, 1]
      }
    );

    for (const marker of markers) {
      this.weekIntersectionObserver.observe(marker.nativeElement);
    }
  }

  private setupLoadMoreObserver(): void {
    const root = this.gridScroll()?.nativeElement;
    const sentinel = this.loadMoreSentinel()?.nativeElement;
    if (!root || !sentinel) {
      return;
    }

    this.loadMoreObserver?.disconnect();
    this.loadMoreObserver = new IntersectionObserver(
      (entries) => {
        if (entries.some((e) => e.isIntersecting)) {
          this.extendLoadedRange('future');
        }
      },
      {
        root,
        rootMargin: '240px 0px',
        threshold: 0
      }
    );
    this.loadMoreObserver.observe(sentinel);
  }

  private setupLoadPreviousObserver(): void {
    const root = this.gridScroll()?.nativeElement;
    const sentinel = this.loadPreviousSentinel()?.nativeElement;
    if (!root || !sentinel) {
      return;
    }

    this.loadPreviousObserver?.disconnect();
    this.loadPreviousObserver = new IntersectionObserver(
      (entries) => {
        if (entries.some((e) => e.isIntersecting)) {
          this.extendLoadedRange('past');
        }
      },
      {
        root,
        rootMargin: '240px 0px 0px 0px',
        threshold: 0
      }
    );
    this.loadPreviousObserver.observe(sentinel);
  }

  private setupStickyHeaderOffsets(): void {
    const scrollEl = this.gridScroll()?.nativeElement;
    const equipRow = this.equipmentHeaderRow()?.nativeElement;
    const daysRow = this.daysHeaderRow()?.nativeElement;
    if (!scrollEl || !equipRow || !daysRow) {
      return;
    }

    const apply = (): void => {
      const equipH = Math.ceil(equipRow.getBoundingClientRect().height);
      scrollEl.style.setProperty('--wg-equip-header-h', `${equipH}px`);
      const daysH = Math.ceil(daysRow.getBoundingClientRect().height);
      scrollEl.style.setProperty('--wg-days-header-h', `${daysH}px`);
    };

    apply();
    this.headerResizeObserver?.disconnect();
    this.headerResizeObserver = new ResizeObserver(() => apply());
    this.headerResizeObserver.observe(equipRow);
    this.headerResizeObserver.observe(daysRow);
  }

  private rearmEdgeObservers(): void {
    this.setupLoadPreviousObserver();
    this.setupLoadMoreObserver();
  }

  private runAfterDomUpdate(fn: () => void): void {
    runInInjectionContext(this.injector, () => {
      afterNextRender(fn);
    });
  }

  /**
   * Pin `date` to the top of the visible board (under the sticky headers).
   * Repeats for a few frames so layout can settle, then waits for the week
   * request when one is in flight. A user scroll cancels further correction.
   */
  private beginAutoPosition(date: Date): number {
    const generation = ++this.positionGeneration;
    const target = this.startOfDay(date);
    this.autoPositionTarget = target;
    this.autoPositionActive = true;
    this.awaitingLoadAlign = true;
    this.userInterruptedAutoPosition = false;
    this.initialPositionPending = true;
    this.pumpAutoPosition(generation, target, 0);
    return generation;
  }

  private pumpAutoPosition(generation: number, date: Date, attempt: number): void {
    this.runAfterDomUpdate(() => {
      if (generation !== this.positionGeneration || !this.autoPositionActive) {
        return;
      }
      if (this.userInterruptedAutoPosition) {
        this.finishAutoPosition(generation);
        return;
      }
      this.tryAlignToDate(date);
      if (attempt >= 3) {
        if (this.awaitingLoadAlign && this.weekLoadInFlightKey) {
          return;
        }
        this.finishAutoPosition(generation);
        return;
      }
      this.pumpAutoPosition(generation, date, attempt + 1);
    });
  }

  /** After a replace load, correct the pinned day once row heights include orders. */
  private onWeekLoadSettled(): void {
    if (!this.awaitingLoadAlign && !this.autoPositionActive) {
      return;
    }
    const target = this.autoPositionTarget;
    const generation = this.positionGeneration;
    if (this.awaitingLoadAlign && target && !this.userInterruptedAutoPosition) {
      this.completeAutoPositionAfterLoad(target, generation);
      return;
    }
    this.finishAutoPosition(generation);
  }

  private completeAutoPositionAfterLoad(scrollTo: Date, generation: number): void {
    this.runAfterDomUpdate(() => {
      if (generation !== this.positionGeneration) {
        return;
      }
      if (!this.userInterruptedAutoPosition) {
        this.tryAlignToDate(scrollTo);
      }
      this.runAfterDomUpdate(() => {
        if (generation !== this.positionGeneration) {
          return;
        }
        if (!this.userInterruptedAutoPosition) {
          this.tryAlignToDate(scrollTo);
        }
        this.finishAutoPosition(generation);
      });
    });
  }

  private finishAutoPosition(generation: number): void {
    if (generation !== this.positionGeneration) {
      return;
    }
    if (!this.autoPositionActive && !this.initialPositionPending) {
      return;
    }
    this.autoPositionActive = false;
    this.awaitingLoadAlign = false;
    this.initialPositionPending = false;
    this.runAfterDomUpdate(() => {
      if (generation !== this.positionGeneration) {
        return;
      }
      this.rearmEdgeObservers();
    });
  }

  private tryAlignToDate(date: Date): boolean {
    const root = this.gridScroll()?.nativeElement;
    if (!root) {
      return false;
    }
    const iso = this.toIsoDate(this.startOfDay(date));
    const row = root.querySelector<HTMLElement>(`[data-board-date="${iso}"]`);
    if (!row) {
      return false;
    }
    this.setupStickyHeaderOffsets();
    const sticky = this.stickyHeaderOffset(root);
    const delta = row.getBoundingClientRect().top - root.getBoundingClientRect().top - sticky;
    this.lastScrollTop = root.scrollTop;
    if (Math.abs(delta) < 1) {
      return true;
    }
    this.suppressScrollHandling = true;
    root.scrollTop += delta;
    this.lastScrollTop = root.scrollTop;
    this.runAfterDomUpdate(() => {
      this.suppressScrollHandling = false;
    });
    return true;
  }

  private stickyHeaderOffset(root: HTMLElement): number {
    const thead = root.querySelector('thead');
    if (!thead) {
      return 0;
    }
    return Math.ceil(thead.getBoundingClientRect().height);
  }

  private preserveScrollAfterPrepend(
    el: HTMLElement,
    prevHeight: number,
    prevTop: number,
    markerIso: string,
    markerTop: number,
    generation: number,
    attempt = 0
  ): void {
    this.runAfterDomUpdate(() => {
      if (generation !== this.positionGeneration) {
        this.prependScrollFixPending = false;
        return;
      }
      const marker = markerIso
        ? el.querySelector<HTMLElement>(`[data-week-start="${markerIso}"]`)
        : null;
      const markerDelta = marker ? marker.getBoundingClientRect().top - markerTop : 0;
      const heightDelta = el.scrollHeight - prevHeight;
      if (markerDelta <= 0 && heightDelta <= 0 && attempt < 2) {
        this.preserveScrollAfterPrepend(el, prevHeight, prevTop, markerIso, markerTop, generation, attempt + 1);
        return;
      }
      this.suppressScrollHandling = true;
      if (marker && markerDelta > 0) {
        el.scrollTop += markerDelta;
      } else {
        el.scrollTop = scrollTopAfterPrepend(prevTop, prevHeight, el.scrollHeight);
      }
      this.lastScrollTop = el.scrollTop;
      this.prependScrollFixPending = false;
      this.runAfterDomUpdate(() => {
        this.suppressScrollHandling = false;
      });
    });
  }

  private syncFiltersFromDate(date: Date): void {
    this.syncFiltersFromGregorianMonthYear(date.getFullYear(), date.getMonth());
  }

  private syncFiltersFromGregorianMonthYear(gregorianYear: number, gregorianMonth: number): void {
    const anchor = new Date(gregorianYear, gregorianMonth, 1);
    this.selectedGregorianMonth.set(anchor.getMonth());
    this.selectedGregorianYear.set(anchor.getFullYear());
    const hebrew = this.hebrew.toHebrewParts(anchor);
    this.selectedHebrewMonth.set(hebrew.month);
    this.selectedHebrewYear.set(hebrew.year);
  }

  private syncFiltersFromHebrewMonthYear(hebrewYear: number, hebrewMonth: number): void {
    const anchor = this.hebrew.toGregorian(hebrewYear, hebrewMonth, 1);
    this.selectedHebrewMonth.set(hebrewMonth);
    this.selectedHebrewYear.set(hebrewYear);
    this.selectedGregorianMonth.set(anchor.getMonth());
    this.selectedGregorianYear.set(anchor.getFullYear());
  }

  private applyGregorianSelection(): void {
    const gregorianYear = this.selectedGregorianYear();
    const gregorianMonth = this.selectedGregorianMonth();
    const target = new Date(gregorianYear, gregorianMonth, 1);
    if (Number.isNaN(target.getTime())) {
      this.toast.error('שנה לועזית לא תקינה');
      return;
    }
    this.navigateToDate(target);
  }

  private applyHebrewSelection(): void {
    const hebrewYear = this.selectedHebrewYear();
    const hebrewMonth = this.selectedHebrewMonth();
    try {
      const target = this.hebrew.toGregorian(hebrewYear, hebrewMonth, 1);
      this.navigateToDate(target);
      this.syncFiltersFromHebrewMonthYear(hebrewYear, hebrewMonth);
    } catch {
      this.toast.error('תאריך עברי לא תקין');
    }
  }

  private buildHebrewYearOptions(selectedYear: number): ReadonlyArray<{ value: number; label: string }> {
    const currentYear = new HDate(new Date()).getFullYear();
    let minYear = currentYear - 5;
    let maxYear = currentYear + 5;
    if (selectedYear < minYear) {
      minYear = selectedYear;
    }
    if (selectedYear > maxYear) {
      maxYear = selectedYear;
    }

    const options: Array<{ value: number; label: string }> = [];
    for (let year = minYear; year <= maxYear; year++) {
      options.push({
        value: year,
        label: this.hebrewYearLabel(year)
      });
    }
    return options;
  }

  private hebrewYearLabel(year: number): string {
    return new HDate(1, months.TISHREI, year).renderGematriya().split(' ').pop() ?? `${year}`;
  }

  private isHebrewLeapYear(year: number): boolean {
    return [0, 3, 6, 8, 11, 14, 17].includes(year % 19);
  }

  private buildRowsForWeek(start: Date): GridRow[] {
    const ordersByKey = new Map<string, OrderDto[]>();
    const weekStartIso = this.toIsoDate(start);
    const weekEndIso = this.toIsoDate(this.addDays(start, 6));

    for (const order of this.orders()) {
      for (const equipmentId of order.equipmentDefinitionIds) {
        for (const shift of order.shifts) {
          if (shift.orderDate < weekStartIso || shift.orderDate > weekEndIso) {
            continue;
          }
          const key = this.cellKey(equipmentId, shift.orderDate, shift.timeSlot);
          const bucket = ordersByKey.get(key) ?? [];
          bucket.push(order);
          ordersByKey.set(key, bucket);
        }
      }
    }
    for (const [, list] of ordersByKey) {
      list.sort((a, b) => a.id - b.id);
    }

    const waitlistByIso = new Map<string, WaitlistEntryDto[]>();
    for (const entry of this.waitlistEntries()) {
      if (entry.date < weekStartIso || entry.date > weekEndIso) {
        continue;
      }
      const bucket = waitlistByIso.get(entry.date) ?? [];
      bucket.push(entry);
      waitlistByIso.set(entry.date, bucket);
    }
    for (const [, list] of waitlistByIso) {
      list.sort((a, b) => {
        const eq = a.equipmentType.localeCompare(b.equipmentType);
        return eq !== 0 ? eq : a.id - b.id;
      });
    }

    const sameDayLastNameDuplicates = this.buildSameDayLastNameDuplicateOrderIds(
      this.orders().filter((o) =>
        (o.shifts ?? []).some((s) => s.orderDate >= weekStartIso && s.orderDate <= weekEndIso)
      )
    );

    const rows: GridRow[] = [];
    for (let i = 0; i < 7; i++) {
      const date = this.addDays(start, i);
      const day = date.getDay(); // 0 = Sunday, 5 = Friday, 6 = Saturday
      const isFriday = day === 5;
      const isSaturday = day === 6;
      const iso = this.toIsoDate(date);
      const dayBlock = this.blockForIso(iso);
      const blockedDayLabel = dayBlock ? blockedDateCellLabel(dayBlock) : null;

      const buildSlot = (slotInner: TimeSlot): GridSlotSegment[] => {
        const cols = this.gridColumns();
        const ordersByColumnId = this.assignOrdersToGridColumns(iso, slotInner, ordersByKey, cols);
        const cells = cols.map((col) => {
          const orders = ordersByColumnId.get(col.id) ?? [];
          const isMaintenance = col.isUnderMaintenance;
          const isBlocked = dayBlock !== null;
          const blockedReason = dayBlock?.reason?.trim() || null;
          return {
            columnId: col.id,
            columnHeaderLabel: col.headerLabel,
            orders,
            disabled: orders.length === 0 && (isMaintenance || isBlocked),
            isMaintenance,
            isBlocked,
            blockedReason,
            bookingSlot: col.bookingSlot,
            date,
            timeSlot: slotInner
          };
        });
        return this.buildSlotSegments(cells);
      };

      const morning = isSaturday ? null : buildSlot(TimeSlot.Morning);
      const evening = isFriday ? null : buildSlot(TimeSlot.Evening);

      rows.push({
        date,
        iso,
        dayLabel: DAY_NAMES_HE[day],
        hebrewDate: this.hebrew.toHebrew(date),
        gregorian: this.formatDate(date),
        isShabbat: isFriday || isSaturday,
        isBlockedDay: dayBlock !== null,
        blockedDayLabel,
        morning,
        evening,
        waitlist: waitlistByIso.get(iso) ?? [],
        sameDayLastNameDuplicateOrderIds: sameDayLastNameDuplicates.get(iso) ?? EMPTY_ORDER_ID_SET
      });
    }
    return rows;
  }

  /**
   * One pass over all orders: for each calendar day, flag orders that share the same
   * extracted last name with a *different* customer (different phone). Multiple orders
   * for the same phone on that day do not trigger the warning.
   */
  private buildSameDayLastNameDuplicateOrderIds(orders: OrderDto[]): Map<string, Set<number>> {
    // day → lastName → phoneIdentity → orderIds
    const lastNameBucketsByDay = new Map<string, Map<string, Map<string, Set<number>>>>();

    for (const order of orders) {
      const lastNameKey = this.customerLastNameKey(order.customerName);
      if (!lastNameKey) {
        continue;
      }
      const phoneIdentity = this.customerPhoneIdentity(order);

      const daysOnOrder = new Set((order.shifts ?? []).map((shift) => shift.orderDate));
      for (const iso of daysOnOrder) {
        let dayBuckets = lastNameBucketsByDay.get(iso);
        if (!dayBuckets) {
          dayBuckets = new Map();
          lastNameBucketsByDay.set(iso, dayBuckets);
        }
        let byPhone = dayBuckets.get(lastNameKey);
        if (!byPhone) {
          byPhone = new Map();
          dayBuckets.set(lastNameKey, byPhone);
        }
        let orderIds = byPhone.get(phoneIdentity);
        if (!orderIds) {
          orderIds = new Set();
          byPhone.set(phoneIdentity, orderIds);
        }
        orderIds.add(order.id);
      }
    }

    const flaggedByDay = new Map<string, Set<number>>();
    for (const [iso, dayBuckets] of lastNameBucketsByDay) {
      const flagged = new Set<number>();
      for (const byPhone of dayBuckets.values()) {
        if (byPhone.size < 2) {
          continue;
        }
        for (const orderIds of byPhone.values()) {
          for (const id of orderIds) {
            flagged.add(id);
          }
        }
      }
      if (flagged.size > 0) {
        flaggedByDay.set(iso, flagged);
      }
    }

    return flaggedByDay;
  }

  /** Customer identity for duplicate checks: phone when present, else full name. */
  private customerPhoneIdentity(order: OrderDto): string {
    const phone = (order.phone ?? '').trim();
    if (phone) {
      return phone;
    }
    return `name:${(order.customerName ?? '').trim()}`;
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

  private cellKey(bookingSlot: string, iso: string, slot: TimeSlot): string {
    return `${bookingSlot}|${iso}|${slot}`;
  }

  private buildSlotSegments(cells: GridCell[]): GridSlotSegment[] {
    const segments: GridSlotSegment[] = [];
    let i = 0;

    while (i < cells.length) {
      const cell = cells[i]!;
      const singleOrder = cell.orders.length === 1 ? cell.orders[0]! : null;
      let colspan = 1;

      if (singleOrder) {
        while (
          i + colspan < cells.length &&
          cells[i + colspan]!.orders.length === 1 &&
          cells[i + colspan]!.orders[0]!.id === singleOrder.id
        ) {
          colspan++;
        }
      }

      const verticalPosition = singleOrder
        ? this.orderVerticalPosition(singleOrder, this.toIsoDate(cell.date), cell.timeSlot)
        : 'single';

      segments.push({
        key: `${this.cellTrackKey(cell)}-${singleOrder?.id ?? 'empty'}-${colspan}`,
        cell,
        colspan,
        orders: singleOrder ? [singleOrder] : cell.orders,
        merged: colspan > 1,
        verticalPosition,
        renderDetails: verticalPosition === 'single' || verticalPosition === 'top',
        renderAddAnother:
          !cell.isBlocked &&
          (verticalPosition === 'single' || verticalPosition === 'bottom')
      });
      i += colspan;
    }

    return segments;
  }

  private orderVerticalPosition(
    order: OrderDto,
    iso: string,
    slot: TimeSlot
  ): GridSlotSegment['verticalPosition'] {
    const shifts = [...(order.shifts ?? [])]
      .sort((a, b) => a.orderDate.localeCompare(b.orderDate) || this.shiftOrder(a.timeSlot) - this.shiftOrder(b.timeSlot));
    const idx = shifts.findIndex((s) => s.orderDate === iso && s.timeSlot === slot);
    if (idx < 0 || shifts.length <= 1) {
      return 'single';
    }
    if (idx === 0) {
      return 'top';
    }
    if (idx === shifts.length - 1) {
      return 'bottom';
    }
    return 'middle';
  }

  private shiftOrder(slot: TimeSlot): number {
    return slot === TimeSlot.Morning ? 1 : 2;
  }

  private primaryOrderDate(order: OrderDto): string {
    return order.shifts[0]?.orderDate ?? '';
  }

  private assignOrdersToGridColumns(
    iso: string,
    slot: TimeSlot,
    ordersByKey: Map<string, OrderDto[]>,
    cols: WeeklyGridColumnDef[]
  ): Map<string, OrderDto[]> {
    const result = new Map<string, OrderDto[]>();
    for (const col of cols) {
      result.set(col.id, []);
    }

    for (const col of cols) {
      const key = this.cellKey(col.bookingSlot, iso, slot);
      const orders = ordersByKey.get(key) ?? [];
      result.set(col.id, [...orders].sort((a, b) => a.id - b.id));
    }

    return result;
  }

  private startOfDay(date: Date): Date {
    return startOfLocalDay(date);
  }

  private startOfWeek(date: Date): Date {
    return startOfWeekSunday(date);
  }

  private addDays(date: Date, days: number): Date {
    return addLocalDays(date, days);
  }

  private toIsoDate(date: Date): string {
    return toLocalIsoDate(date);
  }

  protected formatDate(date: Date): string {
    const d = String(date.getDate()).padStart(2, '0');
    const m = String(date.getMonth() + 1).padStart(2, '0');
    const y = date.getFullYear();
    return `${d}.${m}.${y}`;
  }

  private static digitsOnly(raw: string): string {
    return raw.replace(/\D/g, '');
  }
}
