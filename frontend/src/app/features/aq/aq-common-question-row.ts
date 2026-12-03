import { Component, input, output } from '@angular/core';
import { SurveyField } from './aq-api';
import { AqQuestionSettingChange, AqQuestionSettings } from './aq-question-settings';

@Component({
  selector: 'app-aq-common-question-row',
  imports: [AqQuestionSettings],
  template: `
    <label>{{ label() }}
      <input type="text" [attr.maxlength]="labelMaxLength()" [value]="field().label" [readOnly]="busy()"
        (input)="labelChanged.emit($any($event.target).value)">
    </label>
    <ng-content />
    <app-aq-question-settings [attr.lang]="settingsLanguage()" [field]="field()" [busy]="busy()"
      (changed)="settingChanged.emit($event)" />
  `,
  styles: `
    :host, label { display: block; min-inline-size: 0; }
    input {
      display: block;
      inline-size: 100%;
      box-sizing: border-box;
      min-block-size: 2.75rem;
      font: inherit;
      color: inherit;
      background: var(--coglatas-color-bg-control);
      border: 1px solid var(--coglatas-color-border-strong);
      border-radius: .4rem;
      padding: .4rem .6rem;
    }
    input:focus-visible { outline: 2px solid var(--coglatas-color-focus); outline-offset: 3px; }
  `,
})
export class AqCommonQuestionRow {
  readonly label = input.required<string>();
  readonly field = input.required<SurveyField>();
  readonly busy = input(false);
  readonly labelMaxLength = input<number | null>(null);
  readonly settingsLanguage = input<string | null>(null);
  readonly labelChanged = output<string>();
  readonly settingChanged = output<AqQuestionSettingChange>();
}
