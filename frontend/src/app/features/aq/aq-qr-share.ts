import { map } from 'rxjs';
import { Component, InjectionToken, computed, effect, inject, input, signal } from '@angular/core';
import { AqApi, aqSegment } from './aq-api';
import { AqProjectLinkShare } from './aq-project-link-share';
import { aqCreatePoster, aqPngBlob, aqReadLogo } from './aq-qr-poster';

export const AQ_QR_ARTIFACTS = new InjectionToken<{
  readLogo: typeof aqReadLogo;
  createPoster: typeof aqCreatePoster;
}>('AQ QR local artifacts', {
  providedIn: 'root',
  factory: () => ({ readLogo: aqReadLogo, createPoster: aqCreatePoster }),
});

export interface AqQrShareData {
  title: string;
  surveyUrl: string;
  pngBase64: string;
  codeGenerationRef?: string;
}

export function validAqQrShare(value: AqQrShareData, program = false): boolean {
  if (typeof value?.title !== 'string' || typeof value.surveyUrl !== 'string' ||
      typeof value.pngBase64 !== 'string' || value.pngBase64.length > 512 * 1024 || value.pngBase64.length % 4 !== 0 ||
      !value.pngBase64.startsWith('iVBORw0KGgo') || !/^[A-Za-z0-9+/]+={0,2}$/u.test(value.pngBase64)) return false;
  try {
    const url = new URL(value.surveyUrl);
    const loopback = ['localhost', '127.0.0.1', '[::1]'].includes(url.hostname);
    return (url.protocol === 'https:' || (url.protocol === 'http:' && loopback)) &&
      !url.username && !url.password && !url.search && !url.hash &&
      (program ? /^\/app\/aq\/events\/[0-9a-f]{64}$/u : /^\/app\/aq\/surveys\/[0-9a-f]{64}$/u).test(url.pathname);
  } catch {
    return false;
  }
}

@Component({
  selector: 'app-aq-qr-share',
  imports: [AqProjectLinkShare],
  templateUrl: './aq-qr-share.html',
  styleUrl: './aq-qr-share.css',
})
export class AqQrShare {
  readonly campaignId = input('');
  readonly targetId = input('');
  readonly eventId = input('');
  readonly programRevision = input(0);
  readonly projectId = input('');
  readonly suspended = input(false);
  private readonly api = inject(AqApi);
  private readonly artifacts = inject(AQ_QR_ARTIFACTS);
  private readonly refreshVersion = signal(0);
  protected readonly share = signal<AqQrShareData | null>(null);
  protected readonly qrSrc = computed(() => this.share() ? 'data:image/png;base64,' + this.share()!.pngBase64 : '');
  protected readonly loading = signal(false);
  protected readonly unavailable = signal(false);
  protected readonly notice = signal('');
  protected readonly error = signal('');
  protected readonly logo = signal('');
  protected readonly logoLoading = signal(false);
  protected readonly printing = signal(false);
  protected readonly projectShareOpen = signal(false);
  protected readonly refreshProjectShareUrl = () => {
    const event = this.eventId();
    const campaign = this.campaignId();
    const target = this.targetId();
    const revision = this.programRevision();
    const generation = this.generation;
    return this.readSnapshot(event, campaign, target).pipe(map(value => {
      if (this.suspended() || this.generation !== generation ||
          this.eventId() !== event || this.campaignId() !== campaign || this.targetId() !== target ||
          this.programRevision() !== revision || !validAqQrShare(value, !!event)) {
        throw new Error('The public link is unavailable');
      }
      return value.surveyUrl;
    }));
  };
  protected readonly sharing = signal(false);
  private generation = 0;
  private logoGeneration = 0;
  private lastCampaign = '';
  private lastTarget = '';
  private lastEvent = '';
  private projection: { dialog: HTMLDialogElement; surface: HTMLElement } | null = null;

  constructor() {
    effect(onCleanup => {
      const campaign = this.campaignId();
      const target = this.targetId();
      const event = this.eventId();
      this.programRevision();
      this.refreshVersion();
      const suspended = this.suspended();
      const changed = this.lastCampaign !== campaign || this.lastTarget !== target || this.lastEvent !== event;
      this.lastCampaign = campaign;
      this.lastTarget = target;
      this.lastEvent = event;
      const generation = ++this.generation;
      this.share.set(null);
      this.projectShareOpen.set(false);
      if (changed) this.logo.set('');
      ++this.logoGeneration;
      this.logoLoading.set(false);
      this.printing.set(false);
      this.sharing.set(false);
      this.notice.set('');
      this.error.set('');
      this.unavailable.set(false);
      const canRead = !suspended && (!!event || (!!campaign && !!target));
      this.loading.set(canRead);
      if (!canRead) return;
      const subscription = this.readSnapshot(event, campaign, target).subscribe({
        next: value => {
          if (generation !== this.generation) return;
          this.loading.set(false);
          if (validAqQrShare(value, !!event)) this.share.set(value);
          else this.unavailable.set(true);
        },
        error: () => {
          if (generation !== this.generation) return;
          this.loading.set(false);
          this.unavailable.set(true);
        },
      });
      onCleanup(() => {
        ++this.generation;
        ++this.logoGeneration;
        subscription.unsubscribe();
        if (this.projection) this.closeProjection(this.projection.dialog);
      });
    });
  }

  private readSnapshot(event: string, campaign: string, target: string) {
    return event
      ? this.api.read<{ title: string; programUrl: string; pngBase64: string }>(
        'events/' + aqSegment(event) + '/program-code/qr-share').pipe(
        map(value => ({ title: value.title, surveyUrl: value.programUrl, pngBase64: value.pngBase64 })),
      )
      : this.api.read<AqQrShareData>('survey-campaigns/' + aqSegment(campaign) + '/qr-share', { targetId: target });
  }

  protected refresh(): void {
    if (!this.suspended()) this.refreshVersion.update(version => version + 1);
  }

  protected async copyUrl(): Promise<void> {
    const share = this.share();
    if (!share || this.suspended()) return;
    const generation = this.generation;
    const event = this.eventId();
    const campaign = this.campaignId();
    const target = this.targetId();
    this.clearMessages();
    try {
      await navigator.clipboard.writeText(share.surveyUrl);
    } catch {
      if (generation === this.generation) this.error.set('コピーできませんでした。URL欄から手動でコピーしてください。');
      return;
    }
    if (generation !== this.generation || this.suspended() || event !== this.eventId() ||
        campaign !== this.campaignId() || target !== this.targetId()) return;

    this.notice.set(event ? '発表一覧URLをコピーしました。' : '回答URLをコピーしました。');
    if (!event && share.codeGenerationRef) {
      const path = 'survey-campaigns/' + aqSegment(campaign) + '/targets/' + aqSegment(target) + '/link-copy';
      this.api.command<boolean>('POST', path, { codeGenerationRef: share.codeGenerationRef }).subscribe({
        error: () => {
          if (generation === this.generation && !this.suspended())
            this.notice.set('回答URLをコピーしました。履歴には記録できませんでした。');
        },
      });
    }
  }

  protected async shareUrl(urlField: HTMLInputElement): Promise<void> {
    const share = this.share();
    if (!share || this.suspended() || this.sharing()) return;
    const generation = this.generation;
    this.clearMessages();
    this.sharing.set(true);
    try {
      if (typeof navigator.share !== 'function') {
        this.showManualShare(urlField);
        return;
      }

      await navigator.share({ url: share.surveyUrl });
      if (generation === this.generation && !this.suspended()) {
        this.notice.set('端末の共有機能にリンクを渡しました。');
      }
    } catch (error) {
      if (generation !== this.generation || this.suspended()) return;
      if (error instanceof DOMException && error.name === 'AbortError') {
        this.notice.set('共有は完了しませんでした。選択したURLを手動でコピーできます。');
        this.selectShareUrl(urlField);
      } else {
        this.showManualShare(urlField);
      }
    } finally {
      if (generation === this.generation) this.sharing.set(false);
    }
  }

  private showManualShare(urlField: HTMLInputElement): void {
    this.error.set('端末の共有機能を利用できません。選択したURLを手動でコピーしてください。');
    this.selectShareUrl(urlField);
  }

  private selectShareUrl(urlField: HTMLInputElement): void {
    urlField.focus();
    urlField.select();
  }

  protected async copyQr(): Promise<void> {
    const share = this.share();
    if (!share || this.suspended()) return;
    const generation = this.generation;
    this.clearMessages();
    try {
      await navigator.clipboard.write([new ClipboardItem({ 'image/png': aqPngBlob(share.pngBase64) })]);
      if (generation === this.generation) this.notice.set('QR画像をコピーしました。');
    } catch {
      if (generation === this.generation) this.error.set('画像をコピーできませんでした。QR画像 PNGの保存機能をご利用ください。');
    }
  }

  protected showProjection(dialog: HTMLDialogElement, surface: HTMLElement): void {
    if (!this.share() || this.suspended() || dialog.open) return;
    try {
      dialog.showModal();
      this.projection = { dialog, surface };
    } catch {
      this.error.set('投影表示を開始できませんでした。QR画像をご利用ください。');
      return;
    }
    // Browsers reject fullscreen on dialog elements. Keep the modal as a fallback.
    if (typeof surface.requestFullscreen === 'function') {
      void surface.requestFullscreen().then(() => {
        if ((!dialog.open || this.projection?.surface !== surface) && document.fullscreenElement === surface) {
          void document.exitFullscreen().catch(() => undefined);
        }
      }).catch(() => undefined);
    }
  }

  protected closeProjection(dialog: HTMLDialogElement): void {
    const projection = this.projection;
    if (projection?.dialog !== dialog) return;
    this.projection = null;
    if (document.fullscreenElement === projection.surface) void document.exitFullscreen().catch(() => undefined);
    if (dialog.open) dialog.close();
  }

  protected async selectLogo(event: Event): Promise<void> {
    const control = event.target as HTMLInputElement;
    const file = control.files?.[0];
    control.value = '';
    if (!file || this.suspended()) return;
    const generation = ++this.logoGeneration;
    this.clearMessages();
    this.logo.set('');
    this.logoLoading.set(true);
    try {
      const logo = await this.artifacts.readLogo(file);
      if (generation === this.logoGeneration) this.logo.set(logo);
    } catch {
      if (generation === this.logoGeneration) this.error.set('ロゴを読み込めませんでした。2MB以下、4096×4096px以下のPNGまたはJPEGを選択してください。');
    } finally {
      if (generation === this.logoGeneration) this.logoLoading.set(false);
    }
  }

  protected removeLogo(): void {
    ++this.logoGeneration;
    this.logo.set('');
    this.logoLoading.set(false);
    this.clearMessages();
  }

  protected async downloadPoster(): Promise<void> {
    const share = this.share();
    if (!share || this.suspended() || this.printing() || this.logoLoading()) return;
    const generation = this.generation;
    const logoGeneration = this.logoGeneration;
    this.clearMessages();
    this.printing.set(true);
    try {
      const pdf = await this.artifacts.createPoster(share.title, this.qrSrc(), this.logo());
      if (generation !== this.generation || logoGeneration !== this.logoGeneration) return;
      const url = URL.createObjectURL(pdf);
      const link = document.createElement('a');
      link.href = url;
      link.download = 'presentation-qr-poster-a4.pdf';
      link.click();
      setTimeout(() => URL.revokeObjectURL(url), 1000);
      this.notice.set('印刷用A4ポスターを保存しました。');
    } catch {
      if (generation === this.generation) this.error.set('ポスターを作成できませんでした。既存の印刷用PDFをご利用ください。');
    } finally {
      if (generation === this.generation) this.printing.set(false);
    }
  }

  private clearMessages(): void {
    this.notice.set('');
    this.error.set('');
  }
}
