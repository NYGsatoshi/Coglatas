import { HttpErrorResponse } from '@angular/common/http';
import { ComponentFixture, TestBed } from '@angular/core/testing';
import { of, throwError } from 'rxjs';
import { I18nService } from '../../core/i18n/i18n.service';
import { AqApi } from './aq-api';
import { AqParticipantEditor } from './aq-participant-editor';

describe('AQ participant editor', () => {
  const pending = [{ pendingRosterRef: 'synthetic-roster-ref' }];
  const original = { versionNo: 3, assignments: [{ role: 'presenter', personRef: 'original' }], pendingPresenters: pending };
  const read = vi.fn();
  const command = vi.fn();
  const projectWorkspaceMembers = vi.fn();

  beforeEach(() => {
    read.mockReset();
    command.mockReset();
    projectWorkspaceMembers.mockReset();
    read.mockReturnValue(of(original));
    projectWorkspaceMembers.mockReturnValue(of([
      { userId: 'original', displayName: 'Original participant' },
      { userId: 'new', displayName: 'New participant' },
    ]));
    TestBed.configureTestingModule({ providers: [{ provide: AqApi, useValue: { read, command, projectWorkspaceMembers } }] });
  });

  function mount(): ComponentFixture<AqParticipantEditor> {
    const fixture = TestBed.createComponent(AqParticipantEditor);
    fixture.componentRef.setInput('presentationId', 'presentation');
    fixture.componentRef.setInput('projectId', 'project');
    fixture.componentRef.setInput('title', 'Synthetic talk');
    fixture.detectChanges();
    return fixture;
  }

  function control<T extends HTMLElement>(fixture: ComponentFixture<AqParticipantEditor>, id: string): T {
    return (fixture.nativeElement as HTMLElement).querySelector<T>(`[data-testid="aq-${id}"]`)!;
  }

  function click(fixture: ComponentFixture<AqParticipantEditor>, id: string): void {
    control<HTMLButtonElement>(fixture, id).click();
    fixture.detectChanges();
  }

  it('updates the labels when the locale changes and retains the selected role', () => {
    const fixture = mount();
    const role = control<HTMLSelectElement>(fixture, 'participant-role');
    role.value = 'reviewer';
    role.dispatchEvent(new Event('change'));
    const i18n = TestBed.inject(I18nService);
    const initialLocale = i18n.locale();
    try {
      i18n.setLocale('en');
      fixture.detectChanges();
      expect(role.selectedOptions[0].textContent?.trim()).toBe('Reviewer');
      i18n.setLocale('ja');
      fixture.detectChanges();
      expect(role.selectedOptions[0].textContent?.trim()).toBe('評価者');
      expect(role.value).toBe('reviewer');
    } finally {
      i18n.setLocale(initialLocale);
    }
  });

  it('searches visible workspace members and saves a versioned replacement that preserves pending presenters', () => {
    const assignments = [{ role: 'reviewer', personRef: 'new' }];
    command.mockReturnValue(of({ versionNo: 4, assignments, pendingPresenters: pending }));
    const fixture = mount();
    const search = control<HTMLInputElement>(fixture, 'participant-search');
    expect(search.dispatchEvent(new KeyboardEvent('keydown', { key: 'Enter', bubbles: true, cancelable: true }))).toBe(false);
    search.value = 'NEW PARTICIPANT';
    search.dispatchEvent(new Event('input'));
    fixture.detectChanges();
    const people = control<HTMLSelectElement>(fixture, 'participant-person');
    expect(Array.from(people.options, item => item.value)).toEqual(['', 'new']);
    people.value = 'new';
    people.dispatchEvent(new Event('change'));
    const role = control<HTMLSelectElement>(fixture, 'participant-role');
    role.value = 'reviewer';
    role.dispatchEvent(new Event('change'));
    fixture.detectChanges();
    click(fixture, 'add-participant');
    click(fixture, 'remove-participant');

    expect(command).not.toHaveBeenCalled();
    click(fixture, 'save-participants');
    expect(read).toHaveBeenCalledWith('presentations/presentation/participants');
    expect(projectWorkspaceMembers).toHaveBeenCalledWith('project');
    expect(command).toHaveBeenCalledWith('PUT', 'presentations/presentation/participants', {
      expectedVersionNo: 3, assignments, pendingPresenters: pending,
    });
    expect(fixture.nativeElement.textContent).toContain('New participant');
    expect(control<HTMLButtonElement>(fixture, 'save-participants').disabled).toBe(true);
  });

  it('does not read the workspace directory when participant access is denied', () => {
    read.mockReturnValue(throwError(() => new HttpErrorResponse({ status: 404 })));
    const fixture = mount();
    expect(projectWorkspaceMembers).not.toHaveBeenCalled();
    expect(control(fixture, 'participant-search')).toBeNull();
    expect(fixture.nativeElement.querySelector('[role="alert"]')).not.toBeNull();
  });

  it('continues to show the draft after a version conflict and reloads only at the operator’s request', () => {
    command.mockReturnValue(throwError(() => new HttpErrorResponse({ status: 409 })));
    const fixture = mount();
    click(fixture, 'remove-participant');
    click(fixture, 'save-participants');

    expect(read).toHaveBeenCalledTimes(1);
    expect(control(fixture, 'remove-participant')).toBeNull();
    expect(control<HTMLButtonElement>(fixture, 'save-participants').disabled).toBe(true);
    expect(fixture.nativeElement.querySelector('[role="alert"]')).not.toBeNull();
    read.mockReturnValue(of({ ...original, versionNo: 4 }));
    click(fixture, 'participant-reload');
    expect(read).toHaveBeenCalledTimes(2);
    expect(control(fixture, 'remove-participant')).not.toBeNull();
  });

  it('keeps existing assignments editable if the directory is unavailable and clears them on save denial', () => {
    projectWorkspaceMembers.mockReturnValue(throwError(() => new HttpErrorResponse({ status: 403 })));
    command.mockReturnValue(throwError(() => new HttpErrorResponse({ status: 403 })));
    const fixture = mount();

    expect(control(fixture, 'participant-search')).toBeNull();
    expect(control(fixture, 'remove-participant')).not.toBeNull();
    click(fixture, 'remove-pending-presenter');
    click(fixture, 'save-participants');
    expect(command).toHaveBeenCalledWith('PUT', 'presentations/presentation/participants', {
      expectedVersionNo: 3, assignments: original.assignments, pendingPresenters: [],
    });
    expect(control(fixture, 'remove-participant')).toBeNull();
    expect(fixture.nativeElement.textContent).not.toContain('synthetic-roster-ref');
  });
});
