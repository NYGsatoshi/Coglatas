import { HttpErrorResponse } from '@angular/common/http';
import { TestBed } from '@angular/core/testing';
import { provideRouter } from '@angular/router';
import { RouterTestingHarness } from '@angular/router/testing';
import { EMPTY, of, throwError } from 'rxjs';
import { RealtimeFacade } from '../../core/realtime/realtime.facade';
import { AqApi } from './aq-api';
import { AqFeedbackDetail, AqFeedbackInbox } from './aq-feedback';

describe('AQ historical answer labels', () => {
  let feedbackClearer: (() => void) | undefined;
  let summaryMode: 'empty' | 'available' | 'revoked';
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

  beforeEach(() => {
    command.mockClear();
    download.mockClear();
    feedbackClearer = undefined;
    summaryMode = 'empty';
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
            read: (path: string) => {
              switch (path) {
                case 'presentations/presentation/feedback':
                  return of({ items: [answerRow] });
                case 'presentations/presentation/feedback-summary':
                  if (summaryMode === 'revoked') {
                    return throwError(() => new HttpErrorResponse({ status: 403 }));
                  }
                  if (summaryMode === 'available') {
                    return of({
                      responses: 1,
                      questions: [{
                        fieldKey: 'number', labels: ['Withdrawn rating'], denominator: 1, mean: 17,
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
                  return of({ state: 'ready' });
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

  it.each(['json', 'xlsx'])('prepares an authorized aggregate and obtains a keyed grant before saving %s', async format => {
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
});
