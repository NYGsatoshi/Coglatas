import { TestBed } from '@angular/core/testing';
import { provideRouter } from '@angular/router';
import { RouterTestingHarness } from '@angular/router/testing';
import { of, throwError } from 'rxjs';
import { AqApi, SurveyField } from './aq-api';
import { AqManagement } from './aq-management';

describe('AqManagement workspace navigation', () => {
  const fields: SurveyField[] = [
    { fieldKey: 'first', label: 'First', type: 'text', required: true },
    { fieldKey: 'second', label: 'Second', type: 'singleChoice', required: false,
      options: [{ optionKey: 'a', label: 'Option A' }, { optionKey: 'b', label: 'Option B' }] },
  ];
  const command = vi.fn();
  const read = vi.fn((path: string) => {
    switch (path) {
      case 'events/event/feedback-settings':
        return of({ versionNo: 1, programCodeState: 'unissued', settings: {
          nameMode: 'anonymous', publicFields: [], programTargets: [], programPublished: false,
          receptionStopped: false, resultsStopped: false, accountBindingAllowed: false, timeZone: 'Asia/Tokyo',
          startAt: '2026-11-29T00:00:00Z', endAt: '2026-11-29T08:00:00Z',
        } });
      case 'forms':
        return of({ items: [{ id: 'form', title: 'Form', versionNo: 1 }] });
      case 'forms/form/versions':
        return of({ items: [{ id: 'version', versionNo: 1, state: 'published' }] });
      case 'forms/form/versions/version':
        return of({ fields });
      case 'events/event/survey-campaigns':
        return of({ items: [{ id: 'campaign', formDefinitionId: 'form', enabled: true, published: true, versionNo: 2,
          responseCapacity: { limit: 5, historyReconciled: true } }] });
      case 'events/event/presentations':
        return of({ items: [
          { presentation: { id: 'presentation', title: 'Scoped presentation' }, versionNo: 1 },
          { presentation: { id: 'denied', title: 'Restricted presentation' }, versionNo: 1 },
        ] });
      case 'presentations/presentation/feedback-settings':
        return of({ resultsStopped: false, effectiveResultsStopped: true, versionNo: 7 });
      case 'presentations/denied/feedback-settings':
        return throwError(() => ({ httpStatus: 404 }));
      case 'survey-campaigns/campaign/targets':
        return of({ items: [{ id: 'target', presentationId: 'presentation', versionNo: 3,
          settings: { enabled: true, resultsStopped: false, receptionStopped: false, requiresConfirmation: false },
          effectiveStartsAt: '2026-11-29T00:00:00Z', effectiveEndsAt: '2026-11-29T08:00:00Z',
          responseCapacity: { limit: null, historyReconciled: false } }] });
      default:
        return of({ items: [] });
    }
  });

  beforeEach(() => {
    command.mockClear();
    read.mockClear();
    TestBed.configureTestingModule({
      providers: [
        provideRouter([{ path: 'manage/:eventId', component: AqManagement }]),
        { provide: AqApi, useValue: { read, command, eventScope: () => of({ projectId: 'project' }) } },
      ],
    });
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

  it('reorders the local question draft while retaining labels, options and stable field identities until publication', async () => {
    const harness = await RouterTestingHarness.create('/manage/event');
    const root = harness.routeNativeElement as HTMLElement;
    function select(testId: string, value: string) {
      const control = root.querySelector<HTMLSelectElement>('[data-testid="' + testId + '"]')!;
      control.value = value;
      control.dispatchEvent(new Event('change'));
      harness.detectChanges();
    }
    select('aq-common-form', 'form');
    select('aq-form-version', 'version');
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
    command.mockReturnValue(of({ resultsStopped: true, effectiveResultsStopped: true, versionNo: 8 }));
    const harness = await RouterTestingHarness.create('/manage/event');
    const root = harness.routeNativeElement as HTMLElement;
    const selection = root.querySelector<HTMLSelectElement>('option[value="denied"]')!.parentElement as HTMLSelectElement;
    const panel = selection.closest('.aq-panel')!;
    const select = (id: string) => {
      selection.value = id;
      selection.dispatchEvent(new Event('change'));
      harness.detectChanges();
    };
    const action = (label: string) => [...panel.querySelectorAll<HTMLButtonElement>('button')]
      .find(button => button.textContent?.includes(label));

    select('presentation');
    expect(panel.textContent).toContain('イベント全体の停止が適用されています');
    action('発表全体の結果閲覧を停止')!.click();
    harness.detectChanges();
    expect(command).toHaveBeenCalledExactlyOnceWith('PATCH', 'presentations/presentation/feedback-settings', {
      expectedVersionNo: 7, resultsStopped: true,
    });
    expect(action('発表全体の結果閲覧を再開')).toBeDefined();

    select('denied');
    expect(panel.querySelector('[role="alert"]')?.textContent).toContain('結果閲覧設定を確認できませんでした');
    expect(action('発表全体の結果閲覧を再開')).toBeUndefined();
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
