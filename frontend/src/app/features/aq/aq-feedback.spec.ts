import { HttpErrorResponse } from '@angular/common/http';
import { TestBed } from '@angular/core/testing';
import { provideRouter } from '@angular/router';
import { RouterTestingHarness } from '@angular/router/testing';
import { EMPTY, of, Subject, throwError } from 'rxjs';
import { I18nService } from '../../core/i18n/i18n.service';
import { RealtimeFacade } from '../../core/realtime/realtime.facade';
import { AqApi } from './aq-api';
import { AqFeedbackDetail, AqFeedbackInbox } from './aq-feedback';

describe('AQ historical answer labels', () => {
  let feedbackClearer: (() => void) | undefined;
  let summaryMode: 'empty' | 'available' | 'withdrawn' | 'revoked';
  let exportState: 'ready' | 'queued';
  const answerRow = {
    id: 'synthetic-response',
    presentationId: 'presentation',
    submittedAt: '2026-11-28T09:00:00Z',
    answers: [
      {
        id: 'synthetic-answer-one',
        fieldKey: 'internal-question-key',
        label: 'Published question label',
        visibility: 'visible',
        value: 'internal-option-key',
        choiceLabels: ['Published option label'],
      },
      {
        id: 'synthetic-answer-two',
        fieldKey: 'internal-old-key',
        visibility: 'visible',
        value: ['internal-unavailable-key'],
        choiceLabels: [null],
      },
      { id: 'answer-legacy-list', fieldKey: 'internal-legacy', visibility: 'visible', value: ['internal-legacy-option'] },
      { id: 'answer-text', fieldKey: 'internal-text', label: 'Note', visibility: 'visible', value: 'Keep the examples' },
      { id: 'answer-number', fieldKey: 'internal-number', label: 'Rating', visibility: 'visible', value: 0 },
      { id: 'answer-true', fieldKey: 'internal-true', label: 'Readable', visibility: 'visible', value: true },
      { id: 'answer-false', fieldKey: 'internal-false', label: 'Too long', visibility: 'visible', value: false },
      { id: 'answer-empty', fieldKey: 'internal-empty', label: 'Optional', visibility: 'visible' },
      {
        id: 'answer-hidden',
        fieldKey: 'internal-hidden',
        label: 'Moderated question',
        visibility: 'hidden',
        visibilityVersionNo: 2,
      },
    ],
  };

  const command = vi.fn((_method: string, path: string) => of(path.endsWith('/download-grants')
    ? { grantId: 'grant' } : { exportRequestId: 'export' }));
  const download = vi.fn(() => of(new Blob(['{}'], { type: 'application/json' })));
  const queriedFeedback = vi.fn();

  beforeEach(() => {
    command.mockClear();
    download.mockClear();
    queriedFeedback.mockClear();
    feedbackClearer = undefined;
    summaryMode = 'empty';
    exportState = 'ready';
    TestBed.configureTestingModule({
      providers: [
        provideRouter([
          { path: 'feedback/:presentationId', component: AqFeedbackDetail },
          { path: 'inbox', component: AqFeedbackInbox },
        ]),
        {
          provide: RealtimeFacade, useValue: {
            registerProtectedStateClearer: (_key: string, clearer: () => void) => {
              feedbackClearer = clearer;
              return () => undefined;
            },
            registerCatchUp: () => () => undefined,
            durableEvents$: EMPTY,
            initialSynchronizationSettled: () => summaryMode === 'empty',
          },
        },
        {
          provide: AqApi, useValue: {
            read: (path: string, query?: Record<string, string>) => {
              switch (path) {
                case 'presentations/presentation/feedback':
                  queriedFeedback(path, query);
                  if (query?.['fieldKey'] === 'internal-number') {
                    return of({
                      items: [{
                        ...answerRow,
                        id: query['cursor'] ? 'older-number' : 'recent-number',
                        answers: [{ ...answerRow.answers[4], value: query['cursor'] ? 12 : 17 }],
                      }],
                      nextCursor: query['cursor'] ? undefined : 'number-cursor',
                    });
                  }
                  return of({ items: [answerRow] });
                case 'presentations/presentation/feedback-summary':
                  queriedFeedback(path, query);
                  if (summaryMode === 'revoked') {
                    return throwError(() => new HttpErrorResponse({ status: 403 }));
                  }
                  if (summaryMode === 'available') {
                    return of({
                      responses: 1,
                      questions: [{
                        fieldKey: 'internal-number', labels: ['Withdrawn rating'], denominator: 1, mean: 17,
                        statistics: {
                          mean: '17', median: '17', lowerQuartile: '17', upperQuartile: '17',
                          populationStandardDeviation: 0, modes: ['17'], frequencies: [{ value: '17', responses: 1 }],
                        },
                      }],
                    });
                  }
                  return of({ responses: 1, questions: [] });
                case 'me/presentation-feedback':
                  return of({ items: [{ presentation: { id: 'presentation' }, capabilities: { exportAggregate: true } }] });
                case 'presentation-feedback-exports/export':
                  return of({ state: exportState });
                case 'feedback/inbox':
                  return of({
                    unreadCount: 1,
                    items: [{ submission: answerRow, readerState: { observedRevision: 1, isRead: false } }],
                  });
                default:
                  return of({ items: [] });
              }
            },
            command,
            download,
          },
        },
      ],
    });
  });

  it.each(['/feedback/presentation', '/inbox'])('shows published choice labels and omits internal keys on %s', async path => {
    const harness = await RouterTestingHarness.create(path);
    const text = harness.routeNativeElement?.textContent;
    expect(text).toContain('Published option label');
    expect(text).toContain('選択肢名を確認できません');
    expect(text).not.toContain('internal-');
  });

  it.each([
    ['/feedback/presentation',
      ['Note Keep the examples', 'Rating 0', 'Readable はい', 'Too long いいえ', 'Optional', 'Moderated question · 非表示']],
    ['/inbox', ['Keep the examples', '0', 'はい', 'いいえ', '']],
  ])('preserves ordinary answer rendering and visibility on %s', async (path, expected) => {
    const harness = await RouterTestingHarness.create(path);
    const paragraphs = Array.from(harness.routeNativeElement!.querySelectorAll('p'), row => row.textContent!.trim());
    expect(paragraphs).toEqual(expect.arrayContaining(expected));
    expect(paragraphs.filter(text => text.includes('選択肢名を確認できません'))).toHaveLength(2);
    if (path === '/inbox') {
      expect(harness.routeNativeElement!.textContent).not.toContain('Moderated question');
    }
  });

  it.each(['json', 'xlsx', 'pdf'])('prepares an authorized aggregate and obtains a keyed grant before saving %s', async format => {
    const createUrl = vi.spyOn(URL, 'createObjectURL').mockReturnValue('blob:synthetic-aq-export');
    let filename = '';
    const linkClick = vi.spyOn(HTMLAnchorElement.prototype, 'click').mockImplementation(function (this: HTMLAnchorElement) {
      filename = this.download;
    });
    try {
      const harness = await RouterTestingHarness.create('/feedback/presentation');
      const root = harness.routeNativeElement!;
      const button = (label: string) => [...root.querySelectorAll('button')]
        .find(item => item.textContent?.trim() === label);
      expect(button('詳細を準備')).toBeUndefined();
      expect(button(format.toUpperCase() + 'を確認・保存')).toBeUndefined();
      button('集計を準備')!.click();
      harness.detectChanges();
      button(format.toUpperCase() + 'を確認・保存')!.click();
      expect(command).toHaveBeenNthCalledWith(1, 'POST', 'presentations/presentation/feedback-export',
        expect.objectContaining({ mode: 'aggregate' }), expect.any(String));
      expect(command).toHaveBeenNthCalledWith(2, 'POST', 'presentation-feedback-exports/export/download-grants',
        {}, expect.any(String));
      expect(download).toHaveBeenCalledWith('presentation-feedback-exports/export/download-grants/grant/content', { format });
      expect(filename).toBe('presentation-feedback.' + format);
    } finally {
      linkClick.mockRestore();
      createUrl.mockRestore();
    }
  });

  it('switches the protected export controls and current status between English and Japanese', async () => {
    const i18n = TestBed.inject(I18nService);
    const original = i18n.locale();
    exportState = 'queued';
    try {
      i18n.setLocale('en');
      const harness = await RouterTestingHarness.create('/feedback/presentation');
      const root = harness.routeNativeElement!;
      const button = (label: string) => [...root.querySelectorAll('button')]
        .find(item => item.textContent?.trim() === label);
      const prepare = button('Prepare summary export')!;
      expect(prepare.closest('[lang]')?.getAttribute('lang')).toBe('en');
      expect(button('Prepare detailed export')).toBeUndefined();
      expect(button('Check and save JSON')).toBeUndefined();
      prepare.click();
      harness.detectChanges();
      button('Check and save JSON')!.click();
      harness.detectChanges();
      expect(root.querySelector('[role="status"][lang="en"]')?.textContent).toBe('Preparing the export.');
      expect(command).toHaveBeenCalledTimes(1);
      expect(download).not.toHaveBeenCalled();

      i18n.setLocale('ja');
      harness.detectChanges();
      expect(button('JSONを確認・保存')?.closest('[lang]')?.getAttribute('lang')).toBe('ja');
      expect(root.querySelector('[role="status"][lang="ja"]')?.textContent).toBe('出力を準備中です。');
      expect(command).toHaveBeenCalledTimes(1);
    } finally {
      i18n.setLocale(original);
    }
  });

  it('clears the rendered chart and table when the protected summary refresh is denied', async () => {
    summaryMode = 'available';
    const harness = await RouterTestingHarness.create('/feedback/presentation');
    const root = harness.routeNativeElement!;
    expect(root.querySelector('.aq-box-plot')).not.toBeNull();
    expect(root.querySelector('.aq-box-values')?.textContent).toContain('17');

    summaryMode = 'revoked';
    feedbackClearer!();
    harness.detectChanges();

    expect(root.querySelector('.aq-box-plot')).toBeNull();
    expect(root.querySelector('.aq-box-values')).toBeNull();
    expect(root.textContent).not.toContain('Withdrawn rating');
    expect(root.querySelector('[role="alert"]')?.textContent).toContain('フィードバックを表示できません');
  });

  it('requests question-scoped pages and leaves the presentation totals intact', async () => {
    summaryMode = 'available';
    const harness = await RouterTestingHarness.create('/feedback/presentation');
    const root = harness.routeNativeElement!;
    expect(root.textContent).toContain('Keep the examples');
    const select = root.querySelector<HTMLSelectElement>('select[aria-describedby="aq-feedback-question-scope"]')!;
    expect([...select.options].map(option => option.textContent?.trim())).toEqual(['すべての設問', 'Withdrawn rating']);
    select.value = 'internal-number';
    select.dispatchEvent(new Event('change'));
    harness.detectChanges();

    expect(queriedFeedback).toHaveBeenCalledWith('presentations/presentation/feedback', { fieldKey: 'internal-number' });
    expect(queriedFeedback).toHaveBeenLastCalledWith('presentations/presentation/feedback-summary', undefined);
    expect(root.querySelector('.aq-response-total')?.textContent).toContain('回答数 1');
    expect(root.textContent).toContain('Rating 17');
    expect(root.textContent).not.toContain('Keep the examples');

    const more = [...root.querySelectorAll('button')].find(button => button.textContent?.trim() === 'さらに表示')!;
    more.click();
    harness.detectChanges();
    expect(queriedFeedback).toHaveBeenCalledWith('presentations/presentation/feedback', {
      fieldKey: 'internal-number', cursor: 'number-cursor',
    });
    expect(root.textContent).toContain('Rating 17');
    expect(root.textContent).toContain('Rating 12');

    select.value = '';
    select.dispatchEvent(new Event('change'));
    harness.detectChanges();
    expect(queriedFeedback.mock.calls.slice(-2)).toEqual([
      ['presentations/presentation/feedback', {}], ['presentations/presentation/feedback-summary', undefined],
    ]);
    expect(root.textContent).toContain('Keep the examples');
    expect(root.textContent).not.toContain('Rating 12');
  });

  it('discards the filtered response when its eligible question disappears on refresh', async () => {
    summaryMode = 'available';
    const harness = await RouterTestingHarness.create('/feedback/presentation');
    const root = harness.routeNativeElement!;
    const select = root.querySelector<HTMLSelectElement>('select[aria-describedby="aq-feedback-question-scope"]')!;
    select.value = 'internal-number';
    select.dispatchEvent(new Event('change'));
    harness.detectChanges();
    expect(root.textContent).toContain('Rating 17');

    summaryMode = 'withdrawn';
    feedbackClearer!();
    harness.detectChanges();

    expect(root.querySelector('select[aria-describedby="aq-feedback-question-scope"]')).toBeNull();
    expect(root.textContent).not.toContain('Rating 17');
    expect(root.textContent).not.toContain('Withdrawn rating');
    expect(root.textContent).toContain('Keep the examples');
    expect(queriedFeedback.mock.calls.slice(-2)).toEqual([
      ['presentations/presentation/feedback', {}], ['presentations/presentation/feedback-summary', undefined],
    ]);
  });
});

describe('AQ moderation queue continuation', () => {
  const openedAtUtc = '2026-11-29T01:00:00Z';
  const report = (index: number) => ({
    openedAtUtc, report: { reportId: `report-${index}`, state: 'open', versionNo: 1 },
  });
  const read = vi.fn();
  const command = vi.fn();
  let invalidations: Subject<{ eventType: string; aggregateId: string }>;
  let clearProtectedState: () => void;

  beforeEach(() => {
    read.mockReset();
    command.mockReset();
    invalidations = new Subject();
    TestBed.configureTestingModule({
      providers: [
        provideRouter([{ path: 'feedback/:presentationId', component: AqFeedbackDetail }]),
        {
          provide: RealtimeFacade, useValue: {
            registerProtectedStateClearer: (_: string, clear: () => void) => {
              clearProtectedState = clear;
              return () => undefined;
            },
            registerCatchUp: () => () => undefined,
            durableEvents$: invalidations,
            initialSynchronizationSettled: () => true,
          },
        },
        { provide: AqApi, useValue: { read, command } },
      ],
    });
  });

  function reviewButtons(root: HTMLElement): HTMLButtonElement[] {
    return Array.from(root.querySelectorAll<HTMLButtonElement>('button'))
      .filter(button => button.textContent?.includes('通報を確認する'));
  }

  it('creates a follow-up Task only on an explicit click and keeps report resolution available', async () => {
    const entry = report(1);
    const task = { projectId: 'project-id', taskId: 'task-id' };
    let created = false;
    let canReview = true;
    read.mockImplementation((path: string) => {
      if (path.endsWith('/feedback-reports')) return of({ items: [entry] });
      if (path.endsWith('/feedback-summary')) return of({ responses: 0, questions: [] });
      if (path === 'feedback/reports/report-1') {
        if (!canReview) return throwError(() => new HttpErrorResponse({ status: 404 }));
        return of({
          report: { ...entry.report, versionNo: created ? 2 : 1 },
          reason: 'Synthetic reason',
          ...(created ? { followUpTask: task } : { canCreateFollowUpTask: true }),
        });
      }
      return of({ items: [] });
    });
    command.mockImplementation(() => {
      created = true;
      return of({ report: { ...entry.report, versionNo: 2 }, followUpTask: task });
    });
    const harness = await RouterTestingHarness.create('/feedback/presentation');
    const root = harness.routeNativeElement!;
    reviewButtons(root)[0].click();
    harness.detectChanges();
    expect(command).not.toHaveBeenCalled();

    const create = Array.from(root.querySelectorAll<HTMLButtonElement>('button')).find(button =>
      /タスクを作成|Create follow-up Task/.test(button.textContent ?? ''));
    expect(create).toBeDefined();
    create!.click();
    harness.detectChanges();

    expect(command).toHaveBeenCalledExactlyOnceWith('POST', 'feedback/reports/report-1/follow-up-task',
      { expectedVersionNo: 1 });
    const taskLink = () => root.querySelector('a[href="/projects/project-id/tasks/task-id"]');
    expect(taskLink()).not.toBeNull();
    expect(root.querySelector('button[type="submit"]')?.textContent).toContain('処理結果を保存');

    const invalidate = () => {
      invalidations.next({ eventType: 'Feedback.PresentationInvalidated.v1', aggregateId: 'presentation' });
      harness.detectChanges();
    };
    invalidate();
    expect(taskLink()).not.toBeNull();

    canReview = false;
    invalidate();
    expect(taskLink()).toBeNull();
    expect(root.textContent).not.toContain('Synthetic reason');

    canReview = true;
    invalidate();
    reviewButtons(root)[0].click();
    harness.detectChanges();
    expect(taskLink()).not.toBeNull();
    clearProtectedState();
    harness.detectChanges();
    expect(taskLink()).toBeNull();
  });

  it('continues authorized reports even when the current feedback page has no visible answers', async () => {
    const next = new Subject<{ items: ReturnType<typeof report>[] }>();
    read.mockImplementation((path: string, params?: Record<string, string>) => {
      if (path.endsWith('/feedback-reports')) {
        return params?.['cursor'] ? next : of({ items: Array.from({ length: 25 }, (_, index) => report(index)), nextCursor: 'next' });
      }
      if (path.endsWith('/feedback-summary')) return of({ responses: 0, questions: [] });
      return of({ items: [] });
    });
    const harness = await RouterTestingHarness.create('/feedback/presentation');
    const root = harness.routeNativeElement!;
    expect(reviewButtons(root)).toHaveLength(25);
    const more = root.querySelector<HTMLButtonElement>('[data-testid="aq-more-reports"]')!;
    more.click();
    more.click();
    harness.detectChanges();
    expect(more.disabled).toBe(true);
    const continuation = read.mock.calls.filter(([, params]) => params?.['cursor'] === 'next');
    expect(continuation).toEqual([['presentations/presentation/feedback-reports', { state: 'open', cursor: 'next' }]]);

    next.next({ items: [report(24), report(25)] });
    next.complete();
    harness.detectChanges();
    expect(reviewButtons(root)).toHaveLength(26);
    expect(root.querySelector('[data-testid="aq-more-reports"]')).toBeNull();
  });

  it('clears the protected queue after a denied continuation and ignores an earlier report detail response', async () => {
    const pendingReason = new Subject<{ report: ReturnType<typeof report>['report']; reason: string }>();
    read.mockImplementation((path: string, params?: Record<string, string>) => {
      if (path.endsWith('/feedback-reports')) {
        return params?.['cursor']
          ? throwError(() => new HttpErrorResponse({ status: 404 }))
          : of({ items: [report(1)], nextCursor: 'next' });
      }
      if (path === 'feedback/reports/report-1') return pendingReason;
      if (path.endsWith('/feedback-summary')) return of({ responses: 0, questions: [] });
      return of({ items: [] });
    });

    const harness = await RouterTestingHarness.create('/feedback/presentation');
    const root = harness.routeNativeElement!;
    reviewButtons(root)[0].click();
    root.querySelector<HTMLButtonElement>('[data-testid="aq-more-reports"]')!.click();
    pendingReason.next({ report: report(1).report, reason: 'Synthetic sensitive detail' });
    pendingReason.complete();
    harness.detectChanges();

    expect(reviewButtons(root)).toHaveLength(0);
    expect(root.querySelector('[data-testid="aq-more-reports"]')).toBeNull();
    expect(root.textContent).not.toContain('Synthetic sensitive detail');
    expect(root.textContent).not.toContain('未解決の通報');
  });

  it('refreshes the open queue when an authorized detail is already resolved', async () => {
    let resolved = false;
    const queue = vi.fn(() => of({ items: resolved ? [] : [report(1)] }));
    read.mockImplementation((path: string) => {
      if (path.endsWith('/feedback-reports')) return queue();
      if (path === 'feedback/reports/report-1') {
        resolved = true;
        return of({ report: { ...report(1).report, state: 'resolved', versionNo: 2 }, reason: 'Closed case' });
      }
      if (path.endsWith('/feedback-summary')) return of({ responses: 0, questions: [] });
      return of({ items: [] });
    });
    const harness = await RouterTestingHarness.create('/feedback/presentation');
    const root = harness.routeNativeElement!;
    const initialReads = queue.mock.calls.length;
    reviewButtons(root)[0].click();
    harness.detectChanges();

    expect(queue).toHaveBeenCalledTimes(initialReads + 1);
    expect(reviewButtons(root)).toHaveLength(0);
    expect(root.textContent).toContain('未解決の通報はありません');
    expect(root.textContent).not.toContain('Closed case');
  });

  it('clears earlier report details when another moderation read loses access', async () => {
    read.mockImplementation((path: string) => {
      if (path.endsWith('/feedback-reports')) return of({ items: [report(1), report(2)] });
      if (path === 'feedback/reports/report-1') return of({ report: report(1).report, reason: 'Earlier detail' });
      if (path === 'feedback/reports/report-2') return throwError(() => new HttpErrorResponse({ status: 404 }));
      if (path.endsWith('/feedback-summary')) return of({ responses: 0, questions: [] });
      return of({ items: [] });
    });
    const harness = await RouterTestingHarness.create('/feedback/presentation');
    const root = harness.routeNativeElement!;
    reviewButtons(root)[0].click();
    harness.detectChanges();
    expect(root.textContent).toContain('Earlier detail');

    reviewButtons(root)[1].click();
    harness.detectChanges();
    expect(root.textContent).not.toContain('Earlier detail');
    expect(reviewButtons(root)).toHaveLength(0);
  });


  it('resets the resolution draft when another report is selected', async () => {
    read.mockImplementation((path: string) => {
      if (path.endsWith('/feedback-reports')) return of({ items: [report(1), report(2)] });
      if (path === 'feedback/reports/report-1') return of({ report: report(1).report, reason: 'First report' });
      if (path === 'feedback/reports/report-2') return of({ report: report(2).report, reason: 'Second report' });
      if (path.endsWith('/feedback-summary')) return of({ responses: 0, questions: [] });
      return of({ items: [] });
    });
    const harness = await RouterTestingHarness.create('/feedback/presentation');
    const root = harness.routeNativeElement!;
    reviewButtons(root)[0].click();
    harness.detectChanges();
    const form = root.querySelector<HTMLFormElement>('form')!;
    const reason = form.querySelector('textarea')!;
    const resolution = form.querySelector('select')!;
    reason.value = 'Draft for the first report';
    reason.dispatchEvent(new Event('input'));
    resolution.value = 'dismiss';
    resolution.dispatchEvent(new Event('change'));
    harness.detectChanges();

    reviewButtons(root)[1].click();
    harness.detectChanges();
    expect(root.textContent).toContain('Second report');
    expect(reason.value).toBe('');
    expect(resolution.value).toBe('resolve');
  });

});
