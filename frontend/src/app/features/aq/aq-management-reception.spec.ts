import { provideHttpClient, withInterceptors } from '@angular/common/http';
import { HttpTestingController, provideHttpClientTesting } from '@angular/common/http/testing';
import { TestBed } from '@angular/core/testing';
import { provideRouter } from '@angular/router';
import { RouterTestingHarness } from '@angular/router/testing';
import { of } from 'rxjs';
import { AuthSessionFacade } from '../../core/auth/auth-session.facade';
import { authSessionInterceptor } from '../../core/auth/auth-session.interceptor';
import { CsrfTokenService } from '../../core/auth/csrf-token.service';
import { RealtimeFacade } from '../../core/realtime/realtime.facade';
import { AqManagement } from './aq-management';

describe('AqManagement reception initialization', () => {
  const eventPath = '/api/v1/core/events/event';
  const settingsPath = eventPath + '/feedback-settings';
  const notFound = { status: 404, statusText: 'Not Found' };

  beforeEach(() => {
    TestBed.configureTestingModule({
      providers: [
        provideRouter([{ path: 'manage/:eventId', component: AqManagement }]),
        provideHttpClient(withInterceptors([authSessionInterceptor])),
        provideHttpClientTesting(),
        { provide: RealtimeFacade, useValue: { registerCatchUp: () => () => {} } },
        { provide: AuthSessionFacade, useValue: { csrfCacheKey: () => 'synthetic-organizer' } },
        { provide: CsrfTokenService, useValue: {
          ensureToken: () => of({ headerName: 'X-CSRF-TOKEN', token: 'synthetic-token' }),
        } },
      ],
    });
  });

  afterEach(() => TestBed.inject(HttpTestingController).verify());

  function flushManagementLists(writable: boolean): void {
    const http = TestBed.inject(HttpTestingController);
    const presentations = http.expectOne({ method: 'GET', url: eventPath + '/presentations' });
    const campaigns = http.expectOne({ method: 'GET', url: eventPath + '/survey-campaigns' });
    const approvals = http.expectOne({ method: 'GET', url: eventPath + '/feedback-invitations/approval-queue' });
    const forms = http.expectOne(request =>
      request.method === 'GET' && request.url === '/api/v1/core/forms' && request.params.get('eventId') === 'event');
    http.expectOne({ method: 'GET', url: '/api/events/event' }).flush({ projectId: 'project' });
    for (const list of [campaigns, presentations, approvals, forms]) {
      if (list.cancelled) continue;
      if (writable) list.flush({ data: { items: [] } });
      else list.flush({ error: 'NotFound' }, notFound);
    }
  }

  function enterValue(input: HTMLInputElement, value: string): void {
    input.value = value;
    input.dispatchEvent(new Event('input'));
  }

  it('initializes the reception window for an authorized organizer and reloads its controls', async () => {
    const harness = await RouterTestingHarness.create('/manage/event');
    const http = TestBed.inject(HttpTestingController);
    http.expectOne({ method: 'GET', url: settingsPath }).flush({ error: 'NotFound' }, notFound);
    flushManagementLists(true);
    harness.detectChanges();

    const root = harness.routeNativeElement!;
    const form = root.querySelector<HTMLFormElement>('h2 + form')!;
    const inputs = form.querySelectorAll<HTMLInputElement>('input[type="text"]');
    expect(inputs).toHaveLength(3);
    const [start, end, zone] = inputs;
    const startAt = '2026-11-29T08:00:00+09:00';
    const endAt = '2026-11-29T09:30:00+09:00';
    enterValue(start, startAt);
    enterValue(end, endAt);
    enterValue(zone, 'Asia/Tokyo');
    form.requestSubmit();

    const patch = http.expectOne({ method: 'PATCH', url: settingsPath });
    expect(patch.request.headers.get('X-CSRF-TOKEN')).toBe('synthetic-token');
    expect(patch.request.withCredentials).toBe(true);
    expect(patch.request.body).toEqual({
      expectedVersionNo: 1, startAt, endAt,
      timeZone: 'Asia/Tokyo',
      publicFields: ['title', 'time', 'venue', 'timeZone'],
    });
    const initialized = {
      versionNo: 2, programCodeState: 'unissued',
      settings: {
        startAt: new Date(startAt).toISOString(), endAt: new Date(endAt).toISOString(),
        timeZone: 'Asia/Tokyo', nameMode: 'anonymous',
        publicFields: ['title', 'time', 'venue', 'timeZone'], programTargets: [],
        programPublished: false, receptionStopped: false, resultsStopped: false, accountBindingAllowed: false,
      },
    };
    patch.flush({ data: initialized });
    http.expectOne({ method: 'GET', url: settingsPath }).flush({ data: initialized });
    flushManagementLists(true);
    harness.detectChanges();

    expect(root.textContent).not.toContain('受付の初期設定');
    expect(root.querySelector('#aq-management-reception')).not.toBeNull();
    expect(root.querySelector('[role="alert"]')).toBeNull();
  });

  it('keeps reception setup unavailable when management scope is denied', async () => {
    const harness = await RouterTestingHarness.create('/manage/event');
    const http = TestBed.inject(HttpTestingController);
    http.expectOne({ method: 'GET', url: settingsPath }).flush({ error: 'NotFound' }, notFound);
    flushManagementLists(false);
    harness.detectChanges();

    const root = harness.routeNativeElement!;
    expect(root.textContent).not.toContain('受付の初期設定');
    expect(root.querySelector('#aq-management-reception')).toBeNull();
    expect(root.querySelector('[role="alert"]')).not.toBeNull();
    http.expectNone({ method: 'PATCH', url: settingsPath });
  });
});
