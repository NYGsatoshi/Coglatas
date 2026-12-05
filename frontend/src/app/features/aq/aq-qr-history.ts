import { DatePipe } from '@angular/common';
import { Component, effect, inject, input, linkedSignal, signal } from '@angular/core';
import { AqApi, Page } from './aq-api';

interface QrGeneration {
  generatedAtUtc: string;
  format: 'preview' | 'png' | 'svg' | 'pdf' | 'url' | null;
  outcome: 'generated' | 'browser-reported-copy';
  actorRef?: string | null;
}

@Component({
  selector: 'app-aq-qr-history',
  imports: [DatePipe],
  template: `
    <div>
      <button type="button" [attr.aria-expanded]="open()" (click)="toggle()">{{ label() }}</button>
      @if (open()) {
        @if (loading()) { <p role="status">履歴を読み込み中…</p> }
        @if (failed()) {
          <p role="alert">QR資料の作成履歴を取得できませんでした。</p>
          <button type="button" (click)="refresh()">再読み込み</button>
        }
        @if (page(); as history) {
          <ul>
            @for (entry of history.items; track $index) {
              <li><time [attr.datetime]="entry.generatedAtUtc">{{ entry.generatedAtUtc | date:'medium' }}</time>
                · {{ entry.format === 'preview' ? 'プレビュー' : (entry.format?.toUpperCase() ?? '形式不明') }} · {{ entry.outcome === 'browser-reported-copy' ? 'ブラウザーがコピーを報告' : '生成済み' }}
                @if (entry.actorRef; as actor) { <span> · 操作者 {{ actor }}</span> }
              </li>
            } @empty { <li>QR資料の作成履歴はありません。</li> }
          </ul>
          @if (selectedCursor()) { <button type="button" (click)="selectPage()">最初のページ</button> }
          @if (history.nextCursor; as next) { <button type="button" (click)="selectPage(next)">次のページ</button> }
        }
      }
    </div>
  `,
})
export class AqQrHistory {
  readonly path = input.required<string>();
  readonly label = input.required<string>();
  readonly targetId = input('');
  protected readonly open = signal(false);
  protected readonly loading = signal(false);
  protected readonly failed = signal(false);
  protected readonly page = signal<Page<QrGeneration> | null>(null);
  protected readonly selectedCursor = linkedSignal<readonly string[], string | null>({
    source: () => [this.path(), this.targetId()],
    computation: () => null,
  });
  private readonly refreshVersion = signal(0);
  private readonly api = inject(AqApi);

  constructor() {
    effect(onCleanup => {
      const path = this.path();
      const targetId = this.targetId();
      const cursor = this.selectedCursor();
      this.refreshVersion();
      this.page.set(null);
      this.failed.set(false);
      const open = this.open();
      this.loading.set(open);
      if (!open) return;

      const params: Record<string, string> = {};
      if (targetId) params['targetId'] = targetId;
      if (cursor) params['cursor'] = cursor;
      const subscription = this.api.read<Page<QrGeneration>>(path, params).subscribe({
        next: page => { this.page.set(page); this.loading.set(false); },
        error: () => { this.failed.set(true); this.loading.set(false); },
      });
      onCleanup(() => subscription.unsubscribe());
    });
  }

  protected toggle(): void {
    this.selectedCursor.set(null);
    this.open.update(open => !open);
  }

  protected selectPage(cursor?: string): void {
    this.selectedCursor.set(cursor ?? null);
  }

  protected refresh(): void {
    this.refreshVersion.update(value => value + 1);
  }
}
