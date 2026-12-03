import { HttpErrorResponse } from '@angular/common/http';
import { signal } from '@angular/core';
import { TestBed } from '@angular/core/testing';
import { of, throwError } from 'rxjs';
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

  it('saves edited labels and shared constraints against the loaded revision', () => {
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
    fixture.detectChanges();

    expect(read).toHaveBeenCalledExactlyOnceWith(path);
    expect(command).toHaveBeenCalledExactlyOnceWith('PUT', path, { expectedVersionNo: 3, fields: [updated] });
    expect(root.textContent).toContain('Draft saved.');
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

  it('keeps local edits on conflict until the editor explicitly reloads', () => {
    const server = { ...field, label: 'Another editor’s label' };
    const read = vi.fn().mockReturnValueOnce(of(draft(6, field))).mockReturnValueOnce(of(draft(7, server)));
    const command = vi.fn().mockReturnValue(throwError(() => new HttpErrorResponse({ status: 409 })));
    const fixture = render(read, command);
    const root: HTMLElement = fixture.nativeElement;
    const label = root.querySelector<HTMLInputElement>('input[type=text]')!;
    label.value = 'My unsaved label';
    label.dispatchEvent(new Event('input'));
    root.querySelector('form')!.dispatchEvent(new Event('submit'));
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
