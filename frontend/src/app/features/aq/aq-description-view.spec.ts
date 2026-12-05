import { TestBed } from '@angular/core/testing';
import { AqDescriptionView } from './aq-description-view';
import { parseAqDescription } from './aq-description';

describe('AQ form description', () => {
  it('renders line breaks, emphasis, lists and HTTPS links with ordinary elements', () => {
    const fixture = TestBed.createComponent(AqDescriptionView);
    fixture.componentRef.setInput('source', 'First line\r\nSecond **important** *note*\n\n- Item\n- [Details](https://example.test/notice)');
    fixture.detectChanges();
    const root = fixture.nativeElement as HTMLElement;

    expect(root.querySelector('p br')).not.toBeNull();
    expect(root.querySelector('strong')?.textContent).toBe('important');
    expect(root.querySelector('em')?.textContent).toBe('note');
    expect(root.querySelectorAll('ul > li')).toHaveLength(2);
    expect(root.querySelector('a')?.getAttribute('href')).toBe('https://example.test/notice');
    expect(root.querySelector('a')?.getAttribute('rel')).toBe('noreferrer');
  });

  it('shows unsupported markup as text without creating active elements', () => {
    const fixture = TestBed.createComponent(AqDescriptionView);
    fixture.componentRef.setInput('source', [
      '<iframe>[Embedded link](https://example.test)</iframe>',
      '![Image](https://example.test/image.png)',
      '[Unsafe link](javascript:alert)',
      '[Credentials](https://user:password@example.test)',
      '[Relative link](//example.test)',
      '[Unclear authority](https:///example.test)',
      '[Backslash](https://example.test\\notice)',
      '[Control](https://example.test/\u0001notice)',
      '```',
      '[Code link](https://example.test)',
      '```',
    ].join('\n'));
    fixture.detectChanges();
    const root = fixture.nativeElement as HTMLElement;

    expect(root.querySelector('iframe, img, a')).toBeNull();
    expect(root.textContent).toContain('<iframe>');
    expect(root.textContent).toContain('![Image]');
    expect(root.textContent).toContain('[Code link](https://example.test)');
  });

  it('emits no blocks for empty or oversized input', () => {
    expect(parseAqDescription(' \r\n')).toEqual([]);
    expect(parseAqDescription('a'.repeat(4_001))).toEqual([]);
  });
});
