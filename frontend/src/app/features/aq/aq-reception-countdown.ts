import { Component, computed, inject, input } from '@angular/core';
import { toSignal } from '@angular/core/rxjs-interop';
import { interval, map } from 'rxjs';
import { I18nService } from '../../core/i18n/i18n.service';
import { receptionInstant } from './aq-reception-time';

@Component({
  selector: 'app-aq-reception-countdown',
  template: `
    @if (countdown(); as value) {
      <p data-testid="aq-reception-countdown">
        @if (value.phase === 'ended') {
          {{ locale() === 'ja' ? '予定の受付時間は終了しました' : 'The scheduled reception window has ended' }}
        } @else if (locale() === 'ja') {
          {{ value.phase === 'upcoming' ? '受付開始予定まで' : '受付終了予定まで' }} {{ value.seconds }}秒
        } @else {
          {{ value.seconds }} s {{ value.phase === 'upcoming' ? 'until scheduled reception opens' : 'until scheduled reception closes' }}
        }
      </p>
    }
  `,
})
export class AqReceptionCountdown {
  readonly startsAt = input.required<string>();
  readonly endsAt = input.required<string>();
  protected readonly locale = inject(I18nService).locale;

  private readonly now = toSignal(interval(1000).pipe(map(() => Date.now())), { initialValue: Date.now() });
  private readonly start = computed(() => receptionInstant(this.startsAt(), 'UTC'));
  private readonly end = computed(() => receptionInstant(this.endsAt(), 'UTC'));

  protected readonly countdown = computed(() => {
    const start = this.start();
    const end = this.end();
    if (start === null || end === null || end <= start) return null;

    const now = BigInt(this.now()) * 10_000n;
    if (now >= end) return { phase: 'ended' };
    const upcoming = now < start;
    const remaining = (upcoming ? start : end) - now;
    return { phase: upcoming ? 'upcoming' : 'active', seconds: (remaining + 9_999_999n) / 10_000_000n };
  });
}
