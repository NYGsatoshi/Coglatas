import { TestBed } from '@angular/core/testing';
import { ActivatedRoute, convertToParamMap, provideRouter } from '@angular/router';
import { of, throwError } from 'rxjs';
import { I18nService } from '../../core/i18n/i18n.service';
import { AqApi, Program, ProgramFilters } from './aq-api';
import { AqPublicProgram } from './aq-public-program';

describe('AqPublicProgram', () => {
  it('submits published filter fields and preserves them during cursor navigation', () => {
    let failReplacement = false;
    const program = vi.fn((_code: string, cursor?: string, filters?: ProgramFilters) => {
      if (failReplacement) return throwError(() => new Error('Synthetic network failure'));
      return of<Program>({
        filters: ['search', 'venue'],
        presentations: [{ surveyEntryRef: cursor ? 'second' : 'first', title: filters?.search ?? 'Published title' }],
        nextCursor: !cursor ? 'next' : undefined,
      });
    });
    TestBed.configureTestingModule({
      imports: [AqPublicProgram],
      providers: [
        provideRouter([]),
        { provide: AqApi, useValue: { program } },
        { provide: ActivatedRoute, useValue: { paramMap: of(convertToParamMap({ code: 'program' })) } },
      ],
    });
    const fixture = TestBed.createComponent(AqPublicProgram);
    fixture.detectChanges();
    const root = fixture.nativeElement as HTMLElement;
    const form = root.querySelector('form')!;
    expect(form.querySelector('input[name="from"]')).toBeNull();
    form.querySelector<HTMLInputElement>('input[name="search"]')!.value = '  Science  ';
    form.querySelector<HTMLInputElement>('input[name="venue"]')!.value = 'Hall 1';
    failReplacement = true;
    form.requestSubmit();
    fixture.detectChanges();
    expect(program).toHaveBeenLastCalledWith('program', undefined, { search: 'Science', venue: 'Hall 1' });
    expect(root.querySelectorAll('li')).toHaveLength(0);
    expect(root.querySelector('.aq-more')).toBeNull();
    expect(form.querySelector<HTMLInputElement>('input[name="venue"]')!.value).toBe('Hall 1');

    failReplacement = false;
    root.querySelector<HTMLButtonElement>('button:not([type="submit"])')!.click();
    fixture.detectChanges();
    expect(program).toHaveBeenLastCalledWith('program', undefined, { search: 'Science', venue: 'Hall 1' });

    root.querySelector<HTMLButtonElement>('.aq-more')!.click();
    fixture.detectChanges();
    expect(program).toHaveBeenLastCalledWith('program', 'next', { search: 'Science', venue: 'Hall 1' });
    expect(root.querySelectorAll('li')).toHaveLength(2);

    form.querySelector<HTMLButtonElement>('button[type="button"]')!.click();
    expect(program).toHaveBeenLastCalledWith('program', undefined, undefined);
  });

  it('localizes the guest list while retaining the published URL, time zone and presenter names', () => {
    const value: Program = {
      timeZone: 'Asia/Tokyo',
      presentations: [{
        surveyEntryRef: 'target',
        startAt: '2026-11-29T00:00:00Z',
        presenterDisplayNames: ['First presenter', 'Second presenter'],
      }],
    };
    const program = vi.fn(() => of(value));
    TestBed.configureTestingModule({
      imports: [AqPublicProgram],
      providers: [
        provideRouter([]),
        { provide: AqApi, useValue: { program } },
        { provide: ActivatedRoute, useValue: { paramMap: of(convertToParamMap({ code: 'program' })) } },
      ],
    });
    const i18n = TestBed.inject(I18nService);
    const originalLocale = i18n.locale();
    const fixture = TestBed.createComponent(AqPublicProgram);
    try {
      i18n.setLocale('ja');
      fixture.detectChanges();
      const root = fixture.nativeElement as HTMLElement;
      const originalTime = root.querySelector('time')?.textContent;
      const path = root.querySelector('a')?.getAttribute('href');
      expect(path).toContain('/aq/surveys/target');
      expect(root.querySelector('h1')?.textContent).toBe('発表一覧');

      i18n.setLocale('en');
      fixture.detectChanges();

      expect(root.querySelector('main')?.lang).toBe('en');
      expect(root.querySelector<HTMLSelectElement>('select')?.value).toBe('en');
      expect(root.querySelector('h1')?.textContent).toBe('Presentations');
      expect(root.querySelector('a')?.textContent).toBe('Answer this presentation survey');
      expect(root.querySelector('a')?.getAttribute('href')).toBe(path);
      expect(root.querySelector('time')?.textContent).toContain('Asia/Tokyo');
      expect(root.querySelector('time')?.textContent).not.toBe(originalTime);
      expect(root.textContent).toContain('First presenter, Second presenter');
      expect(program).toHaveBeenCalledTimes(1);
    } finally {
      i18n.setLocale(originalLocale);
      fixture.detectChanges();
    }
  });
});
