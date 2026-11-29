import { SurveyField } from './aq-api';
import { validQuestionSettings } from './aq-question-settings';

describe('AQ authoring question settings', () => {
  function field(type: SurveyField['type'], constraints?: SurveyField['constraints']): SurveyField {
    return { fieldKey: 'question', label: 'Question', type, required: false, constraints };
  }

  it('requires a bounded scale and a finite positive numeric step', () => {
    expect(validQuestionSettings(field('scale', { minimum: 1, maximum: 5, step: 1 }))).toBe(true);
    expect(validQuestionSettings(field('scale', { minimum: 1, maximum: 5 }))).toBe(false);
    expect(validQuestionSettings(field('number', { minimum: 5, maximum: 1 }))).toBe(false);
    expect(validQuestionSettings(field('number', { step: 0 }))).toBe(false);
    expect(validQuestionSettings(field('number', { step: Number.NaN }))).toBe(false);
  });

  it('compares date bounds and rejects normalized invalid calendar dates', () => {
    expect(validQuestionSettings(field('date', { minimumDate: '2024-02-29', maximumDate: '2024-03-01' }))).toBe(true);
    expect(validQuestionSettings(field('date', { minimumDate: '2023-02-29' }))).toBe(false);
    expect(validQuestionSettings(field('date', { minimumDate: '2024-03-01', maximumDate: '2024-02-29' }))).toBe(false);
  });

  it('checks whole choice bounds against the available options', () => {
    const question = { ...field('multipleChoice'), options: [{ optionKey: 'a', label: 'A' }, { optionKey: 'b', label: 'B' }] };
    expect(validQuestionSettings({ ...question, constraints: { minChoices: 1, maxChoices: 2 } })).toBe(true);
    expect(validQuestionSettings({ ...question, constraints: { minChoices: 1.5 } })).toBe(false);
    expect(validQuestionSettings({ ...question, constraints: { maxChoices: 3 } })).toBe(false);
  });
});
