import { TestBed } from '@angular/core/testing';
import { I18nService } from '../../core/i18n/i18n.service';
import { AqQuestionSummaryCard, QuestionSummary } from './aq-summary-card';

describe('AqQuestionSummaryCard', () => {
  let initialLocale: ReturnType<I18nService['locale']>;

  beforeEach(() => {
    const i18n = TestBed.inject(I18nService);
    initialLocale = i18n.locale();
    i18n.setLocale('ja');
  });

  afterEach(() => TestBed.inject(I18nService).setLocale(initialLocale));

  function render(question: QuestionSummary) {
    const fixture = TestBed.createComponent(AqQuestionSummaryCard);
    fixture.componentRef.setInput('question', question);
    fixture.detectChanges();
    return fixture.nativeElement as HTMLElement;
  }

  it('uses the released denominator and each released count without deriving missing categories', () => {
    const root = render({
      fieldKey: 'internal-field-key', labels: ['Choices', 'Earlier choices'], denominator: 5,
      distribution: [
        { optionKey: 'internal-first-key', responses: 4, labels: ['Blue', 'Sky blue'] },
        { optionKey: 'internal-second-key', responses: 3, labels: ['Green'] },
      ],
    });
    const meters = Array.from(root.querySelectorAll<HTMLMeterElement>('meter'));
    expect(meters.map(meter => [meter.value, meter.max])).toEqual([[4, 5], [3, 5]]);
    expect(root.textContent).toContain('Choices / Earlier choices');
    expect(root.textContent).toContain('Blue / Sky blue');
    expect(root.textContent).toContain('Green');
    expect(root.textContent).not.toContain('internal-');
    expect(root.textContent).toContain('4件');
    expect(root.textContent).toContain('3件');
    expect(meters.every(meter => meter.getAttribute('aria-hidden') === 'true')).toBe(true);
    const table = root.querySelector('.aq-choice-distribution')!;
    expect(table.querySelector('caption')?.textContent).toBe('Choices / Earlier choices · 選択肢の分布');
    expect(Array.from(table.querySelectorAll('thead th[scope="col"]'), header => header.textContent))
      .toEqual(['選択肢', '選択した回答数']);
    expect(Array.from(table.querySelectorAll('tbody tr'), row =>
      [row.querySelector('th[scope="row"]')?.textContent, row.querySelector('td')?.textContent?.trim()]))
      .toEqual([['Blue / Sky blue', '4件'], ['Green', '3件']]);
  });

  it('switches chart and table labels while preserving source labels and released numeric values', () => {
    const fixture = TestBed.createComponent(AqQuestionSummaryCard);
    const value = '79228162514264337593543950334';
    fixture.componentRef.setInput('question', {
      fieldKey: 'protected-field', labels: ['設問', 'Earlier question'], denominator: 2,
      // Exercise the numeric and choice renderers with a synthetic projection.
      mean: 1, statistics: {
        mean: value, median: value, lowerQuartile: value, upperQuartile: value,
        populationStandardDeviation: 0, modes: [value], frequencies: [{ value, responses: 2 }],
      },
      distribution: [{ optionKey: 'protected-option', labels: ['選択肢 A'], responses: 1 }],
    } satisfies QuestionSummary);
    fixture.detectChanges();
    const root = fixture.nativeElement as HTMLElement;
    const totals = () => Array.from(root.querySelectorAll<HTMLMeterElement>('meter'), meter => [meter.value, meter.max]);
    expect(root.lang).toBe('ja');
    expect(root.querySelector('h3')?.textContent).toBe('設問 / Earlier question');
    expect(root.querySelector('details summary')?.textContent).toBe('度数分布');
    expect(root.querySelector('.aq-choice-distribution td')?.textContent?.trim()).toBe('1件');

    TestBed.inject(I18nService).setLocale('en');
    fixture.detectChanges();
    expect(root.lang).toBe('en');
    expect(root.querySelector('h3')?.textContent).toBe('設問 / Earlier question');
    expect(root.querySelector('p')?.textContent).toContain('Valid responses 2');
    expect(root.querySelector('.aq-box-values caption')?.textContent).toBe('設問 / Earlier question · Box plot values');
    expect(root.querySelector('.aq-box-values td')?.textContent).toBe(value);
    expect(root.querySelector('details summary')?.textContent).toBe('Frequency distribution');
    expect(root.querySelector('.aq-frequency-axis span:last-child')?.textContent).toBe('2 responses');
    expect(root.querySelector('.aq-choice-distribution tbody th')?.textContent).toBe('選択肢 A');
    expect(root.querySelector('.aq-choice-distribution td')?.textContent?.trim()).toBe('1 response');
    expect(totals()).toEqual([[2, 2], [1, 2]]);
    expect(root.textContent).not.toContain('protected-');
  });

  it('keeps text counts but omits a misleading bar for an invalid or empty denominator', () => {
    const empty = render({ fieldKey: 'empty', denominator: 0, distribution: [{ optionKey: 'first', responses: 0 }] });
    expect(empty.querySelectorAll('meter')).toHaveLength(0);
    expect(empty.textContent).toContain('0件');
    expect(empty.textContent).toContain('質問名を確認できません');
    expect(empty.textContent).toContain('選択肢名を確認できません');
    expect(empty.textContent).not.toContain('first');
    const inconsistent = render({ fieldKey: 'count', denominator: 2, distribution: [{ optionKey: 'first', responses: 3 }] });
    expect(inconsistent.querySelectorAll('meter')).toHaveLength(0);
    expect(inconsistent.textContent).toContain('3件');
  });

  it('shows projected numeric statistics and frequencies with their labels', () => {
    const root = render({
      fieldKey: 'scale', labels: ['Rating'], denominator: 9, mean: 3,
      statistics: {
        mean: '3', median: '3', lowerQuartile: '1', upperQuartile: '5', populationStandardDeviation: Math.sqrt(32 / 9),
        modes: ['1', '5'], frequencies: [{ value: '1', responses: 4 }, { value: '3', responses: 1 }, { value: '5', responses: 4 }],
      },
    });
    expect(root.querySelector('dl')?.textContent).toContain('最頻値1, 5');
    expect(root.querySelector('dl')?.textContent).toContain('母標準偏差1.885618');
    expect(Array.from(root.querySelectorAll('.aq-box-values td'), cell => cell.textContent?.trim()))
      .toEqual(['1', '1', '3', '5', '5']);
    expect(root.querySelector('.aq-box-values caption')?.textContent).toBe('Rating · 箱ひげ図の値');
    expect(root.querySelector('details caption')?.textContent).toBe('Rating · 度数分布');
    expect(Array.from(root.querySelectorAll('.aq-frequency-axis span'), label => label.textContent))
      .toEqual(['0', '9件']);
    expect(Array.from(root.querySelectorAll('details tbody tr'), row =>
      Array.from(row.querySelectorAll('th,td'), cell => cell.textContent?.trim())))
      .toEqual([['1', '4'], ['3', '1'], ['5', '4']]);
    expect(Array.from(root.querySelectorAll<HTMLMeterElement>('details meter'), meter => [meter.value, meter.max]))
      .toEqual([[4, 9], [1, 9], [4, 9]]);
  });

  it('does not manufacture a distribution for a mean-only or omitted distribution', () => {
    const root = render({ fieldKey: 'number', denominator: 4, mean: 0 });
    expect(root.textContent).toContain('平均 0');
    expect(root.querySelectorAll('meter')).toHaveLength(0);
    expect(root.querySelector('.aq-box-plot')).toBeNull();
    expect(root.querySelector('.aq-box-values')).toBeNull();
    expect(root.querySelector('.aq-choice-distribution')).toBeNull();
    expect(root.querySelector('details')).toBeNull();
  });

  it('plots close decimal extremes at distinct positions and retains the exact table labels', () => {
    const minimum = '79228162514264337593543950330';
    const lowerQuartile = '79228162514264337593543950331';
    const median = '79228162514264337593543950332';
    const upperQuartile = '79228162514264337593543950333';
    const maximum = '79228162514264337593543950334';
    const root = render({
      fieldKey: 'number', denominator: 2,
      statistics: {
        mean: median, median, lowerQuartile, upperQuartile, populationStandardDeviation: 2,
        modes: [minimum, maximum], frequencies: [{ value: minimum, responses: 1 }, { value: maximum, responses: 1 }],
      },
    });
    const box = root.querySelector<HTMLElement>('.aq-box-range')!;
    const center = root.querySelector<HTMLElement>('.aq-box-median')!;
    expect(box.style.insetInlineStart).toBe('25%');
    expect(box.style.inlineSize).toBe('50%');
    expect(center.style.insetInlineStart).toBe('50%');
    expect(root.querySelector('.aq-box-plot')?.getAttribute('aria-hidden')).toBe('true');
    expect(Array.from(root.querySelectorAll('.aq-box-values td'), cell => cell.textContent?.trim()))
      .toEqual([minimum, lowerQuartile, median, upperQuartile, maximum]);
  });

  it('centers a single exact exponent value and renders no chart for omitted data', () => {
    const value = '-1E-28';
    const statistics = {
      mean: value, median: value, lowerQuartile: value, upperQuartile: value,
      populationStandardDeviation: 0, modes: [value], frequencies: [{ value, responses: 2 }],
    };
    const single = render({ fieldKey: 'number', denominator: 2, statistics });
    expect(single.querySelector<HTMLElement>('.aq-box-median')?.style.insetInlineStart).toBe('50%');
    expect(single.querySelectorAll('.aq-box-axis span')).toHaveLength(1);

    const empty = render({ fieldKey: 'number', denominator: 0, statistics: { ...statistics, frequencies: [] } });
    expect(empty.querySelector('.aq-box-plot')).toBeNull();
    expect(empty.querySelector('.aq-box-values')).toBeNull();
    expect(empty.querySelector('meter')).toBeNull();
    expect(empty.textContent).not.toContain(value);
  });

  it('positions server-formatted exponent values and retains quartile text if plotting is unavailable', () => {
    const statistics = {
      mean: '0', median: '0', lowerQuartile: '-1.5E-27', upperQuartile: '1.5E-27',
      populationStandardDeviation: 0, modes: [],
      frequencies: [{ value: '-3E-27', responses: 1 }, { value: '3E-27', responses: 1 }],
    };
    const root = render({ fieldKey: 'number', denominator: 2, statistics });
    const box = root.querySelector<HTMLElement>('.aq-box-range')!;
    expect(box.style.insetInlineStart).toBe('25%');
    expect(box.style.inlineSize).toBe('50%');

    const inconsistent = render({
      fieldKey: 'number', denominator: 2,
      statistics: { ...statistics, frequencies: [{ value: '-1E-29', responses: 2 }] },
    });
    expect(inconsistent.querySelector('.aq-box-plot')).toBeNull();
    expect(inconsistent.querySelector('dl')?.textContent).toContain('第1四分位数-1.5E-27');
    expect(inconsistent.querySelector('dl')?.textContent).toContain('中央値0');
  });

  it('bins released numeric frequencies at exact edges and gives bars the same accessible counts', () => {
    TestBed.inject(I18nService).setLocale('en');
    const root = render({
      fieldKey: 'number', labels: ['Score'], denominator: 7,
      statistics: {
        mean: '1', median: '1', lowerQuartile: '0', upperQuartile: '2',
        populationStandardDeviation: 1, modes: ['0'],
        frequencies: [
          { value: '0', responses: 2 },
          { value: '1E-28', responses: 1 },
          { value: '2E-28', responses: 2 },
          { value: '4E-28', responses: 2 },
        ],
      },
    });
    const histogram = root.querySelector('.aq-histogram')!;
    expect(histogram.querySelector('caption')?.textContent).toBe('Score · Histogram');
    expect(Array.from(histogram.querySelectorAll('tbody tr'), row => ({
      range: row.querySelector('th[scope="row"]')?.textContent,
      count: row.querySelector('td')?.textContent?.trim(),
      bar: row.querySelector<HTMLMeterElement>('meter')?.value,
    }))).toEqual([
      { range: '0 or more, below 0.0000000000000000000000000001', count: '2', bar: 2 },
      { range: '0.0000000000000000000000000001 or more, below 0.0000000000000000000000000002', count: '1', bar: 1 },
      { range: '0.0000000000000000000000000002 or more, below 0.0000000000000000000000000003', count: '2', bar: 2 },
      { range: '0.0000000000000000000000000003 or more, up to and including 0.0000000000000000000000000004', count: '2', bar: 2 },
    ]);
    expect(Array.from(histogram.querySelectorAll<HTMLMeterElement>('meter'),
      meter => [meter.max, meter.getAttribute('aria-hidden')]))
      .toEqual([[7, 'true'], [7, 'true'], [7, 'true'], [7, 'true']]);
  });

  it('keeps empty histogram bins and suppresses binning for a partial frequency release', () => {
    const statistics = {
      mean: '1', median: '1', lowerQuartile: '0', upperQuartile: '2',
      populationStandardDeviation: 1, modes: ['0'],
      frequencies: ['0', '1', '2', '4'].map(value => ({ value, responses: 1 })),
    };
    const complete = render({ fieldKey: 'number', denominator: 4, statistics });
    expect(Array.from(complete.querySelectorAll<HTMLMeterElement>('.aq-histogram meter'), meter => meter.value))
      .toEqual([1, 1, 1, 1]);

    const gap = render({ fieldKey: 'number', denominator: 4,
      statistics: { ...statistics, frequencies: ['0', '0.5', '2', '4'].map(value => ({ value, responses: 1 })) },
    });
    expect(Array.from(gap.querySelectorAll<HTMLMeterElement>('.aq-histogram meter'), meter => meter.value))
      .toEqual([2, 0, 1, 1]);

    const partial = render({ fieldKey: 'number', denominator: 5, statistics });
    expect(partial.querySelector('.aq-histogram')).toBeNull();
    expect(partial.querySelector('details')?.textContent).toContain('度数分布');
  });

  it('formats signed histogram edges without insignificant fractional zeros', () => {
    TestBed.inject(I18nService).setLocale('en');
    const root = render({
      fieldKey: 'number', denominator: 4,
      statistics: {
        mean: '0', median: '0', lowerQuartile: '-1', upperQuartile: '1',
        populationStandardDeviation: 1, modes: [],
        frequencies: ['-1.500', '-0.500', '0.500', '2.500'].map(value => ({ value, responses: 1 })),
      },
    });
    expect(Array.from(root.querySelectorAll('.aq-histogram th[scope="row"]'), edge => edge.textContent))
      .toEqual([
        '-1.5 or more, below -0.5',
        '-0.5 or more, below 0.5',
        '0.5 or more, below 1.5',
        '1.5 or more, up to and including 2.5',
      ]);
  });

  it('omits the frequency panel when no values are released and omits the axis when no bars can be drawn', () => {
    const statistics = {
      mean: '1', median: '1', lowerQuartile: '1', upperQuartile: '1',
      populationStandardDeviation: 0, modes: [], frequencies: [],
    };
    const omitted = render({ fieldKey: 'number', denominator: 3, statistics });
    expect(omitted.querySelector('details')).toBeNull();

    const noScale = render({
      fieldKey: 'number', denominator: 3,
      statistics: { ...statistics, frequencies: [{ value: '1', responses: 4 }] },
    });
    expect(noScale.querySelector('details')?.textContent).toContain('値ごとの回答数');
    expect(noScale.querySelector('details meter')).toBeNull();
    expect(noScale.querySelector('.aq-frequency-axis')).toBeNull();
  });
});
