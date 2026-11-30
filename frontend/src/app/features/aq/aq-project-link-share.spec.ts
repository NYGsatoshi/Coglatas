import { provideHttpClient } from '@angular/common/http';
import { HttpTestingController, provideHttpClientTesting } from '@angular/common/http/testing';
import { signal } from '@angular/core';
import { TestBed } from '@angular/core/testing';
import { of, Subject } from 'rxjs';
import { AuthSessionFacade } from '../../core/auth/auth-session.facade';
import { ActiveWorkspaceFacade } from '../../core/workspace/active-workspace.facade';
import { AqProjectLinkShare } from './aq-project-link-share';

const programUrl = 'https://example.test/app/aq/events/' + 'a'.repeat(64);
const targetUrl = 'https://example.test/app/aq/surveys/' + 'b'.repeat(64);
const channel = { id: 'channel', workspaceId: 'workspace', projectId: 'project', type: 'ProjectChannel',
  title: 'Project channel', isArchived: false };
const member = { userId: 'operator', canRead: true, canPost: true };
const detail = { ...channel, members: [member], isLocked: false };
const messages = '/api/conversations/channel/messages';

describe('AqProjectLinkShare', () => {
  const actor = signal({ userId: 'operator' });
  const workspace = signal({ id: 'workspace' });

  beforeEach(() => {
    actor.set({ userId: 'operator' });
    workspace.set({ id: 'workspace' });
    TestBed.configureTestingModule({ providers: [
      provideHttpClient(), provideHttpClientTesting(),
      { provide: AuthSessionFacade, useValue: { currentUser: actor, currentTenant: () => ({ tenantId: 'tenant', isAvailable: true }) } },
      { provide: ActiveWorkspaceFacade, useValue: { activeWorkspace: workspace } },
    ] });
  });

  afterEach(() => TestBed.inject(HttpTestingController).verify());

  function open(url = programUrl, refresh = () => of(url)) {
    const fixture = TestBed.createComponent(AqProjectLinkShare);
    const http = TestBed.inject(HttpTestingController);
    fixture.componentRef.setInput('projectId', 'project');
    fixture.componentRef.setInput('url', url);
    fixture.componentRef.setInput('refreshUrl', refresh);
    fixture.detectChanges();
    http.expectOne('/api/conversations').flush({ items: [channel,
      { ...channel, id: 'another-project', projectId: 'other' },
      { ...channel, id: 'another-workspace', workspaceId: 'other' },
      { ...channel, id: 'direct-message', type: 'DirectMessage' },
      { ...channel, id: 'archived-channel', isArchived: true },
    ] });
    fixture.detectChanges();
    const root = fixture.nativeElement as HTMLElement;
    const select = root.querySelector('select')!;
    expect([...select.options].map(option => option.value)).toEqual(['', channel.id]);
    select.value = channel.id;
    select.dispatchEvent(new Event('change'));
    fixture.detectChanges();
    const button = (text: string) => [...root.querySelectorAll('button')].find(item => item.textContent?.trim() === text)!;
    return { fixture, root, http, button };
  }

  it.each([['program', programUrl], ['target', targetUrl]])('posts only the reviewed %s URL after an explicit click', (_, url) => {
    const { fixture, root, http, button } = open(url);
    http.expectNone(messages);
    expect(root.textContent).toContain(channel.title);
    expect(root.textContent).toContain(url);
    button('公開リンクを送信').click();
    http.expectNone(messages);
    http.expectOne('/api/conversations/channel').flush(detail);
    const post = http.expectOne(messages);
    expect(post.request.method).toBe('POST');
    expect(post.request.body).toEqual({ body: url, clientRequestId: expect.any(String), mentionedUserIds: [] });
    post.flush({ id: 'message', conversationId: channel.id, workspaceId: channel.workspaceId, body: url });
    fixture.detectChanges();
    expect(root.textContent).toContain('チャンネルに公開リンクを投稿しました。');
    expect(button('公開リンクを送信').disabled).toBe(true);
  });

  it('cancels an unsent selection without contacting the destination', () => {
    const { fixture, http, button } = open();
    const dismissed = vi.fn();
    fixture.componentInstance.dismissed.subscribe(dismissed);
    button('キャンセル').click();
    expect(dismissed).toHaveBeenCalledOnce();
    http.expectNone('/api/conversations/channel');
    http.expectNone(messages);
  });

  it('blocks a changed link or removed poster permission', () => {
    const { fixture, root, http, button } = open(programUrl, () => of(targetUrl));
    button('公開リンクを送信').click();
    http.expectOne('/api/conversations/channel').flush({ ...detail, members: [{ ...member, canPost: false }] });
    fixture.detectChanges();
    expect(root.querySelector('[role=alert]')).not.toBeNull();
    button('公開リンクを送信').click();
    http.expectOne('/api/conversations/channel').flush(detail);
    http.expectNone(messages);
  });

  it('never posts a late link check after the account changes', () => {
    const pending = new Subject<string>();
    const { http, button } = open(programUrl, () => pending);
    button('公開リンクを送信').click();
    http.expectOne('/api/conversations/channel').flush(detail);
    actor.set({ userId: 'another-operator' });
    pending.next(programUrl);
    http.expectNone(messages);
  });

  it('reuses the request identity for an unconfirmed send to the same destination', () => {
    const { fixture, root, http, button } = open();
    const submit = () => {
      button('公開リンクを送信').click();
      http.expectOne('/api/conversations/channel').flush(detail);
      return http.expectOne(messages);
    };
    const first = submit();
    first.flush(null, { status: 503, statusText: 'Service Unavailable' });
    fixture.detectChanges();
    expect(root.querySelector('[role=alert]')).not.toBeNull();
    const retry = submit();
    expect(retry.request.body.clientRequestId).toBe(first.request.body.clientRequestId);
    retry.flush({ id: 'message', conversationId: channel.id, workspaceId: channel.workspaceId, body: programUrl });
  });
});
