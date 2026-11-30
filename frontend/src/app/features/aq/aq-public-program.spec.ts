import { TestBed } from '@angular/core/testing';
import { ActivatedRoute, convertToParamMap, provideRouter } from '@angular/router';
import { of } from 'rxjs';
import { I18nService } from '../../core/i18n/i18n.service';
import { AqApi, Program } from './aq-api';
import { AqPublicProgram } from './aq-public-program';

describe('AqPublicProgram language', () => {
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
