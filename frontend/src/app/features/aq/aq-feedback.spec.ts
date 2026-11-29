import { HttpErrorResponse } from '@angular/common/http';
import { TestBed } from '@angular/core/testing';
import { provideRouter } from '@angular/router';
import { RouterTestingHarness } from '@angular/router/testing';
import { EMPTY, of, Subject, throwError } from 'rxjs';
import { RealtimeFacade } from '../../core/realtime/realtime.facade';
import { AqApi } from './aq-api';
import { AqFeedbackDetail, AqFeedbackInbox } from './aq-feedback';

describe('AQ historical answer labels', () => {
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

  beforeEach(() => {
    TestBed.configureTestingModule({
      providers: [
        provideRouter([
          { path: 'feedback/:presentationId', component: AqFeedbackDetail },
          { path: 'inbox', component: AqFeedbackInbox },
        ]),
        {
          provide: RealtimeFacade, useValue: {
            registerProtectedStateClearer: () => () => undefined,
            registerCatchUp: () => () => undefined,
            durableEvents$: EMPTY,
            initialSynchronizationSettled: () => true,
          },
        },
        {
          provide: AqApi, useValue: {
            read: (path: string) => {
              switch (path) {
                case 'presentations/presentation/feedback':
                  return of({ items: [answerRow] });
                case 'presentations/presentation/feedback-summary':
                  return of({ responses: 1, questions: [] });
                case 'feedback/inbox':
                  return of({
                    unreadCount: 1,
                    items: [{ submission: answerRow, readerState: { observedRevision: 1, isRead: false } }],
                  });
                default:
                  return of({ items: [] });
              }
            },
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
});

describe('AQ moderation queue continuation', () => {
  const openedAtUtc = '2026-11-29T01:00:00Z';
  const report = (index: number) => ({
    openedAtUtc, report: { reportId: `report-${index}`, state: 'open', versionNo: 1 },
  });
  const read = vi.fn();

  beforeEach(() => {
    read.mockReset();
    TestBed.configureTestingModule({
      providers: [
        provideRouter([{ path: 'feedback/:presentationId', component: AqFeedbackDetail }]),
        {
          provide: RealtimeFacade, useValue: {
            registerProtectedStateClearer: () => () => undefined,
            registerCatchUp: () => () => undefined,
            durableEvents$: EMPTY,
            initialSynchronizationSettled: () => true,
          },
        },
        { provide: AqApi, useValue: { read } },
      ],
    });
  });

  function reviewButtons(root: HTMLElement): HTMLButtonElement[] {
    return Array.from(root.querySelectorAll<HTMLButtonElement>('button'))
      .filter(button => button.textContent?.includes('通報を確認する'));
  }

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
