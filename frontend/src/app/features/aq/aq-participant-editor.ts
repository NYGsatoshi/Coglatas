import { afterNextRender, Component, computed, DestroyRef, ElementRef, inject, input, OnInit, output, signal, viewChild } from '@angular/core';
import { takeUntilDestroyed } from '@angular/core/rxjs-interop';
import { Subscription } from 'rxjs';
import { normalizeApiError } from '../../core/api/api-error.adapter';
import { AqApi, aqSegment } from './aq-api';
import { I18nService } from '../../core/i18n/i18n.service';
import { AQ_PARTICIPANT_COPY } from './aq-participant-copy';

type ParticipantRole = 'presenter' | 'reviewer';
interface Assignment { role: ParticipantRole; personRef: string }
interface ParticipantSettings {
  versionNo: number;
  assignments: Assignment[];
  pendingPresenters: { pendingRosterRef: string }[];
}
interface WorkspaceMember { userId: string; displayName: string }

@Component({
  selector: 'app-aq-participant-editor',
  templateUrl: './aq-participant-editor.html',
  styleUrl: './aq-page.css',
})
export class AqParticipantEditor implements OnInit {
  readonly presentationId = input.required<string>();
  readonly title = input.required<string>();
  readonly projectId = input.required<string>();
  readonly closed = output<void>();
  readonly accessLost = output<void>();

  readonly assignmentsSaved = output<void>();
  protected readonly i18n = inject(I18nService);
  protected get copy() { return AQ_PARTICIPANT_COPY[this.i18n.locale()]; }
  private readonly api = inject(AqApi);
  private readonly destroyRef = inject(DestroyRef);
  private readonly heading = viewChild<ElementRef<HTMLElement>>('heading');
  private readonly people = signal<WorkspaceMember[]>([]);
  private directoryRequest: Subscription | undefined;
  protected readonly current = signal<ParticipantSettings | null>(null);
  protected readonly working = signal(false);
  protected readonly directoryFailed = signal(false);
  protected readonly failed = signal(false);
  protected readonly conflict = signal(false);
  protected readonly saved = signal(false);
  protected readonly changed = signal(false);
  protected readonly query = signal('');
  protected readonly selectedPerson = signal('');
  protected readonly selectedRole = signal<ParticipantRole>('presenter');
  protected readonly matches = computed(() => {
    const search = this.query().trim().normalize('NFKC').toLocaleLowerCase();
    return this.people().filter(person => person.displayName.normalize('NFKC').toLocaleLowerCase().includes(search));
  });
  private readonly personLabels = computed(() => {
    const labelCounts = new Map<string, number>();
    for (const person of this.people()) labelCounts.set(person.displayName, (labelCounts.get(person.displayName) ?? 0) + 1);
    return new Map(this.people().map(person => [person.userId, (labelCounts.get(person.displayName) ?? 0) > 1
      ? `${person.displayName} · ${person.userId}` : person.displayName]));
  });

  constructor() {
    afterNextRender(() => this.heading()?.nativeElement.focus());
  }

  ngOnInit(): void {
    this.load();
  }

  protected load(): void {
    if (this.working()) return;
    this.working.set(true);
    this.failed.set(false);
    this.saved.set(false);
    this.api.read<ParticipantSettings>(this.path()).pipe(takeUntilDestroyed(this.destroyRef)).subscribe({
      next: settings => {
        this.applySettings(settings);
        this.loadDirectory();
      },
      error: error => this.handleError(error),
    });
  }

  protected changeSearch(search: string): void {
    this.query.set(search);
    this.selectedPerson.set('');
  }

  protected personLabel(id: string): string {
    return this.personLabels().get(id) ?? this.copy.unknownPerson;
  }

  protected add(): void {
    const personRef = this.selectedPerson();
    const role = this.selectedRole();
    const settings = this.current();
    if (!settings || !this.matches().some(person => person.userId === personRef)
        || settings.assignments.some(item => item.personRef === personRef && item.role === role)
        || settings.assignments.length + settings.pendingPresenters.length >= 100) return;
    this.update({ ...settings, assignments: [...settings.assignments, { role, personRef }] });
    this.selectedPerson.set('');
  }

  protected removeAssignment(assignment: Assignment): void {
    const settings = this.current();
    if (settings) this.update({ ...settings, assignments: settings.assignments.filter(item => item !== assignment) });
  }

  protected removePending(reference: string): void {
    const settings = this.current();
    if (settings) this.update({ ...settings, pendingPresenters: settings.pendingPresenters.filter(item => item.pendingRosterRef !== reference) });
  }

  protected save(event: Event): void {
    event.preventDefault();
    const settings = this.current();
    if (!settings || this.working() || this.conflict() || !this.changed()) return;
    this.working.set(true);
    this.failed.set(false);
    this.saved.set(false);
    this.api.command<ParticipantSettings>('PUT', this.path(), {
      expectedVersionNo: settings.versionNo,
      assignments: settings.assignments,
      pendingPresenters: settings.pendingPresenters,
    }).pipe(takeUntilDestroyed(this.destroyRef)).subscribe({
      next: result => {
        this.applySettings(result);
        this.saved.set(true);
        this.assignmentsSaved.emit();
      },
      error: error => this.handleError(error),
    });
  }

  private path(): string {
    return 'presentations/' + aqSegment(this.presentationId()) + '/participants';
  }

  private loadDirectory(): void {
    this.directoryRequest?.unsubscribe();
    this.people.set([]);
    this.directoryFailed.set(false);
    this.directoryRequest = this.api.projectWorkspaceMembers(this.projectId()).pipe(takeUntilDestroyed(this.destroyRef)).subscribe({
      next: people => this.people.set(people),
      error: () => this.directoryFailed.set(true),
    });
  }

  private update(settings: ParticipantSettings): void {
    this.current.set(settings);
    this.changed.set(true);
    this.saved.set(false);
  }

  private applySettings(settings: ParticipantSettings): void {
    this.current.set(settings);
    this.changed.set(false);
    this.conflict.set(false);
    this.working.set(false);
    this.selectedPerson.set('');
  }

  private handleError(error: unknown): void {
    const { httpStatus } = normalizeApiError(error);
    this.working.set(false);
    this.failed.set(true);
    this.conflict.set(httpStatus === 409);
    if (httpStatus === 401 || httpStatus === 403 || httpStatus === 404) {
      this.directoryRequest?.unsubscribe();
      this.current.set(null);
      this.people.set([]);
      queueMicrotask(() => {
        if (!this.destroyRef.destroyed) this.accessLost.emit();
      });
    }
  }
}
