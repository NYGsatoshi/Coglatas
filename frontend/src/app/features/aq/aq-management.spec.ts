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
  function readDefault(path: string): Observable<unknown> {
    switch (path) {
      case 'events/event/feedback-settings':
      case 'events/other/feedback-settings':
        return of({ versionNo: 1, programCodeState: 'unissued', settings: {
          nameMode: 'anonymous', publicFields: [], programTargets: [], programPublished: false,
          receptionStopped: false, resultsStopped: false, accountBindingAllowed: false, timeZone: 'Asia/Tokyo',
        } });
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
      targets: (i: number) => ({ id: `target-${i}`, presentationId: `presentation-${i}`, versionNo: 1 }),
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

  it('pages server search results without changing an active target and discards stale results', async () => {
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
          return of({ items: [{ id: 'target', campaignId: 'campaign', presentationId: baseline.presentation.id, versionNo: 1 }] });
        default:
          return readDefault(path);
      }
    });
    const harness = await RouterTestingHarness.create('/manage/event');
    select(harness, 'aq-campaign', 'campaign');
    select(harness, 'aq-target', 'target');
    const root = harness.routeNativeElement!;
    const rows = root.querySelector('[data-testid="aq-presentation-list"]')!;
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
    more(harness, 'presentations')!.click();
    harness.detectChanges();
    expect(read).toHaveBeenCalledWith('events/event/presentations', { search: 'Poster', cursor: 'poster-cursor' });
    expect(rows.textContent).toContain('Poster venue');
    expect(root.querySelector<HTMLSelectElement>('[data-testid="aq-target"]')?.value).toBe('target');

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
    const target = { id: 'target-later', campaignId: campaign.id, presentationId: 'talk-later', versionNo: 3 };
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
    expect(root.querySelector('a[href="/aq/surveys/rotated-reference"]')).not.toBeNull();

    more(harness, 'targets')!.click();
    harness.detectChanges();
    expect(root.querySelectorAll('[data-testid="aq-target"] option[value="target-later"]')).toHaveLength(1);
    select(harness, 'aq-target', firstTarget.id);
    expect(root.querySelector('a[href="/aq/surveys/rotated-reference"]')).toBeNull();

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

  it('updates a later presentation using its version and keeps other loaded rows', async () => {
    const first = { presentation: { id: 'first', title: 'Synthetic presentation' }, versionNo: 1 };
    const initial = { presentation: { id: 'later', title: 'Synthetic presentation', venue: 'Second venue',
      startAt: '2026-11-29T15:00:30.123+09:00', endAt: '2026-11-29T16:00:00+09:00' }, versionNo: 4 };
    read.mockImplementation((path, params) => path === 'events/event/presentations'
      ? params?.['cursor'] ? of({ items: [initial] }) : of({ items: [first], nextCursor: 'later' })
      : readDefault(path));
    command.mockReturnValue(of({ presentation: { ...initial.presentation, title: 'Updated presentation', venue: null }, versionNo: 5 }));

    const harness = await RouterTestingHarness.create('/manage/event');
    more(harness, 'presentations')!.click();
    harness.detectChanges();
    const root = harness.routeNativeElement!;
    const editButtons = root.querySelectorAll<HTMLButtonElement>('[data-testid="aq-edit-presentation"]');
    editButtons[1].click();
    harness.detectChanges();

    const title = root.querySelector<HTMLInputElement>('[data-testid="aq-presentation-edit-title"]')!;
    const venue = root.querySelector<HTMLInputElement>('[data-testid="aq-presentation-edit-venue"]')!;
    await harness.fixture.whenStable();
    expect(document.activeElement).toBe(title);
    expect(title.value).toBe('Synthetic presentation');
    expect(venue.value).toBe('Second venue');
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
  it('refreshes the active search after a schedule edit changes membership', async () => {
    const original = { presentation: { id: 'match', title: 'Poster session',
      startAt: '2026-11-29T08:00:00Z', endAt: '2026-11-29T09:00:00Z' }, versionNo: 1 };
    const edited = { presentation: { ...original.presentation, title: 'Opening session' }, versionNo: 2 };
    let saved = false;
    read.mockImplementation((path, params) => path === 'events/event/presentations'
      ? of({ items: params?.['search'] ? (saved ? [] : [original]) : [saved ? edited : original] })
      : readDefault(path));
    command.mockImplementation(() => {
      saved = true;
      return of(edited);
    });

    const harness = await RouterTestingHarness.create('/manage/event');
    const root = harness.routeNativeElement!;
    const input = root.querySelector<HTMLInputElement>('[data-testid="aq-presentation-search"]')!;
    input.value = 'Poster';
    input.dispatchEvent(new Event('input'));
    input.form!.requestSubmit();
    harness.detectChanges();
    root.querySelector<HTMLButtonElement>('[data-testid="aq-edit-presentation"]')!.click();
    harness.detectChanges();
    const title = root.querySelector<HTMLInputElement>('[data-testid="aq-presentation-edit-title"]')!;
    title.value = edited.presentation.title;
    title.dispatchEvent(new Event('input'));
    title.form!.requestSubmit();
    harness.detectChanges();

    expect(read.mock.calls.filter(([path, params]) =>
      path === 'events/event/presentations' && params?.['search'] === 'Poster')).toHaveLength(2);
    expect(root.querySelector('[data-testid="aq-presentation-list"]')?.textContent).not.toContain('Opening session');
    root.querySelector<HTMLButtonElement>('[data-testid="aq-presentation-search-clear"]')!.click();
    harness.detectChanges();
    expect(root.querySelector('[data-testid="aq-presentation-list"]')?.textContent).toContain('Opening session');
  });

  it('duplicates only reviewed schedule fields into a new presentation and preserves the source row', async () => {
    const original = { presentation: { id: 'source', title: 'Original presentation', venue: 'Synthetic venue',
      startAt: '2026-11-29T08:00:30.123+09:00', endAt: '2026-11-29T09:00:00+09:00' }, versionNo: 6,
      participantSettings: { assignments: [{ personRef: 'synthetic-person', role: 'presenter' }] } };
    read.mockImplementation(path => path === 'events/event/presentations' ? of({ items: [original] }) : readDefault(path));
    command.mockReturnValue(of({ presentation: { ...original.presentation, id: 'duplicate', title: 'Reviewed copy' }, versionNo: 1 }));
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
    const target = { id: 'target', campaignId: campaign.id, presentationId: 'presentation', versionNo: 4 };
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
});
