import { Component, computed, effect, inject, input, linkedSignal, signal } from '@angular/core';
import { Subscription } from 'rxjs';
import { I18nService } from '../../core/i18n/i18n.service';
import { AqApi, aqSegment } from './aq-api';
import { bindFeedbackRefresh } from './aq-feedback';

@Component({
  selector: 'app-aq-target-report-count',
  template: `
    @if (count() !== null) {
      <p data-testid="aq-target-report-count">
        {{ locale() === 'ja' ? 'この対象の未解決の通報' : 'Unresolved reports for this target' }} {{ count() }}
      </p>
    }
  `,
})
export class AqTargetReportCount {
  readonly presentationId = input.required<string>();
  readonly targetId = input.required<string>();
  protected readonly locale = inject(I18nService).locale;
  private readonly api = inject(AqApi);
  private readonly revision = signal(0);
  private readonly path = computed(() =>
    'presentations/' + aqSegment(this.presentationId()) + '/survey-targets/' +
    aqSegment(this.targetId()) + '/feedback-report-count');
  private readonly scope = computed(() => ({ path: this.path(), revision: this.revision() }));
  protected readonly count = linkedSignal<{ path: string; revision: number }, number | null>({
    source: this.scope,
    computation: () => null,
  });
  private request?: Subscription;

  constructor() {
    effect(onCleanup => {
      const scope = this.scope();
      const request = this.api.read<{ unresolvedReportCount: number }>(scope.path).subscribe({
        next: result => {
          if (this.scope() === scope && Number.isSafeInteger(result.unresolvedReportCount) && result.unresolvedReportCount >= 0) {
            this.count.set(result.unresolvedReportCount);
          }
        },
        error: () => {
          if (this.scope() === scope) this.count.set(null);
        },
      });
      this.request = request;
      onCleanup(() => request.unsubscribe());
    });
    bindFeedbackRefresh(() => this.revision.update(value => value + 1), this.presentationId, () => {
      this.request?.unsubscribe();
      this.count.set(null);
    });
  }
}
