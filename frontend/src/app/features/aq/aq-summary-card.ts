import { DecimalPipe } from '@angular/common';
import { Component, input } from '@angular/core';
import { AQ_WORKSPACE_COPY } from './aq-workspace-copy';

export interface QuestionSummary {
  fieldKey: string;
  labels?: string[];
  denominator: number;
  mean?: number;
  statistics?: {
    mean: string;
    median: string;
    lowerQuartile: string;
    upperQuartile: string;
    populationStandardDeviation: number;
    modes: string[];
    frequencies: { value: string; responses: number }[];
  };
  distribution?: { optionKey: string; responses: number; labels?: string[] }[];
}

@Component({
  selector: 'app-aq-question-summary-card',
  imports: [DecimalPipe],
  template: `
    <h3>{{ question().labels?.join(' / ') || copy.unavailableQuestionLabel }}</h3>
    <p>{{ copy.validAnswers }} {{ question().denominator }}
      @if (question().mean !== undefined) { · {{ copy.mean }} {{ question().statistics?.mean ?? question().mean }} }
    </p>
    @if (question().statistics; as stats) {
      <dl class="aq-numeric-statistics">
        <dt>{{ copy.median }}</dt><dd>{{ stats.median }}</dd>
        <dt>{{ copy.mode }}</dt><dd>{{ stats.modes.join(', ') }}</dd>
        <dt>{{ copy.populationDeviation }}</dt><dd>{{ stats.populationStandardDeviation | number:'1.0-6' }}</dd>
        <dt>{{ copy.lowerQuartile }}</dt><dd>{{ stats.lowerQuartile }}</dd>
        <dt>{{ copy.upperQuartile }}</dt><dd>{{ stats.upperQuartile }}</dd>
      </dl>
      <details>
        <summary>{{ copy.numericFrequency }}</summary>
        <table>
          <thead><tr><th scope="col">{{ copy.numericValue }}</th><th scope="col">{{ copy.validAnswers }}</th></tr></thead>
          <tbody>
            @for (item of stats.frequencies; track item.value) {
              <tr><td>{{ item.value }}</td><td>{{ item.responses }}</td></tr>
            }
          </tbody>
        </table>
      </details>
    }
    @for (option of question().distribution ?? []; track option.optionKey) {
      <div class="aq-distribution">
        <p><span>{{ option.labels?.join(' / ') || copy.unavailableChoiceLabel }}</span><strong>{{ option.responses }}{{ copy.countSuffix }}</strong></p>
        @if (canShowBar(option.responses, question().denominator)) {
          <meter aria-hidden="true" min="0" [attr.max]="question().denominator"
            [attr.value]="option.responses"></meter>
        }
      </div>
    }
  `,
  styles: `
    :host { display: block; min-inline-size: 0; }
    h3 { color: var(--coglatas-color-text-heading); margin: 0; font-size: 1rem; }
    p { margin: .35rem 0; }
    .aq-numeric-statistics { display: grid; grid-template-columns: minmax(0, auto) minmax(0, 1fr); gap: .25rem .75rem; }
    .aq-numeric-statistics dd { margin: 0; overflow-wrap: anywhere; }
    table { margin-block: .5rem; border-spacing: .75rem .25rem; text-align: start; }
    .aq-distribution { margin-block-start: .75rem; }
    .aq-distribution p { display: flex; flex-wrap: wrap; justify-content: space-between; gap: .5rem; }
    .aq-distribution meter { display: block; inline-size: 100%; block-size: 1rem; accent-color: var(--coglatas-color-action-primary); }
  `,
})
export class AqQuestionSummaryCard {
  readonly question = input.required<QuestionSummary>();
  protected readonly copy = AQ_WORKSPACE_COPY;

  protected canShowBar(count: number, denominator: number): boolean {
    return Number.isSafeInteger(count) && Number.isSafeInteger(denominator) &&
      denominator > 0 && count >= 0 && count <= denominator;
  }
}
