import { signal } from '@angular/core';
import { TestBed } from '@angular/core/testing';
import { provideRouter } from '@angular/router';
import { of, throwError } from 'rxjs';
import { I18nService } from '../../core/i18n/i18n.service';
import { WorkspaceSelectionFacade } from '../../core/workspace/workspace-selection.facade';
import { AqApi } from './aq-api';
import { AqWorkspaceSurveyLink } from './aq-workspace-survey-link';

describe('Workspace survey navigation', () => {
  it.each([true, false])('uses the catalogue projection to decide visibility (%s)', access => {
    const read = vi.fn().mockReturnValue(access ? of({ items: [] }) : throwError(() => new Error('Unavailable')));
    TestBed.configureTestingModule({
      providers: [
        provideRouter([]),
        { provide: AqApi, useValue: { read } },
        { provide: WorkspaceSelectionFacade, useValue: { selection: signal({ workspaceId: 'workspace' }) } },
        { provide: I18nService, useValue: { locale: () => 'en' } },
      ],
    });
    const fixture = TestBed.createComponent(AqWorkspaceSurveyLink);
    fixture.componentRef.setInput('workspaceId', 'workspace');
    fixture.detectChanges();
    expect(read).toHaveBeenCalledExactlyOnceWith('workspaces/workspace/survey-forms', { pageSize: '1' });
    const link = fixture.nativeElement.querySelector('a');
    if (access) expect(link.getAttribute('href')).toBe('/workspaces/workspace/survey-forms');
    else expect(link).toBeNull();
  });
});
