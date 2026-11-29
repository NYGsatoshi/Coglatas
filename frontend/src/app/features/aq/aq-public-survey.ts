import { Component, DestroyRef, ElementRef, computed, inject, signal, viewChild } from '@angular/core';
import { takeUntilDestroyed } from '@angular/core/rxjs-interop';
import { HttpErrorResponse } from '@angular/common/http';
import { ActivatedRoute } from '@angular/router';
import { distinctUntilChanged, map } from 'rxjs';
import { AnswerValue, AqApi, PublicSurvey, ReceptionReason, Submission, SurveyField } from './aq-api';
import { I18nService } from '../../core/i18n/i18n.service';
import { AqPublicLanguage } from './aq-public-language';
import { AQ_PUBLIC_COPY, RECEPTION_REASONS, localizePublicNotice } from './aq-public-copy';
import { createCryptographicUuid } from '../../core/security/client-id';

type SubmissionState = 'ready' | 'review' | 'checking' | 'closed' | 'sending' | 'pending' | 'expired' | 'accepted' | 'rejected';
interface Attempt { key: string; body: Submission; startedAt: number; outcomeUnknown: boolean }
const REPLAY_DURATION_MS = 24 * 60 * 60 * 1000;

@Component({
  imports: [AqPublicLanguage],
  templateUrl: './aq-public-survey.html',
  styleUrl: './aq-page.css',
})
export class AqPublicSurvey {
  protected readonly i18n = inject(I18nService);
  protected get copy() { return AQ_PUBLIC_COPY[this.i18n.locale()]; }
  protected readonly survey = signal<PublicSurvey | null>(null);
  protected readonly loading = signal(false);
  protected readonly loadFailed = signal(false);
  protected readonly answers = signal<ReadonlyMap<string, AnswerValue>>(new Map());
  protected readonly displayName = signal('');
  protected readonly consent = signal(false);
  protected readonly state = signal<SubmissionState>('ready');
  protected readonly marked = signal(false);
  protected readonly invalidFields = signal<ReadonlySet<string>>(new Set());
  protected readonly reviewBody = signal<Submission | null>(null);
  protected readonly confirmationUnavailable = signal(false);
  protected readonly formChanged = signal(false);
  protected readonly submissionClosedReason = signal<ReceptionReason | undefined>(undefined);
  protected readonly reviewAnswers = computed(() => {
    const selected = new Map(this.reviewBody()?.answers.map(answer => [answer.fieldKey, answer.value] as const));
    return (this.survey()?.fields ?? []).flatMap(field => {
      const value = selected.get(field.fieldKey);
      return this.hasAnswer(value) ? [{ key: field.fieldKey, label: field.label, value: this.reviewValue(field, value) }] : [];
    });
  });
  protected readonly answeredQuestions = computed(() => {
    const values = this.answers();
    return (this.survey()?.fields ?? []).filter(field => this.hasAnswer(values.get(field.fieldKey))).length;
  });
  private readonly outcome = viewChild<ElementRef<HTMLElement>>('outcome');
  private readonly responseForm = viewChild<ElementRef<HTMLFormElement>>('responseForm');
  private readonly api = inject(AqApi);
  private readonly destroyRef = inject(DestroyRef);
  private code = '';
  private generation = 0;
  private attempt?: Attempt;

  constructor() {
    inject(ActivatedRoute).paramMap.pipe(
      map(params => params.get('code') ?? ''),
      distinctUntilChanged(),
      takeUntilDestroyed(),
    ).subscribe(code => {
      this.code = code;
      this.attempt = undefined;
      this.reviewBody.set(null);
      this.confirmationUnavailable.set(false);
      this.formChanged.set(false);
      this.submissionClosedReason.set(undefined);
      this.answers.set(new Map());
      this.displayName.set('');
      this.consent.set(false);
      this.invalidFields.set(new Set());
      this.state.set('ready');
      this.load();
    });
  }

  protected load(): void {
    const generation = ++this.generation;
    this.loading.set(true);
    this.loadFailed.set(false);
    this.survey.set(null);
    this.api.form(this.code).pipe(takeUntilDestroyed(this.destroyRef)).subscribe({
      next: survey => {
        if (generation !== this.generation) return;
        this.survey.set(survey);
        this.marked.set(this.readMarker(survey.localMarkerKey));
        this.loading.set(false);
      },
      error: () => {
        if (generation !== this.generation) return;
        this.loading.set(false);
        this.loadFailed.set(true);
      },
    });
  }

  protected displayNotice(notice: string): string {
    return localizePublicNotice(notice, this.i18n.locale());
  }

  protected setAnswer(key: string, value: AnswerValue): void {
    this.answers.update(previous => new Map(previous).set(key, value));
    this.invalidFields.update(previous => {
      const updated = new Set(previous);
      updated.delete(key);
      return updated;
    });
  }

  protected chosen(key: string, option: string): boolean {
    const current = this.answers().get(key);
    return Array.isArray(current) && current.includes(option);
  }

  protected selectChoice(key: string, option: string, selected: boolean): void {
    const current = this.answers().get(key);
    const options = new Set(Array.isArray(current) ? current : []);
    if (selected) options.add(option);
    else options.delete(option);
    this.setAnswer(key, [...options]);
  }

  protected submit(event: Event): void {
    event.preventDefault();
    const survey = this.survey();
    if (!survey || survey.receptionState !== 'open' || this.marked() ||
        (this.state() !== 'ready' && this.state() !== 'rejected')) return;

    const values = this.answers();
    const invalid = survey.fields.filter(field => !this.validField(field, values.get(field.fieldKey)));
    this.invalidFields.set(new Set(invalid.map(field => field.fieldKey)));
    const name = survey.nameMode === 'anonymous' ? '' : this.displayName().trim();
    if (invalid.length || (survey.nameMode === 'requiredName' && !name)) return;

    const body: Submission = {
      versionRef: survey.versionRef,
      schemaDigest: survey.schemaDigest,
      answers: survey.fields.flatMap(field => {
        const value = values.get(field.fieldKey);
        return this.hasAnswer(value) ? [{ fieldKey: field.fieldKey, value }] : [];
      }),
      ...(name ? { name } : {}),
      ...(survey.nameMode !== 'anonymous' && survey.accountOptInAvailable && this.consent() ? { accountOptIn: true } : {}),
    };
    this.formChanged.set(false);
    if (survey.requiresConfirmation) {
      this.reviewBody.set(body);
      this.confirmationUnavailable.set(false);
      this.showOutcome('review');
      return;
    }
    this.startAttempt(body);
  }

  protected cancelReview(): void {
    if (this.state() !== 'review') return;
    this.reviewBody.set(null);
    this.state.set('ready');
    setTimeout(() => this.responseForm()?.nativeElement.focus());
  }

  protected confirm(): void {
    const body = this.reviewBody();
    const previous = this.survey();
    if (!body || !previous || this.state() !== 'review') return;
    const generation = this.generation;
    this.confirmationUnavailable.set(false);
    this.state.set('checking');
    this.api.form(this.code).pipe(takeUntilDestroyed(this.destroyRef)).subscribe({
      next: current => {
        if (generation !== this.generation) return;
        this.reviewBody.set(null);
        this.survey.set(current);
        this.marked.set(this.readMarker(current.localMarkerKey));
        if (current.receptionState === 'closed') {
          this.submissionClosedReason.set(current.receptionReason);
          this.showOutcome('closed');
          return;
        }
        if (current.versionRef !== body.versionRef || current.schemaDigest !== body.schemaDigest ||
            current.title !== previous.title || current.nameMode !== previous.nameMode ||
            current.accountOptInAvailable !== previous.accountOptInAvailable) {
          this.answers.set(new Map());
          this.displayName.set('');
          this.consent.set(false);
          this.formChanged.set(true);
          this.showOutcome('ready');
          return;
        }
        if (this.marked()) {
          this.state.set('ready');
          return;
        }
        this.startAttempt(body);
      },
      error: () => {
        if (generation !== this.generation) return;
        this.confirmationUnavailable.set(true);
        this.showOutcome('review');
      },
    });
  }

  protected receptionMessage(reason?: ReceptionReason): string {
    return reason && Object.hasOwn(RECEPTION_REASONS, reason) ? this.copy[reason] : this.copy.closed;
  }

  private startAttempt(body: Submission): void {
    let key: string;
    try {
      key = createCryptographicUuid();
    } catch {
      this.showOutcome('rejected');
      return;
    }
    this.attempt = { body, key, startedAt: Date.now(), outcomeUnknown: false };
    this.deliver();
  }

  protected retry(): void {
    if (this.state() === 'pending') this.deliver();
  }

  private deliver(): void {
    const attempt = this.attempt;
    if (!attempt) return;
    if (Date.now() - attempt.startedAt >= REPLAY_DURATION_MS) {
      this.attempt = undefined;
      this.showOutcome('expired');
      return;
    }
    const generation = this.generation;
    this.state.set('sending');
    this.api.submit(this.code, attempt.body, attempt.key).pipe(takeUntilDestroyed(this.destroyRef)).subscribe({
      next: () => {
        if (generation !== this.generation) return;
        const marker = this.survey()?.localMarkerKey;
        if (marker) this.writeMarker(marker);
        this.attempt = undefined;
        this.answers.set(new Map());
        this.displayName.set('');
        this.consent.set(false);
        this.showOutcome('accepted');
      },
      error: (error: unknown) => {
        if (generation !== this.generation) return;
        if (!(error instanceof HttpErrorResponse) || error.status === 0 || error.status >= 500 ||
            error.error?.error?.code === 'ConcurrentModification' ||
            (attempt.outcomeUnknown && [401, 403, 404, 429].includes(error.status))) {
          attempt.outcomeUnknown = true;
          this.showOutcome('pending');
          return;
        }
        this.attempt = undefined;
        const reason: unknown = error.error?.error?.target;
        if (error.error?.error?.code === 'InvalidStateTransition' && typeof reason === 'string' &&
            Object.hasOwn(RECEPTION_REASONS, reason)) {
          this.submissionClosedReason.set(reason as ReceptionReason);
          this.showOutcome('closed');
        } else {
          this.showOutcome('rejected');
        }
      },
    });
  }

  private showOutcome(state: SubmissionState): void {
    this.state.set(state);
    setTimeout(() => this.outcome()?.nativeElement.focus());
  }

  private hasAnswer(value: AnswerValue | undefined): value is AnswerValue {
    if (typeof value === 'string') return value.trim().length > 0;
    if (Array.isArray(value)) return value.length > 0;
    if (typeof value === 'number') return Number.isFinite(value);
    return typeof value === 'boolean';
  }

  private reviewValue(field: SurveyField, value: AnswerValue): string {
    if (field.type === 'singleChoice' || field.type === 'multipleChoice') {
      const selected = Array.isArray(value) ? value : [value];
      return selected.map(key => field.options?.find(option => option.optionKey === key)?.label ?? this.copy.unavailableOption).join(this.i18n.locale() === 'ja' ? '、' : ', ');
    }
    return typeof value === 'boolean' ? (value ? this.copy.yes : this.copy.no) : String(value);
  }

  private validField(field: SurveyField, value: AnswerValue | undefined): boolean {
    if (!this.hasAnswer(value)) return !field.required;
    const constraints = field.constraints;
    if (Array.isArray(value)) {
      return value.length >= (constraints?.minChoices ?? 0) &&
        value.length <= (constraints?.maxChoices ?? Number.MAX_SAFE_INTEGER);
    }
    return true;
  }

  private readMarker(key: string): boolean {
    try {
      return localStorage.getItem('coglatas.aq.submitted.' + key) === '1';
    } catch {
      return false;
    }
  }

  private writeMarker(key: string): void {
    try {
      localStorage.setItem('coglatas.aq.submitted.' + key, '1');
    } catch {
      // Confirmation remains authoritative when browser storage is unavailable.
    }
  }
}
