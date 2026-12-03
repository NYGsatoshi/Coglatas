import type { AppLocale } from '../../core/i18n/i18n.service';
import type { SurveyField, SurveyLabelTranslations } from './aq-api';

export function updateLabelTranslation(
  translations: SurveyLabelTranslations | undefined, locale: AppLocale, label: string,
): SurveyLabelTranslations | undefined {
  const updated = { ...translations };
  if (label.trim()) updated[locale] = label;
  else delete updated[locale];
  return updated.ja == null && updated.en == null ? undefined : updated;
}

export function updateQuestionLabelTranslation(field: SurveyField, locale: AppLocale, label: string): SurveyField {
  const constraints = { ...field.constraints };
  const translated = updateLabelTranslation(constraints.labelTranslations, locale, label);
  if (translated) constraints.labelTranslations = translated;
  else delete constraints.labelTranslations;
  return { ...field, constraints: Object.keys(constraints).length ? constraints : undefined };
}
