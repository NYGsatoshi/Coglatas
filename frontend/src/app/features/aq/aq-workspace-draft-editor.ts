import { CdkDrag, CdkDragDrop, CdkDragHandle, CdkDropList } from '@angular/cdk/drag-drop';
import { Component, DestroyRef, Injector, OnInit, WritableSignal, computed, inject, input, output, signal } from '@angular/core';
import { HttpErrorResponse } from '@angular/common/http';
import { takeUntilDestroyed } from '@angular/core/rxjs-interop';
import { LucideGripVertical } from '@lucide/angular';
import { I18nService, type AppLocale } from '../../core/i18n/i18n.service';
import { createLocalOpaqueId } from '../../core/security/client-id';
import { AqCommonQuestionRow } from './aq-common-question-row';
import { updateLabelTranslation, updateQuestionLabelTranslation } from './aq-label-translations';
import { AqApi, Page, SurveyField, aqSegment } from './aq-api';
import { AqQuestionSettingChange, applyQuestionSetting, validQuestionSettings } from './aq-question-settings';
import { reordered, restoreReorderFocus } from './aq-reorder';

interface QuestionDraft { revision: number; questions: { field: SurveyField }[] }
interface SurveyVersion { id: string; versionNo: number }
type DraftStatus = 'loading' | 'ready' | 'saving' | 'publishing' | 'failed' | 'conflict' | 'unavailable';
const DRAFT_AUTOSAVE_DELAY_MS = 650;
const QUESTION_HISTORY_LIMIT = 50;
type ChoiceOptions = NonNullable<SurveyField['options']>;

const labels = {
  en: {
    moveUp: 'Move up', moveDown: 'Move down', undo: 'Undo question edit', redo: 'Redo question edit',
    question: 'Question', addText: 'Add text question', addQuestion: 'Add question',
    questionType: 'Question type', option: 'Option', addOption: 'Add option', removeOption: 'Remove option',
    translations: 'Optional translations', languages: { ja: 'Japanese', en: 'English' },
    types: { text: 'Text', number: 'Number', scale: 'Scale', date: 'Date', boolean: 'Yes or no',
      singleChoice: 'Single choice', multipleChoice: 'Multiple choice' }, save: 'Save draft', saved: 'Draft saved.',
    saving: 'Saving draft…', unsaved: 'Unsaved changes.',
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
    moveUp: '上へ移動', moveDown: '下へ移動', undo: '設問の編集を元に戻す', redo: '設問の編集をやり直す',
    question: '設問', addText: '自由記述の設問を追加', addQuestion: '設問を追加',
    questionType: '設問の種類', option: '選択肢', addOption: '選択肢を追加', removeOption: '選択肢を削除',
    translations: '翻訳（任意）', languages: { ja: '日本語', en: '英語' },
    types: { text: '自由記述', number: '数値', scale: '評価', date: '日付', boolean: 'はい・いいえ',
      singleChoice: '単一選択', multipleChoice: '複数選択' }, save: '下書きを保存', saved: '下書きを保存しました。',
    saving: '下書きを保存中…', unsaved: '未保存の変更があります。',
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
  imports: [AqCommonQuestionRow, CdkDrag, CdkDragHandle, CdkDropList, LucideGripVertical],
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
      @if (status() === 'saving') { <p role="status">{{ copy().saving }}</p> }
      @else if (changed() && status() !== 'conflict') { <p role="status">{{ copy().unsaved }}</p> }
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
          <fieldset [disabled]="editingBlocked()">
            <div class="aq-actions">
              <button type="button" [disabled]="!undoStack().length" (click)="undo()">{{ copy().undo }}</button>
              <button type="button" [disabled]="!redoStack().length" (click)="redo()">{{ copy().redo }}</button>
            </div>
            <div cdkDropList [cdkDropListData]="fields()" [cdkDropListDisabled]="editingBlocked()"
              (cdkDropListDropped)="dropQuestion($event)">
              @for (field of fields(); track field.fieldKey; let index = $index) {
                <section class="aq-management-section" cdkDrag [cdkDragData]="field.fieldKey">
                  <span cdkDragHandle class="aq-drag-handle" aria-hidden="true">
                    <svg lucideGripVertical width="20" height="20" aria-hidden="true"></svg>
                  </span>
                  <div class="aq-actions">
                    <button #up type="button" [disabled]="$first"
                      [attr.aria-label]="copy().question + ' ' + (index + 1) + ' ' + copy().moveUp"
                      (click)="moveQuestion(field.fieldKey, -1, up, down)">{{ copy().moveUp }}</button>
                    <button #down type="button" [disabled]="$last"
                      [attr.aria-label]="copy().question + ' ' + (index + 1) + ' ' + copy().moveDown"
                      (click)="moveQuestion(field.fieldKey, 1, down, up)">{{ copy().moveDown }}</button>
                  </div>
                  <app-aq-common-question-row [label]="copy().question + ' ' + (index + 1)"
                    [field]="field" [busy]="editingBlocked()" [settingsLanguage]="i18n.locale()"
                    (labelChanged)="rename(field.fieldKey, $event)" (settingChanged)="setQuestionSetting(field.fieldKey, $event)" />
                  <p class="aq-meta">{{ copy().types[field.type] }}</p>
                  @if (field.type === 'singleChoice' || field.type === 'multipleChoice') {
                    <div cdkDropList [cdkDropListData]="field.options ?? []" [cdkDropListDisabled]="editingBlocked()"
                      (cdkDropListDropped)="dropOption(field.fieldKey, $event)">
                      @for (option of field.options; track option.optionKey; let optionIndex = $index) {
                        <div cdkDrag [cdkDragData]="option.optionKey">
                          <span cdkDragHandle class="aq-drag-handle" aria-hidden="true">
                            <svg lucideGripVertical width="20" height="20" aria-hidden="true"></svg>
                          </span>
                          <label>{{ copy().option }} {{ optionIndex + 1 }}
                            <input type="text" maxlength="1000" [value]="option.label"
                              (input)="renameOption(field.fieldKey, option.optionKey, $any($event.target).value)">
                          </label>
                          <button type="button" [disabled]="!canRemoveOption(field)"
                            [attr.aria-label]="copy().removeOption + ' ' + (optionIndex + 1)"
                            (click)="removeOption(field.fieldKey, option.optionKey)">{{ copy().removeOption }}</button>
                          <button #optionUp type="button" [disabled]="$first"
                            [attr.aria-label]="copy().question + ' ' + (index + 1) + ' ' + copy().option + ' ' + (optionIndex + 1) + ' ' + copy().moveUp"
                            (click)="moveOption(field.fieldKey, option.optionKey, -1, optionUp, optionDown)">{{ copy().moveUp }}</button>
                          <button #optionDown type="button" [disabled]="$last"
                            [attr.aria-label]="copy().question + ' ' + (index + 1) + ' ' + copy().option + ' ' + (optionIndex + 1) + ' ' + copy().moveDown"
                            (click)="moveOption(field.fieldKey, option.optionKey, 1, optionDown, optionUp)">{{ copy().moveDown }}</button>
                        </div>
                      }
                    </div>
                    <button type="button" [disabled]="(field.options?.length ?? 0) >= 100"
                      (click)="addOption(field.fieldKey)">{{ copy().addOption }}</button>
                  }
                  <details>
                    <summary>{{ copy().translations }}</summary>
                    @for (language of translationLanguages; track language) {
                      <label>{{ copy().question }} {{ index + 1 }} ({{ copy().languages[language] }})
                        <input type="text" [attr.lang]="language" maxlength="1000"
                          [attr.data-question-translation]="language" [value]="field.constraints?.labelTranslations?.[language] ?? ''"
                          (input)="translateQuestion(field.fieldKey, language, $any($event.target).value)">
                      </label>
                    }
                    @for (option of field.options; track option.optionKey; let optionIndex = $index) {
                      @for (language of translationLanguages; track language) {
                        <label>{{ copy().option }} {{ optionIndex + 1 }} ({{ copy().languages[language] }})
                          <input type="text" [attr.lang]="language" maxlength="1000"
                            [attr.data-option-translation]="language" [value]="option.labelTranslations?.[language] ?? ''"
                            (input)="translateOption(field.fieldKey, option.optionKey, language, $any($event.target).value)">
                        </label>
                      }
                    }
                  </details>
                </section>
              } @empty { <p>{{ copy().empty }}</p> }
            </div>
            <div class="aq-actions">
              <label>{{ copy().questionType }}
                <select [value]="questionType()" (change)="questionType.set($any($event.target).value)">
                  @for (type of questionTypes; track type) { <option [value]="type">{{ copy().types[type] }}</option> }
                </select>
              </label>
              <button type="button" [disabled]="fields().length >= 200" (click)="addQuestion()">
                {{ questionType() === 'text' ? copy().addText : copy().addQuestion }}
              </button>
              <button type="submit" [disabled]="busy() || !changed() || invalid()">{{ copy().save }}</button>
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
  private readonly injector = inject(Injector);
  private readonly path = computed(() => 'forms/' + aqSegment(this.formId()));
  protected readonly status = signal<DraftStatus>('loading');
  protected readonly busy = computed(() => ['loading', 'saving', 'publishing'].includes(this.status()));
  protected readonly editingBlocked = computed(() => ['loading', 'publishing', 'conflict', 'unavailable'].includes(this.status()));
  private autosaveTimer: ReturnType<typeof setTimeout> | undefined;
  protected readonly fields = signal<SurveyField[]>([]);
  protected readonly undoStack = signal<SurveyField[][]>([]);
  protected readonly redoStack = signal<SurveyField[][]>([]);
  protected readonly questionType = signal<SurveyField['type']>('text');
  protected readonly questionTypes = Object.keys(labels.en.types) as SurveyField['type'][];
  protected readonly translationLanguages = ['ja', 'en'] as const;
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
    this.destroy.onDestroy(() => this.cancelAutosave());
    this.load();
  }

  protected load(): void {
    this.cancelAutosave();
    this.resetEditHistory();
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

  protected addQuestion(): void {
    if (this.fields().length >= 200) return;
    const type = this.questionType();
    const field: SurveyField = { fieldKey: createLocalOpaqueId('question'), label: '', type, required: false };
    if (type === 'scale') field.constraints = { minimum: 1, maximum: 5, step: 1 };
    if (type === 'singleChoice' || type === 'multipleChoice') {
      field.options = [{ optionKey: createLocalOpaqueId('option'), label: '' }];
    }
    this.update(fields => [...fields, field]);
  }

  protected addOption(fieldKey: string): void {
    this.updateOptions(fieldKey, options => options.length < 100
      ? [...options, { optionKey: createLocalOpaqueId('option'), label: '' }] : options);
  }

  protected renameOption(fieldKey: string, optionKey: string, label: string): void {
    this.updateOptions(fieldKey, options => options.map(option => option.optionKey === optionKey ? { ...option, label } : option));
  }

  protected canRemoveOption(field: SurveyField): boolean {
    return (field.options?.length ?? 0) > Math.max(1, field.constraints?.minChoices ?? 0, field.constraints?.maxChoices ?? 0);
  }

  protected removeOption(fieldKey: string, optionKey: string): void {
    this.updateOptions(fieldKey, (options, field) => this.canRemoveOption(field)
      ? options.filter(option => option.optionKey !== optionKey) : options);
  }

  protected moveOption(fieldKey: string, optionKey: string, offset: -1 | 1,
                       trigger: HTMLButtonElement, opposite: HTMLButtonElement): void {
    const moved = this.updateOptions(fieldKey, options => {
      const index = options.findIndex(option => option.optionKey === optionKey);
      return reordered(options, index, index + offset);
    });
    if (moved) restoreReorderFocus(trigger, opposite, this.injector);
  }

  protected dropOption(fieldKey: string, event: CdkDragDrop<ChoiceOptions, ChoiceOptions, string>): void {
    if (!event.isPointerOverContainer || event.previousContainer !== event.container) return;
    this.updateOptions(fieldKey, options => reordered(
      options, options.findIndex(option => option.optionKey === event.item.data), event.currentIndex));
  }

  private updateOptions(fieldKey: string, update: (options: ChoiceOptions, field: SurveyField) => ChoiceOptions): boolean {
    return this.update(fields => fields.map(field => {
      if (field.fieldKey !== fieldKey || (field.type !== 'singleChoice' && field.type !== 'multipleChoice')) return field;
      const current = field.options ?? [];
      const next = update(current, field);
      return next.length === current.length && next.every((option, index) => option === current[index])
        ? field : { ...field, options: next };
    }));
  }

  protected rename(fieldKey: string, label: string): void {
    this.update(fields => fields.map(field => field.fieldKey === fieldKey ? { ...field, label } : field));
  }

  protected translateQuestion(fieldKey: string, locale: AppLocale, label: string): void {
    this.update(fields => fields.map(field =>
      field.fieldKey === fieldKey ? updateQuestionLabelTranslation(field, locale, label) : field));
  }

  protected translateOption(fieldKey: string, optionKey: string, locale: AppLocale, label: string): void {
    this.updateOptions(fieldKey, options => options.map(option => option.optionKey === optionKey ? {
      ...option, labelTranslations: updateLabelTranslation(option.labelTranslations, locale, label),
    } : option));
  }

  protected setQuestionSetting(fieldKey: string, change: AqQuestionSettingChange): void {
    this.update(fields => fields.map(field => field.fieldKey === fieldKey ? applyQuestionSetting(field, change) : field));
  }

  protected save(event: Event): void {
    event.preventDefault();
    this.persistDraft();
  }

  private persistDraft(): void {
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
      next: version => {
        this.resetEditHistory();
        this.published.emit(version.versionNo);
      },
      error: error => {
        if (error instanceof HttpErrorResponse && error.status === 409) this.publishConflict.set(true);
        this.fail(error);
      },
    });
  }

  protected moveQuestion(fieldKey: string, offset: -1 | 1, trigger: HTMLButtonElement, opposite: HTMLButtonElement): void {
    const index = this.fields().findIndex(field => field.fieldKey === fieldKey);
    if (this.reorderQuestion(index, index + offset)) {
      restoreReorderFocus(trigger, opposite, this.injector);
    }
  }

  protected dropQuestion(event: CdkDragDrop<SurveyField[], SurveyField[], string>): void {
    if (event.previousContainer !== event.container) return;
    const index = this.fields().findIndex(field => field.fieldKey === event.item.data);
    this.reorderQuestion(index, event.currentIndex);
  }

  private reorderQuestion(from: number, destination: number): boolean {
    if (this.editingBlocked() || !this.readyToEdit()) return false;
    const fields = this.fields();
    const next = reordered(fields, from, destination);
    if (next === fields) return false;
    this.update(() => next);
    return true;
  }

  protected undo(): void {
    this.restoreEdit(this.undoStack, this.redoStack);
  }

  protected redo(): void {
    this.restoreEdit(this.redoStack, this.undoStack);
  }

  private restoreEdit(source: WritableSignal<SurveyField[][]>, destination: WritableSignal<SurveyField[][]>): void {
    const history = source();
    const snapshot = history.at(-1);
    if (!snapshot || this.editingBlocked() || !this.readyToEdit()) return;
    destination.update(items => [...items, this.fields()]);
    source.set(history.slice(0, -1));
    this.applyEdit(snapshot);
  }

  private resetEditHistory(): void {
    this.undoStack.set([]);
    this.redoStack.set([]);
  }

  private update(change: (fields: SurveyField[]) => SurveyField[]): boolean {
    if (this.editingBlocked() || !this.readyToEdit()) return false;
    const current = this.fields();
    const next = change(current);
    if (next.length === current.length && next.every((item, index) => item === current[index])) return false;
    this.undoStack.update(items => [...items.slice(1 - QUESTION_HISTORY_LIMIT), current]);
    this.redoStack.set([]);
    this.applyEdit(next);
    return true;
  }

  private applyEdit(fields: SurveyField[]): void {
    this.fields.set(fields);
    this.confirmingPublish.set(false);
    this.changed.set(true);
    this.saved.set(false);
    this.scheduleAutosave();
  }

  private scheduleAutosave(): void {
    this.cancelAutosave();
    this.autosaveTimer = setTimeout(() => {
      this.autosaveTimer = undefined;
      this.persistDraft();
    }, DRAFT_AUTOSAVE_DELAY_MS);
  }

  private cancelAutosave(): void {
    clearTimeout(this.autosaveTimer);
    this.autosaveTimer = undefined;
  }

  private write(body: unknown): void {
    if (this.busy() || this.status() === 'conflict') return;
    this.cancelAutosave();
    const submittedFields = this.fields();
    this.status.set('saving');
    this.saved.set(false);
    this.api.command<QuestionDraft>('PUT', this.path() + '/question-draft', body)
      .pipe(takeUntilDestroyed(this.destroy)).subscribe({
        next: draft => {
          if (this.fields() !== submittedFields) {
            this.revision.set(draft.revision);
            this.status.set('ready');
            this.scheduleAutosave();
            return;
          }
          this.receive(draft);
          this.saved.set(true);
        },
        error: error => {
          this.cancelAutosave();
          this.fail(error);
        },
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
        this.resetEditHistory();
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
