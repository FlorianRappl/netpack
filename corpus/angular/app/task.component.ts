import { Component, EventEmitter, HostBinding, HostListener, Input, Output, input } from '@angular/core';
import type { Task } from './task.service';

@Component({
  selector: 'app-task',
  template: '{{ task.name }}{{ suffix() }}',
  styles: ':host { cursor: pointer; }',
  styleUrls: ['task.component.css'],
})
export class TaskComponent {
  @Input({ required: true }) task!: Task;
  @Output() readonly toggled = new EventEmitter<number>();
  readonly suffix = input('', { alias: 'mark' });

  @HostBinding('class.done') get isDone() {
    return this.task.done;
  }

  @HostListener('click')
  onClick() {
    this.toggled.emit(this.task.id);
  }
}
