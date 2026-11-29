import { HttpErrorResponse } from '@angular/common/http';
import { TestBed } from '@angular/core/testing';
import { provideRouter } from '@angular/router';
import { RouterTestingHarness } from '@angular/router/testing';
import { Observable, of, Subject, throwError } from 'rxjs';
import { AqApi, SurveyField } from './aq-api';
import { AqManagement } from './aq-management';

describe('AqManagement workspace navigation', () => {
  const fields: SurveyField[] = [
    { fieldKey: 'first', label: 'First', type: 'text', required: true },
    { fieldKey: 'second', label: 'Second', type: 'singleChoice', required: false,
      options: [{ optionKey: 'a', label: 'Option A' }, { optionKey: 'b', label: 'Option B' }] },
  ];
  const command = vi.fn();
  let shareCode = 'a';
  const surveyUrl = () => 'https://example.test/app/aq/surveys/' + shareCode.repeat(64);
  const share = () => of({ title: '発表 A', surveyUrl: surveyUrl(),
    pngBase64: 'iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAQAAAC1HAwCAAAAC0lEQVR42mP8/x8AAwMCAO+aW5kAAAAASUVORK5CYII=' });
  function readDefault(path: string): Observable<unknown> {
    switch (path) {
      case 'events/event/feedback-settings':
      case 'events/other/feedback-settings':
        return of({ versionNo: 1, programCodeState: 'unissued', settings: {
          nameMode: 'anonymous', publicFields: [], programTargets: [], programPublished: false,
          receptionStopped: false, resultsStopped: false, accountBindingAllowed: false, timeZone: 'Asia/Tokyo',
          startAt: '2026-11-29T00:00:00Z', endAt: '2026-11-29T08:00:00Z',
        } });
      case 'events/event/presentations':
        return of({ items: [{ presentation: { id: 'presentation', title: '発表 A' }, versionNo: 1 }] });
      case 'events/event/survey-campaigns':
        return of({ items: [{ id: 'campaign', eventId: 'event', formDefinitionId: 'form', enabled: true, published: true, versionNo: 2,
          responseCapacity: { limit: 5, historyReconciled: true } }] });
      case 'survey-campaigns/campaign/targets':
        return of({ items: [{ id: 'target', campaignId: 'campaign', presentationId: 'presentation', versionNo: 3,
          settings: { enabled: true, resultsStopped: false, receptionStopped: false, requiresConfirmation: false },
          effectiveStartsAt: '2026-11-29T00:00:00Z', effectiveEndsAt: '2026-11-29T08:00:00Z',
          responseCapacity: { limit: null, historyReconciled: false } }] });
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
    shareCode = 'a';
    read.mockReset();
    TestBed.configureTestingModule({
      providers: [
        provideRouter([{ path: 'manage/:eventId', component: AqManagement }]),
        { provide: AqApi, useValue: { read, command, eventScope: () => of({ projectId: 'project' }) } },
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
    expect(root.textContent).toContain('Option A');
    expect(root.textContent).toContain('Option B');
    expect(fields.map(field => field.fieldKey)).toEqual(['first', 'second']);
    expect(command).not.toHaveBeenCalled();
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

    limitControls[0].value = '';
    limitControls[0].form!.dispatchEvent(new Event('submit', { cancelable: true }));
    expect(command).toHaveBeenCalledExactlyOnceWith('PATCH', 'survey-campaigns/campaign', {
      expectedVersionNo: 2, responseCapacity: { limit: null },
    });
  });

  it.each([
    ['この発表の回答受付を停止', 'receptionStopped'],
    ['この発表の結果閲覧を停止', 'resultsStopped'],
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
});
