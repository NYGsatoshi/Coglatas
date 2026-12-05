import { CdkDrag, CdkDropList } from '@angular/cdk/drag-drop';
import { HttpErrorResponse } from '@angular/common/http';
import { signal } from '@angular/core';
import { TestBed } from '@angular/core/testing';
import { By } from '@angular/platform-browser';
import { Subject, of, throwError } from 'rxjs';
import { I18nService } from '../../core/i18n/i18n.service';
import { AqApi, SurveyField } from './aq-api';
import { AqWorkspaceDraftEditor } from './aq-workspace-draft-editor';

describe('Workspace survey draft editor', () => {
  const path = 'forms/survey/question-draft';
  const field: SurveyField = { fieldKey: 'question', label: 'Published question', type: 'text', required: false };

  function render(read: ReturnType<typeof vi.fn>, command: ReturnType<typeof vi.fn>, canPublish = false, locale = signal<'en' | 'ja'>('en')) {
    TestBed.configureTestingModule({
      providers: [
        { provide: AqApi, useValue: { read, command } },
        { provide: I18nService, useValue: { locale, localeTag: locale } },
      ],
    });
    const fixture = TestBed.createComponent(AqWorkspaceDraftEditor);
    fixture.componentRef.setInput('formId', 'survey');
    fixture.componentRef.setInput('title', 'Sample survey');
    fixture.componentRef.setInput('formVersionNo', 1);
    fixture.componentRef.setInput('canPublishFirstVersion', canPublish);
    fixture.detectChanges();
    return fixture;
  }

  function draft(revision: number, ...fields: SurveyField[]) {
    return { revision, questions: fields.map(item => ({ field: item })) };
  }

  function rename(root: HTMLElement, label: string): void {
    const input = root.querySelector<HTMLInputElement>('app-aq-common-question-row input[type=text]')!;
    input.value = label;
    input.dispatchEvent(new Event('input'));
  }

  afterEach(() => {
    vi.useRealTimers();
  });

  it('debounces rapid edits and saves the final draft without publishing', () => {
    vi.useFakeTimers();
    const latest = { ...field, label: 'Latest label' };
    const command = vi.fn().mockReturnValue(of(draft(4, latest)));
    const fixture = render(vi.fn().mockReturnValue(of(draft(3, field))), command, true);
    const root: HTMLElement = fixture.nativeElement;
    rename(root, 'First edit');
    fixture.detectChanges();
    expect(root.textContent).toContain('Unsaved changes.');
    expect(root.textContent).not.toContain('Review first publication');
    vi.advanceTimersByTime(400);

    rename(root, latest.label);
    vi.advanceTimersByTime(649);
    expect(command).not.toHaveBeenCalled();
    vi.advanceTimersByTime(1);
    fixture.detectChanges();

    expect(command).toHaveBeenCalledExactlyOnceWith('PUT', path, { expectedVersionNo: 3, fields: [latest] });
    expect(root.textContent).toContain('Draft saved.');
    expect(root.textContent).toContain('Review first publication');
  });

  it('keeps edits made in flight and publishes only after saving their newer revision', () => {
    vi.useFakeTimers();
    const firstEdit = { ...field, label: 'First edit' };
    const laterEdit = { ...field, label: 'Edit during save' };
    const firstSave = new Subject<ReturnType<typeof draft>>();
    const command = vi.fn().mockReturnValueOnce(firstSave)
      .mockReturnValueOnce(of(draft(5, laterEdit)))
      .mockReturnValueOnce(of({ id: 'published', versionNo: 1 }));
    const fixture = render(vi.fn().mockReturnValue(of(draft(3, field))), command, true);
    const root: HTMLElement = fixture.nativeElement;
    rename(root, firstEdit.label);
    vi.advanceTimersByTime(650);
    fixture.detectChanges();
    expect(root.textContent).toContain('Saving draft…');
    expect(root.querySelector('fieldset')?.disabled).toBe(false);
    expect(root.querySelector('button[type=submit]')?.hasAttribute('disabled')).toBe(true);
    expect(root.textContent).not.toContain('Review first publication');

    rename(root, laterEdit.label);
    vi.advanceTimersByTime(650);
    expect(command).toHaveBeenCalledExactlyOnceWith('PUT', path, { expectedVersionNo: 3, fields: [firstEdit] });
    firstSave.next(draft(4, firstEdit));
    firstSave.complete();
    fixture.detectChanges();
    expect(root.querySelector<HTMLInputElement>('input[type=text]')?.value).toBe(laterEdit.label);
    expect(root.textContent).toContain('Unsaved changes.');

    vi.advanceTimersByTime(650);
    fixture.detectChanges();
    expect(command).toHaveBeenNthCalledWith(2, 'PUT', path, { expectedVersionNo: 4, fields: [laterEdit] });
    Array.from(root.querySelectorAll('button')).find(button => button.textContent?.trim() === 'Review first publication')!.click();
    fixture.detectChanges();
    Array.from(root.querySelectorAll('button')).find(button => button.textContent?.trim() === 'Publish saved questions')!.click();
    expect(command).toHaveBeenNthCalledWith(3, 'POST', 'forms/survey/versions', {
      action: 'publish', expectedVersionNo: 1, expectedDraftRevision: 5,
    });
  });

  it('retains failed autosave values for an explicit retry and cancels the pending timer', () => {
    vi.useFakeTimers();
    const latest = { ...field, label: 'Still here' };
    const command = vi.fn().mockReturnValueOnce(throwError(() => new HttpErrorResponse({ status: 503 })))
      .mockReturnValueOnce(of(draft(4, latest)));
    const fixture = render(vi.fn().mockReturnValue(of(draft(3, field))), command, true);
    const root: HTMLElement = fixture.nativeElement;
    rename(root, latest.label);
    vi.advanceTimersByTime(650);
    fixture.detectChanges();
    expect(root.querySelector('[role=alert]')?.textContent).toContain('could not be loaded or saved');
    expect(root.textContent).toContain('Unsaved changes.');
    expect(root.querySelector<HTMLInputElement>('input[type=text]')?.value).toBe(latest.label);
    expect(root.textContent).not.toContain('Review first publication');
    vi.advanceTimersByTime(1_300);
    expect(command).toHaveBeenCalledTimes(1);

    root.querySelector('form')!.dispatchEvent(new Event('submit'));
    vi.advanceTimersByTime(650);
    fixture.detectChanges();
    expect(command).toHaveBeenCalledTimes(2);
    expect(command).toHaveBeenLastCalledWith('PUT', path, { expectedVersionNo: 3, fields: [latest] });
    expect(root.textContent).toContain('Draft saved.');

    rename(root, 'Discard me');
    fixture.destroy();
    vi.advanceTimersByTime(650);
    expect(command).toHaveBeenCalledTimes(2);
  });

  it('saves edited labels and shared constraints against the loaded revision', () => {
    vi.useFakeTimers();
    const read = vi.fn().mockReturnValue(of(draft(3, field)));
    const updated = { ...field, label: 'New draft label', constraints: { minLength: 5 } };
    const command = vi.fn().mockReturnValue(of(draft(4, updated)));
    const fixture = render(read, command);
    const root: HTMLElement = fixture.nativeElement;
    const questionRow = root.querySelector('app-aq-common-question-row')!;
    const label = questionRow.querySelector<HTMLInputElement>('input[type=text]')!;
    label.value = updated.label;
    label.dispatchEvent(new Event('input'));
    expect(label.maxLength).toBe(1000);
    const setting = questionRow.querySelector<HTMLInputElement>('input[data-setting=minLength]')!;
    setting.value = '5';
    setting.dispatchEvent(new Event('input'));
    root.querySelector('form')!.dispatchEvent(new Event('submit'));
    vi.advanceTimersByTime(650);
    fixture.detectChanges();

    expect(read).toHaveBeenCalledExactlyOnceWith(path);
    expect(command).toHaveBeenCalledExactlyOnceWith('PUT', path, { expectedVersionNo: 3, fields: [updated] });
    expect(root.textContent).toContain('Draft saved.');
  });

  it('autosaves the reordered fields and retains the server order when the draft reopens', () => {
    vi.useFakeTimers();
    const second = { ...field, fieldKey: 'second', label: 'Second question' };
    const read = vi.fn().mockReturnValueOnce(of(draft(3, field, second)))
      .mockReturnValueOnce(of(draft(4, second, field)));
    const command = vi.fn().mockReturnValue(of(draft(4, second, field)));
    const fixture = render(read, command, true);
    const root: HTMLElement = fixture.nativeElement;
    const up = root.querySelector<HTMLButtonElement>('[aria-label="Question 2 Move up"]')!;
    up.click();
    fixture.detectChanges();
    expect(root.querySelector('[aria-label="Question 1 Move up"]')).toBe(up);
    expect(up.disabled).toBe(true);
    expect(root.textContent).not.toContain('Review first publication');
    vi.advanceTimersByTime(650);
    fixture.detectChanges();
    expect(command).toHaveBeenCalledExactlyOnceWith('PUT', path, { expectedVersionNo: 3, fields: [second, field] });
    expect(root.textContent).toContain('Review first publication');

    fixture.destroy();
    const reopened = TestBed.createComponent(AqWorkspaceDraftEditor);
    reopened.componentRef.setInput('formId', 'survey');
    reopened.componentRef.setInput('title', 'Sample survey');
    reopened.detectChanges();
    const rows = (reopened.nativeElement as HTMLElement).querySelectorAll<HTMLInputElement>(
      'app-aq-common-question-row input[type=text]');
    expect(Array.from(rows, input => input.value)).toEqual([second.label, field.label]);
  });

  it('uses stable question keys to apply a drop and autosave the new order', () => {
    vi.useFakeTimers();
    const second = { ...field, fieldKey: 'second', label: 'Second question' };
    const command = vi.fn().mockReturnValue(of(draft(4, second, field)));
    const fixture = render(vi.fn().mockReturnValue(of(draft(3, field, second))), command);
    const dropList = fixture.debugElement.query(By.directive(CdkDropList)).injector.get(CdkDropList);
    const drag = fixture.debugElement.queryAll(By.directive(CdkDrag))[1].injector.get(CdkDrag);
    dropList.dropped.emit({
      container: dropList,
      previousContainer: dropList,
      previousIndex: 1,
      currentIndex: 0,
      item: drag,
      distance: { x: 0, y: -100 },
      dropPoint: { x: 10, y: 10 },
      isPointerOverContainer: true,
      event: new MouseEvent('mouseup'),
    });
    vi.advanceTimersByTime(650);
    expect(drag.data).toBe(second.fieldKey);
    expect(command).toHaveBeenCalledExactlyOnceWith('PUT', path, { expectedVersionNo: 3, fields: [second, field] });
  });

  it('retains a reordered draft when another editor has already advanced the revision', () => {
    vi.useFakeTimers();
    const second = { ...field, fieldKey: 'second', label: 'Second question' };
    const read = vi.fn().mockReturnValueOnce(of(draft(3, field, second)))
      .mockReturnValueOnce(of(draft(4, field, second)));
    const command = vi.fn().mockReturnValue(throwError(() => new HttpErrorResponse({ status: 409 })));
    const fixture = render(read, command, true);
    const root: HTMLElement = fixture.nativeElement;
    root.querySelector<HTMLButtonElement>('[aria-label="Question 2 Move up"]')!.click();
    vi.advanceTimersByTime(650);
    fixture.detectChanges();

    expect(command).toHaveBeenCalledExactlyOnceWith('PUT', path, { expectedVersionNo: 3, fields: [second, field] });
    expect(root.querySelector('[role=alert]')?.textContent).toContain('Another editor changed this draft.');
    expect(root.querySelector('fieldset')?.disabled).toBe(true);
    const firstLabel = () => root.querySelector<HTMLInputElement>('app-aq-common-question-row input[type=text]')?.value;
    expect(firstLabel()).toBe(second.label);
    Array.from(root.querySelectorAll('button'))
      .find(button => button.textContent?.includes('Discard edits and reload'))!.click();
    fixture.detectChanges();
    expect(firstLabel()).toBe(field.label);
    expect(command).toHaveBeenCalledTimes(1);
  });

  it('keeps choice keys and translations while undo and redo save against the latest revision', () => {
    vi.useFakeTimers();
    const first = { optionKey: 'first', label: 'First', labelTranslations: { ja: '最初' } };
    const second = { optionKey: 'second', label: 'Second', labelTranslations: { ja: '次' } };
    const choice: SurveyField = { ...field, type: 'singleChoice', options: [first, second] };
    const reordered = { ...choice, options: [second, first] };
    const saving = new Subject<ReturnType<typeof draft>>();
    const command = vi.fn().mockReturnValueOnce(saving)
      .mockReturnValueOnce(of(draft(5, choice)))
      .mockReturnValueOnce(throwError(() => new HttpErrorResponse({ status: 500 })))
      .mockReturnValueOnce(of(draft(6, reordered)));
    const fixture = render(vi.fn().mockReturnValue(of(draft(3, choice))), command, true);
    const root: HTMLElement = fixture.nativeElement;
    const button = (name: string) => Array.from(root.querySelectorAll('button')).find(
      item => item.textContent?.trim() === name)!;

    root.querySelector<HTMLButtonElement>('[aria-label="Question 1 Option 2 Move up"]')!.click();
    fixture.detectChanges();
    vi.advanceTimersByTime(650);
    expect(command).toHaveBeenLastCalledWith('PUT', path, { expectedVersionNo: 3, fields: [reordered] });

    button('Undo question edit').click();
    saving.next(draft(4, reordered));
    saving.complete();
    fixture.detectChanges();
    vi.advanceTimersByTime(650);
    expect(command).toHaveBeenLastCalledWith('PUT', path, { expectedVersionNo: 4, fields: [choice] });
    fixture.detectChanges();

    button('Redo question edit').click();
    vi.advanceTimersByTime(650);
    fixture.detectChanges();
    expect(command).toHaveBeenLastCalledWith('PUT', path, { expectedVersionNo: 5, fields: [reordered] });
    expect(root.querySelector('[role=alert]')?.textContent).toContain('could not be loaded or saved');
    root.querySelector('form')!.dispatchEvent(new Event('submit'));
    expect(command).toHaveBeenLastCalledWith('PUT', path, { expectedVersionNo: 5, fields: [reordered] });

    fixture.detectChanges();
    button('Undo question edit').click();
    rename(root, 'Branched edit');
    fixture.detectChanges();
    expect(button('Redo question edit').disabled).toBe(true);
  });

  it('keeps history revision-bound for settings and clears it on conflict reload', () => {
    vi.useFakeTimers();
    const server = { ...field, constraints: { minLength: 6 } };
    const read = vi.fn().mockReturnValueOnce(of(draft(3, field))).mockReturnValueOnce(of(draft(5, server)));
    const command = vi.fn().mockReturnValueOnce(of(draft(4, { ...field, constraints: { minLength: 5 } })))
      .mockReturnValueOnce(throwError(() => new HttpErrorResponse({ status: 409 })));
    const fixture = render(read, command);
    const root: HTMLElement = fixture.nativeElement;
    const minimum = root.querySelector<HTMLInputElement>('[data-setting=minLength]')!;
    minimum.value = '5';
    minimum.dispatchEvent(new Event('input'));
    vi.advanceTimersByTime(650);
    fixture.detectChanges();

    const button = (name: string) => Array.from(root.querySelectorAll('button')).find(
      item => item.textContent?.trim() === name)!;
    button('Undo question edit').click();
    vi.advanceTimersByTime(650);
    fixture.detectChanges();
    expect(command).toHaveBeenLastCalledWith('PUT', path, { expectedVersionNo: 4, fields: [field] });
    expect(root.querySelector('[role=alert]')?.textContent).toContain('Another editor changed this draft');
    button('Redo question edit').click();
    expect(command).toHaveBeenCalledTimes(2);
    button('Discard edits and reload').click();
    fixture.detectChanges();
    expect(root.querySelector<HTMLInputElement>('[data-setting=minLength]')!.value).toBe('6');
    expect(button('Undo question edit').disabled).toBe(true);
    expect(button('Redo question edit').disabled).toBe(true);
  });

  it('switches question settings language without losing unsaved constraints', () => {
    const locale = signal<'en' | 'ja'>('en');
    const command = vi.fn();
    const fixture = render(vi.fn().mockReturnValue(of(draft(3, field))), command, false, locale);
    const root: HTMLElement = fixture.nativeElement;
    const settings = root.querySelector('app-aq-question-settings')!;
    const minimum = settings.querySelector<HTMLInputElement>('[data-setting=minLength]')!;
    expect(settings.getAttribute('lang')).toBe('en');
    expect(settings.textContent).toContain('Minimum length');

    minimum.value = '5';
    minimum.dispatchEvent(new Event('input'));
    locale.set('ja');
    fixture.detectChanges();

    expect(settings.getAttribute('lang')).toBe('ja');
    expect(settings.textContent).toContain('最小文字数');
    expect(minimum.value).toBe('5');
    expect(command).not.toHaveBeenCalled();
  });

  it('autosaves optional question and choice translations using the loaded revision and stable keys', () => {
    vi.useFakeTimers();
    const locale = signal<'en' | 'ja'>('en');
    const choice: SurveyField = {
      fieldKey: 'weather',
      required: true,
      label: 'Default question',
      type: 'multipleChoice',
      constraints: { minChoices: 1, labelTranslations: { en: 'Old question' } },
      options: [{ optionKey: 'sky', label: 'Default option', labelTranslations: { ja: '以前の選択肢' } }],
    };
    let revision = 3;
    const command = vi.fn().mockImplementation((_verb, _path, body: { fields: SurveyField[] }) =>
      of(draft(++revision, ...body.fields)));
    const fixture = render(vi.fn().mockReturnValue(of(draft(revision, choice))), command, false, locale);
    const root: HTMLElement = fixture.nativeElement;
    const details = root.querySelector<HTMLInputElement>('[data-question-translation=ja]')!.closest('details')!;
    details.open = true;
    expect(details.querySelector('summary')?.textContent).toBe('Optional translations');

    function setTranslation(kind: 'question' | 'option', language: 'ja' | 'en', text: string) {
      const input = details.querySelector<HTMLInputElement>(`[data-${kind}-translation=${language}]`)!;
      expect(input.lang).toBe(language);
      expect(input.maxLength).toBe(1000);
      input.value = text;
      input.dispatchEvent(new Event('input'));
    }

    setTranslation('question', 'ja', '新しい設問');
    setTranslation('question', 'en', 'New question');
    setTranslation('option', 'ja', '新しい選択肢');
    setTranslation('option', 'en', 'New option');
    locale.set('ja');
    fixture.detectChanges();
    expect(details.querySelector('summary')?.textContent).toBe('翻訳（任意）');
    expect(details.querySelector<HTMLInputElement>('[data-question-translation=en]')?.value).toBe('New question');
    expect(command).not.toHaveBeenCalled();

    vi.advanceTimersByTime(650);
    const translated: SurveyField = {
      ...choice,
      constraints: { minChoices: 1, labelTranslations: { ja: '新しい設問', en: 'New question' } },
      options: [{ optionKey: 'sky', label: 'Default option', labelTranslations: { ja: '新しい選択肢', en: 'New option' } }],
    };
    expect(command).toHaveBeenCalledExactlyOnceWith('PUT', path, { expectedVersionNo: 3, fields: [translated] });

    setTranslation('question', 'en', '  ');
    setTranslation('option', 'ja', '');
    setTranslation('option', 'en', '');
    vi.advanceTimersByTime(650);
    const [, , savedBody] = command.mock.calls[1];
    expect(command.mock.calls[1].slice(0, 2)).toEqual(['PUT', path]);
    expect(JSON.parse(JSON.stringify(savedBody))).toEqual({ expectedVersionNo: 4, fields: [{
      ...choice,
      constraints: { minChoices: 1, labelTranslations: { ja: '新しい設問' } },
      options: [{ optionKey: 'sky', label: 'Default option' }],
    }] });
  });

  it('saves every supported question type with stable option keys', () => {
    const command = vi.fn().mockImplementation((_verb, _path, body: { fields: SurveyField[] }) =>
      of(draft(4, ...body.fields)));
    const fixture = render(vi.fn().mockReturnValue(of(draft(3, field))), command);
    const root: HTMLElement = fixture.nativeElement;
    const select = root.querySelector('select')!;
    const types = ['number', 'scale', 'date', 'boolean', 'singleChoice', 'multipleChoice'];
    for (const type of types) {
      select.value = type;
      select.dispatchEvent(new Event('change'));
      fixture.detectChanges();
      Array.from(root.querySelectorAll('button')).find(button => button.textContent?.trim() === 'Add question')!.click();
      fixture.detectChanges();
      const label = Array.from(root.querySelectorAll<HTMLInputElement>('app-aq-common-question-row input[type=text]')).at(-1)!;
      label.value = type;
      label.dispatchEvent(new Event('input'));
    }

    const choiceRows = Array.from(root.querySelectorAll('section.aq-management-section')).slice(-2);
    for (const row of choiceRows) {
      const options = () => Array.from(row.querySelectorAll<HTMLInputElement>('input[type=text]')).slice(1);
      const first = options()[0];
      first.value = 'First option';
      first.dispatchEvent(new Event('input'));
      Array.from(row.querySelectorAll('button')).find(button => button.textContent?.trim() === 'Add option')!.click();
      fixture.detectChanges();
      const second = options()[1];
      second.value = 'Second option';
      second.dispatchEvent(new Event('input'));
    }
    root.querySelector('form')!.dispatchEvent(new Event('submit'));
    fixture.detectChanges();

    const sent = command.mock.calls[0][2] as { expectedVersionNo: number; fields: SurveyField[] };
    expect(sent.expectedVersionNo).toBe(3);
    expect(sent.fields.map(item => item.type)).toEqual(['text', ...types]);
    expect(sent.fields[2].constraints).toEqual({ minimum: 1, maximum: 5, step: 1 });
    const options = sent.fields.slice(-2).flatMap(item => item.options ?? []);
    expect(options.map(option => option.label)).toEqual(['First option', 'Second option', 'First option', 'Second option']);
    expect(new Set(options.map(option => option.optionKey)).size).toBe(4);
    expect(root.querySelectorAll('app-aq-common-question-row')).toHaveLength(7);
    expect(root.textContent).toContain('Draft saved.');
  });

  it('keeps local edits on conflict until the editor explicitly reloads', () => {
    vi.useFakeTimers();
    const server = { ...field, label: 'Another editor’s label' };
    const read = vi.fn().mockReturnValueOnce(of(draft(6, field))).mockReturnValueOnce(of(draft(7, server)));
    const command = vi.fn().mockReturnValue(throwError(() => new HttpErrorResponse({ status: 409 })));
    const fixture = render(read, command);
    const root: HTMLElement = fixture.nativeElement;
    const label = root.querySelector<HTMLInputElement>('input[type=text]')!;
    label.value = 'My unsaved label';
    label.dispatchEvent(new Event('input'));
    vi.advanceTimersByTime(650);
    fixture.detectChanges();

    expect(label.value).toBe('My unsaved label');
    expect(root.querySelector('fieldset')?.disabled).toBe(true);
    expect(command).toHaveBeenCalledTimes(1);
    const reload = Array.from(root.querySelectorAll('button')).find(button => button.textContent?.includes('Discard edits and reload'))!;
    reload.click();
    fixture.detectChanges();
    expect(root.querySelector<HTMLInputElement>('input[type=text]')?.value).toBe(server.label);
    expect(command).toHaveBeenCalledTimes(1);
  });


  it('publishes the exact saved first version only after explicit authorized confirmation', () => {
    const read = vi.fn().mockReturnValue(of(draft(4, field)));
    const command = vi.fn().mockReturnValue(of({ id: 'first-publication', versionNo: 1 }));
    const fixture = render(read, command, true);
    const root: HTMLElement = fixture.nativeElement;
    const published = vi.fn();
    fixture.componentInstance.published.subscribe(published);

    const review = Array.from(root.querySelectorAll('button')).find(button => button.textContent?.includes('Review first publication'))!;
    review.click();
    fixture.detectChanges();
    expect(command).not.toHaveBeenCalled();

    const confirm = Array.from(root.querySelectorAll('button')).find(button => button.textContent?.includes('Publish saved questions'))!;
    confirm.click();
    fixture.detectChanges();
    expect(command).toHaveBeenCalledExactlyOnceWith('POST', 'forms/survey/versions',
      { action: 'publish', expectedVersionNo: 1, expectedDraftRevision: 4 });
    expect(published).toHaveBeenCalledExactlyOnceWith(1);
  });

  it('offers no publication to an editor without the catalogue publication permission', () => {
    const read = vi.fn().mockReturnValue(of(draft(4, field)));
    const command = vi.fn();
    const fixture = render(read, command);
    expect(fixture.nativeElement.textContent).not.toContain('Review first publication');
    expect(command).not.toHaveBeenCalled();
  });

  it('restores only an explicitly selected published version into a new draft', () => {
    const read = vi.fn()
      .mockReturnValueOnce(of(draft(0)))
      .mockReturnValueOnce(of({ items: [{ id: 'immutable', versionNo: 1 }] }));
    const command = vi.fn().mockReturnValue(of(draft(9, field)));
    const fixture = render(read, command);
    const root: HTMLElement = fixture.nativeElement;

    expect(root.querySelector('form')).toBeNull();
    expect(read).toHaveBeenNthCalledWith(2, 'forms/survey/versions', {});
    const restore = Array.from(root.querySelectorAll('button')).find(button => button.textContent?.includes('Create draft from version'))!;
    restore.click();
    fixture.detectChanges();
    expect(command).toHaveBeenCalledExactlyOnceWith('PUT', path, { expectedVersionNo: 0, restoreFromVersionId: 'immutable' });
    expect(root.querySelector<HTMLInputElement>('input[type=text]')?.value).toBe(field.label);
  });
});
