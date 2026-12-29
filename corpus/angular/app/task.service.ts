import { Inject, Injectable, computed, signal } from '@angular/core';
import { APP_CONFIG, AppConfig } from './config';

export type Task = { id: number; name: string; done: boolean };

@Injectable({ providedIn: 'root' })
export class TaskService {
  readonly tasks = signal<Task[]>([
    { id: 1, name: 'one', done: false },
    { id: 2, name: 'two', done: false },
  ]);

  readonly open = computed(() => this.tasks().filter((m) => !m.done).length);

  // There is nothing left of an interface at runtime.
  constructor(@Inject(APP_CONFIG) private readonly config: AppConfig) {}

  get title() {
    return this.config.title;
  }

  toggle(id: number) {
    this.tasks.update((tasks) => tasks.map((m) => (m.id === id ? { ...m, done: !m.done } : m)));
  }

  add(name: string) {
    this.tasks.update((tasks) => [...tasks, { id: tasks.length + 1, name, done: false }]);
  }
}
