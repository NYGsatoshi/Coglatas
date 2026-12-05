import { Component, computed, inject, input } from '@angular/core';
import { toObservable, toSignal } from '@angular/core/rxjs-interop';
import { RouterLink } from '@angular/router';
import { catchError, map, of, startWith, switchMap } from 'rxjs';
import { I18nService } from '../../core/i18n/i18n.service';
import { WorkspaceSelectionFacade } from '../../core/workspace/workspace-selection.facade';
import { AqApi, aqSegment } from './aq-api';

@Component({
  selector: 'app-aq-workspace-survey-link',
  imports: [RouterLink],
  template: `
    @if (scope(); as workspaceId) {
      @if (authorizedWorkspaceId() === workspaceId) {
        <a class="coglatas-button coglatas-button--secondary" [routerLink]="['/workspaces', workspaceId, 'survey-forms']">
          {{ i18n.locale() === 'ja' ? 'ワークスペースのアンケート' : 'Workspace survey forms' }}
        </a>
      }
    }
  `,
})
export class AqWorkspaceSurveyLink {
  readonly workspaceId = input.required<string>();
  protected readonly i18n = inject(I18nService);
  private readonly api = inject(AqApi);
  private readonly selection = inject(WorkspaceSelectionFacade).selection;
  protected readonly scope = computed(() => {
    const workspaceId = this.workspaceId();
    return workspaceId === this.selection().workspaceId ? workspaceId : null;
  });
  protected readonly authorizedWorkspaceId = toSignal(toObservable(this.scope).pipe(
    switchMap(workspaceId => workspaceId
      ? this.api.read('workspaces/' + aqSegment(workspaceId) + '/survey-forms', { pageSize: '1' }).pipe(
          map(() => workspaceId), catchError(() => of(null)), startWith(null))
      : of(null)),
  ), { initialValue: null });
}
