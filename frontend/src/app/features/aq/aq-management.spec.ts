import { TestBed } from '@angular/core/testing';
import { provideRouter } from '@angular/router';
import { RouterTestingHarness } from '@angular/router/testing';
import { of, Subject } from 'rxjs';
import { AqApi, SurveyField } from './aq-api';
import { AqManagement } from './aq-management';
import { AqQrHistory } from './aq-qr-history';

describe('AqManagement workspace navigation', () => {
  const fields: SurveyField[] = [
    { fieldKey: 'first', label: 'First', type: 'text', required: true },
    { fieldKey: 'second', label: 'Second', type: 'singleChoice', required: false,
      options: [{ optionKey: 'a', label: 'Option A' }, { optionKey: 'b', label: 'Option B' }] },
  ];
  const command = vi.fn();
  const download = vi.fn();
  let shareCode = 'a';
  let programPublished = false;
  const surveyUrl = () => 'https://example.test/app/aq/surveys/' + shareCode.repeat(64);
  const read = vi.fn((path: string, params?: Record<string, string>) => {
    switch (path) {
      case 'events/event/feedback-settings':
        return of({ versionNo: 1, settings: {
          nameMode: 'anonymous', publicFields: [], programTargets: [], programPublished,
          receptionStopped: false, resultsStopped: false, accountBindingAllowed: false, timeZone: 'Asia/Tokyo',
        } });
      case 'events/event/program-code/qr-share':
        return of({ title: 'Event', programUrl: 'https://example.test/app/aq/events/' + 'd'.repeat(64),
          pngBase64: 'iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAQAAAC1HAwCAAAAC0lEQVR42mP8/x8AAwMCAO+aW5kAAAAASUVORK5CYII=' });
      case 'events/event/program-code/qr-history':
        return params?.['cursor']
          ? of({ items: [{ generatedAtUtc: '2026-11-29T00:00:00Z', format: 'svg', outcome: 'generated' }] })
          : of({ items: [{ generatedAtUtc: '2026-11-28T00:00:00Z', format: 'png', outcome: 'generated' }], nextCursor: 'second-page' });
      case 'events/event/presentations':
        return of({ items: [{ presentation: { id: 'presentation', title: '発表 A' }, versionNo: 1 }] });
      case 'events/event/survey-campaigns':
        return of({ items: [{ id: 'campaign', formDefinitionId: 'form', enabled: true, published: true, versionNo: 1 }] });
      case 'survey-campaigns/campaign/targets':
        return of({ items: [{ id: 'target', presentationId: 'presentation', versionNo: 1, settings: { enabled: true, resultsStopped: false } }] });
      case 'survey-campaigns/campaign/qr-share':
        return of({ title: '発表 A', surveyUrl: surveyUrl(),
          pngBase64: 'iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAQAAAC1HAwCAAAAC0lEQVR42mP8/x8AAwMCAO+aW5kAAAAASUVORK5CYII=' });
      case 'forms':
        return of({ items: [{ id: 'form', title: 'Form', versionNo: 1 }] });
      case 'forms/form/versions':
        return of({ items: [{ id: 'version', versionNo: 1, state: 'published' }] });
      case 'forms/form/versions/version':
        return of({ fields });
      default:
        return of({ items: [] });
    }
  });

  beforeEach(() => {
    command.mockReset();
    download.mockReset();
    shareCode = 'a';
    programPublished = false;
    read.mockClear();
    TestBed.configureTestingModule({
      providers: [
        provideRouter([{ path: 'manage/:eventId', component: AqManagement }]),
        { provide: AqApi, useValue: { read, command, download, eventScope: () => of({ projectId: 'project' }) } },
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

  it('restores the published program QR from the server on opening Event management', async () => {
    programPublished = true;
    const harness = await RouterTestingHarness.create('/manage/event');
    await harness.fixture.whenStable();
    harness.detectChanges();
    const root = harness.routeNativeElement as HTMLElement;
    const reception = root.querySelector('#aq-management-reception')?.closest('section');
    expect(read).toHaveBeenCalledWith('events/event/program-code/qr-share');
    expect(reception?.querySelector<HTMLInputElement>('app-aq-qr-share input[type=url]')?.value)
      .toBe('https://example.test/app/aq/events/' + 'd'.repeat(64));
    expect(reception?.querySelector('app-aq-qr-share [aria-labelledby="aq-program-qr-share-heading"]')).not.toBeNull();
    expect(command).not.toHaveBeenCalled();
  });

  it('opens history on demand and pages an unpublished program through its authorized route', async () => {
    const harness = await RouterTestingHarness.create('/manage/event');
    const root = harness.routeNativeElement as HTMLElement;
    const history = root.querySelector('app-aq-qr-history')!;
    const button = (text: string) => Array.from(history.querySelectorAll('button')).find(item => item.textContent?.trim() === text)!;
    const path = 'events/event/program-code/qr-history';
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

  it('downloads the campaign batch in the selected print layout without a target filter', async () => {
    download.mockReturnValue(of(new Blob(['%PDF-1.4'], { type: 'application/pdf' })));
    const click = vi.spyOn(HTMLAnchorElement.prototype, 'click').mockImplementation(() => undefined);
    const harness = await RouterTestingHarness.create('/manage/event');
    const root = harness.routeNativeElement as HTMLElement;
    const distribution = root.querySelector('#aq-management-distribution')!.closest('section')!;
    const campaign = distribution.querySelector('select')!;
    campaign.value = 'campaign';
    campaign.dispatchEvent(new Event('change'));
    harness.detectChanges();
    const layout = Array.from(distribution.querySelectorAll('select')).find(select =>
      Array.from(select.options).some(option => option.value === 'poster'))!;
    const batch = Array.from(distribution.querySelectorAll('button')).find(button => button.textContent?.trim() === '一括印刷用PDF')!;
    try {
      expect(layout.value).toBe('compact');
      batch.click();
      expect(download).toHaveBeenLastCalledWith('survey-campaigns/campaign/qr-export', { format: 'pdf' });
      layout.value = 'poster';
      batch.click();
      expect(download).toHaveBeenLastCalledWith('survey-campaigns/campaign/qr-export', { format: 'pdf', layout: 'poster' });
      expect(click).toHaveBeenCalledTimes(2);
    } finally {
      click.mockRestore();
    }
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
    active.next({ items: [generated('pdf')] });
    fixture.detectChanges();
    expect(root.textContent).toContain('PDF');
    expect(button('最初のページ')).toBeUndefined();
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
    expect(command).toHaveBeenCalledWith('POST', 'survey-targets/target/public-code/rotate', { expectedVersionNo: 1 });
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

});
