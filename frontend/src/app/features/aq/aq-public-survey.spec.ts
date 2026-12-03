import { provideHttpClient } from '@angular/common/http';
import { HttpTestingController, provideHttpClientTesting } from '@angular/common/http/testing';
import { TestBed } from '@angular/core/testing';
import { ActivatedRoute, ParamMap, convertToParamMap } from '@angular/router';
import { BehaviorSubject } from 'rxjs';
import { I18nService } from '../../core/i18n/i18n.service';
import { PublicSurvey } from './aq-api';
import { AQ_PUBLIC_COPY } from './aq-public-copy';
import { AqPublicSurvey } from './aq-public-survey';

const survey: PublicSurvey = {
  title: '発表アンケート',
  versionRef: 'published-version',
  schemaDigest: '0'.repeat(64),
  fields: [{ fieldKey: 'feedback', label: '感想', required: true, type: 'text' }],
  nameMode: 'anonymous',
  accountOptInAvailable: false,
  receptionState: 'open',
  localMarkerKey: 'fixture-marker',
  notice: '公開アンケートです。',
};
const choiceOrderStorageKey = 'coglatas.aq.order.' + JSON.stringify([survey.localMarkerKey, survey.versionRef]);

describe('AqPublicSurvey', () => {
  let route: BehaviorSubject<ParamMap>;

  beforeEach(() => {
    route = new BehaviorSubject(convertToParamMap({ code: 'survey-code' }));
    TestBed.configureTestingModule({
      imports: [AqPublicSurvey],
      providers: [
        provideHttpClient(),
        provideHttpClientTesting(),
        { provide: ActivatedRoute, useValue: { paramMap: route } },
      ],
    });
    TestBed.inject(I18nService).setLocale('ja');
  });

  afterEach(() => {
    TestBed.inject(HttpTestingController).verify();
    localStorage.removeItem('coglatas.aq.submitted.fixture-marker');
    sessionStorage.removeItem(choiceOrderStorageKey);
    TestBed.resetTestingModule();
  });

  it('submits an anonymous answer with antiforgery and records a marker after the receipt', () => {
    const fixture = TestBed.createComponent(AqPublicSurvey);
    const http = TestBed.inject(HttpTestingController);
    http.expectOne('/api/v1/public/surveys/survey-code').flush({ data: survey });
    fixture.detectChanges();
    const form = fixture.nativeElement.querySelector('form') as HTMLFormElement;
    const answer = form.querySelector('textarea')!;
    answer.value = '合成データ';
    answer.dispatchEvent(new Event('input'));
    form.dispatchEvent(new Event('submit', { cancelable: true }));

    http.expectOne('/api/security/csrf-token').flush({ token: 'test-token', headerName: 'X-CSRF-Token' });
    const request = http.expectOne('/api/v1/public/surveys/survey-code/submissions');
    expect(request.request.body).toEqual({
      versionRef: survey.versionRef, schemaDigest: survey.schemaDigest,
      answers: [{ fieldKey: 'feedback', value: '合成データ' }],
    });
    expect(request.request.headers.get('X-CSRF-Token')).toBe('test-token');
    expect(request.request.headers.get('Idempotency-Key')).toMatch(/^[0-9a-f-]{36}$/);
    expect(localStorage.getItem('coglatas.aq.submitted.fixture-marker')).toBeNull();
    request.flush({ data: { accepted: true } }, { status: 201, statusText: 'Created' });
    fixture.detectChanges();
    expect(fixture.nativeElement.textContent).toContain('視聴者向けフォームの回答を受け付けました');
    expect(localStorage.getItem('coglatas.aq.submitted.fixture-marker')).toBe('1');
    expect(sessionStorage.getItem(choiceOrderStorageKey)).toBeNull();
  });

  it('renders the published description through the same safe elements as the preview', () => {
    const fixture = TestBed.createComponent(AqPublicSurvey);
    const root = fixture.nativeElement as HTMLElement;
    const http = TestBed.inject(HttpTestingController);
    http.expectOne('/api/v1/public/surveys/survey-code').flush({ data: {
      ...survey,
      descriptionMarkdown: '**公開のお知らせ**\n- [Details](https://example.test)\n\n![unsafe](https://example.test/image)\n<iframe>',
    } });
    fixture.detectChanges();

    const description = root.querySelector('app-aq-description')!;
    expect(description.querySelector('strong')?.textContent).toBe('公開のお知らせ');
    expect(description.querySelector('li a')?.getAttribute('href')).toBe('https://example.test/');
    expect(description.querySelector('img, iframe')).toBeNull();
    expect(root.querySelector('form textarea')).toBeTruthy();

    route.next(convertToParamMap({ code: 'legacy' }));
    http.expectOne('/api/v1/public/surveys/legacy').flush({ data: survey });
    fixture.detectChanges();
    expect(root.querySelector('app-aq-description')).toBeNull();
  });

  it('renders pinned theme tokens and clears the appearance on a legacy form', () => {
    const fixture = TestBed.createComponent(AqPublicSurvey);
    const root = fixture.nativeElement as HTMLElement;
    const http = TestBed.inject(HttpTestingController);
    http.expectOne('/api/v1/public/surveys/survey-code').flush({ data: {
      ...survey,
      theme: { background: '#FFFFFF', text: '#29374C', actionBackground: '#087B65', actionText: '#F0F4FA',
        font: 'coglatas', radius: 'medium', spacing: 'spacious' },
    } });
    fixture.detectChanges();

    const page = root.querySelector('main')!;
    expect(page.classList.contains('aq-themed')).toBe(true);
    expect(page.style.getPropertyValue('--coglatas-color-action-primary-fill')).toBe('#087B65');
    expect(page.style.getPropertyValue('--aq-theme-spacing')).toBe('var(--coglatas-space-5)');

    route.next(convertToParamMap({ code: 'legacy' }));
    http.expectOne('/api/v1/public/surveys/legacy').flush({ data: survey });
    fixture.detectChanges();
    expect(page.classList.contains('aq-themed')).toBe(false);
    expect(page.style.getPropertyValue('--coglatas-color-action-primary-fill')).toBe('');
  });

  it('requires an explicit reload and a fresh answer after the publication changes', () => {
    const fixture = TestBed.createComponent(AqPublicSurvey);
    const root = fixture.nativeElement as HTMLElement;
    const http = TestBed.inject(HttpTestingController);
    const route = '/api/v1/public/surveys/survey-code';
    http.expectOne(route).flush({ data: survey });
    fixture.detectChanges();

    const oldAnswer = root.querySelector('textarea')!;
    oldAnswer.value = 'Answer for the prior publication';
    oldAnswer.dispatchEvent(new Event('input'));
    root.querySelector('form')!.dispatchEvent(new Event('submit', { cancelable: true }));
    http.expectOne('/api/security/csrf-token').flush({ token: 'test-token', headerName: 'X-CSRF-Token' });
    http.expectOne(route + '/submissions').flush(
      { error: { code: 'InvalidStateTransition', target: 'publicationChanged' } },
      { status: 409, statusText: 'Conflict' },
    );
    fixture.detectChanges();
    expect(root.querySelector('form')).toBeNull();
    expect(root.querySelector('[role="alert"]')?.textContent).toContain(AQ_PUBLIC_COPY.ja.formChanged);
    http.expectNone(route);

    const reload = Array.from(root.querySelectorAll('button')).find(button =>
      button.textContent?.trim() === AQ_PUBLIC_COPY.ja.retryLoad)!;
    reload.click();
    http.expectOne(route).flush({ data: { ...survey, versionRef: 'replacement-version' } });
    fixture.detectChanges();
    expect(root.querySelector('textarea')?.value).toBe('');
    expect(root.querySelector('[role="alert"]')?.textContent).toContain(AQ_PUBLIC_COPY.ja.formChanged);
    http.expectNone(route + '/submissions');
  });

  it('reuses the published choice order across reload and submits the original option key', async () => {
    sessionStorage.setItem(choiceOrderStorageKey, '00000000-0000-4000-8000-000000000001');
    const offered: PublicSurvey = {
      ...survey,
      requiresConfirmation: true,
      fields: [{
        fieldKey: 'rating-choice', label: 'Choose a view', required: true, type: 'singleChoice',
        options: [
          { optionKey: 'river', label: 'River' },
          { optionKey: 'sky', label: 'Sky' },
          { optionKey: 'forest', label: 'Forest' },
        ],
        constraints: { choiceOrderVersion: 1 },
      }],
    };
    const http = TestBed.inject(HttpTestingController);
    async function loadPublishedForm() {
      const fixture = TestBed.createComponent(AqPublicSurvey);
      http.expectOne('/api/v1/public/surveys/survey-code').flush({ data: offered });
      await vi.waitFor(() => {
        fixture.detectChanges();
        const root = fixture.nativeElement as HTMLElement;
        expect(Array.from(root.querySelectorAll('label:has(input[type=radio])'), label => label.textContent?.trim()))
          .toEqual(['Sky', 'River', 'Forest']);
      });
      return fixture;
    }

    const first = await loadPublishedForm();
    first.destroy();
    const reloaded = await loadPublishedForm();
    const root = reloaded.nativeElement as HTMLElement;
    root.querySelector<HTMLInputElement>('input[type=radio]')!.click();
    root.querySelector('form')!.dispatchEvent(new Event('submit', { cancelable: true }));
    reloaded.detectChanges();
    const review = root.querySelector('[aria-labelledby="aq-review-title"]')!;
    expect(review.textContent).toContain('Sky');
    http.expectNone('/api/security/csrf-token');
    review.querySelectorAll('button')[1].click();
    http.expectOne('/api/v1/public/surveys/survey-code').flush({ data: offered });
    http.expectOne('/api/security/csrf-token').flush({ token: 'test-token' });
    const submitted = http.expectOne('/api/v1/public/surveys/survey-code/submissions');
    expect(submitted.request.body).toEqual({
      versionRef: survey.versionRef, schemaDigest: survey.schemaDigest,
      answers: [{ fieldKey: 'rating-choice', value: 'sky' }],
    });
    submitted.flush({ data: { requestId: 'receipt' } }, { status: 201, statusText: 'Created' });
  });

  it('counts entered questions without treating false, zero or cleared choices as the same value', () => {
    const fixture = TestBed.createComponent(AqPublicSurvey);
    const http = TestBed.inject(HttpTestingController);
    http.expectOne('/api/v1/public/surveys/survey-code').flush({
      data: {
        ...survey,
        fields: [
          ...survey.fields,
          { fieldKey: 'boolean', label: 'Boolean', type: 'boolean', required: false },
          { fieldKey: 'number', label: 'Number', type: 'number', required: false },
          { fieldKey: 'choices', label: 'Choices', type: 'multipleChoice', required: false,
            options: [{ optionKey: 'first', label: 'First' }] },
        ],
      },
    });
    fixture.detectChanges();
    const root = fixture.nativeElement as HTMLElement;
    const progress = root.querySelector('progress')!;
    const answer = root.querySelector('textarea')!;
    const number = root.querySelector<HTMLInputElement>('input[type="number"]')!;
    const choice = root.querySelector<HTMLInputElement>('input[type="checkbox"]')!;
    expect(progress.max).toBe(4);
    expect(progress.value).toBe(0);
    answer.value = '  ';
    answer.dispatchEvent(new Event('input'));
    root.querySelectorAll<HTMLInputElement>('input[type="radio"]')[1].click();
    number.value = '0';
    number.dispatchEvent(new Event('input'));
    choice.click();
    fixture.detectChanges();
    expect(progress.value).toBe(3);
    choice.click();
    number.value = '';
    number.dispatchEvent(new Event('input'));
    fixture.detectChanges();
    expect(progress.value).toBe(1);
    http.expectNone(request => request.method === 'POST');
  });

  it('switches the public interface to English without losing an in-progress answer', () => {
    const i18n = TestBed.inject(I18nService);
    const originalLocale = i18n.locale();
    const fixture = TestBed.createComponent(AqPublicSurvey);
    const http = TestBed.inject(HttpTestingController);
    http.expectOne('/api/v1/public/surveys/survey-code').flush({ data: survey });
    fixture.detectChanges();
    try {
      const root = fixture.nativeElement as HTMLElement;
      const select = root.querySelector<HTMLSelectElement>('app-aq-public-language select')!;
      const answer = root.querySelector('textarea')!;
      answer.value = 'Draft answer';
      answer.dispatchEvent(new Event('input'));
      select.value = 'en';
      select.dispatchEvent(new Event('change'));
      fixture.detectChanges();

      expect(root.querySelector('main')?.lang).toBe('en');
      expect(root.querySelector('h1')?.textContent).toBe(survey.title);
      expect(root.querySelector('.aq-notice')?.textContent).toBe(survey.notice);
      expect(root.querySelector('[type=submit]')?.textContent).toBe('Submit');
      expect(root.querySelector('textarea')?.value).toBe('Draft answer');
      expect(root.querySelector('progress')?.value).toBe(1);
      expect(localStorage.getItem('coglatas.aq.submitted.fixture-marker')).toBeNull();

      select.value = 'ja';
      select.dispatchEvent(new Event('change'));
      fixture.detectChanges();
      expect(root.querySelector('main')?.lang).toBe('ja');
      expect(root.querySelector('[type=submit]')?.textContent).toBe('送信');
      http.expectNone('/api/v1/public/surveys/survey-code');
    } finally {
      i18n.setLocale(originalLocale);
      fixture.detectChanges();
    }
  });

  it('renders versioned translations with per-label fallback and submits stable keys after switching', () => {
    const i18n = TestBed.inject(I18nService);
    const originalLocale = i18n.locale();
    i18n.setLocale('ja');
    const fixture = TestBed.createComponent(AqPublicSurvey);
    const http = TestBed.inject(HttpTestingController);
    const translated: PublicSurvey = {
      ...survey,
      requiresConfirmation: true,
      fields: [{
        fieldKey: 'translated', label: 'Default question', type: 'singleChoice', required: true,
        constraints: { labelTranslations: { ja: '選択してください', en: 'Select an option' } },
        options: [
          { optionKey: 'sky', label: '空', labelTranslations: { en: 'Sky' } },
          { optionKey: 'river', label: '川' },
        ],
      }],
    };
    http.expectOne('/api/v1/public/surveys/survey-code').flush({ data: translated });
    fixture.detectChanges();

    try {
      const root = fixture.nativeElement as HTMLElement;
      const group = root.querySelector('app-aq-survey-question > fieldset')!;
      const legend = group.querySelector(':scope > legend');
      expect(legend).toBe(group.firstElementChild);
      expect(legend?.textContent).toContain('選択してください');
      const selected = group.querySelector<HTMLInputElement>('input[type=radio]')!;
      selected.click();
      expect(selected.labels?.[0].textContent).toContain('空');
      const language = root.querySelector<HTMLSelectElement>('app-aq-public-language select')!;
      language.value = 'en';
      language.dispatchEvent(new Event('change'));
      fixture.detectChanges();

      expect(legend?.textContent).toContain('Select an option');
      expect(selected.checked).toBe(true);
      expect(selected.labels?.[0].textContent).toContain('Sky');
      expect(root.querySelectorAll<HTMLInputElement>('input[type=radio]')[1].labels?.[0].textContent).toContain('川');
      http.expectNone('/api/v1/public/surveys/survey-code');
      root.querySelector('form')!.dispatchEvent(new Event('submit', { cancelable: true }));
      fixture.detectChanges();
      const review = root.querySelector('[aria-labelledby="aq-review-title"]')!;
      expect(review.textContent).toContain('Select an option');
      expect(review.textContent).toContain('Sky');
      http.expectNone('/api/security/csrf-token');
      review.querySelectorAll('button')[1].click();
      http.expectOne('/api/v1/public/surveys/survey-code').flush({ data: translated });
      http.expectOne('/api/security/csrf-token').flush({ token: 'test-token' });
      const submission = http.expectOne('/api/v1/public/surveys/survey-code/submissions');
      expect(submission.request.body).toEqual({
        versionRef: survey.versionRef, schemaDigest: survey.schemaDigest,
        answers: [{ fieldKey: 'translated', value: 'sky' }],
      });
      submission.flush({ data: { requestId: 'receipt' } }, { status: 201, statusText: 'Created' });
    } finally {
      i18n.setLocale(originalLocale);
    }
  });

  it.each([
    ['anonymous', 'anonymousNotice'],
    ['optionalName', 'namedNotice'],
    ['requiredName', 'namedNotice'],
  ] as const)('localizes the platform privacy notice in the %s flow', (nameMode, noticeKey) => {
    const i18n = TestBed.inject(I18nService);
    const originalLocale = i18n.locale();
    const fixture = TestBed.createComponent(AqPublicSurvey);
    TestBed.inject(HttpTestingController).expectOne('/api/v1/public/surveys/survey-code')
      .flush({ data: { ...survey, nameMode, notice: AQ_PUBLIC_COPY.ja[noticeKey] } });
    try {
      i18n.setLocale('en');
      fixture.detectChanges();
      const notice = fixture.nativeElement.querySelector('.aq-notice') as HTMLElement;
      expect(notice.textContent).toBe(AQ_PUBLIC_COPY.en[noticeKey]);
      expect(notice.textContent).toContain('Keep personal information out of written responses.');
      i18n.setLocale('ja');
      fixture.detectChanges();
      expect(notice.textContent).toBe(AQ_PUBLIC_COPY.ja[noticeKey]);
    } finally {
      i18n.setLocale(originalLocale);
      fixture.detectChanges();
    }
  });

  it('retains the same intent after connection failure and language change', () => {
    const fixture = TestBed.createComponent(AqPublicSurvey);
    const http = TestBed.inject(HttpTestingController);
    http.expectOne('/api/v1/public/surveys/survey-code').flush({ data: survey });
    fixture.detectChanges();
    const form = fixture.nativeElement.querySelector('form') as HTMLFormElement;
    const answer = form.querySelector('textarea')!;
    answer.value = '再試行するデータ';
    answer.dispatchEvent(new Event('input'));
    form.dispatchEvent(new Event('submit', { cancelable: true }));
    http.expectOne('/api/security/csrf-token').flush({ token: 'test-token' });
    const first = http.expectOne('/api/v1/public/surveys/survey-code/submissions');
    first.error(new ProgressEvent('error'));
    fixture.detectChanges();
    expect(localStorage.getItem('coglatas.aq.submitted.fixture-marker')).toBeNull();
    const i18n = TestBed.inject(I18nService);
    const originalLocale = i18n.locale();
    try {
      const select = fixture.nativeElement.querySelector('app-aq-public-language select') as HTMLSelectElement;
      select.value = 'en';
      select.dispatchEvent(new Event('change'));
      fixture.detectChanges();
      const retry = Array.from(fixture.nativeElement.querySelectorAll('button') as NodeListOf<HTMLButtonElement>)
        .find(button => button.textContent?.includes('Retry with the same answers'));
      expect(retry).toBeDefined();
      retry!.click();
      const second = http.expectOne('/api/v1/public/surveys/survey-code/submissions');
      expect(second.request.headers.get('Idempotency-Key')).toBe(first.request.headers.get('Idempotency-Key'));
      expect(second.request.body).toEqual(first.request.body);
      second.flush({ data: { accepted: true } }, { status: 201, statusText: 'Created' });
    } finally {
      i18n.setLocale(originalLocale);
      fixture.detectChanges();
    }
  });

  const replacementCode = 'a'.repeat(64);
  const replacementRoute = '/api/v1/public/surveys/' + replacementCode;

  function beginPendingAttempt() {
    const fixture = TestBed.createComponent(AqPublicSurvey);
    const http = TestBed.inject(HttpTestingController);
    http.expectOne('/api/v1/public/surveys/survey-code').flush({ data: survey });
    fixture.detectChanges();
    const root = fixture.nativeElement as HTMLElement;
    const form = root.querySelector('form')!;
    const answer = form.querySelector('textarea')!;
    answer.value = 'Synthetic answer for replacement retry';
    answer.dispatchEvent(new Event('input'));
    form.dispatchEvent(new Event('submit', { cancelable: true }));
    http.expectOne('/api/security/csrf-token').flush({ token: 'test-token' });
    const original = http.expectOne('/api/v1/public/surveys/survey-code/submissions');
    original.error(new ProgressEvent('error'));
    fixture.detectChanges();
    function retryReplacement(link: string) {
      const input = root.querySelector<HTMLInputElement>('input[name="replacementLink"]')!;
      input.value = link;
      input.form!.dispatchEvent(new Event('submit', { cancelable: true }));
    }
    return { fixture, root, http, original, retryReplacement };
  }

  it('retries through a verified replacement on the same target using the original attempt', () => {
    const { fixture, root, http, original, retryReplacement } = beginPendingAttempt();
    retryReplacement('/app/aq/surveys/' + replacementCode);
    const check = http.expectOne(replacementRoute);
    http.expectNone(replacementRoute + '/submissions');
    check.flush({ data: { ...survey, receptionState: 'closed', versionRef: 'new-version', schemaDigest: '1'.repeat(64) } });
    const replay = http.expectOne(replacementRoute + '/submissions');
    expect(replay.request.body).toEqual(original.request.body);
    expect(replay.request.headers.get('Idempotency-Key')).toBe(original.request.headers.get('Idempotency-Key'));
    replay.error(new ProgressEvent('error'));
    fixture.detectChanges();

    const retry = Array.from(root.querySelectorAll('button')).find(button =>
      button.textContent?.trim() === AQ_PUBLIC_COPY.ja.retrySubmit);
    expect(retry).toBeDefined();
    retry!.click();
    const retried = http.expectOne(replacementRoute + '/submissions');
    expect(retried.request.body).toEqual(original.request.body);
    expect(retried.request.headers.get('Idempotency-Key')).toBe(original.request.headers.get('Idempotency-Key'));
    retried.flush({ data: { accepted: true } }, { status: 201, statusText: 'Created' });
    fixture.detectChanges();
    expect(root.textContent).toContain(AQ_PUBLIC_COPY.ja.accepted);
  });

  it.each(['other-target-marker', ''])('never sends the pending response when the replacement marker is %j', localMarkerKey => {
    const { fixture, root, http, retryReplacement } = beginPendingAttempt();
    retryReplacement('/app/aq/surveys/' + replacementCode);
    http.expectOne(replacementRoute).flush({ data: { ...survey, localMarkerKey } });
    fixture.detectChanges();
    http.expectNone(request => request.method === 'POST');
    expect(root.textContent).toContain(AQ_PUBLIC_COPY.ja.replacementMismatch);
    expect(root.querySelector('input[name="replacementLink"]')).toBeNull();
  });

  it('does not send a response after a revoked or foreign replacement link', () => {
    const { fixture, root, http, retryReplacement } = beginPendingAttempt();
    retryReplacement('https://example.test/app/aq/surveys/' + replacementCode);
    http.expectNone(replacementRoute);
    retryReplacement('/app/aq/surveys/' + replacementCode);
    http.expectOne(replacementRoute).flush({}, { status: 404, statusText: 'Not Found' });
    fixture.detectChanges();
    http.expectNone(request => request.method === 'POST');
    expect(root.textContent).toContain(AQ_PUBLIC_COPY.ja.replacementUnavailable);
  });

  it('ignores a successful replacement lookup after survey navigation', () => {
    const { fixture, root, http, retryReplacement } = beginPendingAttempt();
    retryReplacement('/app/aq/surveys/' + replacementCode);
    const check = http.expectOne(replacementRoute);

    route.next(convertToParamMap({ code: 'other-survey-code' }));
    http.expectOne('/api/v1/public/surveys/other-survey-code').flush({
      data: { ...survey, title: 'Another synthetic survey' },
    });
    check.flush({ data: survey });
    fixture.detectChanges();

    expect(root.querySelector('h1')?.textContent?.trim()).toBe('Another synthetic survey');
    expect(root.querySelector('input[name="replacementLink"]')).toBeNull();
    http.expectNone(request => request.method === 'POST');
  });

  it('does not submit when the attempt expires while confirming the replacement', () => {
    const time = vi.spyOn(Date, 'now');
    time.mockReturnValue(0);
    try {
      const { fixture, root, http, retryReplacement } = beginPendingAttempt();
      retryReplacement('/app/aq/surveys/' + replacementCode);
      const check = http.expectOne(replacementRoute);
      time.mockReturnValue(24 * 60 * 60 * 1000);
      check.flush({ data: survey });
      fixture.detectChanges();
      http.expectNone(request => request.method === 'POST');
      expect(root.textContent).toContain(AQ_PUBLIC_COPY.ja.expired);
    } finally {
      time.mockRestore();
    }
  });

  it('explains exhausted capacity after another respondent takes the last slot', () => {
    const fixture = TestBed.createComponent(AqPublicSurvey);
    const http = TestBed.inject(HttpTestingController);
    http.expectOne('/api/v1/public/surveys/survey-code').flush({ data: survey });
    fixture.detectChanges();
    const root = fixture.nativeElement as HTMLElement;
    const answer = root.querySelector('textarea')!;
    answer.value = '合成データ';
    answer.dispatchEvent(new Event('input'));
    root.querySelector('form')!.dispatchEvent(new Event('submit', { cancelable: true }));
    http.expectOne('/api/security/csrf-token').flush({ token: 'test-token', headerName: 'X-CSRF-Token' });
    http.expectOne('/api/v1/public/surveys/survey-code/submissions').flush({
      error: { code: 'InvalidStateTransition', target: 'responseCapacityExhausted' },
    }, { status: 409, statusText: 'Conflict' });
    fixture.detectChanges();

    expect(root.querySelector('[role="alert"]')?.textContent).toContain('回答数が上限に達した');
    expect(root.querySelector('form')).toBeNull();
    expect(localStorage.getItem('coglatas.aq.submitted.fixture-marker')).toBeNull();
  });

  it('reviews the selected label and rechecks current reception before sending', () => {
    const fixture = TestBed.createComponent(AqPublicSurvey);
    const http = TestBed.inject(HttpTestingController);
    const reviewable: PublicSurvey = { ...survey, requiresConfirmation: true, fields: [
      { ...survey.fields[0], type: 'singleChoice', options: [{ optionKey: 'choice-token', label: 'Visible choice label' }] },
    ] };
    http.expectOne('/api/v1/public/surveys/survey-code').flush({ data: reviewable });
    fixture.detectChanges();
    const root = fixture.nativeElement as HTMLElement;
    root.querySelector<HTMLInputElement>('input[type="radio"]')!.click();
    root.querySelector('form')!.dispatchEvent(new Event('submit', { cancelable: true }));
    fixture.detectChanges();

    const review = root.querySelector('[aria-labelledby="aq-review-title"]')!;
    expect(review.textContent).toContain('Visible choice label');
    expect(review.textContent).not.toContain('choice-token');
    http.expectNone(request => request.method === 'POST');
    review.querySelectorAll('button')[1].click();
    http.expectOne('/api/v1/public/surveys/survey-code').flush({ data: reviewable });
    http.expectOne('/api/security/csrf-token').flush({ token: 'test-token' });
    const sent = http.expectOne('/api/v1/public/surveys/survey-code/submissions');
    expect(sent.request.body.answers).toEqual([{ fieldKey: 'feedback', value: 'choice-token' }]);
    sent.flush({ data: { accepted: true } }, { status: 201, statusText: 'Created' });
    fixture.detectChanges();
    expect(localStorage.getItem('coglatas.aq.submitted.fixture-marker')).toBe('1');
  });

  it('keeps the review in memory when the reception check fails and sends nothing after closure', () => {
    const fixture = TestBed.createComponent(AqPublicSurvey);
    const http = TestBed.inject(HttpTestingController);
    const reviewable: PublicSurvey = { ...survey, requiresConfirmation: true };
    http.expectOne('/api/v1/public/surveys/survey-code').flush({ data: reviewable });
    fixture.detectChanges();
    const root = fixture.nativeElement as HTMLElement;
    const answer = root.querySelector('textarea')!;
    answer.value = 'Synthetic review answer';
    answer.dispatchEvent(new Event('input'));
    root.querySelector('form')!.dispatchEvent(new Event('submit', { cancelable: true }));
    fixture.detectChanges();
    const confirm = () => root.querySelectorAll<HTMLButtonElement>('[aria-labelledby="aq-review-title"] button')[1].click();
    confirm();
    http.expectOne('/api/v1/public/surveys/survey-code').error(new ProgressEvent('error'));
    fixture.detectChanges();
    expect(root.textContent).toContain('Synthetic review answer');
    expect(root.querySelector('[role="alert"]')?.textContent).toContain('受付状況を確認できませんでした');
    expect(Object.keys(localStorage).filter(key => key !== 'coglatas.locale')).toEqual([]);

    TestBed.inject(I18nService).setLocale('en');
    fixture.detectChanges();
    expect(root.querySelector('main')?.lang).toBe('en');
    expect(root.textContent).toContain('Synthetic review answer');
    expect(root.textContent).toContain('Submit these answers');
    expect(root.querySelector('[role="alert"]')?.textContent).toContain('Could not check whether the survey is open.');

    confirm();
    http.expectOne('/api/v1/public/surveys/survey-code').flush({ data: {
      ...reviewable, receptionState: 'closed', receptionReason: 'manualStop',
    } });
    fixture.detectChanges();
    expect(root.querySelector('[role="alert"]')?.textContent).toContain('Responses to this survey are paused.');
    TestBed.inject(I18nService).setLocale('ja');
    fixture.detectChanges();
    expect(root.querySelector('[role="alert"]')?.textContent).toContain('受付は停止中');
    expect(root.querySelector('form')).toBeNull();
    http.expectNone(request => request.method === 'POST');
  });
});
