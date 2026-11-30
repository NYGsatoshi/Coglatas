import { Component, computed, input } from '@angular/core';
import { NgTemplateOutlet } from '@angular/common';
import { parseAqDescription } from './aq-description';

@Component({
  selector: 'app-aq-description',
  imports: [NgTemplateOutlet],
  template: `
    <ng-template #inline let-line>
      @for (token of line; track $index) {
        @switch (token.kind) {
          @case ('emphasis') { <em>{{ token.text }}</em> }
          @case ('strong') { <strong>{{ token.text }}</strong> }
          @case ('link') {
            @if (interactiveLinks()) { <a [href]="token.href" rel="noreferrer">{{ token.text }}</a> }
            @else { {{ token.text }} }
          }
          @default { {{ token.text }} }
        }
      }
    </ng-template>
    @for (block of blocks(); track $index) {
      @if (block.kind === 'list') {
        <ul>
          @for (line of block.lines; track $index) {
            <li><ng-container *ngTemplateOutlet="inline; context: { $implicit: line }" /></li>
          }
        </ul>
      } @else {
        <p>
          @for (line of block.lines; track $index; let first = $first) {
            @if (!first) { <br> }
            <ng-container *ngTemplateOutlet="inline; context: { $implicit: line }" />
          }
        </p>
      }
    }
  `,
  styles: ':host { display: block; overflow-wrap: anywhere; }',
})
export class AqDescriptionView {
  readonly source = input.required<string>();
  readonly interactiveLinks = input(true);
  protected readonly blocks = computed(() => parseAqDescription(this.source()));
}
