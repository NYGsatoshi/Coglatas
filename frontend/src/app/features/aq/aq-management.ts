import { DatePipe } from '@angular/common';
import { afterNextRender, Component, computed, DestroyRef, ElementRef, inject, Injector, signal, viewChild } from '@angular/core';
import { takeUntilDestroyed } from '@angular/core/rxjs-interop';
import { ActivatedRoute, RouterLink } from '@angular/router';
import { catchError, distinctUntilChanged, forkJoin, map, Observable, of, switchMap } from 'rxjs';
import { AqApi, ManageableEventCandidate, Page, SurveyField, aqSegment } from './aq-api';
import { normalizeApiError } from '../../core/api/api-error.adapter';
import { createCryptographicUuid } from '../../core/security/client-id';
import { AQ_WORKSPACE_COPY } from './aq-workspace-copy';

interface EventSettings {
  nameMode: 'anonymous' | 'optionalName' | 'requiredName';
  accountBindingAllowed: boolean;
  publicFields: string[];
  programTargets: { presentationId: string; targetId: string }[];
  invitationPolicy?: { enabled: boolean; decisionWindowSeconds: number; maximumActiveSeconds: number };
  receptionStopped: boolean;
  resultsStopped: boolean;
  programPublished: boolean;
  timeZone: string;
}
interface EventManagement { settings: EventSettings; versionNo: number; programCodeState: string }
type ProgramField = 'title' | 'time' | 'venue' | 'timeZone';
interface Presentation {
  presentation: { id: string; title: string; startAt: string; endAt: string; venue?: string | null };
  versionNo: number;
}
interface PresentationEdit {
  source: Presentation;
  mode: 'edit' | 'duplicate';
  title: string;
  venue: string;
  start: string;
  end: string;
}
interface Campaign { id: string; eventId: string; formDefinitionId: string; enabled: boolean; published: boolean; versionNo: number }
interface Target { id: string; campaignId: string; presentationId: string; versionNo: number; settings: { enabled: boolean; resultsStopped: boolean } }
interface FormSummary { id: string; title: string; versionNo: number }
interface QuestionVersion { id: string; versionNo: number; state: string }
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
  imports: [RouterLink, DatePipe],
  styleUrl: './aq-page.css',
  templateUrl: './aq-management.html',
})
export class AqManagement {
  protected readonly copy = AQ_WORKSPACE_COPY;
  private readonly api = inject(AqApi);
  private readonly destroyRef = inject(DestroyRef);
  private readonly injector = inject(Injector);
  private readonly presentationEditTitle = viewChild<ElementRef<HTMLInputElement>>('presentationEditTitle');
  private presentationEditTrigger: HTMLButtonElement | null = null;
  protected readonly data = signal<EventManagement | null>(null);
  protected readonly presentations = new ManagementList<Presentation>(item => item.presentation.id, () => this.clearEventAccess());
  private readonly presentationSearchResults = new ManagementList<Presentation>(item => item.presentation.id, () => this.clearEventAccess());
  protected readonly presentationSearchText = signal('');
  protected readonly presentationSearch = signal('');
  protected readonly presentationList = computed(() => this.presentationSearch() ? this.presentationSearchResults : this.presentations);
  protected readonly campaigns = new ManagementList<Campaign>(item => item.id, () => this.clearEventAccess());
  protected readonly targets = new ManagementList<Target>(item => item.id, () => this.selectTarget(''));
  protected readonly approvals = new ManagementList<Approval>(item => item.invitation.id);
  protected readonly preview = signal<Preview | null>(null);
  protected readonly programCode = signal('');
  protected readonly programFields = signal<{ versionNo: number; fields: string[] } | null>(null);
  protected readonly programFieldOptions = [
    { key: 'title', label: this.copy.programFieldTitle },
    { key: 'time', label: this.copy.programFieldTime },
    { key: 'venue', label: this.copy.programFieldVenue },
    { key: 'timeZone', label: this.copy.programFieldTimeZone },
  ] as const;
  protected readonly campaignId = signal('');
  protected readonly targetId = signal('');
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
  protected readonly forms = new ManagementList<FormSummary>(item => item.id, () => this.clearEventAccess());
  protected readonly formId = signal('');
  protected readonly targetPresentation = signal('');
  protected readonly commonVersion = signal('');
  protected readonly versions = new ManagementList<QuestionVersion>(item => item.id, () => this.selectForm(''));
  protected readonly fields = signal<SurveyField[]>([]);
  protected readonly editingKind = signal<'common' | 'target'>('common');
  protected readonly previousFieldKeys = signal<string[]>([]);
  protected readonly questionLabel = signal('');
  protected readonly questionKind = signal<SurveyField['type']>('text');
  protected readonly options = signal('');
  protected readonly questionRequired = signal(false);
  protected readonly versionReason = signal('');
  protected readonly timeZone = signal(Intl.DateTimeFormat().resolvedOptions().timeZone);
  protected readonly publicEntry = signal('');
  protected readonly invitesEnabled = signal(false);
  protected readonly decisionDays = signal('7');
  protected readonly durationDays = signal('30');
  private id = '';
  private generation = 0;
  private targetGeneration = 0;
  private formGeneration = 0;
  private previewKey = '';

  constructor() {
    inject(ActivatedRoute).paramMap.pipe(
      map(params => params.get('eventId') ?? ''),
      distinctUntilChanged(),
      takeUntilDestroyed(),
    ).subscribe(id => {
      this.id = id;
      this.cancelPresentationEdit();
      this.clearPresentationSearch();
      this.projectId.set('');
      this.selectForm('');
      this.preview.set(null);
      this.programCode.set('');
      this.programFields.set(null);
      this.selectCampaign('');
      this.load();
    });
  }

  protected load(): void {
    const generation = ++this.generation;
    const eventId = this.id;
    const root = this.eventPath();
    const selectedCampaign = this.campaignId();
    this.busy.set(true);
    this.failed.set(false);
    this.data.set(null);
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

  protected loadMore<T>(list: ManagementList<T>, path: string, params: Record<string, string> = {}): void {
    if (this.busy()) return;
    this.failed.set(false);
    list.loadMore(cursor => this.api.read<Page<T>>(path, { ...params, cursor }), this.destroyRef, () => {
      this.failed.set(true);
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
    this.presentationSearchText.set('');
    this.presentationSearch.set('');
    this.presentationSearchResults.reset();
  }

  private loadPresentationSearch(): void {
    this.failed.set(false);
    this.presentationSearchResults.loadFirst(
      this.api.read<Page<Presentation>>(this.eventPath() + '/presentations', { search: this.presentationSearch() }),
      this.destroyRef, () => this.failed.set(true));
  }

  protected loadMorePresentationResults(): void {
    const search = this.presentationSearch();
    this.loadMore(this.presentationList(), this.eventPath() + '/presentations', search ? { search } : {});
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
    this.cancelPresentationEdit();
    this.data.set(null);
    this.busy.set(false);
    this.projectId.set('');
    this.preview.set(null);
    this.programCode.set('');
    this.clearPresentationSearch();
    this.programFields.set(null);
    this.selectForm('');
    this.selectCampaign('');
    this.resetEventLists();
  }

  protected initializeReception(event: Event): void {
    event.preventDefault();
    const start = new Date(this.start());
    const end = new Date(this.end());
    const zone = this.timeZone().trim();
    if (!Number.isFinite(start.getTime()) || !(start < end) || !zone) {
      this.failed.set(true);
      return;
    }
    this.act(this.api.command('PATCH', this.eventPath() + '/feedback-settings', {
      expectedVersionNo: 1, startAt: start.toISOString(), endAt: end.toISOString(),
      timeZone: zone, publicFields: ['title', 'time', 'venue', 'timeZone'],
    }), 'アンケートの受付を設定しました。', () => {
      this.start.set('');
      this.end.set('');
    });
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

  protected createPresentation(event: Event): void {
    event.preventDefault();
    const title = this.title().trim();
    const venue = this.venue().trim();
    const start = new Date(this.start());
    const end = new Date(this.end());
    if (!title || !Number.isFinite(start.getTime()) || !(start < end)) {
      this.failed.set(true);
      return;
    }
    this.act(this.api.command('POST', this.eventPath() + '/presentations', {
      schedule: { title, startAt: start.toISOString(), endAt: end.toISOString(), ...(venue ? { venue } : {}) },
    }), '発表を追加しました。', () => {
      this.title.set('');
      this.venue.set('');
      this.start.set('');
      this.end.set('');
    });
  }

  protected beginPresentationEdit(source: Presentation, trigger?: HTMLButtonElement, mode: PresentationEdit['mode'] = 'edit'): void {
    if (this.busy()) return;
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
    if (restoreFocus && trigger?.isConnected) afterNextRender(() => trigger.focus(), { injector: this.injector });
  }

  protected reloadPresentationEdit(): void {
    const edit = this.presentationEdit();
    if (!edit || edit.mode !== 'edit') return;
    const id = edit.source.presentation.id;
    this.act(this.api.read<Presentation>(this.presentationPath(id)), this.copy.presentationReloaded, result => {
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
    this.act(request, duplicate ? this.copy.presentationDuplicated : this.copy.presentationSaved, result => {
      if (duplicate) this.presentations.items.update(items => [...items, result]);
      else this.replacePresentation(result);
      this.cancelPresentationEdit(true);
    }, false, error => this.handlePresentationEditError(error, !duplicate));
  }

  private presentationPath(id: string): string {
    return this.eventPath() + '/presentations/' + aqSegment(id);
  }

  private replacePresentation(item: Presentation): void {
    this.presentations.items.update(items => items.map(row => row.presentation.id === item.presentation.id ? item : row));
    if (this.presentationSearch()) this.loadPresentationSearch();
  }

  private handlePresentationEditError(error: unknown, edit = true): void {
    const { httpStatus } = normalizeApiError(error);
    if (edit && httpStatus === 409) this.presentationConflict.set(true);
    if (isAccessLost(error)) this.clearEventAccess();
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
    this.targetId.set('');
    this.publicEntry.set('');
    this.targetPresentation.set('');
    this.commonVersion.set('');
    const campaign = this.campaigns.items().find(item => item.id === id);
    if (campaign) this.selectForm(campaign.formDefinitionId);
    this.reloadTargets(id);
  }

  protected selectTarget(id: string): void {
    if (id === this.targetId()) return;
    this.targetId.set(id);
    this.publicEntry.set('');
    if (this.editingKind() === 'target') this.editQuestions('common');
  }

  private reloadTargets(id: string): void {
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
          else this.publicEntry.set('');
        },
        error: () => {
          if (generation !== this.targetGeneration) return;
          this.publicEntry.set('');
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

  protected download(format: 'pdf' | 'png' | 'svg'): void {
    const campaign = this.campaignId();
    const targetId = this.targetId();
    if (!campaign || (format !== 'pdf' && !targetId)) return;
    const params = format === 'pdf' ? { format } : { format, targetId };
    this.act(this.api.download('survey-campaigns/' + aqSegment(campaign) + '/qr-export', params),
      'QR資料を保存しました。', blob => {
        const url = URL.createObjectURL(blob);
        const link = document.createElement('a');
        link.href = url;
        link.download = 'presentation-qr.' + format;
        link.click();
        setTimeout(() => URL.revokeObjectURL(url), 1000);
      }, false);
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
    if (!title || !scopeId) return;
    this.act(this.api.command<{ id: string }>('POST', 'forms', {
      owner: { scopeType: 'project', scopeId }, purpose: 'survey', title,
    }), '共通フォームを追加しました。', created => {
      this.formTitle.set('');
      this.selectForm(created.id);
    });
  }

  protected selectForm(id: string): void {
    const generation = ++this.formGeneration;
    if (id !== this.formId()) this.commonVersion.set('');
    this.formId.set(id);
    this.versions.reset();
    this.fields.set([]);
    this.previousFieldKeys.set([]);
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
    if (!form || !id) return;
    this.act(this.api.read<{ fields: SurveyField[] }>('forms/' + aqSegment(form) + '/versions/' + aqSegment(id)),
      '公開版を読み込みました。', version => {
        this.editingKind.set('common');
        this.fields.set(version.fields);
        this.previousFieldKeys.set(version.fields.map(field => field.fieldKey));
      }, false);
  }

  protected addField(event: Event): void {
    event.preventDefault();
    const label = this.questionLabel().trim();
    const type = this.questionKind();
    const options = this.options().split('\n').map(value => value.trim()).filter(Boolean);
    const choice = type === 'singleChoice' || type === 'multipleChoice';
    if (!label || (choice && options.length < 2)) {
      this.failed.set(true);
      return;
    }
    this.fields.update(fields => [...fields, {
      fieldKey: createCryptographicUuid(), label, type, required: this.questionRequired(),
      ...(choice ? { options: options.map(value => ({ optionKey: createCryptographicUuid(), label: value })) } : {}),
      ...(type === 'scale' ? { constraints: { minimum: 1, maximum: 5, step: 1 } } : {}),
    }]);
    this.questionLabel.set('');
    this.options.set('');
  }

  protected renameField(key: string, label: string): void {
    this.fields.update(items => items.map(item => item.fieldKey === key ? { ...item, label } : item));
  }

  protected removeField(key: string): void {
    this.fields.update(items => items.filter(item => item.fieldKey !== key));
  }

  protected moveField(key: string, offset: -1 | 1): void {
    if (this.busy()) return;
    this.fields.update(items => {
      const index = items.findIndex(item => item.fieldKey === key);
      const destination = index + offset;
      if (index < 0 || destination < 0 || destination >= items.length) return items;
      const reordered = [...items];
      [reordered[index], reordered[destination]] = [reordered[destination], reordered[index]];
      return reordered;
    });
  }

  protected focusSection(heading: HTMLElement): void {
    heading.focus();
  }

  protected editQuestions(kind: 'common' | 'target'): void {
    this.editingKind.set(kind);
    this.fields.set([]);
    this.previousFieldKeys.set([]);
    this.versionReason.set('');
    if (kind !== 'target' || !this.targetId()) return;
    const target = this.targetId();
    const path = 'survey-targets/' + aqSegment(target) + '/question-set-versions';
    this.api.read<Page<QuestionVersion>>(path, { pageSize: '100' }).pipe(takeUntilDestroyed(this.destroyRef)).subscribe({
      next: page => {
        if (this.editingKind() !== 'target' || this.targetId() !== target) return;
        const latest = [...page.items].sort((left, right) => right.versionNo - left.versionNo)[0];
        if (!latest) return;
        this.act(this.api.read<{ fields: SurveyField[] }>(path + '/' + aqSegment(latest.id)),
          '発表の設問を読み込みました。', version => {
            if (this.editingKind() === 'target' && this.targetId() === target) {
              this.fields.set(version.fields);
              this.previousFieldKeys.set(version.fields.map(field => field.fieldKey));
            }
          }, false);
      },
      error: () => this.failed.set(true),
    });
  }

  protected publishQuestions(kind: 'common' | 'target'): void {
    if (kind !== this.editingKind()) return;
    const form = this.forms.items().find(item => item.id === this.formId());
    const target = this.targets.items().find(item => item.id === this.targetId());
    const version = kind === 'common' ? form?.versionNo : target?.versionNo;
    if (!version || this.fields().some(field => !field.label.trim())) return;
    const path = kind === 'common' ? 'forms/' + aqSegment(form!.id) + '/versions'
      : 'survey-targets/' + aqSegment(target!.id) + '/question-set-versions';
    const currentKeys = new Set(this.fields().map(field => field.fieldKey));
    const compatibility = this.previousFieldKeys().filter(key => currentKeys.has(key))
      .map(fieldKey => ({ previousFieldKey: fieldKey, fieldKey }));
    const reason = this.versionReason().trim();
    this.act(this.api.command('POST', path, {
      expectedVersionNo: version, action: 'publish', fields: this.fields(),
      ...(reason ? { changeReason: reason } : {}),
      ...(reason && compatibility.length ? { compatibility } : {}),
    }), '設問の版を公開しました。', () => {
      if (kind === 'common') this.selectForm(this.formId());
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

  protected createTarget(): void {
    if (!this.campaignId() || !this.targetPresentation() || !this.commonVersion()) return;
    this.act(this.api.command<Target>('POST', 'survey-campaigns/' + aqSegment(this.campaignId()) + '/targets', {
      presentationId: this.targetPresentation(), commonVersionId: this.commonVersion(),
      settings: { enabled: true, resultsStopped: false },
    }), '発表にアンケートを割り当てました。', result => this.selectTarget(result.id));
  }

  protected rotateTarget(): void {
    const target = this.targets.items().find(item => item.id === this.targetId());
    if (!target) return;
    this.act(this.api.command<{ entryRef: string }>('POST', 'survey-targets/' + aqSegment(target.id) + '/public-code/rotate', {
      expectedVersionNo: target.versionNo,
    }), '回答リンクを発行しました。', result => this.publicEntry.set(result.entryRef));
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
  imports: [RouterLink, DatePipe],
  styleUrl: './aq-page.css',
  template: `
    <section class="aq-page" lang="ja">
      <a routerLink="/aq/feedback">発表一覧へ</a>
      <h1>運営する発表イベント</h1>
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
