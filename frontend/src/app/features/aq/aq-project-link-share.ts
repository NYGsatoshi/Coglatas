import { Component, DestroyRef, computed, effect, inject, input, output, signal } from '@angular/core';
import { takeUntilDestroyed } from '@angular/core/rxjs-interop';
import { Observable, switchMap } from 'rxjs';
import { AuthSessionFacade } from '../../core/auth/auth-session.facade';
import { ActiveWorkspaceFacade } from '../../core/workspace/active-workspace.facade';
import { ConversationDto, MessagingApi } from '../messaging/messaging.api';

interface ProjectChannel {
  id: string;
  title: string;
}

interface ShareScope {
  tenantId: string;
  userId: string;
  workspaceId: string;
  projectId: string;
  url: string;
}

@Component({
  selector: 'app-aq-project-link-share',
  template: `
    <fieldset class="qr-poster">
      <legend>Coglatasのプロジェクトチャンネルで共有</legend>
      @if (loading()) { <p role="status">共有先を読み込み中…</p> }
      @if (!loading() && !channels().length && !error()) { <p>このページに共有できるチャンネルはありません。</p> }
      @if (channels().length) {
        <label>共有先
          <select [value]="selection()?.channel.id || ''" [disabled]="sending() || sent()" (change)="choose($event)">
            <option value="">チャンネルを選択してください</option>
            @for (channel of channels(); track channel.id) { <option [value]="channel.id">{{ channel.title }}</option> }
          </select>
        </label>
      }
      @if (selection(); as destination) {
        <p>{{ destination.channel.title }} に次の公開リンクを送信します。</p>
        <p>{{ url() }}</p>
        <button type="button" [disabled]="sending() || sent()" (click)="send()">公開リンクを送信</button>
      }
      @if (error()) { <p role="alert">{{ error() }}</p> }
      @if (sending()) { <p role="status">送信を確認しています…</p> }
      @if (sent()) { <p role="status">チャンネルに公開リンクを投稿しました。</p> }
      <div class="qr-actions">
        @if (pageNumber() > 1) {
          <button type="button" [disabled]="loading() || sending() || sent()" (click)="pageNumber.update(page => page - 1)">前の共有先</button>
        }
        @if (hasMore()) {
          <button type="button" [disabled]="loading() || sending() || sent()" (click)="pageNumber.update(page => page + 1)">次の共有先</button>
        }
        <button type="button" [disabled]="sending()" (click)="dismissed.emit()">{{ sent() ? '閉じる' : 'キャンセル' }}</button>
      </div>
    </fieldset>
  `,
  styles: `
    :host { flex: 0 0 100%; min-inline-size: 0; }
    fieldset { display: grid; gap: .65rem; min-inline-size: 0; overflow-wrap: anywhere; }
    select { display: block; max-inline-size: 100%; }
    .qr-actions { display: flex; flex-wrap: wrap; gap: .5rem; }
  `,
})
export class AqProjectLinkShare {
  readonly projectId = input.required<string>();
  readonly url = input.required<string>();
  readonly refreshUrl = input.required<() => Observable<string>>();
  readonly dismissed = output();
  private readonly auth = inject(AuthSessionFacade);
  private readonly workspace = inject(ActiveWorkspaceFacade);
  private readonly messaging = inject(MessagingApi);
  private readonly destroyRef = inject(DestroyRef);
  private readonly scope = computed<ShareScope | null>(() => {
    const tenant = this.auth.currentTenant();
    const tenantId = tenant?.isAvailable && !tenant.isPlatformScope ? tenant.tenantId : null;
    const userId = this.auth.currentUser()?.userId;
    const workspaceId = this.workspace.activeWorkspace()?.id;
    const projectId = this.projectId();
    const url = this.url();
    return tenantId && userId && workspaceId && projectId && url ? { tenantId, userId, workspaceId, projectId, url } : null;
  });
  protected readonly channels = signal<ProjectChannel[]>([]);
  protected readonly pageNumber = signal(1);
  protected readonly hasMore = signal(false);
  protected readonly selection = signal<{ channel: ProjectChannel; requestId: string } | null>(null);
  protected readonly loading = signal(false);
  protected readonly sending = signal(false);
  protected readonly sent = signal(false);
  protected readonly error = signal('');

  constructor() {
    effect(onCleanup => {
      const scope = this.scope();
      const page = this.pageNumber();
      this.channels.set([]);
      this.selection.set(null);
      this.hasMore.set(false);
      this.error.set('');
      this.sent.set(false);
      this.loading.set(!!scope);
      if (!scope) {
        this.error.set('共有には、プロジェクトのワークスペースへのアクセスが必要です。');
        return;
      }
      const request = this.messaging.listConversations('All', page).subscribe({
        next: result => {
          if (this.scope() !== scope) return;
          this.channels.set((result.items ?? []).filter(row => this.matchesProject(row, scope)));
          this.hasMore.set(typeof result.totalCount === 'number' && typeof result.pageSize === 'number' &&
            result.pageSize > 0 && page * result.pageSize < result.totalCount);
          this.loading.set(false);
        },
        error: () => {
          this.error.set('共有先を取得できませんでした。');
          this.loading.set(false);
        },
      });
      onCleanup(() => request.unsubscribe());
    });
  }

  protected choose(event: Event): void {
    const id = (event.target as HTMLSelectElement).value;
    const channel = this.channels().find(row => row.id === id);
    this.selection.set(channel ? { channel, requestId: crypto.randomUUID() } : null);
    this.error.set('');
  }

  protected send(): void {
    const scope = this.scope();
    const selection = this.selection();
    if (!scope || !selection || this.sending() || this.sent()) return;
    this.error.set('');
    this.sending.set(true);
    const channelId = selection.channel.id;
    const cancelled = () => this.scope() !== scope || this.selection() !== selection;
    this.messaging.getConversation(channelId).pipe(
      switchMap(channel => {
        const member = channel.members?.find(row => row.userId === scope.userId);
        if (cancelled() || !this.matchesProject(channel, scope) || channel.id !== channelId || channel.isLocked !== false ||
            channel.title !== selection.channel.title || member?.canRead !== true || member.canPost !== true ||
            member.leftAt || member.removedAt) {
          throw new Error('The project channel is unavailable');
        }
        return this.refreshUrl()();
      }),
      switchMap(url => {
        if (cancelled() || url !== scope.url) throw new Error('The public link changed');
        return this.messaging.sendMessage(channelId, url, selection.requestId);
      }),
      takeUntilDestroyed(this.destroyRef),
    ).subscribe({
      next: message => {
        this.sending.set(false);
        if (cancelled()) return;
        if (typeof message.id === 'string' && message.id && message.conversationId === channelId &&
            message.workspaceId === scope.workspaceId && message.body === scope.url) {
          this.sent.set(true);
        } else {
          this.error.set('投稿を確認できませんでした。同じ共有先で再試行できます。');
        }
      },
      error: () => {
        this.sending.set(false);
        if (!cancelled()) this.error.set('共有できませんでした。公開リンクとチャンネルの権限を確認してください。');
      },
    });
  }

  private matchesProject(row: ConversationDto, scope: ShareScope): row is ConversationDto & ProjectChannel {
    return row.workspaceId === scope.workspaceId && row.projectId === scope.projectId &&
      (row.type === 'ProjectChannel' || row.type === 1) && row.isArchived === false &&
      typeof row.id === 'string' && row.id.length > 0 && typeof row.title === 'string' && row.title.trim().length > 0;
  }
}
