import { WorkspaceSelectionFacade } from '../../core/workspace/workspace-selection.facade';
import { CdkDrag, CdkDragDrop, CdkDragHandle, CdkDropList, moveItemInArray } from '@angular/cdk/drag-drop';
import { DatePipe, NgTemplateOutlet } from '@angular/common';
import { afterNextRender, Component, computed, DestroyRef, ElementRef, inject, Injector, linkedSignal, signal, viewChild } from '@angular/core';
import { takeUntilDestroyed } from '@angular/core/rxjs-interop';
import { ActivatedRoute, RouterLink } from '@angular/router';
import { LucideGripVertical } from '@lucide/angular';
import { catchError, distinctUntilChanged, firstValueFrom, forkJoin, map, Observable, of, switchMap } from 'rxjs';
import { AQ_PRESENTATION_FEEDBACK_TEMPLATE, AqApi, ManageableEventCandidate, Page, SurveyField, SurveyLabelTranslations, aqSegment, surveyFormCreateBody } from './aq-api';
import { I18nService, type AppLocale } from '../../core/i18n/i18n.service';
import { normalizeApiError } from '../../core/api/api-error.adapter';
import { createCryptographicUuid, createLocalOpaqueId } from '../../core/security/client-id';
import { RealtimeFacade } from '../../core/realtime/realtime.facade';
import { AqParticipantEditor } from './aq-participant-editor';
import { AQ_PARTICIPANT_COPY } from './aq-participant-copy';
import { AQ_PRESENTATION_COPY } from './aq-presentation-copy';
import { AQ_WORKSPACE_COPY } from './aq-workspace-copy';
import { AqCommonQuestionRow } from './aq-common-question-row';
import { AqDesignPreview } from './aq-design-preview';
import { AqWorkspaceSurveyLink } from './aq-workspace-survey-link';
import { aqBuiltInThemes, AqSurveyThemeStyle, type AqBuiltInTheme } from './aq-survey-theme';
import { AqDescriptionView } from './aq-description-view';
import { maximumAqDescriptionLength } from './aq-description';
import { currentSurveyOrderAlgorithmVersion } from './aq-attempt-order';
import { AqQrHistory } from './aq-qr-history';
import { AqQrShare } from './aq-qr-share';
import { AqReceptionCountdown } from './aq-reception-countdown';
import { AqTargetReportCount } from './aq-target-report-count';
import { formatReceptionTime, receptionInstant } from './aq-reception-time';
import { AqQuestionSettingChange, AqQuestionSettings, applyQuestionSetting, validQuestionSettings } from './aq-question-settings';

type PresentationFeedback = 'presentationCreated' | 'presentationSaved' | 'presentationDuplicated'
  | 'presentationReloaded' | 'presentationInvalid' | 'presentationFailed';

const TARGET_DESCRIPTION_COPY = {
  ja: {
    label: '回答者向けの公開説明文（任意）',
    hint: '回答者の全員に表示されます。個人情報は入力しないでください。',
    invalid: '公開説明文を短くするか、使用できない文字を削除してください。',
  },
  en: {
    label: 'Public survey description (optional)',
    hint: 'Everyone who opens the survey can see this text. Leave out personal information.',
    invalid: 'Shorten the public survey description or remove invalid characters.',
  },
} as const;

const QUESTION_HISTORY_LIMIT = 50;
const QUESTION_AUTOSAVE_DELAY_MS = 650;

interface EventSettings {
  nameMode: 'anonymous' | 'optionalName' | 'requiredName';
  accountBindingAllowed: boolean;
  publicFields: string[];
  programTargets: { presentationId: string; targetId: string }[];
  invitationPolicy?: { enabled: boolean; decisionWindowSeconds: number; maximumActiveSeconds: number };
  receptionStopped: boolean;
  resultsStopped: boolean;
  programPublished: boolean;
  startAt: string;
  endAt: string;
  timeZone: string;
}
interface EventManagement { settings: EventSettings; versionNo: number; programCodeState: string }
type ProgramField = 'title' | 'time' | 'venue' | 'timeZone';
interface ProgramReadiness {
  expectedVersionNo: number;
  ready: boolean;
  issues: { code: string; blocking: boolean; presentationTitle?: string }[];
}
interface Presentation {
  presentation: { id: string; title: string; startAt: string; endAt: string; venue?: string | null };
  versionNo: number;
}
interface PresentationResults {
  resultsStopped: boolean;
  effectiveResultsStopped: boolean;
  versionNo: number;
}
type PresentationResultsState =
  | { state: 'idle' | 'loading' | 'failed' }
  | { state: 'ready'; settings: PresentationResults };
interface ResponseCapacity { limit: number | null; historyReconciled: boolean; cumulativeAcceptedCount?: string }
interface PresentationEdit {
  source: Presentation;
  mode: 'edit' | 'duplicate';
  title: string;
  venue: string;
  start: string;
  end: string;
}
interface Campaign { id: string; eventId: string; formDefinitionId: string; enabled: boolean; published: boolean; versionNo: number; responseCapacity?: ResponseCapacity }
interface Target {
  id: string;
  campaignId: string;
  presentationId: string;
  versionNo: number;
  settings: {
    enabled: boolean; resultsStopped: boolean; receptionStopped?: boolean; requiresConfirmation?: boolean;
    startAt?: string | null; endAt?: string | null;
  };
  effectiveStartsAt?: string | null;
  effectiveEndsAt?: string | null;
  responseCapacity?: ResponseCapacity;
}
interface FormSummary { id: string; title: string; versionNo: number }
interface QuestionVersion { id: string; versionNo: number; state: string }
interface DraftQuestion { field: SurveyField; versionNo: number }
interface QuestionDraft { revision: number; questions: DraftQuestion[]; archiveEnabled?: boolean }
interface QuestionComparisonSource { id: string; versionNo: number; fields: SurveyField[] }
interface Approval {
  invitation: { id: string; versionNo: number };
  presentationLabel: string;
  inviterLabel: string;
  recipientLabel: string;
}
interface Preview {
  previewRef: string;
  diagnostics: { row: number; code: string }[];
  proposedAssignments: { row: number; presentationId: string; role: 'presenter' | 'reviewer'; personRef?: string; pendingRosterRef?: string }[];
  expectedSourceVersions?: { sourceRef: string; versionNo: number }[];
}

function isAccessLost(error: unknown): boolean {
  const { httpStatus } = normalizeApiError(error);
  return httpStatus === 401 || httpStatus === 403 || httpStatus === 404;
}

function sameAnswerContract(previous: SurveyField, next: SurveyField): boolean {
  if (previous.fieldKey !== next.fieldKey || previous.type !== next.type || previous.required !== next.required) return false;
  const earlier = previous.constraints;
  const later = next.constraints;
  const hasPresentationSettings = (constraints: SurveyField['constraints']) =>
    constraints?.choiceOrderVersion != null || constraints?.labelTranslations != null;
  if (!hasPresentationSettings(earlier) && !hasPresentationSettings(later) && Boolean(earlier) !== Boolean(later)) return false;
  type ConstraintKey = keyof NonNullable<SurveyField['constraints']>;
  const keys = new Set([...Object.keys(earlier ?? {}), ...Object.keys(later ?? {})] as ConstraintKey[]);
  if ([...keys].some(key => key !== 'choiceOrderVersion' && key !== 'labelTranslations' &&
      (earlier?.[key] ?? undefined) !== (later?.[key] ?? undefined))) return false;

  const previousOptions = previous.options ?? [];
  const nextOptions = next.options ?? [];
  return previousOptions.length === nextOptions.length
    && previousOptions.every((option, index) => option.optionKey === nextOptions[index].optionKey);
}

function sameLabelTranslations(previous?: SurveyLabelTranslations, next?: SurveyLabelTranslations): boolean {
  return previous?.ja === next?.ja && previous?.en === next?.en;
}

function sameQuestion(previous: SurveyField, next: SurveyField): boolean {
  return previous.label === next.label && sameAnswerContract(previous, next)
    && previous.constraints?.choiceOrderVersion === next.constraints?.choiceOrderVersion
    && sameLabelTranslations(previous.constraints?.labelTranslations, next.constraints?.labelTranslations)
    && (previous.options ?? []).every((option, index) => {
      const nextOption = next.options?.[index];
      return option.label === nextOption?.label && sameLabelTranslations(option.labelTranslations, nextOption?.labelTranslations);
    });
}

function reordered<T>(items: T[], from: number, destination: number): T[] {
  if (from < 0 || destination < 0 || destination >= items.length || from === destination) return items;
  const updated = [...items];
  moveItemInArray(updated, from, destination);
  return updated;
}

function updateLabelTranslation(translations: SurveyLabelTranslations | undefined, locale: AppLocale, label: string): SurveyLabelTranslations | undefined {
  const updated = { ...translations };
  if (label.trim()) updated[locale] = label;
  else delete updated[locale];
  return updated.ja == null && updated.en == null ? undefined : updated;
}

function utcDateTime(value: string): string {
  const date = new Date(value);
  if (!Number.isFinite(date.getTime())) return '';
  return date.toISOString().slice(0, -1);
}

class ManagementList<T> {
  readonly items = signal<T[]>([]);
  readonly nextCursor = signal('');
  readonly loading = signal(false);
  private revision = 0;

  constructor(private readonly key: (item: T) => string, private readonly accessLost?: () => void) {}

  reset(): void {
    ++this.revision;
    this.replace({ items: [] });
    this.loading.set(false);
  }

  replace(page: Page<T>): void {
    this.items.set(page.items);
    this.nextCursor.set(page.nextCursor ?? '');
  }

  loadMore(read: (cursor: string) => Observable<Page<T>>, destroyRef: DestroyRef, onError: () => void): void {
    const cursor = this.nextCursor();
    if (!cursor || this.loading()) return;
    this.load(read(cursor), destroyRef, onError, true);
  }

  loadFirst(read: Observable<Page<T>>, destroyRef: DestroyRef, onError: () => void): void {
    this.reset();
    this.load(read, destroyRef, onError, false);
  }

  private load(read: Observable<Page<T>>, destroyRef: DestroyRef, onError: () => void, append: boolean): void {
    const revision = this.revision;
    this.loading.set(true);
    read.pipe(takeUntilDestroyed(destroyRef)).subscribe({
      next: page => {
        if (revision !== this.revision) return;
        if (append) {
          const byId = new Map(this.items().map(item => [this.key(item), item]));
          for (const item of page.items) byId.set(this.key(item), item);
          this.replace({ ...page, items: [...byId.values()] });
        } else {
          this.replace(page);
        }
        this.loading.set(false);
      },
      error: error => {
        if (revision !== this.revision) return;
        if (isAccessLost(error)) {
          this.reset();
          this.accessLost?.();
        }
        this.loading.set(false);
        onError();
      },
    });
  }
}

@Component({
  imports: [AqCommonQuestionRow, AqDescriptionView, AqDesignPreview, AqSurveyThemeStyle, AqParticipantEditor, AqQrHistory, AqQrShare, AqQuestionSettings, AqReceptionCountdown, AqTargetReportCount, CdkDrag, CdkDragHandle, CdkDropList, LucideGripVertical, NgTemplateOutlet, RouterLink],
  styleUrl: './aq-page.css',
  templateUrl: './aq-management.html',
})
export class AqManagement {
  protected readonly copy = AQ_WORKSPACE_COPY;
  protected readonly i18n = inject(I18nService);
  protected readonly presentationFeedback = signal<PresentationFeedback | null>(null);
  protected readonly presentationError = computed(() => {
    const feedback = this.presentationFeedback();
    return feedback === 'presentationInvalid' || feedback === 'presentationFailed';
  });
  protected get participantCopy() { return AQ_PARTICIPANT_COPY[this.i18n.locale()]; }
  protected get presentationCopy() { return AQ_PRESENTATION_COPY[this.i18n.locale()]; }

  protected formatPresentationTime(value: string): string {
    return this.i18n.formatDateTime(value, { dateStyle: 'short', timeStyle: 'short' });
  }

  private readonly api = inject(AqApi);
  private readonly destroyRef = inject(DestroyRef);
  private readonly injector = inject(Injector);
  private readonly presentationEditTitle = viewChild<ElementRef<HTMLInputElement>>('presentationEditTitle');
  private readonly presentationHeading = viewChild<ElementRef<HTMLElement>>('presentationsHeading');
  private presentationEditTrigger: HTMLButtonElement | null = null;
  protected readonly data = signal<EventManagement | null>(null);
  protected readonly presentations = new ManagementList<Presentation>(item => item.presentation.id, () => this.clearEventAccess());
  private readonly presentationSearchResults = new ManagementList<Presentation>(item => item.presentation.id, () => this.clearEventAccess());

  protected readonly participantPresentation = signal<{ id: string; title: string; projectId: string } | null>(null);
  private participantTrigger: HTMLButtonElement | null = null;
  protected readonly presentationSearchText = signal('');
  protected readonly presentationSearch = signal('');
  protected readonly presentationView = signal<'list' | 'grid'>('list');
  protected readonly presentationList = computed(() => this.presentationSearch() ? this.presentationSearchResults : this.presentations);
  protected readonly campaigns = new ManagementList<Campaign>(item => item.id, () => this.clearEventAccess());
  protected readonly targets = new ManagementList<Target>(item => item.id, () => this.selectTarget(''));
  protected readonly approvals = new ManagementList<Approval>(item => item.invitation.id);
  protected readonly preview = signal<Preview | null>(null);
  protected readonly programCode = signal('');
  protected readonly programFields = signal<{ versionNo: number; fields: string[] } | null>(null);
  protected readonly programReadiness = signal<ProgramReadiness | null>(null);
  protected readonly readinessLabels: Readonly<Record<string, string>> = this.copy.programReadinessIssues;
  protected readonly programFieldOptions = [
    { key: 'title', label: this.copy.programFieldTitle },
    { key: 'time', label: this.copy.programFieldTime },
    { key: 'venue', label: this.copy.programFieldVenue },
    { key: 'timeZone', label: this.copy.programFieldTimeZone },
  ] as const;
  protected readonly campaignId = signal('');
  protected readonly targetId = signal('');
  protected readonly resultPresentationId = signal('');
  protected readonly presentationResults = signal<PresentationResultsState>({ state: 'idle' });
  protected readonly selectedTarget = computed(() => this.targets.items().find(target => target.id === this.targetId()));
  protected readonly busy = signal(false);
  protected readonly failed = signal(false);
  protected readonly outcome = signal('');
  protected readonly title = signal('');
  protected readonly venue = signal('');
  protected readonly start = signal('');
  protected readonly end = signal('');
  protected readonly presentationEdit = signal<PresentationEdit | null>(null);
  protected readonly presentationConflict = signal(false);
  protected readonly projectId = signal('');
  protected readonly formTitle = signal('');
  protected readonly presentationFeedbackTemplate = AQ_PRESENTATION_FEEDBACK_TEMPLATE;
  protected readonly standardTemplateVersion = signal('');
  protected readonly copyFormTitle = signal<string | null>(null);
  protected readonly loadedCommonVersionId = signal('');
  protected readonly forms = new ManagementList<FormSummary>(item => item.id, () => this.clearEventAccess());
  protected readonly formId = signal('');
  protected readonly selectedFormTitle = computed(() => this.forms.items().find(form => form.id === this.formId())?.title ?? '');
  protected readonly targetPresentation = signal('');
  protected readonly commonVersion = signal('');
  protected readonly targetTheme = linkedSignal<AqBuiltInTheme | ''>(() => {
    this.campaignId();
    this.targetPresentation();
    this.commonVersion();
    return '';
  });
  protected readonly targetThemeOptions = Object.keys(aqBuiltInThemes) as AqBuiltInTheme[];
  protected readonly targetThemePreview = computed(() => {
    const preset = this.targetTheme();
    return preset ? aqBuiltInThemes[preset] : null;
  });
  protected get targetThemeCopy() {
    return this.i18n.locale() === 'ja'
      ? { theme: '公開テーマ', inherit: '標準表示のまま', standard: '標準', school: '学校', event: 'イベント', business: 'ビジネス', sample: '送信' }
      : { theme: 'Public theme', inherit: 'Keep current appearance', standard: 'Standard', school: 'School', event: 'Event', business: 'Business', sample: 'Submit' };
  }
  protected readonly targetDescription = linkedSignal({
    source: () => [this.campaignId(), this.targetPresentation(), this.commonVersion()],
    computation: () => '',
  });
  protected readonly targetDescriptionError = linkedSignal({
    source: this.targetDescription,
    computation: () => false,
  });
  protected readonly targetDescriptionLimit = maximumAqDescriptionLength;
  protected get targetDescriptionCopy() { return TARGET_DESCRIPTION_COPY[this.i18n.locale()]; }
  protected readonly versions = new ManagementList<QuestionVersion>(item => item.id, () => this.selectForm(''));
  protected readonly targetVersions = new ManagementList<QuestionVersion>(item => item.id, () => this.editQuestions('common'));
  protected readonly restorationVersionId = signal('');
  protected readonly draftArchiveRevision = signal<number | null>(null);
  protected readonly questionVersions = computed(() =>
    this.editingKind() === 'common' ? this.versions : this.targetVersions);
  protected readonly fields = signal<SurveyField[]>([]);
  protected readonly questionComparisonSource = signal<QuestionComparisonSource | null>(null);
  protected readonly questionDifferences = computed(() => {
    const source = this.questionComparisonSource();
    if (!source) return null;
    const next = this.fields();
    const previousByKey = new Map(source.fields.map(field => [field.fieldKey, field]));
    const currentByKey = new Map(next.map(field => [field.fieldKey, field]));
    const previousRetained = source.fields.filter(field => currentByKey.has(field.fieldKey));
    const currentRetained = next.filter(field => previousByKey.has(field.fieldKey));
    return {
      added: next.filter(field => !previousByKey.has(field.fieldKey)),
      removed: source.fields.filter(field => !currentByKey.has(field.fieldKey)),
      edited: currentRetained.flatMap(field => {
        const previous = previousByKey.get(field.fieldKey)!;
        return sameQuestion(previous, field) ? [] : [{ field, previousLabel: previous.label }];
      }),
      moved: currentRetained.filter((field, index) => previousRetained[index].fieldKey !== field.fieldKey),
    };
  });
  protected readonly questionUndo = signal<SurveyField[][]>([]);
  protected readonly questionRedo = signal<SurveyField[][]>([]);
  protected readonly questionDraftStatus = signal<'saving' | 'loading' | 'saved' | 'loaded' | 'missing' | 'unsaved' | 'conflict' | 'restore-conflict' | 'archived' | 'failed' | null>(null);
  protected readonly conflictReview = signal<QuestionDraft | null>(null);
  protected readonly conflictReviewFailed = signal(false);
  protected readonly conflictChanges = computed(() => {
    const current = this.conflictReview();
    if (!current) return [];
    const local = this.fields();
    const serverByKey = new Map(current.questions.map((question, index) => [question.field.fieldKey, { ...question, index }]));
    const proposalKeys = new Set(local.map(field => field.fieldKey));
    const changed = local.flatMap((field, index) => {
      const saved = serverByKey.get(field.fieldKey);
      return saved && saved.index === index && sameQuestion(field, saved.field)
        ? [] : [{ key: field.fieldKey, saved: saved?.field.label ?? null, proposed: field.label }];
    });
    const missing = current.questions.flatMap(({ field }) => proposalKeys.has(field.fieldKey)
      ? [] : [{ key: field.fieldKey, saved: field.label, proposed: null }]);
    return [...changed, ...missing];
  });
  private questionDraftPath = '';
  private questionDraftRevision = 0;
  private readonly questionDraftArchiveEnabled = signal(false);
  private draftQuestions: DraftQuestion[] = [];
  private questionDraftGeneration = 0;
  private questionDraftWriteGeneration = 0;
  private readonly questionDraftRefreshing = signal(false);
  private questionAutosaveTimer: ReturnType<typeof setTimeout> | undefined;
  protected readonly invalidQuestionLabels = computed(() => this.fields().some(field =>
    !field.label.trim() || field.options?.some(option => !option.label.trim())));
  protected readonly invalidQuestionSettings = computed(() => this.fields().some(field => !validQuestionSettings(field)));
  protected readonly editingKind = signal<'common' | 'target'>('common');
  protected readonly previousFields = signal<SurveyField[]>([]);
  protected readonly correctionAvailable = computed(() => {
    const previous = this.previousFields();
    const current = this.fields();
    return previous.length > 0 && previous.length === current.length
      && previous.every((field, index) => sameAnswerContract(field, current[index]));
  });
  protected readonly compatibleCorrection = signal(false);
  protected readonly incompatibleTargetPublication = signal(false);
  protected readonly invalidCorrection = computed(() =>
    this.compatibleCorrection() && (!this.versionReason().trim() || !this.correctionAvailable()));
  protected readonly questionLabel = signal('');
  protected readonly questionKind = signal<SurveyField['type']>('text');
  protected readonly options = signal('');
  protected readonly questionRequired = signal(false);
  protected readonly versionReason = signal('');
  protected readonly timeZone = signal(Intl.DateTimeFormat().resolvedOptions().timeZone);
  protected readonly formatReceptionTime = formatReceptionTime;
  protected readonly receptionWindowError = signal<string | null>(null);
  protected readonly invitesEnabled = signal(false);
  protected readonly decisionDays = signal('7');
  protected readonly durationDays = signal('30');
  protected id = '';
  private generation = 0;
  private targetGeneration = 0;
  private presentationResultsGeneration = 0;
  private formGeneration = 0;
  private previewKey = '';

  constructor() {
    this.destroyRef.onDestroy(() => this.cancelQuestionAutosave());
    const realtime = inject(RealtimeFacade);
    this.destroyRef.onDestroy(realtime.registerCatchUp(createLocalOpaqueId('aq-draft'), () => this.refreshOpenedQuestionDraft()));
    inject(ActivatedRoute).paramMap.pipe(
      map(params => params.get('eventId') ?? ''),
      distinctUntilChanged(),
      takeUntilDestroyed(),
    ).subscribe(id => {
      this.id = id;
      this.presentationFeedback.set(null);
      this.cancelPresentationEdit();
      this.presentationSearchText.set('');
      this.presentationSearch.set('');
      this.projectId.set('');
      this.standardTemplateVersion.set('');
      this.selectForm('');
      this.preview.set(null);
      this.programCode.set('');
      this.programFields.set(null);
      this.selectCampaign('');
      this.loadPresentationResults('');
      this.receptionWindowError.set(null);
      this.load();
    });
  }

  protected load(keepParticipantEditor = false): void {
    if (!keepParticipantEditor) this.closeParticipantEditor(false);
    if (this.presentationError()) this.presentationFeedback.set(null);
    const generation = ++this.generation;
    const eventId = this.id;
    const root = this.eventPath();
    const selectedCampaign = this.campaignId();
    this.busy.set(true);
    this.failed.set(false);
    this.data.set(null);
    this.programReadiness.set(null);
    this.resetEventLists();
    forkJoin({
      data: this.api.read<EventManagement>(root + '/feedback-settings').pipe(
        catchError((error: { httpStatus?: number }) => {
          if (error.httpStatus !== 404) throw error;
          return of(null);
        }),
      ),
      presentations: this.api.read<Page<Presentation>>(root + '/presentations'),
      campaigns: this.readPageWithSelected<Campaign>(root + '/survey-campaigns', selectedCampaign,
        'survey-campaigns/', campaign => campaign.eventId === eventId),
    }).pipe(takeUntilDestroyed(this.destroyRef)).subscribe({
      next: result => {
        if (generation !== this.generation) return;
        this.data.set(result.data);
        const invitations = result.data?.settings.invitationPolicy;
        this.invitesEnabled.set(invitations?.enabled ?? false);
        this.decisionDays.set(invitations ? String(invitations.decisionWindowSeconds / 86400) : '7');
        this.durationDays.set(invitations ? String(invitations.maximumActiveSeconds / 86400) : '30');
        this.presentations.replace(result.presentations);
        const resultPresentation = this.resultPresentationId();
        if (resultPresentation) {
          this.loadPresentationResults(result.presentations.items.some(row => row.presentation.id === resultPresentation)
            ? resultPresentation : '');
        }
        this.campaigns.replace(result.campaigns);
        if (selectedCampaign && result.campaigns.items.some(item => item.id === selectedCampaign)) {
          this.reloadTargets(selectedCampaign);
        } else if (selectedCampaign) {
          this.selectCampaign('');
        }
        this.busy.set(false);
        if (result.data && this.presentationSearch()) this.loadPresentationSearch();
      },
      error: error => {
        if (generation !== this.generation) return;
        if (isAccessLost(error)) this.clearEventAccess();
        this.busy.set(false);
        this.failed.set(true);
      },
    });
    this.api.eventScope(this.id).pipe(takeUntilDestroyed(this.destroyRef)).subscribe({
      next: scope => {
        if (generation === this.generation) this.projectId.set(scope.projectId ?? '');
      },
      error: () => {
        if (generation === this.generation) this.projectId.set('');
      },
    });
    this.api.read<Page<FormSummary>>('forms', { eventId: this.id }).pipe(takeUntilDestroyed(this.destroyRef)).subscribe({
      next: page => {
        if (generation === this.generation) this.forms.replace(page);
      },
      error: () => {
        if (generation === this.generation) this.forms.reset();
      },
    });
    this.api.read<Page<Approval>>(root + '/feedback-invitations/approval-queue')
      .pipe(takeUntilDestroyed(this.destroyRef)).subscribe({
        next: page => {
          if (generation === this.generation) this.approvals.replace(page);
        },
        error: () => {
          if (generation === this.generation) this.approvals.reset();
        },
      });
  }

  protected loadMore<T>(list: ManagementList<T>, path: string, params: Record<string, string> = {}, onFailure?: () => void): void {
    if (this.busy()) return;
    this.presentationFeedback.set(null);
    this.failed.set(false);
    list.loadMore(cursor => this.api.read<Page<T>>(path, { ...params, cursor }), this.destroyRef, () => {
      this.failed.set(true);
      onFailure?.();
    });
  }

  protected loadMoreForms(): void {
    this.loadMore(this.forms, 'forms', { eventId: this.id });
  }

  protected searchPresentations(event: Event): void {
    event.preventDefault();
    if (this.busy() || !this.data()) return;
    const search = this.presentationSearchText().trim();
    if (!search) {
      this.clearPresentationSearch();
      return;
    }
    this.presentationSearch.set(search);
    this.loadPresentationSearch();
  }

  protected clearPresentationSearch(): void {
    if (this.data() && this.presentationFeedback() === 'presentationFailed') {
      this.presentationFeedback.set(null);
      this.failed.set(false);
    }
    this.presentationSearchText.set('');
    this.presentationSearch.set('');
    this.presentationSearchResults.reset();
  }

  private loadPresentationSearch(): void {
    this.failed.set(false);
    if (this.presentationFeedback() === 'presentationFailed') this.presentationFeedback.set(null);
    this.presentationSearchResults.loadFirst(
      this.api.read<Page<Presentation>>(this.eventPath() + '/presentations', { search: this.presentationSearch() }),
      this.destroyRef, () => {
        this.failed.set(true);
        this.presentationFeedback.set('presentationFailed');
      });
  }

  protected loadMorePresentationResults(): void {
    const search = this.presentationSearch();
    this.loadMore(this.presentationList(), this.eventPath() + '/presentations', search ? { search } : {},
      () => this.presentationFeedback.set('presentationFailed'));
  }

  private resetEventLists(): void {
    this.presentations.reset();
    this.presentationSearchResults.reset();
    this.campaigns.reset();
    this.approvals.reset();
    this.forms.reset();
    this.targets.reset();
    ++this.targetGeneration;
  }

  private clearEventAccess(): void {
    ++this.generation;
    this.closeParticipantEditor(false);
    this.cancelPresentationEdit();
    this.data.set(null);
    this.busy.set(false);
    this.projectId.set('');
    this.preview.set(null);
    this.programCode.set('');
    this.clearPresentationSearch();
    this.programFields.set(null);
    this.programReadiness.set(null);
    this.selectForm('');
    this.selectCampaign('');
    this.loadPresentationResults('');
    this.resetEventLists();
  }

  protected initializeReception(event: Event): void {
    event.preventDefault();
    const zone = this.timeZone().trim();
    const startAt = this.start().trim();
    const endAt = this.end().trim();
    const start = receptionInstant(startAt, zone);
    const end = receptionInstant(endAt, zone);
    if (start === null || end === null || start >= end) {
      this.receptionWindowError.set('event');
      return;
    }
    this.receptionWindowError.set(null);
    this.act(this.api.command('PATCH', this.eventPath() + '/feedback-settings', {
      expectedVersionNo: 1, startAt, endAt,
      timeZone: zone, publicFields: ['title', 'time', 'venue', 'timeZone'],
    }), 'アンケートの受付を設定しました。', () => {
      this.start.set('');
      this.end.set('');
    });
  }

  protected saveReceptionWindow(event: Event, target: Target | null, startValue: string, endValue: string): void {
    event.preventDefault();
    const current = this.data();
    if (!current || this.busy()) return;
    const zone = current.settings.timeZone;
    const startAt = startValue.trim() || null;
    const endAt = endValue.trim() || null;
    const start = receptionInstant(startAt ?? formatReceptionTime(current.settings.startAt, zone), zone);
    const end = receptionInstant(endAt ?? formatReceptionTime(current.settings.endAt, zone), zone);
    if ((!target && (!startAt || !endAt)) || start === null || end === null || start >= end) {
      this.receptionWindowError.set(target?.id ?? 'event');
      return;
    }
    this.receptionWindowError.set(null);
    const path = target ? 'survey-targets/' + aqSegment(target.id) : this.eventPath() + '/feedback-settings';
    this.act(this.api.command('PATCH', path, { expectedVersionNo: target?.versionNo ?? current.versionNo, startAt, endAt }),
      this.copy.receptionWindowSaved);
  }

  protected saveInvitationPolicy(event: Event): void {
    event.preventDefault();
    const current = this.data();
    const decisionWindowSeconds = Number(this.decisionDays()) * 86400;
    const maximumActiveSeconds = Number(this.durationDays()) * 86400;
    if (!current || !Number.isSafeInteger(decisionWindowSeconds) || decisionWindowSeconds <= 0 ||
        !Number.isSafeInteger(maximumActiveSeconds) || maximumActiveSeconds <= 0) {
      this.failed.set(true);
      return;
    }
    this.act(this.api.command('PATCH', this.eventPath() + '/feedback-settings', {
      expectedVersionNo: current.versionNo,
      invitationPolicy: { enabled: this.invitesEnabled(), decisionWindowSeconds, maximumActiveSeconds },
    }), '閲覧招待の設定を更新しました。');
  }

  protected setNameMode(value: EventSettings['nameMode']): void {
    const settings = this.data();
    if (!settings) return;
    this.act(this.api.command('PATCH', this.eventPath() + '/feedback-settings', {
      expectedVersionNo: settings.versionNo, nameMode: value,
      ...(value === 'anonymous' ? { accountBindingAllowed: false } : {}),
    }), '回答者名の設定を更新しました。');
  }

  protected setEventSetting(name: keyof Pick<EventSettings, 'receptionStopped' | 'resultsStopped' | 'programPublished' | 'accountBindingAllowed'>, checked: boolean): void {
    const settings = this.data();
    if (!settings) return;
    this.act(this.api.command('PATCH', this.eventPath() + '/feedback-settings', {
      expectedVersionNo: settings.versionNo,
      [name]: checked,
    }), '設定を更新しました。');
  }

  protected checkProgramReadiness(): void {
    if (!this.data() || this.programFields()) return;
    this.programReadiness.set(null);
    this.act(this.api.read<ProgramReadiness>(this.eventPath() + '/program-readiness'),
      '', result => this.programReadiness.set(result), false,
      error => this.handleProgramError(error));
  }

  protected canPublishProgram(): boolean {
    const result = this.programReadiness();
    return result?.ready === true && result.expectedVersionNo === this.data()?.versionNo && !this.programFields();
  }

  protected publishReadyProgram(): void {
    const result = this.programReadiness();
    if (!result || !this.canPublishProgram()) return;
    this.act(this.api.command('PATCH', this.eventPath() + '/feedback-settings', {
      expectedVersionNo: result.expectedVersionNo, programPublished: true,
    }), this.copy.programPublished, undefined, true, error => {
      this.programReadiness.set(null);
      this.handleProgramError(error);
    });
  }

  protected hasProgramField(field: ProgramField | 'presenterNames'): boolean {
    return (this.programFields()?.fields ?? this.data()?.settings.publicFields ?? []).includes(field);
  }

  protected editProgramField(field: ProgramField | 'presenterNames', checked: boolean): void {
    const event = this.data();
    if (!event || this.busy() || field === 'presenterNames' && checked) return;
    const draft = this.programFields() ?? { versionNo: event.versionNo, fields: event.settings.publicFields };
    const fields = new Set(draft.fields);
    if (checked) fields.add(field);
    else fields.delete(field);
    this.programReadiness.set(null);
    this.programFields.set({ ...draft, fields: [...fields] });
  }

  protected saveProgramFields(event: Event): void {
    event.preventDefault();
    const draft = this.programFields();
    if (!draft) return;
    this.act(this.api.command<EventManagement>('PATCH', this.eventPath() + '/feedback-settings', {
      expectedVersionNo: draft.versionNo, publicFields: draft.fields,
    }), this.copy.programFieldsSaved, saved => {
      this.data.set(saved);
      this.programFields.set(null);
    }, false, error => this.handleProgramError(error));
  }

  protected loadPresentationResults(presentationId: string): void {
    const generation = ++this.presentationResultsGeneration;
    this.resultPresentationId.set(presentationId);
    this.presentationResults.set({ state: presentationId ? 'loading' : 'idle' });
    if (!presentationId) return;

    this.api.read<PresentationResults>(this.presentationResultsPath(presentationId))
      .pipe(takeUntilDestroyed(this.destroyRef)).subscribe({
        next: settings => {
          if (generation === this.presentationResultsGeneration) this.presentationResults.set({ state: 'ready', settings });
        },
        error: () => {
          if (generation === this.presentationResultsGeneration) this.presentationResults.set({ state: 'failed' });
        },
      });
  }

  protected updatePresentationResults(): void {
    const id = this.resultPresentationId();
    const current = this.presentationResults();
    if (!id || current.state !== 'ready') return;

    const generation = this.presentationResultsGeneration;
    this.act(this.api.command<PresentationResults>('PATCH', this.presentationResultsPath(id), {
      expectedVersionNo: current.settings.versionNo,
      resultsStopped: !current.settings.resultsStopped,
    }), this.copy.presentationResultsSaved, settings => {
      if (generation === this.presentationResultsGeneration) this.presentationResults.set({ state: 'ready', settings });
    }, false, error => {
      if (generation !== this.presentationResultsGeneration) return;
      if (isAccessLost(error)) {
        this.presentationResults.set({ state: 'failed' });
      } else {
        this.loadPresentationResults(id);
      }
    });
  }

  private presentationResultsPath(presentationId: string): string {
    return 'presentations/' + aqSegment(presentationId) + '/feedback-settings';
  }

  protected createPresentation(event: Event): void {
    event.preventDefault();
    const title = this.title().trim();
    const venue = this.venue().trim();
    const start = new Date(this.start());
    const end = new Date(this.end());
    if (!title || !Number.isFinite(start.getTime()) || !(start < end)) {
      this.failed.set(true);
      this.presentationFeedback.set('presentationInvalid');
      return;
    }
    this.act(this.api.command('POST', this.eventPath() + '/presentations', {
      schedule: { title, startAt: start.toISOString(), endAt: end.toISOString(), ...(venue ? { venue } : {}) },
    }), '', () => {
      this.presentationFeedback.set('presentationCreated');
      this.title.set('');
      this.venue.set('');
      this.start.set('');
      this.end.set('');
    }, true, () => this.presentationFeedback.set('presentationFailed'));
  }

  protected openParticipantEditor(presentation: Presentation['presentation'], trigger: HTMLButtonElement): void {
    const projectId = this.projectId();
    if (!this.data() || !projectId || this.busy() || this.presentationEdit() || this.participantPresentation()) return;
    this.participantTrigger = trigger;
    this.participantPresentation.set({ id: presentation.id, title: presentation.title, projectId });
  }

  protected closeParticipantEditor(restoreFocus = true): void {
    const trigger = this.participantTrigger;
    this.participantTrigger = null;
    this.participantPresentation.set(null);
    if (restoreFocus && trigger) {
      afterNextRender(() => {
        const destination = trigger.isConnected ? trigger : this.presentationHeading()?.nativeElement;
        destination?.focus();
      }, { injector: this.injector });
    }
  }

  protected participantAssignmentsSaved(): void {
    this.programReadiness.set(null);
    this.reloadPresentationLists(false);
  }

  protected beginPresentationEdit(source: Presentation, trigger?: HTMLButtonElement, mode: PresentationEdit['mode'] = 'edit'): void {
    if (this.busy() || !utcDateTime(source.presentation.startAt) || !utcDateTime(source.presentation.endAt)) return;
    if (trigger) this.presentationEditTrigger = trigger;
    const { title, venue, startAt, endAt } = source.presentation;
    const duplicateTitle = title + this.copy.presentationDuplicateSuffix;
    this.presentationConflict.set(false);
    this.presentationEdit.set({ source, mode,
      title: mode === 'duplicate' && duplicateTitle.length <= 200 ? duplicateTitle : title,
      venue: venue ?? '', start: utcDateTime(startAt), end: utcDateTime(endAt) });
    afterNextRender(() => this.presentationEditTitle()?.nativeElement.focus(), { injector: this.injector });
  }

  protected updatePresentationEdit(field: 'title' | 'venue' | 'start' | 'end', value: string): void {
    this.presentationEdit.update(edit => edit && { ...edit, [field]: value });
  }

  protected cancelPresentationEdit(restoreFocus = false): void {
    const trigger = this.presentationEditTrigger;
    this.presentationEditTrigger = null;
    this.presentationEdit.set(null);
    this.presentationConflict.set(false);
    if (restoreFocus) {
      afterNextRender(() => {
        const destination = trigger?.isConnected ? trigger : this.presentationHeading()?.nativeElement;
        destination?.focus();
      }, { injector: this.injector });
    }
  }

  protected reloadPresentationEdit(): void {
    const edit = this.presentationEdit();
    if (!edit || edit.mode !== 'edit') return;
    const id = edit.source.presentation.id;
    this.act(this.api.read<Presentation>(this.presentationPath(id)), '', result => {
      this.presentationFeedback.set('presentationReloaded');
      this.replacePresentation(result);
      this.beginPresentationEdit(result);
    }, false, error => this.handlePresentationEditError(error));
  }

  protected savePresentationEdit(event: Event): void {
    event.preventDefault();
    const edit = this.presentationEdit();
    if (!edit || this.busy() || this.presentationConflict()) return;
    const { id, startAt, endAt } = edit.source.presentation;
    const title = edit.title.trim();
    const venue = edit.venue.trim();
    const unchangedStart = edit.start === utcDateTime(startAt);
    const unchangedEnd = edit.end === utcDateTime(endAt);
    const start = new Date(unchangedStart ? startAt : edit.start + 'Z');
    const end = new Date(unchangedEnd ? endAt : edit.end + 'Z');
    if (!title || title.length > 200 || venue.length > 300 || !(start < end)) {
      this.failed.set(true);
      this.presentationFeedback.set('presentationInvalid');
      return;
    }
    const schedule = {
      title, venue: venue || null,
      startAt: unchangedStart ? startAt : start.toISOString(),
      endAt: unchangedEnd ? endAt : end.toISOString(),
    };
    const duplicate = edit.mode === 'duplicate';
    const request = duplicate
      ? this.api.command<Presentation>('POST', this.eventPath() + '/presentations', { schedule })
      : this.api.command<Presentation>('PATCH', this.presentationPath(id), { expectedVersionNo: edit.source.versionNo, schedule });
    this.act(request, '', () => {
      this.presentationFeedback.set(duplicate ? 'presentationDuplicated' : 'presentationSaved');
      this.cancelPresentationEdit();
      this.programReadiness.set(null);
      this.reloadPresentationLists();
    }, false, error => this.handlePresentationEditError(error, !duplicate));
  }

  private presentationPath(id: string): string {
    return this.eventPath() + '/presentations/' + aqSegment(id);
  }

  private replacePresentation(item: Presentation): void {
    const replace = (rows: Presentation[]) => rows.map(row => row.presentation.id === item.presentation.id ? item : row);
    this.presentations.items.update(replace);
    this.presentationSearchResults.items.update(replace);
  }

  private reloadPresentationLists(restoreFocus = true): void {
    this.presentations.loadFirst(this.api.read<Page<Presentation>>(this.eventPath() + '/presentations'),
      this.destroyRef, () => this.failed.set(true));
    if (this.data() && this.presentationSearch()) this.loadPresentationSearch();
    if (restoreFocus) afterNextRender(() => this.presentationHeading()?.nativeElement.focus(), { injector: this.injector });
  }

  private handlePresentationEditError(error: unknown, edit = true): void {
    if (isAccessLost(error)) {
      this.clearEventAccess();
      return;
    }
    const { httpStatus } = normalizeApiError(error);
    if (edit && httpStatus === 409) this.presentationConflict.set(true);
    this.presentationFeedback.set('presentationFailed');
  }

  protected rotateProgram(): void {
    const current = this.data();
    if (!current) return;
    this.act(this.api.command<{ entryRef: string }>('POST', this.eventPath() + '/program-code/rotate', {
      expectedVersionNo: current.versionNo,
    }), '一覧リンクを発行しました。', result => this.programCode.set(result.entryRef));
  }

  protected selectCampaign(id: string): void {
    this.campaignId.set(id);
    this.selectTarget('');
    this.targetPresentation.set('');
    this.commonVersion.set('');
    const campaign = this.campaigns.items().find(item => item.id === id);
    if (campaign) this.selectForm(campaign.formDefinitionId);
    this.reloadTargets(id);
  }

  protected selectTarget(id: string): void {
    if (id === this.targetId()) return;
    this.targetId.set(id);
    if (this.editingKind() === 'target') this.editQuestions('common');
  }

  private reloadTargets(id: string): void {
    this.incompatibleTargetPublication.set(false);
    const generation = ++this.targetGeneration;
    const selected = this.targetId();
    this.targets.reset();
    this.targetId.set('');
    if (!id) return;
    this.readPageWithSelected<Target>(this.targetsPath(id), selected, 'survey-targets/', target => target.campaignId === id)
      .pipe(takeUntilDestroyed(this.destroyRef)).subscribe({
        next: page => {
          if (generation !== this.targetGeneration) return;
          this.targets.replace(page);
          if (page.items.some(target => target.id === selected)) this.targetId.set(selected);
          else if (this.editingKind() === 'target') this.editQuestions('common');
        },
        error: () => {
          if (generation !== this.targetGeneration) return;
          if (this.editingKind() === 'target') this.editQuestions('common');
          this.failed.set(true);
        },
      });
  }

  protected targetsPath(id: string): string {
    return 'survey-campaigns/' + aqSegment(id) + '/targets';
  }

  private readPageWithSelected<T extends { id: string }>(path: string, selected: string, resourcePath: string,
                                                         belongsToScope: (item: T) => boolean): Observable<Page<T>> {
    return this.api.read<Page<T>>(path).pipe(switchMap(page => {
      if (!selected || page.items.some(item => item.id === selected)) return of(page);
      return this.api.read<T>(resourcePath + aqSegment(selected)).pipe(
        map(item => item.id === selected && belongsToScope(item) ? { ...page, items: [...page.items, item] } : page),
        catchError(error => {
          if (isAccessLost(error)) return of(page);
          throw error;
        }),
      );
    }));
  }

  protected downloadProgramQr(format: 'png' | 'svg' | 'pdf', layout?: string): void {
    if (!this.data()?.settings.programPublished) return;
    const params: Record<string, string> = { format };
    if (format === 'pdf' && layout === 'poster') params['layout'] = layout;
    this.act(this.api.download(this.eventPath() + '/program-code/qr-export', params),
      this.copy.programQrSaved, blob => this.saveQrBlob(blob, 'event-program-qr.' + format), false);
  }

  protected download(format: 'pdf' | 'png' | 'svg', layout?: string): void {
    const campaign = this.campaignId();
    const targetId = this.targetId();
    if (!campaign || (format !== 'pdf' && !this.selectedTarget())) return;
    const params: Record<string, string> = format === 'pdf' ? { format } : { format, targetId };
    if (format === 'pdf' && layout === 'poster') params['layout'] = layout;
    this.act(this.api.download('survey-campaigns/' + aqSegment(campaign) + '/qr-export', params),
      'QR資料を保存しました。', blob => this.saveQrBlob(blob, 'presentation-qr.' + format), false);
  }

  private saveQrBlob(blob: Blob, fileName: string): void {
    const url = URL.createObjectURL(blob);
    const link = document.createElement('a');
    link.href = url;
    link.download = fileName;
    link.click();
    setTimeout(() => URL.revokeObjectURL(url), 1000);
  }

  protected approve(approval: Approval): void {
    this.act(this.api.command('POST', 'feedback-invitations/' + aqSegment(approval.invitation.id) + '/approve', {
      expectedVersionNo: approval.invitation.versionNo,
    }), '閲覧招待を承認しました。');
  }

  protected upload(event: Event): void {
    const file = (event.target as HTMLInputElement).files?.[0];
    if (!file) return;
    const body = new FormData();
    body.append('file', file);
    this.preview.set(null);
    this.act(this.api.command<Preview>('POST', this.eventPath() + '/presentations/import-preview', body),
      'プレビューを作成しました。', result => {
        this.previewKey = createCryptographicUuid();
        this.preview.set(result);
      }, false);
  }

  protected commitImport(): void {
    const preview = this.preview();
    if (!preview?.expectedSourceVersions?.length || preview.diagnostics.length || !preview.proposedAssignments.length) return;
    const confirmedAssignments = preview.proposedAssignments.map(row => row.personRef
      ? { row: row.row, assignment: { role: row.role, personRef: row.personRef } }
      : { row: row.row, pendingPresenter: { pendingRosterRef: row.pendingRosterRef } });
    this.act(this.api.command('POST', this.eventPath() + '/presentations/import-commit', {
      previewRef: preview.previewRef,
      confirmedAssignments,
      expectedSourceVersions: preview.expectedSourceVersions,
    }, this.previewKey), '名簿を取り込みました。', () => this.preview.set(null));
  }

  protected createForm(event: Event): void {
    event.preventDefault();
    const title = this.formTitle().trim();
    const scopeId = this.projectId();
    const template = this.standardTemplateVersion();
    if (!title || !scopeId) return;
    this.act(this.api.command<{ id: string; versionNo: number }>('POST', 'forms', surveyFormCreateBody('project', scopeId, title, template)), '共通フォームを追加しました。', created => {
      this.formTitle.set('');
      this.standardTemplateVersion.set('');
      if (template) {
        this.forms.replace({
          items: [...this.forms.items().filter(form => form.id !== created.id), { id: created.id, title, versionNo: created.versionNo }],
          nextCursor: this.forms.nextCursor(),
        });
      }
      this.selectForm(created.id);
      if (template) this.loadQuestionDraft();
    }, !template);
  }

  protected selectForm(id: string): void {
    const generation = ++this.formGeneration;
    this.copyFormTitle.set(null);
    this.loadedCommonVersionId.set('');
    if (id !== this.formId()) this.commonVersion.set('');
    this.formId.set(id);
    this.clearQuestionDraft();
    this.versions.reset();
    this.questionComparisonSource.set(null);
    this.resetQuestionHistory([]);
    this.previousFields.set([]);
    this.compatibleCorrection.set(false);
    this.editingKind.set('common');
    if (!id) return;
    this.api.read<Page<QuestionVersion>>(this.versionsPath(id))
      .pipe(takeUntilDestroyed(this.destroyRef)).subscribe({
        next: page => {
          if (generation === this.formGeneration) this.versions.replace(page);
        },
        error: () => {
          if (generation === this.formGeneration) this.failed.set(true);
        },
      });
  }

  protected versionsPath(id: string): string {
    return 'forms/' + aqSegment(id) + '/versions';
  }

  protected loadVersion(id: string): void {
    const form = this.formId();
    this.copyFormTitle.set(null);
    this.loadedCommonVersionId.set('');
    const selectedVersion = this.versions.items().find(item => item.id === id && item.state === 'published');
    if (!form || !selectedVersion) return;
    const formGeneration = this.formGeneration;
    this.cancelQuestionAutosave();
    this.act(this.api.read<{ fields: SurveyField[] }>('forms/' + aqSegment(form) + '/versions/' + aqSegment(id)),
      '公開版を読み込みました。', version => {
        if (formGeneration !== this.formGeneration) return;
        this.loadedCommonVersionId.set(id);
        this.editingKind.set('common');
        this.resetQuestionHistory(version.fields);
        this.previousFields.set(version.fields);
        const summary = this.versions.items().find(item => item.id === id);
        if (summary) this.questionComparisonSource.set({ id: summary.id, versionNo: summary.versionNo, fields: version.fields });
        this.compatibleCorrection.set(false);
        if (this.questionDraftRevision > 0) this.markDraftEdited(false);
      }, false);
  }

  protected duplicateForm(event: Event): void {
    event.preventDefault();
    const title = this.copyFormTitle()?.trim();
    const scopeId = this.projectId();
    const formId = this.formId();
    const versionId = this.loadedCommonVersionId();
    if (!title || title.length > 200 || !scopeId || !formId || this.editingKind() !== 'common' ||
        !this.versions.items().some(version => version.id === versionId && version.state === 'published')) return;

    this.act(this.api.command<{ id: string; versionNo: number }>('POST', 'forms', {
      owner: { scopeType: 'project', scopeId }, purpose: 'survey', title, copyFrom: { formId, versionId },
    }), this.copy.formDuplicated, created => {
      this.forms.replace({
        items: [...this.forms.items().filter(form => form.id !== created.id), { id: created.id, title, versionNo: created.versionNo }],
        nextCursor: this.forms.nextCursor(),
      });
      this.selectForm(created.id);
      this.loadQuestionDraft();
    }, false);
  }

  protected addField(event: Event): void {
    event.preventDefault();
    const label = this.questionLabel().trim();
    const type = this.questionKind();
    const options = this.options().split('\n').map(value => value.trim()).filter(Boolean);
    const choice = type === 'singleChoice' || type === 'multipleChoice';
    if (!label || (choice && options.length === 0)) {
      this.failed.set(true);
      return;
    }
    this.updateQuestions(fields => [...fields, {
      fieldKey: createCryptographicUuid(), label, type, required: this.questionRequired(),
      ...(choice ? { options: options.map(value => ({ optionKey: createCryptographicUuid(), label: value })) } : {}),
      ...(type === 'scale' ? { constraints: { minimum: 1, maximum: 5, step: 1 } } : {}),
    }]);
    this.questionLabel.set('');
    this.options.set('');
  }

  protected renameField(key: string, label: string): void {
    this.updateQuestions(items => items.map(item =>
      item.fieldKey === key && item.label !== label ? { ...item, label } : item));
  }

  protected setQuestionSetting(fieldKey: string, change: AqQuestionSettingChange): void {
    if (this.busy()) return;
    this.updateQuestions(fields => fields.map(field => field.fieldKey === fieldKey ? applyQuestionSetting(field, change) : field));
  }

  protected translateField(key: string, locale: AppLocale, label: string): void {
    if (this.busy()) return;
    this.updateQuestions(fields => fields.map(field => {
      if (field.fieldKey !== key) return field;
      const constraints = { ...field.constraints };
      const translated = updateLabelTranslation(constraints.labelTranslations, locale, label);
      if (translated) constraints.labelTranslations = translated;
      else delete constraints.labelTranslations;
      return { ...field, constraints: Object.keys(constraints).length ? constraints : undefined };
    }));
  }

  protected setChoiceOrder(key: string, enabled: boolean): void {
    if (this.busy()) return;
    this.updateQuestions(fields => fields.map(field => {
      if (field.fieldKey !== key || !this.isChoiceField(field)) return field;
      const constraints = { ...field.constraints };
      if (enabled) constraints.choiceOrderVersion = currentSurveyOrderAlgorithmVersion;
      else delete constraints.choiceOrderVersion;
      return { ...field, constraints: Object.keys(constraints).length ? constraints : undefined };
    }));
  }

  protected duplicateField(key: string): void {
    if (this.busy()) return;
    this.updateQuestions(fields => {
      const index = fields.findIndex(field => field.fieldKey === key);
      if (index < 0) return fields;
      const field = fields[index];
      const duplicate: SurveyField = {
        ...field,
        fieldKey: createCryptographicUuid(),
        ...(field.options ? {
          options: field.options.map(option => ({ ...option, optionKey: createCryptographicUuid() })),
        } : {}),
        ...(field.constraints ? { constraints: { ...field.constraints } } : {}),
      };
      return [...fields.slice(0, index + 1), duplicate, ...fields.slice(index + 1)];
    });
  }

  protected renameOption(fieldKey: string, optionKey: string, label: string): void {
    this.updateOptions(fieldKey, options =>
      options.map(option => option.optionKey === optionKey && option.label !== label ? { ...option, label } : option));
  }

  protected translateOption(fieldKey: string, optionKey: string, locale: AppLocale, label: string): void {
    this.updateOptions(fieldKey, options => options.map(option => option.optionKey === optionKey ? {
      ...option, labelTranslations: updateLabelTranslation(option.labelTranslations, locale, label),
    } : option));
  }

  protected isChoiceField(field: SurveyField): boolean {
    return field.type === 'singleChoice' || field.type === 'multipleChoice';
  }

  protected addOption(fieldKey: string): void {
    this.updateOptions(fieldKey, options => [...options, { optionKey: createCryptographicUuid(), label: '' }]);
  }

  protected canRemoveOption(field: SurveyField): boolean {
    const remaining = (field.options?.length ?? 0) - 1;
    return remaining >= Math.max(1, field.constraints?.minChoices ?? 0, field.constraints?.maxChoices ?? 0);
  }

  protected removeOption(fieldKey: string, optionKey: string): void {
    this.updateOptions(fieldKey, (options, field) => this.canRemoveOption(field)
      ? options.filter(option => option.optionKey !== optionKey) : options);
  }

  protected moveOption(fieldKey: string, optionKey: string, offset: -1 | 1,
                       trigger: HTMLButtonElement, opposite: HTMLButtonElement): void {
    this.updateOptions(fieldKey, options => {
      const index = options.findIndex(option => option.optionKey === optionKey);
      return reordered(options, index, index + offset);
    });
    this.restoreReorderFocus(trigger, opposite);
  }

  protected dropOption(fieldKey: string,
                       event: CdkDragDrop<NonNullable<SurveyField['options']>, NonNullable<SurveyField['options']>, string>): void {
    if (event.previousContainer !== event.container) return;
    this.updateOptions(fieldKey, options =>
      reordered(options, options.findIndex(option => option.optionKey === event.item.data), event.currentIndex));
  }

  private updateOptions(fieldKey: string, update: (options: NonNullable<SurveyField['options']>, field: SurveyField) =>
    NonNullable<SurveyField['options']>): void {
    if (this.busy()) return;
    this.updateQuestions(fields => fields.map(field => {
      if (field.fieldKey !== fieldKey || !this.isChoiceField(field)) return field;
      const current = field.options ?? [];
      const next = update(current, field);
      return next.length === current.length && next.every((option, index) => option === current[index])
        ? field : { ...field, options: next };
    }));
  }

  protected removeField(key: string): void {
    this.updateQuestions(items => items.filter(item => item.fieldKey !== key));
  }

  protected moveField(key: string, offset: -1 | 1, trigger: HTMLButtonElement, opposite: HTMLButtonElement): void {
    this.updateQuestions(items => {
      const index = items.findIndex(item => item.fieldKey === key);
      return reordered(items, index, index + offset);
    });
    this.restoreReorderFocus(trigger, opposite);
  }

  private restoreReorderFocus(trigger: HTMLButtonElement, opposite: HTMLButtonElement): void {
    const document = trigger.ownerDocument;
    if (document.activeElement !== trigger) return;
    afterNextRender(() => {
      const destination = trigger.disabled ? opposite : trigger;
      if (destination.isConnected && !destination.disabled &&
          (document.activeElement === trigger || document.activeElement === document.body)) {
        destination.focus();
      }
    }, { injector: this.injector });
  }

  protected dropField(event: CdkDragDrop<SurveyField[], SurveyField[], string>): void {
    if (event.previousContainer !== event.container) return;
    this.updateQuestions(items =>
      reordered(items, items.findIndex(item => item.fieldKey === event.item.data), event.currentIndex));
  }

  protected undoQuestionEdit(): void {
    const undo = this.questionUndo();
    const previous = undo.at(-1);
    if (this.busy() || !previous) return;
    this.questionRedo.update(redo => [...redo, this.fields()]);
    this.questionUndo.set(undo.slice(0, -1));
    this.fields.set(previous);
    this.markDraftEdited();
  }

  protected redoQuestionEdit(): void {
    const redo = this.questionRedo();
    const next = redo.at(-1);
    if (this.busy() || !next) return;
    this.questionUndo.update(undo => [...undo, this.fields()]);
    this.questionRedo.set(redo.slice(0, -1));
    this.fields.set(next);
    this.markDraftEdited();
  }

  private updateQuestions(update: (fields: SurveyField[]) => SurveyField[]): void {
    if (this.busy()) return;
    const current = this.fields();
    const next = update(current);
    if (next.length === current.length && next.every((field, index) => field === current[index])) return;
    this.questionUndo.update(undo => [...undo.slice(-(QUESTION_HISTORY_LIMIT - 1)), current]);
    this.questionRedo.set([]);
    this.fields.set(next);
    this.markDraftEdited();
  }

  private markDraftEdited(autosave = true): void {
    this.incompatibleTargetPublication.set(false);
    const status = this.questionDraftStatus();
    if (status === 'conflict' || status === 'failed') return;
    this.questionDraftStatus.set('unsaved');
    if (autosave && this.questionDraftRevision > 0) this.scheduleQuestionAutosave();
  }

  private scheduleQuestionAutosave(): void {
    this.cancelQuestionAutosave();
    this.questionAutosaveTimer = setTimeout(() => {
      this.questionAutosaveTimer = undefined;
      if (this.questionDraftStatus() !== 'unsaved') return;
      if (this.busy() || this.questionDraftRefreshing()) this.scheduleQuestionAutosave();
      else this.saveQuestionDraft();
    }, QUESTION_AUTOSAVE_DELAY_MS);
  }

  private cancelQuestionAutosave(): void {
    clearTimeout(this.questionAutosaveTimer);
    this.questionAutosaveTimer = undefined;
  }

  private resetQuestionHistory(fields: SurveyField[]): void {
    this.questionUndo.set([]);
    this.questionRedo.set([]);
    this.fields.set(fields);
  }

  protected focusSection(heading: HTMLElement): void {
    heading.focus();
  }

  protected editQuestions(kind: 'common' | 'target'): void {
    this.copyFormTitle.set(null);
    this.loadedCommonVersionId.set('');
    this.targetVersions.reset();
    this.editingKind.set(kind);
    this.clearQuestionDraft();
    this.questionComparisonSource.set(null);
    this.resetQuestionHistory([]);
    this.previousFields.set([]);
    this.compatibleCorrection.set(false);
    this.versionReason.set('');
    if (kind !== 'target' || !this.targetId()) return;
    const target = this.targetId();
    const path = 'survey-targets/' + aqSegment(target) + '/question-set-versions';
    this.api.read<Page<QuestionVersion>>(path, { pageSize: '100' }).pipe(takeUntilDestroyed(this.destroyRef)).subscribe({
      next: page => {
        if (this.editingKind() !== 'target' || this.targetId() !== target) return;
        this.targetVersions.replace(page);
        const latest = [...page.items].sort((left, right) => right.versionNo - left.versionNo)[0];
        if (!latest) return;
        this.act(this.api.read<{ fields: SurveyField[] }>(path + '/' + aqSegment(latest.id)),
          '発表の設問を読み込みました。', version => {
            if (this.editingKind() === 'target' && this.targetId() === target) {
              this.resetQuestionHistory(version.fields);
              this.previousFields.set(version.fields);
              this.questionComparisonSource.set({ id: latest.id, versionNo: latest.versionNo, fields: version.fields });
              this.compatibleCorrection.set(false);
            }
          }, false);
      },
      error: () => this.failed.set(true),
    });
  }

  protected compareQuestionVersion(versionId: string): void {
    if (!versionId) {
      this.questionComparisonSource.set(null);
      return;
    }

    const kind = this.editingKind();
    const ownerId = kind === 'common' ? this.formId() : this.targetId();
    const summary = this.questionVersions().items().find(version =>
      version.id === versionId && version.state === 'published');
    if (this.busy() || !ownerId || !summary) return;

    const formGeneration = this.formGeneration;
    const targetGeneration = this.targetGeneration;
    const path = kind === 'common' ? this.versionsPath(ownerId)
      : 'survey-targets/' + aqSegment(ownerId) + '/question-set-versions';
    const currentScope = () => this.editingKind() === kind &&
      (kind === 'common' ? this.formGeneration === formGeneration : this.targetGeneration === targetGeneration);
    this.questionComparisonSource.set(null);
    this.act(this.api.read<{ fields: SurveyField[] }>(path + '/' + aqSegment(versionId)),
      this.copy.comparisonLoaded, version => {
        if (currentScope()) {
          this.questionComparisonSource.set({ id: summary.id, versionNo: summary.versionNo, fields: version.fields });
        }
      }, false);
  }

  protected reviewDraftConflict(): void {
    const path = this.currentQuestionDraftPath();
    if (!path || this.busy() || this.questionDraftStatus() !== 'conflict') return;
    const generation = this.generation;
    const formGeneration = this.formGeneration;
    const targetGeneration = this.targetGeneration;
    const current = () => formGeneration === this.formGeneration && targetGeneration === this.targetGeneration
      && path === this.currentQuestionDraftPath() && this.questionDraftStatus() === 'conflict';
    this.busy.set(true);
    this.conflictReview.set(null);
    this.conflictReviewFailed.set(false);
    this.api.read<QuestionDraft>(path).pipe(takeUntilDestroyed(this.destroyRef)).subscribe({
      next: draft => {
        if (generation !== this.generation) return;
        this.busy.set(false);
        if (current()) this.conflictReview.set(draft);
      },
      error: () => {
        if (generation !== this.generation) return;
        this.busy.set(false);
        if (current()) this.conflictReviewFailed.set(true);
      },
    });
  }

  protected loadMoreRestorationVersions(): void {
    const targetId = this.targetId();
    if (this.editingKind() === 'target' && targetId) {
      this.loadMore(this.targetVersions, 'survey-targets/' + aqSegment(targetId) + '/question-set-versions');
    }
  }

  protected restoreQuestionDraft(): void {
    const path = this.currentQuestionDraftPath();
    const versionId = this.restorationVersionId();
    if (!path || this.busy() || this.questionDraftStatus() === 'unsaved' ||
        !this.questionVersions().items().some(version => version.id === versionId && version.state === 'published')) return;

    const operation = this.api.command<QuestionDraft>('PUT', path, {
      expectedVersionNo: 0, restoreFromVersionId: versionId,
    });
    this.writeQuestionDraftStatus(path, 'saving', operation, draft => {
      this.resetQuestionHistory(draft.questions.map(question => question.field));
      this.compatibleCorrection.set(false);
      this.questionDraftStatus.set('loaded');
    }, 'restore-conflict');
  }

  protected canArchiveQuestionDraft(): boolean {
    return this.questionDraftArchiveEnabled() && this.questionDraftRevision > 0 &&
      this.questionDraftPath === this.currentQuestionDraftPath() &&
      this.questionDraftStatus() !== 'unsaved';
  }

  protected toggleQuestionDraftArchiveConfirmation(): void {
    if (this.busy() || !this.canArchiveQuestionDraft()) return;
    this.draftArchiveRevision.update(pending => pending === null ? this.questionDraftRevision : null);
  }

  protected archiveQuestionDraft(): void {
    const path = this.currentQuestionDraftPath();
    const expectedVersionNo = this.draftArchiveRevision();
    if (this.busy() || expectedVersionNo === null || !this.canArchiveQuestionDraft()) return;
    this.writeQuestionDraftStatus(path, 'saving', this.api.command<QuestionDraft>('PUT', path, {
      expectedVersionNo, archive: true,
    }), () => {
      this.resetQuestionHistory([]);
      this.compatibleCorrection.set(false);
      this.questionDraftStatus.set('archived');
    });
  }

  protected loadQuestionDraft(): void {
    const path = this.currentQuestionDraftPath();
    if (!path || this.busy()) return;
    this.writeQuestionDraftStatus(path, 'loading', this.api.read<QuestionDraft>(path), draft => {
      if (!draft.revision) {
        this.questionDraftStatus.set('missing');
        return;
      }

      this.resetQuestionHistory(draft.questions.map(question => question.field));
      this.questionDraftStatus.set('loaded');
    });
  }

  private async refreshOpenedQuestionDraft(): Promise<void> {
    const path = this.currentQuestionDraftPath();
    if (!path || path !== this.questionDraftPath || this.questionDraftRevision === 0 || this.questionDraftRefreshing()) return;

    const generation = this.generation;
    const draftGeneration = this.questionDraftGeneration;
    const targetGeneration = this.targetGeneration;
    const writeGeneration = this.questionDraftWriteGeneration;
    const startedDuringWrite = this.questionDraftStatus() === 'saving' || this.questionDraftStatus() === 'loading';
    const current = () => generation === this.generation && draftGeneration === this.questionDraftGeneration
      && targetGeneration === this.targetGeneration
      && path === this.currentQuestionDraftPath();

    this.questionDraftRefreshing.set(true);
    try {
      const draft = await firstValueFrom(this.api.read<QuestionDraft>(path).pipe(takeUntilDestroyed(this.destroyRef)),
        { defaultValue: undefined });
      if (!draft || !current() || startedDuringWrite || writeGeneration !== this.questionDraftWriteGeneration ||
          draft.revision <= this.questionDraftRevision) return;

      const status = this.questionDraftStatus();
      this.cancelQuestionAutosave();
      if (status !== 'saved' && status !== 'loaded') {
        this.conflictReview.set(null);
        this.conflictReviewFailed.set(false);
        this.questionDraftStatus.set('conflict');
        return;
      }

      this.incompatibleTargetPublication.set(false);
      this.questionDraftRevision = draft.revision;
      this.draftQuestions = draft.questions;
      this.resetQuestionHistory(draft.questions.map(question => question.field));
      this.questionDraftStatus.set('loaded');
    } catch (error) {
      if (!current()) return;
      if (!isAccessLost(error)) throw error;
      this.failed.set(true);
      this.clearEventAccess();
    } finally {
      if (draftGeneration === this.questionDraftGeneration) this.questionDraftRefreshing.set(false);
    }
  }

  protected saveQuestionDraft(): void {
    const path = this.currentQuestionDraftPath();
    if (!path || this.busy()) return;
    const fields = this.fields();
    const expectedVersionNo = this.questionDraftPath === path ? this.questionDraftRevision : 0;
    const singleChange = expectedVersionNo > 0 ? this.singleDraftQuestionChange(fields) : undefined;
    const operation = singleChange
      ? this.api.command<QuestionDraft>('PATCH', path + '/questions', singleChange)
      : this.api.command<QuestionDraft>('PUT', path, { expectedVersionNo, fields });

    this.writeQuestionDraftStatus(path, 'saving', operation, draft => {
      const persisted = draft.questions.map(question => question.field);
      if (persisted.length !== fields.length || persisted.some((field, index) => !sameQuestion(field, fields[index]))) {
        this.resetQuestionHistory(persisted);
      }

      this.questionDraftStatus.set('saved');
    });
  }

  private singleDraftQuestionChange(fields: SurveyField[]): { expectedVersionNo: number; field: SurveyField } | undefined {
    if (fields.length !== this.draftQuestions.length ||
        fields.some((field, index) => field.fieldKey !== this.draftQuestions[index].field.fieldKey)) return undefined;
    const changes = fields.filter((field, index) => !sameQuestion(this.draftQuestions[index].field, field));
    if (changes.length !== 1) return undefined;

    const field = changes[0];
    return { expectedVersionNo: this.draftQuestions.find(question => question.field.fieldKey === field.fieldKey)!.versionNo, field };
  }

  private writeQuestionDraftStatus(path: string, pending: 'saving' | 'loading',
                                   operation: Observable<QuestionDraft>, apply: (draft: QuestionDraft) => void,
                                   conflictStatus: 'conflict' | 'restore-conflict' = 'conflict'): void {
    const generation = this.generation;
    const formGeneration = this.formGeneration;
    const targetGeneration = this.targetGeneration;
    ++this.questionDraftWriteGeneration;
    this.draftArchiveRevision.set(null);
    const current = () => generation === this.generation && formGeneration === this.formGeneration
      && targetGeneration === this.targetGeneration && path === this.currentQuestionDraftPath();

    this.cancelQuestionAutosave();
    this.incompatibleTargetPublication.set(false);
    this.conflictReview.set(null);
    this.conflictReviewFailed.set(false);
    this.busy.set(true);
    this.questionDraftStatus.set(pending);
    operation.pipe(takeUntilDestroyed(this.destroyRef)).subscribe({
      next: draft => {
        if (generation !== this.generation) return;
        this.busy.set(false);
        if (!current()) return;
        this.questionDraftPath = path;
        this.questionDraftRevision = draft.revision;
        this.questionDraftArchiveEnabled.set(draft.archiveEnabled === true);
        this.draftQuestions = draft.questions;
        apply(draft);
      },
      error: failure => {
        if (generation !== this.generation) return;
        this.busy.set(false);
        if (!current()) return;
        const conflict = normalizeApiError(failure).httpStatus === 409;
        this.questionDraftStatus.set(conflict ? conflictStatus : 'failed');
      },
    });
  }

  private currentQuestionDraftPath(): string {
    const common = this.editingKind() === 'common';
    const id = common ? this.formId() : this.targetId();
    return id ? `${common ? 'forms' : 'survey-targets'}/${aqSegment(id)}/question-draft` : '';
  }

  private clearQuestionDraft(): void {
    this.incompatibleTargetPublication.set(false);
    ++this.questionDraftGeneration;
    this.questionDraftRefreshing.set(false);
    this.cancelQuestionAutosave();
    this.questionDraftPath = '';
    this.restorationVersionId.set('');
    this.draftArchiveRevision.set(null);
    this.questionDraftRevision = 0;
    this.questionDraftArchiveEnabled.set(false);
    this.draftQuestions = [];
    this.conflictReview.set(null);
    this.conflictReviewFailed.set(false);
    this.questionDraftStatus.set(null);
  }

  protected draftReviewPending(): boolean {
    const status = this.questionDraftStatus();
    return this.questionDraftRefreshing() || status === 'conflict' || status === 'restore-conflict' ||
      (this.questionDraftRevision > 0 && status !== 'saved' && status !== 'loaded');
  }

  protected targetPublicationConfirmationAvailable(): boolean {
    return this.editingKind() === 'target' && this.questionDraftRevision > 0 &&
      this.questionDraftPath === this.currentQuestionDraftPath() && !this.draftReviewPending() && !this.compatibleCorrection() && this.versionReason().trim().length > 0;
  }

  protected publishQuestions(kind: 'common' | 'target'): void {
    if (kind !== this.editingKind() || this.draftReviewPending()) return;
    const form = this.forms.items().find(item => item.id === this.formId());
    const target = this.targets.items().find(item => item.id === this.targetId());
    const version = kind === 'common' ? form?.versionNo : target?.versionNo;
    if (!version || this.invalidQuestionLabels() || this.invalidQuestionSettings()) return;
    const path = kind === 'common' ? 'forms/' + aqSegment(form!.id) + '/versions'
      : 'survey-targets/' + aqSegment(target!.id) + '/question-set-versions';
    if (this.invalidCorrection()) return;
    const reason = this.versionReason().trim();
    const confirmReplacement = this.targetPublicationConfirmationAvailable() && this.incompatibleTargetPublication();
    this.incompatibleTargetPublication.set(false);
    const compatibility = this.previousFields().map(({ fieldKey }) => ({ previousFieldKey: fieldKey, fieldKey }));
    this.act(this.api.command('POST', path, {
      expectedVersionNo: version, action: 'publish',
      ...(this.questionDraftRevision > 0
        ? { expectedDraftRevision: this.questionDraftRevision }
        : { fields: this.fields() }),
      ...(reason ? { changeReason: reason } : {}),
      ...(this.compatibleCorrection() ? { compatibility } : {}),
      ...(confirmReplacement ? { acceptIncompatiblePublication: true } : {}),
    }), '設問の版を公開しました。', () => {
      if (kind === 'common') this.selectForm(this.formId());
      else {
        const published = this.fields();
        this.resetQuestionHistory(published);
        this.clearQuestionDraft();
        this.questionComparisonSource.set(null);
        this.previousFields.set(published);
        this.compatibleCorrection.set(false);
      }
      this.versionReason.set('');
    });
  }

  protected createCampaign(): void {
    if (!this.formId()) return;
    this.act(this.api.command<Campaign>('POST', this.eventPath() + '/survey-campaigns', {
      formDefinitionId: this.formId(), policyRef: this.id,
    }), 'アンケートを作成しました。', result => this.campaignId.set(result.id));
  }

  protected publishCampaign(): void {
    const campaign = this.campaigns.items().find(item => item.id === this.campaignId());
    if (!campaign) return;
    this.act(this.api.command('PATCH', 'survey-campaigns/' + aqSegment(campaign.id), {
      expectedVersionNo: campaign.versionNo, enabled: true, published: true,
    }), 'アンケートを公開しました。');
  }

  protected saveResponseLimit(event: Event, path: 'survey-campaigns' | 'survey-targets',
    scope: Campaign | Target, value: string): void {
    event.preventDefault();
    if (this.busy() || !scope.responseCapacity?.historyReconciled) return;
    const limit = value === '' ? null : Number(value);
    if (limit !== null && (!Number.isSafeInteger(limit) || limit < 0)) {
      this.failed.set(true);
      return;
    }
    this.act(this.api.command('PATCH', path + '/' + aqSegment(scope.id), {
      expectedVersionNo: scope.versionNo, responseCapacity: { limit },
    }), this.copy.responseLimitSaved);
  }

  protected updateTargetSettings(target: Target, settings: Partial<Pick<Target['settings'],
    'receptionStopped' | 'resultsStopped' | 'requiresConfirmation'>>): void {
    this.act(this.api.command('PATCH', 'survey-targets/' + aqSegment(target.id), {
      expectedVersionNo: target.versionNo, ...settings,
    }), this.copy.targetSettingsSaved);
  }

  protected createTarget(): void {
    if (!this.campaignId() || !this.targetPresentation() || !this.commonVersion()) return;
    this.targetDescriptionError.set(false);
    this.act(this.api.command<Target>('POST', 'survey-campaigns/' + aqSegment(this.campaignId()) + '/targets', {
      presentationId: this.targetPresentation(), commonVersionId: this.commonVersion(),
      settings: { enabled: true, resultsStopped: false },
      ...(this.targetTheme() ? { publicThemePreset: this.targetTheme() } : {}),
      ...(this.targetDescription().trim() ? { publicDescriptionMarkdown: this.targetDescription() } : {}),
    }), '発表にアンケートを割り当てました。', result => {
      this.targetDescription.set('');
      this.targetTheme.set('');
      this.selectTarget(result.id);
    }, true, error => {
      if (normalizeApiError(error).target === 'publicDescriptionMarkdown')
        this.targetDescriptionError.set(true);
    });
  }

  protected rotateTarget(): void {
    const target = this.targets.items().find(item => item.id === this.targetId());
    if (!target) return;
    this.act(this.api.command('POST', 'survey-targets/' + aqSegment(target.id) + '/public-code/rotate', {
      expectedVersionNo: target.versionNo,
    }), '回答リンクを発行しました。');
  }

  protected programHasTarget(): boolean {
    return this.data()?.settings.programTargets.some(entry => entry.targetId === this.targetId()) ?? false;
  }

  protected setProgramTarget(include: boolean): void {
    const target = this.targets.items().find(item => item.id === this.targetId());
    const event = this.data();
    if (!target || !event || this.programHasTarget() === include) return;
    const programTargets = event.settings.programTargets.filter(entry => entry.presentationId !== target.presentationId);
    if (include) programTargets.push({ presentationId: target.presentationId, targetId: target.id });
    this.act(this.api.command('PATCH', this.eventPath() + '/feedback-settings', {
      expectedVersionNo: event.versionNo, programTargets,
    }), include ? this.copy.programTargetAdded : this.copy.programTargetRemoved,
    undefined, true, error => this.handleProgramError(error));
  }

  private handleProgramError(error: unknown): void {
    if (isAccessLost(error)) this.clearEventAccess();
  }

  protected presentationTitle(id: string): string {
    return this.presentations.items().find(row => row.presentation.id === id)?.presentation.title ?? '発表';
  }

  protected campaignQrHistoryPath(): string {
    return 'survey-campaigns/' + aqSegment(this.campaignId()) + '/qr-history';
  }

  protected eventPath(): string {
    return 'events/' + aqSegment(this.id);
  }

  private act<T>(action: Observable<T>, message: string, done?: (result: T) => void, reload = true,
                 onError?: (error: unknown) => void): void {
    if (this.busy()) return;
    const generation = this.generation;
    this.busy.set(true);
    this.failed.set(false);
    this.outcome.set('');
    this.presentationFeedback.set(null);
    action.pipe(takeUntilDestroyed(this.destroyRef)).subscribe({
      next: result => {
        if (generation !== this.generation) return;
        this.busy.set(false);
        this.outcome.set(message);
        done?.(result);
        if (reload) this.load();
      },
      error: error => {
        if (generation !== this.generation) return;
        this.busy.set(false);
        this.failed.set(true);
        onError?.(error);
      },
    });
  }
}


@Component({
  imports: [RouterLink, DatePipe, AqWorkspaceSurveyLink],
  styleUrl: './aq-page.css',
  template: `
    <section class="aq-page" lang="ja">
      <a routerLink="/aq/feedback">発表一覧へ</a>
      <h1>運営する発表イベント</h1>
      @if (workspaceSelection().workspaceId; as workspaceId) {
        <app-aq-workspace-survey-link [workspaceId]="workspaceId" />
      }
      @if (busy()) { <p role="status">読み込み中…</p> }
      @if (failed()) {
        <p role="alert">イベント一覧を読み込めませんでした。</p>
        <button type="button" (click)="load(1)">再読み込み</button>
      }
      <ul class="aq-list">
        @for (event of items(); track event.id) {
          <li>
            <a [routerLink]="['/aq/manage', event.id]">{{ event.title }}</a>
            <p><time [attr.datetime]="event.startsAt">{{ event.startsAt | date:'medium' }}</time></p>
          </li>
        } @empty {
          @if (!busy() && !failed()) { <li>このページに対象のイベントはありません。</li> }
        }
      </ul>
      @if (page() > 1) {
        <button type="button" [disabled]="busy()" (click)="load(page() - 1)">前のページ</button>
      }
      @if (next()) {
        <button type="button" [disabled]="busy()" (click)="load(page() + 1)">次のページ</button>
      }
    </section>
  `,
})
export class AqManagementIndex {
  protected readonly workspaceSelection = inject(WorkspaceSelectionFacade).selection;
  private readonly api = inject(AqApi);
  private readonly destroyRef = inject(DestroyRef);
  protected readonly items = signal<ManageableEventCandidate[]>([]);
  protected readonly busy = signal(false);
  protected readonly failed = signal(false);
  protected readonly page = signal(1);
  protected readonly next = signal(false);

  constructor() {
    this.load(1);
  }

  protected load(page: number): void {
    if (this.busy()) return;
    this.busy.set(true);
    this.failed.set(false);
    this.api.events(page).pipe(takeUntilDestroyed(this.destroyRef)).subscribe({
      next: result => {
        this.items.set(result.items.filter(item => item.relatedScope.projectId));
        this.next.set(page * 25 < result.totalCount);
        this.page.set(page);
        this.busy.set(false);
      },
      error: () => {
        this.items.set([]);
        this.failed.set(true);
        this.busy.set(false);
      },
    });
  }
}
