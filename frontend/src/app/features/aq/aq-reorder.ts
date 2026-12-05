import { moveItemInArray } from '@angular/cdk/drag-drop';
import { afterNextRender, Injector } from '@angular/core';

export function reordered<T>(items: T[], from: number, destination: number): T[] {
  if (from < 0 || from >= items.length || destination < 0 || destination >= items.length || from === destination) return items;
  const updated = [...items];
  moveItemInArray(updated, from, destination);
  return updated;
}

export function restoreReorderFocus(trigger: HTMLButtonElement, opposite: HTMLButtonElement, injector: Injector): void {
  const document = trigger.ownerDocument;
  if (document.activeElement !== trigger) return;
  afterNextRender(() => {
    const destination = trigger.disabled ? opposite : trigger;
    if (destination.isConnected && !destination.disabled &&
        (document.activeElement === trigger || document.activeElement === document.body)) {
      destination.focus();
    }
  }, { injector });
}
