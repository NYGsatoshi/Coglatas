import { Component, computed, inject, input, output } from '@angular/core';
import { I18nService } from '../../core/i18n/i18n.service';
import type { AnswerValue, SurveyField, SurveyLabelTranslations } from './aq-api';
import { AQ_PUBLIC_COPY } from './aq-public-copy';

@Component({
  selector: 'fieldset[aqSurveyQuestion]',
  templateUrl: './aq-survey-question.html',
  styleUrl: './aq-survey-question.css',
  host: {
    class: 'aq-question',
    '[attr.aria-describedby]': 'invalid() ? errorId() : null',
  },
})
export class AqSurveyQuestion {
  readonly field = input.required<SurveyField>({ alias: 'aqSurveyQuestion' });
  readonly index = input.required<number>();
  readonly answer = input<AnswerValue>();
  readonly invalid = input(false);
  readonly identifierPrefix = input('aq');
  readonly answerChanged = output<AnswerValue>();

  private readonly i18n = inject(I18nService);
  protected get copy() { return AQ_PUBLIC_COPY[this.i18n.locale()]; }
  protected readonly controlName = computed(() => this.identifierPrefix() + '-' + this.index());
  protected readonly errorId = computed(() => this.identifierPrefix() + '-field-error-' + this.index());
  protected readonly label = computed(() => this.displayLabel(this.field().label, this.field().constraints?.labelTranslations));

  protected displayLabel(label: string, translations?: SurveyLabelTranslations): string {
    return translations?.[this.i18n.locale()] ?? label;
  }

  protected chosen(option: string): boolean {
    const current = this.answer();
    return Array.isArray(current) && current.includes(option);
  }

  protected selectChoice(option: string, selected: boolean): void {
    const current = this.answer();
    const options = new Set(Array.isArray(current) ? current : []);
    if (selected) options.add(option);
    else options.delete(option);
    this.answerChanged.emit([...options]);
  }
}
