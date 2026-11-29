import { Component, computed, inject, input, linkedSignal, signal } from '@angular/core';
import { I18nService } from '../../core/i18n/i18n.service';
import type { SurveyField } from './aq-api';
import { AqDescriptionView } from './aq-description-view';
import { maximumAqDescriptionLength } from './aq-description';
import { AqSurveyQuestion } from './aq-survey-question';

type Viewport = 'desktop' | 'phone';
type ColorRole = 'background' | 'text' | 'actionBackground' | 'actionText';
type Palette = Readonly<Record<ColorRole, string>>;
const light: Palette = { background: '#FFFFFF', text: '#29374C', actionBackground: '#315BD8', actionText: '#F0F4FA' };
const presets = {
  standard: light,
  school: { ...light, actionBackground: '#087B65' },
  event: { ...light, actionBackground: '#6753BD' },
  business: { ...light, actionBackground: '#29374C' },
  dark: { background: '#0B141D', text: '#D6E1F0', actionBackground: '#0669DF', actionText: '#F2F5FB' },
} as const;
type Preset = keyof typeof presets;

const colors: readonly ColorRole[] = ['background', 'text', 'actionBackground', 'actionText'];
const fonts = {
  coglatas: 'var(--coglatas-font-family)', systemSans: 'system-ui, sans-serif', systemSerif: 'serif',
} as const;
const radii = {
  none: 'var(--coglatas-radius-none)', small: 'var(--coglatas-radius-sm)', medium: 'var(--coglatas-radius-md)',
  large: 'var(--coglatas-radius-lg)', extraLarge: 'var(--coglatas-radius-xl)',
} as const;
const spacing = {
  compact: 'var(--coglatas-space-2)', comfortable: 'var(--coglatas-space-4)', spacious: 'var(--coglatas-space-5)',
} as const;
const text = {
  ja: {
    preview: 'フォームの表示をプレビュー', only: '編集中の設問を表示します。プレビューの設定は保存されません。',
    description: '説明文（プレビュー用）',
    descriptionHint: '改行、リスト、強調、HTTPS リンクのラベルをプレビューできます。入力した説明文は保存されません。',
    theme: 'テーマ', standard: '標準', school: '学校', event: 'イベント', business: 'ビジネス', dark: 'ダーク',
    width: '表示幅', desktop: 'デスクトップ', phone: 'スマートフォン',
    empty: 'プレビューする設問がありません。', title: 'フォーム', customize: '表示を調整',
    background: '背景色', text: '文字色', actionBackground: '送信ボタンの背景色', actionText: '送信ボタンの文字色',
    font: '書体', coglatas: '標準', systemSans: 'ゴシック', systemSerif: '明朝',
    corners: '角の丸み', none: 'なし', small: '小', medium: '中', large: '大', extraLarge: '特大',
    spacing: '間隔', compact: '狭い', comfortable: '標準', spacious: '広い',
    contrast: '以下の色を調整してください。コントラストが不足しています。',
    contrastDetail: (ratio: string, minimum: string) => `現在 ${ratio}:1、必要 ${minimum}:1`, submit: '送信',
  },
  en: {
    preview: 'Preview form appearance', only: 'Preview the current draft questions. Preview settings are temporary.',
    description: 'Sample description',
    descriptionHint: 'Preview line breaks, lists, emphasis, and HTTPS link labels. The sample is temporary.',
    theme: 'Theme', standard: 'Standard', school: 'School', event: 'Event', business: 'Business', dark: 'Dark',
    width: 'Width', desktop: 'Desktop', phone: 'Phone',
    empty: 'There are no questions to preview.', title: 'Form', customize: 'Customize appearance',
    background: 'Background color', text: 'Text color', actionBackground: 'Submit button background',
    actionText: 'Submit button text', font: 'Font', coglatas: 'Default', systemSans: 'System sans', systemSerif: 'System serif',
    corners: 'Corner radius', none: 'None', small: 'Small', medium: 'Medium', large: 'Large', extraLarge: 'Extra large',
    spacing: 'Spacing', compact: 'Compact', comfortable: 'Comfortable', spacious: 'Spacious',
    contrast: 'Adjust these colors to improve contrast.',
    contrastDetail: (ratio: string, minimum: string) => `Current ${ratio}:1, required ${minimum}:1`, submit: 'Submit',
  },
} as const;

function contrast(first: string, second: string): number {
  const a = luminance(first);
  const b = luminance(second);
  return (Math.max(a, b) + 0.05) / (Math.min(a, b) + 0.05);
}

function luminance(rgb: string): number {
  return [0.2126, 0.7152, 0.0722].reduce((result, coefficient, channel) => {
    const start = 1 + channel * 2;
    const value = Number.parseInt(rgb.slice(start, start + 2), 16) / 255;
    return result + coefficient * (value <= 0.04045 ? value / 12.92 : ((value + 0.055) / 1.055) ** 2.4);
  }, 0);
}

@Component({
  selector: 'app-aq-design-preview',
  imports: [AqDescriptionView, AqSurveyQuestion],
  templateUrl: './aq-design-preview.html',
  styleUrl: './aq-design-preview.css',
  host: { '[attr.lang]': 'i18n.localeTag()' },
})
export class AqDesignPreview {
  readonly formId = input.required<string>();
  readonly title = input.required<string>();
  readonly fields = input.required<readonly SurveyField[]>();
  protected readonly i18n = inject(I18nService);
  protected get copy() { return text[this.i18n.locale()]; }
  protected readonly open = signal(false);
  protected readonly description = linkedSignal({ source: this.formId, computation: () => '' });
  protected readonly descriptionLimit = maximumAqDescriptionLength;
  protected readonly preset = signal<Preset>('standard');
  protected readonly viewport = signal<Viewport>('desktop');
  protected readonly font = signal<keyof typeof fonts>('coglatas');
  protected readonly radius = signal<keyof typeof radii>('medium');
  protected readonly gap = signal<keyof typeof spacing>('comfortable');
  private readonly customColors = signal<Partial<Palette>>({});
  protected readonly colorRoles = colors;
  protected readonly presetOptions = Object.keys(presets) as Preset[];
  protected readonly fontOptions = Object.keys(fonts) as (keyof typeof fonts)[];
  protected readonly radiusOptions = Object.keys(radii) as (keyof typeof radii)[];
  protected readonly spacingOptions = Object.keys(spacing) as (keyof typeof spacing)[];
  protected readonly palette = computed<Palette>(() => ({ ...presets[this.preset()], ...this.customColors() }));
  protected readonly fontValue = computed(() => fonts[this.font()]);
  protected readonly radiusValue = computed(() => radii[this.radius()]);
  protected readonly gapValue = computed(() => spacing[this.gap()]);
  protected readonly contrastFailures = computed(() => {
    const palette = this.palette();
    return ([
      ['text', 'background', 4.5],
      ['actionText', 'actionBackground', 4.5],
      ['actionBackground', 'background', 3],
    ] as const).map(([from, to, minimum]) => ({ from, to, minimum, ratio: contrast(palette[from], palette[to]) }))
      .filter(issue => issue.ratio < issue.minimum);
  });

  protected contrastDetail(ratio: number, minimum: number): string {
    // Round down so a near-threshold failure never displays as a passing ratio.
    return this.copy.contrastDetail(this.i18n.formatNumber(Math.floor(ratio * 100) / 100), this.i18n.formatNumber(minimum));
  }

  protected setPreset(value: string): void {
    if (!Object.hasOwn(presets, value)) return;
    this.preset.set(value as Preset);
    this.customColors.set({});
    this.font.set('coglatas');
    this.radius.set(value === 'event' ? 'extraLarge' : value === 'business' ? 'small' : 'medium');
    this.gap.set(value === 'school' ? 'spacious' : 'comfortable');
  }

  protected setViewport(value: string): void {
    if (value === 'desktop' || value === 'phone') this.viewport.set(value);
  }

  protected setColor(role: ColorRole, value: string): void {
    if (value.length === 7 && /^#[0-9a-f]{6}$/iu.test(value)) {
      this.customColors.update(previous => ({ ...previous, [role]: value.toUpperCase() }));
    }
  }

  protected setFont(value: string): void {
    if (Object.hasOwn(fonts, value)) this.font.set(value as keyof typeof fonts);
  }

  protected setRadius(value: string): void {
    if (Object.hasOwn(radii, value)) this.radius.set(value as keyof typeof radii);
  }

  protected setGap(value: string): void {
    if (Object.hasOwn(spacing, value)) this.gap.set(value as keyof typeof spacing);
  }
}
