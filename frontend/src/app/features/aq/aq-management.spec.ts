import { signal } from '@angular/core';
import { HttpErrorResponse } from '@angular/common/http';
import { TestBed } from '@angular/core/testing';
import { By } from '@angular/platform-browser';
import { provideRouter } from '@angular/router';
import { RouterTestingHarness } from '@angular/router/testing';
import { EMPTY, Observable, of, Subject, throwError } from 'rxjs';
import { I18nService } from '../../core/i18n/i18n.service';
import { RealtimeFacade, type RealtimeCatchUpCallback } from '../../core/realtime/realtime.facade';
import { AqApi, SurveyField } from './aq-api';
import { AqManagement } from './aq-management';
import { AqQrHistory } from './aq-qr-history';

describe('AqManagement workspace navigation', () => {
  const fields: SurveyField[] = [
    { fieldKey: 'first', label: 'First', type: 'text', required: true, options: [] },
    { fieldKey: 'second', label: 'Second', type: 'singleChoice', required: false,
      options: [{ optionKey: 'a', label: 'Option A' }, { optionKey: 'b', label: 'Option B' }] },
  ];
  const command = vi.fn();
  const memberReader = vi.fn(() => of([]));
  const download = vi.fn();
  let catchUp: RealtimeCatchUpCallback;
  let clearReportCount: () => void;
  let programPublished = false;
  let shareCode = 'a';
  const surveyUrl = () => 'https://example.test/app/aq/surveys/' + shareCode.repeat(64);
  const share = () => of({ title: '発表 A', surveyUrl: surveyUrl(),
    pngBase64: 'iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAQAAAC1HAwCAAAAC0lEQVR42mP8/x8AAwMCAO+aW5kAAAAASUVORK5CYII=' });
  function readDefault(path: string): Observable<unknown> {
    switch (path) {
      case 'events/event/feedback-settings':
      case 'events/other/feedback-settings':
        return of({ versionNo: 1, programCodeState: 'unissued', settings: {
          nameMode: 'anonymous', publicFields: [], programTargets: [], programPublished,
          receptionStopped: false, resultsStopped: false, accountBindingAllowed: false, timeZone: 'Asia/Tokyo',
          startAt: '2026-11-29T00:00:00Z', endAt: '2026-11-29T08:00:00Z',
        } });
      case 'events/event/presentations':
        return of({ items: [{ presentation: { id: 'presentation', title: '発表 A' }, versionNo: 1 }] });
      case 'events/event/survey-campaigns':
        return of({ items: [{ id: 'campaign', eventId: 'event', formDefinitionId: 'form', enabled: true, published: true, versionNo: 2,
          responseCapacity: { limit: 5, historyReconciled: true, cumulativeAcceptedCount: '9007199254740993' } }] });
      case 'survey-campaigns/campaign/targets':
        return of({ items: [{ id: 'target', campaignId: 'campaign', presentationId: 'presentation', versionNo: 3,
          settings: { enabled: true, resultsStopped: false, receptionStopped: false, requiresConfirmation: false },
          effectiveStartsAt: '2026-11-29T00:00:00Z', effectiveEndsAt: '2026-11-29T08:00:00Z',
          responseCapacity: { limit: null, historyReconciled: false, cumulativeAcceptedCount: '107' } }] });
      case 'survey-campaigns/campaign/qr-share':
        return share();
      case 'forms':
        return of({ items: [{ id: 'form', title: 'Form', versionNo: 1 }] });
      case 'forms/form/versions':
        return of({ items: [{ id: 'version', versionNo: 1, state: 'published' }] });
      case 'forms/form/versions/version':
        return of({ fields });
      default:
        return of({ items: [] });
    }
  }
  const read = vi.fn((path: string, _params?: Record<string, string>) => readDefault(path));

  beforeEach(() => {
    command.mockReset();
    memberReader.mockClear();
    download.mockReset();
    programPublished = false;
    shareCode = 'a';
    read.mockReset();
    TestBed.configureTestingModule({
      providers: [
        provideRouter([{ path: 'manage/:eventId', component: AqManagement }]),
        { provide: AqApi, useValue: { read, command, download, eventScope: () => of({ projectId: 'project' }), projectWorkspaceMembers: memberReader } },
        { provide: RealtimeFacade, useValue: {
          registerCatchUp: (owner: string, callback: RealtimeCatchUpCallback) => {
            if (owner.startsWith('aq-draft')) catchUp = callback;
            return () => {};
          },
          registerProtectedStateClearer: (_owner: string, callback: () => void) => {
            clearReportCount = callback;
            return () => {};
          },
          initialSynchronizationSettled: signal(false),
          durableEvents$: EMPTY,
        } },
      ],
    });
  });

  function select(harness: RouterTestingHarness, testId: string, value: string): void {
    const control = harness.routeNativeElement!.querySelector<HTMLSelectElement>(`[data-testid="${testId}"]`)!;
    control.value = value;
    control.dispatchEvent(new Event('change'));
    harness.detectChanges();
  }

  function more(harness: RouterTestingHarness, list: string): HTMLButtonElement | null {
    return harness.routeNativeElement!.querySelector(`[data-testid="aq-more-${list}"]`);
  }

  async function openReconnectDraft() {
    const path = 'forms/form/question-draft';
    read.mockImplementation(request => request === path
      ? of({ revision: 4, questions: [{ field: fields[0], versionNo: 4 }] }) : readDefault(request));
    const harness = await RouterTestingHarness.create('/manage/event');
    select(harness, 'aq-common-form', 'form');
    const root = harness.routeNativeElement!;
    root.querySelector<HTMLButtonElement>('[data-testid=aq-load-question-draft]')!.click();
    harness.detectChanges();
    const question = () => root.querySelector<HTMLInputElement>('[data-testid=aq-question-duplicate]')!
      .closest('li')!.querySelector<HTMLInputElement>('label input')!;
    return { harness, path, root, question };
  }

  it('reloads an opened clean draft on realtime catch-up and continues using the current revision', async () => {
    const { harness, path, root, question } = await openReconnectDraft();
    read.mockImplementation(request => request === path
      ? of({ revision: 5, questions: [{ field: { ...fields[0], label: 'Refreshed question' }, versionNo: 5 }] }) : readDefault(request));
    await catchUp({ deniedOwners: new Set() });
    harness.detectChanges();
    expect(read).toHaveBeenLastCalledWith(path);
    expect(question().value).toBe('Refreshed question');
    command.mockReturnValueOnce(of({ id: 'next-version' }));
    root.querySelector<HTMLButtonElement>('[data-testid=aq-publish-common]')!.click();
    expect(command).toHaveBeenCalledExactlyOnceWith('POST', 'forms/form/versions', {
      expectedVersionNo: 1, expectedDraftRevision: 5, action: 'publish',
    });
  });

  it('preserves an unsaved edit and blocks publication when the draft advanced on reconnect', async () => {
    const { harness, path, root, question } = await openReconnectDraft();
    const response = new Subject<unknown>();
    read.mockImplementation(request => request === path ? response : readDefault(request));
    const pending = catchUp({ deniedOwners: new Set() });
    question().value = 'Local unsaved edit';
    question().dispatchEvent(new Event('input'));
    response.next({ revision: 5, questions: [{ field: { ...fields[0], label: 'Remote edit' }, versionNo: 5 }] });
    response.complete();
    await pending;
    harness.detectChanges();
    expect(question().value).toBe('Local unsaved edit');
    expect(root.querySelector('[role=alert]')?.textContent).toContain('別の編集');
    expect(root.querySelector<HTMLButtonElement>('[data-testid=aq-publish-common]')?.disabled).toBe(true);
    expect(command).not.toHaveBeenCalled();
  });

  it.each([401, 403, 404])('clears the protected question editor when reconnect reads return %s', async status => {
    const { harness, path, root } = await openReconnectDraft();
    read.mockImplementation(request => request === path
      ? throwError(() => new HttpErrorResponse({ status })) : readDefault(request));
    await catchUp({ deniedOwners: new Set() });
    harness.detectChanges();
    expect(root.querySelector('[data-testid=aq-question-duplicate]')).toBeNull();
    expect(root.querySelector('[data-testid=aq-publish-common]')).toBeNull();
    expect(root.querySelector('[role=alert]')).not.toBeNull();
    expect(command).not.toHaveBeenCalled();
  });

  it('ignores a reconnect response after the operator leaves that draft', async () => {
    const { harness, path, root } = await openReconnectDraft();
    const response = new Subject<unknown>();
    read.mockImplementation(request => request === path ? response : readDefault(request));
    const pending = catchUp({ deniedOwners: new Set() });
    select(harness, 'aq-common-form', '');
    response.next({ revision: 5, questions: [{ field: { ...fields[0], label: 'Old-scope question' }, versionNo: 5 }] });
    response.complete();
    await pending;
    harness.detectChanges();
    expect(root.querySelector('[data-testid=aq-question-duplicate]')).toBeNull();
    expect(root.querySelector('[data-testid=aq-common-form]')).not.toBeNull();
    expect(command).not.toHaveBeenCalled();
  });

  it('opens the independent saved draft from the selected standard template version', async () => {
    const draft = { ...fields[0], fieldKey: 'instantiated-question', label: 'Template draft question' };
    read.mockImplementation(path => path === 'forms/instantiated/question-draft'
      ? of({ revision: 1, questions: [{ field: draft, versionNo: 1 }] }) : readDefault(path));
    command.mockReturnValue(of({ id: 'instantiated', state: 'draft', versionNo: 1 }));
    const harness = await RouterTestingHarness.create('/manage/event');
    const root = harness.routeNativeElement!;
    const picker = root.querySelector<HTMLSelectElement>('[data-testid="aq-standard-template"]')!;
    expect(picker.querySelector('optgroup')?.label).toBe('標準テンプレート');
    select(harness, 'aq-standard-template', 'presentation-feedback-v1');
    const form = picker.closest('form')!;
    const title = form.querySelector('input')!;
    title.value = ' Independent survey ';
    title.dispatchEvent(new Event('input'));
    form.dispatchEvent(new Event('submit', { cancelable: true }));
    harness.detectChanges();

    expect(command).toHaveBeenCalledExactlyOnceWith('POST', 'forms', {
      owner: { scopeType: 'project', scopeId: 'project' }, purpose: 'survey', title: 'Independent survey',
      standardTemplateVersion: 'presentation-feedback-v1',
    });
    expect(root.querySelector<HTMLSelectElement>('[data-testid="aq-common-form"]')?.value).toBe('instantiated');
    expect(read.mock.calls.some(([path]) => path === 'forms/instantiated/question-draft')).toBe(true);
  });

  it('duplicates only the loaded published common version into a named draft in the current project', async () => {
    const copied = { ...fields[0], fieldKey: 'copied-question', label: 'Copied draft question' };
    read.mockImplementation(path => path === 'forms/copied/question-draft'
      ? of({ revision: 1, questions: [{ field: copied, versionNo: 1 }] }) : readDefault(path));
    command.mockReturnValue(of({ id: 'copied', state: 'draft', versionNo: 1 }));
    const harness = await RouterTestingHarness.create('/manage/event');
    const root = harness.routeNativeElement!;
    const open = () => root.querySelector<HTMLButtonElement>('[data-testid="aq-open-duplicate-form"]');
    const confirmation = () => root.querySelector<HTMLFormElement>('[data-testid="aq-duplicate-form"]');

    select(harness, 'aq-common-form', 'form');
    expect(open()).toBeNull();
    select(harness, 'aq-form-version', 'version');
    open()!.click();
    harness.detectChanges();
    expect(confirmation()?.textContent).toContain('複製先はこのイベントのプロジェクトです');
    expect(confirmation()?.querySelector<HTMLButtonElement>('button[type="submit"]')?.disabled).toBe(true);
    confirmation()?.querySelector<HTMLButtonElement>('button[type="button"]')?.click();
    harness.detectChanges();
    expect(confirmation()).toBeNull();
    expect(command).not.toHaveBeenCalled();

    open()!.click();
    harness.detectChanges();
    const title = confirmation()!.querySelector('input')!;
    title.value = '  Independent draft  ';
    title.dispatchEvent(new Event('input'));
    confirmation()!.dispatchEvent(new Event('submit', { cancelable: true }));
    harness.detectChanges();
    expect(command).toHaveBeenCalledExactlyOnceWith('POST', 'forms', {
      owner: { scopeType: 'project', scopeId: 'project' }, purpose: 'survey', title: 'Independent draft',
      copyFrom: { formId: 'form', versionId: 'version' },
    });
    expect(root.querySelector<HTMLSelectElement>('[data-testid="aq-common-form"]')?.value).toBe('copied');
    expect(root.querySelector('option[value="copied"]')?.textContent).toBe('Independent draft');
    expect(read).toHaveBeenCalledWith('forms/copied/question-draft');
    expect([...root.querySelectorAll('input')].map(input => input.value)).toContain('Copied draft question');
    expect(confirmation()).toBeNull();
  });

  it('opens history on demand and pages an unpublished program through its authorized route', async () => {
    const path = 'events/event/program-code/qr-history';
    read.mockImplementation((route, params) => route === path
      ? params?.['cursor']
        ? of({ items: [{ generatedAtUtc: '2026-11-29T00:00:00Z', format: 'svg', outcome: 'generated' }] })
        : of({ items: [{ generatedAtUtc: '2026-11-28T00:00:00Z', format: 'png', outcome: 'generated' }], nextCursor: 'second-page' })
      : readDefault(route));
    const harness = await RouterTestingHarness.create('/manage/event');
    const root = harness.routeNativeElement as HTMLElement;
    const history = root.querySelector('app-aq-qr-history')!;
    const button = (text: string) => Array.from(history.querySelectorAll('button')).find(item => item.textContent?.trim() === text)!;
    expect(read.mock.calls.some(([route]) => route === path)).toBe(false);
    button('発表一覧のQR作成履歴').click();
    harness.detectChanges();
    expect(read).toHaveBeenCalledWith(path, {});
    expect(history.textContent).toContain('PNG');
    button('次のページ').click();
    harness.detectChanges();
    expect(read).toHaveBeenCalledWith(path, { cursor: 'second-page' });
    expect(history.textContent).toContain('SVG');
    expect(history.textContent).not.toContain('PNG');
  });

  it('starts at the first page on a target change and ignores the previous target response', () => {
    const path = 'survey-campaigns/campaign/qr-history';
    const stale = new Subject();
    const active = new Subject();
    const generated = (format: string) => ({ generatedAtUtc: '2026-11-29T00:00:00Z', format, outcome: 'generated' });
    const readHistory = vi.fn()
      .mockReturnValueOnce(of({ items: [generated('png')], nextCursor: 'target-page' }))
      .mockReturnValueOnce(stale)
      .mockReturnValueOnce(active);
    TestBed.overrideProvider(AqApi, { useValue: { read: readHistory } });
    const fixture = TestBed.createComponent(AqQrHistory);
    fixture.componentRef.setInput('path', path);
    fixture.componentRef.setInput('label', 'History');
    fixture.componentRef.setInput('targetId', 'target');
    fixture.detectChanges();
    const root = fixture.nativeElement as HTMLElement;
    const button = (text: string) => Array.from(root.querySelectorAll('button')).find(item => item.textContent?.trim() === text);
    button('History')!.click();
    fixture.detectChanges();
    button('次のページ')!.click();
    fixture.detectChanges();
    expect(readHistory).toHaveBeenLastCalledWith(path, { targetId: 'target', cursor: 'target-page' });

    fixture.componentRef.setInput('targetId', 'other-target');
    fixture.detectChanges();
    expect(readHistory).toHaveBeenLastCalledWith(path, { targetId: 'other-target' });
    stale.next({ items: [generated('svg')] });
    fixture.detectChanges();
    expect(root.querySelector('[role="status"]')).not.toBeNull();
    expect(root.textContent).not.toContain('SVG');
    active.next({ items: [{ ...generated('pdf'), actorRef: 'operator-ref' }] });
    fixture.detectChanges();
    expect(root.textContent).toContain('PDF');
    expect(root.textContent).toContain('operator-ref');
    expect(button('最初のページ')).toBeUndefined();
  });

  it('provides five keyboard-operable section shortcuts without hiding reception controls', async () => {
    const harness = await RouterTestingHarness.create('/manage/event');
    const root = harness.routeNativeElement as HTMLElement;
    const navigation = root.querySelector('nav.aq-management-nav')!;
    const buttons = navigation.querySelectorAll<HTMLButtonElement>('button');
    expect(buttons).toHaveLength(5);
    buttons[2].click();
    expect(document.activeElement?.id).toBe('aq-management-questions');
    expect(root.querySelector('#aq-management-reception')).not.toBeNull();
    expect(root.querySelector('#aq-management-reception')?.closest('section')?.hidden).toBe(false);
    expect(command).not.toHaveBeenCalled();
  });

  it('previews localized draft questions and temporary themes without sending queries or commands', async () => {
    const translated = [fields[0], {
      ...fields[1], constraints: { labelTranslations: { ja: '設問の翻訳' } },
      options: [{ ...fields[1].options![0], labelTranslations: { ja: '選択肢の翻訳' } }, fields[1].options![1]],
    }];
    read.mockImplementation(path => path === 'forms/form/versions/version'
      ? of({ fields: translated }) : readDefault(path));
    const harness = await RouterTestingHarness.create('/manage/event');
    const root = harness.routeNativeElement!;
    select(harness, 'aq-common-form', 'form');
    select(harness, 'aq-form-version', 'version');
    const preview = root.querySelector('app-aq-design-preview')!;
    const readCount = read.mock.calls.length;
    const i18n = TestBed.inject(I18nService);
    const originalLocale = i18n.locale();
    try {
      i18n.setLocale('ja');
      preview.querySelector('button')!.click();
      harness.detectChanges();
      expect(preview.querySelector('h4')?.textContent).toBe('Form');
      expect(preview.querySelector('fieldset textarea')?.getAttribute('aria-label')).toBe('First');
      expect(preview.textContent).toContain('設問の翻訳');
      expect(preview.textContent).toContain('選択肢の翻訳');
      expect(Array.from(preview.querySelectorAll('fieldset'), fieldset => fieldset.disabled)).toEqual([true, true]);
      expect(preview.querySelector<HTMLButtonElement>('.preview-submit')?.disabled).toBe(true);
      const description = preview.querySelector<HTMLTextAreaElement>('textarea[aria-describedby="aq-preview-description-hint"]')!;
      expect(description.labels?.[0]?.textContent).toContain('説明文（プレビュー用）');
      expect(description.maxLength).toBe(4_000);
      description.value = 'Sample **notice**\n[Details](https://example.test)\n<iframe src="https://example.test"></iframe>';
      description.dispatchEvent(new Event('input'));
      harness.detectChanges();
      const rendered = preview.querySelector('app-aq-description')!;
      expect(rendered.querySelector('strong')?.textContent).toBe('notice');
      expect(rendered.textContent).toContain('Details');
      expect(rendered.textContent).toContain('<iframe');
      expect(rendered.querySelector('a, iframe')).toBeNull();

      const [theme, viewport] = preview.querySelectorAll('select');
      theme.value = 'school';
      theme.dispatchEvent(new Event('change'));
      viewport.value = 'phone';
      viewport.dispatchEvent(new Event('change'));
      const [background, color] = preview.querySelectorAll<HTMLInputElement>('input[type=color]');
      color.value = '#ffffff';
      color.dispatchEvent(new Event('input'));
      harness.detectChanges();
      expect(preview.querySelector('.preview-phone')?.getAttribute('data-preset')).toBe('school');
      const contrastStatus = preview.querySelector('[role=status]')!;
      expect(contrastStatus.textContent).toContain('文字色 / 背景色');
      expect(contrastStatus.textContent).toContain('現在 1:1、必要 4.5:1');
      i18n.setLocale('en');
      harness.detectChanges();
      expect(description.labels?.[0]?.textContent).toContain('Sample description');
      expect(description.value).toContain('Sample **notice**');
      expect(contrastStatus.textContent).toContain('Text color / Background color');
      expect(contrastStatus.textContent).toContain('Current 1:1, required 4.5:1');
      background.value = '#000000';
      background.dispatchEvent(new Event('input'));
      harness.detectChanges();
      expect(preview.querySelector('[role=status]')).toBe(contrastStatus);
      expect(contrastStatus.textContent?.trim()).toBe('');
      expect(preview.textContent).toContain('Option A');

      const label = Array.from(root.querySelectorAll<HTMLInputElement>('.aq-list input')).find(input => input.value === 'First')!;
      label.value = 'Updated draft label';
      label.dispatchEvent(new Event('input'));
      harness.detectChanges();
      expect(preview.querySelector('fieldset textarea')?.getAttribute('aria-label')).toBe('Updated draft label');
      expect(read).toHaveBeenCalledTimes(readCount);
      expect(command).not.toHaveBeenCalled();
    } finally {
      i18n.setLocale(originalLocale);
    }
  });

  it('reorders the local question draft while retaining labels, options and stable field identities until publication', async () => {
    const harness = await RouterTestingHarness.create('/manage/event');
    const root = harness.routeNativeElement as HTMLElement;
    select(harness, 'aq-common-form', 'form');
    select(harness, 'aq-form-version', 'version');
    const getUp = () => Array.from(root.querySelectorAll<HTMLButtonElement>('[data-testid="aq-question-move-up"]'));
    const getDown = () => Array.from(root.querySelectorAll<HTMLButtonElement>('[data-testid="aq-question-move-down"]'));
    expect(getUp()[0].disabled).toBe(true);
    expect(getDown()[1].disabled).toBe(true);
    expect(getUp()[1].getAttribute('aria-label')).toContain('Second');
    getUp()[1].click();
    harness.detectChanges();
    expect(getUp()[0].getAttribute('aria-label')).toContain('Second');
    expect(getUp()[1].getAttribute('aria-label')).toContain('First');
    expect(Array.from(root.querySelectorAll<HTMLInputElement>('[data-testid="aq-option-label"]'), input => input.value))
      .toEqual(['Option A', 'Option B']);
    expect(fields.map(field => field.fieldKey)).toEqual(['first', 'second']);
    expect(command).not.toHaveBeenCalled();
  });

  it('keeps keyboard focus in the moved question and choice at their new boundary', async () => {
    const harness = await RouterTestingHarness.create('/manage/event');
    const root = harness.routeNativeElement!;
    select(harness, 'aq-common-form', 'form');
    select(harness, 'aq-form-version', 'version');

    const moveFirstToEnd = (up: string, down: string, expectedLabel: string) => {
      const trigger = root.querySelector<HTMLButtonElement>(`[data-testid="${down}"]`)!;
      const opposite = trigger.parentElement!.querySelector<HTMLButtonElement>(`[data-testid="${up}"]`)!;
      trigger.focus();
      expect(trigger.ownerDocument.activeElement).toBe(trigger);
      // Native keyboard activation raises the same click on the focused button.
      trigger.click();
      harness.detectChanges();
      expect(trigger.disabled).toBe(true);
      expect(opposite.ownerDocument.activeElement).toBe(opposite);
      expect(opposite.getAttribute('aria-label')).toContain(expectedLabel);
    };

    moveFirstToEnd('aq-question-move-up', 'aq-question-move-down', 'First (2/2)');
    moveFirstToEnd('aq-option-move-up', 'aq-option-move-down', '2');
    expect(command).not.toHaveBeenCalled();
  });

  it('drops stable question and option keys within their own lists and can undo both changes', async () => {
    const harness = await RouterTestingHarness.create('/manage/event');
    const root = harness.routeNativeElement!;
    select(harness, 'aq-common-form', 'form');
    select(harness, 'aq-form-version', 'version');
    const container = {};
    const drop = (list: string, key: string, currentIndex: number, previousContainer = container) => {
      const debug = harness.fixture.debugElement.query(By.css(`[data-testid="${list}"]`));
      debug.triggerEventHandler('cdkDropListDropped', { container, previousContainer, currentIndex, item: { data: key } });
      harness.detectChanges();
    };
    const optionLabels = () => Array.from(root.querySelectorAll<HTMLInputElement>('[data-testid="aq-option-label"]'),
      input => input.value);
    const firstQuestion = () => root.querySelector<HTMLButtonElement>('[data-testid="aq-question-move-up"]')!
      .getAttribute('aria-label');
    drop('aq-option-drop-list', 'b', 0, {});
    expect(optionLabels()).toEqual(['Option A', 'Option B']);
    drop('aq-option-drop-list', 'b', 0);
    expect(optionLabels()).toEqual(['Option B', 'Option A']);
    drop('aq-question-drop-list', 'second', 0);
    expect(firstQuestion()).toContain('Second');

    const undo = root.querySelector<HTMLButtonElement>('[data-testid="aq-undo-question-edit"]')!;
    undo.click();
    harness.detectChanges();
    expect(firstQuestion()).toContain('First');
    undo.click();
    harness.detectChanges();
    expect(optionLabels()).toEqual(['Option A', 'Option B']);
    expect(command).not.toHaveBeenCalled();
  });

  it('compares edited draft fields and order with a published version without changing the draft', async () => {
    const harness = await RouterTestingHarness.create('/manage/event');
    const root = harness.routeNativeElement!;
    select(harness, 'aq-common-form', 'form');
    select(harness, 'aq-form-version', 'version');
    root.querySelectorAll<HTMLButtonElement>('[data-testid="aq-question-move-up"]')[1].click();
    harness.detectChanges();
    const label = root.querySelector<HTMLButtonElement>('[data-testid="aq-question-duplicate"]')!
      .closest('li')!.querySelector<HTMLInputElement>('label input')!;
    label.value = 'Edited label';
    label.dispatchEvent(new Event('input'));
    harness.detectChanges();

    select(harness, 'aq-compare-version', 'version');
    const comparison = root.querySelector('[data-testid="aq-question-differences"]')!;
    expect(comparison.textContent).toContain('変更 Edited label');
    expect(comparison.textContent).toContain('以前 Second');
    expect(comparison.textContent).toContain('順序変更 First');
    expect(label.value).toBe('Edited label');
    expect(command).not.toHaveBeenCalled();
  });

  it('compares a target draft with a selected historical publication without replacing local edits', async () => {
    const versionsPath = 'survey-targets/target/question-set-versions';
    const historical = { ...fields[0], label: 'Original target question' };
    read.mockImplementation(path => {
      if (path === versionsPath) return of({ items: [
        { id: 'newer', versionNo: 2, state: 'published' },
        { id: 'older', versionNo: 1, state: 'published' },
      ] });
      if (path === versionsPath + '/newer') return of({ fields: [fields[0]] });
      if (path === versionsPath + '/older') return of({ fields: [historical] });
      return readDefault(path);
    });
    const harness = await RouterTestingHarness.create('/manage/event');
    const root = harness.routeNativeElement!;
    select(harness, 'aq-campaign', 'campaign');
    select(harness, 'aq-target', 'target');
    root.querySelector<HTMLButtonElement>('[data-testid="aq-edit-target-questions"]')!.click();
    harness.detectChanges();

    const control = root.querySelector<HTMLSelectElement>('[data-testid="aq-compare-version"]')!;
    expect(control.value).toBe('newer');
    const label = root.querySelector<HTMLButtonElement>('[data-testid="aq-question-duplicate"]')!
      .closest('li')!.querySelector<HTMLInputElement>('label input')!;
    label.value = 'Unpublished target edit';
    label.dispatchEvent(new Event('input'));
    harness.detectChanges();

    select(harness, 'aq-compare-version', 'older');
    expect(read).toHaveBeenLastCalledWith(versionsPath + '/older');
    const comparison = root.querySelector('[data-testid="aq-question-differences"]')!;
    expect(comparison.textContent).toContain('変更 Unpublished target edit');
    expect(comparison.textContent).toContain('以前 Original target question');
    expect(label.value).toBe('Unpublished target edit');
    expect(control.value).toBe('older');
    expect(command).not.toHaveBeenCalled();

    select(harness, 'aq-compare-version', '');
    expect(comparison.textContent).not.toContain('Original target question');
    expect(label.value).toBe('Unpublished target edit');
  });

  it('preserves a conflicting draft until explicit archival and restores the selected publication', async () => {
    const restored = { ...fields[0], label: 'Restored question' };
    command.mockReturnValueOnce(of({ revision: 1, archiveEnabled: true, questions: [{ field: restored, versionNo: 1 }] }))
      .mockReturnValueOnce(throwError(() => new HttpErrorResponse({ status: 409 })))
      .mockReturnValueOnce(of({ revision: 0, questions: [] }))
      .mockReturnValueOnce(of({ revision: 2, questions: [{ field: restored, versionNo: 2 }] }));
    const harness = await RouterTestingHarness.create('/manage/event');
    const root = harness.routeNativeElement!;
    select(harness, 'aq-common-form', 'form');
    select(harness, 'aq-restore-version', 'version');
    const restore = root.querySelector<HTMLButtonElement>('[data-testid="aq-restore-question-draft"]')!;

    restore.click();
    harness.detectChanges();

    expect(command).toHaveBeenCalledWith('PUT', 'forms/form/question-draft', { expectedVersionNo: 0, restoreFromVersionId: 'version' });
    const question = root.querySelector<HTMLButtonElement>('[data-testid="aq-question-duplicate"]')!
      .closest('li')!.querySelector<HTMLInputElement>('label input')!;
    expect(question.value).toBe('Restored question');

    restore.click();
    harness.detectChanges();

    expect(root.querySelector('[role="alert"]')?.textContent).toContain('既存の下書きは変更されていません');
    expect(question.value).toBe('Restored question');

    root.querySelector<HTMLButtonElement>('[data-testid="aq-archive-question-draft"]')!.click();
    harness.detectChanges();
    expect(command).toHaveBeenCalledTimes(2);
    root.querySelector<HTMLButtonElement>('[data-testid="aq-confirm-archive-question-draft"]')!.click();
    harness.detectChanges();
    expect(command).toHaveBeenLastCalledWith('PUT', 'forms/form/question-draft', { expectedVersionNo: 1, archive: true });
    expect(root.querySelector('[data-testid="aq-question-duplicate"]')).toBeNull();

    restore.click();
    harness.detectChanges();
    expect(command).toHaveBeenLastCalledWith('PUT', 'forms/form/question-draft', { expectedVersionNo: 0, restoreFromVersionId: 'version' });
    expect(root.querySelectorAll('[data-testid="aq-question-duplicate"]')).toHaveLength(1);
  });

  it.each([false, undefined])('withholds archive when the server archive flag is %s', async archiveEnabled => {
    read.mockImplementation(path => path === 'forms/form/question-draft'
      ? of({ revision: 4, archiveEnabled, questions: [{ field: fields[0], versionNo: 4 }] })
      : readDefault(path));
    const harness = await RouterTestingHarness.create('/manage/event');
    const root = harness.routeNativeElement!;
    select(harness, 'aq-common-form', 'form');
    root.querySelector<HTMLButtonElement>('[data-testid="aq-load-question-draft"]')!.click();
    harness.detectChanges();

    expect(root.querySelector('[data-testid="aq-question-duplicate"]')).not.toBeNull();
    expect(root.querySelector('[data-testid="aq-archive-question-draft"]')).toBeNull();
  });

  it('saves a revisioned server draft and retains local fields when a save conflicts', async () => {
    read.mockImplementation(path => path === 'forms/form/question-draft'
      ? of({ revision: 4, questions: [{ field: fields[0], versionNo: 4 }] })
      : readDefault(path));
    command.mockReturnValueOnce(throwError(() => new HttpErrorResponse({ status: 409 })));
    const harness = await RouterTestingHarness.create('/manage/event');
    const root = harness.routeNativeElement!;
    select(harness, 'aq-common-form', 'form');
    select(harness, 'aq-form-version', 'version');
    const button = (name: string) => root.querySelector<HTMLButtonElement>(`[data-testid="${name}"]`)!;
    button('aq-save-question-draft').click();
    harness.detectChanges();
    expect(command).toHaveBeenCalledWith('PUT', 'forms/form/question-draft', { expectedVersionNo: 0, fields });
    expect(root.querySelector('[role="alert"]')?.textContent).toContain('別の編集');
    expect(root.querySelectorAll('[data-testid="aq-question-duplicate"]')).toHaveLength(2);

    button('aq-review-draft-conflict').click();
    harness.detectChanges();
    const comparison = root.querySelector('[data-testid="aq-draft-conflict-details"]')!;
    expect(comparison.textContent).toContain('最新の下書きの版 4');
    expect(comparison.textContent).toContain('Second');
    expect(comparison.textContent).toContain('設問なし');
    expect(root.querySelectorAll('[data-testid="aq-question-duplicate"]')).toHaveLength(2);
    expect(command).toHaveBeenCalledTimes(1);

    button('aq-load-question-draft').click();
    harness.detectChanges();
    expect(root.querySelectorAll('[data-testid="aq-question-duplicate"]')).toHaveLength(1);
    command.mockReturnValueOnce(of({ revision: 4, questions: [{ field: fields[0], versionNo: 4 }] }));
    button('aq-save-question-draft').click();
    harness.detectChanges();
    expect(command).toHaveBeenLastCalledWith('PUT', 'forms/form/question-draft', {
      expectedVersionNo: 4, fields: [fields[0]],
    });
    expect(root.querySelector('[role="alert"]')).toBeNull();
    command.mockReturnValueOnce(of({ id: 'new-version' }));
    button('aq-publish-common').click();
    harness.detectChanges();
    expect(command).toHaveBeenLastCalledWith('POST', 'forms/form/versions', {
      expectedVersionNo: 1, action: 'publish', expectedDraftRevision: 4,
    });
  });

  it('autosaves a single question against its own version and keeps a concurrent edit from the server', async () => {
    read.mockImplementation(path => path === 'forms/form/question-draft'
      ? of({ revision: 4, questions: [{ field: fields[0], versionNo: 2 }, { field: fields[1], versionNo: 3 }] })
      : readDefault(path));
    const saved = new Subject<unknown>();
    command.mockReturnValueOnce(saved);
    const harness = await RouterTestingHarness.create('/manage/event');
    const root = harness.routeNativeElement!;
    select(harness, 'aq-common-form', 'form');
    const button = (name: string) => root.querySelector<HTMLButtonElement>(`[data-testid="${name}"]`)!;
    const questionLabel = () => button('aq-question-duplicate').closest('li')!.querySelector<HTMLInputElement>('label input')!;
    button('aq-load-question-draft').click();
    harness.detectChanges();

    questionLabel().value = 'Edited first';
    questionLabel().dispatchEvent(new Event('input'));
    harness.detectChanges();
    expect(button('aq-publish-common').disabled).toBe(true);
    const first = { ...fields[0], label: 'Edited first' };
    const concurrent = { ...fields[1], label: 'Edited by another operator' };
    await vi.waitFor(() => expect(command).toHaveBeenCalledWith(
      'PATCH', 'forms/form/question-draft/questions', { expectedVersionNo: 2, field: first },
    ), { timeout: 2500 });
    harness.detectChanges();
    expect(questionLabel().readOnly).toBe(true);

    saved.next({ revision: 6, questions: [{ field: first, versionNo: 6 }, { field: concurrent, versionNo: 5 }] });
    saved.complete();
    harness.detectChanges();
    const labels = Array.from(root.querySelectorAll<HTMLButtonElement>('[data-testid="aq-question-duplicate"]'), duplicate =>
      duplicate.closest('li')!.querySelector<HTMLInputElement>('label input')!.value);
    expect(labels).toEqual(['Edited first', 'Edited by another operator']);
    expect(questionLabel().readOnly).toBe(false);
    expect(button('aq-undo-question-edit').disabled).toBe(true);
    expect(button('aq-publish-common').disabled).toBe(false);
  });

  it('undoes and redoes ordered draft edits with the same question keys without publishing', async () => {
    command.mockReturnValue(of({ id: 'new-version' }));
    const harness = await RouterTestingHarness.create('/manage/event');
    const root = harness.routeNativeElement!;
    select(harness, 'aq-common-form', 'form');
    select(harness, 'aq-form-version', 'version');
    const button = (name: string) => root.querySelector<HTMLButtonElement>(`[data-testid="${name}"]`)!;
    const undo = button('aq-undo-question-edit');
    const redo = button('aq-redo-question-edit');

    expect(undo.disabled).toBe(true);
    expect(redo.disabled).toBe(true);
    root.querySelectorAll<HTMLButtonElement>('[data-testid="aq-question-move-up"]')[1].click();
    harness.detectChanges();
    root.querySelectorAll<HTMLButtonElement>('[data-testid="aq-question-duplicate"]')[0].click();
    harness.detectChanges();
    expect(root.querySelectorAll('[data-testid="aq-question-duplicate"]')).toHaveLength(3);

    undo.click();
    harness.detectChanges();
    expect(root.querySelectorAll('[data-testid="aq-question-duplicate"]')).toHaveLength(2);
    undo.click();
    harness.detectChanges();
    expect(button('aq-question-move-up').getAttribute('aria-label')).toContain('First');
    expect(undo.disabled).toBe(true);
    redo.click();
    harness.detectChanges();
    expect(button('aq-question-move-up').getAttribute('aria-label')).toContain('Second');
    expect(command).not.toHaveBeenCalled();

    root.querySelectorAll<HTMLButtonElement>('[data-testid="aq-question-move-up"]')[1].click();
    harness.detectChanges();
    expect(redo.disabled).toBe(true);
    button('aq-publish-common').click();
    harness.detectChanges();
    expect(command).toHaveBeenCalledWith('POST', 'forms/form/versions', expect.objectContaining({ fields }));
    expect(undo.disabled).toBe(true);
    expect(redo.disabled).toBe(true);
  });

  it('clears undo and redo when another published version is loaded', async () => {
    read.mockImplementation(path => {
      if (path === 'forms/form/versions') {
        return of({ items: [
          { id: 'version', versionNo: 1, state: 'published' },
          { id: 'newer', versionNo: 2, state: 'published' },
        ] });
      }
      if (path === 'forms/form/versions/newer') return of({ fields: fields.slice(0, 1) });
      return readDefault(path);
    });
    const harness = await RouterTestingHarness.create('/manage/event');
    const root = harness.routeNativeElement!;
    select(harness, 'aq-common-form', 'form');
    select(harness, 'aq-form-version', 'version');
    root.querySelector<HTMLButtonElement>('[data-testid="aq-question-duplicate"]')!.click();
    harness.detectChanges();
    const undo = root.querySelector<HTMLButtonElement>('[data-testid="aq-undo-question-edit"]')!;
    expect(undo.disabled).toBe(false);
    undo.click();
    harness.detectChanges();

    select(harness, 'aq-form-version', 'newer');
    expect(undo.disabled).toBe(true);
    expect(root.querySelector<HTMLButtonElement>('[data-testid="aq-redo-question-edit"]')!.disabled).toBe(true);
    expect(root.querySelectorAll('[data-testid="aq-question-duplicate"]')).toHaveLength(1);
    expect(command).not.toHaveBeenCalled();
  });

  it('publishes choice-order metadata through the normal explicit correction workflow', async () => {
    command.mockReturnValue(of({ id: 'new-version' }));
    const harness = await RouterTestingHarness.create('/manage/event');
    const root = harness.routeNativeElement!;
    select(harness, 'aq-common-form', 'form');
    select(harness, 'aq-form-version', 'version');
    const toggles = root.querySelectorAll<HTMLInputElement>('[data-testid=aq-choice-order]');
    expect(toggles).toHaveLength(1);
    toggles[0].click();
    const reason = root.querySelector<HTMLInputElement>('[data-testid=aq-version-reason]')!;
    reason.value = 'Vary display order';
    reason.dispatchEvent(new Event('input'));
    root.querySelector<HTMLInputElement>('[data-testid=aq-compatible-correction]')!.click();
    harness.detectChanges();
    const publish = root.querySelector<HTMLButtonElement>('[data-testid=aq-publish-common]')!;
    expect(publish.disabled).toBe(false);
    publish.click();
    expect(command).toHaveBeenCalledWith('POST', 'forms/form/versions', expect.objectContaining({
      changeReason: 'Vary display order',
      fields: [fields[0], { ...fields[1], constraints: { choiceOrderVersion: 1 } }],
      compatibility: fields.map(({ fieldKey }) => ({ previousFieldKey: fieldKey, fieldKey })),
    }));
  });

  it('adds a choice question with one option supported by publication', async () => {
    command.mockReturnValue(of({ id: 'new-version' }));
    const harness = await RouterTestingHarness.create('/manage/event');
    const root = harness.routeNativeElement!;
    select(harness, 'aq-common-form', 'form');
    select(harness, 'aq-form-version', 'version');

    const authoringForm = Array.from(root.querySelectorAll('form')).find(form =>
      form.querySelector('option[value="singleChoice"]'))!;
    const label = authoringForm.querySelector<HTMLInputElement>('input[type="text"]')!;
    label.value = 'One option';
    label.dispatchEvent(new Event('input'));
    const type = authoringForm.querySelector('select')!;
    type.value = 'singleChoice';
    type.dispatchEvent(new Event('change'));
    harness.detectChanges();
    const options = authoringForm.querySelector('textarea')!;
    options.value = 'Only option';
    options.dispatchEvent(new Event('input'));
    authoringForm.dispatchEvent(new Event('submit'));
    harness.detectChanges();

    root.querySelector<HTMLButtonElement>('[data-testid="aq-publish-common"]')!.click();
    const [, , request] = command.mock.calls[0];
    expect(request.fields.at(-1)).toMatchObject({
      fieldKey: expect.any(String), label: 'One option', type: 'singleChoice',
      options: [{ optionKey: expect.any(String), label: 'Only option' }],
    });
  });

  it('duplicates a question with fresh keys and publishes edits independently of the original', async () => {
    command.mockReturnValue(of({ id: 'new-version' }));
    const harness = await RouterTestingHarness.create('/manage/event');
    const root = harness.routeNativeElement!;
    select(harness, 'aq-common-form', 'form');
    select(harness, 'aq-form-version', 'version');

    root.querySelectorAll<HTMLButtonElement>('[data-testid="aq-question-duplicate"]')[1].click();
    harness.detectChanges();
    const options = root.querySelectorAll<HTMLInputElement>('[data-testid="aq-option-label"]');
    expect(Array.from(options, input => input.value)).toEqual(['Option A', 'Option B', 'Option A', 'Option B']);
    const publish = root.querySelector<HTMLButtonElement>('[data-testid="aq-publish-common"]')!;

    options[2].value = ' ';
    options[2].dispatchEvent(new Event('input'));
    harness.detectChanges();
    expect(publish.disabled).toBe(true);
    expect(command).not.toHaveBeenCalled();

    options[2].value = 'Edited copy';
    options[2].dispatchEvent(new Event('input'));
    harness.detectChanges();
    expect(publish.disabled).toBe(false);
    expect(options[0].value).toBe('Option A');
    const reason = root.querySelector<HTMLInputElement>('[data-testid="aq-version-reason"]')!;
    reason.value = 'New question';
    reason.dispatchEvent(new Event('input'));
    harness.detectChanges();
    publish.click();

    const [method, path, request] = command.mock.calls[0];
    expect(method).toBe('POST');
    expect(path).toBe('forms/form/versions');
    expect(request.expectedVersionNo).toBe(1);
    expect(request.changeReason).toBe('New question');
    expect(request.compatibility).toBeUndefined();
    expect(request.fields).toHaveLength(3);
    const [original, copy] = request.fields.slice(1) as SurveyField[];
    expect(original).toEqual(fields[1]);
    expect(copy).toMatchObject({ label: 'Second', type: 'singleChoice', required: false });
    expect(copy.fieldKey).not.toBe(original.fieldKey);
    expect(copy.options?.map(option => option.label)).toEqual(['Edited copy', 'Option B']);
    const keys = [...original.options!, ...copy.options!].map(option => option.optionKey);
    expect(new Set(keys).size).toBe(4);
  });

  it('saves changes to choice ordering and translations in the revisioned question draft', async () => {
    const path = 'forms/form/question-draft';
    const draft = { revision: 4, questions: fields.map(field => ({ field, versionNo: 4 })) };
    read.mockImplementation(request => request === path ? of(draft) : readDefault(request));
    const field = {
      ...fields[1],
      constraints: { choiceOrderVersion: 1, labelTranslations: { en: 'Translated question' } },
      options: [{ ...fields[1].options![0], labelTranslations: { en: 'Translated option' } }, fields[1].options![1]],
    };
    command.mockReturnValue(of({ revision: 5, questions: [draft.questions[0], { field, versionNo: 5 }] }));
    const harness = await RouterTestingHarness.create('/manage/event');
    const root = harness.routeNativeElement!;
    select(harness, 'aq-common-form', 'form');
    root.querySelector<HTMLButtonElement>('[data-testid=aq-load-question-draft]')!.click();
    harness.detectChanges();
    root.querySelector<HTMLInputElement>('[data-testid=aq-choice-order]')!.click();
    const labels = root.querySelectorAll<HTMLInputElement>('input[lang=en]');
    labels[1].value = 'Translated question';
    labels[1].dispatchEvent(new Event('input'));
    labels[2].value = 'Translated option';
    labels[2].dispatchEvent(new Event('input'));

    await vi.waitFor(() => expect(command).toHaveBeenCalledWith(
      'PATCH', path + '/questions', { expectedVersionNo: 4, field },
    ), { timeout: 2500 });
  });

  it('publishes authored translations as an explicit correction with the original keys', async () => {
    command.mockReturnValue(of({ id: 'new-version' }));
    const harness = await RouterTestingHarness.create('/manage/event');
    const root = harness.routeNativeElement!;
    select(harness, 'aq-common-form', 'form');
    select(harness, 'aq-form-version', 'version');
    const question = root.querySelector<HTMLInputElement>('input[lang=en]')!;
    question.value = 'Translated question';
    question.dispatchEvent(new Event('input'));
    const translatedOption = root.querySelectorAll<HTMLInputElement>('input[lang=en]')[2];
    translatedOption.value = 'Translated option';
    translatedOption.dispatchEvent(new Event('input'));
    const reason = root.querySelector<HTMLInputElement>('[data-testid=aq-version-reason]')!;
    reason.value = 'Add translations';
    reason.dispatchEvent(new Event('input'));
    root.querySelector<HTMLInputElement>('[data-testid=aq-compatible-correction]')!.click();
    harness.detectChanges();
    const publish = root.querySelector<HTMLButtonElement>('[data-testid=aq-publish-common]')!;
    expect(publish.disabled).toBe(false);
    publish.click();
    expect(command).toHaveBeenCalledWith('POST', 'forms/form/versions', expect.objectContaining({
      changeReason: 'Add translations',
      fields: [
        { ...fields[0], constraints: { labelTranslations: { en: 'Translated question' } } },
        { ...fields[1], options: [
          { ...fields[1].options![0], labelTranslations: { en: 'Translated option' } },
          fields[1].options![1],
        ] },
      ],
      compatibility: fields.map(({ fieldKey }) => ({ previousFieldKey: fieldKey, fieldKey })),
    }));
  });

  it('adds, reorders and removes choices while keeping retained option keys', async () => {
    command.mockReturnValue(of({ id: 'new-version' }));
    const harness = await RouterTestingHarness.create('/manage/event');
    const root = harness.routeNativeElement!;
    select(harness, 'aq-common-form', 'form');
    select(harness, 'aq-form-version', 'version');
    const addButtons = root.querySelectorAll<HTMLButtonElement>('[data-testid="aq-option-add"]');
    expect(addButtons).toHaveLength(1);
    const getButtons = (action: string) =>
      root.querySelectorAll<HTMLButtonElement>(`[data-testid="aq-option-${action}"]`);
    expect(getButtons('remove')[0].disabled).toBe(false);
    addButtons[0].click();
    harness.detectChanges();

    const newOption = root.querySelectorAll<HTMLInputElement>('[data-testid="aq-option-label"]')[2];
    newOption.value = 'New choice';
    newOption.dispatchEvent(new Event('input'));
    harness.detectChanges();
    getButtons('move-up')[2].click();
    harness.detectChanges();
    getButtons('remove')[2].click();
    harness.detectChanges();

    root.querySelector<HTMLButtonElement>('[data-testid="aq-publish-common"]')!.click();
    const [, , request] = command.mock.calls[0];
    expect(request.fields[1].options).toEqual([
      { optionKey: 'a', label: 'Option A' },
      { optionKey: expect.any(String), label: 'New choice' },
    ]);
    expect(['a', 'b']).not.toContain(request.fields[1].options[1].optionKey);
    expect(fields[1].options?.map(option => option.optionKey)).toEqual(['a', 'b']);
  });

  it('sends target replacement confirmation only after an explicit choice for the saved draft and reason', async () => {
    read.mockImplementation(path => path === 'survey-targets/target/question-draft'
      ? of({ revision: 4, questions: [{ field: fields[0], versionNo: 4 }] }) : readDefault(path));
    command.mockReturnValueOnce(throwError(() => new HttpErrorResponse({ status: 409 })))
      .mockReturnValueOnce(of({ id: 'new-version' }));
    const harness = await RouterTestingHarness.create('/manage/event');
    const root = harness.routeNativeElement!;
    select(harness, 'aq-campaign', 'campaign');
    select(harness, 'aq-target', 'target');
    const button = (name: string) => root.querySelector<HTMLButtonElement>(`[data-testid="${name}"]`)!;
    const confirmation = () => root.querySelector<HTMLInputElement>('[data-testid="aq-confirm-target-replacement"]');
    const reason = () => root.querySelector<HTMLInputElement>('[data-testid="aq-version-reason"]')!;
    const enterReason = (value: string) => {
      reason().value = value;
      reason().dispatchEvent(new Event('input'));
      harness.detectChanges();
    };

    button('aq-edit-target-questions').click();
    harness.detectChanges();
    enterReason('Change the rating');
    expect(confirmation()).toBeNull();
    button('aq-load-question-draft').click();
    harness.detectChanges();
    expect(confirmation()?.checked).toBe(false);
    expect(root.querySelector('app-aq-common-question-row')).toBeNull();
    expect(root.querySelector('app-aq-question-settings')).not.toBeNull();
    confirmation()!.click();
    harness.detectChanges();
    enterReason('Update the rating');
    expect(confirmation()?.checked).toBe(false);
    button('aq-publish-target').click();
    expect(command).toHaveBeenLastCalledWith('POST', 'survey-targets/target/question-set-versions', {
      action: 'publish', expectedVersionNo: 3, expectedDraftRevision: 4, changeReason: 'Update the rating',
    });

    confirmation()!.click();
    harness.detectChanges();
    button('aq-publish-target').click();
    expect(command).toHaveBeenLastCalledWith('POST', 'survey-targets/target/question-set-versions', {
      action: 'publish', expectedVersionNo: 3, expectedDraftRevision: 4, changeReason: 'Update the rating',
      acceptIncompatiblePublication: true,
    });
    harness.detectChanges();
    expect(confirmation()).toBeNull();
  });

  it('requires explicit correction mode before publishing a compatibility mapping', async () => {
    command.mockReturnValue(of({ id: 'new-version' }));
    const harness = await RouterTestingHarness.create('/manage/event');
    const root = harness.routeNativeElement!;
    select(harness, 'aq-common-form', 'form');
    select(harness, 'aq-form-version', 'version');

    root.querySelector<HTMLInputElement>('[data-testid="aq-compatible-correction"]')!.click();
    harness.detectChanges();
    const publish = root.querySelector<HTMLButtonElement>('[data-testid="aq-publish-common"]')!;
    expect(publish.disabled).toBe(true);
    const reason = root.querySelector<HTMLInputElement>('[data-testid="aq-version-reason"]')!;
    reason.value = 'Typographic correction';
    reason.dispatchEvent(new Event('input'));
    harness.detectChanges();
    expect(publish.disabled).toBe(false);
    publish.click();
    expect(command.mock.calls[0][2].compatibility).toEqual([
      { previousFieldKey: 'first', fieldKey: 'first' },
      { previousFieldKey: 'second', fieldKey: 'second' },
    ]);
  });

  it('explains why an explicit correction with a changed answer contract cannot publish', async () => {
    const harness = await RouterTestingHarness.create('/manage/event');
    const root = harness.routeNativeElement!;
    select(harness, 'aq-common-form', 'form');
    select(harness, 'aq-form-version', 'version');

    const correction = root.querySelector<HTMLInputElement>('[data-testid="aq-compatible-correction"]')!;
    correction.click();
    const reason = root.querySelector<HTMLInputElement>('[data-testid="aq-version-reason"]')!;
    reason.value = 'Changed question';
    reason.dispatchEvent(new Event('input'));
    harness.detectChanges();
    const publish = root.querySelector<HTMLButtonElement>('[data-testid="aq-publish-common"]')!;
    expect(publish.disabled).toBe(false);
    root.querySelector<HTMLButtonElement>('[data-testid="aq-question-duplicate"]')!.click();
    harness.detectChanges();

    expect(publish.disabled).toBe(true);
    expect(root.textContent).toContain('回答条件が変わっています');
    expect(command).not.toHaveBeenCalled();
    correction.click();
    harness.detectChanges();
    expect(publish.disabled).toBe(false);
  });

  it('prevents invalid text constraints from publishing and keeps the question key on a valid edit', async () => {
    command.mockReturnValue(of({ id: 'new-version' }));
    const harness = await RouterTestingHarness.create('/manage/event');
    const root = harness.routeNativeElement!;
    select(harness, 'aq-common-form', 'form');
    select(harness, 'aq-form-version', 'version');
    const row = root.querySelector('app-aq-common-question-row')!;
    const label = row.querySelector<HTMLInputElement>('input[type="text"]')!;
    expect(label.maxLength).toBe(1000);
    label.value = 'Updated question';
    label.dispatchEvent(new Event('input'));
    harness.detectChanges();
    const widget = row.querySelector('app-aq-question-settings')!;
    widget.querySelector<HTMLInputElement>('input[type="checkbox"]')!.click();
    const update = (setting: string, value: string) => {
      const input = widget.querySelector<HTMLInputElement>(`[data-setting="${setting}"]`)!;
      input.value = value;
      input.dispatchEvent(new Event('input'));
      harness.detectChanges();
    };
    update('minLength', '5');
    update('maxLength', '3');
    const publish = root.querySelector<HTMLButtonElement>('[data-testid="aq-publish-common"]')!;
    expect(publish.disabled).toBe(true);
    expect(command).not.toHaveBeenCalled();

    update('maxLength', '10');
    expect(publish.disabled).toBe(false);
    publish.click();
    const [, , request] = command.mock.calls[0];
    expect(request.fields[0]).toMatchObject({
      fieldKey: 'first', label: 'Updated question', required: false, constraints: { minLength: 5, maxLength: 10 },
    });
    expect(fields[0].constraints).toBeUndefined();
  });

  it('follows each management list cursor at page 26 and retains prior selections', async () => {
    const paths = {
      presentations: 'events/event/presentations',
      forms: 'forms',
      campaigns: 'events/event/survey-campaigns',
      targets: 'survey-campaigns/campaign-1/targets',
      versions: 'forms/form-1/versions',
      approvals: 'events/event/feedback-invitations/approval-queue',
    };
    const rows = {
      presentations: (i: number) => ({ presentation: { id: `presentation-${i}`, title: `Talk ${i}` }, versionNo: 1 }),
      forms: (i: number) => ({ id: `form-${i}`, title: `Form ${i}`, versionNo: 1 }),
      campaigns: (i: number) => ({ id: `campaign-${i}`, formDefinitionId: 'form-1', published: false }),
      targets: (i: number) => ({ id: `target-${i}`, presentationId: `presentation-${i}`, versionNo: 1,
        settings: { enabled: true, resultsStopped: false } }),
      versions: (i: number) => ({ id: `version-${i}`, versionNo: i, state: 'published' }),
      approvals: (i: number) => ({ invitation: { id: `approval-${i}`, versionNo: 1 }, presentationLabel: `Approval ${i}` }),
    };
    const lists = Object.keys(paths) as (keyof typeof paths)[];
    read.mockImplementation((path, params) => {
      const list = lists.find(key => paths[key] === path);
      if (!list) return readDefault(path);
      if (params?.['cursor'] === `${list}-cursor`) return of({ items: [rows[list](26)] });
      return of({ items: Array.from({ length: 25 }, (_, i) => rows[list](i + 1)), nextCursor: `${list}-cursor` });
    });

    const harness = await RouterTestingHarness.create('/manage/event');
    select(harness, 'aq-campaign', 'campaign-1');
    select(harness, 'aq-target', 'target-1');
    expect(harness.routeNativeElement!.textContent).not.toContain('Talk 26');
    for (const list of lists) {
      const button = more(harness, list)!;
      expect(button.disabled).toBe(false);
      button.click();
      harness.detectChanges();
      expect(read).toHaveBeenCalledWith(paths[list], {
        cursor: `${list}-cursor`, ...(list === 'forms' ? { eventId: 'event' } : {}),
      });
      expect(more(harness, list)).toBeNull();
    }

    const root = harness.routeNativeElement!;
    expect(root.textContent).toContain('Talk 26');
    expect(root.textContent).toContain('Form 26');
    expect(root.textContent).toContain('Approval 26');
    for (const [id, prefix] of [['aq-campaign', 'campaign'], ['aq-common-form', 'form'], ['aq-target', 'target']]) {
      const control = root.querySelector<HTMLSelectElement>(`[data-testid="${id}"]`)!;
      expect(control.value).toBe(`${prefix}-1`);
      expect(Array.from(control.options, option => option.value)).toContain(`${prefix}-26`);
    }
    expect(root.querySelector('[data-testid="aq-form-version"] option[value="version-26"]')).not.toBeNull();
  });

  it('ignores an old event page after navigation and sends only one request for a pending cursor', async () => {
    const pending = new Subject<{ items: { presentation: { id: string; title: string }; versionNo: number }[] }>();
    read.mockImplementation((path, params) => {
      if (path !== 'events/event/presentations') return readDefault(path);
      return params?.['cursor'] ? pending : of({
        items: [{ presentation: { id: 'old', title: 'Previous event talk' }, versionNo: 1 }], nextCursor: 'previous',
      });
    });
    const harness = await RouterTestingHarness.create('/manage/event');
    const button = more(harness, 'presentations')!;
    button.click();
    button.click();
    harness.detectChanges();
    expect(button.disabled).toBe(true);
    expect(read.mock.calls.filter(([, params]) => params?.['cursor'] === 'previous')).toHaveLength(1);

    await harness.navigateByUrl('/manage/other');
    pending.next({ items: [{ presentation: { id: 'late', title: 'Late previous event talk' }, versionNo: 1 }] });
    pending.complete();
    harness.detectChanges();
    expect(harness.routeNativeElement!.textContent).not.toContain('event talk');
    expect(more(harness, 'presentations')).toBeNull();
  });

  it('keeps filtered pages and the active target across list and grid views and discards stale results', async () => {
    const baseline = { presentation: { id: 'baseline-talk', title: 'Unfiltered presentation' }, versionNo: 1 };
    const poster = { presentation: { id: 'title-match', title: 'Poster session' }, versionNo: 1 };
    const venue = { presentation: { id: 'venue-match', title: 'Opening', venue: 'Poster venue' }, versionNo: 1 };
    const late = new Subject<{ items: typeof poster[] }>();
    let denied = false;
    read.mockImplementation((path, params) => {
      switch (path) {
        case 'events/event/presentations':
          if (denied) return throwError(() => new HttpErrorResponse({ status: 404 }));
          if (params?.['search'] === 'old') return late;
          if (params?.['cursor'] === 'poster-cursor') return of({ items: [venue] });
          if (params?.['search'] === 'Poster') return of({ items: [poster], nextCursor: 'poster-cursor' });
          return of({ items: [baseline] });
        case 'events/event/survey-campaigns':
          return of({ items: [{ id: 'campaign', eventId: 'event', formDefinitionId: 'form', versionNo: 1 }] });
        case 'survey-campaigns/campaign/targets':
          return of({ items: [{ id: 'target', campaignId: 'campaign', presentationId: baseline.presentation.id, versionNo: 1,
            settings: { enabled: true, resultsStopped: false } }] });
        default:
          return readDefault(path);
      }
    });
    const harness = await RouterTestingHarness.create('/manage/event');
    select(harness, 'aq-campaign', 'campaign');
    select(harness, 'aq-target', 'target');
    const root = harness.routeNativeElement!;
    const rows = root.querySelector('[data-testid="aq-presentation-list"]')!;
    const listView = root.querySelector<HTMLButtonElement>('[data-testid="aq-presentation-list-view"]')!;
    const gridView = root.querySelector<HTMLButtonElement>('[data-testid="aq-presentation-grid-view"]')!;
    const input = root.querySelector<HTMLInputElement>('[data-testid="aq-presentation-search"]')!;
    const search = (value: string) => {
      input.value = value;
      input.dispatchEvent(new Event('input'));
      input.form!.dispatchEvent(new Event('submit', { cancelable: true }));
      harness.detectChanges();
    };

    search('old');
    search(' Poster ');
    expect(read).toHaveBeenCalledWith('events/event/presentations', { search: 'Poster' });
    expect(rows.textContent).toContain('Poster session');
    expect(rows.textContent).not.toContain('Unfiltered presentation');
    const posterLink = rows.querySelector<HTMLAnchorElement>('a')!;
    const calls = read.mock.calls.length;
    expect(listView.getAttribute('aria-pressed')).toBe('true');
    expect(gridView.getAttribute('aria-pressed')).toBe('false');
    gridView.focus();
    gridView.click();
    harness.detectChanges();
    expect(document.activeElement).toBe(gridView);
    expect(gridView.getAttribute('aria-pressed')).toBe('true');
    expect(listView.getAttribute('aria-pressed')).toBe('false');
    expect(rows.classList.contains('aq-presentation-grid')).toBe(true);
    expect(rows.querySelector('a')).toBe(posterLink);
    expect(posterLink.getAttribute('href')).toBe('/aq/feedback/title-match');
    expect(read.mock.calls).toHaveLength(calls);

    more(harness, 'presentations')!.click();
    harness.detectChanges();
    expect(read).toHaveBeenCalledWith('events/event/presentations', { search: 'Poster', cursor: 'poster-cursor' });
    expect(rows.textContent).toContain('Poster venue');
    expect(root.querySelector<HTMLSelectElement>('[data-testid="aq-target"]')?.value).toBe('target');
    listView.click();
    harness.detectChanges();
    expect(rows.classList.contains('aq-presentation-grid')).toBe(false);
    expect(rows.textContent).toContain('Poster venue');
    expect(more(harness, 'presentations')).toBeNull();

    late.next({ items: [{ presentation: { id: 'late', title: 'Late presentation' }, versionNo: 1 }] });
    late.complete();
    harness.detectChanges();
    expect(rows.textContent).not.toContain('Late presentation');
    root.querySelector<HTMLButtonElement>('[data-testid="aq-presentation-search-clear"]')!.click();
    harness.detectChanges();
    expect(rows.textContent).toContain('Unfiltered presentation');
    expect(root.querySelector<HTMLSelectElement>('[data-testid="aq-target"]')?.value).toBe('target');

    search('Poster');
    const refresh = root.querySelector<HTMLButtonElement>('[data-testid="aq-refresh-management"]')!;
    denied = true;
    refresh.click();
    harness.detectChanges();
    expect(root.querySelector('[data-testid="aq-presentation-list"]')).toBeNull();
    expect(root.querySelector('[data-testid="aq-target"]')).toBeNull();
    denied = false;
    refresh.click();
    harness.detectChanges();
    expect(root.querySelector<HTMLInputElement>('[data-testid="aq-presentation-search"]')?.value).toBe('');
    expect(root.querySelector('[data-testid="aq-presentation-list"]')?.textContent).toContain('Unfiltered presentation');
  });

  it('keeps a later campaign and target after link rotation and clears the link when the target changes', async () => {
    const campaign = { id: 'campaign-later', eventId: 'event', formDefinitionId: 'form', versionNo: 2 };
    const target = { id: 'target-later', campaignId: campaign.id, presentationId: 'talk-later', versionNo: 3,
      settings: { enabled: true, resultsStopped: false } };
    const firstTarget = { ...target, id: 'target-first', presentationId: 'talk-first' };
    let failedTargetRefresh = false;
    read.mockImplementation((path, params) => {
      switch (path) {
        case 'events/event/survey-campaigns':
          return params?.['cursor'] ? of({ items: [campaign] }) : of({
            items: [{ ...campaign, id: 'campaign-first' }], nextCursor: 'campaign-next',
          });
        case 'survey-campaigns/campaign-later':
          return of(campaign);
        case 'survey-campaigns/campaign-later/targets':
          return params?.['cursor'] ? of({ items: [target] }) : of({ items: [firstTarget], nextCursor: 'target-next' });
        case 'survey-campaigns/campaign-later/qr-share':
          return params?.['targetId'] === target.id ? share() : throwError(() => new HttpErrorResponse({ status: 404 }));
        case 'survey-targets/target-later':
          return failedTargetRefresh ? throwError(() => new HttpErrorResponse({ status: 500 }))
            : of({ ...target, versionNo: 4 });
        default:
          return readDefault(path);
      }
    });
    command.mockReturnValue(of({ entryRef: 'rotated-reference' }));

    const harness = await RouterTestingHarness.create('/manage/event');
    more(harness, 'campaigns')!.click();
    harness.detectChanges();
    select(harness, 'aq-campaign', campaign.id);
    more(harness, 'targets')!.click();
    harness.detectChanges();
    select(harness, 'aq-target', target.id);
    const root = harness.routeNativeElement!;
    root.querySelector<HTMLButtonElement>('[data-testid="aq-rotate-target"]')!.click();
    harness.detectChanges();
    await harness.fixture.whenStable();

    expect(command).toHaveBeenCalledWith('POST', 'survey-targets/target-later/public-code/rotate', { expectedVersionNo: 3 });
    expect(read).toHaveBeenCalledWith('survey-campaigns/campaign-later');
    expect(read).toHaveBeenCalledWith('survey-targets/target-later');
    expect(root.querySelector<HTMLSelectElement>('[data-testid="aq-target"]')?.value).toBe(target.id);
    expect(read).toHaveBeenCalledWith('survey-campaigns/campaign-later/qr-share', { targetId: target.id });
    expect(root.querySelector<HTMLInputElement>('app-aq-qr-share input[type=url]')?.value).toBe(surveyUrl());

    more(harness, 'targets')!.click();
    harness.detectChanges();
    expect(root.querySelectorAll('[data-testid="aq-target"] option[value="target-later"]')).toHaveLength(1);
    select(harness, 'aq-target', firstTarget.id);
    expect(root.querySelector('app-aq-qr-share input[type=url]')).toBeNull();

    select(harness, 'aq-target', target.id);
    failedTargetRefresh = true;
    root.querySelector<HTMLButtonElement>('[data-testid="aq-refresh-management"]')!.click();
    harness.detectChanges();
    expect(root.querySelector('[role="alert"]')).not.toBeNull();
  });

  it('retries an unavailable approval page and clears loaded rows if access is denied', async () => {
    let attempts = 0;
    read.mockImplementation((path, params) => {
      if (path !== 'events/event/feedback-invitations/approval-queue') return readDefault(path);
      if (params?.['cursor']) {
        const status = ++attempts === 1 ? 503 : 404;
        return throwError(() => new HttpErrorResponse({ status }));
      }
      return of({
        items: [{ invitation: { id: 'first', versionNo: 1 }, presentationLabel: 'Protected assignment' }],
        nextCursor: 'approval-page',
      });
    });
    const harness = await RouterTestingHarness.create('/manage/event');
    expect(harness.routeNativeElement!.textContent).toContain('Protected assignment');
    more(harness, 'approvals')!.click();
    harness.detectChanges();
    expect(harness.routeNativeElement!.textContent).toContain('Protected assignment');
    more(harness, 'approvals')!.click();
    harness.detectChanges();
    expect(harness.routeNativeElement!.textContent).not.toContain('Protected assignment');
    expect(harness.routeNativeElement!.querySelector('[data-testid="aq-common-form"]')).not.toBeNull();
    expect(harness.routeNativeElement!.querySelector('[role="alert"]')).not.toBeNull();
    expect(more(harness, 'approvals')).toBeNull();
  });

  it('removes the protected event workspace when a presentation continuation loses event access', async () => {
    read.mockImplementation((path, params) => {
      if (path !== 'events/event/presentations') return readDefault(path);
      if (params?.['cursor']) return throwError(() => new HttpErrorResponse({ status: 404 }));
      return of({ items: [{ presentation: { id: 'talk', title: 'Protected talk' } }], nextCursor: 'talk-page' });
    });
    const harness = await RouterTestingHarness.create('/manage/event');
    expect(harness.routeNativeElement!.textContent).toContain('Protected talk');
    more(harness, 'presentations')!.click();
    harness.detectChanges();
    expect(harness.routeNativeElement!.textContent).not.toContain('Protected talk');
    expect(harness.routeNativeElement!.querySelector('[data-testid="aq-common-form"]')).toBeNull();
    expect(harness.routeNativeElement!.querySelector('[role="alert"]')).not.toBeNull();
  });
  it.each(['png', 'svg'])('downloads the published program QR as %s through the Event route', async format => {
    download.mockReturnValue(of(new Blob(['PNG'], { type: 'image/png' })));
    const click = vi.spyOn(HTMLAnchorElement.prototype, 'click').mockImplementation(() => undefined);
    try {
      const harness = await RouterTestingHarness.create('/manage/event');
      const button = () => [...harness.routeNativeElement!.querySelectorAll('button')]
        .find(item => item.textContent?.trim() === '発表一覧のQR画像を保存 ' + format.toUpperCase());
      expect(button()).toBeUndefined();
      programPublished = true;
      [...harness.routeNativeElement!.querySelectorAll('button')].find(item => item.textContent?.trim() === '更新')!.click();
      harness.detectChanges();
      button()!.click();
      expect(download).toHaveBeenCalledExactlyOnceWith('events/event/program-code/qr-export', { format });
      expect(click).toHaveBeenCalledOnce();
    } finally {
      click.mockRestore();
    }
  });

  it('downloads a published Event program PDF in the selected A4 layout', async () => {
    download.mockReturnValue(of(new Blob(['%PDF-1.4'], { type: 'application/pdf' })));
    const click = vi.spyOn(HTMLAnchorElement.prototype, 'click').mockImplementation(() => undefined);
    try {
      const harness = await RouterTestingHarness.create('/manage/event');
      const root = harness.routeNativeElement!;
      expect(root.querySelector('[data-testid="aq-program-print"]')).toBeNull();

      programPublished = true;
      root.querySelector<HTMLButtonElement>('[data-testid="aq-refresh-management"]')!.click();
      harness.detectChanges();
      const layout = root.querySelector<HTMLSelectElement>('[data-testid="aq-program-print-layout"]')!;
      const button = root.querySelector<HTMLButtonElement>('[data-testid="aq-program-print"]')!;
      expect(layout.value).toBe('compact');
      button.click();
      expect(download).toHaveBeenLastCalledWith('events/event/program-code/qr-export', { format: 'pdf' });
      layout.value = 'poster';
      button.click();
      expect(download).toHaveBeenLastCalledWith('events/event/program-code/qr-export', { format: 'pdf', layout: 'poster' });
      expect(click).toHaveBeenCalledTimes(2);
    } finally {
      click.mockRestore();
    }
  });

  it('downloads a campaign PDF in the selected layout without filtering by the selected target', async () => {
    download.mockReturnValue(of(new Blob(['%PDF-1.4'], { type: 'application/pdf' })));
    const click = vi.spyOn(HTMLAnchorElement.prototype, 'click').mockImplementation(() => undefined);
    try {
      const harness = await RouterTestingHarness.create('/manage/event');
      select(harness, 'aq-campaign', 'campaign');
      select(harness, 'aq-target', 'target');
      const root = harness.routeNativeElement!;
      const layout = root.querySelector<HTMLSelectElement>('[data-testid="aq-batch-print-layout"]')!;
      const button = [...root.querySelectorAll('button')].find(item => item.textContent?.trim() === '一括印刷用PDF')!;
      expect(layout.value).toBe('compact');
      button.click();
      expect(download).toHaveBeenLastCalledWith('survey-campaigns/campaign/qr-export', { format: 'pdf' });
      layout.value = 'poster';
      button.click();
      expect(download).toHaveBeenLastCalledWith('survey-campaigns/campaign/qr-export', { format: 'pdf', layout: 'poster' });
      expect(click).toHaveBeenCalledTimes(2);
    } finally {
      click.mockRestore();
    }
  });

  it('shares only the selected survey target and replaces the old QR after a successful rotation', async () => {
    const harness = await RouterTestingHarness.create('/manage/event');
    const root = harness.routeNativeElement as HTMLElement;
    const distribution = () => root.querySelector('#aq-management-distribution')!.closest('section')!;
    const findButton = (text: string) => Array.from(distribution().querySelectorAll('button'))
      .find(button => button.textContent?.includes(text))!;
    function choose(value: string): void {
      const control = Array.from(distribution().querySelectorAll('select'))
        .find(select => Array.from(select.options).some(option => option.value === value))!;
      control.value = value;
      control.dispatchEvent(new Event('change'));
      harness.detectChanges();
    }
    expect(root.querySelector('app-aq-qr-share')).toBeNull();
    choose('campaign');
    expect(findButton('QR画像 PNG').disabled).toBe(true);
    expect(root.querySelector('app-aq-qr-share')).toBeNull();
    choose('target');
    await harness.fixture.whenStable();
    harness.detectChanges();
    expect(findButton('QR画像 PNG').disabled).toBe(false);
    expect(root.querySelector<HTMLInputElement>('app-aq-qr-share input[type=url]')?.value).toBe(surveyUrl());
    expect(read).toHaveBeenCalledWith('survey-campaigns/campaign/qr-share', { targetId: 'target' });

    const rotation = new Subject<unknown>();
    command.mockReturnValueOnce(rotation);
    findButton('回答リンクを発行または更新').click();
    harness.detectChanges();
    expect(command).toHaveBeenCalledWith('POST', 'survey-targets/target/public-code/rotate', { expectedVersionNo: 3 });
    expect(findButton('QR画像 PNG').disabled).toBe(true);
    expect(root.querySelector('app-aq-qr-share input[type=url]')).toBeNull();
    shareCode = 'b';
    rotation.next({ entryRef: 'b'.repeat(64) });
    rotation.complete();
    await harness.fixture.whenStable();
    harness.detectChanges();
    expect(root.querySelector<HTMLInputElement>('app-aq-qr-share input[type=url]')?.value).toBe(surveyUrl());
    expect(root.querySelector<HTMLInputElement>('app-aq-qr-share input[type=url]')?.value).not.toBe('https://example.test/app/aq/surveys/' + 'a'.repeat(64));
  });


  it('sends an explicit uncapped campaign setting and withholds the editor for unresolved target history', async () => {
    command.mockReturnValue(of({}));
    const harness = await RouterTestingHarness.create('/manage/event');
    const root = harness.routeNativeElement as HTMLElement;
    function select(value: string) {
      const selectElement = root.querySelector(`option[value="${value}"]`)!.parentElement as HTMLSelectElement;
      selectElement.value = value;
      selectElement.dispatchEvent(new Event('change'));
      harness.detectChanges();
    }
    select('campaign');
    select('target');
    const limitControls = root.querySelectorAll<HTMLInputElement>('form input[min="0"]');
    expect(limitControls).toHaveLength(1);
    expect(limitControls[0].value).toBe('5');
    expect(root.textContent).toContain('過去の受付件数の確認が完了するまで');
    expect(root.textContent).toContain('受付済みの累計（無効化・消去済みを含む） 9007199254740993件');
    expect(root.textContent).not.toContain('107件');

    limitControls[0].value = '';
    limitControls[0].form!.dispatchEvent(new Event('submit', { cancelable: true }));
    expect(command).toHaveBeenCalledExactlyOnceWith('PATCH', 'survey-campaigns/campaign', {
      expectedVersionNo: 2, responseCapacity: { limit: null },
    });
  });

  it.each([
    ['この発表の回答受付を停止', 'receptionStopped'],
    ['この割り当ての結果閲覧を停止', 'resultsStopped'],
  ])('saves %s independently of the other target settings', async (label, setting) => {
    command.mockReturnValue(of({}));
    const harness = await RouterTestingHarness.create('/manage/event');
    const root = harness.routeNativeElement as HTMLElement;
    for (const value of ['campaign', 'target']) {
      const control = root.querySelector(`option[value="${value}"]`)!.parentElement as HTMLSelectElement;
      control.value = value;
      control.dispatchEvent(new Event('change'));
      harness.detectChanges();
    }
    const stop = [...root.querySelectorAll<HTMLButtonElement>('button')]
      .find(button => button.textContent?.includes(label));
    expect(stop).toBeDefined();
    stop!.click();
    expect(command).toHaveBeenCalledExactlyOnceWith('PATCH', 'survey-targets/target', {
      expectedVersionNo: 3, [setting]: true,
    });
  });

  it('uses the current presentation result version and clears settings on scope denial', async () => {
    read.mockImplementation(path => {
      if (path === 'events/event/presentations') {
        return of({ items: [
          { presentation: { id: 'presentation', title: 'Scoped presentation' }, versionNo: 1 },
          { presentation: { id: 'denied', title: 'Restricted presentation' }, versionNo: 1 },
        ] });
      }
      if (path === 'presentations/presentation/feedback-settings') {
        return of({ resultsStopped: false, effectiveResultsStopped: true, versionNo: 7 });
      }
      if (path === 'presentations/denied/feedback-settings') return throwError(() => ({ httpStatus: 404 }));
      return readDefault(path);
    });
    command.mockReturnValue(of({ resultsStopped: true, effectiveResultsStopped: true, versionNo: 8 }));
    const harness = await RouterTestingHarness.create('/manage/event');
    const panel = harness.routeNativeElement!.querySelector('[data-testid="aq-presentation-results"]')!;
    const action = (label: string) => [...panel.querySelectorAll<HTMLButtonElement>('button')]
      .find(button => button.textContent?.includes(label));

    select(harness, 'aq-presentation-results-selection', 'presentation');
    expect(panel.textContent).toContain('イベント全体の停止が適用されています');
    action('発表全体の結果閲覧を停止')!.click();
    harness.detectChanges();
    expect(command).toHaveBeenCalledExactlyOnceWith('PATCH', 'presentations/presentation/feedback-settings', {
      expectedVersionNo: 7, resultsStopped: true,
    });
    expect(action('発表全体の結果閲覧を再開')).toBeDefined();

    select(harness, 'aq-presentation-results-selection', 'denied');
    expect(panel.querySelector('[role="alert"]')?.textContent).toContain('結果閲覧設定を確認できませんでした');
    expect(action('発表全体の結果閲覧を再開')).toBeUndefined();
  });

  it('keeps cleared presentation result settings after an older read completes', async () => {
    const delayed = new Subject<unknown>();
    read.mockImplementation(path => path === 'presentations/presentation/feedback-settings' ? delayed : readDefault(path));
    const harness = await RouterTestingHarness.create('/manage/event');
    select(harness, 'aq-presentation-results-selection', 'presentation');
    select(harness, 'aq-presentation-results-selection', '');
    delayed.next({ resultsStopped: true, effectiveResultsStopped: true, versionNo: 7 });
    harness.detectChanges();
    expect(harness.routeNativeElement!.querySelector('[data-testid="aq-presentation-results"]')!.textContent)
      .not.toContain('発表全体の結果閲覧を再開');
  });

  it('displays only the authorized report count for the selected target and clears protected state', async () => {
    const firstTarget = { id: 'first-target', campaignId: 'campaign', presentationId: 'presentation', versionNo: 3,
      settings: { enabled: true, resultsStopped: false } };
    const secondTarget = { ...firstTarget, id: 'second-target' };
    const stoppedTarget = { ...firstTarget, id: 'stopped-target', settings: { ...firstTarget.settings, resultsStopped: true } };
    const first = new Subject<{ unresolvedReportCount: number }>();
    const second = new Subject<{ unresolvedReportCount: number }>();
    const denied = { ...firstTarget, id: 'denied-target' };
    const countPath = (id: string) => 'presentations/presentation/survey-targets/' + id + '/feedback-report-count';
    read.mockImplementation(path => {
      if (path === 'survey-campaigns/campaign/targets') return of({ items: [firstTarget, secondTarget, denied, stoppedTarget] });
      if (path === countPath(firstTarget.id)) return first;
      if (path === countPath(secondTarget.id)) return second;
      if (path === countPath(denied.id)) return throwError(() => new HttpErrorResponse({ status: 404 }));
      return readDefault(path);
    });

    const harness = await RouterTestingHarness.create('/manage/event');
    const count = () => harness.routeNativeElement!.querySelector('[data-testid="aq-target-report-count"]')?.textContent?.trim();
    select(harness, 'aq-campaign', 'campaign');
    select(harness, 'aq-target', firstTarget.id);
    first.next({ unresolvedReportCount: 2 });
    harness.detectChanges();
    expect(count()).toMatch(/2$/);
    clearReportCount();
    harness.detectChanges();
    expect(count()).toBeUndefined();

    select(harness, 'aq-target', secondTarget.id);
    first.next({ unresolvedReportCount: 99 });
    harness.detectChanges();
    expect(count()).toBeUndefined();
    second.next({ unresolvedReportCount: 0 });
    harness.detectChanges();
    expect(count()).toMatch(/0$/);

    select(harness, 'aq-target', denied.id);
    expect(count()).toBeUndefined();
    select(harness, 'aq-target', stoppedTarget.id);
    expect(count()).toBeUndefined();
    expect(read).not.toHaveBeenCalledWith(countPath(stoppedTarget.id));
  });

  it('edits reception in the Event time zone and saves an inherited target boundary', async () => {
    command.mockReturnValue(of({}));
    const harness = await RouterTestingHarness.create('/manage/event');
    const root = harness.routeNativeElement as HTMLElement;
    const eventForm = root.querySelector<HTMLFormElement>('[data-testid="aq-event-reception-window"]')!;
    const eventFields = eventForm.querySelectorAll('input');
    expect(eventFields[0].value).toBe('2026-11-29T09:00:00+09:00');
    eventFields[0].value = '2026-11-29T09:00:00+08:00';
    eventForm.dispatchEvent(new Event('submit', { cancelable: true }));
    expect(command).not.toHaveBeenCalled();

    for (const value of ['campaign', 'target']) {
      const control = root.querySelector(`option[value="${value}"]`)!.parentElement as HTMLSelectElement;
      control.value = value;
      control.dispatchEvent(new Event('change'));
      harness.detectChanges();
    }
    const targetForm = root.querySelector<HTMLFormElement>('[data-testid="aq-target-reception-window"]')!;
    const targetFields = targetForm.querySelectorAll('input');
    expect(targetFields[0].value).toBe('');
    expect(targetForm.querySelector('time')?.textContent).toContain('2026-11-29T09:00:00+09:00');
    targetFields[1].value = '2026-11-29T16:00:00+09:00';
    targetForm.dispatchEvent(new Event('submit', { cancelable: true }));
    expect(command).toHaveBeenCalledExactlyOnceWith('PATCH', 'survey-targets/target', {
      expectedVersionNo: 3, startAt: null, endAt: '2026-11-29T16:00:00+09:00',
    });
  });

  it('persists explicit public-field choices and only lets an existing restricted name field be removed', async () => {
    const settings = { nameMode: 'anonymous', publicFields: ['title', 'presenterNames'], programTargets: [],
      programPublished: false, receptionStopped: false, resultsStopped: false, accountBindingAllowed: false, timeZone: 'Asia/Tokyo' };
    read.mockImplementation(path => path === 'events/event/feedback-settings'
      ? of({ versionNo: 6, settings }) : readDefault(path));
    command.mockReturnValue(of({ versionNo: 7, settings: { ...settings, publicFields: ['title', 'venue'] } }));

    const harness = await RouterTestingHarness.create('/manage/event');
    const root = harness.routeNativeElement!;
    const venue = root.querySelector<HTMLInputElement>('[data-testid="aq-program-field-venue"]')!;
    const save = root.querySelector<HTMLButtonElement>('[data-testid="aq-save-program-fields"]')!;
    expect(save.disabled).toBe(true);
    expect(venue.checked).toBe(false);
    expect(root.querySelector('[data-testid="aq-program-field-presenterNames"]')).toBeNull();
    venue.click();
    root.querySelector<HTMLButtonElement>('[data-testid="aq-remove-program-presenter-names"]')!.click();
    harness.detectChanges();
    expect(command).not.toHaveBeenCalled();
    save.click();
    harness.detectChanges();

    expect(command).toHaveBeenCalledWith('PATCH', 'events/event/feedback-settings', {
      expectedVersionNo: 6, publicFields: ['title', 'venue'],
    });
    expect(venue.checked).toBe(true);
    expect(save.disabled).toBe(true);
    expect(root.querySelector('[data-testid="aq-remove-program-presenter-names"]')).toBeNull();
  });

  it('changes only the selected presentation’s public-program target', async () => {
    const campaign = { id: 'campaign', eventId: 'event', formDefinitionId: 'form', versionNo: 1 };
    const target = { id: 'target', campaignId: campaign.id, presentationId: 'presentation', versionNo: 4,
      settings: { enabled: true, resultsStopped: false } };
    const retained = { presentationId: 'unrelated', targetId: 'unrelated-target' };
    const selected = { presentationId: target.presentationId, targetId: target.id };
    let versionNo = 2;
    let settings = { nameMode: 'anonymous', publicFields: ['title'], programTargets: [retained, selected],
      programPublished: true, receptionStopped: false, resultsStopped: false, accountBindingAllowed: false, timeZone: 'Asia/Tokyo' };
    read.mockImplementation(path => {
      switch (path) {
        case 'events/event/feedback-settings': return of({ versionNo, settings });
        case 'events/event/survey-campaigns': return of({ items: [campaign] });
        case 'survey-campaigns/campaign/targets': return of({ items: [target] });
        default: return readDefault(path);
      }
    });
    command.mockImplementation((_method, _path, request) => {
      settings = { ...settings, programTargets: request.programTargets };
      return of({ versionNo: ++versionNo, settings });
    });
    const harness = await RouterTestingHarness.create('/manage/event');
    select(harness, 'aq-campaign', campaign.id);
    select(harness, 'aq-target', target.id);

    const root = harness.routeNativeElement!;
    root.querySelector<HTMLButtonElement>('[data-testid="aq-remove-program-target"]')!.click();
    harness.detectChanges();
    root.querySelector<HTMLButtonElement>('[data-testid="aq-add-program-target"]')!.click();
    harness.detectChanges();

    expect(command.mock.calls).toEqual([
      ['PATCH', 'events/event/feedback-settings', { expectedVersionNo: 2, programTargets: [retained] }],
      ['PATCH', 'events/event/feedback-settings', { expectedVersionNo: 3, programTargets: [retained, selected] }],
    ]);
    expect(root.querySelector('[data-testid="aq-remove-program-target"]')).not.toBeNull();
  });

  it('clears the protected event and public-field draft when the settings write loses authority', async () => {
    command.mockReturnValue(throwError(() => new HttpErrorResponse({ status: 404 })));
    const harness = await RouterTestingHarness.create('/manage/event');
    const root = harness.routeNativeElement!;
    root.querySelector<HTMLInputElement>('[data-testid="aq-program-field-title"]')!.click();
    harness.detectChanges();
    root.querySelector<HTMLButtonElement>('[data-testid="aq-save-program-fields"]')!.click();
    harness.detectChanges();
    expect(root.querySelector('[data-testid="aq-save-program-fields"]')).toBeNull();
    expect(root.querySelector('[data-testid="aq-common-form"]')).toBeNull();
    expect(root.querySelector('[role="alert"]')).not.toBeNull();
  });

  it('clears the public-field draft if reloading the event confirms loss of access', async () => {
    let denied = false;
    read.mockImplementation(path => path === 'events/event/presentations' && denied
      ? throwError(() => new HttpErrorResponse({ status: 404 })) : readDefault(path));
    const harness = await RouterTestingHarness.create('/manage/event');
    const root = harness.routeNativeElement!;
    const venue = () => root.querySelector<HTMLInputElement>('[data-testid="aq-program-field-venue"]');
    const refresh = root.querySelector<HTMLButtonElement>('[data-testid="aq-refresh-management"]')!;
    venue()!.click();
    harness.detectChanges();
    expect(venue()?.checked).toBe(true);

    denied = true;
    refresh.click();
    harness.detectChanges();
    expect(venue()).toBeNull();
    denied = false;
    refresh.click();
    harness.detectChanges();

    expect(venue()?.checked).toBe(false);
    expect(root.querySelector<HTMLButtonElement>('[data-testid="aq-save-program-fields"]')?.disabled).toBe(true);
    expect(command).not.toHaveBeenCalled();
  });

  it('displays the server readiness findings and publishes only the checked event version', async () => {
    let ready = false;
    let checkedVersion = 1;
    read.mockImplementation(path => path === 'events/event/program-readiness'
      ? of({ expectedVersionNo: checkedVersion, ready, issues: [ready
        ? { code: 'ProgramReviewerAssignmentMissing', blocking: false, presentationTitle: 'Synthetic talk' }
        : { code: 'ProgramCampaignUnpublished', blocking: true, presentationTitle: 'Synthetic talk' }] })
      : readDefault(path));
    command.mockReturnValue(of({}));

    const harness = await RouterTestingHarness.create('/manage/event');
    const root = harness.routeNativeElement!;
    const check = root.querySelector<HTMLButtonElement>('[data-testid="aq-check-program"]')!;
    const publish = root.querySelector<HTMLButtonElement>('[data-testid="aq-publish-program"]')!;
    expect(publish.disabled).toBe(true);
    check.click();
    harness.detectChanges();
    expect(publish.disabled).toBe(true);
    expect(root.querySelector('[data-testid="aq-program-readiness-issues"]')?.textContent).toContain('Synthetic talk');
    expect(command).not.toHaveBeenCalled();

    ready = true;
    checkedVersion = 2;
    check.click();
    harness.detectChanges();
    expect(publish.disabled).toBe(true);

    checkedVersion = 1;
    check.click();
    harness.detectChanges();
    expect(publish.disabled).toBe(false);
    publish.click();
    harness.detectChanges();
    expect(command).toHaveBeenCalledExactlyOnceWith('PATCH', 'events/event/feedback-settings', {
      expectedVersionNo: 1, programPublished: true,
    });
  });

  it('invalidates readiness when a public-field draft changes', async () => {
    read.mockImplementation(path => path === 'events/event/program-readiness'
      ? of({ expectedVersionNo: 1, ready: true, issues: [] }) : readDefault(path));
    const harness = await RouterTestingHarness.create('/manage/event');
    const root = harness.routeNativeElement!;
    const check = root.querySelector<HTMLButtonElement>('[data-testid="aq-check-program"]')!;
    const publish = root.querySelector<HTMLButtonElement>('[data-testid="aq-publish-program"]')!;
    check.click();
    harness.detectChanges();
    expect(publish.disabled).toBe(false);

    root.querySelector<HTMLInputElement>('[data-testid="aq-program-field-title"]')!.click();
    harness.detectChanges();
    expect(check.disabled).toBe(true);
    expect(publish.disabled).toBe(true);
    expect(command).not.toHaveBeenCalled();
  });

  it('edits a later filtered grid row using its version and reloads the server projection', async () => {
    const first = { presentation: { id: 'first', title: 'Synthetic presentation' }, versionNo: 1 };
    const initial = { presentation: { id: 'later', title: 'Synthetic presentation', venue: 'Second venue',
      startAt: '2026-11-29T15:00:30.123+09:00', endAt: '2026-11-29T16:00:00+09:00' }, versionNo: 4 };
    const updated = { presentation: { ...initial.presentation, title: 'Updated presentation', venue: null }, versionNo: 5 };
    let saved = false;
    read.mockImplementation((path, params) => {
      if (path !== 'events/event/presentations') return readDefault(path);
      if (!params?.['search']) return of({ items: saved ? [first, updated] : [first] });
      if (params['cursor']) return of({ items: [initial] });
      return of(saved ? { items: [first, updated] } : { items: [first], nextCursor: 'later' });
    });
    command.mockImplementation(() => {
      saved = true;
      return of(updated);
    });

    const harness = await RouterTestingHarness.create('/manage/event');
    const root = harness.routeNativeElement!;
    const search = root.querySelector<HTMLInputElement>('[data-testid="aq-presentation-search"]')!;
    const section = search.closest<HTMLElement>('section')!;
    const i18n = TestBed.inject(I18nService);
    const initialLocale = i18n.locale();
    i18n.setLocale('ja');
    harness.detectChanges();
    expect(section.lang).toBe('ja');
    expect(search.labels?.[0].textContent).toContain('発表名または会場');
    search.value = 'presentation';
    search.dispatchEvent(new Event('input'));
    search.form!.requestSubmit();
    root.querySelector<HTMLButtonElement>('[data-testid="aq-presentation-grid-view"]')!.click();
    harness.detectChanges();
    more(harness, 'presentations')!.click();
    harness.detectChanges();
    const editButtons = root.querySelectorAll<HTMLButtonElement>('[data-testid="aq-edit-presentation"]');
    editButtons[1].click();
    harness.detectChanges();

    const title = root.querySelector<HTMLInputElement>('[data-testid="aq-presentation-edit-title"]')!;
    const venue = root.querySelector<HTMLInputElement>('[data-testid="aq-presentation-edit-venue"]')!;
    await harness.fixture.whenStable();
    expect(document.activeElement).toBe(title);
    expect(title.value).toBe('Synthetic presentation');
    expect(venue.value).toBe('Second venue');
    const startInput = section.querySelector<HTMLInputElement>('[data-testid="aq-presentation-edit-start"]')!;
    const originalStart = startInput.value;
    const calendarTime = section.querySelector('time')!;
    const japaneseTime = calendarTime.textContent;
    i18n.setLocale('en');
    harness.detectChanges();
    expect(section.lang).toBe('en');
    expect(root.querySelector('section.aq-page')?.getAttribute('lang')).toBe('ja');
    const rosterHeading = root.querySelector<HTMLElement>('#aq-management-roster')!;
    expect(rosterHeading.textContent).toBe('Import roster');
    expect(rosterHeading.lang).toBe('en');
    expect(search.labels?.[0].textContent).toContain('Presentation title or venue');
    expect(title.labels?.[0].textContent).toContain('Presentation title');
    expect(startInput.labels?.[0].textContent).toContain('Start (UTC)');
    expect(search.value).toBe('presentation');
    expect(startInput.value).toBe(originalStart);
    expect(calendarTime.dateTime).toBe(initial.presentation.startAt);
    expect(calendarTime.textContent).not.toBe(japaneseTime);
    title.value = 'Updated presentation';
    title.dispatchEvent(new Event('input'));
    venue.value = '';
    venue.dispatchEvent(new Event('input'));
    title.form!.requestSubmit();
    harness.detectChanges();

    expect(command).toHaveBeenCalledWith('PATCH', 'events/event/presentations/later', {
      expectedVersionNo: 4,
      schedule: { title: 'Updated presentation', venue: null,
        startAt: initial.presentation.startAt, endAt: initial.presentation.endAt },
    });
    expect(root.querySelector('[data-testid="aq-presentation-edit-title"]')).toBeNull();
    const titles = [...root.querySelectorAll('li > a')].map(anchor => anchor.textContent?.trim());
    expect(titles).toEqual(expect.arrayContaining(['Synthetic presentation', 'Updated presentation']));
    expect(read.mock.calls.filter(([path, params]) => path === 'events/event/presentations'
      && params?.['search'] === 'presentation' && !params['cursor'])).toHaveLength(2);
    expect(root.querySelector('[data-testid="aq-presentation-list"]')?.classList.contains('aq-presentation-grid')).toBe(true);
    expect(section.querySelector('[role=status]')?.textContent).toBe('Presentation changes saved.');
    i18n.setLocale('ja');
    harness.detectChanges();
    expect(section.querySelector('[role=status]')?.textContent).toBe('発表の変更を保存しました。');
    expect(rosterHeading.textContent).toBe('名簿の取り込み');
    expect(rosterHeading.lang).toBe('ja');
    i18n.setLocale(initialLocale);
  });

  it('keeps a conflicting draft until the organizer explicitly reloads the current presentation', async () => {
    const first = { presentation: { id: 'talk', title: 'Original presentation',
      startAt: '2026-11-29T08:00:00Z', endAt: '2026-11-29T09:00:00Z' }, versionNo: 1 };
    const latest = { presentation: { ...first.presentation, title: 'Another organizer’s edit' }, versionNo: 2 };
    read.mockImplementation(path => {
      if (path === 'events/event/presentations') return of({ items: [first] });
      if (path === 'events/event/presentations/talk') return of(latest);
      return readDefault(path);
    });
    command.mockReturnValueOnce(throwError(() => new HttpErrorResponse({ status: 409 })));
    command.mockReturnValueOnce(of({ presentation: { ...latest.presentation, title: 'Confirmed edit' }, versionNo: 3 }));

    const harness = await RouterTestingHarness.create('/manage/event');
    const root = harness.routeNativeElement!;
    root.querySelector<HTMLButtonElement>('[data-testid="aq-edit-presentation"]')!.click();
    harness.detectChanges();
    const title = () => root.querySelector<HTMLInputElement>('[data-testid="aq-presentation-edit-title"]')!;
    title().value = 'My draft';
    title().dispatchEvent(new Event('input'));
    title().form!.requestSubmit();
    harness.detectChanges();

    expect(title().value).toBe('My draft');
    expect(title().form!.querySelector<HTMLButtonElement>('[type="submit"]')?.disabled).toBe(true);
    expect(read).not.toHaveBeenCalledWith('events/event/presentations/talk');
    root.querySelector<HTMLButtonElement>('[data-testid="aq-presentation-edit-reload"]')!.click();
    harness.detectChanges();
    expect(title().value).toBe(latest.presentation.title);
    title().value = 'Confirmed edit';
    title().dispatchEvent(new Event('input'));
    title().form!.requestSubmit();
    harness.detectChanges();
    expect(command.mock.calls.map(([, , body]) => body.expectedVersionNo)).toEqual([1, 2]);
  });

  it('validates changed UTC times and clears protected event rows after an indistinguishable 404', async () => {
    const first = { presentation: { id: 'talk', title: 'Synthetic presentation',
      startAt: '2026-03-08T08:00:00Z', endAt: '2026-03-08T09:00:00Z' }, versionNo: 1 };
    const second = { presentation: { ...first.presentation, id: 'other-talk', title: 'Other protected presentation' }, versionNo: 2 };
    read.mockImplementation(path => path === 'events/event/presentations' ? of({ items: [first, second] }) : readDefault(path));
    command.mockReturnValue(throwError(() => new HttpErrorResponse({ status: 404 })));

    const harness = await RouterTestingHarness.create('/manage/event');
    const root = harness.routeNativeElement!;
    root.querySelector<HTMLButtonElement>('[data-testid="aq-edit-presentation"]')!.click();
    harness.detectChanges();
    const start = root.querySelector<HTMLInputElement>('[data-testid="aq-presentation-edit-start"]')!;
    const changeStart = (value: string) => {
      start.value = value;
      start.dispatchEvent(new Event('input'));
      start.form!.requestSubmit();
      harness.detectChanges();
    };

    changeStart('2026-03-08T10:15');
    expect(command).not.toHaveBeenCalled();
    changeStart('2026-03-08T02:30');
    expect(command).toHaveBeenCalledWith('PATCH', 'events/event/presentations/talk', {
      expectedVersionNo: 1,
      schedule: { title: first.presentation.title, venue: null,
        startAt: '2026-03-08T02:30:00.000Z', endAt: first.presentation.endAt },
    });
    expect(root.querySelector('[data-testid="aq-presentation-edit-start"]')).toBeNull();
    expect(root.textContent).not.toContain(first.presentation.title);
    expect(root.textContent).not.toContain(second.presentation.title);
    expect(root.querySelector('[role="alert"]')).not.toBeNull();
  });

  it('duplicates only reviewed schedule fields into a new presentation and preserves the source row', async () => {
    const original = { presentation: { id: 'source', title: 'Original presentation', venue: 'Synthetic venue',
      startAt: '2026-11-29T08:00:30.123+09:00', endAt: '2026-11-29T09:00:00+09:00' }, versionNo: 6,
      participantSettings: { assignments: [{ personRef: 'synthetic-person', role: 'presenter' }] } };
    const duplicate = { presentation: { ...original.presentation, id: 'duplicate', title: 'Reviewed copy' }, versionNo: 1 };
    let rows = [original];
    read.mockImplementation(path => path === 'events/event/presentations' ? of({ items: rows }) : readDefault(path));
    command.mockImplementation(() => {
      rows = [original, { ...duplicate, participantSettings: { assignments: [] } }];
      return of(duplicate);
    });
    const harness = await RouterTestingHarness.create('/manage/event');
    const root = harness.routeNativeElement!;
    root.querySelector<HTMLButtonElement>('[data-testid="aq-duplicate-presentation"]')!.click();
    harness.detectChanges();

    const title = root.querySelector<HTMLInputElement>('[data-testid="aq-presentation-edit-title"]')!;
    expect(title.value).toContain(original.presentation.title);
    expect(command).not.toHaveBeenCalled();
    title.value = 'Reviewed copy';
    title.dispatchEvent(new Event('input'));
    title.form!.requestSubmit();
    harness.detectChanges();

    expect(command).toHaveBeenCalledExactlyOnceWith('POST', 'events/event/presentations', {
      schedule: { title: 'Reviewed copy', venue: original.presentation.venue,
        startAt: original.presentation.startAt, endAt: original.presentation.endAt },
    });
    expect(root.textContent).toContain('Original presentation');
    expect(root.textContent).toContain('Reviewed copy');
    expect(root.querySelectorAll('[data-testid="aq-edit-presentation"]')).toHaveLength(2);
  });

  it('offers both blank roster templates under management and localizes the download labels', async () => {
    const harness = await RouterTestingHarness.create('/manage/event');
    const roster = harness.routeNativeElement!.querySelector('[aria-labelledby="aq-management-roster"]')!;
    const links = [...roster.querySelectorAll<HTMLAnchorElement>('a[download]')];
    expect(links.map(link => [link.getAttribute('href'), link.download])).toEqual([
      ['aq-templates/presentation-roster.csv', 'presentation-roster.csv'],
      ['aq-templates/presentation-roster-ooxml.zip', 'presentation-roster.xlsx'],
    ]);
    expect(roster.querySelector<HTMLInputElement>('input[type=file]')?.accept).toContain('.csv,.xlsx');
    const i18n = TestBed.inject(I18nService);
    const initialLocale = i18n.locale();
    try {
      i18n.setLocale('en');
      harness.detectChanges();
      expect(links.map(link => link.textContent?.trim())).toEqual(['Download CSV template', 'Download XLSX template']);
      i18n.setLocale('ja');
      harness.detectChanges();
      expect(links.map(link => link.textContent?.trim())).toEqual(['CSVテンプレートをダウンロード', 'XLSXテンプレートをダウンロード']);
      read.mockImplementation(path => path === 'events/event/presentations'
        ? throwError(() => new HttpErrorResponse({ status: 404 })) : readDefault(path));
      harness.routeNativeElement!.querySelector<HTMLButtonElement>('[data-testid="aq-refresh-management"]')!.click();
      harness.detectChanges();
      expect(harness.routeNativeElement!.querySelector('[aria-labelledby="aq-management-roster"]')).toBeNull();
      expect(command).not.toHaveBeenCalled();
    } finally {
      i18n.setLocale(initialLocale);
    }
  });

  it('opens the selected presentation’s participant editor and clears it on event navigation', async () => {
    read.mockImplementation(path => {
      switch (path) {
        case 'events/event/presentations':
          return of({ items: [{ presentation: { id: 'talk', title: 'Selected presentation' }, versionNo: 1 }] });
        case 'presentations/talk/participants':
          return of({ versionNo: 1, assignments: [], pendingPresenters: [] });
        default:
          return readDefault(path);
      }
    });
    const harness = await RouterTestingHarness.create('/manage/event');
    harness.routeNativeElement!.querySelector<HTMLButtonElement>('[data-testid="aq-assign-participants"]')!.click();
    harness.detectChanges();
    expect(harness.routeNativeElement!.querySelector('app-aq-participant-editor')?.textContent).toContain('Selected presentation');
    expect(read).toHaveBeenCalledWith('presentations/talk/participants');
    expect(memberReader).toHaveBeenCalledWith('project');

    await harness.navigateByUrl('/manage/other');
    expect(harness.routeNativeElement!.querySelector('app-aq-participant-editor')).toBeNull();
  });

  it('revalidates the event when participant access is denied and removes the protected workspace on event denial', async () => {
    let revoked = false;
    read.mockImplementation(path => {
      switch (path) {
        case 'events/event/presentations':
          return revoked ? throwError(() => new HttpErrorResponse({ status: 404 }))
            : of({ items: [{ presentation: { id: 'talk', title: 'Previously visible presentation' }, versionNo: 1 }] });
        case 'presentations/talk/participants':
          revoked = true;
          return throwError(() => new HttpErrorResponse({ status: 404 }));
        default:
          return readDefault(path);
      }
    });
    const harness = await RouterTestingHarness.create('/manage/event');
    harness.routeNativeElement!.querySelector<HTMLButtonElement>('[data-testid="aq-assign-participants"]')!.click();
    harness.detectChanges();
    await harness.fixture.whenStable();
    harness.detectChanges();
    expect(read.mock.calls.filter(([path]) => path === 'events/event/presentations')).toHaveLength(2);
    expect(memberReader).not.toHaveBeenCalled();
    expect(harness.routeNativeElement!.textContent).not.toContain('Previously visible presentation');
  });
});
