import { signal } from '@angular/core';
import { TestBed } from '@angular/core/testing';
import { ActivatedRoute, convertToParamMap, provideRouter } from '@angular/router';
import { of, Subject } from 'rxjs';
import { I18nService } from '../../core/i18n/i18n.service';
import { WorkspaceSelectionFacade } from '../../core/workspace/workspace-selection.facade';
import { AQ_PRESENTATION_FEEDBACK_TEMPLATE, AqApi } from './aq-api';
import { AqWorkspaceSurveys } from './aq-workspace-surveys';

describe('AQ workspace survey forms', () => {
  it.each(['', AQ_PRESENTATION_FEEDBACK_TEMPLATE])(
    'creates a Workspace survey draft without an Event for template version "%s"', template => {
    const read = vi.fn()
      .mockReturnValueOnce(of({ items: [] }))
      .mockReturnValueOnce(of({ items: [{ id: 'survey', title: 'A workspace survey' }] }));
    const command = vi.fn().mockReturnValue(of({ id: 'survey', versionNo: 1 }));
    const selection = signal({ workspaceId: 'workspace' });
    TestBed.configureTestingModule({
      providers: [
        provideRouter([]),
        { provide: WorkspaceSelectionFacade, useValue: { selection } },
        { provide: ActivatedRoute, useValue: { paramMap: of(convertToParamMap({ workspaceId: 'workspace' })) } },
        { provide: AqApi, useValue: { read, command } },
        { provide: I18nService, useValue: { locale: () => 'en', localeTag: () => 'en' } },
      ],
    });
    const fixture = TestBed.createComponent(AqWorkspaceSurveys);
    fixture.detectChanges();
    expect(read).toHaveBeenCalledWith('workspaces/workspace/survey-forms', {});
    const input: HTMLInputElement = fixture.nativeElement.querySelector('input');
    input.value = '  A workspace survey  ';
    input.dispatchEvent(new Event('input'));
    const select: HTMLSelectElement = fixture.nativeElement.querySelector('select');
    select.value = template;
    select.dispatchEvent(new Event('change'));
    fixture.detectChanges();
    fixture.nativeElement.querySelector('form').dispatchEvent(new Event('submit'));
    fixture.detectChanges();

    expect(command).toHaveBeenCalledExactlyOnceWith('POST', 'forms',
      { owner: { scopeType: 'workspace', scopeId: 'workspace' }, purpose: 'survey', title: 'A workspace survey',
        ...(template ? { standardTemplateVersion: template } : {}) });
    expect(select.value).toBe('');
    expect(fixture.nativeElement.querySelector('li').textContent).toContain('A workspace survey');
    expect(read).toHaveBeenCalledTimes(2);
  });

  it('ignores a list response after the route loses its selected workspace', () => {
    const reply = new Subject<{ items: { id: string; title: string }[] }>();
    const read = vi.fn().mockReturnValue(reply);
    const selection = signal<{ workspaceId: string | null }>({ workspaceId: 'workspace' });
    TestBed.configureTestingModule({
      providers: [
        provideRouter([]),
        { provide: WorkspaceSelectionFacade, useValue: { selection } },
        { provide: ActivatedRoute, useValue: { paramMap: of(convertToParamMap({ workspaceId: 'workspace' })) } },
        { provide: AqApi, useValue: { read } },
        { provide: I18nService, useValue: { locale: () => 'en', localeTag: () => 'en' } },
      ],
    });
    const fixture = TestBed.createComponent(AqWorkspaceSurveys);
    fixture.detectChanges();
    selection.set({ workspaceId: null });
    reply.next({ items: [{ id: 'hidden', title: 'Protected survey' }] });
    fixture.detectChanges();

    expect(fixture.nativeElement.textContent).not.toContain('Protected survey');
    expect(fixture.nativeElement.querySelector('form')).toBeNull();
  });
});
