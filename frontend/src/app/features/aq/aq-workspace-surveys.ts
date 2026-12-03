import { Component, DestroyRef, computed, effect, inject, signal, untracked } from '@angular/core';
import { takeUntilDestroyed, toSignal } from '@angular/core/rxjs-interop';
import { ActivatedRoute, RouterLink } from '@angular/router';
import { map } from 'rxjs';
import { I18nService } from '../../core/i18n/i18n.service';
import { WorkspaceSelectionFacade } from '../../core/workspace/workspace-selection.facade';
import { AQ_PRESENTATION_FEEDBACK_TEMPLATE, AqApi, Page, aqSegment, surveyFormCreateBody } from './aq-api';
import { AqWorkspaceDraftEditor } from './aq-workspace-draft-editor';

interface SurveySummary { id: string; title: string; versionNo?: number; canPublishFirstVersion?: boolean }

const copy = {
  en: { back: 'Presentation event management', heading: 'Workspace survey forms', title: 'Survey title',
    create: 'Create survey draft', template: 'Form template', blank: 'Blank form',
    standard: 'Standard templates', presentationFeedback: 'Presentation feedback', loading: 'Loading…', error: 'The survey drafts could not be loaded or changed.',
    edit: 'Edit draft', empty: 'No survey forms in this workspace.', more: 'Load more', retry: 'Reload', created: 'Survey draft created.', published: 'Survey version published.' },
  ja: { back: '発表イベントの運営', heading: 'ワークスペースのアンケート', title: 'アンケート名',
    create: '下書きを作成', template: 'フォームのテンプレート', blank: '空のフォーム',
    standard: '標準テンプレート', presentationFeedback: '発表へのフィードバック', loading: '読み込み中…', error: 'アンケートを読み込めないか、変更できませんでした。',
    edit: '下書きを編集', empty: 'このワークスペースにはアンケートがありません。', more: 'さらに表示', retry: '再読み込み', created: '下書きを作成しました。', published: 'アンケートの版を公開しました。' },
} as const;

@Component({
  imports: [RouterLink, AqWorkspaceDraftEditor],
  styleUrl: './aq-page.css',
  template: `
    <section class="aq-page" [attr.lang]="i18n.localeTag()">
      <a routerLink="/aq/manage">{{ labels().back }}</a>
      <h1>{{ labels().heading }}</h1>
      @if (busy()) { <p role="status">{{ labels().loading }}</p> }
      @if (failed()) {
        <p role="alert">{{ labels().error }}</p>
        <button type="button" [disabled]="busy()" (click)="load()">{{ labels().retry }}</button>
      }
      @if (created()) { <p role="status">{{ labels().created }}</p> }
      @if (publishedVersion()) { <p role="status">{{ labels().published }}</p> }
      @if (editing(); as form) {
        <app-aq-workspace-draft-editor [formId]="form.id" [title]="form.title" [formVersionNo]="form.versionNo"
          [canPublishFirstVersion]="form.canPublishFirstVersion === true"
          (closed)="closeEditor()" (published)="publicationCompleted($event)" />
      } @else if (page(); as available) {
        <form (submit)="create($event)">
          <label>{{ labels().title }}
            <input type="text" required maxlength="200" [value]="title()" (input)="title.set($any($event.target).value)">
          </label>
          <label>{{ labels().template }}
            <select [disabled]="busy()" (change)="templateVersion.set($any($event.target).value)">
              <option value="" [selected]="!templateVersion()">{{ labels().blank }}</option>
              <optgroup [label]="labels().standard">
                <option [value]="presentationFeedbackTemplate" [selected]="templateVersion() === presentationFeedbackTemplate">
                  {{ labels().presentationFeedback }}
                </option>
              </optgroup>
            </select>
          </label>
          <button type="submit" [disabled]="busy()">{{ labels().create }}</button>
        </form>
        <ul class="aq-list">
          @for (form of available.items; track form.id) {
            <li class="aq-actions">
              <span>{{ form.title }}</span>
              <button type="button" [disabled]="busy()" [attr.aria-label]="labels().edit + ' · ' + form.title"
                (click)="editing.set(form)">{{ labels().edit }}</button>
            </li>
          } @empty { <li>{{ labels().empty }}</li> }
        </ul>
        @if (available.nextCursor) {
          <button type="button" [disabled]="busy()" (click)="load(available.nextCursor)">{{ labels().more }}</button>
        }
      }
    </section>
  `,
})
export class AqWorkspaceSurveys {
  protected readonly i18n = inject(I18nService);
  protected readonly labels = computed(() => copy[this.i18n.locale()]);
  private readonly api = inject(AqApi);
  private readonly destroy = inject(DestroyRef);
  private readonly selection = inject(WorkspaceSelectionFacade).selection;
  private readonly routeWorkspace = toSignal(inject(ActivatedRoute).paramMap.pipe(
    map(params => params.get('workspaceId'))), { initialValue: null });
  private readonly scope = computed(() => {
    const workspaceId = this.routeWorkspace();
    return workspaceId && this.selection().workspaceId === workspaceId ? workspaceId : null;
  });
  private revision = 0;
  protected readonly page = signal<Page<SurveySummary> | null>(null);
  protected readonly title = signal('');
  protected readonly presentationFeedbackTemplate = AQ_PRESENTATION_FEEDBACK_TEMPLATE;
  protected readonly templateVersion = signal('');
  protected readonly editing = signal<SurveySummary | null>(null);
  protected readonly busy = signal(false);
  protected readonly failed = signal(false);
  protected readonly created = signal(false);
  protected readonly publishedVersion = signal<number | null>(null);

  constructor() {
    effect(() => {
      const scope = this.scope();
      this.revision++;
      this.page.set(null);
      this.editing.set(null);
      this.title.set('');
      this.templateVersion.set('');
      this.failed.set(false);
      this.created.set(false);
      this.publishedVersion.set(null);
      this.busy.set(false);
      if (scope) untracked(() => this.load());
    });
  }

  protected publicationCompleted(versionNo: number): void {
    this.publishedVersion.set(versionNo);
    this.closeEditor();
  }

  protected closeEditor(): void {
    this.editing.set(null);
    this.load();
  }

  protected load(cursor?: string): void {
    const scope = this.scope();
    if (!scope || this.busy()) return;
    const revision = ++this.revision;
    this.busy.set(true);
    this.failed.set(false);
    this.api.read<Page<SurveySummary>>('workspaces/' + aqSegment(scope) + '/survey-forms', cursor ? { cursor } : {})
      .pipe(takeUntilDestroyed(this.destroy)).subscribe({
        next: value => {
          if (!this.current(scope, revision)) return;
          this.page.set(cursor ? { ...value, items: [...(this.page()?.items ?? []), ...value.items] } : value);
          this.busy.set(false);
        },
        error: () => this.fail(scope, revision),
      });
  }

  protected create(event: Event): void {
    event.preventDefault();
    const scope = this.scope();
    const title = this.title().trim();
    if (!scope || !title || !this.page() || this.busy()) return;
    const revision = ++this.revision;
    this.busy.set(true);
    this.failed.set(false);
    this.created.set(false);
    this.api.command<{ id: string; versionNo: number }>('POST', 'forms', surveyFormCreateBody('workspace', scope, title, this.templateVersion()))
      .pipe(takeUntilDestroyed(this.destroy)).subscribe({
        next: () => {
          if (!this.current(scope, revision)) return;
          this.title.set('');
          this.templateVersion.set('');
          this.created.set(true);
          this.busy.set(false);
          this.load();
        },
        error: () => this.fail(scope, revision),
      });
  }

  private current(scope: string, revision: number): boolean {
    return this.scope() === scope && this.revision === revision;
  }

  private fail(scope: string, revision: number): void {
    if (!this.current(scope, revision)) return;
    this.page.set(null);
    this.failed.set(true);
    this.busy.set(false);
  }
}
