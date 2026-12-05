import { Component, computed, input, output } from '@angular/core';
import type { AppLocale } from '../../core/i18n/i18n.service';
import { SurveyField } from './aq-api';
import { AQ_WORKSPACE_COPY } from './aq-workspace-copy';

type Constraints = NonNullable<SurveyField['constraints']>;
type NumericKey = Exclude<keyof Constraints, 'minimumDate' | 'maximumDate'>;
type DateKey = 'minimumDate' | 'maximumDate';

export type AqQuestionSettingChange =
  | { key: 'required'; value: boolean }
  | { key: NumericKey; value: number | undefined }
  | { key: DateKey; value: string | undefined };

export function applyQuestionSetting(field: SurveyField, change: AqQuestionSettingChange): SurveyField {
  if (change.key === 'required') return { ...field, required: change.value };
  const constraints = { ...field.constraints, [change.key]: change.value };
  return { ...field, constraints: Object.values(constraints).some(value => value !== undefined) ? constraints : undefined };
}

interface NumericSetting {
  key: NumericKey;
  label: keyof typeof AQ_WORKSPACE_COPY.constraintLabels;
  integer?: true;
}

const NUMBER_SETTINGS: readonly NumericSetting[] = [
  { key: 'minimum', label: 'minimum' },
  { key: 'maximum', label: 'maximum' },
  { key: 'step', label: 'step' },
];

const NUMERIC_SETTINGS: Partial<Record<SurveyField['type'], readonly NumericSetting[]>> = {
  text: [
    { key: 'minLength', label: 'minimumLength', integer: true },
    { key: 'maxLength', label: 'maximumLength', integer: true },
  ],
  number: NUMBER_SETTINGS,
  scale: NUMBER_SETTINGS,
  multipleChoice: [
    { key: 'minChoices', label: 'minimumChoices', integer: true },
    { key: 'maxChoices', label: 'maximumChoices', integer: true },
  ],
};

const ENGLISH_SETTINGS_COPY = {
  questionSettings: 'Question settings',
  required: 'Required',
  constraintLabels: {
    minimumLength: 'Minimum length',
    maximumLength: 'Maximum length',
    minimum: 'Minimum value',
    maximum: 'Maximum value',
    step: 'Step',
    minimumDate: 'Earliest date',
    maximumDate: 'Latest date',
    minimumChoices: 'Minimum selections',
    maximumChoices: 'Maximum selections',
  },
};

function validInteger(value: number | undefined, minimum: number, maximum = 2_147_483_647): boolean {
  return value == null || Number.isInteger(value) && value >= minimum && value <= maximum;
}

function validDecimal(value: number | undefined, positive = false): boolean {
  return value == null || Number.isFinite(value) && (!positive || value > 0);
}

function dateValueValid(value: string | undefined): boolean {
  if (value == null) return true;
  if (!/^\d{4}-\d{2}-\d{2}$/u.test(value) || value.startsWith('0000-')) return false;
  const date = new Date(value + 'T00:00:00Z');
  return !Number.isNaN(date.getTime()) && date.toISOString().slice(0, 10) === value;
}

function ordered<T extends string | number>(lower: T | undefined, upper: T | undefined): boolean {
  return lower == null || upper == null || lower <= upper;
}

export function validQuestionSettings(field: SurveyField): boolean {
  const rule = field.constraints ?? {};
  switch (field.type) {
    case 'text':
      return validInteger(rule.minLength, 0) && validInteger(rule.maxLength, 0)
        && ordered(rule.minLength, rule.maxLength);
    case 'number':
    case 'scale':
      return (field.type === 'number' || rule.minimum != null && rule.maximum != null && rule.step != null)
        && validDecimal(rule.minimum) && validDecimal(rule.maximum) && validDecimal(rule.step, true)
        && ordered(rule.minimum, rule.maximum);
    case 'date':
      return dateValueValid(rule.minimumDate) && dateValueValid(rule.maximumDate)
        && ordered(rule.minimumDate, rule.maximumDate);
    case 'multipleChoice': {
      const count = field.options?.length ?? 0;
      return validInteger(rule.minChoices, 0, count) && validInteger(rule.maxChoices, 1, count)
        && ordered(rule.minChoices, rule.maxChoices);
    }
    default:
      return true;
  }
}

@Component({
  selector: 'app-aq-question-settings',
  template: `
    <details>
      <summary>{{ copy().questionSettings }}</summary>
      <label>
        <input type="checkbox" [checked]="field().required" [disabled]="busy()"
          (change)="changed.emit({ key: 'required', value: $any($event.target).checked })">
        {{ copy().required }}
      </label>
      @for (setting of numericSettings(); track setting.key) {
        <label>
          {{ copy().constraintLabels[setting.label] }}
          <input type="number" [attr.data-setting]="setting.key" [attr.step]="setting.integer ? 1 : 'any'"
            [value]="field().constraints?.[setting.key] ?? ''" [disabled]="busy()"
            (input)="setNumeric(setting.key, $any($event.target))">
        </label>
      }
      @if (field().type === 'date') {
        <label>{{ copy().constraintLabels.minimumDate }}
          <input type="date" [value]="field().constraints?.minimumDate ?? ''" [disabled]="busy()"
            (input)="setDate('minimumDate', $any($event.target).value)">
        </label>
        <label>{{ copy().constraintLabels.maximumDate }}
          <input type="date" [value]="field().constraints?.maximumDate ?? ''" [disabled]="busy()"
            (input)="setDate('maximumDate', $any($event.target).value)">
        </label>
      }
    </details>
  `,
  styles: `
    details { margin-block: .5rem; }
    label { display: block; margin-block: .35rem; }
    input { font: inherit; color: inherit; }
    input:not([type=checkbox]) {
      display: block;
      max-inline-size: 100%;
      min-block-size: 2.75rem;
      background: var(--coglatas-color-bg-control);
      border: 1px solid var(--coglatas-color-border-strong);
      border-radius: .4rem;
      padding-inline: .4rem;
    }
    :focus-visible { outline: 2px solid var(--coglatas-color-focus); outline-offset: 3px; }
  `,
})
export class AqQuestionSettings {
  readonly field = input.required<SurveyField>();
  readonly busy = input(false);
  readonly changed = output<AqQuestionSettingChange>();
  readonly language = input<AppLocale>('ja');
  protected readonly copy = computed(() => this.language() === 'en' ? ENGLISH_SETTINGS_COPY : AQ_WORKSPACE_COPY);

  protected numericSettings(): readonly NumericSetting[] {
    return NUMERIC_SETTINGS[this.field().type] ?? [];
  }

  protected setNumeric(key: NumericKey, inputElement: HTMLInputElement): void {
    const value = !inputElement.value && !inputElement.validity.badInput ? undefined : inputElement.valueAsNumber;
    this.changed.emit({ key, value });
  }

  protected setDate(key: DateKey, value: string): void {
    this.changed.emit({ key, value: value || undefined });
  }
}
