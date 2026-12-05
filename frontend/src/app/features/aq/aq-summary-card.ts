import { DecimalPipe } from '@angular/common';
import { Component, computed, inject, input } from '@angular/core';
import { I18nService } from '../../core/i18n/i18n.service';
import { AQ_SUMMARY_COPY } from './aq-summary-copy';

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
  host: { '[attr.lang]': 'i18n.localeTag()' },
  template: `
    @let questionLabel = question().labels?.join(' / ') || copy.unavailableQuestionLabel;
    <h3>{{ questionLabel }}</h3>
    <p>{{ copy.validAnswers }} {{ question().denominator }}
      @if (question().mean !== undefined) { · {{ copy.mean }} {{ question().statistics?.mean ?? question().mean }} }
    </p>
    @if (question().denominator > 0 && question().statistics; as stats) {
      @let plot = numericPlot();
      <dl class="aq-numeric-statistics">
        <dt>{{ copy.mode }}</dt><dd>{{ stats.modes.join(', ') }}</dd>
        <dt>{{ copy.populationDeviation }}</dt><dd>{{ stats.populationStandardDeviation | number:'1.0-6' }}</dd>
        @if (!plot) {
          <dt>{{ copy.median }}</dt><dd>{{ stats.median }}</dd>
          <dt>{{ copy.lowerQuartile }}</dt><dd>{{ stats.lowerQuartile }}</dd>
          <dt>{{ copy.upperQuartile }}</dt><dd>{{ stats.upperQuartile }}</dd>
        }
      </dl>
      @if (plot) {
        <div class="aq-box-plot" aria-hidden="true">
          <div class="aq-box-plot-track">
            <span class="aq-box-whisker" [style.inset-inline-start.%]="plot.start"
              [style.inline-size.%]="plot.span"></span>
            <span class="aq-box-cap" [style.inset-inline-start.%]="plot.start"></span>
            <span class="aq-box-cap" [style.inset-inline-start.%]="plot.start + plot.span"></span>
            <span class="aq-box-range" [style.inset-inline-start.%]="plot.lowerQuartile"
              [style.inline-size.%]="plot.upperQuartile - plot.lowerQuartile"></span>
            <span class="aq-box-median" [style.inset-inline-start.%]="plot.median"></span>
          </div>
          <div class="aq-box-axis">
            <span>{{ plot.minimum }}</span>
            @if (plot.minimum !== plot.maximum) { <span>{{ plot.maximum }}</span> }
          </div>
        </div>
        <table class="aq-box-values">
          <caption>{{ questionLabel }} · {{ copy.numericBoxPlot }}</caption>
          <tbody>
            <tr><th scope="row">{{ copy.minimum }}</th><td>{{ plot.minimum }}</td></tr>
            <tr><th scope="row">{{ copy.lowerQuartile }}</th><td>{{ stats.lowerQuartile }}</td></tr>
            <tr><th scope="row">{{ copy.median }}</th><td>{{ stats.median }}</td></tr>
            <tr><th scope="row">{{ copy.upperQuartile }}</th><td>{{ stats.upperQuartile }}</td></tr>
            <tr><th scope="row">{{ copy.maximum }}</th><td>{{ plot.maximum }}</td></tr>
          </tbody>
        </table>
      }
      @if (stats.frequencies.length) {
        <details>
          <summary>{{ copy.numericFrequency }}</summary>
          <table>
            <caption>{{ questionLabel }} · {{ copy.numericFrequency }}</caption>
            <thead>
              <tr>
                <th scope="col">{{ copy.numericValue }}</th>
                <th scope="col">{{ copy.numericFrequencyCount }}
                  @if (showFrequencyScale()) {
                    <span class="aq-frequency-axis">
                      <span>0</span><span>{{ copy.responseCount(question().denominator) }}</span>
                    </span>
                  }
                </th>
              </tr>
            </thead>
            <tbody>
              @for (item of stats.frequencies; track item.value) {
                <tr>
                  <th scope="row">{{ item.value }}</th>
                  <td class="aq-frequency-count">{{ item.responses }}
                    @if (canShowBar(item.responses, question().denominator)) {
                      <meter aria-hidden="true" min="0" [attr.max]="question().denominator"
                        [attr.value]="item.responses"></meter>
                    }
                  </td>
                </tr>
              }
            </tbody>
          </table>
        </details>
      }
      @if (numericHistogram(); as bins) {
        <details class="aq-histogram">
          <summary>{{ copy.numericHistogram }}</summary>
          <table>
            <caption>{{ questionLabel }} · {{ copy.numericHistogram }}</caption>
            <thead><tr>
              <th scope="col">{{ copy.numericRange }}</th>
              <th scope="col">{{ copy.numericRangeCount }}
                <span class="aq-frequency-axis">
                  <span>0</span><span>{{ copy.responseCount(question().denominator) }}</span>
                </span>
              </th>
            </tr></thead>
            <tbody>
              @for (bin of bins; track bin.start) {
                <tr>
                  <th scope="row">{{ copy.histogramRange(bin.start, bin.end, $last) }}</th>
                  <td>{{ bin.responses }}
                    <meter aria-hidden="true" min="0" [attr.max]="question().denominator"
                      [attr.value]="bin.responses"></meter>
                  </td>
                </tr>
              }
            </tbody>
          </table>
        </details>
      }
    }
    @if (question().distribution; as distribution) {
      @if (distribution.length) {
        <table class="aq-choice-distribution">
          <caption>{{ questionLabel }} · {{ copy.choiceDistribution }}</caption>
          <thead><tr><th scope="col">{{ copy.choiceDistributionOption }}</th><th scope="col">{{ copy.choiceDistributionCount }}</th></tr></thead>
          <tbody>
            @for (option of distribution; track option.optionKey) {
              <tr>
                <th scope="row">{{ option.labels?.join(' / ') || copy.unavailableChoiceLabel }}</th>
                <td>
                  {{ copy.responseCount(option.responses) }}
                  @if (canShowBar(option.responses, question().denominator)) {
                    <meter aria-hidden="true" min="0" [attr.max]="question().denominator"
                      [attr.value]="option.responses"></meter>
                  }
                </td>
              </tr>
            }
          </tbody>
        </table>
      }
    }
  `,
  styles: `
    :host { display: block; min-inline-size: 0; }
    h3 { color: var(--coglatas-color-text-heading); margin: 0; font-size: 1rem; }
    p { margin: .35rem 0; }
    .aq-numeric-statistics { display: grid; grid-template-columns: minmax(0, auto) minmax(0, 1fr); gap: .25rem .75rem; }
    .aq-numeric-statistics dd { margin: 0; overflow-wrap: anywhere; }
    table { margin-block: .5rem; border-spacing: .75rem .25rem; text-align: start; }
    .aq-box-plot { margin-block: .75rem; }
    .aq-box-plot-track { block-size: 1.5rem; position: relative; margin-inline: .125rem; }
    .aq-box-plot-track span { position: absolute; box-sizing: border-box; }
    .aq-box-whisker { inset-block-start: .75rem; border-block-start: 2px solid currentColor; }
    .aq-box-cap { inset-block-start: .35rem; block-size: .8rem; border-inline-start: 2px solid currentColor; }
    .aq-box-range { inset-block: .125rem; border: 2px solid currentColor; background: var(--coglatas-color-bg-elevated); }
    .aq-box-median { inset-block: .125rem; border-inline-start: 2px solid currentColor; }
    .aq-box-axis { display: flex; justify-content: space-between; gap: .75rem; }
    .aq-box-axis span, .aq-box-values td, th { overflow-wrap: anywhere; }
    .aq-box-axis span:last-child { text-align: end; }
    .aq-box-axis span:only-child { margin-inline: auto; }
    caption { text-align: start; font-weight: 600; }
    .aq-frequency-axis { display: flex; justify-content: space-between; gap: .5rem; font-weight: normal; }
    .aq-frequency-count meter, .aq-histogram meter { min-inline-size: 4rem; }
    .aq-choice-distribution { inline-size: 100%; }
    .aq-choice-distribution td { inline-size: 40%; }
    meter { display: block; inline-size: 100%; block-size: 1rem;
      accent-color: var(--coglatas-color-action-primary); }
  `,
})
export class AqQuestionSummaryCard {
  readonly question = input.required<QuestionSummary>();
  protected readonly i18n = inject(I18nService);
  protected get copy() { return AQ_SUMMARY_COPY[this.i18n.locale()]; }
  protected readonly showFrequencyScale = computed(() => {
    const { denominator, statistics } = this.question();
    return statistics?.frequencies.some(item => this.canShowBar(item.responses, denominator)) ?? false;
  });
  protected readonly numericPlot = computed(() => {
    const { denominator, statistics } = this.question();
    if (!statistics?.frequencies.length || !Number.isSafeInteger(denominator) || denominator <= 0) return null;

    const minimum = statistics.frequencies[0].value;
    const maximum = statistics.frequencies[statistics.frequencies.length - 1].value;
    const values = [minimum, statistics.lowerQuartile, statistics.median, statistics.upperQuartile, maximum];
    const [start, lower, center, upper, end] = values.map(scaledSummaryDecimal);
    if (start === null || lower === null || center === null || upper === null || end === null ||
        start > lower || lower > center || center > upper || upper > end) return null;

    const range = end - start;
    const position = (value: bigint) => range === 0n ? 50 : Number((value - start) * 10_000n / range) / 100;
    return {
      minimum, maximum, start: position(start), span: position(end) - position(start),
      lowerQuartile: position(lower), median: position(center), upperQuartile: position(upper),
    };
  });

  protected readonly numericHistogram = computed(() => {
    const { denominator, statistics } = this.question();
    // The exact-frequency table already gives a clearer view for a few distinct values.
    if (!statistics || statistics.frequencies.length < 4 ||
        !Number.isSafeInteger(denominator) || denominator <= 0) return null;

    const frequencies: { value: bigint; responses: number }[] = [];
    let total = 0;
    let previous: bigint | null = null;
    for (const item of statistics.frequencies) {
      const value = scaledSummaryDecimal(item.value);
      if (value === null || (previous !== null && value <= previous) ||
          !this.canShowBar(item.responses, denominator) || item.responses === 0 ||
          item.responses > denominator - total) return null;

      frequencies.push({ value, responses: item.responses });
      total += item.responses;
      previous = value;
    }
    // Do not derive bins or their boundaries from a partial frequency release.
    if (total !== denominator) return null;

    const start = frequencies[0].value;
    const range = frequencies[frequencies.length - 1].value - start;
    const count = Math.min(frequencies.length, 8);
    if (range < BigInt(count)) return null;

    const size = BigInt(count);
    // Round internal edges up to the next server decimal unit. The final edge includes the maximum.
    const edge = (index: number) => formatSummaryDecimal(start + (range * BigInt(index) + size - 1n) / size);
    const bins = Array.from({ length: count }, (_, index) => ({
      start: edge(index), end: edge(index + 1), responses: 0,
    }));
    for (const { value, responses } of frequencies) {
      const index = Math.min(Number((value - start) * size / range), count - 1);
      bins[index].responses += responses;
    }
    return bins;
  });

  protected canShowBar(count: number, denominator: number): boolean {
    return Number.isSafeInteger(count) && Number.isSafeInteger(denominator) &&
      denominator > 0 && count >= 0 && count <= denominator;
  }
}

function scaledSummaryDecimal(value: string): bigint | null {
  const match = /^(-?)(\d{1,29})(?:\.(\d{1,28}))?(?:[Ee]([+-]?\d{1,2}))?$/u.exec(value);
  if (!match) return null;

  const [, sign, whole, fraction = '', exponent = '0'] = match;
  const decimalExponent = Number(exponent);
  const scale = 28 - fraction.length + decimalExponent;
  if (scale < 0 || decimalExponent > 28) return null;

  return BigInt(sign + whole + fraction) * 10n ** BigInt(scale);
}

function formatSummaryDecimal(value: bigint): string {
  const sign = value < 0n ? '-' : '';
  const digits = (value < 0n ? -value : value).toString().padStart(29, '0');
  const decimalPoint = digits.length - 28;
  let fractionEnd = digits.length;
  while (fractionEnd > decimalPoint && digits[fractionEnd - 1] === '0') {
    fractionEnd--;
  }
  const whole = digits.slice(0, decimalPoint);
  const fraction = digits.slice(decimalPoint, fractionEnd);
  return fraction ? sign + whole + '.' + fraction : sign + whole;
}
