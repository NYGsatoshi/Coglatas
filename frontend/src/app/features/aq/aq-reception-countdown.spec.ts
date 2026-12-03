import { signal } from '@angular/core';
import { TestBed } from '@angular/core/testing';
import { I18nService } from '../../core/i18n/i18n.service';
import { AqReceptionCountdown } from './aq-reception-countdown';

describe('AqReceptionCountdown', () => {
  beforeEach(() => {
    vi.useFakeTimers();
    vi.setSystemTime(new Date('2026-11-29T00:00:00Z'));
    TestBed.configureTestingModule({
      providers: [{ provide: I18nService, useValue: { locale: signal('en') } }],
    });
  });

  afterEach(() => vi.useRealTimers());

  it('updates at start and end boundaries using the selected effective schedule', () => {
    const fixture = TestBed.createComponent(AqReceptionCountdown);
    fixture.componentRef.setInput('startsAt', '2026-11-29T00:00:02+00:00');
    fixture.componentRef.setInput('endsAt', '2026-11-29T00:00:04Z');
    const label = () => {
      fixture.detectChanges();
      return fixture.nativeElement.querySelector('[data-testid="aq-reception-countdown"]')?.textContent.trim();
    };

    expect(label()).toBe('2 s until scheduled reception opens');
    vi.advanceTimersByTime(2000);
    expect(label()).toBe('2 s until scheduled reception closes');
    vi.advanceTimersByTime(2000);
    expect(label()).toBe('The scheduled reception window has ended');

    fixture.componentRef.setInput('startsAt', '2026-11-29T00:00:05Z');
    fixture.componentRef.setInput('endsAt', '2026-11-29T00:00:10Z');
    expect(label()).toBe('1 s until scheduled reception opens');
  });

  it('does not show a countdown for an invalid or empty schedule', () => {
    const fixture = TestBed.createComponent(AqReceptionCountdown);
    fixture.componentRef.setInput('startsAt', '2026-11-29T00:00:04Z');
    fixture.componentRef.setInput('endsAt', '2026-11-29T00:00:04Z');
    fixture.detectChanges();
    expect(fixture.nativeElement.querySelector('[data-testid="aq-reception-countdown"]')).toBeNull();

    fixture.componentRef.setInput('endsAt', 'invalid');
    fixture.detectChanges();
    expect(fixture.nativeElement.querySelector('[data-testid="aq-reception-countdown"]')).toBeNull();
  });
});
