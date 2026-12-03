import { Component, DestroyRef, OnInit, computed, inject, input, output, signal } from '@angular/core';
import { HttpErrorResponse } from '@angular/common/http';
import { takeUntilDestroyed } from '@angular/core/rxjs-interop';
import { I18nService } from '../../core/i18n/i18n.service';
import { createLocalOpaqueId } from '../../core/security/client-id';
import { AqApi, Page, SurveyField, aqSegment } from './aq-api';
import { AqQuestionSettingChange, AqQuestionSettings, applyQuestionSetting, validQuestionSettings } from './aq-question-settings';

interface QuestionDraft { revision: number; questions: { field: SurveyField }[] }
interface SurveyVersion { id: string; versionNo: number }
type DraftStatus = 'loading' | 'ready' | 'saving' | 'publishing' | 'failed' | 'conflict' | 'unavailable';

const labels = {
  en: {
    question: 'Question', add: 'Add text question', save: 'Save draft', saved: 'Draft saved.',
    close: 'Back to survey forms', discard: 'Discard edits and go back', loading: 'Loading draft…',
    conflict: 'Another editor changed this draft. Your edits are still here.',
    reload: 'Discard edits and reload', retry: 'Reload draft',
    failed: 'The draft could not be loaded or saved.', unavailable: 'This survey draft is unavailable.',
    history: 'Published versions', restore: 'Create draft from version', more: 'Load more versions',
    invalid: 'Check the question limits before saving.', empty: 'Add a question to start the draft.',
    publish: 'Review first publication', confirmPublish: 'Publish saved questions',
    publishNotice: 'This creates a fixed first version of these questions.',
    cancelPublish: 'Cancel', publishConflict: 'This publication changed. Return to the survey list and reopen the form.',
  },
  ja: {
    question: '設問', add: '自由記述の設問を追加', save: '下書きを保存', saved: '下書きを保存しました。',
    close: 'アンケート一覧に戻る', discard: '変更を破棄して戻る', loading: '下書きを読み込み中…',
    conflict: '別の編集者が下書きを変更しました。入力内容は画面に残っています。',
    reload: '変更を破棄して再読み込み', retry: '下書きを再読み込み',
    failed: '下書きを読み込めないか、保存できませんでした。', unavailable: 'この下書きは利用できません。',
    history: '公開版', restore: 'この公開版から下書きを作成', more: '公開版をさらに表示',
    invalid: '保存する前に設問の制約を確認してください。', empty: '設問を追加して下書きを作成してください。',
    publish: '初回公開を確認', confirmPublish: '保存した設問を公開',
    publishNotice: '保存した設問から変更できない初回公開版を作成します。',
    cancelPublish: 'キャンセル', publishConflict: '公開状態が変更されました。一覧に戻ってアンケートを開き直してください。',
  },
} as const;

@Component({
  selector: 'app-aq-workspace-draft-editor',
  imports: [AqQuestionSettings],
  styleUrl: './aq-page.css',
  template: `
    <section class="aq-page" [attr.lang]="i18n.localeTag()">
      <button type="button" [disabled]="busy()" (click)="closed.emit()">{{ changed() ? copy().discard : copy().close }}</button>
      @if (status() !== 'unavailable') { <h2>{{ title() }}</h2> }
      @if (status() === 'loading') { <p role="status">{{ copy().loading }}</p> }
      @if (status() === 'conflict') {
        <p role="alert">{{ publishConflict() ? copy().publishConflict : copy().conflict }}</p>
        @if (!publishConflict()) {
          <button type="button" (click)="load()">{{ copy().reload }}</button>
        }
      }
      @if (status() === 'failed') {
        <p role="alert">{{ copy().failed }}</p>
        @if (!readyToEdit() && !versions().items.length) { <button type="button" (click)="load()">{{ copy().retry }}</button> }
      }
      @if (status() === 'unavailable') { <p role="alert">{{ copy().unavailable }}</p> }
      @if (saved()) { <p role="status">{{ copy().saved }}</p> }
      @if (revision() === 0 && versions().items.length) {
        <h3>{{ copy().history }}</h3>
        <ul class="aq-list">
          @for (version of versions().items; track version.id) {
            <li>
              <button type="button" [disabled]="busy() || status() === 'conflict'" (click)="restore(version.id)">
                {{ copy().restore }} {{ version.versionNo }}
              </button>
            </li>
          }
        </ul>
        @if (versions().nextCursor; as cursor) {
          <button type="button" [disabled]="busy() || status() === 'conflict'" (click)="loadVersions(cursor)">{{ copy().more }}</button>
        }
      } @else if (readyToEdit()) {
        <form (submit)="save($event)">
          <fieldset [disabled]="busy() || status() === 'conflict'">
            @for (field of fields(); track field.fieldKey; let index = $index) {
              <section class="aq-management-section">
                <label>{{ copy().question }} {{ index + 1 }}
                  <input type="text" maxlength="1000" [value]="field.label"
                    (input)="rename(field.fieldKey, $any($event.target).value)">
                </label>
                <app-aq-question-settings lang="ja" [field]="field" [busy]="busy()"
                  (changed)="setQuestionSetting(field.fieldKey, $event)" />
              </section>
            } @empty { <p>{{ copy().empty }}</p> }
            <div class="aq-actions">
              <button type="button" [disabled]="fields().length >= 200" (click)="addText()">{{ copy().add }}</button>
              <button type="submit" [disabled]="!changed() || invalid()">{{ copy().save }}</button>
            </div>
            @if (invalid()) { <p role="status">{{ copy().invalid }}</p> }
          </fieldset>
        </form>
        @if (canPublish()) {
          @if (confirmingPublish()) {
            <p>{{ copy().publishNotice }}</p>
            <div class="aq-actions">
              <button type="button" [disabled]="busy()" (click)="publish()">{{ copy().confirmPublish }}</button>
              <button type="button" [disabled]="busy()" (click)="confirmingPublish.set(false)">{{ copy().cancelPublish }}</button>
            </div>
          } @else {
            <button type="button" [disabled]="busy()" (click)="confirmingPublish.set(true)">{{ copy().publish }}</button>
          }
        }
      }
    </section>
  `,
})
export class AqWorkspaceDraftEditor implements OnInit {
  readonly formId = input.required<string>();
  readonly title = input.required<string>();
  readonly formVersionNo = input<number>();
  readonly canPublishFirstVersion = input(false);
  readonly closed = output();
  readonly published = output<number>();
  protected readonly i18n = inject(I18nService);
  protected readonly copy = computed(() => labels[this.i18n.locale()]);
  private readonly api = inject(AqApi);
  private readonly destroy = inject(DestroyRef);
  private readonly path = computed(() => 'forms/' + aqSegment(this.formId()));
  protected readonly status = signal<DraftStatus>('loading');
  protected readonly busy = computed(() => ['loading', 'saving', 'publishing'].includes(this.status()));
  protected readonly fields = signal<SurveyField[]>([]);
  protected readonly revision = signal<number | null>(null);
  protected readonly versions = signal<Page<SurveyVersion>>({ items: [] });
  private readonly historyLoaded = signal(false);
  protected readonly readyToEdit = computed(() =>
    (this.revision() ?? 0) > 0 || (this.revision() === 0 && this.historyLoaded() && !this.versions().items.length));
  protected readonly changed = signal(false);
  protected readonly saved = signal(false);
  protected readonly invalid = computed(() => this.fields().some(field => !validQuestionSettings(field)));
  protected readonly confirmingPublish = signal(false);
  protected readonly publishConflict = signal(false);
  protected readonly canPublish = computed(() => this.canPublishFirstVersion() && this.formVersionNo() === 1 &&
    (this.revision() ?? 0) > 0 && !this.changed() && this.status() !== 'conflict' && !this.invalid() &&
    this.fields().length > 0 && this.fields().every(field => field.label.trim() &&
      !field.options?.some(option => !option.label.trim())));

  ngOnInit(): void {
    this.load();
  }

  protected load(): void {
    this.status.set('loading');
    this.revision.set(null);
    this.versions.set({ items: [] });
    this.historyLoaded.set(false);
    this.fields.set([]);
    this.changed.set(false);
    this.saved.set(false);
    this.confirmingPublish.set(false);
    this.api.read<QuestionDraft>(this.path() + '/question-draft').pipe(takeUntilDestroyed(this.destroy)).subscribe({
      next: draft => {
        this.receive(draft);
        if (draft.revision === 0) this.loadVersions();
      },
      error: error => this.fail(error),
    });
  }

  protected loadVersions(cursor?: string): void {
    this.status.set('loading');
    this.api.read<Page<SurveyVersion>>(this.path() + '/versions', cursor ? { cursor } : {})
      .pipe(takeUntilDestroyed(this.destroy)).subscribe({
        next: page => {
          this.versions.set(cursor ? { ...page, items: [...this.versions().items, ...page.items] } : page);
          this.historyLoaded.set(true);
          this.status.set('ready');
        },
        error: error => this.fail(error),
      });
  }

  protected restore(versionId: string): void {
    if (this.revision() !== 0 || !this.versions().items.some(version => version.id === versionId)) return;
    this.write({ expectedVersionNo: 0, restoreFromVersionId: versionId });
  }

  protected addText(): void {
    if (this.fields().length >= 200) return;
    this.update(fields => [...fields, { fieldKey: createLocalOpaqueId('question'), label: '', type: 'text', required: false }]);
  }

  protected rename(fieldKey: string, label: string): void {
    this.update(fields => fields.map(field => field.fieldKey === fieldKey ? { ...field, label } : field));
  }

  protected setQuestionSetting(fieldKey: string, change: AqQuestionSettingChange): void {
    this.update(fields => fields.map(field => field.fieldKey === fieldKey ? applyQuestionSetting(field, change) : field));
  }

  protected save(event: Event): void {
    event.preventDefault();
    const expectedVersionNo = this.revision();
    if (expectedVersionNo === null || !this.readyToEdit() || !this.changed() || this.invalid()) return;
    this.write({ expectedVersionNo, fields: this.fields() });
  }

  protected publish(): void {
    const expectedDraftRevision = this.revision();
    if (!this.canPublish() || !this.confirmingPublish() || this.busy() || expectedDraftRevision === null) return;
    this.status.set('publishing');
    this.confirmingPublish.set(false);
    this.saved.set(false);
    this.api.command<SurveyVersion>('POST', this.path() + '/versions', {
      action: 'publish', expectedVersionNo: this.formVersionNo(), expectedDraftRevision,
    }).pipe(takeUntilDestroyed(this.destroy)).subscribe({
      next: version => this.published.emit(version.versionNo),
      error: error => {
        if (error instanceof HttpErrorResponse && error.status === 409) this.publishConflict.set(true);
        this.fail(error);
      },
    });
  }

  private update(change: (fields: SurveyField[]) => SurveyField[]): void {
    if (this.busy() || this.status() === 'conflict' || !this.readyToEdit()) return;
    this.fields.update(change);
    this.confirmingPublish.set(false);
    this.changed.set(true);
    this.saved.set(false);
  }

  private write(body: unknown): void {
    if (this.busy() || this.status() === 'conflict') return;
    this.status.set('saving');
    this.saved.set(false);
    this.api.command<QuestionDraft>('PUT', this.path() + '/question-draft', body)
      .pipe(takeUntilDestroyed(this.destroy)).subscribe({
        next: draft => {
          this.receive(draft);
          this.saved.set(true);
        },
        error: error => this.fail(error),
      });
  }

  private receive(draft: QuestionDraft): void {
    this.revision.set(draft.revision);
    this.fields.set(draft.questions.map(question => question.field));
    this.changed.set(false);
    this.status.set('ready');
  }

  private fail(error: unknown): void {
    if (error instanceof HttpErrorResponse) {
      if ([401, 403, 404].includes(error.status)) {
        this.revision.set(null);
        this.fields.set([]);
        this.versions.set({ items: [] });
        this.changed.set(false);
        this.status.set('unavailable');
        return;
      }
      if (error.status === 409) {
        this.status.set('conflict');
        return;
      }
    }
    this.status.set('failed');
  }
}
